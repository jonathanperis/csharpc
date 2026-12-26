using System;
using System.Runtime.CompilerServices;

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static decimal Div(decimal a, decimal b) => a / b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static decimal Mul(decimal a, decimal b) => a * b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static decimal Rem(decimal a, decimal b) => a % b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static decimal Rnd(decimal a, int decimals, MidpointRounding mode) => Math.Round(a, decimals, mode);

    static void Show(string label, decimal d)
    {
        int[] bits = decimal.GetBits(d);
        int scale = (bits[3] >> 16) & 0xFF;
        bool neg = bits[3] < 0;
        Console.WriteLine($"{label}: str={d} scale={scale} neg={neg} bits={bits[0]},{bits[1]},{bits[2]}");
    }

    static void ShowThrow(string label, Func<decimal> op)
    {
        try
        {
            Show(label, op());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: threw {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        // Exact terminating divisions and trailing zero stripping across chunk boundaries.
        Show("1/4", Div(1m, 4m));
        Show("1.000/4", Div(1.000m, 4m));
        Show("1.0/4", Div(1.0m, 4m));
        Show("1.00/8", Div(1.00m, 8m));
        Show("1.00000/8", Div(1.00000m, 8m));
        Show("10/2", Div(10m, 2m));
        Show("1/4000", Div(1m, 4000m));
        Show("1.0/2.00", Div(1.0m, 2.00m));
        Show("0.0000/1.00", Div(0.0000m, 1.00m));
        Show("0.00/-2.0", Div(0.00m, -2.0m));
        Show("-0.00/2", Div(-0.00m, 2m));
        Show("1/1024", Div(1m, 1024m));
        Show("1/1048576", Div(1m, 1048576m));

        // Non-terminating divisions and round-half-to-even ties.
        Show("1/3", Div(1m, 3m));
        Show("2/3", Div(2m, 3m));
        Show("100/3", Div(100m, 3m));
        Show("1/7", Div(1m, 7m));
        Show("1e-28/3", Div(new decimal(1, 0, 0, false, 28), 3m));
        Show("-1e-28/3", Div(new decimal(1, 0, 0, true, 28), 3m));
        Show("1/2e28", Div(1m, new decimal(2000000000, 0, 0, false, 0) * 10000000000m));
        Show("3/2e28", Div(3m, new decimal(2000000000, 0, 0, false, 0) * 10000000000m));
        Show("5e-28/10", Div(new decimal(5, 0, 0, false, 28), 10m));
        Show("15e-28/10", Div(new decimal(15, 0, 0, false, 28), 10m));
        Show("6e-28/10", Div(new decimal(6, 0, 0, false, 28), 10m));
        Show("25e-28/10", Div(new decimal(25, 0, 0, false, 28), 10m));

        // SmallDenMax boundary (18446744073 vs 18446744074) and 96-bit divisors.
        Show("1/18446744073", Div(1m, 18446744073m));
        Show("1/18446744074", Div(1m, 18446744074m));
        Show("max/big", Div(decimal.MaxValue, new decimal(-2, -1, -1, false, 0)));
        Show("(max-1)/max", Div(new decimal(-2, -1, -1, false, 0), decimal.MaxValue));
        Show("101e-28/10", Div(new decimal(101, 0, 0, false, 28), 10m));
        Show("100e-28/10", Div(new decimal(100, 0, 0, false, 28), 10m));
        Show("99e-28/10", Div(new decimal(99, 0, 0, false, 28), 10m));
        decimal d10 = 7922816251426433759354395033m;
        decimal n10p = 79228162514264337593543950331m;
        decimal n10m = 79228162514264337593543950329m;
        Show("(10d+1)e-3/d", Div(new decimal(decimal.GetBits(n10p)[0], decimal.GetBits(n10p)[1], decimal.GetBits(n10p)[2], false, 3), d10));
        Show("(10d-1)e-3/d", Div(new decimal(decimal.GetBits(n10m)[0], decimal.GetBits(n10m)[1], decimal.GetBits(n10m)[2], false, 3), d10));
        Show("max/max", Div(decimal.MaxValue, decimal.MaxValue));
        Show("1/1e-28", Div(1m, new decimal(1, 0, 0, false, 28)));
        Show("max/1e-28s28", Div(decimal.MaxValue, new decimal(1, 0, 0, false, 28) * 10000000000000000000000000000m));
        Show("1/0.9999..9", Div(1m, 0.9999999999999999999999999999m));

        // Negative scale shifts and carry across 2^96.
        Show("carry_s1", Div(new decimal(-1, -1, -1, false, 1), 0.9999999999999999999999999999m));
        Show("exact_2_96_s1", Div(new decimal(-1, -1, -1, false, 1), 1m));
        ShowThrow("div_carry_s0", () => Div(decimal.MaxValue, 0.9999999999999999999999999999m));
        ShowThrow("div_neg_scale_ovf", () => Div(10m, new decimal(1, 0, 0, false, 28)));
        ShowThrow("div_by_zero", () => Div(1m, 0m));

        // 96x96 multiplies: exact, scaled Fit192, sticky-bit no-double-rounding, carry across 2^96, overflow, underflow.
        decimal u32hi = new decimal(0, 0, 1, false, 0);
        Show("hi1*2", Mul(u32hi, 2m));
        Show("hi1*0.5", Mul(u32hi, 0.5m));
        Show("max_s28*10s1", Mul(new decimal(-1, -1, -1, false, 28), 1.0m));
        Show("max_m1_s28*10s1", Mul(new decimal(-2, -1, -1, false, 28), 1.0m));
        Show("sticky_4999", Mul(new decimal(unchecked((int)0x2A05F1FF), 1, 0, false, 28), new decimal(1, 0, 0, false, 10))); // 4,999,999,999
        Show("sticky_5000", Mul(new decimal(unchecked((int)0x2A05F200), 1, 0, false, 28), new decimal(1, 0, 0, false, 10))); // 5,000,000,000
        Show("sticky_5001", Mul(new decimal(unchecked((int)0x2A05F201), 1, 0, false, 28), new decimal(1, 0, 0, false, 10))); // 5,000,000,001
        Show("sticky_15000", Mul(new decimal(unchecked((int)0x7E11D600), 3, 0, false, 28), new decimal(1, 0, 0, false, 10))); // 15,000,000,000
        Show("mul_max_s28*max_s28", Mul(new decimal(-1, -1, -1, false, 28), new decimal(-1, -1, -1, false, 28)));
        Show("mul_carry_2_96", Mul(new decimal(-1, -1, -1, false, 10), new decimal(1000000000, 0, 0, false, 9)));
        ShowThrow("mul_ovf", () => Mul(decimal.MaxValue, 2m));
        ShowThrow("mul_ovf_hi", () => Mul(u32hi, u32hi));
        Show("mul_lo_underflow", Mul(new decimal(1, 0, 0, true, 28), new decimal(1, 0, 0, false, 19)));
        Show("mul_lo_underflow2", Mul(new decimal(1, 0, 0, true, 28), new decimal(1, 0, 0, false, 20)));
        Show("mul_96_zero", Mul(u32hi, new decimal(0, 0, 0, true, 10)));

        // Large-limb Knuth-D Remainder and Round across all MidpointRounding modes.
        Show("rem_max_tiny", Rem(decimal.MaxValue, new decimal(1, 0, 0, false, 28)));
        Show("rem_big_1", Rem(100000000000000000000m, 0.0000000000000000000000000003m));
        Show("rem_big_2", Rem(new decimal(-1, -1, -1, false, 0), new decimal(123456789, 987654321, 1, false, 28)));
        Show("rem_big_3", Rem(new decimal(-1, -1, -1, true, 2), new decimal(-1, 0, 1, false, 27)));
        Show("rem_eq_scale", Rem(10.0m, 2.500m));
        Show("rem_lt", Rem(1.50m, 2.5m));
        ShowThrow("rem_zero", () => Rem(1m, 0m));

        decimal rval = 12345.678950000000000000000000m;
        decimal rnval = -12345.678950000000000000000000m;
        Show("rnd_even", Rnd(rval, 4, MidpointRounding.ToEven));
        Show("rnd_away", Rnd(rval, 4, MidpointRounding.AwayFromZero));
        Show("rnd_zero", Rnd(rval, 4, MidpointRounding.ToZero));
        Show("rnd_ninf", Rnd(rval, 4, MidpointRounding.ToNegativeInfinity));
        Show("rnd_pinf", Rnd(rval, 4, MidpointRounding.ToPositiveInfinity));
        Show("rnd_n_even", Rnd(rnval, 4, MidpointRounding.ToEven));
        Show("rnd_n_away", Rnd(rnval, 4, MidpointRounding.AwayFromZero));
        Show("rnd_n_ninf", Rnd(rnval, 4, MidpointRounding.ToNegativeInfinity));
        Show("rnd_n_pinf", Rnd(rnval, 4, MidpointRounding.ToPositiveInfinity));
    }
}
