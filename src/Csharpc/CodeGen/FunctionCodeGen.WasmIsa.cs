using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// WebAssembly SIMD128 hardware intrinsics (<c>System.Runtime.Intrinsics.Wasm.PackedSimd</c>),
/// enabled when the target explicitly includes <c>+simd128</c> (<c>IlcInstructionSet=simd128</c>).
/// </summary>
public sealed partial class FunctionCodeGen
{
    private LLVMValueRef WasmIntrinsic(string name, LLVMTypeRef ret, params LLVMValueRef[] args)
    {
        var f = _m.Intrinsic("llvm.wasm." + name, ret, [.. args.Select(x => x.Type)]);
        return _b.Call(f.Type, f.Fn, args);
    }

    private LLVMValueRef WasmImmediate(LLVMValueRef value, int low, int high, Func<int, LLVMValueRef> emit)
    {
        var constant = ConstantImmediate(value);
        if (constant is { } c && c >= low && c <= high) return emit(c);
        var bad = NewBlock("isa.wasm.immediate.bad");
        if (constant is not null)
        {
            _b.Br(bad);
            _b.PositionAtEnd(bad);
            ThrowImmediate();
            _b.PositionAtEnd(NewBlock("isa.wasm.unreachable"));
            return emit(low);
        }
        var done = NewBlock("isa.wasm.immediate.done");
        var from = _b.InsertBlock;
        var cases = new List<(LLVMValueRef, LLVMBasicBlockRef)>();
        var results = new List<(LLVMValueRef Value, LLVMBasicBlockRef Block)>();
        for (var i = low; i <= high; i++)
        {
            var block = NewBlock("isa.wasm.immediate");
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
        if (results[0].Value.Handle == IntPtr.Zero) return default;
        var phi = _b.Phi(results[0].Value.Type);
        foreach (var (r, block) in results) IrBuilder.AddIncoming(phi, r, block);
        return phi;

        void ThrowImmediate() =>
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, "Specified argument was out of the range of valid values.");
    }

    private LLVMValueRef? EmitWasmIsa(IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var (isa, _, _) = IsaOf(target.ContainingType);
        if (isa != "PackedSimd") return null;

        var name = target.Name;
        var parameters = target.Parameters;
        SimdElement? VectorAt(ITypeSymbol type) =>
            S(type) is INamedTypeSymbol { Name: "Vector128", Arity: 1 } v && InIntrinsicsNamespace(v) ? ElementOfVector(v, at) : null;
        SimdElement? PointeeAt(ITypeSymbol type) =>
            S(type) is IPointerTypeSymbol { PointedAtType: var p } && p.SpecialType != SpecialType.System_Void ? ElementOf(p, at) : null;
        LLVMValueRef LoadUnaligned(LLVMTypeRef type, LLVMValueRef address)
        {
            var load = _b.Load(type, address);
            Native.LLVMSetAlignment(load, 1);
            return load;
        }
        void StoreUnaligned(LLVMValueRef value, LLVMValueRef address) =>
            Native.LLVMSetAlignment(_b.Store(value, address), 1);
        LLVMValueRef FloatIntrinsic(string op, SimdElement el, params LLVMValueRef[] args)
        {
            var vecTy = VectorOf(el);
            var f = _m.Intrinsic($"llvm.{op}.v{el.Count}f{el.Bits}", vecTy, [.. args.Select(x => x.Type)]);
            return Raw(_b.Call(f.Type, f.Fn, args));
        }
        LLVMValueRef ExtendHalf(LLVMValueRef raw, SimdElement src, SimdElement dst, bool upper, bool signed)
        {
            var half = dst.Count;
            var start = upper ? half : 0;
            Span<int> mask = stackalloc int[half];
            for (var i = 0; i < half; i++) mask[i] = start + i;
            var lanes = ShuffleConst(View(raw, src), Native.LLVMGetPoison(VectorOf(src)), mask);
            return _b.Cast(signed ? LLVMOpcode.SExt : LLVMOpcode.ZExt, lanes, VectorOf(dst));
        }
        LLVMValueRef ZeroExtendTo4(LLVMValueRef pair, LLVMTypeRef elemTy) =>
            ShuffleConst(pair, LlvmContext.Null(VecType(elemTy, 2)), [0, 1, 2, 3]);
        LLVMValueRef LowerTwo(LLVMValueRef raw, SimdElement src) =>
            ShuffleConst(View(raw, src), Native.LLVMGetPoison(VectorOf(src)), [0, 1]);

        var firstVec = parameters.Select(p => VectorAt(p.Type)).FirstOrDefault(v => v is not null);
        var resVec = target.ReturnsVoid ? null : VectorAt(target.ReturnType);
        var pointee = parameters.Length > 0 ? PointeeAt(parameters[0].Type) : null;
        var none = default(LLVMValueRef);

        switch (name)
        {
            case "LoadVector128" when a.Length == 1:
                return Load128(a[0]);
            case "LoadScalarVector128" when a.Length == 1 && resVec is { } e:
                return Raw(_b.InsertElement(LlvmContext.Null(VectorOf(e)), LoadUnaligned(e.Llvm, a[0]), L.ConstInt(L.I32, 0)));
            case "LoadScalarAndSplatVector128" when a.Length == 1 && resVec is { } e:
                return Raw(Splat(LoadUnaligned(e.Llvm, a[0]), e));
            case "LoadScalarAndInsert" when a.Length == 3 && resVec is { } e:
                return WasmImmediate(a[2], 0, e.Count - 1, lane =>
                    Raw(_b.InsertElement(View(a[1], e), LoadUnaligned(e.Llvm, a[0]), L.ConstInt(L.I32, lane))));
            case "LoadWideningVector128" when a.Length == 1 && resVec is { } dst && pointee is { } src:
            {
                var narrow = LoadUnaligned(VecType(src.Llvm, dst.Count), a[0]);
                return Raw(_b.Cast(src.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, narrow, VectorOf(dst)));
            }
            case "Store" when a.Length == 2:
                StoreUnaligned(a[1], a[0]);
                return none;
            case "StoreSelectedScalar" when a.Length == 3 && firstVec is { } e:
                return WasmImmediate(a[2], 0, e.Count - 1, lane =>
                {
                    StoreUnaligned(_b.ExtractElement(View(a[1], e), L.ConstInt(L.I32, lane)), a[0]);
                    return none;
                });
            case "Splat" when a.Length == 1 && resVec is { } e:
            {
                var scalar = !e.IsFloat && a[0].Type.IntWidth > e.Llvm.IntWidth ? _b.Cast(LLVMOpcode.Trunc, a[0], e.Llvm) : a[0];
                return Raw(Splat(scalar, e));
            }
            case "ExtractScalar" when a.Length == 2 && firstVec is { } e:
                return WasmImmediate(a[1], 0, e.Count - 1, lane =>
                {
                    var val = _b.ExtractElement(View(a[0], e), L.ConstInt(L.I32, lane));
                    return !e.IsFloat && e.Bits < 32 ? _b.Cast(e.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, val, L.I32) : val;
                });
            case "ReplaceScalar" when a.Length == 3 && firstVec is { } e:
            {
                // ReplaceScalar(Vector128<uint>, byte, uint) returns Vector128<int>, so take the lane type from parameter 0.
                var scalar = !e.IsFloat && a[2].Type.IntWidth > e.Llvm.IntWidth ? _b.Cast(LLVMOpcode.Trunc, a[2], e.Llvm) : a[2];
                return WasmImmediate(a[1], 0, e.Count - 1, lane =>
                    Raw(_b.InsertElement(View(a[0], e), scalar, L.ConstInt(L.I32, lane))));
            }
            case "And" when a.Length == 2: return _b.BinOp(LLVMOpcode.And, a[0], a[1]);
            case "Or" when a.Length == 2: return _b.BinOp(LLVMOpcode.Or, a[0], a[1]);
            case "Xor" when a.Length == 2: return _b.BinOp(LLVMOpcode.Xor, a[0], a[1]);
            case "Not" when a.Length == 1: return _b.Not(a[0]);
            case "AndNot" when a.Length == 2: return _b.BinOp(LLVMOpcode.And, a[0], _b.Not(a[1]));
            case "BitwiseSelect" when a.Length == 3:
                return WasmIntrinsic("bitselect.v16i8", RawVector, a[0], a[1], a[2]);
            case "AnyTrue" when a.Length == 1:
                return _b.ICmp(LLVMIntPredicate.NE, WasmIntrinsic("anytrue.v16i8", L.I32, a[0]), L.ConstInt(L.I32, 0));
            case "AllTrue" when a.Length == 1 && firstVec is { } e:
                return _b.ICmp(LLVMIntPredicate.NE, WasmIntrinsic($"alltrue.v{e.Count}i{e.Bits}", L.I32, IntView(a[0], e)), L.ConstInt(L.I32, 0));
            case "Bitmask" when a.Length == 1 && firstVec is { } e:
                return WasmIntrinsic($"bitmask.v{e.Count}i{e.Bits}", L.I32, IntView(a[0], e));
            case "Add" when a.Length == 2 && resVec is { } e:
                return Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FAdd : LLVMOpcode.Add, View(a[0], e), View(a[1], e)));
            case "Subtract" when a.Length == 2 && resVec is { } e:
                return Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FSub : LLVMOpcode.Sub, View(a[0], e), View(a[1], e)));
            case "Multiply" when a.Length == 2 && resVec is { } e:
                return Raw(_b.BinOp(e.IsFloat ? LLVMOpcode.FMul : LLVMOpcode.Mul, View(a[0], e), View(a[1], e)));
            case "Divide" when a.Length == 2 && resVec is { } e && e.IsFloat:
                return Raw(_b.BinOp(LLVMOpcode.FDiv, View(a[0], e), View(a[1], e)));
            case "Negate" when a.Length == 1 && resVec is { } e:
                return Raw(e.IsFloat ? _b.FNeg(View(a[0], e)) : _b.Neg(View(a[0], e)));
            case "AddSaturate" or "SubtractSaturate" when a.Length == 2 && resVec is { } e:
            {
                var op = (e.IsSigned ? "s" : "u") + (name == "AddSaturate" ? "add" : "sub");
                var vecTy = VectorOf(e);
                var f = _m.Intrinsic($"llvm.{op}.sat.v{e.Count}i{e.Bits}", vecTy, vecTy, vecTy);
                return Raw(_b.Call(f.Type, f.Fn, [View(a[0], e), View(a[1], e)]));
            }
            case "Abs" when a.Length == 1 && resVec is { } e:
                return e.IsFloat ? FloatIntrinsic("fabs", e, View(a[0], e)) : IntAbs(e, a[0]);
            case "Sqrt" when a.Length == 1 && resVec is { } e && e.IsFloat:
                return FloatIntrinsic("sqrt", e, View(a[0], e));
            case "Ceiling" when a.Length == 1 && resVec is { } e && e.IsFloat:
                return FloatIntrinsic("ceil", e, View(a[0], e));
            case "Floor" when a.Length == 1 && resVec is { } e && e.IsFloat:
                return FloatIntrinsic("floor", e, View(a[0], e));
            case "Truncate" when a.Length == 1 && resVec is { } e && e.IsFloat:
                return FloatIntrinsic("trunc", e, View(a[0], e));
            case "RoundToNearest" when a.Length == 1 && resVec is { } e && e.IsFloat:
                return FloatIntrinsic("nearbyint", e, View(a[0], e));
            case "Min" or "Max" when a.Length == 2 && resVec is { } e:
                return e.IsFloat
                    ? FloatIntrinsic(name == "Min" ? "minimum" : "maximum", e, View(a[0], e), View(a[1], e))
                    : IntMinMax(name == "Min", e, a[0], a[1]);
            case "PseudoMin" or "PseudoMax" when a.Length == 2 && resVec is { } e && e.IsFloat:
                return Raw(WasmIntrinsic($"{(name == "PseudoMin" ? "pmin" : "pmax")}.v{e.Count}f{e.Bits}", VectorOf(e), View(a[0], e), View(a[1], e)));
            case "CompareEqual" or "CompareNotEqual" or "CompareGreaterThan" or "CompareGreaterThanOrEqual"
                or "CompareLessThan" or "CompareLessThanOrEqual" when a.Length == 2 && firstVec is { } e:
            {
                var kind = name switch
                {
                    "CompareEqual" => "eq",
                    "CompareNotEqual" => "ne",
                    "CompareGreaterThan" => "gt",
                    "CompareGreaterThanOrEqual" => "ge",
                    "CompareLessThan" => "lt",
                    _ => "le",
                };
                return Compare(e, kind, a[0], a[1]);
            }
            case "ShiftLeft" or "ShiftRightArithmetic" or "ShiftRightLogical" when a.Length == 2 && resVec is { } e:
            {
                var opcode = name switch
                {
                    "ShiftLeft" => LLVMOpcode.Shl,
                    "ShiftRightArithmetic" => LLVMOpcode.AShr,
                    _ => LLVMOpcode.LShr,
                };
                var masked = _b.BinOp(LLVMOpcode.And, a[1], L.ConstInt(L.I32, e.Bits - 1));
                var lane = e.Bits == 64 ? _b.Cast(LLVMOpcode.ZExt, masked, L.I64)
                    : e.Bits == 32 ? masked
                    : _b.Cast(LLVMOpcode.Trunc, masked, e.Llvm);
                return Raw(_b.BinOp(opcode, View(a[0], e), Splat(lane, e)));
            }
            case "Swizzle" when a.Length == 2:
                return WasmIntrinsic("swizzle", RawVector, a[0], a[1]);
            case "PopCount" when a.Length == 1:
            {
                var f = _m.Intrinsic("llvm.ctpop.v16i8", RawVector, RawVector);
                return _b.Call(f.Type, f.Fn, [a[0]]);
            }
            case "AverageRounded" when a.Length == 2 && resVec is { } e:
                return Raw(WasmIntrinsic($"avgr.unsigned.v{e.Count}i{e.Bits}", VectorOf(e), View(a[0], e), View(a[1], e)));
            case "Dot" when a.Length == 2:
                return Raw(WasmIntrinsic("dot", VecType(L.I32, 4), AsI16x8(a[0]), AsI16x8(a[1])));
            case "MultiplyRoundedSaturateQ15" when a.Length == 2:
                return Raw(WasmIntrinsic("q15mulr.sat.signed", VecType(L.I16, 8), AsI16x8(a[0]), AsI16x8(a[1])));
            case "AddPairwiseWidening" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
                return Raw(WasmIntrinsic($"extadd.pairwise.{(src.IsSigned ? "signed" : "unsigned")}.v{dst.Count}i{dst.Bits}", VectorOf(dst), View(a[0], src)));
            case "SignExtendWideningLower" or "SignExtendWideningUpper" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
                return Raw(ExtendHalf(a[0], src, dst, upper: name.EndsWith("Upper", StringComparison.Ordinal), signed: true));
            case "ZeroExtendWideningLower" or "ZeroExtendWideningUpper" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
                return Raw(ExtendHalf(a[0], src, dst, upper: name.EndsWith("Upper", StringComparison.Ordinal), signed: false));
            case "MultiplyWideningLower" or "MultiplyWideningUpper" when a.Length == 2 && firstVec is { } src && resVec is { } dst:
            {
                var upper = name.EndsWith("Upper", StringComparison.Ordinal);
                var lhs = ExtendHalf(a[0], src, dst, upper, src.IsSigned);
                var rhs = ExtendHalf(a[1], src, dst, upper, src.IsSigned);
                return Raw(_b.BinOp(LLVMOpcode.Mul, lhs, rhs));
            }
            case "ConvertNarrowingSaturateSigned" or "ConvertNarrowingSaturateUnsigned" when a.Length == 2 && firstVec is { } src && resVec is { } dst:
            {
                var sign = name.EndsWith("Unsigned", StringComparison.Ordinal) ? "unsigned" : "signed";
                return Raw(WasmIntrinsic($"narrow.{sign}.v{dst.Count}i{dst.Bits}.v{src.Count}i{src.Bits}", VectorOf(dst), View(a[0], src), View(a[1], src)));
            }
            case "ConvertToInt32Saturate" or "ConvertToUInt32Saturate" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
            {
                var op = name == "ConvertToUInt32Saturate" ? "fptoui" : "fptosi";
                var satTy = VecType(L.I32, src.Count);
                var f = _m.Intrinsic($"llvm.{op}.sat.v{src.Count}i32.v{src.Count}f{src.Bits}", satTy, VectorOf(src));
                var sat = _b.Call(f.Type, f.Fn, [View(a[0], src)]);
                return Raw(src.Count == 2 ? ZeroExtendTo4(sat, L.I32) : sat);
            }
            case "ConvertToSingle" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
            {
                if (src.IsFloat)
                {
                    var narrowed = _b.Cast(LLVMOpcode.FPTrunc, View(a[0], src), VecType(L.F32, 2));
                    return Raw(ZeroExtendTo4(narrowed, L.F32));
                }
                return Raw(_b.Cast(src.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP, View(a[0], src), VectorOf(dst)));
            }
            case "ConvertToDoubleLower" when a.Length == 1 && firstVec is { } src && resVec is { } dst:
            {
                var low = LowerTwo(a[0], src);
                var op = src.IsFloat ? LLVMOpcode.FPExt : src.IsSigned ? LLVMOpcode.SIToFP : LLVMOpcode.UIToFP;
                return Raw(_b.Cast(op, low, VectorOf(dst)));
            }
        }
        return null;

        LLVMValueRef AsI16x8(LLVMValueRef v) => _b.Cast(LLVMOpcode.BitCast, v, VecType(L.I16, 8));
    }
}
