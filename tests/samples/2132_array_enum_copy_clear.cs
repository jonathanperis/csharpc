// Array.Copy between arrays of different enums with the same underlying type, Array.SetValue of an enum
// into an array of its underlying type (and the enum-array cases .NET rejects), and Array.Clear
// with an explicit length of -1 (an IndexOutOfRangeException, not a whole-array clear).
using System;

enum EnumA { P = 1, Q = 2 }
enum EnumB { X = 1, Y = 2 }
enum EnumL : long { Big = 5 }

static class Program
{
    static void Try(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: OK");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}");
        }
    }

    static Array Box(Array a) => a;

    static void Main()
    {
        var a = new EnumA[] { EnumA.P, EnumA.Q };
        var b = new EnumB[2];
        Try("copy EnumA[] -> EnumB[]", () => Array.Copy(Box(a), Box(b), 2));
        Console.WriteLine($"{b[0]} {b[1]}");
        var ints = new int[2];
        Try("copy EnumA[] -> int[]", () => Array.Copy(Box(a), Box(ints), 2));
        Console.WriteLine($"{ints[0]} {ints[1]}");

        var target = new int[2];
        Try("SetValue EnumA -> int[]", () => target.SetValue(EnumA.Q, 1));
        Console.WriteLine(target[1]);
        var enums = new EnumB[1];
        Try("SetValue EnumA -> EnumB[]", () => enums.SetValue(EnumA.Q, 0));
        Console.WriteLine(enums[0]);
        Try("SetValue int -> EnumA[]", () => a.SetValue(2, 0));

        var c = new int[] { 1, 2, 3 };
        Try("Clear(c, 0, -1)", () => Array.Clear(c, 0, -1));
        Console.WriteLine(string.Join(",", c));
        Try("Clear(c, 1, 2)", () => Array.Clear(c, 1, 2));
        Console.WriteLine(string.Join(",", c));
        Try("Clear(c)", () => Array.Clear(c));
        Console.WriteLine(string.Join(",", c));
        var s = new string[] { "a", "b" };
        Try("Clear(s, 0, -1)", () => Array.Clear(s, 0, -1));
        Console.WriteLine(string.Join(",", s));
    }
}
