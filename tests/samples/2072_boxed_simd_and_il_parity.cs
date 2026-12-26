// Boxed SIMD vectors (Vector128<T>, Vector256<T>) support method tables, typeof, type tests,
// unaligned payload boxing/unboxing, ToString, Equals, and GetHashCode consistency (source and IL).
using System;
using System.Runtime.Intrinsics;

static class Program
{
    static void CheckBox<T>(string label, T a, T b, T diff) where T : struct
    {
        object oa = a;
        object ob = b;
        object od = diff;
        Console.WriteLine($"{label}: type={oa.GetType() == typeof(T)} is={oa is T} notOther={!(oa is string)} eq={oa.Equals(ob)} neq={oa.Equals(od)} hashEq={oa.GetHashCode() == ob.GetHashCode()} str={oa}");
        T ua = (T)oa;
        T? nu = (T?)oa;
        T? nnull = (T?)(object)null;
        Console.WriteLine($"{label}: unbox={ua.Equals(a)} nullHas={nu.HasValue} nullVal={nu.Value.Equals(a)} nullNone={!nnull.HasValue}");
    }

    static void Main()
    {
        CheckBox("v128i", Vector128.Create(1, 2, 3, 4), Vector128.Create(1, 2, 3, 4), Vector128.Create(1, 2, 3, 5));
        CheckBox("v256f", Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f), Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f), Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 9f));
        CheckBox("v256d", Vector256.Create(1.5, 2.5, 3.5, 4.5), Vector256.Create(1.5, 2.5, 3.5, 4.5), Vector256.Create(1.5, 2.5, 3.5, 5.5));
        CheckBox("v256nan", Vector256.Create(float.NaN, 0f, 1f, 2f, 3f, 4f, 5f, 6f), Vector256.Create(float.NaN, -0f, 1f, 2f, 3f, 4f, 5f, 6f), Vector256.Create(0f, 0f, 1f, 2f, 3f, 4f, 5f, 6f));
        object o = Vector256.Create(10, 20, 30, 40, 50, 60, 70, 80);
        Console.WriteLine($"interp={o}");
        Console.WriteLine($"genericInterp={Format(Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8))}");
        Console.WriteLine($"isV256={o is Vector256<int>} isV128={o is Vector128<int>} isVT={o is ValueType}");
    }

    static string Format<T>(T value) => $"{value}";
}
