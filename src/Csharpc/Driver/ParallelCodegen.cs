using System.Collections.Concurrent;
using System.Text;
using Csharpc.CodeGen;
using Csharpc.Llvm;
using Csharpc.Wasm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Parallel machine-code generation (docs/adr/0014-compile-time.md). The whole program is optimized
/// as one module, as before; only the backend, which works function by function, is split. After
/// optimization the module's functions are cut into contiguous partitions of similar size, each
/// partition is code-generated in its own LLVM context on its own thread, and the objects are linked
/// together like the runtime's.
///
/// Each partition is a copy of the optimized module in which the functions of the other partitions
/// are declarations (same name, type, calling convention and attributes: LLVM's
/// elim-avail-extern turns them into declarations in place). Partition 0 also keeps every global
/// variable, module-level asm and the llvm.* globals (and the functions those list); the other
/// partitions declare them. Symbols that were internal become hidden externals with a reserved
/// prefix, so they bind across the objects of this program only (and are stripped from the
/// executable as before). Nothing is optimized after the split, so the code is the same as in one
/// object; the partitioning depends on the module alone, never on the thread count, so the output is
/// the same at every -j.
///
/// The partitions share one bitcode image of the optimized module, written once; each thread
/// parses it into a context of its own, prunes it and emits it with a target machine of its own.
/// </summary>
public static class ParallelCodegen
{
    /// <summary>
    /// Instructions per partition: below ~2 such units the extra serialization costs more than the
    /// parallel backend saves (hello world stays one object).
    /// </summary>
    private const int UnitInstructions = 10_000;
    private const int MaxPartitions = 8;
    private const string Prefix = "__csp_";
    private const LLVMLinkage AvailableExternally = (LLVMLinkage)1;

    /// <summary>
    /// Emits the module as several objects in parallel, or returns null when it is too small to be
    /// worth splitting (or uses something the split doesn't handle: aliases, ifuncs). When it splits,
    /// the module is disposed once serialized. When <paramref name="lowerCoroutines"/> is set (-O0 with
    /// coroutines), presplitcoroutine functions are placed in a small dedicated partition and lowered
    /// after pruning so LLVM's cgscc(coro-split) does not build a call graph over the whole module.
    /// </summary>
    public static List<string>? TryEmit(LlvmModule module, TargetMachine target, string objectPathBase, Action<string>? log, bool lowerCoroutines = false, bool sectionPerFunction = false)
    {
        var m = module.Ref;
        if (!LLVMGetFirstGlobalAlias(m).IsNull || !LLVMGetFirstGlobalIFunc(m).IsNull) return null;

        // 1. Sizes, in module order.
        List<(LLVMValueRef Fn, int Size, bool IsCoro)> functions = [];
        long total = 0;
        var coroCount = 0;
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            var size = 0;
            var isCoro = lowerCoroutines && Ir.HasEnumAttribute(fn, "presplitcoroutine");
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    size++;
                    if (lowerCoroutines && !isCoro && Ir.IsCall(inst) && Ir.DirectCallee(inst) is { IsNull: false } callee
                        && TakeName(callee).StartsWith("llvm.coro.", StringComparison.Ordinal))
                        isCoro = true;
                }
            if (isCoro) coroCount++;
            functions.Add((fn, size, isCoro));
            total += size;
        }
        var count = Environment.GetEnvironmentVariable("CSHARPC_CODEGEN_UNITS") is { Length: > 0 } forced && int.TryParse(forced, out var n)
            ? n
            : (int)Math.Min(MaxPartitions, total / UnitInstructions);
        count = Math.Min(count, functions.Count);
        if (count < 2) return null;

        // 2. Partitions: contiguous runs of about total/count instructions. What llvm.used,
        // llvm.compiler.used and the constructor lists name stays with the globals, in partition 0,
        // under its own name (the linker may look for it: lld's symbol ordering file places
        // csrt_code_start/csrt_data_start, Hardening.SegmentOrder).
        // Non-pinned coroutines (-O0) go into a dedicated small partition so coro-split only builds a
        // LazyCallGraph over them instead of every function in the program (#665).
        HashSet<LLVMValueRef> pinned = [];
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            if (IsLlvmGlobal(g) && LLVMIsDeclaration(g) == 0)
                CollectGlobals(LLVMGetInitializer(g), pinned);
        var nonPinnedCoroCount = 0;
        var regularFnCount = 0;
        long regularTotal = 0, coroTotal = 0;
        foreach (var (fn, size, isCoro) in functions)
        {
            if (isCoro && !pinned.Contains(fn)) { nonPinnedCoroCount++; coroTotal += size; }
            else { regularFnCount++; regularTotal += size; }
        }
        var coroPartitions = nonPinnedCoroCount == 0 ? 0
            : regularFnCount == 0 ? count
            : (int)Math.Clamp((coroTotal * count + Math.Max(1, total) - 1) / Math.Max(1, total), 1, Math.Min(count - 1, nonPinnedCoroCount));
        var regularCount = count - coroPartitions;
        var partitionHasCoro = new bool[count];
        var owner = new Dictionary<LLVMValueRef, int>();
        long done = 0, coroDone = 0;
        foreach (var (fn, size, isCoro) in functions)
        {
            int p;
            if (isCoro && !pinned.Contains(fn) && coroPartitions > 0)
            {
                p = regularCount + (int)Math.Min(coroPartitions - 1, coroDone * coroPartitions / Math.Max(1, coroTotal));
                coroDone += size;
            }
            else
            {
                p = pinned.Contains(fn) ? 0 : (int)Math.Min(regularCount - 1, done * regularCount / Math.Max(1, regularTotal));
                done += size;
            }
            owner[fn] = p;
            if (isCoro) partitionHasCoro[p] = true;
        }

        // 3. Internal symbols become hidden externals, named (unnamed constants too) and prefixed.
        var anonymous = 0;
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn)) Externalize(fn, pinned, ref anonymous);
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            if (!IsLlvmGlobal(g)) Externalize(g, pinned, ref anonymous);
        var owned = new HashSet<string>[count];
        for (var i = 0; i < count; i++) owned[i] = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (fn, _, _) in functions) owned[owner[fn]].Add(TakeName(fn));
        functions.Clear();
        owner.Clear();

        var threads = Math.Min(count, Parallelism.Threads);
        log?.Invoke($"split into {count} partitions ({total} instructions{(coroCount > 0 ? $", {coroCount} coroutine(s)" : "")}), {threads} thread(s)");
        // 4. One bitcode image of the whole program; each partition parses it into its own context
        // and prunes it. The program module is freed first: the partitions reuse its memory.
        using var image = BitcodeImage.Write(m);
        log?.Invoke($"bitcode image {image.Size >> 20} MB, rss {Rss()} MB");
        module.Dispose();
        // The context's types, constants and metadata outlive the module and, for a closed world, take gigabytes (#463); nothing
        // in the program's context is used after this point (linking follows), and the partitions parse into contexts of their own.
        module.Context.Dispose();
        log?.Invoke($"program module and context freed, rss {Rss()} MB");
        if (MemoryBudget.ReturnFreedMemory()) log?.Invoke($"freed memory returned to the system, rss {Rss()} MB");
        threads = MemoryBudget.Workers(threads, image.Size, log,
            target.IsWasm ? MemoryBudget.WasmWorkerBytesPerImageByte : MemoryBudget.WorkerBytesPerImageByte);
        var objects = Enumerable.Range(0, count).Select(i => $"{objectPathBase}.{i}.o").ToList();
        var next = -1;
        var failures = new ConcurrentQueue<Exception>();
        void Work()
        {
            for (int i; (i = Interlocked.Increment(ref next)) < count && failures.IsEmpty;)
                try { EmitPartition(image, i, owned[i], partitionHasCoro[i], target, objects[i], log, sectionPerFunction); }
                catch (Exception e) { failures.Enqueue(e); }
        }
        // The calling thread is one of the workers; the others get a stack as large as the main
        // thread's (the backend recurses over deep expression DAGs).
        var helpers = Enumerable.Range(1, threads - 1)
            .Select(_ => new Thread(Work, maxStackSize: 16 << 20) { IsBackground = true, Name = "csharpc-codegen" }).ToList();
        foreach (var helper in helpers) helper.Start();
        Work();
        foreach (var helper in helpers) helper.Join();
        if (failures.TryDequeue(out var failure))
        {
            foreach (var o in objects) File.Delete(o);
            throw failure;
        }
        return objects;
    }

    private static void EmitPartition(BitcodeImage image, int partition, HashSet<string> owned, bool hasCoroutines, TargetMachine target, string path, Action<string>? log, bool sectionPerFunction)
    {
        var context = LLVMContextCreate();
        try
        {
            if (Environment.GetEnvironmentVariable("CSHARPC_KEEP_VALUE_NAMES") != "1")
                LLVMContextSetDiscardValueNames(context, 1);
            // A target machine must not emit two modules at once: one per partition.
            using var machine = target.CreateSibling();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            LLVMModuleRef m;
            lock (MemoryBudget.ParseGate)
            {
                clock.Restart();
                m = image.ParseLazy(context, "parallel code generation");
                log?.Invoke($"partition {partition} opened in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
                clock.Restart();
                try { Prune(m, partition, owned, machine); }
                catch { LLVMDisposeModule(m); throw; }
                MemoryBudget.ReturnFreedMemory();
                log?.Invoke($"partition {partition} pruned in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
            }
            try
            {
                if (hasCoroutines)
                {
                    clock.Restart();
                    LlvmModule.RunPasses(m, "coro-early,cgscc(coro-split),coro-cleanup,globaldce", machine);
                    if (!NanFolding.NegativeDefaultFor(machine.Triple))
                    {
                        NanFolding.KeepNegationBeforeProduct(m);
                        NanFolding.KeepMinMaxOrder(m);
                    }
                    log?.Invoke($"partition {partition} coroutines lowered in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
                }
                DropUnusedDeclarations(m);
                if (sectionPerFunction)
                {
                    ParallelOptimize.EmitAddrsig(m);
                    ParallelOptimize.SectionPerFunction(m);
                }
                clock.Restart();
                if (LLVMTargetMachineEmitToFile(machine.Ref, m, path, LLVMCodeGenFileType.Object, out var error) != 0)
                    throw new InvalidOperationException($"LLVM code generation failed: {TakeMessage(error)}");
                log?.Invoke($"partition {partition} emitted in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
            }
            finally { LLVMDisposeModule(m); }
        }
        finally { LLVMContextDispose(context); }
    }

    private static long Rss() => Environment.WorkingSet >> 20;

    /// <summary>Turns everything partition <paramref name="partition"/> doesn't own into declarations.</summary>
    private static void Prune(LLVMModuleRef m, int partition, HashSet<string> owned, TargetMachine target)
    {
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMIsDeclaration(fn) == 0 && !owned.Contains(TakeName(fn))) MakeAvailableExternally(fn);
        // Strip unowned function bodies before materializing owned functions so their bitcode blocks
        // are never parsed, while keeping every global alive until BitcodeReader finishes reading.
        LlvmModule.RunPasses(m, "elim-avail-extern", target);
        BitcodeImage.MaterializeDefinitions(m);
        if (partition != 0)
        {
            List<LLVMValueRef> llvmGlobals = [];
            for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            {
                if (LLVMIsDeclaration(g) != 0) continue;
                if (IsLlvmGlobal(g)) llvmGlobals.Add(g);
                else MakeAvailableExternally(g);
            }
            foreach (var g in llvmGlobals) LLVMDeleteGlobal(g);
            unsafe { LLVMSetModuleInlineAsm2(m, null, 0); }
            LlvmModule.RunPasses(m, "elim-avail-extern", target);
            DropUnusedDeclarations(m);
        }
    }

    /// <summary>
    /// Drops declarations with no IR uses, and converts remaining hidden thread_local declarations to
    /// default visibility. On ELF, LLVM's ELFAsmPrinter::doFinalization emits a .hidden directive for
    /// every declared hidden symbol even when backend lowering leaves zero relocations to it; for a
    /// thread_local global that produces a non-TLS undefined symbol which GNU ld.bfd rejects against
    /// the STT_TLS definition in partition 0 (#978). Only thread_local declarations are adjusted so
    /// non-TLS declarations keep direct non-PLT/non-GOT codegen; runtime TLS keeps direct TPOFF32 via
    /// its localexec TLS model and the owning partition's definition stays hidden.
    /// </summary>
    private static void DropUnusedDeclarations(LLVMModuleRef m)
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
        List<LLVMValueRef> unusedFns = [];
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMIsDeclaration(fn) != 0 && LLVMGetIntrinsicID(fn) == 0 && LLVMGetFirstUse(fn) == 0) unusedFns.Add(fn);
        foreach (var fn in unusedFns) LLVMDeleteFunction(fn);
    }

    private static void MakeAvailableExternally(LLVMValueRef value)
    {
        LLVMSetComdat(value, 0);
        LLVMSetLinkage(value, AvailableExternally);
    }

    private static void Externalize(LLVMValueRef value, HashSet<LLVMValueRef> keepName, ref int anonymous)
    {
        if (LLVMIsDeclaration(value) != 0 || LLVMGetLinkage(value) is not (LLVMLinkage.Internal or LLVMLinkage.Private)) return;
        var name = TakeName(value);
        // The prefix keeps a formerly internal symbol from clashing with a global of the same name in
        // another object of the link (the runtime's, libc's in --static builds). Names starting with
        // \x01 are verbatim assembler names (C asm labels).
        if (name.Length == 0) SetName(value, $"{Prefix}anon.{anonymous++}");
        else if (!keepName.Contains(value) && name[0] != '\x01') SetName(value, Prefix + name);
        LLVMSetLinkage(value, LLVMLinkage.External);
        LLVMSetVisibility(value, HiddenVisibility);
    }

    private static bool IsLlvmGlobal(LLVMValueRef global) => TakeName(global).StartsWith("llvm.", StringComparison.Ordinal);

    private static void SetName(LLVMValueRef value, string name) =>
        LLVMSetValueName2(value, name, (nuint)Encoding.UTF8.GetByteCount(name));

    /// <summary>The functions and variables a constant (an llvm.used list, a constructor table) refers to.</summary>
    private static void CollectGlobals(LLVMValueRef constant, HashSet<LLVMValueRef> globals)
    {
        if (constant.IsNull) return;
        if (!LLVMIsAGlobalValue(constant).IsNull) { globals.Add(constant); return; }
        var operands = LLVMGetNumOperands(constant);
        for (var i = 0u; i < operands; i++) CollectGlobals(LLVMGetOperand(constant, i), globals);
    }
}
