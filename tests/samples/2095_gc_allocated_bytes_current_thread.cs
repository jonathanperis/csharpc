// Regression sample for System.GC.GetAllocatedBytesForCurrentThread().
// Checks monotonicity, per-object small allocation tracking, large allocations,
// behavior across GC.Collect(), and isolation from another thread's allocations.
using System;
using System.Threading;

static class Program
{
    private static object[] s_keep = [];

    private sealed class Box
    {
        public readonly int Value;
        public Box(int value) => Value = value;
    }

    static void Main()
    {
        s_keep = new object[8];
        long initial = GC.GetAllocatedBytesForCurrentThread();
        bool nonNegative = initial >= 0;

        bool allIncreased = true;
        long prev = initial;
        for (int i = 0; i < s_keep.Length; i++)
        {
            s_keep[i] = new Box(i);
            long cur = GC.GetAllocatedBytesForCurrentThread();
            if (cur <= prev) allIncreased = false;
            prev = cur;
        }

        long beforeLarge = GC.GetAllocatedBytesForCurrentThread();
        byte[] large = new byte[256 * 1024];
        large[0] = 1;
        long afterLarge = GC.GetAllocatedBytesForCurrentThread();
        bool largeTracked = (afterLarge - beforeLarge) >= 256 * 1024;
        GC.KeepAlive(large);

        GC.Collect();
        long afterGc = GC.GetAllocatedBytesForCurrentThread();
        bool monotonicAcrossGc = afterGc >= afterLarge;

        long workerDelta = -1;
        var worker = new Thread(() =>
        {
            long w0 = GC.GetAllocatedBytesForCurrentThread();
            byte[] buf = new byte[256 * 1024];
            buf[0] = 42;
            long w1 = GC.GetAllocatedBytesForCurrentThread();
            workerDelta = w1 - w0;
            GC.KeepAlive(buf);
        });
        worker.Start();
        long mainBeforeJoin = GC.GetAllocatedBytesForCurrentThread();
        worker.Join();
        long mainAfterJoin = GC.GetAllocatedBytesForCurrentThread();
        bool isolated = workerDelta >= 256 * 1024 && (mainAfterJoin - mainBeforeJoin) < 65536 && mainAfterJoin >= mainBeforeJoin;

        Console.WriteLine($"nonNegative={nonNegative}");
        Console.WriteLine($"allIncreased={allIncreased}");
        Console.WriteLine($"largeTracked={largeTracked}");
        Console.WriteLine($"monotonicAcrossGc={monotonicAcrossGc}");
        Console.WriteLine($"isolated={isolated}");
    }
}
