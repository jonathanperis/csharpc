using System.Runtime.InteropServices;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// Splits AArch64 internal recursive void functions that take an array parameter and guard
/// entry with a pure parameter comparison (such as quicksort's <c>Sort(int[] a, int lo, int hi)</c>)
/// into a non-tail wrapper plus a <c>.core(ptr nonnull %data, i64 %len, ...)</c> worker.
///
/// Two wins on AArch64:
/// 1. Passing <c>%data</c> directly avoids LSR expanding <c>gep %a, 16</c> into
///    <c>add xTmp, xObj, xIdx, lsl #2; ldr w, [xTmp, #16]</c> inside tight inner loops.
/// 2. Hoisting the entry guard before each direct recursive call skips frame push/pop on
///    leaf/empty subranges (e.g. ~64% of recursive calls in quicksort).
/// The wrapper keeps the original array reference live in a non-tail frame for the conservative GC.
/// </summary>
internal static unsafe class SelfRecursionOpt
{
    public static int Run(LLVMModuleRef module, TargetMachine target)
    {
        if (!target.IsAArch64) return 0;

        var functions = new List<LLVMValueRef>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            functions.Add(fn);

        var ctx = LLVMGetModuleContext(module);
        var coroId = LLVMGetNamedFunction(module, "llvm.coro.id");
        var assumeFn = LLVMGetNamedFunction(module, "llvm.assume");
        var noreturnKind = LLVMGetEnumAttributeKindForName("noreturn", 8);
        var nonnullKind = LLVMGetEnumAttributeKindForName("nonnull", 7);
        var uwtableKind = LLVMGetEnumAttributeKindForName("uwtable", 7);
        var invLoadKind = LLVMGetMDKindIDInContext(ctx, "invariant.load", 14);
        var tbaaKind = LLVMGetMDKindIDInContext(ctx, "tbaa", 4);
        var rangeKind = LLVMGetMDKindIDInContext(ctx, "range", 5);
        var noundefKind = LLVMGetMDKindIDInContext(ctx, "noundef", 7);
        var i8Type = LLVMInt8TypeInContext(ctx);
        var i64Type = LLVMInt64TypeInContext(ctx);
        var ptrType = LLVMPointerTypeInContext(ctx, 0);
        var voidType = LLVMVoidTypeInContext(ctx);

        var rewritten = new List<LLVMValueRef>();
        var splitCount = 0;
        var builder = LLVMCreateBuilderInContext(ctx);
        try
        {
            foreach (var fn in functions)
            {
                var plan = Analyze(fn, target.DataLayout, coroId, assumeFn, noreturnKind, invLoadKind);
                if (plan is null) continue;

                var workerName = TakeName(fn) + ".core";
                if (!LLVMGetNamedFunction(module, workerName).IsNull) continue;

                var worker = RewriteFunction(
                    module, ctx, builder, fn, plan, workerName,
                    i8Type, i64Type, ptrType, voidType,
                    nonnullKind, uwtableKind, tbaaKind, rangeKind, invLoadKind, noundefKind);
                rewritten.Add(fn);
                rewritten.Add(worker);
                splitCount++;
            }
        }
        finally
        {
            LLVMDisposeBuilder(builder);
        }

        if (rewritten.Count > 0)
            LlvmModule.RunPassesOnFunctions(module, rewritten, "simplifycfg,instcombine", target);

        return splitCount;
    }

    private sealed record OperandDesc(int ParamIndex, LLVMValueRef ConstVal)
    {
        public bool IsParam => ParamIndex >= 0;
    }

    private sealed class SplitPlan
    {
        public required uint ParamCount { get; init; }
        public required uint ArrIndex { get; init; }
        public required LLVMValueRef ArrParam { get; init; }
        public required LLVMBasicBlockRef EntryBlock { get; init; }
        public required LLVMBasicBlockRef BodyBlock { get; init; }
        public required LLVMIntPredicate EntryPred { get; init; }
        public required OperandDesc EntryLhs { get; init; }
        public required OperandDesc EntryRhs { get; init; }
        public required bool GuardTrueEntersBody { get; init; }
        public required HashSet<nint> LenGeps { get; init; }
        public required HashSet<nint> LenLoads { get; init; }
        public required LLVMValueRef FirstLenLoad { get; init; }
        public required HashSet<nint> DataGeps { get; init; }
        public required List<LLVMBasicBlockRef> OldBlocks { get; init; }
    }

    private static SplitPlan? Analyze(
        LLVMValueRef fn,
        LLVMTargetDataRef dataLayout,
        LLVMValueRef coroId,
        LLVMValueRef assumeFn,
        uint noreturnKind,
        uint invLoadKind)
    {
        if (LLVMIsDeclaration(fn) != 0) return null;
        if (LLVMGetLinkage(fn) != LLVMLinkage.Internal) return null;

        var fnType = LLVMGlobalGetValueType(fn);
        if (LLVMIsFunctionVarArg(fnType) != 0) return null;
        if (LLVMGetTypeKind(LLVMGetReturnType(fnType)) != LLVMTypeKind.Void) return null;

        var paramCount = LLVMCountParams(fn);
        if (paramCount < 2) return null;

        var oldBlocks = new List<LLVMBasicBlockRef>();
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            oldBlocks.Add(bb);
        if (oldBlocks.Count < 3) return null;

        var entry = LLVMGetEntryBasicBlock(fn);
        var selfCalls = 0;

        foreach (var bb in oldBlocks)
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                var op = LLVMGetInstructionOpcode(inst);
                if (op == LLVMOpcode.Invoke) return null;
                if (op == LLVMOpcode.PHI && bb.Handle != entry.Handle)
                {
                    var incoming = LLVMCountIncoming(inst);
                    for (uint k = 0; k < incoming; k++)
                        if (LLVMGetIncomingBlock(inst, k).Handle == entry.Handle)
                            return null;
                }
                if (op != LLVMOpcode.Call) continue;

                var callee = LLVMGetCalledValue(inst);
                if (LLVMIsAFunction(callee).IsNull) return null;
                if (!coroId.IsNull && callee.Handle == coroId.Handle) return null;
                if (callee.Handle == fn.Handle) { selfCalls++; continue; }
                if (!assumeFn.IsNull && callee.Handle == assumeFn.Handle) continue;

                var isNoReturn =
                    LLVMGetEnumAttributeAtIndex(callee, FunctionAttributeIndex, noreturnKind).Handle != 0
                    || LLVMGetCallSiteEnumAttribute(inst, FunctionAttributeIndex, noreturnKind).Handle != 0;
                if (!isNoReturn) return null;
            }
        }
        if (selfCalls == 0) return null;

        var paramIndexMap = new Dictionary<nint, int>((int)paramCount);
        for (uint i = 0; i < paramCount; i++)
            paramIndexMap[LLVMGetParam(fn, i).Handle] = (int)i;

        // Entry block must contain only a single pure parameter/constant ICmp and its conditional branch.
        var entryTerm = LLVMGetBasicBlockTerminator(entry);
        if (entryTerm.IsNull || LLVMGetInstructionOpcode(entryTerm) != LLVMOpcode.Br || LLVMIsConditional(entryTerm) == 0)
            return null;

        var cond = LLVMGetCondition(entryTerm);
        if (cond.IsNull || LLVMGetInstructionOpcode(cond) != LLVMOpcode.ICmp) return null;
        if (LLVMGetInstructionParent(cond).Handle != entry.Handle) return null;

        for (var inst = LLVMGetFirstInstruction(entry); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (inst.Handle == entryTerm.Handle || inst.Handle == cond.Handle) continue;
            return null;
        }

        if (!TryDescribeOperand(LLVMGetOperand(cond, 0), paramIndexMap, out var lhsDesc)
            || !TryDescribeOperand(LLVMGetOperand(cond, 1), paramIndexMap, out var rhsDesc))
            return null;

        var tbb = LLVMGetSuccessor(entryTerm, 0);
        var fbb = LLVMGetSuccessor(entryTerm, 1);
        var tEmpty = IsEmptyVoidRetBlock(tbb);
        var fEmpty = IsEmptyVoidRetBlock(fbb);
        if (tEmpty == fEmpty) return null;

        var bodyBB = tEmpty ? fbb : tbb;
        var guardTrueEntersBody = !tEmpty;
        if (bodyBB.Handle == entry.Handle) return null;
        if (!LLVMIsAPHINode(LLVMGetFirstInstruction(bodyBB)).IsNull) return null;

        for (uint i = 0; i < paramCount; i++)
        {
            var p = LLVMGetParam(fn, i);
            if (LLVMGetTypeKind(LLVMTypeOf(p)) != LLVMTypeKind.Pointer) continue;

            var plan = TryAnalyzeArrayParam(fn, dataLayout, p, i, paramCount, entry, bodyBB,
                LLVMGetICmpPredicate(cond), lhsDesc, rhsDesc, guardTrueEntersBody, assumeFn, invLoadKind, oldBlocks);
            if (plan is not null) return plan;
        }
        return null;
    }

    private static bool TryDescribeOperand(LLVMValueRef op, Dictionary<nint, int> paramIndexMap, out OperandDesc desc)
    {
        if (paramIndexMap.TryGetValue(op.Handle, out var idx))
        {
            desc = new OperandDesc(idx, default);
            return true;
        }
        if (!LLVMIsAConstantInt(op).IsNull)
        {
            desc = new OperandDesc(-1, op);
            return true;
        }
        desc = new OperandDesc(-1, default);
        return false;
    }

    private static bool IsEmptyVoidRetBlock(LLVMBasicBlockRef bb)
    {
        var first = LLVMGetFirstInstruction(bb);
        if (first.IsNull || LLVMGetInstructionOpcode(first) != LLVMOpcode.Ret) return false;
        return LLVMGetNextInstruction(first).IsNull;
    }

    private static SplitPlan? TryAnalyzeArrayParam(
        LLVMValueRef fn,
        LLVMTargetDataRef dataLayout,
        LLVMValueRef arrParam,
        uint arrIdx,
        uint paramCount,
        LLVMBasicBlockRef entry,
        LLVMBasicBlockRef bodyBB,
        LLVMIntPredicate entryPred,
        OperandDesc entryLhs,
        OperandDesc entryRhs,
        bool guardTrueEntersBody,
        LLVMValueRef assumeFn,
        uint invLoadKind,
        List<LLVMBasicBlockRef> oldBlocks)
    {
        var lenGeps = new HashSet<nint>();
        var lenLoads = new HashSet<nint>();
        LLVMValueRef firstLenLoad = default;
        var dataGeps = new HashSet<nint>();

        for (var use = LLVMGetFirstUse(arrParam); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            if (LLVMIsAInstruction(user).IsNull) return null;
            var op = LLVMGetInstructionOpcode(user);

            if (op == LLVMOpcode.GetElementPtr)
            {
                if (LLVMGetInstructionParent(user).Handle != bodyBB.Handle) return null;
                if (!TryGetConstantByteOffset(user, dataLayout, out var byteOffset)) return null;

                if (byteOffset == 8)
                {
                    var sawLoad = false;
                    for (var guse = LLVMGetFirstUse(user); guse != 0; guse = LLVMGetNextUse(guse))
                    {
                        var guser = LLVMGetUser(guse);
                        if (LLVMIsAInstruction(guser).IsNull) return null;
                        if (LLVMGetInstructionOpcode(guser) != LLVMOpcode.Load) return null;
                        if (LLVMGetInstructionParent(guser).Handle != bodyBB.Handle) return null;
                        if (LLVMGetOperand(guser, 0).Handle != user.Handle) return null;
                        if (LLVMGetVolatile(guser) != 0) return null;
                        var loadType = LLVMTypeOf(guser);
                        if (LLVMGetTypeKind(loadType) != LLVMTypeKind.Integer || LLVMGetIntTypeWidth(loadType) != 64)
                            return null;
                        if (LLVMGetMetadata(guser, invLoadKind).IsNull) return null;

                        if (firstLenLoad.IsNull) firstLenLoad = guser;
                        lenLoads.Add(guser.Handle);
                        sawLoad = true;
                    }
                    if (!sawLoad) return null;
                    lenGeps.Add(user.Handle);
                }
                else if (byteOffset == 16)
                {
                    dataGeps.Add(user.Handle);
                }
                else
                {
                    return null;
                }
            }
            else if (op == LLVMOpcode.Call && LLVMGetCalledValue(user).Handle == fn.Handle)
            {
                var argCount = LLVMGetNumArgOperands(user);
                if (argCount != paramCount) return null;
                for (uint a = 0; a < argCount; a++)
                {
                    var arg = LLVMGetArgOperand(user, a);
                    if (a == arrIdx)
                    {
                        if (arg.Handle != arrParam.Handle) return null;
                    }
                    else if (arg.Handle == arrParam.Handle)
                    {
                        return null;
                    }
                }
            }
            else
            {
                return null;
            }
        }

        if (lenLoads.Count == 0 || dataGeps.Count == 0 || firstLenLoad.IsNull) return null;

        // Require an unconditional array-length load in bodyBB strictly before any call (other than llvm.assume),
        // non-length load, memory write, or terminator. Otherwise hoisting `*(arrParam + 8)` into the wrapper could
        // fault on null before a noreturn check, recursive call, or earlier fault/side effect.
        LLVMValueRef earliestLenLoad = default;
        var bodyTerm = LLVMGetBasicBlockTerminator(bodyBB);
        for (var inst = LLVMGetFirstInstruction(bodyBB); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
        {
            if (lenLoads.Contains(inst.Handle))
            {
                earliestLenLoad = inst;
                break;
            }
            var op = LLVMGetInstructionOpcode(inst);
            if (op == LLVMOpcode.Call)
            {
                var callee = LLVMGetCalledValue(inst);
                if (assumeFn.IsNull || callee.Handle != assumeFn.Handle) return null;
                continue;
            }
            if (op is LLVMOpcode.Load or LLVMOpcode.Store or LLVMOpcode.AtomicRMW or LLVMOpcode.AtomicCmpXchg)
                return null;
            if (!bodyTerm.IsNull && inst.Handle == bodyTerm.Handle)
                return null;
        }
        if (earliestLenLoad.IsNull) return null;
        firstLenLoad = earliestLenLoad;

        return new SplitPlan
        {
            ParamCount = paramCount,
            ArrIndex = arrIdx,
            ArrParam = arrParam,
            EntryBlock = entry,
            BodyBlock = bodyBB,
            EntryPred = entryPred,
            EntryLhs = entryLhs,
            EntryRhs = entryRhs,
            GuardTrueEntersBody = guardTrueEntersBody,
            LenGeps = lenGeps,
            LenLoads = lenLoads,
            FirstLenLoad = firstLenLoad,
            DataGeps = dataGeps,
            OldBlocks = oldBlocks,
        };
    }

    private static bool TryGetConstantByteOffset(LLVMValueRef gep, LLVMTargetDataRef dataLayout, out long byteOffset)
    {
        byteOffset = 0;
        var srcType = LLVMGetGEPSourceElementType(gep);
        var kind = LLVMGetTypeKind(srcType);
        var numOps = LLVMGetNumOperands(gep);
        if (kind == LLVMTypeKind.Integer && LLVMGetIntTypeWidth(srcType) == 8 && numOps == 2)
        {
            var idx = LLVMGetOperand(gep, 1);
            if (LLVMIsAConstantInt(idx).IsNull) return false;
            byteOffset = LLVMConstIntGetSExtValue(idx);
            return true;
        }
        if (kind == LLVMTypeKind.Struct && numOps == 3)
        {
            var idx0 = LLVMGetOperand(gep, 1);
            var idx1 = LLVMGetOperand(gep, 2);
            if (LLVMIsAConstantInt(idx0).IsNull || LLVMIsAConstantInt(idx1).IsNull) return false;
            if (LLVMConstIntGetSExtValue(idx0) != 0) return false;
            var field = LLVMConstIntGetZExtValue(idx1);
            if (field >= LLVMCountStructElementTypes(srcType)) return false;
            byteOffset = (long)LLVMOffsetOfElement(dataLayout, srcType, (uint)field);
            return true;
        }
        return false;
    }

    private static LLVMValueRef RewriteFunction(
        LLVMModuleRef module,
        LLVMContextRef ctx,
        LLVMBuilderRef builder,
        LLVMValueRef fn,
        SplitPlan plan,
        string workerName,
        LLVMTypeRef i8Type,
        LLVMTypeRef i64Type,
        LLVMTypeRef ptrType,
        LLVMTypeRef voidType,
        uint nonnullKind,
        uint uwtableKind,
        uint tbaaKind,
        uint rangeKind,
        uint invLoadKind,
        uint noundefKind)
    {
        var origCc = LLVMGetFunctionCallConv(fn);
        var workerParamTypes = new LLVMTypeRef[plan.ParamCount + 1];
        workerParamTypes[0] = ptrType;
        workerParamTypes[1] = i64Type;
        var wp = 2;
        for (uint i = 0; i < plan.ParamCount; i++)
        {
            if (i == plan.ArrIndex) continue;
            workerParamTypes[wp++] = LLVMTypeOf(LLVMGetParam(fn, i));
        }

        var workerFnType = LLVMFunctionType(voidType, workerParamTypes, (uint)workerParamTypes.Length, 0);
        var worker = LLVMAddFunction(module, workerName, workerFnType);
        LLVMSetLinkage(worker, LLVMLinkage.Internal);
        LLVMSetFunctionCallConv(worker, origCc);

        // Preserve stack-unwinding / probe-stack attributes on the worker and mark %data nonnull.
        LLVMAddAttributeAtIndex(worker, 1, LLVMCreateEnumAttribute(ctx, nonnullKind, 0));
        var uwAttr = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, uwtableKind);
        if (uwAttr.Handle != 0)
            LLVMAddAttributeAtIndex(worker, FunctionAttributeIndex, LLVMCreateEnumAttribute(ctx, uwtableKind, LLVMGetEnumAttributeValue(uwAttr)));
        var probeAttr = LLVMGetStringAttributeAtIndex(fn, FunctionAttributeIndex, "probe-stack", 11);
        if (probeAttr.Handle != 0)
        {
            var valPtr = LLVMGetStringAttributeValue(probeAttr, out var valLen);
            var valStr = Marshal.PtrToStringUTF8(valPtr, (int)valLen) ?? "";
            LLVMAddAttributeAtIndex(worker, FunctionAttributeIndex,
                LLVMCreateStringAttribute(ctx, "probe-stack", 11, valStr, (uint)valStr.Length));
        }

        var workerData = LLVMGetParam(worker, 0);
        var workerLen = LLVMGetParam(worker, 1);

        var vmap = new Dictionary<nint, LLVMValueRef>();
        wp = 2;
        for (uint i = 0; i < plan.ParamCount; i++)
        {
            if (i == plan.ArrIndex) continue;
            vmap[LLVMGetParam(fn, i).Handle] = LLVMGetParam(worker, (uint)wp++);
        }
        foreach (var h in plan.LenLoads) vmap[h] = workerLen;
        foreach (var h in plan.DataGeps) vmap[h] = workerData;

        var skipInsts = new HashSet<nint>(plan.LenGeps);
        foreach (var h in plan.LenLoads) skipInsts.Add(h);
        foreach (var h in plan.DataGeps) skipInsts.Add(h);

        // Ensure BodyBlock's clone is appended first so it becomes worker's entry block.
        var bmapStart = new Dictionary<nint, LLVMBasicBlockRef>();
        var bmapEnd = new Dictionary<nint, LLVMBasicBlockRef>();
        var bodyClone = LLVMAppendBasicBlockInContext(ctx, worker, "entry");
        bmapStart[plan.BodyBlock.Handle] = bodyClone;
        bmapEnd[plan.BodyBlock.Handle] = bodyClone;
        foreach (var bb in plan.OldBlocks)
        {
            if (bb.Handle == plan.EntryBlock.Handle || bb.Handle == plan.BodyBlock.Handle) continue;
            var cloned = LLVMAppendBasicBlockInContext(ctx, worker, "");
            bmapStart[bb.Handle] = cloned;
            bmapEnd[bb.Handle] = cloned;
        }

        // Pass 1: clone instructions and guard direct recursive calls.
        var clonedPhis = new List<(LLVMValueRef OldPhi, LLVMValueRef NewPhi)>();
        var clonedInsts = new List<LLVMValueRef>();

        foreach (var bb in plan.OldBlocks)
        {
            if (bb.Handle == plan.EntryBlock.Handle) continue;
            var curBB = bmapStart[bb.Handle];
            LLVMPositionBuilderAtEnd(builder, curBB);

            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (skipInsts.Contains(inst.Handle)) continue;

                if (!LLVMIsAPHINode(inst).IsNull)
                {
                    var newPhi = LLVMBuildPhi(builder, LLVMTypeOf(inst), "");
                    vmap[inst.Handle] = newPhi;
                    clonedPhis.Add((inst, newPhi));
                    continue;
                }

                if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Call && LLVMGetCalledValue(inst).Handle == fn.Handle)
                {
                    var lhs = plan.EntryLhs.IsParam
                        ? LLVMGetArgOperand(inst, (uint)plan.EntryLhs.ParamIndex)
                        : plan.EntryLhs.ConstVal;
                    var rhs = plan.EntryRhs.IsParam
                        ? LLVMGetArgOperand(inst, (uint)plan.EntryRhs.ParamIndex)
                        : plan.EntryRhs.ConstVal;
                    var recGuard = LLVMBuildICmp(builder, plan.EntryPred, lhs, rhs, "");
                    clonedInsts.Add(recGuard);

                    var recCallBB = LLVMAppendBasicBlockInContext(ctx, worker, "rec.call");
                    LLVMMoveBasicBlockAfter(recCallBB, curBB);
                    var recContBB = LLVMAppendBasicBlockInContext(ctx, worker, "rec.cont");
                    LLVMMoveBasicBlockAfter(recContBB, recCallBB);

                    if (plan.GuardTrueEntersBody) LLVMBuildCondBr(builder, recGuard, recCallBB, recContBB);
                    else LLVMBuildCondBr(builder, recGuard, recContBB, recCallBB);

                    LLVMPositionBuilderAtEnd(builder, recCallBB);
                    var callArgs = new LLVMValueRef[plan.ParamCount + 1];
                    callArgs[0] = workerData;
                    callArgs[1] = workerLen;
                    var ca = 2;
                    for (uint a = 0; a < plan.ParamCount; a++)
                    {
                        if (a == plan.ArrIndex) continue;
                        callArgs[ca++] = LLVMGetArgOperand(inst, a);
                    }
                    var call = LLVMBuildCall2(builder, workerFnType, worker, callArgs, (uint)callArgs.Length, "");
                    LLVMSetInstructionCallConv(call, origCc);
                    LLVMSetTailCall(call, 0);
                    clonedInsts.Add(call);
                    LLVMBuildBr(builder, recContBB);

                    curBB = recContBB;
                    bmapEnd[bb.Handle] = recContBB;
                    LLVMPositionBuilderAtEnd(builder, curBB);
                    continue;
                }

                var cloned = LLVMInstructionClone(inst);
                LLVMInsertIntoBuilderWithName(builder, cloned, "");
                vmap[inst.Handle] = cloned;
                clonedInsts.Add(cloned);
            }
        }

        // Pass 2: remap non-PHI operands and branch targets.
        foreach (var inst in clonedInsts)
        {
            var op = LLVMGetInstructionOpcode(inst);
            if (op == LLVMOpcode.Br)
            {
                var sc = LLVMGetNumSuccessors(inst);
                for (uint s = 0; s < sc; s++)
                {
                    var succ = LLVMGetSuccessor(inst, s);
                    if (bmapStart.TryGetValue(succ.Handle, out var mappedSucc))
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
            if (op == LLVMOpcode.Switch)
            {
                var sc = LLVMGetNumSuccessors(inst);
                for (uint s = 0; s < sc; s++)
                {
                    var succ = LLVMGetSuccessor(inst, s);
                    if (bmapStart.TryGetValue(succ.Handle, out var mappedSucc))
                        LLVMSetSuccessor(inst, s, mappedSucc);
                }
                var val = LLVMGetOperand(inst, 0);
                if (vmap.TryGetValue(val.Handle, out var mappedVal))
                    LLVMSetOperand(inst, 0, mappedVal);
                continue;
            }
            var numOps = op == LLVMOpcode.Call ? (int)LLVMGetNumArgOperands(inst) : LLVMGetNumOperands(inst);
            for (uint k = 0; k < (uint)numOps; k++)
            {
                var operand = LLVMGetOperand(inst, k);
                if (operand.IsNull || !LLVMIsABasicBlock(operand).IsNull) continue;
                if (vmap.TryGetValue(operand.Handle, out var mapped))
                    LLVMSetOperand(inst, k, mapped);
            }
        }

        // Pass 3: populate cloned PHIs using the split tail block for incoming edges.
        foreach (var (oldPhi, newPhi) in clonedPhis)
        {
            var incoming = LLVMCountIncoming(oldPhi);
            var vals = new LLVMValueRef[incoming];
            var blocks = new LLVMBasicBlockRef[incoming];
            for (uint k = 0; k < incoming; k++)
            {
                var inVal = LLVMGetIncomingValue(oldPhi, k);
                vals[k] = vmap.TryGetValue(inVal.Handle, out var mappedVal) ? mappedVal : inVal;
                blocks[k] = bmapEnd[LLVMGetIncomingBlock(oldPhi, k).Handle];
            }
            fixed (LLVMValueRef* pVals = vals)
            fixed (LLVMBasicBlockRef* pBlocks = blocks)
                LLVMAddIncomingPtr(newPhi, pVals, pBlocks, incoming);
        }

        // Preserve metadata from the original array-length load before removing old blocks.
        var savedTbaa = LLVMGetMetadata(plan.FirstLenLoad, tbaaKind);
        var savedRange = LLVMGetMetadata(plan.FirstLenLoad, rangeKind);
        var savedInvLoad = LLVMGetMetadata(plan.FirstLenLoad, invLoadKind);
        var savedNoundef = LLVMGetMetadata(plan.FirstLenLoad, noundefKind);

        // Replace fn's body with a 3-block non-tail wrapper that keeps %arrParam live across the call.
        var wrapEntry = LLVMInsertBasicBlockInContext(ctx, plan.EntryBlock, "entry");
        var wrapCall = LLVMInsertBasicBlockInContext(ctx, plan.EntryBlock, "call.worker");
        var wrapRet = LLVMInsertBasicBlockInContext(ctx, plan.EntryBlock, "ret");

        LLVMPositionBuilderAtEnd(builder, wrapEntry);
        var wLhs = plan.EntryLhs.IsParam ? LLVMGetParam(fn, (uint)plan.EntryLhs.ParamIndex) : plan.EntryLhs.ConstVal;
        var wRhs = plan.EntryRhs.IsParam ? LLVMGetParam(fn, (uint)plan.EntryRhs.ParamIndex) : plan.EntryRhs.ConstVal;
        var wCond = LLVMBuildICmp(builder, plan.EntryPred, wLhs, wRhs, "");
        if (plan.GuardTrueEntersBody) LLVMBuildCondBr(builder, wCond, wrapCall, wrapRet);
        else LLVMBuildCondBr(builder, wCond, wrapRet, wrapCall);

        LLVMPositionBuilderAtEnd(builder, wrapCall);
        var c8 = LLVMConstInt(i64Type, 8, 0);
        var c16 = LLVMConstInt(i64Type, 16, 0);
        byte emptyName = 0;
        var lp = LLVMBuildInBoundsGEP2Ptr(builder, i8Type, plan.ArrParam, &c8, 1, &emptyName);
        var len = LLVMBuildLoad2(builder, i64Type, lp, "len");
        LLVMSetAlignment(len, 8);
        if (!savedTbaa.IsNull) LLVMSetMetadata(len, tbaaKind, savedTbaa);
        if (!savedRange.IsNull) LLVMSetMetadata(len, rangeKind, savedRange);
        if (!savedInvLoad.IsNull) LLVMSetMetadata(len, invLoadKind, savedInvLoad);
        if (!savedNoundef.IsNull) LLVMSetMetadata(len, noundefKind, savedNoundef);
        var data = LLVMBuildInBoundsGEP2Ptr(builder, i8Type, plan.ArrParam, &c16, 1, &emptyName);
        var wrapArgs = new LLVMValueRef[plan.ParamCount + 1];
        wrapArgs[0] = data;
        wrapArgs[1] = len;
        var wa = 2;
        for (uint i = 0; i < plan.ParamCount; i++)
        {
            if (i == plan.ArrIndex) continue;
            wrapArgs[wa++] = LLVMGetParam(fn, i);
        }
        var wrapInvoke = LLVMBuildCall2(builder, workerFnType, worker, wrapArgs, (uint)wrapArgs.Length, "");
        LLVMSetInstructionCallConv(wrapInvoke, origCc);
        LLVMSetTailCall(wrapInvoke, 0);
        LLVMBuildRetVoid(builder);

        LLVMPositionBuilderAtEnd(builder, wrapRet);
        LLVMBuildRetVoid(builder);

        // Detach uses and delete old blocks safely.
        foreach (var oldBB in plan.OldBlocks)
        {
            var inst = LLVMGetLastInstruction(oldBB);
            while (!inst.IsNull)
            {
                var prev = LLVMGetPreviousInstruction(inst);
                var ty = LLVMTypeOf(inst);
                if (LLVMGetTypeKind(ty) is not (LLVMTypeKind.Void or LLVMTypeKind.Token or LLVMTypeKind.Label))
                    LLVMReplaceAllUsesWith(inst, LLVMGetUndef(ty));
                LLVMInstructionEraseFromParent(inst);
                inst = prev;
            }
            LLVMDeleteBasicBlock(oldBB);
        }

        return worker;
    }
}
