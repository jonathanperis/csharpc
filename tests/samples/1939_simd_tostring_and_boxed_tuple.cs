// Regression sample for formatting/equality/hashing of SIMD vectors and boxed ValueTuples containing them.
using System;
using System.Runtime.Intrinsics;

static class Program
{
    static void Main()
    {
        Console.WriteLine(Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 255).ToString());
        Console.WriteLine(Vector128.Create(-1, 0, 42, int.MaxValue).ToString());
        Console.WriteLine(Vector128.Create(1.5f, -0.0f, float.NaN, float.PositiveInfinity).ToString());

        object box = ("a", Vector128.Create((byte)1), Vector128.Create((byte)2));
        Console.WriteLine(box.ToString());
        Console.WriteLine(box.Equals(("a", Vector128.Create((byte)1), Vector128.Create((byte)2))));
        Console.WriteLine(box.Equals(("a", Vector128.Create((byte)1), Vector128.Create((byte)3))));
        Console.WriteLine(box.GetHashCode() == ("a", Vector128.Create((byte)1), Vector128.Create((byte)2)).GetHashCode());

        object fbox = ("f", Vector128.Create(float.NaN, 1.0f, -0.0f, 2.0f));
        Console.WriteLine(fbox.Equals(("f", Vector128.Create(float.NaN, 1.0f, 0.0f, 2.0f))));
        Console.WriteLine(typeof((string, Vector128<byte>, Vector128<byte>)[]).GetElementType()!.IsValueType);
    }
}
