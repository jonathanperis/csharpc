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
    /// <param name="hiddenExports">Runtime helpers kept external+hidden so post-opt passes can insert calls to them across partitions.</param>
    /// <param name="markRuntime">Tag linked C runtime definitions with the <c>csrt.runtime</c> attribute so post-opt barrier insertion skips them.</param>
    public static void LinkInto(LlvmModule module, LlvmContext context, IEnumerable<string> bitcodeFiles,
        IReadOnlyCollection<string>? exports = null, IReadOnlyCollection<string>? hiddenExports = null, bool markRuntime = false)
    {
        LinkFiles(module, context, bitcodeFiles, markRuntime);
        Internalize(module, exports ?? [], hiddenExports ?? []);
    }

    [ThreadStatic] private static string? s_diagnostic;

    [UnmanagedCallersOnly]
    private static void OnDiagnostic(nint info, nint context) => s_diagnostic = TakeMessage(LLVMGetDiagInfoDescription(info));

    private static unsafe void LinkFiles(LlvmModule module, LlvmContext context, IEnumerable<string> bitcodeFiles, bool markRuntime = false)
    {
        var runtimeAttr = markRuntime ? LLVMCreateStringAttribute(context.Ref, "csrt.runtime", 12, "", 0) : default;
        foreach (var path in bitcodeFiles)
        {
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
                        + (Native.LoadedLibraryPath is { } library ? $" ({library})" : "") + ", e.g. $(brew --prefix llvm@18)/bin/clang.");
                var existingDefs = new HashSet<nint>();
                for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                    if (LLVMIsDeclaration(fn) == 0) existingDefs.Add(fn.Handle);
                if (LLVMLinkModules2(module.Ref, runtime) != 0) // consumes `runtime`
                    throw new InvalidOperationException($"failed to link runtime bitcode '{path}'");
                for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                    if (LLVMIsDeclaration(fn) == 0 && !existingDefs.Contains(fn.Handle))
                    {
                        context.NoteNanGuardCandidate(fn);
                        if (markRuntime) LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, runtimeAttr);
                    }
            }
            finally { LLVMDisposeMemoryBuffer(buffer); }
        }
    }

    /// <summary>Closed world: only the process entry point needs external linkage — and the runtime's
    /// libm gap fillers (win32.c), which the backend may still call as libcalls after optimization.</summary>
    private static void Internalize(LlvmModule module, IReadOnlyCollection<string> exports, IReadOnlyCollection<string> hiddenExports)
    {
        for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (!ShouldInternalize(fn)) continue;
            var name = NameOf(fn);
            if (name is "main" or "roundeven" or "roundevenf" || exports.Contains(name)) continue;
            if (hiddenExports.Contains(name))
            {
                LLVMSetLinkage(fn, LLVMLinkage.External);
                LLVMSetVisibility(fn, HiddenVisibility);
                continue;
            }
            LLVMSetLinkage(fn, LLVMLinkage.Internal);
        }
        for (var global = LLVMGetFirstGlobal(module.Ref); !global.IsNull; global = LLVMGetNextGlobal(global))
            if (ShouldInternalize(global) && !NameOf(global).StartsWith("llvm.", StringComparison.Ordinal))
                LLVMSetLinkage(global, LLVMLinkage.Internal);
    }

    // Weak definitions too: csrt's fallbacks for corelib exports (ADR 0008) are final once linked, and
    // must be internal for GlobalDCE to drop them when nothing calls them.
    private static bool ShouldInternalize(LLVMValueRef value) =>
        LLVMIsDeclaration(value) == 0 && LLVMGetLinkage(value) is LLVMLinkage.External or LLVMLinkage.WeakAny;

    private static string NameOf(LLVMValueRef value) =>
        Marshal.PtrToStringUTF8(LLVMGetValueName2(value, out var length), (int)length) ?? "";
}
