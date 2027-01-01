using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// Escape analysis (#457): an object or delegate that never outlives the managed function creating it lives in that function's
/// stack frame instead of the GC heap, as NativeAOT's RyuJIT does since .NET 10. A capturing lambda passed to a method that only
/// invokes it (SpinWait.SpinUntil, List.ForEach, a LINQ predicate) then allocates nothing, and the hand-off loop of
/// sync_throughput (#428) stops paying an allocation per round.
///
/// The decision needs the optimized code: what the inliner exposed, and the callee parameters LLVM's function-attrs proved
/// `nocapture`. But with runtime LTO the pipeline inlines csrt_alloc's fast path into every caller, after which no allocation is
/// visible. So <see cref="Prepare"/> routes the managed functions' csrt_alloc calls through a private wrapper kept out of the
/// inliner, <see cref="Run"/> rewrites the calls that qualify after the pipeline, then inlines the wrapper everywhere else and
/// cleans up the code it touched.
///
/// A call qualifies when its size is a small constant and its result is only loaded from, stored into, offset (GEP), compared, or
/// passed to a parameter the callee does not capture. Storing the pointer anywhere, returning it, a phi or select of it, ptrtoint,
/// or any other use is an escape. Without phi/select the pointer cannot reach the next iteration of a loop, so one entry-block slot
/// serves every iteration, re-zeroed at the allocation site. The collector needs nothing: stacks are scanned conservatively, so the
/// object's fields stay roots, and a stack address is not a heap object. Safe under --gc-nursery (barriers on the promoted
/// alloca are dropped by NurseryBarrierElision right afterwards; objects passed to non-inlined callees that execute nursery
/// write barriers are kept on the heap to avoid card_dirty_slow) and under --gc-concurrent; not used on WebAssembly.
/// </summary>
internal static class HeapToStack
{
    private const string Wrapper = "csharpc.alloc.h2s";
    private const string PrimArrayWrapper = "csharpc.newarr.prim.h2s";
    private const string PrimArrayNoClearWrapper = "csharpc.newarr.prim.nc.h2s";
    private const ulong MaxObjectBytes = 256, MaxFrameBytes = 1024;
    private const ulong MaxPrimArrayBytes = 528;
    private const ulong MaxLeafPrimArrayBytes = 2064, MaxLeafFrameBytes = 4096;
    private const ulong ArrayHeaderBytes = 16;

    private static LLVMValueRef NamedFunction(LLVMModuleRef m, string name)
    {
        var fn = LLVMGetNamedFunction(m, name);
        return !fn.IsNull ? fn : LLVMGetNamedFunction(m, "__csp_" + name);
    }

    private static LLVMValueRef NamedGlobal(LLVMModuleRef m, string name)
    {
        var g = LLVMGetNamedGlobal(m, name);
        return !g.IsNull ? g : LLVMGetNamedGlobal(m, "__csp_" + name);
    }

    private static unsafe LLVMValueRef BuildByteOffsetGep(LLVMBuilderRef b, LLVMTypeRef i8, LLVMTypeRef i64, LLVMValueRef ptr, ulong offset)
    {
        var idx = LLVMConstInt(i64, offset, 0);
        fixed (byte* nm = "h2s.len\0"u8)
            return LLVMBuildInBoundsGEP2Ptr(b, i8, ptr, &idx, 1, nm);
    }

    private static bool WrapAllocator(LLVMModuleRef m, LLVMContextRef context, string targetName, string wrapperName, string? inlineCalleeName)
    {
        var alloc = NamedFunction(m, targetName);
        if (alloc.IsNull) return false;
        List<LLVMValueRef> calls = [];
        for (var use = LLVMGetFirstUse(alloc); use != 0; use = LLVMGetNextUse(use))
        {
            var user = LLVMGetUser(use);
            var op = LLVMGetInstructionOpcode(user);
            if (LLVMIsAInstruction(user).IsNull || op is not (LLVMOpcode.Call or LLVMOpcode.Invoke) || LLVMGetCalledValue(user) != alloc) continue;
            if (Managed(LLVMGetBasicBlockParent(LLVMGetInstructionParent(user)))) calls.Add(user);
        }
        if (calls.Count == 0) return false;
        // The wrapper must carry the whole fast path, as each caller did when the pipeline inlined csrt_alloc into it: with the size a
        // parameter instead of a constant, the inliner left csrt_gc_alloc a call (binarytrees and churn ran 1.5x slower). So these two
        // call sites are always inlined: the wrapper's call to csrt_alloc and csrt_alloc's call to csrt_gc_alloc. Call-site
        // attributes, not function ones: marking the functions alwaysinline forced the fast path into every runtime caller as well
        // and grew every executable by about 12 KB. Inlined into the callers afterwards, the constant size folds the size class again.
        var alwaysInline = LLVMCreateEnumAttribute(context, LLVMGetEnumAttributeKindForName("alwaysinline", 12), 0);
        if (inlineCalleeName is not null && LLVMIsDeclaration(alloc) == 0 && NamedFunction(m, inlineCalleeName) is { IsNull: false } gcAlloc)
            for (var bb = LLVMGetFirstBasicBlock(alloc); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Call && LLVMGetCalledValue(inst) == gcAlloc)
                        LLVMAddCallSiteAttribute(inst, FunctionAttributeIndex, alwaysInline);
        var type = LLVMGlobalGetValueType(alloc);
        var wrapper = LLVMAddFunction(m, wrapperName, type);
        // Not internal: the pipeline's interprocedural passes (IPSCCP, dead-argument elimination) rewrite a local function's signature,
        // and dropped both parameters of a wrapper that every call passed the same constants. linkonce_odr keeps it as declared and
        // still lets globaldce drop it; hidden keeps it out of the dynamic symbol table (each partition makes an identical one).
        LLVMSetLinkage(wrapper, LLVMLinkage.LinkOnceODR);
        LLVMSetVisibility(wrapper, 1 /* hidden */);
        AddFunctionAttribute(context, wrapper, "noinline");
        var b = LLVMCreateBuilderInContext(context);
        try
        {
            LLVMPositionBuilderAtEnd(b, LLVMAppendBasicBlockInContext(context, wrapper, "entry"));
            var result = LLVMBuildCall2(b, type, alloc, [LLVMGetParam(wrapper, 0), LLVMGetParam(wrapper, 1)], 2, "");
            LLVMAddCallSiteAttribute(result, FunctionAttributeIndex, alwaysInline);
            LLVMBuildRet(b, result);
        }
        finally { LLVMDisposeBuilder(b); }
        // The allocator facts (noalias, nonnull) carry over to the wrapper's result.
        foreach (var name in (string[])["noalias", "nonnull"])
        {
            var kind = LLVMGetEnumAttributeKindForName(name, (nuint)name.Length);
            if (LLVMGetEnumAttributeAtIndex(alloc, 0, kind).Handle != 0) LLVMAddAttributeAtIndex(wrapper, 0, LLVMCreateEnumAttribute(context, kind, 0));
        }
        foreach (var call in calls)
        {
            for (var i = LLVMGetNumArgOperands(call); i < (uint)LLVMGetNumOperands(call); i++)
                if (LLVMGetOperand(call, i) == alloc) LLVMSetOperand(call, i, wrapper);
        }
        return true;
    }

    /// <summary>Before the pipeline: managed functions call allocators through noinline wrappers. False when nothing allocates.</summary>
    public static bool Prepare(LLVMModuleRef m)
    {
        var context = LLVMGetModuleContext(m);
        var wrapped = WrapAllocator(m, context, "csrt_alloc", Wrapper, "csrt_gc_alloc");
        wrapped |= WrapAllocator(m, context, "csrt_new_array_primitive", PrimArrayWrapper, null);
        wrapped |= WrapAllocator(m, context, "csrt_new_array_primitive_noclear", PrimArrayNoClearWrapper, null);
        return wrapped;
    }

    /// <summary>After the pipeline: rewrites the calls that qualify, then inlines the wrappers into the rest. Returns the rewrites.</summary>
    public static int Run(LLVMModuleRef m, TargetMachine target)
    {
        var allocWrapper = LLVMGetNamedFunction(m, Wrapper);
        var primWrapper = LLVMGetNamedFunction(m, PrimArrayWrapper);
        var primNoClearWrapper = LLVMGetNamedFunction(m, PrimArrayNoClearWrapper);
        if (allocWrapper.IsNull && primWrapper.IsNull && primNoClearWrapper.IsNull) return 0;
        var context = LLVMGetModuleContext(m);
        var writeBarrier = NamedFunction(m, "csrt_gc_write");
        var dirtyBarrier = NamedFunction(m, "csrt_gc_cards_dirty");
        var primMt = NamedGlobal(m, "csrt_PrimitiveArray_MT");
        var canRewritePrimArrays = !primMt.IsNull && target.SizeOf(LLVMPointerTypeInContext(context, 0)) == 8;
        var escapes = new Escapes(LLVMGetEnumAttributeKindForName("nocapture", 9), writeBarrier, dirtyBarrier);
        var i8 = LLVMInt8TypeInContext(context);
        var i64 = LLVMInt64TypeInContext(context);
        Dictionary<LLVMValueRef, List<(LLVMValueRef Call, int Kind)>> byFunction = [];
        void CollectCalls(LLVMValueRef w, int kind)
        {
            if (w.IsNull) return;
            for (var use = LLVMGetFirstUse(w); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (LLVMIsAInstruction(user).IsNull
                    || LLVMGetInstructionOpcode(user) is not (LLVMOpcode.Call or LLVMOpcode.Invoke)
                    || LLVMGetCalledValue(user) != w
                    || LLVMGetNumArgOperands(user) != 2) continue;
                var fn = LLVMGetBasicBlockParent(LLVMGetInstructionParent(user));
                if (!byFunction.TryGetValue(fn, out var list)) byFunction[fn] = list = [];
                list.Add((user, kind));
            }
        }
        CollectCalls(allocWrapper, 0);
        CollectCalls(primWrapper, 1);
        CollectCalls(primNoClearWrapper, 2);
        var rewritten = 0;
        HashSet<LLVMValueRef> rewrittenFunctions = [];
        var b = LLVMCreateBuilderInContext(context);
        try
        {
            foreach (var (fn, calls) in byFunction)
            {
                var isLeaf = IsLeafForStackArrays(fn, calls);
                var frameCap = isLeaf ? MaxLeafFrameBytes : MaxFrameBytes;
                var primCap = isLeaf ? MaxLeafPrimArrayBytes : MaxPrimArrayBytes;
                ulong frame = 0;
                List<LLVMValueRef> passedTo = [];
                foreach (var (call, kind) in calls)
                {
                    ulong bytes;
                    long elemLen = 0;
                    if (kind == 0)
                    {
                        var size = LLVMGetOperand(call, 1);
                        if (LLVMIsAConstantInt(size).IsNull) continue;
                        bytes = LLVMConstIntGetZExtValue(size);
                        if (bytes == 0 || bytes > MaxObjectBytes || frame + bytes > MaxFrameBytes) continue;
                    }
                    else
                    {
                        if (!canRewritePrimArrays) continue;
                        var elemSizeVal = LLVMGetOperand(call, 0);
                        var lenVal = LLVMGetOperand(call, 1);
                        if (LLVMIsAConstantInt(elemSizeVal).IsNull || LLVMIsAConstantInt(lenVal).IsNull) continue;
                        var elemSize = LLVMConstIntGetSExtValue(elemSizeVal);
                        elemLen = LLVMConstIntGetSExtValue(lenVal);
                        if (elemSize < 0 || elemLen < 0 || elemLen > int.MaxValue) continue;
                        if (elemLen > 0 && (ulong)elemSize > (primCap - ArrayHeaderBytes) / (ulong)elemLen) continue;
                        bytes = ArrayHeaderBytes + (ulong)elemSize * (ulong)elemLen;
                        if (bytes > primCap || frame + bytes > frameCap) continue;
                    }
                    List<LLVMValueRef> receivers = [];
                    if (!escapes.Contained(call, receivers, 0, inCallee: false)) continue;
                    frame += bytes;
                    passedTo.AddRange(receivers);
                    // The slot: in the entry block, so it is allocated once per frame (stack coloring and SROA see a static alloca).
                    var entry = LLVMGetEntryBasicBlock(fn);
                    LLVMPositionBuilderBefore(b, LLVMGetFirstInstruction(entry));
                    var slot = LLVMBuildAlloca(b, LLVMArrayType2(i8, bytes), kind == 0 ? "h2s" : "h2s.arr");
                    LLVMSetAlignment(slot, 16);
                    // What csrt_alloc / csrt_new_array_primitive does: zeroed memory (unless noclear), method table at +0, array length at +8.
                    var loc = LLVMInstructionGetDebugLoc(call);
                    LLVMPositionBuilderBefore(b, call);
                    if (kind != 2)
                    {
                        var memset = LLVMBuildMemSet(b, slot, LLVMConstInt(i8, 0, 0), LLVMConstInt(i64, bytes, 0), 16);
                        LLVMInstructionSetDebugLoc(memset, loc);
                    }
                    LLVMBuildStore(b, kind == 0 ? LLVMGetOperand(call, 0) : primMt, slot);
                    if (kind != 0)
                    {
                        var lenPtr = BuildByteOffsetGep(b, i8, i64, slot, 8);
                        LLVMBuildStore(b, LLVMConstInt(i64, (ulong)elemLen, 0), lenPtr);
                    }
                    LLVMReplaceAllUsesWith(call, slot);
                    if (LLVMGetInstructionOpcode(call) == LLVMOpcode.Invoke)
                    {
                        var bb = LLVMGetInstructionParent(call);
                        var normalDest = LLVMGetNormalDest(call);
                        var unwindDest = LLVMGetUnwindDest(call);
                        var br = LLVMBuildBr(b, normalDest);
                        LLVMInstructionSetDebugLoc(br, loc);
                        LLVMInstructionEraseFromParent(call);
                        RemovePhiPredecessor(b, unwindDest, bb);
                    }
                    else
                        LLVMInstructionEraseFromParent(call);
                    rewritten++;
                    rewrittenFunctions.Add(fn);
                }
                // A tail call promises the callee touches none of the caller's stack slots; the ones that now receive one can't keep it.
                foreach (var receiver in passedTo)
                    if (LLVMGetTailCallKind(receiver) == 1) LLVMSetTailCall(receiver, 0);
            }
        }
        finally { LLVMDisposeBuilder(b); }
        var noinline = LLVMGetEnumAttributeKindForName("noinline", 8);
        // When an allocator fast path was not inlined into its wrapper (e.g. a partition that only declares gc_alloc, or
        // the noinline noclear array helper), leave the tiny linkonce_odr wrapper out of line and only re-optimize callers
        // that got stack allocas or call an inlined wrapper.
        HashSet<LLVMValueRef> inlinedWrappers = [];
        HashSet<int> inlinedKinds = [];
        void CheckWrapper(LLVMValueRef w, string targetName, int kind, int threshold)
        {
            if (w.IsNull) return;
            var insts = 0;
            for (var bb = LLVMGetFirstBasicBlock(w); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    insts++;
            if (insts > threshold)
            {
                LLVMRemoveEnumAttributeAtIndex(w, FunctionAttributeIndex, noinline);
                inlinedWrappers.Add(w);
                inlinedKinds.Add(kind);
            }
            else
            {
                // Redirect back to the original allocator only when it has external linkage (e.g. --no-runtime-lto,
                // --sanitize, or ParallelOptimize partitions): under single-module Runtime LTO, an internal definition
                // may have been promoted to fastcc or rewritten by GlobalOpt/DeadArgElim while `w` stays ccc.
                if (LLVMGetFirstUse(w) != 0)
                {
                    var orig = NamedFunction(m, targetName);
                    if (!orig.IsNull
                        && (LLVMIsDeclaration(orig) != 0 || LLVMGetLinkage(orig) == LLVMLinkage.External)
                        && LLVMGlobalGetValueType(orig).Handle == LLVMGlobalGetValueType(w).Handle)
                        LLVMReplaceAllUsesWith(w, orig);
                }
                if (LLVMGetFirstUse(w) == 0) LLVMDeleteFunction(w);
            }
        }
        CheckWrapper(allocWrapper, "csrt_alloc", 0, 20);
        CheckWrapper(primWrapper, "csrt_new_array_primitive", 1, 5);
        CheckWrapper(primNoClearWrapper, "csrt_new_array_primitive_noclear", 2, 5);
        var hasFastPath = inlinedWrappers.Count > 0;
        if (!hasFastPath && rewrittenFunctions.Count == 0) return 0;
        // The wrapper's body is csrt_alloc's inlined fast path, and the regular inliner decides per call site whether it goes into the
        // caller, as it decided for csrt_alloc: forcing it everywhere (alwaysinline) put the fast path into every cold allocation too,
        // exception construction included, and grew every executable by about 12 KB. The pipeline used to optimize the inlined path
        // together with the code around it: the size class folds for a constant size, DSE drops the zeroing that the constructor's
        // stores overwrite, GVN knows the fresh object's fields are zero, LICM hoists the allocation cache's TLS address out of loops.
        // Without that, allocation-heavy programs ran up to 1.7x slower (churn, binarytrees, output). So the functions that allocate
        // get those passes again (skipping cold/minsize functions that received no stack rewrites, where the inliner keeps the call).
        // Meanwhile every other function is fenced off with optnone, and every function but the inlined wrappers is noinline, so this
        // inliner can only inline the wrappers and the cost stays with the code that needs it.
        var optnone = LLVMGetEnumAttributeKindForName("optnone", 7);
        var alwaysinline = LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        var cold = LLVMGetEnumAttributeKindForName("cold", 4);
        var minsize = LLVMGetEnumAttributeKindForName("minsize", 7);
        List<(LLVMValueRef Fn, bool HadNoinline, bool Fenced)> marked = [];
        for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || inlinedWrappers.Contains(fn)
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone).Handle != 0
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, alwaysinline).Handle != 0) continue;
            var hadNoinline = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline).Handle != 0;
            if (!hadNoinline) AddFunctionAttribute(context, fn, "noinline");
            var isCold = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, cold).Handle != 0
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, minsize).Handle != 0;
            var hasInlinedCall = byFunction.TryGetValue(fn, out var fnCalls) && fnCalls.Any(c => inlinedKinds.Contains(c.Kind));
            var fence = !hasFastPath
                ? !rewrittenFunctions.Contains(fn)
                : !rewrittenFunctions.Contains(fn) && (!hasInlinedCall || isCold || IsOversizedForPostInline(fn, fnCalls!.Count));
            if (fence) AddFunctionAttribute(context, fn, "optnone");
            marked.Add((fn, hadNoinline, fence));
        }
        static bool IsOversizedForPostInline(LLVMValueRef fn, int allocCalls)
        {
            if (allocCalls > 24) return true;
            var count = 0;
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (++count > 500) return true;
            return false;
        }
        var postPass = hasFastPath
            ? "cgscc(inline),function(sroa,early-cse<memssa>,instcombine<no-verify-fixpoint>,simplifycfg,"
              + "loop-mssa(licm<allowspeculation>),gvn,dse,instcombine<no-verify-fixpoint>,simplifycfg)"
            : "function(sroa,early-cse<memssa>,instcombine<no-verify-fixpoint>,simplifycfg,dse,simplifycfg)";
        LlvmModule.RunPasses(m, postPass, target);
        foreach (var (fn, hadNoinline, fence) in marked)
        {
            if (fence) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone);
            if (!hadNoinline) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline);
        }
        // The inliner deletes each wrapper itself once nothing calls it (linkonce_odr): look them up again rather than keep handles.
        // Calls the inliner kept (cold sites) still need them.
        foreach (var name in (string[])[Wrapper, PrimArrayWrapper, PrimArrayNoClearWrapper])
        {
            var left = LLVMGetNamedFunction(m, name);
            if (!left.IsNull && LLVMGetFirstUse(left) == 0) LLVMDeleteFunction(left);
        }
        return rewritten;
    }

    /// <summary>
    /// The escape check. A value is contained when every use of it (the new object, or an address derived from it) keeps it inside
    /// the frame. A call keeps it when the callee's parameter is contained in the callee's body, checked the same way (memoized; a
    /// parameter whose check is in progress counts as contained, the greatest fixpoint, which is sound because an escape needs an
    /// escaping use somewhere) or, for a declaration or an indirect call, when LLVM marks it nocapture. LLVM's own nocapture
    /// inference is not enough: it counts a comparison with null as a possible capture unless the pointer is known dereferenceable,
    /// and nearly every managed method null-checks its reference arguments. For a lifetime question a comparison is harmless: it
    /// never makes a copy of the pointer.
    /// </summary>
    internal const int MaxEscapeDepth = 8;

    private sealed class Escapes(uint nocapture, LLVMValueRef writeBarrier, LLVMValueRef dirtyBarrier)
    {
        private readonly bool _hasNurseryBarriers = !writeBarrier.IsNull || !dirtyBarrier.IsNull;
        private readonly Dictionary<(LLVMValueRef Fn, uint Index), bool> _parameters = [];
        private readonly List<(LLVMValueRef Fn, uint Index)> _assumed = [];
        private readonly Dictionary<(LLVMValueRef Fn, uint Index), bool> _noBarrierParams = [];
        private readonly List<(LLVMValueRef Fn, uint Index)> _assumedNoBarrier = [];

        private bool IsBarrier(LLVMValueRef callee) =>
            (!writeBarrier.IsNull && callee.Handle == writeBarrier.Handle)
            || (!dirtyBarrier.IsNull && callee.Handle == dirtyBarrier.Handle);

        /// <summary>Whether <paramref name="value"/> stays in the frame; calls that receive it go to <paramref name="receivers"/>.</summary>
        public bool Contained(LLVMValueRef value, List<LLVMValueRef>? receivers, int depth, bool inCallee, bool viaSelect = false)
        {
            if (depth > MaxEscapeDepth) return false;
            for (var use = LLVMGetFirstUse(value); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (LLVMIsAInstruction(user).IsNull) return false;
                var opcode = LLVMGetInstructionOpcode(user);
                switch (opcode)
                {
                    case LLVMOpcode.Load:
                    case LLVMOpcode.ICmp:
                        break;
                    case LLVMOpcode.Store:
                        // Into the object is fine; the object (or an address in it) stored anywhere escapes.
                        if (LLVMGetOperand(user, 0) == value) return false;
                        break;
                    case LLVMOpcode.AtomicRMW:
                    case LLVMOpcode.AtomicCmpXchg:
                        if (LLVMGetOperand(user, 0) != value) return false;
                        for (var i = 1u; i < (uint)LLVMGetNumOperands(user); i++)
                            if (LLVMGetOperand(user, i) == value) return false;
                        break;
                    case LLVMOpcode.GetElementPtr:
                        if (LLVMGetOperand(user, 0) != value || !Contained(user, receivers, depth + 1, inCallee, viaSelect)) return false;
                        break;
                    case LLVMOpcode.Select:
                        if ((LLVMGetOperand(user, 1) == value || LLVMGetOperand(user, 2) == value)
                            && !Contained(user, receivers, depth + 1, inCallee, viaSelect: true))
                            return false;
                        break;
                    case LLVMOpcode.Call:
                    case LLVMOpcode.Invoke:
                    {
                        var isCall = opcode == LLVMOpcode.Call;
                        // A musttail call must not see the caller's frame; the callee operand itself is never the object.
                        var callee = LLVMGetCalledValue(user);
                        if ((isCall && LLVMGetTailCallKind(user) == 2) || callee == value) return false;
                        // Under --gc-nursery, barriers inside the allocating function itself are dropped on the promoted alloca by
                        // NurseryBarrierElision, but barriers inside a non-inlined callee or behind a select remain and would hit
                        // card_dirty_slow on a stack slot.
                        if ((inCallee || viaSelect) && IsBarrier(callee)) return false;
                        var args = LLVMGetNumArgOperands(user);
                        for (var i = 0u; i < args; i++)
                            if (LLVMGetOperand(user, i) == value && !Kept(user, callee, i, depth, inCallee, viaSelect)) return false;
                        if (isCall) receivers?.Add(user);
                        break;
                    }
                    default:
                        return false;
                }
            }
            return true;
        }

        private bool Kept(LLVMValueRef call, LLVMValueRef callee, uint index, int depth, bool inCallee, bool viaSelect)
        {
            if (IsBarrier(callee))
                return !inCallee && !viaSelect && index == 0
                    && LLVMGetInstructionOpcode(call) == LLVMOpcode.Call
                    && (LLVMGetCallSiteEnumAttribute(call, 1, nocapture).Handle != 0
                        || (!LLVMIsAFunction(callee).IsNull && LLVMGetEnumAttributeAtIndex(callee, 1, nocapture).Handle != 0));
            var isNoCapture = LLVMGetCallSiteEnumAttribute(call, index + 1, nocapture).Handle != 0
                || (!LLVMIsAFunction(callee).IsNull && LLVMGetEnumAttributeAtIndex(callee, index + 1, nocapture).Handle != 0);
            if (isNoCapture)
                return !_hasNurseryBarriers || CalleeAvoidsBarriers(callee, index, depth);
            if (LLVMIsAFunction(callee).IsNull || LLVMIsDeclaration(callee) != 0 || index >= LLVMCountParams(callee)) return false;
            var key = (callee, index);
            if (_parameters.TryGetValue(key, out var known)) return known;
            // A "contained" found while this parameter was assumed contained may rest on that assumption: when it fails, those
            // answers are dropped (a "no" never rests on an assumption, so it stays).
            var mark = _assumed.Count;
            _parameters[key] = true;
            _assumed.Add(key);
            var contained = Contained(LLVMGetParam(callee, index), null, depth + 1, inCallee: true);
            if (!contained)
            {
                for (var i = mark; i < _assumed.Count; i++)
                    if (_parameters.TryGetValue(_assumed[i], out var v) && v) _parameters.Remove(_assumed[i]);
                _assumed.RemoveRange(mark, _assumed.Count - mark);
                _parameters[key] = false;
            }
            return contained;
        }

        /// <summary>
        /// Under --gc-nursery, verifies that a nocapture parameter of <paramref name="callee"/> cannot reach
        /// <c>csrt_gc_write</c> or <c>csrt_gc_cards_dirty</c> inside the callee (which would hit <c>card_dirty_slow</c> on a stack slot).
        /// </summary>
        private bool CalleeAvoidsBarriers(LLVMValueRef callee, uint index, int depth)
        {
            if (LLVMIsAFunction(callee).IsNull || IsBarrier(callee)) return false;
            if (LLVMGetIntrinsicID(callee) != 0) return true;
            if (LLVMIsDeclaration(callee) != 0) return !Managed(callee);
            if (index >= LLVMCountParams(callee)) return false;
            var key = (callee, index);
            if (_noBarrierParams.TryGetValue(key, out var known)) return known;
            var mark = _assumedNoBarrier.Count;
            _noBarrierParams[key] = true;
            _assumedNoBarrier.Add(key);
            var safe = NoBarrierUses(LLVMGetParam(callee, index), depth + 1);
            if (!safe)
            {
                for (var i = mark; i < _assumedNoBarrier.Count; i++)
                    if (_noBarrierParams.TryGetValue(_assumedNoBarrier[i], out var v) && v) _noBarrierParams.Remove(_assumedNoBarrier[i]);
                _assumedNoBarrier.RemoveRange(mark, _assumedNoBarrier.Count - mark);
                _noBarrierParams[key] = false;
            }
            return safe;
        }

        private bool NoBarrierUses(LLVMValueRef value, int depth)
        {
            if (depth > 8) return false;
            for (var use = LLVMGetFirstUse(value); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (LLVMIsAInstruction(user).IsNull) return false;
                switch (LLVMGetInstructionOpcode(user))
                {
                    case LLVMOpcode.Load:
                    case LLVMOpcode.ICmp:
                        break;
                    case LLVMOpcode.Store:
                        if (LLVMGetOperand(user, 0) == value) return false;
                        break;
                    case LLVMOpcode.AtomicRMW:
                    case LLVMOpcode.AtomicCmpXchg:
                        if (LLVMGetOperand(user, 0) != value) return false;
                        for (var i = 1u; i < (uint)LLVMGetNumOperands(user); i++)
                            if (LLVMGetOperand(user, i) == value) return false;
                        break;
                    case LLVMOpcode.GetElementPtr:
                        if (LLVMGetOperand(user, 0) == value && !NoBarrierUses(user, depth + 1)) return false;
                        break;
                    case LLVMOpcode.BitCast:
                    case LLVMOpcode.Select:
                    case LLVMOpcode.PHI:
                        if (!NoBarrierUses(user, depth + 1)) return false;
                        break;
                    case LLVMOpcode.Call:
                    case LLVMOpcode.Invoke:
                    {
                        var callee = LLVMGetCalledValue(user);
                        if (callee == value) break;
                        var args = LLVMGetNumArgOperands(user);
                        for (var i = 0u; i < args; i++)
                            if (LLVMGetOperand(user, i) == value && !CalleeAvoidsBarriers(callee, i, depth)) return false;
                        break;
                    }
                    default:
                        return false;
                }
            }
            return true;
        }
    }

    /// <summary>Removes incoming entries for <paramref name="pred"/> from every PHI at the head of <paramref name="block"/>.</summary>
    private static void RemovePhiPredecessor(LLVMBuilderRef b, LLVMBasicBlockRef block, LLVMBasicBlockRef pred)
    {
        for (var inst = LLVMGetFirstInstruction(block); !inst.IsNull;)
        {
            var next = LLVMGetNextInstruction(inst);
            if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.PHI) break;
            var count = LLVMCountIncoming(inst);
            var found = false;
            for (var i = 0u; i < count; i++)
                if (LLVMGetIncomingBlock(inst, i).Handle == pred.Handle) { found = true; break; }
            if (!found) { inst = next; continue; }
            List<LLVMValueRef> remainingValues = new((int)count);
            List<LLVMBasicBlockRef> remainingBlocks = new((int)count);
            for (var i = 0u; i < count; i++)
            {
                var incomingBlock = LLVMGetIncomingBlock(inst, i);
                if (incomingBlock.Handle == pred.Handle) continue;
                remainingValues.Add(LLVMGetIncomingValue(inst, i));
                remainingBlocks.Add(incomingBlock);
            }
            if (remainingValues.Count == 0)
                LLVMReplaceAllUsesWith(inst, LLVMGetPoison(LLVMTypeOf(inst)));
            else
            {
                LLVMPositionBuilderBefore(b, inst);
                var phi = LLVMBuildPhi(b, LLVMTypeOf(inst), "");
                var values = remainingValues.ToArray();
                var blocks = remainingBlocks.ToArray();
                unsafe
                {
                    fixed (LLVMValueRef* vp = values)
                    fixed (LLVMBasicBlockRef* bp = blocks)
                        LLVMAddIncomingPtr(phi, vp, bp, (uint)values.Length);
                }
                LLVMReplaceAllUsesWith(inst, phi);
            }
            LLVMInstructionEraseFromParent(inst);
            inst = next;
        }
    }

    private static bool IsLeafForStackArrays(LLVMValueRef fn, List<(LLVMValueRef Call, int Kind)> allocCalls)
    {
        HashSet<nint> ignoredCalls = [];
        foreach (var (call, _) in allocCalls) ignoredCalls.Add(call.Handle);
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                var op = LLVMGetInstructionOpcode(inst);
                if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                if (ignoredCalls.Contains(inst.Handle)) continue;
                var callee = LLVMGetCalledValue(inst);
                if (LLVMIsAFunction(callee).IsNull) return false;
                if (LLVMGetIntrinsicID(callee) != 0) continue;
                var name = TakeName(callee);
                if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
                if (name.StartsWith("csrt_throw_", StringComparison.Ordinal)) continue;
                return false;
            }
        }
        return true;
    }

    private static bool Managed(LLVMValueRef fn)
    {
        var name = TakeName(fn);
        if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        return name.StartsWith("_CN", StringComparison.Ordinal);
    }

    private static void AddFunctionAttribute(LLVMContextRef context, LLVMValueRef fn, string name)
    {
        var kind = LLVMGetEnumAttributeKindForName(name, (nuint)name.Length);
        LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, kind, 0));
    }

    /// <summary>
    /// Folds <c>gep T, (gep T, base, off), negConst</c> into <c>gep T, base, (off + negConst)</c> after LLVM optimization
    /// so backends such as AArch64 do not materialize a one-past-the-end GC interior pointer across safepoints for
    /// negative-displacement loads (e.g. <c>ldurb w0, [x20, #-1]</c> from <c>array + 16 + len</c>). Indices narrower
    /// than pointer width are sign-extended to pointer width before adding, matching LLVM's GEP index semantics without
    /// introducing narrow integer overflow.
    /// </summary>
    public static unsafe int FoldNegativeOffsetGeps(LLVMModuleRef m, TargetMachine target)
    {
        var context = LLVMGetModuleContext(m);
        var ptrBytes = target.SizeOf(LLVMPointerTypeInContext(context, 0));
        if (ptrBytes is not (4 or 8)) return 0;
        var ptrBits = (uint)(ptrBytes * 8);
        var ptrIntType = ptrBits == 64 ? LLVMInt64TypeInContext(context) : LLVMInt32TypeInContext(context);
        var b = LLVMCreateBuilderInContext(context);
        var folded = 0;
        try
        {
            for (var fn = LLVMGetFirstFunction(m); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            {
                if (LLVMIsDeclaration(fn) != 0) continue;
                HashSet<LLVMValueRef> deadCandidates = [];
                for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                {
                    for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull;)
                    {
                        var next = LLVMGetNextInstruction(inst);
                        if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.GetElementPtr || LLVMGetNumOperands(inst) != 2)
                        {
                            inst = next;
                            continue;
                        }
                        var p = LLVMGetOperand(inst, 0);
                        var negIdx = LLVMGetOperand(inst, 1);
                        if (LLVMIsAConstantInt(negIdx).IsNull)
                        {
                            inst = next;
                            continue;
                        }
                        var idxType = LLVMTypeOf(negIdx);
                        if (LLVMGetTypeKind(idxType) != LLVMTypeKind.Integer)
                        {
                            inst = next;
                            continue;
                        }
                        var idxBits = LLVMGetIntTypeWidth(idxType);
                        if (idxBits > ptrBits || LLVMConstIntGetSExtValue(negIdx) >= 0)
                        {
                            inst = next;
                            continue;
                        }
                        if (LLVMIsAInstruction(p).IsNull
                            || LLVMGetInstructionOpcode(p) != LLVMOpcode.GetElementPtr
                            || LLVMGetNumOperands(p) != 2)
                        {
                            inst = next;
                            continue;
                        }
                        var elemType = LLVMGetGEPSourceElementType(inst);
                        if (elemType.Handle != LLVMGetGEPSourceElementType(p).Handle)
                        {
                            inst = next;
                            continue;
                        }
                        var basePtr = LLVMGetOperand(p, 0);
                        var off = LLVMGetOperand(p, 1);
                        var offType = LLVMTypeOf(off);
                        if (LLVMGetTypeKind(offType) != LLVMTypeKind.Integer)
                        {
                            inst = next;
                            continue;
                        }
                        var offBits = LLVMGetIntTypeWidth(offType);
                        if (offBits > ptrBits)
                        {
                            inst = next;
                            continue;
                        }
                        var loc = LLVMInstructionGetDebugLoc(inst);
                        LLVMPositionBuilderBefore(b, inst);
                        LLVMValueRef adj, rep;
                        fixed (byte* nm = "\0"u8)
                        {
                            if (offBits < ptrBits)
                            {
                                off = LLVMBuildCastPtr(b, LLVMOpcode.SExt, off, ptrIntType, nm);
                                if (!LLVMIsAInstruction(off).IsNull) LLVMInstructionSetDebugLoc(off, loc);
                            }
                            if (idxBits < ptrBits)
                            {
                                negIdx = LLVMBuildCastPtr(b, LLVMOpcode.SExt, negIdx, ptrIntType, nm);
                                if (!LLVMIsAInstruction(negIdx).IsNull) LLVMInstructionSetDebugLoc(negIdx, loc);
                            }
                            adj = LLVMBuildBinOpPtr(b, LLVMOpcode.Add, off, negIdx, nm);
                            rep = LLVMBuildGEP2Ptr(b, elemType, basePtr, &adj, 1, nm);
                        }
                        if (!LLVMIsAInstruction(adj).IsNull) LLVMInstructionSetDebugLoc(adj, loc);
                        if (!LLVMIsAInstruction(rep).IsNull) LLVMInstructionSetDebugLoc(rep, loc);
                        LLVMReplaceAllUsesWith(inst, rep);
                        deadCandidates.Remove(inst);
                        LLVMInstructionEraseFromParent(inst);
                        deadCandidates.Add(p);
                        folded++;
                        inst = next;
                    }
                }
                bool erased;
                do
                {
                    erased = false;
                    foreach (var c in deadCandidates.ToArray())
                    {
                        if (LLVMGetFirstUse(c) == 0)
                        {
                            deadCandidates.Remove(c);
                            LLVMInstructionEraseFromParent(c);
                            erased = true;
                        }
                    }
                } while (erased);
            }
        }
        finally { LLVMDisposeBuilder(b); }
        return folded;
    }
}
