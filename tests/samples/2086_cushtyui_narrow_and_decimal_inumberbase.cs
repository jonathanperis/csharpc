#:property AllowUnsafeBlocks=true
// Regression sample for CushtyUI Gallery gaps: Vector128/Vector256.NarrowWithSaturation,
// generic INumberBase<decimal> classification predicates, and ComInterfaceMarshaller<T> null paths.
using System;
using System.Numerics;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Intrinsics;

static unsafe class Program
{
    static string CheckDecimal<T>(T value) where T : INumberBase<T> =>
        $"fin={T.IsFinite(value)},nan={T.IsNaN(value)},inf={T.IsInfinity(value)},pinf={T.IsPositiveInfinity(value)},ninf={T.IsNegativeInfinity(value)},norm={T.IsNormal(value)},sub={T.IsSubnormal(value)},real={T.IsRealNumber(value)},imag={T.IsImaginaryNumber(value)},cplx={T.IsComplexNumber(value)}";

    static void Main()
    {
        var i32a = Vector128.Create(int.MinValue, -32769, -32768, 0);
        var i32b = Vector128.Create(32767, 32768, int.MaxValue, -1);
        Console.WriteLine($"i32->i16: {Vector128.NarrowWithSaturation(i32a, i32b)}");

        var i16a = Vector128.Create(short.MinValue, (short)-129, (short)-128, (short)0, (short)127, (short)128, short.MaxValue, (short)-1);
        var i16b = Vector128.Create((short)-200, (short)200, (short)1, (short)2, (short)3, (short)4, (short)-5, (short)6);
        Console.WriteLine($"i16->i8: {Vector128.NarrowWithSaturation(i16a, i16b)}");

        var i64a = Vector128.Create(long.MinValue, (long)int.MinValue - 1);
        var i64b = Vector128.Create((long)int.MaxValue + 1, long.MaxValue);
        Console.WriteLine($"i64->i32: {Vector128.NarrowWithSaturation(i64a, i64b)}");

        var u32a = Vector128.Create(0u, 65535u, 65536u, uint.MaxValue);
        var u32b = Vector128.Create(1u, 70000u, 100u, 0u);
        Console.WriteLine($"u32->u16: {Vector128.NarrowWithSaturation(u32a, u32b)}");

        var u16a = Vector128.Create((ushort)0, (ushort)255, (ushort)256, ushort.MaxValue, (ushort)1, (ushort)2, (ushort)300, (ushort)42);
        var u16b = Vector128.Create((ushort)5, (ushort)6, (ushort)7, (ushort)8, (ushort)999, (ushort)0, (ushort)255, (ushort)256);
        Console.WriteLine($"u16->u8: {Vector128.NarrowWithSaturation(u16a, u16b)}");

        var u64a = Vector128.Create(0ul, (ulong)uint.MaxValue);
        var u64b = Vector128.Create((ulong)uint.MaxValue + 1, ulong.MaxValue);
        Console.WriteLine($"u64->u32: {Vector128.NarrowWithSaturation(u64a, u64b)}");

        var f64a = Vector128.Create(1.5, 1e300);
        var f64b = Vector128.Create(-1e300, double.NaN);
        var f32 = Vector128.NarrowWithSaturation(f64a, f64b);
        Console.WriteLine($"f64->f32: {f32[0]}, {f32[1]}, {f32[2]}, {float.IsNaN(f32[3])}");

        var v256a = Vector256.Create(int.MinValue, -32769, -32768, 0, 1, 32767, 32768, int.MaxValue);
        var v256b = Vector256.Create(-1, -40000, 40000, 10, 20, -32768, 32767, 0);
        Console.WriteLine($"v256 i32->i16: {Vector256.NarrowWithSaturation(v256a, v256b)}");

        foreach (decimal d in new[] { 0m, -0m, 1.5m, -1.5m, decimal.MaxValue, decimal.MinValue })
            Console.WriteLine($"dec({d}): {CheckDecimal(d)}");

        Console.WriteLine($"comNullUnm={(nint)ComInterfaceMarshaller<object>.ConvertToUnmanaged(null!) == 0}");
        Console.WriteLine($"comNullMan={ComInterfaceMarshaller<object>.ConvertToManaged(null) is null}");
        ComInterfaceMarshaller<object>.Free(null);
        Console.WriteLine("comNullFree=ok");
    }
}
