using System;
using System.Runtime.Intrinsics;

// #538: arithmetic on a signaling NaN gives it quieted (quiet bit set, sign and payload kept), also when the operation is folded
// at compile time. Here both operands are computed from bit patterns, as CoreLib's Half-to-float conversion computes its
// subtrahend: at -O2 every operation folds, x - 0, x * 1, x / 1 and -0 - x included, and LLVM's identities (x - 0 -> x,
// -0 - x -> -x) would hand the signaling NaN back unquieted or with its sign flipped.
static class Program
{
    static string D(double d) => BitConverter.DoubleToInt64Bits(d).ToString("X16");
    static string V(Vector128<double> v) => D(v.GetElement(0)) + "," + D(v.GetElement(1));

    static double Sub(double a, double b) => a - b;
    static double Add(double a, double b) => a + b;
    static double Mul(double a, double b) => a * b;
    static double Div(double a, double b) => a / b;

    static void Main()
    {
        long signaling = 0x7FF4000000000123, negativeSignaling = unchecked((long)0xFFF4000000000456UL);
        long zeroBits = 0, negativeZeroBits = long.MinValue, oneBits = BitConverter.DoubleToInt64Bits(1d);
        double s = BitConverter.Int64BitsToDouble(signaling), ns = BitConverter.Int64BitsToDouble(negativeSignaling);
        double zero = BitConverter.Int64BitsToDouble(zeroBits), negativeZero = BitConverter.Int64BitsToDouble(negativeZeroBits);
        double one = BitConverter.Int64BitsToDouble(oneBits);
        Console.WriteLine($"sub {D(Sub(s, zero))} {D(Sub(ns, zero))} {D(Sub(negativeZero, s))} {D(Sub(zero, ns))}");
        Console.WriteLine($"add {D(Add(s, negativeZero))} {D(Add(negativeZero, ns))} {D(Add(s, one))}");
        Console.WriteLine($"mul {D(Mul(s, one))} {D(Mul(one, ns))} {D(Mul(s, -one))} {D(Mul(ns, 2d))}");
        Console.WriteLine($"div {D(Div(s, one))} {D(Div(ns, -one))} {D(Div(one, s))}");
        Console.WriteLine($"two {D(Sub(s, ns))} {D(Mul(ns, s))}");

        var vs = Vector128.Create(s, ns);
        var vzero = Vector128.Create(zero);
        var vone = Vector128.Create(one);
        Console.WriteLine($"vec {V(vs - vzero)} {V(vs * vone)} {V(vs / vone)}");
    }
}
