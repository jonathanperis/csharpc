// The *WhereAllBitsSet members of Vector128 and Vector: a lane counts only when every bit of it is set (bits, not values: -0.0 and NaN lanes too),
// for comparison masks and for any other vector (#577).
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static T Id<T>(T value) => value;

    static void P<T>(string name, Vector128<T> v) => Console.WriteLine($"{name}: {Vector128.CountWhereAllBitsSet(v)} {Vector128.IndexOfWhereAllBitsSet(v)} {Vector128.LastIndexOfWhereAllBitsSet(v)} "
        + $"{Vector128.AnyWhereAllBitsSet(v)} {Vector128.AllWhereAllBitsSet(v)} {Vector128.NoneWhereAllBitsSet(v)}");

    static void N<T>(string name, Vector<T> v) => Console.WriteLine($"{name}: {Vector.CountWhereAllBitsSet(v)} {Vector.IndexOfWhereAllBitsSet(v)} {Vector.LastIndexOfWhereAllBitsSet(v)} "
        + $"{Vector.AnyWhereAllBitsSet(v)} {Vector.AllWhereAllBitsSet(v)} {Vector.NoneWhereAllBitsSet(v)}");

    // the same vector's bytes as every element type
    static void All(string name, Vector128<byte> v)
    {
        v = Id(v);
        P(name + " byte", v); P(name + " sbyte", v.AsSByte()); P(name + " ushort", v.AsUInt16()); P(name + " short", v.AsInt16());
        P(name + " uint", v.AsUInt32()); P(name + " int", v.AsInt32()); P(name + " ulong", v.AsUInt64()); P(name + " long", v.AsInt64());
        P(name + " float", v.AsSingle()); P(name + " double", v.AsDouble());
        if (IntPtr.Size == 8) P(name + " nint", v.AsNInt()); else P(name + " nint", v.AsInt64()); // (two lanes on every target)
        var n = Unsafe.BitCast<Vector128<byte>, Vector<byte>>(v);
        N(name + " Vector byte", n); N(name + " Vector short", n.As<byte, short>()); N(name + " Vector int", n.As<byte, int>());
        N(name + " Vector long", n.As<byte, long>()); N(name + " Vector float", n.As<byte, float>()); N(name + " Vector double", n.As<byte, double>());
    }

    static void Main()
    {
        All("ones", Vector128<byte>.AllBitsSet);
        All("zero", Vector128<byte>.Zero);
        All("sign bits", Vector128.Create((byte)0x80));
        All("minus two", Vector128.Create(-2, -3, -4, -5).AsByte());
        All("mixed", Vector128.Create(-1, -2, int.MinValue, 5).AsByte());
        All("last", Vector128.Create(0, 0, 0, -1).AsByte());
        All("low half", Vector128.Create(-1L, 0x7FFFFFFFFFFFFFFF).AsByte());
        All("negative zero", Vector128.Create(-0.0).AsByte());
        All("NaN", Vector128.Create(double.NaN, 1.0).AsByte());
        All("float NaN", Vector128.Create(float.NaN, -0f, float.NegativeInfinity, 1f).AsByte());
        All("sequence", Vector128.Create((byte)0, 255, 254, 255, 255, 127, 128, 255, 255, 255, 255, 255, 1, 2, 255, 255));
        var a = Id(Vector128.Create(1, 2, 3, 4));
        P("mask ==", Vector128.Equals(a, Vector128.Create(1, 9, 3, 9)));
        P("mask >", Vector128.GreaterThan(a, Vector128.Create(2)));
        P("mask float", Vector128.LessThan(Id(Vector128.Create(1f, float.NaN, 3f, 4f)), Vector128.Create(3.5f)));
        P("mask |", Vector128.Equals(a, Vector128.Create(1)) | Vector128.Equals(a, Vector128.Create(4)));
        P("shifted", a << 31);
        Console.WriteLine(Vector128.AnyWhereAllBitsSet(Vector128.Create(-2, -3, int.MinValue, 0))); // constants
    }
}
