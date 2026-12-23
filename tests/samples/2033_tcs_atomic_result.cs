using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

struct BigResult
{
    public long A, B, C, D, E, F, G, H, I;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void NullSetInt(TaskCompletionSource<int>? tcs) => tcs!.SetResult(1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool NullTrySetString(TaskCompletionSource<string>? tcs) => tcs!.TrySetResult("x");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int DefaultSmallValueTask() => default(ValueTask<int>).GetAwaiter().GetResult();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static BigResult DefaultLargeValueTask() => default(ValueTask<BigResult>).GetAwaiter().GetResult();

    static int Main()
    {
        // Value type SetResult / double SetResult / TrySetResult
        var tcsInt = new TaskCompletionSource<int>();
        tcsInt.SetResult(42);
        Console.WriteLine($"int set: {tcsInt.Task.Result}");
        try
        {
            tcsInt.SetResult(99);
            Console.WriteLine("int double: FAIL");
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine($"int double: IOE kept={tcsInt.Task.Result}");
        }
        Console.WriteLine($"int try2: {tcsInt.TrySetResult(123)} kept={tcsInt.Task.Result}");

        // Reference type TrySetResult / SetResult
        var tcsStr = new TaskCompletionSource<string>();
        Console.WriteLine($"str try1: {tcsStr.TrySetResult("first")}");
        Console.WriteLine($"str try2: {tcsStr.TrySetResult("second")} val={tcsStr.Task.Result}");

        // Struct containing references
        var tcsPair = new TaskCompletionSource<(int, string)>();
        Console.WriteLine($"pair try1: {tcsPair.TrySetResult((7, "ok"))} val={tcsPair.Task.Result.Item1}:{tcsPair.Task.Result.Item2}");

        // Null TCS checks
        try { NullSetInt(null); Console.WriteLine("null set: FAIL"); }
        catch (NullReferenceException) { Console.WriteLine("null set: NRE"); }
        try { NullTrySetString(null); Console.WriteLine("null try: FAIL"); }
        catch (NullReferenceException) { Console.WriteLine("null try: NRE"); }

        // default(ValueTask<T>) null task path (small <= 64 B and large > 64 B)
        var smallDef = DefaultSmallValueTask();
        var largeDef = DefaultLargeValueTask();
        Console.WriteLine($"vt default: small={smallDef} large={largeDef.A},{largeDef.I}");

        // Concurrent TrySetResult race: exactly 1 winner, every reader observes the winner's value.
        int allOk = 1;
        for (int round = 0; round < 50; round++)
        {
            var tcs = new TaskCompletionSource<string>();
            using var gate = new ManualResetEventSlim(false);
            const int threads = 4;
            var workers = new Thread[threads];
            int wins = 0;
            string? winnerVal = null;
            for (int i = 0; i < threads; i++)
            {
                string tag = $"winner-{round}-{i}";
                workers[i] = new Thread(() =>
                {
                    gate.Wait();
                    if (tcs.TrySetResult(tag))
                    {
                        Interlocked.Increment(ref wins);
                        winnerVal = tag;
                    }
                });
                workers[i].Start();
            }
            gate.Set();
            foreach (var w in workers) w.Join();
            string observed = tcs.Task.Result;
            if (wins != 1 || winnerVal is null || observed != winnerVal)
            {
                allOk = 0;
                Console.WriteLine($"race FAIL round={round} wins={wins} winner={winnerVal} observed={observed}");
                break;
            }
        }
        Console.WriteLine($"race 50x4: {(allOk == 1 ? "OK" : "FAIL")}");
        return 0;
    }
}
