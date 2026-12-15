using System;
using System.Runtime.CompilerServices;
using System.Threading;

// Regression for #901: small-object size classes extended from 8208 B to 65552 B (12304..65552 B),
// exact slot_of interior-pointer lookup across 32 KiB / 64 KiB slots, NurseryBarrierElision
// LargeLimit parity, and large-object (> 65552 B) OS allocation/zeroing outside g.lock.

static class Program
{
    sealed class Tag(int id, string text)
    {
        public readonly int Id = id;
        public readonly string Text = text;
    }

    static long s_sink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long CheckZeroInitialized(int[] lengths)
    {
        long bad = 0;
        foreach (int len in lengths)
        {
            for (int r = 0; r < 6; r++)
            {
                var buf = new byte[len];
                if (buf[0] != 0 || buf[len >> 1] != 0 || buf[len - 1] != 0) bad++;
                buf[0] = (byte)(r + 1);
                buf[len - 1] = (byte)(len ^ r);
                s_sink += buf[0] + buf[len - 1];

                var uninit = GC.AllocateUninitializedArray<byte>(len);
                uninit[0] = (byte)(r + 3);
                uninit[len - 1] = (byte)(len + r);
                s_sink += uninit[0] + uninit[len - 1];
            }
        }
        return bad;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ChurnBytes(int len, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            var tmp = new byte[len];
            tmp[0] = (byte)(i + 1);
            tmp[len - 1] = (byte)(i + 2);
            sum += tmp[0] + tmp[len - 1];
        }
        return sum;
    }

    // Holds only an interior ref to the last byte (and a slice near the end) across GC + churn
    // in the same size class, exercising slot_of() at slot end boundaries up to 65552 B.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long KeepInteriorTail(int len, int seed)
    {
        var arr = new byte[len];
        arr[0] = (byte)seed;
        arr[len - 2] = (byte)(seed + 11);
        arr[len - 1] = (byte)(seed + 29);
        ref byte last = ref arr[len - 1];
        Memory<byte> slice = arr.AsMemory(len - 2, 2);
        arr = null!;

        s_sink += ChurnBytes(len, 12);
        GC.Collect();
        s_sink += ChurnBytes(len + 16, 8);
        GC.Collect();
        return last + slice.Span[0] + slice.Span[1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ScrubStack()
    {
        Span<long> pad = stackalloc long[256];
        pad.Fill(0x55AA55AA55AA55AA);
        s_sink += pad[128];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Tag?[] MakeRefArray(int len, int seed)
    {
        // Fresh allocation with immediate stores at [0], [len/2], [len-1] (covers NurseryBarrierElision).
        var arr = new Tag?[len];
        arr[0] = new Tag(seed, "head-" + seed);
        arr[len >> 1] = new Tag(seed + 1, "mid-" + seed);
        arr[len - 1] = new Tag(seed + 2, "tail-" + seed);
        return arr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MutateOldRefArray(Tag?[] arr, int seed)
    {
        int len = arr.Length;
        arr[1] = new Tag(seed + 10, "young-a-" + seed);
        arr[(len >> 1) + 1] = new Tag(seed + 11, "young-b-" + seed);
        arr[len - 2] = new Tag(seed + 12, "young-c-" + seed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long VerifyRefArray(Tag?[] arr, int seed)
    {
        int len = arr.Length;
        long sum = 0;
        Tag? t0 = arr[0], tm = arr[len >> 1], tl = arr[len - 1];
        Tag? t1 = arr[1], tm1 = arr[(len >> 1) + 1], tl1 = arr[len - 2];
        if (t0 == null || t0.Id != seed || t0.Text != "head-" + seed) return -1_000_000_000L;
        if (tm == null || tm.Id != seed + 1 || tm.Text != "mid-" + seed) return -1_000_000_000L;
        if (tl == null || tl.Id != seed + 2 || tl.Text != "tail-" + seed) return -1_000_000_000L;
        if (t1 == null || t1.Id != seed + 10 || t1.Text != "young-a-" + seed) return -1_000_000_000L;
        if (tm1 == null || tm1.Id != seed + 11 || tm1.Text != "young-b-" + seed) return -1_000_000_000L;
        if (tl1 == null || tl1.Id != seed + 12 || tl1.Text != "young-c-" + seed) return -1_000_000_000L;
        sum += t0.Id + tm.Id + tl.Id + t1.Id + tm1.Id + tl1.Id;
        return sum;
    }

    static long RunWorker(int tid)
    {
        int[] sizes = [8192, 16384, 32768, 65536, 131072, 262144];
        var liveBytes = new byte[sizes.Length][];
        var liveRefs = new Tag?[4][];
        long sum = 0;
        long bad = 0;

        for (int round = 0; round < 16; round++)
        {
            for (int i = 0; i < sizes.Length; i++)
            {
                int len = sizes[i];
                var b = new byte[len];
                if (b[0] != 0 || b[len - 1] != 0) bad++;
                b[0] = (byte)(tid + 1 + i);
                b[len - 1] = (byte)(round + i * 7);
                liveBytes[i] = b;
            }

            int refLen = (round & 1) == 0 ? 2048 : 16384; // 16 KiB (tl_cache) vs 128 KiB (large)
            int slot = round % liveRefs.Length;
            var ra = MakeRefArray(refLen, tid * 1000 + round * 20);
            MutateOldRefArray(ra, tid * 1000 + round * 20);
            liveRefs[slot] = ra;

            if (round % 5 == 4) GC.Collect();
        }

        for (int i = 0; i < liveBytes.Length; i++)
        {
            var b = liveBytes[i];
            sum += b[0] + b[b.Length - 1];
        }
        for (int i = 0; i < liveRefs.Length; i++)
        {
            int round = 12 + i;
            sum += VerifyRefArray(liveRefs[i]!, tid * 1000 + round * 20);
        }
        return bad * 1_000_000_000L + sum;
    }

    static void Main()
    {
        int[] byteSizes = [8192, 8200, 12288, 16384, 24576, 32768, 49152, 65536, 65540, 131072, 262144];
        long zeroBad = CheckZeroInitialized(byteSizes);

        long interiorSum = 0;
        for (int i = 0; i < byteSizes.Length; i++)
            interiorSum += KeepInteriorTail(byteSizes[i], 10 + i * 5);

        int[] refCounts = [2048, 4096, 6144, 8192, 16384, 32768];
        var oldRefs = new Tag?[refCounts.Length][];
        for (int i = 0; i < refCounts.Length; i++)
            oldRefs[i] = MakeRefArray(refCounts[i], 100 + i * 30);

        GC.Collect(); // promote oldRefs to old under --gc-nursery
        for (int i = 0; i < refCounts.Length; i++)
            MutateOldRefArray(oldRefs[i], 100 + i * 30);
        ScrubStack();

        // Churn in 16..128 KiB classes so minor collections run while oldRefs hold old->young edges.
        s_sink += ChurnBytes(16384, 200);
        s_sink += ChurnBytes(32768, 100);
        s_sink += ChurnBytes(65536, 50);
        s_sink += ChurnBytes(131072, 16);
        GC.Collect();

        long refSum = 0;
        for (int i = 0; i < refCounts.Length; i++)
            refSum += VerifyRefArray(oldRefs[i], 100 + i * 30);

        long[] threadResults = new long[4];
        if (!OperatingSystem.IsWasi())
        {
            var threads = new Thread[4];
            for (int t = 0; t < threads.Length; t++)
            {
                int tid = t;
                threads[t] = new Thread(() => threadResults[tid] = RunWorker(tid));
                threads[t].Start();
            }
            foreach (var th in threads) th.Join();
        }
        else
        {
            for (int t = 0; t < 4; t++) threadResults[t] = RunWorker(t);
        }

        Console.WriteLine($"zeroBad={zeroBad}");
        Console.WriteLine($"interior={interiorSum}");
        Console.WriteLine($"refs={refSum}");
        Console.WriteLine($"threads={threadResults[0]},{threadResults[1]},{threadResults[2]},{threadResults[3]}");
        Console.WriteLine($"sinkOk={s_sink > 0}");
    }
}
