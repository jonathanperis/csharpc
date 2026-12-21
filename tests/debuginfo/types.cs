using System;
using System.Collections.Generic;

class TypesDemo
{
    public static int Counter = 99;

    static void Main()
    {
        Color color = Color.Green;
        int[] raw = [10, 20, 30];
        Span<int> span = raw;
        ReadOnlySpan<char> chars = "hello".AsSpan();
        int? maybeNull = null;
        int? maybeVal = 42;
        (int X, string Label) pair = (7, "seven");
        decimal price = 123.45m;
        var list = new List<int> { 1, 2, 3 };
        int captured = 55;
        Func<int, int> adder = delta =>
        {
            return captured + delta; // line 22: inspect captured inside lambda
        };
        Counter += adder(1);
        Console.WriteLine($"{color} {span[0]} {chars[0]} {maybeNull} {maybeVal} {pair.X}:{pair.Label} {price} {list.Count} {Counter}");
    }
}

enum Color
{
    Red = 1,
    Green = 2,
    Blue = 3,
}
