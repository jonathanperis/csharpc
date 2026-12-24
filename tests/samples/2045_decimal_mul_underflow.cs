using System;
using System.Runtime.CompilerServices;

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static decimal Mul(decimal a, decimal b) => a * b;

    static void Show(string label, decimal d)
    {
        int[] bits = decimal.GetBits(d);
        int scale = (bits[3] >> 16) & 0xFF;
        bool neg = bits[3] < 0;
        Console.WriteLine($"{label}: str={d} scale={scale} neg={neg} bits={bits[0]},{bits[1]},{bits[2]}");
    }

    static void Main()
    {
        decimal tiny = new decimal(1, 0, 0, false, 28);
        decimal negTiny = new decimal(1, 0, 0, true, 28);

        Show("1e-28 * 1e-28", Mul(tiny, tiny));
        Show("-1e-28 * 1e-28", Mul(negTiny, tiny));
        Show("1e-28 * 1e-19", Mul(tiny, new decimal(1, 0, 0, false, 19)));
        Show("1e-28 * 1e-20", Mul(tiny, new decimal(1, 0, 0, false, 20)));
        Show("-1e-28 * 1e-19", Mul(negTiny, new decimal(1, 0, 0, false, 19)));
        Show("-1e-28 * 1e-20", Mul(negTiny, new decimal(1, 0, 0, false, 20)));

        Show("maxu32e-28 * maxu32e-20", Mul(new decimal(-1, 0, 0, false, 28), new decimal(-1, 0, 0, false, 20)));
        Show("mid1e-28 * 1e-20", Mul(new decimal(0, 1, 0, false, 28), new decimal(1, 0, 0, false, 20)));
        Show("hi1lo1e-28 * 1e-28", Mul(new decimal(1, 0, 1, false, 28), tiny));

        Show("4e-28 * 0.1", Mul(new decimal(4, 0, 0, false, 28), 0.1m));
        Show("5e-28 * 0.1", Mul(new decimal(5, 0, 0, false, 28), 0.1m));
        Show("6e-28 * 0.1", Mul(new decimal(6, 0, 0, false, 28), 0.1m));
        Show("-4e-28 * 0.1", Mul(new decimal(4, 0, 0, true, 28), 0.1m));

        Show("lo1e-10 * 0e-10", Mul(new decimal(1, 0, 0, false, 10), new decimal(0, 0, 0, false, 10)));
        Show("lo1e-10 * -0e-10", Mul(new decimal(1, 0, 0, false, 10), new decimal(0, 0, 0, true, 10)));
        Show("lo1e-28 * 0e-19", Mul(tiny, new decimal(0, 0, 0, false, 19)));
        Show("lo1e-28 * -0e-19", Mul(tiny, new decimal(0, 0, 0, true, 19)));
        Show("lo1e-28 * 0e-20", Mul(tiny, new decimal(0, 0, 0, false, 20)));
        Show("lo1e-28 * -0e-20", Mul(tiny, new decimal(0, 0, 0, true, 20)));

        Show("mid1e-10 * 0e-10", Mul(new decimal(0, 1, 0, false, 10), new decimal(0, 0, 0, false, 10)));
        Show("mid1e-10 * -0e-10", Mul(new decimal(0, 1, 0, false, 10), new decimal(0, 0, 0, true, 10)));
        Show("hi1e-10 * 0e-10", Mul(new decimal(0, 0, 1, false, 10), new decimal(0, 0, 0, false, 10)));
        Show("0.00 * -0.00", Mul(0.00m, -0.00m));
        Show("0e-28 * 0e-28", Mul(new decimal(0, 0, 0, false, 28), new decimal(0, 0, 0, false, 28)));
    }
}
