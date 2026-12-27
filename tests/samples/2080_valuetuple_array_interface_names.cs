using System;
using System.Collections.Generic;

class Node { public string Name = "a"; }

static class Taxonomy
{
    public static int Group<T>(IEnumerable<(T Item, IReadOnlyList<string> Names, string? Source)> items)
    {
        int n = 0;
        foreach (var (_, names, _) in items) n += names.Count;
        return n;
    }

    public static int ReadOnlyCount<T>(IReadOnlyList<(T First, int Count)> items) =>
        items.Count + items[0].Count;

    public static int ListCount<T>(IList<(T First, int Count)> items) =>
        items.Count + items[0].Count;

    public static int NestedCovariant(IEnumerable<List<(int X, int Y)>> items)
    {
        int total = 0;
        foreach (var list in items)
            foreach (var pair in list)
                total += pair.X + pair.Y;
        return total;
    }
}

class Program
{
    static int Main()
    {
        var arr = new (Node?, IReadOnlyList<string>, string?)[1];
        arr[0] = (new Node(), new[] { "x", "y" }, "s1");
        Console.WriteLine(Taxonomy.Group(arr));

        var pairs = new (string, int)[2];
        pairs[0] = ("a", 5);
        pairs[1] = ("b", 7);
        Console.WriteLine(Taxonomy.ReadOnlyCount(pairs));
        Console.WriteLine(Taxonomy.ListCount(pairs));

        var nested = new List<(int A, int B)>[2];
        nested[0] = new List<(int A, int B)> { (1, 2) };
        nested[1] = new List<(int A, int B)> { (3, 4) };
        Console.WriteLine(Taxonomy.NestedCovariant(nested));
        return 0;
    }
}
