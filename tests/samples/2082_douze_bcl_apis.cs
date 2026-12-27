using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async IAsyncEnumerable<int> RangeAsync(int count)
    {
        for (int i = 1; i <= count; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    static string JoinRanges(ReadOnlySpan<char> src, ReadOnlySpan<char> seps)
    {
        var parts = new List<string>();
        foreach (var r in src.SplitAny(seps))
            parts.Add(src[r].ToString());
        return string.Join("|", parts);
    }

    static async Task Main()
    {
        // 1. Parallel.ForEachAsync<T>(IAsyncEnumerable<T>, ...) (all 3 overloads + pre-canceled)
        int sum1 = 0;
        await Parallel.ForEachAsync(RangeAsync(10), (x, _) =>
        {
            Interlocked.Add(ref sum1, x);
            return ValueTask.CompletedTask;
        });
        int sum2 = 0;
        await Parallel.ForEachAsync(RangeAsync(5), CancellationToken.None, async (x, _) =>
        {
            await Task.Yield();
            Interlocked.Add(ref sum2, x);
        });
        int sum3 = 0;
        await Parallel.ForEachAsync(RangeAsync(8), new ParallelOptions { MaxDegreeOfParallelism = 3 }, (x, _) =>
        {
            Interlocked.Add(ref sum3, x * x);
            return ValueTask.CompletedTask;
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceledTask = Parallel.ForEachAsync(RangeAsync(3), cts.Token, (_, _) => ValueTask.CompletedTask);
        Console.WriteLine($"fe={sum1},{sum2},{sum3},{canceledTask.IsCanceled}");

        // 2. MemoryExtensions.SplitAny<T>(ReadOnlySpan<T>, ReadOnlySpan<T>) & Count<T>(ReadOnlySpan<T>, ReadOnlySpan<T>)
        Console.WriteLine($"split={JoinRanges("a,b;c:d".AsSpan(), ",;:".AsSpan())}");
        Console.WriteLine($"splitEmpty={JoinRanges("a,b".AsSpan(), "".AsSpan())}");
        int[] nums = [1, 2, 3, 2, 4, 5, 2];
        int intParts = 0;
        foreach (var _ in nums.AsSpan().SplitAny(new[] { 2, 5 }.AsSpan())) intParts++;
        Console.WriteLine($"splitInt={intParts}");
        Console.WriteLine($"count={"ababa".AsSpan().Count("ab".AsSpan())},{"aaaa".AsSpan().Count("aa".AsSpan())},{"abc".AsSpan().Count("".AsSpan())},{"aba".AsSpan().Count("a".AsSpan())}");

        // 3. 0-arg instance System.Type.GetType()
        Console.WriteLine($"typeGetType={typeof(int).GetType().FullName}");

        // 4. Console.CancelKeyPress + ConsoleCancelEventArgs.Cancel
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; };
        Console.CancelKeyPress += handler;
        Console.CancelKeyPress -= handler;
        Console.WriteLine("cancel=ok");

        // 5. Array.FindIndex overloads + validation
        int[] data = [10, 20, 30, 20, 40];
        Console.WriteLine($"find={Array.FindIndex(data, x => x == 20)},{Array.FindIndex(data, 2, x => x == 20)},{Array.FindIndex(data, 2, 2, x => x == 20)},{Array.FindIndex(data, 0, 2, x => x == 40)}");
        try { Array.FindIndex(data, -1, 1, x => x == 10); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("findNeg=OOR"); }
        try { Array.FindIndex(data, 4, 2, x => x == 10); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("findCnt=OOR"); }

        // 6. BitConverter.ToHalf / GetBytes(Half) / TryWriteBytes(Span<byte>, Half)
        Half h = (Half)1.5f;
        byte[] hb = BitConverter.GetBytes(h);
        Span<byte> hs = stackalloc byte[2];
        bool hw = BitConverter.TryWriteBytes(hs, h);
        Console.WriteLine($"half={hw},{(float)BitConverter.ToHalf(hb, 0)},{(float)BitConverter.ToHalf(hs)}");

        // 7. Math.BigMul(ulong, ulong) & Math.BigMul(long, long)
        UInt128 um = Math.BigMul(ulong.MaxValue, 2UL);
        Int128 sm = Math.BigMul(long.MinValue, -2L);
        Console.WriteLine($"bigmul={um},{sm}");
    }
}
