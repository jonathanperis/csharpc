// Regression test for ReturnCarrier / IrBuilder.Recast on x86-64 when returning LLVM array
// aggregates with more than two floating-point leaves (InlineArrayN<float/double>, #866).
using System;
using System.Globalization;
using System.Runtime.CompilerServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// Runtime bits so signaling NaNs are not constant-folded before the call (#551, #619).
var sNaN32a = BitConverter.Int32BitsToSingle(int.Parse("2141266757")); // 0x7FA12345
var sNaN32b = BitConverter.Int32BitsToSingle(int.Parse("2141537057")); // 0x7FA54321
var sNaN64 = BitConverter.Int64BitsToDouble(long.Parse("9218868437227479877")); // 0x7FF0000000012345

var f4 = MakeFloat4(1.5f, -0.0f, float.PositiveInfinity, sNaN32a);
Console.WriteLine(FormatFloat4(f4));

var f4b = ForwardFloat4(f4);
Console.WriteLine(FormatFloat4(f4b));

var d3 = MakeDouble3(2.25, -0.0, sNaN64);
Console.WriteLine(FormatDouble3(d3));

var pairs = MakePairs(1.25f, 2.5f, -3.75f, sNaN32b);
ref var p0 = ref Unsafe.As<InlineArray2<FloatPair>, FloatPair>(ref pairs);
ref var p1 = ref Unsafe.Add(ref p0, 1);
Console.WriteLine($"{p0.X} {p0.Y} {p1.X} 0x{BitConverter.SingleToInt32Bits(p1.Y):X8}");

[MethodImpl(MethodImplOptions.NoInlining)]
static InlineArray4<float> MakeFloat4(float a, float b, float c, float d)
{
    InlineArray4<float> arr = default;
    ref var e0 = ref Unsafe.As<InlineArray4<float>, float>(ref arr);
    e0 = a;
    Unsafe.Add(ref e0, 1) = b;
    Unsafe.Add(ref e0, 2) = c;
    Unsafe.Add(ref e0, 3) = d;
    return arr;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static InlineArray4<float> ForwardFloat4(InlineArray4<float> input)
{
    ref var e0 = ref Unsafe.As<InlineArray4<float>, float>(ref input);
    var tmp = MakeFloat4(Unsafe.Add(ref e0, 3), Unsafe.Add(ref e0, 2), Unsafe.Add(ref e0, 1), e0);
    return tmp;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static InlineArray3<double> MakeDouble3(double a, double b, double c)
{
    InlineArray3<double> arr = default;
    ref var e0 = ref Unsafe.As<InlineArray3<double>, double>(ref arr);
    e0 = a;
    Unsafe.Add(ref e0, 1) = b;
    Unsafe.Add(ref e0, 2) = c;
    return arr;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static InlineArray2<FloatPair> MakePairs(float a, float b, float c, float d)
{
    InlineArray2<FloatPair> arr = default;
    ref var e0 = ref Unsafe.As<InlineArray2<FloatPair>, FloatPair>(ref arr);
    e0 = new FloatPair(a, b);
    Unsafe.Add(ref e0, 1) = new FloatPair(c, d);
    return arr;
}

static string FormatFloat4(InlineArray4<float> a)
{
    ref var e0 = ref Unsafe.As<InlineArray4<float>, float>(ref a);
    return $"0x{BitConverter.SingleToInt32Bits(e0):X8} 0x{BitConverter.SingleToInt32Bits(Unsafe.Add(ref e0, 1)):X8} 0x{BitConverter.SingleToInt32Bits(Unsafe.Add(ref e0, 2)):X8} 0x{BitConverter.SingleToInt32Bits(Unsafe.Add(ref e0, 3)):X8}";
}

static string FormatDouble3(InlineArray3<double> a)
{
    ref var e0 = ref Unsafe.As<InlineArray3<double>, double>(ref a);
    return $"0x{BitConverter.DoubleToInt64Bits(e0):X16} 0x{BitConverter.DoubleToInt64Bits(Unsafe.Add(ref e0, 1)):X16} 0x{BitConverter.DoubleToInt64Bits(Unsafe.Add(ref e0, 2)):X16}";
}

readonly struct FloatPair(float x, float y)
{
    public readonly float X = x;
    public readonly float Y = y;
}
