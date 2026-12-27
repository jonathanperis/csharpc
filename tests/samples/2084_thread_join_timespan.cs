// Regression sample for System.Threading.Thread.Join(TimeSpan).
// Checks receiver/timeout evaluation order, ArgumentOutOfRangeException, ThreadStateException,
// false on timeout while running, and true once completed.
using System;
using System.Threading;

static class Program
{
    static TimeSpan SideEffectTimeout()
    {
        Console.WriteLine("timeout evaluated");
        return TimeSpan.FromMilliseconds(5);
    }

    static void Main()
    {
        Thread? nullThread = null;
        try
        {
            nullThread!.Join(SideEffectTimeout());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"null: {ex.GetType().Name}");
        }

        var unstarted = new Thread(() => { });
        foreach (double ms in new[] { -2.0, (double)int.MaxValue + 1.0 })
        {
            try
            {
                unstarted.Join(TimeSpan.FromMilliseconds(ms));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"oor({ms}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        try
        {
            unstarted.Join(Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"unstarted: {ex.GetType().Name}: {ex.Message}");
        }

        using var started = new ManualResetEventSlim(false);
        using var gate = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            started.Set();
            gate.Wait();
        });
        worker.Start();
        started.Wait();
        Console.WriteLine($"joinZeroWhileBlocked={worker.Join(TimeSpan.Zero)}");
        Console.WriteLine($"join15msWhileBlocked={worker.Join(TimeSpan.FromMilliseconds(15))}");
        gate.Set();
        Console.WriteLine($"join10sAfterRelease={worker.Join(TimeSpan.FromSeconds(10))}");
        Console.WriteLine($"joinZeroAfterDone={worker.Join(TimeSpan.Zero)}");
        Console.WriteLine($"joinInfAfterDone={worker.Join(Timeout.InfiniteTimeSpan)}");
    }
}
