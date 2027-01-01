// Regression coverage for Decimal/DateTime/DateOnly audit fixes (BCL-22, BCL-23, BCL-24, BCL-56).
#nullable disable
using System;

class Program
{
    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine($"{name}: {f()}"); }
        catch (Exception e)
        {
            string param = e is ArgumentException ae && ae.ParamName != null ? $" param={ae.ParamName}" : "";
            Console.WriteLine($"{name}: {e.GetType().Name}: {e.Message}{param}");
        }
    }

    static decimal OneAtScale(int s)
    {
        UInt128 v = 1;
        for (int k = 0; k < s; k++) v *= 10;
        return new decimal((int)(ulong)v, (int)((ulong)v >> 32), (int)(uint)(v >> 64), false, (byte)s);
    }

    static void Main()
    {
        // BCL-22: decimal remainder matches DecCalc.VarDecMod / VarDecModFull / Div128By96
        decimal max = decimal.MaxValue;
        decimal min = decimal.MinValue;
        decimal s28 = OneAtScale(28);
        decimal s19 = OneAtScale(19);
        decimal s20 = OneAtScale(20);
        decimal maxS1 = new decimal(-1, -1, -1, false, 1);
        decimal boundary = 79228162478786061331878671701m;

        Try("max%1s28", () => max % s28);
        Try("min%1s28", () => min % s28);
        Try("max%-1s28", () => max % -s28);
        Try("max%0.1", () => max % 0.1m);
        Try("max%1s19", () => max % s19);
        Try("max%1s20", () => max % s20);
        Try("max%2s28", () => max % (s28 * 2m));
        Try("max%3s28", () => max % (s28 * 3m));
        Try("max%4s28", () => max % (s28 * 4m));
        Try("max%5s28", () => max % (s28 * 5m));
        Try("max%8s28", () => max % (s28 * 8m));
        Try("max%10s28", () => max % (s28 * 10m));
        Try("maxS1%1s28", () => maxS1 % s28);
        Try("boundary%1s28", () => boundary % s28);
        Try("boundary+1%1s28", () => (boundary + 1m) % s28);
        Try("1e28%1s28", () => 10000000000000000000000000000m % s28);

        // BCL-23: decimal.Round validates MidpointRounding
        Try("round99", () => decimal.Round(1.5m, 0, (MidpointRounding)99));
        Try("round5", () => decimal.Round(1.5m, 0, (MidpointRounding)5));
        Try("round-1", () => decimal.Round(1.5m, 0, (MidpointRounding)(-1)));
        Try("round99_s0", () => decimal.Round(1m, 0, (MidpointRounding)99));
        Console.WriteLine($"roundValid: {decimal.Round(2.5m, 0, MidpointRounding.ToEven)} {decimal.Round(2.5m, 0, MidpointRounding.AwayFromZero)} {decimal.Round(-2.5m, 0, MidpointRounding.ToNegativeInfinity)} {decimal.Round(-2.5m, 0, MidpointRounding.ToPositiveInfinity)} {decimal.Round(-2.5m, 0, MidpointRounding.ToZero)}");

        // BCL-24: DateTime.AddUnits NaN and integer maxUnitCount bounds
        Console.WriteLine($"dtNaN0: {DateTime.MinValue.AddDays(double.NaN).Ticks}");
        Console.WriteLine($"dtNaN1: {DateTime.MinValue.AddDays(1).AddDays(double.NaN).Ticks}");
        Console.WriteLine($"dtNaNh: {DateTime.MinValue.AddDays(1).AddHours(double.NaN).Ticks}");
        Try("dt+Inf", () => DateTime.MinValue.AddDays(double.PositiveInfinity).Ticks);
        Try("dt-Inf", () => DateTime.MinValue.AddDays(double.NegativeInfinity).Ticks);
        Try("dtNearMax", () => DateTime.MinValue.AddDays(3652058.99999998).Ticks);
        Console.WriteLine($"dtMaxInt: {DateTime.MinValue.AddDays(3652058.0).Ticks}");
        Try("dtMaxSec", () => DateTime.MinValue.AddSeconds(315537897599.5).Ticks);
        Try("dtNeg", () => DateTime.MinValue.AddDays(-0.0000001).Ticks);
        Console.WriteLine($"dtMsOk: {DateTime.MinValue.AddMilliseconds(315537897599999.0).Ticks}");
        Try("dtMsOver", () => DateTime.MinValue.AddMilliseconds(315537897599999.5).Ticks);

        // BCL-56: DateOnly.AddDays out-of-range message
        Try("doMax", () => DateOnly.MaxValue.AddDays(1));
        Try("doMin", () => DateOnly.MinValue.AddDays(-1));
    }
}
