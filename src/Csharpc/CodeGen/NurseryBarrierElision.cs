using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// --gc-nursery, after the optimizer and HeapToStack: drops generational write barriers that
/// optimization proved redundant:
///   * stores of constants (null, literals, globals) exposed by inlining or SCCP,
///   * stores into root addresses (allocas from inlined out/ref structs or HeapToStack, globals),
///   * stores into freshly allocated small objects (in tl_cache, <= LargeLimit) with no intervening
///     GC safepoint: either the chunk is young, or gc.c re-dirties every active tl_cache claimed
///     word after every collection even if another thread preemptively triggers GC before the store.
///     Large objects (> LargeLimit) are excluded because another thread's GC clears obj->dirty and
///     g_large_cards without re-dirtying them.
///
/// csrt_gc_write calls are replaced with plain stores; csrt_gc_cards_dirty calls on roots or fresh
/// allocations are erased. Functions where an alloca barrier was removed get a targeted SROA/DSE
/// cleanup pass so promoted locals and stack-allocated objects fold into registers.
/// </summary>
public static class NurseryBarrierElision
{
    /// <summary>Matches LARGE_LIMIT in src/runtime/gc.c; only small tl_cache allocations stay protected across preemptive collections.</summary>
    private const ulong LargeLimit = 65552;

    private const string Marker = "/* csrt.fresh */";

    private static LLVMValueRef NamedFunction(LLVMModuleRef module, string name)
    {
        var fn = LLVMGetNamedFunction(module, name);
        return !fn.IsNull ? fn : LLVMGetNamedFunction(module, "__csp_" + name);
    }

    public static void Run(LLVMModuleRef module, TargetMachine target)
    {
        var write = NamedFunction(module, "csrt_gc_write");
        var dirty = NamedFunction(module, "csrt_gc_cards_dirty");
        var writeToReplace = new List<LLVMValueRef>();
        var dirtyToErase = new List<LLVMValueRef>();
        var allocaTouched = new HashSet<LLVMValueRef>();
        var predCache = new Dictionary<IntPtr, Dictionary<IntPtr, LLVMBasicBlockRef>>();
        var rootParamCache = new Dictionary<IntPtr, HashSet<IntPtr>?>();

        HashSet<IntPtr>? RootParamsOf(LLVMValueRef fn)
        {
            if (rootParamCache.TryGetValue(fn.Handle, out var set)) return set;
            for (uint i = 0, n = LLVMCountParams(fn); i < n; i++)
            {
                if (LLVMGetStringAttributeAtIndex(fn, i + 1, "csrt.root", 9).Handle != 0)
                    (set ??= []).Add(LLVMGetParam(fn, i).Handle);
            }
            rootParamCache[fn.Handle] = set;
            return set;
        }

        Dictionary<IntPtr, LLVMBasicBlockRef> UniquePreds(LLVMValueRef fn)
        {
            if (predCache.TryGetValue(fn.Handle, out var map)) return map;
            map = [];
            var multi = new HashSet<IntPtr>();
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                var term = LLVMGetBasicBlockTerminator(bb);
                if (term.IsNull) continue;
                var n = LLVMGetNumSuccessors(term);
                for (uint i = 0; i < n; i++)
                {
                    var succ = LLVMGetSuccessor(term, i);
                    if (multi.Contains(succ.Handle)) continue;
                    if (!map.TryAdd(succ.Handle, bb))
                    {
                        map.Remove(succ.Handle);
                        multi.Add(succ.Handle);
                    }
                }
            }
            predCache[fn.Handle] = map;
            return map;
        }

        if (!write.IsNull)
        {
            for (var use = LLVMGetFirstUse(write); use != 0; use = LLVMGetNextUse(use))
            {
                var call = LLVMGetUser(use);
                if (LLVMIsAInstruction(call).IsNull || LLVMGetInstructionOpcode(call) != LLVMOpcode.Call
                    || LLVMGetCalledValue(call).Handle != write.Handle || LLVMGetNumArgOperands(call) != 2) continue;
                var dst = LLVMGetOperand(call, 0);
                var val = LLVMGetOperand(call, 1);
                var fn = LLVMGetBasicBlockParent(LLVMGetInstructionParent(call));
                var (isRoot, isAlloca) = ClassifyRootAddress(dst, RootParamsOf(fn));
                if (isRoot || LLVMIsConstant(val) != 0 || IsFreshWithoutSafepoint(dst, call, UniquePreds))
                {
                    writeToReplace.Add(call);
                    if (isAlloca) allocaTouched.Add(fn);
                }
            }
        }

        if (!dirty.IsNull)
        {
            for (var use = LLVMGetFirstUse(dirty); use != 0; use = LLVMGetNextUse(use))
            {
                var call = LLVMGetUser(use);
                if (LLVMIsAInstruction(call).IsNull || LLVMGetInstructionOpcode(call) != LLVMOpcode.Call
                    || LLVMGetCalledValue(call).Handle != dirty.Handle || LLVMGetNumArgOperands(call) != 2) continue;
                var dst = LLVMGetOperand(call, 0);
                var fn = LLVMGetBasicBlockParent(LLVMGetInstructionParent(call));
                var (isRoot, isAlloca) = ClassifyRootAddress(dst, RootParamsOf(fn));
                if (isRoot || IsFreshWithoutSafepoint(dst, call, UniquePreds))
                {
                    dirtyToErase.Add(call);
                    if (isAlloca) allocaTouched.Add(fn);
                }
            }
        }

        if (writeToReplace.Count > 0)
        {
            var context = LLVMGetModuleContext(module);
            var b = LLVMCreateBuilderInContext(context);
            try
            {
                foreach (var call in writeToReplace)
                {
                    var dst = LLVMGetOperand(call, 0);
                    var val = LLVMGetOperand(call, 1);
                    LLVMPositionBuilderBefore(b, call);
                    var store = LLVMBuildStore(b, val, dst);
                    var loc = LLVMInstructionGetDebugLoc(call);
                    if (loc.Handle != 0) LLVMInstructionSetDebugLoc(store, loc);
                    LLVMInstructionEraseFromParent(call);
                }
            }
            finally { LLVMDisposeBuilder(b); }
        }

        foreach (var call in dirtyToErase) LLVMInstructionEraseFromParent(call);
        StripMarkersAndAttributes(module);

        if (allocaTouched.Count > 0)
            CleanupAllocaFunctions(module, target, allocaTouched);

        // Now that all elidable barriers are gone and markers are stripped, inline surviving
        // csrt_gc_write calls on linked arena targets (non-wasm with csrt_gc_write body) so hot
        // reference-store loops execute the arena/card-dirty fast path inline without a call.
        if (!target.IsWasm && !write.IsNull && LLVMIsDeclaration(write) == 0 && LLVMGetFirstUse(write) != 0)
            InlineSurvivingWriteBarriers(module, target, write);
    }

    private static void InlineSurvivingWriteBarriers(LLVMModuleRef module, TargetMachine target, LLVMValueRef write)
    {
        var context = LLVMGetModuleContext(module);
        var optnone = LLVMGetEnumAttributeKindForName("optnone", 7);
        var alwaysinline = LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        var noinline = LLVMGetEnumAttributeKindForName("noinline", 8);
        var cold = LLVMGetEnumAttributeKindForName("cold", 4);
        var minsize = LLVMGetEnumAttributeKindForName("minsize", 7);
        var optsize = LLVMGetEnumAttributeKindForName("optsize", 7);

        var callsToInline = new List<LLVMValueRef>();
        var inlinedInto = new HashSet<LLVMValueRef>();
        for (var use = LLVMGetFirstUse(write); use != 0; use = LLVMGetNextUse(use))
        {
            var call = LLVMGetUser(use);
            if (LLVMIsAInstruction(call).IsNull
                || LLVMGetInstructionOpcode(call) is not (LLVMOpcode.Call or LLVMOpcode.Invoke)
                || LLVMGetCalledValue(call).Handle != write.Handle
                || LLVMGetNumArgOperands(call) != 2) continue;
            var caller = LLVMGetBasicBlockParent(LLVMGetInstructionParent(call));
            if (caller.Handle == write.Handle) continue;
            if (LLVMGetEnumAttributeAtIndex(caller, FunctionAttributeIndex, optnone).Handle != 0
                || LLVMGetEnumAttributeAtIndex(caller, FunctionAttributeIndex, cold).Handle != 0
                || LLVMGetEnumAttributeAtIndex(caller, FunctionAttributeIndex, minsize).Handle != 0
                || LLVMGetEnumAttributeAtIndex(caller, FunctionAttributeIndex, optsize).Handle != 0)
                continue;
            callsToInline.Add(call);
            inlinedInto.Add(caller);
        }
        if (callsToInline.Count == 0) return;

        var alwaysInlineAttr = LLVMCreateEnumAttribute(context, alwaysinline, 0);
        foreach (var call in callsToInline)
            LLVMAddCallSiteAttribute(call, FunctionAttributeIndex, alwaysInlineAttr);

        var hadWriteNoinline = LLVMGetEnumAttributeAtIndex(write, FunctionAttributeIndex, noinline).Handle != 0;
        if (hadWriteNoinline) LLVMRemoveEnumAttributeAtIndex(write, FunctionAttributeIndex, noinline);

        var fenced = new List<(LLVMValueRef Fn, bool AddedNoinline, bool Fenced)>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || fn.Handle == write.Handle
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone).Handle != 0
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, alwaysinline).Handle != 0) continue;
            var addedNoinline = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline).Handle == 0;
            if (addedNoinline) LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, noinline, 0));
            var fence = !inlinedInto.Contains(fn);
            if (fence) LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, optnone, 0));
            fenced.Add((fn, addedNoinline, fence));
        }

        LlvmModule.RunPasses(module,
            "cgscc(inline),function(sroa,early-cse<memssa>,instcombine<no-verify-fixpoint>,simplifycfg,"
            + "loop-mssa(licm<allowspeculation>),gvn,dse,instcombine<no-verify-fixpoint>,simplifycfg)",
            target);

        foreach (var (fn, addedNoinline, fence) in fenced)
        {
            if (fence) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone);
            if (addedNoinline) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline);
        }
        var remainingWrite = NamedFunction(module, "csrt_gc_write");
        if (!remainingWrite.IsNull && hadWriteNoinline
            && LLVMGetEnumAttributeAtIndex(remainingWrite, FunctionAttributeIndex, noinline).Handle == 0)
            LLVMAddAttributeAtIndex(remainingWrite, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, noinline, 0));
    }

    private static void CleanupAllocaFunctions(LLVMModuleRef module, TargetMachine target, HashSet<LLVMValueRef> touched)
    {
        var context = LLVMGetModuleContext(module);
        var optnone = LLVMGetEnumAttributeKindForName("optnone", 7);
        var alwaysinline = LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        var noinline = LLVMGetEnumAttributeKindForName("noinline", 8);
        var fenced = new List<(LLVMValueRef Fn, bool AddedNoinline)>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || touched.Contains(fn)
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone).Handle != 0
                || LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, alwaysinline).Handle != 0) continue;
            var addedNoinline = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline).Handle == 0;
            if (addedNoinline) LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, noinline, 0));
            LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, optnone, 0));
            fenced.Add((fn, addedNoinline));
        }
        LlvmModule.RunPasses(module, "function(sroa,early-cse<memssa>,dse)", target);
        foreach (var (fn, addedNoinline) in fenced)
        {
            LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, optnone);
            if (addedNoinline) LLVMRemoveEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinline);
        }
    }

    private static (bool IsRoot, bool IsAlloca) ClassifyRootAddress(LLVMValueRef address, HashSet<IntPtr>? rootParams)
    {
        for (var depth = 0; depth <= HeapToStack.MaxEscapeDepth; depth++)
        {
            if (!LLVMIsAAllocaInst(address).IsNull) return (true, true);
            if (!LLVMIsAGlobalValue(address).IsNull) return (true, false);
            if (rootParams is not null && rootParams.Contains(address.Handle)) return (true, false);
            var peeled = ModuleCodeGen.PeelGepOrBitCast(address);
            if (peeled.IsNull) return (false, false);
            address = peeled;
        }
        return (false, false);
    }

    private static LLVMValueRef PeelPointer(LLVMValueRef address)
    {
        for (var depth = 0; depth <= HeapToStack.MaxEscapeDepth; depth++)
        {
            if (LLVMIsAInstruction(address).IsNull) return address;
            var op = LLVMGetInstructionOpcode(address);
            if (op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast)
            {
                address = LLVMGetOperand(address, 0);
                continue;
            }
            return address;
        }
        return address;
    }

    private static bool IsFreshSmallAllocation(LLVMValueRef value)
    {
        if (LLVMIsAInstruction(value).IsNull) return false;
        var op = LLVMGetInstructionOpcode(value);
        if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) return false;
        // gc.c emits /* csrt.fresh */ under --gc-nursery ONLY on small tl_cache slots (never large objects).
        if (op == LLVMOpcode.Call && IsMarker(value)) return true;
        var callee = LLVMIsAFunction(LLVMGetCalledValue(value));
        if (callee.IsNull) return false;
        var name = LLVMGetValueName(callee);
        if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        if (name is "csrt_alloc" or "csrt_alloc_noclear" or "csharpc.alloc.h2s")
        {
            if (LLVMGetNumArgOperands(value) < 2) return false;
            var sz = LLVMIsAConstantInt(LLVMGetOperand(value, 1));
            return !sz.IsNull && LLVMConstIntGetSExtValue(sz) is > 0 and <= (long)LargeLimit;
        }
        if (name == "csrt_new_array")
        {
            if (LLVMGetNumArgOperands(value) < 2) return false;
            var elem = LLVMIsAConstantInt(LLVMGetOperand(value, 0));
            var len = LLVMIsAConstantInt(LLVMGetOperand(value, 1));
            if (elem.IsNull || len.IsNull) return false;
            var e = LLVMConstIntGetSExtValue(elem);
            var l = LLVMConstIntGetSExtValue(len);
            return e >= 0 && l >= 0 && (l == 0 || (ulong)e <= (LargeLimit - 16) / (ulong)l);
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="dst"/> points inside a freshly allocated small object created on a
    /// unique-predecessor chain ending at <paramref name="call"/> with no intervening instruction
    /// that can trigger a GC collection (or refill tl_cache).
    /// </summary>
    private static bool IsFreshWithoutSafepoint(LLVMValueRef dst, LLVMValueRef call, Func<LLVMValueRef, Dictionary<IntPtr, LLVMBasicBlockRef>> getUniquePreds)
    {
        var alloc = PeelPointer(dst);
        if (!IsFreshSmallAllocation(alloc)) return false;
        var bb = LLVMGetInstructionParent(call);
        var fn = LLVMGetBasicBlockParent(bb);
        if (LLVMGetBasicBlockParent(LLVMGetInstructionParent(alloc)).Handle != fn.Handle) return false;

        var steps = 0;
        var cur = LLVMGetPreviousInstruction(call);
        for (var blocks = 0; blocks < 4; blocks++)
        {
            while (!cur.IsNull)
            {
                if (cur.Handle == alloc.Handle) return true;
                if (CanCollect(cur) || ++steps > 64) return false;
                cur = LLVMGetPreviousInstruction(cur);
            }
            var preds = getUniquePreds(fn);
            if (!preds.TryGetValue(bb.Handle, out var pred) || pred.Handle == bb.Handle) return false;
            var term = LLVMGetBasicBlockTerminator(pred);
            if (term.IsNull) return false;
            if (term.Handle == alloc.Handle) return true;
            if (LLVMGetInstructionOpcode(term) == LLVMOpcode.Invoke) return false;
            bb = pred;
            cur = LLVMGetPreviousInstruction(term);
        }
        return false;
    }

    private static bool CanCollect(LLVMValueRef inst)
    {
        var op = LLVMGetInstructionOpcode(inst);
        if (op == LLVMOpcode.Invoke) return true;
        if (op != LLVMOpcode.Call) return false;
        if (IsMarker(inst)) return false;
        var called = LLVMGetCalledValue(inst);
        if (!LLVMIsAInlineAsm(called).IsNull) return true;
        var callee = LLVMIsAFunction(called);
        if (callee.IsNull) return true;
        var name = LLVMGetValueName(callee);
        if (LLVMGetIntrinsicID(callee) != 0)
            return name.StartsWith("llvm.coro.", StringComparison.Ordinal)
                || name.StartsWith("llvm.gc", StringComparison.Ordinal)
                || name.StartsWith("llvm.experimental.", StringComparison.Ordinal);
        if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        return name is not ("csrt_gc_write" or "csrt_gc_cards_dirty");
    }

    private static bool IsMarker(LLVMValueRef call)
    {
        var asm = LLVMIsAInlineAsm(LLVMGetCalledValue(call));
        if (asm.IsNull) return false;
        var text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(LLVMGetInlineAsmAsmString(asm, out var length), (int)length);
        return text == Marker;
    }

    private static void StripMarkersAndAttributes(LLVMModuleRef module)
    {
        var markers = new List<LLVMValueRef>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            for (uint i = 0, n = LLVMCountParams(fn); i < n; i++)
                if (LLVMGetStringAttributeAtIndex(fn, i + 1, "csrt.root", 9).Handle != 0)
                    LLVMRemoveStringAttributeAtIndex(fn, i + 1, "csrt.root", 9);
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Call && IsMarker(inst)) markers.Add(inst);
        }
        foreach (var marker in markers)
        {
            LLVMReplaceAllUsesWith(marker, LLVMGetOperand(marker, 0));
            LLVMInstructionEraseFromParent(marker);
        }
    }
}
