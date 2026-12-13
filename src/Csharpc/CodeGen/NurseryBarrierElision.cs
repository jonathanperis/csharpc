using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// --gc-nursery, after the optimizer and HeapToStack: drops generational write barriers that
/// optimization proved redundant:
///   * stores of constants (null, literals, globals) exposed by inlining or SCCP,
///   * stores into root addresses (allocas from inlined out/ref structs or HeapToStack, globals),
///   * stores into freshly allocated objects with no intervening GC safepoint (still young, or in
///     a pre-dirtied old cache word / dirty large object).
///
/// csrt_gc_write calls are replaced with plain stores; csrt_gc_cards_dirty calls on roots or fresh
/// allocations are erased. Functions where an alloca barrier was removed get a targeted SROA/DSE
/// cleanup pass so promoted locals and stack-allocated objects fold into registers.
/// </summary>
public static class NurseryBarrierElision
{
    private static readonly HashSet<string> s_allocators =
        ["csrt_alloc", "csrt_alloc_noclear", "csrt_new_array", "csrt_new_array_primitive",
         "csrt_new_array_primitive_noclear", "csrt_string_alloc_checked", "csrt_string_alloc_zeroed",
         "csharpc.alloc.h2s"];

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
                var (isRoot, isAlloca) = ClassifyRootAddress(dst);
                if (isRoot || LLVMIsConstant(val) != 0 || IsFreshWithoutSafepoint(dst, call, UniquePreds))
                {
                    writeToReplace.Add(call);
                    if (isAlloca) allocaTouched.Add(LLVMGetBasicBlockParent(LLVMGetInstructionParent(call)));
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
                var (isRoot, isAlloca) = ClassifyRootAddress(dst);
                if (isRoot || IsFreshWithoutSafepoint(dst, call, UniquePreds))
                {
                    dirtyToErase.Add(call);
                    if (isAlloca) allocaTouched.Add(LLVMGetBasicBlockParent(LLVMGetInstructionParent(call)));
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
        StripMarkers(module);

        if (allocaTouched.Count > 0)
            CleanupAllocaFunctions(module, target, allocaTouched);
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

    private static (bool IsRoot, bool IsAlloca) ClassifyRootAddress(LLVMValueRef address)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            if (!LLVMIsAAllocaInst(address).IsNull) return (true, true);
            if (!LLVMIsAGlobalValue(address).IsNull) return (true, false);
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

    private static bool IsFreshAllocation(LLVMValueRef value)
    {
        if (LLVMIsAInstruction(value).IsNull) return false;
        var op = LLVMGetInstructionOpcode(value);
        if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) return false;
        if (op == LLVMOpcode.Call && IsMarker(value)) return true;
        var callee = LLVMIsAFunction(LLVMGetCalledValue(value));
        if (callee.IsNull) return false;
        var name = LLVMGetValueName(callee);
        if (name.StartsWith("__csp_", StringComparison.Ordinal)) name = name[6..];
        return s_allocators.Contains(name);
    }

    /// <summary>
    /// True when <paramref name="dst"/> points inside a freshly allocated object created on a
    /// unique-predecessor chain ending at <paramref name="call"/> with no intervening instruction
    /// that can trigger a GC collection.
    /// </summary>
    private static bool IsFreshWithoutSafepoint(LLVMValueRef dst, LLVMValueRef call, Func<LLVMValueRef, Dictionary<IntPtr, LLVMBasicBlockRef>> getUniquePreds)
    {
        var alloc = PeelPointer(dst);
        if (!IsFreshAllocation(alloc)) return false;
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

    private static void StripMarkers(LLVMModuleRef module)
    {
        var markers = new List<LLVMValueRef>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Call && IsMarker(inst)) markers.Add(inst);
        foreach (var marker in markers)
        {
            LLVMReplaceAllUsesWith(marker, LLVMGetOperand(marker, 0));
            LLVMInstructionEraseFromParent(marker);
        }
    }
}
