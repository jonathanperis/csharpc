using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// Loop range-check and null-check optimization pass running on LLVM IR right before the full
/// optimization pipeline (covers both C# source and IL front-end inputs identically):
///
/// 1. Pre-loop range/null-check loop cloning: for canonical single-header,
///    single-preheader, single-backedge, LCSSA-exit counted loops (`+1` induction variable with
///    invariant upper bound), emits a short-circuit guard chain before the header checking all
///    invariant null checks first and then invariant array-length bounds checks. Passing runs a
///    cloned fast loop with the guarded branches removed; failing runs the untouched slow loop.
/// </summary>
internal static unsafe class RangeCheckCloning
{
    private const int MaxLoopInstructions = 160;
    private const int MaxThrowBlockInstructions = 6;

    public static int Run(LLVMModuleRef module, TargetMachine target)
    {
        var throwOob = LLVMGetNamedFunction(module, "csrt_throw_index_out_of_range");
        if (throwOob.IsNull) return 0;

        var coroId = LLVMGetNamedFunction(module, "llvm.coro.id");
        var throwNull = LLVMGetNamedFunction(module, "csrt_throw_null_reference");

        // Only functions that call csrt_throw_index_out_of_range and already have a CFG cycle can
        // produce bounds guards; skip LLVM's pre-passes completely for every other function.
        var candidateSet = new HashSet<LLVMValueRef>();
        for (var use = LLVMGetFirstUse(throwOob); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            if (LLVMIsAInstruction(user).IsNull) continue;
            var op = LLVMGetInstructionOpcode(user);
            if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
            if (LLVMGetCalledValue(user).Handle != throwOob.Handle) continue;
            var bb = LLVMGetInstructionParent(user);
            if (bb.IsNull) continue;
            var fn = LLVMGetBasicBlockParent(bb);
            if (!fn.IsNull && LLVMIsDeclaration(fn) == 0) candidateSet.Add(fn);
        }
        if (candidateSet.Count == 0) return 0;

        var candidates = candidateSet.Where(fn => !IsCoroutine(fn, coroId) && HasCfgCycle(fn)).ToList();
        if (candidates.Count == 0) return 0;

        LlvmModule.RunPassesOnFunctions(module, candidates, "mem2reg,simplifycfg,loop-simplify,loop(loop-rotate),loop-mssa(licm),lcssa", target);

        var ctx = LLVMGetModuleContext(module);
        var tbaaKind = LLVMGetMDKindIDInContext(ctx, "tbaa", 4);
        var rangeKind = LLVMGetMDKindIDInContext(ctx, "range", 5);

        var clonedTotal = 0;
        var builder = LLVMCreateBuilderInContext(ctx);
        try
        {
            foreach (var fn in candidates)
            {
                if (!HasThrowCallOrIsCoro(fn, coroId, throwOob, throwNull, out var isCoro) || isCoro) continue;

                var cfg = BuildCfg(fn);
                if (cfg.Blocks.Count < 3) continue;
                var loops = FindNaturalLoops(cfg);
                if (loops.Count == 0) continue;

                // Innermost loops first; mutate disjoint loops cleanly without invalidating earlier snapshots.
                loops.Sort((a, b) => a.Blocks.Count.CompareTo(b.Blocks.Count));
                var mutatedBlocks = new HashSet<nint>();
                var headerSet = new HashSet<nint>(loops.Select(l => l.Header.Handle));

                foreach (var loop in loops)
                {
                    if (loop.Backedges.Count != 1) continue;
                    if (loop.Blocks.Any(b => mutatedBlocks.Contains(b.Handle))) continue;
                    if (loop.Blocks.Any(b => b.Handle != loop.Header.Handle && headerSet.Contains(b.Handle))) continue;

                    if (TryCloneCountedLoop(ctx, builder, cfg, loop, tbaaKind, rangeKind, throwOob, throwNull, mutatedBlocks))
                        clonedTotal++;
                }
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return clonedTotal;
    }

    /// <summary>
    /// Replaces signed division by 2 on provably even products (e.g. `(x * (x + 1)) / 2` and
    /// LICM-hoisted `((i + 1) + j) * (i + j) / 2`) with exact arithmetic right shift by 1.
    /// Runs before `default&lt;O2&gt;` on both source and IL inputs; skips coroutines and non-even values.
    /// </summary>
    public static int FoldEvenDivByTwo(LLVMModuleRef module, TargetMachine target, HashSet<LLVMValueRef>? alreadyPromoted = null)
    {
        var coroId = LLVMGetNamedFunction(module, "llvm.coro.id");
        var candidates = new List<LLVMValueRef>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            if (IsCoroutine(fn, coroId)) continue;
            if (HasSDivByTwo(fn)) candidates.Add(fn);
        }
        if (candidates.Count == 0) return 0;

        var toPromote = alreadyPromoted is null
            ? candidates
            : candidates.Where(fn => !alreadyPromoted.Contains(fn)).ToList();
        if (toPromote.Count > 0)
        {
            LlvmModule.RunPassesOnFunctions(module, toPromote, "mem2reg,early-cse", target);
            if (alreadyPromoted is not null)
                foreach (var fn in toPromote) alreadyPromoted.Add(fn);
        }

        var ctx = LLVMGetModuleContext(module);
        var builder = LLVMCreateBuilderInContext(ctx);
        var folded = 0;
        var matches = new List<LLVMValueRef>();
        try
        {
            foreach (var fn in candidates)
            {
                matches.Clear();
                for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                {
                    for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    {
                        if (!IsScalarSDivByTwo(inst)) continue;
                        if (IsProvablyEven(LLVMGetOperand(inst, 0), 0))
                            matches.Add(inst);
                    }
                }
                foreach (var sdiv in matches)
                {
                    var lhs = LLVMGetOperand(sdiv, 0);
                    var type = LLVMTypeOf(sdiv);
                    LLVMPositionBuilderBefore(builder, sdiv);
                    var ashr = LLVMBuildBinOp(builder, LLVMOpcode.AShr, lhs, LLVMConstInt(type, 1, 0), "");
                    LLVMReplaceAllUsesWith(sdiv, ashr);
                    LLVMInstructionEraseFromParent(sdiv);
                    folded++;
                }
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return folded;
    }

    private static bool HasSDivByTwo(LLVMValueRef fn)
    {
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                if (IsScalarSDivByTwo(inst))
                    return true;
        return false;
    }

    private static bool IsScalarSDivByTwo(LLVMValueRef inst)
    {
        if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.SDiv) return false;
        var type = LLVMTypeOf(inst);
        if (LLVMGetTypeKind(type) != LLVMTypeKind.Integer) return false;
        if (LLVMGetIntTypeWidth(type) is not (32 or 64)) return false;
        var rhs = LLVMGetOperand(inst, 1);
        return !LLVMIsAConstantInt(rhs).IsNull && LLVMConstIntGetSExtValue(rhs) == 2;
    }

    private static bool IsProvablyEven(LLVMValueRef val, int depth)
    {
        if (depth > 4 || val.IsNull) return false;
        if (!LLVMIsAConstantInt(val).IsNull)
            return (LLVMConstIntGetZExtValue(val) & 1UL) == 0;
        var op = LLVMGetInstructionOpcode(val);
        if (op == LLVMOpcode.And)
        {
            var a = LLVMGetOperand(val, 0);
            var b = LLVMGetOperand(val, 1);
            return (!LLVMIsAConstantInt(a).IsNull && (LLVMConstIntGetZExtValue(a) & 1UL) == 0)
                || (!LLVMIsAConstantInt(b).IsNull && (LLVMConstIntGetZExtValue(b) & 1UL) == 0);
        }
        if (op == LLVMOpcode.Shl)
        {
            var shift = LLVMGetOperand(val, 1);
            return !LLVMIsAConstantInt(shift).IsNull && LLVMConstIntGetZExtValue(shift) >= 1;
        }
        if (op == LLVMOpcode.Mul)
        {
            var a = LLVMGetOperand(val, 0);
            var b = LLVMGetOperand(val, 1);
            return IsProvablyEven(a, depth + 1)
                || IsProvablyEven(b, depth + 1)
                || HaveOppositeParity(a, b, depth + 1);
        }
        return false;
    }

    private static bool HaveOppositeParity(LLVMValueRef a, LLVMValueRef b, int depth)
    {
        if (depth > 4 || a.IsNull || b.IsNull) return false;
        if (!LLVMIsAConstantInt(a).IsNull && !LLVMIsAConstantInt(b).IsNull)
            return ((LLVMConstIntGetZExtValue(a) ^ LLVMConstIntGetZExtValue(b)) & 1UL) == 1;
        if (IsAddSubOddConst(a, b) || IsAddSubOddConst(b, a)) return true;

        var opA = LLVMGetInstructionOpcode(a);
        var opB = LLVMGetInstructionOpcode(b);
        if (opA is not (LLVMOpcode.Add or LLVMOpcode.Sub) || opB is not (LLVMOpcode.Add or LLVMOpcode.Sub))
            return false;

        var a0 = LLVMGetOperand(a, 0);
        var a1 = LLVMGetOperand(a, 1);
        var b0 = LLVMGetOperand(b, 0);
        var b1 = LLVMGetOperand(b, 1);

        // Also handles `add/sub(x, c1)` vs `add/sub(x, c2)` where c1 and c2 differ in parity (incl. mod 2).
        if (a0.Handle == b0.Handle && !LLVMIsAConstantInt(a1).IsNull && !LLVMIsAConstantInt(b1).IsNull)
            return ((LLVMConstIntGetZExtValue(a1) ^ LLVMConstIntGetZExtValue(b1)) & 1UL) == 1;
        if (opA == LLVMOpcode.Add && opB == LLVMOpcode.Add)
        {
            if (a1.Handle == b1.Handle && !LLVMIsAConstantInt(a0).IsNull && !LLVMIsAConstantInt(b0).IsNull)
                return ((LLVMConstIntGetZExtValue(a0) ^ LLVMConstIntGetZExtValue(b0)) & 1UL) == 1;
            if (a0.Handle == b1.Handle && !LLVMIsAConstantInt(a1).IsNull && !LLVMIsAConstantInt(b0).IsNull)
                return ((LLVMConstIntGetZExtValue(a1) ^ LLVMConstIntGetZExtValue(b0)) & 1UL) == 1;
            if (a1.Handle == b0.Handle && !LLVMIsAConstantInt(a0).IsNull && !LLVMIsAConstantInt(b1).IsNull)
                return ((LLVMConstIntGetZExtValue(a0) ^ LLVMConstIntGetZExtValue(b1)) & 1UL) == 1;
        }
        else if (opA == LLVMOpcode.Sub && opB == LLVMOpcode.Sub && a1.Handle == b1.Handle && !LLVMIsAConstantInt(a0).IsNull && !LLVMIsAConstantInt(b0).IsNull)
            return ((LLVMConstIntGetZExtValue(a0) ^ LLVMConstIntGetZExtValue(b0)) & 1UL) == 1;

        // Handles LICM-hoisted `(i + 1) + j` vs `i + j` (mod 2, addition and subtraction agree).
        if (a0.Handle == b0.Handle) return HaveOppositeParity(a1, b1, depth + 1);
        if (a0.Handle == b1.Handle) return HaveOppositeParity(a1, b0, depth + 1);
        if (a1.Handle == b0.Handle) return HaveOppositeParity(a0, b1, depth + 1);
        if (a1.Handle == b1.Handle) return HaveOppositeParity(a0, b0, depth + 1);
        return false;
    }

    private static bool IsAddSubOddConst(LLVMValueRef expr, LLVMValueRef other)
    {
        var op = LLVMGetInstructionOpcode(expr);
        if (op is not (LLVMOpcode.Add or LLVMOpcode.Sub)) return false;
        var lhs = LLVMGetOperand(expr, 0);
        var rhs = LLVMGetOperand(expr, 1);
        if (lhs.Handle == other.Handle && !LLVMIsAConstantInt(rhs).IsNull && (LLVMConstIntGetZExtValue(rhs) & 1UL) == 1)
            return true;
        if (op == LLVMOpcode.Add && rhs.Handle == other.Handle && !LLVMIsAConstantInt(lhs).IsNull && (LLVMConstIntGetZExtValue(lhs) & 1UL) == 1)
            return true;
        return false;
    }

    /// <summary>
    /// On AArch64, strict ordered FP reductions over loops containing double fdiv + int-to-double
    /// conversion vectorize to predicated SVE fdivr + fadda or NEON fdiv.2d, which stall behind
    /// scalar-throughput dividers on Neoverse-N2. Marking those loops non-vectorizable lets LLVM emit
    /// tight unrolled scalar fdiv + fadd pipelines while keeping vectorization enabled everywhere else
    /// (including SVE fadda on matmul).
    /// </summary>
    public static int DisableAArch64FDivOrderedLoopVectorization(LLVMModuleRef module, TargetMachine target, HashSet<LLVMValueRef>? alreadyPromoted = null)
    {
        if (!target.IsAArch64) return 0;

        var coroId = LLVMGetNamedFunction(module, "llvm.coro.id");
        var helpers = new HashSet<nint>();
        var candidates = new List<LLVMValueRef>();

        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || IsCoroutine(fn, coroId)) continue;
            if (IsSmallFDivIntToDoubleHelper(fn)) helpers.Add(fn.Handle);
        }

        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || IsCoroutine(fn, coroId)) continue;
            if (!HasCfgCycle(fn)) continue;
            if (HasDoubleFAdd(fn) || CallsAnyHelper(fn, helpers)) candidates.Add(fn);
        }
        if (candidates.Count == 0) return 0;

        var toPromote = alreadyPromoted is null
            ? candidates
            : candidates.Where(fn => !alreadyPromoted.Contains(fn)).ToList();
        if (toPromote.Count > 0)
        {
            LlvmModule.RunPassesOnFunctions(module, toPromote, "mem2reg,early-cse", target);
            if (alreadyPromoted is not null)
                foreach (var fn in toPromote) alreadyPromoted.Add(fn);
        }

        var ctx = LLVMGetModuleContext(module);
        var llvmLoopKind = LLVMGetMDKindIDInContext(ctx, "llvm.loop", 9);
        const string disableKey = "llvm.loop.vectorize.enable";
        var keyMd = LLVMMDStringInContext2(ctx, disableKey, (nuint)disableKey.Length);
        var falseMd = LLVMValueAsMetadata(LLVMConstInt(LLVMInt1TypeInContext(ctx), 0, 0));
        var disableVec = LLVMMDNodeInContext2(ctx, [keyMd, falseMd], 2);

        var annotated = 0;
        foreach (var fn in candidates)
        {
            if (!HasDoubleFAdd(fn)) continue;
            var cfg = BuildCfg(fn);
            if (cfg.Blocks.Count < 2) continue;
            var loops = FindNaturalLoops(cfg);
            foreach (var loop in loops)
            {
                if (!HasOrderedDoubleReduction(loop) || !LoopHasFDivAndIntToDouble(loop, helpers)) continue;
                foreach (var latch in loop.Backedges)
                {
                    var term = LLVMGetBasicBlockTerminator(latch);
                    if (term.IsNull || LLVMGetInstructionOpcode(term) != LLVMOpcode.Br) continue;
                    if (!LLVMGetMetadata(term, llvmLoopKind).IsNull) continue;
                    // Distinct self-referencing loop ID: !id = distinct !{!id, !disableVec}.
                    // LLVMMetadataReplaceAllUsesWith consumes and frees the temporary MDNode.
                    var temp = LLVMTemporaryMDNode(ctx, null, 0);
                    var loopId = LLVMMDNodeInContext2(ctx, [temp, disableVec], 2);
                    LLVMMetadataReplaceAllUsesWith(temp, loopId);
                    LLVMSetMetadata(term, llvmLoopKind, LLVMMetadataAsValue(ctx, loopId));
                    annotated++;
                }
            }
        }
        return annotated;
    }

    private static bool IsSmallFDivIntToDoubleHelper(LLVMValueRef fn)
    {
        var blocks = 0;
        var insts = 0;
        var hasFDiv = false;
        var hasIntToDouble = false;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            if (++blocks > 12) return false;
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (++insts > 40) return false;
                var op = LLVMGetInstructionOpcode(inst);
                if (op is LLVMOpcode.Call or LLVMOpcode.Invoke)
                {
                    var callee = LLVMGetCalledValue(inst);
                    if (callee.Handle == fn.Handle) return false;
                }
                if (op == LLVMOpcode.FDiv && LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                    hasFDiv = true;
                else if (op is LLVMOpcode.SIToFP or LLVMOpcode.UIToFP && LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                    hasIntToDouble = true;
            }
        }
        if (!hasFDiv || !hasIntToDouble) return false;
        return !HasCfgCycle(fn);
    }

    private static bool HasDoubleFAdd(LLVMValueRef fn)
    {
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.FAdd && LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                    return true;
        return false;
    }

    private static bool CallsAnyHelper(LLVMValueRef fn, HashSet<nint> helpers)
    {
        if (helpers.Count == 0) return false;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Call && helpers.Contains(LLVMGetCalledValue(inst).Handle))
                    return true;
        return false;
    }

    private static bool HasOrderedDoubleReduction(NaturalLoop loop)
    {
        var headerPhis = new HashSet<nint>();
        for (var inst = LLVMGetFirstInstruction(loop.Header); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (LLVMIsAPHINode(inst).IsNull) break;
            if (LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                headerPhis.Add(inst.Handle);
        }
        if (headerPhis.Count == 0) return false;

        foreach (var bb in loop.Blocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.FAdd || LLVMGetTypeKind(LLVMTypeOf(inst)) != LLVMTypeKind.Double)
                    continue;
                if (TracesToHeaderPhi(LLVMGetOperand(inst, 0), headerPhis, 0)
                    || TracesToHeaderPhi(LLVMGetOperand(inst, 1), headerPhis, 0))
                    return true;
            }
        }
        return false;
    }

    private static bool TracesToHeaderPhi(LLVMValueRef val, HashSet<nint> headerPhis, int depth)
    {
        if (depth > 4 || val.IsNull) return false;
        if (headerPhis.Contains(val.Handle)) return true;
        if (LLVMGetInstructionOpcode(val) != LLVMOpcode.FAdd) return false;
        return TracesToHeaderPhi(LLVMGetOperand(val, 0), headerPhis, depth + 1)
            || TracesToHeaderPhi(LLVMGetOperand(val, 1), headerPhis, depth + 1);
    }

    private static bool LoopHasFDivAndIntToDouble(NaturalLoop loop, HashSet<nint> helpers)
    {
        var hasFDiv = false;
        var hasIntToDouble = false;
        foreach (var bb in loop.Blocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                var op = LLVMGetInstructionOpcode(inst);
                if (op == LLVMOpcode.Call && helpers.Contains(LLVMGetCalledValue(inst).Handle))
                    return true;
                if (op == LLVMOpcode.FDiv && LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                    hasFDiv = true;
                else if (op is LLVMOpcode.SIToFP or LLVMOpcode.UIToFP && LLVMGetTypeKind(LLVMTypeOf(inst)) == LLVMTypeKind.Double)
                    hasIntToDouble = true;
            }
        }
        return hasFDiv && hasIntToDouble;
    }

    private static bool IsCoroutine(LLVMValueRef fn, LLVMValueRef coroId)
    {
        if (coroId.IsNull) return false;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                var op = LLVMGetInstructionOpcode(inst);
                if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                if (LLVMGetCalledValue(inst).Handle == coroId.Handle) return true;
            }
        }
        return false;
    }

    private static bool HasCfgCycle(LLVMValueRef fn)
    {
        var blocks = new List<LLVMBasicBlockRef>();
        var indexOf = new Dictionary<nint, int>();
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            indexOf[bb.Handle] = blocks.Count;
            blocks.Add(bb);
        }
        if (blocks.Count < 2) return false;
        var state = new byte[blocks.Count]; // 0 = unvisited, 1 = on stack, 2 = done
        var stack = new Stack<(int Node, uint NextSucc)>();
        state[0] = 1;
        stack.Push((0, 0));
        while (stack.Count > 0)
        {
            var (u, s) = stack.Pop();
            var term = LLVMGetBasicBlockTerminator(blocks[u]);
            if (term.IsNull) { state[u] = 2; continue; }
            var count = LLVMGetNumSuccessors(term);
            if (s < count)
            {
                stack.Push((u, s + 1));
                var succ = LLVMGetSuccessor(term, s);
                if (!indexOf.TryGetValue(succ.Handle, out var v)) continue;
                if (state[v] == 1) return true;
                if (state[v] == 0) { state[v] = 1; stack.Push((v, 0)); }
            }
            else state[u] = 2;
        }
        return false;
    }

    private static bool HasThrowCallOrIsCoro(LLVMValueRef fn, LLVMValueRef coroId, LLVMValueRef throwOob, LLVMValueRef throwNull, out bool isCoro)
    {
        var hasThrow = false;
        isCoro = false;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                var op = LLVMGetInstructionOpcode(inst);
                if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                var callee = LLVMGetCalledValue(inst);
                if (!coroId.IsNull && callee.Handle == coroId.Handle) { isCoro = true; return false; }
                if ((!throwOob.IsNull && callee.Handle == throwOob.Handle)
                    || (!throwNull.IsNull && callee.Handle == throwNull.Handle))
                    hasThrow = true;
            }
        }
        return hasThrow;
    }

    private sealed class Cfg
    {
        public required List<LLVMBasicBlockRef> Blocks { get; init; }
        public required Dictionary<nint, int> IndexOf { get; init; }
        public required List<int>[] Preds { get; init; }
        public required List<int>[] Succs { get; init; }
        public required int[] Idom { get; init; }

        public bool Dominates(int a, int b)
        {
            if (a == b) return true;
            while (b != a && b != 0 && Idom[b] != b && Idom[b] >= 0) b = Idom[b];
            return b == a;
        }
    }

    private sealed class NaturalLoop
    {
        public required LLVMBasicBlockRef Header { get; init; }
        public required List<LLVMBasicBlockRef> Backedges { get; init; }
        public required List<LLVMBasicBlockRef> Blocks { get; init; }
        public required HashSet<nint> BlockSet { get; init; }
    }

    private static Cfg BuildCfg(LLVMValueRef fn)
    {
        var blocks = new List<LLVMBasicBlockRef>();
        var indexOf = new Dictionary<nint, int>();
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            indexOf[bb.Handle] = blocks.Count;
            blocks.Add(bb);
        }
        var n = blocks.Count;
        var preds = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
        var succs = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < n; i++)
        {
            var term = LLVMGetBasicBlockTerminator(blocks[i]);
            if (term.IsNull) continue;
            var count = LLVMGetNumSuccessors(term);
            for (uint s = 0; s < count; s++)
            {
                var target = LLVMGetSuccessor(term, s);
                if (!indexOf.TryGetValue(target.Handle, out var ti)) continue;
                if (!succs[i].Contains(ti)) succs[i].Add(ti);
                if (!preds[ti].Contains(i)) preds[ti].Add(i);
            }
        }

        // Reverse post-order from entry block 0.
        var visited = new bool[n];
        var postOrder = new List<int>(n);
        var stack = new Stack<(int Node, int NextSucc)>();
        visited[0] = true;
        stack.Push((0, 0));
        while (stack.Count > 0)
        {
            var (u, idx) = stack.Pop();
            if (idx < succs[u].Count)
            {
                stack.Push((u, idx + 1));
                var v = succs[u][idx];
                if (!visited[v]) { visited[v] = true; stack.Push((v, 0)); }
            }
            else postOrder.Add(u);
        }
        var rpoNum = new int[n];
        Array.Fill(rpoNum, -1);
        for (var i = 0; i < postOrder.Count; i++) rpoNum[postOrder[postOrder.Count - 1 - i]] = i;

        var idom = new int[n];
        Array.Fill(idom, -1);
        idom[0] = 0;
        int Intersect(int b1, int b2)
        {
            var f1 = b1;
            var f2 = b2;
            while (f1 != f2)
            {
                while (rpoNum[f1] > rpoNum[f2]) f1 = idom[f1];
                while (rpoNum[f2] > rpoNum[f1]) f2 = idom[f2];
            }
            return f1;
        }
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var p = postOrder.Count - 2; p >= 0; p--)
            {
                var b = postOrder[p];
                var newIdom = -1;
                foreach (var pred in preds[b])
                {
                    if (idom[pred] == -1) continue;
                    newIdom = newIdom == -1 ? pred : Intersect(pred, newIdom);
                }
                if (newIdom != -1 && idom[b] != newIdom)
                {
                    idom[b] = newIdom;
                    changed = true;
                }
            }
        }
        return new Cfg { Blocks = blocks, IndexOf = indexOf, Preds = preds, Succs = succs, Idom = idom };
    }

    private static List<NaturalLoop> FindNaturalLoops(Cfg cfg)
    {
        var byHeader = new Dictionary<int, List<int>>();
        for (var b = 0; b < cfg.Blocks.Count; b++)
        {
            if (cfg.Idom[b] == -1) continue;
            foreach (var s in cfg.Succs[b])
            {
                if (!cfg.Dominates(s, b)) continue;
                if (!byHeader.TryGetValue(s, out var list)) byHeader[s] = list = [];
                list.Add(b);
            }
        }
        var result = new List<NaturalLoop>();
        foreach (var (hi, latches) in byHeader)
        {
            var blockSet = new HashSet<nint> { cfg.Blocks[hi].Handle };
            var blocks = new List<LLVMBasicBlockRef> { cfg.Blocks[hi] };
            var work = new Stack<int>();
            foreach (var li in latches)
            {
                if (blockSet.Add(cfg.Blocks[li].Handle))
                {
                    blocks.Add(cfg.Blocks[li]);
                    work.Push(li);
                }
            }
            while (work.Count > 0)
            {
                var u = work.Pop();
                foreach (var p in cfg.Preds[u])
                {
                    if (cfg.Idom[p] == -1) continue;
                    if (blockSet.Add(cfg.Blocks[p].Handle))
                    {
                        blocks.Add(cfg.Blocks[p]);
                        work.Push(p);
                    }
                }
            }
            result.Add(new NaturalLoop
            {
                Header = cfg.Blocks[hi],
                Backedges = latches.Select(l => cfg.Blocks[l]).ToList(),
                Blocks = blocks,
                BlockSet = blockSet,
            });
        }
        return result;
    }

    private static bool IsThrowBlock(LLVMBasicBlockRef bb, LLVMValueRef throwOob, LLVMValueRef throwNull, out bool isNullThrow) =>
        IsThrowBlock(bb, throwOob, throwNull, out isNullThrow, out _);

    private static bool IsThrowBlock(
        LLVMBasicBlockRef bb,
        LLVMValueRef throwOob,
        LLVMValueRef throwNull,
        out bool isNullThrow,
        out LLVMBasicBlockRef targetThrowBlock)
    {
        isNullThrow = false;
        targetThrowBlock = default;
        var cur = bb;
        for (var hop = 0; hop < 2; hop++)
        {
            var first = LLVMGetFirstInstruction(cur);
            if (first.IsNull || !LLVMIsAPHINode(first).IsNull) break;
            if (LLVMGetNextInstruction(first).IsNull
                && !LLVMIsABranchInst(first).IsNull
                && LLVMIsConditional(first) == 0)
            {
                cur = LLVMGetSuccessor(first, 0);
                continue;
            }
            break;
        }
        var count = 0;
        var sawThrow = false;
        LLVMValueRef last = default;
        for (var inst = LLVMGetFirstInstruction(cur); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (++count > MaxThrowBlockInstructions) return false;
            last = inst;
            var op = LLVMGetInstructionOpcode(inst);
            if (op == LLVMOpcode.Call)
            {
                var callee = LLVMGetCalledValue(inst);
                if (!throwOob.IsNull && callee.Handle == throwOob.Handle) { sawThrow = true; isNullThrow = false; }
                else if (!throwNull.IsNull && callee.Handle == throwNull.Handle) { sawThrow = true; isNullThrow = true; }
                else return false;
            }
            else if (op != LLVMOpcode.Unreachable) return false;
        }
        if (sawThrow && !last.IsNull && LLVMGetInstructionOpcode(last) == LLVMOpcode.Unreachable)
        {
            targetThrowBlock = cur;
            return true;
        }
        return false;
    }

    private static bool IsInvariant(LLVMValueRef value, HashSet<nint> loopBlocks)
    {
        var inst = LLVMIsAInstruction(value);
        if (inst.IsNull) return true;
        return !loopBlocks.Contains(LLVMGetInstructionParent(inst).Handle);
    }

    private sealed record NullGuard(LLVMBasicBlockRef Block, LLVMBasicBlockRef OkBlock, LLVMValueRef Pointer);
    private sealed record BoundsGuard(
        LLVMBasicBlockRef Block,
        LLVMBasicBlockRef OkBlock,
        LLVMValueRef LengthValue,
        LLVMValueRef LengthLoad,
        LLVMValueRef LengthGep,
        LLVMValueRef ArrayPtr,
        ulong Offset);

    private static bool IsCloneableInstruction(LLVMValueRef inst)
    {
        var op = LLVMGetInstructionOpcode(inst);
        if (op is LLVMOpcode.Invoke or LLVMOpcode.LandingPad or LLVMOpcode.Resume
            or LLVMOpcode.CatchPad or LLVMOpcode.CatchSwitch or LLVMOpcode.CleanupPad
            or LLVMOpcode.Switch or LLVMOpcode.IndirectBr or LLVMOpcode.CallBr
            or LLVMOpcode.Alloca or LLVMOpcode.CatchRet or LLVMOpcode.CleanupRet)
            return false;
        var type = LLVMTypeOf(inst);
        if (!type.IsNull && LLVMGetTypeKind(type) == LLVMTypeKind.Token) return false;
        return true;
    }

    private static bool TryCloneCountedLoop(
        LLVMContextRef ctx,
        LLVMBuilderRef builder,
        Cfg cfg,
        NaturalLoop loop,
        uint tbaaKind,
        uint rangeKind,
        LLVMValueRef throwOob,
        LLVMValueRef throwNull,
        HashSet<nint> mutatedBlocks)
    {
        var headerIdx = cfg.IndexOf[loop.Header.Handle];
        var latch = loop.Backedges[0];
        var outsidePreds = cfg.Preds[headerIdx].Where(p => !loop.BlockSet.Contains(cfg.Blocks[p].Handle)).ToList();
        if (outsidePreds.Count != 1) return false;
        var preheader = cfg.Blocks[outsidePreds[0]];
        if (mutatedBlocks.Contains(preheader.Handle)) return false;
        var preTerm = LLVMGetBasicBlockTerminator(preheader);
        if (preTerm.IsNull || LLVMIsABranchInst(preTerm).IsNull || LLVMIsConditional(preTerm) != 0) return false;

        // No outside block may jump into the middle of the loop.
        for (var i = 1; i < loop.Blocks.Count; i++)
        {
            var bi = cfg.IndexOf[loop.Blocks[i].Handle];
            if (cfg.Preds[bi].Any(p => !loop.BlockSet.Contains(cfg.Blocks[p].Handle))) return false;
        }

        // Check instructions and discover unique normal exit block.
        var instCount = 0;
        LLVMBasicBlockRef exitBlock = default;
        var exitingBlocks = new List<LLVMBasicBlockRef>();
        foreach (var bb in loop.Blocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (++instCount > MaxLoopInstructions || !IsCloneableInstruction(inst)) return false;
            }
            var term = LLVMGetBasicBlockTerminator(bb);
            if (term.IsNull) return false;
            var sc = LLVMGetNumSuccessors(term);
            var exits = false;
            for (uint s = 0; s < sc; s++)
            {
                var succ = LLVMGetSuccessor(term, s);
                if (loop.BlockSet.Contains(succ.Handle)) continue;
                if (IsThrowBlock(succ, throwOob, throwNull, out _)) continue;
                if (exitBlock.IsNull) exitBlock = succ;
                else if (exitBlock.Handle != succ.Handle) return false;
                exits = true;
            }
            if (exits) exitingBlocks.Add(bb);
        }
        if (exitBlock.IsNull || exitingBlocks.Count != 1) return false;
        if (mutatedBlocks.Contains(exitBlock.Handle)) return false;
        var exitingBlock = exitingBlocks[0];

        // Require LCSSA: every value defined inside loopBlocks and used outside must only feed exitBlock PHIs.
        var exitPhiUses = new HashSet<nint>();
        for (var inst = LLVMGetFirstInstruction(exitBlock); !inst.IsNull && !LLVMIsAPHINode(inst).IsNull; inst = LLVMGetNextInstruction(inst))
            exitPhiUses.Add(inst.Handle);
        foreach (var bb in loop.Blocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                for (var use = LLVMGetFirstUse(inst); use != 0; use = LLVMGetNextUse(use))
                {
                    var user = LLVMGetUser(use);
                    if (LLVMIsAInstruction(user).IsNull) return false;
                    var ubb = LLVMGetInstructionParent(user);
                    if (loop.BlockSet.Contains(ubb.Handle)) continue;
                    if (ubb.Handle == exitBlock.Handle && exitPhiUses.Contains(user.Handle)) continue;
                    return false;
                }
            }
        }

        // Identify canonical +1 induction variable and invariant limit from the exiting edge.
        if (!TryMatchCountedExit(loop, preheader, latch, exitingBlock, exitBlock, out var iv, out var start, out var limit, out var isSigned, out var exitChecksIv, out var contSucc))
            return false;
        var ivWidth = LLVMGetIntTypeWidth(LLVMTypeOf(iv));
        if (ivWidth is not (32 or 64)) return false;
        var contIdx = cfg.IndexOf[contSucc.Handle];

        // Collect guardable null checks first (dominating loop checks).
        var nullGuards = new List<NullGuard>();
        var guardedNonNull = new HashSet<nint>();
        foreach (var bb in loop.Blocks)
        {
            var term = LLVMGetBasicBlockTerminator(bb);
            if (LLVMIsABranchInst(term).IsNull || LLVMIsConditional(term) == 0) continue;
            var tSucc = LLVMGetSuccessor(term, 0);
            var fSucc = LLVMGetSuccessor(term, 1);
            var tThrow = IsThrowBlock(tSucc, throwOob, throwNull, out var tNull);
            var fThrow = IsThrowBlock(fSucc, throwOob, throwNull, out var fNull);
            if (tThrow == fThrow) continue;
            var isNull = tThrow ? tNull : fNull;
            if (!isNull) continue;
            var ok = tThrow ? fSucc : tSucc;
            if (!loop.BlockSet.Contains(ok.Handle)) continue;
            var cond = LLVMGetCondition(term);
            if (LLVMGetInstructionOpcode(cond) != LLVMOpcode.ICmp) continue;
            var pred = LLVMGetICmpPredicate(cond);
            var expectEq = tThrow;
            if ((expectEq && pred != LLVMIntPredicate.EQ) || (!expectEq && pred != LLVMIntPredicate.NE)) continue;
            var op0 = LLVMGetOperand(cond, 0);
            var op1 = LLVMGetOperand(cond, 1);
            var ptr = LLVMIsNull(op1) != 0 ? op0 : (LLVMIsNull(op0) != 0 ? op1 : default);
            if (ptr.IsNull || LLVMGetTypeKind(LLVMTypeOf(ptr)) != LLVMTypeKind.Pointer) continue;
            if (!IsInvariant(ptr, loop.BlockSet)) continue;
            nullGuards.Add(new NullGuard(bb, ok, ptr));
            guardedNonNull.Add(ptr.Handle);
        }

        // Collect guardable bounds checks using either invariant length or array->length on a guarded non-null array.
        var boundsGuards = new List<BoundsGuard>();
        var guardedBranchBlocks = new HashSet<nint>(nullGuards.Select(g => g.Block.Handle));
        foreach (var bb in loop.Blocks)
        {
            if (guardedBranchBlocks.Contains(bb.Handle)) continue;
            var term = LLVMGetBasicBlockTerminator(bb);
            if (LLVMIsABranchInst(term).IsNull || LLVMIsConditional(term) == 0) continue;
            var tSucc = LLVMGetSuccessor(term, 0);
            var fSucc = LLVMGetSuccessor(term, 1);
            var tThrow = IsThrowBlock(tSucc, throwOob, throwNull, out var tNull);
            var fThrow = IsThrowBlock(fSucc, throwOob, throwNull, out var fNull);
            if (tThrow == fThrow) continue;
            var isNull = tThrow ? tNull : fNull;
            if (isNull) continue;
            var ok = tThrow ? fSucc : tSucc;
            if (!loop.BlockSet.Contains(ok.Handle)) continue;
            var cond = LLVMGetCondition(term);
            if (LLVMGetInstructionOpcode(cond) != LLVMOpcode.ICmp) continue;
            var pred = LLVMGetICmpPredicate(cond);
            var expectUge = tThrow;
            if ((expectUge && pred != LLVMIntPredicate.UGE) || (!expectUge && pred != LLVMIntPredicate.ULT)) continue;
            var idx = LLVMGetOperand(cond, 0);
            var lenVal = LLVMGetOperand(cond, 1);
            if (!TryMatchIvPlusConst(idx, iv, isSigned, out var offset)) continue;
            // When the loop exit tests `iv` (rather than `iv + 1`), `iv < limit` only holds on blocks
            // strictly after the exit branch along its unique continue edge; post-tested loops
            // (`do { _ = a[i]; } while (i++ < len)`) can execute the body/header with `iv == limit`.
            if (exitChecksIv && (contSucc.Handle == loop.Header.Handle || cfg.Preds[contIdx].Count != 1 || !cfg.Dominates(contIdx, cfg.IndexOf[bb.Handle]))) continue;

            if (IsInvariant(lenVal, loop.BlockSet))
            {
                boundsGuards.Add(new BoundsGuard(bb, ok, lenVal, default, default, default, offset));
                guardedBranchBlocks.Add(bb.Handle);
                continue;
            }
            if (TryMatchArrayLengthLoad(lenVal, loop.BlockSet, guardedNonNull, tbaaKind, rangeKind, out var lenLoad, out var lenGep, out var arrPtr))
            {
                boundsGuards.Add(new BoundsGuard(bb, ok, lenVal, lenLoad, lenGep, arrPtr, offset));
                guardedBranchBlocks.Add(bb.Handle);
            }
        }

        if (boundsGuards.Count == 0) return false;

        var startIsConst = !LLVMIsAConstantInt(start).IsNull;
        var limitIsConst = !LLVMIsAConstantInt(limit).IsNull;
        if (startIsConst && LLVMConstIntGetSExtValue(start) < 0) return false;
        if (startIsConst && limitIsConst)
        {
            var emptyOrInvalid = isSigned
                ? LLVMConstIntGetSExtValue(limit) <= LLVMConstIntGetSExtValue(start)
                : LLVMConstIntGetZExtValue(limit) <= LLVMConstIntGetZExtValue(start);
            if (emptyOrInvalid) return false;
        }

        // Avoid duplicating guards whose array isn't guaranteed checked non-null before entering the loop.
        var slowPre = LLVMInsertBasicBlockInContext(ctx, loop.Header, "rce.slow.pre");
        LLVMMoveBasicBlockAfter(slowPre, preheader);
        var fastPre = LLVMInsertBasicBlockInContext(ctx, loop.Header, "rce.fast.pre");
        LLVMMoveBasicBlockAfter(fastPre, slowPre);

        // Build guard blocks in reverse-free order right after preheader.
        var insertAfter = preheader;
        LLVMBasicBlockRef NewGuardBlock(string name)
        {
            var g = LLVMInsertBasicBlockInContext(ctx, slowPre, name);
            LLVMMoveBasicBlockAfter(g, insertAfter);
            insertAfter = g;
            return g;
        }

        var checkBlocks = new List<(LLVMBasicBlockRef Block, Func<LLVMValueRef> Cond)>();
        var ivType = LLVMTypeOf(iv);
        if (LLVMIsAConstantInt(start).IsNull || (isSigned && LLVMConstIntGetSExtValue(start) < 0))
            checkBlocks.Add((NewGuardBlock("rce.g.start"), () => LLVMBuildICmp(builder, LLVMIntPredicate.SGE, start, LLVMConstInt(ivType, 0, 0), "rce.s")));
        if (LLVMIsAConstantInt(start).IsNull || LLVMIsAConstantInt(limit).IsNull)
            checkBlocks.Add((NewGuardBlock("rce.g.limit"), () => LLVMBuildICmp(builder, isSigned ? LLVMIntPredicate.SGT : LLVMIntPredicate.UGT, limit, start, "rce.l")));

        var seenNull = new HashSet<nint>();
        foreach (var ng in nullGuards)
        {
            if (!seenNull.Add(ng.Pointer.Handle)) continue;
            var ptr = ng.Pointer;
            checkBlocks.Add((NewGuardBlock("rce.g.nn"), () => LLVMBuildICmp(builder, LLVMIntPredicate.NE, ptr, LLVMConstNull(LLVMTypeOf(ptr)), "rce.nn")));
        }

        // Cache hoisted array length loads so multiple bounds checks on the same array share one load.
        var hoistedLenByArray = new Dictionary<nint, LLVMValueRef>();
        var seenBound = new HashSet<(nint, nint, ulong)>();
        foreach (var bg in boundsGuards)
        {
            var key = (bg.ArrayPtr.IsNull ? bg.LengthValue.Handle : bg.ArrayPtr.Handle, bg.LengthValue.IsNull ? 0 : LLVMTypeOf(bg.LengthValue).Handle, bg.Offset);
            if (!seenBound.Add(key)) continue;
            var b = bg;
            checkBlocks.Add((NewGuardBlock("rce.g.bnd"), () =>
            {
                var lenVal = b.LengthValue;
                if (!b.LengthLoad.IsNull)
                {
                    if (!hoistedLenByArray.TryGetValue(b.ArrayPtr.Handle, out var hoisted))
                    {
                        var gepRef = b.LengthGep;
                        if (!IsInvariant(gepRef, loop.BlockSet))
                        {
                            var clonedGep = LLVMInstructionClone(b.LengthGep);
                            LLVMInsertIntoBuilderWithName(builder, clonedGep, "rce.lenp");
                            gepRef = clonedGep;
                        }
                        var clonedLoad = LLVMInstructionClone(b.LengthLoad);
                        LLVMSetOperand(clonedLoad, 0, gepRef);
                        LLVMInsertIntoBuilderWithName(builder, clonedLoad, "rce.len");
                        hoistedLenByArray[b.ArrayPtr.Handle] = hoisted = clonedLoad;
                    }
                    lenVal = hoisted;
                }
                var lenWidth = LLVMGetIntTypeWidth(LLVMTypeOf(lenVal));
                var limWidth = LLVMGetIntTypeWidth(LLVMTypeOf(limit));
                var targetWidth = Math.Max(lenWidth, limWidth);
                var targetType = LLVMIntTypeInContext(ctx, targetWidth);
                var limExt = limWidth < targetWidth ? LLVMBuildCast(builder, LLVMOpcode.ZExt, limit, targetType, "rce.lim") : limit;
                var lenExt = lenWidth < targetWidth ? LLVMBuildCast(builder, LLVMOpcode.ZExt, lenVal, targetType, "rce.lext") : lenVal;
                if (b.Offset == 0)
                    return LLVMBuildICmp(builder, LLVMIntPredicate.ULE, limExt, lenExt, "rce.ok");
                var offConst = LLVMConstInt(targetType, b.Offset, 0);
                var enough = LLVMBuildICmp(builder, LLVMIntPredicate.UGE, lenExt, offConst, "rce.ge");
                var room = LLVMBuildBinOp(builder, LLVMOpcode.Sub, lenExt, offConst, "rce.room");
                var fits = LLVMBuildICmp(builder, LLVMIntPredicate.ULE, limExt, room, "rce.fit");
                return LLVMBuildBinOp(builder, LLVMOpcode.And, enough, fits, "rce.ok");
            }));
        }

        // Wire preheader -> first guard (or fastPre if trivial) -> ... -> fastPre, any failure -> slowPre.
        LLVMSetSuccessor(preTerm, 0, checkBlocks.Count > 0 ? checkBlocks[0].Block : fastPre);
        for (var i = 0; i < checkBlocks.Count; i++)
        {
            LLVMPositionBuilderAtEnd(builder, checkBlocks[i].Block);
            var cond = checkBlocks[i].Cond();
            var nextOk = i + 1 < checkBlocks.Count ? checkBlocks[i + 1].Block : fastPre;
            LLVMBuildCondBr(builder, cond, nextOk, slowPre);
        }
        LLVMPositionBuilderAtEnd(builder, slowPre);
        LLVMBuildBr(builder, loop.Header);

        // Rewrite header PHIs' incoming edge from preheader -> slowPre by replacing PHIs cleanly.
        RewritePhiIncomingBlock(builder, loop.Header, preheader, slowPre);

        // Clone all loop blocks (excluding throw blocks).
        var bmap = new Dictionary<nint, LLVMBasicBlockRef>();
        var vmap = new Dictionary<nint, LLVMValueRef>();
        var insertPos = fastPre;
        foreach (var bb in loop.Blocks)
        {
            var cloned = LLVMInsertBasicBlockInContext(ctx, loop.Header, "rce.fast");
            LLVMMoveBasicBlockAfter(cloned, insertPos);
            insertPos = cloned;
            bmap[bb.Handle] = cloned;
        }
        LLVMPositionBuilderAtEnd(builder, fastPre);
        LLVMBuildBr(builder, bmap[loop.Header.Handle]);

        // Pass 1: create PHI shells and clone non-PHI instructions.
        var clonedPhis = new List<(LLVMValueRef OldPhi, LLVMValueRef NewPhi)>();
        var clonedInsts = new List<LLVMValueRef>();
        var guardedSet = new Dictionary<nint, LLVMBasicBlockRef>();
        foreach (var ng in nullGuards) guardedSet[ng.Block.Handle] = ng.OkBlock;
        foreach (var bg in boundsGuards) guardedSet[bg.Block.Handle] = bg.OkBlock;

        foreach (var bb in loop.Blocks)
        {
            var dst = bmap[bb.Handle];
            LLVMPositionBuilderAtEnd(builder, dst);
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (!LLVMIsAPHINode(inst).IsNull)
                {
                    var newPhi = LLVMBuildPhi(builder, LLVMTypeOf(inst), "rce.phi");
                    vmap[inst.Handle] = newPhi;
                    clonedPhis.Add((inst, newPhi));
                    continue;
                }
                if (guardedSet.TryGetValue(bb.Handle, out var okTarget) && inst.Handle == LLVMGetBasicBlockTerminator(bb).Handle)
                {
                    LLVMBuildBr(builder, bmap[okTarget.Handle]);
                    continue;
                }
                var cloned = LLVMInstructionClone(inst);
                LLVMInsertIntoBuilderWithName(builder, cloned, "");
                vmap[inst.Handle] = cloned;
                clonedInsts.Add(cloned);
            }
        }

        // Pass 2: remap operands on cloned non-PHI instructions and branch successors.
        foreach (var inst in clonedInsts)
        {
            var op = LLVMGetInstructionOpcode(inst);
            if (op == LLVMOpcode.Br)
            {
                var sc = LLVMGetNumSuccessors(inst);
                for (uint s = 0; s < sc; s++)
                {
                    var succ = LLVMGetSuccessor(inst, s);
                    if (bmap.TryGetValue(succ.Handle, out var mappedSucc))
                        LLVMSetSuccessor(inst, s, mappedSucc);
                }
                if (LLVMIsConditional(inst) != 0)
                {
                    var cond = LLVMGetCondition(inst);
                    if (vmap.TryGetValue(cond.Handle, out var mappedCond))
                        LLVMSetCondition(inst, mappedCond);
                }
                continue;
            }
            var numOps = LLVMGetNumOperands(inst);
            for (uint k = 0; k < (uint)numOps; k++)
            {
                var operand = LLVMGetOperand(inst, k);
                if (operand.IsNull || !LLVMIsABasicBlock(operand).IsNull) continue;
                if (vmap.TryGetValue(operand.Handle, out var mapped))
                    LLVMSetOperand(inst, k, mapped);
            }
        }

        // Pass 3: populate incoming edges on cloned PHIs.
        foreach (var (oldPhi, newPhi) in clonedPhis)
        {
            var count = LLVMCountIncoming(oldPhi);
            for (uint i = 0; i < count; i++)
            {
                var inVal = LLVMGetIncomingValue(oldPhi, i);
                var inBlk = LLVMGetIncomingBlock(oldPhi, i);
                var mappedVal = vmap.TryGetValue(inVal.Handle, out var mv) ? mv : inVal;
                var mappedBlk = inBlk.Handle == slowPre.Handle ? fastPre : bmap[inBlk.Handle];
                IrBuilder.AddIncoming(newPhi, mappedVal, mappedBlk);
            }
        }

        // Pass 4: append fast-loop incoming values to exitBlock's LCSSA PHIs.
        for (var inst = LLVMGetFirstInstruction(exitBlock); !inst.IsNull && !LLVMIsAPHINode(inst).IsNull; inst = LLVMGetNextInstruction(inst))
        {
            var count = LLVMCountIncoming(inst);
            var extras = new List<(LLVMValueRef Val, LLVMBasicBlockRef Blk)>();
            for (uint i = 0; i < count; i++)
            {
                var inBlk = LLVMGetIncomingBlock(inst, i);
                if (!bmap.TryGetValue(inBlk.Handle, out var clonedBlk)) continue;
                var inVal = LLVMGetIncomingValue(inst, i);
                var mappedVal = vmap.TryGetValue(inVal.Handle, out var mv) ? mv : inVal;
                extras.Add((mappedVal, clonedBlk));
            }
            foreach (var (val, blk) in extras) IrBuilder.AddIncoming(inst, val, blk);
        }

        mutatedBlocks.Add(preheader.Handle);
        mutatedBlocks.Add(exitBlock.Handle);
        foreach (var bb in loop.Blocks) mutatedBlocks.Add(bb.Handle);
        return true;
    }

    private static bool TryMatchCountedExit(
        NaturalLoop loop,
        LLVMBasicBlockRef preheader,
        LLVMBasicBlockRef latch,
        LLVMBasicBlockRef exitingBlock,
        LLVMBasicBlockRef exitBlock,
        out LLVMValueRef iv,
        out LLVMValueRef start,
        out LLVMValueRef limit,
        out bool isSigned,
        out bool exitChecksIv,
        out LLVMBasicBlockRef contSucc)
    {
        iv = start = limit = default;
        isSigned = true;
        exitChecksIv = false;
        contSucc = default;
        var term = LLVMGetBasicBlockTerminator(exitingBlock);
        if (LLVMIsABranchInst(term).IsNull || LLVMIsConditional(term) == 0) return false;
        var tSucc = LLVMGetSuccessor(term, 0);
        var fSucc = LLVMGetSuccessor(term, 1);
        var exitOnTrue = tSucc.Handle == exitBlock.Handle;
        if (!exitOnTrue && fSucc.Handle != exitBlock.Handle) return false;
        contSucc = exitOnTrue ? fSucc : tSucc;
        var cond = LLVMGetCondition(term);
        if (LLVMGetInstructionOpcode(cond) != LLVMOpcode.ICmp) return false;
        var pred = LLVMGetICmpPredicate(cond);
        var lhs = LLVMGetOperand(cond, 0);
        var rhs = LLVMGetOperand(cond, 1);
        if (!IsInvariant(rhs, loop.BlockSet)) return false;

        // Normalize to continue-condition predicate.
        var contPred = exitOnTrue ? InvertPredicate(pred) : pred;
        if (contPred is not (LLVMIntPredicate.NE or LLVMIntPredicate.SLT or LLVMIntPredicate.ULT)) return false;
        isSigned = contPred != LLVMIntPredicate.ULT;

        for (var inst = LLVMGetFirstInstruction(loop.Header); !inst.IsNull && !LLVMIsAPHINode(inst).IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (LLVMCountIncoming(inst) != 2) continue;
            var type = LLVMTypeOf(inst);
            if (LLVMGetTypeKind(type) != LLVMTypeKind.Integer) continue;
            LLVMValueRef initVal = default, backVal = default;
            for (uint i = 0; i < 2; i++)
            {
                var blk = LLVMGetIncomingBlock(inst, i);
                if (blk.Handle == preheader.Handle) initVal = LLVMGetIncomingValue(inst, i);
                else if (blk.Handle == latch.Handle) backVal = LLVMGetIncomingValue(inst, i);
            }
            if (initVal.IsNull || backVal.IsNull) continue;
            if (!IsAddConst(backVal, inst, 1)) continue;
            if (lhs.Handle == backVal.Handle || lhs.Handle == inst.Handle)
            {
                // For `iv < limit`, continuing on `iv` guarantees 0 <= iv < limit.
                // For `next != limit` / `next < limit`, continuing guarantees 0 <= iv < limit when start < limit.
                iv = inst;
                start = initVal;
                limit = rhs;
                exitChecksIv = lhs.Handle == inst.Handle;
                return true;
            }
        }
        return false;
    }

    private static LLVMIntPredicate InvertPredicate(LLVMIntPredicate pred) => pred switch
    {
        LLVMIntPredicate.EQ => LLVMIntPredicate.NE,
        LLVMIntPredicate.NE => LLVMIntPredicate.EQ,
        LLVMIntPredicate.SLT => LLVMIntPredicate.SGE,
        LLVMIntPredicate.SGE => LLVMIntPredicate.SLT,
        LLVMIntPredicate.SLE => LLVMIntPredicate.SGT,
        LLVMIntPredicate.SGT => LLVMIntPredicate.SLE,
        LLVMIntPredicate.ULT => LLVMIntPredicate.UGE,
        LLVMIntPredicate.UGE => LLVMIntPredicate.ULT,
        LLVMIntPredicate.ULE => LLVMIntPredicate.UGT,
        LLVMIntPredicate.UGT => LLVMIntPredicate.ULE,
        _ => pred,
    };

    private static bool IsAddConst(LLVMValueRef value, LLVMValueRef expectedBase, long expectedConst)
    {
        var op = LLVMGetInstructionOpcode(value);
        if (op is not (LLVMOpcode.Add or LLVMOpcode.Sub)) return false;
        var a = LLVMGetOperand(value, 0);
        if (a.Handle != expectedBase.Handle) return false;
        var b = LLVMGetOperand(value, 1);
        if (LLVMIsAConstantInt(b).IsNull) return false;
        var c = LLVMConstIntGetSExtValue(b);
        return (op == LLVMOpcode.Add && c == expectedConst)
            || (op == LLVMOpcode.Sub && expectedConst < 0 && c == -expectedConst);
    }

    private static bool TryMatchIvPlusConst(LLVMValueRef idx, LLVMValueRef iv, bool isSigned, out ulong offset)
    {
        offset = 0;
        var cur = idx;
        while (LLVMGetInstructionOpcode(cur) is LLVMOpcode.ZExt or LLVMOpcode.SExt)
        {
            if (LLVMGetInstructionOpcode(cur) == LLVMOpcode.SExt && !isSigned) return false;
            cur = LLVMGetOperand(cur, 0);
        }
        if (cur.Handle == iv.Handle) return true;
        if (LLVMGetInstructionOpcode(cur) == LLVMOpcode.Add)
        {
            if (!HasNoWrapAddFlag(cur, isSigned)) return false;
            var a = LLVMGetOperand(cur, 0);
            var b = LLVMGetOperand(cur, 1);
            if (!LLVMIsAConstantInt(b).IsNull)
            {
                var c = LLVMConstIntGetSExtValue(b);
                if (c >= 0 && TryMatchIvPlusConst(a, iv, isSigned, out var baseOff) && baseOff <= ulong.MaxValue - (ulong)c)
                {
                    offset = baseOff + (ulong)c;
                    return true;
                }
            }
        }
        return false;
    }

    // LLVM 18's C API lacks LLVMGetNUW/LLVMGetNSW; inspect the printed opcode prefix so wrapping
    // integer adds cannot bypass the hoisted unsigned bounds check.
    private static bool HasNoWrapAddFlag(LLVMValueRef addInst, bool isSigned)
    {
        var text = TakeMessage(LLVMPrintValueToString(addInst)) ?? "";
        var idx = text.IndexOf(" = add ", StringComparison.Ordinal);
        if (idx >= 0) text = text[(idx + 7)..];
        else if (text.StartsWith("add ", StringComparison.Ordinal)) text = text[4..];
        else return false;
        var hasNuw = text.StartsWith("nuw ", StringComparison.Ordinal);
        var hasNsw = isSigned && (text.StartsWith("nsw ", StringComparison.Ordinal) || text.StartsWith("nuw nsw ", StringComparison.Ordinal));
        return hasNuw || hasNsw;
    }

    private static bool TryMatchArrayLengthLoad(
        LLVMValueRef lenVal,
        HashSet<nint> loopBlocks,
        HashSet<nint> guardedNonNull,
        uint tbaaKind,
        uint rangeKind,
        out LLVMValueRef loadInst,
        out LLVMValueRef gepInst,
        out LLVMValueRef arrayPtr)
    {
        loadInst = gepInst = arrayPtr = default;
        var cur = lenVal;
        if (LLVMGetInstructionOpcode(cur) == LLVMOpcode.Trunc)
            cur = LLVMGetOperand(cur, 0);
        if (LLVMIsALoadInst(cur).IsNull) return false;
        if (LLVMGetIntTypeWidth(LLVMTypeOf(cur)) != 64) return false;
        if (LLVMGetMetadata(cur, tbaaKind).IsNull || LLVMGetMetadata(cur, rangeKind).IsNull) return false;
        var ptr = LLVMGetOperand(cur, 0);
        if (LLVMIsAGetElementPtrInst(ptr).IsNull) return false;
        var basePtr = LLVMGetOperand(ptr, 0);
        if (!IsInvariant(basePtr, loopBlocks) || !guardedNonNull.Contains(basePtr.Handle)) return false;
        // Verify this is the exact 1-field GEP into csrt_Array.length (byte offset 8).
        if (LLVMGetNumOperands(ptr) == 2)
        {
            var off = LLVMGetOperand(ptr, 1);
            if (LLVMIsAConstantInt(off).IsNull || LLVMConstIntGetZExtValue(off) != 8) return false;
        }
        else if (LLVMGetNumOperands(ptr) == 3)
        {
            var i0 = LLVMGetOperand(ptr, 1);
            var i1 = LLVMGetOperand(ptr, 2);
            if (LLVMIsAConstantInt(i0).IsNull || LLVMConstIntGetZExtValue(i0) != 0) return false;
            if (LLVMIsAConstantInt(i1).IsNull || LLVMConstIntGetZExtValue(i1) != 1) return false;
        }
        else return false;

        loadInst = cur;
        gepInst = ptr;
        arrayPtr = basePtr;
        return true;
    }

    private static void RewritePhiIncomingBlock(LLVMBuilderRef builder, LLVMBasicBlockRef bb, LLVMBasicBlockRef oldPred, LLVMBasicBlockRef newPred)
    {
        var phis = new List<LLVMValueRef>();
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull && !LLVMIsAPHINode(inst).IsNull; inst = LLVMGetNextInstruction(inst))
            phis.Add(inst);
        foreach (var oldPhi in phis)
        {
            var count = LLVMCountIncoming(oldPhi);
            var vals = new LLVMValueRef[count];
            var blks = new LLVMBasicBlockRef[count];
            var changed = false;
            for (uint i = 0; i < count; i++)
            {
                vals[i] = LLVMGetIncomingValue(oldPhi, i);
                var blk = LLVMGetIncomingBlock(oldPhi, i);
                if (blk.Handle == oldPred.Handle) { blks[i] = newPred; changed = true; }
                else blks[i] = blk;
            }
            if (!changed) continue;
            LLVMPositionBuilderBefore(builder, oldPhi);
            var newPhi = LLVMBuildPhi(builder, LLVMTypeOf(oldPhi), "");
            for (var i = 0; i < count; i++) IrBuilder.AddIncoming(newPhi, vals[i], blks[i]);
            LLVMReplaceAllUsesWith(oldPhi, newPhi);
            LLVMInstructionEraseFromParent(oldPhi);
        }
    }
}
