using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Wasm;

/// <summary>
/// Instruments traced <c>invoke</c> call sites on WebAssembly with a lightweight shadow-frame list
/// (<c>csrt_trace_shadow_push</c> / <c>csrt_trace_shadow_pop</c>) only when the module uses both
/// stack-trace metadata (<c>csrt_trace_init</c>) and exception filters (<c>csrt_eh_push</c> /
/// <c>csrt_eh_enter</c>). Zero overhead for every program missing either feature.
/// </summary>
public static unsafe class TraceShadowStack
{
    public static void Run(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        if (!HasCallUse(m, "csrt_trace_init")) return;
        if (!HasCallUse(m, "csrt_eh_push") && !HasCallUse(m, "csrt_eh_enter")) return;

        var pushTy = llvm.FunctionType(llvm.Void, llvm.Ptr, llvm.Ptr, llvm.Ptr);
        var popTy = llvm.FunctionType(llvm.Void, llvm.Ptr);
        var pushFn = module.GetOrDeclare("csrt_trace_shadow_push", pushTy);
        var popFn = module.GetOrDeclare("csrt_trace_shadow_pop", popTy);
        var nodeTy = llvm.Struct(llvm.Ptr, llvm.Ptr, llvm.Ptr, llvm.Ptr);
        var nullPtr = LlvmContext.Null(llvm.Ptr);

        using var b = new IrBuilder(llvm);
        foreach (var fn in Ir.DefinedFunctions(m))
        {
            var fnName = Ir.Name(fn);
            if (fnName is "csrt_trace_shadow_push" or "csrt_trace_shadow_pop") continue;

            // Collect invokes whose unwind destination records a trace site.
            List<(LLVMValueRef Invoke, LLVMValueRef Site, LLVMValueRef Parent, LLVMValueRef? NormalFlag)> targets = [];
            foreach (var bb in Ir.Blocks(fn))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    if (Ir.Opcode(inst) != LLVMOpcode.Invoke) continue;
                    var unwind = LLVMGetUnwindDest(inst);
                    if (TryExtractSite(bb, unwind, llvm.Ptr, out var site, out var parent, out var normalFlag))
                        targets.Add((inst, site, parent, normalFlag));
                }

            if (targets.Count == 0) continue;

            // Track landing-pad unwind pop PHIs so shared pads pop the exact invoke's slot.
            Dictionary<nint, List<(LLVMBasicBlockRef Pred, LLVMValueRef Slot)>> unwindSlots = [];
            var entry = LLVMGetEntryBasicBlock(fn);
            var entryInsert = FirstNonAlloca(entry);
            b.PositionBefore(entryInsert);
            var slot = LLVMBuildAlloca(b.Ref, nodeTy, "trace.shadow");

            foreach (var (invoke, site, parent, normalFlag) in targets)
            {
                var invokeBB = LLVMGetInstructionParent(invoke);
                var normalBB = LLVMGetNormalDest(invoke);
                var unwindBB = LLVMGetUnwindDest(invoke);

                b.PositionBefore(invoke);
                var parentVal = parent;
                if (normalFlag is { } flag)
                {
                    var isNormal = b.Load(llvm.I1, flag, "trace.shadow.normal");
                    parentVal = b.Select(isNormal, parent, nullPtr);
                }
                b.Call(pushTy, pushFn, [slot, site, parentVal]);

                // Pop on the normal path (split critical edge when normalBB has other predecessors).
                var normalPreds = CountPredecessors(fn, normalBB);
                if (normalPreds == 1)
                {
                    b.PositionBefore(FirstNonPhi(normalBB));
                    b.Call(popTy, popFn, [slot]);
                }
                else
                {
                    var split = LLVMInsertBasicBlockInContext(llvm.Ref, normalBB, "trace.shadow.pop");
                    b.PositionAtEnd(split);
                    b.Call(popTy, popFn, [slot]);
                    b.Br(normalBB);
                    LLVMSetNormalDest(invoke, split);
                    ReplacePhiIncomingBlock(b, normalBB, invokeBB, split);
                }

                if (!unwindSlots.TryGetValue(unwindBB.Handle, out var list))
                    unwindSlots[unwindBB.Handle] = list = [];
                list.Add((invokeBB, slot));
            }

            // Pop on each touched unwind landing pad using a PHI so uninstrumented edges pass null.
            foreach (var bb in Ir.Blocks(fn))
            {
                if (!unwindSlots.TryGetValue(bb.Handle, out var entries)) continue;
                var map = new Dictionary<nint, LLVMValueRef>(entries.Count);
                foreach (var (pred, s) in entries) map[pred.Handle] = s;
                var preds = Predecessors(fn, bb);
                var firstNonPhi = FirstNonPhi(bb);
                if (firstNonPhi.IsNull || Ir.Opcode(firstNonPhi) != LLVMOpcode.LandingPad) continue;

                b.PositionBefore(LLVMGetFirstInstruction(bb));
                var phi = LLVMBuildPhi(b.Ref, llvm.Ptr, "trace.shadow.slot");
                var values = new LLVMValueRef[preds.Count];
                var blocks = new LLVMBasicBlockRef[preds.Count];
                for (var i = 0; i < preds.Count; i++)
                {
                    blocks[i] = preds[i];
                    values[i] = map.TryGetValue(preds[i].Handle, out var s) ? s : nullPtr;
                }
                fixed (LLVMValueRef* pv = values)
                fixed (LLVMBasicBlockRef* pb = blocks)
                    LLVMAddIncomingPtr(phi, pv, pb, (uint)preds.Count);

                b.PositionBefore(LLVMGetNextInstruction(firstNonPhi));
                b.Call(popTy, popFn, [phi]);
            }
        }
    }

    private static bool HasCallUse(LLVMModuleRef m, string name)
    {
        var fn = LLVMGetNamedFunction(m, name);
        if (fn.IsNull) return false;
        for (var use = LLVMGetFirstUse(fn); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            if (!LLVMIsAInstruction(user).IsNull && Ir.IsCall(user)) return true;
        }
        return false;
    }

    private static bool TryExtractSite(LLVMBasicBlockRef invokeBB, LLVMBasicBlockRef unwindBB, LLVMTypeRef ptrType,
        out LLVMValueRef site, out LLVMValueRef parent, out LLVMValueRef? normalFlag)
    {
        site = default;
        parent = LlvmContext.Null(ptrType);
        normalFlag = null;

        for (var inst = LLVMGetFirstInstruction(unwindBB); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (Ir.IsCall(inst))
            {
                var callee = Ir.DirectCallee(inst);
                if (callee.IsNull) continue;
                var name = Ir.Name(callee);
                if (name == "csrt_trace_finally")
                {
                    site = LLVMGetOperand(inst, 1);
                    if (IsNullConst(site)) return false;
                    var rawParent = LLVMGetOperand(inst, 2);
                    if (IsNullConst(rawParent))
                    {
                        parent = rawParent;
                        return true;
                    }
                    if (Ir.Opcode(rawParent) == LLVMOpcode.Select
                        && LLVMGetOperand(rawParent, 0) is { } cond
                        && Ir.Opcode(cond) == LLVMOpcode.Load
                        && Ir.Opcode(LLVMGetOperand(cond, 0)) == LLVMOpcode.Alloca
                        && IsNullConst(LLVMGetOperand(rawParent, 2)))
                    {
                        normalFlag = LLVMGetOperand(cond, 0);
                        parent = LLVMGetOperand(rawParent, 1);
                        return true;
                    }
                    return true;
                }
                if (name == "csrt_trace_frame")
                {
                    site = ResolveIncomingFrom(LLVMGetOperand(inst, 1), invokeBB);
                    return !site.IsNull && !IsNullConst(site);
                }
            }
            if (Ir.Opcode(inst) == LLVMOpcode.Br && LLVMGetNumSuccessors(inst) == 1)
            {
                var target = LLVMGetSuccessor(inst, 0);
                for (var tInst = LLVMGetFirstInstruction(target); !tInst.IsNull; tInst = LLVMGetNextInstruction(tInst))
                {
                    if (!Ir.IsCall(tInst)) continue;
                    var callee = Ir.DirectCallee(tInst);
                    if (callee.IsNull || Ir.Name(callee) != "csrt_trace_frame") continue;
                    var raw = LLVMGetOperand(tInst, 1);
                    if (Ir.Opcode(raw) == LLVMOpcode.PHI)
                        raw = ResolveIncomingFrom(raw, unwindBB);
                    site = ResolveIncomingFrom(raw, invokeBB);
                    return !site.IsNull && !IsNullConst(site);
                }
            }
        }
        return false;
    }

    private static bool IsNullConst(LLVMValueRef v) => LLVMIsNull(v) != 0;

    private static LLVMValueRef ResolveIncomingFrom(LLVMValueRef v, LLVMBasicBlockRef pred)
    {
        if (Ir.Opcode(v) != LLVMOpcode.PHI) return v;
        var count = LLVMCountIncoming(v);
        for (var i = 0u; i < count; i++)
            if (LLVMGetIncomingBlock(v, i).Handle == pred.Handle)
                return LLVMGetIncomingValue(v, i);
        return default;
    }

    private static LLVMValueRef FirstNonAlloca(LLVMBasicBlockRef bb)
    {
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            if (Ir.Opcode(inst) != LLVMOpcode.Alloca) return inst;
        return LLVMGetBasicBlockTerminator(bb);
    }

    private static LLVMValueRef FirstNonPhi(LLVMBasicBlockRef bb)
    {
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            if (Ir.Opcode(inst) != LLVMOpcode.PHI) return inst;
        return LLVMGetBasicBlockTerminator(bb);
    }

    private static List<LLVMBasicBlockRef> Predecessors(LLVMValueRef fn, LLVMBasicBlockRef target)
    {
        List<LLVMBasicBlockRef> preds = [];
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            var term = LLVMGetBasicBlockTerminator(bb);
            if (term.IsNull) continue;
            var n = LLVMGetNumSuccessors(term);
            for (var i = 0u; i < n; i++)
                if (LLVMGetSuccessor(term, i).Handle == target.Handle)
                {
                    preds.Add(bb);
                    break;
                }
        }
        return preds;
    }

    private static int CountPredecessors(LLVMValueRef fn, LLVMBasicBlockRef target)
    {
        var count = 0;
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            var term = LLVMGetBasicBlockTerminator(bb);
            if (term.IsNull) continue;
            var n = LLVMGetNumSuccessors(term);
            for (var i = 0u; i < n; i++)
                if (LLVMGetSuccessor(term, i).Handle == target.Handle)
                    count++;
        }
        return count;
    }

    private static void ReplacePhiIncomingBlock(IrBuilder b, LLVMBasicBlockRef bb, LLVMBasicBlockRef oldPred, LLVMBasicBlockRef newPred)
    {
        List<LLVMValueRef> phis = [];
        for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull && Ir.Opcode(inst) == LLVMOpcode.PHI; inst = LLVMGetNextInstruction(inst))
            phis.Add(inst);
        foreach (var oldPhi in phis)
        {
            var count = LLVMCountIncoming(oldPhi);
            var changed = false;
            var values = new LLVMValueRef[count];
            var blocks = new LLVMBasicBlockRef[count];
            for (var i = 0u; i < count; i++)
            {
                values[i] = LLVMGetIncomingValue(oldPhi, i);
                var inBB = LLVMGetIncomingBlock(oldPhi, i);
                if (inBB.Handle == oldPred.Handle) { inBB = newPred; changed = true; }
                blocks[i] = inBB;
            }
            if (!changed) continue;
            var name = Ir.Name(oldPhi);
            var loc = LLVMInstructionGetDebugLoc(oldPhi);
            b.PositionBefore(oldPhi);
            var newPhi = LLVMBuildPhi(b.Ref, LLVMTypeOf(oldPhi), "");
            fixed (LLVMValueRef* pv = values)
            fixed (LLVMBasicBlockRef* pb = blocks)
                LLVMAddIncomingPtr(newPhi, pv, pb, count);
            if (!loc.IsNull) LLVMInstructionSetDebugLoc(newPhi, loc);
            LLVMReplaceAllUsesWith(oldPhi, newPhi);
            LLVMInstructionEraseFromParent(oldPhi);
            if (name.Length > 0) newPhi.SetName(name);
        }
    }
}
