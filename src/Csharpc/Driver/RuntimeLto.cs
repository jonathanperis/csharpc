using System.Runtime.InteropServices;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Whole-program LTO with csrt: the runtime's bitcode is linked into the program module before the
/// optimization pipeline runs, then everything except <c>main</c> is internalized. With the
/// allocator visible, <c>new T()</c> becomes an inlined size-class fast path whose size class and
/// zeroing are constant-folded per call site — the same effect NativeAOT gets from its
/// hand-written allocation helpers, but derived by LLVM from portable C.
/// </summary>
public static class RuntimeLto
{
    /// <summary>Links several runtime bitcode files into one (cached by Toolchain).</summary>
    public static void Merge(IReadOnlyList<string> bitcodeFiles, string output)
    {
        using var context = new LlvmContext();
        using var module = new LlvmModule(context, "csrt");
        LinkFiles(module, context, bitcodeFiles);
        module.WriteBitcode(output);
    }

    /// <param name="exports">Symbols a host calls (docs/04-runtime.md, "Native hosting"): they stay external like main.</param>
    public static void LinkInto(LlvmModule module, LlvmContext context, IEnumerable<string> bitcodeFiles, IReadOnlyCollection<string>? exports = null)
    {
        LinkFiles(module, context, bitcodeFiles);
        Internalize(module, exports ?? []);
    }

    [ThreadStatic] private static string? s_diagnostic;

    [UnmanagedCallersOnly]
    private static void OnDiagnostic(nint info, nint context) => s_diagnostic = TakeMessage(LLVMGetDiagInfoDescription(info));

    private static unsafe void LinkFiles(LlvmModule module, LlvmContext context, IEnumerable<string> bitcodeFiles)
    {
        HashSet<nint>? existingDefs = null;
        foreach (var path in bitcodeFiles)
        {
            if (existingDefs is null)
            {
                existingDefs = new HashSet<nint>();
                for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                    if (LLVMIsDeclaration(fn) == 0) existingDefs.Add(fn.Handle);
            }
            if (LLVMCreateMemoryBufferWithContentsOfFile(path, out var buffer, out var message) != 0)
                throw new InvalidOperationException($"cannot read runtime bitcode '{path}': {TakeMessage(message)}");
            try
            {
                s_diagnostic = null;
                LLVMContextSetDiagnosticHandler(context.Ref, &OnDiagnostic, 0);
                var parsed = LLVMParseBitcodeInContext2(context.Ref, buffer, out var runtime);
                LLVMContextSetDiagnosticHandler(context.Ref, null, 0);
                if (parsed != 0)
                    throw new InvalidOperationException($"invalid runtime bitcode '{path}' ({s_diagnostic ?? "unreadable"}): libLLVM {Native.LlvmVersion.Major} could not read it. "
                        + "The C compiler that wrote it is probably newer than libLLVM (Apple clang, or a clang from another LLVM): "
                        + "set CSHARPC_CC (or --cc) to a clang from the same LLVM as libLLVM"
                        + (Native.LoadedLibraryPath is { } library ? $" ({library})" : "") + $", e.g. $(brew --prefix llvm@{Native.LlvmVersion.Major})/bin/clang.");
                var moduleTriple = Marshal.PtrToStringUTF8(LLVMGetTarget(module.Ref));
                var runtimeTriple = Marshal.PtrToStringUTF8(LLVMGetTarget(runtime));
                if (!string.IsNullOrEmpty(moduleTriple) && !string.IsNullOrEmpty(runtimeTriple)
                    && runtimeTriple != moduleTriple
                    && runtimeTriple.Replace("-unknown-", "-", StringComparison.Ordinal) == moduleTriple.Replace("-unknown-", "-", StringComparison.Ordinal))
                    LLVMSetTarget(runtime, moduleTriple);
                if (LLVMLinkModules2(module.Ref, runtime) != 0) // consumes `runtime`
                    throw new InvalidOperationException($"failed to link runtime bitcode '{path}'");
            }
            finally { LLVMDisposeMemoryBuffer(buffer); }
        }
        if (existingDefs is not null)
        {
            for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                if (LLVMIsDeclaration(fn) == 0 && !existingDefs.Contains(fn.Handle))
                    context.NoteNanGuardCandidate(fn);
        }
        AnnotateNurseryBarriers(module, context);
    }

    /// <summary>
    /// Restores <c>nounwind</c> and parameter-0 <c>nocapture</c> on the nursery write barriers after
    /// <c>LLVMLinkModules2</c>: linking <c>gc.c</c>'s definitions overwrites the pre-LTO declarations from
    /// <c>ModuleCodeGen.WriteBarriers</c>, and <c>gc.c</c> casts parameter 0 to <c>uintptr_t</c>, blocking
    /// LLVM's <c>FunctionAttrs</c> from re-inferring <c>nocapture</c>. Parameter 1 (<c>value</c>) of
    /// <c>csrt_gc_write</c> is stored into <c>*slot</c> and must never be marked <c>nocapture</c>.
    /// </summary>
    private static void AnnotateNurseryBarriers(LlvmModule module, LlvmContext context)
    {
        var nocaptureKind = LLVMGetEnumAttributeKindForName("nocapture", 9);
        var nounwindKind = LLVMGetEnumAttributeKindForName("nounwind", 8);
        foreach (var baseName in (ReadOnlySpan<string>)["csrt_gc_write", "csrt_gc_cards_dirty"])
        {
            foreach (var name in (ReadOnlySpan<string>)[baseName, "__csp_" + baseName])
            {
                var fn = module.GetFunction(name);
                if (fn.IsNull) continue;
                if (LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, nounwindKind).Handle == 0)
                    context.AddFunctionAttribute(fn, "nounwind");
                if (LLVMCountParams(fn) >= 1 && LLVMGetEnumAttributeAtIndex(fn, 1, nocaptureKind).Handle == 0)
                    context.AddAttributeAt(fn, 1, "nocapture");
            }
        }
    }

    /// <summary>Closed world: only the process entry point needs external linkage — and the runtime's
    /// libm gap fillers (win32.c), which the backend may still call as libcalls after optimization.</summary>
    private static void Internalize(LlvmModule module, IReadOnlyCollection<string> exports)
    {
        var exportSet = exports.Count == 0 ? null : new HashSet<string>(exports, StringComparer.Ordinal);
        for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (ShouldInternalize(fn) && NameOf(fn) is var name && name is not ("main" or "roundeven" or "roundevenf" or "__emutls_get_address") && (exportSet is null || !exportSet.Contains(name)))
                LLVMSetLinkage(fn, LLVMLinkage.Internal);
        for (var global = LLVMGetFirstGlobal(module.Ref); !global.IsNull; global = LLVMGetNextGlobal(global))
            if (ShouldInternalize(global) && NameOf(global) is var name && !name.StartsWith("llvm.", StringComparison.Ordinal) && (exportSet is null || !exportSet.Contains(name)))
                LLVMSetLinkage(global, LLVMLinkage.Internal);
    }

    // Weak definitions too: csrt's fallbacks for corelib exports (ADR 0008) are final once linked, and
    // must be internal for GlobalDCE to drop them when nothing calls them.
    private static bool ShouldInternalize(LLVMValueRef value) =>
        LLVMIsDeclaration(value) == 0 && LLVMGetLinkage(value) is LLVMLinkage.External or LLVMLinkage.WeakAny;

    private static string NameOf(LLVMValueRef value) =>
        Marshal.PtrToStringUTF8(LLVMGetValueName2(value, out var length), (int)length) ?? "";
}
