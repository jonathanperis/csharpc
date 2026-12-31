using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// The floating-point side of <c>Vector128&lt;T&gt;</c> that CoreLib's System.Numerics structs (<c>Vector2/3/4</c>, <c>Plane</c>, <c>Quaternion</c>,
/// <c>Matrix3x2</c>, <c>Matrix4x4</c>; served from its IL, upstream-types/System.Numerics.Vectors.txt, #451) are written on: the reinterpretations
/// between those structs and a vector (<c>AsVector2</c>... and <c>AsVector128</c>), the arithmetic RyuJIT expands to single instructions (sqrt, abs,
/// fused multiply-add, the IEEE 754 min/max family, rounding, dot products, integer-to-float conversions) and the lane permutations of the matrix
/// code. Each is the LLVM vector operation with .NET's semantics on x64 and arm64, so -O2 code is SIMD. The <c>VectorMath</c>-backed members
/// (transcendental functions, Hypot, DegreesToRadians, RadiansToDegrees, Round with MidpointRounding, and CreateFromYawPitchRoll) are hosted from
/// CoreLib IL (<c>upstream-types/System.Numerics.Vectors.txt</c>, #654).
/// </summary>
public sealed partial class FunctionCodeGen
{
    private static bool IsNumericsStruct(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Arity: 0, ContainingType: null, Name: "Vector2" or "Vector3" or "Vector4" or "Plane" or "Quaternion" } n && InNumericsNamespace(n);

    /// <summary>The float fields of a System.Numerics struct value, in layout order (Plane is a Vector3 and a float).</summary>
    private void FloatLeaves(LLVMValueRef value, List<LLVMValueRef> into, IOperation at)
    {
        var type = value.Type;
        if (type.Kind == LLVMTypeKind.Float) { into.Add(value); return; }
        if (type.Kind != LLVMTypeKind.Struct) throw CompileError.Unsupported($"a System.Numerics struct of LLVM type {type} as a vector", at);
        for (uint i = 0, n = Native.LLVMCountStructElementTypes(type); i < n; i++) FloatLeaves(_b.ExtractValue(value, i), into, at);
    }

    /// <summary>The struct of LLVM type <paramref name="type"/> whose float fields are the vector's first lanes, in order.</summary>
    private LLVMValueRef FromLanes(LLVMTypeRef type, LLVMValueRef lanes, ref int next, IOperation at)
    {
        if (type.Kind == LLVMTypeKind.Float) return _b.ExtractElement(lanes, L.ConstInt(L.I32, next++));
        if (type.Kind != LLVMTypeKind.Struct) throw CompileError.Unsupported($"a vector as a System.Numerics struct of LLVM type {type}", at);
        var result = Native.LLVMGetPoison(type);
        for (uint i = 0, n = Native.LLVMCountStructElementTypes(type); i < n; i++)
            result = _b.InsertValue(result, FromLanes(Native.LLVMStructGetTypeAtIndex(type, i), lanes, ref next, at), i);
        return result;
    }

    private SimdElement Floats => new(_m.Compilation.GetSpecialType(SpecialType.System_Single), L.F32, 32, true, true);

    /// <summary>
    /// <c>Vector128.AsVector2/3/4/AsPlane/AsQuaternion</c> (the struct is the vector's first lanes) and <c>AsVector128/AsVector128Unsafe</c> of those
    /// structs (the struct's floats, then zeros: what .NET's AsVector128 gives; AsVector128Unsafe leaves the rest undefined, zero is one such value and
    /// lets LLVM drop the lanes no one reads), or null for any other member.
    /// </summary>
    private LLVMValueRef? TrySimdNumericsConversion(IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        if (target.Name is "AsVector2" or "AsVector3" or "AsVector4" or "AsPlane" or "AsQuaternion" && a.Length == 1 && IsNumericsStruct(target.ReturnType)
            && IsSimdStruct(target.Parameters[0].Type))
        {
            var next = 0;
            return FromLanes(T.Storage(S(target.ReturnType)), View(a[0], Floats), ref next, at);
        }
        if (target.Name is "AsVector128" or "AsVector128Unsafe" && a.Length == 1 && IsNumericsStruct(target.Parameters[0].Type))
        {
            if (VectorLoadOf(a[0]) is { } loaded) return loaded;
            var leaves = new List<LLVMValueRef>();
            FloatLeaves(a[0], leaves, at);
            var v = LlvmContext.Null(VectorOf(Floats));
            for (var i = 0; i < leaves.Count; i++) v = _b.InsertElement(v, leaves[i], L.ConstInt(L.I32, i));
            return Raw(v);
        }
        // System.Numerics.Vector's internal helpers over the structs (the indexers, Vector4.AsPlane...), as their IL: a lane index checked
        // against the struct's own lane count (ThrowHelper's ArgumentOutOfRangeException for "index"), a reinterpretation between same-sized structs.
        if (target.ContainingType is { Name: "Vector", Arity: 0 } && a.Length >= 1 && target.Parameters.Length >= 1 && IsNumericsStruct(target.Parameters[0].Type))
        {
            var leaves = new List<LLVMValueRef>();
            FloatLeaves(a[0], leaves, at);
            LLVMValueRef Lanes()
            {
                var v = LlvmContext.Null(VectorOf(Floats));
                for (var i = 0; i < leaves.Count; i++) v = _b.InsertElement(v, leaves[i], L.ConstInt(L.I32, i));
                return v;
            }
            void CheckIndex(LLVMValueRef index)
            {
                var bad = NewBlock("numerics.lane.bad");
                var ok = NewBlock("numerics.lane.ok");
                var br = _b.CondBr(_b.ICmp(LLVMIntPredicate.ULT, index, L.ConstInt(index.Type, leaves.Count)), ok, bad);
                MarkBranchUnlikely(br, trueIsCold: false);
                _b.PositionAtEnd(bad);
                // (Vector4's is a full vector, which RyuJIT expands with its range-check helper: no parameter name)
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values."
                    + (target.Parameters[0].Type.Name == "Vector4" && (target.Name == "GetElement" || !Vector64Accelerated) ? "" : " (Parameter 'index')"));
                _b.PositionAtEnd(ok);
            }
            switch (target.Name)
            {
                case "ToScalar" when a.Length == 1: return leaves[0];
                // (Vector.AsVector4(Vector2) is the vector with zeros after it; AsVector2(Vector4) its first lanes)
                case "AsPlane" or "AsQuaternion" or "AsVector4" or "AsVector3" or "AsVector2" or "AsVector4Unsafe" or "AsVector3Unsafe" when a.Length == 1 && IsNumericsStruct(target.ReturnType):
                {
                    var next = 0;
                    return FromLanes(T.Storage(S(target.ReturnType)), Lanes(), ref next, at);
                }
                case "GetElement" when a.Length == 2:
                    CheckIndex(a[1]);
                    return _b.ExtractElement(Lanes(), a[1]);
                case "WithElement" when a.Length == 3:
                {
                    CheckIndex(a[1]);
                    var next = 0;
                    return FromLanes(a[0].Type, _b.InsertElement(Lanes(), a[2], a[1]), ref next, at);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The struct of floats a load just read (a Vector3 array element, a field), read again as one vector: 16 bytes for Vector4/Quaternion/Plane,
    /// 8 and 4 for a Vector3, 8 for a Vector2, the lanes after it zero. Built from the struct's fields instead, a Vector3 became a scalar load
    /// and a pair load put together with two shuffles (LLVM's split of the aggregate), which made Vector3 arithmetic 1.5x-2x slower than scalar
    /// code. Only when the load is in the current block and nothing after it may write memory, so the second read sees the same bytes.
    /// </summary>
    private LLVMValueRef? VectorLoadOf(LLVMValueRef value)
    {
        if (Native.LLVMIsAInstruction(value).Handle == IntPtr.Zero || Native.LLVMGetInstructionOpcode(value) != LLVMOpcode.Load
            || Native.LLVMGetInstructionParent(value).Handle != _b.InsertBlock.Handle || value.Type.Kind != LLVMTypeKind.Struct)
            return null;
        if (Native.LLVMGetVolatile(value) != 0 || Native.LLVMGetOrdering(value) != LLVMAtomicOrdering.NotAtomic)
            return null;
        for (var i = Native.LLVMGetNextInstruction(value); i.Handle != IntPtr.Zero; i = Native.LLVMGetNextInstruction(i))
            if (Native.LLVMGetInstructionOpcode(i) is LLVMOpcode.Store or LLVMOpcode.Call or LLVMOpcode.Invoke or LLVMOpcode.AtomicRMW
                or LLVMOpcode.AtomicCmpXchg or LLVMOpcode.Fence or LLVMOpcode.CallBr)
                return null;
        var size = _m.Types.Target.SizeOf(value.Type);
        if (size is not (8 or 12 or 16) || !AllFloats(value.Type)) return null;
        var pointer = Native.LLVMGetOperand(value, 0);
        var origAlign = Native.LLVMGetAlignment(value);
        var align = Math.Min(origAlign == 0 ? 1u : origAlign, 4u);
        var f = Floats;
        var v4 = VectorOf(f);
        if (size == 16)
        {
            var v4Load = _b.Load(v4, pointer);
            Native.LLVMSetAlignment(v4Load, align);
            return Raw(v4Load);
        }
        var pairType = Native.LLVMVectorType(L.F32, 2);
        var pair = _b.Load(pairType, pointer);
        Native.LLVMSetAlignment(pair, align);
        // the pair in lanes 0 and 1, zeros after it
        var widened = _b.ShuffleVector(pair, LlvmContext.Null(pairType), Native.LLVMConstVector([.. new[] { 0, 1, 2, 3 }.Select(i => L.ConstInt(L.I32, i))], 4));
        if (size == 12)
        {
            var z = _b.Load(L.F32, _b.Gep(L.I8, pointer, [L.ConstInt(L.I64, 8)]));
            Native.LLVMSetAlignment(z, align);
            widened = _b.InsertElement(widened, z, L.ConstInt(L.I32, 2));
        }
        return Raw(widened);
    }

    private static bool AllFloats(LLVMTypeRef type)
    {
        if (type.Kind == LLVMTypeKind.Float) return true;
        if (type.Kind != LLVMTypeKind.Struct) return false;
        for (uint i = 0, n = Native.LLVMCountStructElementTypes(type); i < n; i++)
            if (!AllFloats(Native.LLVMStructGetTypeAtIndex(type, i))) return false;
        return true;
    }

    private bool TargetIsX86 => _m.Types.Target.Triple.StartsWith("x86_64", StringComparison.Ordinal) || _m.Types.Target.Triple.StartsWith("i686", StringComparison.Ordinal);
    private bool TargetIsWasm => _m.Types.Target.Triple.StartsWith("wasm", StringComparison.Ordinal);

    /// <summary>
    /// Math.Max/Min, MathF.Max/Min, float/double.Max/Min and Vector*.Max/Min on a float scalar or vector: IEEE 754-2019 maximum/minimum
    /// (a NaN operand gives NaN, -0 is below +0) with .NET's choice of NaN when both operands are one, the first (#623). arm64's FMAX/FMIN
    /// give the first; LLVM's x86 expansion of llvm.maximum gives the second (and WebAssembly's f32/f64.max leaves the choice to the engine,
    /// which is the second on x64 hosts), so on x86 and wasm a NaN first operand is selected over the result.
    /// </summary>
    internal LLVMValueRef IeeeMinMax(bool max, LLVMValueRef x, LLVMValueRef y)
    {
        var type = x.Type;
        var element = type.Kind == LLVMTypeKind.Vector ? Native.LLVMGetElementType(type) : type;
        var bits = element.Kind == LLVMTypeKind.Double ? 64 : 32;
        var suffix = type.Kind == LLVMTypeKind.Vector ? $"v{Native.LLVMGetVectorSize(type)}f{bits}" : $"f{bits}";
        var f = _m.Intrinsic($"llvm.{(max ? "maximum" : "minimum")}.{suffix}", type, type, type);
        var result = _b.Call(f.Type, f.Fn, [x, y]);
        return TargetIsX86 || TargetIsWasm ? _b.Select(_b.FCmp(LLVMRealPredicate.UNO, x, x), x, result) : result;
    }

    private LLVMValueRef VectorIntrinsic(string name, SimdElement e, params LLVMValueRef[] typed)
    {
        var vector = VectorOf(e);
        var f = _m.Intrinsic($"llvm.{name}.v{e.Count}f{e.Bits}", vector, [.. typed.Select(_ => vector)]);
        return _b.Call(f.Type, f.Fn, typed);
    }

    /// <summary>
    /// IEEE 754 fused multiply-add (<c>x * y + z</c>) for scalar <c>float</c>/<c>double</c> and SIMD float/double vectors, matching NativeAOT's
    /// NaN propagation on each target at every optimization level (#624):
    /// <list type="bullet">
    /// <item>arm64: <c>fmadd Rd, y, x, z</c> / <c>fmla Vd(z), y, x</c> (priority z, y, x), matching RyuJIT's exact instruction and preventing LLVM
    /// from picking <c>Rn = x</c> or folding <c>fma(1, y, z)</c> into <c>fadd(y, z)</c> (which reverses z/y priority).</item>
    /// <item>x64 with FMA3: <c>vfmadd213*</c> with <c>op1 = x, op2 = y, op3 = z</c> (priority y, x, z), matching RyuJIT and glibc/UCRT's FMA3 path
    /// and preventing LLVM from swapping operands at <c>-O0</c> or commuting to <c>vfmadd132/231</c> at <c>-O2</c>.</item>
    /// <item>wasm32: <c>llvm.fma(y, x, z)</c> plus a <c>z</c>-NaN guard when <c>x</c> and <c>y</c> are ordered (wasi-libc's <c>fma</c> computes
    /// <c>a * b + c</c> when non-finite, which picks <c>a</c> over <c>b</c> and loses <c>z</c>'s NaN payload on <c>0 * inf + NaN</c>).</item>
    /// <item>x64 without FMA3: <c>llvm.fma(x, y, z)</c> (lowers to C runtime <c>fma</c>/<c>fmaf</c>; compile-time folds match via <see cref="NanFolding"/>).</item>
    /// </list>
    /// </summary>
    internal LLVMValueRef EmitFma(LLVMValueRef x, LLVMValueRef y, LLVMValueRef z)
    {
        var type = x.Type;
        var lanes = type.Kind == LLVMTypeKind.Vector ? Native.LLVMGetVectorSize(type) : 0u;
        var element = lanes == 0 ? type : Native.LLVMGetElementType(type);
        var isDouble = element.Kind == LLVMTypeKind.Double;
        var target = _m.Types.Target;
        var widthBits = lanes * (isDouble ? 64u : 32u);
        if (lanes > 0 && widthBits > 128u && !(target.IsX86_64 && (widthBits == 256u && target.HasX86Fma || widthBits == 512u && target.HasX86Feature("avx512f") && target.HasX86Feature("fma"))))
        {
            var half = lanes / 2;
            var loMask = Native.LLVMConstVector([.. Enumerable.Range(0, (int)half).Select(i => L.ConstInt(L.I32, i))], half);
            var hiMask = Native.LLVMConstVector([.. Enumerable.Range((int)half, (int)half).Select(i => L.ConstInt(L.I32, i))], half);
            var joinMask = Native.LLVMConstVector([.. Enumerable.Range(0, (int)lanes).Select(i => L.ConstInt(L.I32, i))], lanes);
            var poison = Native.LLVMGetPoison(type);
            var lo = EmitFma(_b.ShuffleVector(x, poison, loMask), _b.ShuffleVector(y, poison, loMask), _b.ShuffleVector(z, poison, loMask));
            var hi = EmitFma(_b.ShuffleVector(x, poison, hiMask), _b.ShuffleVector(y, poison, hiMask), _b.ShuffleVector(z, poison, hiMask));
            return _b.ShuffleVector(lo, hi, joinMask);
        }
        LLVMValueRef PureAsm(string text, string constraints, LLVMValueRef[] args)
        {
            var fnType = L.FunctionType(type, type, type, type);
            var call = _b.Call(fnType, InlineAssembly(fnType, text, constraints), args);
            foreach (var attr in (ReadOnlySpan<string>)["memory", "nounwind", "willreturn"])
                Native.LLVMAddCallSiteAttribute(call, uint.MaxValue, Native.LLVMCreateEnumAttribute(L.Ref, Native.LLVMGetEnumAttributeKindForName(attr, (nuint)attr.Length), 0));
            return call;
        }
        if (target.IsAArch64)
        {
            if (lanes <= 1)
            {
                var reg = isDouble ? "d" : "s";
                return PureAsm($"fmadd ${{0:{reg}}}, ${{2:{reg}}}, ${{1:{reg}}}, ${{3:{reg}}}", "=w,w,w,w", [x, y, z]);
            }
            var shape = $"{lanes}{(isDouble ? "d" : "s")}";
            return PureAsm($"fmla $0.{shape}, $2.{shape}, $3.{shape}", "=w,0,w,w", [z, y, x]);
        }
        if (target.HasX86Fma)
        {
            var suffix = (lanes == 0 ? "s" : "p") + (isDouble ? "d" : "s");
            var reg = widthBits == 512u ? "v" : "x";
            return PureAsm($"vfmadd213{suffix} $3, $2, $0", $"={reg},0,{reg},{reg}", [x, y, z]);
        }
        if (NanFolding.TryFoldFma(x, y, z) is var folded && !folded.IsNull)
            return folded;
        var llvmSuffix = (lanes == 0 ? "" : $"v{lanes}") + (isDouble ? "f64" : "f32");
        var intrinsic = _m.Intrinsic("llvm.fma." + llvmSuffix, type, type, type, type);
        if (target.IsWasm)
        {
            var result = _b.Call(intrinsic.Type, intrinsic.Fn, [y, x, z]);
            var xyOrdered = _b.FCmp(LLVMRealPredicate.ORD, x, y);
            var zNaN = _b.FCmp(LLVMRealPredicate.UNO, z, z);
            var intEl = isDouble ? L.I64 : L.I32;
            var intType = lanes == 0 ? intEl : Native.LLVMVectorType(intEl, lanes);
            var quietScalar = L.ConstInt(intEl, isDouble ? 1L << 51 : 1L << 22);
            LLVMValueRef quietBit;
            if (lanes == 0) quietBit = quietScalar;
            else
            {
                var quietValues = new LLVMValueRef[lanes];
                Array.Fill(quietValues, quietScalar);
                quietBit = Native.LLVMConstVector(quietValues, lanes);
            }
            var quietZ = _b.Cast(LLVMOpcode.BitCast, _b.BinOp(LLVMOpcode.Or, _b.Cast(LLVMOpcode.BitCast, z, intType), quietBit), type);
            return _b.Select(_b.BinOp(LLVMOpcode.And, xyOrdered, zNaN), quietZ, result);
        }
        return _b.Call(intrinsic.Type, intrinsic.Fn, [x, y, z]);
    }

    /// <summary>A float constant in every lane, from its bits (so NaN keeps .NET's payload: float.NaN is 0xFFC00000).</summary>
    private LLVMValueRef SplatBits(SimdElement e, long bits) =>
        Raw(Splat(_b.Cast(LLVMOpcode.BitCast, L.ConstInt(e.Bits == 32 ? L.I32 : L.I64, bits), e.Llvm), e));

    /// <summary>The lanes added pairwise ((a0 + a1) + (a2 + a3)), as the hardware's horizontal add (DPPS, FADDP) does. Integer addition wraps identically in any order, so llvm.vector.reduce.add lets LLVM emit psadbw/addv.</summary>
    private LLVMValueRef PairwiseSum(LLVMValueRef typed, SimdElement e)
    {
        if (!e.IsFloat)
        {
            if (e.Count == 1) return _b.ExtractElement(typed, L.ConstInt(L.I32, 0));
            var vector = VectorOf(e);
            var f = _m.Intrinsic($"llvm.vector.reduce.add.v{e.Count}i{e.Bits}", e.Llvm, vector);
            return _b.Call(f.Type, f.Fn, [typed]);
        }
        var lanes = Enumerable.Range(0, e.Count).Select(i => _b.ExtractElement(typed, L.ConstInt(L.I32, i))).ToList();
        while (lanes.Count > 1)
            lanes = [.. Enumerable.Range(0, lanes.Count / 2).Select(i => _b.BinOp(LLVMOpcode.FAdd, lanes[2 * i], lanes[2 * i + 1]))];
        return lanes[0];
    }

    private LLVMValueRef Dot(LLVMValueRef rawA, LLVMValueRef rawB, SimdElement e) =>
        PairwiseSum(_b.BinOp(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, View(rawA, e), View(rawB, e)), e);

    private LLVMValueRef ScalarSqrt(LLVMValueRef x, SimdElement e)
    {
        var f = _m.Intrinsic($"llvm.sqrt.f{e.Bits}", e.Llvm, e.Llvm);
        return _b.Call(f.Type, f.Fn, [x]);
    }

    private LLVMValueRef Mask(LLVMValueRef lanes, SimdElement e) => Raw(_b.Cast(LLVMOpcode.SExt, lanes, IntVectorOf(e)));

    private LLVMValueRef FloatMask(LLVMRealPredicate predicate, LLVMValueRef typedA, LLVMValueRef typedB, SimdElement e) => Mask(_b.FCmp(predicate, typedA, typedB), e);

    private LLVMValueRef IsNaNMask(LLVMValueRef raw, SimdElement e) => FloatMask(LLVMRealPredicate.UNO, View(raw, e), View(raw, e), e);

    /// <summary>The lanes whose sign bit is set (negative zero and negative NaNs included), as IsNegative is in .NET.</summary>
    private LLVMValueRef SignMask(LLVMValueRef raw, SimdElement e) =>
        Mask(_b.ICmp(LLVMIntPredicate.SLT, IntView(raw, e), LlvmContext.Null(IntVectorOf(e))), e);

    /// <summary>A shuffle of two vectors' lanes by constant indices (0..Count-1 the first's, Count.. the second's).</summary>
    private LLVMValueRef Permute(LLVMValueRef rawA, LLVMValueRef rawB, SimdElement e, params ReadOnlySpan<int> indices)
    {
        var mask = new LLVMValueRef[indices.Length];
        for (var i = 0; i < indices.Length; i++) mask[i] = L.ConstInt(L.I32, indices[i]);
        return Raw(_b.ShuffleVector(View(rawA, e), View(rawB, e), Native.LLVMConstVector(mask, (uint)indices.Length)));
    }

    /// <summary>The floating-point (and generic) Vector128 members the System.Numerics IL reaches, or null for the others.</summary>
    private LLVMValueRef? TrySimdFloat(string name, IMethodSymbol target, SimdElement e, LLVMValueRef[] a, IOperation at)
    {
        LLVMValueRef Typed(int i) => View(a[i], e);
        LLVMValueRef Float(string intrinsic, params int[] operands) => Raw(VectorIntrinsic(intrinsic, e, [.. operands.Select(Typed)]));
        LLVMValueRef Minimum(LLVMValueRef x, LLVMValueRef y) => Raw(IeeeMinMax(false, View(x, e), View(y, e)));
        LLVMValueRef Maximum(LLVMValueRef x, LLVMValueRef y) => Raw(IeeeMinMax(true, View(x, e), View(y, e)));
        // MinNative/MaxNative are the platform's instruction: MINPS/MAXPS on x64 (the second operand unless the first is strictly smaller/greater,
        // which is CoreLib's portable IL too), FMIN/FMAX (IEEE 754 minimum/maximum) on arm64. Through a delegate (a method group), NativeAOT
        // runs the method's IL instead, CoreLib's portable body, on arm64 too (#626).
        var instruction = _m.Types.Target.IsAArch64 && !InLibraryDelegateThunk;
        LLVMValueRef MinNative(LLVMValueRef x, LLVMValueRef y) =>
            instruction ? Minimum(x, y) : Select(FloatMask(LLVMRealPredicate.OLT, View(x, e), View(y, e), e), x, y);
        LLVMValueRef MaxNative(LLVMValueRef x, LLVMValueRef y) =>
            instruction ? Maximum(x, y) : Select(FloatMask(LLVMRealPredicate.OGT, View(x, e), View(y, e), e), x, y);
        LLVMValueRef IntMinMax(bool min, LLVMValueRef x, LLVMValueRef y) => Select(Compare(e, min ? "lt" : "gt", x, y), x, y);
        LLVMValueRef Fma(LLVMValueRef x, LLVMValueRef y, LLVMValueRef z) =>
            e.IsFloat ? Raw(EmitFma(View(x, e), View(y, e), View(z, e)))
                : Raw(_b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Mul, View(x, e), View(y, e)), View(z, e)));
        LLVMValueRef MultiplyAddEstimate(LLVMValueRef x, LLVMValueRef y, LLVMValueRef z) =>
            !e.IsFloat || _m.Types.Target.FusedMultiplyAddEstimate ? Fma(x, y, z)
                : Raw(_b.BinOp(LLVMOpcode.FAdd, _b.BinOp(LLVMOpcode.FMul, View(x, e), View(y, e)), View(z, e)));
        LLVMValueRef One() => e.IsFloat ? Raw(Splat(LlvmContext.ConstReal(e.Llvm, 1), e)) : Raw(Splat(L.ConstInt(e.Llvm, 1), e));
        LLVMValueRef Bits(long single, long dbl) => SplatBits(e, e.Bits == 32 ? single : dbl);
        LLVMValueRef Abs(LLVMValueRef x) => e.IsFloat ? Raw(VectorIntrinsic("fabs", e, View(x, e)))
            : !e.IsSigned ? x : Select(Compare(e, "lt", x, LlvmContext.Null(RawOf(e))), Raw(_b.Neg(View(x, e))), x);
        // The magnitude family, lane-wise as CoreLib's scalar and VectorMath code: the smaller (larger) magnitude, the negative (positive) one of
        // equal magnitudes, NaN propagated (Min/MaxMagnitude) or ignored (the *Number forms).
        LLVMValueRef Magnitude(bool min, bool number)
        {
            var (x, y) = (a[0], a[1]);
            var (ax, ay) = (View(Abs(x), e), View(Abs(y), e));
            var pickX = FloatMask(min ? LLVMRealPredicate.OLT : LLVMRealPredicate.OGT, ax, ay, e);
            pickX = _b.BinOp(LLVMOpcode.Or, pickX, number ? IsNaNMask(y, e) : IsNaNMask(x, e));
            var equal = FloatMask(LLVMRealPredicate.OEQ, ax, ay, e);
            // equal magnitudes: Min takes x when x is negative, Max takes x when x is not negative
            var tie = min ? SignMask(x, e) : _b.Not(SignMask(x, e));
            pickX = _b.BinOp(LLVMOpcode.Or, pickX, _b.BinOp(LLVMOpcode.And, equal, tie));
            return Select(pickX, x, y);
        }
        // MinNumber/MaxNumber: IEEE 754 minimumNumber/maximumNumber: a NaN operand gives the other, -0 is smaller than +0.
        // On arm64, FMINNM/FMAXNM match .NET 11 (RyuJIT emits AdvSimd.MinNumber/MaxNumber directly: -0 < +0, quiet NaN yields the other,
        // two NaNs yield the first); emitted as pure inline asm because LLVM 18's llvm.minnum/maxnum and llvm.aarch64.neon.fminnm/fmaxnm
        // constant-fold (+0, -0) with unspecified sign (matching IEEE 754-2008 minNum rather than 2019 minimumNumber).
        LLVMValueRef Number(bool min)
        {
            if (_m.Types.Target.IsAArch64 && e.Width <= 128)
            {
                var vector = VectorOf(e);
                var instruction = min ? "fminnm" : "fmaxnm";
                var text = e.Count == 1
                    ? $"{instruction} ${{0:d}}, ${{1:d}}, ${{2:d}}"
                    : $"{instruction} $0.{e.Count}{(e.Bits == 64 ? "d" : "s")}, $1.{e.Count}{(e.Bits == 64 ? "d" : "s")}, $2.{e.Count}{(e.Bits == 64 ? "d" : "s")}";
                var fnType = L.FunctionType(vector, vector, vector);
                var call = _b.Call(fnType, InlineAssembly(fnType, text, "=w,w,w"), [Typed(0), Typed(1)]);
                foreach (var attr in (ReadOnlySpan<string>)["memory", "nounwind", "willreturn"])
                    Native.LLVMAddCallSiteAttribute(call, uint.MaxValue, Native.LLVMCreateEnumAttribute(L.Ref, Native.LLVMGetEnumAttributeKindForName(attr, (nuint)attr.Length), 0));
                return Raw(call);
            }
            var r = min ? Minimum(a[0], a[1]) : Maximum(a[0], a[1]);
            r = Select(IsNaNMask(a[0], e), a[1], r);
            return Select(IsNaNMask(a[1], e), a[0], r);
        }

        if (!e.IsFloat)
        {
            switch (name)
            {
                case "Abs" when a.Length == 1: return Abs(a[0]);
                case "MinNative" or "MinNumber" when a.Length == 2: return IntMinMax(true, a[0], a[1]);
                case "MaxNative" or "MaxNumber" when a.Length == 2: return IntMinMax(false, a[0], a[1]);
                case "Clamp" or "ClampNative" when a.Length == 3: return IntMinMax(true, IntMinMax(false, a[0], a[1]), a[2]);
                case "MultiplyAddEstimate" or "FusedMultiplyAdd" when a.Length == 3: return Fma(a[0], a[1], a[2]); // integers: a * b + c
                case "Dot" when a.Length == 2: return Dot(a[0], a[1], e);
                case "get_One": return One();
                case "IsZero" when a.Length == 1: return Compare(e, "eq", a[0], LlvmContext.Null(RawOf(e)));
                case "IsNegative" when a.Length == 1: return e.IsSigned ? SignMask(a[0], e) : LlvmContext.Null(RawOf(e));
                case "IsPositive" when a.Length == 1: return e.IsSigned ? _b.Not(SignMask(a[0], e)) : ConstAllOnes(e);
                case "IsNaN" or "IsInfinity" or "IsPositiveInfinity" or "IsNegativeInfinity" or "IsSubnormal" when a.Length == 1: return LlvmContext.Null(RawOf(e));
                case "IsFinite" or "IsInteger" when a.Length == 1: return ConstAllOnes(e);
                case "IsNormal" when a.Length == 1: return _b.Not(Compare(e, "eq", a[0], LlvmContext.Null(RawOf(e))));
                case "IsEvenInteger" when a.Length == 1: return Compare(e, "eq", _b.BinOp(LLVMOpcode.And, a[0], One()), LlvmContext.Null(RawOf(e)));
                case "IsOddInteger" when a.Length == 1: return Compare(e, "eq", _b.BinOp(LLVMOpcode.And, a[0], One()), One());
                case "ConvertToInt32" or "ConvertToUInt32" or "ConvertToInt64" or "ConvertToUInt64"
                    or "ConvertToInt32Native" or "ConvertToUInt32Native" or "ConvertToInt64Native" or "ConvertToUInt64Native"
                    when a.Length == 1 && target.Parameters[0].Type is INamedTypeSymbol srcVec && IsSimdStruct(srcVec):
                {
                    var source = ElementOfVector(srcVec, at);
                    if (!source.IsFloat || source.Count != e.Count || source.Bits != e.Bits) return null;
                    var isNative = name.EndsWith("Native", StringComparison.Ordinal);
                    var srcVal = View(a[0], source);
                    if (!isNative || !TargetIsX86)
                    {
                        var intrinsic = e.IsSigned ? "fptosi.sat" : "fptoui.sat";
                        var f = _m.Intrinsic($"llvm.{intrinsic}.v{e.Count}i{e.Bits}.v{source.Count}f{source.Bits}", VectorOf(e), VectorOf(source));
                        return Raw(_b.Call(f.Type, f.Fn, [srcVal]));
                    }
                    // x86-64 ConvertTo*Native matches .NET 11: NaN/Inf/out-of-range lanes produce int.MinValue / long.MinValue
                    // for signed targets and uint.MaxValue / ulong.MaxValue for unsigned targets (avoid poison via masked input).
                    var loBound = e.IsSigned
                        ? Splat(LlvmContext.ConstReal(source.Llvm, e.Bits == 32 ? -2147483648.0 : -9223372036854775808.0), source)
                        : Splat(LlvmContext.ConstReal(source.Llvm, 0.0), source);
                    var hiBound = Splat(LlvmContext.ConstReal(source.Llvm,
                        e.Bits == 32 ? (e.IsSigned ? 2147483648.0 : 4294967296.0)
                                     : (e.IsSigned ? 9223372036854775808.0 : 18446744073709551616.0)), source);
                    var geLo = _b.FCmp(LLVMRealPredicate.OGE, srcVal, loBound);
                    var ltHi = _b.FCmp(LLVMRealPredicate.OLT, srcVal, hiBound);
                    var inRange = _b.BinOp(LLVMOpcode.And, geLo, ltHi);
                    var zeroF = Splat(LlvmContext.ConstReal(source.Llvm, 0.0), source);
                    var safeF = _b.Select(inRange, srcVal, zeroF);
                    var converted = _b.Cast(e.IsSigned ? LLVMOpcode.FPToSI : LLVMOpcode.FPToUI, safeF, VectorOf(e));
                    var sentinelVal = e.IsSigned
                        ? unchecked((ulong)(e.Bits == 32 ? (long)int.MinValue : long.MinValue))
                        : (e.Bits == 32 ? uint.MaxValue : ulong.MaxValue);
                    var sentinel = Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(e.Llvm, (long)sentinelVal), e.Count)], (uint)e.Count);
                    return Raw(_b.Select(inRange, converted, sentinel));
                }
                case "ConcatLowerLower" or "ConcatUpperUpper" or "ZipLower" or "ZipUpper" or "UnzipEven" or "UnzipOdd" when e.Count == 4: break;
                default: return null;
            }
        }
        switch (name)
        {
            case "get_One": return One();
            case "get_NaN": return Bits(unchecked((int)0xFFC00000), unchecked((long)0xFFF8000000000000));
            case "get_PositiveInfinity": return Bits(0x7F800000, 0x7FF0000000000000);
            case "get_NegativeInfinity": return Bits(unchecked((int)0xFF800000), unchecked((long)0xFFF0000000000000));
            case "get_NegativeZero": return Bits(unchecked((int)0x80000000), unchecked((long)0x8000000000000000));
            case "get_Epsilon": return Bits(1, 1);
            case "get_E": return Bits(BitConverter.SingleToInt32Bits(MathF.E), BitConverter.DoubleToInt64Bits(Math.E));
            case "get_Pi": return Bits(BitConverter.SingleToInt32Bits(MathF.PI), BitConverter.DoubleToInt64Bits(Math.PI));
            case "get_Tau": return Bits(BitConverter.SingleToInt32Bits(MathF.Tau), BitConverter.DoubleToInt64Bits(Math.Tau));
            case "Abs" when a.Length == 1: return Abs(a[0]);
            case "Sqrt" or "SquareRoot" when a.Length == 1: return Float("sqrt", 0);
            case "Floor" when a.Length == 1: return Float("floor", 0);
            case "Ceiling" when a.Length == 1: return Float("ceil", 0);
            case "Truncate" when a.Length == 1: return Float("trunc", 0);
            case "Round" when a.Length == 1: return Float("roundeven", 0); // ROUNDPS / FRINTN: to nearest, ties to even
            case "CopySign" when a.Length == 2: return Float("copysign", 0, 1);
            case "FusedMultiplyAdd" when a.Length == 3: return Fma(a[0], a[1], a[2]);
            // Fused where NativeAOT's instruction set has FMA (arm64; x64 only with a CPU named by --cpu/--features), a multiply then an add
            // elsewhere, as the scalar float/double.MultiplyAddEstimate (Intrinsics.cs, TargetMachine.FusedMultiplyAddEstimate).
            case "MultiplyAddEstimate" when a.Length == 3: return MultiplyAddEstimate(a[0], a[1], a[2]);
            case "Lerp" when a.Length == 3: // VectorMath.Lerp: MultiplyAddEstimate(x, One - amount, y * amount)
                return MultiplyAddEstimate(a[0], Raw(_b.BinOp(LLVMOpcode.FSub, View(One(), e), Typed(2))), Raw(_b.BinOp(LLVMOpcode.FMul, Typed(1), Typed(2))));
            case "Min" when a.Length == 2: return Minimum(a[0], a[1]);
            case "Max" when a.Length == 2: return Maximum(a[0], a[1]);
            case "MinNative" when a.Length == 2: return MinNative(a[0], a[1]);
            case "MaxNative" when a.Length == 2: return MaxNative(a[0], a[1]);
            case "MinNumber" when a.Length == 2: return Number(true);
            case "MaxNumber" when a.Length == 2: return Number(false);
            case "MinMagnitude" when a.Length == 2: return Magnitude(true, false);
            case "MaxMagnitude" when a.Length == 2: return Magnitude(false, false);
            case "MinMagnitudeNumber" when a.Length == 2: return Magnitude(true, true);
            case "MaxMagnitudeNumber" when a.Length == 2: return Magnitude(false, true);
            case "Clamp" when a.Length == 3: return Minimum(Maximum(a[0], a[1]), a[2]);
            case "ClampNative" when a.Length == 3: return MinNative(MaxNative(a[0], a[1]), a[2]);
            case "Dot" when a.Length == 2: return Dot(a[0], a[1], e);
            case "LengthSquared" when a.Length == 1: return Dot(a[0], a[0], e);
            case "Length" when a.Length == 1: return ScalarSqrt(Dot(a[0], a[0], e), e);
            case "DistanceSquared" or "Distance" when a.Length == 2:
            {
                var d = Raw(_b.BinOp(LLVMOpcode.FSub, Typed(0), Typed(1)));
                var squared = Dot(d, d, e);
                return name == "Distance" ? ScalarSqrt(squared, e) : squared;
            }
            case "Normalize" when a.Length == 1: return Raw(_b.BinOp(LLVMOpcode.FDiv, Typed(0), Splat(ScalarSqrt(Dot(a[0], a[0], e), e), e)));
            case "Divide" or "op_Division" when a.Length == 2 && a[1].Type == e.Llvm: return Raw(_b.BinOp(LLVMOpcode.FDiv, Typed(0), Splat(a[1], e)));
            case "IsNaN" when a.Length == 1: return IsNaNMask(a[0], e);
            case "IsNegative" when a.Length == 1: return SignMask(a[0], e);
            case "IsPositive" when a.Length == 1: return _b.Not(SignMask(a[0], e));
            case "IsZero" when a.Length == 1: return FloatMask(LLVMRealPredicate.OEQ, Typed(0), LlvmContext.Null(VectorOf(e)), e);
            case "IsFinite" when a.Length == 1:
                return FloatMask(LLVMRealPredicate.OLT, View(Abs(a[0]), e), View(Bits(0x7F800000, 0x7FF0000000000000), e), e);
            case "IsInfinity" when a.Length == 1:
                return FloatMask(LLVMRealPredicate.OEQ, View(Abs(a[0]), e), View(Bits(0x7F800000, 0x7FF0000000000000), e), e);
            case "IsPositiveInfinity" when a.Length == 1: return FloatMask(LLVMRealPredicate.OEQ, Typed(0), View(Bits(0x7F800000, 0x7FF0000000000000), e), e);
            case "IsNegativeInfinity" when a.Length == 1:
                return FloatMask(LLVMRealPredicate.OEQ, Typed(0), View(Bits(unchecked((int)0xFF800000), unchecked((long)0xFFF0000000000000)), e), e);
            case "IsInteger" when a.Length == 1: // finite and equal to its truncation
                return _b.BinOp(LLVMOpcode.And, FloatMask(LLVMRealPredicate.OEQ, VectorIntrinsic("trunc", e, Typed(0)), Typed(0), e),
                    FloatMask(LLVMRealPredicate.OLT, View(Abs(a[0]), e), View(Bits(0x7F800000, 0x7FF0000000000000), e), e));
            case "IsNormal" or "IsSubnormal" when a.Length == 1:
            {
                var magnitude = View(Abs(a[0]), e);
                var smallestNormal = View(Bits(0x00800000, 0x0010000000000000), e);
                var infinity = View(Bits(0x7F800000, 0x7FF0000000000000), e);
                return name == "IsNormal"
                    ? _b.BinOp(LLVMOpcode.And, FloatMask(LLVMRealPredicate.OGE, magnitude, smallestNormal, e), FloatMask(LLVMRealPredicate.OLT, magnitude, infinity, e))
                    : _b.BinOp(LLVMOpcode.And, FloatMask(LLVMRealPredicate.OLT, magnitude, smallestNormal, e), FloatMask(LLVMRealPredicate.ONE, magnitude, LlvmContext.Null(VectorOf(e)), e));
            }
            case "ConvertToDouble" or "ConvertToSingle" when a.Length == 1 && target.Parameters[0].Type is INamedTypeSymbol srcVec
                && (IsSimdStruct(srcVec) || IsVector64Struct(srcVec)):
            {
                var source = ElementOfVector(srcVec, at);
                if (source.Count != e.Count) return null;
                if (source.IsFloat && source.Bits == e.Bits) return a[0];
                var opcode = source.IsFloat ? (source.Bits < e.Bits ? LLVMOpcode.FPExt : LLVMOpcode.FPTrunc)
                    : (source.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP);
                return Raw(_b.Cast(opcode, View(a[0], source), VectorOf(e)));
            }
            case "op_LeftShift" or "op_RightShift" or "op_UnsignedRightShift" or "ShiftLeft" or "ShiftRightArithmetic" or "ShiftRightLogical" when a.Length == 2:
                return null; // shifts of float lanes: no lowering (explicit diagnostic)
        }
        if (e.Count != 4) return null;
        return name switch
        {
            // the lane permutations Matrix4x4's transpose and inverse use
            "ConcatLowerLower" => Permute(a[0], a[1], e, 0, 1, 4, 5),
            "ConcatUpperUpper" => Permute(a[0], a[1], e, 2, 3, 6, 7),
            "ZipLower" => Permute(a[0], a[1], e, 0, 4, 1, 5),
            "ZipUpper" => Permute(a[0], a[1], e, 2, 6, 3, 7),
            "UnzipEven" => Permute(a[0], a[1], e, 0, 2, 4, 6),
            "UnzipOdd" => Permute(a[0], a[1], e, 1, 3, 5, 7),
            _ => null,
        };
    }
}
