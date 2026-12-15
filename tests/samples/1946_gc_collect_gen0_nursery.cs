// GC.Collect(0) collects young generation objects while preserving old-gen survivors,
// advances GC.CollectionCount(0), and leaves full collections to GC.Collect(1/2) and GC.Collect().
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Node
{
    public int Id;
    public Node? Child;
    public Node(int id, Node? child) { Id = id; Child = child; }
}

sealed class YoungPayload
{
    public readonly int Id;
    public readonly string Tag;
    public YoungPayload(int id) { Id = id; Tag = "y" + id; }
}

sealed class YoungFinalizable
{
    private readonly int _id;
    public YoungFinalizable(int id) => _id = id;
    ~YoungFinalizable() => FinalizerTracker.Record(_id);
}

static class FinalizerTracker
{
    public const int Count = 384;
    private static readonly int[] Seen = new int[Count];
    private static int _total;
    private static int _duplicates;

    public static void Record(int id)
    {
        if ((uint)id < Count)
        {
            if (Interlocked.Exchange(ref Seen[id], 1) != 0)
                Interlocked.Increment(ref _duplicates);
            Interlocked.Increment(ref _total);
        }
    }

    public static int Total => Volatile.Read(ref _total);
    public static int Duplicates => Volatile.Read(ref _duplicates);
}

static class Program
{
    static long s_sink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ScrubStack()
    {
        Span<long> words = stackalloc long[4096];
        words.Fill(1);
        s_sink += words[123];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Node?[] BuildOldHeap(int count, out WeakReference[] oldWeak)
    {
        var nodes = new Node?[count];
        for (int i = 0; i < count; i++)
            nodes[i] = new Node(i, null);
        oldWeak = new WeakReference[8];
        for (int i = 0; i < oldWeak.Length; i++)
            oldWeak[i] = new WeakReference(nodes[i * 17]!);
        return nodes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateYoungWeakRefs(WeakReference[] refs)
    {
        for (int i = 0; i < refs.Length; i++)
        {
            var p = new YoungPayload(i);
            refs[i] = new WeakReference(p);
            s_sink += p.Id;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateFinalizableYoung(int count)
    {
        for (int i = 0; i < count; i++)
        {
            var f = new YoungFinalizable(i);
            s_sink += f.GetHashCode() & 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MutateOldToYoung(Node?[] oldNodes)
    {
        for (int i = 0; i < oldNodes.Length; i += 4)
            oldNodes[i]!.Child = new Node(i * 10 + 7, null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ChurnYoung(int rounds)
    {
        long sum = 0;
        for (int r = 0; r < rounds; r++)
        {
            var p = new YoungPayload(r);
            sum += p.Id + p.Tag.Length;
        }
        return sum;
    }

    static int CountAlive(WeakReference[] refs)
    {
        int alive = 0;
        foreach (var r in refs)
            if (r.IsAlive) alive++;
        return alive;
    }

    static void Main()
    {
        const int OldCount = 512;
        var oldNodes = BuildOldHeap(OldCount, out var oldWeak);
        GC.Collect();

        int c0Before = GC.CollectionCount(0);
        int c2Before = GC.CollectionCount(2);
        for (int i = 0; i < 5; i++)
        {
            s_sink += ChurnYoung(64);
            GC.Collect(0);
        }
        int c0After = GC.CollectionCount(0);
        int c2After = GC.CollectionCount(2);
        Console.WriteLine($"gen0 advanced: {c0After - c0Before >= 5}");
        Console.WriteLine($"gen0 >= gen2: {c0After >= c2After && c2After >= c2Before}");
        Console.WriteLine($"old weak alive: {CountAlive(oldWeak) == oldWeak.Length}");

        // Old-to-young references stored into old-gen nodes must survive GC.Collect(0).
        MutateOldToYoung(oldNodes);
        ScrubStack();
        for (int i = 0; i < 3; i++)
        {
            s_sink += ChurnYoung(64);
            GC.Collect(0);
        }
        long childSum = 0;
        for (int i = 0; i < OldCount; i += 4)
            childSum += oldNodes[i]!.Child!.Id;
        Console.WriteLine($"old-to-young sum: {childSum}");

        // Dead young objects are reclaimed by GC.Collect(0).
        var youngWeak = new WeakReference[384];
        AllocateYoungWeakRefs(youngWeak);
        ScrubStack();
        GC.Collect(0);
        Console.WriteLine($"young weak mostly cleared: {CountAlive(youngWeak) <= youngWeak.Length / 4}");

        // Dead finalizable young objects are queued by GC.Collect(0) and drained by WaitForPendingFinalizers.
        AllocateFinalizableYoung(FinalizerTracker.Count);
        ScrubStack();
        GC.Collect(0);
        GC.WaitForPendingFinalizers();
        Console.WriteLine($"young finalized after gen0: {FinalizerTracker.Total >= FinalizerTracker.Count * 3 / 4 && FinalizerTracker.Total <= FinalizerTracker.Count}");
        GC.Collect(2);
        GC.WaitForPendingFinalizers();
        Console.WriteLine($"young finalized after gen2: {FinalizerTracker.Total >= FinalizerTracker.Count * 3 / 4 && FinalizerTracker.Total <= FinalizerTracker.Count}, dupes: {FinalizerTracker.Duplicates}");

        // Higher generations and parameterless GC.Collect() advance CollectionCount(1/2).
        int c1Before = GC.CollectionCount(1);
        GC.Collect(1);
        Console.WriteLine($"gen1 advanced: {GC.CollectionCount(1) > c1Before && GC.CollectionCount(0) > c0After}");

        int c2Mid = GC.CollectionCount(2);
        GC.Collect(2);
        Console.WriteLine($"gen2 advanced: {GC.CollectionCount(2) > c2Mid}");

        int c2BeforeFull = GC.CollectionCount(2);
        GC.Collect();
        Console.WriteLine($"full collect advanced: {GC.CollectionCount(2) > c2BeforeFull}");

        int c2BeforeOver = GC.CollectionCount(2);
        GC.Collect(99);
        Console.WriteLine($"gen99 advanced: {GC.CollectionCount(2) > c2BeforeOver}");

        // Overload modes and argument validation.
        int c0ModeBefore = GC.CollectionCount(0);
        GC.Collect(0, GCCollectionMode.Default);
        GC.Collect(0, GCCollectionMode.Forced);
        GC.Collect(0, GCCollectionMode.Optimized);
        GC.Collect(0, GCCollectionMode.Forced, blocking: false);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Console.WriteLine($"modes ok: {GC.CollectionCount(0) - c0ModeBefore >= 5}");

        try { GC.Collect(-1); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine($"collect(-1): {e.ParamName}: {e.Message}"); }

        try { GC.Collect(-1, GCCollectionMode.Forced, true, false); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine($"collect(-1,4): {e.ParamName}: {e.Message}"); }

        try { GC.Collect(0, (GCCollectionMode)(-1)); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine($"mode(-1): {e.ParamName}: {e.Message}"); }

        try { GC.Collect(0, (GCCollectionMode)4); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine($"mode(4): {e.ParamName}: {e.Message}"); }

        try { GC.CollectionCount(-1); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine($"count(-1): {e.ParamName}: {e.Message}"); }

        GC.KeepAlive(oldNodes);
        GC.KeepAlive(oldWeak);
        GC.KeepAlive(youngWeak);
        Console.WriteLine(s_sink != 0);
    }
}
