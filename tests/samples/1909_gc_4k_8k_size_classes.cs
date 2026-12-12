using System;
using System.Runtime.CompilerServices;
using System.Threading;

// Regression for #803: 3-8 KiB GC chunk size classes (3072, 4112, 6144, 8208 B) and
// 8-slot refill in claim_word, including interior pointers (Memory<byte> slices),
// reference-bearing arrays, multi-threaded slab churn, and the > 8208 B large-object boundary.

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string MakeTag(string kind, int n) => string.Concat(kind, ":", n.ToString());

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Memory<byte> MakeSlicedBuffer(int size, int sliceOffset, byte seed)
    {
        var buf = new byte[size];
        buf[0] = seed;
        buf[sliceOffset] = (byte)(seed + 1);
        buf[size - 1] = (byte)(seed + 2);
        return buf.AsMemory(sliceOffset, 16);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateChurn()
    {
        for (int i = 0; i < 600; i++)
        {
            var a = new byte[4096];
            a[0] = (byte)i;
            var b = new byte[8192];
            b[8191] = (byte)i;
        }
    }

    static void Main()
    {
        // Keep only interior Memory<byte> slices alive for every new class + the >8208 boundary.
        int[] byteSizes = [2500, 4096, 5500, 8192, 8200, 12000];
        var slices = new Memory<byte>[byteSizes.Length];
        for (int i = 0; i < byteSizes.Length; i++)
            slices[i] = MakeSlicedBuffer(byteSizes[i], byteSizes[i] - 32, (byte)(10 + i * 7));

        // Reference arrays landing in 3072, 4112, 6144, 8208, and >8208 B.
        int[] refCounts = [300, 500, 700, 1020, 1030];
        var refArrays = new string[refCounts.Length][];
        for (int i = 0; i < refCounts.Length; i++)
        {
            var arr = new string[refCounts[i]];
            arr[0] = MakeTag("first", i);
            arr[arr.Length - 1] = MakeTag("last", refCounts[i]);
            refArrays[i] = arr;
        }

        // Multi-threaded 4 KiB / 8 KiB churn sharing 256 KiB chunks via 8-slot claim_word refills.
        long[] threadSums = new long[4];
        var threads = new Thread[4];
        for (int t = 0; t < threads.Length; t++)
        {
            int tid = t;
            threads[t] = new Thread(() =>
            {
                long sum = 0;
                var live4k = new byte[64][];
                var live8k = new byte[32][];
                for (int round = 0; round < 120; round++)
                {
                    var b4 = new byte[4096];
                    b4[0] = (byte)(tid + 1);
                    b4[4095] = (byte)(round & 0xFF);
                    live4k[round % live4k.Length] = b4;

                    var b8 = new byte[8192];
                    b8[0] = (byte)(tid + 2);
                    b8[8191] = (byte)(round & 0xFF);
                    live8k[round % live8k.Length] = b8;

                    if (round % 30 == 29) GC.Collect();
                }
                for (int i = 0; i < live4k.Length; i++) sum += live4k[i][0] + live4k[i][4095];
                for (int i = 0; i < live8k.Length; i++) sum += live8k[i][0] + live8k[i][8191];
                threadSums[tid] = sum;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();

        for (int r = 0; r < 3; r++)
        {
            AllocateChurn();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        for (int i = 0; i < slices.Length; i++)
        {
            var span = slices[i].Span;
            Console.WriteLine($"slice[{i}]={byteSizes[i]}:{span[0]}");
        }
        for (int i = 0; i < refArrays.Length; i++)
        {
            var arr = refArrays[i];
            Console.WriteLine($"refs[{i}]={arr[0]},{arr[arr.Length - 1]}");
        }
        Console.WriteLine($"threads={threadSums[0]},{threadSums[1]},{threadSums[2]},{threadSums[3]}");
    }
}
