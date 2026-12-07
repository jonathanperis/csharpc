// #625: Math.Log, Math.Log2, double.Log, double.Log2 (and MathF/float equivalents) of a negative
// number return the target C runtime's NaN (negative default NaN on x64, positive on arm64), matching
// NativeAOT. Only hex bit patterns and booleans are printed so output is culture-independent.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static double Op(double x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static float Op(float x) => x;
    static string H(double x) => BitConverter.DoubleToInt64Bits(x).ToString("x16");
    static string H(float x) => BitConverter.SingleToInt32Bits(x).ToString("x8");

    [MethodImpl(MethodImplOptions.NoInlining)] static T GenLog<T>(T x) where T : ILogarithmicFunctions<T> => T.Log(x);
    [MethodImpl(MethodImplOptions.NoInlining)] static T GenLog2<T>(T x) where T : ILogarithmicFunctions<T> => T.Log2(x);

    static readonly double PosNaN = BitConverter.Int64BitsToDouble(0x7ff8000000000000L);
    static readonly double NegNaN = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000UL));
    static readonly double PayloadNaN = BitConverter.Int64BitsToDouble(0x7ff8000000000123L);
    static readonly double NegPayloadNaN = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000123UL));

    static readonly float FPos = BitConverter.Int32BitsToSingle(0x7fc00000);
    static readonly float FNeg = BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000));
    static readonly float FPayload = BitConverter.Int32BitsToSingle(0x7fc00123);

    static void Main()
    {
        // Issue #625 core reproduction
        double l2 = Math.Log(Op(-2.0));
        double l2b = Math.Log2(Op(-2.0));
        double l1 = Math.Log(Op(-1.0));
        Console.WriteLine($"{H(l2)} {H(l2b)} {H(l1)} {double.IsNegative(l2)} {double.IsNegative(l2b)} {H(Math.CopySign(1.0, l2))}");

        // Runtime negative, zero, -Inf, positive, and NaN inputs across Math / double / generic math
        double[] ds = { -2.0, -1.0, -0.5, -double.Epsilon, -0.0, 0.0, 1.0, double.NegativeInfinity, PosNaN, NegNaN, PayloadNaN, NegPayloadNaN };
        string[] dnames = { "-2", "-1", "-0.5", "-eps", "-0", "0", "1", "-Inf", "+NaN", "-NaN", "+Pay", "-Pay" };
        for (int i = 0; i < ds.Length; i++)
        {
            double x = Op(ds[i]);
            Console.WriteLine($"d[{dnames[i],-4}] Log={H(Math.Log(x))} Log2={H(Math.Log2(x))} dLog={H(double.Log(x))} dLog2={H(double.Log2(x))} gLog={H(GenLog(x))} gLog2={H(GenLog2(x))}");
        }

        // Compile-time constant inputs (checked at both -O0 and -O2)
        Console.WriteLine($"const {H(Math.Log(-2.0))} {H(Math.Log2(-2.0))} {H(Math.Log(-1.0))} {H(Math.Log2(-1.0))} {H(Math.Log(double.NegativeInfinity))} {H(Math.Log2(double.NegativeInfinity))}");

        // Math.Log(a, newBase) and LogP1 / Log2P1 (delegate to Math.Log / Math.Log2)
        Console.WriteLine($"base {H(Math.Log(Op(-2.0), Op(2.0)))} {H(Math.Log(Op(2.0), Op(-2.0)))} {H(Math.Log(Op(-1.0), Op(2.0)))} {H(Math.Log(Op(double.NegativeInfinity), Op(2.0)))} {H(Math.Log(Op(2.0), Op(1.0)))} {H(Math.Log(Op(PayloadNaN), Op(2.0)))}");
        Console.WriteLine($"logp1 {H(double.LogP1(Op(-2.0)))} {H(double.Log2P1(Op(-2.0)))}");

        // Single-precision MathF / float / generic math
        float[] fs = { -2.0f, -1.0f, -0.0f, 0.0f, 1.0f, float.NegativeInfinity, FPos, FNeg, FPayload };
        string[] fnames = { "-2", "-1", "-0", "0", "1", "-Inf", "+NaN", "-NaN", "+Pay" };
        for (int i = 0; i < fs.Length; i++)
        {
            float x = Op(fs[i]);
            Console.WriteLine($"f[{fnames[i],-4}] Log={H(MathF.Log(x))} Log2={H(MathF.Log2(x))} fLog={H(float.Log(x))} fLog2={H(float.Log2(x))} gLog={H(GenLog(x))} gLog2={H(GenLog2(x))}");
        }
        Console.WriteLine($"fconst {H(MathF.Log(-2.0f))} {H(MathF.Log2(-2.0f))} {H(MathF.Log(Op(-2.0f), Op(2.0f)))} {H(float.LogP1(Op(-2.0f)))} {H(float.Log2P1(Op(-2.0f)))}");
    }
}
