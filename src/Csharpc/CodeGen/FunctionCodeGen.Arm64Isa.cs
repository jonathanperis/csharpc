using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// The arm64 half of the hardware-intrinsic classes (FunctionCodeGen.X86Isa.cs has the answers): AdvSimd and ArmBase, which every arm64 CPU has,
/// and Crc32, Dp, Rdm, Aes, Sha1 and Sha256, whose instructions are emitted in a function of their own with the feature enabled when the module's
/// CPU may lack it. A member lowers to the instruction .NET emits: an LLVM AArch64 intrinsic, or generic IR that LLVM selects to it.
/// <para>
/// The members follow a naming scheme, so one operation is lowered once and its variants are derived from it: <c>...Upper</c> takes the upper half
/// of the operands it widens, or appends to a lower half it narrows into; <c>...BySelectedScalar</c> and <c>...ByScalar</c> repeat one lane of the
/// last vector; <c>...Scalar</c> computes lane 0 and zeroes the rest (what a scalar SIMD instruction leaves in the register).
/// </para>
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>A vector operand: its raw bytes and its lanes.</summary>
    private readonly record struct ArmVector(LLVMValueRef Raw, SimdElement E);

    private static string ArmSuffix(SimdElement e) => $"v{e.Count}{(e.IsFloat ? "f" : "i")}{e.Bits}";

    private SimdElement ArmInts(SimdElement e, int bits, bool signed = false, int? width = null) =>
        new(e.Type, bits switch { 8 => L.I8, 16 => L.I16, 32 => L.I32, _ => L.I64 }, bits, false, signed, width ?? e.Width);

    private LLVMValueRef ArmView(ArmVector v) => View(v.Raw, v.E);

    /// <summary>One half of a 128-bit vector.</summary>
    private ArmVector ArmHalf(ArmVector v, bool upper)
    {
        var count = v.E.Count / 2;
        var start = upper ? count : 0;
        Span<int> mask = stackalloc int[count];
        for (var i = 0; i < count; i++) mask[i] = start + i;
        return new(Raw(ShuffleConst(ArmView(v), Native.LLVMGetPoison(VectorOf(v.E)), mask)), v.E with { Width = 64 });
    }

    private LLVMValueRef ArmConcat(LLVMValueRef rawLower, LLVMValueRef rawUpper) =>
        ShuffleConst(rawLower, rawUpper, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]);

    /// <summary>A 64-bit vector in the lower half of a 128-bit one, the upper half zero.</summary>
    private LLVMValueRef ArmToVector128(LLVMValueRef raw) => ArmConcat(raw, LlvmContext.Null(RawVector64));

    /// <summary>Every lane of <paramref name="shape"/> the given lane of <paramref name="table"/>.</summary>
    private ArmVector ArmSplatLane(ArmVector table, int lane, SimdElement shape)
    {
        var count = shape.Width / table.E.Bits;
        Span<int> mask = stackalloc int[count];
        mask.Fill(lane);
        return new(Raw(ShuffleConst(ArmView(table), Native.LLVMGetPoison(VectorOf(table.E)), mask)), table.E with { Width = shape.Width });
    }

    /// <summary>Lane 0 of a vector, the other lanes zero, in the (64-bit) shape of <paramref name="result"/>.</summary>
    private LLVMValueRef ArmLaneZero(LLVMValueRef raw, SimdElement lanes, SimdElement result) =>
        Raw(_b.InsertElement(LlvmContext.Null(VectorOf(result)), _b.ExtractElement(View(raw, lanes), L.ConstInt(L.I32, 0)), L.ConstInt(L.I32, 0)));

    private LLVMValueRef ArmIntrinsic(string name, LLVMTypeRef ret, params LLVMValueRef[] args)
    {
        var f = _m.Intrinsic("llvm.aarch64." + name, ret, [.. args.Select(x => x.Type)]);
        return _b.Call(f.Type, f.Fn, args);
    }

    /// <summary>An instruction of an optional extension: inline where the module's CPU has it, else in a function compiled with it.</summary>
    private LLVMValueRef ArmFeatureIntrinsic(string feature, string name, LLVMTypeRef ret, params LLVMValueRef[] args)
    {
        if (_m.Types.Target.HasArm64Feature(feature)) return ArmIntrinsic(name, ret, args);
        LLVMTypeRef[] types = [.. args.Select(x => x.Type)];
        var helper = _m.FeatureHelper("csharpc.isa." + name, "+" + feature, ret, types, (b, fn) =>
        {
            var f = _m.Intrinsic("llvm.aarch64." + name, ret, types);
            b.Ret(b.Call(f.Type, f.Fn, [.. Enumerable.Range(0, types.Length).Select(i => fn.Param((uint)i))]));
        });
        return _b.Call(helper.Type, helper.Fn, args);
    }

    private LLVMValueRef ArmLoad(LLVMTypeRef type, LLVMValueRef address, long offset = 0)
    {
        var load = _b.Load(type, offset == 0 ? address : _b.Gep(L.I8, address, [L.ConstInt(L.I64, offset)]));
        Native.LLVMSetAlignment(load, 1);
        return load;
    }

    private void ArmStore(LLVMValueRef value, LLVMValueRef address, long offset = 0) =>
        Native.LLVMSetAlignment(_b.Store(value, offset == 0 ? address : _b.Gep(L.I8, address, [L.ConstInt(L.I64, offset)])), 1);

    /// <summary>
    /// An immediate operand. A constant in range is the instruction's; any other value takes .NET's fallback: a jump table over the valid ones, and
    /// ArgumentOutOfRangeException outside them.
    /// </summary>
    private LLVMValueRef ArmImmediate(LLVMValueRef value, int low, int high, Func<int, LLVMValueRef> emit)
    {
        var constant = ConstantImmediate(value);
        if (constant is { } c && c >= low && c <= high) return emit(c);
        var bad = NewBlock("isa.immediate.bad");
        if (constant is not null)
        {
            _b.Br(bad);
            _b.PositionAtEnd(bad);
            ThrowImmediate();
            _b.PositionAtEnd(NewBlock("isa.unreachable"));
            return emit(low);
        }
        var done = NewBlock("isa.immediate.done");
        var from = _b.InsertBlock;
        var cases = new List<(LLVMValueRef, LLVMBasicBlockRef)>();
        var results = new List<(LLVMValueRef Value, LLVMBasicBlockRef Block)>();
        for (var i = low; i <= high; i++)
        {
            var block = NewBlock("isa.immediate");
            cases.Add((L.ConstInt(value.Type, i), block));
            _b.PositionAtEnd(block);
            var r = emit(i);
            results.Add((r, _b.InsertBlock));
            _b.Br(done);
        }
        _b.PositionAtEnd(from);
        _b.Switch(value, bad, cases);
        _b.PositionAtEnd(bad);
        ThrowImmediate();
        _b.PositionAtEnd(done);
        if (results[0].Value.Handle == IntPtr.Zero) return default; // a store
        var phi = _b.Phi(results[0].Value.Type);
        foreach (var (r, block) in results) IrBuilder.AddIncoming(phi, r, block);
        return phi;

        void ThrowImmediate() =>
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values.");
    }

    private LLVMValueRef? EmitArmIsa(IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var (isa, _, _) = IsaOf(target.ContainingType);
        var name = target.Name;
        var parameters = target.Parameters;
        SimdElement? VectorAt(ITypeSymbol type) =>
            S(type) is INamedTypeSymbol { Name: "Vector128" or "Vector64", Arity: 1 } v && InIntrinsicsNamespace(v) ? ElementOfVector(v, at) : null;
        // a tuple of vectors (the operands and results of the structure loads and stores, and of table lookups)
        SimdElement[]? VectorsAt(ITypeSymbol type) =>
            S(type) is INamedTypeSymbol { IsTupleType: true } t && VectorAt(t.TupleElements[0].Type) is not null ? [.. t.TupleElements.Select(x => VectorAt(x.Type)!.Value)] : null;
        ArmVector[] Vectors(int i) => VectorsAt(parameters[i].Type) is { } es
            ? [.. es.Select((e, k) => new ArmVector(_b.ExtractValue(a[i], (uint)k), e))] : [new(a[i], VectorAt(parameters[i].Type)!.Value)];
        LLVMValueRef Tuple(IEnumerable<LLVMValueRef> values)
        {
            var pair = Native.LLVMGetPoison(T.Storage(S(target.ReturnType)));
            uint k = 0;
            foreach (var v in values) pair = _b.InsertValue(pair, v, k++);
            return pair;
        }
        var result = target.ReturnsVoid ? null : VectorAt(target.ReturnType);
        var none = default(LLVMValueRef);

        switch (isa)
        {
            case "ArmBase": return EmitArmBase(name, parameters, a);
            case "Crc32" when a.Length == 2:
            {
                var suffix = a[1].Type.IntWidth switch { 8 => "b", 16 => "h", 32 => "w", _ => "x" };
                var data = a[1].Type.IntWidth < 32 ? _b.Cast(LLVMOpcode.ZExt, a[1], L.I32) : a[1];
                return ArmFeatureIntrinsic("crc", $"crc32{(name == "ComputeCrc32C" ? "c" : "")}{suffix}", L.I32, a[0], data);
            }
            case "Aes" or "Sha1" or "Sha256" or "Sha3" or "Sm4": return EmitArmCrypto(isa, name, parameters, a);
        }

        // --- loads, stores, lane moves ---
        switch (name)
        {
            case "LoadVector128" or "LoadVector64": return ArmLoad(RawOf(result!.Value), a[0]);
            case "LoadAndReplicateToVector128" or "LoadAndReplicateToVector64":
                return Raw(Splat(ArmLoad(result!.Value.Llvm, a[0]), result.Value));
            case "Load2xVector64" or "Load3xVector64" or "Load4xVector64" or "Load2xVector128" or "Load3xVector128" or "Load4xVector128"
                or "LoadPairVector64" or "LoadPairVector128" or "LoadPairVector64NonTemporal" or "LoadPairVector128NonTemporal":
            {
                var es = VectorsAt(target.ReturnType)!;
                return Tuple(es.Select((e, k) => ArmLoad(RawOf(e), a[0], k * e.Width / 8)));
            }
            case "LoadPairScalarVector64" or "LoadPairScalarVector64NonTemporal":
            {
                var es = VectorsAt(target.ReturnType)!;
                return Tuple(es.Select((e, k) => Raw(_b.InsertElement(LlvmContext.Null(VectorOf(e)), ArmLoad(e.Llvm, a[0], k * e.Bits / 8), L.ConstInt(L.I32, 0)))));
            }
            case "LoadAndReplicateToVector64x2" or "LoadAndReplicateToVector64x3" or "LoadAndReplicateToVector64x4"
                or "LoadAndReplicateToVector128x2" or "LoadAndReplicateToVector128x3" or "LoadAndReplicateToVector128x4":
            {
                var es = VectorsAt(target.ReturnType)!;
                return Tuple(es.Select((e, k) => Raw(Splat(ArmLoad(e.Llvm, a[0], k * e.Bits / 8), e))));
            }
            case "Load2xVector64AndUnzip" or "Load3xVector64AndUnzip" or "Load4xVector64AndUnzip"
                or "Load2xVector128AndUnzip" or "Load3xVector128AndUnzip" or "Load4xVector128AndUnzip": // LD2/LD3/LD4
            {
                var es = VectorsAt(target.ReturnType)!;
                var loaded = ArmIntrinsic($"neon.ld{es.Length}.{ArmSuffix(es[0])}.p0", L.Struct([.. es.Select(VectorOf)]), a[0]);
                return Tuple(es.Select((_, k) => Raw(_b.ExtractValue(loaded, (uint)k))));
            }
            case "LoadAndInsertScalar": // (vector or vectors, lane, address): LD1..LD4 of one lane
            {
                var vs = Vectors(0);
                var e = vs[0].E;
                return ArmImmediate(a[1], 0, e.Count - 1, lane =>
                {
                    var inserted = vs.Select((v, k) => Raw(_b.InsertElement(ArmView(v), ArmLoad(e.Llvm, a[2], k * e.Bits / 8), L.ConstInt(L.I32, lane)))).ToArray();
                    return VectorsAt(target.ReturnType) is null ? inserted[0] : Tuple(inserted);
                });
            }
            case "Store":
            {
                var vs = Vectors(1);
                for (var k = 0; k < vs.Length; k++) ArmStore(vs[k].Raw, a[0], k * vs[k].E.Width / 8);
                return none;
            }
            case "StorePair" or "StorePairNonTemporal":
                ArmStore(a[1], a[0]);
                ArmStore(a[2], a[0], VectorAt(parameters[1].Type)!.Value.Width / 8);
                return none;
            case "StorePairScalar" or "StorePairScalarNonTemporal":
            {
                var e = VectorAt(parameters[1].Type)!.Value;
                for (var k = 0; k < 2; k++) ArmStore(_b.ExtractElement(View(a[k + 1], e), L.ConstInt(L.I32, 0)), a[0], k * e.Bits / 8);
                return none;
            }
            case "StoreSelectedScalar": // (address, vector or vectors, lane)
            {
                var vs = Vectors(1);
                return ArmImmediate(a[2], 0, vs[0].E.Count - 1, lane =>
                {
                    for (var k = 0; k < vs.Length; k++) ArmStore(_b.ExtractElement(ArmView(vs[k]), L.ConstInt(L.I32, lane)), a[0], k * vs[k].E.Bits / 8);
                    return none;
                });
            }
            case "StoreVectorAndZip": // ST2/ST3/ST4
            {
                var vs = Vectors(1);
                ArmIntrinsic($"neon.st{vs.Length}.{ArmSuffix(vs[0].E)}.p0", L.Void, [.. vs.Select(ArmView), a[0]]);
                return none;
            }
            case "DuplicateToVector128" or "DuplicateToVector64": return Raw(Splat(a[0], result!.Value));
            case "DuplicateSelectedScalarToVector128" or "DuplicateSelectedScalarToVector64":
            {
                var v = Vectors(0)[0];
                return ArmImmediate(a[1], 0, v.E.Count - 1, lane => ArmSplatLane(v, lane, result!.Value).Raw);
            }
            case "Extract" when a.Length == 2:
            {
                var v = Vectors(0)[0];
                return ArmImmediate(a[1], 0, v.E.Count - 1, lane => _b.ExtractElement(ArmView(v), L.ConstInt(L.I32, lane)));
            }
            case "Insert" when a.Length == 3:
            {
                var v = Vectors(0)[0];
                return ArmImmediate(a[1], 0, v.E.Count - 1, lane => Raw(_b.InsertElement(ArmView(v), a[2], L.ConstInt(L.I32, lane))));
            }
            case "InsertScalar" when a.Length == 3: // lane 0 of a 64-bit vector
            {
                var v = Vectors(0)[0];
                var laneZero = _b.ExtractElement(ArmView(Vectors(2)[0]), L.ConstInt(L.I32, 0));
                return ArmImmediate(a[1], 0, v.E.Count - 1, lane => Raw(_b.InsertElement(ArmView(v), laneZero, L.ConstInt(L.I32, lane))));
            }
            case "InsertSelectedScalar" when a.Length == 4:
            {
                var (v, from) = (Vectors(0)[0], Vectors(2)[0]);
                return ArmImmediate(a[1], 0, v.E.Count - 1, lane => ArmImmediate(a[3], 0, from.E.Count - 1, source =>
                    Raw(_b.InsertElement(ArmView(v), _b.ExtractElement(ArmView(from), L.ConstInt(L.I32, source)), L.ConstInt(L.I32, lane)))));
            }
            case "ExtractVector128" or "ExtractVector64" when a.Length == 3: // EXT
            {
                var (x, y) = (Vectors(0)[0], Vectors(1)[0]);
                return ArmImmediate(a[2], 0, x.E.Count - 1, from =>
                {
                    Span<int> mask = stackalloc int[x.E.Count];
                    for (var i = 0; i < x.E.Count; i++) mask[i] = from + i;
                    return Raw(ShuffleConst(ArmView(x), ArmView(y), mask));
                });
            }
            case "VectorTableLookup" or "VectorTableLookupExtension": // TBL / TBX: an index outside the table gives zero / keeps the default's lane
            {
                var extension = name == "VectorTableLookupExtension";
                var table = Vectors(extension ? 1 : 0);
                LLVMValueRef[] args = [.. extension ? [a[0]] : Array.Empty<LLVMValueRef>(), .. table.Select(t => t.Raw), a[^1]];
                return ArmIntrinsic($"neon.{(extension ? "tbx" : "tbl")}{table.Length}.v{result!.Value.Width / 8}i8", RawOf(result.Value), args);
            }
        }
        if (result is not { } r) return null;

        // --- the operations, normalized (see the class comment) ---
        var hasImmediate = parameters.Length > 1 && S(parameters[^1].Type).SpecialType == SpecialType.System_Byte;
        var operands = Enumerable.Range(0, parameters.Length - (hasImmediate ? 1 : 0)).Select(i => Vectors(i)[0]).ToArray();
        if (operands.Length == 0) return null;
        var selected = name.Contains("BySelected", StringComparison.Ordinal);
        var operation = name.Replace("BySelectedScalar", "", StringComparison.Ordinal).Replace("BySelectedQuadruplet", "", StringComparison.Ordinal);
        var byScalar = operation.Contains("ByScalar", StringComparison.Ordinal);
        operation = operation.Replace("ByScalar", "", StringComparison.Ordinal);
        var scalar = operation.Contains("Scalar", StringComparison.Ordinal);
        operation = operation.Replace("Scalar", "", StringComparison.Ordinal);
        var upper = operation.Contains("Upper", StringComparison.Ordinal);
        operation = operation.Replace("Upper", "", StringComparison.Ordinal).Replace("Lower", "", StringComparison.Ordinal);

        LLVMValueRef? Emit(int? immediate)
        {
            var v = operands.ToArray();
            if (selected && isa == "Dp") // four bytes as one 32-bit lane
            {
                var quad = ArmSplatLane(v[^1] with { E = ArmInts(v[^1].E, 32) }, immediate!.Value, v[^2].E);
                v[^1] = new(quad.Raw, v[^2].E with { IsSigned = v[^1].E.IsSigned });
            }
            else if (selected) v[^1] = ArmSplatLane(v[^1], immediate!.Value, v[^2].E);
            else if (byScalar) v[^1] = ArmSplatLane(v[^1], 0, v[^2].E);
            if (selected) immediate = null;
            if (upper && v[0].E.Width == 64 && r.Width == 128) // narrows into the upper half
                return ArmOperation(isa, operation, v[1..], r with { Width = 64 }, immediate) is { } narrowed ? ArmConcat(v[0].Raw, narrowed) : null;
            if (upper) v = [.. v.Select(x => x.E.Bits < r.Bits ? ArmHalf(x, upper: true) : x)];
            if (!scalar) return ArmOperation(isa, operation, v, r, immediate);

            if (operation.Contains("Pairwise", StringComparison.Ordinal) || operation.EndsWith("Across", StringComparison.Ordinal))
                return ArmPairwiseScalar(operation, v, r);
            if (operation == "ReciprocalExponent")
                return Raw(_b.InsertElement(LlvmContext.Null(VectorOf(r)),
                    ArmIntrinsic($"neon.frecpx.f{r.Bits}", r.Llvm, _b.ExtractElement(ArmView(v[0]), L.ConstInt(L.I32, 0))), L.ConstInt(L.I32, 0)));
            // Lane 0 of the operation on whole vectors; where the lane width changes, the wider ones are 128 bits.
            var bits = v.Select(x => x.E.Bits).Append(r.Bits).ToArray();
            var mixed = bits.Min() != bits.Max();
            if (mixed) v = [.. v.Select(x => x.E.Bits == bits.Max() && x.E.Width == 64 ? new ArmVector(ArmToVector128(x.Raw), x.E with { Width = 128 }) : x)];
            var shape = r with { Width = mixed && r.Bits == bits.Max() ? 128 : 64 };
            return ArmOperation(isa, operation, v, shape, immediate) is { } whole ? ArmLaneZero(whole, shape, r) : null;
        }

        if (!hasImmediate) return Emit(null);
        var (low, high) = selected ? (0, operands[^1].E.Width / (isa == "Dp" ? 32 : operands[^1].E.Bits) - 1)
            : operation.StartsWith("ShiftRight", StringComparison.Ordinal)
                ? (1, operation.Contains("Narrowing", StringComparison.Ordinal) ? r.Bits : operands[^1].E.Bits)
            : (0, operands[^1].E.Bits - 1);
        // The plain shifts have no fallback table: RyuJIT turns any other count into the shift by a vector of it (USHL / SSHL, by its low byte, negated
        // for a right shift), so a count past the width clears the lanes or fills them with the sign, and 255 shifts the other way by one.
        if (operation is "ShiftLeftLogical" or "ShiftRightLogical" or "ShiftRightArithmetic" && !(ConstantImmediate(a[^1]) is { } known && known >= low && known <= high))
        {
            var lanes = operands[0].E with { IsFloat = false };
            var count = _b.Cast(LLVMOpcode.ZExt, a[^1], L.I64);
            if (operation != "ShiftLeftLogical") count = _b.Neg(count);
            if (lanes.Bits < 64) count = _b.Cast(LLVMOpcode.Trunc, count, lanes.Llvm);
            var shifted = Raw(ArmIntrinsic($"neon.{(operation == "ShiftRightArithmetic" ? "s" : "u")}shl.{ArmSuffix(lanes)}", VectorOf(lanes), ArmView(operands[0]), Splat(count, lanes)));
            return scalar ? ArmLaneZero(shifted, lanes, r) : shifted;
        }
        return ArmImmediate(a[^1], low, high, i => Emit(i) ?? throw UnsupportedIsaMember(target, at));
    }

    private LLVMValueRef? EmitArmBase(string name, System.Collections.Immutable.ImmutableArray<IParameterSymbol> parameters, LLVMValueRef[] a)
    {
        switch (name)
        {
            case "Yield": // the hint instruction
                ArmIntrinsic("hint", L.Void, L.ConstInt(L.I32, 1));
                return default(LLVMValueRef);
            case "LeadingZeroCount":
            {
                var f = _m.Intrinsic($"llvm.ctlz.i{a[0].Type.IntWidth}", a[0].Type, a[0].Type, L.I1);
                var count = _b.Call(f.Type, f.Fn, [a[0], L.False]);
                return a[0].Type.IntWidth == 64 ? _b.Cast(LLVMOpcode.Trunc, count, L.I32) : count;
            }
            case "LeadingSignCount":
                return a[0].Type.IntWidth == 64 ? ArmIntrinsic("cls64", L.I32, a[0]) : ArmIntrinsic("cls", L.I32, a[0]);
            case "MultiplyHigh": // the upper 64 bits of the product (SMULH / UMULH)
            {
                var extend = parameters[0].Type.SpecialType == SpecialType.System_Int64 ? LLVMOpcode.SExt : LLVMOpcode.ZExt;
                var wide = L.IntType(128);
                var product = _b.BinOp(LLVMOpcode.Mul, _b.Cast(extend, a[0], wide), _b.Cast(extend, a[1], wide));
                return _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, product, L.ConstInt(wide, 64)), L.I64);
            }
            case "ReverseElementBits":
            {
                var f = _m.Intrinsic($"llvm.bitreverse.i{a[0].Type.IntWidth}", a[0].Type, a[0].Type);
                return _b.Call(f.Type, f.Fn, [a[0]]);
            }
        }
        return null;
    }

    private LLVMValueRef? EmitArmCrypto(string isa, string name, System.Collections.Immutable.ImmutableArray<IParameterSymbol> parameters, LLVMValueRef[] a)
    {
        var v16i8 = VecType(L.I8, 16);
        var v4i32 = VecType(L.I32, 4);
        var v2i64 = VecType(L.I64, 2);
        LLVMValueRef Words(int i) => _b.Cast(LLVMOpcode.BitCast, a[i], v4i32);
        LLVMValueRef Longs(int i) => _b.Cast(LLVMOpcode.BitCast, a[i], v2i64);
        LLVMValueRef Word(int i) => _b.ExtractElement(_b.Cast(LLVMOpcode.BitCast, a[i], VecType(L.I32, 2)), L.ConstInt(L.I32, 0)); // lane 0 of a Vector64<uint>
        switch (isa, name, a.Length)
        {
            case ("Aes", "Encrypt", 2): return ArmFeatureIntrinsic("aes", "crypto.aese", v16i8, a[0], a[1]);
            case ("Aes", "Decrypt", 2): return ArmFeatureIntrinsic("aes", "crypto.aesd", v16i8, a[0], a[1]);
            case ("Aes", "MixColumns", 1): return ArmFeatureIntrinsic("aes", "crypto.aesmc", v16i8, a[0]);
            case ("Aes", "InverseMixColumns", 1): return ArmFeatureIntrinsic("aes", "crypto.aesimc", v16i8, a[0]);
            case ("Aes", "PolynomialMultiplyWideningLower" or "PolynomialMultiplyWideningUpper", 2): // PMULL / PMULL2 of 64-bit lanes
            {
                var upper = name.EndsWith("Upper", StringComparison.Ordinal);
                LLVMValueRef Lane(int i) => _b.ExtractElement(_b.Cast(LLVMOpcode.BitCast, a[i], VecType(L.I64, upper ? 2 : 1)), L.ConstInt(L.I32, upper ? 1 : 0));
                return ArmFeatureIntrinsic("aes", "neon.pmull64", v16i8, Lane(0), Lane(1));
            }
            case ("Sha1", "FixedRotate", 1):
                return Raw(_b.InsertElement(LlvmContext.Null(VecType(L.I32, 2)), ArmFeatureIntrinsic("sha2", "crypto.sha1h", L.I32, Word(0)), L.ConstInt(L.I32, 0)));
            case ("Sha1", "HashUpdateChoose", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha1c", v4i32, Words(0), Word(1), Words(2)));
            case ("Sha1", "HashUpdateMajority", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha1m", v4i32, Words(0), Word(1), Words(2)));
            case ("Sha1", "HashUpdateParity", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha1p", v4i32, Words(0), Word(1), Words(2)));
            case ("Sha1", "ScheduleUpdate0", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha1su0", v4i32, Words(0), Words(1), Words(2)));
            case ("Sha1", "ScheduleUpdate1", 2): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha1su1", v4i32, Words(0), Words(1)));
            case ("Sha256", "HashUpdate1", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha256h", v4i32, Words(0), Words(1), Words(2)));
            case ("Sha256", "HashUpdate2", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha256h2", v4i32, Words(0), Words(1), Words(2)));
            case ("Sha256", "ScheduleUpdate0", 2): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha256su0", v4i32, Words(0), Words(1)));
            case ("Sha256", "ScheduleUpdate1", 3): return Raw(ArmFeatureIntrinsic("sha2", "crypto.sha256su1", v4i32, Words(0), Words(1), Words(2)));
            case ("Sha3", "Xor", 3): return Raw(ArmFeatureIntrinsic("sha3", "crypto.eor3u.v2i64", v2i64, Longs(0), Longs(1), Longs(2)));
            case ("Sha3", "BitwiseClearXor", 3): return Raw(ArmFeatureIntrinsic("sha3", "crypto.bcaxu.v2i64", v2i64, Longs(0), Longs(1), Longs(2)));
            case ("Sha3", "BitwiseRotateLeftBy1AndXor", 2): return Raw(ArmFeatureIntrinsic("sha3", "crypto.rax1", v2i64, Longs(0), Longs(1)));
            case ("Sha3", "XorRotateRight", 3):
                return ArmImmediate(a[2], 0, 63, imm =>
                {
                    if (_m.Types.Target.HasArm64Feature("sha3"))
                        return Raw(ArmIntrinsic("crypto.xar", v2i64, Longs(0), Longs(1), L.ConstInt(L.I64, imm)));
                    var helper = _m.FeatureHelper($"csharpc.isa.crypto.xar.{imm}", "+sha3", v2i64, [v2i64, v2i64], (b, fn) =>
                    {
                        var f = _m.Intrinsic("llvm.aarch64.crypto.xar", v2i64, v2i64, v2i64, L.I64);
                        b.Ret(b.Call(f.Type, f.Fn, [fn.Param(0), fn.Param(1), L.ConstInt(L.I64, imm)]));
                    });
                    return Raw(_b.Call(helper.Type, helper.Fn, [Longs(0), Longs(1)]));
                });
            case ("Sm4", "Encode", 2): return Raw(ArmFeatureIntrinsic("sm4", "crypto.sm4e", v4i32, Words(0), Words(1)));
            case ("Sm4", "KeyUpdate", 2): return Raw(ArmFeatureIntrinsic("sm4", "crypto.sm4ekey", v4i32, Words(0), Words(1)));
        }
        return null;
    }

    /// <summary>The across-a-pair forms with a scalar result (<c>AddPairwiseScalar</c>, <c>AddPairwiseWideningScalar</c>...): the rest of the vector is zero.</summary>
    private LLVMValueRef? ArmPairwiseScalar(string operation, ArmVector[] v, SimdElement r)
    {
        if (operation.StartsWith("AddPairwiseWidening", StringComparison.Ordinal)) return ArmOperation("AdvSimd", operation, v, r, null); // one 64-bit lane
        if (v.Length != 1 || v[0].E.Count != 2) return null;
        // the two lanes as the pairwise instruction on (v, v): lane 0 is their result
        return ArmOperation("AdvSimd", operation, [v[0], v[0]], v[0].E, null) is { } pair ? ArmLaneZero(pair, v[0].E, r) : null;
    }

    /// <summary>One operation on whole vectors, under its normalized name; <paramref name="r"/> is the result's shape.</summary>
    private LLVMValueRef? ArmOperation(string isa, string operation, ArmVector[] v, SimdElement r, int? immediate)
    {
        var e = v[0].E;
        var vector = VectorOf(r);
        LLVMValueRef X(int i) => ArmView(v[i]);
        LLVMValueRef Bin(LLVMOpcode op, LLVMValueRef x, LLVMValueRef y) => _b.BinOp(op, x, y);
        // an intrinsic whose operands all have the result's type: its name ends in that type
        LLVMValueRef Same(string intrinsic, params LLVMValueRef[] args) => Raw(ArmIntrinsic($"neon.{intrinsic}.{ArmSuffix(r)}", vector, args));
        string Sign(SimdElement x) => x.IsSigned ? "s" : "u";
        LLVMValueRef Generic(string intrinsic, SimdElement x, params LLVMValueRef[] args)
        {
            var f = _m.Intrinsic($"llvm.{intrinsic}.{ArmSuffix(x)}", VectorOf(x), [.. args.Select(y => y.Type)]);
            return _b.Call(f.Type, f.Fn, args);
        }
        // an operand with lanes as wide as the result's
        LLVMValueRef Widened(int i) => v[i].E.Bits == r.Bits ? X(i) : _b.Cast(v[i].E.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, X(i), vector);
        LLVMValueRef Mask(LLVMValueRef lanes) => Raw(_b.Cast(LLVMOpcode.SExt, lanes, IntVectorOf(e)));
        LLVMValueRef SplatInt(SimdElement x, long value) => Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(x.Llvm, value), x.Count)], (uint)x.Count);
        LLVMValueRef Product(int i, int j) => Bin(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, X(i), X(j));
        LLVMValueRef Difference(int i, int j)
        {
            var x = v[i].E;
            return ArmIntrinsic($"neon.{(x.IsFloat ? "f" : Sign(x))}abd.{ArmSuffix(x)}", VectorOf(x), X(i), X(j));
        }
        LLVMValueRef PairwiseLong(int i)
        {
            var x = v[i].E;
            return ArmIntrinsic($"neon.{Sign(x)}addlp.{ArmSuffix(r)}.{ArmSuffix(x)}", vector, X(i));
        }
        LLVMValueRef DoublingLong(int i, int j) => ArmIntrinsic($"neon.sqdmull.{ArmSuffix(r)}", vector, X(i), X(j));
        LLVMValueRef SignedSaturating(string op, LLVMValueRef x, LLVMValueRef y) => Generic($"s{op}.sat", r, x, y);
        // an inline-asm operand: the whole vector, or its lane 0 in a scalar instruction
        string Register(int i, bool lane) => lane ? $"${{{i}:{(r.Bits == 32 ? "s" : "d")}}}" : $"${i}.{r.Count}{(r.Bits == 32 ? "s" : "d")}";
        // (addend, left, right) as FMLA/FMLS, or as the scalar instruction (one lane, or a form that only exists as one)
        LLVMValueRef Exact(string? whole, string lane)
        {
            var type = L.FunctionType(vector, vector, vector, vector);
            var text = whole is null || r.Count == 1 ? $"{lane} {Register(0, true)}, {Register(2, true)}, {Register(3, true)}, {Register(1, true)}"
                : $"{whole} {Register(0, false)}, {Register(2, false)}, {Register(3, false)}";
            return CallPureAsm(type, text, whole is null || r.Count == 1 ? "=w,w,w,w" : "=w,0,w,w", [X(0), X(1), X(2)]);
        }
        // a right shift by 1..width: all of the lane's bits may go
        LLVMValueRef ShiftRight(LLVMValueRef x, SimdElement lanes, int count, bool arithmetic, bool rounded)
        {
            if (rounded) return ArmIntrinsic($"neon.{(arithmetic ? "s" : "u")}rshl.{ArmSuffix(lanes)}", VectorOf(lanes), x, SplatInt(lanes, -count));
            if (count < lanes.Bits) return Bin(arithmetic ? LLVMOpcode.AShr : LLVMOpcode.LShr, x, SplatInt(lanes, count));
            return arithmetic ? Bin(LLVMOpcode.AShr, x, SplatInt(lanes, lanes.Bits - 1)) : LlvmContext.Null(VectorOf(lanes));
        }

        switch (isa, operation)
        {
            case ("Dp", "DotProduct"):
            {
                var lanes = v[1].E;
                return Raw(ArmFeatureIntrinsic("dotprod", $"neon.{Sign(lanes)}dot.{ArmSuffix(r)}.{ArmSuffix(lanes)}", vector, X(0), X(1), X(2)));
            }
            case ("Rdm", "MultiplyRoundedDoublingAndAddSaturateHigh"):
                return Raw(ArmFeatureIntrinsic("rdm", $"neon.sqrdmlah.{ArmSuffix(r)}", vector, X(0), X(1), X(2)));
            case ("Rdm", "MultiplyRoundedDoublingAndSubtractSaturateHigh"):
                return Raw(ArmFeatureIntrinsic("rdm", $"neon.sqrdmlsh.{ArmSuffix(r)}", vector, X(0), X(1), X(2)));
        }
        if (isa != "AdvSimd") return null;

        switch (operation)
        {
            // --- bitwise ---
            case "And": return Bin(LLVMOpcode.And, v[0].Raw, v[1].Raw);
            case "Or": return Bin(LLVMOpcode.Or, v[0].Raw, v[1].Raw);
            case "Xor": return Bin(LLVMOpcode.Xor, v[0].Raw, v[1].Raw);
            case "Not": return _b.Not(v[0].Raw);
            case "BitwiseClear": return Bin(LLVMOpcode.And, v[0].Raw, _b.Not(v[1].Raw));
            case "OrNot": return Bin(LLVMOpcode.Or, v[0].Raw, _b.Not(v[1].Raw));
            case "BitwiseSelect":
                return Bin(LLVMOpcode.Or, Bin(LLVMOpcode.And, v[1].Raw, v[0].Raw), Bin(LLVMOpcode.And, v[2].Raw, _b.Not(v[0].Raw)));

            // --- one operand ---
            case "Abs": return Raw(e.IsFloat ? Generic("fabs", e, X(0)) : Generic("abs", e, X(0), L.False)); // the minimum stays itself (unsigned: its magnitude)
            case "AbsSaturate": return Same("sqabs", X(0));
            case "Negate": return Raw(e.IsFloat ? _b.FNeg(X(0)) : _b.Neg(X(0)));
            case "NegateSaturate": return Same("sqneg", X(0));
            case "LeadingSignCount": return Same("cls", X(0));
            case "LeadingZeroCount": return Raw(Generic("ctlz", e, X(0), L.False));
            case "PopCount": return Raw(Generic("ctpop", e, X(0)));
            case "ReverseElementBits": return Raw(Generic("bitreverse", e, X(0)));
            case "ReverseElement8" or "ReverseElement16" or "ReverseElement32": // the smaller elements of each lane, in reverse
            {
                var part = ArmInts(e, operation == "ReverseElement8" ? 8 : operation == "ReverseElement16" ? 16 : 32);
                var per = e.Bits / part.Bits;
                Span<int> mask = stackalloc int[part.Count];
                for (var i = 0; i < part.Count; i++) mask[i] = i / per * per + (per - 1 - i % per);
                return Raw(ShuffleConst(View(v[0].Raw, part), Native.LLVMGetPoison(VectorOf(part)), mask));
            }
            case "Sqrt": return Raw(Generic("sqrt", e, X(0)));
            case "Ceiling" or "RoundToPositiveInfinity": return Raw(Generic("ceil", e, X(0)));
            case "Floor" or "RoundToNegativeInfinity": return Raw(Generic("floor", e, X(0)));
            case "RoundToNearest": return Raw(Generic("roundeven", e, X(0)));
            case "RoundToZero": return Raw(Generic("trunc", e, X(0)));
            case "RoundAwayFromZero": return Raw(Generic("round", e, X(0)));
            case "ReciprocalEstimate": return Same(e.IsFloat ? "frecpe" : "urecpe", X(0));
            case "ReciprocalSquareRootEstimate": return Same(e.IsFloat ? "frsqrte" : "ursqrte", X(0));
            case "ReciprocalStep": return Same("frecps", X(0), X(1));
            case "ReciprocalSquareRootStep": return Same("frsqrts", X(0), X(1));

            // --- conversions ---
            case "SignExtendWidening" or "ZeroExtendWidening":
                return Raw(_b.Cast(operation == "SignExtendWidening" ? LLVMOpcode.SExt : LLVMOpcode.ZExt, X(0), vector));
            case "ExtractNarrowing": return Raw(_b.Cast(LLVMOpcode.Trunc, X(0), vector));
            case "ExtractNarrowingSaturate": return Same(e.IsSigned ? "sqxtn" : "uqxtn", X(0));
            case "ExtractNarrowingSaturateUnsigned": return Same("sqxtun", X(0));
            case "ConvertToSingle" or "ConvertToDouble" when !e.IsFloat: return Raw(_b.Cast(e.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP, X(0), vector));
            case "ConvertToDouble": return Raw(_b.Cast(LLVMOpcode.FPExt, X(0), vector));
            case "ConvertToSingle": return Raw(_b.Cast(LLVMOpcode.FPTrunc, X(0), vector));
            case "ConvertToSingleRoundToOdd": return Raw(ArmIntrinsic($"neon.fcvtxn.{ArmSuffix(r)}.{ArmSuffix(e)}", vector, X(0)));
            case "ConvertToInt32RoundAwayFromZero" or "ConvertToInt32RoundToEven" or "ConvertToInt32RoundToNegativeInfinity" or "ConvertToInt32RoundToPositiveInfinity"
                or "ConvertToInt32RoundToZero" or "ConvertToUInt32RoundAwayFromZero" or "ConvertToUInt32RoundToEven" or "ConvertToUInt32RoundToNegativeInfinity"
                or "ConvertToUInt32RoundToPositiveInfinity" or "ConvertToUInt32RoundToZero" or "ConvertToInt64RoundAwayFromZero" or "ConvertToInt64RoundToEven"
                or "ConvertToInt64RoundToNegativeInfinity" or "ConvertToInt64RoundToPositiveInfinity" or "ConvertToInt64RoundToZero"
                or "ConvertToUInt64RoundAwayFromZero" or "ConvertToUInt64RoundToEven" or "ConvertToUInt64RoundToNegativeInfinity"
                or "ConvertToUInt64RoundToPositiveInfinity" or "ConvertToUInt64RoundToZero": // FCVT..: saturating, NaN to zero
            {
                var rounding = operation[operation.IndexOf("Round", StringComparison.Ordinal)..] switch
                {
                    "RoundAwayFromZero" => "a", "RoundToEven" => "n", "RoundToNegativeInfinity" => "m", "RoundToPositiveInfinity" => "p", _ => "z",
                };
                var sign = operation.StartsWith("ConvertToU", StringComparison.Ordinal) ? "u" : "s";
                return Raw(ArmIntrinsic($"neon.fcvt{rounding}{sign}.{ArmSuffix(r)}.{ArmSuffix(e)}", vector, X(0)));
            }

            // --- arithmetic ---
            case "Add": return Raw(Bin(e.IsFloat ? LLVMOpcode.FAdd : LLVMOpcode.Add, X(0), X(1)));
            case "Subtract": return Raw(Bin(e.IsFloat ? LLVMOpcode.FSub : LLVMOpcode.Sub, X(0), X(1)));
            case "Multiply": return Raw(Product(0, 1));
            case "Divide": return Raw(Bin(LLVMOpcode.FDiv, X(0), X(1)));
            case "AddSaturate" when v[0].E.IsSigned != v[1].E.IsSigned: return Same(r.IsSigned ? "suqadd" : "usqadd", X(0), X(1)); // accumulates the other signedness
            case "AddSaturate" or "SubtractSaturate": return Raw(Generic($"{Sign(e)}{(operation == "AddSaturate" ? "add" : "sub")}.sat", e, X(0), X(1)));
            case "AddWidening" or "SubtractWidening": return Raw(Bin(operation == "AddWidening" ? LLVMOpcode.Add : LLVMOpcode.Sub, Widened(0), Widened(1)));
            case "AddHighNarrowing" or "SubtractHighNarrowing": // the upper half of each wide sum
                return Raw(_b.Cast(LLVMOpcode.Trunc, Bin(LLVMOpcode.LShr, Bin(operation == "AddHighNarrowing" ? LLVMOpcode.Add : LLVMOpcode.Sub, X(0), X(1)), SplatInt(e, r.Bits)), vector));
            case "AddRoundedHighNarrowing": return Same("raddhn", X(0), X(1));
            case "SubtractRoundedHighNarrowing": return Same("rsubhn", X(0), X(1));
            case "FusedAddHalving": return Same(Sign(e) + "hadd", X(0), X(1));
            case "FusedAddRoundedHalving": return Same(Sign(e) + "rhadd", X(0), X(1));
            case "FusedSubtractHalving": return Same(Sign(e) + "hsub", X(0), X(1));
            case "AbsoluteDifference": return Raw(Difference(0, 1));
            case "AbsoluteDifferenceAdd": return Raw(Bin(LLVMOpcode.Add, X(0), Difference(1, 2)));
            case "AbsoluteDifferenceWidening": return Raw(_b.Cast(LLVMOpcode.ZExt, Difference(0, 1), vector));
            case "AbsoluteDifferenceWideningAndAdd": return Raw(Bin(LLVMOpcode.Add, X(0), _b.Cast(LLVMOpcode.ZExt, Difference(1, 2), vector)));
            case "Max" or "Min": // FMAX/FMIN: a NaN operand gives NaN, -0 is below +0
                return Same((e.IsFloat ? "f" : Sign(e)) + (operation == "Max" ? "max" : "min"), X(0), X(1));
            case "MaxNumber" or "MinNumber": // a quiet NaN operand gives the other one
            {
                // Inline asm: InstCombine turns the FMAXNM intrinsic into llvm.maxnum, whose constant folding takes either of two zeros.
                var instruction = operation == "MaxNumber" ? "fmaxnm" : "fminnm";
                var text = $"{instruction} {Register(0, e.Count == 1)}, {Register(1, e.Count == 1)}, {Register(2, e.Count == 1)}";
                var type = L.FunctionType(vector, vector, vector);
                return Raw(CallPureAsm(type, text, "=w,w,w", [X(0), X(1)]));
            }
            case "MultiplyAdd": return Raw(Bin(LLVMOpcode.Add, X(0), Product(1, 2)));
            case "MultiplySubtract": return Raw(Bin(LLVMOpcode.Sub, X(0), Product(1, 2)));
            // Inline asm, so that a NaN result has the bits of .NET's instruction (which operand's NaN, whose sign): LLVM's constant folding picks another.
            case "FusedMultiplyAdd": return Raw(Exact("fmla", "fmadd"));
            case "FusedMultiplySubtract": return Raw(Exact("fmls", "fmsub"));
            case "FusedMultiplyAddNegated": return Raw(Exact(null, "fnmadd"));
            case "FusedMultiplySubtractNegated": return Raw(Exact(null, "fnmsub"));
            case "MultiplyExtended": return Same("fmulx", X(0), X(1));
            case "MultiplyWidening": return Raw(Bin(LLVMOpcode.Mul, Widened(0), Widened(1)));
            case "MultiplyWideningAndAdd": return Raw(Bin(LLVMOpcode.Add, X(0), Bin(LLVMOpcode.Mul, Widened(1), Widened(2))));
            case "MultiplyWideningAndSubtract": return Raw(Bin(LLVMOpcode.Sub, X(0), Bin(LLVMOpcode.Mul, Widened(1), Widened(2))));
            case "MultiplyDoublingSaturateHigh": return Same("sqdmulh", X(0), X(1));
            case "MultiplyRoundedDoublingSaturateHigh": return Same("sqrdmulh", X(0), X(1));
            case "MultiplyDoublingWideningSaturate": return Raw(DoublingLong(0, 1));
            case "MultiplyDoublingWideningAndAddSaturate": return Raw(SignedSaturating("add", X(0), DoublingLong(1, 2)));
            case "MultiplyDoublingWideningAndSubtractSaturate": return Raw(SignedSaturating("sub", X(0), DoublingLong(1, 2)));
            case "PolynomialMultiply": return Same("pmul", X(0), X(1));
            case "PolynomialMultiplyWidening": return Same("pmull", X(0), X(1));

            // --- pairwise and across ---
            case "AddPairwise": return Same(e.IsFloat ? "faddp" : "addp", X(0), X(1));
            case "AddPairwiseWidening": return Raw(PairwiseLong(0));
            case "AddPairwiseWideningAndAdd": return Raw(Bin(LLVMOpcode.Add, X(0), PairwiseLong(1)));
            case "MaxPairwise" or "MinPairwise": return Same((e.IsFloat ? "f" : Sign(e)) + (operation == "MaxPairwise" ? "maxp" : "minp"), X(0), X(1));
            case "MaxNumberPairwise" or "MinNumberPairwise": return Same(operation == "MaxNumberPairwise" ? "fmaxnmp" : "fminnmp", X(0), X(1));
            case "AddAcross" or "MaxAcross" or "MinAcross" or "MaxNumberAcross" or "MinNumberAcross" or "AddAcrossWidening":
            {
                LLVMValueRef total;
                if (operation == "AddAcrossWidening")
                {
                    var wide = r.Bits == 64 ? L.I64 : L.I32;
                    total = ArmIntrinsic($"neon.{Sign(e)}addlv.i{wide.IntWidth}.{ArmSuffix(e)}", wide, X(0));
                    if (r.Bits < 32) total = _b.Cast(LLVMOpcode.Trunc, total, r.Llvm);
                }
                else if (e.IsFloat)
                {
                    var op = operation switch { "MaxAcross" => "fmaxv", "MinAcross" => "fminv", "MaxNumberAcross" => "fmaxnmv", _ => "fminnmv" };
                    total = ArmIntrinsic($"neon.{op}.f{e.Bits}.{ArmSuffix(e)}", e.Llvm, X(0));
                }
                else
                {
                    var op = operation switch { "AddAcross" => "add", "MaxAcross" => Sign(e) + "max", _ => Sign(e) + "min" };
                    var f = _m.Intrinsic($"llvm.vector.reduce.{op}.{ArmSuffix(e)}", e.Llvm, VectorOf(e));
                    total = _b.Call(f.Type, f.Fn, [X(0)]);
                }
                return Raw(_b.InsertElement(LlvmContext.Null(vector), total, L.ConstInt(L.I32, 0)));
            }

            // --- comparisons: all ones where true, false with a NaN ---
            case "CompareEqual": return Mask(e.IsFloat ? _b.FCmp(LLVMRealPredicate.OEQ, X(0), X(1)) : _b.ICmp(LLVMIntPredicate.EQ, X(0), X(1)));
            case "CompareGreaterThan" or "CompareGreaterThanOrEqual" or "CompareLessThan" or "CompareLessThanOrEqual":
            {
                var (real, signed, unsigned) = operation switch
                {
                    "CompareGreaterThan" => (LLVMRealPredicate.OGT, LLVMIntPredicate.SGT, LLVMIntPredicate.UGT),
                    "CompareGreaterThanOrEqual" => (LLVMRealPredicate.OGE, LLVMIntPredicate.SGE, LLVMIntPredicate.UGE),
                    "CompareLessThan" => (LLVMRealPredicate.OLT, LLVMIntPredicate.SLT, LLVMIntPredicate.ULT),
                    _ => (LLVMRealPredicate.OLE, LLVMIntPredicate.SLE, LLVMIntPredicate.ULE),
                };
                return Mask(e.IsFloat ? _b.FCmp(real, X(0), X(1)) : _b.ICmp(e.IsSigned ? signed : unsigned, X(0), X(1)));
            }
            case "AbsoluteCompareGreaterThan" or "AbsoluteCompareGreaterThanOrEqual" or "AbsoluteCompareLessThan" or "AbsoluteCompareLessThanOrEqual":
            {
                var predicate = operation switch
                {
                    "AbsoluteCompareGreaterThan" => LLVMRealPredicate.OGT, "AbsoluteCompareGreaterThanOrEqual" => LLVMRealPredicate.OGE,
                    "AbsoluteCompareLessThan" => LLVMRealPredicate.OLT, _ => LLVMRealPredicate.OLE,
                };
                return Mask(_b.FCmp(predicate, Generic("fabs", e, X(0)), Generic("fabs", e, X(1))));
            }
            case "CompareTest": // any common bit
            {
                var ints = ArmInts(e, e.Bits);
                return Mask(_b.ICmp(LLVMIntPredicate.NE, Bin(LLVMOpcode.And, View(v[0].Raw, ints), View(v[1].Raw, ints)), LlvmContext.Null(VectorOf(ints))));
            }

            // --- shifts by an immediate ---
            case "ShiftLeftLogical" when immediate is { } n: return Raw(Bin(LLVMOpcode.Shl, X(0), SplatInt(e, n)));
            case "ShiftLeftLogicalWidening" when immediate is { } n: return Raw(Bin(LLVMOpcode.Shl, Widened(0), SplatInt(r, n)));
            case "ShiftLeftLogicalSaturate" when immediate is { } n: return Same(Sign(e) + "qshl", X(0), SplatInt(e, n));
            case "ShiftLeftLogicalSaturateUnsigned" when immediate is { } n: return Same("sqshlu", X(0), SplatInt(e, n));
            case "ShiftLeftAndInsert" when immediate is { } n: return Same("vsli", X(0), X(1), L.ConstInt(L.I32, n));
            case "ShiftRightAndInsert" when immediate is { } n: return Same("vsri", X(0), X(1), L.ConstInt(L.I32, n));
            case "ShiftRightLogical" or "ShiftRightArithmetic" or "ShiftRightLogicalRounded" or "ShiftRightArithmeticRounded" when immediate is { } n:
                return Raw(ShiftRight(X(0), e, n, operation.StartsWith("ShiftRightA", StringComparison.Ordinal), operation.EndsWith("Rounded", StringComparison.Ordinal)));
            case "ShiftRightLogicalAdd" or "ShiftRightArithmeticAdd" or "ShiftRightLogicalRoundedAdd" or "ShiftRightArithmeticRoundedAdd" when immediate is { } n:
                return Raw(Bin(LLVMOpcode.Add, X(0), ShiftRight(X(1), e, n, operation.StartsWith("ShiftRightA", StringComparison.Ordinal), operation.Contains("Rounded", StringComparison.Ordinal))));
            case "ShiftRightLogicalNarrowing" when immediate is { } n: return Raw(_b.Cast(LLVMOpcode.Trunc, Bin(LLVMOpcode.LShr, X(0), SplatInt(e, n)), vector));
            case "ShiftRightLogicalRoundedNarrowing" when immediate is { } n: return Same("rshrn", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightLogicalNarrowingSaturate" when immediate is { } n: return Same("uqshrn", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightLogicalRoundedNarrowingSaturate" when immediate is { } n: return Same("uqrshrn", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightArithmeticNarrowingSaturate" when immediate is { } n: return Same("sqshrn", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightArithmeticNarrowingSaturateUnsigned" when immediate is { } n: return Same("sqshrun", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightArithmeticRoundedNarrowingSaturate" when immediate is { } n: return Same("sqrshrn", X(0), L.ConstInt(L.I32, n));
            case "ShiftRightArithmeticRoundedNarrowingSaturateUnsigned" when immediate is { } n: return Same("sqrshrun", X(0), L.ConstInt(L.I32, n));

            // --- shifts by each lane's signed count (its low byte): negative shifts right, past the width clears (or fills with the sign, or saturates) ---
            case "ShiftArithmetic": return Same("sshl", X(0), X(1));
            case "ShiftArithmeticRounded": return Same("srshl", X(0), X(1));
            case "ShiftArithmeticSaturate": return Same("sqshl", X(0), X(1));
            case "ShiftArithmeticRoundedSaturate": return Same("sqrshl", X(0), X(1));
            case "ShiftLogical": return Same("ushl", X(0), X(1));
            case "ShiftLogicalRounded": return Same("urshl", X(0), X(1));
            case "ShiftLogicalSaturate": return Same("uqshl", X(0), X(1));
            case "ShiftLogicalRoundedSaturate": return Same("uqrshl", X(0), X(1));

            // --- permutations ---
            case "ZipLow" or "ZipHigh":
            {
                var half = operation == "ZipLow" ? 0 : e.Count / 2;
                Span<int> mask = stackalloc int[e.Count];
                for (var i = 0; i < e.Count; i++) mask[i] = (i % 2 == 0 ? 0 : e.Count) + half + i / 2;
                return Raw(ShuffleConst(X(0), X(1), mask));
            }
            case "UnzipEven" or "UnzipOdd":
            {
                var odd = operation == "UnzipOdd" ? 1 : 0;
                Span<int> mask = stackalloc int[e.Count];
                for (var i = 0; i < e.Count; i++) mask[i] = 2 * i + odd;
                return Raw(ShuffleConst(X(0), X(1), mask));
            }
            case "TransposeEven" or "TransposeOdd":
            {
                var odd = operation == "TransposeOdd" ? 1 : 0;
                Span<int> mask = stackalloc int[e.Count];
                for (var i = 0; i < e.Count; i++) mask[i] = (i % 2 == 0 ? i : e.Count + i - 1) + odd;
                return Raw(ShuffleConst(X(0), X(1), mask));
            }
        }
        return null;
    }

    private LLVMValueRef CallPureAsm(LLVMTypeRef type, string text, string constraints, LLVMValueRef[] args)
    {
        var call = _b.Call(type, InlineAssembly(type, text, constraints), args);
        foreach (var attr in (ReadOnlySpan<string>)["memory", "nounwind", "willreturn"])
            Native.LLVMAddCallSiteAttribute(call, uint.MaxValue,
                Native.LLVMCreateEnumAttribute(L.Ref, Native.LLVMGetEnumAttributeKindForName(attr, (nuint)attr.Length), 0));
        return call;
    }

    private static LLVMValueRef InlineAssembly(LLVMTypeRef type, string text, string constraints)
    {
        var maxText = System.Text.Encoding.UTF8.GetMaxByteCount(text.Length);
        var maxConstraints = System.Text.Encoding.UTF8.GetMaxByteCount(constraints.Length);
        Span<byte> tBuf = maxText <= 128 ? stackalloc byte[maxText] : new byte[maxText];
        Span<byte> cBuf = maxConstraints <= 128 ? stackalloc byte[maxConstraints] : new byte[maxConstraints];
        var tLen = System.Text.Encoding.UTF8.GetBytes(text, tBuf);
        var cLen = System.Text.Encoding.UTF8.GetBytes(constraints, cBuf);
        unsafe
        {
            fixed (byte* tp = tBuf)
            fixed (byte* cp = cBuf)
                return Native.LLVMGetInlineAsm(type, tp, (nuint)tLen, cp, (nuint)cLen, 0, 0, 0, 0);
        }
    }
}
