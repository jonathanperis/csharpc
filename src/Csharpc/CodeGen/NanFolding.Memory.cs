using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

public static partial class NanFolding
{
    /// <summary>
    /// A float read back from a local that the program filled with integer bits (#551): <c>*(float*)&amp;i</c>,
    /// <c>Unsafe.As&lt;int, float&gt;(ref i)</c>, <c>Unsafe.ReadUnaligned&lt;float&gt;</c> of an int local, an explicit-layout union, a
    /// <c>stackalloc int[] { … }</c> read through a <c>float*</c>, a float local written through an <c>int*</c>. RyuJIT turns such a
    /// reinterpretation of a local whose address goes nowhere else into a bit cast of the value stored (local morph, then value
    /// numbering), so a constant stored there reaches it as a float constant, which RyuJIT holds as a double: NativeAOT prints the
    /// signaling NaN quieted. csharpc decides the same thing itself, before the optimizer and at every optimization level, so that
    /// what LLVM happens to fold on one target doesn't change the bits.
    /// </summary>
    /// <remarks>
    /// The float load is replaced when its four bytes are the whole of one earlier i32 store to the same local (through a chain of
    /// copies), found walking back through its block and single predecessors, and the local's address is only read, written, offset
    /// by constants, held in another such local, or round-tripped through an integer (the IL front-end's conv.u): a store of a signaling-NaN constant becomes the quieted constant; a store of a
    /// parameter (a helper's <c>*(float*)&amp;i</c>) becomes the bit cast <see cref="Guard"/> quiets once inlining makes it a
    /// constant (<paramref name="forwardParameters"/>, when optimizing). What NativeAOT keeps stays as it is: a local whose address
    /// goes into a span or a call (address-exposed under RyuJIT too), a float read out of a wider store (the low half of a long), a
    /// float read through pointer arithmetic into a struct (<see cref="FieldsOnly"/>), and a float read only to be reinterpreted
    /// back (SingleToInt32Bits(*(float*)&amp;i)). Every other float load is untouched.
    /// </remarks>
    public static int ForwardLocalStores(LLVMModuleRef module, LLVMTargetDataRef layout, bool forwardParameters, IReadOnlySet<nint>? candidateFunctions = null)
    {
        if (candidateFunctions is { Count: 0 }) return 0;
        var count = 0;
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            if ((candidateFunctions is null || candidateFunctions.Contains(fn.Handle))
                && !LLVMGetFirstBasicBlock(fn).IsNull && HasCandidateStore(fn, forwardParameters))
                count += new LocalStores(fn, layout).Forward(forwardParameters && SeesCallersConstants(fn));
        return count;
    }

    /// <summary>
    /// Whether a constant argument can reach this function's parameters as RyuJIT sees them: by inlining. A [MethodImpl(NoInlining)]
    /// method's parameters are run-time values under RyuJIT even when every call passes the same constant, where LLVM's
    /// interprocedural constant propagation would hand it the constant (#551).
    /// </summary>
    private static bool SeesCallersConstants(LLVMValueRef fn) => !Csharpc.Wasm.Ir.HasEnumAttribute(fn, "noinline");

    private const string ReinterpretationKind = "csharpc.reinterpretation";

    /// <summary>
    /// Marks the zero-offset GEP of an address reinterpreted as another type (Unsafe.As, AsRef, AsPointer), which
    /// <see cref="ForwardLocalStores"/> tells apart from pointer arithmetic that happens to add 0 (Unsafe.Add(ref r, 0)) by this mark alone.
    /// </summary>
    public static LLVMValueRef MarkReinterpretation(LLVMValueRef gep)
    {
        if (!LLVMIsAInstruction(gep).IsNull)
        {
            var context = LLVMGetTypeContext(gep.Type);
            LLVMSetMetadata(gep, LLVMGetMDKindIDInContext(context, ReinterpretationKind, (uint)ReinterpretationKind.Length),
                LLVMMetadataAsValue(context, LLVMMDNodeInContext2(context, [], 0)));
        }
        return gep;
    }

    private static bool IsReinterpretation(LLVMValueRef gep) =>
        !LLVMGetMetadata(gep, LLVMGetMDKindIDInContext(LLVMGetTypeContext(gep.Type), ReinterpretationKind, (uint)ReinterpretationKind.Length)).IsNull;

    private static bool IsSignalingNaN(ulong bits) => IsNaN(bits, false) && (bits & QuietBit(false)) == 0;

    /// <summary>A store of a signaling-NaN i32 constant (or, forwarding parameters, of an i32 parameter): the only stores that matter.</summary>
    private static bool HasCandidateStore(LLVMValueRef fn, bool forwardParameters)
    {
        for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
            for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Store && LLVMGetOperand(inst, 0) is var value
                    && value.Type.Kind == LLVMTypeKind.Integer && LLVMGetIntTypeWidth(value.Type) == 32
                    && (!LLVMIsAConstantInt(value).IsNull ? IsSignalingNaN(LLVMConstIntGetZExtValue(value)) : forwardParameters && !LLVMIsAArgument(value).IsNull))
                    return true;
        return false;
    }

    private sealed class LocalStores(LLVMValueRef fn, LLVMTargetDataRef layout)
    {
        private const int MaxDepth = 8;
        private readonly Dictionary<nint, bool> _escapes = [];
        /// <summary>For each local that doesn't escape: the locals its address (or an address into it) is stored into.</summary>
        private readonly Dictionary<nint, HashSet<nint>> _holders = [];
        private Dictionary<nint, List<LLVMBasicBlockRef>>? _predecessors;

        public int Forward(bool forwardParameters)
        {
            var loads = new List<LLVMValueRef>();
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.Load && inst.Type.Kind == LLVMTypeKind.Float && LLVMGetVolatile(inst) == 0)
                        loads.Add(inst);
            if (loads.Count == 0) return 0;
            var count = 0;
            var context = LLVMGetModuleContext(LLVMGetGlobalParent(fn));
            var i32 = LLVMIntTypeInContext(context, 32);
            var builder = default(LLVMBuilderRef);
            try
            {
                foreach (var load in loads)
                {
                    if (OnlyReinterpretedBack(load) || Resolve(LLVMGetOperand(load, 0), 0) is not { } slot
                        || (slot.Arithmetic && FieldsOnly(slot.Root)))
                        continue;
                    var value = Stored(slot.Root, slot.Offset, load, 0);
                    // A copy: the value was itself read from another such local (int j = i).
                    for (var depth = 0; value is { } v && !LLVMIsAInstruction(v).IsNull && LLVMGetInstructionOpcode(v) == LLVMOpcode.Load
                        && LLVMGetVolatile(v) == 0 && depth < MaxDepth; depth++)
                    {
                        if (Resolve(LLVMGetOperand(v, 0), 0) is not { } from || Stored(from.Root, from.Offset, v, 0) is not { } earlier) break;
                        value = earlier;
                    }
                    if (value is not { } bits || bits.Type.Handle != i32.Handle) continue;
                    LLVMValueRef replacement;
                    if (!LLVMIsAConstantInt(bits).IsNull)
                    {
                        if (!IsSignalingNaN(LLVMConstIntGetZExtValue(bits))) continue;
                        replacement = QuietScalarFloat(LLVMConstBitCast(bits, load.Type));
                    }
                    else if (forwardParameters && !LLVMIsAArgument(bits).IsNull)
                    {
                        if (builder.Handle == 0) builder = LLVMCreateBuilderInContext(context);
                        LLVMPositionBuilderBefore(builder, load);
                        replacement = LLVMBuildCast(builder, LLVMOpcode.BitCast, bits, load.Type, "");
                    }
                    else continue;
                    LLVMReplaceAllUsesWith(load, replacement);
                    LLVMInstructionEraseFromParent(load);
                    count++;
                }
            }
            finally { if (builder.Handle != 0) LLVMDisposeBuilder(builder); }
            return count;
        }

        /// <summary>
        /// A struct local (not an explicit layout, which csharpc lays out as bytes), which RyuJIT promotes into its fields: a float
        /// read from it through pointer arithmetic (<c>(float*)&amp;pair + 1</c>, <c>p[1]</c>, <c>Unsafe.Add</c> even of 0,
        /// <c>AddByteOffset</c>) keeps its bits under NativeAOT, while one through a field's own address or Unsafe.As of the same
        /// local is quieted (measured on the PublishAot build, sample 1690). The read decides, not the local. Arithmetic into an
        /// explicit-layout struct, a scalar or a stackalloc block is folded and quieted.
        /// </summary>
        private static bool FieldsOnly(LLVMValueRef alloca)
        {
            var type = LLVMGetAllocatedType(alloca);
            if (type.Kind != LLVMTypeKind.Struct || LLVMCountStructElementTypes(type) == 0) return false;
            for (var i = 0u; i < LLVMCountStructElementTypes(type); i++)
                if (LLVMStructGetTypeAtIndex(type, i).Kind is LLVMTypeKind.Array or LLVMTypeKind.Vector) return false;
            return true;
        }

        /// <summary>
        /// Pointer arithmetic, even of 0 (Unsafe.Add(ref r, 0), exposed under RyuJIT too): a GEP that is neither a field access (a
        /// struct GEP whose first index is 0) nor a reinterpretation (<see cref="MarkReinterpretation"/>).
        /// </summary>

        private static bool IsArithmetic(LLVMValueRef gep) =>
            !(LLVMGetGEPSourceElementType(gep).Kind == LLVMTypeKind.Struct && LLVMGetOperand(gep, 1) is var first
                && !LLVMIsAConstantInt(first).IsNull && LLVMConstIntGetZExtValue(first) == 0)
            && !IsReinterpretation(gep);

        /// <summary>A float read only to be reinterpreted as an int again: RyuJIT reads the int, no float constant appears.</summary>
        private static bool OnlyReinterpretedBack(LLVMValueRef load)
        {
            var any = false;
            for (var use = LLVMGetFirstUse(load); use != 0; use = LLVMGetNextUse(use))
            {
                var user = LLVMGetUser(use);
                if (LLVMIsAInstruction(user).IsNull || LLVMGetInstructionOpcode(user) != LLVMOpcode.BitCast || user.Type.Kind != LLVMTypeKind.Integer)
                    return false;
                any = true;
            }
            return any;
        }

        /// <summary>
        /// The local and the constant byte offset a pointer addresses, when it addresses a local that doesn't escape, and whether
        /// pointer arithmetic took it there (<see cref="IsArithmetic"/>), also before it was held in another local.
        /// </summary>
        private (LLVMValueRef Root, long Offset, bool Arithmetic)? Resolve(LLVMValueRef pointer, int depth)
        {
            if (depth > MaxDepth || LLVMIsAInstruction(pointer).IsNull) return null;
            switch (LLVMGetInstructionOpcode(pointer))
            {
                case LLVMOpcode.Alloca:
                    return Escapes(pointer) ? null : (pointer, 0, false);
                case LLVMOpcode.GetElementPtr:
                    if (Resolve(LLVMGetOperand(pointer, 0), depth + 1) is not { } baseSlot || GepOffset(pointer) is not { } offset) return null;
                    return (baseSlot.Root, baseSlot.Offset + offset, baseSlot.Arithmetic || IsArithmetic(pointer));
                case LLVMOpcode.Load when LLVMGetVolatile(pointer) == 0:
                    // A pointer held in a local (int* p = &i; stackalloc assigned to a pointer local): the address last stored there.
                    if (Resolve(LLVMGetOperand(pointer, 0), depth + 1) is not { } holder || Stored(holder.Root, holder.Offset, pointer, depth + 1, pointer.Type) is not { } held)
                        return null;
                    return Resolve(held, depth + 1);
                case LLVMOpcode.IntToPtr when RoundTrip(pointer) is { } address:
                    return Resolve(address, depth + 1);
                default:
                    return null;
            }
        }

        /// <summary>The constant byte offset of a GEP whose indices are all constants.</summary>
        private long? GepOffset(LLVMValueRef gep)
        {
            var type = LLVMGetGEPSourceElementType(gep);
            var operands = LLVMGetNumOperands(gep);
            long offset = 0;
            for (var i = 1; i < operands; i++)
            {
                var index = LLVMGetOperand(gep, (uint)i);
                if (LLVMIsAConstantInt(index).IsNull) return null;
                var n = LLVMConstIntGetSExtValue(index);
                if (i == 1) { offset += n * (long)LLVMABISizeOfType(layout, type); continue; }
                switch (type.Kind)
                {
                    case LLVMTypeKind.Struct:
                        offset += (long)LLVMOffsetOfElement(layout, type, (uint)n);
                        type = LLVMStructGetTypeAtIndex(type, (uint)n);
                        break;
                    case LLVMTypeKind.Array or LLVMTypeKind.Vector:
                        type = LLVMGetElementType(type);
                        offset += n * (long)LLVMABISizeOfType(layout, type);
                        break;
                    default:
                        return null;
                }
            }
            return offset;
        }

        /// <summary>
        /// The value of the <paramref name="type"/>-sized bytes at <paramref name="offset"/> in <paramref name="root"/> just before
        /// <paramref name="at"/>: the value of the one store that wrote exactly those bytes (or of an aggregate copy containing them,
        /// followed back to its source), found walking back through the block and its single predecessors. Null when another store
        /// may have written part of them, or when control flow merges first.
        /// </summary>
        private LLVMValueRef? Stored(LLVMValueRef root, long offset, LLVMValueRef at, int depth, LLVMTypeRef type = default)
        {
            if (depth > MaxDepth) return null;
            var size = type.Handle == 0 ? 4 : (long)LLVMStoreSizeOfType(layout, type);
            var visited = new HashSet<nint>();
            var inst = LLVMGetPreviousInstruction(at);
            var block = LLVMGetInstructionParent(at);
            while (true)
            {
                if (inst.IsNull)
                {
                    if (!visited.Add(block.Handle) || SinglePredecessor(block) is not { } previous) return null;
                    block = previous;
                    inst = LLVMGetLastInstruction(block);
                    continue;
                }
                var opcode = LLVMGetInstructionOpcode(inst);
                if (opcode == LLVMOpcode.Store && MayAddress(LLVMGetOperand(inst, 1), root))
                {
                    if (LLVMGetVolatile(inst) != 0 || Resolve(LLVMGetOperand(inst, 1), depth + 1) is not { } slot || slot.Root != root) return null;
                    var value = LLVMGetOperand(inst, 0);
                    var stored = (long)LLVMStoreSizeOfType(layout, value.Type);
                    if (slot.Offset >= offset + size || slot.Offset + stored <= offset) { inst = LLVMGetPreviousInstruction(inst); continue; }
                    if (slot.Offset == offset && stored == size) return value;
                    // An aggregate copied in (a struct assigned whole): follow the bytes to where it was read from.
                    if (slot.Offset <= offset && offset + size <= slot.Offset + stored && !LLVMIsAInstruction(value).IsNull
                        && LLVMGetInstructionOpcode(value) == LLVMOpcode.Load && LLVMGetVolatile(value) == 0
                        && Resolve(LLVMGetOperand(value, 0), depth + 1) is { } source)
                        return Stored(source.Root, source.Offset + offset - slot.Offset, value, depth + 1, type);
                    return null;
                }
                // A memset/memcpy of the local (the only calls Escapes lets it reach): not followed.
                if (opcode == LLVMOpcode.Call && CallReaches(inst, root)) return null;
                inst = LLVMGetPreviousInstruction(inst);
            }
        }

        private bool CallReaches(LLVMValueRef call, LLVMValueRef root)
        {
            var args = LLVMGetNumArgOperands(call);
            for (var i = 0u; i < args; i++)
                if (LLVMGetOperand(call, i) is var arg && arg.Type.Kind == LLVMTypeKind.Pointer && MayAddress(arg, root)) return true;
            return false;
        }

        /// <summary>Whether a pointer may address <paramref name="root"/> (a local that doesn't escape): it is derived from it, or read from a local its address went into.</summary>
        private bool MayAddress(LLVMValueRef pointer, LLVMValueRef root)
        {
            pointer = Base(pointer);
            if (pointer == root) return true;
            if (!_holders.TryGetValue(root.Handle, out var holders) || holders.Count == 0) return false;
            for (var depth = 0; depth <= MaxDepth * 4 && !LLVMIsAInstruction(pointer).IsNull; depth++)
            {
                var op = LLVMGetInstructionOpcode(pointer);
                if (op == LLVMOpcode.IntToPtr)
                {
                    var inner = LLVMGetOperand(pointer, 0);
                    if (!LLVMIsAInstruction(inner).IsNull && LLVMGetInstructionOpcode(inner) == LLVMOpcode.Load)
                    {
                        pointer = Base(LLVMGetOperand(inner, 0));
                        if (holders.Contains(pointer.Handle)) return true;
                        continue;
                    }
                    // Non-round-trip inttoptr (e.g. pointer arithmetic on a loaded integer address): conservative.
                    return true;
                }
                if (op != LLVMOpcode.Load) return false;
                var src = Base(LLVMGetOperand(pointer, 0));
                if (holders.Contains(src.Handle)) return true;
                pointer = src;
            }
            return !LLVMIsAInstruction(pointer).IsNull && LLVMGetInstructionOpcode(pointer) is LLVMOpcode.Load or LLVMOpcode.IntToPtr;
        }

        /// <summary>The object an address points into: through GEPs and address round trips (<see cref="RoundTrip"/>).</summary>
        private static LLVMValueRef Base(LLVMValueRef pointer)
        {
            for (var depth = 0; depth <= MaxDepth * 4 && !LLVMIsAInstruction(pointer).IsNull; depth++)
                if (LLVMGetInstructionOpcode(pointer) == LLVMOpcode.GetElementPtr) pointer = LLVMGetOperand(pointer, 0);
                else if (RoundTrip(pointer) is { } address) pointer = address;
                else break;
            return pointer;
        }

        /// <summary>
        /// inttoptr(ptrtoint p): the IL front-end's conv.u of an address (<c>*(float*)&amp;i</c> compiled from IL) is the address itself.
        /// </summary>
        private static LLVMValueRef? RoundTrip(LLVMValueRef value) =>
            !LLVMIsAInstruction(value).IsNull && LLVMGetInstructionOpcode(value) == LLVMOpcode.IntToPtr
            && LLVMGetOperand(value, 0) is var integer && !LLVMIsAInstruction(integer).IsNull
            && LLVMGetInstructionOpcode(integer) == LLVMOpcode.PtrToInt ? LLVMGetOperand(integer, 0) : null;

        /// <summary>
        /// Collects every load of <paramref name="target"/> (following GEPs and <c>ptrtoint -&gt; inttoptr</c> round trips) onto
        /// <paramref name="work"/>. Returns false if any load reads a non-pointer (e.g. <c>ldind.i</c> reading a held pointer as
        /// an integer) or any address use cannot be followed.
        /// </summary>
        private bool CollectHolderLoads(LLVMValueRef target, HashSet<nint> seen, Stack<LLVMValueRef> work)
        {
            var stack = new Stack<LLVMValueRef>([target]);
            var visited = new HashSet<nint> { target.Handle };
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                for (var u = LLVMGetFirstUse(cur); u != 0; u = LLVMGetNextUse(u))
                {
                    var user = LLVMGetUser(u);
                    if (LLVMIsAInstruction(user).IsNull) return false;
                    switch (LLVMGetInstructionOpcode(user))
                    {
                        case LLVMOpcode.Load when LLVMGetOperand(user, 0) == cur:
                            if (user.Type.Kind != LLVMTypeKind.Pointer) return false;
                            if (seen.Add(user.Handle)) work.Push(user);
                            break;
                        case LLVMOpcode.PtrToInt:
                            for (var p = LLVMGetFirstUse(user); p != 0; p = LLVMGetNextUse(p))
                                if (LLVMGetUser(p) is var back && !LLVMIsAInstruction(back).IsNull && LLVMGetInstructionOpcode(back) == LLVMOpcode.IntToPtr)
                                {
                                    if (visited.Add(back.Handle)) stack.Push(back);
                                }
                                else return false;
                            break;
                        case LLVMOpcode.GetElementPtr when LLVMGetOperand(user, 0) == cur && GepOffset(user) is not null:
                            if (visited.Add(user.Handle)) stack.Push(user);
                            break;
                        case LLVMOpcode.Store when LLVMGetOperand(user, 1) == cur && LLVMGetOperand(user, 0) != cur:
                        case LLVMOpcode.Call:
                            break;
                        default:
                            return false;
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Whether a local's address escapes: anything but a load from it, a store to it, a GEP of it with constant indices, a
        /// memset/lifetime intrinsic, or a store of it into another local whose address doesn't escape (whose loads then carry it).
        /// </summary>
        private bool Escapes(LLVMValueRef alloca)
        {
            if (_escapes.TryGetValue(alloca.Handle, out var known)) return known;
            _escapes[alloca.Handle] = true; // a cycle of locals holding each other's addresses: escaped
            var holders = new HashSet<nint>();
            var work = new Stack<LLVMValueRef>([alloca]);
            var seen = new HashSet<nint> { alloca.Handle };
            var escapes = false;
            while (!escapes && work.Count > 0)
            {
                var value = work.Pop();
                for (var use = LLVMGetFirstUse(value); use != 0 && !escapes; use = LLVMGetNextUse(use))
                {
                    var user = LLVMGetUser(use);
                    if (LLVMIsAInstruction(user).IsNull) { escapes = true; break; }
                    switch (LLVMGetInstructionOpcode(user))
                    {
                        case LLVMOpcode.PtrToInt:
                            // Only into inttoptr (an IL conv.u of the address): those carry it.
                            for (var u = LLVMGetFirstUse(user); u != 0 && !escapes; u = LLVMGetNextUse(u))
                                if (LLVMGetUser(u) is var back && !LLVMIsAInstruction(back).IsNull && LLVMGetInstructionOpcode(back) == LLVMOpcode.IntToPtr)
                                {
                                    if (seen.Add(back.Handle)) work.Push(back);
                                }
                                else escapes = true;
                            break;
                        case LLVMOpcode.Load when LLVMGetOperand(user, 0) == value:
                            break;
                        case LLVMOpcode.Store when LLVMGetOperand(user, 1) == value && LLVMGetOperand(user, 0) != value:
                            break;
                        case LLVMOpcode.Store when LLVMGetOperand(user, 1) != value:
                            // Its address stored into another local: that local's loads carry it.
                            // If that holder's own address is stored anywhere (multi-level indirection like `int** pp = &p`),
                            // or if its loads cannot all be tracked as pointer loads (e.g. `ldind.i` -> `inttoptr`),
                            // treat this local as escaped so neither aliasing stores nor escapes are missed.
                            if (LLVMGetOperand(user, 1) is var target && !LLVMIsAAllocaInst(target).IsNull && target != alloca && !Escapes(target)
                                && !(_holders.TryGetValue(target.Handle, out var nested) && nested.Count > 0)
                                && CollectHolderLoads(target, seen, work))
                                holders.Add(target.Handle);
                            else escapes = true;
                            break;
                        case LLVMOpcode.GetElementPtr when LLVMGetOperand(user, 0) == value && GepOffset(user) is not null:
                            if (seen.Add(user.Handle)) work.Push(user);
                            break;
                        case LLVMOpcode.Call when LLVMGetCalledValue(user) is var callee && !LLVMIsAFunction(callee).IsNull && TakeName(callee) is var name
                            && (name.StartsWith("llvm.memset.", StringComparison.Ordinal) || name.StartsWith("llvm.lifetime.", StringComparison.Ordinal))
                            && LLVMGetOperand(user, 0) == value:
                            break;
                        default:
                            escapes = true;
                            break;
                    }
                }
            }
            _escapes[alloca.Handle] = escapes;
            if (!escapes) _holders[alloca.Handle] = holders;
            return escapes;
        }

        private LLVMBasicBlockRef? SinglePredecessor(LLVMBasicBlockRef block)
        {
            if (_predecessors is null)
            {
                _predecessors = [];
                for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                {
                    var terminator = LLVMGetBasicBlockTerminator(bb);
                    if (terminator.IsNull) continue;
                    var successors = LLVMGetNumSuccessors(terminator);
                    for (var i = 0u; i < successors; i++)
                    {
                        var successor = LLVMGetSuccessor(terminator, i);
                        if (!_predecessors.TryGetValue(successor.Handle, out var list)) _predecessors[successor.Handle] = list = [];
                        if (!list.Contains(bb)) list.Add(bb);
                    }
                }
            }
            return _predecessors.TryGetValue(block.Handle, out var preds) && preds.Count == 1 ? preds[0] : null;
        }
    }
}
