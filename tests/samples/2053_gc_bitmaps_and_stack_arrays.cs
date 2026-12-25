#:property AllowUnsafeBlocks=true
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal struct NestedRefStruct
{
    public int Tag;
    public string Label;
    public double Score;
}

internal struct BigBoxedStruct
{
    public long A0, A1, A2, A3, A4, A5, A6, A7;
    public long B0, B1, B2, B3, B4, B5, B6, B7;
    public long C0, C1, C2, C3, C4, C5, C6, C7;
    public long D0, D1, D2, D3, D4, D5, D6, D7;
    public string Tail;
}

[StructLayout(LayoutKind.Explicit)]
internal struct ExplicitRefStruct
{
    [FieldOffset(0)]
    public int Kind;
    [FieldOffset(8)]
    public string? Text;
}

internal sealed class MixedSmall
{
    public int Id;
    public string? Name;
    public double Weight;
    public NestedRefStruct Nested;
    public (int, string?) Pair;
    public Memory<byte> Mem;
    public IntPtr Raw;
    public string? Opt;
    public event Action? Ping;

    public int Fire()
    {
        var count = 0;
        if (Ping is not null)
        {
            Ping();
            count++;
        }
        return count;
    }
}

internal sealed class MixedLarge
{
    public long P0, P1, P2, P3, P4, P5, P6, P7;
    public long Q0, Q1, Q2, Q3, Q4, Q5, Q6, Q7;
    public long R0, R1, R2, R3, R4, R5, R6, R7;
    public long S0, S1, S2, S3, S4, S5, S6, S7;
    public string? First;
    public string? Last;
}

internal sealed class SelectObj
{
    public int Value;
    public string Tag;
    public SelectObj(int value, string tag) { Value = value; Tag = tag; }
}

internal static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int UseSmallArrays(int seed)
    {
        var b0 = new byte[0];
        var b = new byte[32];
        var ints = new int[16];
        var chars = new char[24];
        var dbls = new double[12];
        for (int i = 0; i < b.Length; i++) b[i] = (byte)(i + seed);
        for (int i = 0; i < ints.Length; i++) ints[i] = i * 3 + seed;
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)('A' + (i + seed) % 26);
        for (int i = 0; i < dbls.Length; i++) dbls[i] = i * 0.5;
        int sum = b0.Length;
        for (int i = 0; i < b.Length; i++) sum += b[i];
        for (int i = 0; i < ints.Length; i++) sum += ints[i];
        for (int i = 0; i < chars.Length; i++) sum += chars[i];
        for (int i = 0; i < dbls.Length; i++) sum += (int)dbls[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckLoopRezero()
    {
        int stale = 0;
        for (int i = 0; i < 8; i++)
        {
            var a = new int[4];
            if (a[0] != 0 || a[3] != 0) stale++;
            a[0] = i + 100;
            a[3] = i + 200;
        }
        return stale;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int[] MakeEscapingArray(int n)
    {
        var arr = new int[n];
        for (int i = 0; i < n; i++) arr[i] = (i + 1) * 7;
        return arr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SelectNonEscaping(bool flag, int x)
    {
        var a = new SelectObj(x, "a");
        var b = new SelectObj(x + 5, "b");
        var chosen = flag ? a : b;
        var maybe = flag ? chosen : null;
        return chosen.Value + (maybe is not null ? maybe.Value : 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SelectMixed(bool flag, SelectObj heap, string updatedTag)
    {
        var local = new SelectObj(7, "loc");
        var chosen = flag ? local : heap;
        chosen.Tag = updatedTag;
        return chosen.Value + chosen.Tag.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string CheckNegativeArray(int len)
    {
        try
        {
            var a = new byte[len];
            return "len=" + a.Length;
        }
        catch (OverflowException)
        {
            return "overflow";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadBoxed(object o)
    {
        if (o is NestedRefStruct ns) return ns.Tag + ns.Label.Length + (int)ns.Score;
        if (o is BigBoxedStruct bs) return (int)bs.D7 + bs.Tail.Length;
        if (o is ExplicitRefStruct es) return es.Kind + (es.Text?.Length ?? 0);
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ChurnBytes(int length, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            var junk = new byte[length];
            junk[length - 1] = 1;
            sum += junk.Length;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BoundaryLastByteInterior(int length)
    {
        var arr = new byte[length];
        for (int i = 0; i < length; i++) arr[i] = (byte)(i * 7 + length);
        ref byte last = ref arr[length - 1];
        arr = null!;
        long c = ChurnBytes(length, 2000);
        GC.Collect();
        c += ChurnBytes(length + 1, 2000);
        GC.Collect();
        return last + (int)(c * 0);
    }

    public static void Main()
    {
        var buf = new byte[16];
        buf[0] = 42;
        buf[15] = 7;

        int pinged = 0;
        var small = new MixedSmall
        {
            Id = 11,
            Name = "alpha-" + 11,
            Weight = 3.5,
            Nested = new NestedRefStruct { Tag = 5, Label = "nest-" + 5, Score = 2.0 },
            Pair = (9, "pair-" + 9),
            Mem = buf.AsMemory(0, 16),
            Raw = new IntPtr(0x1234),
            Opt = "opt-" + 7,
        };
        small.Ping += () => pinged++;

        var large = new MixedLarge
        {
            P0 = 1,
            S7 = 99,
            First = "first-" + 1,
            Last = "last-" + 2,
        };

        var arr0 = new string[0];
        var arrSmall = new string[6];
        for (int i = 0; i < arrSmall.Length; i++) arrSmall[i] = "s" + i;
        var arrLarge = new string[1200];
        for (int i = 0; i < arrLarge.Length; i++) arrLarge[i] = "L" + i;
        var md = new string[2, 3];
        for (int r = 0; r < 2; r++)
            for (int c = 0; c < 3; c++)
                md[r, c] = $"m{r}{c}";
        var kvps = new KeyValuePair<string, int>[64];
        for (int i = 0; i < kvps.Length; i++)
            kvps[i] = new KeyValuePair<string, int>("k" + i, i * 2);
        var heapObj = new SelectObj(30, "heap");

        object boxSmall = new NestedRefStruct { Tag = 13, Label = "bxs-" + 13, Score = 4.0 };
        object boxBig = new BigBoxedStruct { D7 = 21, Tail = "bxb-" + 21 };
        object boxExp = new ExplicitRefStruct { Kind = 4, Text = "exp-" + 4 };
        var escaped = MakeEscapingArray(6);

        // Allocate garbage and force full collections so bitmap/array/box scanning runs repeatedly.
        for (int i = 0; i < 500; i++)
        {
            var g = new MixedSmall { Id = i, Name = "tmp-" + i, Nested = new NestedRefStruct { Label = "x" + i } };
            _ = g.Name;
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Console.WriteLine($"small={small.Id},{small.Name},{small.Weight},{small.Nested.Label},{small.Pair.Item2},{small.Mem.Span[0]},{small.Mem.Span[15]},{small.Raw.ToInt64():X},{small.Opt},{small.Fire()},{pinged}");
        Console.WriteLine($"large={large.P0},{large.S7},{large.First},{large.Last}");
        Console.WriteLine($"arr={arr0.Length},{arrSmall[0]},{arrSmall[5]},{arrLarge[0]},{arrLarge[1199]},{md[0, 2]},{md[1, 1]},{kvps[0].Key}:{kvps[0].Value},{kvps[63].Key}:{kvps[63].Value}");
        Console.WriteLine($"box={ReadBoxed(boxSmall)},{ReadBoxed(boxBig)},{ReadBoxed(boxExp)}");
        Console.WriteLine($"h2s={UseSmallArrays(3)},{CheckLoopRezero()},{escaped[0]},{escaped[5]},{SelectNonEscaping(true, 10)},{SelectNonEscaping(false, 10)},{SelectMixed(true, heapObj, "t1")},{SelectMixed(false, heapObj, "tag2")},{heapObj.Tag},{CheckNegativeArray(-1)}");
        int[] boundarySizes = [8, 80, 240, 70000];
        Console.WriteLine($"iref={BoundaryLastByteInterior(boundarySizes[0])},{BoundaryLastByteInterior(boundarySizes[1])},{BoundaryLastByteInterior(boundarySizes[2])},{BoundaryLastByteInterior(boundarySizes[3])}");
    }
}
