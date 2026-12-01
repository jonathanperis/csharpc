using System;
using System.Runtime.Intrinsics;

// #538: an invalid operation (0/0, inf-inf, 0*inf, x%0, fma(0, inf, c)) gives the hardware's default NaN, whether it runs or is
// folded at compile time: negative on x64 (FFC00000), negated on Arm64 (7FC00000). Every operand here is a local or an argument
// that the optimizer propagates, so at -O2 the operations fold; at -O0 they run. A NaN operand passes through, quieted, with its
// sign and payload; the program's own NaN bit patterns (float.NaN, -float.NaN, BitConverter) stay as written.
static class Program
{
    static string F(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    static string D(double d) => BitConverter.DoubleToInt64Bits(d).ToString("X16");
    static string V(Vector128<float> v) => F(v.GetElement(0)) + "," + F(v.GetElement(3));
    static string V(Vector128<double> v) => D(v.GetElement(0)) + "," + D(v.GetElement(1));

    static float Div(float a, float b) => a / b;
    static double Sub(double a, double b) => a - b;
    static float Mul(float a, float b) => a * b;

    static void Main()
    {
        float z = 0f, inf = float.PositiveInfinity;
        double dz = 0d, dinf = double.PositiveInfinity;
        Console.WriteLine($"div {F(z / z)} {D(dz / dz)} {F(Div(0f, 0f))} {F(inf / inf)} {D(dinf / -dinf)}");
        Console.WriteLine($"sub {F(inf - inf)} {D(dinf - dinf)} {D(Sub(dinf, dinf))} add {F(inf + -inf)} {D(-dinf + dinf)}");
        Console.WriteLine($"mul {F(z * inf)} {D(dz * -dinf)} {F(Mul(-inf, 0f))}");
        Console.WriteLine($"rem {F(z % z)} {F(1f % z)} {F(inf % 1f)} {D(dz % dz)} {D(dinf % 2d)}");
        Console.WriteLine($"fma {F(MathF.FusedMultiplyAdd(z, inf, 1f))} {D(Math.FusedMultiplyAdd(dinf, dz, 1d))}");
        Console.WriteLine($"conv {D(z / z)} {F((float)(dz / dz))}");

        float nan = z / z;
        Console.WriteLine($"sign {float.IsNegative(nan)} {double.IsNegative(dz / dz)} {F(-nan)} {F(MathF.Abs(nan))} {F(MathF.CopySign(nan, 1f))}");
        Console.WriteLine($"chain {F(nan + 1f)} {F(nan * z)} {F(nan / 2f)} {D((dz / dz) - 1d)}");

        float negated = -float.NaN, payload = BitConverter.Int32BitsToSingle(0x7FC12345);
        double dpayload = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF0000000ABCDEFUL));
        Console.WriteLine($"keep {F(float.NaN)} {F(negated)} {F(payload)} {D(double.NaN)} {D(-double.NaN)} {D(dpayload)}");
        Console.WriteLine($"pass {F(negated + 1f)} {F(payload * 2f)} {F(3f - payload)} {F(float.NaN / inf)} {D(dpayload + dz)} {D(dpayload * dinf)}");

        var vz = Vector128.Create(z);
        var vinf = Vector128.Create(inf);
        var vdz = Vector128.Create(dz);
        Console.WriteLine($"vec {V(vz / vz)} {V(vinf - vinf)} {V(vz * vinf)} {V(vdz / vdz)}");
        Console.WriteLine($"vecpass {V(Vector128.Create(negated) + vz)} {V(Vector128.Create(1f, 2f, 3f, payload) * vinf)}");
    }
}
