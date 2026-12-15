// Regression and differential test for #902:
// - Race-free dirty-card skip in mark_card_atomic / card_dirty_slow / csrt_gc_write
//   (c->dirty & arena_dirty published before card_bits; g.large_dirty before g_large_cards);
// - Post-elision inlining of surviving csrt_gc_write fast paths across:
//   * old -> young hot stores on small reference arrays (multi-card 512B coverage + re-dirty after GC),
//   * old -> old stores, young -> young stores, and null overwrites,
//   * large reference arrays (> LargeLimit, 4 KiB g_large_cards slices),
//   * multi-threaded concurrent old -> young writes sharing chunks/cards and large-card slices.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

static class Program
{
    private sealed class Box
    {
        public readonly int Id;
        public readonly string Tag;
        public Box? Inner;

        public Box(int id, string tag, Box? inner = null)
        {
            Id = id;
            Tag = tag;
            Inner = inner;
        }
    }

    private sealed class Holder
    {
        public Box? A;
        public Box? B;
    }

    // ~8 KiB primitive array stays <= LARGE_LIMIT (8208 B), triggering natural minor GCs quickly
    // without allocating huge counts of objects under CSRT_GC_STRESS=1.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ChurnNursery(int blocks)
    {
        long acc = 0;
        for (int i = 0; i < blocks; i++)
        {
            var tmp = new byte[8192];
            tmp[0] = (byte)i;
            acc += tmp[0];
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillHotSameCard(Box?[] arr, Box youngA, Box youngB, int rounds)
    {
        int n = arr.Length;
        for (int r = 0; r < rounds; r++)
        {
            for (int i = 0; i < n; i++)
                arr[i] = ((i + r) & 1) == 0 ? youngA : youngB;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreFreshYoungIntoSmallOld(Box?[] oldArr, int offset, int count, int seed)
    {
        for (int i = 0; i < count; i++)
        {
            var leaf = new Box(seed + i, "L" + (i & 7));
            var outer = new Box(seed + i + 100, "O" + (i & 3), leaf);
            // Multiple stores per card; later stores hit already-dirty cards.
            oldArr[offset + i] = leaf;
            oldArr[offset + i] = outer;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClearSlots(Box?[] arr, int start, int count)
    {
        for (int i = 0; i < count; i++)
            arr[start + i] = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreFreshYoungIntoLargeOld(Box?[] largeArr, int stride, int count, int seed)
    {
        for (int i = 0; i < count; i++)
        {
            int idx = i * stride;
            var leaf = new Box(seed + i, "GL" + (i & 7));
            var outer = new Box(seed + i + 50, "GO" + (i & 3), leaf);
            // Hit consecutive entries in the same 4 KiB large-card page before jumping pages.
            largeArr[idx] = leaf;
            if (idx + 1 < largeArr.Length) largeArr[idx + 1] = outer;
            largeArr[idx] = outer;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumArray(Box?[] arr)
    {
        long sum = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            var b = arr[i];
            if (b != null)
                sum += b.Id + b.Tag.Length + (b.Inner != null ? b.Inner.Id + b.Inner.Tag.Length : 0);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long TestSmallArrayHotStores()
    {
        // 512 elements * 8 B + 16 B = 4112 B (arena chunk, spans 9 x 512B cards).
        var smallArr = new Box?[512];
        var oldA = new Box(10, "oldA");
        var oldB = new Box(20, "oldB");
        FillHotSameCard(smallArr, oldA, oldB, 4);

        // Promote smallArr, oldA, oldB to old generation.
        GC.Collect();

        // 1. Hot old -> old stores (vc->young == 0 fast path).
        FillHotSameCard(smallArr, oldA, oldB, 50);
        long oldToOldSum = SumArray(smallArr);

        // 2. Young -> young stores on fresh array and fresh holder.
        var youngArr = new Box?[16];
        var youngHolder = new Holder();
        for (int i = 0; i < 16; i++)
            youngArr[i] = new Box(i + 1, "yy");
        youngHolder.A = youngArr[0];
        youngHolder.B = youngArr[15];
        long yySum = SumArray(youngArr) + youngHolder.A!.Id + youngHolder.B!.Id;

        // 3. Hot old -> young stores across all 9 cards, then null overwrites and re-dirtying after GC.
        var youngA = new Box(30, "yA");
        var youngB = new Box(40, "yB");
        FillHotSameCard(smallArr, youngA, youngB, 100);
        long hotOldYoungSum = SumArray(smallArr);

        ClearSlots(smallArr, 0, smallArr.Length);
        GC.Collect(); // clears c->dirty and card_bits

        // Store fresh young objects (no stack/local retention) across multiple cards after STW cleared cards.
        StoreFreshYoungIntoSmallOld(smallArr, 0, 128, 1000);
        ChurnNursery(300);
        GC.Collect(0);
        long afterFirstMinor = SumArray(smallArr);

        // Overwrite a subset of slots with null, clear cards with GC, then re-dirty only the middle card.
        ClearSlots(smallArr, 32, 64);
        GC.Collect(0);
        StoreFreshYoungIntoSmallOld(smallArr, 48, 32, 2000);
        ChurnNursery(300);
        GC.Collect(0);
        long afterRedirty = SumArray(smallArr);

        return oldToOldSum + yySum + hotOldYoungSum + afterFirstMinor + afterRedirty;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long TestLargeArrayHotStores()
    {
        // 4096 elements * 8 B + 16 B = 32,784 B (> LARGE_LIMIT 8208 B -> LargeObject + g_large_cards).
        var largeArr = new Box?[4096];
        var oldVal = new Box(7, "oldLarge");
        largeArr[0] = oldVal;
        GC.Collect(); // clears g_large_cards and obj->dirty

        var youngA = new Box(11, "lyA");
        var youngB = new Box(13, "lyB");
        FillHotSameCard(largeArr, youngA, youngB, 20);
        long hotSum = SumArray(largeArr);

        ClearSlots(largeArr, 0, largeArr.Length);
        GC.Collect(); // clears g_large_cards

        // Dirty distinct 4 KiB slices (stride 512 * 8 = 4096 B) without retaining references on stack.
        StoreFreshYoungIntoLargeOld(largeArr, 256, 16, 3000);
        ChurnNursery(300);
        GC.Collect(0);
        long afterMinor1 = SumArray(largeArr);

        // Clear half the array, run GC to reset g_large_cards, then re-dirty only slice 3.
        ClearSlots(largeArr, 1024, 1024);
        GC.Collect(0);
        StoreFreshYoungIntoLargeOld(largeArr, 1, 64, 4000);
        // Also test Span.CopyTo (card_dirty_range_slow) into large old array.
        var src = new Box?[32];
        for (int i = 0; i < src.Length; i++)
            src[i] = new Box(5000 + i, "cp");
        src.AsSpan().CopyTo(largeArr.AsSpan(2048, 32));
        src = null;
        ChurnNursery(300);
        GC.Collect(0);
        long afterMinor2 = SumArray(largeArr);

        return hotSum + afterMinor1 + afterMinor2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConcurrentWorker(int tid, Box?[] sharedSmall, Box?[] sharedLarge)
    {
        // All 4 threads share card 0 of sharedSmall (offsets 0..15, 16..31, 32..47, 48..63)
        // and write across distinct 4 KiB slices of sharedLarge while contesting g.large_dirty / g_large_cards.
        int smallBase = tid * 16;
        int largeBase = tid * 1024;
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 16; i++)
            {
                var leaf = new Box(tid * 100 + round * 16 + i, "mt");
                var outer = new Box(tid * 200 + round * 16 + i, "MT", leaf);
                // Hammer the same card slot repeatedly before leaving the latest young object in place.
                for (int r = 0; r < 200; r++)
                    sharedSmall[smallBase + i] = (r & 1) == 0 ? leaf : outer;
                sharedSmall[smallBase + i] = outer;
            }
            for (int i = 0; i < 64; i++)
            {
                var item = new Box(tid * 500 + round * 64 + i, "lg");
                for (int r = 0; r < 50; r++)
                    sharedLarge[largeBase + i * 8] = item;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long TestConcurrentOldToYoung()
    {
        const int Workers = 4;
        var sharedSmall = new Box?[64];
        var sharedLarge = new Box?[4096];
        GC.Collect(); // both arrays become old with clean cards

        for (int phase = 0; phase < 3; phase++)
        {
            if (!OperatingSystem.IsWasi())
            {
                int done = 0;
                var threads = new Thread[Workers];
                for (int t = 0; t < Workers; t++)
                {
                    int id = t;
                    threads[t] = new Thread(() =>
                    {
                        ConcurrentWorker(id, sharedSmall, sharedLarge);
                        Interlocked.Increment(ref done);
                    });
                    threads[t].Start();
                }
                var gcThread = new Thread(() =>
                {
                    for (int k = 0; k < 4 && Volatile.Read(ref done) < Workers; k++)
                    {
                        GC.Collect(0);
                        Thread.Yield();
                    }
                });
                gcThread.Start();
                for (int t = 0; t < Workers; t++) threads[t].Join();
                gcThread.Join();
            }
            else
            {
                for (int t = 0; t < Workers; t++) ConcurrentWorker(t, sharedSmall, sharedLarge);
            }
            ChurnNursery(250);
            GC.Collect(0);
        }

        return SumArray(sharedSmall) + SumArray(sharedLarge);
    }

    static void Main()
    {
        long small = TestSmallArrayHotStores();
        long large = TestLargeArrayHotStores();
        long concurrent = TestConcurrentOldToYoung();
        Console.WriteLine($"small={small}");
        Console.WriteLine($"large={large}");
        Console.WriteLine($"concurrent={concurrent}");
    }
}
