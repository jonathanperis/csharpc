using System.Diagnostics;
using System.Text;
using System.Xml;
using Csharpc.CodeGen;
using Csharpc.Frontend;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csharpc.Driver;

/// <summary>
/// The csharpc pipeline (docs/02-architecture.md):
///
///   C# source ──Roslyn──▶ bound tree / IOperation ──Roslyn──▶ ControlFlowGraph ("MIR")
///             ──csharpc codegen──▶ LLVM IR ──LLVM opt──▶ object ──clang/ld──▶ native executable
/// </summary>
public sealed class Compiler(CompilerOptions options)
{
    private readonly Stopwatch _clock = new();

    public int Run()
    {
        _clock.Start();
        Csharpc.Llvm.Native.EnsureSupportedVersion(); // an LLVM outside 18-20 aborts inside LLVM; say so here
        // The target decides the corelib's per-OS code (CSHARPC_TARGET_*) before anything is parsed.
        var triple = options.Target ?? TargetMachine.HostTriple;
        var darwin = TargetMachine.IsDarwinTriple(triple);
        var windows = TargetMachine.IsWindowsTriple(triple);
        var wasm = TargetMachine.IsWasmTriple(triple);
        var browserWasm = triple == "browser-wasm";
        var android = TargetMachine.IsAndroidTriple(triple);
        if (android) options.Target = triple = TargetMachine.NormalizeAndroidTriple(triple);
        NativeTls.On = NativeTls.Enabled(windows, darwin, linux: !windows && !darwin && !wasm && !android);
        if (options.FrameworkNativePath is { } frameworkNative && !Directory.Exists(frameworkNative))
            return Fail($"--framework-native-path: directory '{frameworkNative}' not found");
        Toolchain.ValidateSysroot(options.Sysroot);
        foreach (var warning in options.Warnings)
            WriteDiagnostic($"csharpc: warning : {warning}", isError: false);
        NativeAotPack.FrameworkNativePath = options.FrameworkNativePath;
        // The CoreLib slice cut for the target's pointer size (wasm32: the 32-bit one, #382), before anything reads its map.
        UpstreamSlice.UseTarget(pointer32: wasm);
        if (UpstreamSlice.MissingSliceError is { } sliceError) return Fail(sliceError);
        // The 64-bit slice is cut from the build host's framework, whose Environment.NewLine is already a literal in the IL (StringBuilder.AppendLine,
        // TextWriter.WriteLine through it): a target whose newline differs would print the host's, silently (#430). wasm32's slice is
        // the 32-bit one, cut from the linux-arm runtime pack on every host, so its "\n" is wasm's.
        if (!wasm && windows != OperatingSystem.IsWindows())
            return Fail($"compiling for '{triple}' on a {(OperatingSystem.IsWindows() ? "Windows" : "non-Windows")} host is not supported by csharpc yet: "
                + "the framework code it compiles comes from this host, whose Environment.NewLine (\\r\\n on Windows, \\n elsewhere) is built into it; "
                + "build on a host of the target's OS family");
        // Before the corelib index or the framework index is read: they depend on which shadows are mapped.
        try
        {
            IlFirst.Configure(options.IlFirst);
        }
        catch (InvalidOperationException e) { return Fail(e.Message); }
        if (wasm && WasmTargetError(triple) is { } wasmError) return Fail(wasmError);
        if (wasm) options.Target = triple = NormalizeWasmTriple(triple); // clang's spelling (the runtime's bitcode)
        if (wasm && options.Sanitize is not null)
            return Fail($"--sanitize is not supported on WebAssembly (there is no sanitizer runtime for {triple})");
        if (wasm && options.Hardening == HardeningLevel.Max)
            return Fail("--hardening max is not supported on WebAssembly: the engine already enforces control-flow integrity (structured control flow, typed indirect calls, return addresses outside linear memory); use the default level");
        var windowsArm64 = windows && (triple.StartsWith("aarch64-", StringComparison.Ordinal) || triple.StartsWith("arm64-", StringComparison.Ordinal));
        if (windows && !windowsArm64 && !triple.StartsWith("x86_64-", StringComparison.Ordinal))
            return Fail($"target '{triple}': Windows on this architecture is not supported by csharpc yet (x86-64 and ARM64 only)");
        if (windows && (triple.EndsWith("-msvc", StringComparison.Ordinal) || triple.EndsWith("-windows", StringComparison.Ordinal)))
            return Fail($"target '{triple}': csharpc targets Windows through MinGW-w64 (x86_64-w64-windows-gnu or aarch64-w64-windows-gnu); the MSVC environment is not supported yet");
        if (windowsArm64 && options.Hardening == HardeningLevel.Max)
            return Fail("--hardening max is not supported on Windows ARM64: LLVM's speculative load hardening is incompatible with ARM64 SEH unwind directives");
        if (darwin && !(triple.StartsWith("arm64", StringComparison.Ordinal) || triple.StartsWith("aarch64", StringComparison.Ordinal)))
            return Fail($"target '{triple}': macOS on x86-64 is not supported by csharpc yet (Apple silicon / arm64 only)");
        if (darwin && options.Static)
            return Fail("--static is not supported on macOS: Apple does not support statically linked executables (libSystem is always linked dynamically)");
        if (android && !(triple.StartsWith("aarch64-", StringComparison.Ordinal) || triple.StartsWith("x86_64-", StringComparison.Ordinal)))
            return Fail($"target '{triple}': Android on this architecture is not supported by csharpc yet (aarch64 / arm64 and x86_64 only)");
        if (Pgo.Validate(options, triple, wasm) is { } pgoError) return Fail(pgoError);
        using var pgoUseScope = Pgo.PrepareUseProfile(options, out var effectivePgoUsePath, out var pgoPrepError);
        if (pgoPrepError is not null) return Fail(pgoPrepError);
        string[] coreLibDefines =
        [
            wasm ? "CSHARPC_TARGET_WASI" : windows ? "CSHARPC_TARGET_WINDOWS" : darwin ? "CSHARPC_TARGET_MACOS" : "CSHARPC_TARGET_LINUX",
            .. android ? ["CSHARPC_TARGET_ANDROID"] : Array.Empty<string>(),
            // The architecture (RuntimeInformation.ProcessArchitecture, the runtime identifier).
            wasm ? "CSHARPC_TARGET_WASM32" : triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal) ? "CSHARPC_TARGET_ARM64" : "CSHARPC_TARGET_X64",
        ];
        var prepared = PrepareInputs(triple, windows, wasm, coreLibDefines, out var exitCode);
        if (prepared is null) return exitCode;

        var actualOutput = ResolveActualOutputPath(options, windows, wasm);
        var capturedDiagnostics = new List<BuildCache.CachedDiagnostic>();
        string? buildCacheKey = null;
        if (BuildCache.IsEligible(options, darwin, wasm))
        {
            using var probeTarget = TargetMachine.Create(options.Target, options.OptLevel switch
            {
                0 => LLVMCodeGenOptLevel.None,
                1 => LLVMCodeGenOptLevel.Less,
                3 => LLVMCodeGenOptLevel.Aggressive,
                _ => LLVMCodeGenOptLevel.Default,
            }, options.Cpu, options.Features, options.OptimisticIsa);
            var probeToolchain = new Toolchain(options, probeTarget);
            var shimArchives = ShimArchives(prepared.LinkedShims, probeTarget.Triple);
            buildCacheKey = BuildCache.ComputeKey(new BuildCache.Inputs(
                options, probeTarget, probeToolchain, prepared.Settings, prepared.MainProgram, prepared.IlPaths,
                prepared.DirectPInvokeEntries, prepared.DirectPInvokeLists, prepared.NativeLibraries,
                prepared.NativeSystemLibraries, prepared.LinkerArgs, prepared.NativeLinkArguments,
                prepared.Descriptors, prepared.RdXmlFiles, prepared.LinkedShims, shimArchives,
                effectivePgoUsePath, actualOutput, darwin, windows, browserWasm));
            if (BuildCache.TryRestore(options.CacheDir!, buildCacheKey, actualOutput, options, windows, out var replayed))
            {
                foreach (var diag in replayed)
                {
                    if (diag.UseDiagnosticFormat) WriteDiagnostic(diag.Text, isError: false);
                    else Console.Error.WriteLine(diag.Text);
                }
                if (browserWasm && options.Emit == EmitKind.Exe)
                {
                    var mjsPath = Path.ChangeExtension(actualOutput, ".mjs");
                    BrowserWasmHost.WriteModule(mjsPath, Path.GetFileName(actualOutput));
                    if (options.Verbose) Console.Error.WriteLine($"csharpc: wrote {mjsPath}");
                }
                CopyNativeAssets(prepared.Settings.NativeAssets, actualOutput);
                Phase($"build cache hit ({buildCacheKey[..12]})");
                if (options.Verbose) Console.Error.WriteLine($"csharpc: wrote {actualOutput}");
                return 0;
            }
            Phase($"build cache miss ({buildCacheKey[..12]})");
        }

        Pgo.ConfigureLlvmOptions(effectivePgoUsePath, options.SampleProfile);
        var pgoProfile = Pgo.LoadProfile(options, options.Verbose ? m => Console.Error.WriteLine($"             {m}") : null);
        if (pgoProfile is not null)
            Phase($"load PGO profile ({pgoProfile.Format}, {pgoProfile.CountsBySymbol.Count} function(s))");
        var lowered = Lower(prepared, pgoProfile, capturedDiagnostics, out exitCode);
        if (lowered is null) return exitCode;
        using var llvm = lowered.Llvm;
        using var target = lowered.Target;
        using var module = lowered.Module;
        var hasCoroutines = lowered.HasCoroutines;
        var nativeExports = lowered.NativeExports;
        var hostEntrySymbols = lowered.HostEntrySymbols;
        var linkedShims = lowered.LinkedShims;
        var nativeLinkArguments = lowered.NativeLinkArguments;
        var nativeAssets = lowered.NativeAssets;
        var assemblyNames = lowered.AssemblyNames;
        var orderEntries = lowered.OrderEntries;
        var dgmlTypes = lowered.DgmlTypeMetadata;
        // Front-end and lowering state (Roslyn compilations, IL assemblies, ModuleCodeGen) is now out of scope
        // and disposed; collect before LLVM allocates its own peak (#667), when working set is significant.
        if (lowered.ReleaseMemory && Environment.WorkingSet >= MemoryBudget.BudgetBytes() / 3)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            MemoryBudget.ReturnFreedMemory();
            Phase("release front-end memory");
        }
        lowered = null;

        var deferVerify = options.OptLevel > 0 && options.Emit == EmitKind.Exe && !wasm && !ParallelOptimize.Disabled;
        if (!deferVerify)
        {
            if (!module.Verify(out var verifyError))
            {
                // The verifier's message first: dumping a whole program's IR can take gigabytes.
                var dump = Path.ChangeExtension(options.OutputPath, ".invalid.ll");
                var shown = verifyError is { Length: > 8000 } ? verifyError[..8000] + "\n(...)" : verifyError;
                Console.Error.WriteLine($"internal compiler error: csharpc produced invalid LLVM IR:\n{shown}");
                if (module.PrintToFile(dump)) Console.Error.WriteLine($"(the module is written to {dump})");
                return 70;
            }
            Phase("verify");
        }
        // A float read back from a local filled with integer bits: decided here, on the managed code alone (before the runtime's C
        // is linked in) and at every optimization level, not by what LLVM folds on this target (#551).
        var forwarded = NanFolding.ForwardLocalStores(module.Ref, target.DataLayout, forwardParameters: options.OptLevel > 0, candidateFunctions: llvm.FloatLoadFunctions);
        Phase($"forward {forwarded} local store(s) to float reads");

        // Whole-program LTO with the runtime (exe builds at -O1+): csrt's allocation fast path etc.
        // inline into user code. --no-runtime-lto links the runtime as ordinary objects instead.
        var toolchain = new Toolchain(options, target);
        Hardening.ApplyFunctionAttributes(module, llvm, options.Hardening, target); // generated functions only
        Hardening.ApplyModuleFlags(module, llvm, options.Hardening, target);
        // Sanitizer builds link the instrumented runtime as objects (no runtime LTO). WebAssembly always
        // links it in, at every optimization level and for every output kind: exceptions and GC roots
        // are lowered over the whole program (ExceptionLowering, RootSpilling). In ilc object-emission mode
        // (-o:app.o), runtime bitcode is linked in, while .NET native shims are linked downstream and reported below.
        var embedRuntimeInObj = options.IlcMode && options.Emit == EmitKind.Obj && !wasm;
        var runtimeLto = wasm || (options.RuntimeLto && options.Sanitize is null
            && ((options.Emit == EmitKind.Exe && options.OptLevel > 0) || embedRuntimeInObj));
        if (runtimeLto && !wasm && !toolchain.SupportsRuntimeLto)
        {
            var libMajor = Csharpc.Llvm.Native.LlvmVersion.Major;
            var ccDesc = toolchain.IsAppleClang ? "Apple clang" : $"C compiler LLVM {toolchain.CcLlvmMajorVersion}";
            if (options.Emit == EmitKind.Exe || toolchain.SupportsRelocatableLink)
            {
                runtimeLto = false;
                Phase($"skip runtime bitcode LTO ({ccDesc} incompatible with libLLVM {libMajor}; linking runtime objects)");
            }
            else
            {
                var reason = toolchain.IsAppleClang ? "Apple clang" : $"LLVM {toolchain.CcLlvmMajorVersion} (newer than csharpc's libLLVM {libMajor})";
                throw new InvalidOperationException(
                    $"cannot embed runtime bitcode into an object file when '{toolchain.Cc}' is {reason}; select an LLVM {libMajor} C compiler via --cc / CSHARPC_CC, " +
                    $"or link an executable/library directly instead of emitting a .o/.obj file");
            }
        }
        var combineRuntimeObjects = embedRuntimeInObj && !runtimeLto;
        if (combineRuntimeObjects && !toolchain.SupportsRelocatableLink)
            throw new InvalidOperationException(
                "cannot combine runtime objects into a COFF object file; omit --no-runtime-lto/--sanitize or link an executable/library directly instead");
        var wasmExnRef = wasm && Csharpc.Wasm.ExnRefLowering.IsEnabled;
        if (runtimeLto)
        {
            RuntimeLto.LinkInto(module, llvm, toolchain.RuntimeBitcode(target.Triple),
                [.. nativeExports.Select(e => e.Name).Concat(hostEntrySymbols).Concat(options.NativeLib != NativeLibKind.Static ? options.ExportDynamicSymbols : []).Concat(wasm ? JsInteropExports(module) : []).Distinct(StringComparer.Ordinal)]);
            if (wasmExnRef)
            {
                Csharpc.Wasm.ExnRefLowering.PrepareForOpt(module, llvm);
                if (VerifyOrDump(module, "after exnref preparation") is { } prepCode) return prepCode;
            }
            else if (wasm)
            {
                Csharpc.Wasm.ExceptionLowering.StripUnneededEhRecords(module.Ref);
                Csharpc.Wasm.TraceShadowStack.Run(module, llvm);
            }
            Phase("link runtime bitcode (LTO)");
        }
        if (android)
        {
            var tlsCount = EmulatedTlsLowering.Run(module, llvm, target);
            if (tlsCount > 0)
            {
                if (VerifyOrDump(module, "after Android emulated TLS lowering") is { } tlsCode) return tlsCode;
                Phase($"lower {tlsCount} thread-local global(s) to emulated TLS (Android)");
            }
        }
        if (runtimeLto && (wasm || options.OptLevel == 0))
            // Everything but main is internal now: drop the runtime code this program never reaches
            // before the (much more expensive) optimization pipeline sees it. Skip when pre-opt
            // mergefunc,constmerge,globaldce runs immediately after on -O1+ non-wasm builds.
            module.RunPasses("globaldce", target);
        if (options.NativeLib != NativeLibKind.Static && options.ExportDynamicSymbols.Count > 0)
        {
            // Promote matching definitions (including HIDDEN [UnmanagedCallersOnly] exports and runtime bitcode symbols)
            // to default visibility so the linker's version script / export table publishes them.
            foreach (var sym in options.ExportDynamicSymbols)
            {
                var fn = module.GetFunction(sym);
                if (!fn.IsNull && Native.LLVMIsDeclaration(fn) == 0)
                    Native.LLVMSetVisibility(fn, Native.DefaultVisibility);
                var global = Native.LLVMGetNamedGlobal(module.Ref, sym);
                if (!global.IsNull && Native.LLVMIsDeclaration(global) == 0)
                    Native.LLVMSetVisibility(global, Native.DefaultVisibility);
            }
        }
        if (wasm && !wasmExnRef)
        {
            if (options.OptLevel > 0) Csharpc.Wasm.ExceptionLowering.PruneDeadThrows(module, target);
            Csharpc.Wasm.ExceptionLowering.Run(module, llvm);
            if (VerifyOrDump(module, "after exception lowering") is { } code) return code;
            Phase("lower exceptions to explicit propagation (wasm)");
        }

        var deferCoroutines = options.OptLevel == 0 && hasCoroutines && options.Emit == EmitKind.Exe && !wasm && !options.Debug;
        if (options.OptLevel == 0 && hasCoroutines && !deferCoroutines)
        {
            // async methods / iterators are LLVM coroutines: CoroSplit must run even at -O0. Only the coroutine passes of LLVM's O0
            // pipeline (buildO0DefaultPipeline), not its always-inliner: -O0 inlines nothing in a program without coroutines either, and
            // on csharpc compiling itself inlining every [AggressiveInlining] method took 4.8 GB on top of the module and grew it by
            // a third, which the backend then paid for again (the -O0 self-compile peaked at 14.7 GB on a 16 GB runner).
            module.RunPasses("coro-early,cgscc(coro-split),coro-cleanup,globaldce", target);
            Phase("coroutine lowering");
        }
        if (options.OptLevel == 0 && !NanFolding.NegativeDefaultFor(target.Triple))
        {
            // Arm64: x * -y stays FNEG then FMUL, as under RyuJIT, not FNMUL, which negates the product's NaN (#538).
            var kept = NanFolding.KeepNegationBeforeProduct(module.Ref);
            Phase($"keep {kept} negation(s) before their product (Arm64)");
            // Arm64: llvm.maximum/minimum stay FMAX/FMIN instructions instead of SelectionDAG's -O1 folder on Darwin, which picks the second NaN (#634).
            var minMax = NanFolding.KeepMinMaxOrder(module.Ref);
            Phase($"keep {minMax} min/max NaN order(s) (Arm64)");
        }
        var effectiveOrderEntries = orderEntries.Count > 0 ? orderEntries
            : pgoProfile is { HotSymbolsOrdered.Count: > 0 } && !wasm && options.Emit == EmitKind.Exe && options.NativeLib != NativeLibKind.Static && toolchain.SupportsSymbolOrdering
                ? pgoProfile.HotSymbolsOrdered
                : [];
        var orderedSymbols = effectiveOrderEntries.Count > 0
            ? SymbolOrder.ResolveAndPrepare(module, target, effectiveOrderEntries, assemblyNames)
            : [];
        var sectionPerFunction = orderedSymbols.Count > 0 && !darwin && !windows && !wasm;
        var output = options.OutputPath;
        var tempDir = options.Emit == EmitKind.Exe || combineRuntimeObjects ? Directory.CreateTempSubdirectory("csharpc-").FullName : null;
        try
        {
            List<string>? prebuiltObjects = null, prebuiltWeakImports = null;
            List<string>? cachedSingleObjects = null;
            string? singleModuleCacheKey = null;
            var canSingleModuleCache = options.Emit == EmitKind.Exe && !options.Debug && !wasm && options.CacheDir is not null;
            byte[]? pgoCacheFingerprint = options.CacheDir is not null && (options.PgoUseProfile ?? options.SampleProfile) is { } pgoProfPath
                ? Pgo.ComputeCacheFingerprint(pgoProfPath, pgoProfile)
                : null;
            if (options.OptLevel > 0)
            {
                if (options.PgoGenerate && options.PgoGenOutputPath is { Length: > 0 } pgoOutPath)
                    Pgo.InjectProfileFilenameGlobal(module, llvm, pgoOutPath, windows);
                // Escape analysis (#457): not on WebAssembly (its GC roots are spilled by RootSpilling, after this point).
                // Safe under --gc-nursery (csrt_gc_write / csrt_gc_cards_dirty mark param 0 nocapture, and
                // NurseryBarrierElision drops barriers on promoted allocas afterwards) and under --gc-concurrent
                // (value barriers log only the stored value, and csrt_gc_log_range does not mark its address nocapture).
                var heapToStack = options.StackAllocation && !wasm;
                var gcConcurrent = options.GcConcurrent && !options.GcNursery && !wasm;
                var gcNursery = options.GcNursery;
                var pipeline = options.SizeLevel switch { 1 => "default<Os>", 2 => "default<Oz>", _ => $"default<O{options.OptLevel}>" };
                var optPipeline = Pgo.BuildPipeline(pipeline, options.PgoGenerate, options.PgoUseProfile is not null, options.SampleProfile is not null);
                if (options.SizeLevel > 0) Optimizations.MarkOptimizeForSize(module, llvm, minimize: options.SizeLevel == 2);
                if (hasCoroutines) Optimizations.KeepStackAddressAggregatesOutOfInliner(module, llvm);
                // Operations the optimizer may fold to a NaN keep the target's NaN rules (#538).
                NanFolding.SetTarget(target.Triple);
                var guardedNaNs = NanFolding.Guard(module.Ref, llvm.NanGuardFunctions, llvm.FloatLoadFunctions);
                Phase($"guard {guardedNaNs} floating-point operation(s) against NaN folding");
                module.RunPasses("mergefunc,constmerge,globaldce", target);
                Phase("merge identical functions and constants (pre-opt)");
                // The type data's function pointers stay out of the inliner's call graph (TypeDataDetach).
                var detached = TypeDataDetach.Detach(module, llvm);
                // Large executables: optimization and the backend run per partition, on several threads
                // (not wasm: its passes need the whole program).
                if (options.Emit == EmitKind.Exe && !wasm)
                {
                    prebuiltWeakImports = WeakImports(module);
                    var prebuiltObjectBase = Path.Combine(tempDir!, "program");
                    try
                    {
                        prebuiltObjects = ParallelOptimize.TryRun(module, detached, pipeline, target, prebuiltObjectBase,
                            options.Verbose ? m => Console.Error.WriteLine($"             {m}") : null, heapToStack, gcConcurrent, gcNursery,
                            options.CacheDir, options.OptLevel, options.SizeLevel, options.Sanitize,
                            pgoGenerate: options.PgoGenerate, pgoUse: options.PgoUseProfile is not null, sampleProfile: options.SampleProfile is not null, pgoProfile: pgoProfile,
                            extraFingerprint: pgoCacheFingerprint, outputPath: options.OutputPath);
                    }
                    catch (ParallelOptimize.IrVerificationException ex)
                    {
                        var shown = ex.Error is { Length: > 8000 } ? ex.Error[..8000] + "\n(...)" : ex.Error;
                        Console.Error.WriteLine($"internal compiler error: csharpc produced invalid LLVM IR:\n{shown}");
                        if (ex.DumpPath is not null) Console.Error.WriteLine($"(the module is written to {ex.DumpPath})");
                        return 70;
                    }
                }
                if (prebuiltObjects is null)
                {
                    if (deferVerify)
                    {
                        if (!module.Verify(out var verifyError))
                        {
                            var dump = Path.ChangeExtension(options.OutputPath, ".invalid.ll");
                            var shown = verifyError is { Length: > 8000 } ? verifyError[..8000] + "\n(...)" : verifyError;
                            Console.Error.WriteLine($"internal compiler error: csharpc produced invalid LLVM IR:\n{shown}");
                            if (module.PrintToFile(dump)) Console.Error.WriteLine($"(the module is written to {dump})");
                            return 70;
                        }
                        Phase("verify");
                    }
                    if (canSingleModuleCache)
                    {
                        prebuiltWeakImports ??= WeakImports(module);
                        singleModuleCacheKey = ObjectCache.ComputeKey(module.Ref, target, optPipeline, options.OptLevel, options.SizeLevel,
                            isHot: true, heapToStack, gcConcurrent, gcNursery, deferCoroutines: false,
                            sectionPerFunction, emitAddrsig: sectionPerFunction, sectionPerGlobal: false, options.Sanitize,
                            detached.Names(), extraFingerprint: pgoCacheFingerprint);
                        cachedSingleObjects = ObjectCache.TryLoadSet(options.CacheDir!, singleModuleCacheKey, Path.Combine(tempDir!, "program"));
                        if (cachedSingleObjects is not null)
                            Phase($"cache hit ({singleModuleCacheKey[..12]}), skipped optimize and codegen ({cachedSingleObjects.Count} object(s))");
                    }
                    if (cachedSingleObjects is null)
                    {
                        Csharpc.CodeGen.ClassInitElision.Run(module.Ref, target, interprocedural: false);
                        var stackAllocation = heapToStack && Csharpc.CodeGen.HeapToStack.Prepare(module.Ref);
                        var rceCloned = options.OptLevel >= 2 && options.SizeLevel == 0
                            ? Csharpc.CodeGen.RangeCheckCloning.Run(module.Ref, target) : 0;
                        if (options.OptLevel >= 2 && options.SizeLevel == 0)
                        {
                            var promoted = new HashSet<LLVMValueRef>();
                            Csharpc.CodeGen.RangeCheckCloning.FoldEvenDivByTwo(module.Ref, target, promoted);
                            Csharpc.CodeGen.RangeCheckCloning.DisableAArch64FDivOrderedLoopVectorization(module.Ref, target, promoted);
                        }
                        module.RunPasses(optPipeline, target);
                        if (options.OptLevel >= 2 && options.SizeLevel == 0)
                            Csharpc.CodeGen.SelfRecursionOpt.Run(module.Ref, target);
                        var onStack = stackAllocation ? Csharpc.CodeGen.HeapToStack.Run(module.Ref, target) : 0;
                        if (gcConcurrent) Csharpc.CodeGen.ConcurrentBarrierElision.Run(module.Ref, target);
                        if (gcNursery) Csharpc.CodeGen.NurseryBarrierElision.Run(module.Ref, target);
                        TypeDataDetach.Reattach(module, detached, target);
                        var cctorElided = Csharpc.CodeGen.ClassInitElision.Run(module.Ref, target, interprocedural: true);
                        module.RunPasses("mergefunc,constmerge,globaldce", target);
                        Phase($"optimize ({optPipeline}){(rceCloned > 0 ? $", {rceCloned} loop(s) cloned" : "")}{(stackAllocation ? $", {onStack} allocation(s) on the stack" : "")}{(cctorElided > 0 ? $", {cctorElided} cctor check(s) elided" : "")}");
                    }
                }
                else Phase($"optimize ({optPipeline}) and codegen, {prebuiltObjects.Count} partitions");
            }
            else if (canSingleModuleCache)
            {
                prebuiltWeakImports = WeakImports(module);
                singleModuleCacheKey = ObjectCache.ComputeKey(module.Ref, target, "O0", options.OptLevel, options.SizeLevel,
                    isHot: false, heapToStack: false, gcConcurrent: false, gcNursery: false, deferCoroutines,
                    sectionPerFunction, emitAddrsig: sectionPerFunction, sectionPerGlobal: false, options.Sanitize,
                    extraFingerprint: pgoCacheFingerprint);
                cachedSingleObjects = ObjectCache.TryLoadSet(options.CacheDir!, singleModuleCacheKey, Path.Combine(tempDir!, "program"));
                if (cachedSingleObjects is not null)
                    Phase($"cache hit ({singleModuleCacheKey[..12]}), skipped codegen ({cachedSingleObjects.Count} object(s))");
            }
            if (prebuiltObjects is null && cachedSingleObjects is null)
            {
                NanFolding.LowerConstantDivisorFRem(module.Ref);
                if (options.OptLevel > 0 && !wasm)
                    Csharpc.CodeGen.HeapToStack.FoldNegativeOffsetGeps(module.Ref, target);
            }

            if (wasm)
            {
                if (wasmExnRef)
                {
                    Csharpc.Wasm.ExnRefLowering.Run(module, llvm);
                    if (VerifyOrDump(module, "after exnref exception lowering") is { } ehCode) return ehCode;
                    Phase("lower exceptions to Wasm exnref try_table (wasm)");
                }
                Csharpc.Wasm.RootSpilling.Run(module, llvm);
                if (VerifyOrDump(module, "after GC root spilling") is { } code) return code;
                // wasi-libc's start code calls main(argc, argv) under this name (clang renames it the same way).
                // Reactor modules (--nativelib on wasm32) have no main.
                if (module.GetFunction("main") is { IsNull: false } mainFn) mainFn.SetName("__main_argc_argv");
                Phase("spill GC roots to the stack (wasm)");
            }

            if (Path.GetDirectoryName(Path.GetFullPath(output)) is { } outDir) Directory.CreateDirectory(outDir);
            // The exports file (ILC's --exportsfile): the exports with default visibility, when they are to be exported dynamically
            // (--export-unmanaged-entrypoints, as NativeAOT's targets pass for NativeLib=Shared); a shared library always links
            // with one, so that nothing but its exports is in its dynamic symbol table.
            var explicitDynamicExports = options.NativeLib != NativeLibKind.Static ? options.ExportDynamicSymbols : [];
            var exportDynamic = options.ExportUnmanagedEntryPoints ?? (options.NativeLib == NativeLibKind.Shared && options.ExportsFile is null);
            var exportsFile = options.ExportsFile ?? (!wasm && (options.NativeLib == NativeLibKind.Shared || options.ExportUnmanagedEntryPoints == true || explicitDynamicExports.Count > 0 || (darwin && (nativeExports.Count > 0 || hostEntrySymbols.Count > 0))) && options.Emit == EmitKind.Exe
                ? Path.Combine(tempDir!, windows ? "program.def" : "program.exports") : null);
            var dynamicExports = (exportDynamic ? nativeExports.Where(e => !e.Hidden).Select(e => e.Name) : [])
                .Concat(options.NativeLib == NativeLibKind.Shared ? hostEntrySymbols : [])
                .Concat(explicitDynamicExports)
                .Concat(wasm ? JsInteropExports(module) : [])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (exportsFile is not null)
                // (A shared library's __managed__Main is exported too, as NativeAOT's targets add it for CustomNativeMain.)
                toolchain.WriteExportsFile(exportsFile, dynamicExports, options.ExportDynamicDataSymbols);
            // The link uses the exports file only when something is exported: NativeAOT's targets pass an ExportsFile for every
            // PublishAot project, and an executable without exports needs none (on wasm, exports pass via --export= linker flags;
            // on Linux/Windows an executable without dynamic exports needs no --export-dynamic).
            var exports = nativeExports.Count > 0 || hostEntrySymbols.Count > 0 || explicitDynamicExports.Count > 0 || options.NativeLib != NativeLibKind.None || (wasm && dynamicExports.Count > 0);
            var linkExportsFile = wasm || (options.NativeLib != NativeLibKind.Shared && dynamicExports.Count == 0 && !darwin) ? null : exportsFile;
            var hosting = !exports ? null
                : new NativeLinkOptions(options.NativeLib == NativeLibKind.Shared,
                    [.. nativeExports.Select(e => e.Name).Concat(hostEntrySymbols).Concat(explicitDynamicExports).Distinct(StringComparer.Ordinal)],
                    linkExportsFile,
                    WasmExports: wasm ? dynamicExports : null);
            switch (options.Emit)
            {
                case EmitKind.LlvmIr:
                    if (!module.PrintToFile(output)) throw new IOException($"failed to write LLVM IR to '{output}'");
                    break;
                case EmitKind.LlvmBc: module.WriteBitcode(output); break;
                case EmitKind.Asm: target.Emit(module, output, LLVMCodeGenFileType.Assembly); break;
                case EmitKind.Obj:
                    if (combineRuntimeObjects)
                    {
                        var programObj = Path.Combine(tempDir!, "program.o");
                        target.Emit(module, programObj, LLVMCodeGenFileType.Object);
                        toolchain.CombineObjects(target.Triple, [programObj], output);
                    }
                    else
                    {
                        target.Emit(module, output, LLVMCodeGenFileType.Object);
                    }
                    var objLinkInputs = toolchain.ObjectLinkRequirements(target.Triple, ShimArchives(linkedShims, target.Triple), nativeLinkArguments, runtimeEmbedded: runtimeLto || combineRuntimeObjects);
                    if (objLinkInputs.Count > 0)
                    {
                        var note = $"csharpc: note: native link also requires: {string.Join(' ', objLinkInputs)}";
                        capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(note, UseDiagnosticFormat: false));
                        Console.Error.WriteLine(note);
                    }
                    break;
                case EmitKind.Exe:
                    var obj = Path.Combine(tempDir!, "program.o");
                    List<string> objects = [];
                    try
                    {
                        if (prebuiltObjects is not null)
                        {
                            objects = prebuiltObjects;
                            if (options.NativeLib == NativeLibKind.Static)
                                toolchain.Archive(target.Triple, objects, output, runtimeLto, [.. ShimArchives(linkedShims, target.Triple), .. nativeLinkArguments],
                                    note => { capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(note, UseDiagnosticFormat: false)); Console.Error.WriteLine(note); });
                            else if (options.BoltProfile is { } boltProf1)
                            {
                                var preBolt = Path.Combine(tempDir!, "program.prebolt");
                                toolchain.Link(target.Triple, objects, preBolt, runtimeLinkedIn: runtimeLto, prebuiltWeakImports!, ShimArchives(linkedShims, target.Triple), nativeLinkArguments, hosting, orderedSymbols, tempDir, pgoGenerate: options.PgoGenerate, emitRelocs: true);
                                Pgo.RunBolt(toolchain, preBolt, output, boltProf1, options.Verbose ? m => Console.Error.WriteLine($"             {m}") : null);
                            }
                            else toolchain.Link(target.Triple, objects, output, runtimeLinkedIn: runtimeLto, prebuiltWeakImports!, ShimArchives(linkedShims, target.Triple), nativeLinkArguments, hosting, orderedSymbols, tempDir, pgoGenerate: options.PgoGenerate);
                            Phase("link");
                            break;
                        }
                        var weakImports = prebuiltWeakImports ?? WeakImports(module);
                        if (cachedSingleObjects is not null)
                        {
                            objects = cachedSingleObjects;
                        }
                        else
                        {
                            if (!darwin && !windows && !wasm && pgoProfile is not null)
                                Pgo.ApplyHotColdSections(module.Ref, pgoProfile, isElf: true);
                            // Large programs: the backend runs on several threads, one object per partition
                            // (not with -g: one compile unit per program keeps the DWARF as gdb/lldb expect it). WebAssembly too: its
                            // whole-program passes ran above, and one object for a closed world of reflection-based serializers took
                            // the backend past 5 GB at -O0 (325_json_types, #590), where the partitions run in a memory budget.
                            var parallel = !options.Debug
                                ? ParallelCodegen.TryEmit(module, target, Path.Combine(tempDir!, "program"), options.Verbose ? m => Console.Error.WriteLine($"             {m}") : null, lowerCoroutines: deferCoroutines, sectionPerFunction: sectionPerFunction)
                                : null;
                            if (parallel is not null) objects = parallel;
                            else
                            {
                                if (deferCoroutines)
                                {
                                    module.RunPasses("coro-early,cgscc(coro-split),coro-cleanup,globaldce", target);
                                    if (!NanFolding.NegativeDefaultFor(target.Triple))
                                    {
                                        NanFolding.KeepNegationBeforeProduct(module.Ref);
                                        NanFolding.KeepMinMaxOrder(module.Ref);
                                    }
                                    Phase("coroutine lowering");
                                }
                                if (sectionPerFunction)
                                {
                                    ParallelOptimize.EmitAddrsig(module.Ref);
                                    ParallelOptimize.SectionPerFunction(module.Ref);
                                }
                                objects = [obj];
                                target.Emit(module, obj, LLVMCodeGenFileType.Object);
                            }
                            if (singleModuleCacheKey is not null)
                                ObjectCache.StoreSet(options.CacheDir!, singleModuleCacheKey, objects);
                            Phase(objects.Count > 1 ? $"codegen (LLVM backend, {objects.Count} partitions)" : "codegen (LLVM backend)");
                        }
                        if (options.NativeLib == NativeLibKind.Static)
                            toolchain.Archive(target.Triple, objects, output, runtimeLto, [.. ShimArchives(linkedShims, target.Triple), .. nativeLinkArguments],
                                note => { capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(note, UseDiagnosticFormat: false)); Console.Error.WriteLine(note); });
                        else if (options.BoltProfile is { } boltProf2)
                        {
                            var preBolt = Path.Combine(tempDir!, "program.prebolt");
                            toolchain.Link(target.Triple, objects, preBolt, runtimeLinkedIn: runtimeLto, weakImports, ShimArchives(linkedShims, target.Triple), nativeLinkArguments, hosting, orderedSymbols, tempDir, pgoGenerate: options.PgoGenerate, emitRelocs: true);
                            Pgo.RunBolt(toolchain, preBolt, output, boltProf2, options.Verbose ? m => Console.Error.WriteLine($"             {m}") : null);
                        }
                        else toolchain.Link(target.Triple, objects, output, runtimeLinkedIn: runtimeLto, weakImports, ShimArchives(linkedShims, target.Triple), nativeLinkArguments, hosting, orderedSymbols, tempDir, pgoGenerate: options.PgoGenerate);
                        if (browserWasm)
                        {
                            var wasmPath = Path.GetExtension(output).Length == 0 ? output + ".wasm" : output;
                            var mjsPath = Path.ChangeExtension(wasmPath, ".mjs");
                            BrowserWasmHost.WriteModule(mjsPath, Path.GetFileName(wasmPath));
                            if (options.Verbose) Console.Error.WriteLine($"csharpc: wrote {mjsPath}");
                        }
                        Phase("link");
                    }
                    finally
                    {
                        if (Environment.GetEnvironmentVariable("CSHARPC_KEEP_OBJ") is { Length: > 0 } keep)
                            for (var i = 0; i < objects.Count; i++)
                                if (File.Exists(objects[i]))
                                    File.Move(objects[i], objects.Count == 1 ? keep : $"{keep}.{i}", overwrite: true);
                    }
                    break;
            }
        }
        finally
        {
            if (tempDir is not null)
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        if (options.Emit != EmitKind.Exe) Phase("emit");
        // The packages' native libraries for the target (NuGet's runtimes/<rid>/native) go next to the executable, where
        // P/Invoke probing looks first (csrt_pinvoke_load_library), as `dotnet publish` places them for the host.
        CopyNativeAssets(nativeAssets, actualOutput);
        foreach (var dgmlPath in new[] { options.DgmlLogPath, options.ScanDgmlLogPath }.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            WriteDgmlLog(dgmlPath, dgmlTypes);
            if (options.Verbose) Console.Error.WriteLine($"csharpc: wrote {dgmlPath}");
        }
        if (buildCacheKey is not null)
            BuildCache.Store(options.CacheDir!, buildCacheKey, actualOutput, options, windows, capturedDiagnostics);
        if (options.Verbose) Console.Error.WriteLine($"csharpc: wrote {actualOutput}");
        return 0;
    }

    private static string ResolveActualOutputPath(CompilerOptions options, bool windows, bool wasm)
    {
        var output = options.OutputPath;
        if (options.Emit == EmitKind.Exe && wasm && Path.GetExtension(output).Length == 0) return output + ".wasm";
        if (options.Emit == EmitKind.Exe && windows && options.NativeLib != NativeLibKind.Shared && Path.GetExtension(output).Length == 0) return output + ".exe";
        return output;
    }

    private void CopyNativeAssets(IReadOnlyList<string> nativeAssets, string output)
    {
        if (options.Emit != EmitKind.Exe || nativeAssets.Count == 0 || Path.GetDirectoryName(Path.GetFullPath(output)) is not { } assetDirectory)
            return;
        foreach (var asset in nativeAssets.Where(a => !IsStaticArchive(a)))
        {
            Directory.CreateDirectory(assetDirectory);
            var destination = Path.Combine(assetDirectory, Path.GetFileName(asset));
            if (!string.Equals(Path.GetFullPath(asset), destination, StringComparison.Ordinal)) File.Copy(asset, destination, overwrite: true);
            if (options.Verbose) Console.Error.WriteLine($"csharpc: native asset {destination}");
        }
    }

    private static void WriteDgmlLog(string path, IReadOnlyList<(string Assembly, string TypeName)> types)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var textWriter = new StreamWriter(stream, new UTF8Encoding(false));
        using var xml = XmlWriter.Create(textWriter, new XmlWriterSettings { Indent = true, IndentChars = " ", Encoding = new UTF8Encoding(false) });
        xml.WriteStartDocument();
        xml.WriteStartElement("DirectedGraph", "http://schemas.microsoft.com/vs/2009/dgml");
        xml.WriteStartElement("Nodes");
        for (var i = 0; i < types.Count; i++)
        {
            var (asm, typeName) = types[i];
            xml.WriteStartElement("Node");
            xml.WriteAttributeString("Id", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            xml.WriteAttributeString("Label", $"Type metadata: [{asm}]{typeName}");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteStartElement("Links");
        xml.WriteEndElement();
        xml.WriteStartElement("Properties");
        foreach (var prop in new[] { "Label", "Reason" })
        {
            xml.WriteStartElement("Property");
            xml.WriteAttributeString("Id", prop);
            xml.WriteAttributeString("Label", prop);
            xml.WriteAttributeString("DataType", "String");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }

    private sealed record LoweredProgram(
        LlvmContext Llvm,
        TargetMachine Target,
        LlvmModule Module,
        bool HasCoroutines,
        List<(string Name, bool Hidden)> NativeExports,
        List<string> HostEntrySymbols,
        SortedSet<string> LinkedShims,
        string[] NativeLinkArguments,
        string[] NativeAssets,
        bool ReleaseMemory,
        IReadOnlyList<string> OrderEntries,
        string[] AssemblyNames,
        IReadOnlyList<(string Assembly, string TypeName)> DgmlTypeMetadata);

    private sealed record PreparedInputs(
        FrontendSettings Settings,
        IlProgram? MainProgram,
        List<string> IlPaths,
        SortedSet<string> LinkedShims,
        List<string> DirectPInvokeEntries,
        List<string> DirectPInvokeLists,
        List<string> NativeLibraries,
        List<string> NativeSystemLibraries,
        List<string> LinkerArgs,
        HashSet<string> DirectPInvokes,
        string[] NativeLinkArguments,
        List<string> Descriptors,
        List<string> RdXmlFiles,
        IReadOnlyList<string> OrderEntries,
        bool Wasm);

    /// <summary>
    /// Evaluates project/IL/source inputs, resolves framework IL, corelib IL, descriptors, native link inputs,
    /// and default project-local cache path before consulting <see cref="BuildCache"/> or loading IL/Roslyn state.
    /// </summary>
    private PreparedInputs? PrepareInputs(string triple, bool windows, bool wasm, string[] coreLibDefines, out int exitCode)
    {
        exitCode = 0;
        FrontendSettings settings;
        IlProgram? mainProgram = null;
        // NativeAOT's native-linking inputs (DirectPInvoke, DirectPInvokeList, NativeLibrary, NativeSystemLibrary, LinkerArg): the command
        // line's and, for a project, those of every project in the compilation.
        List<string> directPInvokeEntries = [.. options.DirectPInvokes], directPInvokeLists = [.. options.DirectPInvokeLists];
        List<string> nativeLibraries = [.. options.NativeLibraries], nativeSystemLibraries = [.. options.NativeSystemLibraries], linkerArgs = [.. options.LinkerArgs];
        List<string> descriptors = [.. options.Descriptors];
        List<string> rdXmlFiles = [.. options.RdXmlFiles];
        if (options.Project is { } project)
        {
            var (projectSettings, root, all) = ProjectLoader.Load(project, options.Configuration, options.Verbose ? Console.Error : null, options.Properties,
                RuntimeIdentifiers.FromTriple(triple) ?? (wasm ? null : RuntimeIdentifiers.Host));
            Phase($"evaluate project ({all.Count} project(s), {projectSettings.Files.Count} file(s))");
            if (!options.NoCache && options.CacheDir is null)
            {
                var intermediateDir = root.IntermediateOutputPath ?? Path.Combine(root.ProjectDirectory, "obj");
                options.CacheDir = Path.Combine(intermediateDir, "csharpc-cache");
            }
            // NativeAOT's hosting properties (NativeLib, ExportsFile, UnmanagedEntryPointsAssembly items); the command line's win.
            if (root.NativeLib is { } nativeLib)
            {
                NativeLibKind parsed;
                switch (nativeLib.ToLowerInvariant())
                {
                    case "shared": parsed = NativeLibKind.Shared; break;
                    case "static": parsed = NativeLibKind.Static; break;
                    default:
                        exitCode = Fail($"'{Path.GetFileName(project)}': NativeLib={nativeLib}; expected Shared or Static");
                        return null;
                }
                if (options.NativeLib == NativeLibKind.None) options.NativeLib = parsed;
            }
            options.ExportsFile ??= root.ExportsFile;
            options.SplitInit |= root.CustomNativeMain;
            options.UnmanagedEntryPointAssemblies.AddRange(root.UnmanagedEntryPointsAssemblies);
            if (ApplyProjectProperties(Path.GetFileName(project), root.ProjectDirectory, triple,
                root.OptimizationPreference, root.InstructionSet, root.StackTraceSupport, root.StripSymbols,
                root.FrameworkNativePath, root.AutoreleasePoolSupport, root.ExportUnmanagedEntrypoints,
                projectSettings.RuntimeConfig, root.OpenSslPath,
                root.StackTraceLineNumberSupport, root.IlcTrimMetadata, root.IlcGenerateDgmlFile, root.TypeMapEntryAssembly,
                dgmlBasePath: Path.Combine(root.IntermediateOutputPath ?? Path.Combine(root.ProjectDirectory, "obj"), "csharpc", root.AssemblyName),
                scanDgml: root.Symbols?.Optimize == true) is { } propError)
            {
                exitCode = Fail(propError);
                return null;
            }
            // Project default for IlcExportUnmanagedEntrypoints when NativeLib=Shared (Microsoft.NETCore.Native.targets).
            if (options.NativeLib == NativeLibKind.Shared) options.ExportUnmanagedEntryPoints ??= true;
            if (!root.OutputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) && !root.OutputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase)
                && options.Emit == EmitKind.Exe && options.NativeLib == NativeLibKind.None)
            {
                exitCode = Fail($"'{Path.GetFileName(project)}' has OutputType={root.OutputType}; csharpc builds executables, or native libraries with NativeLib=Shared|Static (use --emit obj for a library object)");
                return null;
            }
            foreach (var p in all.Where(p => p.UnresolvedReferences.Count > 0))
            {
                exitCode = Fail($"{Path.GetFileName(p.ProjectPath)}: <Reference> not found: {string.Join(", ", p.UnresolvedReferences)} (build the referenced assembly first, or give it a HintPath)");
                return null;
            }
            options.DefaultOutputName = root.AssemblyName;
            options.OrderFile ??= root.OrderFile;
            foreach (var p in all)
            {
                directPInvokeEntries.AddRange(p.DirectPInvokes);
                directPInvokeLists.AddRange(p.DirectPInvokeLists);
                nativeLibraries.AddRange(p.NativeLibraries);
                nativeSystemLibraries.AddRange(p.NativeSystemLibraries);
                linkerArgs.AddRange(p.LinkerArgs);
                descriptors.AddRange(p.TrimmerRootDescriptors);
                rdXmlFiles.AddRange(p.RdXmlFiles);
            }
            settings = projectSettings with
            {
                Defines = [.. projectSettings.Defines, .. options.Defines],
                CoreLibDefines = [.. coreLibDefines, .. ProjectLoader.GlobalizationDefines(root.InvariantGlobalization, root.PredefinedCulturesOnly)],
            };
        }
        else if (options.MainAssembly is { } mainAssembly)
        {
            // A program built by csc (ADR 0010, "The program as IL"): no sources; the assembly is an IL
            // reference whose entry point is the program's, and what `dotnet app.dll` would read next to
            // it (app.runtimeconfig.json) configures the runtime. File-based `#:` directives were
            // already applied by the build that produced it.
            try { mainProgram = IlProgram.Read(mainAssembly, RuntimeIdentifiers.FromTriple(triple), library: options.NativeLib != NativeLibKind.None && !options.SplitInit); }
            catch (InvalidOperationException e) { exitCode = Fail(e.Message); return null; }
            options.DefaultOutputName = mainProgram.Name;
            var mergedConfig = MergeRuntimeConfig(mainProgram.RuntimeConfig, options.RuntimeConfig);
            settings = new FrontendSettings
            {
                Files = [],
                Defines = [.. ProjectLoader.ImplicitDefines(options.Configuration), .. options.Defines],
                CoreLibDefines = [.. coreLibDefines, .. ProjectLoader.GlobalizationDefines(
                    SwitchValue(mergedConfig, "System.Globalization.Invariant"), SwitchValue(mergedConfig, "System.Globalization.PredefinedCulturesOnly"))],
                RuntimeConfig = mergedConfig,
                // The Roslyn compilation only binds; its name must not clash with the program assembly's.
                AssemblyName = mainProgram.Name + ".csharpc",
                AssemblyVersion = null,
                IlReferencePaths = [mainAssembly, .. mainProgram.AppLocalAssemblies],
                NativeAssets = mainProgram.NativeAssets,
                // The shared frameworks the host would run it on (Microsoft.AspNetCore.App), as --framework adds them.
                SharedFrameworks = mainProgram.Frameworks,
            };
        }
        else
        {
            var hasEntry = options.Inputs.Count > 0;
            var entryPath = hasEntry ? Path.GetFullPath(options.Inputs[0]) : null;
            var directives = entryPath is not null ? ProjectLoader.ParseFileDirectives(entryPath) : null;
            var invariantGlob = directives?.InvariantGlobalization;
            var predefinedGlob = directives?.PredefinedCulturesOnly;
            if (options.Inputs.Count > 1)
                ProjectLoader.ApplyFileGlobalizationProperties(options.Inputs.Skip(1), ref invariantGlob, ref predefinedGlob);
            settings = new FrontendSettings
            {
                Files = options.Inputs,
                Defines = [.. ProjectLoader.ImplicitDefines(options.Configuration), .. options.Defines],
                GlobalUsings = options.ImplicitUsings ? RoslynFrontend.DefaultImplicitUsings : null,
                CoreLibDefines = [.. coreLibDefines, .. ProjectLoader.GlobalizationDefines(invariantGlob, predefinedGlob)],
                RuntimeConfig = directives is not null ? [.. ProjectLoader.FileBasedRuntimeConfig(options.Inputs[0], directives)] : [],
                AssemblyVersion = directives is not null ? ProjectLoader.FileBasedAssemblyVersion(directives.Properties) : "1.0.0.0",
                AssemblyInfo = directives is not null ? ProjectLoader.FileBasedAssemblyInfo(options.Inputs[0], options.Configuration, directives.Properties) : null,
            };
            if (entryPath is not null && directives is not null)
            {
                var fileProps = directives.Properties;
                string? FileProp(string name) => fileProps.TryGetValue(name, out var v) && v.Length > 0 ? v.Trim() : null;
                if (options.OrderFile is null && FileProp("IlcOrderFile") is { } fileOrder)
                    options.OrderFile = Path.GetFullPath(fileOrder, Path.GetDirectoryName(entryPath)!);
                if (ApplyProjectProperties(Path.GetFileName(entryPath), Path.GetDirectoryName(entryPath)!, triple,
                    FileProp("OptimizationPreference"), FileProp("IlcInstructionSet"), FileProp("StackTraceSupport"),
                    FileProp("StripSymbols"), FileProp("IlcFrameworkNativePath"), FileProp("AutoreleasePoolSupport"),
                    FileProp("IlcExportUnmanagedEntrypoints"), settings.RuntimeConfig, FileProp("CsharpcOpenSslPath"),
                    FileProp("StackTraceLineNumberSupport"), FileProp("IlcTrimMetadata"), FileProp("IlcGenerateDgmlFile"), FileProp("TypeMapEntryAssembly"),
                    dgmlBasePath: Path.Combine(Path.GetDirectoryName(entryPath)!, Path.GetFileNameWithoutExtension(entryPath)),
                    scanDgml: options.OptLevel > 0) is { } filePropError)
                {
                    exitCode = Fail(filePropError);
                    return null;
                }
            }
        }
        // NativeLib (docs/04-runtime.md, "Native hosting"): a static archive when the output is named like one.
        if (options.NativeLib == NativeLibKind.Shared && options.Output is { } named
            && (named.EndsWith(".a", StringComparison.OrdinalIgnoreCase) || named.EndsWith(".lib", StringComparison.OrdinalIgnoreCase)))
            options.NativeLib = NativeLibKind.Static;
        if (options.NativeLib == NativeLibKind.Static && wasm)
        {
            exitCode = Fail($"NativeLib={options.NativeLib} for '{triple}' is not supported by csharpc yet");
            return null;
        }
        if (options.NativeLib == NativeLibKind.Shared && options.Static)
        {
            exitCode = Fail("--static links an executable; a shared library (NativeLib=Shared) links against the host's libc");
            return null;
        }
        if (options.SplitInit && wasm)
        {
            exitCode = Fail($"--splitinit (CustomNativeMain) for '{triple}' is not supported by csharpc yet");
            return null;
        }
        if (options.ExportDynamicSymbols.Count > 0 && wasm)
        {
            exitCode = Fail($"--export-dynamic-symbol for '{triple}' is not supported by csharpc yet");
            return null;
        }
        if (options.AggregateExes.Count > 0)
        {
            if (options.NativeLib != NativeLibKind.Shared)
            {
                exitCode = Fail("--aggregateexe requires --nativelib (NativeLib=Shared)");
                return null;
            }
            if (wasm)
            {
                exitCode = Fail($"--aggregateexe for '{triple}' is not supported by csharpc yet");
                return null;
            }
        }
        foreach (var descriptor in descriptors)
        {
            if (!File.Exists(descriptor))
            {
                exitCode = Fail($"--descriptor: file '{descriptor}' not found");
                return null;
            }
        }
        foreach (var rdXml in rdXmlFiles)
        {
            if (!File.Exists(rdXml))
            {
                exitCode = Fail($"--rdxml: file '{rdXml}' not found");
                return null;
            }
        }
        foreach (var substitution in options.Substitutions)
        {
            if (!File.Exists(substitution))
            {
                exitCode = Fail($"--substitution: file '{substitution}' not found");
                return null;
            }
        }
        IReadOnlyList<string> orderEntries = [];
        if (options.OrderFile is { } orderFile)
        {
            if (wasm)
            {
                exitCode = Fail($"--order (IlcOrderFile) for '{triple}' is not supported by csharpc yet");
                return null;
            }
            if (!windows && options.NativeLib == NativeLibKind.Static)
            {
                exitCode = Fail($"--order (IlcOrderFile) with --nativelib static on '{triple}' is not supported by csharpc yet");
                return null;
            }
            if (!windows && options.Emit != EmitKind.Exe)
            {
                var emitName = options.Emit switch
                {
                    EmitKind.Obj => "obj",
                    EmitKind.Asm => "asm",
                    EmitKind.LlvmIr => "llvm-ir",
                    EmitKind.LlvmBc => "llvm-bc",
                    _ => options.Emit.ToString().ToLowerInvariant(),
                };
                exitCode = Fail($"--order (IlcOrderFile) with --emit {emitName} on '{triple}' is not supported by csharpc yet");
                return null;
            }
            if (!File.Exists(orderFile))
            {
                exitCode = Fail($"--order: file '{orderFile}' not found");
                return null;
            }
            orderEntries = SymbolOrder.ReadEntries(orderFile);
        }
        if (options.RuntimeConfig.Count > 0 && mainProgram is null)
            settings = settings with { RuntimeConfig = MergeRuntimeConfig(settings.RuntimeConfig, options.RuntimeConfig) };
        if (SwitchValue(settings.RuntimeConfig, "System.Diagnostics.StackTrace.IsSupported") == false)
            options.StackTraces ??= false;
        settings = settings with { RuntimeConfig = WithAotFeatureDefaults(settings.RuntimeConfig) };
        options.RuntimeEvents = FrameworkIl.DefaultEventSourcesOn(settings.RuntimeConfig);
        if (options.SharedFrameworks.Count > 0)
            settings = settings with { SharedFrameworks = [.. settings.SharedFrameworks.Concat(options.SharedFrameworks).Distinct(StringComparer.OrdinalIgnoreCase)] };
        // Assemblies without sources: bound against like any reference, compiled from IL (ADR 0010).
        var explicitRefNames = options.References.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> ilPaths =
        [
            .. settings.IlReferencePaths.Where(p => mainProgram is null || string.Equals(p, mainProgram.Path, StringComparison.Ordinal) || !explicitRefNames.Contains(Path.GetFileNameWithoutExtension(p))),
            .. options.References,
        ];
        // .NET's native shims the framework IL calls, linked from the NativeAOT runtime pack (NativeAotPack).
        var linkedShims = new SortedSet<string>(StringComparer.Ordinal);
        // The types a preserialized .resx holds (System.Drawing.Point ...): converted at run time by their TypeConverter.
        settings = settings with { ResourceTypes = mainProgram is null ? ResourceConverters.TypeNames(settings.EmbeddedResources)
            : ResourceConverters.TypeNamesOfAssemblies(ilPaths.Distinct(StringComparer.Ordinal)) };
        try
        {
            var framework = FrameworkIl.Select(settings, ilPaths, options.FrameworkIl, options.FrameworkIlAutomatic, triple);
            foreach (var choice in framework)
            {
                ilPaths.Add(choice.Path);
                linkedShims.UnionWith(choice.NativeModules);
                if (options.Verbose) Console.Error.WriteLine($"  framework IL: {choice.Name} ({choice.Reason})");
            }
            Phase($"choose framework IL ({framework.Count} assembl{(framework.Count == 1 ? "y" : "ies")})");
        }
        catch (InvalidOperationException e) { exitCode = Fail(e.Message); return null; }
        // The types of System.Private.CoreLib served from the framework's IL (CsharpcUpstream.dll, ADR 0023): IL assemblies of every compilation.
        foreach (var upstream in UpstreamSlice.ShippedAssemblies)
            if (!ilPaths.Contains(upstream, StringComparer.Ordinal)) ilPaths.Add(upstream);
        // Bundled OpenSSL 3 pack (--openssl-path / CSHARPC_OPENSSL_PATH / <CsharpcOpenSslPath>) for Linux and Android targets.
        // Applied before CoreLibAssembly.Ensure so CSHARPC_STATIC_OPENSSL is part of the compiled corelib key.
        var envOpenSsl = Environment.GetEnvironmentVariable("CSHARPC_OPENSSL_PATH");
        var requestedOpenSsl = options.OpenSslPath ?? (string.IsNullOrWhiteSpace(envOpenSsl) ? null : envOpenSsl.Trim());
        if (requestedOpenSsl is not null)
        {
            if (windows || TargetMachine.IsDarwinTriple(triple) || wasm)
            {
                exitCode = Fail("--openssl-path is only supported on Linux and Android targets");
                return null;
            }
            if (NativeTls.On)
            {
                exitCode = Fail("--openssl-path cannot be combined with CSHARPC_LINUX_NATIVE_TLS=1");
                return null;
            }
            var resolvedOpenSsl = Path.GetFullPath(requestedOpenSsl);
            if (!Directory.Exists(resolvedOpenSsl))
            {
                exitCode = Fail($"--openssl-path: directory '{resolvedOpenSsl}' not found");
                return null;
            }
            var rid = RuntimeIdentifiers.FromTriple(triple);
            var packDir = resolvedOpenSsl;
            if (rid is not null)
            {
                var ridDir = Path.Combine(resolvedOpenSsl, rid);
                if (Directory.Exists(ridDir)
                    && ((File.Exists(Path.Combine(ridDir, "libssl.a")) && File.Exists(Path.Combine(ridDir, "libcrypto.a")))
                        || (File.Exists(Path.Combine(ridDir, "libssl.so.3")) && File.Exists(Path.Combine(ridDir, "libcrypto.so.3")))))
                    packDir = ridDir;
            }
            var staticSsl = Path.Combine(packDir, "libssl.a");
            var staticCrypto = Path.Combine(packDir, "libcrypto.a");
            var sharedSsl = Path.Combine(packDir, "libssl.so.3");
            var sharedCrypto = Path.Combine(packDir, "libcrypto.so.3");
            options.OpenSslPath = packDir;
            if (File.Exists(staticSsl) && File.Exists(staticCrypto))
            {
                if (!nativeLibraries.Contains(staticSsl, StringComparer.Ordinal)) nativeLibraries.Add(staticSsl);
                if (!nativeLibraries.Contains(staticCrypto, StringComparer.Ordinal)) nativeLibraries.Add(staticCrypto);
                directPInvokeEntries.Add("libssl.so.3");
                directPInvokeEntries.Add("libcrypto.so.3");
                if (!settings.CoreLibDefines.Contains("CSHARPC_STATIC_OPENSSL", StringComparer.Ordinal))
                    settings = settings with { CoreLibDefines = [.. settings.CoreLibDefines, "CSHARPC_STATIC_OPENSSL"] };
            }
            else if (File.Exists(sharedSsl) && File.Exists(sharedCrypto))
            {
                var assets = settings.NativeAssets.ToList();
                if (!assets.Contains(sharedSsl, StringComparer.Ordinal)) assets.Add(sharedSsl);
                if (!assets.Contains(sharedCrypto, StringComparer.Ordinal)) assets.Add(sharedCrypto);
                settings = settings with { NativeAssets = assets };
                if (!options.Static && options.Emit == EmitKind.Exe && !linkerArgs.Contains("-Wl,-rpath,$ORIGIN", StringComparer.Ordinal))
                    linkerArgs.Add("-Wl,-rpath,$ORIGIN");
            }
            else
            {
                exitCode = Fail($"--openssl-path: '{packDir}' must contain either static (libssl.a and libcrypto.a) or shared (libssl.so.3 and libcrypto.so.3) OpenSSL 3 libraries (see tools/android-openssl/build.sh)");
                return null;
            }
        }
        // The corelib as a precompiled assembly (ADR 0015): after the framework choice, which must not
        // follow the corelib's own references.
        if (options.CoreLibIl && RoslynFrontend.CoreLibFiles() is { Count: > 0 } coreLibFiles)
        {
            try
            {
                var built = CoreLibAssembly.Ensure(coreLibFiles, ["CSHARPC", .. settings.Defines, .. settings.CoreLibDefines],
                    RoslynFrontend.ReferenceAssemblies(), options.Verbose ? Console.Error : null);
                ilPaths.Add(built.Path);
                settings = settings with { CoreLibAsIl = true };
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                exitCode = Fail(e.Message);
                return null;
            }
            Phase("corelib assembly");
        }
        // DirectPInvoke entries, and the files that satisfy them (NativeLibrary items, and static archives among the packages'
        // native assets named like a DirectPInvoke library: lib<name>.a, <name>.a, <name>.lib).
        HashSet<string> directPInvokes = new(StringComparer.Ordinal);
        foreach (var entry in directPInvokeEntries) if (entry.Trim() is { Length: > 0 } trimmed) directPInvokes.Add(trimmed);
        foreach (var list in directPInvokeLists)
        {
            if (!File.Exists(list)) { exitCode = Fail($"DirectPInvokeList: file '{list}' not found"); return null; }
            foreach (var line in File.ReadLines(list))
                if (line.Trim() is { Length: > 0 } entry && !entry.StartsWith('#')) directPInvokes.Add(entry);
        }
        var nativeAssetArchives = settings.NativeAssets.Where(IsStaticArchive).ToList();
        foreach (var archive in nativeAssetArchives)
            if (NativeArchiveNames(Path.GetFileName(archive)).Any(name => directPInvokes.Contains(name) || directPInvokes.Any(d => d.StartsWith(name + "!", StringComparison.Ordinal)))
                && !nativeLibraries.Contains(archive))
                nativeLibraries.Add(archive);
        foreach (var library in nativeLibraries)
            if ((IsNativeLibraryFile(library) || library.Contains(Path.DirectorySeparatorChar) || library.Contains('/')) && !File.Exists(library))
            {
                exitCode = Fail($"NativeLibrary: file '{library}' not found");
                return null;
            }
        string[] nativeLinkArguments = [.. nativeLibraries, .. nativeSystemLibraries.Select(n => "-l" + n), .. linkerArgs];
        return new PreparedInputs(
            settings, mainProgram, ilPaths, linkedShims, directPInvokeEntries, directPInvokeLists,
            nativeLibraries, nativeSystemLibraries, linkerArgs, directPInvokes, nativeLinkArguments,
            descriptors, rdXmlFiles, orderEntries, wasm);
    }

    /// <summary>
    /// Runs IL loading, Roslyn binding, and CFG/IL -> LLVM IR lowering
    /// in its own frame so every front-end and codegen object becomes unreachable before LLVM optimizes
    /// or code-generates the module (#667).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private LoweredProgram? Lower(PreparedInputs prepared, PgoProfile? pgoProfile, List<BuildCache.CachedDiagnostic> capturedDiagnostics, out int exitCode)
    {
        exitCode = 0;
        var settings = prepared.Settings;
        var mainProgram = prepared.MainProgram;
        var ilPaths = prepared.IlPaths;
        var linkedShims = prepared.LinkedShims;
        var directPInvokes = prepared.DirectPInvokes;
        var nativeLinkArguments = prepared.NativeLinkArguments;
        var descriptors = prepared.Descriptors;
        var rdXmlFiles = prepared.RdXmlFiles;
        var orderEntries = prepared.OrderEntries;
        var wasm = prepared.Wasm;
        IlAssemblySet il;
        try { il = IlAssemblySet.Load(ilPaths); }
        catch (Exception e) when (e is InvalidOperationException or IOException or BadImageFormatException) { exitCode = Fail(e.Message); return null; }
        using var ilScope = il;
        if (!il.IsEmpty)
        {
            var programIl = mainProgram is null ? null : il.Assemblies.First(a => string.Equals(a.Path, Path.GetFullPath(mainProgram.Path), StringComparison.Ordinal));
            // Converter hooks for the program's resources are generated in the binding compilation, which must see the program's internals: before any binding.
            var convertersFromIl = programIl is not null && settings.ResourceTypes.Count > 0
                && IlInternals.GrantInternalsAccess(programIl.Reference, settings.AssemblyName!);
            settings = settings with { IlReferences = il.References, IlSet = il, ProgramIl = programIl, ConvertersFromIl = convertersFromIl };
            Phase($"load {il.Assemblies.Count} IL assembl{(il.Assemblies.Count == 1 ? "y" : "ies")}");
        }
        // Nullable analysis only produces warnings, never different code. Lowering uses a compilation
        // with the nullable context disabled: with it enabled, Roslyn's CFG for `lock (System.Threading.Lock)`
        // inside lambdas degrades to an Invalid operation. Warnings (-W) still come from the real settings.
        var analyzed = RoslynFrontend.Analyze(settings);
        var compilation = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)analyzed.WithOptions(
            analyzed.Options.WithNullableContextOptions(Microsoft.CodeAnalysis.NullableContextOptions.Disable));
        var diagnostics = RoslynFrontend.UserDiagnostics(options.ShowWarnings ? analyzed : compilation);
        if (settings.Projects.Count > 1)
        {
            // Referenced projects are folded into one compilation for codegen (ADR 0006), but C#
            // checks each project on its own, as `dotnet build` does.
            var perProject = RoslynFrontend.ProjectDiagnostics(settings);
            var mergedOnly = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error && !RoslynFrontend.DefiniteAssignmentErrors.Contains(d.Id)).ToList();
            diagnostics = options.ShowWarnings ? perProject : [.. perProject.Where(d => d.Severity == DiagnosticSeverity.Error)];
            if (!perProject.Any(d => d.Severity == DiagnosticSeverity.Error) && mergedOnly.Count > 0)
            {
                foreach (var d in mergedOnly) WriteDiagnostic(d.ToString(), isError: true);
                exitCode = Fail("these errors only appear when the referenced projects are compiled together; csharpc folds ProjectReferences into one program and can't compile this combination yet");
                return null;
            }
        }
        Phase("parse + bind (Roslyn)");

        var errors = 0;
        foreach (var d in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error || (options.ShowWarnings && d.Severity == DiagnosticSeverity.Warning)))
        {
            var text = d.ToString();
            WriteDiagnostic(text, d.Severity == DiagnosticSeverity.Error);
            if (d.Severity == DiagnosticSeverity.Error) errors++;
            else capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(text, UseDiagnosticFormat: true));
        }
        // Entry-point errors (several Mains, a bad <StartupObject>) are compilation-level diagnostics
        // that the per-tree diagnostics above don't include; only look for them when there's no entry
        // point, since collecting them binds the whole corelib.
        if (errors == 0 && options.Emit == EmitKind.Exe && options.NativeLib == NativeLibKind.None && mainProgram is null && compilation.GetEntryPoint(CancellationToken.None) is null)
            foreach (var d in compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is "CS0017" or "CS1555" or "CS1556" or "CS1558" or "CS5001" or "CS7022"))
            {
                WriteDiagnostic(d.ToString(), isError: true);
                errors++;
            }
        if (errors > 0) { exitCode = Fail($"{errors} error(s) from the C# front-end"); return null; }

        var llvm = new LlvmContext();
        TargetMachine? target = null;
        LlvmModule? module = null;
        try
        {
            // Local value names ("%add", "%call3", block labels) only matter to someone reading the IR: they
            // cost a string-map entry per value in the program's memory and again in every partition's copy.
            // Globals keep theirs; --emit llvm-ir|llvm-bc, or CSHARPC_KEEP_VALUE_NAMES=1, keeps the rest.
            if (options.Emit is not (EmitKind.LlvmIr or EmitKind.LlvmBc) && Environment.GetEnvironmentVariable("CSHARPC_KEEP_VALUE_NAMES") != "1")
                llvm.SetDiscardValueNames(true);
            target = TargetMachine.Create(options.Target, options.OptLevel switch
            {
                0 => LLVMCodeGenOptLevel.None,
                1 => LLVMCodeGenOptLevel.Less,
                3 => LLVMCodeGenOptLevel.Aggressive,
                _ => LLVMCodeGenOptLevel.Default,
            }, options.Cpu, options.Features, options.OptimisticIsa);
            // x86-64 returns a struct's third and later float members on the x87 stack, which quiets signalling NaNs (#619).
            llvm.AvoidX87Returns = target.IsX86_64;
            module = new LlvmModule(llvm, mainProgram?.Name ?? compilation.AssemblyName ?? "program");
            module.ConfigureFor(target);
            module.SourceFileName = settings.Files.Count > 0 ? settings.Files[0] : mainProgram?.Path ?? "program";

            // Codegen binds against a nullable-oblivious copy of the compilation: nullability never affects
            // generated code, and Roslyn's nullable re-inference can surface error types in IOperation
            // (e.g. `Select` over an array of tuples with mixed element names yields `Select<T, ?>`).
            // IL assemblies are imported with their private and internal members: layouts need every field.
            var codegenOptions = compilation.Options.WithNullableContextOptions(NullableContextOptions.Disable);
            if (!il.IsEmpty) codegenOptions = codegenOptions.WithMetadataImportOptions(MetadataImportOptions.All);
            var codegenCompilation = MethodGroupRewriter.Rewrite(compilation.WithOptions(codegenOptions));
            if (!il.IsEmpty) il.Bind(codegenCompilation);
            IlAssembly? mainIl = null;
            IMethodSymbol? entryPoint = null;
            if (mainProgram is not null)
            {
                mainIl = il.Assemblies.First(a => string.Equals(a.Path, mainProgram.Path, StringComparison.Ordinal));
                if (mainProgram.EntryPointToken != 0)
                {
                    entryPoint = mainIl.Definition(System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(mainProgram.EntryPointToken)) as IMethodSymbol;
                    if (entryPoint is null) { exitCode = Fail($"'{mainProgram.Path}': its entry point token 0x{mainProgram.EntryPointToken:X8} is not a method"); return null; }
                }
            }
            // Stack traces cost a landing pad per call site: only for programs that can look at one (unless suppressed).
            var stackTracesSuppressed = options.StackTraces == false
                || (options.StackTraces is null && SwitchValue(settings.RuntimeConfig, "System.Diagnostics.StackTrace.IsSupported") == false);
            StackTraceInfo? stackTraces = null;
            if (!stackTracesSuppressed)
            {
                if (mainIl is not null)
                {
                    // The program as IL: names from its metadata, lines from the PDB csc wrote beside it.
                    if (options.StackTraces == true || StackTraceInfo.IlMayObserve(mainIl.Reader))
                    {
                        stackTraces = new StackTraceInfo(mainIl, lines: options.StackTraceLines, parameterNames: !options.IlcMode);
                        Phase($"stack-trace metadata (IL + PDB, {(stackTraces.HasPdb ? "ok" : "no PDB")})");
                    }
                }
                else if (options.StackTraces == true || StackTraceInfo.FindObservation(compilation) is not null)
                {
                    var symbols = settings.Symbols ?? new DebugSymbolSettings { Optimize = options.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase) };
                    stackTraces = new StackTraceInfo(compilation, symbols, lines: options.StackTraceLines, parameterNames: !options.IlcMode);
                    Phase($"stack-trace metadata (emit + PDB, {(stackTraces.HasPdb ? "ok" : "failed")})");
                }
            }
            var codegen = new ModuleCodeGen(codegenCompilation, llvm, module, target)
            {
                DirectPInvokes = directPInvokes,
                StackTraces = stackTraces,
                StackTracesSuppressed = stackTracesSuppressed,
                TrimmedReflection = options.IlcMode,
                IlcMode = options.IlcMode,
                ReflectionDataAll = options.ReflectionDataAll,
                SharedGenerics = options.SharedGenerics,
                ProgramCompilation = mainIl is null ? compilation : null,
                SourceOptimized = settings.Symbols?.Optimize ?? options.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase),
                Optimized = options.OptLevel > 0,
                PgoProfile = pgoProfile,
                CfgDump = options.DumpCfg ? Console.Out : null,
                IlDump = options.DumpIl ? Console.Out : null,
                Il = il,
                MainIl = mainIl,
                EntryPoint = entryPoint,
                IlSurvey = options.IlSurvey,
                IlSurveyAssemblies = options.IlSurveyAssemblies,
                IlSurveyShard = options.IlSurveyShard,
                RuntimeConfig = settings.RuntimeConfig,
                ProjectAnnotations = path => RoslynFrontend.NullableOf(settings.Projects.FirstOrDefault(p => p.Files.Any(f => string.Equals(Path.GetFullPath(f), path, StringComparison.Ordinal)))?.Nullable ?? settings.Nullable).AnnotationsEnabled(),
                ProgramResources = [.. settings.EmbeddedResources.Select(r => new ProgramResourceData(r.Assembly, r.Name, File.ReadAllBytes(r.Path)))],
                ProgramAssemblies = mainIl is null ? ProgramAssembly.From(settings, codegenCompilation.AssemblyName ?? "program") : [],
                DescriptorFiles = [.. descriptors],
                RootAssemblies = [.. options.RootAssemblies],
                TypeMapEntryAssembly = options.TypeMapEntryAssembly,
                CollectDgmlTypes = options.DgmlLogPath is not null || options.ScanDgmlLogPath is not null,
                RdXmlFiles = [.. rdXmlFiles.Distinct(StringComparer.Ordinal)],
                SubstitutionFiles = [.. options.Substitutions],
                LinkedShims = linkedShims,
                GcNursery = options.GcNursery,
                GcConcurrent = options.GcConcurrent && !options.GcNursery && !wasm,
                AllowUnsupported = options.AllowUnsupported,
                Hosting = new NativeHosting
                {
                    NativeLib = options.NativeLib != NativeLibKind.None,
                    ExportUnmanagedEntryPoints = options.ExportUnmanagedEntryPoints == true,
                    SplitInit = options.SplitInit,
                    EntryPointAssemblies = [.. options.UnmanagedEntryPointAssemblies.Select(ParseEntryPointAssembly)],
                    AggregateExes = [.. options.AggregateExes],
                },
            };
            using var debugInfo = options.Debug
                ? codegen.Debug = new DebugInfo(codegen, settings.Files.Count > 0 ? settings.Files[0] : "program.cs", options.OptLevel > 0)
                : null;
            try
            {
                codegen.Generate();
                codegen.RepairFailedLowerings(); // --allow-unsupported only
                if (options.GcNursery) codegen.InsertWriteBarriers();
                else if (codegen.GcConcurrent) codegen.InsertConcurrentBarriers();
            }
            catch (CompileError e)
            {
                if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine(e.StackTrace);
                codegen.Errors.Add(e);
            }
            debugInfo?.Finish();
            Phase("lower CFG -> LLVM IR");
            if (options.Verbose) Console.Error.WriteLine($"             {codegen.Stats}");

            if (stackTraces is not null) codegen.Warnings.AddRange(stackTraces.Warnings);
            foreach (var w in codegen.Warnings.DistinctBy(w => w.Format()))
            {
                var text = AsWarning(w.Format());
                capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(text, UseDiagnosticFormat: true));
                WriteDiagnostic(text, isError: false);
            }
            // --allow-unsupported: the errors it linked anyway, as warnings with the same code and text, and what that means at run time.
            if (codegen.ConvertedErrors.Count > 0)
            {
                var converted = codegen.ConvertedErrors.DistinctBy(e => e.Format()).ToList();
                foreach (var e in converted)
                {
                    var text = AsWarning(e.Format());
                    capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(text, UseDiagnosticFormat: true));
                    WriteDiagnostic(text, isError: false);
                }
                var summary = $"csharpc: warning : {converted.Count} construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): "
                    + "the program may throw NotSupportedException at run time";
                capturedDiagnostics.Add(new BuildCache.CachedDiagnostic(summary, UseDiagnosticFormat: true));
                WriteDiagnostic(summary, isError: false);
            }
            // --generateunmanagedentrypoints itself is harmless everywhere (NativeAOT's targets pass System.Private.CoreLib,HIDDEN for
            // every PublishAot project); on wasm32 non-hidden exports become WASI reactor/component exports (#1063).
            if (codegen.Errors.Count > 0)
            {
                var distinct = codegen.Errors.DistinctBy(e => e.Format()).ToList();
                foreach (var e in distinct) WriteDiagnostic(e.Format(), isError: true);
                exitCode = Fail($"{distinct.Count} construct(s) not supported by csharpc yet");
                return null;
            }

            var result = new LoweredProgram(
                llvm,
                target,
                module,
                codegen.HasCoroutines,
                [.. codegen.NativeExports.Select(e => (e.Name, e.Hidden))],
                [.. codegen.HostEntrySymbols],
                linkedShims,
                nativeLinkArguments,
                [.. settings.NativeAssets],
                ReleaseMemory: codegen.Stats.CfgBuilt + codegen.Stats.IlMethods >= 500,
                OrderEntries: orderEntries,
                AssemblyNames: [.. new[] { mainProgram?.Name, compilation.AssemblyName }.Concat(settings.Projects.Select(p => p.AssemblyName)).Concat(il.Assemblies.Select(a => a.Name)).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal)!],
                DgmlTypeMetadata: codegen.DgmlTypeMetadata);
            // Ownership transfers to the caller; prevent finally from disposing them.
            llvm = null!;
            target = null;
            module = null;
            return result;
        }
        finally
        {
            module?.Dispose();
            target?.Dispose();
            llvm?.Dispose();
        }
    }

    private string? ApplyProjectProperties(
        string sourceName,
        string baseDirectory,
        string triple,
        string? optimizationPreference,
        string? instructionSet,
        string? stackTraceSupport,
        string? stripSymbols,
        string? frameworkNativePath,
        string? autoreleasePoolSupport,
        string? exportUnmanagedEntrypoints,
        IReadOnlyList<KeyValuePair<string, string>> runtimeConfig,
        string? openSslPath = null,
        string? stackTraceLineNumberSupport = null,
        string? ilcTrimMetadata = null,
        string? ilcGenerateDgmlFile = null,
        string? typeMapEntryAssembly = null,
        string? dgmlBasePath = null,
        bool scanDgml = false)
    {
        if (optimizationPreference is { Length: > 0 })
        {
            if (optimizationPreference.Equals("Size", StringComparison.OrdinalIgnoreCase))
            {
                if (!options.OptLevelExplicit) { options.OptLevel = 2; options.SizeLevel = 1; }
            }
            else if (optimizationPreference.Equals("Speed", StringComparison.OrdinalIgnoreCase))
            {
                if (!options.OptLevelExplicit) { options.OptLevel = 2; options.SizeLevel = 0; }
            }
            else
                return $"'{sourceName}': OptimizationPreference={optimizationPreference}; expected Size or Speed";
        }
        if (!TryParseBoolProperty(sourceName, "StripSymbols", stripSymbols, out var strip, out var boolError)) return boolError;
        options.Strip ??= strip;
        if (!TryParseBoolProperty(sourceName, "StackTraceSupport", stackTraceSupport, out var stackTrace, out boolError)) return boolError;
        if (stackTrace == false || SwitchValue(runtimeConfig, "System.Diagnostics.StackTrace.IsSupported") == false)
            options.StackTraces ??= false;
        if (!TryParseBoolProperty(sourceName, "StackTraceLineNumberSupport", stackTraceLineNumberSupport, out var stackTraceLines, out boolError)) return boolError;
        if (stackTraceLines is { } explicitLines) options.StackTraceLines = explicitLines;
        if (!TryParseBoolProperty(sourceName, "IlcTrimMetadata", ilcTrimMetadata, out var trimMetadata, out boolError)) return boolError;
        if (trimMetadata == false) options.ReflectionDataAll = true;
        if (!TryParseBoolProperty(sourceName, "IlcGenerateDgmlFile", ilcGenerateDgmlFile, out var generateDgml, out boolError)) return boolError;
        if (generateDgml == true && dgmlBasePath is not null)
        {
            options.DgmlLogPath ??= dgmlBasePath + ".codegen.dgml.xml";
            if (scanDgml) options.ScanDgmlLogPath ??= dgmlBasePath + ".scan.dgml.xml";
        }
        if (options.TypeMapEntryAssembly is null && typeMapEntryAssembly is { Length: > 0 })
            options.TypeMapEntryAssembly = typeMapEntryAssembly;
        if (!TryParseBoolProperty(sourceName, "AutoreleasePoolSupport", autoreleasePoolSupport, out _, out boolError)) return boolError;
        if (!TryParseBoolProperty(sourceName, "IlcExportUnmanagedEntrypoints", exportUnmanagedEntrypoints, out var exportEntrypoints, out boolError)) return boolError;
        if (exportEntrypoints is { } explicitExport) options.ExportUnmanagedEntryPoints ??= explicitExport;
        if (options.FrameworkNativePath is null && frameworkNativePath is { Length: > 0 })
        {
            var resolvedNativePath = Path.GetFullPath(frameworkNativePath, baseDirectory);
            if (!Directory.Exists(resolvedNativePath))
                return $"IlcFrameworkNativePath: directory '{resolvedNativePath}' not found";
            options.FrameworkNativePath = resolvedNativePath;
            NativeAotPack.FrameworkNativePath = resolvedNativePath;
        }
        if (options.OpenSslPath is null && openSslPath is { Length: > 0 })
            options.OpenSslPath = Path.GetFullPath(openSslPath, baseDirectory);
        if (instructionSet is { Length: > 0 } && options.Cpu is null && options.Features is null)
        {
            if (!InstructionSet.TryResolve(instructionSet, triple, out var cpu, out var features, out var optimistic, out var isaError))
                return isaError;
            options.Cpu = cpu;
            options.Features = features;
            options.OptimisticIsa = optimistic;
        }
        return null;
    }

    private static bool TryParseBoolProperty(string sourceName, string name, string? raw, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is not { Length: > 0 }) return true;
        if (bool.TryParse(raw, out var parsed)) { value = parsed; return true; }
        error = $"'{sourceName}': {name}={raw}; expected true or false";
        return false;
    }

    /// <summary>"Assembly" or "Assembly,HIDDEN" (ILC's --generateunmanagedentrypoints value).</summary>
    private static (string Assembly, bool Hidden) ParseEntryPointAssembly(string value)
    {
        var comma = value.IndexOf(',');
        return comma < 0 ? (value.Trim(), false)
            : (value[..comma].Trim(), value[(comma + 1)..].Trim().Equals("HIDDEN", StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<KeyValuePair<string, string>> MergeRuntimeConfig(
        IReadOnlyList<KeyValuePair<string, string>> baseConfig, IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        if (overrides.Count == 0) return baseConfig;
        var merged = new List<KeyValuePair<string, string>>(baseConfig);
        foreach (var (key, value) in overrides)
        {
            merged.RemoveAll(kv => kv.Key == key);
            merged.Add(new(key, value));
        }
        return merged;
    }

    private static bool? SwitchValue(IEnumerable<KeyValuePair<string, string>> config, string name) =>
        config.LastOrDefault(kv => kv.Key == name).Value is { } value && bool.TryParse(value, out var flag) ? flag : null;

    /// <summary>
    /// The feature switches a PublishAot build sets when the program leaves them alone: csharpc is the program's AOT compiler, so a project
    /// or an IL program whose runtimeconfig doesn't say gets what NativeAOT gives it. Reflection-based System.Text.Json is off, and the
    /// framework's own code throws its own InvalidOperationException. What the program states explicitly gets what .NET evaluates for it:
    /// `JsonSerializerIsReflectionEnabledByDefault` (a project property, `#:property` or the runtimeconfig option) always wins, and an explicit
    /// `PublishAot=false` leaves reflection on (ProjectLoader). File-based apps get the full PublishAot set from ProjectLoader already.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, string>> WithAotFeatureDefaults(IReadOnlyList<KeyValuePair<string, string>> runtimeConfig)
    {
        const string JsonReflection = ProjectLoader.JsonReflectionSwitch;
        return runtimeConfig.Any(kv => kv.Key == JsonReflection) ? runtimeConfig : [.. runtimeConfig, new(JsonReflection, "false")];
    }

    /// <summary>
    /// UseSystemResourceKeys=true (runtimeconfig System.Resources.UseSystemResourceKeys) makes .NET's libraries
    /// give their exception messages as resource keys ("ArgumentNull_Generic Arg_ParamName_Name, x" for "Value
    /// cannot be null. (Parameter 'x')"), under the JIT and NativeAOT alike. Libraries compiled from IL honour it
    /// (their SR reads the switch, or ILLink's substitution folds it), but csharpc's corelib and runtime write the
    /// full text, so every message they produce would differ: refused rather than printed differently. The value
    /// is "true" exactly when bool.TryParse reads true (ProjectLoader and IlProgram normalize booleans).
    /// </summary>
    internal static bool UsesSystemResourceKeys(IEnumerable<KeyValuePair<string, string>> runtimeConfig) =>
        runtimeConfig.LastOrDefault(kv => kv.Key == "System.Resources.UseSystemResourceKeys").Value is { } value
        && bool.TryParse(value, out var on) && on;

    /// <summary>
    /// csharpc's WebAssembly targets are WASI preview 1 (wasm32-wasip1 / wasm32-wasi) and native
    /// WASI preview 2 components (wasm32-wasip2).
    /// </summary>
    private static readonly string[] s_jsInteropExports = ["csharpc_js_init", "csharpc_js_alloc", "csharpc_js_free", "csharpc_js_find_export", "csharpc_js_call_export", "csharpc_js_pump", "csharpc_js_settle_task"];

    private static IEnumerable<string> JsInteropExports(LlvmModule module)
    {
        foreach (var name in s_jsInteropExports)
        {
            var fn = module.GetFunction(name);
            if (!fn.IsNull && Native.LLVMIsDeclaration(fn) == 0) yield return name;
        }
    }

    private static string NormalizeWasmTriple(string triple) => triple switch
    {
        "wasm32-wasip2" or "wasm32-unknown-wasip2" => "wasm32-unknown-wasip2",
        _ => "wasm32-unknown-wasip1",
    };

    private static string? WasmTargetError(string triple) => triple switch
    {
        "wasm32-wasip1" or "wasm32-wasi" or "wasm32-unknown-wasi" or "wasm32-unknown-wasip1"
            or "wasm32-wasip2" or "wasm32-unknown-wasip2" or "browser-wasm" => null,
        _ when triple.StartsWith("wasm64", StringComparison.Ordinal) =>
            $"target '{triple}': wasm64 (memory64) is not supported by csharpc yet; use wasm32-wasip1 or wasm32-wasip2",
        _ when triple.Contains("threads", StringComparison.Ordinal) =>
            $"target '{triple}': wasi-threads is not supported by csharpc yet; use wasm32-wasip1 or wasm32-wasip2 (single-threaded)",
        _ => $"target '{triple}': csharpc supports WebAssembly through WASI preview 1 and preview 2 (wasm32-wasip1, wasm32-wasip2)",
    };

    private int? VerifyOrDump(LlvmModule module, string stage)
    {
        if (module.Verify(out var error)) return null;
        var dump = Path.ChangeExtension(options.OutputPath, ".invalid.ll");
        File.WriteAllText(dump, module.PrintToString());
        Console.Error.WriteLine($"internal compiler error: csharpc produced invalid LLVM IR {stage} (written to {dump}):\n{error}");
        return 70;
    }

    /// <summary>A static archive the packages ship (lib&lt;name&gt;.a): linked when a DirectPInvoke names it, never loaded.</summary>
    private static bool IsStaticArchive(string path) => path.EndsWith(".a", StringComparison.Ordinal);

    private static bool IsNativeLibraryFile(string path) =>
        path.EndsWith(".a", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".o", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".so", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase);

    /// <summary>The DirectPInvoke library names an archive file satisfies: libfoo.a is "foo", "libfoo" and "libfoo.a".</summary>
    private static IEnumerable<string> NativeArchiveNames(string file)
    {
        var stem = file.EndsWith(".a", StringComparison.Ordinal) ? file[..^2] : file;
        yield return stem;
        yield return file;
        if (stem.StartsWith("lib", StringComparison.Ordinal)) yield return stem[3..];
    }

    /// <summary>The static archives for the shims the framework IL calls (the NativeAOT pack's, or --framework-native-path's), in link order.</summary>
    private static List<string> ShimArchives(IEnumerable<string> shims, string triple)
    {
        List<string> archives = [];
        if (!shims.Any() || NativeAotPack.ShimDirectory(triple, out _) is not { } dir) return archives;
        foreach (var shim in shims)
            foreach (var archive in NativeAotPack.Shims[shim])
                if (!archives.Contains(Path.Combine(dir, archive))) archives.Add(Path.Combine(dir, archive));
        return archives;
    }

    /// <summary>Undefined extern_weak functions (statically bound P/Invoke targets that may be missing).</summary>
    private static List<string> WeakImports(LlvmModule module)
    {
        List<string> names = [];
        for (var fn = Native.LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = Native.LLVMGetNextFunction(fn))
            if (Native.LLVMIsDeclaration(fn) != 0 && (int)Native.LLVMGetLinkage(fn) == 12 /* ExternalWeak */)
                names.Add(Native.TakeName(fn));
        return names;
    }

    private TimeSpan _last, _lastCpu;
    private long _lastAllocated;

    private void Phase(string name)
    {
        if (!options.Verbose) return;
        var now = _clock.Elapsed;
        // Wall time is noisy on a loaded machine; allocations and GCs per phase are not.
        var allocated = GC.GetTotalAllocatedBytes();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        // Current and peak RSS (managed heap + LLVM's native allocations): compile-time scale is memory too.
        Console.Error.WriteLine($"  {(now - _last).TotalMilliseconds,8:F1} ms  {(cpu - _lastCpu).TotalMilliseconds,8:F1} ms cpu  {(allocated - _lastAllocated) / 1048576.0,7:F1} MB alloc  gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}  rss {process.WorkingSet64 / 1048576,5} peak {process.PeakWorkingSet64 / 1048576,5} MB  {name}");
        _last = now;
        _lastAllocated = allocated;
        _lastCpu = cpu;
    }

    private static readonly bool s_color =
        !Console.IsErrorRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null && Environment.GetEnvironmentVariable("TERM") != "dumb";

    /// <summary>Roslyn-format diagnostics ("path(l,c): error ID: msg"), colored on a terminal like dotnet.</summary>
    /// <summary>A diagnostic formatted as an error (CompileError.Format), reported as a warning with the same code and text.</summary>
    private static string AsWarning(string text) =>
        text.StartsWith("error ", StringComparison.Ordinal) ? "warning " + text["error ".Length..] : text.Replace(": error ", ": warning ");

    private static void WriteDiagnostic(string text, bool isError)
    {
        if (!s_color) { Console.Error.WriteLine(text); return; }
        var marker = isError ? ": error " : ": warning ";
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        var color = isError ? "\e[1;31m" : "\e[1;33m";
        Console.Error.WriteLine(at < 0
            ? $"{color}{text}\e[0m"
            : $"\e[1m{text[..at]}\e[0m: {color}{marker[2..^1]}\e[0m {text[(at + marker.Length)..]}");
    }

    private static int Fail(string message)
    {
        WriteDiagnostic($"csharpc: error : {message}", isError: true);
        return 1;
    }
}
