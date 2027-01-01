using System.Collections;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Wasm;

/// <summary>
/// GC roots on wasm32 (docs/adr/0011-wasm32.md). csrt's collector is conservative: it finds references
/// by scanning memory. On native targets every live value is in memory or in a register spilled by
/// setjmp; in WebAssembly, values held in locals and on the operand stack live inside the engine,
/// where a scan of linear memory can't see them. So after optimization this pass gives every value
/// that may hold a reference and is live across a call that may collect a slot in its function's
/// linear-memory stack frame, and stores the value there (volatile) right where it is defined. A slot
/// always holds the latest value of its SSA value, and keeps it until the function returns, so every
/// object a frame can still reach (directly, or through an interior pointer derived from it) is in
/// memory whenever a collection runs. The collector scans the stack from its own frame up to
/// __stack_high, plus the data segment (gc.c).
///
/// "May collect": calls that can reach csrt_gc_collect_now (or make an indirect call). "May hold a
/// reference": pointers, aggregates and vectors containing pointers, and integers made from pointers
/// (ptrtoint).
/// </summary>
public static class RootSpilling
{
    private const string Collector = "csrt_gc_collect_now";
    // Values from llvm-c/Core.h (not yet enumerated in Csharpc.Llvm.LLVMOpcode).
    private const LLVMOpcode OpcodeInsertElement = (LLVMOpcode)51;
    private const LLVMOpcode OpcodeShuffleVector = (LLVMOpcode)52;

    public static void Run(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        var collector = LLVMGetNamedFunction(m, Collector);
        if (collector.IsNull || LLVMIsDeclaration(collector) != 0) return; // no GC in this program
        var graph = new Ir.CallGraph(m);
        var mayCollect = graph.Reaching([collector.Handle]);
        bool CallMayCollect(LLVMValueRef call)
        {
            if (Ir.IsInlineAsmCall(call)) return false;
            var callee = Ir.DirectCallee(call);
            if (!callee.IsNull) return mayCollect.Contains(callee.Handle);
            if (graph.ResolveClosedCall(call) is { } targets)
                return targets.Any(t => mayCollect.Contains(t));
            return true;
        }
        using var b = new IrBuilder(llvm);
        foreach (var fn in Ir.DefinedFunctions(m))
            if (mayCollect.Contains(fn.Handle)) // functions that can't collect have no safepoints
                SpillFunction(fn, llvm, b, CallMayCollect);
    }

    private static void SpillFunction(LLVMValueRef fn, LlvmContext llvm, IrBuilder b, Func<LLVMValueRef, bool> mayCollect)
    {
        var blocks = Ir.Blocks(fn);
        var tainted = FindTaintedValues(fn, blocks, llvm);
        // Candidate values: arguments and instructions that may hold a reference.
        Dictionary<nint, int> index = [];
        List<LLVMValueRef> values = [];
        void Consider(LLVMValueRef v)
        {
            if (MayHoldReference(v, tainted)) { index[v.Handle] = values.Count; values.Add(v); }
        }
        for (var i = 0u; i < LLVMCountParams(fn); i++) Consider(LLVMGetParam(fn, i));
        // Positions of the instructions in their blocks, and each block's safepoints (ascending).
        var blockIndex = new Dictionary<nint, int>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++) blockIndex[blocks[i].Handle] = i;
        var safepoints = new List<int>?[blocks.Count];
        List<(int Block, int Position)> definition = [];
        for (var i = 0; i < values.Count; i++) definition.Add((0, -1)); // arguments
        for (var i = 0; i < blocks.Count; i++)
        {
            var position = 0;
            for (var inst = LLVMGetFirstInstruction(blocks[i]); !inst.IsNull; inst = LLVMGetNextInstruction(inst), position++)
            {
                var before = values.Count;
                Consider(inst);
                if (values.Count > before) definition.Add((i, position));
                if (Ir.IsCall(inst) && mayCollect(inst)) (safepoints[i] ??= []).Add(position);
            }
        }
        var n = values.Count;
        if (n == 0 || Array.TrueForAll(safepoints, s => s is null)) return;

        bool SafepointBetween(int block, int after, int before) // strictly between the two positions
        {
            if (safepoints[block] is not { } list) return false;
            var k = list.BinarySearch(after + 1);
            if (k < 0) k = ~k;
            return k < list.Count && list[k] < before;
        }

        // The uses of every value; a phi's operand is used at the end of its incoming block (position int.MaxValue).
        var uses = new List<(int Block, int Position)>?[n];
        var predecessors = new List<int>[blocks.Count];
        for (var i = 0; i < blocks.Count; i++) predecessors[i] = [];
        for (var i = 0; i < blocks.Count; i++)
        {
            foreach (var s in Ir.Successors(blocks[i])) predecessors[blockIndex[s.Handle]].Add(i);
            var position = 0;
            for (var inst = LLVMGetFirstInstruction(blocks[i]); !inst.IsNull; inst = LLVMGetNextInstruction(inst), position++)
            {
                if (Ir.Opcode(inst) == LLVMOpcode.PHI)
                {
                    for (var k = 0u; k < LLVMCountIncoming(inst); k++)
                        if (index.TryGetValue(LLVMGetIncomingValue(inst, k).Handle, out var v)
                            && blockIndex.TryGetValue(LLVMGetIncomingBlock(inst, k).Handle, out var from))
                            (uses[v] ??= []).Add((from, int.MaxValue));
                }
                else
                    foreach (var operand in Ir.Operands(inst))
                        if (index.TryGetValue(operand.Handle, out var v)) (uses[v] ??= []).Add((i, position));
            }
        }

        // Values live across a call that may collect. Each value's live range is walked from its uses back to its definition, up
        // to the first safepoint in it. Nothing is kept per block and value: bit sets of every value per block took gigabytes on
        // the large functions of reflection-based serializers (#590).
        var spill = new BitArray(n);
        var visited = new int[blocks.Count]; // the last value (+ 1) that was live into the block
        var work = new Stack<int>();
        bool IsLiveAcrossSafepoint(int v)
        {
            if (uses[v] is not { } list) return false;
            var (defBlock, defPosition) = definition[v];
            work.Clear();
            bool Reaches(int block, int position) // live in the block up to the position: true at a safepoint
            {
                if (block == defBlock && position > defPosition) return SafepointBetween(block, defPosition, position);
                if (SafepointBetween(block, -1, position)) return true;
                if (visited[block] != v + 1)
                {
                    visited[block] = v + 1;
                    foreach (var p in predecessors[block]) work.Push(p);
                }
                return false;
            }
            foreach (var (block, position) in list)
                if (Reaches(block, position)) return true;
            while (work.TryPop(out var block))
                if (Reaches(block, int.MaxValue)) return true;
            return false;
        }
        for (var v = 0; v < n; v++) spill[v] = IsLiveAcrossSafepoint(v);

        // One slot per spilled value, in the entry block; a volatile store where the value is defined.
        var entry = LLVMGetEntryBasicBlock(fn);
        var firstInEntry = LLVMGetFirstInstruction(entry);
        for (var v = 0; v < n; v++)
        {
            if (!spill[v]) continue;
            var value = values[v];
            var type = LLVMTypeOf(value);
            b.PositionBefore(firstInEntry);
            var slot = b.Alloca(type, "gcroot");
            if (!LLVMIsAArgument(value).IsNull)
            {
                b.PositionBefore(firstInEntry);
                var store = b.Store(value, slot);
                LLVMSetVolatile(store, 1);
            }
            else if (Ir.Opcode(value) == LLVMOpcode.PHI)
            {
                b.PositionBefore(FirstNonPhi(LLVMGetInstructionParent(value)));
                var store = b.Store(value, slot);
                LLVMSetVolatile(store, 1);
            }
            else if (Ir.Opcode(value) == LLVMOpcode.Invoke)
            {
                SpillInvokeResult(llvm, b, value, slot, index, values);
            }
            else
            {
                b.PositionBefore(LLVMGetNextInstruction(value));
                var store = b.Store(value, slot);
                LLVMSetVolatile(store, 1);
            }
        }
    }

    private static unsafe void SpillInvokeResult(LlvmContext llvm, IrBuilder b, LLVMValueRef invoke, LLVMValueRef slot,
        Dictionary<nint, int> index, List<LLVMValueRef> trackedValues)
    {
        var invokeBB = LLVMGetInstructionParent(invoke);
        var normalDest = LLVMGetNormalDest(invoke);
        var edgeCount = 0;
        HashSet<nint> seenUsers = [];
        for (var use = LLVMGetFirstUse(LLVMBasicBlockAsValue(normalDest)); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            if (LLVMIsAInstruction(user).IsNull || !seenUsers.Add(user.Handle)) continue;
            var succCount = LLVMGetNumSuccessors(user);
            for (var s = 0u; s < succCount; s++)
                if (LLVMGetSuccessor(user, s) == normalDest) edgeCount++;
        }

        if (edgeCount == 1)
        {
            b.PositionBefore(FirstNonPhi(normalDest));
            var store = b.Store(invoke, slot);
            LLVMSetVolatile(store, 1);
            return;
        }

        var splitBB = LLVMInsertBasicBlockInContext(llvm.Ref, normalDest, "gcroot.split");
        LLVMSetNormalDest(invoke, splitBB);
        b.PositionAtEnd(splitBB);
        var splitStore = b.Store(invoke, slot);
        LLVMSetVolatile(splitStore, 1);
        b.Br(normalDest);

        List<LLVMValueRef> phis = [];
        for (var inst = LLVMGetFirstInstruction(normalDest); !inst.IsNull && Ir.Opcode(inst) == LLVMOpcode.PHI; inst = LLVMGetNextInstruction(inst))
            phis.Add(inst);
        foreach (var oldPhi in phis)
        {
            var count = LLVMCountIncoming(oldPhi);
            var values = new LLVMValueRef[count];
            var blocks = new LLVMBasicBlockRef[count];
            var changed = false;
            for (var i = 0u; i < count; i++)
            {
                values[i] = LLVMGetIncomingValue(oldPhi, i);
                var inBB = LLVMGetIncomingBlock(oldPhi, i);
                if (inBB == invokeBB) { blocks[i] = splitBB; changed = true; }
                else blocks[i] = inBB;
            }
            if (!changed) continue;
            var name = Ir.Name(oldPhi);
            var phiLoc = LLVMInstructionGetDebugLoc(oldPhi);
            b.PositionBefore(oldPhi);
            var newPhi = LLVMBuildPhi(b.Ref, LLVMTypeOf(oldPhi), "");
            fixed (LLVMValueRef* pv = values)
            fixed (LLVMBasicBlockRef* pb = blocks)
                LLVMAddIncomingPtr(newPhi, pv, pb, count);
            if (!phiLoc.IsNull) LLVMInstructionSetDebugLoc(newPhi, phiLoc);
            LLVMReplaceAllUsesWith(oldPhi, newPhi);
            if (index.Remove(oldPhi.Handle, out var phiIdx))
            {
                trackedValues[phiIdx] = newPhi;
                index[newPhi.Handle] = phiIdx;
            }
            LLVMInstructionEraseFromParent(oldPhi);
            if (name.Length > 0) newPhi.SetName(name);
        }
    }

    private static LLVMValueRef FirstNonPhi(LLVMBasicBlockRef bb)
    {
        var inst = LLVMGetFirstInstruction(bb);
        while (Ir.Opcode(inst) == LLVMOpcode.PHI) inst = LLVMGetNextInstruction(inst);
        return inst;
    }

    private static bool MayHoldReference(LLVMValueRef value, HashSet<nint> tainted)
    {
        if (!LLVMIsAAllocaInst(value).IsNull) return false; // the stack frame itself
        return TypeMayHoldReference(LLVMTypeOf(value)) || tainted.Contains(value.Handle);
    }

    /// <summary>
    /// Finds non-pointer-typed SSA values in <paramref name="fn"/> that may carry GC reference bits:
    /// values derived from <c>ptrtoint</c>, values flowing into <c>inttoptr</c>, and integer/aggregate
    /// loads from pointer-containing memory (such as SROA/GVN-coalesced <c>i64</c> <c>Span&lt;T&gt;</c>
    /// values on 4-byte-pointer wasm32). Kept separate from <see cref="TypeMayHoldReference"/> so
    /// extracting an integer field (e.g. a span's length) from a pointer-typed struct does not taint it.
    /// </summary>
    private static HashSet<nint> FindTaintedValues(LLVMValueRef fn, List<LLVMBasicBlockRef> blocks, LlvmContext llvm)
    {
        HashSet<nint> tainted = [];
        List<LLVMValueRef> allInsts = [];
        List<LLVMValueRef> loads = [];
        List<LLVMValueRef> stores = [];
        List<LLVMValueRef> allocas = [];
        Stack<LLVMValueRef> backwardIntToPtr = new();
        Stack<LLVMValueRef> backwardEscape = new();
        HashSet<nint> escapes = [];

        // Seed forward taint from ptrtoint, i64+ parameters / non-benign call results (ABI-coerced
        // 8-byte { ptr, i32 } values such as Span<T> on wasm32), and collect backward seeds for
        // inttoptr / escapes.
        for (var i = 0u; i < LLVMCountParams(fn); i++)
        {
            var param = LLVMGetParam(fn, i);
            if (!TypeMayHoldReference(LLVMTypeOf(param)) && TypeCanHoldCoalescedSpan(LLVMTypeOf(param)))
                tainted.Add(param.Handle);
        }
        foreach (var bb in blocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                allInsts.Add(inst);
                var op = Ir.Opcode(inst);
                switch (op)
                {
                    case LLVMOpcode.Alloca:
                        allocas.Add(inst);
                        break;
                    case LLVMOpcode.PtrToInt:
                        if (TypeCanHoldPointerBits(LLVMTypeOf(inst))) tainted.Add(inst.Handle);
                        break;
                    case LLVMOpcode.IntToPtr:
                        backwardIntToPtr.Push(LLVMGetOperand(inst, 0));
                        backwardEscape.Push(LLVMGetOperand(inst, 0));
                        break;
                    case LLVMOpcode.Load:
                        if (!TypeMayHoldReference(LLVMTypeOf(inst)) && TypeCanHoldPointerBits(LLVMTypeOf(inst)))
                            loads.Add(inst);
                        break;
                    case LLVMOpcode.Store:
                        stores.Add(inst);
                        backwardEscape.Push(LLVMGetOperand(inst, 0));
                        break;
                    case LLVMOpcode.AtomicRMW:
                        backwardEscape.Push(LLVMGetOperand(inst, 1));
                        break;
                    case LLVMOpcode.AtomicCmpXchg:
                        backwardEscape.Push(LLVMGetOperand(inst, 2));
                        break;
                    case LLVMOpcode.Ret:
                        if (LLVMGetNumOperands(inst) > 0) backwardEscape.Push(LLVMGetOperand(inst, 0));
                        break;
                    case LLVMOpcode.Call or LLVMOpcode.Invoke:
                        if (!TypeMayHoldReference(LLVMTypeOf(inst))
                            && TypeCanHoldCoalescedSpan(LLVMTypeOf(inst))
                            && !IsBenignScalarIntrinsic(inst))
                            tainted.Add(inst.Handle);
                        if (!Ir.IsInlineAsmCall(inst))
                        {
                            var argCount = LLVMGetNumArgOperands(inst);
                            for (var i = 0u; i < argCount; i++) backwardEscape.Push(LLVMGetOperand(inst, i));
                        }
                        break;
                }
            }
        }

        // Backward propagation helper: values that can flow into `inttoptr` (tainted) or into a
        // store/call/return (used to classify opaque loads that carry pointer bits). Uses its own
        // visited set so an already-marked value never short-circuits reaching sibling operands.
        static void PropagateBackward(Stack<LLVMValueRef> work, HashSet<nint> marked)
        {
            HashSet<nint> visited = [];
            while (work.TryPop(out var v))
            {
                if (v.IsNull || LLVMIsConstant(v) != 0 || !LLVMIsAAllocaInst(v).IsNull) continue;
                var ty = LLVMTypeOf(v);
                if (TypeMayHoldReference(ty) || !TypeCanHoldPointerBits(ty)) continue;
                if (!visited.Add(v.Handle)) continue;
                marked.Add(v.Handle);
                if (LLVMIsAInstruction(v).IsNull) continue;
                switch (Ir.Opcode(v))
                {
                    case LLVMOpcode.Add or LLVMOpcode.Sub or LLVMOpcode.And or LLVMOpcode.Or or LLVMOpcode.Xor:
                        work.Push(LLVMGetOperand(v, 0));
                        work.Push(LLVMGetOperand(v, 1));
                        break;
                    case LLVMOpcode.Shl or LLVMOpcode.LShr or LLVMOpcode.AShr
                        or LLVMOpcode.ZExt or LLVMOpcode.SExt or LLVMOpcode.Trunc or LLVMOpcode.BitCast or LLVMOpcode.Freeze:
                        work.Push(LLVMGetOperand(v, 0));
                        break;
                    case LLVMOpcode.PHI:
                        for (var k = 0u; k < LLVMCountIncoming(v); k++) work.Push(LLVMGetIncomingValue(v, k));
                        break;
                    case LLVMOpcode.Select:
                        work.Push(LLVMGetOperand(v, 1));
                        work.Push(LLVMGetOperand(v, 2));
                        break;
                    case LLVMOpcode.InsertValue or OpcodeInsertElement or OpcodeShuffleVector:
                        work.Push(LLVMGetOperand(v, 0));
                        work.Push(LLVMGetOperand(v, 1));
                        break;
                    case LLVMOpcode.ExtractValue or LLVMOpcode.ExtractElement:
                        work.Push(LLVMGetOperand(v, 0));
                        break;
                }
            }
        }

        PropagateBackward(backwardIntToPtr, tainted);
        PropagateBackward(backwardEscape, escapes);

        // Classify allocas that may contain references (by allocated type, escaping to a call/memcpy,
        // or receiving a store of a reference/tainted value).
        HashSet<nint> pointerAllocas = [];
        Dictionary<nint, List<nint>> ptrToAllocas = [];
        foreach (var alloca in allocas)
        {
            var isPtrAlloca = TypeMayHoldReference(LLVMGetAllocatedType(alloca));
            HashSet<nint> seen = [alloca.Handle];
            Stack<LLVMValueRef> ptrWork = new();
            ptrWork.Push(alloca);
            while (ptrWork.TryPop(out var cur))
            {
                if (!ptrToAllocas.TryGetValue(cur.Handle, out var list)) ptrToAllocas[cur.Handle] = list = [];
                list.Add(alloca.Handle);
                for (var use = LLVMGetFirstUse(cur); use != 0; use = LLVMGetNextUse(use))
                {
                    var user = LLVMGetUser(use);
                    if (LLVMIsAInstruction(user).IsNull) continue;
                    var uop = Ir.Opcode(user);
                    switch (uop)
                    {
                        case LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast or LLVMOpcode.Freeze or LLVMOpcode.PHI:
                            if (seen.Add(user.Handle)) ptrWork.Push(user);
                            break;
                        case LLVMOpcode.Select when LLVMGetOperand(user, 1) == cur || LLVMGetOperand(user, 2) == cur:
                            if (seen.Add(user.Handle)) ptrWork.Push(user);
                            break;
                        case LLVMOpcode.Load:
                            break;
                        case LLVMOpcode.Store:
                            // Storing the alloca's address itself into memory escapes it.
                            if (LLVMGetOperand(user, 0) == cur) isPtrAlloca = true;
                            break;
                        case LLVMOpcode.Call or LLVMOpcode.Invoke:
                            if (!IsBenignAllocaIntrinsic(user)) isPtrAlloca = true;
                            break;
                        default:
                            isPtrAlloca = true;
                            break;
                    }
                }
            }
            if (isPtrAlloca) pointerAllocas.Add(alloca.Handle);
        }

        var rangeMdKind = LLVMGetMDKindIDInContext(llvm.Ref, "range", 5);

        // Fixed point: propagate stores -> pointerAllocas -> loads -> forward arithmetic/casts/phis/aggregates.
        bool changed;
        do
        {
            changed = false;

            foreach (var store in stores)
            {
                var val = LLVMGetOperand(store, 0);
                if (!TypeMayHoldReference(LLVMTypeOf(val)) && !tainted.Contains(val.Handle)) continue;
                var ptr = LLVMGetOperand(store, 1);
                if (ptrToAllocas.TryGetValue(ptr.Handle, out var targetAllocas))
                    foreach (var a in targetAllocas)
                        if (pointerAllocas.Add(a)) changed = true;
            }

            foreach (var ld in loads)
            {
                if (tainted.Contains(ld.Handle)) continue;
                var ty = LLVMTypeOf(ld);
                var ptr = LLVMGetOperand(ld, 0);

                if (OriginsAreOnlyAllocas(ptr, ptrToAllocas, out var originAllocas))
                {
                    foreach (var a in originAllocas)
                        if (pointerAllocas.Contains(a))
                        {
                            tainted.Add(ld.Handle);
                            changed = true;
                            break;
                        }
                    continue;
                }

                // Non-alloca load (heap, parameter, global): skip !range-annotated scalar loads (e.g.
                // array/string lengths) and loads from pointer-free globals.
                if (!LLVMGetMetadata(ld, rangeMdKind).IsNull) continue;
                if (IsPointerFreeGlobal(ptr)) continue;

                if (GepTargetMayHoldReference(ptr)
                    || escapes.Contains(ld.Handle)
                    || (TypeCanHoldCoalescedSpan(ty) && GepSourceMayHoldReference(ptr)))
                {
                    tainted.Add(ld.Handle);
                    changed = true;
                }
            }

            foreach (var inst in allInsts)
            {
                if (tainted.Contains(inst.Handle)) continue;
                var ty = LLVMTypeOf(inst);
                if (TypeMayHoldReference(ty) || !TypeCanHoldPointerBits(ty)) continue;
                if (PropagatesTaintForward(inst, tainted))
                {
                    tainted.Add(inst.Handle);
                    changed = true;
                }
            }
        }
        while (changed);

        return tainted;
    }

    private static bool PropagatesTaintForward(LLVMValueRef inst, HashSet<nint> tainted) => Ir.Opcode(inst) switch
    {
        LLVMOpcode.Add or LLVMOpcode.Sub or LLVMOpcode.And or LLVMOpcode.Or or LLVMOpcode.Xor =>
            tainted.Contains(LLVMGetOperand(inst, 0).Handle) || tainted.Contains(LLVMGetOperand(inst, 1).Handle),
        LLVMOpcode.Shl or LLVMOpcode.LShr or LLVMOpcode.AShr
            or LLVMOpcode.ZExt or LLVMOpcode.SExt or LLVMOpcode.Trunc or LLVMOpcode.BitCast or LLVMOpcode.Freeze =>
            tainted.Contains(LLVMGetOperand(inst, 0).Handle),
        LLVMOpcode.PHI => AnyIncomingTainted(inst, tainted),
        LLVMOpcode.Select =>
            tainted.Contains(LLVMGetOperand(inst, 1).Handle) || tainted.Contains(LLVMGetOperand(inst, 2).Handle),
        LLVMOpcode.InsertValue or OpcodeInsertElement or OpcodeShuffleVector =>
            tainted.Contains(LLVMGetOperand(inst, 0).Handle) || tainted.Contains(LLVMGetOperand(inst, 1).Handle),
        LLVMOpcode.ExtractValue or LLVMOpcode.ExtractElement =>
            tainted.Contains(LLVMGetOperand(inst, 0).Handle),
        _ => false,
    };

    private static bool AnyIncomingTainted(LLVMValueRef phi, HashSet<nint> tainted)
    {
        for (var k = 0u; k < LLVMCountIncoming(phi); k++)
            if (tainted.Contains(LLVMGetIncomingValue(phi, k).Handle)) return true;
        return false;
    }

    private static bool IsBenignAllocaIntrinsic(LLVMValueRef call)
    {
        var callee = Ir.DirectCallee(call);
        if (callee.IsNull) return false;
        var name = Ir.Name(callee);
        return name.StartsWith("llvm.lifetime.", StringComparison.Ordinal)
            || name.StartsWith("llvm.dbg.", StringComparison.Ordinal)
            || name.StartsWith("llvm.memset.", StringComparison.Ordinal)
            || name.StartsWith("llvm.invariant.", StringComparison.Ordinal)
            || name.StartsWith("llvm.objectsize.", StringComparison.Ordinal);
    }

    private static bool IsBenignScalarIntrinsic(LLVMValueRef call)
    {
        var callee = Ir.DirectCallee(call);
        if (callee.IsNull) return false;
        var name = Ir.Name(callee);
        return name.StartsWith("llvm.ctlz.", StringComparison.Ordinal)
            || name.StartsWith("llvm.cttz.", StringComparison.Ordinal)
            || name.StartsWith("llvm.ctpop.", StringComparison.Ordinal)
            || name.StartsWith("llvm.fptosi.", StringComparison.Ordinal)
            || name.StartsWith("llvm.fptoui.", StringComparison.Ordinal)
            || name.StartsWith("llvm.abs.", StringComparison.Ordinal)
            || name.StartsWith("llvm.smax.", StringComparison.Ordinal)
            || name.StartsWith("llvm.smin.", StringComparison.Ordinal)
            || name.StartsWith("llvm.umax.", StringComparison.Ordinal)
            || name.StartsWith("llvm.umin.", StringComparison.Ordinal)
            || name.StartsWith("llvm.readcyclecounter", StringComparison.Ordinal)
            || name.StartsWith("llvm.is.constant.", StringComparison.Ordinal)
            || name.StartsWith("llvm.objectsize.", StringComparison.Ordinal);
    }

    private static bool OriginsAreOnlyAllocas(LLVMValueRef ptr, Dictionary<nint, List<nint>> ptrToAllocas, out List<nint> allocas)
    {
        allocas = [];
        if (!ptrToAllocas.TryGetValue(ptr.Handle, out var mapped)) return false;
        // Verify that a PHI/Select didn't merge an alloca with a non-alloca pointer.
        HashSet<nint> visited = [];
        Stack<LLVMValueRef> work = new();
        work.Push(ptr);
        while (work.TryPop(out var cur))
        {
            if (!visited.Add(cur.Handle)) continue;
            if (!LLVMIsAAllocaInst(cur).IsNull) continue;
            if (LLVMIsAInstruction(cur).IsNull) return false;
            switch (Ir.Opcode(cur))
            {
                case LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast or LLVMOpcode.Freeze:
                    work.Push(LLVMGetOperand(cur, 0));
                    break;
                case LLVMOpcode.Select:
                    work.Push(LLVMGetOperand(cur, 1));
                    work.Push(LLVMGetOperand(cur, 2));
                    break;
                case LLVMOpcode.PHI:
                    for (var k = 0u; k < LLVMCountIncoming(cur); k++) work.Push(LLVMGetIncomingValue(cur, k));
                    break;
                default:
                    return false;
            }
        }
        allocas = mapped;
        return true;
    }

    private static bool IsPointerFreeGlobal(LLVMValueRef ptr)
    {
        // Only immutable globals with pointer-free value types are guaranteed never to hold a
        // runtime-stored GC reference; opaque-pointer mutable globals (e.g. [8 x i8] or i64) can
        // receive a pointer store in another instruction or function.
        var cur = ptr;
        for (var depth = 0; depth < 8; depth++)
        {
            if (!LLVMIsAGlobalVariable(cur).IsNull)
                return LLVMIsGlobalConstant(cur) != 0 && !TypeMayHoldReference(LLVMGlobalGetValueType(cur));
            if (LLVMIsAInstruction(cur).IsNull) return false;
            var op = Ir.Opcode(cur);
            if (op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast or LLVMOpcode.Freeze)
                cur = LLVMGetOperand(cur, 0);
            else return false;
        }
        return false;
    }

    private static bool GepTargetMayHoldReference(LLVMValueRef ptr)
    {
        if (LLVMIsAInstruction(ptr).IsNull || Ir.Opcode(ptr) != LLVMOpcode.GetElementPtr) return false;
        return TryResolveGepTargetType(ptr, out var targetType, out _) && TypeMayHoldReference(targetType);
    }

    private static bool GepSourceMayHoldReference(LLVMValueRef ptr)
    {
        var cur = ptr;
        for (var depth = 0; depth < 8 && !LLVMIsAInstruction(cur).IsNull; depth++)
        {
            var op = Ir.Opcode(cur);
            if (op == LLVMOpcode.GetElementPtr)
            {
                if (TypeMayHoldReference(LLVMGetGEPSourceElementType(cur))) return true;
                cur = LLVMGetOperand(cur, 0);
            }
            else if (op is LLVMOpcode.BitCast or LLVMOpcode.Freeze)
                cur = LLVMGetOperand(cur, 0);
            else break;
        }
        return false;
    }

    private static bool TryResolveGepTargetType(LLVMValueRef gep, out LLVMTypeRef targetType, out bool indexedStruct)
    {
        targetType = LLVMGetGEPSourceElementType(gep);
        indexedStruct = false;
        var numOps = LLVMGetNumOperands(gep);
        for (var i = 2; i < numOps; i++)
        {
            var kind = targetType.Kind;
            if (kind == LLVMTypeKind.Struct)
            {
                var idxVal = LLVMGetOperand(gep, (uint)i);
                if (LLVMIsAConstantInt(idxVal).IsNull) return false;
                var idx = (uint)LLVMConstIntGetZExtValue(idxVal);
                if (idx >= LLVMCountStructElementTypes(targetType)) return false;
                targetType = LLVMStructGetTypeAtIndex(targetType, idx);
                indexedStruct = true;
            }
            else if (kind is LLVMTypeKind.Array or LLVMTypeKind.Vector)
            {
                targetType = LLVMGetElementType(targetType);
            }
            else return false;
        }
        return true;
    }

    /// <summary>A type wide enough to hold a 32-bit wasm32 pointer (or an aggregate/vector containing one).</summary>
    private static unsafe bool TypeCanHoldPointerBits(LLVMTypeRef type)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Pointer: return true;
            case LLVMTypeKind.Integer: return LLVMGetIntTypeWidth(type) >= 32;
            case LLVMTypeKind.Vector:
                var elem = LLVMGetElementType(type);
                return elem.Kind == LLVMTypeKind.Pointer
                    || (elem.Kind == LLVMTypeKind.Integer && (ulong)LLVMGetIntTypeWidth(elem) * LLVMGetVectorSize(type) >= 32);
            case LLVMTypeKind.Array: return TypeCanHoldPointerBits(LLVMGetElementType(type));
            case LLVMTypeKind.Struct:
                var count = LLVMCountStructElementTypes(type);
                var elements = new LLVMTypeRef[count];
                fixed (LLVMTypeRef* p = elements) LLVMGetStructElementTypes(type, p);
                return elements.Any(TypeCanHoldPointerBits);
            default: return false;
        }
    }

    /// <summary>An integer or vector type wide enough to hold a coalesced 8-byte wasm32 <c>{ ptr, i32 }</c> span.</summary>
    private static bool TypeCanHoldCoalescedSpan(LLVMTypeRef type) => type.Kind switch
    {
        LLVMTypeKind.Integer => LLVMGetIntTypeWidth(type) >= 64,
        LLVMTypeKind.Vector => LLVMGetElementType(type) is { } elem && elem.Kind == LLVMTypeKind.Integer
            && (ulong)LLVMGetIntTypeWidth(elem) * LLVMGetVectorSize(type) >= 64,
        _ => false,
    };

    private static unsafe bool TypeMayHoldReference(LLVMTypeRef type)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Pointer: return true;
            case LLVMTypeKind.Vector: return TypeMayHoldReference(LLVMGetElementType(type));
            case LLVMTypeKind.Array: return TypeMayHoldReference(LLVMGetElementType(type));
            case LLVMTypeKind.Struct:
                var count = LLVMCountStructElementTypes(type);
                var elements = new LLVMTypeRef[count];
                fixed (LLVMTypeRef* p = elements) LLVMGetStructElementTypes(type, p);
                return elements.Any(TypeMayHoldReference);
            default: return false;
        }
    }
}
