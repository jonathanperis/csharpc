// System.Half served from the framework's CoreLib IL (#410): generic math through T, conversions to and from BFloat16,
// Decimal32/64/128 and every primitive (Create*), UTF-16 and UTF-8 parsing and formatting ("R", "G", "E", "F", "N", "P"),
// and the edge values: NaN payloads, signed zero, subnormals, ties to even, overflow to infinity.
using System;
using System.Globalization;
using System.Numerics;
using System.Text;

static class Program
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string Bits(Half h) => "0x" + BitConverter.HalfToUInt16Bits(h).ToString("X4");
    static string Show(Half h) => h.ToString(Inv) + "/" + Bits(h);

    static void Try(string name, Func<string> f)
    {
        try { Console.WriteLine(name + ": " + f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
    }

    // Generic math through T.
    static T Poly<T>(T x) where T : IFloatingPointIeee754<T> => T.FusedMultiplyAdd(x, x, T.One) / (x + T.One + T.One);
    static string Describe<T>(T x) where T : IFloatingPointIeee754<T>, IMinMaxValue<T> =>
        string.Join(" ", T.IsNaN(x), T.IsInfinity(x), T.IsNegative(x), T.IsSubnormal(x), T.IsNormal(x), T.IsInteger(x), T.IsEvenInteger(x),
            T.Abs(x), T.Sign(T.IsNaN(x) ? T.Zero : x), T.Round(x), T.Round(x, MidpointRounding.AwayFromZero), T.Floor(x), T.Ceiling(x), T.Truncate(x),
            T.Sqrt(T.Abs(x)), T.Max(x, T.Zero), T.MinMagnitude(x, T.One), T.CopySign(T.One, x), T.ILogB(x), T.BitDecrement(x), T.BitIncrement(x));
    static TTo Truncating<TFrom, TTo>(TFrom x) where TFrom : INumberBase<TFrom> where TTo : INumberBase<TTo> => TTo.CreateTruncating(x);
    static TTo Saturating<TFrom, TTo>(TFrom x) where TFrom : INumberBase<TFrom> where TTo : INumberBase<TTo> => TTo.CreateSaturating(x);
    static string Checked<TFrom, TTo>(TFrom x) where TFrom : INumberBase<TFrom> where TTo : INumberBase<TTo>
    {
        try { return TTo.CreateChecked(x).ToString(); } catch (Exception e) { return e.GetType().Name; }
    }
    static T Sum<T>(ReadOnlySpan<T> values) where T : INumberBase<T>
    {
        T s = T.Zero;
        foreach (var v in values) s += v;
        return s;
    }

    static readonly Half[] Edges =
    [
        Half.Zero, Half.NegativeZero, Half.One, Half.NegativeOne, Half.Epsilon, -Half.Epsilon, BitConverter.UInt16BitsToHalf(0x03FF),
        BitConverter.UInt16BitsToHalf(0x0400), Half.MaxValue, Half.MinValue, Half.PositiveInfinity, Half.NegativeInfinity, Half.NaN,
        BitConverter.UInt16BitsToHalf(0x7C01), BitConverter.UInt16BitsToHalf(0xFE7F), (Half)0.5, (Half)1.5, (Half)2.5, (Half)(-2.5),
        (Half)3.14159, (Half)65504, (Half)0.1, (Half)1e-5, (Half)2048, (Half)2049, (Half)4095,
    ];

    static void Main()
    {
        Console.WriteLine("-- edges");
        foreach (var h in Edges)
            Console.WriteLine(Show(h) + " | " + Describe(h) + " | " + Poly(h));

        Console.WriteLine("-- formats");
        string[] formats = ["R", "G", "G3", "G5", "E", "E2", "e10", "F2", "F0", "N1", "P0", "0.###", "00.00E+0", "#,##0.0", "R6"];
        foreach (var h in new[] { (Half)1234.5, (Half)0.00012, (Half)(-0.333), Half.MaxValue, Half.Epsilon, Half.NegativeZero, Half.NaN, Half.NegativeInfinity })
        {
            var sb = new StringBuilder();
            foreach (var f in formats) sb.Append(f).Append('=').Append(h.ToString(f, Inv)).Append(' ');
            Console.WriteLine(sb.ToString().TrimEnd());
            Span<byte> utf8 = stackalloc byte[48];
            Span<char> utf16 = stackalloc char[48];
            bool ok8 = h.TryFormat(utf8, out int bytes, "E4", Inv), ok16 = h.TryFormat(utf16, out int chars, "G", Inv);
            Console.WriteLine("  utf8 " + ok8 + " " + Encoding.UTF8.GetString(utf8[..bytes]) + " utf16 " + ok16 + " " + utf16[..chars].ToString()
                + " small " + h.TryFormat(utf8[..2], out int small, "E4", Inv) + " " + small);
        }
        Console.WriteLine($"interp {(Half)1.25} {(Half)(-7):F3} {(Half)1e4,10:E1}|");

        Console.WriteLine("-- parsing");
        string[] texts =
        [
            "0", "-0", "1", "1.5", "65504", "65519.99", "65520", "1e5", "-1e5", "6e-8", "5.96e-8", "2.98e-8", "2.9802322387695312e-8",
            "2.98023223876953125e-8", "2.980232238769531250001e-8", "0.000061035156", "2049", "2051", "2050.9999999999999999999", "  12.5  ",
            "1,234.5", "NaN", "-NaN", "Infinity", "-Infinity", "∞", "abc", "", "1e", "0x10", "1.0000000000000000000000000000000000001",
            "3.140625000000000000000000000000000000000000000000000000000001",
        ];
        foreach (var t in texts)
        {
            bool ok = Half.TryParse(t, NumberStyles.Float | NumberStyles.AllowThousands, Inv, out Half r);
            bool ok8 = Half.TryParse(Encoding.UTF8.GetBytes(t), NumberStyles.Float | NumberStyles.AllowThousands, Inv, out Half r8);
            Console.WriteLine($"'{t}' {ok} {Show(r)} utf8 {ok8} {Show(r8)}");
        }
        Try("Parse abc", () => Show(Half.Parse("abc", Inv)));
        Try("Parse null", () => Show(Half.Parse((string)null!, Inv)));
        Try("Parse hex", () => Show(Half.Parse("3C00", NumberStyles.HexFloat, Inv)));
        Try("Parse utf8", () => Show(Half.Parse("-2.5e-3"u8, Inv)));
        Try("ISpanParsable", () => Show(ParseVia<Half>("42.125")));

        Console.WriteLine("-- round trip");
        int mismatches = 0;
        for (int bits = 0; bits <= 0xFFFF; bits++)
        {
            var h = BitConverter.UInt16BitsToHalf((ushort)bits);
            if (Half.IsNaN(h)) continue;
            var back = Half.Parse(h.ToString("R", Inv), Inv);
            if (BitConverter.HalfToUInt16Bits(back) != bits) mismatches++;
        }
        Console.WriteLine("R mismatches " + mismatches);

        Console.WriteLine("-- conversions with the IEEE types");
        foreach (var h in new[] { (Half)1.5, (Half)(-1234), Half.MaxValue, Half.Epsilon, Half.NegativeZero, Half.NaN, Half.PositiveInfinity, (Half)0.1 })
        {
            Console.WriteLine(Show(h) + " -> bf16 " + Truncating<Half, BFloat16>(h) + " " + Saturating<Half, BFloat16>(h)
                + " d32 " + Truncating<Half, Decimal32>(h) + " d64 " + Saturating<Half, Decimal64>(h) + " d128 " + Checked<Half, Decimal128>(h));
        }
        foreach (var b in new[] { (BFloat16)1.5f, (BFloat16)70000f, (BFloat16)(-1e-6f), (BFloat16)1e30f, BFloat16.NaN, BFloat16.NegativeZero, (BFloat16)3.0078125f })
            Console.WriteLine("bf16 " + b + " -> " + Show(Half.CreateTruncating(b)) + " " + Show(Half.CreateSaturating(b)) + " " + Checked<BFloat16, Half>(b));
        foreach (var d in new[] { Decimal128.Parse("1.5", Inv), Decimal128.Parse("65520", Inv), Decimal128.Parse("-1E+300", Inv), Decimal128.Parse("1E-10", Inv),
                                  Decimal128.Parse("2049", Inv), Decimal128.Parse("2051", Inv), Decimal128.Parse("0.1", Inv), Decimal128.Parse("-0", Inv) })
            Console.WriteLine("d128 " + d + " -> " + Show(Half.CreateTruncating(d)) + " " + Show(Half.CreateSaturating(d)) + " " + Checked<Decimal128, Half>(d));
        foreach (var d in new[] { Decimal32.Parse("3.14159", Inv), Decimal32.Parse("9.999999E+96", Inv), Decimal32.Parse("-6E-8", Inv) })
            Console.WriteLine("d32 " + d + " -> " + Show(Half.CreateSaturating(d)) + " " + Show(Truncating<Decimal32, Half>(d)));
        foreach (var d in new[] { Decimal64.Parse("65504", Inv), Decimal64.Parse("-65536", Inv), Decimal64.Parse("2.98023223876953125E-8", Inv) })
            Console.WriteLine("d64 " + d + " -> " + Show(Half.CreateSaturating(d)) + " " + Show(Truncating<Decimal64, Half>(d)));

        Console.WriteLine("-- conversions with the primitives");
        foreach (var h in new[] { (Half)300.75, (Half)(-300.75), Half.MaxValue, Half.MinValue, Half.NaN, Half.NegativeInfinity, (Half)(-0.5) })
        {
            Console.WriteLine(Show(h) + " byte " + Saturating<Half, byte>(h) + "/" + Truncating<Half, byte>(h) + "/" + Checked<Half, byte>(h)
                + " sbyte " + Saturating<Half, sbyte>(h) + " short " + Saturating<Half, short>(h) + " ushort " + Truncating<Half, ushort>(h)
                + " int " + Saturating<Half, int>(h) + "/" + Checked<Half, int>(h) + " uint " + Saturating<Half, uint>(h) + " long " + Truncating<Half, long>(h)
                + " ulong " + Saturating<Half, ulong>(h) + " i128 " + Saturating<Half, Int128>(h) + " u128 " + Saturating<Half, UInt128>(h)
                + " nint " + Saturating<Half, nint>(h) + " char " + (int)Saturating<Half, char>(h) + " float " + Truncating<Half, float>(h)
                + " double " + Truncating<Half, double>(h) + " decimal " + Saturating<Half, decimal>(h));
        }
        Console.WriteLine(Show(Half.CreateSaturating(int.MaxValue)) + " " + Show(Half.CreateTruncating(-70000L)) + " " + Show(Half.CreateChecked((byte)200))
            + " " + Show(Half.CreateSaturating(Int128.MinValue)) + " " + Show(Half.CreateTruncating(UInt128.MaxValue)) + " " + Show(Half.CreateSaturating(65519.99m))
            + " " + Show(Half.CreateTruncating(2049.0)) + " " + Show(Half.CreateTruncating(2051.0f)) + " " + Show(Half.CreateTruncating((char)65)) + " " + Show(Half.CreateTruncating((nuint)7)));
        foreach (var m in new[] { 2049m, 2051m, -2050.0000000000000000000001m, 65519.99m, 65520m, -65536m, decimal.MaxValue, decimal.MinValue, 0.1m, -0.0m,
                                  1e-28m, 0.0000000596046447753906m, 0.0000000298023223876953125m, 0.0000000298023223876953125001m, 0.00006103515625m,
                                  0.0000610351562499999999m, 0.000060975551605224609375m, 3.14159265358979323846264338m })
            Console.WriteLine("decimal " + m + " -> " + Show((Half)m) + " " + Show(Half.CreateTruncating(m)) + " " + Checked<decimal, Half>(m) + " back " + Checked<Half, decimal>((Half)m));
        Console.WriteLine(Show((Half)65519.999) +" " + Show((Half)65520.0) + " " + Show((Half)5.960464477539063e-8) + " " + Show((Half)2.9802322387695312e-8)
            + " " + Show((Half)2.98023223876953126e-8) + " " + Show((Half)double.NaN) + " " + Show((Half)BitConverter.Int64BitsToDouble(0x7FF0000000000001)));
        Console.WriteLine((float)BitConverter.UInt16BitsToHalf(0x7E01) + " " + BitConverter.SingleToInt32Bits((float)BitConverter.UInt16BitsToHalf(0xFD55)).ToString("X8")
            + " " + BitConverter.DoubleToInt64Bits((double)BitConverter.UInt16BitsToHalf(0x0001)).ToString("X16") + " " + (decimal)(Half)0.1);

        Console.WriteLine("-- arithmetic and comparison");
        Half a = (Half)1000, c = (Half)0.3;
        Console.WriteLine($"{a + c} {a - c} {a * c} {a / c} {a % c} {-a} {++a} {--a} {a * a} {Half.MinValue - Half.MaxValue} {Half.Zero / Half.Zero} {Half.One / Half.NegativeZero}");
        Console.WriteLine(string.Join(" ", Half.NaN == Half.NaN, Half.NaN.Equals(Half.NaN), Half.Zero == Half.NegativeZero, Half.Zero.Equals(Half.NegativeZero),
            Half.NaN.CompareTo(Half.Zero), Half.Zero.CompareTo(Half.NaN), Half.NegativeZero.CompareTo(Half.Zero), Half.NaN < Half.One, Half.NaN >= Half.One,
            Half.Zero.GetHashCode() == Half.NegativeZero.GetHashCode(), Half.NaN.GetHashCode() == BitConverter.UInt16BitsToHalf(0x7C01).GetHashCode()));
        Console.WriteLine(Sum<Half>([(Half)0.1, (Half)0.2, (Half)0.3, (Half)1e4, (Half)(-1e4)]) + " " + Half.Pi + " " + Half.E + " " + Half.Tau + " " + Half.Clamp((Half)7, Half.One, (Half)5)
            + " " + Half.Lerp((Half)1, (Half)3, (Half)0.25) + " " + Half.Hypot((Half)3, (Half)4) + " " + Half.Exp((Half)2) + " " + Half.Log((Half)10) + " " + Half.Sin((Half)1)
            + " " + Half.Pow((Half)2, (Half)10) + " " + Half.Cbrt((Half)27) + " " + Half.ScaleB(Half.One, -24) + " " + Half.ReciprocalEstimate((Half)3) + " " + Half.Atan2((Half)1, (Half)(-1)));
        Try("Clamp bad", () => Half.Clamp(Half.One, (Half)2, Half.One).ToString());
        Try("Sign NaN", () => Half.Sign(Half.NaN).ToString());
        Try("CompareTo object", () => Half.One.CompareTo((object)1.0f).ToString());
        object boxed = (Half)2.5;
        Console.WriteLine(boxed + " " + boxed.GetType().FullName + " " + (boxed is IFloatingPointIeee754<Half>) + " " + ((IFormattable)boxed).ToString("E1", Inv) + " " + boxed.Equals((Half)2.5));
    }

    static T ParseVia<T>(string s) where T : ISpanParsable<T> => T.Parse(s.AsSpan(), Inv);
}
