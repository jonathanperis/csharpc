// Concurrent GC regression (#818): sustained reference mutation across multiple threads (bounded
// pre-cleaning and preserve_most barrier register preservation), non-escaping allocations (HeapToStack
// under --gc-concurrent), ref-struct stack writes, and explicit GC.Collect() during active mutation.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class BoxedVal
{
    public int Value;
    public BoxedVal? Next;
    public string? Tag;
    public BoxedVal(int value, BoxedVal? next, string? tag) { Value = value; Next = next; Tag = tag; }
}

ref struct RefPair
{
    public BoxedVal? First;
    public BoxedVal? Second;
    public Span<BoxedVal?> Window;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Assign(BoxedVal a, BoxedVal b, Span<BoxedVal?> window)
    {
        First = a;
        Second = b;
        Window = window;
        if (window.Length >= 2)
        {
            window[0] = a;
            window[1] = b;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Checksum() => (First?.Value ?? 0) + (Second?.Value ?? 0) * 3 + (Window.Length > 0 ? (Window[0]?.Value ?? 0) : 0);
}

static class Program
{
    private static readonly string[] s_tags = ["alpha", "beta", "gamma", "delta"];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Apply(Func<int, int> fn, int x) => fn(x);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long HeavyStoreManyLiveRegs(BoxedVal[] ring, int idx, BoxedVal a, BoxedVal b, BoxedVal c, BoxedVal d, long k1, long k2, long k3)
    {
        // Keep many integer and reference registers live across consecutive reference stores to verify
        // preserve_most on csrt_gc_log preserves caller state even while cycles mark.
        int n = ring.Length;
        ring[idx % n] = a;
        ring[(idx + 1) % n] = b;
        ring[(idx + 2) % n] = c;
        ring[(idx + 3) % n] = d;
        return (a.Value + k1) + (b.Value + k2) * 2 + (c.Value + k3) * 3 + d.Value * 5;
    }

    static void Main()
    {
        const int Threads = 3;
        const int Rounds = 4000;
        var results = new long[Threads];
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int tid = t;
            threads[t] = new Thread(() =>
            {
                var ring = new BoxedVal[256];
                var scratch = new BoxedVal?[4];
                long sum = 0;
                for (int i = 0; i < Rounds; i++)
                {
                    int baseVal = tid * 10 + (i & 31);
                    var a = new BoxedVal(baseVal + 1, ring[i & 255], s_tags[i & 3]);
                    var b = new BoxedVal(baseVal + 2, a, s_tags[(i + 1) & 3]);
                    var c = new BoxedVal(baseVal + 3, b, s_tags[(i + 2) & 3]);
                    var d = new BoxedVal(baseVal + 4, c, s_tags[(i + 3) & 3]);
                    sum += HeavyStoreManyLiveRegs(ring, i * 4, a, b, c, d, i & 7, (i >> 1) & 7, (i >> 2) & 7);

                    // Non-escaping capturing lambda (HeapToStack candidate) alongside heap writes.
                    int factor = (i & 3) + 1;
                    sum += Apply(x => x * factor + baseVal, i & 15);

                    // ref struct field writes (stack-only root writes) + Span element writes.
                    RefPair rp = default;
                    rp.Assign(a, d, scratch);
                    sum += rp.Checksum();

                    if (tid == 0 && (i % 1000) == 500) GC.Collect();
                }
                for (int i = 0; i < ring.Length; i++)
                {
                    if (ring[i] is { } node) sum += node.Value + (node.Tag?.Length ?? 0);
                }
                results[tid] = sum;
            });
            threads[t].Start();
        }
        long total = 0;
        for (int t = 0; t < Threads; t++)
        {
            threads[t].Join();
            total += results[t];
        }
        Console.WriteLine($"total={total}");
    }
}
