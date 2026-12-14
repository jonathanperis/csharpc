// Regression (#859): Array.Sort (csrt_array_introsort) must keep moved elements GC-rooted while
// the user comparer runs (both <= 64 B stack scratch and > 64 B GC-allocated scratch), unwind
// cleanly when the comparer throws, and throw ArgumentException on non-transitive comparers
// instead of reading out of bounds.
using System;
using System.Runtime.CompilerServices;

sealed class SortItem
{
    public int Key;
    public string Label;
    public SortItem(int key, string label) { Key = key; Label = label; }
}

struct BigRefStruct
{
    public long A, B, C, D, E, F, G, H;
    public string Tag;
    public SortItem? Payload;
    public int Key => (int)A;
}

static class Program
{
    private static long s_trashSink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChurnAndCollect(int seed)
    {
        for (int i = 0; i < 64; i++)
        {
            var s = new string('x', 24 + (i & 15));
            s_trashSink += s.Length + seed;
        }
        GC.Collect();
    }

    static void TestSmallInsertionSortUnderGc()
    {
        // n <= 16 goes directly to insertion_sort, which moves elements into tmp2 and overwrites
        // their array slots before calling the user comparer.
        var arr = new SortItem[14];
        for (int i = 0; i < arr.Length; i++)
        {
            int k = arr.Length - 1 - i;
            arr[i] = new SortItem(k, "item-" + k);
        }
        int calls = 0;
        Array.Sort(arr, (a, b) =>
        {
            if ((++calls & 3) == 0) ChurnAndCollect(calls);
            return a.Key.CompareTo(b.Key);
        });
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].Key != i || arr[i].Label != "item-" + i)
                throw new Exception("corrupted item at " + i);
        }
        Console.WriteLine($"insertion={arr.Length}:{arr[0].Label}:{arr[^1].Label}");
    }

    static void TestLargerSortAndHeapSortUnderGc()
    {
        // Large enough to exercise pick_pivot_and_partition + insertion_sort.
        var arr = new SortItem[40];
        for (int i = 0; i < arr.Length; i++)
        {
            int k = (i * 17 + 13) % arr.Length;
            arr[i] = new SortItem(k, "node-" + k);
        }
        int calls = 0;
        Array.Sort(arr, (a, b) =>
        {
            if ((++calls & 15) == 0) ChurnAndCollect(calls);
            return a.Key.CompareTo(b.Key);
        });
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].Key != i || arr[i].Label != "node-" + i)
                throw new Exception("corrupted large-sort item at " + i);
        }
        Console.WriteLine($"introsort={arr.Length}:{arr[0].Label}:{arr[^1].Label}");
    }

    static void TestBigStructOver64BytesUnderGc()
    {
        // sizeof(BigRefStruct) > 64 bytes: exercises GC-allocated scratch array path.
        var arr = new BigRefStruct[20];
        for (int i = 0; i < arr.Length; i++)
        {
            int k = arr.Length - 1 - i;
            arr[i] = new BigRefStruct
            {
                A = k,
                B = k * 2,
                C = k,
                D = k,
                E = k,
                F = k,
                G = k,
                H = k * 3,
                Tag = "big-" + k,
                Payload = new SortItem(k, "pay-" + k),
            };
        }
        int calls = 0;
        Array.Sort(arr, (a, b) =>
        {
            if ((++calls & 7) == 0) ChurnAndCollect(calls);
            return a.Key.CompareTo(b.Key);
        });
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].Key != i || arr[i].B != i * 2 || arr[i].C + arr[i].D + arr[i].E + arr[i].F + arr[i].G != i * 5 ||
                arr[i].H != i * 3 || arr[i].Tag != "big-" + i || arr[i].Payload?.Label != "pay-" + i)
                throw new Exception("corrupted big struct at " + i);
        }
        Console.WriteLine($"bigstruct={arr.Length}:{arr[0].Tag}:{arr[^1].Payload!.Label}");
    }

    static void TestNonTransitiveComparer()
    {
        var arr = new int[32];
        for (int i = 0; i < arr.Length; i++) arr[i] = i;
        try
        {
            Array.Sort(arr, (a, b) => -1);
            Console.WriteLine("badcmp=unexpected-ok");
        }
        catch (ArgumentException)
        {
            Console.WriteLine("badcmp=ArgumentException");
        }
    }

    static void TestThrowingComparerUnwind()
    {
        var small = new SortItem[24];
        for (int i = 0; i < small.Length; i++) small[i] = new SortItem(24 - i, "t-" + i);
        int count = 0;
        try
        {
            Array.Sort(small, (a, b) =>
            {
                if (++count == 5) throw new InvalidOperationException("stop");
                return a.Key.CompareTo(b.Key);
            });
            Console.WriteLine("throw=unexpected-ok");
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine($"throw={ex.Message}");
        }
    }

    static void Main()
    {
        TestSmallInsertionSortUnderGc();
        TestLargerSortAndHeapSortUnderGc();
        TestBigStructOver64BytesUnderGc();
        TestNonTransitiveComparer();
        TestThrowingComparerUnwind();
        if (s_trashSink == 0) Console.WriteLine("sink=0");
    }
}
