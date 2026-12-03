// System.Numerics.Vector's non-generic comparisons of float and double lanes (which return int and long lanes), shifts of floating-point lanes,
// ShuffleNative with indices outside the vector (the platform's instruction), and the lane accessors' exceptions (#577).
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

    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine(name + ": " + f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
    }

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

        var bytes = Id(Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16));
        var indices = Id(Vector128.Create((byte)0, 15, 16, 17, 31, 32, 127, 128, 255, 1, 2, 3, 64, 129, 100, 200));
        Console.WriteLine(H(Vector128.Shuffle(bytes, indices)) + " " + H(Vector128.ShuffleNative(bytes, indices)));
        Console.WriteLine(H(Vector128.Shuffle(bytes.AsInt16(), indices.AsInt16())) + " " + H(Vector128.ShuffleNative(bytes.AsInt16(), indices.AsInt16())));
        Console.WriteLine(H(Vector128.Shuffle(bytes.AsInt32(), Id(Vector128.Create(3, 4, -1, 258)))) + " " + H(Vector128.ShuffleNative(bytes.AsInt32(), Id(Vector128.Create(3, 4, -1, 258)))));
        Console.WriteLine(H(Vector128.Shuffle(bytes.AsSingle(), Id(Vector128.Create(5, 0, 7, 100)))) + " " + H(Vector128.ShuffleNative(bytes.AsSingle(), Id(Vector128.Create(5, 0, 7, 100)))));
        Console.WriteLine(H(Vector128.Shuffle(bytes.AsInt64(), Id(Vector128.Create(1L, 2)))) + " " + H(Vector128.ShuffleNative(bytes.AsInt64(), Id(Vector128.Create(3L, 2)))));
        Console.WriteLine(H(Vector128.Shuffle(bytes.AsDouble(), Id(Vector128.Create(-1L, 0)))) + " " + H(Vector128.ShuffleNative(bytes.AsDouble(), Id(Vector128.Create(5L, 16)))));

        Try("Vector.WithElement", () => Vector.WithElement(Id(Vector<int>.One), Id(99), 1)[0]);
        Try("Vector.GetElement", () => Vector.GetElement(Id(Vector<int>.One), Id(-1)));
        Try("Vector4 GetElement", () => Vector.GetElement(Id(Vector4.One), Id(4)));
        Try("Vector4 WithElement", () => Vector.WithElement(Id(Vector4.One), Id(-1), 2f).X);
        Try("Vector3 GetElement", () => Vector.GetElement(Id(Vector3.One), Id(3)));
        Try("Vector2 WithElement", () => Vector.WithElement(Id(Vector2.One), Id(2), 2f).X);
        Try("Vector128 GetElement", () => Vector128.GetElement(Id(Vector128<int>.One), Id(4)));
        Try("Vector128 WithElement", () => Vector128.WithElement(Id(Vector128<int>.One), Id(4), 4).GetElement(0));
    }
}
