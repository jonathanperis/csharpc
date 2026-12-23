using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// The concurrent marker's write barrier (--gc-concurrent, docs/adr/0020-concurrent-marking.md): the same
/// pass over the finished module as the nursery's (ModuleCodeGen.WriteBarriers.cs), so it finds the same
/// stores, but each one costs a flag test while no cycle marks:
///
///   store ptr %v, %heap        -> csharpc.gc.barrier(%v); store         (log %v while marking)
///   store {..ptr..} / memcpy / memmove into the heap
///                              -> store/copy; csrt_gc_barrier_range(%heap, n) (after the copy)
///   atomics on pointers        -> csharpc.gc.barrier(%v); atomic
///
/// The two helpers are internal always-inline functions defined here: `if (csrt_gc_marking) call` with
/// the call out of line, so the optimizer leaves a load and a not-taken branch at each store. The flag
/// is read volatile: a loop that runs while a cycle starts must see it change, so the load may not be
/// hoisted out of the loop.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private LoweredFunction _barrierValue, _barrierValueCold, _barrierRange;

    public void InsertConcurrentBarriers()
    {
        var preserveMost = UsePreserveMostForBarriers();
        var (value, valueCold, range) = ConcurrentBarrierHelpers();
        var frameExit = Runtime("csrt_gc_frame_exit", Llvm.Void, Llvm.Ptr);
        Llvm.AddFunctionAttribute(frameExit.Fn, "nounwind");
        if (preserveMost) LLVMSetFunctionCallConv(frameExit.Fn, PreserveMostCallConv);
        using var b = new IrBuilder(Llvm);
        var intrinsicKindCache = new Dictionary<nint, byte>();
        for (var fn = LLVMGetFirstFunction(Module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || fn.Handle == value.Fn.Handle || fn.Handle == valueCold.Fn.Handle || fn.Handle == range.Fn.Handle) continue;
            // Cold and size-optimized functions (static constructors, exceptions, throw helpers, SR,
            // [OptimizeForSize] corelib types) call the out-of-line preserve_most helper (5-8 B)
            // instead of inlining the 24 B flag test + cold branch + log call at every store.
            var useColdValue = Wasm.Ir.HasEnumAttribute(fn, "cold")
                || Wasm.Ir.HasEnumAttribute(fn, "minsize")
                || Wasm.Ir.HasEnumAttribute(fn, "optsize");
            var valBarrier = useColdValue ? valueCold : value;
            var valPreserveMost = useColdValue && preserveMost;
            // Coroutine first runs enter t->running[] inside csrt_coro_alloc*; exit inside the ramp
            // right after llvm.coro.end (CoroSplit strips everything after coro.end from .resume/.destroy),
            // covering direct, virtual, interface, delegate, recursive, Invoke, ValueTask<T>, and iterator calls.
            var coroFrame = Wasm.Ir.HasEnumAttribute(fn, "presplitcoroutine") ? FindCoroutineEnteredFrame(b, fn) : default;
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull;)
                {
                    var next = LLVMGetNextInstruction(inst);
                    switch (LLVMGetInstructionOpcode(inst))
                    {
                        case LLVMOpcode.Store:
                        {
                            var stored = LLVMGetOperand(inst, 0);
                            var address = LLVMGetOperand(inst, 1);
                            if (IsRootAddress(address)) break;
                            var type = stored.Type;
                            if (type.IsPointer)
                            {
                                if (LLVMIsConstant(stored) != 0) break;
                                Before(b, inst);
                                EmitBarrierCall(b, inst, valBarrier, [stored], valPreserveMost);
                            }
                            else if (HoldsPointer(type))
                            {
                                // A small aggregate (a span, a struct with a few references): a value barrier per
                                // reference it holds. The range barrier would pass the address to a call, and a
                                // store into a local once inlined (an `out` span) could no longer be promoted to
                                // registers (SROA): strbuild's IndexOf loop ran +60 % instructions.
                                var leaves = new List<uint[]>();
                                if (PointerLeaves(type, [], leaves))
                                {
                                    Before(b, inst);
                                    foreach (var path in leaves)
                                    {
                                        var field = stored;
                                        foreach (var index in path) field = b.ExtractValue(field, index);
                                        if (LLVMIsConstant(field) == 0) EmitBarrierCall(b, inst, valBarrier, [field], valPreserveMost);
                                    }
                                }
                                else
                                {
                                    // Range barrier must run after the store so the marker scans the newly written references.
                                    After(b, inst);
                                    EmitBarrierCall(b, inst, range, [address, Llvm.ConstInt(Llvm.I64, (long)Types.Target.SizeOf(type))], preserveMost);
                                }
                            }
                            break;
                        }
                        case LLVMOpcode.AtomicCmpXchg:
                        {
                            var address = LLVMGetOperand(inst, 0);
                            var stored = LLVMGetOperand(inst, 2);
                            if (stored.Type.IsPointer && !IsRootAddress(address) && LLVMIsConstant(stored) == 0)
                            {
                                Before(b, inst);
                                EmitBarrierCall(b, inst, valBarrier, [stored], valPreserveMost);
                            }
                            break;
                        }
                        case LLVMOpcode.AtomicRMW:
                        {
                            var address = LLVMGetOperand(inst, 0);
                            var stored = LLVMGetOperand(inst, 1);
                            if (stored.Type.IsPointer && !IsRootAddress(address) && LLVMIsConstant(stored) == 0)
                            {
                                Before(b, inst);
                                EmitBarrierCall(b, inst, valBarrier, [stored], valPreserveMost);
                            }
                            break;
                        }
                        case LLVMOpcode.Call or LLVMOpcode.Invoke:
                        {
                            var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                            if (callee.IsNull || LLVMGetIntrinsicID(callee) == 0) break;
                            if (!intrinsicKindCache.TryGetValue(callee.Handle, out var kind))
                            {
                                var name = LLVMGetValueName(callee);
                                kind = name == "llvm.coro.end" ? (byte)2
                                    : name.StartsWith("llvm.memcpy", StringComparison.Ordinal) || name.StartsWith("llvm.memmove", StringComparison.Ordinal) ? (byte)1
                                    : (byte)0;
                                intrinsicKindCache[callee.Handle] = kind;
                            }
                            if (kind == 0) break;
                            if (!coroFrame.IsNull && kind == 2)
                            {
                                var unwind = LLVMIsAConstantInt(LLVMGetOperand(inst, 1));
                                if (!unwind.IsNull && LLVMConstIntGetZExtValue(unwind) == 0)
                                {
                                    After(b, inst);
                                    EmitBarrierCall(b, inst, frameExit, [coroFrame], preserveMost);
                                }
                                break;
                            }
                            if (kind != 1) break;
                            var destination = LLVMGetOperand(inst, 0);
                            if (IsRootAddress(destination) || LLVMGetMetadata(inst, Facts.NoReferencesKind).Handle != 0) break;
                            // A copy out of constant data (InitializeArray's RVA blob, a struct literal) stores no
                            // heap object: those exist only at run time. Its barrier, inside a lazy initialization
                            // in a loop, kept LLVM from hoisting the loop's loads (strbuild's IndexOf: +60 %).
                            var source = LLVMGetOperand(inst, 1);
                            for (var depth = 0; depth < 8; depth++)
                            {
                                var peeled = PeelGepOrBitCast(source);
                                if (peeled.IsNull) break;
                                source = peeled;
                            }
                            if (!LLVMIsAGlobalVariable(source).IsNull && LLVMIsGlobalConstant(source) != 0) break;
                            var length = LLVMGetOperand(inst, 2);
                            // Range barrier must run after memcpy/memmove so the marker scans the copied references.
                            After(b, inst);
                            if (length.Type.IntWidth != 64) length = b.Cast(LLVMOpcode.ZExt, length, Llvm.I64);
                            EmitBarrierCall(b, inst, range, [destination, length], preserveMost);
                            break;
                        }
                    }
                    inst = next;
                }
            }
        }
    }

    private static void EmitBarrierCall(IrBuilder b, LLVMValueRef inst, LoweredFunction helper, LLVMValueRef[] args, bool preserveMost)
    {
        var call = b.Call(helper.Type, helper.Fn, args);
        if (preserveMost) LLVMSetInstructionCallConv(call, PreserveMostCallConv);
        Located(inst, call);
    }

    /// <summary>The paths of the references in an aggregate, false when there are more than 8 or a vector holds some.</summary>
    private static bool PointerLeaves(LLVMTypeRef type, List<uint> path, List<uint[]> leaves)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Pointer:
                if (leaves.Count == 8) return false;
                leaves.Add([.. path]);
                return true;
            case LLVMTypeKind.Struct:
                for (uint i = 0, n = LLVMCountStructElementTypes(type); i < n; i++)
                {
                    path.Add(i);
                    var ok = PointerLeaves(LLVMStructGetTypeAtIndex(type, i), path, leaves);
                    path.RemoveAt(path.Count - 1);
                    if (!ok) return false;
                }
                return true;
            case LLVMTypeKind.Array:
            {
                var element = LLVMGetElementType(type);
                if (!HoldsPointer(element)) return true;
                var length = LLVMGetArrayLength2(type);
                if (length > 8) return false;
                for (uint i = 0; i < length; i++)
                {
                    path.Add(i);
                    var ok = PointerLeaves(element, path, leaves);
                    path.RemoveAt(path.Count - 1);
                    if (!ok) return false;
                }
                return true;
            }
            case LLVMTypeKind.Vector:
                return !HoldsPointer(type);
            default:
                return true;
        }
    }

    /// <summary>Positions the builder immediately after <paramref name="inst"/> (for Invoke: after PHIs in its normal destination).</summary>
    private static void After(IrBuilder b, LLVMValueRef inst)
    {
        if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Invoke)
        {
            var normal = LLVMGetNormalDest(inst);
            var first = LLVMGetFirstInstruction(normal);
            while (!first.IsNull && LLVMGetInstructionOpcode(first) == LLVMOpcode.PHI) first = LLVMGetNextInstruction(first);
            if (first.IsNull) LLVMPositionBuilderAtEnd(b.Ref, normal);
            else LLVMPositionBuilderBefore(b.Ref, first);
            return;
        }
        var next = LLVMGetNextInstruction(inst);
        if (!next.IsNull) LLVMPositionBuilderBefore(b.Ref, next);
        else LLVMPositionBuilderAtEnd(b.Ref, LLVMGetInstructionParent(inst));
    }

    /// <summary>
    /// The pointer that csrt_coro_alloc* passed to csrt_gc_frame_enter in this presplitcoroutine:
    /// the csrt_Task* loaded from taskSlot for csrt_coro_alloc_task, or the frame pointer (+16)
    /// returned by csrt_coro_alloc for iterators (within the 64-byte match window in gc.c).
    /// </summary>
    private LLVMValueRef FindCoroutineEnteredFrame(IrBuilder b, LLVMValueRef fn)
    {
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
        {
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
            {
                if (LLVMGetInstructionOpcode(inst) is not (LLVMOpcode.Call or LLVMOpcode.Invoke)) continue;
                var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                if (callee.IsNull) continue;
                var name = LLVMGetValueName(callee);
                if (name == "csrt_coro_alloc_task")
                {
                    var taskSlot = LLVMGetOperand(inst, 2);
                    // BeginCoroutine immediately loads `task` from `taskSlot`; reuse that SSA load so
                    // `taskSlot` stays local to the entry block and can be promoted by SROA.
                    var after = LLVMGetNextInstruction(inst);
                    if (!after.IsNull && LLVMGetInstructionOpcode(after) == LLVMOpcode.Load
                        && LLVMGetOperand(after, 0).Handle == taskSlot.Handle && after.Type.IsPointer)
                        return after;
                    After(b, inst);
                    return b.Load(Llvm.Ptr, taskSlot, "coro.task");
                }
                if (name == "csrt_coro_alloc")
                    return inst;
            }
        }
        return default;
    }

    /// <summary>The inline helper for an atomic reference store lowered as an integer (Interlocked on references).</summary>
    internal void EmitConcurrentBarrier(IrBuilder b, LLVMValueRef value)
    {
        var (helper, _, _) = ConcurrentBarrierHelpers();
        b.Call(helper.Type, helper.Fn, [value]);
    }

    private const uint PreserveMostCallConv = 14; // LLVMPreserveMostCallConv

    private bool UsePreserveMostForBarriers() =>
        Types.Target.IsAArch64 || Types.Target.Triple.StartsWith("x86_64", StringComparison.Ordinal);

    private (LoweredFunction Value, LoweredFunction ValueCold, LoweredFunction Range) ConcurrentBarrierHelpers()
    {
        if (!_barrierValue.Fn.IsNull) return (_barrierValue, _barrierValueCold, _barrierRange);
        var flag = LLVMGetNamedGlobal(Module.Ref, "csrt_gc_marking");
        if (flag.IsNull) flag = Module.AddGlobal("csrt_gc_marking", Llvm.I8);
        var preserveMost = UsePreserveMostForBarriers();
        var log = Runtime("csrt_gc_log", Llvm.Void, Llvm.Ptr);
        var logRange = Runtime("csrt_gc_log_range", Llvm.Void, Llvm.Ptr, Llvm.I64);
        var barrier = Runtime("csrt_gc_barrier", Llvm.Void, Llvm.Ptr);
        var barrierRange = Runtime("csrt_gc_barrier_range", Llvm.Void, Llvm.Ptr, Llvm.I64);
        foreach (var slow in (LLVMValueRef[])[log.Fn, logRange.Fn])
        {
            Llvm.AddFunctionAttribute(slow, "cold");
            Llvm.AddFunctionAttribute(slow, "nounwind");
            if (preserveMost) LLVMSetFunctionCallConv(slow, PreserveMostCallConv);
        }
        foreach (var ool in (LLVMValueRef[])[barrier.Fn, barrierRange.Fn])
        {
            Llvm.AddFunctionAttribute(ool, "nounwind");
            if (preserveMost) LLVMSetFunctionCallConv(ool, PreserveMostCallConv);
        }
        _barrierValue = BarrierHelper("csharpc.gc.barrier", flag, log, [Llvm.Ptr], preserveMost);
        _barrierValueCold = barrier;
        _barrierRange = barrierRange;
        return (_barrierValue, _barrierValueCold, _barrierRange);
    }

    private LoweredFunction BarrierHelper(string name, LLVMValueRef flag, LoweredFunction slow, LLVMTypeRef[] parameters, bool preserveMost)
    {
        var type = Llvm.FunctionType(Llvm.Void, parameters);
        var fn = Module.AddFunction(name, type);
        LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "alwaysinline");
        Llvm.AddFunctionAttribute(fn, "nounwind");
        using var b = new IrBuilder(Llvm);
        var entry = b.AppendBlock(fn, "entry");
        var call = b.AppendBlock(fn, "marking");
        var done = b.AppendBlock(fn, "done");
        b.PositionAtEnd(entry);
        var marking = b.Load(Llvm.I8, flag, "marking");
        LLVMSetVolatile(marking, 1);
        b.CondBr(b.ICmp(LLVMIntPredicate.NE, marking, Llvm.ConstInt(Llvm.I8, 0)), call, done);
        b.PositionAtEnd(call);
        var args = Enumerable.Range(0, parameters.Length).Select(i => fn.Param((uint)i)).ToArray();
        var slowCall = b.Call(slow.Type, slow.Fn, args);
        if (preserveMost) LLVMSetInstructionCallConv(slowCall, PreserveMostCallConv);
        b.Br(done);
        b.PositionAtEnd(done);
        b.RetVoid();
        return new LoweredFunction(fn, type);
    }
}
