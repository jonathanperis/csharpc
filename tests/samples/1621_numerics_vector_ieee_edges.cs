// Vector2/3/4 from CoreLib's IL (#451): IEEE 754 edge cases through the Vector128 lowering: NaN propagation and signed zero in Min/Max
// (IEEE minimum/maximum since .NET 9), MinNumber/MaxNumber, the magnitude family, Clamp with NaN bounds, Abs/CopySign of -0 and NaN,
// Normalize of a zero vector, Equals (NaN equal to itself) against ==, the rounding members, fused multiply-adds (Lerp, FusedMultiplyAdd,
// MultiplyAddEstimate: inputs whose product is not exact, so a separate multiply and add would differ in the last bit), dot products in
// .NET's pairwise order, and ToString of NaN, infinities and -0 with formats and a culture.
using System;
using System.Globalization;
using System.Numerics;

static class Program
{
    static string Bits(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    static string B(Vector2 v) => $"{Bits(v.X)} {Bits(v.Y)}";
    static string B(Vector3 v) => $"{Bits(v.X)} {Bits(v.Y)} {Bits(v.Z)}";
    static string B(Vector4 v) => $"{Bits(v.X)} {Bits(v.Y)} {Bits(v.Z)} {Bits(v.W)}";
    // A NaN an operation produces (0/0, inf - inf) has the hardware's default sign: negative on x64, positive on arm64.
    static string N(float f) => float.IsNaN(f) ? "NaN" : Bits(f);
    static string N(Vector2 v) => $"{N(v.X)} {N(v.Y)}";
    static string N(Vector3 v) => $"{N(v.X)} {N(v.Y)} {N(v.Z)}";
    static string N(Vector4 v) => $"{N(v.X)} {N(v.Y)} {N(v.Z)} {N(v.W)}";

    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        float nan = float.NaN, inf = float.PositiveInfinity;
        var x = new Vector4(nan, -0f, 0f, 1.5f);
        var y = new Vector4(2f, 0f, -0f, nan);
        Console.WriteLine("min " + B(Vector4.Min(x, y)) + " / " + B(Vector4.Min(y, x)));
        Console.WriteLine("max " + B(Vector4.Max(x, y)) + " / " + B(Vector4.Max(y, x)));
        Console.WriteLine("minnumber " + B(Vector4.MinNumber(x, y)) + " / " + B(Vector4.MinNumber(y, x)));
        Console.WriteLine("maxnumber " + B(Vector4.MaxNumber(x, y)) + " / " + B(Vector4.MaxNumber(y, x)));
        var m1 = new Vector4(-3f, 2f, nan, -0f);
        var m2 = new Vector4(3f, -2f, 1f, 0f);
        Console.WriteLine("minmag " + B(Vector4.MinMagnitude(m1, m2)) + " / " + B(Vector4.MinMagnitude(m2, m1)));
        Console.WriteLine("maxmag " + B(Vector4.MaxMagnitude(m1, m2)) + " / " + B(Vector4.MaxMagnitude(m2, m1)));
        Console.WriteLine("minmagnumber " + B(Vector4.MinMagnitudeNumber(m1, m2)) + " / " + B(Vector4.MinMagnitudeNumber(m2, m1)));
        Console.WriteLine("maxmagnumber " + B(Vector4.MaxMagnitudeNumber(m1, m2)) + " / " + B(Vector4.MaxMagnitudeNumber(m2, m1)));
        Console.WriteLine("clamp " + B(Vector4.Clamp(new Vector4(5, -5, nan, 0.5f), new Vector4(0, nan, -1, 1), new Vector4(4, 1, 1, 0))));
        Console.WriteLine("clamp2 " + B(Vector2.Clamp(new Vector2(-0f, 0f), new Vector2(0f, -0f), new Vector2(0f, -0f))));
        Console.WriteLine("abs " + B(Vector4.Abs(new Vector4(-0f, -nan, -inf, -1.25f))) + " copysign " + B(Vector4.CopySign(new Vector4(1, -2, nan, 0), new Vector4(-0f, 0f, -1, -nan))));
        Console.WriteLine("normalize0 " + N(Vector3.Normalize(Vector3.Zero)) + " " + N(Vector2.Normalize(new Vector2(inf, 1))));
        Console.WriteLine("sqrt " + N(Vector4.SquareRoot(new Vector4(-1, -0f, inf, 2))));
        Console.WriteLine("round " + B(Vector4.Round(new Vector4(0.5f, 1.5f, -2.5f, -0.4f))) + " trunc " + B(Vector4.Truncate(new Vector4(-0.5f, 1.9f, -2.5f, 8388609.5f))));
        var nanV = new Vector3(nan, 1, 2);
        Console.WriteLine("equals " + nanV.Equals(nanV) + " " + (nanV == nanV) + " " + (nanV != nanV) + " " + new Vector2(0f, 1).Equals(new Vector2(-0f, 1)) + " " + (new Vector2(0f, 1) == new Vector2(-0f, 1)));
        Console.WriteLine("hash " + (new Vector4(0f, 1, 2, 3).GetHashCode() == new Vector4(0f, 1, 2, 3).GetHashCode()));

        // fused multiply-adds: 0.1f * 0.7f is inexact, so fma and mul+add round differently for these inputs
        var a = new Vector4(0.1f, 1f + 1f / 4096, 0.3f, 1.7f);
        var b = new Vector4(0.7f, 1f - 1f / 4096, 0.9f, 2.3f);
        var c = new Vector4(-0.07f, -1f, 0.11f, -3.9f);
        Console.WriteLine("fma " + B(Vector4.FusedMultiplyAdd(a, b, c)) + " mae " + B(Vector4.MultiplyAddEstimate(a, b, c)));
        Console.WriteLine("fma2 " + B(Vector2.FusedMultiplyAdd(new Vector2(0.1f, 0.3f), new Vector2(0.7f, 0.9f), new Vector2(-0.07f, 0.11f))) + " fma3 " + B(Vector3.MultiplyAddEstimate(new Vector3(0.1f, 0.3f, 1.7f), new Vector3(0.7f, 0.9f, 2.3f), new Vector3(-0.07f, 0.11f, -3.9f))));
        Console.WriteLine("lerp " + B(Vector4.Lerp(a, b, 0.37f)) + " " + B(Vector2.Lerp(new Vector2(0.1f, 0.7f), new Vector2(0.3f, 1.3f), 0.37f)) + " " + B(Vector3.Lerp(new Vector3(0.1f, 0.7f, -2.2f), new Vector3(0.3f, 1.3f, 5.1f), new Vector3(0.37f, 0.61f, 1.5f))));
        Console.WriteLine("dot " + Bits(Vector4.Dot(a, b)) + " " + Bits(Vector3.Dot(new Vector3(1e8f, 1, -1e8f), new Vector3(1, 1, 1))) + " " + Bits(Vector4.Dot(new Vector4(1e8f, 1, -1e8f, 1), Vector4.One)) + " " + Bits(Vector2.Dot(new Vector2(-0f, -0f), new Vector2(1, 1))));
        Console.WriteLine("length " + Bits(a.Length()) + " " + Bits(new Vector3(0.1f, 0.2f, 0.3f).Length()) + " " + Bits(Vector2.Distance(new Vector2(0.1f, 0.2f), new Vector2(0.7f, -0.3f))) + " " + Bits(Vector3.DistanceSquared(new Vector3(0.1f, 0.2f, 0.3f), new Vector3(0.7f, -0.3f, 1.1f))));
        Console.WriteLine("normalize " + B(Vector3.Normalize(new Vector3(0.1f, 0.2f, 0.3f))) + " " + B(Vector4.Normalize(a)) + " " + B(Vector2.Normalize(new Vector2(0.1f, 0.2f))));
        Console.WriteLine("divide " + N(new Vector3(1, 2, 3) / 0f) + " " + N(new Vector2(0, -0f) / 0f) + " " + N(new Vector4(1, 2, 3, 4) / new Vector4(3, -0f, 7, inf)));

        // ToString of the special values, with formats and a culture whose group separator is ';'
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberGroupSeparator = ";";
        comma.NumberFormat.NaNSymbol = "nan!";
        var special = new Vector4(nan, -inf, -0f, 1234.5f);
        Console.WriteLine(special.ToString() + " " + special.ToString("F1") + " " + special.ToString("G", comma) + " " + special.ToString("N2", comma) + " " + new Vector2(-0f, inf).ToString("E2", comma));
        Console.WriteLine(new Vector3(float.Epsilon, float.MaxValue, float.MinValue).ToString() + " " + new Vector3(1e-7f, 1e7f, 123456789f).ToString("R", comma));
    }
}
