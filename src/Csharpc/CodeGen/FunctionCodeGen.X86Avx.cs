using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// x86-64 wide SIMD and bit-manipulation intrinsics (<c>Lzcnt</c>, <c>Bmi1</c>, <c>Bmi2</c>, <c>Fma</c>, <c>Avx</c>, <c>Avx2</c>,
/// <c>Avx512F</c>, <c>Avx512CD</c>, <c>Avx512BW</c>, <c>Avx512DQ</c>, <c>Avx512Vbmi</c> and their <c>.X64</c>/<c>.VL</c> subclasses).
/// Enabled only on explicit wide targets (<see cref="ConfigureIsa"/>), matching NativeAOT's <c>IlcInstructionSet</c>.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private LLVMValueRef? EmitX86WideIsa(string isa, IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var name = target.Name;
        switch (isa)
        {
            case "Lzcnt": return EmitLzcnt(name, a);
            case "Bmi1": return EmitBmi1(name, a);
            case "Bmi2": return EmitBmi2(name, target, a);
            case "Fma": return EmitX86FmaClass(name, target, a, at);
        }
        return EmitX86AvxOrAvx512(isa, target, a, at);
    }

    private LLVMValueRef? EmitLzcnt(string name, LLVMValueRef[] a)
    {
        if (name != "LeadingZeroCount" || a.Length != 1) return null;
        var w = a[0].Type.IntWidth;
        var f = _m.Intrinsic($"llvm.ctlz.i{w}", a[0].Type, a[0].Type, L.I1);
        return _b.Call(f.Type, f.Fn, [a[0], L.False]);
    }

    private LLVMValueRef? EmitBmi1(string name, LLVMValueRef[] a)
    {
        if (a.Length == 1)
        {
            return name switch
            {
                "ExtractLowestSetBit" => _b.BinOp(LLVMOpcode.And, a[0], _b.Neg(a[0])),
                "GetMaskUpToLowestSetBit" => _b.BinOp(LLVMOpcode.Xor, a[0], _b.BinOp(LLVMOpcode.Sub, a[0], L.ConstInt(a[0].Type, 1))),
                "ResetLowestSetBit" => _b.BinOp(LLVMOpcode.And, a[0], _b.BinOp(LLVMOpcode.Sub, a[0], L.ConstInt(a[0].Type, 1))),
                "TrailingZeroCount" => EmitCttzNonPoison(a[0]),
                _ => null,
            };
        }
        if (name == "AndNot" && a.Length == 2)
            return _b.BinOp(LLVMOpcode.And, _b.Not(a[0]), a[1]);
        if (name == "BitFieldExtract" && a.Length == 2)
            return X86Intrinsic($"llvm.x86.bmi.bextr.{a[0].Type.IntWidth}", a[0].Type, a[0], a[1]);
        if (name == "BitFieldExtract" && a.Length == 3)
        {
            var t = a[0].Type;
            var start = _b.BinOp(LLVMOpcode.And, _b.Cast(LLVMOpcode.ZExt, a[1], t), L.ConstInt(t, 0xFF));
            var len = _b.BinOp(LLVMOpcode.Shl, _b.BinOp(LLVMOpcode.And, _b.Cast(LLVMOpcode.ZExt, a[2], t), L.ConstInt(t, 0xFF)), L.ConstInt(t, 8));
            return X86Intrinsic($"llvm.x86.bmi.bextr.{t.IntWidth}", t, a[0], _b.BinOp(LLVMOpcode.Or, start, len));
        }
        return null;
    }

    private LLVMValueRef EmitCttzNonPoison(LLVMValueRef value)
    {
        var f = _m.Intrinsic($"llvm.cttz.i{value.Type.IntWidth}", value.Type, value.Type, L.I1);
        return _b.Call(f.Type, f.Fn, [value, L.False]);
    }

    private LLVMValueRef? EmitBmi2(string name, IMethodSymbol target, LLVMValueRef[] a)
    {
        switch (name)
        {
            case "ZeroHighBits" when a.Length == 2:
                return X86Intrinsic($"llvm.x86.bmi.bzhi.{a[0].Type.IntWidth}", a[0].Type, a[0], a[1]);
            case "ParallelBitDeposit" when a.Length == 2:
                return X86Intrinsic($"llvm.x86.bmi.pdep.{a[0].Type.IntWidth}", a[0].Type, a[0], a[1]);
            case "ParallelBitExtract" when a.Length == 2:
                return X86Intrinsic($"llvm.x86.bmi.pext.{a[0].Type.IntWidth}", a[0].Type, a[0], a[1]);
            case "MultiplyNoFlags" when a.Length is 2 or 3:
            {
                var t = a[0].Type;
                var width = (int)t.IntWidth;
                var wide = L.IntType(width * 2);
                var prod = _b.BinOp(LLVMOpcode.Mul, _b.Cast(LLVMOpcode.ZExt, a[0], wide), _b.Cast(LLVMOpcode.ZExt, a[1], wide));
                if (a.Length == 3)
                {
                    var lo = _b.Cast(LLVMOpcode.Trunc, prod, t);
                    Native.LLVMSetAlignment(_b.Store(lo, a[2]), 1);
                }
                return _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, prod, L.ConstInt(wide, width)), t);
            }
            default:
                return null;
        }
    }

    private SimdElement? AnyX86VectorElementAt(ITypeSymbol type, IOperation at) =>
        S(type) is INamedTypeSymbol { Name: "Vector128" or "Vector256" or "Vector512", Arity: 1 } v && InIntrinsicsNamespace(v)
            ? ElementOfVector(v, at)
            : null;

    private LLVMValueRef? EmitX86FmaClass(string name, IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        if (a.Length != 3) return null;
        if (AnyX86VectorElementAt(target.ReturnType, at) is not { } el || !el.IsFloat) return null;
        var vec = VectorOf(el);
        var x = View(a[0], el);
        var y = View(a[1], el);
        var z = View(a[2], el);
        var scalar = name.EndsWith("Scalar", StringComparison.Ordinal);
        if (scalar)
        {
            var zero = L.ConstInt(L.I32, 0);
            var sx = _b.ExtractElement(x, zero);
            var sy = _b.ExtractElement(y, zero);
            var sz = _b.ExtractElement(z, zero);
            var lane = name switch
            {
                "MultiplyAddScalar" => EmitFma(sx, sy, sz),
                "MultiplySubtractScalar" => EmitFma(sx, sy, _b.FNeg(sz)),
                "MultiplyAddNegatedScalar" => EmitFma(_b.FNeg(sx), sy, sz),
                "MultiplySubtractNegatedScalar" => EmitFma(_b.FNeg(sx), sy, _b.FNeg(sz)),
                _ => default,
            };
            if (lane.Handle == IntPtr.Zero) return null;
            return Raw(_b.InsertElement(x, lane, zero));
        }
        LLVMValueRef AltSign(LLVMValueRef v, bool oddAdds)
        {
            var signs = new LLVMValueRef[el.Count];
            for (var i = 0; i < el.Count; i++)
            {
                var neg = oddAdds ? (i % 2 == 0) : (i % 2 != 0);
                var val = el.Bits == 32 ? (neg ? unchecked((int)0x80000000) : 0) : (neg ? unchecked((long)0x8000000000000000) : 0L);
                signs[i] = L.ConstInt(el.Bits == 32 ? L.I32 : L.I64, val);
            }
            var intVec = IntVectorOf(el);
            return _b.Cast(LLVMOpcode.BitCast, _b.BinOp(LLVMOpcode.Xor, _b.Cast(LLVMOpcode.BitCast, v, intVec), Native.LLVMConstVector(signs, (uint)el.Count)), vec);
        }
        return name switch
        {
            "MultiplyAdd" => Raw(EmitFma(x, y, z)),
            "MultiplySubtract" => Raw(EmitFma(x, y, _b.FNeg(z))),
            "MultiplyAddNegated" => Raw(EmitFma(_b.FNeg(x), y, z)),
            "MultiplySubtractNegated" => Raw(EmitFma(_b.FNeg(x), y, _b.FNeg(z))),
            "MultiplyAddSubtract" => Raw(EmitFma(x, y, AltSign(z, oddAdds: true))),
            "MultiplySubtractAdd" => Raw(EmitFma(x, y, AltSign(z, oddAdds: false))),
            _ => null,
        };
    }

    private static LLVMRealPredicate AvxFloatPredicate(int imm) => (imm & 0x1F) switch
    {
        0x00 or 0x10 => LLVMRealPredicate.OEQ,
        0x01 or 0x11 => LLVMRealPredicate.OLT,
        0x02 or 0x12 => LLVMRealPredicate.OLE,
        0x03 or 0x13 => LLVMRealPredicate.UNO,
        0x04 or 0x14 => LLVMRealPredicate.UNE,
        0x05 or 0x15 => LLVMRealPredicate.UGE,
        0x06 or 0x16 => LLVMRealPredicate.UGT,
        0x07 or 0x17 => LLVMRealPredicate.ORD,
        0x08 or 0x18 => LLVMRealPredicate.UEQ,
        0x09 or 0x19 => LLVMRealPredicate.ULT,
        0x0A or 0x1A => LLVMRealPredicate.ULE,
        0x0B or 0x1B => LLVMRealPredicate.False,
        0x0C or 0x1C => LLVMRealPredicate.ONE,
        0x0D or 0x1D => LLVMRealPredicate.OGE,
        0x0E or 0x1E => LLVMRealPredicate.OGT,
        _ => LLVMRealPredicate.True,
    };

    private LLVMValueRef? EmitX86AvxOrAvx512(string isa, IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var name = target.Name;
        var parameters = target.Parameters;
        SimdElement? PointeeAt(ITypeSymbol type) => S(type) is IPointerTypeSymbol { PointedAtType: var p } && p.SpecialType != SpecialType.System_Void ? ElementOf(p, at) : null;
        var first = parameters.Select(p => AnyX86VectorElementAt(p.Type, at)).FirstOrDefault(v => v is not null);
        var result = target.ReturnsVoid ? null : AnyX86VectorElementAt(target.ReturnType, at);
        var e = first ?? result ?? (parameters.Length > 0 ? PointeeAt(parameters[0].Type) : null);
        if (e is not { } el0) return null;
        var el = result ?? first ?? el0;
        var opEl = first ?? el;
        var vector = VectorOf(opEl);
        var width = opEl.Width;
        var bytes = width / 8;
        var raw = RawOf(opEl);
        var i8Vec = VecType(L.I8, bytes);
        var i64Vec = VecType(L.I64, bytes / 8);

        LLVMValueRef Typed(int i, SimdElement x) => View(a[i], x);
        LLVMValueRef AsVec(int i, LLVMTypeRef t) => _b.Cast(LLVMOpcode.BitCast, a[i], t);
        LLVMValueRef Intrinsic(string n, LLVMTypeRef ret, params LLVMValueRef[] args) => Raw(X86Intrinsic(n, ret, args));
        LLVMValueRef Mask(LLVMValueRef lanes, SimdElement x) => Raw(_b.Cast(LLVMOpcode.SExt, lanes, IntVectorOf(x)));
        int? Immediate(int i) => ConstantImmediate(a[i]);
        string Bits(SimdElement x) => x.Bits switch { 8 => "b", 16 => "w", 32 => "d", _ => "q" };
        string FloatSuf(SimdElement x) => x.Bits == 32 ? "ps" : "pd";

        // AVX-512 specific intrinsics (CD, F, BW, DQ, VBMI)
        if (isa is "Avx512F" or "Avx512CD" or "Avx512BW" or "Avx512DQ" or "Avx512Vbmi")
        {
            if (name == "LeadingZeroCount" && a.Length == 1 && isa == "Avx512CD")
            {
                var f = _m.Intrinsic($"llvm.ctlz.v{opEl.Count}i{opEl.Bits}", vector, vector, L.I1);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, opEl), L.False]));
            }
            if (name == "DetectConflicts" && a.Length == 1 && isa == "Avx512CD")
                return Intrinsic($"llvm.x86.avx512.conflict.{Bits(opEl)}.{width}", vector, Typed(0, opEl));
            if (name == "TernaryLogic" && a.Length == 4 && Immediate(3) is { } tImm)
            {
                // vpternlogd/q: compute truth table directly in IR (InstCombine/X86 backend folds straight to vpternlog).
                var va = AsVec(0, IntVectorOf(opEl));
                var vb = AsVec(1, IntVectorOf(opEl));
                var vc = AsVec(2, IntVectorOf(opEl));
                var acc = LlvmContext.Null(va.Type);
                for (var bit = 0; bit < 8; bit++)
                {
                    if ((tImm & (1 << bit)) == 0) continue;
                    var ma = (bit & 4) != 0 ? va : _b.Not(va);
                    var mb = (bit & 2) != 0 ? vb : _b.Not(vb);
                    var mc = (bit & 1) != 0 ? vc : _b.Not(vc);
                    acc = _b.BinOp(LLVMOpcode.Or, acc, _b.BinOp(LLVMOpcode.And, _b.BinOp(LLVMOpcode.And, ma, mb), mc));
                }
                return Raw(acc);
            }
            if (name is "PermuteVar8x64" or "PermuteVar16x32" or "PermuteVar32x16" or "PermuteVar64x8"
                or "PermuteVar4x64" or "PermuteVar8x32" or "PermuteVar16x16" or "PermuteVar32x8"
                or "PermuteVar8x16" or "PermuteVar16x8"
                && a.Length == 2)
            {
                return EmitVarPermute(a[0], a[1], opEl);
            }
            if (name is "PermuteVar64x8x2" or "PermuteVar32x16x2" or "PermuteVar16x32x2" or "PermuteVar8x64x2"
                or "PermuteVar32x8x2" or "PermuteVar16x16x2" or "PermuteVar8x32x2" or "PermuteVar4x64x2"
                or "PermuteVar16x8x2" or "PermuteVar8x16x2" or "PermuteVar4x32x2" or "PermuteVar2x64x2"
                && a.Length == 3)
            {
                return EmitVarPermute2(a[0], a[1], a[2], opEl);
            }
            if (name == "AlignRight" && a.Length == 3 && Immediate(2) is { } alignImm && opEl.Bits >= 32)
            {
                var count = alignImm % opEl.Count;
                Span<int> mask = stackalloc int[opEl.Count];
                for (var i = 0; i < opEl.Count; i++) mask[i] = i + count;
                return Raw(ShuffleConst(Typed(1, opEl), Typed(0, opEl), mask));
            }
            if (name is "Min" or "Max" && !opEl.IsFloat && opEl.Bits == 64)
                return IntMinMax(name == "Min", opEl, a[0], a[1]);
            if (name == "Abs" && !opEl.IsFloat && a.Length == 1)
                return IntAbs(opEl, a[0]);
            if (name == "ShiftRightArithmetic" && opEl.Bits == 64 && a.Length == 2)
            {
                var cnt = a[1].Type == RawVector ? _b.ExtractElement(AsVec(1, VecType(L.I64, 2)), L.ConstInt(L.I32, 0)) : _b.Cast(LLVMOpcode.ZExt, a[1], L.I64);
                var clamped = _b.Select(_b.ICmp(LLVMIntPredicate.UGT, cnt, L.ConstInt(L.I64, 63)), L.ConstInt(L.I64, 63), cnt);
                return Raw(_b.BinOp(LLVMOpcode.AShr, Typed(0, opEl), Splat(clamped, opEl)));
            }
        }

        if (width == 128 && name is "MultiplyAddAdjacent" or "MultiplyHighRoundScale" or "SumAbsoluteDifferences"
            or "Sign" or "HorizontalAdd" or "HorizontalSubtract" or "HorizontalAddSaturate" or "HorizontalSubtractSaturate"
            or "AddSubtract" or "PackSignedSaturate" or "PackUnsignedSaturate" or "ShiftLeftLogical" or "ShiftRightLogical"
            or "ShiftRightArithmetic" or "Shuffle" or "ShuffleLow" or "ShuffleHigh" or "AlignRight" or "MinHorizontal"
            or "TestZ" or "TestC" or "TestNotZAndNotC" or "Reciprocal" or "ReciprocalSqrt" or "MoveMask"
            or "LoadVector128" or "LoadAlignedVector128" or "LoadDquVector128" or "LoadAlignedVector128NonTemporal"
            or "LoadScalarVector128" or "LoadAndDuplicateToVector128" or "Store" or "StoreAligned" or "StoreAlignedNonTemporal")
            return null;

        switch (name)
        {
            // --- loads, stores, broadcasts, lane-group extract/insert ---
            case "LoadVector256" or "LoadAlignedVector256" or "LoadDquVector256" or "LoadAlignedVector256NonTemporal"
                or "LoadVector512" or "LoadAlignedVector512" or "LoadDquVector512" or "LoadAlignedVector512NonTemporal"
                or "LoadVector128" or "LoadAlignedVector128" or "LoadDquVector128" or "LoadAlignedVector128NonTemporal"
                when a.Length == 1 && result is { } loadRes:
                return LoadRaw(a[0], RawOf(loadRes));
            case "BroadcastScalarToVector128" or "BroadcastScalarToVector256" or "BroadcastScalarToVector512"
                when a.Length == 1 && result is { } bcastRes:
            {
                LLVMValueRef scalar;
                if (parameters[0].Type is IPointerTypeSymbol)
                {
                    var load = _b.Load(bcastRes.Llvm, a[0]);
                    Native.LLVMSetAlignment(load, 1);
                    scalar = load;
                }
                else if (a[0].Type == RawVector || a[0].Type == RawVector256 || a[0].Type == RawVector512)
                {
                    var srcEl = AnyX86VectorElementAt(parameters[0].Type, at) ?? bcastRes;
                    scalar = _b.ExtractElement(View(a[0], srcEl), L.ConstInt(L.I32, 0));
                }
                else
                {
                    scalar = a[0];
                }
                return Raw(Splat(scalar, bcastRes));
            }
            case "BroadcastVector128ToVector256" or "BroadcastVector128ToVector512" or "BroadcastVector256ToVector512"
                when a.Length == 1 && result is { } bvRes:
            {
                var srcBytes = (int)T.Target.SizeOf(a[0].Type);
                var dstBytes = bvRes.Width / 8;
                Span<int> mask = stackalloc int[dstBytes];
                for (var i = 0; i < dstBytes; i++) mask[i] = i % srcBytes;
                return ShuffleConst(a[0], Native.LLVMGetPoison(a[0].Type), mask);
            }
            case "ExtractVector128" when a.Length == 2 && Immediate(1) is { } extIdx:
            {
                var srcBytes = (int)T.Target.SizeOf(a[0].Type);
                var start = (extIdx * 16) % srcBytes;
                Span<int> mask = stackalloc int[16];
                for (var i = 0; i < 16; i++) mask[i] = start + i;
                return ShuffleConst(a[0], Native.LLVMGetPoison(a[0].Type), mask);
            }
            case "ExtractVector256" when a.Length == 2 && Immediate(1) is { } extIdx256:
            {
                var start = (extIdx256 & 1) * 32;
                Span<int> mask = stackalloc int[32];
                for (var i = 0; i < 32; i++) mask[i] = start + i;
                return ShuffleConst(a[0], Native.LLVMGetPoison(a[0].Type), mask);
            }
            case "InsertVector128" when a.Length == 3 && Immediate(2) is { } insIdx:
            {
                var dstBytes = (int)T.Target.SizeOf(a[0].Type);
                var start = ((insIdx * 16) % dstBytes);
                var wide = ShuffleConst(a[1], Native.LLVMGetPoison(RawVector), [.. Enumerable.Range(0, dstBytes).Select(i => i < 16 ? i : 16)]);
                Span<int> mask = stackalloc int[dstBytes];
                for (var i = 0; i < dstBytes; i++) mask[i] = i >= start && i < start + 16 ? dstBytes + (i - start) : i;
                return ShuffleConst(a[0], wide, mask);
            }
            case "InsertVector256" when a.Length == 3 && Immediate(2) is { } insIdx256:
            {
                var start = (insIdx256 & 1) * 32;
                var wide = ShuffleConst(a[1], Native.LLVMGetPoison(RawVector256), [.. Enumerable.Range(0, 64).Select(i => i < 32 ? i : 32)]);
                Span<int> mask = stackalloc int[64];
                for (var i = 0; i < 64; i++) mask[i] = i >= start && i < start + 32 ? 64 + (i - start) : i;
                return ShuffleConst(a[0], wide, mask);
            }
            case "Store" or "StoreAligned" or "StoreAlignedNonTemporal" when a.Length == 2:
                Native.LLVMSetAlignment(_b.Store(a[1], a[0]), 1);
                return default(LLVMValueRef);

            // --- bitwise & arithmetic ---
            case "And" when a.Length == 2: return _b.BinOp(LLVMOpcode.And, a[0], a[1]);
            case "Or" when a.Length == 2: return _b.BinOp(LLVMOpcode.Or, a[0], a[1]);
            case "Xor" when a.Length == 2: return _b.BinOp(LLVMOpcode.Xor, a[0], a[1]);
            case "AndNot" when a.Length == 2: return _b.BinOp(LLVMOpcode.And, _b.Not(a[0]), a[1]);
            case "Add" when a.Length == 2: return Raw(_b.BinOp(opEl.IsFloat ? LLVMOpcode.FAdd : LLVMOpcode.Add, Typed(0, opEl), Typed(1, opEl)));
            case "Subtract" when a.Length == 2: return Raw(_b.BinOp(opEl.IsFloat ? LLVMOpcode.FSub : LLVMOpcode.Sub, Typed(0, opEl), Typed(1, opEl)));
            case "Multiply" when opEl.IsFloat && a.Length == 2: return Raw(_b.BinOp(LLVMOpcode.FMul, Typed(0, opEl), Typed(1, opEl)));
            case "Divide" when opEl.IsFloat && a.Length == 2: return Raw(_b.BinOp(LLVMOpcode.FDiv, Typed(0, opEl), Typed(1, opEl)));
            case "Sqrt" when opEl.IsFloat && a.Length == 1:
            {
                var f = _m.Intrinsic($"llvm.sqrt.v{opEl.Count}f{opEl.Bits}", vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, opEl)]));
            }
            case "MultiplyLow" when !opEl.IsFloat && a.Length == 2: return Raw(_b.BinOp(LLVMOpcode.Mul, Typed(0, opEl), Typed(1, opEl)));
            case "MultiplyHigh" when opEl.Bits == 16 && a.Length == 2:
            {
                var wide = VecType(L.I32, opEl.Count);
                var ext = opEl.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt;
                var prod = _b.BinOp(LLVMOpcode.Mul, _b.Cast(ext, Typed(0, opEl), wide), _b.Cast(ext, Typed(1, opEl), wide));
                return Raw(_b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, prod, Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(L.I32, 16), opEl.Count)], (uint)opEl.Count)), vector));
            }
            case "Multiply" when !opEl.IsFloat && opEl.Bits == 32 && a.Length == 2:
            {
                var wide = VecType(L.I64, opEl.Count / 2);
                Span<int> evenMask = stackalloc int[opEl.Count / 2];
                for (var i = 0; i < evenMask.Length; i++) evenMask[i] = i * 2;
                var ext = opEl.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt;
                var poison = Native.LLVMGetPoison(vector);
                var e0 = _b.Cast(ext, ShuffleConst(Typed(0, opEl), poison, evenMask), wide);
                var e1 = _b.Cast(ext, ShuffleConst(Typed(1, opEl), poison, evenMask), wide);
                return Raw(_b.BinOp(LLVMOpcode.Mul, e0, e1));
            }
            case "MultiplyAddAdjacent" when opEl.Bits == 16 && a.Length == 2:
                return Intrinsic(width == 512 ? "llvm.x86.avx512.pmaddw.d.512" : "llvm.x86.avx2.pmadd.wd", VecType(L.I32, bytes / 4), Typed(0, opEl), Typed(1, opEl));
            case "MultiplyAddAdjacent" when opEl.Bits == 8 && a.Length == 2:
                return Intrinsic(width == 512 ? "llvm.x86.avx512.pmaddubs.w.512" : "llvm.x86.avx2.pmadd.ub.sw", VecType(L.I16, bytes / 2), AsVec(0, i8Vec), AsVec(1, i8Vec));
            case "MultiplyHighRoundScale" when opEl.Bits == 16 && a.Length == 2:
                return Intrinsic($"llvm.x86.{(width == 512 ? "avx512" : "avx2")}.pmul.hr.sw{(width == 512 ? ".512" : "")}", vector, Typed(0, opEl), Typed(1, opEl));
            case "SumAbsoluteDifferences" when opEl.Bits == 8 && a.Length == 2:
                return Intrinsic($"llvm.x86.{(width == 512 ? "avx512" : "avx2")}.psad.bw{(width == 512 ? ".512" : "")}", i64Vec, AsVec(0, i8Vec), AsVec(1, i8Vec));
            case "AddSaturate" or "SubtractSaturate" when !opEl.IsFloat && a.Length == 2:
            {
                var op = (opEl.IsSigned ? "s" : "u") + (name == "AddSaturate" ? "add" : "sub");
                var f = _m.Intrinsic($"llvm.{op}.sat.v{opEl.Count}i{opEl.Bits}", vector, vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, opEl), Typed(1, opEl)]));
            }
            case "Average" when !opEl.IsFloat && a.Length == 2:
            {
                var wide = VecType(opEl.Bits == 8 ? L.I16 : L.I32, opEl.Count);
                var ones = Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(opEl.Bits == 8 ? L.I16 : L.I32, 1), opEl.Count)], (uint)opEl.Count);
                var sum = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Add, _b.Cast(LLVMOpcode.ZExt, Typed(0, opEl), wide), _b.Cast(LLVMOpcode.ZExt, Typed(1, opEl), wide)), ones);
                return Raw(_b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, sum, ones), vector));
            }
            case "Abs" when !opEl.IsFloat && a.Length == 1:
                return IntAbs(opEl, a[0]);
            case "Sign" when !opEl.IsFloat && a.Length == 2 && width == 256:
                return Intrinsic($"llvm.x86.avx2.psign.{Bits(opEl)}", vector, Typed(0, opEl), Typed(1, opEl));
            case "HorizontalAdd" or "HorizontalSubtract" or "HorizontalAddSaturate" or "HorizontalSubtractSaturate" when a.Length == 2 && width == 256:
            {
                var add = name.StartsWith("HorizontalAdd", StringComparison.Ordinal);
                var intr = opEl.IsFloat
                    ? $"llvm.x86.avx.h{(add ? "add" : "sub")}.{FloatSuf(opEl)}.256"
                    : $"llvm.x86.avx2.ph{(add ? "add" : "sub")}.{(name.EndsWith("Saturate", StringComparison.Ordinal) ? "sw" : Bits(opEl))}";
                return Intrinsic(intr, vector, Typed(0, opEl), Typed(1, opEl));
            }
            case "AddSubtract" when opEl.IsFloat && a.Length == 2 && width == 256:
                return Intrinsic($"llvm.x86.avx.addsub.{FloatSuf(opEl)}.256", vector, Typed(0, opEl), Typed(1, opEl));
            case "Min" or "Max" when !opEl.IsFloat && a.Length == 2:
                return IntMinMax(name == "Min", opEl, a[0], a[1]);
            case "Min" or "Max" when opEl.IsFloat && a.Length == 2:
            {
                var op = name == "Min" ? "min" : "max";
                if (width == 512)
                {
                    var maskType = L.IntType(opEl.Count);
                    return Intrinsic($"llvm.x86.avx512.mask.{op}.{FloatSuf(opEl)}.512", vector,
                        Typed(0, opEl), Typed(1, opEl), LlvmContext.Null(vector), L.ConstInt(maskType, -1), L.ConstInt(L.I32, 4));
                }
                return Intrinsic($"llvm.x86.avx.{op}.{FloatSuf(opEl)}.{width}", vector, Typed(0, opEl), Typed(1, opEl));
            }
            case "Reciprocal" when opEl.IsFloat && opEl.Bits == 32 && a.Length == 1 && width == 256:
                return Intrinsic("llvm.x86.avx.rcp.ps.256", vector, Typed(0, opEl));
            case "ReciprocalSqrt" when opEl.IsFloat && opEl.Bits == 32 && a.Length == 1 && width == 256:
                return Intrinsic("llvm.x86.avx.rsqrt.ps.256", vector, Typed(0, opEl));

            // --- comparisons ---
            case "CompareEqual" or "CompareNotEqual" or "CompareGreaterThan" or "CompareGreaterThanOrEqual" or "CompareLessThan" or "CompareLessThanOrEqual"
                when !opEl.IsFloat && a.Length == 2:
            {
                var pred = name switch
                {
                    "CompareEqual" => LLVMIntPredicate.EQ,
                    "CompareNotEqual" => LLVMIntPredicate.NE,
                    "CompareGreaterThan" => opEl.IsSigned ? LLVMIntPredicate.SGT : LLVMIntPredicate.UGT,
                    "CompareGreaterThanOrEqual" => opEl.IsSigned ? LLVMIntPredicate.SGE : LLVMIntPredicate.UGE,
                    "CompareLessThan" => opEl.IsSigned ? LLVMIntPredicate.SLT : LLVMIntPredicate.ULT,
                    _ => opEl.IsSigned ? LLVMIntPredicate.SLE : LLVMIntPredicate.ULE,
                };
                return Mask(_b.ICmp(pred, Typed(0, opEl), Typed(1, opEl)), opEl);
            }
            case "Compare" when opEl.IsFloat && a.Length == 3 && Immediate(2) is { } cmpImm:
                return Mask(_b.FCmp(AvxFloatPredicate(cmpImm), Typed(0, opEl), Typed(1, opEl)), opEl);
            case "CompareEqual" or "CompareNotEqual" or "CompareGreaterThan" or "CompareGreaterThanOrEqual" or "CompareLessThan" or "CompareLessThanOrEqual"
                or "CompareNotGreaterThan" or "CompareNotGreaterThanOrEqual" or "CompareNotLessThan" or "CompareNotLessThanOrEqual"
                or "CompareOrdered" or "CompareUnordered" when opEl.IsFloat && a.Length == 2:
            {
                var pred = name switch
                {
                    "CompareEqual" => LLVMRealPredicate.OEQ, "CompareNotEqual" => LLVMRealPredicate.UNE,
                    "CompareGreaterThan" => LLVMRealPredicate.OGT, "CompareGreaterThanOrEqual" => LLVMRealPredicate.OGE,
                    "CompareLessThan" => LLVMRealPredicate.OLT, "CompareLessThanOrEqual" => LLVMRealPredicate.OLE,
                    "CompareNotGreaterThan" => LLVMRealPredicate.ULE, "CompareNotGreaterThanOrEqual" => LLVMRealPredicate.ULT,
                    "CompareNotLessThan" => LLVMRealPredicate.UGE, "CompareNotLessThanOrEqual" => LLVMRealPredicate.UGT,
                    "CompareOrdered" => LLVMRealPredicate.ORD, _ => LLVMRealPredicate.UNO,
                };
                return Mask(_b.FCmp(pred, Typed(0, opEl), Typed(1, opEl)), opEl);
            }
            case "MoveMask" when opEl.IsFloat && a.Length == 1:
                return _b.Cast(LLVMOpcode.ZExt, MaskBits(a[0], opEl), L.I32);
            case "MoveMask" when !opEl.IsFloat && a.Length == 1:
                return _b.Cast(LLVMOpcode.ZExt, MaskBits(a[0], ElementOf(_m.Compilation.GetSpecialType(SpecialType.System_Byte), at) with { Width = width }), L.I32);
            case "TestZ" or "TestC" or "TestNotZAndNotC" when a.Length == 2 && width == 256:
            {
                var kind = name switch { "TestZ" => "testz", "TestC" => "testc", _ => "testnzc" };
                var intr = opEl.IsFloat ? $"llvm.x86.avx.v{kind}.{FloatSuf(opEl)}.256" : $"llvm.x86.avx.p{kind}.256";
                var argType = opEl.IsFloat ? vector : i64Vec;
                return _b.ICmp(LLVMIntPredicate.NE, X86Intrinsic(intr, L.I32, AsVec(0, argType), AsVec(1, argType)), L.ConstInt(L.I32, 0));
            }

            // --- shifts ---
            case "ShiftLeftLogical" or "ShiftRightLogical" or "ShiftRightArithmetic" when opEl.Bits >= 16 && a.Length == 2:
            {
                var kind = name switch { "ShiftLeftLogical" => "psll", "ShiftRightLogical" => "psrl", _ => "psra" };
                var signedVec = View(a[0], opEl with { IsFloat = false, IsSigned = true });
                var suf = width == 512 ? ".512" : "";
                if (a[1].Type == RawVector)
                    return Intrinsic($"llvm.x86.{(width == 512 ? "avx512" : "avx2")}.{kind}.{Bits(opEl)}{suf}", signedVec.Type, signedVec, _b.Cast(LLVMOpcode.BitCast, a[1], VecType(opEl.Llvm, 128 / opEl.Bits)));
                return Intrinsic($"llvm.x86.{(width == 512 ? "avx512" : "avx2")}.{kind}i.{Bits(opEl)}{suf}", signedVec.Type, signedVec, _b.Cast(LLVMOpcode.ZExt, a[1], L.I32));
            }
            case "ShiftLeftLogicalVariable" or "ShiftRightLogicalVariable" or "ShiftRightArithmeticVariable" when opEl.Bits >= 16 && a.Length == 2:
            {
                var op = name switch { "ShiftLeftLogicalVariable" => LLVMOpcode.Shl, "ShiftRightLogicalVariable" => LLVMOpcode.LShr, _ => LLVMOpcode.AShr };
                var data = AsVec(0, IntVectorOf(opEl));
                var counts = AsVec(1, IntVectorOf(opEl));
                var limit = L.ConstInt(opEl.Llvm, opEl.Bits - 1);
                var maxVec = Native.LLVMConstVector([.. Enumerable.Repeat(limit, opEl.Count)], (uint)opEl.Count);
                var inRange = _b.ICmp(LLVMIntPredicate.ULE, counts, maxVec);
                if (name == "ShiftRightArithmeticVariable")
                {
                    var clamped = _b.Select(inRange, counts, maxVec);
                    return Raw(_b.BinOp(op, data, clamped));
                }
                var safe = _b.Select(inRange, counts, LlvmContext.Null(data.Type));
                return Raw(_b.Select(inRange, _b.BinOp(op, data, safe), LlvmContext.Null(data.Type)));
            }
            case "ShiftLeftLogical128BitLane" or "ShiftRightLogical128BitLane" when a.Length == 2 && Immediate(1) is { } shiftBytes:
            {
                var left = name.StartsWith("ShiftLeft", StringComparison.Ordinal);
                var zero = LlvmContext.Null(i8Vec);
                var source = AsVec(0, i8Vec);
                Span<int> mask = stackalloc int[bytes];
                for (var i = 0; i < bytes; i++)
                {
                    var laneBase = i & ~15;
                    var inLane = (i & 15) + (left ? -shiftBytes : shiftBytes);
                    mask[i] = inLane is >= 0 and < 16 ? laneBase + inLane : bytes;
                }
                return Raw(ShuffleConst(source, zero, mask));
            }

            // --- shuffles, unpacks, packs, blends, permutes ---
            case "UnpackLow" or "UnpackHigh" when a.Length == 2:
            {
                var perLane = 128 / opEl.Bits;
                var halfLane = perLane / 2;
                var highOff = name == "UnpackHigh" ? halfLane : 0;
                Span<int> mask = stackalloc int[opEl.Count];
                for (var i = 0; i < opEl.Count; i++)
                {
                    var laneBase = (i / perLane) * perLane;
                    var pos = i % perLane;
                    mask[i] = (pos % 2 == 0 ? 0 : opEl.Count) + laneBase + highOff + pos / 2;
                }
                return Raw(ShuffleConst(Typed(0, opEl), Typed(1, opEl), mask));
            }
            case "Shuffle" when a.Length == 2 && a[1].Type == raw && opEl.Bits == 8 && width == 256:
                return Intrinsic("llvm.x86.avx2.pshuf.b", i8Vec, AsVec(0, i8Vec), AsVec(1, i8Vec));
            case "Shuffle" when a.Length == 2 && opEl.Bits == 32 && !opEl.IsFloat:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(0, opEl), a[1], opEl.Count, 4, i => (i, 2 * (i % 4), 3)));
            case "ShuffleLow" or "ShuffleHigh" when a.Length == 2 && opEl.Bits == 16:
            {
                var low = name == "ShuffleLow";
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(0, opEl), a[1], opEl.Count, 8, i =>
                {
                    var k = i % 8;
                    return (low ? k < 4 : k >= 4) ? (i, 2 * (k % 4), 3) : (i, -1, 0);
                }, low ? 0 : 4));
            }
            case "Shuffle" when a.Length == 3 && opEl.IsFloat && opEl.Bits == 32:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(1, opEl), a[2], opEl.Count, 4, i => (i, 2 * (i % 4), 3)));
            case "Shuffle" when a.Length == 3 && opEl.IsFloat && opEl.Bits == 64:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(1, opEl), a[2], opEl.Count, 2, i => (i, i, 1)));
            case "Permute" or "Permute4x32" when a.Length == 2 && opEl.IsFloat && opEl.Bits == 32:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(0, opEl), a[1], opEl.Count, 4, i => (i, 2 * (i % 4), 3)));
            case "Permute" or "Permute2x64" when a.Length == 2 && opEl.IsFloat && opEl.Bits == 64:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(0, opEl), a[1], opEl.Count, 2, i => (i, i, 1)));
            case "Permute4x64" when a.Length == 2:
                return Raw(PermuteLaneControl(Typed(0, opEl), Typed(0, opEl), a[1], opEl.Count, 4, i => (i, 2 * (i % 4), 3)));
            case "PermuteVar8x32" when a.Length == 2:
                return EmitVarPermute(a[0], a[1], opEl);
            case "Permute2x128" when a.Length == 3 && Immediate(2) is { } p2Imm:
            {
                var halfBytes = bytes / 2;
                var lo = p2Imm & 0xF;
                var hi = (p2Imm >> 4) & 0xF;
                Span<int> mask = stackalloc int[bytes];
                FillPermute2Mask(mask, 0, lo, halfBytes, bytes);
                FillPermute2Mask(mask, halfBytes, hi, halfBytes, bytes);
                static void FillPermute2Mask(Span<int> m, int dstOff, int ctrl, int half, int total)
                {
                    if ((ctrl & 8) != 0)
                        for (var i = 0; i < half; i++) m[dstOff + i] = 2 * total;
                    else
                    {
                        var srcBase = (ctrl & 3) * half;
                        for (var i = 0; i < half; i++) m[dstOff + i] = srcBase + i;
                    }
                }
                var combined = ShuffleConst(AsVec(0, i8Vec), AsVec(1, i8Vec), [.. Enumerable.Range(0, 2 * bytes)]);
                var zeroWide = LlvmContext.Null(VecType(L.I8, 2 * bytes));
                return Raw(ShuffleConst(combined, zeroWide, mask));
            }
            case "AlignRight" when a.Length == 3 && Immediate(2) is { } count && opEl.Bits == 8:
            {
                var left = AsVec(0, i8Vec);
                var right = AsVec(1, i8Vec);
                var lanes = bytes / 16;
                var zero = LlvmContext.Null(VecType(L.I8, 32 * lanes));
                // Build concatenated (left_lane:right_lane) per 128-bit lane
                Span<int> catMask = stackalloc int[32 * lanes];
                for (var l = 0; l < lanes; l++)
                {
                    for (var i = 0; i < 16; i++) catMask[l * 32 + i] = bytes + l * 16 + i;
                    for (var i = 0; i < 16; i++) catMask[l * 32 + 16 + i] = l * 16 + i;
                }
                var both = ShuffleConst(left, right, catMask);
                Span<int> shiftMask = stackalloc int[bytes];
                for (var l = 0; l < lanes; l++)
                    for (var i = 0; i < 16; i++)
                        shiftMask[l * 16 + i] = i + count < 32 ? l * 32 + i + count : 32 * lanes;
                return Raw(ShuffleConst(both, zero, shiftMask));
            }
            case "PackSignedSaturate" when a.Length == 2 && opEl.Bits is 16 or 32 && width is 256 or 512:
            {
                var pfx = width == 512 ? "llvm.x86.avx512" : "llvm.x86.avx2";
                var suf = width == 512 ? ".512" : "";
                return Intrinsic($"{pfx}.{(opEl.Bits == 16 ? "packsswb" : "packssdw")}{suf}",
                    opEl.Bits == 16 ? i8Vec : VecType(L.I16, bytes / 2), Typed(0, opEl), Typed(1, opEl));
            }
            case "PackUnsignedSaturate" when a.Length == 2 && opEl.Bits is 16 or 32 && width is 256 or 512:
            {
                var pfx = width == 512 ? "llvm.x86.avx512" : "llvm.x86.avx2";
                var suf = width == 512 ? ".512" : "";
                return Intrinsic($"{pfx}.{(opEl.Bits == 16 ? "packuswb" : "packusdw")}{suf}",
                    opEl.Bits == 16 ? i8Vec : VecType(L.I16, bytes / 2), Typed(0, opEl), Typed(1, opEl));
            }
            case "BlendVariable" when a.Length == 3:
            {
                if (opEl.IsFloat || isa is "Avx512F" or "Avx512BW")
                {
                    var lanes = IntVectorOf(opEl);
                    var pick = _b.ICmp(LLVMIntPredicate.SLT, _b.Cast(LLVMOpcode.BitCast, a[2], lanes), LlvmContext.Null(lanes));
                    return Raw(_b.Select(pick, Typed(1, opEl), Typed(0, opEl)));
                }
                var pickB = _b.ICmp(LLVMIntPredicate.SLT, AsVec(2, i8Vec), LlvmContext.Null(i8Vec));
                return Raw(_b.Select(pickB, AsVec(1, i8Vec), AsVec(0, i8Vec)));
            }
            case "Blend" when a.Length == 3 && Immediate(2) is { } bImm && opEl.Bits >= 16:
            {
                Span<int> mask = stackalloc int[opEl.Count];
                if (opEl.Bits == 16)
                {
                    for (var i = 0; i < opEl.Count; i++) mask[i] = (bImm >> (i % 8) & 1) != 0 ? opEl.Count + i : i;
                }
                else
                {
                    for (var i = 0; i < opEl.Count; i++) mask[i] = (bImm >> i & 1) != 0 ? opEl.Count + i : i;
                }
                return Raw(ShuffleConst(Typed(0, opEl), Typed(1, opEl), mask));
            }
            case "MoveAndDuplicate" when a.Length == 1 && opEl.Bits == 64:
            {
                Span<int> mask = stackalloc int[opEl.Count];
                for (var i = 0; i < opEl.Count; i++) mask[i] = i & ~1;
                return Raw(ShuffleConst(Typed(0, opEl), Typed(0, opEl), mask));
            }
            case "MoveLowAndDuplicate" or "MoveHighAndDuplicate" when a.Length == 1 && opEl.Bits == 32:
            {
                var off = name == "MoveHighAndDuplicate" ? 1 : 0;
                Span<int> mask = stackalloc int[opEl.Count];
                for (var i = 0; i < opEl.Count; i++) mask[i] = (i & ~1) + off;
                return Raw(ShuffleConst(Typed(0, opEl), Typed(0, opEl), mask));
            }

            // --- conversions ---
            case "ConvertToVector256Int16" or "ConvertToVector256Int32" or "ConvertToVector256Int64"
                or "ConvertToVector256UInt16" or "ConvertToVector256UInt32" or "ConvertToVector256UInt64"
                or "ConvertToVector512Int16" or "ConvertToVector512Int32" or "ConvertToVector512Int64"
                or "ConvertToVector512UInt16" or "ConvertToVector512UInt32" or "ConvertToVector512UInt64"
                when result is { } wide && !wide.IsFloat && a.Length == 1:
            {
                var srcEl = AnyX86VectorElementAt(parameters[0].Type, at) ?? PointeeAt(parameters[0].Type);
                if (srcEl is not { } se) return null;
                if (se.IsFloat && wide.Bits == 32)
                {
                    var dstVec = VectorOf(wide);
                    var srcVec = View(a[0], se);
                    var is512Src = se.Count * se.Bits == 512;
                    if (wide.IsSigned)
                    {
                        if (is512Src)
                            return Intrinsic(se.Bits == 32 ? "llvm.x86.avx512.mask.cvtps2dq.512" : "llvm.x86.avx512.mask.cvtpd2dq.512",
                                dstVec, srcVec, LlvmContext.Null(dstVec), L.ConstInt(L.IntType(se.Count), -1), L.ConstInt(L.I32, 4));
                        return Intrinsic(se.Bits == 32 ? "llvm.x86.avx.cvt.ps2dq.256" : "llvm.x86.avx.cvt.pd2dq.256", dstVec, srcVec);
                    }
                    if (is512Src)
                        return Intrinsic(se.Bits == 32 ? "llvm.x86.avx512.mask.cvtps2udq.512" : "llvm.x86.avx512.mask.cvtpd2udq.512",
                            dstVec, srcVec, LlvmContext.Null(dstVec), L.ConstInt(L.IntType(se.Count), -1), L.ConstInt(L.I32, 4));
                    return null;
                }
                if (se.IsFloat) return null;
                var count = wide.Count;
                LLVMValueRef narrow;
                if (parameters[0].Type is IPointerTypeSymbol)
                {
                    var load = _b.Load(VecType(se.Llvm, count), a[0]);
                    Native.LLVMSetAlignment(load, 1);
                    narrow = load;
                }
                else
                {
                    Span<int> mask = stackalloc int[count];
                    for (var i = 0; i < count; i++) mask[i] = i;
                    narrow = ShuffleConst(View(a[0], se), Native.LLVMGetPoison(VectorOf(se)), mask);
                }
                return Raw(_b.Cast(se.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, narrow, VectorOf(wide)));
            }
            case "ConvertToVector256Int32WithTruncation" or "ConvertToVector512Int32WithTruncation" when opEl.IsFloat && a.Length == 1 && result is { } trRes:
            {
                var dstVec = VectorOf(trRes);
                if (width == 512)
                {
                    var maskType = L.IntType(opEl.Count);
                    return Intrinsic(opEl.Bits == 32 ? "llvm.x86.avx512.mask.cvttps2dq.512" : "llvm.x86.avx512.mask.cvttpd2dq.512",
                        dstVec, Typed(0, opEl), LlvmContext.Null(dstVec), L.ConstInt(maskType, -1), L.ConstInt(L.I32, 4));
                }
                return Intrinsic(opEl.Bits == 32 ? "llvm.x86.avx.cvtt.ps2dq.256" : "llvm.x86.avx.cvtt.pd2dq.256", dstVec, Typed(0, opEl));
            }
            case "ConvertToVector256Single" or "ConvertToVector512Single" when !opEl.IsFloat && opEl.Bits == 32 && a.Length == 1 && result is { } fsRes:
                return Raw(_b.Cast(opEl.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP, Typed(0, opEl), VectorOf(fsRes)));
            case "ConvertToVector256Double" or "ConvertToVector512Double" when opEl.Bits == 32 && a.Length == 1 && result is { } fdRes:
            {
                var low = ShuffleConst(Typed(0, opEl), Native.LLVMGetPoison(vector), [.. Enumerable.Range(0, fdRes.Count)]);
                return Raw(_b.Cast(opEl.IsFloat ? LLVMOpcode.FPExt : opEl.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP, low, VectorOf(fdRes)));
            }
            case "Floor" or "Ceiling" or "RoundToNearestInteger" or "RoundToZero" or "RoundToNegativeInfinity" or "RoundToPositiveInfinity" or "RoundCurrentDirection"
                when opEl.IsFloat && a.Length == 1:
            {
                var op = name switch
                {
                    "Floor" or "RoundToNegativeInfinity" => "floor",
                    "Ceiling" or "RoundToPositiveInfinity" => "ceil",
                    "RoundToZero" => "trunc",
                    "RoundCurrentDirection" => "rint",
                    _ => "roundeven",
                };
                var f = _m.Intrinsic($"llvm.{op}.v{opEl.Count}f{opEl.Bits}", vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, opEl)]));
            }
        }
        return null;
    }

    private LLVMValueRef EmitVarPermute(LLVMValueRef value, LLVMValueRef indices, SimdElement el)
    {
        var source = View(value, el);
        var idx = IntView(indices, el);
        var intrinsic = (el.Width, el.Bits, el.IsFloat) switch
        {
            (256, 32, false) => "llvm.x86.avx2.permd",
            (256, 32, true) => "llvm.x86.avx2.permps",
            (512, 32, false) => "llvm.x86.avx512.permvar.si.512",
            (512, 32, true) => "llvm.x86.avx512.permvar.sf.512",
            (256 or 512, 64, false) => $"llvm.x86.avx512.permvar.di.{el.Width}",
            (256 or 512, 64, true) => $"llvm.x86.avx512.permvar.df.{el.Width}",
            (128 or 256 or 512, 16, false) => $"llvm.x86.avx512.permvar.hi.{el.Width}",
            (128 or 256 or 512, 8, false) => $"llvm.x86.avx512.permvar.qi.{el.Width}",
            _ => null,
        };
        if (intrinsic is not null)
            return Raw(X86Intrinsic(intrinsic, source.Type, source, idx));
        var mask = L.ConstInt(el.Bits == 32 ? L.I32 : el.Bits == 64 ? L.I64 : el.Bits == 16 ? L.I16 : L.I8, el.Count - 1);
        var res = Native.LLVMGetPoison(VectorOf(el));
        for (var i = 0; i < el.Count; i++)
        {
            var laneIdx = _b.BinOp(LLVMOpcode.And, _b.ExtractElement(idx, L.ConstInt(L.I32, i)), mask);
            res = _b.InsertElement(res, _b.ExtractElement(source, laneIdx), L.ConstInt(L.I32, i));
        }
        return Raw(res);
    }

    private LLVMValueRef EmitVarPermute2(LLVMValueRef lower, LLVMValueRef indices, LLVMValueRef upper, SimdElement el)
    {
        var lo = View(lower, el);
        var hi = View(upper, el);
        var idx = IntView(indices, el);
        var suffix = (el.Bits, el.IsFloat) switch
        {
            (8, false) => "qi",
            (16, false) => "hi",
            (32, false) => "d",
            (32, true) => "ps",
            (64, false) => "q",
            (64, true) => "pd",
            _ => null,
        };
        if (suffix is not null && el.Width is 128 or 256 or 512)
            return Raw(X86Intrinsic($"llvm.x86.avx512.vpermi2var.{suffix}.{el.Width}", lo.Type, lo, idx, hi));
        var twoN = el.Count * 2;
        var mask = L.ConstInt(el.Bits == 32 ? L.I32 : el.Bits == 64 ? L.I64 : el.Bits == 16 ? L.I16 : L.I8, twoN - 1);
        var half = L.ConstInt(mask.Type, el.Count);
        var res = Native.LLVMGetPoison(VectorOf(el));
        for (var i = 0; i < el.Count; i++)
        {
            var rawIdx = _b.BinOp(LLVMOpcode.And, _b.ExtractElement(idx, L.ConstInt(L.I32, i)), mask);
            var fromHi = _b.ICmp(LLVMIntPredicate.UGE, rawIdx, half);
            var safeIdx = _b.BinOp(LLVMOpcode.And, rawIdx, L.ConstInt(mask.Type, el.Count - 1));
            var picked = _b.Select(fromHi, _b.ExtractElement(hi, safeIdx), _b.ExtractElement(lo, safeIdx));
            res = _b.InsertElement(res, picked, L.ConstInt(L.I32, i));
        }
        return Raw(res);
    }

    /// <summary>Per-128-bit-lane immediate permute/shuffle for 256-bit and 512-bit vectors (mirrors <see cref="PermuteByControl"/>).</summary>
    private LLVMValueRef PermuteLaneControl(LLVMValueRef left, LLVMValueRef right, LLVMValueRef control, int count, int perLane, Func<int, (int Lane, int Shift, int Mask)> field, int baseLane = 0)
    {
        var halfLane = perLane / 2;
        if (ConstantImmediate(control) is { } c)
        {
            Span<int> mask = stackalloc int[count];
            for (var i = 0; i < count; i++)
            {
                var laneBase = (i / perLane) * perLane;
                var inLane = i % perLane;
                var (_, shift, bits) = field(i);
                if (shift < 0) { mask[i] = i; continue; }
                var index = laneBase + baseLane + (c >> shift & bits);
                var fromRight = left.Handle != right.Handle && inLane >= halfLane;
                mask[i] = fromRight ? count + index : index;
            }
            return ShuffleConst(left, right, mask);
        }
        var byteControl = _b.Cast(LLVMOpcode.ZExt, control, L.I32);
        var result = left;
        for (var i = 0; i < count; i++)
        {
            var laneBase = (i / perLane) * perLane;
            var inLane = i % perLane;
            var (_, shift, bits) = field(i);
            if (shift < 0) continue;
            var idx = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.And, _b.BinOp(LLVMOpcode.LShr, byteControl, L.ConstInt(L.I32, shift)), L.ConstInt(L.I32, bits)), L.ConstInt(L.I32, laneBase + baseLane));
            var src = left.Handle != right.Handle && inLane >= halfLane ? right : left;
            result = _b.InsertElement(result, _b.ExtractElement(src, idx), L.ConstInt(L.I32, i));
        }
        return result;
    }
}
