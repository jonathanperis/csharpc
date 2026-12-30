using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// Eliminates redundant class-initializer state checks (<c>load atomic acquire i32 @csrt.cctor.state.T;
/// icmp eq 2; br</c>) when the exact same type is already guaranteed initialized (or actively initializing
/// on the current thread) along every path reaching the check:
/// <list type="bullet">
/// <item>Pre-inline (<c>interprocedural: false</c>): intraprocedural forward must-init dataflow shrinks
/// functions with repeated static accesses before LLVM's inliner scores them.</item>
/// <item>Post-inline (<c>interprocedural: true</c>): intraprocedural plus closed-caller interprocedural
/// must-init dataflow (<c>EntryInit</c> / <c>ExitInit</c> over global <c>csrt.cctor.state.*</c> keys).</item>
/// </list>
/// Checks are never hoisted upward (preserving exact .NET initialization ordering). Unwind edges from
/// <c>invoke</c> never inherit initialization (a caught <c>TypeInitializationException</c> leaves the
/// check intact on subsequent accesses), and coroutine suspensions clear must-init state.
/// </summary>
public static class ClassInitElision
{
    private const int MaxInterproceduralIterations = 8;
    private static readonly HashSet<StateKey> s_empty = [];

    private readonly record struct StateKey(nint Handle, bool IsGlobal);

    private sealed class CheckSite
    {
        public required LLVMBasicBlockRef CheckBlock { get; init; }
        public required LLVMBasicBlockRef ContBlock { get; init; }
        public required LLVMBasicBlockRef SlowBlock { get; init; }
        public required LLVMValueRef BranchInst { get; init; }
        public required LLVMValueRef CmpInst { get; init; }
        public required LLVMValueRef LoadInst { get; init; }
        public required bool ContIsTrueBranch { get; init; }
        public required StateKey Key { get; init; }
    }

    private sealed class FunctionInfo
    {
        public required LLVMValueRef Fn { get; init; }
        public required List<LLVMBasicBlockRef> Blocks { get; init; }
        public required Dictionary<nint, int> BlockIndex { get; init; }
        public required Dictionary<nint, CheckSite> ChecksByBlock { get; init; }
        public required Dictionary<nint, CheckSite> ChecksBySlowBlock { get; init; }
        public required int[][] Preds { get; init; }
        public required bool[] Reachable { get; init; }
        public required HashSet<StateKey>[] InSets { get; init; }
        public required HashSet<StateKey>[] OutSets { get; init; }
        public HashSet<StateKey>? EntryInit { get; set; }
        public HashSet<StateKey> ExitInit { get; set; } = s_empty;
        public List<(int BlockIdx, LLVMValueRef Inst, LLVMValueRef Callee)> DirectCalls { get; } = [];
        public bool HasCoro { get; init; }
        public bool ClosedCallers { get; set; }
    }

    private static LLVMValueRef NamedFunction(LLVMModuleRef module, string name)
    {
        var fn = LLVMGetNamedFunction(module, name);
        return !fn.IsNull ? fn : LLVMGetNamedFunction(module, "__csp_" + name);
    }

    public static int Run(LLVMModuleRef module, TargetMachine target, bool interprocedural = true)
    {
        var slowDirect = NamedFunction(module, "__csharpc_class_init_slow");
        var slowDesc = NamedFunction(module, "__csharpc_class_init_slow_desc");
        var slowCompact = NamedFunction(module, "__csharpc_class_init_slow_compact");
        if (slowDirect.IsNull && slowDesc.IsNull && slowCompact.IsNull) return 0;

        var slowSet = new Dictionary<nint, bool>(); // handle -> isDescriptor
        if (!slowDirect.IsNull) slowSet[slowDirect.Handle] = false;
        if (!slowDesc.IsNull) slowSet[slowDesc.Handle] = true;
        if (!slowCompact.IsNull) slowSet[slowCompact.Handle] = true;

        var candidateFns = new HashSet<nint>();
        foreach (var slowHandle in slowSet.Keys)
        {
            var slowFn = new LLVMValueRef { Handle = slowHandle };
            for (var use = LLVMGetFirstUse(slowFn); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (LLVMIsAInstruction(user).IsNull) continue;
                var op = LLVMGetInstructionOpcode(user);
                if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                if (LLVMGetCalledValue(user).Handle != slowHandle) continue;
                var fn = LLVMGetBasicBlockParent(LLVMGetInstructionParent(user));
                if (!fn.IsNull && LLVMIsDeclaration(fn) == 0) candidateFns.Add(fn.Handle);
            }
        }
        if (candidateFns.Count == 0) return 0;

        var infos = new Dictionary<nint, FunctionInfo>();
        var coroCache = new Dictionary<nint, bool>();
        Dictionary<nint, HashSet<StateKey>>? finalExitInits = null;
        if (!interprocedural)
        {
            foreach (var handle in candidateFns)
            {
                var fn = new LLVMValueRef { Handle = handle };
                var info = AnalyzeStructure(fn, slowSet, collectCalls: false, coroCache);
                if (info.ChecksByBlock.Count > 0) infos[handle] = info;
            }
            if (infos.Count == 0) return 0;
            foreach (var info in infos.Values)
                RunIntraDataflow(info, exitInits: null, coroCache);
        }
        else
        {
            var definedFns = new List<LLVMValueRef>();
            for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
                if (LLVMIsDeclaration(fn) == 0) definedFns.Add(fn);

            foreach (var fn in definedFns)
                infos[fn.Handle] = AnalyzeStructure(fn, slowSet, collectCalls: true, coroCache);

            // Compute ExitInit fixed point, skipping checkless functions that call nothing with a non-empty ExitInit.
            var exitInits = new Dictionary<nint, HashSet<StateKey>>(infos.Count);
            foreach (var (h, info) in infos) exitInits[h] = s_empty;
            finalExitInits = exitInits;
            var hasExitInit = new HashSet<nint>();

            for (var iter = 0; iter < MaxInterproceduralIterations; iter++)
            {
                var changed = false;
                foreach (var info in infos.Values)
                {
                    if (info.HasCoro) continue;
                    if (info.ChecksByBlock.Count == 0)
                    {
                        if (hasExitInit.Count == 0) continue;
                        var anyCalleeInit = false;
                        foreach (var (_, _, callee) in info.DirectCalls)
                            if (hasExitInit.Contains(callee.Handle)) { anyCalleeInit = true; break; }
                        if (!anyCalleeInit) continue;
                    }
                    RunIntraDataflow(info, exitInits, coroCache);
                    var nextExit = ComputeExitInit(info);
                    if (!SetEquals(info.ExitInit, nextExit))
                    {
                        info.ExitInit = nextExit;
                        exitInits[info.Fn.Handle] = nextExit;
                        if (nextExit.Count > 0) hasExitInit.Add(info.Fn.Handle);
                        else hasExitInit.Remove(info.Fn.Handle);
                        changed = true;
                    }
                }
                if (!changed) break;
            }

            // Compute closed-callers set and BFS from external/address-taken/root functions.
            var callersOf = new Dictionary<nint, List<(FunctionInfo Caller, int BlockIdx, LLVMValueRef CallInst)>>();
            var rootQueue = new Queue<nint>();
            var reachable = new HashSet<nint>();

            foreach (var info in infos.Values)
            {
                var isClosed = IsClosedCallers(info.Fn, infos);
                info.ClosedCallers = isClosed;
                if (!isClosed)
                {
                    info.EntryInit = s_empty;
                    if (reachable.Add(info.Fn.Handle)) rootQueue.Enqueue(info.Fn.Handle);
                }
                foreach (var (bidx, callInst, callee) in info.DirectCalls)
                {
                    if (!callersOf.TryGetValue(callee.Handle, out var list))
                        callersOf[callee.Handle] = list = [];
                    list.Add((info, bidx, callInst));
                }
            }

            while (rootQueue.TryDequeue(out var h))
            {
                if (!infos.TryGetValue(h, out var info)) continue;
                foreach (var (_, _, callee) in info.DirectCalls)
                    if (infos.ContainsKey(callee.Handle) && reachable.Add(callee.Handle))
                        rootQueue.Enqueue(callee.Handle);
            }

            foreach (var info in infos.Values)
            {
                if (info.ClosedCallers && !reachable.Contains(info.Fn.Handle))
                    info.EntryInit = s_empty;
            }

            for (var iter = 0; iter < MaxInterproceduralIterations; iter++)
            {
                var changed = false;
                foreach (var info in infos.Values)
                {
                    if (!info.ClosedCallers || info.HasCoro || !reachable.Contains(info.Fn.Handle)) continue;
                    if (!callersOf.TryGetValue(info.Fn.Handle, out var sites) || sites.Count == 0) continue;

                    HashSet<StateKey>? nextEntry = null;
                    foreach (var (caller, bidx, callInst) in sites)
                    {
                        if (!reachable.Contains(caller.Fn.Handle) || !caller.Reachable[bidx]) continue;
                        var atCall = GlobalOnly(MustInitAtCall(caller, bidx, callInst, exitInits, coroCache));
                        if (atCall.Count == 0) { nextEntry = s_empty; break; }
                        if (nextEntry is null) nextEntry = atCall;
                        else
                        {
                            nextEntry.IntersectWith(atCall);
                            if (nextEntry.Count == 0) { nextEntry = s_empty; break; }
                        }
                    }
                    nextEntry ??= s_empty;
                    if (info.EntryInit is null || !SetEquals(info.EntryInit, nextEntry))
                    {
                        var prevNonEmpty = info.EntryInit is { Count: > 0 };
                        info.EntryInit = nextEntry;
                        changed = true;
                        if (nextEntry.Count > 0 || prevNonEmpty) RunIntraDataflow(info, exitInits, coroCache);
                    }
                }
                if (!changed) break;
            }
            // One final pass over candidate functions with finalized EntryInit / ExitInit.
            foreach (var h in candidateFns)
                if (infos.TryGetValue(h, out var info) && info.ChecksByBlock.Count > 0)
                    RunIntraDataflow(info, exitInits, coroCache);
        }

        var ctx = LLVMGetModuleContext(module);
        var i1 = LLVMInt1TypeInContext(ctx);
        var eliminated = 0;
        var toRewrite = new List<CheckSite>();
        foreach (var h in candidateFns)
        {
            if (!infos.TryGetValue(h, out var info) || info.ChecksByBlock.Count == 0) continue;
            foreach (var (bidxHandle, check) in info.ChecksByBlock)
            {
                var bidx = info.BlockIndex[bidxHandle];
                if (!info.Reachable[bidx]) continue;
                var atCheck = MustInitAtCall(info, bidx, check.LoadInst, finalExitInits, coroCache);
                if (atCheck.Contains(check.Key)) toRewrite.Add(check);
            }
        }

        var rewrittenFns = new HashSet<LLVMValueRef>();
        foreach (var check in toRewrite)
        {
            var parentFn = LLVMGetBasicBlockParent(check.CheckBlock);
            if (!parentFn.IsNull) rewrittenFns.Add(parentFn);
            LLVMSetCondition(check.BranchInst, LLVMConstInt(i1, check.ContIsTrueBranch ? 1UL : 0UL, 0));
            if (LLVMGetFirstUse(check.CmpInst) == 0) LLVMInstructionEraseFromParent(check.CmpInst);
            if (LLVMGetFirstUse(check.LoadInst) == 0) LLVMInstructionEraseFromParent(check.LoadInst);
            eliminated++;
        }

        if (eliminated > 0) LlvmModule.RunPassesOnFunctions(module, rewrittenFns, "simplifycfg", target);
        return eliminated;
    }

    private static bool IsClosedCallers(LLVMValueRef fn, Dictionary<nint, FunctionInfo> infos)
    {
        var linkage = LLVMGetLinkage(fn);
        if (linkage is not (LLVMLinkage.Internal or LLVMLinkage.Private)) return false;
        var name = LLVMGetValueName(fn) ?? "";
        if (name is "main" or "__managed__Main" || name.StartsWith("__csharpc_runtime_init", StringComparison.Ordinal)
            || name.StartsWith("__csharpc_static_init", StringComparison.Ordinal))
            return false;

        var callCount = 0;
        for (var use = LLVMGetFirstUse(fn); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            if (LLVMIsAInstruction(user).IsNull) return false;
            var op = LLVMGetInstructionOpcode(user);
            if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) return false;
            if (LLVMGetCalledValue(user).Handle != fn.Handle) return false;
            var operands = LLVMGetNumOperands(user);
            var fnUses = 0;
            for (uint a = 0; a < operands; a++)
                if (LLVMGetOperand(user, a).Handle == fn.Handle) fnUses++;
            if (fnUses != 1) return false;
            var parentFn = LLVMGetBasicBlockParent(LLVMGetInstructionParent(user));
            if (parentFn.IsNull || !infos.ContainsKey(parentFn.Handle)) return false;
            callCount++;
        }
        return callCount > 0;
    }

    private static bool IsCoroDecl(LLVMValueRef callee, Dictionary<nint, bool> coroCache, string prefix)
    {
        if (prefix == "llvm.coro." && coroCache.TryGetValue(callee.Handle, out var cached)) return cached;
        var cname = LLVMGetValueName(callee) ?? "";
        var isCoro = cname.StartsWith("llvm.coro.", StringComparison.Ordinal);
        if (prefix == "llvm.coro.") coroCache[callee.Handle] = isCoro;
        return isCoro && cname.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static FunctionInfo AnalyzeStructure(LLVMValueRef fn, Dictionary<nint, bool> slowSet, bool collectCalls, Dictionary<nint, bool> coroCache)
    {
        var blocks = new List<LLVMBasicBlockRef>();
        var blockIndex = new Dictionary<nint, int>();
        var hasCoro = false;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            blockIndex[bb.Handle] = blocks.Count;
            blocks.Add(bb);
        }

        var predLists = new List<int>[blocks.Count];
        for (var i = 0; i < blocks.Count; i++) predLists[i] = [];

        var checks = new Dictionary<nint, CheckSite>();
        var checksBySlow = new Dictionary<nint, CheckSite>();
        var directCalls = new List<(int, LLVMValueRef, LLVMValueRef)>();

        for (var i = 0; i < blocks.Count; i++)
        {
            var bb = blocks[i];
            if (MatchCheckSite(bb, slowSet) is { } site)
            {
                checks[bb.Handle] = site;
                checksBySlow.TryAdd(site.SlowBlock.Handle, site);
            }

            if (collectCalls || !hasCoro)
            {
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    var op = LLVMGetInstructionOpcode(inst);
                    if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                    var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                    if (callee.IsNull) continue;
                    if (LLVMIsDeclaration(callee) != 0)
                    {
                        if (!hasCoro && IsCoroDecl(callee, coroCache, "llvm.coro.")) hasCoro = true;
                    }
                    else if (collectCalls)
                    {
                        directCalls.Add((i, inst, callee));
                    }
                }
            }

            var term = LLVMGetBasicBlockTerminator(bb);
            if (term.IsNull) continue;
            var succCount = LLVMGetNumSuccessors(term);
            for (uint s = 0; s < succCount; s++)
            {
                var succ = LLVMGetSuccessor(term, s);
                if (blockIndex.TryGetValue(succ.Handle, out var si) && !predLists[si].Contains(i))
                    predLists[si].Add(i);
            }
        }

        var preds = new int[blocks.Count][];
        var inSets = new HashSet<StateKey>[blocks.Count];
        var outSets = new HashSet<StateKey>[blocks.Count];
        for (var i = 0; i < blocks.Count; i++)
        {
            preds[i] = predLists[i].Count == 0 ? [] : [.. predLists[i]];
            inSets[i] = s_empty;
            outSets[i] = s_empty;
        }

        var reachable = new bool[blocks.Count];
        if (blocks.Count > 0)
        {
            var q = new Queue<int>();
            reachable[0] = true;
            q.Enqueue(0);
            while (q.TryDequeue(out var cur))
            {
                var term = LLVMGetBasicBlockTerminator(blocks[cur]);
                if (term.IsNull) continue;
                var succCount = LLVMGetNumSuccessors(term);
                for (uint s = 0; s < succCount; s++)
                {
                    if (blockIndex.TryGetValue(LLVMGetSuccessor(term, s).Handle, out var si) && !reachable[si])
                    {
                        reachable[si] = true;
                        q.Enqueue(si);
                    }
                }
            }
        }

        var info = new FunctionInfo
        {
            Fn = fn,
            Blocks = blocks,
            BlockIndex = blockIndex,
            ChecksByBlock = checks,
            ChecksBySlowBlock = checksBySlow,
            Preds = preds,
            Reachable = reachable,
            InSets = inSets,
            OutSets = outSets,
            HasCoro = hasCoro,
        };
        info.DirectCalls.AddRange(directCalls);
        return info;
    }

    private static void RunIntraDataflow(FunctionInfo info, Dictionary<nint, HashSet<StateKey>>? exitInits, Dictionary<nint, bool> coroCache)
    {
        var count = info.Blocks.Count;
        if (count == 0) return;

        var initialized = new bool[count];
        var entrySet = info.EntryInit is { Count: > 0 } e ? e : s_empty;

        // Initialize blocks lazily via `initialized` so block 0 computes OutSets[0] on pass 1 and loop back-edges don't poison intersection with empty sets.
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < count; i++)
            {
                if (!info.Reachable[i]) continue;
                HashSet<StateKey> nextIn;
                if (i == 0)
                {
                    nextIn = entrySet;
                }
                else
                {
                    HashSet<StateKey>? acc = null;
                    var ownsAcc = false;
                    foreach (var p in info.Preds[i])
                    {
                        if (!info.Reachable[p] || !initialized[p]) continue;
                        var edgeSet = EdgePostSet(info, p, info.Blocks[i], exitInits);
                        if (edgeSet.Count == 0) { acc = s_empty; break; }
                        if (acc is null) { acc = edgeSet; ownsAcc = !ReferenceEquals(edgeSet, info.OutSets[p]); }
                        else
                        {
                            if (!ownsAcc) { acc = new HashSet<StateKey>(acc); ownsAcc = true; }
                            acc.IntersectWith(edgeSet);
                            if (acc.Count == 0) { acc = s_empty; break; }
                        }
                    }
                    if (acc is null) continue;
                    nextIn = acc;
                }

                if (!initialized[i] || !SetEquals(info.InSets[i], nextIn))
                {
                    info.InSets[i] = nextIn;
                    var nextOut = ComputeBlockPost(info, i, nextIn, exitInits, coroCache);
                    if (!initialized[i] || !SetEquals(info.OutSets[i], nextOut))
                    {
                        info.OutSets[i] = nextOut;
                        changed = true;
                    }
                    initialized[i] = true;
                }
            }
        }
    }

    private static HashSet<StateKey> ComputeBlockPost(FunctionInfo info, int bidx, HashSet<StateKey> inSet, Dictionary<nint, HashSet<StateKey>>? exitInits, Dictionary<nint, bool> coroCache)
    {
        var running = inSet;
        var owned = false;
        var bb = info.Blocks[bidx];
        var term = LLVMGetBasicBlockTerminator(bb);
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            var op = LLVMGetInstructionOpcode(inst);
            if (op is LLVMOpcode.Call or LLVMOpcode.Invoke)
            {
                var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                if (!callee.IsNull)
                {
                    if (LLVMIsDeclaration(callee) != 0)
                    {
                        if (info.HasCoro && running.Count > 0 && IsCoroDecl(callee, coroCache, "llvm.coro.suspend"))
                        {
                            running = s_empty;
                            owned = false;
                        }
                    }
                    else if (op == LLVMOpcode.Call && exitInits is not null && exitInits.TryGetValue(callee.Handle, out var calleeExit) && calleeExit.Count > 0)
                    {
                        if (!owned) { running = new HashSet<StateKey>(running); owned = true; }
                        running.UnionWith(calleeExit);
                    }
                }
            }
            if (inst.Handle == term.Handle) break;
        }
        return running;
    }

    private static HashSet<StateKey> EdgePostSet(FunctionInfo info, int predIdx, LLVMBasicBlockRef targetBB, Dictionary<nint, HashSet<StateKey>>? exitInits)
    {
        var predBB = info.Blocks[predIdx];
        var term = LLVMGetBasicBlockTerminator(predBB);
        var baseSet = info.OutSets[predIdx];
        HashSet<StateKey>? copy = null;
        void Add(StateKey key)
        {
            if (baseSet.Contains(key) || (copy is not null && copy.Contains(key))) return;
            copy ??= new HashSet<StateKey>(baseSet);
            copy.Add(key);
        }

        // Only inherit an invoke callee's ExitInit on its normal edge, never on its unwind edge.
        if (!term.IsNull && LLVMGetInstructionOpcode(term) == LLVMOpcode.Invoke && exitInits is not null
            && LLVMGetNormalDest(term).Handle == targetBB.Handle)
        {
            var callee = LLVMIsAFunction(LLVMGetCalledValue(term));
            if (!callee.IsNull && LLVMIsDeclaration(callee) == 0 && exitInits.TryGetValue(callee.Handle, out var calleeExit) && calleeExit.Count > 0)
            {
                copy ??= new HashSet<StateKey>(baseSet);
                copy.UnionWith(calleeExit);
            }
        }

        // If predBB is a check block jumping directly to contBB (state == 2), the key is initialized.
        if (info.ChecksByBlock.TryGetValue(predBB.Handle, out var check) && check.ContBlock.Handle == targetBB.Handle)
            Add(check.Key);

        // If predBB is a slowBB of some check whose ContBlock is targetBB, returning normally from slowCall initializes the key.
        if (info.ChecksBySlowBlock.TryGetValue(predBB.Handle, out var slowCheck) && slowCheck.ContBlock.Handle == targetBB.Handle)
        {
            if (term.IsNull || LLVMGetInstructionOpcode(term) != LLVMOpcode.Invoke || LLVMGetNormalDest(term).Handle == targetBB.Handle)
                Add(slowCheck.Key);
        }
        return copy ?? baseSet;
    }

    private static HashSet<StateKey> MustInitAtCall(FunctionInfo info, int bidx, LLVMValueRef stopInst, Dictionary<nint, HashSet<StateKey>>? exitInits, Dictionary<nint, bool> coroCache)
    {
        var running = info.InSets[bidx];
        var owned = false;
        var bb = info.Blocks[bidx];
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (inst.Handle == stopInst.Handle) break;
            var op = LLVMGetInstructionOpcode(inst);
            if (op is LLVMOpcode.Call or LLVMOpcode.Invoke)
            {
                var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                if (!callee.IsNull)
                {
                    if (LLVMIsDeclaration(callee) != 0)
                    {
                        if (info.HasCoro && running.Count > 0 && IsCoroDecl(callee, coroCache, "llvm.coro.suspend"))
                        {
                            running = s_empty;
                            owned = false;
                        }
                    }
                    else if (op == LLVMOpcode.Call && exitInits is not null && exitInits.TryGetValue(callee.Handle, out var calleeExit) && calleeExit.Count > 0)
                    {
                        if (!owned) { running = new HashSet<StateKey>(running); owned = true; }
                        running.UnionWith(calleeExit);
                    }
                }
            }
        }
        return running;
    }

    private static HashSet<StateKey> ComputeExitInit(FunctionInfo info)
    {
        HashSet<StateKey>? acc = null;
        for (var i = 0; i < info.Blocks.Count; i++)
        {
            if (!info.Reachable[i]) continue;
            var term = LLVMGetBasicBlockTerminator(info.Blocks[i]);
            if (term.IsNull || LLVMGetInstructionOpcode(term) != LLVMOpcode.Ret) continue;
            if (info.OutSets[i].Count == 0) return s_empty;
            var globals = GlobalOnly(info.OutSets[i]);
            if (globals.Count == 0) return s_empty;
            if (acc is null) acc = globals;
            else
            {
                acc.IntersectWith(globals);
                if (acc.Count == 0) return s_empty;
            }
        }
        return acc ?? s_empty;
    }

    private static HashSet<StateKey> GlobalOnly(HashSet<StateKey> source)
    {
        if (source.Count == 0) return s_empty;
        HashSet<StateKey>? result = null;
        foreach (var k in source)
            if (k.IsGlobal) (result ??= []).Add(k);
        return result ?? s_empty;
    }

    private static bool SetEquals(HashSet<StateKey> a, HashSet<StateKey> b) =>
        a.Count == b.Count && a.SetEquals(b);

    private static CheckSite? MatchCheckSite(LLVMBasicBlockRef checkBB, Dictionary<nint, bool> slowSet)
    {
        var term = LLVMGetBasicBlockTerminator(checkBB);
        if (term.IsNull || LLVMGetInstructionOpcode(term) != LLVMOpcode.Br || LLVMIsConditional(term) == 0) return null;

        var cmp = LLVMGetCondition(term);
        if (LLVMIsAInstruction(cmp).IsNull || LLVMGetInstructionOpcode(cmp) != LLVMOpcode.ICmp) return null;
        if (LLVMGetInstructionParent(cmp).Handle != checkBB.Handle) return null;
        var pred = LLVMGetICmpPredicate(cmp);
        if (pred is not (LLVMIntPredicate.EQ or LLVMIntPredicate.NE)) return null;

        var lhs = LLVMGetOperand(cmp, 0);
        var rhs = LLVMGetOperand(cmp, 1);
        LLVMValueRef load;
        LLVMValueRef cnst;
        if (!LLVMIsAConstantInt(rhs).IsNull) { load = lhs; cnst = rhs; }
        else if (!LLVMIsAConstantInt(lhs).IsNull) { load = rhs; cnst = lhs; }
        else return null;

        if (LLVMConstIntGetZExtValue(cnst) != 2) return null;
        if (LLVMIsAInstruction(load).IsNull || LLVMGetInstructionOpcode(load) != LLVMOpcode.Load) return null;
        if (LLVMGetInstructionParent(load).Handle != checkBB.Handle) return null;
        if (LLVMGetOrdering(load) != LLVMAtomicOrdering.Acquire || LLVMGetVolatile(load) != 0) return null;

        var loadType = LLVMTypeOf(load);
        if (LLVMGetTypeKind(loadType) != LLVMTypeKind.Integer || LLVMGetIntTypeWidth(loadType) != 32) return null;

        var contIsTrue = pred == LLVMIntPredicate.EQ;
        var contBB = LLVMGetSuccessor(term, contIsTrue ? 0u : 1u);
        var slowBB = LLVMGetSuccessor(term, contIsTrue ? 1u : 0u);
        if (contBB.Handle == slowBB.Handle) return null;

        // Verify slowBB contains only pure local address/descriptor instructions + one slow call/invoke -> contBB.
        LLVMValueRef slowCall = default;
        var isDesc = false;
        List<LLVMValueRef>? pureInSlow = null;
        for (var inst = LLVMGetFirstInstruction(slowBB); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            var op = LLVMGetInstructionOpcode(inst);
            if (op is LLVMOpcode.Call or LLVMOpcode.Invoke)
            {
                if (!slowCall.IsNull) return null;
                var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                if (callee.IsNull || !slowSet.TryGetValue(callee.Handle, out isDesc)) return null;
                slowCall = inst;
                if (op == LLVMOpcode.Invoke)
                {
                    if (LLVMGetNormalDest(inst).Handle != contBB.Handle) return null;
                    break;
                }
                continue;
            }
            if (op == LLVMOpcode.Br)
            {
                if (LLVMIsConditional(inst) != 0 || LLVMGetSuccessor(inst, 0).Handle != contBB.Handle) return null;
                break;
            }
            if (op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast)
            {
                (pureInSlow ??= []).Add(inst);
                continue;
            }
            if (op == LLVMOpcode.Load && LLVMGetVolatile(inst) == 0 && LLVMGetOrdering(inst) == LLVMAtomicOrdering.NotAtomic)
            {
                (pureInSlow ??= []).Add(inst);
                continue;
            }
            return null;
        }
        if (slowCall.IsNull || LLVMGetNumArgOperands(slowCall) < 1) return null;

        if (pureInSlow is not null)
            foreach (var inst in pureInSlow)
            {
                for (var use = LLVMGetFirstUse(inst); use != 0; use = LLVMGetNextUse(use))
                {
                    var user = LLVMGetUser(use);
                    if (LLVMIsAInstruction(user).IsNull || LLVMGetInstructionParent(user).Handle != slowBB.Handle)
                        return null;
                }
            }

        // Verify PHIs in contBB have identical incoming values for checkBB and slowBB.
        for (var inst = LLVMGetFirstInstruction(contBB); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.PHI) break;
            LLVMValueRef fromCheck = default;
            LLVMValueRef fromSlow = default;
            var hasCheck = false;
            var hasSlow = false;
            var incCount = LLVMCountIncoming(inst);
            for (uint k = 0; k < incCount; k++)
            {
                var incBB = LLVMGetIncomingBlock(inst, k);
                if (incBB.Handle == checkBB.Handle) { fromCheck = LLVMGetIncomingValue(inst, k); hasCheck = true; }
                else if (incBB.Handle == slowBB.Handle) { fromSlow = LLVMGetIncomingValue(inst, k); hasSlow = true; }
            }
            if (hasCheck && hasSlow && fromCheck.Handle != fromSlow.Handle) return null;
        }

        // Resolve canonical state key matching load pointer and slowCall arg 0.
        var loadPtr = UnwrapZeroGep(LLVMGetOperand(load, 0));
        var callArg0 = UnwrapZeroGep(LLVMGetOperand(slowCall, 0));
        // Ensure any pure loads inside slowBB only read from constant globals or callArg0's descriptor.
        if (pureInSlow is not null)
            foreach (var inst in pureInSlow)
            {
                if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.Load) continue;
                var src = UnwrapZeroGep(LLVMGetOperand(inst, 0));
                if (src.Handle == callArg0.Handle) continue;
                var gv = LLVMIsAGlobalVariable(src);
                if (gv.IsNull || LLVMIsGlobalConstant(gv) == 0) return null;
            }

        StateKey key;
        if (!isDesc)
        {
            if (loadPtr.Handle != callArg0.Handle) return null;
            var isGlobal = !LLVMIsAGlobalVariable(loadPtr).IsNull && IsCctorStateGlobal(loadPtr);
            key = new StateKey(loadPtr.Handle, isGlobal);
        }
        else
        {
            if (LLVMIsAInstruction(loadPtr).IsNull || LLVMGetInstructionOpcode(loadPtr) != LLVMOpcode.Load) return null;
            var descLoadPtr = UnwrapZeroGep(LLVMGetOperand(loadPtr, 0));
            if (descLoadPtr.Handle != callArg0.Handle) return null;
            key = new StateKey(callArg0.Handle, IsGlobal: false);
            if (!LLVMIsAGlobalVariable(callArg0).IsNull)
            {
                var init = LLVMGetInitializer(callArg0);
                if (!init.IsNull && LLVMGetTypeKind(LLVMTypeOf(init)) == LLVMTypeKind.Struct)
                {
                    var field0 = UnwrapZeroGep(LLVMGetAggregateElement(init, 0));
                    if (!field0.IsNull && !LLVMIsAGlobalVariable(field0).IsNull && IsCctorStateGlobal(field0))
                        key = new StateKey(field0.Handle, IsGlobal: true);
                }
            }
        }

        return new CheckSite
        {
            CheckBlock = checkBB,
            ContBlock = contBB,
            SlowBlock = slowBB,
            BranchInst = term,
            CmpInst = cmp,
            LoadInst = load,
            ContIsTrueBranch = contIsTrue,
            Key = key,
        };
    }

    private static bool IsCctorStateGlobal(LLVMValueRef gv)
    {
        var name = LLVMGetValueName(gv) ?? "";
        return name.StartsWith("csrt.cctor.state.", StringComparison.Ordinal)
            || name.StartsWith("__csp_csrt.cctor.state.", StringComparison.Ordinal);
    }

    private static LLVMValueRef UnwrapZeroGep(LLVMValueRef v)
    {
        while (!v.IsNull && !LLVMIsAInstruction(v).IsNull)
        {
            var op = LLVMGetInstructionOpcode(v);
            if (op == LLVMOpcode.BitCast)
            {
                v = LLVMGetOperand(v, 0);
                continue;
            }
            if (op == LLVMOpcode.GetElementPtr)
            {
                var n = LLVMGetNumOperands(v);
                var allZero = n >= 2;
                for (uint i = 1; i < n; i++)
                {
                    var idx = LLVMGetOperand(v, i);
                    if (LLVMIsAConstantInt(idx).IsNull || LLVMConstIntGetZExtValue(idx) != 0)
                    {
                        allZero = false;
                        break;
                    }
                }
                if (allZero)
                {
                    v = LLVMGetOperand(v, 0);
                    continue;
                }
            }
            break;
        }
        return v;
    }
}
