// VectorMath-backed math on Vector2/3/4, Vector128<float/double>, Quaternion.CreateFromYawPitchRoll,
// and Matrix4x4.CreateFromYawPitchRoll served from CoreLib IL (#654): trig, exp, log, hypot, degree/radian
// conversions, Round(..., MidpointRounding), and IEEE 754 edge cases (NaN, signed zero, infinities, subnormals).
using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.Intrinsics;

static class Program
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string Bits(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8", Inv);
    static string Bits(double d) => BitConverter.DoubleToInt64Bits(d).ToString("X16", Inv);
    static string N(float f) => float.IsNaN(f) ? "NaN" : Bits(f);
    static string N(double d) => double.IsNaN(d) ? "NaN" : Bits(d);
    static string N(Vector2 v) => $"{N(v.X)} {N(v.Y)}";
    static string N(Vector3 v) => $"{N(v.X)} {N(v.Y)} {N(v.Z)}";
    static string N(Vector4 v) => $"{N(v.X)} {N(v.Y)} {N(v.Z)} {N(v.W)}";
    static string N(Vector128<float> v) => $"{N(v[0])} {N(v[1])} {N(v[2])} {N(v[3])}";
    static string N(Vector128<double> v) => $"{N(v[0])} {N(v[1])}";
    static string N(Vector64<float> v) => $"{N(Vector64.GetElement(v, 0))} {N(Vector64.GetElement(v, 1))}";
    static string N(Vector64<double> v) => N(Vector64.GetElement(v, 0));

    static string F(float f) => float.IsNaN(f) ? "NaN" : f.ToString("G5", Inv);
    static string F(double d) => double.IsNaN(d) ? "NaN" : d.ToString("G12", Inv);
    static string E(double d) => double.IsNaN(d) ? "NaN" : d.ToString("E11", Inv);
    static string E(Vector128<double> v) => $"{E(v[0])} {E(v[1])}";
    static string F(Vector2 v) => $"{F(v.X)} {F(v.Y)}";
    static string F(Vector3 v) => $"{F(v.X)} {F(v.Y)} {F(v.Z)}";
    static string F(Vector4 v) => $"{F(v.X)} {F(v.Y)} {F(v.Z)} {F(v.W)}";
    static string F(Vector128<float> v) => $"{F(v[0])} {F(v[1])} {F(v[2])} {F(v[3])}";
    static string F(Vector128<double> v) => $"{F(v[0])} {F(v[1])}";
    static string F(Quaternion q) => $"[{F(q.X)} {F(q.Y)} {F(q.Z)} {F(q.W)}]";
    static string F(Matrix4x4 m) => $"[{F(m.M11)} {F(m.M12)} {F(m.M13)} {F(m.M14)} | {F(m.M21)} {F(m.M22)} {F(m.M23)} {F(m.M24)} | {F(m.M31)} {F(m.M32)} {F(m.M33)} {F(m.M34)} | {F(m.M41)} {F(m.M42)} {F(m.M43)} {F(m.M44)}]";

    static void Main()
    {
        CultureInfo.CurrentCulture = Inv;

        float nan = float.NaN, pinf = float.PositiveInfinity, ninf = float.NegativeInfinity;
        double dnan = double.NaN, dpinf = double.PositiveInfinity, dninf = double.NegativeInfinity;

        // ---- Sin / Cos / SinCos (small Taylor path, SinCosReduce path, large ScalarFallback path, edge values)
        var t2 = new Vector2(0.5f, -1.25f);
        var t3 = new Vector3(1e-7f, 0.75f, 12.5f);
        var t4 = new Vector4(-0.001f, 0.5f, 20.0f, 1e6f);
        Console.WriteLine("sin " + F(Vector2.Sin(t2)) + " | " + F(Vector3.Sin(t3)) + " | " + F(Vector4.Sin(t4)));
        Console.WriteLine("cos " + F(Vector2.Cos(t2)) + " | " + F(Vector3.Cos(t3)) + " | " + F(Vector4.Cos(t4)));
        var (s2, c2) = Vector2.SinCos(t2);
        var (s3, c3) = Vector3.SinCos(t3);
        var (s4, c4) = Vector4.SinCos(t4);
        Console.WriteLine("sincos2 " + F(s2) + " / " + F(c2));
        Console.WriteLine("sincos3 " + F(s3) + " / " + F(c3));
        Console.WriteLine("sincos4 " + F(s4) + " / " + F(c4));

        var trigEdge4 = new Vector4(0f, -0f, pinf, nan);
        var trigEdge2 = new Vector2(-float.Epsilon, ninf);
        var (es4, ec4) = Vector4.SinCos(trigEdge4);
        Console.WriteLine("trig-edge " + N(Vector4.Sin(trigEdge4)) + " | " + N(Vector4.Cos(trigEdge4)) + " | " + N(es4) + " / " + N(ec4));
        Console.WriteLine("trig-edge2 " + N(Vector2.Sin(trigEdge2)) + " | " + F(Vector2.Cos(trigEdge2)) + " | " + N(Vector3.Sin(new Vector3(0f, -0f, float.Epsilon))));

        // ---- Exp
        var exp2 = new Vector2(0.5f, -1.5f);
        var exp3 = new Vector3(0f, -0f, 2.25f);
        var exp4 = new Vector4(-10.5f, 1.0f, 100f, -150f);
        Console.WriteLine("exp " + F(Vector2.Exp(exp2)) + " | " + F(Vector3.Exp(exp3)) + " | " + F(Vector4.Exp(exp4)));
        var expEdge = new Vector4(pinf, ninf, nan, -150f);
        Console.WriteLine("exp-edge " + N(Vector4.Exp(expEdge)) + " | " + F(Vector3.Exp(new Vector3(float.Epsilon, -float.Epsilon, 10f))));

        // ---- Log / Log2
        var log2v = new Vector2(0.5f, 2.7182818f);
        var log3v = new Vector3(1.0f, 1.5f, 100.0f);
        var log4v = new Vector4(0.25f, 1.0f, 2.0f, 16.0f);
        Console.WriteLine("log " + F(Vector2.Log(log2v)) + " | " + F(Vector3.Log(log3v)) + " | " + F(Vector4.Log(log4v)));
        Console.WriteLine("log2 " + F(Vector2.Log2(log2v)) + " | " + F(Vector3.Log2(log3v)) + " | " + N(Vector4.Log2(log4v)));
        var logEdge = new Vector4(0f, -0f, -1f, pinf);
        var logEdge3 = new Vector3(ninf, nan, float.Epsilon);
        var le3 = Vector3.Log(logEdge3);
        Console.WriteLine("log-edge " + N(Vector4.Log(logEdge)) + " | " + N(le3.X) + " " + N(le3.Y) + " " + F(le3.Z));
        Console.WriteLine("log2-edge " + N(Vector4.Log2(logEdge)) + " | " + N(Vector3.Log2(logEdge3)));

        // ---- Hypot
        Console.WriteLine("hypot2 " + N(Vector2.Hypot(new Vector2(3f, 0f), new Vector2(4f, -0f))) + " | " + F(Vector2.Hypot(new Vector2(0.5f, -2.5f), new Vector2(1.25f, 3.75f))));
        var h3a = Vector3.Hypot(new Vector3(5f, -0f, 1e30f), new Vector3(12f, 0f, 1e30f));
        var h3b = Vector3.Hypot(new Vector3(1e-30f, float.Epsilon, nan), new Vector3(1e-30f, float.Epsilon, 1f));
        Console.WriteLine("hypot3 " + N(h3a.X) + " " + N(h3a.Y) + " " + F(h3a.Z) + " | " + F(h3b.X) + " " + N(h3b.Y) + " " + N(h3b.Z));
        Console.WriteLine("hypot4 " + N(Vector4.Hypot(new Vector4(pinf, nan, ninf, 8f), new Vector4(nan, ninf, 1f, 15f))));

        // ---- DegreesToRadians / RadiansToDegrees
        var deg2 = new Vector2(0f, -0f);
        var deg3 = new Vector3(90f, 180f, -360f);
        var deg4 = new Vector4(45.5f, pinf, ninf, nan);
        Console.WriteLine("d2r " + N(Vector2.DegreesToRadians(deg2)) + " | " + F(Vector3.DegreesToRadians(deg3)) + " | " + F(Vector4.DegreesToRadians(deg4)));
        Console.WriteLine("r2d " + N(Vector2.RadiansToDegrees(deg2)) + " | " + F(Vector3.RadiansToDegrees(new Vector3(1f, 3.1415927f, -0.5f))) + " | " + F(Vector4.RadiansToDegrees(deg4)));
        Console.WriteLine("deg-edge " + N(Vector4.DegreesToRadians(new Vector4(0f, -0f, pinf, nan))) + " | " + N(Vector4.RadiansToDegrees(new Vector4(0f, -0f, ninf, nan))));

        // ---- Round(..., MidpointRounding)
        var r4 = new Vector4(0.5f, 1.5f, -0.5f, -2.5f);
        var r3 = new Vector3(0.49999997f, -0.49999997f, 8388609.5f);
        var r2 = new Vector2(float.Epsilon, -float.Epsilon);
        var rEdge = new Vector4(0f, -0f, pinf, nan);
        foreach (var mode in new[]
        {
            MidpointRounding.ToEven,
            MidpointRounding.AwayFromZero,
            MidpointRounding.ToZero,
            MidpointRounding.ToNegativeInfinity,
            MidpointRounding.ToPositiveInfinity
        })
        {
            Console.WriteLine($"round-{mode} " + N(Vector4.Round(r4, mode)) + " | " + N(Vector3.Round(r3, mode)) + " | " + N(Vector2.Round(r2, mode)) + " | " + N(Vector4.Round(rEdge, mode)));
        }
        Console.WriteLine("round-default-match " + (Vector4.Round(r4) == Vector4.Round(r4, MidpointRounding.ToEven)) + " " + (Vector3.Round(r3) == Vector3.Round(r3, MidpointRounding.ToEven)) + " " + (Vector2.Round(r2) == Vector2.Round(r2, MidpointRounding.ToEven)));
        try
        {
            _ = Vector3.Round(r3, (MidpointRounding)99);
            Console.WriteLine("round-invalid unexpected");
        }
        catch (Exception e)
        {
            Console.WriteLine("round-invalid " + e.GetType().Name + ": " + e.Message);
        }

        // ---- Quaternion / Matrix4x4 CreateFromYawPitchRoll
        Console.WriteLine("q-ypr0 " + F(Quaternion.CreateFromYawPitchRoll(0f, 0f, 0f)) + " " + F(Quaternion.CreateFromYawPitchRoll(0f, 0f, -0f)));
        Console.WriteLine("q-ypr1 " + F(Quaternion.CreateFromYawPitchRoll(0.5f, -0.3f, 1.1f)) + " " + F(Quaternion.CreateFromYawPitchRoll(-1.2f, 0.8f, -0.4f)));
        Console.WriteLine("q-ypr-nan " + F(Quaternion.CreateFromYawPitchRoll(nan, 0.2f, 0.3f)));
        Console.WriteLine("m-ypr0 " + F(Matrix4x4.CreateFromYawPitchRoll(0f, 0f, 0f)));
        Console.WriteLine("m-ypr1 " + F(Matrix4x4.CreateFromYawPitchRoll(0.5f, -0.3f, 1.1f)));
        Console.WriteLine("m-ypr-nan " + F(Matrix4x4.CreateFromYawPitchRoll(0.1f, nan, 0.3f)));

        // ---- Vector128<float> and Vector128<double>
        var vf = Vector128.Create(0.5f, -1.25f, 2.5f, 1e6f);
        var (vfs, vfc) = Vector128.SinCos(vf);
        Console.WriteLine("v128f-trig " + F(Vector128.Sin(vf)) + " | " + F(Vector128.Cos(vf)) + " | " + F(vfs) + " / " + F(vfc));
        Console.WriteLine("v128f-explog " + F(Vector128.Exp(Vector128.Create(0.5f, -1.5f, 2.0f, 0f))) + " | " + F(Vector128.Log(Vector128.Create(0.5f, 1.5f, 2.7182818f, 16f))) + " | " + F(Vector128.Log2(Vector128.Create(0.5f, 1.5f, 2.0f, 16f))));
        Console.WriteLine("v128f-misc " + F(Vector128.Hypot(Vector128.Create(3f, 0.5f, 5f, -0f), Vector128.Create(4f, 1.25f, 12f, 0f))) + " | " + F(Vector128.DegreesToRadians(Vector128.Create(0f, 90f, 180f, -45f))) + " | " + F(Vector128.RadiansToDegrees(Vector128.Create(0f, 1f, -0.5f, 3.1415927f))));
        Console.WriteLine("v128f-round " + BitConverter.SingleToInt32Bits(Vector128.Round(Vector128.Create(0.5f, 1.5f, -0.5f, -2.5f), MidpointRounding.AwayFromZero)[2]).ToString("X8", Inv));

        var vd1 = Vector128.Create(0.5, -1.25);
        var vd2 = Vector128.Create(12.5, 1e6);
        var (vds, vdc) = Vector128.SinCos(vd1);
        Console.WriteLine("v128d-trig " + F(Vector128.Sin(vd1)) + " | " + F(Vector128.Cos(vd2)) + " | " + F(vds) + " / " + F(vdc));
        Console.WriteLine("v128d-trig-edge " + N(Vector128.Sin(Vector128.Create(0.0, -0.0))) + " | " + N(Vector128.Cos(Vector128.Create(dpinf, dnan))));
        Console.WriteLine("v128d-exp " + F(Vector128.Exp(Vector128.Create(0.75, -1.5))) + " | " + N(Vector128.Exp(Vector128.Create(dpinf, dninf))) + " | " + N(Vector128.Exp(Vector128.Create(1000.0, -1000.0))));
        var vdlogEdge = Vector128.Log(Vector128.Create(double.Epsilon, dninf));
        Console.WriteLine("v128d-log " + F(Vector128.Log(Vector128.Create(2.5, 10.0))) + " | " + F(Vector128.Log2(Vector128.Create(3.0, 0.5))) + " | " + N(Vector128.Log(Vector128.Create(-0.0, -1.0))) + " | " + N(Vector128.Log2(Vector128.Create(dpinf, dnan))) + " | " + F(vdlogEdge[0]) + " " + N(vdlogEdge[1]));
        Console.WriteLine("v128d-hypot " + N(Vector128.Hypot(Vector128.Create(3.0, 0.0), Vector128.Create(4.0, -0.0))) + " | " + E(Vector128.Hypot(Vector128.Create(1e250, 1e-250), Vector128.Create(1e250, 1e-250))) + " | " + N(Vector128.Hypot(Vector128.Create(dpinf, dnan), Vector128.Create(dnan, 1.0))));
        Console.WriteLine("v128d-deg " + N(Vector128.DegreesToRadians(Vector128.Create(0.0, -0.0))) + " | " + F(Vector128.DegreesToRadians(Vector128.Create(45.5, -180.0))) + " | " + N(Vector128.RadiansToDegrees(Vector128.Create(dpinf, dnan))) + " | " + F(Vector128.RadiansToDegrees(Vector128.Create(1.25, -0.5))));
        var vdr = Vector128.Create(0.5, -1.5);
        var vdrEdge = Vector128.Create(double.Epsilon, -double.Epsilon);
        var vdrSpec = Vector128.Create(-0.0, dnan);
        foreach (var mode in new[]
        {
            MidpointRounding.ToEven,
            MidpointRounding.AwayFromZero,
            MidpointRounding.ToZero,
            MidpointRounding.ToNegativeInfinity,
            MidpointRounding.ToPositiveInfinity
        })
        {
            Console.WriteLine($"v128d-round-{mode} " + N(Vector128.Round(vdr, mode)) + " | " + N(Vector128.Round(vdrEdge, mode)) + " | " + N(Vector128.Round(vdrSpec, mode)));
        }

        // ---- Vector128 / Vector64 integer -> floating conversions (Bugbot PR #660 regression coverage)
        int[] convI32 = { -9, 16777219 };
        uint[] convU32 = { 0u, 0x80000001u };
        Console.WriteLine("conv-128d " + N(Vector128.ConvertToDouble(Vector128.Create(-7L, 42L))) + " | " + N(Vector128.ConvertToDouble(Vector128.Create(0UL, (1UL << 55) + 3))));
        Console.WriteLine("conv-128s " + N(Vector128.ConvertToSingle(Vector128.Create(-12, 0, 12345679, int.MaxValue))) + " | " + N(Vector128.ConvertToSingle(Vector128.Create(0u, 7u, 16777217u, uint.MaxValue))));
        Console.WriteLine("conv-64s " + N(Vector64.ConvertToSingle(Vector64.LoadUnsafe(ref convI32[0]))) + " | " + N(Vector64.ConvertToSingle(Vector64.LoadUnsafe(ref convU32[0]))));
        Console.WriteLine("conv-64d " + N(Vector64.ConvertToDouble(Vector64.Create(-99L))) + " | " + N(Vector64.ConvertToDouble(Vector64.Create(1UL << 60))));
    }
}
