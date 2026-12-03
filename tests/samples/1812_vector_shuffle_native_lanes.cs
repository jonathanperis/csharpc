// ShuffleNative with indices outside the vector, which is the platform's instruction (PSHUFB on x64, TBL on arm64), and the exceptions of the lane
// accessors, whose messages differ by platform too (#585).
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

    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine(name + ": " + f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Main()
    {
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
