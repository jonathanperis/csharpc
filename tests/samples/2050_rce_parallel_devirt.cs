using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

abstract class GenericBase<T>
{
    public virtual string Describe(T value) => "base:" + value;
}

sealed class IntDerived : GenericBase<int>
{
    public override string Describe(int value) => "int:" + (value * 2);
}

sealed class StringDerived : GenericBase<string>
{
    public override string Describe(string value) => "str:" + value.ToUpperInvariant();
}

sealed class MiniWriter : StringWriter
{
    public override void Write(string? value) => base.Write("[" + value + "]");
}

sealed class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Dot(double[] a, double[]? b, int n)
    {
        double sum = 0;
        for (int i = 0; i < n; i++) sum += a[i] * b![i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SumOffset(int[] a, int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++) sum += a[i + 1];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ScanDown(int[] a, int start, int target)
    {
        int j = start;
        while (a[j] > target) j--;
        return j;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string CallIntBase(GenericBase<int> g, int v) => g.Describe(v);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string CallStringBase(GenericBase<string> g, string v) => g.Describe(v);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteViaTextWriter(TextWriter w, string s) => w.WriteLine(s);

    static void Main()
    {
        double[] a = [1, 2, 3, 4];
        double[] b = [10, 20, 30, 40];
        Console.WriteLine(Dot(a, b, 4));
        Console.WriteLine(Dot(a, b, 0));
        Console.WriteLine(Dot(a, null, 0));
        try { Dot(a, null, 2); Console.WriteLine("FAIL_NULL"); }
        catch (NullReferenceException) { Console.WriteLine("null_ok"); }
        try { Dot(a, b, 5); Console.WriteLine("FAIL_OOB"); }
        catch (IndexOutOfRangeException) { Console.WriteLine("oob_ok"); }

        int[] seq = [10, 20, 30, 40];
        Console.WriteLine(SumOffset(seq, 3));
        try { SumOffset(seq, 4); Console.WriteLine("FAIL_OFF"); }
        catch (IndexOutOfRangeException) { Console.WriteLine("off_ok"); }

        int[] sorted = [1, 3, 5, 7, 9];
        Console.WriteLine(ScanDown(sorted, 4, 4));
        try { ScanDown(sorted, 5, 0); Console.WriteLine("FAIL_DEC_INIT"); }
        catch (IndexOutOfRangeException) { Console.WriteLine("dec_init_ok"); }
        try { ScanDown(sorted, 4, 0); Console.WriteLine("FAIL_DEC_NEG"); }
        catch (IndexOutOfRangeException) { Console.WriteLine("dec_neg_ok"); }

        long sum = 0;
        Parallel.For(0, 500, i => Interlocked.Add(ref sum, i));
        Console.WriteLine(sum);

        int[] nums = [2, 4, 6, 8, 10];
        long fsum = 0;
        Parallel.ForEach(nums, x => Interlocked.Add(ref fsum, x * x));
        Console.WriteLine(fsum);

        try
        {
            Parallel.For(0, 100, i =>
            {
                if (i == 42) throw new InvalidOperationException("boom");
            });
            Console.WriteLine("FAIL_PAR");
        }
        catch (AggregateException) { Console.WriteLine("par_ex_ok"); }

        Console.WriteLine(CallIntBase(new IntDerived(), 7));
        Console.WriteLine(CallStringBase(new StringDerived(), "hi"));

        using TextWriter tw = new MiniWriter();
        tw.Write("devirt");
        Console.WriteLine(tw.ToString());

        using var sw = new StringWriter();
        WriteViaTextWriter(sw, "sw_line");
        Console.WriteLine(sw.ToString().Trim());
        WriteViaTextWriter(Console.Out, "console_line");
    }
}
