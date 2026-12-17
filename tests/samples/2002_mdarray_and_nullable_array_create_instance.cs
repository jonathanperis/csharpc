// Rectangular Array.CreateInstance(Type, int[]), Nullable<GenericStruct<T>>[] CreateInstance,
// and Activator.CreateInstance(arrayType, int length) for jagged and rectangular arrays.
using System;

struct GenBox<T> : IEquatable<GenBox<T>>
{
    public T? Item;
    public int Tag;
    public bool Equals(GenBox<T> other) => Tag == other.Tag && Equals(Item, other.Item);
}

class Node { public string Name = ""; }

class Program
{
    static void Main()
    {
        // Reference the rectangular array types so their method tables exist in closed world.
        int[,] a2 = (int[,])Array.CreateInstance(typeof(int), new[] { 2, 3 });
        a2[1, 2] = 42;
        Console.WriteLine($"{a2.Rank} {a2.GetLength(0)}x{a2.GetLength(1)} {a2[1, 2]}");

        GenBox<string>[,,] a3 = (GenBox<string>[,,])Array.CreateInstance(typeof(GenBox<string>), new[] { 1, 2, 3 });
        a3[0, 1, 2] = new GenBox<string> { Item = "ok", Tag = 7 };
        Console.WriteLine($"{a3.Rank} {a3.Length} {a3[0, 1, 2].Item}:{a3[0, 1, 2].Tag}");

        // Nullable<GenBox<string>>[] via Array.CreateInstance.
        GenBox<string>?[] keep = new GenBox<string>?[1];
        Array nullableArr = Array.CreateInstance(typeof(GenBox<string>?), 2);
        var typed = (GenBox<string>?[])nullableArr;
        typed[0] = new GenBox<string> { Item = "hi", Tag = 3 };
        Console.WriteLine($"{typed.Length} {typed[0]!.Value.Item}:{typed[0]!.Value.Tag} {typed[1].HasValue}");
        GC.KeepAlive(keep);

        // Activator.CreateInstance on jagged array type and rectangular array type.
        Type jagged = typeof(Node).MakeArrayType().MakeArrayType();
        var j = (Node[][])Activator.CreateInstance(jagged, 3)!;
        j[0] = new[] { new Node { Name = "n0" } };
        Console.WriteLine($"{j.GetType()} len={j.Length} first={j[0][0].Name}");

        var r = (int[,])Activator.CreateInstance(typeof(int[,]), 2, 4)!;
        r[1, 3] = 99;
        Console.WriteLine($"{r.GetType()} {r.GetLength(0)}x{r.GetLength(1)} {r[1, 3]}");

        // Over-aligned (16-byte) element on odd rank 3: header offset 40 must pad to 48 bytes.
        var big = (Int128[,,])Array.CreateInstance(typeof(Int128), new[] { 1, 2, 3 });
        big[0, 0, 0] = (Int128)123456789;
        big[0, 1, 2] = ((Int128)1 << 100) + 42;
        var big2 = (Int128[,,])Array.CreateInstance(typeof(Int128), new[] { 1, 2, 3 });
        Array.Copy(big, big2, big.Length);
        Console.WriteLine($"{big[0, 0, 0]} {big[0, 1, 2]} {big2[0, 1, 2]}");

        try
        {
            Array raw = r;
            Array.Reverse(raw);
            Console.WriteLine("reverse1=unexpected");
        }
        catch (RankException)
        {
            Console.WriteLine("reverse1=RankException");
        }
        try
        {
            Array.Reverse((Array)r);
            Console.WriteLine("reverse2=unexpected");
        }
        catch (RankException)
        {
            Console.WriteLine("reverse2=RankException");
        }
    }
}
