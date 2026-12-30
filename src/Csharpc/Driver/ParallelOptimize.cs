using System.Collections.Concurrent;
using System.Text;
using Csharpc.Llvm;
using Csharpc.Wasm;
using static Csharpc.Driver.PartitionHelpers;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Parallel optimization and code generation of large programs (docs/adr/0014-compile-time.md). The
/// optimization pipeline, run over the whole program, was most of a large build and ran on one
/// thread (TechEmpower's Platform entry: 80 of 140 s). Here the module is cut into partitions of
/// similar size before the pipeline; each partition is optimized and code-generated in its own LLVM
/// context on its own thread, and the objects are linked together, as ParallelCodegen does after a
/// whole-program optimization.
///
/// What crosses partitions:
/// - Calls: a partition gets an available_externally copy of every small function its code calls
///   (and theirs, a few levels down), so the inliner sees the same small callees it would see in
///   the whole program; larger callees are declarations. The copies are optimized in each partition
///   that imports them and dropped once inlining is done (elim-avail-extern, in the pipeline).
/// - Constant globals (string literals, static data) are copied the same way, so loads from them
///   still fold; mutable globals are declared outside the partition that owns them.
/// - A symbol stays internal when only its own partition refers to it; one that other partitions
///   refer to becomes a hidden external with a reserved prefix, as in ParallelCodegen.
/// - The type data TypeDataDetach parked is reattached in partition 0, which owns the stashes.
///
/// The partitioning depends on the module alone, never on the thread count, so the output is the
/// same at every -j.
/// </summary>
public static class ParallelOptimize
{
    /// <summary>Instructions per partition before optimization: smaller programs stay one module.</summary>
    private const long UnitInstructions = 200_000;
    private const int MaxPartitions = 24;
    /// <summary>Callees up to this size are copied into the partitions that call them.</summary>
    private const int ImportInstructions = 40;
    private const int ImportDepth = 2;
    private const string ColdPipeline = "coro-early,cgscc(coro-split),coro-cleanup,elim-avail-extern,function(simplifycfg,sroa,early-cse,sccp,instcombine<no-verify-fixpoint>,simplifycfg,dse,adce,simplifycfg),globaldce";

    private enum PartitionTier { Hot, Cold }

    public static bool Disabled => Environment.GetEnvironmentVariable("CSHARPC_OPT_UNITS") == "1";
    private static bool TieredEnabled(string pipeline) =>
        Environment.GetEnvironmentVariable("CSHARPC_OPT_TIERED") != "0"
        && pipeline is "default<O1>" or "default<O2>" or "default<O3>";

    public sealed class IrVerificationException(string? error, string? dumpPath) : Exception(error)
    {
        public string? Error { get; } = error;
        public string? DumpPath { get; } = dumpPath;
    }

    /// <summary>
    /// Optimizes the module with <paramref name="pipeline"/> and emits it as several objects, or
    /// returns null (nothing changed) when it is too small or uses what the split doesn't handle.
    /// When it splits, the module is disposed.
    /// </summary>
    public static List<string>? TryRun(LlvmModule module, TypeDataDetach.Detached detached, string pipeline, TargetMachine target,
        string objectPathBase, Action<string>? log, bool heapToStack = false, bool gcConcurrent = false, bool gcNursery = false,
        string? cacheDir = null, int optLevel = 2, int sizeLevel = 0, string? sanitize = null,
        bool pgoGenerate = false, bool pgoUse = false, bool sampleProfile = false, PgoProfile? pgoProfile = null,
        byte[]? extraFingerprint = null, string? outputPath = null)
    {
        if (Disabled) return null;
        var m = module.Ref;
        if (!LLVMGetFirstGlobalAlias(m).IsNull || !LLVMGetFirstGlobalIFunc(m).IsNull) return null;

        var detachedNames = detached.Names();
        var planClock = System.Diagnostics.Stopwatch.StartNew();
        var stablePartition = cacheDir is not null;
        if (BuildPlans(m, detachedNames.Globals, TieredEnabled(pipeline), stablePartition, pgoProfile) is not var (plans, count, total, importedCount, detachedShared)) return null;
        var threads = Math.Min(count, Parallelism.Threads);
        log?.Invoke($"optimize in {count} partitions ({total} instructions, {importedCount} imported functions, planned in {planClock.ElapsedMilliseconds} ms), {threads} thread(s)");

        var bitcodeClock = System.Diagnostics.Stopwatch.StartNew();
        using var image = BitcodeImage.Write(m);
        log?.Invoke($"bitcode image {image.Size >> 20} MB (written in {bitcodeClock.ElapsedMilliseconds} ms), rss {Rss()} MB");
        var freeClock = System.Diagnostics.Stopwatch.StartNew();
        module.Dispose();
        // The context's types, constants and metadata outlive the module and, for a closed world, take gigabytes (#463, #667);
        // nothing in the program's context is used after this point (linking follows), and the partitions parse into contexts of their own.
        module.Context.Dispose();
        // Reclaim the temporary planning graphs built by BuildPlans before sizing the worker pool when RSS is significant.
        if (Environment.WorkingSet >= MemoryBudget.BudgetBytes() / 2)
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        log?.Invoke($"program module and context freed in {freeClock.ElapsedMilliseconds} ms, rss {Rss()} MB");
        if (MemoryBudget.ReturnFreedMemory()) log?.Invoke($"freed memory returned to the system, rss {Rss()} MB");
        var workerFactor = MemoryBudget.WorkerBytesPerImageFor(count);
        threads = MemoryBudget.Workers(threads, image.Size, log, workerFactor);
        var parseSlots = MemoryBudget.ParseSlots(threads, image.Size, workerFactor);
        using var parseGate = new SemaphoreSlim(parseSlots, parseSlots);
        var objects = Enumerable.Range(0, count).Select(i => $"{objectPathBase}.{i}.o").ToList();
        // Schedule Hot partitions first so slow ones never become a tail straggler; link order stays 0..count-1.
        var schedule = Enumerable.Range(0, count)
            .OrderByDescending(i => plans[i].Tier == PartitionTier.Hot ? plans[i].Weight * 4 : plans[i].Weight)
            .ThenBy(i => i)
            .ToArray();
        var nextSlot = -1;
        var cacheHits = 0;
        var dumpClaimed = 0;
        var failures = new ConcurrentQueue<Exception>();
        void Work()
        {
            for (int slot; (slot = Interlocked.Increment(ref nextSlot)) < count && failures.IsEmpty;)
            {
                var i = schedule[slot];
                try
                {
                    if (RunPartition(image, i, plans[i], detachedNames, detachedShared, pipeline, target, objects[i], outputPath, ref dumpClaimed, log, heapToStack, gcConcurrent, gcNursery, parseGate, cacheDir, optLevel, sizeLevel, sanitize, pgoGenerate, pgoUse, sampleProfile, pgoProfile, extraFingerprint))
                        Interlocked.Increment(ref cacheHits);
                }
                catch (Exception e) { failures.Enqueue(e); }
            }
        }
        // The optimizer and the backend recurse deeply: helper threads get the main thread's stack size.
        var helpers = Enumerable.Range(1, threads - 1)
            .Select(_ => new Thread(Work, maxStackSize: 16 << 20) { IsBackground = true, Name = "csharpc-optimize" }).ToList();
        foreach (var helper in helpers) helper.Start();
        Work();
        foreach (var helper in helpers) helper.Join();
        if (failures.TryDequeue(out var failure))
        {
            foreach (var o in objects) File.Delete(o);
            throw failure;
        }
        if (cacheDir is not null)
            log?.Invoke($"cache: {cacheHits}/{count} partition(s) hit");
        return objects;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (PartitionPlan[] Plans, int Count, long Total, int ImportedCount, HashSet<string> DetachedShared)? BuildPlans(
        LLVMModuleRef m, List<(string Name, LLVMLinkage Linkage)> detachedGlobals, bool tiered, bool stablePartition, PgoProfile? pgoProfile)
    {
        // 0. Partitions refer to symbols by name: unnamed definitions get deterministic content-derived
        // names (they stay internal) so a local edit never renumbers unrelated partitions.
        var unnamedCounts = new Dictionary<ulong, int>();
        var constantRefs = new Dictionary<LLVMValueRef, LLVMValueRef[]>();
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            if (LLVMIsDeclaration(g) == 0 && NameLength(g) == 0)
                AssignUnnamedName(g, isGlobal: true, unnamedCounts);
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMIsDeclaration(fn) == 0 && NameLength(fn) == 0)
                AssignUnnamedName(fn, isGlobal: false, unnamedCounts);

        // 1. Defined functions in module order, their sizes and direct callees; then reverse use-list
        // walks over defined globals and functions collect cross-symbol references without scanning
        // every SSA/literal operand of every instruction.
        var functions = Ir.DefinedFunctions(m);
        var index = new Dictionary<LLVMValueRef, int>(functions.Count);
        for (var i = 0; i < functions.Count; i++) index[functions[i]] = i;
        var size = new int[functions.Count];
        var callees = new int[functions.Count][];
        var refLists = new List<LLVMValueRef>?[functions.Count];
        var seen = new HashSet<LLVMValueRef>();
        var calls = new HashSet<int>();
        long total = 0;
        for (var i = 0; i < functions.Count; i++)
        {
            calls.Clear();
            var n = 0;
            for (var bb = LLVMGetFirstBasicBlock(functions[i]); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    n++;
                    if (Ir.IsCall(inst) && Ir.DirectCallee(inst) is { IsNull: false } callee && index.TryGetValue(callee, out var c)) calls.Add(c);
                }
            // Personality functions attach to the Function rather than an Instruction operand.
            if (LLVMHasPersonalityFn(functions[i]) != 0 && LLVMGetPersonalityFn(functions[i]) is { IsNull: false } personality)
            {
                seen.Clear();
                CollectGlobals(personality, seen, constantRefs);
                if (seen.Count > 0) (refLists[i] ??= []).AddRange(seen);
            }
            size[i] = n;
            total += n;
            callees[i] = calls.Count == 0 ? [] : [.. calls];
        }
        var count = Environment.GetEnvironmentVariable("CSHARPC_OPT_UNITS") is { Length: > 0 } forced && int.TryParse(forced, out var units)
            ? units
            : (int)Math.Min(MaxPartitions, total / UnitInstructions);
        count = Math.Min(count, functions.Count);
        if (count < 2) return null;

        var globals = new List<LLVMValueRef>();
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g)) globals.Add(g);

        var lastSeen = new int[functions.Count];
        Array.Fill(lastSeen, -1);
        var visitedConst = new Dictionary<LLVMValueRef, int>();
        var constStack = new Stack<LLVMValueRef>();
        var symId = 0;
        void WalkUseList(LLVMValueRef node, LLVMValueRef sym, int id)
        {
            for (var use = LLVMGetFirstUse(node); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (user.IsNull) continue;
                if (!LLVMIsAInstruction(user).IsNull)
                {
                    var bb = LLVMGetInstructionParent(user);
                    if (bb.IsNull) continue;
                    var fn = LLVMGetBasicBlockParent(bb);
                    if (index.TryGetValue(fn, out var fnIdx) && lastSeen[fnIdx] != id)
                    {
                        lastSeen[fnIdx] = id;
                        (refLists[fnIdx] ??= []).Add(sym);
                    }
                }
                else if (LLVMIsAGlobalVariable(user).IsNull && LLVMIsAFunction(user).IsNull && LLVMIsConstant(user) != 0
                    && (!visitedConst.TryGetValue(user, out var prev) || prev != id))
                {
                    visitedConst[user] = id;
                    constStack.Push(user);
                }
            }
        }
        void WalkUses(LLVMValueRef sym)
        {
            var id = symId++;
            WalkUseList(sym, sym, id);
            while (constStack.Count > 0)
                WalkUseList(constStack.Pop(), sym, id);
        }
        foreach (var g in globals.Where(static g => LLVMIsDeclaration(g) == 0)) WalkUses(g);
        // TypeDataDetach turns detached tables into temporary declarations (reattached in partition 0),
        // so walk their uses too or ReferencedOutside misses cross-partition references to them.
        foreach (var (name, _) in detachedGlobals)
        {
            var g = LLVMGetNamedGlobal(m, name);
            if (!g.IsNull && LLVMIsDeclaration(g) != 0) WalkUses(g);
        }
        for (var i = 0; i < functions.Count; i++) WalkUses(functions[i]);
        var refs = new LLVMValueRef[functions.Count][];
        for (var i = 0; i < functions.Count; i++)
            refs[i] = refLists[i] is { Count: > 0 } list ? [.. list] : s_emptyGlobals;

        // 2. Owners: group functions by mangled type prefix so methods of the same type and instantiations of
        // the same generic definition land together (fewer cross-partition imports, better post-opt mergefunc).
        // What llvm.* lists name stays in partition 0.
        HashSet<LLVMValueRef> pinned = [];
        foreach (var g in globals)
            if (IsLlvmGlobal(g) && LLVMIsDeclaration(g) == 0)
                CollectGlobals(LLVMGetInitializer(g), pinned, constantRefs);
        var names = new string[functions.Count];
        for (var i = 0; i < functions.Count; i++) names[i] = TakeName(functions[i]);
        var fnOwner = new int[functions.Count];
        var ownedByPartition = new List<int>[count];
        var partitionTier = new PartitionTier[count];
        for (var p = 0; p < count; p++) ownedByPartition[p] = [];
        // Weight each function by a small per-function constant in addition to its instructions: partitions full of
        // tiny wrappers/runtime helpers otherwise take ~40 % longer in LLVM's per-function passes and SelectionDAG.
        const int PerFunctionWeight = 12;
        var hotPartitionCount = count;

        if (!tiered || count < 3)
        {
            if (stablePartition)
            {
                for (var i = 0; i < functions.Count; i++)
                {
                    var p = pinned.Contains(functions[i]) ? 0 : (int)(Fnv1a64(StableHashKey(names[i])) % (ulong)count);
                    fnOwner[i] = p;
                    ownedByPartition[p].Add(i);
                }
            }
            else
            {
                var order = Enumerable.Range(0, functions.Count)
                    .OrderBy(i => PartitionSortKey(names[i]), StringComparer.Ordinal)
                    .ThenBy(i => names[i], StringComparer.Ordinal)
                    .ThenBy(i => i)
                    .ToArray();
                long totalWeight = total + (long)functions.Count * PerFunctionWeight;
                long done = 0;
                foreach (var i in order)
                {
                    var p = pinned.Contains(functions[i]) ? 0 : (int)Math.Min(count - 1, done * count / totalWeight);
                    fnOwner[i] = p;
                    ownedByPartition[p].Add(i);
                    done += size[i] + PerFunctionWeight;
                }
            }
        }
        else
        {
            List<int> hotFns = [], coldFns = [];
            long hotWeight = 0, coldWeight = 0;
            for (var i = 0; i < functions.Count; i++)
            {
                var w = (long)size[i] + PerFunctionWeight;
                if (IsColdFunction(functions[i], names[i], pinned.Contains(functions[i]), pgoProfile))
                {
                    coldFns.Add(i);
                    coldWeight += w;
                }
                else
                {
                    hotFns.Add(i);
                    hotWeight += w;
                }
            }
            // Merge a tiny cold set so we never spend a full bitcode parse on a nearly empty partition.
            const long MinColdWeight = 60_000;
            if (coldWeight < MinColdWeight) { hotFns.AddRange(coldFns); hotWeight += coldWeight; coldFns.Clear(); coldWeight = 0; }

            var hasCold = coldFns.Count > 0;
            // Weight Cold partitions below Hot ones since ColdPipeline skips most middle-end optimization passes,
            // without starving Cold into a few huge llc stragglers.
            long hotCost = hotWeight;
            long coldCost = coldWeight * 3 / 4;
            long totalCost = Math.Max(1, hotCost + coldCost);
            int coldParts = hasCold ? Math.Clamp((int)Math.Round(count * (double)coldCost / totalCost), 1, Math.Max(1, count - 1)) : 0;
            int hotParts = Math.Max(1, count - coldParts);
            hotPartitionCount = hotParts;

            void AssignTier(List<int> list, long weight, int firstPart, int partCount, PartitionTier tier, bool pinToZero)
            {
                for (var k = 0; k < partCount; k++) partitionTier[firstPart + k] = tier;
                if (list.Count == 0) return;
                if (stablePartition)
                {
                    foreach (var i in list)
                    {
                        var p = pinToZero && pinned.Contains(functions[i]) ? 0
                            : firstPart + (int)(Fnv1a64(StableHashKey(names[i])) % (ulong)partCount);
                        fnOwner[i] = p;
                        ownedByPartition[p].Add(i);
                    }
                    return;
                }
                list.Sort((a, b) =>
                {
                    var cmp = StringComparer.Ordinal.Compare(PartitionSortKey(names[a]), PartitionSortKey(names[b]));
                    if (cmp != 0) return cmp;
                    cmp = StringComparer.Ordinal.Compare(names[a], names[b]);
                    return cmp != 0 ? cmp : a.CompareTo(b);
                });
                long done = 0;
                foreach (var i in list)
                {
                    var p = pinToZero && pinned.Contains(functions[i]) ? 0
                        : firstPart + (int)Math.Min(partCount - 1, done * partCount / Math.Max(1, weight));
                    fnOwner[i] = p;
                    ownedByPartition[p].Add(i);
                    done += size[i] + PerFunctionWeight;
                }
            }

            AssignTier(hotFns, hotWeight, 0, hotParts, PartitionTier.Hot, pinToZero: true);
            AssignTier(coldFns, coldWeight, hotParts, coldParts, PartitionTier.Cold, pinToZero: false);
        }

        // 3. Imports: Hot partitions get small callees up to ImportDepth levels down; Cold partitions
        // do not run the general inliner and only need alwaysinline helpers (e.g. concurrent barriers).
        var imports = new HashSet<int>[count];
        for (var p = 0; p < count; p++)
        {
            imports[p] = [];
            var isHot = partitionTier[p] == PartitionTier.Hot;
            if (!isHot) continue;
            var frontier = new List<int>(ownedByPartition[p]);
            for (var depth = 0; depth < ImportDepth && frontier.Count > 0; depth++)
            {
                var next = new List<int>();
                foreach (var f in frontier)
                    foreach (var c in callees[f])
                        if (fnOwner[c] != p
                            && (partitionTier[fnOwner[c]] == PartitionTier.Hot || Ir.HasEnumAttribute(functions[c], "alwaysinline"))
                            && Importable(functions[c], size[c])
                            && imports[p].Add(c))
                            next.Add(c);
                frontier = next;
            }
        }

        // 4. Globals: owned by the lowest partition whose code refers to them (partition 0 for the
        // llvm.* lists and anything only global initializers refer to); constants are copied into
        // the other partitions that refer to them.
        var referencedByInitializers = new HashSet<LLVMValueRef>();
        foreach (var g in globals)
            if (LLVMIsDeclaration(g) == 0)
                CollectGlobals(LLVMGetInitializer(g), referencedByInitializers, constantRefs);
        var globalOwner = new Dictionary<LLVMValueRef, int>(globals.Count);
        if (stablePartition)
        {
            var refPart = new Dictionary<LLVMValueRef, int>(globals.Count);
            for (var i = 0; i < functions.Count; i++)
            {
                var p = fnOwner[i];
                foreach (var r in refs[i])
                {
                    if (!refPart.TryGetValue(r, out var prev)) refPart[r] = p;
                    else if (prev != p) refPart[r] = -2;
                }
            }
            foreach (var g in globals)
            {
                if (LLVMIsDeclaration(g) != 0) continue;
                if (referencedByInitializers.Contains(g) || IsLlvmGlobal(g))
                {
                    globalOwner[g] = 0;
                    continue;
                }
                var gName = TakeName(g);
                if (!gName.StartsWith("_CN", StringComparison.Ordinal) && refPart.TryGetValue(g, out var onlyPart) && onlyPart >= 0)
                    globalOwner[g] = onlyPart;
                else
                    globalOwner[g] = (int)(Fnv1a64(StableHashKey(gName)) % (ulong)hotPartitionCount);
            }
        }
        else
        {
            foreach (var g in globals) if (LLVMIsDeclaration(g) == 0) globalOwner[g] = referencedByInitializers.Contains(g) || IsLlvmGlobal(g) ? 0 : int.MaxValue;
            for (var i = 0; i < functions.Count; i++)
            {
                var p = fnOwner[i];
                foreach (var r in refs[i])
                    if (globalOwner.TryGetValue(r, out var o) && p < o) globalOwner[r] = p;
            }
        }
        var globalsByPartition = new List<LLVMValueRef>[count];
        for (var p = 0; p < count; p++) globalsByPartition[p] = [];
        var copyableConstants = new HashSet<LLVMValueRef>();
        foreach (var g in globals)
        {
            if (!globalOwner.TryGetValue(g, out var o)) continue;
            if (o == int.MaxValue) globalOwner[g] = o = 0;
            globalsByPartition[o].Add(g);
            if (IsCopyableConstant(g)) copyableConstants.Add(g);
        }

        // 5. Which partitions refer to each symbol, from the bodies each partition keeps: its own
        // functions and globals, its imports, and the constants copied in for them (transitively).
        var referencedMask = count <= 64 ? new Dictionary<LLVMValueRef, ulong>(functions.Count + globalOwner.Count) : null;
        var referencedSets = count > 64 ? new Dictionary<LLVMValueRef, HashSet<int>>() : null;
        void Note(LLVMValueRef symbol, int p)
        {
            if (referencedMask is not null)
            {
                referencedMask.TryGetValue(symbol, out var mask);
                referencedMask[symbol] = mask | (1UL << p);
            }
            else
            {
                if (!referencedSets!.TryGetValue(symbol, out var set)) referencedSets[symbol] = set = [];
                set.Add(p);
            }
        }
        bool ReferencedOutside(LLVMValueRef symbol, int ownPartition)
        {
            if (referencedMask is not null)
            {
                if (!referencedMask.TryGetValue(symbol, out var mask)) return false;
                var ownBit = (uint)ownPartition < 64u ? 1UL << ownPartition : 0UL;
                return (mask & ~ownBit) != 0;
            }
            return referencedSets!.TryGetValue(symbol, out var set) && set.Any(p => p != ownPartition);
        }
        var copies = new HashSet<LLVMValueRef>[count];
        var initRefs = new HashSet<LLVMValueRef>();
        for (var p = 0; p < count; p++)
        {
            copies[p] = [];
            var pending = new Stack<LLVMValueRef>();
            void Refer(LLVMValueRef symbol)
            {
                Note(symbol, p);
                if (globalOwner.TryGetValue(symbol, out var o) && o != p && copyableConstants.Contains(symbol) && copies[p].Add(symbol))
                    pending.Push(symbol);
            }
            foreach (var i in ownedByPartition[p])
                foreach (var r in refs[i]) Refer(r);
            foreach (var i in imports[p])
            {
                Note(functions[i], p);
                foreach (var r in refs[i]) Refer(r);
            }
            foreach (var g in globalsByPartition[p])
            {
                initRefs.Clear();
                CollectGlobals(LLVMGetInitializer(g), initRefs, constantRefs);
                foreach (var r in initRefs) Refer(r);
            }
            while (pending.Count > 0)
            {
                initRefs.Clear();
                CollectGlobals(LLVMGetInitializer(pending.Pop()), initRefs, constantRefs);
                foreach (var r in initRefs) Refer(r);
            }
        }

        // 6. Shared internal symbols become hidden externals under one name in every partition.
        var anonymous = 0;
        for (var i = 0; i < functions.Count; i++)
            if (ReferencedOutside(functions[i], fnOwner[i])) Externalize(functions[i], pinned, $"{Prefix}opt.anon.", ref anonymous);
        foreach (var g in globals)
            if (globalOwner.TryGetValue(g, out var o) && !IsLlvmGlobal(g) && ReferencedOutside(g, o))
                Externalize(g, pinned, $"{Prefix}opt.anon.", ref anonymous);

        var detachedShared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, _) in detachedGlobals)
        {
            var g = LLVMGetNamedGlobal(m, name);
            if (!g.IsNull && ReferencedOutside(g, 0))
                detachedShared.Add(name);
        }

        var plans = new PartitionPlan[count];
        for (var p = 0; p < count; p++)
        {
            var tier = partitionTier[p];
            var plan = plans[p] = new PartitionPlan(ownedByPartition[p].Count + globalsByPartition[p].Count, imports[p].Count + copies[p].Count, tier);
            long weight = 0;
            foreach (var i in ownedByPartition[p])
            {
                plan.Owned.Add(functions[i]);
                weight += size[i] + PerFunctionWeight;
            }
            foreach (var i in imports[p])
            {
                plan.Imported.Add(functions[i]);
                weight += size[i] + PerFunctionWeight;
            }
            plan.Weight = weight;
            foreach (var g in globalsByPartition[p]) plan.Owned.Add(g);
            foreach (var g in copies[p]) plan.Imported.Add(g);
        }
        return (plans, count, total, imports.Sum(s => s.Count), detachedShared);
    }

    private sealed class PartitionPlan(int ownedCapacity, int importedCapacity, PartitionTier tier)
    {
        public Utf8NameSet Owned { get; } = new(ownedCapacity);
        public Utf8NameSet Imported { get; } = new(importedCapacity);
        public PartitionTier Tier { get; } = tier;
        public long Weight { get; set; }
    }

    private static bool IsColdFunction(LLVMValueRef fn, string name, bool isPinned, PgoProfile? pgoProfile)
    {
        if (isPinned || Ir.HasEnumAttribute(fn, "alwaysinline")) return false;
        // Keep profile-executed methods in Hot partitions so PGO never forces hot code into ColdPipeline/optsize.
        if (pgoProfile is not null && pgoProfile.TryGetFunctionCount(name, out var pgoCount) && pgoCount > 0) return false;
        if (Ir.HasEnumAttribute(fn, "cold") || Ir.HasEnumAttribute(fn, "minsize") || Ir.HasEnumAttribute(fn, "optsize"))
            return true;
        var def = MangledDefSpan(name);
        if (def.IsEmpty) return false;
        if (!TrySplitAssemblyAndPath(def, out var assembly, out var path)) return false;
        if (path.EndsWith("5cctorE", StringComparison.Ordinal)) return true;
        if (s_coldAssembliesLookup.Contains(assembly)) return true;
        if (assembly.IsEmpty)
        {
            foreach (var p in s_coldCoreLibPrefixes)
                if (StartsWithSegment(path, p)) return true;
        }
        if (assembly.IsEmpty && StartsWithSegment(path, "14CsharpcCoreLib8Upstream"))
            path = path["14CsharpcCoreLib8Upstream".Length..];
        if (assembly.IsEmpty || assembly.Equals("System", StringComparison.Ordinal) || assembly.StartsWith("System.", StringComparison.Ordinal))
        {
            foreach (var p in s_coldSystemPrefixes)
                if (StartsWithSegment(path, p)) return true;
            foreach (var s in s_coldFrameworkSegments)
                if (ContainsSegment(path, s)) return true;
            if (assembly.Equals("System.Text.Json", StringComparison.Ordinal))
                foreach (var s in s_coldJsonSegments)
                    if (ContainsSegment(path, s)) return true;
        }
        else if (assembly.StartsWith("Microsoft.", StringComparison.Ordinal))
        {
            foreach (var p in s_coldMicrosoftPrefixes)
                if (StartsWithSegment(path, p)) return true;
            foreach (var s in s_coldFrameworkSegments)
                if (ContainsSegment(path, s)) return true;
            if (assembly.StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal))
                foreach (var s in s_coldLoggingSegments)
                    if (ContainsSegment(path, s)) return true;
            if (assembly.StartsWith("Microsoft.AspNetCore.Hosting", StringComparison.Ordinal))
                foreach (var s in s_coldHostingSegments)
                    if (ContainsSegment(path, s)) return true;
            if (assembly.StartsWith("Microsoft.AspNetCore.Server.Kestrel", StringComparison.Ordinal))
            {
                if (StartsWithSegment(path, "6System3Net4Http")) return true;
                foreach (var s in s_coldKestrelSegments)
                    if (ContainsSegment(path, s)) return true;
            }
        }
        else if (assembly.Equals("Npgsql", StringComparison.Ordinal))
        {
            foreach (var s in s_coldNpgsqlSegments)
                if (ContainsSegment(path, s)) return true;
        }
        return false;
    }

    /// <summary>
    /// Returns the defining namespace/type/member prefix of a <c>_CN...E&lt;params&gt;</c> mangled name
    /// (up to and including its closing <c>E</c>), excluding the parameter-type list so cold-type
    /// patterns never match hot methods that merely take a cold type as a parameter.
    /// </summary>
    private static ReadOnlySpan<char> MangledDefSpan(string name)
    {
        if (!name.StartsWith("_CN", StringComparison.Ordinal)) return ReadOnlySpan<char>.Empty;
        // Bit (depth - 1) is 1 when the enclosing construct is a function pointer (Fp/Up), where '_' precedes param count.
        int pos = 3, depth = 1;
        ulong fpMask = 0;
        var afterN = true;
        while (pos < name.Length)
        {
            var c = name[pos];
            if (char.IsAsciiDigit(c))
            {
                if (!SkipLengthPrefixedUtf8(name, ref pos)) return ReadOnlySpan<char>.Empty;
                afterN = false;
            }
            else if (c == 'N')
            {
                if (depth < 64) fpMask &= ~(1UL << depth);
                depth++;
                pos++;
                afterN = true;
            }
            else if (c == 'I')
            {
                if (depth < 64) fpMask &= ~(1UL << depth);
                depth++;
                pos++;
                afterN = false;
            }
            else if (c is 'F' or 'U' && pos + 1 < name.Length && name[pos + 1] == 'p')
            {
                if (depth < 64) fpMask |= 1UL << depth;
                depth++;
                pos += 2;
                if (c == 'U')
                    while (pos < name.Length && char.IsAsciiDigit(name[pos])) pos++;
                afterN = false;
            }
            else if (c == 'A')
            {
                pos++;
                if (!afterN)
                    while (pos < name.Length && char.IsAsciiDigit(name[pos])) pos++;
                afterN = false;
            }
            else if (c == '_' && depth <= 64 && (fpMask & (1UL << (depth - 1))) != 0)
            {
                pos++;
                while (pos < name.Length && char.IsAsciiDigit(name[pos])) pos++;
                afterN = false;
            }
            else if (c == 'E')
            {
                pos++;
                if (--depth == 0) return name.AsSpan(0, pos);
                afterN = false;
            }
            else
            {
                pos++;
                afterN = false;
            }
        }
        return ReadOnlySpan<char>.Empty;
    }

    private static bool SkipLengthPrefixedUtf8(string name, ref int pos)
    {
        long bytes = 0;
        while (pos < name.Length && char.IsAsciiDigit(name[pos]))
        {
            bytes = bytes * 10 + (name[pos++] - '0');
            if (bytes > (long)(name.Length - pos) * 3) return false;
        }
        if (bytes <= 0) return false;
        while (bytes > 0 && pos < name.Length)
        {
            var c = name[pos];
            if (c < 0x80) { bytes -= 1; pos++; }
            else if (c < 0x800) { bytes -= 2; pos++; }
            else if (char.IsHighSurrogate(c) && pos + 1 < name.Length && char.IsLowSurrogate(name[pos + 1])) { bytes -= 4; pos += 2; }
            else { bytes -= 3; pos++; }
        }
        return bytes == 0;
    }

    private static bool TrySplitAssemblyAndPath(ReadOnlySpan<char> def, out ReadOnlySpan<char> assembly, out ReadOnlySpan<char> path)
    {
        assembly = default;
        path = default;
        if (!def.StartsWith("_CN", StringComparison.Ordinal)) return false;
        if (def.Length > 3 && def[3] == 'A')
        {
            var pos = 4;
            if (!TryReadLengthPrefixed(def, ref pos, out assembly)) return false;
            path = def[pos..];
            return true;
        }
        path = def[3..];
        return true;
    }

    private static bool TryReadLengthPrefixed(ReadOnlySpan<char> text, scoped ref int pos, out ReadOnlySpan<char> segment)
    {
        segment = default;
        long bytes = 0;
        var digits = 0;
        while (pos < text.Length && char.IsAsciiDigit(text[pos]))
        {
            digits++;
            bytes = bytes * 10 + (text[pos++] - '0');
            if (bytes > (long)(text.Length - pos) * 3) return false;
        }
        if (digits == 0 || bytes <= 0) return false;
        var start = pos;
        while (bytes > 0 && pos < text.Length)
        {
            var c = text[pos];
            if (c < 0x80) { bytes -= 1; pos++; }
            else if (c < 0x800) { bytes -= 2; pos++; }
            else if (char.IsHighSurrogate(c) && pos + 1 < text.Length && char.IsLowSurrogate(text[pos + 1])) { bytes -= 4; pos += 2; }
            else { bytes -= 3; pos++; }
        }
        if (bytes != 0) return false;
        segment = text[start..pos];
        return true;
    }

    private static bool StartsWithSegment(ReadOnlySpan<char> path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal)
        && (path.Length == prefix.Length || char.IsAsciiDigit(path[prefix.Length]) || path[prefix.Length] is 'E' or 'I');

    private const int MaxMangledDepth = 64;

    private static bool ContainsSegment(ReadOnlySpan<char> path, string token)
    {
        var pos = 0;
        while (pos < path.Length && path[pos] != 'E')
        {
            if (char.IsAsciiDigit(path[pos]))
            {
                var start = pos;
                if (!TryReadLengthPrefixed(path, ref pos, out _)) return false;
                if (path[start..pos].Equals(token, StringComparison.Ordinal)) return true;
            }
            else if (path[pos] == 'I')
            {
                if (!SkipGenericArgs(path, ref pos, depth: 0)) return false;
            }
            else
            {
                return false;
            }
        }
        return false;
    }

    private static bool SkipGenericArgs(ReadOnlySpan<char> text, scoped ref int pos, int depth)
    {
        if (depth >= MaxMangledDepth || pos >= text.Length || text[pos] != 'I') return false;
        pos++;
        while (pos < text.Length && text[pos] != 'E')
            if (!SkipType(text, ref pos, depth + 1)) return false;
        if (pos >= text.Length || text[pos] != 'E') return false;
        pos++;
        return true;
    }

    private static bool SkipType(ReadOnlySpan<char> text, scoped ref int pos, int depth)
    {
        if (depth >= MaxMangledDepth || pos >= text.Length) return false;
        var c = text[pos];
        switch (c)
        {
            case 'v' or 'b' or 'w' or 'a' or 'h' or 's' or 't' or 'i' or 'j' or 'l' or 'm' or 'f' or 'd' or 'u' or 'o':
                pos++;
                return true;
            case 'T':
                pos++;
                return TryReadLengthPrefixed(text, ref pos, out _);
            case 'A':
                pos++;
                while (pos < text.Length && char.IsAsciiDigit(text[pos])) pos++;
                return SkipType(text, ref pos, depth + 1);
            case 'P' or 'R':
                pos++;
                return SkipType(text, ref pos, depth + 1);
            case 'F' or 'U':
                if (pos + 1 >= text.Length || text[pos + 1] != 'p') return false;
                pos += 2;
                if (pos < text.Length && text[pos] == 'R') pos++;
                if (!SkipType(text, ref pos, depth + 1)) return false;
                if (pos >= text.Length || text[pos] != '_') return false;
                pos++;
                long paramCount = 0;
                var digits = 0;
                while (pos < text.Length && char.IsAsciiDigit(text[pos]))
                {
                    digits++;
                    paramCount = paramCount * 10 + (text[pos++] - '0');
                    if (paramCount > text.Length - pos) return false;
                }
                if (digits == 0) return false;
                for (long i = 0; i < paramCount; i++)
                {
                    if (pos < text.Length && text[pos] == 'R') pos++;
                    if (!SkipType(text, ref pos, depth + 1)) return false;
                }
                while (pos < text.Length && text[pos] != 'E')
                    if (!TryReadLengthPrefixed(text, ref pos, out _)) return false;
                if (pos >= text.Length || text[pos] != 'E') return false;
                pos++;
                return true;
            case 'N':
                pos++;
                if (pos < text.Length && text[pos] == 'A')
                {
                    pos++;
                    if (!TryReadLengthPrefixed(text, ref pos, out _)) return false;
                }
                while (pos < text.Length && text[pos] != 'E')
                {
                    if (char.IsAsciiDigit(text[pos]))
                    {
                        if (!TryReadLengthPrefixed(text, ref pos, out _)) return false;
                    }
                    else if (text[pos] == 'I')
                    {
                        if (!SkipGenericArgs(text, ref pos, depth + 1)) return false;
                    }
                    else
                    {
                        return false;
                    }
                }
                if (pos >= text.Length || text[pos] != 'E') return false;
                pos++;
                return true;
            default:
                return false;
        }
    }

    private static readonly string[] s_coldSystemPrefixes =
    [
        "6System2SR",
        "6System11Diagnostics5Debug", "6System11Diagnostics8Contract",
        "6System11Diagnostics10StackTrace", "6System11Diagnostics10StackFrame",
        "6System11Diagnostics7Tracing", "6System11Diagnostics7Metrics",
        "6System11Diagnostics16DiagnosticSource",
        "6System11Diagnostics7Process", "6System11Diagnostics15FileVersionInfo",
        "6System3Net4Http", "6System3Net14NetEventSource",
        "6System8Security12Cryptography16X509Certificates", "6System8Security12Cryptography4Pkcs",
        "6System8Security12Cryptography4Asn1", "6System8Security12Cryptography3Pem",
        "6System8Security12Cryptography3RSA", "6System8Security12Cryptography5ECDsa",
        "6System8Security12Cryptography3DSA", "6System8Security12Cryptography4Cose",
        "6System8Security12Cryptography3Xml",
        "6System8Numerics20BigIntegerCalculator", "6System8Numerics10BigInteger",
        "6System7Formats4Asn1",
        "6System13Globalization11CultureData", "6System13Globalization12CalendarData",
        "6System13Globalization10IdnMapping", "6System12TimeZoneInfo", "6System13DateTimeParse",
        "6System14ComponentModel", "6System12Transactions", "6System7Runtime13Serialization",
        "6System3Xml", "6System7Drawing", "6System7Console", "6System7CodeDom",
        "6System4Linq11Expressions", "6System9Resources", "6System2IO17FileSystemWatcher",
        "6System11Collections11ObjectModel", "6System10Reflection",
        "6System13Globalization11CompareInfo", "6System13Globalization18DateTimeFormatInfo",
        "6System13Globalization16NumberFormatInfo", "6System13Globalization8TextInfo",
        "6System13Globalization17GregorianCalendar",
        "6System13Globalization13TimeSpanParse",
        "6System11Collections7Generic16SortedDictionary",
        "6System11Collections7Generic10SortedList",
        "6System11Collections7Generic9SortedSet",
        "6System11Collections7Generic10LinkedList",
        "6System11Collections7Generic13PriorityQueue",
        "6System11Collections7Generic20CollectionExtensions",
    ];

    private static readonly string[] s_coldCoreLibPrefixes =
    [
        "14CsharpcCoreLib11ArrayChecks",
        "14CsharpcCoreLib21RuntimeMethodInfoImpl",
        "14CsharpcCoreLib23RuntimePropertyInfoImpl",
        "14CsharpcCoreLib20RuntimeFieldInfoImpl",
        "14CsharpcCoreLib20RuntimeEventInfoImpl",
        "14CsharpcCoreLib26RuntimeConstructorInfoImpl",
        "14CsharpcCoreLib23CustomAttributeDataImpl",
        "14CsharpcCoreLib30RuntimeCustomAttributeDataImpl",
        "14CsharpcCoreLib32CustomAttributeExtensionsMembers",
        "14CsharpcCoreLib19ResourceManagerImpl",
        "14CsharpcCoreLib14StackTraceImpl",
        "14CsharpcCoreLib19UpstreamCultureInfo",
        "14CsharpcCoreLib24UpstreamTaskEventSources",
        "14CsharpcCoreLib14MemberInfoImpl",
        "14CsharpcCoreLib17ParameterInfoImpl",
    ];

    private static readonly string[] s_coldJsonSegments =
    [
        "8JsonNode", "10JsonObject", "9JsonArray", "9JsonValue", "11JsonValue`1", "10JsonSchema",
        "27DefaultJsonTypeInfoResolver", "28ReflectionEmitMemberAccessor",
    ];

    private static readonly string[] s_coldMicrosoftPrefixes =
    [
        "9Microsoft10Extensions13Configuration",
        "9Microsoft10Extensions7Hosting",
        "9Microsoft10Extensions13FileProviders",
        "9Microsoft10Extensions18FileSystemGlobbing",
        "9Microsoft10AspNetCore12Certificates",
        "9Microsoft10AspNetCore14DataProtection",
    ];

    private static readonly string[] s_coldFrameworkSegments =
    [
        "11ThrowHelper", "11EventSource", "11EtwProvider",
    ];

    private static readonly string[] s_coldLoggingSegments =
    [
        "13ConsoleLogger", "11DebugLogger", "14EventLogLogger", "17EventSourceLogger",
        "14LoggingBuilder", "13LoggerFactory",
    ];

    private static readonly HashSet<string> s_coldAssemblies = new(StringComparer.Ordinal)
    {
        "System.ComponentModel.TypeConverter",
        "System.Formats.Asn1",
        "System.Diagnostics.Process",
        "System.Diagnostics.FileVersionInfo",
        "System.Diagnostics.EventLog",
        "System.Diagnostics.TraceSource",
        "System.Net.Http",
        "System.Transactions.Local",
        "System.Linq.Expressions",
        "System.Private.Xml",
        "System.Private.Xml.Linq",
        "System.Xml.XmlSerializer",
        "System.Xml.ReaderWriter",
        "System.Xml.XDocument",
        "System.Xml.XPath",
        "System.Drawing.Primitives",
        "System.Security.Cryptography",
        "System.Security.Cryptography.Pkcs",
        "System.Security.Cryptography.Xml",
        "System.Reflection.Metadata",
        "System.ComponentModel.Annotations",
        "System.IO.Pipes",
        "System.Net.NameResolution",
        "System.Net.NetworkInformation",
        "System.Net.WebSockets",
        "System.Net.Requests",
        "System.Net.WebHeaderCollection",
        "System.Security.Claims",
        "System.Security.AccessControl",
        "System.Security.Principal.Windows",
        "System.IO.FileSystem.AccessControl",
        "System.Threading.AccessControl",
        "System.Runtime.Serialization.Primitives",
        "System.Runtime.Serialization.Formatters",
        "Microsoft.Win32.Registry",
        "System.Net.Security",
        "System.Runtime.Numerics",
        "System.Private.Uri",
        "System.Diagnostics.DiagnosticSource",
        "Microsoft.Extensions.Hosting",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Options",
        "Microsoft.Extensions.Logging",
        "Microsoft.Extensions.Logging.Abstractions",
        "Microsoft.Extensions.Diagnostics",
        "Microsoft.Extensions.Localization",
        "Microsoft.Extensions.WebEncoders",
        "Microsoft.Extensions.Validation",
        "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Routing",
        "Microsoft.AspNetCore.Authentication",
        "Microsoft.AspNetCore.Authentication.Abstractions",
        "Microsoft.AspNetCore.Authentication.Core",
        "Microsoft.AspNetCore.Authorization",
        "Microsoft.AspNetCore.Authorization.Policy",
        "Microsoft.AspNetCore.Cors",
        "Microsoft.AspNetCore.HostFiltering",
        "Microsoft.AspNetCore.HttpOverrides",
        "Microsoft.AspNetCore.StaticFiles",
        "Microsoft.AspNetCore.StaticAssets",
        "Microsoft.AspNetCore.Antiforgery",
        "Microsoft.AspNetCore.Mvc.Core",
        "Microsoft.AspNetCore.Mvc.Abstractions",
        "Microsoft.AspNetCore.Mvc.DataAnnotations",
        "Microsoft.AspNetCore.Mvc.ViewFeatures",
        "Microsoft.AspNetCore.Mvc.Razor",
        "Microsoft.AspNetCore.Razor",
        "Microsoft.AspNetCore.Razor.Runtime",
        "Microsoft.AspNetCore.Components",
        "Microsoft.AspNetCore.Components.Web",
        "Microsoft.AspNetCore.Components.Endpoints",
        "Microsoft.AspNetCore.Components.Authorization",
        "Microsoft.AspNetCore.Components.Forms",
        "Microsoft.JSInterop",
        "Microsoft.Extensions.Configuration",
        "Microsoft.Extensions.Configuration.Binder",
        "Microsoft.Extensions.Configuration.CommandLine",
        "Microsoft.Extensions.Configuration.EnvironmentVariables",
        "Microsoft.Extensions.Configuration.FileExtensions",
        "Microsoft.Extensions.Configuration.Json",
        "Microsoft.Extensions.Configuration.UserSecrets",
        "Microsoft.Extensions.FileProviders.Physical",
        "Microsoft.Extensions.FileProviders.Composite",
        "Microsoft.Extensions.FileSystemGlobbing",
        "Microsoft.Extensions.Logging.Console",
        "Microsoft.Extensions.Logging.Debug",
        "Microsoft.Extensions.Logging.EventLog",
        "Microsoft.Extensions.Logging.EventSource",
        "Microsoft.Extensions.Logging.Configuration",
        "Microsoft.AspNetCore.DataProtection",
        "Microsoft.AspNetCore.DataProtection.Extensions",
        "Microsoft.AspNetCore.Cryptography.Internal",
        "Microsoft.AspNetCore.Server.IIS",
        "Microsoft.AspNetCore.Server.IISIntegration",
        "Microsoft.AspNetCore.Server.HttpSys",
        "Microsoft.AspNetCore.Diagnostics",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> s_coldAssembliesLookup =
        s_coldAssemblies.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly string[] s_coldHostingSegments =
    [
        "21GenericWebHostBuilder", "21GenericWebHostService", "14WebHostOptions", "21ErrorPageModelBuilder",
    ];

    private static readonly string[] s_coldKestrelSegments =
    [
        "26KestrelConfigurationLoader", "5Http2", "5Http3", "12WebTransport", "5Https",
        "13AddressBinder", "19ConfigurationReader", "22CertificatePathWatcher", "18SniOptionsSelector",
        "17KestrelServerImpl", "20KestrelServerOptions", "13ListenOptions", "18KestrelEventSource",
        "14KestrelMetrics", "17CertificateLoader",
        "10WebSockets", "12KestrelTrace", "12TlsHandshake", "14QuicConnection", "13QuicTransport",
        "21QuicTransportNotFound", "19KestrelServerLimits", "25ServerAddressesCollection",
        "22ServerAddressesFeature",
    ];

    private static readonly string[] s_coldNpgsqlSegments =
    [
        "29NpgsqlConnectionStringBuilder", "17ResolverFactories", "25TypeInfoMappingCollection",
        "20PostgresDatabaseInfo", "27NpgsqlSlimDataSourceBuilder", "23NpgsqlDataSourceBuilder",
        "17NpgsqlEventSource", "28NpgsqlEventSourceDataSources",
        "14ArrayConverter", "16ArrayConverter`1", "27PolymorphicArrayConverter`1",
        "19ArrayByteaConverter", "25ArrayBasedTextConverter`1",
        "14RangeConverter", "16RangeConverter`1", "18RangeTypeConverter", "21MultirangeConverter`1",
        "18CompositeConverter", "20CompositeConverter`1",
        "14LTreeConverter", "15HstoreConverter", "17HstoreConverter`1",
        "26BigIntegerNumericConverter", "16MoneyConverter`1",
        "19NpgsqlCidrConverter", "19NpgsqlInetConverter",
        "12BoxConverter", "15CircleConverter", "13LineConverter", "20LineSegmentConverter",
        "13PathConverter", "14PointConverter", "16PolygonConverter",
        "13JsonConverter", "15JsonConverter`1", "15JsonConverter`2",
        "18BitStringConverter", "26BitArrayBitStringConverter", "29BitVector32BitStringConverter",
        "22BoolBitStringConverter", "24StringBitStringConverter",
        "23NpgsqlIntervalConverter", "25TimeSpanIntervalConverter",
        "21DateOnlyDateConverter", "21TimeOnlyTimeConverter",
        "30VersionPrefixedTextConverter`1", "17RecordConverter`1",
        "11Replication", "20NpgsqlBinaryImporter", "20NpgsqlBinaryExporter",
        "20NpgsqlCopyTextWriter", "20NpgsqlCopyTextReader",
        "18PgTypeInfoResolver",
    ];

    private static void MarkColdOptSize(LLVMModuleRef m, LLVMContextRef context)
    {
        var optsize = LLVMGetEnumAttributeKindForName("optsize", 7);
        var minsize = LLVMGetEnumAttributeKindForName("minsize", 7);
        var optnone = LLVMGetEnumAttributeKindForName("optnone", 7);
        var optsizeAttr = LLVMCreateEnumAttribute(context, optsize, 0);
        var minsizeAttr = LLVMCreateEnumAttribute(context, minsize, 0);
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone).Handle != 0) continue;
            if (LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, optsize).Handle == 0)
                LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, optsizeAttr);
            if (LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, minsize).Handle == 0)
                LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, minsizeAttr);
        }
    }

    /// <summary>
    /// Flat UTF-8 symbol-name set populated in <see cref="BuildPlans"/> and queried read-only from
    /// every partition's <see cref="Prune"/> without allocating or UTF-16-decoding per LLVM symbol.
    /// </summary>
    private sealed class Utf8NameSet
    {
        private byte[] _bytes;
        private int _byteLen;
        private (int Offset, int Length, uint Hash)[] _entries;
        private int _count;
        private int[] _buckets; // 1-based index into _entries; 0 = empty

        public Utf8NameSet(int expectedCount)
        {
            var cap = 16;
            var target = Math.Min((long)Math.Max(0, expectedCount) * 2, 1 << 28);
            while (cap < target) cap <<= 1;
            _buckets = new int[cap];
            _entries = new (int, int, uint)[Math.Max(16, expectedCount)];
            _bytes = new byte[Math.Max(256, (int)Math.Min((long)Math.Max(0, expectedCount) * 32, 4 << 20))];
        }

        public unsafe void Add(LLVMValueRef value)
        {
            var ptr = LLVMGetValueName2(value, out var len);
            var span = ptr == 0 || len == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>((void*)ptr, checked((int)len));
            Add(span);
        }

        public void Add(ReadOnlySpan<byte> name)
        {
            var hash = Hash(name);
            var mask = _buckets.Length - 1;
            var slot = (int)(hash & (uint)mask);
            while (true)
            {
                var idx = _buckets[slot] - 1;
                if (idx < 0) break;
                ref var e = ref _entries[idx];
                if (e.Hash == hash && e.Length == name.Length && name.SequenceEqual(_bytes.AsSpan(e.Offset, e.Length))) return;
                slot = (slot + 1) & mask;
            }
            if ((_count + 1) * 4L >= _buckets.Length * 3L)
            {
                GrowBuckets();
                mask = _buckets.Length - 1;
                slot = (int)(hash & (uint)mask);
                while (_buckets[slot] != 0) slot = (slot + 1) & mask;
            }
            if (_count == _entries.Length) Array.Resize(ref _entries, _entries.Length * 2);
            var offset = _byteLen;
            var required = checked(offset + name.Length);
            if (required > _bytes.Length)
                Array.Resize(ref _bytes, (int)Math.Max(Math.Min((long)_bytes.Length * 2, Array.MaxLength), required));
            name.CopyTo(_bytes.AsSpan(offset));
            _byteLen = offset + name.Length;
            _entries[_count] = (offset, name.Length, hash);
            _buckets[slot] = ++_count;
        }

        public unsafe bool Contains(LLVMValueRef value)
        {
            var ptr = LLVMGetValueName2(value, out var len);
            var name = ptr == 0 || len == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>((void*)ptr, checked((int)len));
            var hash = Hash(name);
            var mask = _buckets.Length - 1;
            var slot = (int)(hash & (uint)mask);
            while (true)
            {
                var idx = _buckets[slot] - 1;
                if (idx < 0) return false;
                ref var e = ref _entries[idx];
                if (e.Hash == hash && e.Length == name.Length && name.SequenceEqual(_bytes.AsSpan(e.Offset, e.Length))) return true;
                slot = (slot + 1) & mask;
            }
        }

        private void GrowBuckets()
        {
            var next = new int[_buckets.Length * 2];
            var mask = next.Length - 1;
            for (var i = 0; i < _count; i++)
            {
                var slot = (int)(_entries[i].Hash & (uint)mask);
                while (next[slot] != 0) slot = (slot + 1) & mask;
                next[slot] = i + 1;
            }
            _buckets = next;
        }

        private static uint Hash(ReadOnlySpan<byte> data)
        {
            var h = 2166136261u;
            foreach (var b in data) h = (h ^ b) * 16777619u;
            return h;
        }
    }

    private static bool Importable(LLVMValueRef fn, int size) =>
        !Ir.HasEnumAttribute(fn, "presplitcoroutine") && !Ir.HasEnumAttribute(fn, "noinline") && !Ir.HasEnumAttribute(fn, "optnone")
        && (Ir.HasEnumAttribute(fn, "alwaysinline")
            || (!Ir.HasEnumAttribute(fn, "cold") && !Ir.HasEnumAttribute(fn, "minsize") && size <= ImportInstructions));

    private static unsafe bool IsCopyableConstant(LLVMValueRef g)
    {
        if (!LLVMIsAFunction(g).IsNull || LLVMIsDeclaration(g) != 0 || LLVMIsGlobalConstant(g) == 0 || LLVMIsThreadLocal(g) != 0 || IsLlvmGlobal(g))
            return false;
        // Generated code never folds constant loads from compiler/runtime metadata tables (method tables,
        // interface maps, generic dictionaries, stack-trace sites, compressed reflection/typeinfo blobs);
        // keep only string/RVA/array-init and C runtime constant lookup tables copyable across partitions.
        var ptr = LLVMGetValueName2(g, out var len);
        if (ptr == 0 || len == 0) return true;
        var name = new ReadOnlySpan<byte>((void*)ptr, checked((int)len));
        return !name.StartsWith("csharpc."u8)
            && !name.StartsWith("csrt."u8)
            && !name.StartsWith("_CN"u8);
    }

    private static long Rss() => Environment.WorkingSet >> 20;

    private static string PartitionSortKey(string name)
    {
        // _CN<utf8-byte-len><seg>...: group by leading namespace/type segments (up to 3) so same-type methods and
        // generic instantiations of the same definition stay in the same partition.
        if (!name.StartsWith("_CN", StringComparison.Ordinal)) return name;
        int pos = 3, segs = 0, end = 3;
        if (pos < name.Length && name[pos] == 'A')
        {
            pos++;
            if (!SkipLengthPrefixedUtf8(name, ref pos)) return name;
            end = pos;
        }
        while (pos < name.Length && char.IsAsciiDigit(name[pos]) && segs < 3)
        {
            long bytes = 0;
            while (pos < name.Length && char.IsAsciiDigit(name[pos]))
            {
                bytes = bytes * 10 + (name[pos++] - '0');
                if (bytes > (long)(name.Length - pos) * 3) return segs > 0 ? name[..end] : name;
            }
            if (bytes <= 0) break;
            while (bytes > 0 && pos < name.Length)
            {
                var c = name[pos];
                if (c < 0x80) { bytes -= 1; pos++; }
                else if (c < 0x800) { bytes -= 2; pos++; }
                else if (char.IsHighSurrogate(c) && pos + 1 < name.Length && char.IsLowSurrogate(name[pos + 1])) { bytes -= 4; pos += 2; }
                else { bytes -= 3; pos++; }
            }
            if (bytes != 0) return segs > 0 ? name[..end] : name;
            end = pos;
            segs++;
        }
        return segs > 0 ? name[..end] : name;
    }

    private static string StableHashKey(string name)
    {
        // Cluster by namespace family (matching PartitionSortKey locality so sibling types and helpers
        // share a partition and avoid cross-partition import blowup), subdividing only the giant
        // namespaces by declaring type (dropping generic args and the final method segment).
        var def = MangledDefSpan(name);
        if (def.IsEmpty || !TrySplitAssemblyAndPath(def, out var assembly, out var path)) return name;
        if (assembly.IsEmpty && StartsWithSegment(path, "14CsharpcCoreLib8Upstream"))
            path = path["14CsharpcCoreLib8Upstream".Length..];

        var isCoreLib = assembly.IsEmpty && StartsWithSegment(path, "14CsharpcCoreLib");
        var isGiantNamespace = isCoreLib
            || IsGiantSystemOrFrameworkNamespace(assembly, path);
        var targetSegs = isGiantNamespace ? (isCoreLib ? 2 : 4) : 3;
        int pos = 0, end = 0, lastStart = 0, segs = 0;
        while (pos < path.Length && path[pos] != 'E' && segs < targetSegs)
        {
            if (char.IsAsciiDigit(path[pos]))
            {
                lastStart = pos;
                if (!TryReadLengthPrefixed(path, ref pos, out _)) break;
                end = pos;
                if (pos < path.Length && path[pos] == 'I')
                {
                    if (!SkipGenericArgs(path, ref pos, depth: 0)) break;
                }
                segs++;
            }
            else if (path[pos] == 'I')
            {
                if (!SkipGenericArgs(path, ref pos, depth: 0)) break;
            }
            else break;
        }
        // Avoid including the final method name when a short path only had 1-2 segments before the method.
        if (segs == 0) return def.ToString();
        var keyPath = pos < path.Length && path[pos] == 'E' && segs >= 2 && lastStart > 0 ? path[..lastStart] : path[..end];
        return assembly.IsEmpty ? keyPath.ToString() : string.Concat(assembly, "/", keyPath);
    }

    private static bool IsGiantSystemOrFrameworkNamespace(ReadOnlySpan<char> assembly, ReadOnlySpan<char> path)
    {
        if (StartsWithSegment(path, "6System11Collections7Generic")) return true;
        if (StartsWithSegment(path, "6System11Collections10Concurrent")) return true;
        if (assembly.Equals("Npgsql", StringComparison.Ordinal)) return StartsWithSegment(path, "6Npgsql8Internal");
        if (assembly.StartsWith("Microsoft.AspNetCore.Server", StringComparison.Ordinal))
            return StartsWithSegment(path, "9Microsoft10AspNetCore6Server");
        return false;
    }

    private static void AssignUnnamedName(LLVMValueRef value, bool isGlobal, Dictionary<ulong, int> disambig)
    {
        var hash = 14695981039346656037UL;
        void Mix(ulong x) { hash = (hash ^ x) * 1099511628211UL; }
        void MixName(LLVMValueRef v)
        {
            var n = TakeName(v);
            foreach (var ch in n) Mix(ch);
        }
        if (isGlobal)
        {
            Mix(1);
            Mix((ulong)LLVMIsGlobalConstant(value));
            Mix((ulong)LLVMGetAlignment(value));
            var init = LLVMGetInitializer(value);
            if (!init.IsNull) HashConstant(init, 0, ref hash);
        }
        else
        {
            Mix(2);
            Mix(LLVMCountParams(value));
            uint bbs = 0, insts = 0;
            for (var bb = LLVMGetFirstBasicBlock(value); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                bbs++;
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    insts++;
                    Mix((ulong)LLVMGetInstructionOpcode(inst));
                    if (insts <= 32 && Ir.IsCall(inst) && Ir.DirectCallee(inst) is { IsNull: false } callee)
                        MixName(callee);
                }
            }
            Mix(bbs);
            Mix(insts);
        }
        var seq = disambig.TryGetValue(hash, out var prev) ? prev + 1 : 0;
        disambig[hash] = seq;
        SetName(value, $"{Prefix}opt.unnamed.{hash:x16}.{seq}");
    }

    private static unsafe void HashConstant(LLVMValueRef constant, int depth, ref ulong hash)
    {
        if (constant.IsNull || depth > 6) return;
        hash = (hash ^ (ulong)LLVMGetTypeKind(LLVMTypeOf(constant))) * 1099511628211UL;
        if (!LLVMIsAGlobalValue(constant).IsNull)
        {
            var n = TakeName(constant);
            foreach (var ch in n) hash = (hash ^ ch) * 1099511628211UL;
            return;
        }
        if (!LLVMIsAConstantInt(constant).IsNull)
        {
            hash = (hash ^ LLVMConstIntGetZExtValue(constant)) * 1099511628211UL;
            return;
        }
        if (!LLVMIsAConstantDataSequential(constant).IsNull && LLVMIsConstantString(constant) != 0)
        {
            var ptr = LLVMGetAsString(constant, out var len);
            hash = (hash ^ len) * 1099511628211UL;
            var take = Math.Min(len, (nuint)64);
            for (nuint i = 0; i < take; i++) hash = (hash ^ ptr[i]) * 1099511628211UL;
            return;
        }
        var operands = LLVMGetNumOperands(constant);
        hash = (hash ^ (ulong)operands) * 1099511628211UL;
        for (var i = 0u; i < operands && i < 16; i++)
            HashConstant(LLVMGetOperand(constant, i), depth + 1, ref hash);
    }

    private static ulong Fnv1a64(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var ch in text)
        {
            hash = (hash ^ (byte)ch) * 1099511628211UL;
            hash = (hash ^ (byte)(ch >> 8)) * 1099511628211UL;
        }
        return hash;
    }

    private static bool RunPartition(BitcodeImage image, int partition, PartitionPlan plan,
        (List<(string Name, LLVMLinkage Linkage)> Globals, List<string> PreviousUsed) detached, HashSet<string> detachedShared, string pipeline, TargetMachine target, string path, string? outputPath, ref int dumpClaimed, Action<string>? log,
        bool heapToStack, bool gcConcurrent, bool gcNursery, SemaphoreSlim parseGate, string? cacheDir, int optLevel, int sizeLevel, string? sanitize,
        bool pgoGenerate, bool pgoUse, bool sampleProfile, PgoProfile? pgoProfile, byte[]? extraFingerprint)
    {
        var context = LLVMContextCreate();
        try
        {
            if (Environment.GetEnvironmentVariable("CSHARPC_KEEP_VALUE_NAMES") != "1")
                LLVMContextSetDiscardValueNames(context, 1);
            var optOverride = plan.Tier == PartitionTier.Cold ? (LLVMCodeGenOptLevel?)LLVMCodeGenOptLevel.Less : null;
            using var machine = target.CreateSibling(optOverride);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            LLVMModuleRef m;
            parseGate.Wait();
            try
            {
                clock.Restart();
                m = image.ParseLazy(context, "parallel optimization");
                log?.Invoke($"partition {partition} ({plan.Tier}) opened in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
                clock.Restart();
                try { Prune(m, partition, plan, machine); }
                catch { LLVMDisposeModule(m); throw; }
                MemoryBudget.ReturnFreedMemory();
                log?.Invoke($"partition {partition} ({plan.Tier}) pruned in {clock.ElapsedMilliseconds} ms, rss {Rss()} MB");
            }
            finally { parseGate.Release(); }
            try
            {
                // Per partition: the wrapper is private to each one, so it survives elim-avail-extern where csrt_alloc is only imported.
                var isHot = plan.Tier == PartitionTier.Hot;
                var partPipeline = Pgo.BuildPipeline(isHot ? pipeline : ColdPipeline, pgoGenerate, pgoUse, sampleProfile);
                var linux = target.Triple.Contains("linux", StringComparison.Ordinal);
                string? cacheKey = null;
                if (cacheDir is not null)
                {
                    clock.Restart();
                    cacheKey = ObjectCache.ComputeKey(m, machine, partPipeline, optLevel, sizeLevel, isHot,
                        isHot && heapToStack, gcConcurrent, gcNursery, deferCoroutines: false,
                        sectionPerFunction: linux, emitAddrsig: linux, sectionPerGlobal: linux, sanitize,
                        partition == 0 ? detached : null,
                        partition == 0 ? detachedShared : null,
                        extraFingerprint);
                    if (ObjectCache.TryLoad(cacheDir, cacheKey, path))
                    {
                        log?.Invoke($"partition {partition} ({plan.Tier}): cache hit ({cacheKey[..12]}) in {clock.ElapsedMilliseconds} ms");
                        return true;
                    }
                    log?.Invoke($"partition {partition} ({plan.Tier}): cache miss ({cacheKey[..12]}) hashed in {clock.ElapsedMilliseconds} ms");
                }
                clock.Restart();
                if (LLVMVerifyModule(m, 2 /* LLVMReturnStatusAction */, out var verifyMsg) != 0)
                {
                    var verifyError = TakeMessage(verifyMsg);
                    string? writtenDump = null;
                    if (outputPath is not null && Interlocked.Exchange(ref dumpClaimed, 1) == 0)
                    {
                        var dump = Path.ChangeExtension(outputPath, ".invalid.ll");
                        if (LLVMPrintModuleToFile(m, dump, out var printErr) == 0) writtenDump = dump;
                        TakeMessage(printErr);
                    }
                    throw new IrVerificationException(verifyError, writtenDump);
                }
                var verifyMs = clock.ElapsedMilliseconds;
                if (!isHot) MarkColdOptSize(m, context);
                clock.Restart();
                var cctorPre = isHot ? Csharpc.CodeGen.ClassInitElision.Run(m, machine, interprocedural: false) : 0;
                var cctorPreMs = clock.ElapsedMilliseconds;
                var stackAllocation = isHot && heapToStack && Csharpc.CodeGen.HeapToStack.Prepare(m);
                clock.Restart();
                var rceCloned = isHot && pipeline is "default<O2>" or "default<O3>"
                    ? Csharpc.CodeGen.RangeCheckCloning.Run(m, machine) : 0;
                if (isHot && pipeline is "default<O2>" or "default<O3>")
                {
                    var promoted = new HashSet<LLVMValueRef>();
                    Csharpc.CodeGen.RangeCheckCloning.FoldEvenDivByTwo(m, machine, promoted);
                    Csharpc.CodeGen.RangeCheckCloning.DisableAArch64FDivOrderedLoopVectorization(m, machine, promoted);
                }
                var rceMs = clock.ElapsedMilliseconds;
                clock.Restart();
                LlvmModule.RunPasses(m, partPipeline, machine);
                if (isHot && pipeline is "default<O2>" or "default<O3>")
                    Csharpc.CodeGen.SelfRecursionOpt.Run(m, machine);
                var optMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var h2sCount = stackAllocation ? Csharpc.CodeGen.HeapToStack.Run(m, machine) : 0;
                var h2sMs = clock.ElapsedMilliseconds;
                if (gcConcurrent) Csharpc.CodeGen.ConcurrentBarrierElision.Run(m, machine);
                if (gcNursery) Csharpc.CodeGen.NurseryBarrierElision.Run(m, machine);
                clock.Restart();
                if (partition == 0) Reattach(m, LLVMPointerTypeInContext(context, 0), detached, detachedShared);
                var reattachMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var cctorPost = isHot ? Csharpc.CodeGen.ClassInitElision.Run(m, machine, interprocedural: true) : 0;
                var cctorPostMs = clock.ElapsedMilliseconds;
                clock.Restart();
                LlvmModule.RunPasses(m, "mergefunc,constmerge,globaldce", machine);
                var mergeMs = clock.ElapsedMilliseconds;
                clock.Restart();
                Csharpc.CodeGen.NanFolding.LowerConstantDivisorFRem(m);
                Csharpc.CodeGen.HeapToStack.FoldNegativeOffsetGeps(m, machine);
                DropUnusedDeclarations(m);
                if (linux)
                {
                    EmitAddrsig(m);
                    if (pgoProfile is not null) Pgo.ApplyHotColdSections(m, pgoProfile, isElf: true);
                    SectionPerFunction(m);
                    SectionPerGlobal(m);
                }
                var postMs = reattachMs + clock.ElapsedMilliseconds;
                clock.Restart();
                if (LLVMTargetMachineEmitToFile(machine.Ref, m, path, LLVMCodeGenFileType.Object, out var error) != 0)
                    throw new InvalidOperationException($"LLVM code generation failed: {TakeMessage(error)}");
                var llcMs = clock.ElapsedMilliseconds;
                if (cacheDir is not null && cacheKey is not null)
                    ObjectCache.Store(cacheDir, cacheKey, path);
                log?.Invoke($"partition {partition} ({plan.Tier}): verify {verifyMs} ms, cctor {cctorPreMs}+{cctorPostMs} ms ({cctorPre}+{cctorPost}), rce {rceMs} ms ({rceCloned}), opt {optMs} ms, h2s {h2sMs} ms ({h2sCount}), merge {mergeMs} ms, post {postMs} ms, llc {llcMs} ms, rss {Rss()} MB");
                return false;
            }
            finally { LLVMDisposeModule(m); }
        }
        finally { LLVMContextDispose(context); }
    }

    /// <summary>
    /// Keeps the partition's own functions and globals; what it imports becomes available_externally
    /// copies; everything else becomes declarations. Only partition 0 keeps the llvm.* lists and the
    /// module-level asm.
    /// </summary>
    private static void Prune(LLVMModuleRef m, int partition, PartitionPlan plan, TargetMachine target)
    {
        List<LLVMValueRef> imported = [];
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            if (plan.Owned.Contains(fn)) continue;
            if (plan.Imported.Contains(fn)) imported.Add(fn);
            else MakeAvailableExternally(fn);
        }
        // Strip unowned function bodies before materializing kept functions so their bitcode blocks
        // are never parsed, while keeping every global alive until BitcodeReader finishes reading.
        LlvmModule.RunPasses(m, "elim-avail-extern", target);
        BitcodeImage.MaterializeDefinitions(m);

        List<LLVMValueRef> llvmGlobals = [];
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
        {
            if (LLVMIsDeclaration(g) != 0) continue;
            if (IsLlvmGlobal(g))
            {
                if (partition != 0) llvmGlobals.Add(g);
                continue;
            }
            if (plan.Owned.Contains(g)) continue;
            if (plan.Imported.Contains(g)) imported.Add(g);
            else MakeAvailableExternally(g);
        }
        foreach (var g in llvmGlobals) LLVMDeleteGlobal(g);
        if (partition != 0) unsafe { LLVMSetModuleInlineAsm2(m, null, 0); }
        // Strip unowned global initializers now that BitcodeReader will not materialize again;
        // elim-avail-extern also destroys the dropped initializer constants and removes dead constant
        // users so ReturnFreedMemory can reclaim them and DropUnusedDeclarations sees 0 uses.
        // Imports are marked available_externally only afterwards so the inliner keeps their bodies.
        LlvmModule.RunPasses(m, "elim-avail-extern", target);
        foreach (var value in imported) MakeAvailableExternally(value);
        DropUnusedDeclarations(m);
    }

    /// <summary>TypeDataDetach.Reattach by name, in partition 0 (the stashes' owner); only globals shared with other partitions become hidden-external.</summary>
    private static void Reattach(LLVMModuleRef m, LLVMTypeRef ptr, (List<(string Name, LLVMLinkage Linkage)> Globals, List<string> PreviousUsed) detached, HashSet<string> detachedShared)
    {
        if (detached.Globals.Count == 0) return;
        var used = LLVMGetNamedGlobal(m, "llvm.compiler.used");
        if (!used.IsNull) LLVMDeleteGlobal(used);
        foreach (var (name, linkage) in detached.Globals)
        {
            var g = LLVMGetNamedGlobal(m, name);
            var stash = LLVMGetNamedGlobal(m, name + ".detached");
            if (g.IsNull || stash.IsNull) continue;
            LLVMSetInitializer(g, LLVMGetInitializer(stash));
            if (detachedShared.Contains(name))
            {
                LLVMSetLinkage(g, LLVMLinkage.External);
                LLVMSetVisibility(g, HiddenVisibility);
            }
            else
            {
                LLVMSetLinkage(g, linkage);
            }
            LLVMDeleteGlobal(stash);
        }
        List<LLVMValueRef> previous = [];
        foreach (var name in detached.PreviousUsed)
        {
            var v = LLVMGetNamedGlobal(m, name);
            if (v.IsNull) v = LLVMGetNamedFunction(m, name);
            if (!v.IsNull) previous.Add(v);
        }
        if (previous.Count > 0) TypeDataDetach.SetUsedList(m, ptr, previous);
    }

    /// <summary>
    /// ELF: a section per function (-ffunction-sections), so the linker's --gc-sections drops the shared
    /// functions no partition calls any more once their callers inlined them (in a single module,
    /// GlobalDCE dropped them as internal functions).
    /// </summary>
    internal static void SectionPerFunction(LLVMModuleRef m)
    {
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMIsDeclaration(fn) == 0 && LLVMGetSection(fn) is var section && (section == 0 || System.Runtime.InteropServices.Marshal.PtrToStringUTF8(section) is ""))
                LLVMSetSection(fn, ".text." + TakeName(fn));
    }

    /// <summary>
    /// ELF: a section per constant global (-fdata-sections) so the linker's --gc-sections drops dead
    /// metadata tables, string literals, and trace sites whose referencing functions were inlined or
    /// folded away across partitions, while keeping mergeable byte-string sections (.rodata.str1.1) intact.
    /// </summary>
    private static void SectionPerGlobal(LLVMModuleRef m)
    {
        var relroCache = new Dictionary<LLVMValueRef, bool>();
        var index = 0;
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
        {
            if (LLVMIsDeclaration(g) != 0 || LLVMIsGlobalConstant(g) == 0 || LLVMIsThreadLocal(g) != 0 || IsLlvmGlobal(g)) continue;
            if (LLVMGetLinkage(g) == LLVMLinkage.Appending) continue;
            if (LLVMGetSection(g) is var section && section != 0 && System.Runtime.InteropServices.Marshal.PtrToStringUTF8(section) is { Length: > 0 }) continue;
            var init = LLVMGetInitializer(g);
            if (init.IsNull) continue;
            if (HasGlobalReference(init, relroCache))
                LLVMSetSection(g, $".data.rel.ro.g{index++}");
            else if (!IsMergeableCString(g, init))
                LLVMSetSection(g, $".rodata.g{index++}");
        }
    }

    private static unsafe bool IsMergeableCString(LLVMValueRef global, LLVMValueRef init)
    {
        if (LLVMGetUnnamedAddress(global) != 2 /* LLVMGlobalUnnamedAddr */) return false;
        if (LLVMIsAConstantDataSequential(init).IsNull || LLVMIsConstantString(init) == 0) return false;
        var data = LLVMGetAsString(init, out var length);
        if (data == null || length == 0 || data[length - 1] != 0) return false;
        if (length <= (nuint)int.MaxValue)
            return new ReadOnlySpan<byte>(data, (int)(length - 1)).IndexOf((byte)0) < 0;
        for (nuint i = 0; i < length - 1; i++)
            if (data[i] == 0) return false;
        return true;
    }

    private static bool HasGlobalReference(LLVMValueRef constant, Dictionary<LLVMValueRef, bool> cache)
    {
        if (constant.IsNull) return false;
        if (!LLVMIsAGlobalValue(constant).IsNull) return true;
        var operands = LLVMGetNumOperands(constant);
        if (operands == 0) return false;
        if (cache.TryGetValue(constant, out var known)) return known;
        for (var i = 0u; i < operands; i++)
        {
            var op = LLVMGetOperand(constant, i);
            if (!op.IsNull && LLVMIsConstant(op) != 0 && HasGlobalReference(op, cache))
                return cache[constant] = true;
        }
        return cache[constant] = false;
    }

    /// <summary>
    /// ELF: emit an <c>.llvm_addrsig</c> table naming every function whose address is significant
    /// (not <c>unnamed_addr</c>), so <c>lld --icf=safe</c> can fold identical <c>unnamed_addr</c>
    /// functions across partitions while keeping delegates, function pointers, reflection targets,
    /// and distinct stack-trace LSDAs separate.
    /// </summary>
    internal static void EmitAddrsig(LLVMModuleRef m)
    {
        var sb = new StringBuilder();
        sb.Append(".addrsig\n");
        var unnamed = 0;
        void EmitSymbol(LLVMValueRef value, bool isDecl)
        {
            if (isDecl && (LLVMGetFirstUse(value) == 0 || LLVMGetLinkage(value) == LLVMLinkage.ExternalWeak)) return;
            if (LLVMGetUnnamedAddress(value) == 2 /* LLVMGlobalUnnamedAddr */) return;
            var name = TakeName(value);
            if (name.Length == 0)
            {
                if (isDecl) return;
                SetName(value, $"{Prefix}addrsig.{unnamed++}");
                name = TakeName(value);
                if (name.Length == 0) return;
            }
            if (!isDecl && LLVMGetLinkage(value) == LLVMLinkage.Private)
                LLVMSetLinkage(value, LLVMLinkage.Internal);
            if (name[0] == '\x01') name = name[1..];
            sb.Append(".addrsig_sym \"");
            foreach (var ch in name)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case < ' ' or '\x7f':
                        sb.Append('\\')
                            .Append((char)('0' + ((ch >> 6) & 7)))
                            .Append((char)('0' + ((ch >> 3) & 7)))
                            .Append((char)('0' + (ch & 7)));
                        break;
                    default:
                        sb.Append(ch);
                        break;
                }
            }
            sb.Append("\"\n");
        }
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if (LLVMGetIntrinsicID(fn) == 0) EmitSymbol(fn, LLVMIsDeclaration(fn) != 0);
        // Non-unnamed_addr globals (method tables, csrt.typeparam.* generic parameters, etc.) carry
        // pointer identity and must also appear in .llvm_addrsig so lld --icf=safe never folds
        // byte-identical per-global read-only sections across distinct types.
        for (var g = LLVMGetFirstGlobal(m); !g.IsNull; g = LLVMGetNextGlobal(g))
            if (!IsLlvmGlobal(g) && LLVMIsThreadLocal(g) == 0) EmitSymbol(g, LLVMIsDeclaration(g) != 0);
        // mergefunc runs right before EmitAddrsig and can introduce aliases; include non-TLS ones so
        // lld --icf=safe preserves the address identity of any aliased section too.
        Dictionary<LLVMValueRef, LLVMValueRef[]>? aliasCache = null;
        bool IsThreadLocalAlias(LLVMValueRef alias, HashSet<LLVMValueRef> seen)
        {
            var cur = alias;
            while (!LLVMIsAGlobalAlias(cur).IsNull && seen.Add(cur))
                cur = LLVMAliasGetAliasee(cur);
            aliasCache ??= new Dictionary<LLVMValueRef, LLVMValueRef[]>();
            var aliasRefs = new HashSet<LLVMValueRef>();
            CollectGlobals(cur, aliasRefs, aliasCache);
            foreach (var g in aliasRefs)
            {
                if (!LLVMIsAGlobalAlias(g).IsNull && IsThreadLocalAlias(g, seen)) return true;
                if (!LLVMIsAGlobalVariable(g).IsNull && LLVMIsThreadLocal(g) != 0) return true;
            }
            return false;
        }
        for (var a = LLVMGetFirstGlobalAlias(m); !a.IsNull; a = LLVMGetNextGlobalAlias(a))
            if (!IsThreadLocalAlias(a, [])) EmitSymbol(a, isDecl: false);
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        unsafe
        {
            fixed (byte* p = bytes) LLVMAppendModuleInlineAsm(m, p, (nuint)bytes.Length);
        }
    }

    private static nuint NameLength(LLVMValueRef value)
    {
        LLVMGetValueName2(value, out var length);
        return length;
    }
}
