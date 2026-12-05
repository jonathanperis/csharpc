// Values in structs and tuples whose fields the runtime reorders (#603): construction, element access, Rest (tuples of more than seven
// elements), deconstruction, conversions, equality, comparison, ToString, boxing, arrays, collections and a GC with references inside,
// so every read and write goes through the reordered slots.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Auto)]
struct Mixed
{
    public byte A;
    public long L;
    public string S;
    public short H;
    public Int128 X;
    public decimal M;
    public override readonly string ToString() => $"{A} {L} {S} {H} {X} {M}";
}

struct Holder
{
    public byte Tag;
    public Mixed Inner;
    public object Box;
    public Vector<int> V;
    public char C;
}

static class Program
{
    static (byte, string, short, long, object, int, byte, double, char, string) Ten(int k) =>
        ((byte)k, "s" + k, (short)(k * 3), k * 100_000_000_000L, k % 2 == 0 ? "even" : k, k * 7, (byte)(k + 1), k / 4.0, (char)('a' + k), "t" + k);

    static T Pass<T>(T value) => value;

    static int Sum((int a, long b, byte c) t) => t.a + (int)t.b + t.c;

    static void Main()
    {
        var m = new Mixed { A = 1, L = -2, S = "three", H = 4, X = Int128.MaxValue - 5, M = 6.5m };
        Console.WriteLine(m);
        var h = new Holder { Tag = 9, Inner = m, Box = "boxed", V = new Vector<int>(7), C = 'z' };
        h.Inner.H++;
        h.Inner.X += 1;
        Console.WriteLine($"{h.Tag} {h.Inner} {h.Box} {h.V[0]} {h.V[Vector<int>.Count - 1]} {h.C}");
        object boxed = h.Inner;
        var back = (Mixed)boxed;
        Console.WriteLine(back.S + " " + back.X + " " + back.M);

        var holders = new Holder[3];
        for (var i = 0; i < holders.Length; i++)
            holders[i] = new Holder { Tag = (byte)i, Inner = new Mixed { S = "n" + i, X = (Int128)i << 70, M = i }, Box = i, C = (char)('A' + i) };
        GC.Collect();
        foreach (var x in holders) Console.WriteLine($"{x.Tag} {x.Inner.S} {x.Inner.X} {x.Inner.M} {x.Box} {x.C}");

        var t = (1, "two", 3L, (byte)4, 5.5, 'c', true);
        Console.WriteLine(t);
        t.Item2 += "!";
        t.Item4++;
        var (a, b, c, d, e, f, g) = t;
        Console.WriteLine($"{a} {b} {c} {d} {e} {f} {g}");

        var ten = Ten(3);
        Console.WriteLine(ten);
        Console.WriteLine($"{ten.Item8} {ten.Item9} {ten.Item10} {ten.Rest}");
        ten.Item9 = 'q';
        ten.Item10 += "?";
        Console.WriteLine(Pass(ten));
        Console.WriteLine(ten.Equals(Ten(3)) + " " + ten.Equals(Pass(ten)) + " " + (1, "a", 2L, (byte)3).CompareTo((1, "a", 2L, (byte)4)));
        var tens = new List<(byte, string, short, long, object, int, byte, double, char, string)>();
        for (var i = 0; i < 4; i++) tens.Add(Ten(i));
        GC.Collect();
        foreach (var x in tens) Console.WriteLine($"{x.Item2} {x.Item5} {x.Item8} {x.Item10}");

        (int, long, byte) small = (1, 2, 3);
        (long, long, int) widened = small;
        Console.WriteLine(widened + " " + Sum(small));

        var wide = ((byte)1, Int128.MinValue + 1, new DateTime(2020, 1, 2), "w", 2.5m);
        Console.WriteLine($"{wide.Item1} {wide.Item2} {wide.Item3:yyyy-MM-dd} {wide.Item4} {wide.Item5}");
        object wideBox = wide;
        Console.WriteLine(((ValueTuple<byte, Int128, DateTime, string, decimal>)wideBox).Item2 == wide.Item2);
        var vectors = ((byte)7, new Vector<int>(3), "v", (Int128)9);
        vectors.Item2 += new Vector<int>(1);
        Console.WriteLine($"{vectors.Item1} {vectors.Item2[0]} {vectors.Item3} {vectors.Item4}");

        var dict = new Dictionary<(string, int, byte), long> { [("k", 1, 2)] = 10, [("k", 2, 1)] = 20 };
        Console.WriteLine(dict[("k", 2, 1)] + " " + dict.ContainsKey(("k", 1, 2)) + " " + dict.ContainsKey(("k", 1, 3)));

        Vector<int>? nv = new Vector<int>(5);
        (string, int)? nt = ("n", 4);
        Mixed? nm = m;
        Console.WriteLine($"{nv.Value[0]} {nt.Value.Item1} {nt.Value.Item2} {nm.Value.X} {nm.GetValueOrDefault().S}");

        object pattern = (3, "p", 4L);
        if (pattern is ValueTuple<int, string, long> { Item2: var s3 } vt) Console.WriteLine($"{vt.Item1} {s3} {vt.Item3}");
        Console.WriteLine(t == (1, "two!", 3L, (byte)5, 5.5, 'c', true));
    }
}
