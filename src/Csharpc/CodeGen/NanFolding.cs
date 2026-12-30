using System.Text;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.CodeGen;

/// <summary>
/// The NaN that a floating-point operation folded at compile time produces (#538). .NET has the hardware's NaN semantics: an
/// invalid operation (0/0, inf-inf, 0*inf, x%0, fma(0, inf, c)) gives the target's default NaN, which is negative on x64
/// (FFC00000 / FFF8000000000000) and positive on Arm64 (7FC00000 / 7FF8...), and an operation with a NaN operand gives that
/// operand, quieted. RyuJIT folds constant operands with the compile host's arithmetic, which is that hardware's. LLVM treats NaN
/// bits as unspecified: its folds give APFloat's positive NaN for an invalid operation, and its identities (x - 0 → x, x * 1 → x,
/// -0 - x → -x) skip the quieting of a signaling NaN, so a folded constant can differ from what the hardware computes at run time.
///
/// Two places see such a fold. The IR builder folds an operation whose operands are both constants as it builds it
/// (<see cref="FixFolded"/> recomputes the NaN lanes of the result). The optimizer folds operations whose operands only become
/// constants later (inlining, constant propagation): before the pipeline, <see cref="Guard"/> follows every operation that could
/// give a NaN with <c>select(llvm.is.constant(r), nanfix(r), r)</c>. If the optimizer folds r to a constant, is.constant becomes
/// true and nanfix recomputes its NaN lanes from the operands; otherwise LowerConstantIntrinsics (before the vectorizers) turns it
/// into false and the guard is gone, so run-time code is unchanged. The inliner's cost model folds is.constant of a non-constant
/// to false as well, and every instruction of nanfix reads its inputs through a select on that condition, so the guard costs a
/// function nothing in its inlining decisions.
///
/// An identity with a literal operand (x - 0f, x * 1d) is RyuJIT's too: its morph folds it whatever x is, so NativeAOT hands a
/// signaling NaN x back unquieted. <see cref="LiteralIdentity"/> folds those as csharpc lowers them, at every optimization level.
/// What stays as LLVM does: an identity whose constant only appears after optimization, with the other operand known only at run
/// time (x - 0 folds to x, unquieted; RyuJIT's value numbering folds such a case too), the sign LLVM's sign-agnostic rewrites
/// give a run-time NaN (-0 - x to -x), and which operand's payload wins when both are NaNs.
/// </summary>
public static partial class NanFolding
{
    /// <summary>The target's default NaN is negative (x64; wasm32, whose engines run on x64 hosts and don't canonicalize NaNs).</summary>
    public static bool NegativeDefault { get; set; } = true;

    public static bool NegativeDefaultFor(string triple) =>
        !(triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal));

    /// <summary>
    /// The NaN of an invalid double remainder (x % 0, inf % y) is positive on Windows x64: UCRT's fmod returns
    /// 7FF8000000000000 rather than the CPU's negative default NaN (measured on real .NET, sample 1640).
    /// </summary>
    public static bool PositiveDoubleRemainder { get; set; }

    public static bool PositiveDoubleRemainderFor(string triple) =>
        TargetMachine.IsWindowsTriple(triple) && NegativeDefaultFor(triple);

    /// <summary>
    /// Windows ARM64: UCRT's fmod/fmodf return a negative NaN for both precisions, unlike the positive ARM64 CPU default
    /// (measured on real .NET, sample 1640).
    /// </summary>
    public static bool NegativeRemainder { get; set; }

    public static bool NegativeRemainderFor(string triple) =>
        TargetMachine.IsWindowsTriple(triple) && !NegativeDefaultFor(triple);

    /// <summary>
    /// On x86-64 without FMA3, <c>llvm.fma(x, y, z)</c> lowers to C runtime <c>fma</c>/<c>fmaf</c> (which uses <c>vfmadd213*</c> on FMA3 CPUs,
    /// propagating <c>y</c> before <c>x</c> before <c>z</c>). Folded constants use that same operand priority (#624).
    /// </summary>
    public static bool SwapFmaOperands { get; set; }

    public static bool SwapFmaOperandsFor(string triple) =>
        triple.StartsWith("x86_64", StringComparison.Ordinal);

    /// <summary>Sets the target's NaN rules (<see cref="NegativeDefault"/>, <see cref="PositiveDoubleRemainder"/>, <see cref="NegativeRemainder"/>, <see cref="SwapFmaOperands"/>).</summary>
    public static void SetTarget(string triple)
    {
        NegativeDefault = NegativeDefaultFor(triple);
        PositiveDoubleRemainder = PositiveDoubleRemainderFor(triple);
        NegativeRemainder = NegativeRemainderFor(triple);
        SwapFmaOperands = SwapFmaOperandsFor(triple);
    }

    private static bool IsFloatingBinary(LLVMOpcode op) =>
        op is LLVMOpcode.FAdd or LLVMOpcode.FSub or LLVMOpcode.FMul or LLVMOpcode.FDiv or LLVMOpcode.FRem;

    /// <summary>Float or double, or a fixed vector of them: (element type, lane count; 0 for a scalar).</summary>
    private static bool FloatingShape(LLVMTypeRef type, out LLVMTypeRef element, out uint lanes)
    {
        lanes = 0;
        element = type;
        if (type.Kind == LLVMTypeKind.Vector)
        {
            lanes = LLVMGetVectorSize(type);
            element = LLVMGetElementType(type);
        }
        return element.Kind is LLVMTypeKind.Float or LLVMTypeKind.Double;
    }

    private static ulong QuietBit(bool isDouble) => isDouble ? 1UL << 51 : 1UL << 22;
    private static ulong DefaultNaN(bool isDouble, bool remainder = false)
    {
        var negative = (remainder && NegativeRemainder)
            || (NegativeDefault && !(isDouble && remainder && PositiveDoubleRemainder));
        return isDouble ? (negative ? 0xFFF8000000000000UL : 0x7FF8000000000000UL)
            : (negative ? 0xFFC00000UL : 0x7FC00000UL);
    }
    private static bool IsNaN(ulong bits, bool isDouble) => isDouble
        ? (bits & 0x7FF0000000000000UL) == 0x7FF0000000000000UL && (bits & 0x000FFFFFFFFFFFFFUL) != 0
        : (bits & 0x7F800000UL) == 0x7F800000UL && (bits & 0x007FFFFFUL) != 0;

    /// <summary>
    /// A floating-point operation the builder folded (all operands constants): its NaN lanes as the hardware computes them, the
    /// first NaN operand quieted, or the default NaN for an invalid operation.
    /// </summary>
    public static LLVMValueRef FixFolded(LLVMValueRef result, params ReadOnlySpan<LLVMValueRef> operands) =>
        FixFolded(result, remainder: false, operands);

    /// <summary><see cref="FixFolded(LLVMValueRef, ReadOnlySpan{LLVMValueRef})"/> for a remainder (its NaN, see <see cref="PositiveDoubleRemainder"/> and <see cref="NegativeRemainder"/>).</summary>
    public static LLVMValueRef FixFolded(LLVMValueRef result, bool remainder, params ReadOnlySpan<LLVMValueRef> operands)
    {
        if (!LLVMIsAInstruction(result).IsNull || LLVMIsConstant(result) == 0 || !FloatingShape(result.Type, out var element, out var lanes))
            return result;
        var isDouble = element.Kind == LLVMTypeKind.Double;
        var r = LaneBits(result, lanes, isDouble);
        if (r is null) return result;
        var ops = new ulong?[operands.Length][];
        for (var i = 0; i < operands.Length; i++)
        {
            if (LaneBits(operands[i], lanes, isDouble) is not { } bits) return result;
            ops[i] = bits;
        }
        var changed = false;
        for (var lane = 0; lane < r.Length; lane++)
        {
            if (r[lane] is not { } bits || !IsNaN(bits, isDouble)) continue;
            ulong? nan = DefaultNaN(isDouble, remainder);
            foreach (var op in ops)
            {
                if (op[lane] is not { } o) { nan = null; break; } // an undef operand: leave LLVM's choice
                if (IsNaN(o, isDouble)) { nan = o | QuietBit(isDouble); break; }
            }
            if (nan is { } fixedBits && fixedBits != bits) { r[lane] = fixedBits; changed = true; }
        }
        if (!changed) return result;
        var integer = LLVMIntTypeInContext(LLVMGetTypeContext(element), isDouble ? 64u : 32u);
        LLVMValueRef Lane(int i) => r[i] is { } b ? LLVMConstBitCast(LLVMConstInt(integer, b, 0), element) : LLVMGetAggregateElement(result, (uint)i);
        if (lanes == 0) return Lane(0);
        var elements = new LLVMValueRef[lanes];
        for (var i = 0; i < lanes; i++) elements[i] = Lane(i);
        return LLVMConstVector(elements, lanes);
    }

    /// <summary>
    /// Folds an <c>llvm.fma(x, y, z)</c> whose operands are all constants using x86 <c>vfmadd213</c> NaN priority (<c>y</c>, then <c>x</c>,
    /// then <c>z</c>, quieted; else <see cref="DefaultNaN"/>), so SelectionDAG at <c>-O0</c> on non-FMA targets (x86-64-v2, wasm32) cannot
    /// fold it with APFloat's operand order or positive default NaN (#624).
    /// </summary>
    public static LLVMValueRef TryFoldFma(LLVMValueRef x, LLVMValueRef y, LLVMValueRef z)
    {
        if (LLVMIsConstant(x) == 0 || LLVMIsConstant(y) == 0 || LLVMIsConstant(z) == 0
            || !FloatingShape(x.Type, out var element, out var lanes))
            return default;
        var isDouble = element.Kind == LLVMTypeKind.Double;
        if (LaneBits(x, lanes, isDouble) is not { } bx || LaneBits(y, lanes, isDouble) is not { } by || LaneBits(z, lanes, isDouble) is not { } bz)
            return default;
        var quiet = QuietBit(isDouble);
        var integer = LLVMIntTypeInContext(LLVMGetTypeContext(element), isDouble ? 64u : 32u);
        var values = new LLVMValueRef[bx.Length];
        for (var i = 0; i < bx.Length; i++)
        {
            if (bx[i] is not { } vx || by[i] is not { } vy || bz[i] is not { } vz) return default;
            ulong bits = isDouble
                ? BitConverter.DoubleToUInt64Bits(Math.FusedMultiplyAdd(BitConverter.UInt64BitsToDouble(vx), BitConverter.UInt64BitsToDouble(vy), BitConverter.UInt64BitsToDouble(vz)))
                : BitConverter.SingleToUInt32Bits(MathF.FusedMultiplyAdd(BitConverter.UInt32BitsToSingle((uint)vx), BitConverter.UInt32BitsToSingle((uint)vy), BitConverter.UInt32BitsToSingle((uint)vz)));
            if (IsNaN(bits, isDouble))
                bits = IsNaN(vy, isDouble) ? vy | quiet : IsNaN(vx, isDouble) ? vx | quiet : IsNaN(vz, isDouble) ? vz | quiet : DefaultNaN(isDouble);
            values[i] = LLVMConstBitCast(LLVMConstInt(integer, bits, 0), element);
        }
        return lanes == 0 ? values[0] : LLVMConstVector(values, lanes);
    }

    /// <summary>
    /// RyuJIT's identities with a constant operand (morph and value numbering: x + -0, -0 + x, x - 0, x * 1, 1 * x, x / 1, and
    /// x * -1 as -x for scalars), which NativeAOT applies whenever it sees the constant, before the operation could run and quiet
    /// a signaling NaN x: csharpc folds them as it lowers, at every optimization level, so a literal identity gives NativeAOT's
    /// bits. (The operand to return, and whether to negate it; a null operand when there is no identity.)
    /// </summary>
    public static (LLVMValueRef Operand, bool Negate) LiteralIdentity(LLVMOpcode op, LLVMValueRef lhs, LLVMValueRef rhs)
    {
        bool lc = LLVMIsConstant(lhs) != 0, rc = LLVMIsConstant(rhs) != 0;
        if (lc == rc || !FloatingShape(lhs.Type, out var element, out var lanes)) return default;
        var isDouble = element.Kind == LLVMTypeKind.Double;
        ulong? Splat(LLVMValueRef c)
        {
            if (LaneBits(c, lanes, isDouble) is not { } bits || bits[0] is not { } first) return null;
            foreach (var b in bits) if (b != first) return null;
            return first;
        }
        ulong sign = isDouble ? 1UL << 63 : 1UL << 31, one = isDouble ? 0x3FF0000000000000UL : 0x3F800000UL;
        var constant = Splat(lc ? lhs : rhs);
        var other = lc ? rhs : lhs;
        return op switch
        {
            LLVMOpcode.FAdd when constant == sign => (other, false),
            LLVMOpcode.FSub when rc && constant == 0 => (other, false),
            LLVMOpcode.FMul when constant == one => (other, false),
            LLVMOpcode.FMul when lanes == 0 && constant == (one | sign) => (other, true),
            LLVMOpcode.FDiv when rc && constant == one => (other, false),
            _ => default,
        };
    }

    /// <summary>Each lane's bits; null for an undef or poison lane; null overall when the value isn't a plain constant.</summary>
    private static ulong?[]? LaneBits(LLVMValueRef value, uint lanes, bool isDouble)
    {
        var bits = new ulong?[Math.Max(lanes, 1)];
        for (var i = 0; i < bits.Length; i++)
        {
            var lane = lanes == 0 ? value : LLVMGetAggregateElement(value, (uint)i);
            if (lane.IsNull) return null;
            if (!LLVMIsAUndefValue(lane).IsNull) continue; // poison is an undef value too
            if (LLVMIsAConstantFP(lane).IsNull) return null;
            var integer = LLVMIntTypeInContext(LLVMGetTypeContext(lane.Type), isDouble ? 64u : 32u);
            var asInteger = LLVMConstBitCast(lane, integer);
            if (LLVMIsAConstantInt(asInteger).IsNull) return null;
            bits[i] = LLVMConstIntGetZExtValue(asInteger);
        }
        return bits;
    }

    /// <summary>
    /// A scalar float constant as .NET holds it (#551): RyuJIT keeps a float constant as a double (GenTreeDblCon), so the
    /// float-double-float round trip quiets a signaling NaN; NativeAOT does this for every scalar float it knows at compile time
    /// (a folded Int32BitsToSingle or Unsafe.BitCast of a constant, a lane read from a constant vector, a propagated constant). A
    /// vector constant is held as bytes and keeps its bits, and so do doubles. Anything else is returned as it is.
    /// </summary>
    public static LLVMValueRef QuietScalarFloat(LLVMValueRef value)
    {
        if (!LLVMIsAInstruction(value).IsNull || value.Type.Kind != LLVMTypeKind.Float || LaneBits(value, 0, false) is not [{ } bits]
            || !IsNaN(bits, false) || (bits & QuietBit(false)) != 0)
            return value;
        var integer = LLVMIntTypeInContext(LLVMGetTypeContext(value.Type), 32);
        return LLVMConstBitCast(LLVMConstInt(integer, bits | QuietBit(false), 0), value.Type);
    }

    /// <summary>
    /// The instructions whose scalar float result becomes a constant only when the optimizer finds its operand constant: a bit
    /// cast from an integer (BitConverter.Int32BitsToSingle, Unsafe.BitCast) and a lane read from a vector. The guard quiets
    /// such a result once it is folded (<see cref="QuietScalarFloat"/>); at run time the bits stay exactly the program's.
    /// </summary>
    /// <remarks>
    /// Only when the source is a parameter of the function: a constant that reaches it by inlining or argument propagation, as a
    /// constant reaches RyuJIT's cast. A source read from memory or returned by a call (BitConverter.ToSingle's ToInt32 of the
    /// GetBytes array) becomes a constant only where LLVM forwards a store to a load, which differs by target (the array is folded
    /// on Arm64, not on x64) and which NativeAOT doesn't do: such a value keeps its bits on every target. Not in a NoInlining
    /// method (<see cref="SeesCallersConstants"/>).
    /// </remarks>
    private static bool BecomesScalarFloat(LLVMOpcode opcode, LLVMValueRef inst, bool seesCallersConstants) =>
        seesCallersConstants && opcode is LLVMOpcode.BitCast or LLVMOpcode.ExtractElement && inst.Type.Kind == LLVMTypeKind.Float && opcode switch
        {
            LLVMOpcode.BitCast => LLVMGetOperand(inst, 0) is var bits && bits.Type.Kind == LLVMTypeKind.Integer && !LLVMIsAArgument(bits).IsNull,
            LLVMOpcode.ExtractElement => !LLVMIsAArgument(LLVMGetOperand(inst, 0)).IsNull,
            _ => false,
        };

    /// <summary>
    /// Arm64 at -O0: a scalar product with a negated operand (x * -y) keeps its negation before the multiplication. AArch64's
    /// instruction selection turns fmul(x, fneg y) into FNMUL, which negates the product, so an invalid 0 * -inf gives the default
    /// NaN with its sign flipped (FFF8000000000000) where RyuJIT's FNEG then FMUL gives the default NaN (7FF8000000000000). A freeze
    /// of the negated operand hides it from that pattern; it costs two register moves at -O0. With optimization InstCombine
    /// canonicalizes fmul(fneg x, y) to fneg(fmul x, y) whatever we do: a NaN computed at run time from a negated operand may come
    /// out with the other sign there (LLVM's sign-agnostic rewrites, see the type's summary); constants go through the guard.
    /// </summary>
    public static int KeepNegationBeforeProduct(LLVMModuleRef module)
    {
        var targets = new List<(LLVMValueRef Inst, uint Operand)>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.FMul || inst.Type.Kind is not (LLVMTypeKind.Float or LLVMTypeKind.Double))
                        continue;
                    for (var i = 0u; i < 2; i++)
                        if (LLVMGetOperand(inst, i) is var operand && !LLVMIsAInstruction(operand).IsNull
                            && LLVMGetInstructionOpcode(operand) == LLVMOpcode.FNeg)
                            targets.Add((inst, i));
                }
        if (targets.Count == 0) return 0;
        var builder = LLVMCreateBuilderInContext(LLVMGetModuleContext(module));
        try
        {
            foreach (var (inst, i) in targets)
            {
                LLVMPositionBuilderBefore(builder, inst);
                LLVMSetOperand(inst, i, LLVMBuildFreeze(builder, LLVMGetOperand(inst, i), ""));
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return targets.Count;
    }

    /// <summary>
    /// Arm64 at -O0: replaces <c>llvm.maximum.*</c> / <c>llvm.minimum.*</c> with AArch64 <c>fmax</c> / <c>fmin</c> inline
    /// assembly so SelectionDAG's -O1 folder on Darwin (enabled by <c>TargetMachine.Create</c>) cannot fold constant NaNs to
    /// the second operand (#634). Kept to -O0 so -O1+ runtime reduction loops still auto-vectorize.
    /// </summary>
    public static int KeepMinMaxOrder(LLVMModuleRef module)
    {
        var targets = new List<(LLVMValueRef Inst, bool Max)>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    if (LLVMGetInstructionOpcode(inst) != LLVMOpcode.Call || !FloatingShape(inst.Type, out _, out _))
                        continue;
                    if (LLVMGetCalledValue(inst) is var callee && !LLVMIsAFunction(callee).IsNull && TakeName(callee) is var name)
                    {
                        if (name.StartsWith("llvm.maximum.", StringComparison.Ordinal)) targets.Add((inst, true));
                        else if (name.StartsWith("llvm.minimum.", StringComparison.Ordinal)) targets.Add((inst, false));
                    }
                }
        if (targets.Count == 0) return 0;
        var context = LLVMGetModuleContext(module);
        var builder = LLVMCreateBuilderInContext(context);
        try
        {
            var i32 = LLVMIntTypeInContext(context, 32);
            LLVMAttributeRef Attr(string name) => LLVMCreateEnumAttribute(context, LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), 0);
            var nounwind = Attr("nounwind");
            var willreturn = Attr("willreturn");
            var memoryNone = Attr("memory");

            LLVMValueRef ShuffleMask(uint start, uint count)
            {
                var indices = new LLVMValueRef[count];
                for (var i = 0u; i < count; i++) indices[i] = LLVMConstInt(i32, start + i, 0);
                return LLVMConstVector(indices, count);
            }

            LLVMValueRef EmitDirect(LLVMTypeRef opType, bool isDouble, uint opLanes, bool max, LLVMValueRef lhs, LLVMValueRef rhs, LLVMMetadataRef loc)
            {
                var op = max ? "fmax" : "fmin";
                var text = (opLanes, isDouble) switch
                {
                    (0, false) => $"{op} ${{0:s}}, ${{1:s}}, ${{2:s}}",
                    (0 or 1, true) => $"{op} ${{0:d}}, ${{1:d}}, ${{2:d}}",
                    (2, false) => $"{op} $0.2s, $1.2s, $2.2s",
                    (4, false) => $"{op} $0.4s, $1.4s, $2.4s",
                    (2, true) => $"{op} $0.2d, $1.2d, $2.2d",
                    _ => throw new InvalidOperationException($"Unsupported Arm64 min/max shape: lanes={opLanes}, isDouble={isDouble}"),
                };
                var fnType = LLVMFunctionType(opType, [opType, opType], 2, 0);
                var asmBytes = Encoding.UTF8.GetBytes(text);
                var constraintBytes = "=w,w,w"u8;
                LLVMValueRef asm;
                unsafe
                {
                    fixed (byte* tp = asmBytes)
                    fixed (byte* cp = constraintBytes)
                        asm = LLVMGetInlineAsm(fnType, tp, (nuint)asmBytes.Length, cp, (nuint)constraintBytes.Length, 0, 0, 0, 0);
                }
                var call = LLVMBuildCall2(builder, fnType, asm, [lhs, rhs], 2, "");
                LLVMAddCallSiteAttribute(call, FunctionAttributeIndex, nounwind);
                LLVMAddCallSiteAttribute(call, FunctionAttributeIndex, willreturn);
                LLVMAddCallSiteAttribute(call, FunctionAttributeIndex, memoryNone);
                if (loc.Handle != 0) LLVMInstructionSetDebugLoc(call, loc);
                return call;
            }

            foreach (var (inst, max) in targets)
            {
                var type = inst.Type;
                FloatingShape(type, out var element, out var lanes);
                var isDouble = element.Kind == LLVMTypeKind.Double;
                var loc = LLVMInstructionGetDebugLoc(inst);
                LLVMPositionBuilderBefore(builder, inst);
                var lhs = LLVMGetOperand(inst, 0);
                var rhs = LLVMGetOperand(inst, 1);
                var sliceLanes = isDouble ? 2u : 4u;

                LLVMValueRef replacement;
                if (lanes == 0 || (lanes == 1 && isDouble) || (lanes == 2 && !isDouble) || lanes == sliceLanes)
                {
                    replacement = EmitDirect(type, isDouble, lanes, max, lhs, rhs, loc);
                }
                else if (lanes > sliceLanes && lanes % sliceLanes == 0)
                {
                    var sliceType = LLVMVectorType(element, sliceLanes);
                    var poison = LLVMGetPoison(type);
                    var slices = new List<LLVMValueRef>();
                    for (var offset = 0u; offset < lanes; offset += sliceLanes)
                    {
                        var mask = ShuffleMask(offset, sliceLanes);
                        var aSlice = LLVMBuildShuffleVector(builder, lhs, poison, mask, "");
                        var bSlice = LLVMBuildShuffleVector(builder, rhs, poison, mask, "");
                        slices.Add(EmitDirect(sliceType, isDouble, sliceLanes, max, aSlice, bSlice, loc));
                    }
                    while ((slices.Count & (slices.Count - 1)) != 0)
                        slices.Add(LLVMGetPoison(sliceType));
                    var width = sliceLanes;
                    while (slices.Count > 1)
                    {
                        var merged = new List<LLVMValueRef>(slices.Count / 2);
                        var mergeMask = ShuffleMask(0, width * 2);
                        for (var i = 0; i < slices.Count; i += 2)
                            merged.Add(LLVMBuildShuffleVector(builder, slices[i], slices[i + 1], mergeMask, ""));
                        slices = merged;
                        width *= 2;
                    }
                    replacement = width > lanes
                        ? LLVMBuildShuffleVector(builder, slices[0], LLVMGetPoison(slices[0].Type), ShuffleMask(0, lanes), "")
                        : slices[0];
                }
                else
                {
                    var vec = LLVMGetPoison(type);
                    for (var i = 0u; i < lanes; i++)
                    {
                        var index = LLVMConstInt(i32, i, 0);
                        var aLane = LLVMBuildExtractElement(builder, lhs, index, "");
                        var bLane = LLVMBuildExtractElement(builder, rhs, index, "");
                        vec = LLVMBuildInsertElement(builder, vec, EmitDirect(element, isDouble, 0, max, aLane, bLane, loc), index, "");
                    }
                    replacement = vec;
                }

                LLVMReplaceAllUsesWith(inst, replacement);
                LLVMInstructionEraseFromParent(inst);
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return targets.Count;
    }

    /// <summary>Guards every floating-point operation that could fold to a NaN (see the type's summary); before the optimizer.</summary>
    public static int Guard(LLVMModuleRef module, IReadOnlySet<nint>? candidateFunctions = null, IReadOnlySet<nint>? extraCandidateFunctions = null)
    {
        var targets = new List<(LLVMValueRef Inst, uint Operands, bool Remainder)>();
        var noinlineKind = LLVMGetEnumAttributeKindForName("noinline", 8);
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (candidateFunctions is not null && !candidateFunctions.Contains(fn.Handle)
                && (extraCandidateFunctions is null || !extraCandidateFunctions.Contains(fn.Handle)))
                continue;
            var firstBb = LLVMGetFirstBasicBlock(fn);
            if (firstBb.IsNull) continue;
            var seesCallersConstants = LLVMGetEnumAttributeAtIndex(fn, FunctionAttributeIndex, noinlineKind).Handle == 0;
            for (var bb = firstBb; !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                {
                    var opcode = LLVMGetInstructionOpcode(inst);
                    if (IsFloatingBinary(opcode))
                    {
                        if (!FloatingShape(inst.Type, out _, out _)) continue;
                        // Even x * 3: InstCombine rewrites -(x) * 3 to x * -3, which folds a NaN x with the other sign. The
                        // guard recomputes from the operation's own operands, so it is right whatever LLVM turned it into.
                        targets.Add((inst, 2, opcode == LLVMOpcode.FRem));
                    }
                    else if (opcode == LLVMOpcode.Call && FloatingShape(inst.Type, out _, out _)
                        && LLVMGetCalledValue(inst) is var callee && !LLVMIsAFunction(callee).IsNull
                        && TakeName(callee) is var name)
                    {
                        if (name.StartsWith("llvm.fma.", StringComparison.Ordinal) || name.StartsWith("llvm.fmuladd.", StringComparison.Ordinal))
                            targets.Add((inst, 3, false));
                        else if (!NegativeDefault && (name.StartsWith("llvm.maximum.", StringComparison.Ordinal) || name.StartsWith("llvm.minimum.", StringComparison.Ordinal)))
                            targets.Add((inst, 2, false));
                    }
                    else if (BecomesScalarFloat(opcode, inst, seesCallersConstants))
                        targets.Add((inst, 0, false)); // #551: no operands to recompute from, only the quieting of the value itself
                }
        }
        if (targets.Count == 0) return 0;
        var context = LLVMGetModuleContext(module);
        var builder = LLVMCreateBuilderInContext(context);
        try
        {
            var i1 = LLVMInt1TypeInContext(context);
            var isConstant = new Dictionary<nint, (LLVMValueRef Fn, LLVMTypeRef Type)>();
            foreach (var (inst, count, remainder) in targets)
            {
                // Read now, not when collected: an operand that is itself a guarded operation is read through its guard.
                var operands = new LLVMValueRef[count];
                for (var i = 0u; i < count; i++) operands[i] = LLVMGetOperand(inst, i);
                if (count == 3 && SwapFmaOperands) (operands[0], operands[1]) = (operands[1], operands[0]);
                var type = inst.Type;
                FloatingShape(type, out var element, out var lanes);
                var isDouble = element.Kind == LLVMTypeKind.Double;
                if (!isConstant.TryGetValue(type.Handle, out var intrinsic))
                {
                    var suffix = (lanes == 0 ? "" : $"v{lanes}") + (isDouble ? "f64" : "f32");
                    var fnType = LLVMFunctionType(i1, [type], 1, 0);
                    var fn = LLVMGetNamedFunction(module, "llvm.is.constant." + suffix);
                    if (fn.IsNull) fn = LLVMAddFunction(module, "llvm.is.constant." + suffix, fnType);
                    isConstant[type.Handle] = intrinsic = (fn, fnType);
                }
                var integer = LLVMIntTypeInContext(context, isDouble ? 64u : 32u);
                var intType = lanes == 0 ? integer : LLVMVectorType(integer, lanes);
                LLVMValueRef Splat(LLVMValueRef c) => lanes == 0 ? c : LLVMConstVector([.. Enumerable.Repeat(c, (int)lanes)], lanes);
                var zero = Splat(LLVMConstReal(element, 0));
                var quietBit = Splat(LLVMConstInt(integer, QuietBit(isDouble), 0));
                var defaultNaN = Splat(LLVMConstBitCast(LLVMConstInt(integer, DefaultNaN(isDouble, remainder), 0), element));

                LLVMPositionBuilderBefore(builder, LLVMGetNextInstruction(inst));
                var call = LLVMBuildCall2(builder, intrinsic.Type, intrinsic.Fn, [inst], 1, "");
                if (LLVMInstructionGetDebugLoc(inst) is var loc && loc.Handle != 0) LLVMInstructionSetDebugLoc(call, loc);
                // Everything below reads its inputs through select(c, x, 0): the inliner's cost model, seeing c false, folds it all.
                LLVMValueRef Gate(LLVMValueRef v) => LLVMBuildSelect(builder, call, v, zero, "");
                LLVMValueRef IsNaN(LLVMValueRef v) => LLVMBuildFCmp(builder, LLVMRealPredicate.UNO, v, v, "");
                LLVMValueRef Quiet(LLVMValueRef v) => LLVMBuildCast(builder, LLVMOpcode.BitCast,
                    LLVMBuildBinOp(builder, LLVMOpcode.Or, LLVMBuildCast(builder, LLVMOpcode.BitCast, v, intType, ""), quietBit, ""), type, "");
                var result = Gate(inst);
                var hardware = defaultNaN;
                for (var i = operands.Length - 1; i >= 0; i--)
                {
                    var operand = Gate(operands[i]);
                    hardware = LLVMBuildSelect(builder, IsNaN(operand), Quiet(operand), hardware, "");
                }
                // A scalar float that becomes a constant (count 0): RyuJIT holds it as a double, which quiets it (#551).
                var fixedResult = LLVMBuildSelect(builder, IsNaN(result), count == 0 ? Quiet(result) : hardware, result, "");
                var guarded = LLVMBuildSelect(builder, call, fixedResult, inst, "");
                LLVMReplaceAllUsesWith(inst, guarded);
                // The guard's own reads of the operation: back from the guard to the operation.
                LLVMSetOperand(call, 0, inst);
                LLVMSetOperand(result, 1, inst);
                LLVMSetOperand(guarded, 2, inst);
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return targets.Count;
    }

    /// <summary>
    /// Lowers surviving scalar constant-divisor <c>frem</c> instructions to <c>fmodf</c>/<c>fmod</c> before
    /// codegen so LLVM 20's SelectionDAG cannot rewrite <c>frem(x, pow2)</c> on targets with native
    /// <c>FTRUNC</c> (SSE4.1, Wasm, Arm64) to <c>copysign(x - trunc(x), x)</c>, which overwrites the
    /// invalid-operation default NaN sign bit with <c>x</c>'s sign (sample 1640).
    /// </summary>
    public static int LowerConstantDivisorFRem(LLVMModuleRef module)
    {
        var targets = new List<LLVMValueRef>();
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
            for (var bb = LLVMGetFirstBasicBlock(fn); !bb.IsNull; bb = LLVMGetNextBasicBlock(bb))
                for (var inst = LLVMGetFirstInstruction(bb); !inst.IsNull; inst = LLVMGetNextInstruction(inst))
                    if (LLVMGetInstructionOpcode(inst) == LLVMOpcode.FRem
                        && inst.Type.Kind is LLVMTypeKind.Float or LLVMTypeKind.Double
                        && LLVMIsConstant(LLVMGetOperand(inst, 1)) != 0)
                        targets.Add(inst);
        if (targets.Count == 0) return 0;

        var context = LLVMGetModuleContext(module);
        var builder = LLVMCreateBuilderInContext(context);
        var lowered = 0;
        try
        {
            var nounwindKind = LLVMGetEnumAttributeKindForName("nounwind", 8);
            var nounwind = nounwindKind != 0 ? LLVMCreateEnumAttribute(context, nounwindKind, 0) : default;
            foreach (var inst in targets)
            {
                var type = inst.Type;
                var isDouble = type.Kind == LLVMTypeKind.Double;
                var name = isDouble ? "fmod" : "fmodf";
                var fnType = LLVMFunctionType(type, [type, type], 2, 0);
                var fn = LLVMGetNamedFunction(module, name);
                if (fn.IsNull)
                {
                    fn = LLVMAddFunction(module, name, fnType);
                    if (nounwind.Handle != 0) LLVMAddAttributeAtIndex(fn, FunctionAttributeIndex, nounwind);
                }
                else if (LLVMGlobalGetValueType(fn) != fnType)
                {
                    continue;
                }
                LLVMPositionBuilderBefore(builder, inst);
                var call = LLVMBuildCall2(builder, fnType, fn, [LLVMGetOperand(inst, 0), LLVMGetOperand(inst, 1)], 2, "");
                if (LLVMInstructionGetDebugLoc(inst) is var loc && loc.Handle != 0)
                    LLVMInstructionSetDebugLoc(call, loc);
                LLVMReplaceAllUsesWith(inst, call);
                LLVMInstructionEraseFromParent(inst);
                lowered++;
            }
        }
        finally { LLVMDisposeBuilder(builder); }
        return lowered;
    }
}
