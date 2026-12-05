// White space in Guid parsing: the "X" format (and Guid.Parse) strips white space anywhere through CoreLib's
// MemoryExtensions.IndexOfAnyWhiteSpace, which csharpc scans eight characters at a time. Every white-space character
// .NET knows, characters next to them that are not white space, at every position across the 8-character blocks.
using System;

static class Program
{
    static void Main()
    {
        var g = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
        string x = g.ToString("X");
        int[] white = [0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x20, 0x85, 0xA0, 0x1680, 0x2000, 0x2005, 0x200A, 0x2028, 0x2029, 0x202F, 0x205F, 0x3000];
        int[] notWhite = [0x08, 0x0E, 0x1F, 0x21, 0x84, 0x86, 0x9F, 0xA1, 0x167F, 0x1681, 0x180E, 0x200B, 0x2030, 0x3001, 0xFEFF, 0xFFFF];
        long hash = 0;
        int accepted = 0, rejected = 0;
        foreach (var set in new[] { white, notWhite })
            foreach (int code in set)
                for (int at = 0; at <= x.Length; at++)
                {
                    string s = x.Insert(at, ((char)code).ToString());
                    bool ok = Guid.TryParseExact(s, "X", out var parsed);
                    bool loose = Guid.TryParse(s, out var parsedLoose);
                    if (ok) accepted++; else rejected++;
                    if (ok && parsed != g) Console.WriteLine($"wrong value for U+{code:X4} at {at}");
                    hash = hash * 31 + (ok ? 1 : 2) + (loose ? 4 : 8) + (loose && parsedLoose == g ? 16 : 0) + at;
                }
        Console.WriteLine($"X with one inserted character: {accepted} accepted, {rejected} rejected, hash {hash}");

        // Runs of white space longer than a block, and white space only at the end of a long input.
        string spread = string.Join((char)0x3000 + "\t", x.ToCharArray());
        Console.WriteLine($"spread: {Guid.TryParseExact(spread, "X", out var s1) && s1 == g}");
        Console.WriteLine($"trailing: {Guid.TryParseExact(x + new string(' ', 20), "X", out var s2) && s2 == g}");
        Console.WriteLine($"leading: {Guid.TryParse(new string((char)0xA0, 17) + g.ToString("D"), out var s3) && s3 == g}");
        Console.WriteLine($"no white space, D: {Guid.TryParse(g.ToString("D") + "x", out _)}");
    }
}
