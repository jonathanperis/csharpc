using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

enum Color : int { Red = 1, Green = 2, Blue = 3 }

sealed class Holder
{
    public double[][] Rows = [];
}

interface ICalc { int Compute(int x); }
sealed class C1 : ICalc { public int Compute(int x) => x + 1; }
sealed class C2 : ICalc { public int Compute(int x) => x + 2; }
sealed class C3 : ICalc { public int Compute(int x) => x + 3; }
sealed class C4 : ICalc { public int Compute(int x) => x + 4; }
sealed class C5 : ICalc { public int Compute(int x) => x + 5; }
sealed class C6 : ICalc { public int Compute(int x) => x + 6; }
sealed class C7 : ICalc { public int Compute(int x) => x + 7; }
sealed class C8 : ICalc { public int Compute(int x) => x + 8; }
sealed class C9 : ICalc { public int Compute(int x) => x + 9; }

sealed class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int IntEnumAlias(int[] ints, int idx)
    {
        uint[] uints = (uint[])(object)ints;
        Color[] colors = (Color[])(object)ints;
        uints[idx] = 0x00000007u;
        int a = ints[idx];
        colors[idx] = Color.Blue;
        return a + ints[idx] + (int)uints[idx];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ByteSbyteAlias(byte[] bytes, int idx)
    {
        sbyte[] sbytes = (sbyte[])(object)bytes;
        sbytes[idx] = -2;
        return bytes[idx] + sbytes[idx];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double SpanArrayAlias(double[] data)
    {
        Span<double> span = data;
        double sum = 0;
        for (int i = 0; i < data.Length; i++)
        {
            span[i] = data[i] + 1.5;
            sum += data[i];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double JaggedSwapAndUpdate(Holder h)
    {
        var rows = h.Rows;
        double acc = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i][0] += i + 1;
            var tmp = rows[0];
            rows[0] = rows[i];
            rows[i] = tmp;
            acc += rows[0][0] + rows[i][0];
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string[] SplitViaHelper(string input, char sep) => input.Split(sep);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string SyncSplitLoop(string[] lines)
    {
        var parts = new List<string>();
        foreach (var line in lines)
        {
            var tok = SplitViaHelper(line, ' ');
            parts.Add(tok[0] + ":" + tok[^1]);
        }
        return string.Join("|", parts);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<string> AsyncSplitLoop(string[] lines)
    {
        var parts = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            await Task.Yield();
            var direct = lines[i].Split(' ');
            var viaHelper = SplitViaHelper(lines[i], ' ');
            parts.Add(direct[0] + "=" + viaHelper[^1]);
        }
        return string.Join("|", parts);
    }

    static int CachedInterfaceLoop()
    {
        ICalc[] items = [new C1(), new C2(), new C3(), new C4(), new C5(), new C6(), new C7(), new C8(), new C9()];
        int sum = 0;
        for (int r = 0; r < 3; r++)
            for (int i = 0; i < items.Length; i++)
                sum += items[i].Compute(r + i);
        return sum;
    }

    static async Task Main()
    {
        Console.WriteLine(IntEnumAlias([1, 2, 3], 1));
        Console.WriteLine(ByteSbyteAlias([1, 2, 3], 2));
        Console.WriteLine(SpanArrayAlias([1.0, 2.0, 3.0]));

        var holder = new Holder { Rows = [[10.0, 20.0], [30.0, 40.0], [50.0, 60.0]] };
        Console.WriteLine(JaggedSwapAndUpdate(holder));
        Console.WriteLine($"{holder.Rows[0][0]},{holder.Rows[1][0]},{holder.Rows[2][0]}");

        object[] cov = new string[2];
        cov[0] = "ok";
        try { cov[1] = 42; Console.WriteLine("FAIL"); }
        catch (ArrayTypeMismatchException) { Console.WriteLine("mismatch"); }
        Console.WriteLine(cov[0]);

        (string Name, int Value)[] pairs = [("a", 1), ("b", 2)];
        ValueTuple<string, int>[] rawPairs = pairs;
        rawPairs[1] = ("z", 9);
        Console.WriteLine($"{pairs[0].Name}:{pairs[0].Value},{pairs[1].Name}:{pairs[1].Value}");

        string[] lines = ["alpha beta", "gamma delta epsilon", "one two"];
        Console.WriteLine(SyncSplitLoop(lines));
        Console.WriteLine(await AsyncSplitLoop(lines));
        Console.WriteLine(CachedInterfaceLoop());
    }
}
