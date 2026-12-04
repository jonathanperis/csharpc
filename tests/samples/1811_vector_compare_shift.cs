// System.Numerics.Vector's non-generic comparisons of float and double lanes, which return int and long lanes (#584), and shifts of
// floating-point lanes, which shift the lane's bits.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static T Id<T>(T value) => value;

    static string H<T>(Vector128<T> v)
    {
        var b = v.AsByte();
        var s = "";
        for (int i = 0; i < 16; i++) s += b.GetElement(i).ToString("x2");
        return s;
    }

    static string H<T>(Vector<T> v) => H(Unsafe.BitCast<Vector<T>, Vector128<T>>(v));

    static void Main()
    {
        var d = Id(Unsafe.BitCast<Vector128<double>, Vector<double>>(Vector128.Create(0.0, double.NaN)));
        var e = Id(Unsafe.BitCast<Vector128<double>, Vector<double>>(Vector128.Create(-0.0, double.NaN)));
        var g = Id(Unsafe.BitCast<Vector128<double>, Vector<double>>(Vector128.Create(-1.5, 2.5)));
        var f = Id(Unsafe.BitCast<Vector128<float>, Vector<float>>(Vector128.Create(-0f, float.NaN, -3f, 4f)));
        var h = Id(Unsafe.BitCast<Vector128<float>, Vector<float>>(Vector128.Create(0f, float.NaN, -2f, float.PositiveInfinity)));
        foreach (var (x, y) in new[] { (d, e), (d, g), (g, d), (g, g) })
            Console.WriteLine(H(Vector.Equals(x, y)) + " " + H(Vector.LessThan(x, y)) + " " + H(Vector.LessThanOrEqual(x, y)) + " " + H(Vector.GreaterThan(x, y)) + " " + H(Vector.GreaterThanOrEqual(x, y)));
        foreach (var (x, y) in new[] { (f, h), (h, f), (f, f) })
            Console.WriteLine(H(Vector.Equals(x, y)) + " " + H(Vector.LessThan(x, y)) + " " + H(Vector.LessThanOrEqual(x, y)) + " " + H(Vector.GreaterThan(x, y)) + " " + H(Vector.GreaterThanOrEqual(x, y)));
        Console.WriteLine(H(Vector.LessThan(Id(new Vector<int>(-1)), new Vector<int>(1))) + " " + H(Vector.GreaterThan(Id(new Vector<long>(-1)), new Vector<long>(1))));

        var fv = Id(Vector128.Create(-2.5f, 0.5f, 3e9f, -0f));
        var dv = Id(Vector128.Create(-1e19, 1.5));
        foreach (var n in new[] { 0, 1, 13, 31, 33, 63, 64, -1 })
            Console.WriteLine(n + ": " + H(fv << n) + " " + H(fv >> n) + " " + H(fv >>> n) + " " + H(dv << n) + " " + H(dv >> n) + " " + H(dv >>> n));
    }
}
