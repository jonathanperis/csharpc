using System;
using System.Text;

class Program
{
    static void ShowDate(DateOnly d)
    {
        Span<char> c = stackalloc char[32];
        Span<byte> b = stackalloc byte[32];
        Span<char> s9 = stackalloc char[9];
        Span<byte> b15 = stackalloc byte[15];
        d.TryFormat(c, out int cwO, "O");
        d.TryFormat(b, out int bwO, "o");
        d.TryFormat(c, out int cwR, "R");
        d.TryFormat(b, out int bwR, "r");
        bool okShortO = d.TryFormat(s9, out int wShortO, "O");
        bool okShortR = d.TryFormat(b15, out int wShortR, "R");
        Console.WriteLine($"D {d.ToString("O")} | {d.ToString("r")} | {new string(c.Slice(0, cwO))} | {Encoding.UTF8.GetString(b.Slice(0, bwO))} | {new string(c.Slice(0, cwR))} | {Encoding.UTF8.GetString(b.Slice(0, bwR))} | {okShortO}/{wShortO} {okShortR}/{wShortR}");
    }

    static void ShowTime(TimeOnly t)
    {
        Span<char> c = stackalloc char[32];
        Span<byte> b = stackalloc byte[32];
        Span<char> s15 = stackalloc char[15];
        Span<byte> b7 = stackalloc byte[7];
        t.TryFormat(c, out int cwO, "O");
        t.TryFormat(b, out int bwO, "o");
        t.TryFormat(c, out int cwR, "R");
        t.TryFormat(b, out int bwR, "r");
        bool okShortO = t.TryFormat(s15, out int wShortO, "O");
        bool okShortR = t.TryFormat(b7, out int wShortR, "R");
        Console.WriteLine($"T {t.ToString("O")} | {t.ToString("r")} | {new string(c.Slice(0, cwO))} | {Encoding.UTF8.GetString(b.Slice(0, bwO))} | {new string(c.Slice(0, cwR))} | {Encoding.UTF8.GetString(b.Slice(0, bwR))} | {okShortO}/{wShortO} {okShortR}/{wShortR}");
    }

    static void Main()
    {
        ShowDate(DateOnly.MinValue);
        ShowDate(DateOnly.MaxValue);
        ShowDate(new DateOnly(1600, 2, 29));
        ShowDate(new DateOnly(1900, 3, 1));
        ShowDate(new DateOnly(2000, 2, 29));
        ShowDate(new DateOnly(2024, 12, 31));
        ShowDate(new DateOnly(2026, 12, 25));

        ShowTime(TimeOnly.MinValue);
        ShowTime(TimeOnly.MaxValue);
        ShowTime(new TimeOnly(0, 0, 0, 0, 1));
        ShowTime(new TimeOnly(9, 5, 7, 42, 309));
        ShowTime(new TimeOnly(21, 30, 45, 123, 456));
        ShowTime(new TimeOnly(23, 59, 59, 999, 999));

        try { Console.WriteLine(DateOnly.MinValue.ToString("x")); } catch (FormatException) { Console.WriteLine("D bad fmt"); }
        try { Console.WriteLine(TimeOnly.MinValue.ToString("x")); } catch (FormatException) { Console.WriteLine("T bad fmt"); }
    }
}
