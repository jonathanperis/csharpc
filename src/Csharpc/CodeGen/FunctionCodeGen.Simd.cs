using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// <c>Vector128&lt;T&gt;</c> (and <c>System.Numerics.Vector&lt;T&gt;</c> at the same 16 bytes) on LLVM vectors (issue #252). A Vector128 is a <c>&lt;16 x i8&gt;</c> whatever its element type; an operation views it as
/// <c>&lt;N x T&gt;</c> by bitcast and returns it as <c>&lt;16 x i8&gt;</c> again, so <c>As&lt;T, U&gt;</c> and the <c>AsByte</c> family are the identity.
/// The framework's span helpers (<c>SpanHelpers.IndexOfValueType</c>, <c>IndexOfAny</c>, <c>SequenceEqual</c>...) test
/// <c>Vector128.IsHardwareAccelerated</c> and then run their vector path, which this serves for both front-ends: <see cref="TrySimdCall"/>
/// (the <c>Vector128</c> statics, the operators and instance members of <c>Vector128&lt;T&gt;</c>) and <see cref="TrySimdProperty"/>
/// (<c>Zero</c>, <c>AllBitsSet</c>, <c>Count</c>). Vector64/256/512 stay opaque bytes and their <c>IsHardwareAccelerated</c> false (the baseline
/// of x86-64 and arm64 is 128 bits; NativeAOT's default x64 target is the same). The ISA classes are FunctionCodeGen.X86Isa.cs. A member
/// without a lowering is an explicit diagnostic.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>Whether the target has a 128-bit vector unit csharpc uses: x86-64 (SSE2) and arm64 (NEON); wasm32 keeps the scalar paths.</summary>
    internal static bool Vector128Accelerated { get; set; }

    internal static bool TargetHasVector128(string triple) =>
        triple.StartsWith("x86_64", StringComparison.Ordinal) || triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal);

    /// <summary>
    /// Whether Vector64&lt;T&gt; is an 8-byte LLVM vector with the same operations as Vector128 (arm64, whose NativeAOT default reports it accelerated),
    /// rather than opaque bytes with the few operations of <see cref="TryVector64"/>.
    /// </summary>
    internal static bool Vector64Accelerated { get; set; }

    internal static bool TargetHasVector64(string triple) =>
        triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal);

    /// <summary>Whether Vector256&lt;T&gt; is hardware-accelerated (explicit x86-64 target with AVX2).</summary>
    internal static bool Vector256Accelerated { get; set; }

    /// <summary>Whether Vector512&lt;T&gt; is hardware-accelerated (explicit x86-64 target with AVX-512 F/CD/BW/DQ/VL).</summary>
    internal static bool Vector512Accelerated { get; set; }

    /// <summary>Width in bits of System.Numerics.Vector&lt;T&gt;: 256 on AVX2 x86-64 targets (matching NativeAOT v3/v4), else 128.</summary>
    internal static int VectorWidthBits { get; set; } = 128;

    private readonly record struct SimdElement(ITypeSymbol Type, LLVMTypeRef Llvm, int Bits, bool IsFloat, bool IsSigned, int Width = 128)
    {
        public int Count => Width / Bits;
    }

    private static bool InIntrinsicsNamespace(INamedTypeSymbol type) =>
        type.ContainingNamespace is { Name: "Intrinsics", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };

    /// <summary>System.Numerics.Vector / Vector&lt;T&gt;: 16 bytes here (NativeAOT's default on x64 and arm64), so the same lowering as Vector128.</summary>
    internal static bool InNumericsNamespace(INamedTypeSymbol type) =>
        type.ContainingNamespace is { Name: "Numerics", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

    internal static bool IsVector64Struct(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector64", Arity: 1 } n && InIntrinsicsNamespace(n);
    internal static bool IsVector256Struct(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector256", Arity: 1 } n && InIntrinsicsNamespace(n);
    internal static bool IsVector512Struct(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector512", Arity: 1 } n && InIntrinsicsNamespace(n);
    private static bool IsVector256Class(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector256", Arity: 0 } n && InIntrinsicsNamespace(n);
    private static bool IsVector512Class(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector512", Arity: 0 } n && InIntrinsicsNamespace(n);
    private static bool IsNumericsVectorStruct(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector", Arity: 1, ContainingType: null } v && InNumericsNamespace(v);

    /// <summary>Vector128&lt;T&gt;, Vector256&lt;T&gt;, Vector512&lt;T&gt;, Vector&lt;T&gt;, and on arm64 Vector64&lt;T&gt;: the types lowered onto LLVM vectors.</summary>
    internal static bool IsSimdStruct(ITypeSymbol? type, TargetMachine target) =>
        type is INamedTypeSymbol { Name: "Vector128", Arity: 1 } n && InIntrinsicsNamespace(n)
        || IsVector256Struct(type)
        || IsVector512Struct(type)
        || target.IsAArch64 && IsVector64Struct(type)
        || IsNumericsVectorStruct(type);

    private static bool IsSimdStruct(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "Vector128", Arity: 1 } n && InIntrinsicsNamespace(n)
        || IsVector256Struct(type)
        || IsVector512Struct(type)
        || Vector64Accelerated && IsVector64Struct(type)
        || IsNumericsVectorStruct(type);

    private static bool IsSimdClass(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "Vector128", Arity: 0 } n && InIntrinsicsNamespace(n)
        || IsVector256Class(type)
        || IsVector512Class(type)
        || Vector64Accelerated && IsVector64Class(type)
        || type is INamedTypeSymbol { Name: "Vector", Arity: 0, ContainingType: null } v && InNumericsNamespace(v);

    internal static bool IsSupportedVectorElement(ITypeSymbol type) => type.SpecialType is
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16
        or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double;

    private SimdElement ElementOf(ITypeSymbol type, IOperation? at = null)
    {
        type = S(type);
        var pointer = (int)T.PointerSize * 8;
        return type.SpecialType switch
        {
            SpecialType.System_Byte => new(type, L.I8, 8, false, false),
            SpecialType.System_SByte => new(type, L.I8, 8, false, true),
            SpecialType.System_UInt16 => new(type, L.I16, 16, false, false),
            SpecialType.System_Int16 => new(type, L.I16, 16, false, true),
            SpecialType.System_UInt32 => new(type, L.I32, 32, false, false),
            SpecialType.System_Int32 => new(type, L.I32, 32, false, true),
            SpecialType.System_UInt64 => new(type, L.I64, 64, false, false),
            SpecialType.System_Int64 => new(type, L.I64, 64, false, true),
            SpecialType.System_Single => new(type, L.F32, 32, true, true),
            SpecialType.System_Double => new(type, L.F64, 64, true, true),
            SpecialType.System_UIntPtr => new(type, pointer == 64 ? L.I64 : L.I32, pointer, false, false),
            SpecialType.System_IntPtr => new(type, pointer == 64 ? L.I64 : L.I32, pointer, false, true),
            _ => throw CompileError.Unsupported($"Vector128<{type}>: the element type is not supported (as in .NET)", at),
        };
    }

    /// <summary>The element of a vector type (<see cref="IsSimdStruct"/>), with the vector's width.</summary>
    private SimdElement ElementOfVector(INamedTypeSymbol vector, IOperation? at = null)
    {
        var e = ElementOf(vector.TypeArguments[0], at);
        return IsVector64Struct(vector) ? e with { Width = 64 }
            : IsVector256Struct(vector) ? e with { Width = 256 }
            : IsVector512Struct(vector) ? e with { Width = 512 }
            : IsNumericsVectorStruct(vector) ? e with { Width = VectorWidthBits }
            : e;
    }

    private LLVMTypeRef VectorOf(SimdElement e) => Native.LLVMVectorType(e.Llvm, (uint)e.Count);
    private LLVMTypeRef IntVectorOf(SimdElement e) => Native.LLVMVectorType(e.Bits switch { 8 => L.I8, 16 => L.I16, 32 => L.I32, _ => L.I64 }, (uint)e.Count);
    private LLVMTypeRef RawVector => Native.LLVMVectorType(L.I8, 16);
    private LLVMTypeRef RawVector64 => Native.LLVMVectorType(L.I8, 8);
    private LLVMTypeRef RawVector256 => Native.LLVMVectorType(L.I8, 32);
    private LLVMTypeRef RawVector512 => Native.LLVMVectorType(L.I8, 64);
    private LLVMTypeRef RawOf(SimdElement e) => e.Width switch { 64 => RawVector64, 256 => RawVector256, 512 => RawVector512, _ => RawVector };

    private LLVMTypeRef Vector256PairType => LlvmContext.Array(RawVector, 2);
    private LLVMTypeRef Vector512QuadType => LlvmContext.Array(RawVector, 4);

    private LLVMValueRef ToFlat256(LLVMValueRef value) => ToFlatWide(value);
    private LLVMValueRef FromFlat256(LLVMValueRef flat) => FromFlatWide(flat);

    private LLVMValueRef ToFlatWide(LLVMValueRef value)
    {
        if (T.Target.IsX86_64 || value.Handle == IntPtr.Zero) return value;
        if (value.Type == Vector256PairType)
        {
            var lo = _b.ExtractValue(value, 0);
            var hi = _b.ExtractValue(value, 1);
            return ShuffleConst(lo, hi, [.. Enumerable.Range(0, 32)]);
        }
        if (value.Type == Vector512QuadType)
        {
            var c0 = _b.ExtractValue(value, 0);
            var c1 = _b.ExtractValue(value, 1);
            var c2 = _b.ExtractValue(value, 2);
            var c3 = _b.ExtractValue(value, 3);
            var lo = ShuffleConst(c0, c1, [.. Enumerable.Range(0, 32)]);
            var hi = ShuffleConst(c2, c3, [.. Enumerable.Range(0, 32)]);
            return ShuffleConst(lo, hi, [.. Enumerable.Range(0, 64)]);
        }
        return value;
    }

    private LLVMValueRef FromFlatWide(LLVMValueRef flat)
    {
        if (T.Target.IsX86_64 || flat.Handle == IntPtr.Zero) return flat;
        if (flat.Type == RawVector256)
        {
            var poison = Native.LLVMGetPoison(RawVector256);
            var lo = ShuffleConst(flat, poison, [.. Enumerable.Range(0, 16)]);
            var hi = ShuffleConst(flat, poison, [.. Enumerable.Range(16, 16)]);
            var arr = Native.LLVMGetPoison(Vector256PairType);
            arr = _b.InsertValue(arr, lo, 0);
            return _b.InsertValue(arr, hi, 1);
        }
        if (flat.Type == RawVector512)
        {
            var poison = Native.LLVMGetPoison(RawVector512);
            var arr = Native.LLVMGetPoison(Vector512QuadType);
            for (uint k = 0; k < 4; k++)
                arr = _b.InsertValue(arr, ShuffleConst(flat, poison, [.. Enumerable.Range((int)k * 16, 16)]), k);
            return arr;
        }
        return flat;
    }

    private LLVMValueRef View(LLVMValueRef raw, SimdElement e) => _b.Cast(LLVMOpcode.BitCast, ToFlatWide(raw), VectorOf(e));
    private LLVMValueRef IntView(LLVMValueRef raw, SimdElement e) => _b.Cast(LLVMOpcode.BitCast, ToFlatWide(raw), IntVectorOf(e));
    private LLVMValueRef Raw(LLVMValueRef typed) => _b.Cast(LLVMOpcode.BitCast, typed, T.Target.SizeOf(typed.Type) switch { 8 => RawVector64, 32 => RawVector256, 64 => RawVector512, _ => RawVector });

    private LLVMValueRef Splat(LLVMValueRef scalar, SimdElement e)
    {
        // LLVM 18's GlobalISel (arm64 at -O0) selects an 8 x i8 splat of a loaded byte to LD1R without the load's offset: splat 16 and take half.
        if (e is { Width: 64, Bits: 8 })
            return ShuffleConst(Splat(scalar, e with { Width = 128 }), Native.LLVMGetPoison(RawVector), [0, 1, 2, 3, 4, 5, 6, 7]);
        var vector = VectorOf(e);
        var one = _b.InsertElement(Native.LLVMGetPoison(vector), scalar, L.ConstInt(L.I32, 0));
        return _b.ShuffleVector(one, Native.LLVMGetPoison(vector), LlvmContext.Null(Native.LLVMVectorType(L.I32, (uint)e.Count)));
    }

    /// <summary>The per-lane comparison as a mask (all ones where true), raw.</summary>
    private LLVMValueRef Compare(SimdElement e, string kind, LLVMValueRef rawA, LLVMValueRef rawB)
    {
        var (a, b) = (View(rawA, e), View(rawB, e));
        LLVMValueRef lanes;
        if (e.IsFloat)
        {
            var predicate = kind switch
            {
                "eq" => LLVMRealPredicate.OEQ, "ne" => LLVMRealPredicate.UNE,
                "gt" => LLVMRealPredicate.OGT, "ge" => LLVMRealPredicate.OGE,
                "lt" => LLVMRealPredicate.OLT, _ => LLVMRealPredicate.OLE,
            };
            lanes = _b.FCmp(predicate, a, b);
        }
        else
        {
            var predicate = kind switch
            {
                "eq" => LLVMIntPredicate.EQ,
                "ne" => LLVMIntPredicate.NE,
                "gt" => e.IsSigned ? LLVMIntPredicate.SGT : LLVMIntPredicate.UGT,
                "ge" => e.IsSigned ? LLVMIntPredicate.SGE : LLVMIntPredicate.UGE,
                "lt" => e.IsSigned ? LLVMIntPredicate.SLT : LLVMIntPredicate.ULT,
                _ => e.IsSigned ? LLVMIntPredicate.SLE : LLVMIntPredicate.ULE,
            };
            lanes = _b.ICmp(predicate, a, b);
        }
        return Raw(_b.Cast(LLVMOpcode.SExt, lanes, IntVectorOf(e)));
    }

    /// <summary>Whether every lane (or any lane) of a mask is set, as a bool.</summary>
    private LLVMValueRef MaskBits(LLVMValueRef rawMask, SimdElement e)
    {
        var negative = _b.ICmp(LLVMIntPredicate.SLT, IntView(rawMask, e), LlvmContext.Null(IntVectorOf(e)));
        return _b.Cast(LLVMOpcode.BitCast, negative, L.IntType(e.Count));
    }

    private LLVMValueRef AllSet(LLVMValueRef rawMask, SimdElement e) =>
        ArmMaskTest(rawMask, e, all: true) ?? WasmMaskTest(rawMask, e, all: true) ?? _b.ICmp(LLVMIntPredicate.EQ, MaskBits(rawMask, e), L.ConstInt(L.IntType(e.Count), -1));

    private LLVMValueRef AnySet(LLVMValueRef rawMask, SimdElement e) =>
        ArmMaskTest(rawMask, e, all: false) ?? WasmMaskTest(rawMask, e, all: false) ?? _b.ICmp(LLVMIntPredicate.NE, MaskBits(rawMask, e), L.ConstInt(L.IntType(e.Count), 0));

    /// <summary>
    /// On arm64, AllSet/AnySet as RyuJIT emits them: the 128-bit mask folded to 64 bits by a pairwise min (all) or max (any) of
    /// its 32-bit words, then compared in a general register. LLVM lowers the i1-vector bitcast to a narrowing and an across-lanes
    /// reduction (xtn + uminv/umaxv), a longer chain on every exit test of the vectorized span and ASCII loops (ascii_base64 1.11x
    /// NativeAOT on Neoverse-N2). Valid for comparison masks only (every lane all ones or zero), which is what every caller passes.
    /// </summary>
    private LLVMValueRef? ArmMaskTest(LLVMValueRef rawMask, SimdElement e, bool all)
    {
        if (!Vector64Accelerated) return null; // arm64 targets
        var bits = IntView(rawMask, e);
        LLVMValueRef word;
        if (e.Width == 64)
            word = _b.Cast(LLVMOpcode.BitCast, bits, L.I64);
        else if (e.Width == 128)
        {
            var words = Native.LLVMVectorType(L.I32, 4);
            var m = _b.Cast(LLVMOpcode.BitCast, bits, words);
            var f = _m.Intrinsic(all ? "llvm.aarch64.neon.uminp.v4i32" : "llvm.aarch64.neon.umaxp.v4i32", words, words, words);
            var folded = _b.Cast(LLVMOpcode.BitCast, _b.Call(f.Type, f.Fn, [m, m]), Native.LLVMVectorType(L.I64, 2));
            word = _b.ExtractElement(folded, L.ConstInt(L.I32, 0));
        }
        else return null;
        return _b.ICmp(all ? LLVMIntPredicate.EQ : LLVMIntPredicate.NE, word, L.ConstInt(L.I64, all ? -1 : 0));
    }

    private LLVMValueRef? WasmMaskTest(LLVMValueRef rawMask, SimdElement e, bool all)
    {
        if (!s_isaWasmSimd128 || e.Width != 128) return null;
        var f = _m.Intrinsic(all ? "llvm.wasm.alltrue.v16i8" : "llvm.wasm.anytrue.v16i8", L.I32, RawVector);
        return _b.ICmp(LLVMIntPredicate.NE, _b.Call(f.Type, f.Fn, [rawMask]), L.ConstInt(L.I32, 0));
    }

    private LLVMValueRef Load128(LLVMValueRef address) => LoadRaw(address, RawVector);

    private LLVMValueRef LoadRaw(LLVMValueRef address, LLVMTypeRef type)
    {
        var load = _b.Load(type, address);
        Native.LLVMSetAlignment(load, 1);
        return load;
    }

    private LLVMValueRef Offset(LLVMValueRef address, LLVMValueRef offset, SimdElement e) =>
        _b.Gep(e.Llvm, address, [offset.Type.IntWidth < T.NativeInt.IntWidth ? _b.Cast(LLVMOpcode.ZExt, offset, T.NativeInt) : offset]);

    private LLVMValueRef? TrySimdProperty(IPropertyReferenceOperation p, IPropertySymbol property)
    {
        if (property.IsIndexer && IsSimdStruct(property.ContainingType) && p.Instance is not null)
            return EmitSimd(property.GetMethod!, property.ContainingType, EmitValue(p.Instance), [EmitValue(p.Arguments[0].Value)], p);
        if (!property.IsStatic) return null;
        if (property.Name == "IsSupported" && IsHardwareIntrinsicClass(property.ContainingType)) return IsaSupportedValue(property.ContainingType);
        // Vector64 (x64) / 256 / 512.IsHardwareAccelerated
        if (property.Name == "IsHardwareAccelerated" && property.ContainingType is { Name: "Vector64", Arity: 0 } v64 && InIntrinsicsNamespace(v64))
            return Vector64Accelerated ? L.True : L.False;
        if (property.Name == "IsHardwareAccelerated" && property.ContainingType is { Name: "Vector256", Arity: 0 } v256 && InIntrinsicsNamespace(v256))
            return Vector256Accelerated ? L.True : L.False;
        if (property.Name == "IsHardwareAccelerated" && property.ContainingType is { Name: "Vector512", Arity: 0 } v512 && InIntrinsicsNamespace(v512))
            return Vector512Accelerated ? L.True : L.False;
        if (IsSimdClass(property.ContainingType) && property.Name == "IsHardwareAccelerated") return Vector128Accelerated ? L.True : L.False;
        // Vector64/256/512<T>.Count / IsSupported: lane count and element-type support, constants the framework reads next to IsHardwareAccelerated.
        if (property.Name is "Count" or "IsSupported" && property.ContainingType is INamedTypeSymbol { Name: "Vector64" or "Vector256" or "Vector512", Arity: 1 } wide
            && InIntrinsicsNamespace(wide))
        {
            if (property.Name == "IsSupported") return IsSupportedVectorElement(S(wide.TypeArguments[0])) ? L.True : L.False;
            var bits = wide.Name switch { "Vector64" => 64, "Vector256" => 256, _ => 512 };
            return L.ConstInt(L.I32, bits / ElementOf(wide.TypeArguments[0], p).Bits);
        }
        var vector = SimdVectorOf(property.ContainingType, p.ConstrainedToType);
        if (vector is null) return null;
        if (property.Name == "IsHardwareAccelerated")
            return IsVector512Struct(vector) ? (Vector512Accelerated ? L.True : L.False)
                : IsVector256Struct(vector) ? (Vector256Accelerated ? L.True : L.False)
                : Vector128Accelerated ? L.True : L.False;
        if (property.Name == "IsSupported") return IsSupportedVectorElement(S(vector.TypeArguments[0])) ? L.True : L.False;
        var element = ElementOfVector(vector, p);
        LLVMValueRef WrapProp(LLVMValueRef v) => element.Width is 256 or 512 ? FromFlatWide(v) : v;
        return property.Name switch
        {
            "Zero" => WrapProp(LlvmContext.Null(RawOf(element))),
            "One" => WrapProp(Raw(Splat(element.IsFloat ? LlvmContext.ConstReal(element.Llvm, 1) : L.ConstInt(element.Llvm, 1), element))),
            "AllBitsSet" => WrapProp(ConstAllOnes(element)),
            "Count" or "ElementCount" => L.ConstInt(L.I32, element.Count),
            "Indices" => WrapProp(Raw(Native.LLVMConstVector([.. Enumerable.Range(0, element.Count).Select(i => element.IsFloat ? LlvmContext.ConstReal(element.Llvm, i) : L.ConstInt(element.Llvm, i))], (uint)element.Count))),
            _ => null,
        };
    }

    /// <summary>Vector128&lt;T&gt; itself, or the one a constrained call on the internal ISimdVector&lt;TSelf, T&gt; (the framework's generic span code) names.</summary>
    private INamedTypeSymbol? SimdVectorOf(INamedTypeSymbol owner, ITypeSymbol? constrainedTo)
    {
        if (IsSimdStruct(owner)) return owner;
        // A constrained call on any interface Vector128<T> implements (ISimdVector<TSelf, T>, and the generic-math operator interfaces:
        // `constrained. TVector call IBitwiseOperators<...>::op_BitwiseAnd` in BitArray's IL) is the vector's own member of that name.
        if (owner.TypeKind == TypeKind.Interface && constrainedTo is not null && S(constrainedTo) is INamedTypeSymbol concrete && IsSimdStruct(concrete)) return concrete;
        return null;
    }

    private LLVMValueRef ConstAllOnes(SimdElement e) => Native.LLVMConstAllOnes(RawOf(e));

    /// <summary>
    /// <c>new Vector&lt;T&gt;(T value)</c> (every lane the value), <c>new Vector&lt;T&gt;(ReadOnlySpan&lt;T&gt; / Span&lt;T&gt; values)</c> (the first vector width;
    /// a span that is too short throws ArgumentOutOfRangeException), and <c>new Vector&lt;T&gt;(T[] values[, int index])</c> (matching
    /// <c>Vector.Create(T[], int)</c> checks and messages).
    /// </summary>
    private LLVMValueRef? TrySimdCreation(IObjectCreationOperation creation, INamedTypeSymbol type)
    {
        if (!IsSimdStruct(type) || creation.Constructor is not { Parameters.Length: 1 or 2 } constructor) return null;
        var parameter = S(constructor.Parameters[0].Type);
        var element = ElementOfVector(type, creation);
        if (constructor.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(parameter, element.Type))
        {
            var splatted = Raw(Splat(EmitArgumentValue(creation.Arguments[0]), element));
            return element.Width is 256 or 512 ? FromFlatWide(splatted) : splatted;
        }
        if (constructor.Parameters.Length == 1 && parameter is INamedTypeSymbol { Name: "ReadOnlySpan" or "Span", TypeArguments: [var spanElement] } && TypeMapper.IsSpan(parameter))
        {
            var span = EmitArgumentValue(creation.Arguments[0]);
            var perVector = (element.Width / 8) / (int)T.Target.SizeOf(T.Storage(S(spanElement)));
            var tooShort = NewBlock("simd.span.short");
            var ok = NewBlock("simd.span.ok");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(span), L.ConstInt(L.I32, perVector)), tooShort, ok);
            _b.PositionAtEnd(tooShort);
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values. (Parameter 'values')");
            _b.PositionAtEnd(ok);
            var loaded = LoadRaw(SpanPointer(span), RawOf(element));
            return element.Width is 256 or 512 ? FromFlatWide(loaded) : loaded;
        }
        if (parameter is IArrayTypeSymbol
            && (constructor.Parameters.Length == 1 || S(constructor.Parameters[1].Type).SpecialType == SpecialType.System_Int32))
        {
            var array = EmitArgumentValue(creation.Arguments[0]);
            var index = constructor.Parameters.Length == 2 ? EmitArgumentValue(creation.Arguments[1]) : default;
            var loaded = EmitSimdArrayAccess(element, array, index, constructor.Parameters.Length == 2, create: true, vector: default);
            return element.Width is 256 or 512 ? FromFlatWide(loaded) : loaded;
        }
        return null;
    }

    private LLVMValueRef EmitSimdArrayAccess(SimdElement e, LLVMValueRef array, LLVMValueRef indexArg, bool hasIndex, bool create, LLVMValueRef vector)
    {
        var raw = RawOf(e);
        NullCheck(array);
        var length = LoadArrayLength(array);
        var index = hasIndex ? _b.Cast(LLVMOpcode.SExt, indexArg, L.I64) : L.ConstInt(L.I64, 0);
        var count = L.ConstInt(L.I64, e.Count);
        void Throw(LLVMValueRef bad, string exType, string message, string paramName)
        {
            var fail = NewBlock("simd.array.bad");
            var ok = NewBlock("simd.array.ok");
            _b.CondBr(bad, fail, ok);
            _b.PositionAtEnd(fail);
            ThrowNewLibraryException(
                _m.Compilation.GetTypeByMetadataName(exType)!,
                _m.LoadStringLiteral(_b, message, cold: true),
                _m.LoadStringLiteral(_b, paramName, cold: true));
            _b.PositionAtEnd(ok);
        }
        var room = _b.BinOp(LLVMOpcode.Sub, length, index);
        if (create)
            Throw(hasIndex ? _b.BinOp(LLVMOpcode.Or, _b.ICmp(LLVMIntPredicate.SLT, index, L.ConstInt(L.I64, 0)), _b.ICmp(LLVMIntPredicate.SLT, room, count))
                : _b.ICmp(LLVMIntPredicate.SLT, length, count),
                "System.ArgumentOutOfRangeException", "Index was out of range. Must be non-negative and less than or equal to the size of the collection. (Parameter 'index')", "index");
        else
        {
            if (hasIndex)
                Throw(_b.ICmp(LLVMIntPredicate.UGE, index, length), "System.ArgumentOutOfRangeException",
                    "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'startIndex')", "startIndex");
            Throw(_b.ICmp(LLVMIntPredicate.SLT, room, count), "System.ArgumentException", "Destination is too short. (Parameter 'destination')", "destination");
        }
        var start = Offset(_b.StructGep(T.ArrayHeader(L.I8), array, 2), index, e);
        if (create) return LoadRaw(start, raw);
        Native.LLVMSetAlignment(_b.Store(vector, start), 1);
        return default;
    }

    private LLVMValueRef? TrySimdCall(IInvocationOperation inv, IMethodSymbol target)
    {
        var owner = target.ContainingType;
        if (IsVector64Class(owner) && target.IsStatic && !Vector64Accelerated)
            return TryVector64(target, inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, target)).ToArray(), inv);
        // A C# generic method instantiated with a Vector128 (`a.Equals(b)` with T : IEquatable<T>) names no constrained type: the receiver's is it.
        var constrained = SimdVectorOf(owner, inv.ConstrainedToType ?? (owner.TypeKind == TypeKind.Interface && inv.Instance is { } receiver ? TypeOf(receiver) : null));
        if (!IsSimdClass(owner) && constrained is null) return null;
        var arguments = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, target)).ToArray();
        // The element type: the vector the operation produces or takes first, else its type argument.
        // (Vector.Equals(Vector<double>, Vector<double>) and its siblings return Vector<long>: they compare the operands' lanes)
        var comparison = target.Name is "Equals" or "GreaterThan" or "GreaterThanOrEqual" or "LessThan" or "LessThanOrEqual";
        var vector = constrained
            ?? (IsSimdStruct(target.ReturnType) && !comparison ? (INamedTypeSymbol)target.ReturnType
                : target.Parameters.Select(p => p.Type).OfType<INamedTypeSymbol>().FirstOrDefault(IsSimdStruct));
        var instance = inv.Instance is null ? default : EmitValue(inv.Instance);
        if (vector is not null) return EmitSimd(target, vector, instance, arguments, inv);
        var generic = target.IsGenericMethod ? target.TypeArguments[0] : null;
        var width = IsVector64Class(owner) ? 64 : IsVector256Class(owner) ? 256 : IsVector512Class(owner) ? 512
            : owner is { Name: "Vector", Arity: 0 } ? VectorWidthBits : 128;
        return EmitSimd(target, generic is null ? null : ElementOf(generic, inv) with { Width = width }, instance, arguments, inv);
    }

    private LLVMValueRef EmitSimd(IMethodSymbol target, INamedTypeSymbol vector, LLVMValueRef instance, LLVMValueRef[] a, IOperation at) =>
        EmitSimd(target, ElementOfVector(vector, at), instance, a, at);

    private LLVMValueRef EmitSimd(IMethodSymbol target, SimdElement? element, LLVMValueRef instance, LLVMValueRef[] origArgs, IOperation at)
    {
        var flatInstance = ToFlatWide(instance);
        LLVMValueRef[] a = origArgs;
        if (!T.Target.IsX86_64)
        {
            for (var i = 0; i < origArgs.Length; i++)
            {
                if (origArgs[i].Handle == IntPtr.Zero || origArgs[i].Type != Vector256PairType && origArgs[i].Type != Vector512QuadType) continue;
                if (ReferenceEquals(a, origArgs)) a = [.. origArgs];
                a[i] = ToFlatWide(origArgs[i]);
            }
        }
        var res = EmitSimdCore(target, element, flatInstance, a, origArgs, at);
        if (res.Handle != IntPtr.Zero && !target.ReturnsVoid && !T.Target.IsX86_64)
        {
            var retType = S(target.ReturnType);
            if (res.Type == RawVector256 && IsVector256Struct(retType) || res.Type == RawVector512 && IsVector512Struct(retType))
                return FromFlatWide(res);
        }
        return res;
    }

    private LLVMValueRef EmitSimdCore(IMethodSymbol target, SimdElement? element, LLVMValueRef instance, LLVMValueRef[] a, LLVMValueRef[] origArgs, IOperation at)
    {
        var name = target.Name;
        if (TrySimdNumericsConversion(target, a, at) is { } numerics) return numerics;
        // Same-width reinterpretations between element views are the identity on the raw bytes.
        if ((name is "As" or "AsByte" or "AsSByte" or "AsUInt16" or "AsInt16" or "AsUInt32" or "AsInt32" or "AsUInt64" or "AsInt64" or "AsSingle" or "AsDouble" or "AsNInt" or "AsNUInt"
            || name.StartsWith("AsVector", StringComparison.Ordinal))
            && a.Length == 1 && !target.ReturnsVoid && T.Storage(S(target.ReturnType)) == origArgs[0].Type)
            return origArgs[0];
        if (name == "AsVector128" && a.Length == 1 && (a[0].Type == RawVector256 || a[0].Type == RawVector512))
            return ShuffleConst(a[0], Native.LLVMGetPoison(a[0].Type), [.. Enumerable.Range(0, 16)]);
        if (name == "AsVector256" && a.Length == 1 && a[0].Type == RawVector512)
            return ShuffleConst(a[0], Native.LLVMGetPoison(RawVector512), [.. Enumerable.Range(0, 32)]);
        if (name is "ToVector256" or "ToVector256Unsafe" or "AsVector256" or "AsVector256Unsafe" && a.Length == 1 && a[0].Type == RawVector)
            return ShuffleConst(a[0], LlvmContext.Null(RawVector), [.. Enumerable.Range(0, 32)]);
        if (name is "ToVector512" or "ToVector512Unsafe" or "AsVector512" or "AsVector512Unsafe" && a.Length == 1 && a[0].Type == RawVector256)
            return ShuffleConst(a[0], LlvmContext.Null(RawVector256), [.. Enumerable.Range(0, 64)]);
        if (name is "ToVector512" or "ToVector512Unsafe" or "AsVector512" or "AsVector512Unsafe" && a.Length == 1 && a[0].Type == RawVector)
        {
            var lo = ShuffleConst(a[0], LlvmContext.Null(RawVector), [.. Enumerable.Range(0, 32)]);
            return ShuffleConst(lo, LlvmContext.Null(RawVector256), [.. Enumerable.Range(0, 64)]);
        }
        if (element is not { } e) throw CompileError.Unsupported($"'{target}'", at);
        var raw = RawOf(e);
        LLVMValueRef Zero() => LlvmContext.Null(raw);
        LLVMValueRef Ints(Func<LLVMValueRef, LLVMValueRef, LLVMValueRef> op, int x, int y) => Raw(op(View(a[x], e), View(a[y], e)));
        LLVMValueRef Arith(LLVMOpcode integer, LLVMOpcode floating) => Ints((x, y) => _b.BinOp(e.IsFloat ? floating : integer, x, y), 0, 1);
        LLVMValueRef Shift(LLVMOpcode opcode, LLVMValueRef count)
        {
            // The count is taken modulo the element width, as the hardware shifts and .NET's do.
            // A floating-point lane is shifted as its bits.
            var bits = e.IsFloat ? e with { Llvm = e.Bits == 32 ? L.I32 : L.I64, IsFloat = false } : e;
            var masked = _b.BinOp(LLVMOpcode.And, count.Type.IntWidth == 32 ? count : _b.Cast(LLVMOpcode.Trunc, count, L.I32), L.ConstInt(L.I32, e.Bits - 1));
            var lane = e.Bits == 64 ? _b.Cast(LLVMOpcode.ZExt, masked, L.I64) : e.Bits == 32 ? masked : _b.Cast(LLVMOpcode.Trunc, masked, e.Llvm);
            return Raw(_b.BinOp(opcode, View(a[0], bits), Splat(lane, bits)));
        }
        // The *WhereAllBitsSet helpers' lanes: those with every bit set (bits, not values: float lanes too). The operand need not be a comparison mask;
        // where it is one (sext of <N x i1>), InstCombine folds this comparison back to it.
        LLVMValueRef AllBits() => Raw(_b.Cast(LLVMOpcode.SExt, _b.ICmp(LLVMIntPredicate.EQ, IntView(a[0], e), Native.LLVMConstAllOnes(IntVectorOf(e))), IntVectorOf(e)));
        LLVMOpcode RightShift() => e.IsSigned ? LLVMOpcode.AShr : LLVMOpcode.LShr; // (a floating-point lane's bits too, as RyuJIT's)

        switch (name)
        {
            case "get_Zero": return Zero();
            case "get_One": return Raw(Splat(e.IsFloat ? LlvmContext.ConstReal(e.Llvm, 1) : L.ConstInt(e.Llvm, 1), e));
            case "get_AllBitsSet": return ConstAllOnes(e);
            case "get_Indices": return Raw(Native.LLVMConstVector([.. Enumerable.Range(0, e.Count).Select(i => e.IsFloat ? LlvmContext.ConstReal(e.Llvm, i) : L.ConstInt(e.Llvm, i))], (uint)e.Count));
            case "get_Count" or "get_ElementCount": return L.ConstInt(L.I32, e.Count);
            case "Create" when a.Length == 1 && a[0].Type.Kind == LLVMTypeKind.Struct: // Create(ReadOnlySpan<T>): the first vector's worth
            {
                var tooShort = NewBlock("simd.span.short");
                var ok = NewBlock("simd.span.ok");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(a[0]), L.ConstInt(L.I32, e.Count)), tooShort, ok);
                _b.PositionAtEnd(tooShort);
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values. (Parameter 'values')");
                _b.PositionAtEnd(ok);
                return LoadRaw(SpanPointer(a[0]), raw);
            }
            case "Widen" when a.Length == 3: // Widen(source, out low, out high): the lower and upper half, each lane twice as wide
            {
                var wide = ElementOfVector((INamedTypeSymbol)target.Parameters[1].Type, at);
                var source = View(a[0], e);
                var half = e.Count / 2;
                LLVMValueRef Half(int start)
                {
                    var mask = Native.LLVMConstVector([.. Enumerable.Range(start, half).Select(i => L.ConstInt(L.I32, i))], (uint)half);
                    var lanes = _b.ShuffleVector(source, Native.LLVMGetPoison(VectorOf(e)), mask);
                    var to = Native.LLVMVectorType(wide.Llvm, (uint)half);
                    return Raw(_b.Cast(e.IsFloat ? LLVMOpcode.FPExt : e.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, lanes, to));
                }
                foreach (var (address, value) in new[] { (a[1], Half(0)), (a[2], Half(half)) })
                    Native.LLVMSetAlignment(_b.Store(value, address), 1);
                return default;
            }
            case "Create" or "CopyTo" when target.Parameters.Any(p => p.Type is IArrayTypeSymbol):
            {
                // Create(T[] values[, int index]) and CopyTo(T[] destination[, int startIndex]), with .NET's checks and messages.
                var create = name == "Create";
                var arrayAt = -1;
                for (var i = 0; i < target.Parameters.Length; i++)
                    if (target.Parameters[i].Type is IArrayTypeSymbol) { arrayAt = i; break; }
                var hasIndex = a.Length > arrayAt + 1;
                return EmitSimdArrayAccess(e, a[arrayAt], hasIndex ? a[arrayAt + 1] : default, hasIndex, create, create ? default : target.IsStatic ? a[0] : instance);
            }
            case "WidenLower" or "WidenUpper" when a.Length == 1:
            {
                // (the element type taken above is the result's; the lanes come from the source's)
                var source = ElementOfVector((INamedTypeSymbol)target.Parameters[0].Type, at);
                return WidenHalf(a[0], source, e, name == "WidenLower" ? 0 : source.Count / 2);
            }
            case "Widen" when a.Length == 1: // Widen(source): (Lower, Upper), each lane twice as wide
            {
                var tuple = (INamedTypeSymbol)target.ReturnType;
                var wide = ElementOfVector((INamedTypeSymbol)tuple.TupleElements[0].Type, at);
                var pair = Native.LLVMGetPoison(T.Storage(tuple));
                var lo = WidenHalf(a[0], e, wide, 0);
                var hi = WidenHalf(a[0], e, wide, e.Count / 2);
                if (wide.Width is 256 or 512)
                {
                    lo = FromFlatWide(lo);
                    hi = FromFlatWide(hi);
                }
                pair = _b.InsertValue(pair, lo, 0);
                return _b.InsertValue(pair, hi, 1);
            }
            case "Narrow" when a.Length == 2: // Narrow(lower, upper): each lane truncated to half its width, lower's lanes first (not saturating, as .NET's)
            {
                var wide = ElementOfVector((INamedTypeSymbol)target.Parameters[0].Type, at);
                var both = _b.ShuffleVector(View(a[0], wide), View(a[1], wide),
                    Native.LLVMConstVector([.. Enumerable.Range(0, wide.Count * 2).Select(i => L.ConstInt(L.I32, i))], (uint)(wide.Count * 2)));
                return Raw(_b.Cast(wide.IsFloat ? LLVMOpcode.FPTrunc : LLVMOpcode.Trunc, both, Native.LLVMVectorType(e.Llvm, (uint)(wide.Count * 2))));
            }
            case "NarrowWithSaturation" when a.Length == 2: // NarrowWithSaturation(lower, upper): clamped to narrow range (FPTrunc for double->float)
            {
                var wide = ElementOfVector((INamedTypeSymbol)target.Parameters[0].Type, at);
                var n2 = (uint)(wide.Count * 2);
                var both = _b.ShuffleVector(View(a[0], wide), View(a[1], wide),
                    Native.LLVMConstVector([.. Enumerable.Range(0, (int)n2).Select(i => L.ConstInt(L.I32, i))], n2));
                var dstVec = Native.LLVMVectorType(e.Llvm, n2);
                if (wide.IsFloat)
                    return Raw(_b.Cast(LLVMOpcode.FPTrunc, both, dstVec));
                var wideVec = Native.LLVMVectorType(wide.Llvm, n2);
                LLVMValueRef clamped;
                if (e.IsSigned)
                {
                    var minScalar = L.ConstInt(wide.Llvm, -(1L << (e.Bits - 1)));
                    var maxScalar = L.ConstInt(wide.Llvm, (1L << (e.Bits - 1)) - 1);
                    var minVec = Native.LLVMConstVector([.. Enumerable.Repeat(minScalar, (int)n2)], n2);
                    var maxVec = Native.LLVMConstVector([.. Enumerable.Repeat(maxScalar, (int)n2)], n2);
                    var smax = _m.Intrinsic($"llvm.smax.v{n2}i{wide.Bits}", wideVec, wideVec, wideVec);
                    var smin = _m.Intrinsic($"llvm.smin.v{n2}i{wide.Bits}", wideVec, wideVec, wideVec);
                    clamped = _b.Call(smin.Type, smin.Fn, [_b.Call(smax.Type, smax.Fn, [both, minVec]), maxVec]);
                }
                else
                {
                    var maxScalar = L.ConstUInt(wide.Llvm, (1UL << e.Bits) - 1);
                    var maxVec = Native.LLVMConstVector([.. Enumerable.Repeat(maxScalar, (int)n2)], n2);
                    var umin = _m.Intrinsic($"llvm.umin.v{n2}i{wide.Bits}", wideVec, wideVec, wideVec);
                    clamped = _b.Call(umin.Type, umin.Fn, [both, maxVec]);
                }
                return Raw(_b.Cast(LLVMOpcode.Trunc, clamped, dstVec));
            }
            case "AddSaturate" or "SubtractSaturate" when a.Length == 2:
            {
                if (e.IsFloat) return Arith(name == "AddSaturate" ? LLVMOpcode.Add : LLVMOpcode.Sub, name == "AddSaturate" ? LLVMOpcode.FAdd : LLVMOpcode.FSub);
                var op = (e.IsSigned ? "s" : "u") + (name == "AddSaturate" ? "add" : "sub");
                var vector = VectorOf(e);
                var f = _m.Intrinsic($"llvm.{op}.sat.v{e.Count}i{e.Bits}", vector, vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [View(a[0], e), View(a[1], e)]));
            }
            case "Equals" when a.Length == 1 && instance.Handle != IntPtr.Zero && a[0].Type == raw: // IEquatable<Vector128<T>>.Equals: every lane equal, NaN equal to NaN (as .NET's)
                return SimdEquals(e, instance, a[0]);
            case "ToString" when a.Length == 0 && instance.Handle != IntPtr.Zero:
                return FormatSimd(instance, e, at);
            case "GetHashCode" when a.Length == 0 && instance.Handle != IntPtr.Zero:
                return SimdHash(e, instance, at);
            case "get_Alignment": return L.ConstInt(L.I32, e.Width / 8); // ISimdVector<Vector128/256<T>, T>.Alignment: the vector's size
            case "Create" when a.Length == 1 && a[0].Type == RawVector64 && e.Width == 128: return ArmConcat(a[0], a[0]); // Create(Vector64<T> value): broadcast to both halves
            case "Create" when a.Length == 2 && a[0].Type == RawVector64 && e.Width == 128: return ArmConcat(a[0], a[1]); // Create(Vector64<T> lower, Vector64<T> upper)
            case "Create" when a.Length == 1 && a[0].Type == RawVector && e.Width == 256:
                return ShuffleConst(a[0], a[0], [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
                                                   16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31]); // Create(Vector128<T> value): broadcast to both halves
            case "Create" when a.Length == 2 && a[0].Type == RawVector && a[1].Type == RawVector && e.Width == 256:
                return ShuffleConst(a[0], a[1], [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
                                                   16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31]);
            case "Create" when a.Length == 1 && a[0].Type == RawVector && e.Width == 512:
            {
                var pair = ShuffleConst(a[0], a[0], [.. Enumerable.Range(0, 32)]);
                return ShuffleConst(pair, pair, [.. Enumerable.Range(0, 64)]);
            }
            case "Create" when a.Length == 1 && a[0].Type == RawVector256 && e.Width == 512:
                return ShuffleConst(a[0], a[0], [.. Enumerable.Range(0, 64)]);
            case "Create" when a.Length == 2 && a[0].Type == RawVector256 && a[1].Type == RawVector256 && e.Width == 512:
                return ShuffleConst(a[0], a[1], [.. Enumerable.Range(0, 64)]);
            case "GetLower" or "GetUpper" when a.Length == 1 && a[0].Type == RawVector512:
                return ShuffleConst(a[0], Native.LLVMGetPoison(RawVector512), [.. Enumerable.Range(name == "GetLower" ? 0 : 32, 32)]);
            case "GetLower" or "GetUpper" when a.Length == 1 && a[0].Type == RawVector256:
                return ShuffleConst(a[0], Native.LLVMGetPoison(RawVector256), name == "GetLower"
                    ? [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]
                    : [16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31]);
            case "GetLower" or "GetUpper" when a.Length == 1:
                return ShuffleConst(a[0], Native.LLVMGetPoison(RawVector), name == "GetLower" ? [0, 1, 2, 3, 4, 5, 6, 7] : [8, 9, 10, 11, 12, 13, 14, 15]);
            case "WithLower" or "WithUpper" when a.Length == 2 && a[0].Type == RawVector512:
            {
                var poison = Native.LLVMGetPoison(RawVector512);
                int[] full = [.. Enumerable.Range(0, 64)];
                if (name == "WithLower")
                {
                    var upper = ShuffleConst(a[0], poison, [.. Enumerable.Range(32, 32)]);
                    return ShuffleConst(a[1], upper, full);
                }
                var lower = ShuffleConst(a[0], poison, [.. Enumerable.Range(0, 32)]);
                return ShuffleConst(lower, a[1], full);
            }
            case "WithLower" or "WithUpper" when a.Length == 2 && a[0].Type == RawVector256:
            {
                var poison = Native.LLVMGetPoison(RawVector256);
                int[] full = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
                              16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31];
                if (name == "WithLower")
                {
                    var upper = ShuffleConst(a[0], poison, [16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31]);
                    return ShuffleConst(a[1], upper, full);
                }
                var lower = ShuffleConst(a[0], poison, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]);
                return ShuffleConst(lower, a[1], full);
            }
            case "WithLower" or "WithUpper" when a.Length == 2: // the other half kept
            {
                var halves = VecType(L.I64, 2);
                return Raw(_b.InsertElement(_b.Cast(LLVMOpcode.BitCast, a[0], halves), _b.Cast(LLVMOpcode.BitCast, a[1], L.I64), L.ConstInt(L.I32, name == "WithLower" ? 0 : 1)));
            }
            case "ToVector128" or "ToVector128Unsafe" when a.Length == 1 && a[0].Type == RawVector64: return ArmToVector128(a[0]); // (Unsafe leaves the upper half undefined)
            case "Sum" when a.Length == 1: return PairwiseSum(View(a[0], e), e); // the order is only visible for floats
            case "TryCopyTo" when a.Length == (target.IsStatic ? 2 : 1) && a[^1].Type.Kind == LLVMTypeKind.Struct:
            {
                var (vectorValue, destination) = target.IsStatic ? (a[0], a[1]) : (instance, a[0]);
                var ok = NewBlock("simd.trycopy.ok");
                var fail = NewBlock("simd.trycopy.fail");
                var done = NewBlock("simd.trycopy.done");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(destination), L.ConstInt(L.I32, e.Count)), fail, ok);
                _b.PositionAtEnd(ok);
                Native.LLVMSetAlignment(_b.Store(vectorValue, SpanPointer(destination)), 1);
                _b.Br(done);
                _b.PositionAtEnd(fail);
                _b.Br(done);
                _b.PositionAtEnd(done);
                var phi = _b.Phi(L.I1, "copied");
                IrBuilder.AddIncoming(phi, L.True, ok);
                IrBuilder.AddIncoming(phi, L.False, fail);
                return phi;
            }
            case "CopyTo" when a.Length == (target.IsStatic ? 2 : 1) && a[^1].Type.Kind == LLVMTypeKind.Struct: // CopyTo(Span<T> destination), as an instance (Vector<T>) or an extension (Vector128)
            {
                var (vectorValue, destination) = target.IsStatic ? (a[0], a[1]) : (instance, a[0]);
                var tooShort = NewBlock("simd.copy.short");
                var ok = NewBlock("simd.copy.ok");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(destination), L.ConstInt(L.I32, e.Count)), tooShort, ok);
                _b.PositionAtEnd(tooShort);
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentException")!, "Destination is too short. (Parameter 'destination')");
                _b.PositionAtEnd(ok);
                Native.LLVMSetAlignment(_b.Store(vectorValue, SpanPointer(destination)), 1);
                return default;
            }
            case "Create" or "CreateScalarUnsafe" or "CreateScalar" when a.Length == 1 && a[0].Type == e.Llvm:
                if (name == "Create")
                {
                    if (Native.LLVMIsConstant(a[0]) != 0)
                        return Native.LLVMConstBitCast(Native.LLVMConstVector([.. Enumerable.Repeat(a[0], e.Count)], (uint)e.Count), raw);
                    return Raw(Splat(a[0], e));
                }
                return Raw(_b.InsertElement(name == "CreateScalar" ? LlvmContext.Null(VectorOf(e)) : Native.LLVMGetPoison(VectorOf(e)), a[0], L.ConstInt(L.I32, 0)));
            case "Create" when a.Length == e.Count && a.All(x => x.Type == e.Llvm):
            {
                if (a.All(x => Native.LLVMIsConstant(x) != 0))
                    return Native.LLVMConstBitCast(Native.LLVMConstVector(a, (uint)a.Length), raw);
                var v = LlvmContext.Null(VectorOf(e));
                for (var i = 0; i < a.Length; i++) v = _b.InsertElement(v, a[i], L.ConstInt(L.I32, i));
                return Raw(v);
            }
            case "CreateSequence" when a.Length == 2 && a[0].Type == e.Llvm && a[1].Type == e.Llvm:
            {
                var indices = Native.LLVMConstVector([.. Enumerable.Range(0, e.Count).Select(i => e.IsFloat ? LlvmContext.ConstReal(e.Llvm, i) : L.ConstInt(e.Llvm, i))], (uint)e.Count);
                var scaled = _b.BinOp(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, indices, Splat(a[1], e));
                return Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FAdd : LLVMOpcode.Add, Splat(a[0], e), scaled));
            }
            case "LoadUnsafe" or "Load" or "LoadAligned" or "LoadAlignedNonTemporal":
                return LoadRaw(a.Length == 2 ? Offset(a[0], a[1], e) : a[0], raw);
            case "StoreUnsafe" or "Store" or "StoreAligned" or "StoreAlignedNonTemporal":
            {
                var store = _b.Store(a[0], a.Length == 3 ? Offset(a[1], a[2], e) : a[1]);
                Native.LLVMSetAlignment(store, 1);
                return default;
            }
            case "Equals" when a.Length == 2: return Compare(e, "eq", a[0], a[1]);
            case "op_Equality": return AllSet(Compare(e, "eq", a[0], a[1]), e);
            case "op_Inequality": return _b.Not(AllSet(Compare(e, "eq", a[0], a[1]), e));
            case "EqualsAll": return AllSet(Compare(e, "eq", a[0], a[1]), e);
            case "EqualsAny": return AnySet(Compare(e, "eq", a[0], a[1]), e);
            case "GreaterThan": return Compare(e, "gt", a[0], a[1]);
            case "GreaterThanOrEqual": return Compare(e, "ge", a[0], a[1]);
            case "LessThan": return Compare(e, "lt", a[0], a[1]);
            case "LessThanOrEqual": return Compare(e, "le", a[0], a[1]);
            case "GreaterThanAll": return AllSet(Compare(e, "gt", a[0], a[1]), e);
            case "GreaterThanAny": return AnySet(Compare(e, "gt", a[0], a[1]), e);
            case "LessThanAll": return AllSet(Compare(e, "lt", a[0], a[1]), e);
            case "LessThanAny": return AnySet(Compare(e, "lt", a[0], a[1]), e);
            case "GreaterThanOrEqualAll": return AllSet(Compare(e, "ge", a[0], a[1]), e);
            case "GreaterThanOrEqualAny": return AnySet(Compare(e, "ge", a[0], a[1]), e);
            case "LessThanOrEqualAll": return AllSet(Compare(e, "le", a[0], a[1]), e);
            case "LessThanOrEqualAny": return AnySet(Compare(e, "le", a[0], a[1]), e);
            case "BitwiseAnd" or "op_BitwiseAnd": return _b.BinOp(LLVMOpcode.And, a[0], a[1]);
            case "BitwiseOr" or "op_BitwiseOr": return _b.BinOp(LLVMOpcode.Or, a[0], a[1]);
            case "Xor" or "op_ExclusiveOr": return _b.BinOp(LLVMOpcode.Xor, a[0], a[1]);
            case "AndNot": return _b.BinOp(LLVMOpcode.And, a[0], _b.Not(a[1]));
            case "OnesComplement" or "op_OnesComplement": return _b.Not(a[0]);
            case "Add" or "op_Addition": return Arith(LLVMOpcode.Add, LLVMOpcode.FAdd);
            case "Subtract" or "op_Subtraction": return Arith(LLVMOpcode.Sub, LLVMOpcode.FSub);
            case "Multiply" or "op_Multiply" when a[0].Type == a[1].Type: return Arith(LLVMOpcode.Mul, LLVMOpcode.FMul);
            case "Multiply" or "op_Multiply":
                return a[0].Type == raw ? Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, View(a[0], e), Splat(a[1], e)))
                    : Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, Splat(a[0], e), View(a[1], e)));
            case "Divide" or "op_Division" when e.IsFloat && a[0].Type == a[1].Type: return Arith(LLVMOpcode.SDiv, LLVMOpcode.FDiv);
            case "Negate" or "op_UnaryNegation":
                return Raw(e.IsFloat ? _b.FNeg(View(a[0], e)) : _b.Neg(View(a[0], e)));
            case "op_UnaryPlus": return a[0];
            case "Min" or "Max" or "MinNative" or "MaxNative" or "MinNumber" or "MaxNumber" when !e.IsFloat && a.Length == 2:
                return IntMinMax(name.StartsWith("Min", StringComparison.Ordinal), e, a[0], a[1]);
            case "Abs" when !e.IsFloat && a.Length == 1:
                if (!e.IsSigned) return a[0];
                return IntAbs(e, a[0]);
            case "Clamp" or "ClampNative" when !e.IsFloat && a.Length == 3:
                return IntMinMax(true, e, IntMinMax(false, e, a[0], a[1]), a[2]);
            case "ConditionalSelect": return _b.BinOp(LLVMOpcode.Or, _b.BinOp(LLVMOpcode.And, a[1], a[0]), _b.BinOp(LLVMOpcode.And, a[2], _b.Not(a[0])));
            case "ExtractMostSignificantBits":
            {
                var bits = MaskBits(a[0], e);
                var retType = e.Width == 512 ? L.I64 : L.I32;
                return bits.Type.IntWidth == retType.IntWidth ? bits : _b.Cast(LLVMOpcode.ZExt, bits, retType);
            }
            // ISimdVector's helpers, which the generic span code uses over comparison masks:
            case "AnyWhereAllBitsSet": return AnySet(AllBits(), e);
            case "AllWhereAllBitsSet": return AllSet(AllBits(), e);
            case "NoneWhereAllBitsSet": return _b.Not(AnySet(AllBits(), e));
            case "CountWhereAllBitsSet": return BitCount("ctpop", MaskBits(AllBits(), e), false);
            case "IndexOfWhereAllBitsSet":
            {
                var bits = MaskBits(AllBits(), e);
                var none = _b.ICmp(LLVMIntPredicate.EQ, bits, LlvmContext.Null(bits.Type));
                return _b.Select(none, L.ConstInt(L.I32, -1), BitCount("cttz", bits, true));
            }
            case "LastIndexOfWhereAllBitsSet":
            {
                var bits = MaskBits(AllBits(), e);
                var none = _b.ICmp(LLVMIntPredicate.EQ, bits, LlvmContext.Null(bits.Type));
                return _b.Select(none, L.ConstInt(L.I32, -1), _b.BinOp(LLVMOpcode.Sub, L.ConstInt(L.I32, e.Count - 1), BitCount("ctlz", bits, true)));
            }
            case "ShiftLeft" or "op_LeftShift": return Shift(LLVMOpcode.Shl, a[1]);
            case "ShiftRightLogical" or "op_UnsignedRightShift": return Shift(LLVMOpcode.LShr, a[1]);
            case "ShiftRightArithmetic": return Shift(LLVMOpcode.AShr, a[1]);
            case "op_RightShift": return Shift(RightShift(), a[1]);
            case "GetElement" or "get_Item":
            {
                var (vector, index) = name == "get_Item" ? (instance, a[0]) : (a[0], a[1]);
                CheckLane(index, e);
                return _b.ExtractElement(View(vector, e), index);
            }
            case "WithElement":
                // (RyuJIT does not expand Vector<T>'s, nor any on arm64: the message is the IL's own throw helper's there)
                CheckLane(a[1], e, target.ContainingType.Name == "Vector" || Vector64Accelerated ? " (Parameter 'index')" : "");
                return Raw(_b.InsertElement(View(a[0], e), a[2], a[1]));
            // arm64, bytes by run-time indices: TBL, which also gives zero for an index outside the table
            case "Shuffle" when Vector64Accelerated && e.Width <= 128 && e.Bits == 8 && Native.LLVMIsConstant(a[1]) == 0:
                return ArmIntrinsic($"neon.tbl1.v{e.Count}i8", raw, e.Width == 64 ? ArmToVector128(a[0]) : a[0], a[1]);
            // wasm32 +simd128, bytes by run-time indices: i8x16.swizzle, which also gives zero for an index outside 0..15
            case "Shuffle" when s_isaWasmSimd128 && e.Width == 128 && e.Bits == 8 && Native.LLVMIsConstant(a[1]) == 0:
                return WasmIntrinsic("swizzle", raw, a[0], a[1]);
            // The platform's instruction, as NativeAOT: each lane's low index byte scaled to bytes, plus the byte's place in its lane. x64's PSHUFB then
            // gives zero for a byte with its high bit set and wraps the others; arm64's TBL and wasm's swizzle give zero past the table.
            case "ShuffleNative" when e.Width <= 128 && (Vector64Accelerated || e.Width == 128 && (s_isaWasmSimd128 || _m.Types.Target.HasX86Feature("ssse3"))):
            {
                var (size, bytes) = (e.Bits / 8, e.Width / 8);
                var control = a[1];
                if (size > 1)
                {
                    LLVMValueRef Bytes(Func<int, int> value) => Native.LLVMConstVector([.. Enumerable.Range(0, bytes).Select(i => L.ConstInt(L.I8, value(i)))], (uint)bytes);
                    Span<int> controlMask = stackalloc int[bytes];
                    for (var i = 0; i < bytes; i++) controlMask[i] = i / size * size;
                    control = ShuffleConst(control, Native.LLVMGetPoison(raw), controlMask);
                    control = _b.BinOp(LLVMOpcode.Shl, control, Bytes(_ => System.Numerics.BitOperations.Log2((uint)size)));
                    control = _b.BinOp(LLVMOpcode.Or, control, Bytes(i => i % size));
                }
                return Vector64Accelerated ? ArmIntrinsic($"neon.tbl1.v{bytes}i8", raw, e.Width == 64 ? ArmToVector128(a[0]) : a[0], control)
                    : s_isaWasmSimd128 ? WasmIntrinsic("swizzle", raw, a[0], control)
                    : X86Intrinsic("llvm.x86.ssse3.pshuf.b.128", raw, a[0], control);
            }
            case "Shuffle" or "ShuffleNative":
            {
                // lane i = vector[indices[i]], or zero when the index is outside 0..Count-1 (negative included), for constant and run-time indices:
                // LLVM's shufflevector needs a constant mask, so each lane is an extractelement by the index; with constant indices that folds to a shuffle.
                var source = View(a[0], e);
                var indices = IntView(a[1], e);
                var lane = e.IsFloat ? LlvmContext.Null(e.Llvm) : L.ConstInt(e.Llvm, 0);
                var result = LlvmContext.Null(VectorOf(e));
                for (var i = 0; i < e.Count; i++)
                {
                    var index = _b.ExtractElement(indices, L.ConstInt(L.I32, i));
                    var inRange = _b.ICmp(LLVMIntPredicate.ULT, index, L.ConstInt(index.Type, e.Count));
                    var safe = _b.Select(inRange, index, L.ConstInt(index.Type, 0));
                    var picked = _b.ExtractElement(source, safe);
                    result = _b.InsertElement(result, _b.Select(inRange, picked, lane), L.ConstInt(L.I32, i));
                }
                return Raw(result);
            }
            case "IndexOfFirstMatch":
            {
                var bits = MaskBits(a[0], e);
                var none = _b.ICmp(LLVMIntPredicate.EQ, bits, LlvmContext.Null(bits.Type));
                return _b.Select(none, L.ConstInt(L.I32, -1), BitCount("cttz", bits, true));
            }
            case "IndexOfLastMatch":
            {
                var bits = MaskBits(a[0], e);
                var none = _b.ICmp(LLVMIntPredicate.EQ, bits, LlvmContext.Null(bits.Type));
                return _b.Select(none, L.ConstInt(L.I32, -1), _b.BinOp(LLVMOpcode.Sub, L.ConstInt(L.I32, e.Count - 1), BitCount("ctlz", bits, true)));
            }
            case "ToScalar": return _b.ExtractElement(View(a[0], e), L.ConstInt(L.I32, 0));
            case "GetElementUnsafe": return _b.ExtractElement(View(LoadRaw(a[0], raw), e), a[1]);
            case "SetElementUnsafe":
            {
                var vec = _b.InsertElement(View(LoadRaw(a[0], raw), e), a[2], a[1]);
                var store = _b.Store(Raw(vec), a[0]);
                Native.LLVMSetAlignment(store, 1);
                return default;
            }
            default:
                if (TrySimdFloat(name, target, e, a, at) is { } floatResult) return floatResult;
                if (target.IsStatic && HostedBuiltinMember(target, (at as IInvocationOperation)?.ConstrainedToType) is { } hosted) return DirectCall(hosted, origArgs);
                throw CompileError.Unsupported($"'{target}' ({target.ContainingType.Name} is lowered for the operations the framework's span helpers and System.Numerics use)", at);
        }
    }

    /// <summary>Half of a vector's lanes from <paramref name="start"/>, each widened to <paramref name="wide"/> (zero- or sign-extended, or float to double).</summary>
    private LLVMValueRef WidenHalf(LLVMValueRef raw, SimdElement e, SimdElement wide, int start)
    {
        var half = e.Count / 2;
        var mask = Native.LLVMConstVector([.. Enumerable.Range(start, half).Select(i => L.ConstInt(L.I32, i))], (uint)half);
        var lanes = _b.ShuffleVector(View(raw, e), Native.LLVMGetPoison(VectorOf(e)), mask);
        return Raw(_b.Cast(e.IsFloat ? LLVMOpcode.FPExt : e.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, lanes, Native.LLVMVectorType(wide.Llvm, (uint)half)));
    }

    private static bool IsVector64Class(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "Vector64", Arity: 0 } n && InIntrinsicsNamespace(n);
    private static int? WideVectorBits(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "Vector512", Arity: 0 } n && InIntrinsicsNamespace(n) ? 512 : null;
    private static bool IsWideVectorStruct(ITypeSymbol? type, int widthBits) =>
        type is INamedTypeSymbol { Arity: 1 } n && InIntrinsicsNamespace(n)
        && n.Name == (widthBits == 256 ? "Vector256" : "Vector512");

    /// <summary>
    /// Vector256/Vector512.Create (splat and full lane-list overloads), matching TypeMapper's storage layout
    /// (&lt;32/64 x i8&gt; on x86-64, [2/4 x &lt;16 x i8&gt;] elsewhere). Constant arguments fold to LLVM vector
    /// constants instead of scalar lane-by-lane stores.
    /// </summary>
    private LLVMValueRef TryWideVector(IMethodSymbol target, LLVMValueRef[] a, IOperation at, int widthBits)
    {
        var vecName = widthBits == 256 ? "Vector256" : "Vector512";
        var rawWide = widthBits == 256 ? RawVector256 : RawVector512;
        var numChunks = widthBits / 128;
        ITypeSymbol? elementType = target.IsGenericMethod ? target.TypeArguments[0]
            : target.ReturnType is INamedTypeSymbol retVec && IsWideVectorStruct(retVec, widthBits) ? retVec.TypeArguments[0]
            : target.Parameters.Select(p => p.Type).OfType<INamedTypeSymbol>().FirstOrDefault(t => IsWideVectorStruct(t, widthBits))?.TypeArguments[0];
        if (elementType is null) throw CompileError.Unsupported($"'{target}'", at);
        var e = ElementOf(elementType, at) with { Width = widthBits };

        LLVMValueRef FromConstantLanes(LLVMValueRef[] lanes)
        {
            if (T.Target.IsX86_64)
                return Native.LLVMConstBitCast(Native.LLVMConstVector(lanes, (uint)lanes.Length), rawWide);
            var chunkCount = e.Count / numChunks;
            var chunks = new LLVMValueRef[numChunks];
            for (var k = 0; k < numChunks; k++)
                chunks[k] = Native.LLVMConstBitCast(Native.LLVMConstVector(lanes[(k * chunkCount)..((k + 1) * chunkCount)], (uint)chunkCount), RawVector);
            return Native.LLVMConstArray2(RawVector, chunks, (ulong)numChunks);
        }

        switch (target.Name)
        {
            case "Create" when a.Length == 1 && a[0].Type == RawVector:
            {
                if (T.Target.IsX86_64)
                    return ShuffleConst(a[0], a[0], [.. Enumerable.Range(0, widthBits / 8).Select(i => i % 16)]);
                var result = Native.LLVMGetPoison(LlvmContext.Array(RawVector, (uint)numChunks));
                for (var k = 0; k < numChunks; k++) result = _b.InsertValue(result, a[0], (uint)k);
                return result;
            }
            case "Create" when a.Length == 1 && a[0].Type == e.Llvm:
            {
                if (Native.LLVMIsConstant(a[0]) != 0)
                    return FromConstantLanes([.. Enumerable.Repeat(a[0], e.Count)]);
                if (T.Target.IsX86_64)
                    return _b.Cast(LLVMOpcode.BitCast, Splat(a[0], e), rawWide);
                var chunk = _b.Cast(LLVMOpcode.BitCast, Splat(a[0], e with { Width = 128 }), RawVector);
                var result = Native.LLVMGetPoison(LlvmContext.Array(RawVector, (uint)numChunks));
                for (var k = 0; k < numChunks; k++) result = _b.InsertValue(result, chunk, (uint)k);
                return result;
            }
            case "Create" when a.Length == e.Count && a.All(v => v.Type == e.Llvm):
            {
                if (a.All(v => Native.LLVMIsConstant(v) != 0))
                    return FromConstantLanes(a);
                if (T.Target.IsX86_64)
                {
                    var lanes = Native.LLVMGetPoison(VectorOf(e));
                    for (var i = 0; i < e.Count; i++) lanes = _b.InsertElement(lanes, a[i], L.ConstInt(L.I32, i));
                    return _b.Cast(LLVMOpcode.BitCast, lanes, rawWide);
                }
                var chunkCount = e.Count / numChunks;
                var chunkType = Native.LLVMVectorType(e.Llvm, (uint)chunkCount);
                var result = Native.LLVMGetPoison(LlvmContext.Array(RawVector, (uint)numChunks));
                for (var k = 0; k < numChunks; k++)
                {
                    var lanes = Native.LLVMGetPoison(chunkType);
                    for (var i = 0; i < chunkCount; i++) lanes = _b.InsertElement(lanes, a[k * chunkCount + i], L.ConstInt(L.I32, i));
                    result = _b.InsertValue(result, _b.Cast(LLVMOpcode.BitCast, lanes, RawVector), (uint)k);
                }
                return result;
            }
            case "LoadUnsafe" when a.Length is 1 or 2:
                return LoadRaw(a.Length == 2 ? Offset(a[0], a[1], e) : a[0], T.Target.IsX86_64 ? rawWide : LlvmContext.Array(RawVector, (uint)numChunks));
            case "GetElementUnsafe" when a.Length == 2:
                return _b.ExtractElement(_b.Cast(LLVMOpcode.BitCast, LoadRaw(a[0], rawWide), VectorOf(e)), a[1]);
            default:
                if (HostedBuiltinMember(target, null) is { } hosted) return DirectCall(hosted, a);
                throw CompileError.Unsupported($"'{target}' ({vecName} is lowered for splat and full lane-list Create overloads only; {vecName}.IsHardwareAccelerated is false)", at);
        }
    }

    /// <summary>
    /// The Vector64 statics the framework's 128-bit paths use where an ISA class would (Ascii's widening loader without Sse2:
    /// <c>Vector64.LoadUnsafe</c>, then <c>Vector64.Widen</c> and <c>Vector128.Create(lower, upper)</c>). A Vector64&lt;T&gt; stays 8 bytes
    /// (<c>&lt;8 x i8&gt;</c>, aligned to 8 as .NET's); its lanes are viewed as an LLVM vector for the operation. Other members are an explicit diagnostic.
    /// </summary>
    private LLVMValueRef TryVector64(IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        LLVMValueRef ToLanes(LLVMValueRef value, SimdElement e) => _b.Cast(LLVMOpcode.BitCast, value, Native.LLVMVectorType(e.Llvm, (uint)(64 / e.Bits)));
        LLVMValueRef FromLanes(LLVMValueRef lanes) => _b.Cast(LLVMOpcode.BitCast, lanes, RawVector64);
        ITypeSymbol? elementType = target.IsGenericMethod ? target.TypeArguments[0]
            : target.Parameters.Select(p => p.Type).OfType<INamedTypeSymbol>().FirstOrDefault(t => t.Name == "Vector64")?.TypeArguments[0]
                ?? (target.ReturnType is INamedTypeSymbol { Name: "Vector64", Arity: 1 } result ? result.TypeArguments[0] : null);
        if (elementType is null) throw CompileError.Unsupported($"'{target}'", at);
        var e = ElementOf(elementType, at);
        LLVMValueRef Widened(int start, SimdElement wide)
        {
            var count = 64 / e.Bits;
            var lanes = ToLanes(a[0], e);
            var mask = Native.LLVMConstVector([.. Enumerable.Range(start, count / 2).Select(i => L.ConstInt(L.I32, i))], (uint)(count / 2));
            var half = _b.ShuffleVector(lanes, Native.LLVMGetPoison(lanes.Type), mask);
            return FromLanes(_b.Cast(e.IsFloat ? LLVMOpcode.FPExt : e.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, half, Native.LLVMVectorType(wide.Llvm, (uint)(count / 2))));
        }
        switch (target.Name)
        {
            case "LoadUnsafe" or "Load":
            {
                var load = _b.Load(Native.LLVMVectorType(L.I8, 8), a.Length == 2 ? Offset(a[0], a[1], e) : a[0]);
                Native.LLVMSetAlignment(load, 1);
                return load;
            }
            case "StoreUnsafe" or "Store" or "StoreAligned" or "StoreAlignedNonTemporal":
            {
                var store = _b.Store(a[0], a.Length == 3 ? Offset(a[1], a[2], e) : a[1]);
                Native.LLVMSetAlignment(store, 1);
                return default;
            }
            case "Create" when a.Length == 1 && a[0].Type.Kind == LLVMTypeKind.Struct: // Create(ReadOnlySpan<T>)
            {
                var tooShort = NewBlock("simd64.span.short");
                var ok = NewBlock("simd64.span.ok");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(a[0]), L.ConstInt(L.I32, 64 / e.Bits)), tooShort, ok);
                _b.PositionAtEnd(tooShort);
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values. (Parameter 'values')");
                _b.PositionAtEnd(ok);
                return LoadRaw(SpanPointer(a[0]), RawVector64);
            }
            case "Create" or "CopyTo" when target.Parameters.Any(p => p.Type is IArrayTypeSymbol):
            {
                var create = target.Name == "Create";
                var arrayAt = -1;
                for (var i = 0; i < target.Parameters.Length; i++)
                    if (target.Parameters[i].Type is IArrayTypeSymbol) { arrayAt = i; break; }
                var array = a[arrayAt];
                var vector = create ? default : a[0];
                NullCheck(array);
                var length = LoadArrayLength(array);
                var hasIndex = a.Length > arrayAt + 1;
                var index = hasIndex ? _b.Cast(LLVMOpcode.SExt, a[arrayAt + 1], L.I64) : L.ConstInt(L.I64, 0);
                var count = L.ConstInt(L.I64, 64 / e.Bits);
                void Throw(LLVMValueRef bad, string type, string message)
                {
                    var fail = NewBlock("simd64.array.bad");
                    var ok = NewBlock("simd64.array.ok");
                    _b.CondBr(bad, fail, ok);
                    _b.PositionAtEnd(fail);
                    ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName(type)!, message);
                    _b.PositionAtEnd(ok);
                }
                var room = _b.BinOp(LLVMOpcode.Sub, length, index);
                if (create)
                    Throw(hasIndex ? _b.BinOp(LLVMOpcode.Or, _b.ICmp(LLVMIntPredicate.SLT, index, L.ConstInt(L.I64, 0)), _b.ICmp(LLVMIntPredicate.SLT, room, count))
                        : _b.ICmp(LLVMIntPredicate.SLT, length, count),
                        "System.ArgumentOutOfRangeException", "Index was out of range. Must be non-negative and less than or equal to the size of the collection. (Parameter 'index')");
                else
                {
                    if (hasIndex)
                        Throw(_b.ICmp(LLVMIntPredicate.UGE, index, length), "System.ArgumentOutOfRangeException",
                            "Index was out of range. Must be non-negative and less than or equal to the size of the collection. (Parameter 'startIndex')");
                    Throw(_b.ICmp(LLVMIntPredicate.SLT, room, count), "System.ArgumentException", "Destination is too short. (Parameter 'destination')");
                }
                var start = Offset(_b.StructGep(T.ArrayHeader(L.I8), array, 2), index, e);
                if (create) return LoadRaw(start, RawVector64);
                Native.LLVMSetAlignment(_b.Store(vector, start), 1);
                return default;
            }
            case "TryCopyTo" when a.Length == 2 && a[1].Type.Kind == LLVMTypeKind.Struct:
            {
                var ok = NewBlock("simd64.trycopy.ok");
                var fail = NewBlock("simd64.trycopy.fail");
                var done = NewBlock("simd64.trycopy.done");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(a[1]), L.ConstInt(L.I32, 64 / e.Bits)), fail, ok);
                _b.PositionAtEnd(ok);
                Native.LLVMSetAlignment(_b.Store(a[0], SpanPointer(a[1])), 1);
                _b.Br(done);
                _b.PositionAtEnd(fail);
                _b.Br(done);
                _b.PositionAtEnd(done);
                var phi = _b.Phi(L.I1, "copied64");
                IrBuilder.AddIncoming(phi, L.True, ok);
                IrBuilder.AddIncoming(phi, L.False, fail);
                return phi;
            }
            case "CopyTo" when a.Length == 2 && a[1].Type.Kind == LLVMTypeKind.Struct:
            {
                var tooShort = NewBlock("simd64.copy.short");
                var ok = NewBlock("simd64.copy.ok");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, SpanLength(a[1]), L.ConstInt(L.I32, 64 / e.Bits)), tooShort, ok);
                _b.PositionAtEnd(tooShort);
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentException")!, "Destination is too short. (Parameter 'destination')");
                _b.PositionAtEnd(ok);
                Native.LLVMSetAlignment(_b.Store(a[0], SpanPointer(a[1])), 1);
                return default;
            }
            case "CreateScalar" or "CreateScalarUnsafe" when a.Length == 1 && a[0].Type == e.Llvm:
            {
                var vecType = Native.LLVMVectorType(e.Llvm, (uint)(64 / e.Bits));
                return FromLanes(_b.InsertElement(target.Name == "CreateScalar" ? LlvmContext.Null(vecType) : Native.LLVMGetPoison(vecType), a[0], L.ConstInt(L.I32, 0)));
            }
            case "ToVector128" or "ToVector128Unsafe" when a.Length == 1 && a[0].Type == RawVector64:
                return ArmToVector128(a[0]);
            case var n when n.StartsWith("As", StringComparison.Ordinal) && a.Length == 1 && a[0].Type == RawVector64
                && target.ReturnType is INamedTypeSymbol retVec && IsVector64Struct(retVec):
                return a[0];
            case "Create" when a.Length == 1 && a[0].Type == e.Llvm: // every lane the value
            {
                var lanes = Native.LLVMGetPoison(Native.LLVMVectorType(e.Llvm, (uint)(64 / e.Bits)));
                for (var i = 0; i < 64 / e.Bits; i++) lanes = _b.InsertElement(lanes, a[0], L.ConstInt(L.I32, i));
                return FromLanes(lanes);
            }
            case "Create" when a.Length == 64 / e.Bits && a.All(v => v.Type == e.Llvm):
            {
                if (a.All(v => Native.LLVMIsConstant(v) != 0))
                    return Native.LLVMConstBitCast(Native.LLVMConstVector(a, (uint)a.Length), RawVector64);
                var lanes = Native.LLVMGetPoison(Native.LLVMVectorType(e.Llvm, (uint)a.Length));
                for (var i = 0; i < a.Length; i++) lanes = _b.InsertElement(lanes, a[i], L.ConstInt(L.I32, i));
                return FromLanes(lanes);
            }
            case "GetElement" when a.Length == 2:
            {
                var lanes = new SimdElement(e.Type, e.Llvm, e.Bits, e.IsFloat, e.IsSigned);
                var bad = NewBlock("simd64.lane.bad");
                var ok = NewBlock("simd64.lane.ok");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.ULT, a[1], L.ConstInt(a[1].Type, 64 / e.Bits)), ok, bad);
                _b.PositionAtEnd(bad);
                // (software on x64: the IL's ThrowHelper)
                ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values. (Parameter 'index')");
                _b.PositionAtEnd(ok);
                return _b.ExtractElement(ToLanes(a[0], lanes), a[1]);
            }
            case "WidenLower" or "WidenUpper" when a.Length == 1:
                return Widened(target.Name == "WidenLower" ? 0 : 64 / e.Bits / 2, ElementOf(((INamedTypeSymbol)target.ReturnType).TypeArguments[0], at));
            case "Widen" when a.Length == 1:
            {
                var tuple = (INamedTypeSymbol)target.ReturnType;
                var wide = ElementOf(((INamedTypeSymbol)tuple.TupleElements[0].Type).TypeArguments[0], at);
                var pair = Native.LLVMGetPoison(T.Storage(tuple));
                pair = _b.InsertValue(pair, Widened(0, wide), 0);
                return _b.InsertValue(pair, Widened(64 / e.Bits / 2, wide), 1);
            }
            case "ConvertToDouble" or "ConvertToSingle" when a.Length == 1 && target.Parameters[0].Type is INamedTypeSymbol srcVec && IsVector64Struct(srcVec)
                && target.ReturnType is INamedTypeSymbol dstVec && IsVector64Struct(dstVec):
            {
                var source = ElementOfVector(srcVec, at);
                var dst = ElementOfVector(dstVec, at);
                if (source.Count != dst.Count) goto default;
                if (source.IsFloat && source.Bits == dst.Bits) return a[0];
                var opcode = source.IsFloat ? (source.Bits < dst.Bits ? LLVMOpcode.FPExt : LLVMOpcode.FPTrunc)
                    : (source.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP);
                return FromLanes(_b.Cast(opcode, ToLanes(a[0], source), VectorOf(dst)));
            }
            default:
                if (HostedBuiltinMember(target, null) is { } hosted) return DirectCall(hosted, a);
                throw CompileError.Unsupported($"'{target}' (Vector64 is lowered for the loads and widenings the framework's 128-bit paths use)", at);
        }
    }

    /// <summary>llvm.ctpop / cttz / ctlz of a lane bitmask, as an int.</summary>
    private LLVMValueRef BitCount(string name, LLVMValueRef bits, bool zeroIsPoison)
    {
        var f = zeroIsPoison ? _m.Intrinsic($"llvm.{name}.i{bits.Type.IntWidth}", bits.Type, bits.Type, L.I1) : _m.Intrinsic($"llvm.{name}.i{bits.Type.IntWidth}", bits.Type, bits.Type);
        var r = zeroIsPoison ? _b.Call(f.Type, f.Fn, [bits, L.True]) : _b.Call(f.Type, f.Fn, [bits]);
        return bits.Type.IntWidth == 32 ? r : _b.Cast(bits.Type.IntWidth < 32 ? LLVMOpcode.ZExt : LLVMOpcode.Trunc, r, L.I32);
    }

    private LLVMValueRef IntMinMax(bool min, SimdElement e, LLVMValueRef rawA, LLVMValueRef rawB)
    {
        var op = (e.IsSigned ? "s" : "u") + (min ? "min" : "max");
        var vector = VectorOf(e);
        var f = _m.Intrinsic($"llvm.{op}.v{e.Count}i{e.Bits}", vector, vector, vector);
        return Raw(_b.Call(f.Type, f.Fn, [View(rawA, e), View(rawB, e)]));
    }

    private LLVMValueRef IntAbs(SimdElement e, LLVMValueRef rawA)
    {
        var vector = VectorOf(e);
        var f = _m.Intrinsic($"llvm.abs.v{e.Count}i{e.Bits}", vector, vector, L.I1);
        return Raw(_b.Call(f.Type, f.Fn, [View(rawA, e), L.False])); // MinValue wraps to itself, matching .NET
    }

    private LLVMValueRef SimdEquals(SimdElement e, LLVMValueRef left, LLVMValueRef right)
    {
        var equal = Compare(e, "eq", left, right);
        if (e.IsFloat)
        {
            var (x, y) = (View(left, e), View(right, e));
            var bothNaN = _b.BinOp(LLVMOpcode.And, _b.FCmp(LLVMRealPredicate.UNO, x, x), _b.FCmp(LLVMRealPredicate.UNO, y, y));
            equal = _b.BinOp(LLVMOpcode.Or, equal, Raw(_b.Cast(LLVMOpcode.SExt, bothNaN, IntVectorOf(e))));
        }
        return AllSet(equal, e);
    }

    private LLVMValueRef SimdHash(SimdElement e, LLVMValueRef value, IOperation at)
    {
        var view = View(value, e);
        LLVMValueRef h = L.ConstInt(L.I32, 17);
        for (var i = 0; i < e.Count; i++)
            h = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Mul, h, L.ConstInt(L.I32, 31)),
                HashOf(e.Type, _b.ExtractElement(view, L.ConstInt(L.I32, i)), at));
        return h;
    }

    private LLVMValueRef FormatSimd(LLVMValueRef value, SimdElement e, IOperation at)
    {
        var view = View(value, e);
        var sb = CallRuntime("csrt_sb_new", L.Ptr, [L.I32], L.ConstInt(L.I32, 32));
        SbText(sb, "<");
        for (var i = 0; i < e.Count; i++)
        {
            if (i > 0) SbText(sb, ", ");
            Sb("csrt_sb_append_string", sb, FormatValue(_b.ExtractElement(view, L.ConstInt(L.I32, i)), e.Type, at), L.Ptr);
        }
        SbText(sb, ">");
        return CallRuntime("csrt_sb_to_string", L.Ptr, [L.Ptr], sb);
    }

    internal void EmitSimdBoxToString(INamedTypeSymbol vector)
    {
        var value = LoadPayload(BoxPayload(_fn.Fn.Param(0)), vector);
        _b.Ret(FormatSimd(value, ElementOfVector(vector), null!));
        Finish();
    }

    internal void EmitSimdBoxEquals(INamedTypeSymbol vector, LLVMValueRef mt)
    {
        var (self, other) = (_fn.Fn.Param(0), _fn.Fn.Param(1));
        var e = ElementOfVector(vector);
        var value = LoadPayload(BoxPayload(self), vector);
        _b.Ret(ShortCircuit(isAnd: true,
        [
            () => _b.ICmp(LLVMIntPredicate.NE, other, LlvmContext.Null(L.Ptr)),
            () => _b.ICmp(LLVMIntPredicate.EQ, _b.Load(L.Ptr, other), mt),
            () => SimdEquals(e, value, LoadPayload(BoxPayload(other), vector)),
        ]));
        Finish();
    }

    internal void EmitSimdBoxHash(INamedTypeSymbol vector)
    {
        var value = LoadPayload(BoxPayload(_fn.Fn.Param(0)), vector);
        _b.Ret(SimdHash(ElementOfVector(vector), value, null!));
        Finish();
    }

    private LLVMValueRef Select(LLVMValueRef rawMask, LLVMValueRef rawA, LLVMValueRef rawB) =>
        _b.BinOp(LLVMOpcode.Or, _b.BinOp(LLVMOpcode.And, rawA, rawMask), _b.BinOp(LLVMOpcode.And, rawB, _b.Not(rawMask)));

    /// <summary>
    /// GetElement / WithElement throw ArgumentOutOfRangeException for an index outside the vector: RyuJIT expands them with its range-check
    /// helper (the parameterless exception, "Specified argument was out of the range of valid values."), on the JIT and NativeAOT alike.
    /// </summary>
    private void CheckLane(LLVMValueRef index, SimdElement e, string parameter = "")
    {
        var bad = NewBlock("simd.lane.bad");
        var ok = NewBlock("simd.lane.ok");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.ULT, index, L.ConstInt(index.Type, e.Count)), ok, bad);
        _b.PositionAtEnd(bad);
        ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values." + parameter);
        _b.PositionAtEnd(ok);
    }
}
