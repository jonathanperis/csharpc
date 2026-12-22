using System.Text;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>Shared LLVM partition pruning and symbol-externalization helpers used by ParallelCodegen and ParallelOptimize.</summary>
internal static class PartitionHelpers
{
    internal const string Prefix = "__csp_";
    internal const LLVMLinkage AvailableExternally = (LLVMLinkage)1;

    internal static readonly LLVMValueRef[] s_emptyGlobals = [];

    /// <summary>
    /// Drops declarations with no IR uses, and converts remaining hidden thread_local declarations to
    /// default visibility. On ELF, LLVM's ELFAsmPrinter::doFinalization emits a .hidden directive for
    /// every declared hidden symbol even when backend lowering leaves zero relocations to it; for a
    /// thread_local global that produces a non-TLS undefined symbol which GNU ld.bfd rejects against
    /// the STT_TLS definition in partition 0 (#978). Non-TLS declarations keep hidden visibility for
    /// direct non-PLT/non-GOT codegen.
    /// </summary>
    internal static void DropUnusedDeclarations(LLVMModuleRef m)
    {
        List<LLVMValueRef> unused = [];
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
        {
            if (LLVMIsDeclaration(g) == 0 || IsLlvmGlobal(g)) continue;
            if (LLVMGetFirstUse(g) == 0) unused.Add(g);
            else if (LLVMIsThreadLocal(g) != 0 && LLVMGetVisibility(g) == HiddenVisibility)
                LLVMSetVisibility(g, DefaultVisibility);
        }
        foreach (var g in unused) LLVMDeleteGlobal(g);
        List<LLVMValueRef> fns = [];
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMIsDeclaration(fn) != 0 && LLVMGetIntrinsicID(fn) == 0 && LLVMGetFirstUse(fn) == 0) fns.Add(fn);
        foreach (var fn in fns) LLVMDeleteFunction(fn);
    }

    /// <summary>Adds every function and global variable a constant refers to (through expressions and aggregates, not other globals' initializers) to <paramref name="dest"/>.</summary>
    internal static void CollectGlobals(LLVMValueRef constant, HashSet<LLVMValueRef> dest, Dictionary<LLVMValueRef, LLVMValueRef[]> cache)
    {
        if (constant.IsNull) return;
        if (!LLVMIsAGlobalValue(constant).IsNull) { dest.Add(constant); return; }
        if (LLVMGetNumOperands(constant) == 0) return;
        foreach (var g in CollectGlobalsArray(constant, cache)) dest.Add(g);
    }

    private static LLVMValueRef[] CollectGlobalsArray(LLVMValueRef constant, Dictionary<LLVMValueRef, LLVMValueRef[]> cache)
    {
        if (cache.TryGetValue(constant, out var known)) return known;
        var operands = LLVMGetNumOperands(constant);
        List<LLVMValueRef>? found = null;
        for (var i = 0u; i < operands; i++)
        {
            var op = LLVMGetOperand(constant, i);
            if (op.IsNull || LLVMIsConstant(op) == 0) continue;
            if (!LLVMIsAGlobalValue(op).IsNull) { (found ??= []).Add(op); continue; }
            if (LLVMGetNumOperands(op) == 0) continue;
            var nested = CollectGlobalsArray(op, cache);
            if (nested.Length > 0) (found ??= []).AddRange(nested);
        }
        if (found is null) return cache[constant] = s_emptyGlobals;
        if (found.Count == 1) return cache[constant] = [found[0]];
        return cache[constant] = [.. new HashSet<LLVMValueRef>(found)];
    }

    internal static void MakeAvailableExternally(LLVMValueRef value)
    {
        LLVMSetComdat(value, 0);
        LLVMSetLinkage(value, AvailableExternally);
    }

    /// <summary>
    /// Promotes an internal or private definition to hidden external linkage so it binds across the
    /// program's partition objects without clashing with runtime or libc symbols. Names starting with
    /// '\x01' are verbatim assembler names and keep their exact text.
    /// </summary>
    internal static void Externalize(LLVMValueRef value, HashSet<LLVMValueRef> keepName, string anonPrefix, ref int anonymous)
    {
        if (LLVMIsDeclaration(value) != 0 || LLVMGetLinkage(value) is not (LLVMLinkage.Internal or LLVMLinkage.Private)) return;
        var name = TakeName(value);
        if (name.Length == 0) SetName(value, $"{anonPrefix}{anonymous++}");
        else if (!keepName.Contains(value) && name[0] != '\x01' && !name.StartsWith(Prefix, StringComparison.Ordinal)) SetName(value, Prefix + name);
        LLVMSetLinkage(value, LLVMLinkage.External);
        LLVMSetVisibility(value, HiddenVisibility);
    }

    internal static unsafe bool IsLlvmGlobal(LLVMValueRef global)
    {
        var ptr = LLVMGetValueName2(global, out var len);
        return ptr != 0 && len >= 5 && new ReadOnlySpan<byte>((void*)ptr, 5).SequenceEqual("llvm."u8);
    }

    internal static void SetName(LLVMValueRef value, string name) =>
        LLVMSetValueName2(value, name, (nuint)Encoding.UTF8.GetByteCount(name));
}
