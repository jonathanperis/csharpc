// Concurrent and nursery write-barrier codegen regressions (#858):
// - range barriers emitted after >8-pointer aggregate stores and Span.CopyTo (memcpy/memmove);
// - csrt_gc_frame_exit on virtual, interface, delegate, recursive, ValueTask<T>, throwing, and
//   iterator coroutine ramps (more than RUNNING_FRAMES=64 calls so leaks would overflow);
// - static struct global stores (ConstantExpr GEP root peeling) and fresh-store barrier elision.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

sealed class Box
{
    public int Value;
    public Box? Next;
    public Box(int v) { Value = v; }
}

// 10 reference fields (>8 pointer leaves) to trigger the concurrent range barrier on aggregate stores.
struct BigRefStruct
{
    public Box? R0, R1, R2, R3, R4, R5, R6, R7, R8, R9;

    public long Sum() =>
        (R0?.Value ?? 0) + (R1?.Value ?? 0) + (R2?.Value ?? 0) + (R3?.Value ?? 0) + (R4?.Value ?? 0) +
        (R5?.Value ?? 0) + (R6?.Value ?? 0) + (R7?.Value ?? 0) + (R8?.Value ?? 0) + (R9?.Value ?? 0);
}

struct OuterStaticStruct
{
    public int Tag;
    public BigRefStruct Inner;
}

sealed class BigHolder
{
    public BigRefStruct Payload;
    public Box?[] Slots = new Box?[64];
    public Box? Fresh;
    public Box? Escaped;
}

interface IAsyncWorker
{
    Task<long> RunTaskAsync(int seed, bool fail);
    ValueTask<long> RunValueTaskAsync(int seed, bool fail);
    IAsyncEnumerable<long> StreamAsync(int seed);
}

class BaseAsyncWorker : IAsyncWorker
{
    public virtual async Task<long> RunTaskAsync(int seed, bool fail)
    {
        var b = Program.MakeChain(seed, 6);
        await Task.Yield();
        if (fail) throw new InvalidOperationException($"base-{seed}");
        return Program.SumChain(b);
    }

    public virtual async ValueTask<long> RunValueTaskAsync(int seed, bool fail)
    {
        var b = Program.MakeChain(seed, 5);
        await Task.Yield();
        if (fail) throw new InvalidOperationException($"vt-{seed}");
        return Program.SumChain(b);
    }

    public virtual async IAsyncEnumerable<long> StreamAsync(int seed)
    {
        var b = Program.MakeChain(seed, 4);
        await Task.Yield();
        yield return Program.SumChain(b);
        await Task.Yield();
        yield return Program.SumChain(b) + 1;
    }
}

sealed class DerivedAsyncWorker : BaseAsyncWorker
{
    public override async Task<long> RunTaskAsync(int seed, bool fail)
    {
        var b = Program.MakeChain(seed + 1, 6);
        await Task.Yield();
        if (fail) throw new InvalidOperationException($"derived-{seed}");
        return Program.SumChain(b);
    }

    public override async ValueTask<long> RunValueTaskAsync(int seed, bool fail)
    {
        var b = Program.MakeChain(seed + 2, 5);
        await Task.Yield();
        if (fail) throw new InvalidOperationException($"derived-vt-{seed}");
        return Program.SumChain(b);
    }
}

sealed class SyncValueTaskWorker : IAsyncWorker
{
    public Task<long> RunTaskAsync(int seed, bool fail) =>
        fail ? Task.FromException<long>(new InvalidOperationException($"sync-{seed}"))
             : Task.FromResult<long>(seed * 3);

    public ValueTask<long> RunValueTaskAsync(int seed, bool fail)
    {
        if (fail) throw new InvalidOperationException($"sync-vt-{seed}");
        return new ValueTask<long>(seed * 5);
    }

    public async IAsyncEnumerable<long> StreamAsync(int seed)
    {
        await Task.CompletedTask;
        yield return seed * 7;
    }
}

static class Program
{
    static volatile bool s_stop;
    static OuterStaticStruct s_staticRoot;

    static void Churn()
    {
        var keep = new List<object>();
        int n = 0;
        while (!s_stop)
        {
            keep.Add(new byte[64 + (n % 256)]);
            if (keep.Count > 1500) keep.Clear();
            n++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Box MakeChain(int start, int length)
    {
        Box? head = null;
        for (int i = length - 1; i >= 0; i--) head = new Box(start + i) { Next = head };
        return head!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long SumChain(Box? b)
    {
        long s = 0;
        for (; b != null; b = b.Next) s += b.Value;
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static BigRefStruct MakeBigStruct(int seed) => new BigRefStruct
    {
        R0 = MakeChain(seed + 0, 3),
        R1 = MakeChain(seed + 1, 3),
        R2 = MakeChain(seed + 2, 3),
        R3 = MakeChain(seed + 3, 3),
        R4 = MakeChain(seed + 4, 3),
        R5 = MakeChain(seed + 5, 3),
        R6 = MakeChain(seed + 6, 3),
        R7 = MakeChain(seed + 7, 3),
        R8 = MakeChain(seed + 8, 3),
        R9 = MakeChain(seed + 9, 3),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StoreStaticAndFresh(BigHolder holder, Box escaped, int seed)
    {
        // Static struct nested fields (ConstantExpr GEP into global root).
        s_staticRoot.Tag = seed;
        s_staticRoot.Inner.R0 = MakeChain(seed, 2);
        s_staticRoot.Inner.R5 = escaped;
        s_staticRoot.Inner.R9 = MakeChain(seed + 1, 2);
        // Mix fresh and escaped stores to exercise ConcurrentBarrierElision + multi-use flag loads.
        holder.Fresh = new Box(seed);
        holder.Escaped = escaped;
    }

    static async Task<long> RecursiveAsync(int depth, int seed)
    {
        var b = MakeChain(seed + depth, 3);
        if (depth <= 0)
        {
            await Task.Yield();
            return SumChain(b);
        }
        long sub = await RecursiveAsync(depth - 1, seed);
        return SumChain(b) + sub;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<long> PooledValueTaskAsync(int seed, bool suspend)
    {
        var b = MakeChain(seed, 4);
        if (suspend) await Task.Yield();
        return SumChain(b);
    }

    static async void FireAndSignal(int seed, TaskCompletionSource<long> tcs)
    {
        var b = MakeChain(seed, 3);
        await Task.Yield();
        tcs.SetResult(SumChain(b));
    }

    static IEnumerable<long> SyncIterator(int seed)
    {
        var b = MakeChain(seed, 4);
        yield return SumChain(b);
        yield return SumChain(b) + seed;
    }

    static async ValueTask<long> NestedCallerAsync(IAsyncWorker asyncWorker, IAsyncWorker syncWorker)
    {
        var outer = MakeChain(100, 10);
        long total = 0;

        // > 64 indirect coroutine calls (virtual, interface, delegate, sync ValueTask) inside an enclosing async frame.
        Func<int, bool, Task<long>> taskDel = asyncWorker.RunTaskAsync;
        Func<int, bool, ValueTask<long>> vtDel = asyncWorker.RunValueTaskAsync;
        BaseAsyncWorker virt = (BaseAsyncWorker)asyncWorker;

        for (int i = 0; i < 80; i++)
        {
            total += await virt.RunTaskAsync(i, false);
            total += await asyncWorker.RunValueTaskAsync(i, false);
            total += await syncWorker.RunValueTaskAsync(i, false); // sync ValueTask must not pop outer frame
            total += await taskDel(i, false);
            total += await vtDel(i, false);

            if ((i & 15) == 0)
            {
                try { total += await virt.RunTaskAsync(i, true); }
                catch (InvalidOperationException) { total += 1; }

                try { total += await asyncWorker.RunValueTaskAsync(i, true); }
                catch (InvalidOperationException) { total += 2; }

                try { total += await syncWorker.RunValueTaskAsync(i, true); }
                catch (InvalidOperationException) { total += 3; }

                await foreach (var v in asyncWorker.StreamAsync(i)) total += v;
                await foreach (var v in syncWorker.StreamAsync(i)) total += v;
            }
        }

        total += await RecursiveAsync(8, 5);
        total += await PooledValueTaskAsync(10, false);
        total += await PooledValueTaskAsync(20, true);

        Action<int, TaskCompletionSource<long>> voidDel = FireAndSignal;
        for (int i = 0; i < 16; i++)
        {
            var tcs = new TaskCompletionSource<long>();
            voidDel(i, tcs);
            total += await tcs.Task;
        }

        total += SumChain(outer);
        return total;
    }

    static void Main()
    {
        Thread[] churners = [];
        if (!OperatingSystem.IsWasi())
        {
            churners = new Thread[2];
            for (int i = 0; i < churners.Length; i++) { churners[i] = new Thread(Churn); churners[i].Start(); }
        }

        var holder = new BigHolder();
        long bigStructSum = 0;
        long spanCopySum = 0;
        long staticSum = 0;

        for (int round = 0; round < 100; round++)
        {
            // >8-pointer aggregate store into heap object.
            var big = MakeBigStruct(round);
            MakeChain(0, 200);
            holder.Payload = big;
            big = default;
            MakeChain(0, 200);
            bigStructSum += holder.Payload.Sum();

            // Span.CopyTo (llvm.memcpy/memmove) of object references into heap array.
            var src = new Box?[64];
            for (int i = 0; i < src.Length; i += 4) src[i] = MakeChain(round + i, 2);
            src.AsSpan().CopyTo(holder.Slots.AsSpan());
            // Overlapping memmove within the same heap array.
            holder.Slots.AsSpan(0, 32).CopyTo(holder.Slots.AsSpan(16, 32));
            src = null;
            MakeChain(0, 200);
            for (int i = 0; i < holder.Slots.Length; i += 4)
                if (holder.Slots[i] is { } slot) spanCopySum += SumChain(slot);

            // Static struct global root writes + fresh/escaped stores.
            var esc = MakeChain(round, 3);
            StoreStaticAndFresh(holder, esc, round);
            esc = null;
            MakeChain(0, 200);
            staticSum += (s_staticRoot.Inner.R0?.Value ?? 0) + SumChain(s_staticRoot.Inner.R5) + (s_staticRoot.Inner.R9?.Value ?? 0) + (holder.Fresh?.Value ?? 0) + SumChain(holder.Escaped);
        }

        // > 64 iterator creations (direct and via IEnumerable<long> interface).
        long iterSum = 0;
        for (int i = 0; i < 80; i++)
        {
            IEnumerable<long> seq = SyncIterator(i);
            foreach (var v in seq) iterSum += v;
        }

        long asyncBase = NestedCallerAsync(new BaseAsyncWorker(), new SyncValueTaskWorker()).GetAwaiter().GetResult();
        long asyncDerived = NestedCallerAsync(new DerivedAsyncWorker(), new SyncValueTaskWorker()).GetAwaiter().GetResult();

        s_stop = true;
        foreach (var c in churners) c.Join();

        Console.WriteLine($"big {bigStructSum} span {spanCopySum} static {staticSum}");
        Console.WriteLine($"iter {iterSum} base {asyncBase} derived {asyncDerived}");
    }
}
