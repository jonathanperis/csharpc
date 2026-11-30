// TimeSpan formatting throughput, the program behind the TimeSpan row of docs/il-first/System.Globalization.md (#447): ToString() and the
// "c"/"g"/"G" standard formats under the invariant culture and a named one (fr-FR: ',' decimal separator), custom formats with quotes and
// escapes, TryFormat into UTF-16 and UTF-8 buffers, and interpolation holes. The checksum depends on the fixed inputs only.
using System;
using System.Globalization;

class Program
{
    static void Main()
    {
        long check = 0;
        var inv = CultureInfo.InvariantCulture;
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        Span<char> chars = stackalloc char[64];
        Span<byte> bytes = stackalloc byte[64];
        string[] customs = [@"hh\:mm\:ss", @"d\.hh\:mm\:ss\.fff", "dd'd 'hh'h 'mm'm'", @"%h\h\ FFFFFFF"];
        for (int i = 0; i < 400_000; i++)
        {
            var t = TimeSpan.FromTicks((long)(i - 200_000) * 1_234_567_891L + i);
            check += t.ToString().Length;
            check += t.ToString("g", inv).Length + t.ToString("G", fr).Length;
            check += t.ToString(customs[i & 3]).Length;
            if (t.TryFormat(chars, out int w, (i & 1) == 0 ? "c" : "g", fr)) check += w;
            if (t.TryFormat(bytes, out int b, customs[(i >> 2) & 3], inv)) check += b;
            check += $"{t} {t:G}".Length;
        }
        Console.WriteLine(check);
    }
}
