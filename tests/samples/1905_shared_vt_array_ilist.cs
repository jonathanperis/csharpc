using System;
using System.Collections;

enum Color : int { Red = 1, Green = 2, Blue = 3 }
enum SmallByte : byte { A = 10, B = 20 }

struct Pair
{
    public int Id;
    public string Name;
    public override string ToString() => $"{Id}:{Name}";
}

static class Program
{
    static void Try(string label, Action a)
    {
        try { a(); Console.WriteLine($"{label}:ok"); }
        catch (Exception e) { Console.WriteLine($"{label}:{e.GetType().Name}:{e.Message}"); }
    }

    static void Main()
    {
        IList ints = new int[] { 10, 20 };
        Console.WriteLine($"{ints[0]},{ints[1]}");
        ints[0] = 99;
        Console.WriteLine(ints[0]);
        ints[1] = Color.Blue;
        Console.WriteLine(ints[1]);
        Try("neg", () => _ = ints[-1]);
        Try("oob-get", () => _ = ints[2]);
        Try("oob-set", () => ints[2] = 1);
        ints[0] = null;
        Console.WriteLine($"after-null:{ints[0]}");
        Try("str-into-int", () => ints[0] = "nope");
        Try("pair-into-int", () => ints[0] = new Pair { Id = 1, Name = "x" });

        IList colors = new Color[] { Color.Red, Color.Green };
        Console.WriteLine($"{colors[0]},{colors[1]}");
        colors[0] = Color.Blue;
        Console.WriteLine(colors[0]);
        Try("int-into-color", () => colors[0] = 3);
        colors[1] = null;
        Console.WriteLine($"color-null:{(int)(Color)colors[1]}");
        Try("str-into-color", () => colors[0] = "bad");

        IList bytes = new byte[] { 1, 255 };
        bytes[0] = SmallByte.B;
        Console.WriteLine($"{bytes[0]},{bytes[1]}");

        IList bools = new bool[] { true, false };
        bools[1] = true;
        Console.WriteLine($"{bools[0]},{bools[1]}");

        IList decimals = new decimal[] { 1.5m, -2.25m };
        decimals[0] = 3.75m;
        Console.WriteLine($"{decimals[0]},{decimals[1]}");

        IList pairs = new Pair[] { new Pair { Id = 1, Name = "one" }, new Pair { Id = 2, Name = "two" } };
        Console.WriteLine($"{pairs[0]}|{pairs[1]}");
        pairs[1] = new Pair { Id = 3, Name = "three" };
        Console.WriteLine($"{pairs[0]}|{pairs[1]}");
        pairs[0] = null;
        Console.WriteLine($"pair-null:{pairs[0]}");
        Try("int-into-pair", () => pairs[0] = 123);

        IList tuples = new (int, string)[] { (7, "seven") };
        Console.WriteLine(tuples[0]);
        tuples[0] = (8, "eight");
        Console.WriteLine(tuples[0]);

        IList nullables = new int?[] { 5, null };
        Console.WriteLine($"{nullables[0]}|{nullables[1] == null}");
        nullables[0] = null;
        nullables[1] = 42;
        Console.WriteLine($"{nullables[0] == null}|{nullables[1]}");
        Try("str-into-nullable", () => nullables[0] = "bad");

        // Array.GetValue / SetValue
        Array arr = new Pair[1];
        arr.SetValue(new Pair { Id = 4, Name = "four" }, 0);
        Console.WriteLine(arr.GetValue(0));
        arr.SetValue(null, 0);
        Console.WriteLine(arr.GetValue(0));

        // ArraySegment throw helpers
        var seg = new ArraySegment<int>(new[] { 1, 2, 3 }, 1, 2);
        Console.WriteLine(seg[0]);
        Try("seg-oob", () => _ = seg[2]);
        Try("seg-slice-oob", () => _ = seg.Slice(3));
        ArraySegment<int> empty = default;
        Try("seg-default", () => _ = empty.Slice(0));
    }
}
