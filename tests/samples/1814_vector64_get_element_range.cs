// Vector64.GetElement with an index outside the vector: ArgumentOutOfRangeException with the throw helper's text
// ("... (Parameter 'index')") on x64, where Vector64 is software. RyuJIT expands them on arm64 with its range-check helper (no parameter name).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Id(int value) => value;

    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine(name + ": " + f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Main()
    {
        var data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var bytes = Vector64.LoadUnsafe(ref data[0]);
        var ints = Vector64.Create(10);
        var doubles = Vector64.Create(1.5);
        foreach (var i in new[] { 0, 1, 2, 7, 8, -1, int.MaxValue })
        {
            Try("byte GetElement " + i, () => Vector64.GetElement(bytes, Id(i)));
            Try("int GetElement " + i, () => ints.GetElement(Id(i)));
            Try("double GetElement " + i, () => Vector64.GetElement(doubles, Id(i)));
        }
    }
}
