// SearchValues<byte> over ASCII-only sets, the searches csharpc answers 16 bytes at a time with SSSE3 (#434): every match and non-match
// position across the vector width, bytes from 128 on (never members), sets with 0 and 127, the empty set, and the tail after the last
// full vector. Each result is checked against a plain loop and printed as a checksum.
using System;
using System.Buffers;
using System.Buffers.Text;

static class Program
{
    static int Naive(ReadOnlySpan<byte> span, bool[] set, bool member, bool last)
    {
        if (last) { for (int i = span.Length - 1; i >= 0; i--) if (set[span[i]] == member) return i; return -1; }
        for (int i = 0; i < span.Length; i++) if (set[span[i]] == member) return i;
        return -1;
    }

    static void Main()
    {
        byte[][] sets =
        [
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"u8.ToArray(),
            [0, 127, (byte)' '],
            "\r\n"u8.ToArray(),
            [],
            [65],
        ];
        long checksum = 0;
        int mismatches = 0;
        var random = new Random(1234);
        foreach (var values in sets)
        {
            var search = SearchValues.Create(values);
            var set = new bool[256];
            foreach (var v in values) set[v] = true;
            for (int length = 0; length <= 70; length++)
            {
                for (int trial = 0; trial < 12; trial++)
                {
                    var data = new byte[length];
                    for (int i = 0; i < length; i++)
                    {
                        int pick = random.Next(4);
                        data[i] = pick == 0 && values.Length > 0 ? values[random.Next(values.Length)] : pick == 1 ? (byte)random.Next(128, 256) : (byte)random.Next(128);
                    }
                    ReadOnlySpan<byte> span = data;
                    int[] got = [span.IndexOfAny(search), span.IndexOfAnyExcept(search), span.LastIndexOfAny(search), span.LastIndexOfAnyExcept(search),
                        span.ContainsAny(search) ? 1 : 0, span.ContainsAnyExcept(search) ? 1 : 0];
                    int[] want = [Naive(span, set, true, false), Naive(span, set, false, false), Naive(span, set, true, true), Naive(span, set, false, true),
                        Naive(span, set, true, false) >= 0 ? 1 : 0, Naive(span, set, false, false) >= 0 ? 1 : 0];
                    for (int k = 0; k < got.Length; k++)
                    {
                        if (got[k] != want[k]) mismatches++;
                        checksum = checksum * 31 + got[k] + 2;
                    }
                }
            }
            Console.WriteLine($"set of {values.Length}: Contains('A') {search.Contains((byte)'A')}, Contains(200) {search.Contains(200)}");
        }
        Console.WriteLine("checksum " + checksum);
        Console.WriteLine("mismatches " + mismatches);
        Console.WriteLine("Base64 valid " + Base64.IsValid("SGVsbG8gV29ybGQhIFNlYXJjaFZhbHVlcyBvdmVyIGJ5dGVz"u8) + " " + Base64.IsValid("SGVsbG8gV29ybGQh*FNlYXJjaFZhbHVlcyBvdmVyIGJ5dGVz"u8));
    }
}
