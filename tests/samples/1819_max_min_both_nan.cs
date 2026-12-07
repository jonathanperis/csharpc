// Math.Max/Min, MathF.Max/Min, float/double.Max/Min and Vector128/Vector<T>.Max/Min when both operands are NaN (#623): NativeAOT returns
// the first operand's NaN (its sign and payload), on x64 as on arm64. With one NaN the result is NaN, and -0 is below +0.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    static readonly double[] D = [BitConverter.Int64BitsToDouble(0x7ff8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000)),
        BitConverter.Int64BitsToDouble(0x7ff8000000000123), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000456)), 1.5, -0.0, 0.0];
    static readonly float[] F = [BitConverter.Int32BitsToSingle(0x7fc00000), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000)),
        BitConverter.Int32BitsToSingle(0x7fc00123), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00456)), 1.5f, -0f, 0f];

    [MethodImpl(MethodImplOptions.NoInlining)] static double Op(double x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static float Op(float x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static T GenericMax<T>(T x, T y) where T : INumber<T> => T.Max(x, y);
    [MethodImpl(MethodImplOptions.NoInlining)] static T GenericMin<T>(T x, T y) where T : INumber<T> => T.Min(x, y);
    static string H(double x) => BitConverter.DoubleToInt64Bits(x).ToString("x16");
    static string H(float x) => BitConverter.SingleToInt32Bits(x).ToString("x8");

    static void TableD(string name, Func<double, double, double> f)
    {
        var line = name;
        foreach (var x in D) foreach (var y in D) line += " " + H(f(Op(x), Op(y)))[..4];
        Console.WriteLine(line);
    }

    static void TableF(string name, Func<float, float, float> f)
    {
        var line = name;
        foreach (var x in F) foreach (var y in F) line += " " + H(f(Op(x), Op(y)))[..4];
        Console.WriteLine(line);
    }

    static void Main()
    {
        TableD("Math.Max", (x, y) => Math.Max(x, y));
        TableD("Math.Min", (x, y) => Math.Min(x, y));
        TableF("Math.MaxF", (x, y) => Math.Max(x, y));
        TableF("Math.MinF", (x, y) => Math.Min(x, y));
        TableF("MathF.Max", (x, y) => MathF.Max(x, y));
        TableF("MathF.Min", (x, y) => MathF.Min(x, y));
        TableD("double.Max", (x, y) => double.Max(x, y));
        TableD("double.Min", (x, y) => double.Min(x, y));
        TableF("float.Max", (x, y) => float.Max(x, y));
        TableF("float.Min", (x, y) => float.Min(x, y));
        TableD("Generic.MaxD", (x, y) => GenericMax(x, y));
        TableF("Generic.MinF", (x, y) => GenericMin(x, y));
        TableD("V128.MaxD", (x, y) => Vector128.Max(Vector128.Create(x), Vector128.Create(y)).GetElement(1));
        TableD("V128.MinD", (x, y) => Vector128.Min(Vector128.Create(x), Vector128.Create(y)).GetElement(0));
        TableF("V128.MaxF", (x, y) => Vector128.Max(Vector128.Create(x), Vector128.Create(y)).GetElement(3));
        TableF("V128.MinF", (x, y) => Vector128.Min(Vector128.Create(x), Vector128.Create(y)).GetElement(2));
        TableD("Vector.MaxD", (x, y) => Vector.Max(new Vector<double>(x), new Vector<double>(y))[0]);
        TableF("Vector.MinF", (x, y) => Vector.Min(new Vector<float>(x), new Vector<float>(y))[1]);
        TableF("Vector2.Max", (x, y) => Vector2.Max(new Vector2(x, y), new Vector2(y, x)).X);
        // The full bits where the payload decides (runtime, vector clamp, and folded constants).
        Console.WriteLine(H(Math.Max(Op(D[2]), Op(D[3]))) + " " + H(Math.Min(Op(D[3]), Op(D[2]))) + " " + H(MathF.Max(Op(F[2]), Op(F[1])))
            + " " + H(Vector128.Max(Vector128.Create(Op(F[3])), Vector128.Create(Op(F[2]))).GetElement(0))
            + " " + H(Vector128.Clamp(Vector128.Create(Op(D[2])), Vector128.Create(Op(D[3])), Vector128.Create(Op(D[1]))).GetElement(0)));
        double cd1 = BitConverter.Int64BitsToDouble(0x7ff8000000000123), cd2 = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000456));
        float cf1 = BitConverter.Int32BitsToSingle(0x7fc00123), cf2 = BitConverter.Int32BitsToSingle(unchecked((int)0xffc00456));
        Console.WriteLine(H(Math.Max(cd1, cd2)) + " " + H(Math.Min(cd2, cd1)) + " " + H(MathF.Max(cf1, cf2)) + " " + H(MathF.Min(cf2, cf1)));
        // Runtime first NaN with a constant second NaN (#634: InstSimplify must not fold llvm.maximum/minimum to the constant).
        Console.WriteLine(H(Math.Max(Op(D[3]), cd1)) + " " + H(Math.Min(Op(D[2]), cd2)) + " " + H(MathF.Max(Op(F[3]), cf1)) + " " + H(MathF.Min(Op(F[2]), cf2))
            + " " + H(Vector128.Max(Vector128.Create(Op(D[3])), Vector128.Create(cd1)).GetElement(0))
            + " " + H(Vector128.Min(Vector128.Create(Op(F[2])), Vector128.Create(cf2)).GetElement(0)));
    }
}
