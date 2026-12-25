using System;
using System.Collections.Generic;

int[] byteSizes =
[
    1, 15, 16, 17, 32, 64, 128, 176, 177, 192,
    240, 255, 256, 257, 319, 320, 321, 383, 384, 385,
    511, 512, 513, 767, 768, 769, 1023, 1024, 1025,
    1535, 1536, 1537, 2047, 2048, 2049, 3071, 3072, 3073,
    4095, 4096, 4097, 6144, 8192, 12288, 16384, 24576, 32768, 49152, 65536, 65537
];

var keepBytes = new List<byte[]>();
var keepChars = new List<char[]>();
var keepInts = new List<int[]>();
var keepStrings = new List<string>();
var keepRefs = new List<object?[]>();

for (int round = 0; round < 3; round++)
{
    for (int i = 0; i < byteSizes.Length; i++)
    {
        int n = byteSizes[i];
        var b = new byte[n];
        byte tag = (byte)((round * 37 + i * 13 + 7) & 0xFF);
        b[0] = tag;
        b[n - 1] = (byte)(tag ^ 0x5A);
        if (n > 2) b[n / 2] = (byte)(tag + 3);
        // Drop odd arrays so sweep/slot_of/reuse exercises every shifted class.
        if ((i & 1) == 0) keepBytes.Add(b);
    }

    int[] charLens = [128, 129, 255, 256, 257, 511, 512, 513, 1024, 1025, 2048, 4096, 8192, 16384];
    for (int i = 0; i < charLens.Length; i++)
    {
        int n = charLens[i];
        var c = new char[n];
        c[0] = (char)('A' + ((round + i) % 26));
        c[n - 1] = (char)('a' + ((round * 3 + i) % 26));
        var s = new string(c);
        if ((i & 1) == 0)
        {
            keepChars.Add(c);
            keepStrings.Add(s);
        }
    }

    int[] intLens = [64, 65, 128, 129, 256, 257, 512, 513, 1024, 1025, 2048];
    for (int i = 0; i < intLens.Length; i++)
    {
        int n = intLens[i];
        var a = new int[n];
        a[0] = round * 1000 + i;
        a[n - 1] = -(round * 1000 + n);
        if ((i & 1) == 0) keepInts.Add(a);
    }

    int[] refLens = [30, 31, 32, 33, 62, 64, 65, 126, 128, 129, 254, 256, 257, 510, 512];
    for (int i = 0; i < refLens.Length; i++)
    {
        int n = refLens[i];
        var r = new object?[n];
        r[0] = $"r{round}_{i}_{n}";
        r[n - 1] = new byte[n];
        if ((i & 1) == 0) keepRefs.Add(r);
    }

    GC.Collect();
}

long checksum = 0;
foreach (var b in keepBytes)
    checksum = checksum * 31 + b.Length + b[0] * 7 + b[^1] * 3 + (b.Length > 2 ? b[b.Length / 2] : 0);
foreach (var c in keepChars)
    checksum = checksum * 31 + c.Length + c[0] + c[^1];
foreach (var s in keepStrings)
    checksum = checksum * 31 + s.Length + s[0] + s[^1];
foreach (var a in keepInts)
    checksum = checksum * 31 + a.Length + a[0] + a[^1];
foreach (var r in keepRefs)
    checksum = checksum * 31 + r.Length + ((string)r[0]!).Length + ((byte[])r[^1]!).Length;

Console.WriteLine($"ok {keepBytes.Count},{keepChars.Count},{keepStrings.Count},{keepInts.Count},{keepRefs.Count},{checksum}");
