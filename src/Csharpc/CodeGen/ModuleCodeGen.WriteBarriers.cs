using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// The generational write barrier (--gc-nursery, docs/adr/0004-memory-management.md): one pass over the
/// finished module, so every store csharpc emits is covered whichever builder made it — the function
/// lowering, the module's thunks and wrappers, the IL front-end, the corelib. A barrier placed at each
/// emission site missed aggregate stores, memcpy/memmove of values that hold references (Span.CopyTo,
/// struct copies) and the builders that had no hook.
///
///   store ptr %v, %heap        -> csrt_gc_write(%heap, %v)            (dirty the card, then store)
///   store {..ptr..} %v, %heap  -> csrt_gc_cards_dirty(%heap, size); store
///   atomic/volatile ptr store, cmpxchg, atomicrmw of a ptr -> csrt_gc_cards_dirty(%heap, 8) first
///   llvm.memcpy/memmove(%heap, ...) -> csrt_gc_cards_dirty(%heap, n) first
///
/// Stores into allocas and globals are root writes (stacks and data segments are scanned by every
/// collection) and need none; so are stores of constants (null, method tables, literals). Runs before
/// any optimization, so an address is still visibly an alloca when it is one. Coroutine frames are the
/// exception the pass cannot see: CoroSplit turns allocas that live across a suspension into frame
/// fields later. The runtime remembers frames instead (csrt_gc_remember): minors scan them all.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private (LoweredFunction Write, LoweredFunction Dirty, bool PreserveMost) NurseryBarrierHelpers()
    {
        var preserveMost = UsePreserveMostForBarriers();
        var write = Runtime("csrt_gc_write", Llvm.Void, Llvm.Ptr, Llvm.Ptr);
        var dirty = Runtime("csrt_gc_cards_dirty", Llvm.Void, Llvm.Ptr, Llvm.I64);
        var nocaptureKind = LLVMGetEnumAttributeKindForName("nocapture", 9);
        foreach (var f in (LLVMValueRef[])[write.Fn, dirty.Fn])
        {
            Llvm.AddFunctionAttribute(f, "nounwind");
            if (preserveMost) LLVMSetFunctionCallConv(f, PreserveMostCallConv);
            // Parameter 0 (slot / start) is never captured; param 1 of csrt_gc_write is stored into *slot.
            if (LLVMGetEnumAttributeAtIndex(f, 1, nocaptureKind).Handle == 0)
                LLVMAddAttributeAtIndex(f, 1, LLVMCreateEnumAttribute(Llvm.Ref, nocaptureKind, 0));
        }
        return (write, dirty, preserveMost);
    }

    internal void EmitNurseryCardsDirty(IrBuilder b, LLVMValueRef address, LLVMValueRef bytes)
    {
        var (_, dirty, preserveMost) = NurseryBarrierHelpers();
        var call = b.Call(dirty.Type, dirty.Fn, [address, bytes]);
        if (preserveMost) LLVMSetInstructionCallConv(call, PreserveMostCallConv);
    }

    internal static byte ClassifyBarrierIntrinsic(LLVMValueRef callee, Dictionary<nint, byte> cache)
    {
        if (!cache.TryGetValue(callee.Handle, out var kind))
        {
            var name = LLVMGetValueName(callee);
            kind = name == "llvm.coro.end" ? (byte)2
                : name.StartsWith("llvm.memcpy", StringComparison.Ordinal) || name.StartsWith("llvm.memmove", StringComparison.Ordinal) ? (byte)1
                : (byte)0;
            cache[callee.Handle] = kind;
        }
        return kind;
    }

    public void InsertWriteBarriers()
    {
        var (write, dirty, preserveMost) = NurseryBarrierHelpers();
        var pointerSize = (long)Types.PointerSize;
        using var b = new IrBuilder(Llvm);
        var intrinsicKindCache = new Dictionary<nint, byte>();
        for (var fn = LLVMGetFirstFunction(Module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || fn.Handle == write.Fn.Handle || fn.Handle == dirty.Fn.Handle) continue;
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            {
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull;)
                {
                    var next = LLVMGetNextInstruction(inst);
                    switch (LLVMGetInstructionOpcode(inst))
                    {
                        case LLVMOpcode.Store:
                        {
                            var value = LLVMGetOperand(inst, 0);
                            var address = LLVMGetOperand(inst, 1);
                            var type = value.Type;
                            if (IsRootAddress(address)) break;
                            if (type.IsPointer)
                            {
                                if (LLVMIsConstant(value) != 0) break;
                                if (LLVMGetOrdering(inst) == LLVMAtomicOrdering.NotAtomic && LLVMGetVolatile(inst) == 0)
                                {
                                    Before(b, inst);
                                    EmitBarrierCall(b, inst, write, [address, value], preserveMost);
                                    LLVMInstructionEraseFromParent(inst);
                                }
                                else Dirty(b, dirty, inst, address, Llvm.ConstInt(Llvm.I64, pointerSize), preserveMost);
                            }
                            else if (HoldsPointer(type))
                                Dirty(b, dirty, inst, address, Llvm.ConstInt(Llvm.I64, (long)Types.Target.SizeOf(type)), preserveMost);
                            break;
                        }
                        case LLVMOpcode.AtomicCmpXchg:
                        {
                            var address = LLVMGetOperand(inst, 0);
                            var stored = LLVMGetOperand(inst, 2);
                            if (stored.Type.IsPointer && !IsRootAddress(address) && LLVMIsConstant(stored) == 0)
                                Dirty(b, dirty, inst, address, Llvm.ConstInt(Llvm.I64, pointerSize), preserveMost);
                            break;
                        }
                        case LLVMOpcode.AtomicRMW:
                        {
                            var address = LLVMGetOperand(inst, 0);
                            var stored = LLVMGetOperand(inst, 1);
                            if (stored.Type.IsPointer && !IsRootAddress(address) && LLVMIsConstant(stored) == 0)
                                Dirty(b, dirty, inst, address, Llvm.ConstInt(Llvm.I64, pointerSize), preserveMost);
                            break;
                        }
                        case LLVMOpcode.Call or LLVMOpcode.Invoke:
                        {
                            var callee = LLVMIsAFunction(LLVMGetCalledValue(inst));
                            if (callee.IsNull || LLVMGetIntrinsicID(callee) == 0) break;
                            if (ClassifyBarrierIntrinsic(callee, intrinsicKindCache) != 1) break;
                            var destination = LLVMGetOperand(inst, 0);
                            if (IsRootAddress(destination) || LLVMGetMetadata(inst, Facts.NoReferencesKind).Handle != 0) break;
                            var source = LLVMGetOperand(inst, 1);
                            for (var depth = 0; depth < 8; depth++)
                            {
                                var peeled = PeelGepOrBitCast(source);
                                if (peeled.IsNull) break;
                                source = peeled;
                            }
                            if (!LLVMIsAGlobalVariable(source).IsNull && LLVMIsGlobalConstant(source) != 0) break;
                            var length = LLVMGetOperand(inst, 2);
                            Before(b, inst);
                            if (length.Type.IntWidth != 64) length = b.Cast(LLVMOpcode.ZExt, length, Llvm.I64);
                            Dirty(b, dirty, inst, destination, length, preserveMost);
                            break;
                        }
                    }
                    inst = next;
                }
            }
        }
    }

    private static void Before(IrBuilder b, LLVMValueRef inst) => LLVMPositionBuilderBefore(b.Ref, inst);

    private static void Located(LLVMValueRef original, LLVMValueRef inserted)
    {
        var location = LLVMInstructionGetDebugLoc(original);
        if (location.Handle != 0) LLVMInstructionSetDebugLoc(inserted, location);
    }

    /// <summary>Dirty first: a collection between the two steps then still scans the old object.</summary>
    private static void Dirty(IrBuilder b, LoweredFunction dirty, LLVMValueRef inst, LLVMValueRef address, LLVMValueRef bytes, bool preserveMost)
    {
        Before(b, inst);
        EmitBarrierCall(b, inst, dirty, [address, bytes], preserveMost);
    }

    /// <summary>A struct, array or vector with a pointer somewhere inside (a reference, or a byref/pointer field).</summary>
    private static bool HoldsPointer(LLVMTypeRef type)
    {
        switch (type.Kind)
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

    /// <summary>
    /// Parameters guaranteed to point to stack memory (the receiver of a ref struct method, or a ref/in/out
    /// parameter of a ref struct type): ref structs cannot live on the GC heap or across coroutine suspensions,
    /// so stores through them are root writes and need no write barrier.
    /// </summary>
    private readonly HashSet<IntPtr> _rootParameters = [];

    private void MarkRootParam(LLVMValueRef fn, uint index)
    {
        _rootParameters.Add(fn.Param(index).Handle);
        if (GcNursery)
            LLVMAddAttributeAtIndex(fn, index + 1, LLVMCreateStringAttribute(Llvm.Ref, "csrt.root", 9, "", 0));
    }

    private void NoteRefStructRootParameters(Microsoft.CodeAnalysis.IMethodSymbol method, LLVMValueRef fn, TypeSubstitution? subst = null)
    {
        subst ??= TypeSubstitution.Identity;
        uint index = 0;
        if (IsNestedFunction(method)) index++;
        else if (HasThis(method))
        {
            if (method.ContainingType is { IsRefLikeType: true }) MarkRootParam(fn, index);
            index++;
        }
        else if (HasExtensionReceiver(method) && method.ContainingType.ExtensionParameter is { } receiver)
        {
            if (receiver.RefKind != Microsoft.CodeAnalysis.RefKind.None && subst.Apply(receiver.Type).IsRefLikeType)
                MarkRootParam(fn, index);
            index++;
        }
        foreach (var p in method.Parameters)
        {
            if (p.RefKind != Microsoft.CodeAnalysis.RefKind.None && subst.Apply(p.Type).IsRefLikeType)
                MarkRootParam(fn, index);
            index++;
        }
    }

    [System.Runtime.InteropServices.LibraryImport("LLVM")]
    private static partial LLVMValueRef LLVMIsAConstantExpr(LLVMValueRef value);

    [System.Runtime.InteropServices.LibraryImport("LLVM")]
    private static partial LLVMOpcode LLVMGetConstOpcode(LLVMValueRef constantVal);

    /// <summary>Peels one GEP or bitcast (instruction or ConstantExpr) from a pointer address, or returns null.</summary>
    internal static LLVMValueRef PeelGepOrBitCast(LLVMValueRef address)
    {
        if (!LLVMIsAInstruction(address).IsNull)
        {
            var op = LLVMGetInstructionOpcode(address);
            return op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast ? LLVMGetOperand(address, 0) : default;
        }
        if (!LLVMIsAConstantExpr(address).IsNull)
        {
            var op = LLVMGetConstOpcode(address);
            return op is LLVMOpcode.GetElementPtr or LLVMOpcode.BitCast ? LLVMGetOperand(address, 0) : default;
        }
        return default;
    }

    /// <summary>An alloca, global, or ref-struct parameter (or a GEP / bitcast of one): memory every collection scans as roots.</summary>
    internal bool IsRootAddress(LLVMValueRef address)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            if (!LLVMIsAAllocaInst(address).IsNull) return true;
            if (!LLVMIsAGlobalValue(address).IsNull) return true;
            if (_rootParameters.Contains(address.Handle)) return true;
            var peeled = PeelGepOrBitCast(address);
            if (peeled.IsNull) return false;
            address = peeled;
        }
        return false;
    }
}
