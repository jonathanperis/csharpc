using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Demand-driven dead-branch folding for branches guarded by runtime type checks on closed user classes whose
/// instances or reflection Type objects have not been observed yet (mirroring ILCompiler's scanner/codegen
/// constructed-type branch elimination):
/// <list type="bullet">
/// <item><c>x is C</c>: false until <c>C</c> or a subclass is constructed (or <c>C&lt;&gt;</c> reaches <c>MakeGenericType</c>);</item>
/// <item><c>o.GetType() == typeof(C)</c>: false until <c>C</c> itself is constructed (or <c>C&lt;&gt;</c> reaches <c>MakeGenericType</c>);</item>
/// <item><c>t == typeof(C)</c>: false until <c>C</c> is reflection-visible (or <c>C&lt;&gt;</c> reaches <c>MakeGenericType</c>).</item>
/// </list>
/// When a watched condition later becomes true anywhere in the program (allocation, surviving <c>typeof</c>, custom
/// attribute metadata, <c>MakeGenericType</c>), only the methods that folded a branch on that condition are cleared
/// in-place and re-lowered inside the existing worklist/metadata fixed-point loop. Because each condition transitions
/// false -&gt; true at most once, convergence is monotone and zero-cost for methods that never fold on an unseen class.
/// </summary>
public sealed partial class ModuleCodeGen
{
    internal enum BranchGateKind
    {
        SubtreeConstructed,
        ExactConstructed,
        ReflectionVisible,
    }

    private sealed class BranchGateKeyComparer : IEqualityComparer<(BranchGateKind Kind, INamedTypeSymbol Type)>
    {
        public bool Equals((BranchGateKind Kind, INamedTypeSymbol Type) x, (BranchGateKind Kind, INamedTypeSymbol Type) y) =>
            x.Kind == y.Kind && SymbolEqualityComparer.Default.Equals(x.Type, y.Type);
        public int GetHashCode((BranchGateKind Kind, INamedTypeSymbol Type) obj) =>
            HashCode.Combine(obj.Kind, SymbolEqualityComparer.Default.GetHashCode(obj.Type));
    }

    private readonly Dictionary<(BranchGateKind Kind, INamedTypeSymbol Type), HashSet<IMethodSymbol>> _gatedBranchWatchers =
        new(new BranchGateKeyComparer());
    private readonly Dictionary<INamedTypeSymbol, List<(BranchGateKind Kind, INamedTypeSymbol Type)>> _gatedGenericDefWatchers =
        new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _relowerPending = new(SymbolEqualityComparer.Default);

    internal bool IsMethodTablesFinished => _methodTablesFinished;

    internal bool CanGateBranchesIn(IMethodSymbol? method) =>
        method is not null && !_methodTablesFinished && (Debug is null || Optimized)
        && !CoreLib.IsCoreLib(method) && !IsFrameworkAssemblySymbol(method) && !IsCanonDependentMethod(method)
        && _functions.ContainsKey(method);

    private bool TryNormalizeBranchGateClass(ITypeSymbol rawType, out INamedTypeSymbol normalized)
    {
        normalized = null!;
        if (IsCanonDependent(rawType) || rawType is not INamedTypeSymbol nt) return false;
        var mapped = TypeSubstitution.EraseTupleNames(CoreLib.TryMap(nt) ?? nt, Compilation);
        if (!TypeSubstitution.IsGenericContext(mapped)) mapped = mapped.OriginalDefinition;
        if (mapped is not { TypeKind: TypeKind.Class, IsStatic: false, SpecialType: SpecialType.None, IsAnonymousType: false, IsUnboundGenericType: false }
            || CoreLib.IsCoreLib(mapped) || !IsUserType(mapped) || IsLibraryException(mapped)
            || IsRuntimeCancellationSource(mapped) || IsRuntimeTaskSource(mapped) || IsRuntimeWaitHandleBase(mapped)
            || TypeSubstitution.IsOpen(mapped))
            return false;
        normalized = mapped;
        return true;
    }

    /// <summary>
    /// Returns true if the branch guarded by <paramref name="kind"/> on <paramref name="rawType"/> can be assumed
    /// false right now; records <paramref name="method"/> to be re-lowered if the condition later becomes true.
    /// </summary>
    internal bool TryFoldUnseenClassBranch(IMethodSymbol method, BranchGateKind kind, ITypeSymbol rawType)
    {
        if (!TryNormalizeBranchGateClass(rawType, out var c)) return false;
        if (IsBranchGateSatisfied(kind, c)) return false;
        var key = (kind, c);
        if (!_gatedBranchWatchers.TryGetValue(key, out var waiters))
            _gatedBranchWatchers[key] = waiters = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        waiters.Add(method);
        if (c.IsGenericType)
        {
            var def = c.OriginalDefinition;
            if (!_gatedGenericDefWatchers.TryGetValue(def, out var list))
                _gatedGenericDefWatchers[def] = list = [];
            list.Add(key);
        }
        return true;
    }

    private bool IsBranchGateSatisfied(BranchGateKind kind, INamedTypeSymbol c)
    {
        if (c.IsGenericType && _makeGenericDefinitions.Contains(c.OriginalDefinition)) return true;
        return kind switch
        {
            BranchGateKind.SubtreeConstructed => _constructedSubtreeClasses.Contains(c),
            BranchGateKind.ExactConstructed => _constructedExactClasses.Contains(c),
            BranchGateKind.ReflectionVisible => _constructedExactClasses.Contains(c) || _reflectionVisibleTypes.Contains(RealType(c)),
            _ => true,
        };
    }

    internal void TriggerBranchGate(BranchGateKind kind, INamedTypeSymbol rawType)
    {
        if (_methodTablesFinished || _gatedBranchWatchers.Count == 0) return;
        var mapped = TypeSubstitution.EraseTupleNames(CoreLib.TryMap(rawType) ?? rawType, Compilation);
        if (!TypeSubstitution.IsGenericContext(mapped)) mapped = mapped.OriginalDefinition;
        TriggerBranchGateKey((kind, mapped));
    }

    internal void TriggerBranchGateForGenericDef(INamedTypeSymbol definition)
    {
        if (_methodTablesFinished || _gatedGenericDefWatchers.Count == 0) return;
        var def = definition.OriginalDefinition;
        var mappedDef = (INamedTypeSymbol)(CoreLib.TryMap(def) ?? def).OriginalDefinition;
        if (_gatedGenericDefWatchers.Remove(def, out var keys1))
            foreach (var key in keys1) TriggerBranchGateKey(key);
        if (!SymbolEqualityComparer.Default.Equals(mappedDef, def) && _gatedGenericDefWatchers.Remove(mappedDef, out var keys2))
            foreach (var key in keys2) TriggerBranchGateKey(key);
    }

    private void TriggerBranchGateKey((BranchGateKind Kind, INamedTypeSymbol Type) key)
    {
        if (!_gatedBranchWatchers.Remove(key, out var waiters)) return;
        foreach (var method in waiters)
        {
            if (!_functions.ContainsKey(method) || !_relowerPending.Add(method)) continue;
            _pendingInstantiations.Enqueue(method);
        }
    }

    /// <summary>Clears a previously lowered body in-place when a watched branch gate became true and the method is being re-lowered.</summary>
    private void PrepareRelowerIfPending(IMethodSymbol method)
    {
        if (!_relowerPending.Remove(method)) return;
        if (_functions.TryGetValue(method, out var lowered) && Native.LLVMIsDeclaration(lowered.Fn) == 0)
            ClearFunctionBody(lowered.Fn);
    }

    private bool HasPendingBranchRelowers() => _pendingInstantiations.Count > 0;

    private static void ClearFunctionBody(LLVMValueRef fn)
    {
        var blocks = new List<LLVMBasicBlockRef>();
        for (var bb = Native.LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = Native.LLVMGetNextBasicBlock(bb))
            blocks.Add(bb);
        if (blocks.Count == 0) return;
        foreach (var bb in blocks)
            for (var inst = Native.LLVMGetFirstInstruction(bb); !inst.IsNull; inst = Native.LLVMGetNextInstruction(inst))
            {
                if (Native.LLVMGetFirstUse(inst) == 0) continue;
                var ty = Native.LLVMTypeOf(inst);
                if (Native.LLVMGetTypeKind(ty) is not (LLVMTypeKind.Void or LLVMTypeKind.Token or LLVMTypeKind.Label or LLVMTypeKind.Metadata))
                    Native.LLVMReplaceAllUsesWith(inst, Native.LLVMGetUndef(ty));
            }
        // Erase all instructions across every block before deleting any block so terminators,
        // PHIs, and token users drop all basic-block and token references first.
        bool progress;
        do
        {
            progress = false;
            for (var i = blocks.Count - 1; i >= 0; i--)
            {
                var inst = Native.LLVMGetLastInstruction(blocks[i]);
                while (!inst.IsNull)
                {
                    var prev = Native.LLVMGetPreviousInstruction(inst);
                    if (Native.LLVMGetFirstUse(inst) == 0)
                    {
                        Native.LLVMInstructionEraseFromParent(inst);
                        progress = true;
                    }
                    inst = prev;
                }
            }
        } while (progress);
        foreach (var bb in blocks)
            Native.LLVMDeleteBasicBlock(bb);
    }
}
