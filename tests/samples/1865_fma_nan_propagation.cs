// FusedMultiplyAdd NaN propagation across scalar Math/MathF, float/double, IFloatingPointIeee754<T>, Vector128, and Vector<T> (#624):
// matches NativeAOT bit-for-bit at every optimization level (vfmadd213 order y, x, z on x64; fmadd/fmla order z, y, x on arm64),
// including qNaN/sNaN payloads, partial constants (1 * y + z, 0 * inf + NaN), folded constants, accumulator loops, and fused rounding.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    static readonly double PosNaN = BitConverter.Int64BitsToDouble(0x7ff8000000000000);
    static readonly double NegNaN = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000));
    static readonly double Payload1 = BitConverter.Int64BitsToDouble(0x7ff8000000000123);
    static readonly double Payload2 = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000456));
    static readonly double SNaN1 = BitConverter.Int64BitsToDouble(0x7ff0000000000001);
    static readonly double SNaN2 = BitConverter.Int64BitsToDouble(unchecked((long)0xfff0000000000002));

    static readonly float FPosNaN = BitConverter.Int32BitsToSingle(0x7fc00000);
    static readonly float FNegNaN = BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000));
    static readonly float FPayload1 = BitConverter.Int32BitsToSingle(0x7fc00123);
    static readonly float FPayload2 = BitConverter.Int32BitsToSingle(unchecked((int)0xffc00456));
    static readonly float FSNaN1 = BitConverter.Int32BitsToSingle(0x7f800001);
    static readonly float FSNaN2 = BitConverter.Int32BitsToSingle(unchecked((int)0xff800002));

    [MethodImpl(MethodImplOptions.NoInlining)] static double Op(double x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static float Op(float x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static Vector128<double> OpV(Vector128<double> x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static Vector128<float> OpV(Vector128<float> x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static T GenericFma<T>(T a, T b, T c) where T : IFloatingPointIeee754<T> => T.FusedMultiplyAdd(a, b, c);
    [MethodImpl(MethodImplOptions.NoInlining)] static double Swapped(double z, double y, double x) => Math.FusedMultiplyAdd(x, y, z);
    [MethodImpl(MethodImplOptions.NoInlining)] static Vector128<double> SwappedV(Vector128<double> z, Vector128<double> y, Vector128<double> x) => Vector128.FusedMultiplyAdd(x, y, z);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Acc(double[] xs, double[] ys, double acc)
    {
        for (int i = 0; i < xs.Length; i++)
            acc = Math.FusedMultiplyAdd(xs[i], ys[i], acc);
        return acc;
    }

    static string H(double x) => BitConverter.DoubleToInt64Bits(x).ToString("x16");
    static string H(float x) => BitConverter.SingleToInt32Bits(x).ToString("x8");

    static void Main()
    {
        (string label, double a, double b, double c)[] dcases =
        [
            ("(pN,nN,1)", PosNaN, NegNaN, 1.0),
            ("(pN,p1,1)", PosNaN, Payload1, 1.0),
            ("(nN,pN,1)", NegNaN, PosNaN, 1.0),
            ("(1,pN,nN)", 1.0, PosNaN, NegNaN),
            ("(1,pN,p1)", 1.0, PosNaN, Payload1),
            ("(pN,1,nN)", PosNaN, 1.0, NegNaN),
            ("(pN,1,p1)", PosNaN, 1.0, Payload1),
            ("(pN,p1,p2)", PosNaN, Payload1, Payload2),
            ("(p1,p2,pN)", Payload1, Payload2, PosNaN),
            ("(s1,p1,1)", SNaN1, Payload1, 1.0),
            ("(p1,s1,1)", Payload1, SNaN1, 1.0),
            ("(s1,s2,1)", SNaN1, SNaN2, 1.0),
            ("(1,s1,p1)", 1.0, SNaN1, Payload1),
            ("(1,p1,s1)", 1.0, Payload1, SNaN1),
            ("(s1,1,p1)", SNaN1, 1.0, Payload1),
            ("(p1,1,s1)", Payload1, 1.0, SNaN1),
            ("(0,inf,p1)", 0.0, double.PositiveInfinity, Payload1),
            ("(inf,0,p1)", double.PositiveInfinity, 0.0, Payload1),
            ("(0,inf,s1)", 0.0, double.PositiveInfinity, SNaN1),
            ("(0,inf,1)", 0.0, double.PositiveInfinity, 1.0),
        ];
        foreach (var (label, a, b, c) in dcases)
        {
            double x = Op(a), y = Op(b), z = Op(c);
            var m = Math.FusedMultiplyAdd(x, y, z);
            var d = double.FusedMultiplyAdd(x, y, z);
            var g = GenericFma(x, y, z);
            var v128 = Vector128.FusedMultiplyAdd(OpV(Vector128.Create(x)), OpV(Vector128.Create(y)), OpV(Vector128.Create(z)));
            var vec = Vector.FusedMultiplyAdd(new Vector<double>(x), new Vector<double>(y), new Vector<double>(z));
            Console.WriteLine($"d {label,-10} {H(m)} {H(d)} {H(g)} {H(v128.GetElement(0))} {H(v128.GetElement(1))} {H(vec[0])}");
        }

        (string label, float a, float b, float c)[] fcases =
        [
            ("(pN,nN,1)", FPosNaN, FNegNaN, 1f),
            ("(pN,p1,1)", FPosNaN, FPayload1, 1f),
            ("(nN,pN,1)", FNegNaN, FPosNaN, 1f),
            ("(1,pN,nN)", 1f, FPosNaN, FNegNaN),
            ("(1,pN,p1)", 1f, FPosNaN, FPayload1),
            ("(pN,1,nN)", FPosNaN, 1f, FNegNaN),
            ("(pN,p1,p2)", FPosNaN, FPayload1, FPayload2),
            ("(s1,p1,1)", FSNaN1, FPayload1, 1f),
            ("(p1,s1,1)", FPayload1, FSNaN1, 1f),
            ("(s1,s2,1)", FSNaN1, FSNaN2, 1f),
            ("(1,s1,p1)", 1f, FSNaN1, FPayload1),
            ("(1,p1,s1)", 1f, FPayload1, FSNaN1),
            ("(0,inf,p1)", 0f, float.PositiveInfinity, FPayload1),
            ("(inf,0,p1)", float.PositiveInfinity, 0f, FPayload1),
            ("(0,inf,s1)", 0f, float.PositiveInfinity, FSNaN1),
            ("(0,inf,1)", 0f, float.PositiveInfinity, 1f),
        ];
        foreach (var (label, a, b, c) in fcases)
        {
            float x = Op(a), y = Op(b), z = Op(c);
            var m = MathF.FusedMultiplyAdd(x, y, z);
            var f = float.FusedMultiplyAdd(x, y, z);
            var g = GenericFma(x, y, z);
            var v128 = Vector128.FusedMultiplyAdd(OpV(Vector128.Create(x)), OpV(Vector128.Create(y)), OpV(Vector128.Create(z)));
            var vec = Vector.FusedMultiplyAdd(new Vector<float>(x), new Vector<float>(y), new Vector<float>(z));
            Console.WriteLine($"f {label,-10} {H(m)} {H(f)} {H(g)} {H(v128.GetElement(0))} {H(v128.GetElement(3))} {H(vec[0])}");
        }

        // Partial constants (must not simplify 1 * y + z to y + z, nor lose z's NaN on 0 * inf + z)
        Console.WriteLine("partial " + H(Math.FusedMultiplyAdd(1.0, Op(PosNaN), Op(NegNaN)))
            + " " + H(Math.FusedMultiplyAdd(1.0, Op(PosNaN), Op(Payload1)))
            + " " + H(Math.FusedMultiplyAdd(Op(PosNaN), 1.0, Op(NegNaN)))
            + " " + H(Math.FusedMultiplyAdd(0.0, Op(double.PositiveInfinity), Op(Payload1)))
            + " " + H(Vector128.FusedMultiplyAdd(Vector128.Create(1.0), OpV(Vector128.Create(PosNaN)), OpV(Vector128.Create(NegNaN))).GetElement(0)));

        // Folded constants
        Console.WriteLine("const " + H(Math.FusedMultiplyAdd(BitConverter.Int64BitsToDouble(0x7ff8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000)), 1.0))
            + " " + H(Math.FusedMultiplyAdd(1.0, BitConverter.Int64BitsToDouble(0x7ff8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000))))
            + " " + H(Math.FusedMultiplyAdd(BitConverter.Int64BitsToDouble(0x7ff8000000000000), 1.0, BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000))))
            + " " + H(MathF.FusedMultiplyAdd(BitConverter.Int32BitsToSingle(0x7fc00000), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000)), 1f))
            + " " + H(MathF.FusedMultiplyAdd(1f, BitConverter.Int32BitsToSingle(0x7fc00000), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000)))));

        // Accumulator loop & permuted argument order (prevents vfmadd231/132 commutation at -O2 on x64)
        Console.WriteLine("order " + H(Acc([PosNaN], [NegNaN], 1.0))
            + " " + H(Acc([PosNaN], [Payload1], Payload2))
            + " " + H(Swapped(Op(1.0), Op(NegNaN), Op(PosNaN)))
            + " " + H(Swapped(Op(Payload2), Op(Payload1), Op(PosNaN)))
            + " " + H(SwappedV(OpV(Vector128.Create(1.0)), OpV(Vector128.Create(NegNaN)), OpV(Vector128.Create(PosNaN))).GetElement(0)));

        // Delegates
        Func<double, double, double, double> fd = double.FusedMultiplyAdd;
        Func<float, float, float, float> ff = float.FusedMultiplyAdd;
        Func<Vector128<double>, Vector128<double>, Vector128<double>, Vector128<double>> fv = Vector128.FusedMultiplyAdd;
        Console.WriteLine("delegates " + H(fd(Op(PosNaN), Op(NegNaN), Op(1.0)))
            + " " + H(fd(Op(1.0), Op(PosNaN), Op(NegNaN)))
            + " " + H(ff(Op(FPosNaN), Op(FNegNaN), Op(1f)))
            + " " + H(fv(OpV(Vector128.Create(PosNaN)), OpV(Vector128.Create(NegNaN)), OpV(Vector128.Create(1.0))).GetElement(0)));

        // Finite single-rounding check (unfused a * b + c would round to 0)
        var fv128 = Vector128.FusedMultiplyAdd(
            OpV(Vector128.Create(1.0 + 1e-16, 1.0 + 2e-16)),
            OpV(Vector128.Create(1.0 - 1e-16, 1.0 - 2e-16)),
            OpV(Vector128.Create(-1.0, -1.0)));
        Console.WriteLine("fused " + H(Math.FusedMultiplyAdd(Op(1.0 + 1e-16), Op(1.0 - 1e-16), Op(-1.0)))
            + " " + H(MathF.FusedMultiplyAdd(Op(1f + 1e-7f), Op(1f - 1e-7f), Op(-1f)))
            + " " + H(fv128.GetElement(0)) + " " + H(fv128.GetElement(1)));
    }
}
