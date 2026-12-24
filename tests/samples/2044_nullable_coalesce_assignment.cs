// Source-mode null-coalescing assignment (??=) on Nullable<T> properties, indexers, custom structs,
// and constrained generic boxes: Roslyn's CFG lowers these checks to IInvocationOperation calls on
// Nullable<T>.get_HasValue and get_Value.
using System;

struct Point
{
    public int X;
    public int Y;
    public Point(int x, int y) { X = x; Y = y; }
    public override string ToString() => $"({X},{Y})";
}

class Box<T> where T : struct
{
    public T? Value { get; set; }
}

class Widget
{
    public int Calls;
    public int Sets;
    private int? _tabIndex;
    private int? _slot;

    public int? TabIndex
    {
        get => _tabIndex;
        set { Sets++; _tabIndex = value; }
    }

    public Point? Origin { get; set; }

    public int? this[int index]
    {
        get { Calls++; return _slot; }
        set { Sets++; _slot = value + index; }
    }

    public int NextRhs(int v)
    {
        Calls++;
        return v;
    }

    public int NextIndex(int i)
    {
        Calls++;
        return i;
    }

    public void InitTabIndex() => TabIndex ??= 0;
}

class Program
{
    static T Fill<T>(Box<T> b, T fallback) where T : struct => b.Value ??= fallback;

    static void Main()
    {
        var w = new Widget();
        Console.WriteLine($"before={w.TabIndex.HasValue}");
        w.InitTabIndex();
        Console.WriteLine($"after={w.TabIndex},sets={w.Sets}");
        w.InitTabIndex();
        Console.WriteLine($"again={w.TabIndex},sets={w.Sets}");

        var w2 = new Widget();
        int r1 = w2.TabIndex ??= w2.NextRhs(42);
        Console.WriteLine($"r1={r1},v={w2.TabIndex},calls={w2.Calls},sets={w2.Sets}");
        int r2 = w2.TabIndex ??= w2.NextRhs(99);
        Console.WriteLine($"r2={r2},v={w2.TabIndex},calls={w2.Calls},sets={w2.Sets}");

        int? maybeNull = null;
        int? r3 = w2.TabIndex ??= maybeNull;
        Console.WriteLine($"r3={r3},sets={w2.Sets}");
        var w3 = new Widget();
        int? r4 = w3.TabIndex ??= maybeNull;
        Console.WriteLine($"r4={r4.HasValue},sets={w3.Sets}");

        var wi = new Widget();
        wi[wi.NextIndex(3)] ??= 7;
        Console.WriteLine($"idx1={wi[0]},calls={wi.Calls},sets={wi.Sets}");
        int idxCallsBefore = wi.Calls, idxSetsBefore = wi.Sets;
        wi[wi.NextIndex(5)] ??= 99;
        Console.WriteLine($"idx2={wi[0]},calls={wi.Calls - idxCallsBefore},sets={wi.Sets - idxSetsBefore}");

        wi.Origin ??= new Point(1, 2);
        Point p = wi.Origin ??= new Point(9, 9);
        Console.WriteLine($"origin={p}");

        var bi = new Box<int>();
        Console.WriteLine($"gen-int={Fill(bi, 5)},{Fill(bi, 8)}");
        var bp = new Box<Point>();
        Console.WriteLine($"gen-pt={Fill(bp, new Point(3, 4))},{Fill(bp, new Point(7, 8))}");
    }
}
