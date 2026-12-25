using System;
using System.Runtime.InteropServices;

long check = 0;

// 1. byte, char, int, long across lengths 0..135 and unaligned slice offsets 0..15.
for (int len = 0; len <= 135; len++)
{
    int off = len % 16;
    var b = new byte[len + 20];
    var c = new char[len + 20];
    var i = new int[len + 20];
    var l = new long[len + 20];
    for (int k = 0; k < b.Length; k++)
    {
        b[k] = (byte)((k * 37 + 13) & 0xFF);
        c[k] = (char)(0x0100 + ((k * 131 + 7) & 0x0FFF));
        i[k] = (int)((uint)k * 2654435761u) ^ (k << 5);
        l[k] = (long)k * 1000003L + 97L;
    }
    var bs = b.AsSpan(off, len);
    var cs = c.AsSpan(off, len);
    var ispan = i.AsSpan(off, len);
    var ls = l.AsSpan(off, len);
    bs.Reverse();
    cs.Reverse();
    ispan.Reverse();
    ls.Reverse();
    for (int k = 0; k < len; k++)
    {
        check = check * 31 + bs[k] + cs[k] + ispan[k] + ls[k];
    }
    // Verify sentinels outside the reversed slice were never touched.
    for (int k = 0; k < off; k++)
        if (b[k] != (byte)((k * 37 + 13) & 0xFF)) Console.WriteLine($"SENTINEL-LO byte len={len} k={k}");
    for (int k = off + len; k < b.Length; k++)
        if (b[k] != (byte)((k * 37 + 13) & 0xFF)) Console.WriteLine($"SENTINEL-HI byte len={len} k={k}");
    // Reverse again to confirm exact involution.
    bs.Reverse();
    cs.Reverse();
    ispan.Reverse();
    ls.Reverse();
    if (len > 0 && (bs[0] != (byte)((off * 37 + 13) & 0xFF) || ls[len - 1] != (long)(off + len - 1) * 1000003L + 97L))
        Console.WriteLine($"INVOL-ERR len={len}");
}
Console.WriteLine($"prim={check}");

// 2. Reference elements (string[], 8B on 64-bit / 4B on wasm32).
int strCheck = 0;
foreach (int len in new[] { 0, 1, 2, 7, 17, 35 })
{
    var arr = new string[len];
    for (int k = 0; k < len; k++) arr[k] = $"s{k}";
    arr.AsSpan().Reverse();
    for (int k = 0; k < len; k++)
    {
        string exp = $"s{len - 1 - k}";
        if (arr[k] != exp) Console.WriteLine($"STR-ERR len={len} k={k} got={arr[k]}");
        strCheck = strCheck * 17 + arr[k].Length + arr[k][^1];
    }
}
Console.WriteLine($"str={strCheck}");

// 3. Generic multi-byte struct fallback (3B packed, 24B, 80B > 64B tmp chunk).
int s3Check = 0, s24Check = 0, s80Check = 0;
foreach (int len in new[] { 0, 1, 2, 5, 13 })
{
    var a3 = new S3[len];
    var a24 = new S24[len];
    var a80 = new S80[len];
    for (int k = 0; k < len; k++)
    {
        a3[k] = new S3 { A = (byte)(k + 1), B = (byte)(k * 3 + 2), C = (byte)(k * 5 + 3) };
        a24[k] = new S24 { X = k + 1, Y = k * 2 + 3, Z = k * 4 + 5 };
        a80[k] = new S80 { Head = k + 1, Mid = k * 3 + 7, Tail = k * 11 + 13 };
    }
    a3.AsSpan().Reverse();
    a24.AsSpan().Reverse();
    a80.AsSpan().Reverse();
    for (int k = 0; k < len; k++)
    {
        int r = len - 1 - k;
        if (a3[k].A != (byte)(r + 1) || a3[k].C != (byte)(r * 5 + 3)) Console.WriteLine($"S3-ERR len={len} k={k}");
        if (a24[k].X != r + 1 || a24[k].Z != r * 4 + 5) Console.WriteLine($"S24-ERR len={len} k={k}");
        if (a80[k].Head != r + 1 || a80[k].Mid != r * 3 + 7 || a80[k].Tail != r * 11 + 13) Console.WriteLine($"S80-ERR len={len} k={k}");
        s3Check += a3[k].A + a3[k].B + a3[k].C;
        s24Check += (int)(a24[k].X + a24[k].Z);
        s80Check += (int)(a80[k].Head + a80[k].Mid + a80[k].Tail);
    }
}
Console.WriteLine($"structs={s3Check},{s24Check},{s80Check}");

[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct S3 { public byte A, B, C; }

struct S24 { public long X, Y, Z; }

struct S80 { public long Head, B, C, D, Mid, F, G, H, I, Tail; }
