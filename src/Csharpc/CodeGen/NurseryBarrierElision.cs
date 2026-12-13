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
    private const ulong LargeLimit = 8208;

    private const string Marker = "/* csrt.fresh */";
    private const uint PreserveMostCallConv = 14; // LLVMPreserveMostCallConv

    private static LLVMValueRef NamedFunction(LLVMModuleRef module, string name)
    {
        var fn = LLVMGetNamedFunction(module, name);
        return !fn.IsNull ? fn : LLVMGetNamedFunction(module, "__csp_" + name);
    }

    public static void Run(LLVMModuleRef module, TargetMachine target, bool insertDeferredStores = false)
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

        if (allocaTouched.Count > 0)
        {
            CleanupAllocaFunctions(module, target, allocaTouched);
            predCache.Clear();
        }

        if (insertDeferredStores)
            InsertDeferredStores(module, target, RootParamsOf, UniquePreds);

        StripMarkersAndAttributes(module);
    }

    /// <summary>
    /// Inserts write barriers for pointer stores, atomics, pointer-bearing vector/aggregate stores, and
    /// optimizer-synthesized memcpy/memmove calls that were left as plain instructions during -O1+ so
    /// LLVM's inliner, SROA, GVN, DSE, LICM, and HeapToStack could optimize them freely.
    /// </summary>
    private static void InsertDeferredStores(
        LLVMModuleRef module,
        TargetMachine target,
        Func<LLVMValueRef, HashSet<IntPtr>?> getRootParams,
        Func<LLVMValueRef, Dictionary<IntPtr, LLVMBasicBlockRef>> getUniquePreds)
    {
        var context = LLVMGetModuleContext(module);
        var noRefKind = LLVMGetMDKindIDInContext(context, "csharpc.noref", 13);
        var ptrType = LLVMPointerTypeInContext(context, 0);
        var i64Type = LLVMInt64TypeInContext(context);
        var voidType = LLVMVoidTypeInContext(context);
        var ptrSize = target.SizeOf(ptrType);
        var preserveMost = target.IsAArch64 || target.Triple.StartsWith("x86_64", StringComparison.Ordinal);

        var writeFn = NamedFunction(module, "csrt_gc_write");
        var dirtyFn = NamedFunction(module, "csrt_gc_cards_dirty");
        var writeType = writeFn.IsNull ? default : LLVMGlobalGetValueType(writeFn);
        var dirtyType = dirtyFn.IsNull ? default : LLVMGlobalGetValueType(dirtyFn);
        var writeCC = writeFn.IsNull ? 0u : LLVMGetFunctionCallConv(writeFn);
        var dirtyCC = dirtyFn.IsNull ? 0u : LLVMGetFunctionCallConv(dirtyFn);

        void EnsureWrite()
        {
            if (!writeFn.IsNull) return;
            writeType = LLVMFunctionType(voidType, [ptrType, ptrType], 2, 0);
            writeFn = LLVMAddFunction(module, "csrt_gc_write", writeType);
            ApplyHelperAttributes(context, writeFn, preserveMost);
            writeCC = LLVMGetFunctionCallConv(writeFn);
        }

        void EnsureDirty()
        {
            if (!dirtyFn.IsNull) return;
            dirtyType = LLVMFunctionType(voidType, [ptrType, i64Type], 2, 0);
            dirtyFn = LLVMAddFunction(module, "csrt_gc_cards_dirty", dirtyType);
            ApplyHelperAttributes(context, dirtyFn, preserveMost);
            dirtyCC = LLVMGetFunctionCallConv(dirtyFn);
        }

        var b = LLVMCreateBuilderInContext(context);
        try
        {
            void EmitDirty(LLVMValueRef inst, LLVMValueRef dst, LLVMValueRef bytes)
            {
                EnsureDirty();
                LLVMPositionBuilderBefore(b, inst);
                var call = LLVMBuildCall2(b, dirtyType, dirtyFn, [dst, bytes], 2, "");
                if (dirtyCC != 0) LLVMSetInstructionCallConv(call, dirtyCC);
                var loc = LLVMInstructionGetDebugLoc(inst);
                if (loc.Handle != 0) LLVMInstructionSetDebugLoc(call, loc);
            }

            for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            {
                if (LLVMIsDeclaration(fn) != 0) continue;
                if (fn.Handle == writeFn.Handle || fn.Handle == dirtyFn.Handle) continue;
                if (LLVMGetStringAttributeAtIndex(fn, FunctionAttributeIndex, "csrt.runtime", 12).Handle != 0) continue;
                var rootParams = getRootParams(fn);
                for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                {
                    for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull;)
                    {
                        var next = LLVMGetNextInstruction(inst);
                        switch (LLVMGetInstructionOpcode(inst))
                        {
                            case LLVMOpcode.Store:
                            {
                                var val = LLVMGetOperand(inst, 0);
                                var dst = LLVMGetOperand(inst, 1);
                                if (LLVMIsConstant(val) != 0 || ClassifyRootAddress(dst, rootParams).IsRoot) break;
                                var ty = LLVMTypeOf(val);
                                if (LLVMGetTypeKind(ty) == LLVMTypeKind.Pointer)
                                {
                                    if (IsFreshWithoutSafepoint(dst, inst, getUniquePreds)
                                        || HasCoveringDirtyBefore(inst, dirtyFn, dst, default, ptrSize)) break;
                                    if (LLVMGetOrdering(inst) == LLVMAtomicOrdering.NotAtomic && LLVMGetVolatile(inst) == 0)
                                    {
                                        EnsureWrite();
                                        LLVMPositionBuilderBefore(b, inst);
                                        var call = LLVMBuildCall2(b, writeType, writeFn, [dst, val], 2, "");
                                        if (writeCC != 0) LLVMSetInstructionCallConv(call, writeCC);
                                        var loc = LLVMInstructionGetDebugLoc(inst);
                                        if (loc.Handle != 0) LLVMInstructionSetDebugLoc(call, loc);
                                        LLVMInstructionEraseFromParent(inst);
                                    }
                                    else
                                    {
                                        EmitDirty(inst, dst, LLVMConstInt(i64Type, ptrSize, 0));
                                    }
                                }
                                else if (HoldsPointer(ty))
                                {
                                    var bytes = target.SizeOf(ty);
                                    if (bytes > 0 && !IsFreshWithoutSafepoint(dst, inst, getUniquePreds)
                                        && !HasCoveringDirtyBefore(inst, dirtyFn, dst, default, bytes))
                                        EmitDirty(inst, dst, LLVMConstInt(i64Type, bytes, 0));
                                }
                                break;
                            }
                            case LLVMOpcode.AtomicCmpXchg:
                            {
                                var dst = LLVMGetOperand(inst, 0);
                                var stored = LLVMGetOperand(inst, 2);
                                if (LLVMGetTypeKind(LLVMTypeOf(stored)) == LLVMTypeKind.Pointer
                                    && LLVMIsConstant(stored) == 0
                                    && !ClassifyRootAddress(dst, rootParams).IsRoot
                                    && !IsFreshWithoutSafepoint(dst, inst, getUniquePreds)
                                    && !HasCoveringDirtyBefore(inst, dirtyFn, dst, default, ptrSize))
                                    EmitDirty(inst, dst, LLVMConstInt(i64Type, ptrSize, 0));
                                break;
                            }
                            case LLVMOpcode.AtomicRMW:
                            {
                                var dst = LLVMGetOperand(inst, 0);
                                var stored = LLVMGetOperand(inst, 1);
                                if (LLVMGetTypeKind(LLVMTypeOf(stored)) == LLVMTypeKind.Pointer
                                    && LLVMIsConstant(stored) == 0
                                    && !ClassifyRootAddress(dst, rootParams).IsRoot
                                    && !IsFreshWithoutSafepoint(dst, inst, getUniquePreds)
                                    && !HasCoveringDirtyBefore(inst, dirtyFn, dst, default, ptrSize))
                                    EmitDirty(inst, dst, LLVMConstInt(i64Type, ptrSize, 0));
                                break;
                            }
                            case LLVMOpcode.Call or LLVMOpcode.Invoke:
                            {
                                var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                                if (callee.IsNull || LLVMGetIntrinsicID(callee) == 0) break;
                                var name = LLVMGetValueName(callee);
                                if (!name.StartsWith("llvm.memcpy", StringComparison.Ordinal) && !name.StartsWith("llvm.memmove", StringComparison.Ordinal)) break;
                                var dst = LLVMGetOperand(inst, 0);
                                if (ClassifyRootAddress(dst, rootParams).IsRoot || LLVMGetMetadata(inst, noRefKind).Handle != 0) break;
                                var src = LLVMGetOperand(inst, 1);
                                if (!LLVMIsAGlobalVariable(src).IsNull && LLVMIsGlobalConstant(src) != 0) break;
                                if (IsFreshWithoutSafepoint(dst, inst, getUniquePreds)) break;
                                var len = LLVMGetOperand(inst, 2);
                                var constBytes = !LLVMIsAConstantInt(len).IsNull ? LLVMConstIntGetZExtValue(len) : 0UL;
                                if (HasCoveringDirtyBefore(inst, dirtyFn, dst, len, constBytes)) break;
                                LLVMPositionBuilderBefore(b, inst);
                                if (LLVMGetIntTypeWidth(LLVMTypeOf(len)) != 64)
                                    len = LLVMBuildCast(b, LLVMOpcode.ZExt, len, i64Type, "");
                                EmitDirty(inst, dst, len);
                                break;
                            }
                        }
                        inst = next;
                    }
                }
            }
        }
        finally { LLVMDisposeBuilder(b); }
    }

    private static void ApplyHelperAttributes(LLVMContextRef context, LLVMValueRef fn, bool preserveMost)
    {
        var nounwind = LLVMGetEnumAttributeKindForName("nounwind", 8);
        LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, LLVMCreateEnumAttribute(context, nounwind, 0));
        var nocapture = LLVMGetEnumAttributeKindForName("nocapture", 9);
        LLVMAddAttributeAtIndex(fn, 1, LLVMCreateEnumAttribute(context, nocapture, 0));
        if (preserveMost) LLVMSetFunctionCallConv(fn, PreserveMostCallConv);
    }

    private static bool HasCoveringDirtyBefore(LLVMValueRef inst, LLVMValueRef dirtyFn, LLVMValueRef dst, LLVMValueRef lenVal, ulong neededBytes)
    {
        if (dirtyFn.IsNull) return false;
        var cur = LLVMGetPreviousInstruction(inst);
        for (var steps = 0; !cur.IsNull && steps < 16; steps++, cur = LLVMGetPreviousInstruction(cur))
        {
            if (LLVMGetInstructionOpcode(cur) == LLVMOpcode.Call
                && LLVMGetCalledValue(cur).Handle == dirtyFn.Handle
                && LLVMGetNumArgOperands(cur) == 2
                && LLVMGetOperand(cur, 0).Handle == dst.Handle)
            {
                var prevLen = LLVMGetOperand(cur, 1);
                if (!lenVal.IsNull && prevLen.Handle == lenVal.Handle) return true;
                if (!lenVal.IsNull && !LLVMIsAInstruction(prevLen).IsNull
                    && LLVMGetInstructionOpcode(prevLen) == LLVMOpcode.ZExt
                    && LLVMGetOperand(prevLen, 0).Handle == lenVal.Handle) return true;
                if (neededBytes > 0 && !LLVMIsAConstantInt(prevLen).IsNull
                    && LLVMConstIntGetZExtValue(prevLen) >= neededBytes) return true;
            }
            if (CanCollect(cur)) return false;
        }
        return false;
    }

    private static bool HoldsPointer(LLVMTypeRef type)
    {
        switch (LLVMGetTypeKind(type))
        {
            case LLVMTypeKind.Pointer: return true;
            case LLVMTypeKind.Struct:
                for (uint i = 0, n = LLVMCountStructElementTypes(type); i < n; i++)
                    if (HoldsPointer(LLVMStructGetTypeAtIndex(type, i))) return true;
                return false;
            case LLVMTypeKind.Array:
            case LLVMTypeKind.Vector:
                return HoldsPointer(LLVMGetElementType(type));
            default: return false;
        }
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
        for (var depth = 0; depth < 8; depth++)
        {
            if (!LLVMIsAAllocaInst(address).IsNull) return (true, true);
            if (!LLVMIsAGlobalValue(address).IsNull) return (true, false);
            if (rootParams is not null && rootParams.Contains(address.Handle)) return (true, false);
            if (LLVMIsAInstruction(address).IsNull) return (false, false);
            var op = LLVMGetInstructionOpcode(address);
            if (op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast)
            {
                address = LLVMGetOperand(address, 0);
                continue;
            }
            return (false, false);
        }
        return (false, false);
    }

    private static LLVMValueRef PeelPointer(LLVMValueRef address)
    {
        for (var depth = 0; depth < 8; depth++)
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
            if (LLVMGetStringAttributeAtIndex(fn, FunctionAttributeIndex, "csrt.runtime", 12).Handle != 0)
                LLVMRemoveStringAttributeAtIndex(fn, FunctionAttributeIndex, "csrt.runtime", 12);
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
