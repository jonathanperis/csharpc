// System.Half served from the framework's CoreLib IL (#410): arithmetic, conversions, and UTF-16 / UTF-8 formatting and parsing round
// trips over 16 K values. The program behind that change's speed numbers against the deleted copy and NativeAOT
// (tools/il-first/measure-aot.sh). Written without generic math so the copy, which had none, compiles it too. Checksums only.
using System;
using System.Globalization;

static class Program
{
    static void Main()
    {
        const int Count = 1 << 14, Rounds = 20;
        var ci = CultureInfo.InvariantCulture;
        var values = new Half[Count];
        uint state = 2463534242;
        for (var i = 0; i < Count; i++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            values[i] = (Half)((double)(state % 100000) / 64.0);
        }
        Span<char> utf16 = stackalloc char[64];
        Span<byte> utf8 = stackalloc byte[64];
        long sum = 0;
        for (var r = 0; r < Rounds; r++)
            foreach (var x in values)
            {
                var y = x * x + (Half)1;
                var q = y / (x + (Half)2);
                sum += (long)(float)Half.Round(q) + (int)q;
                if (y.TryFormat(utf16, out int chars, default, ci) && Half.TryParse(utf16[..chars], NumberStyles.Float, ci, out var back)) sum += chars + (back == y ? 1 : 0);
                if (x.TryFormat(utf8, out int bytes, "E3", ci)) sum += bytes;
                sum += Half.Parse(x.ToString(ci), ci) == x ? 1 : 0;
            }
        Console.WriteLine(sum);
    }
}
