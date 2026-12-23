using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Corelib methods the C runtime calls back into (ADR 0008): a static corelib method marked
/// [RuntimeExport("csrt_symbol", "trigger_global")] gets an external wrapper named csrt_symbol, but
/// only once the program references the trigger (the runtime global or function whose code makes the
/// call, e.g. csrt_Boxed_Double_MT for boxed doubles' ToString). Programs that never box a double don't compile
/// or link the double formatter; the runtime's weak fallback definition satisfies the linker instead.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private List<(IMethodSymbol Method, string Symbol, string Trigger)>? _runtimeExports;
    private Dictionary<string, List<(IMethodSymbol Method, string Symbol, string Trigger)>>? _runtimeExportsByTrigger;
    /// <summary>
    /// "library!entry" triggers of native contracts a P/Invoke bound to: corelib methods that implement a .NET shim's entry point in C#
    /// ([RuntimeExport("SystemNative_Open", "libSystem.Native!SystemNative_Open")], corelib/IO/SystemNative.cs).
    /// </summary>
    private readonly HashSet<string> _requestedNativeContracts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool[]> _nativeContractParamSigned = new(StringComparer.Ordinal);

    /// <summary>Does the corelib implement this shim entry point (a [RuntimeExport] whose trigger is "library!entry")? Notes the request if so.</summary>
    private void EnsureRuntimeExports()
    {
        if (_runtimeExports is not null) return;
        _runtimeExports = CollectRuntimeExports();
        _runtimeExportsByTrigger = new(StringComparer.Ordinal);
        foreach (var entry in _runtimeExports)
        {
            if (!_runtimeExportsByTrigger.TryGetValue(entry.Trigger, out var list))
                _runtimeExportsByTrigger[entry.Trigger] = list = [];
            list.Add(entry);
        }
    }

    internal bool TryRequestNativeContract(string library, string entry, bool[]? paramSigned = null)
    {
        EnsureRuntimeExports();
        var trigger = library + "!" + entry;
        if (!_runtimeExportsByTrigger!.TryGetValue(trigger, out var matches)) return false;
        foreach (var (_, symbol, _) in matches)
            if (symbol == entry)
            {
                _requestedNativeContracts.Add(trigger);
                if (paramSigned is not null) _nativeContractParamSigned.TryAdd(symbol, paramSigned);
                return true;
            }
        return false;
    }
    private readonly HashSet<string> _emittedExports = [];

    private bool EmitRuntimeExports()
    {
        EnsureRuntimeExports();
        var emitted = false;
        foreach (var (method, symbol, trigger) in _runtimeExports!)
        {
            var referenced = _requestedNativeContracts.Contains(trigger)
                || (_globals.ContainsKey(trigger) && !_registrationOnlyGlobals.Contains(trigger)) || !Module.GetFunction(trigger).IsNull
                || (trigger.EndsWith("MTE", StringComparison.Ordinal) && !Native.LLVMGetNamedGlobal(Module.Ref, trigger).IsNull); // a class's method table
            if (!referenced || !_emittedExports.Add(symbol)) continue;
            // A native contract's symbol is already declared by the P/Invoke that binds to it (ModuleCodeGen.PInvoke): define that declaration.
            // When the corelib exports multiple arities for a shim symbol across .NET servicing releases (e.g. NetSecurityNative_AcquireAcceptorCred
            // in 11.0.0 vs 11.0.1+), pick the overload matching the P/Invoke's parameter count so the unused one is not lowered.
            var wrapper = Module.GetFunction(symbol);
            var selected = method;
            if (!wrapper.IsNull)
            {
                var declaredParamCount = (int)Native.LLVMCountParamTypes(Native.LLVMGlobalGetValueType(wrapper));
                if (selected.Parameters.Length != declaredParamCount)
                    foreach (var (candidate, candidateSymbol, candidateTrigger) in _runtimeExports)
                        if (candidateSymbol == symbol && candidateTrigger == trigger && candidate.Parameters.Length == declaredParamCount)
                        {
                            selected = candidate;
                            break;
                        }
            }
            var target = GetFunction(selected);
            if (wrapper.IsNull) wrapper = Module.AddFunction(symbol, target.Type);
            else Native.LLVMSetLinkage(wrapper, LLVMLinkage.Internal);
            Llvm.AddFunctionAttribute(wrapper, "uwtable", 2);
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(wrapper, "entry"));
            // The declaration's types are the P/Invoke's native signature, which may spell a C parameter or result differently from the
            // contract's C# (the framework declares the shim's `void CryptoNative_ErrClearError(void)` as returning ulong, a `void*` as
            // nint, an `int32_t` as bool): the same C ABI value, so the wrapper converts between integer widths and pointers, and a
            // result the C function does not have is 0.
            var wrapperType = Native.LLVMGlobalGetValueType(wrapper);
            var declaredParams = new LLVMTypeRef[Native.LLVMCountParamTypes(wrapperType)];
            if (declaredParams.Length > 0) Native.LLVMGetParamTypes(wrapperType, declaredParams);
            var targetParams = new LLVMTypeRef[Native.LLVMCountParamTypes(target.Type)];
            if (targetParams.Length > 0) Native.LLVMGetParamTypes(target.Type, targetParams);
            var declaredParamSigned = _nativeContractParamSigned.GetValueOrDefault(symbol);
            var args = Enumerable.Range(0, targetParams.Length)
                .Select(i => i < declaredParams.Length
                    ? Adapt(b, wrapper.Param((uint)i), targetParams[i],
                        signed: declaredParamSigned is not null && i < declaredParamSigned.Length
                            ? declaredParamSigned[i]
                            : HasEnumAttr(wrapper, (uint)i + 1, "signext")
                                || (!HasEnumAttr(wrapper, (uint)i + 1, "zeroext") && TypeMapper.IsSigned(selected.Parameters[i].Type)))
                    : LlvmContext.Null(targetParams[i])).ToArray();
            var result = b.Call(target.Type, target.Fn, args);
            var declaredReturn = Native.LLVMGetReturnType(wrapperType);
            if (declaredReturn.Kind == LLVMTypeKind.Void) b.RetVoid();
            else if (selected.ReturnsVoid) b.Ret(LlvmContext.Null(declaredReturn));
            else b.Ret(Adapt(b, result, declaredReturn, signed: TypeMapper.IsSigned(selected.ReturnType)));
            emitted = true;
        }
        return emitted;
    }

    private static bool HasEnumAttr(LLVMValueRef fn, uint index, string name)
    {
        var kind = Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length);
        return kind != 0 && Native.LLVMGetEnumAttributeAtIndex(fn, index, kind).Handle != 0;
    }

    // An integer of another width (preserving signedness when widening non-bool ints) or a pointer for an integer.
    private static LLVMValueRef Adapt(IrBuilder b, LLVMValueRef value, LLVMTypeRef to, bool signed)
    {
        var from = value.Type;
        if (from.Equals(to)) return value;
        return (from.Kind, to.Kind) switch
        {
            (LLVMTypeKind.Pointer, LLVMTypeKind.Integer) => b.Cast(LLVMOpcode.PtrToInt, value, to),
            (LLVMTypeKind.Integer, LLVMTypeKind.Pointer) => b.Cast(LLVMOpcode.IntToPtr, value, to),
            (LLVMTypeKind.Integer, LLVMTypeKind.Integer) when from.IntWidth > to.IntWidth => b.Cast(LLVMOpcode.Trunc, value, to),
            (LLVMTypeKind.Integer, LLVMTypeKind.Integer) when from.IntWidth < to.IntWidth =>
                b.Cast(signed && from.IntWidth > 1 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, to),
            (LLVMTypeKind.Integer, LLVMTypeKind.Integer) => value,
            _ => throw new InvalidOperationException($"a native contract's signature differs from its P/Invoke's beyond integer widths and pointers ({from.Kind} vs {to.Kind})"),
        };
    }

    private List<(IMethodSymbol, string, string)> CollectRuntimeExports()
    {
        var list = new List<(IMethodSymbol, string, string)>();
        void Add(IMethodSymbol method)
        {
            foreach (var attribute in method.GetAttributes())
                if (attribute.AttributeClass?.Name == "RuntimeExportAttribute"
                    && attribute.ConstructorArguments is [{ Value: string symbol }, { Value: string trigger }])
                    list.Add((method, symbol, trigger));
        }
        // A precompiled corelib (ADR 0015) indexed its exports when it was built.
        if (CoreLib.PrecompiledExports is { } exports)
        {
            foreach (var (typeName, methodName) in exports)
                foreach (var method in CoreLib.TypeNamed(typeName)?.GetMembers(methodName).OfType<IMethodSymbol>() ?? [])
                    Add(method);
            return list;
        }
        var ns = Compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(n => n.Name == CoreLib.Namespace);
        if (ns == null) return list;
        foreach (var type in ns.GetTypeMembers())
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                Add(method);
        return list;
    }
}
