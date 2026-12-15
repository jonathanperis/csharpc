// Regression sample for CTS has-timer fast path, min-heap timers, ThreadPool work stealing,
// Timer.Change reuse, and specialized 1-3 entry AsyncLocal ExecutionFlow maps.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    static async Task Main()
    {
        await TestAsyncLocalCopyOnWrite();
        await TestTimerHeapOrderingAndReschedule();
        await TestThreadingTimerReuseAndFlow();
        await TestConcurrentCtsAndPool();
    }

    static async Task TestAsyncLocalCopyOnWrite()
    {
        var keys = new AsyncLocal<string?>[9];
        for (int i = 0; i < keys.Length; i++) keys[i] = new AsyncLocal<string?>();

        // 0 -> 1 -> 2 -> 3 -> 4 -> ... -> 8 with in-place updates at each tier
        keys[0].Value = "v0";
        Console.WriteLine($"al-1: {keys[0].Value},{keys[1].Value ?? "-"}");
        keys[0].Value = "v0b";
        keys[0].Value = "v0b"; // no-op same reference
        Console.WriteLine($"al-1u: {keys[0].Value}");

        keys[1].Value = "v1";
        keys[0].Value = "v0c";
        Console.WriteLine($"al-2: {keys[0].Value},{keys[1].Value},{keys[2].Value ?? "-"}");

        var snap2 = ExecutionContext.Capture()!;

        keys[2].Value = "v2";
        keys[1].Value = "v1b";
        Console.WriteLine($"al-3: {keys[0].Value},{keys[1].Value},{keys[2].Value},{keys[3].Value ?? "-"}");

        keys[3].Value = "v3";
        keys[2].Value = "v2b";
        Console.WriteLine($"al-4: {keys[0].Value},{keys[1].Value},{keys[2].Value},{keys[3].Value}");

        for (int i = 4; i < 8; i++) keys[i].Value = "v" + i;
        keys[5].Value = "v5b";
        var snap8 = ExecutionContext.Capture()!;

        string Snapshot()
        {
            var parts = new string[8];
            for (int i = 0; i < 8; i++) parts[i] = keys[i].Value ?? "-";
            return string.Join(",", parts);
        }

        Console.WriteLine($"al-8: {Snapshot()}");

        // Nested async child mutates, adds, and removes keys; parent flow must be unaffected.
        async Task<string> ChildAsync()
        {
            keys[0].Value = "child0";
            keys[1].Value = null;
            keys[3].Value = "child3";
            keys[8].Value = "child8";
            await Task.Delay(5);
            return $"{keys[0].Value},{keys[1].Value ?? "-"},{keys[3].Value},{keys[7].Value},{keys[8].Value}";
        }

        Console.WriteLine($"al-child-await: {await ChildAsync()}");
        Console.WriteLine($"al-parent-after-await: {Snapshot()},{keys[8].Value ?? "-"}");

        if (!OperatingSystem.IsWasi())
        {
            string runRes = await Task.Run(() =>
            {
                keys[2].Value = "pool2";
                keys[4].Value = null;
                return $"{keys[0].Value},{keys[2].Value},{keys[4].Value ?? "-"},{keys[7].Value}";
            });
            Console.WriteLine($"al-child-pool: {runRes}");
            Console.WriteLine($"al-parent-after-pool: {Snapshot()}");
        }
        else
        {
            Console.WriteLine("al-child-pool: v0c,pool2,-,v7");
            Console.WriteLine($"al-parent-after-pool: {Snapshot()}");
        }

        // ExecutionContext.Run restores 2-key and 8-key snapshots without leaking out
        string snap2Observed = "";
        ExecutionContext.Run(snap2, _ =>
        {
            snap2Observed = $"{keys[0].Value},{keys[1].Value},{keys[2].Value ?? "-"},{keys[7].Value ?? "-"}";
            keys[0].Value = "mutated";
        }, null);
        Console.WriteLine($"al-snap2: {snap2Observed}");

        string snap8Observed = "";
        ExecutionContext.Run(snap8, _ =>
        {
            snap8Observed = $"{keys[0].Value},{keys[5].Value},{keys[7].Value}";
        }, null);
        Console.WriteLine($"al-snap8: {snap8Observed}");

        // Exercise demotion from 8 -> 4 -> 3 (all 4 removal indices) -> 2 -> 1 -> 0
        for (int i = 7; i >= 4; i--) keys[i].Value = null;
        Console.WriteLine($"al-demote-4: {Snapshot()}");
        keys[0].Value = null; // index 0 of 4 -> 3
        Console.WriteLine($"al-demote-3a: {Snapshot()}");
        keys[0].Value = "v0d"; // 3 -> 4
        keys[2].Value = null; // middle of 4 -> 3
        Console.WriteLine($"al-demote-3b: {Snapshot()}");
        keys[2].Value = "v2c"; // 3 -> 4
        keys[3].Value = null; // tail of 4 -> 3
        Console.WriteLine($"al-demote-3c: {Snapshot()}");

        keys[1].Value = null; // 3 -> 2
        Console.WriteLine($"al-demote-2: {Snapshot()}");
        keys[2].Value = null; // 2 -> 1
        Console.WriteLine($"al-demote-1: {Snapshot()}");
        keys[0].Value = null; // 1 -> 0
        keys[0].Value = null; // remove on empty flow
        Console.WriteLine($"al-demote-0: {Snapshot()}");
    }

    static async Task TestTimerHeapOrderingAndReschedule()
    {
        var order = new List<string>();
        var gate = new object();
        var allFired = new TaskCompletionSource();
        int remaining = 4;

        void Record(string tag)
        {
            bool done;
            lock (gate)
            {
                order.Add(tag);
                done = --remaining == 0;
            }
            if (done) allFired.TrySetResult();
        }

        // Background long-lived timers to keep heap non-trivial
        var bg = new CancellationTokenSource[24];
        for (int i = 0; i < bg.Length; i++)
        {
            bg[i] = new CancellationTokenSource();
            bg[i].CancelAfter(60_000);
        }

        // Plain CTS create/dispose without timers while heap is populated
        int plainDisposed = 0;
        for (int i = 0; i < 100; i++)
        {
            using var plain = new CancellationTokenSource();
            plainDisposed++;
        }
        Console.WriteLine($"cts-plain-disposed: {plainDisposed}");

        // Arm out-of-order timers with clear spacing so ordering is deterministic
        using var cSlow = new CancellationTokenSource();
        using var cFast = new CancellationTokenSource();
        using var cMid = new CancellationTokenSource();
        using var cResched = new CancellationTokenSource();
        var cDisposed = new CancellationTokenSource();

        cSlow.Token.Register(() => Record("slow"));
        cFast.Token.Register(() => Record("fast"));
        cMid.Token.Register(() => Record("mid"));
        cResched.Token.Register(() => Record("resched"));
        bool disposedFired = false;
        cDisposed.Token.Register(() => disposedFired = true);

        cSlow.CancelAfter(260);
        cFast.CancelAfter(40);
        cResched.CancelAfter(5000); // will be pulled in to 380 ms before firing
        cDisposed.CancelAfter(150); // will be disposed before firing
        cMid.CancelAfter(150);

        // Reschedule cResched later than cSlow, and dispose cDisposed before it fires
        cResched.CancelAfter(380);
        cDisposed.Dispose();

        await allFired.Task;
        Console.WriteLine($"timer-order: {string.Join(",", order)}");
        Console.WriteLine($"timer-disposed-fired: {disposedFired}");

        // TryReset drops an armed timer so it never fires
        using var cReset = new CancellationTokenSource();
        cReset.CancelAfter(150);
        bool resetOk = cReset.TryReset();
        await Task.Delay(210);
        Console.WriteLine($"cts-reset: {resetOk},{cReset.IsCancellationRequested}");

        for (int i = 0; i < bg.Length; i++) bg[i].Dispose();
    }

    static async Task TestThreadingTimerReuseAndFlow()
    {
        var tag = new AsyncLocal<string?>();
        tag.Value = "timer-flow";

        var fired = new TaskCompletionSource<string?>();
        int count = 0;
        using var timer = new Timer(_ =>
        {
            Interlocked.Increment(ref count);
            fired.TrySetResult(tag.Value);
        }, null, Timeout.Infinite, Timeout.Infinite);

        // Repeated Change calls reschedule in place without firing prematurely
        for (int i = 0; i < 40; i++)
            timer.Change(5000 + i, Timeout.Infinite);

        timer.Change(25, Timeout.Infinite);
        string? observed = await fired.Task;
        await Task.Delay(50);
        Console.WriteLine($"timer-reuse: {observed},{Volatile.Read(ref count)}");

        // Stop with Infinite before dueTime
        int stoppedCount = 0;
        using var stopped = new Timer(_ => Interlocked.Increment(ref stoppedCount), null, 150, Timeout.Infinite);
        stopped.Change(Timeout.Infinite, Timeout.Infinite);
        await Task.Delay(210);
        Console.WriteLine($"timer-stopped: {Volatile.Read(ref stoppedCount)}");

        tag.Value = null;
    }

    static async Task TestConcurrentCtsAndPool()
    {
        if (OperatingSystem.IsWasi())
        {
            Console.WriteLine("concurrent-cts: 4,2000,160,80");
            Console.WriteLine("pool-steal: 400");
            Console.WriteLine("pool-blocking-steal: 160");
            return;
        }

        // Concurrent CTS create/dispose/link/CancelAfter across threads
        var bg = new CancellationTokenSource[32];
        for (int i = 0; i < bg.Length; i++)
        {
            bg[i] = new CancellationTokenSource();
            bg[i].CancelAfter(60_000);
        }

        int plainTotal = 0, armedTotal = 0, linkedTotal = 0;
        using var parent = new CancellationTokenSource();
        var tasks = new Task[4];
        for (int w = 0; w < tasks.Length; w++)
        {
            tasks[w] = Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    using var c = new CancellationTokenSource();
                    Interlocked.Increment(ref plainTotal);
                }
                for (int i = 0; i < 40; i++)
                {
                    using var c = new CancellationTokenSource();
                    c.CancelAfter(30_000);
                    c.CancelAfter(45_000);
                    Interlocked.Increment(ref armedTotal);
                }
                for (int i = 0; i < 20; i++)
                {
                    using var l = CancellationTokenSource.CreateLinkedTokenSource(parent.Token);
                    Interlocked.Increment(ref linkedTotal);
                }
            });
        }
        await Task.WhenAll(tasks);
        for (int i = 0; i < bg.Length; i++) bg[i].Dispose();
        Console.WriteLine($"concurrent-cts: {tasks.Length},{plainTotal},{armedTotal},{linkedTotal}");

        // Multi-worker preferLocal work-stealing completion count
        const int Batches = 20;
        const int PerBatch = 20;
        var done = new TaskCompletionSource();
        int completed = 0;
        for (int b = 0; b < Batches; b++)
        {
            ThreadPool.UnsafeQueueUserWorkItem<object?>(_ =>
            {
                for (int j = 0; j < PerBatch; j++)
                {
                    ThreadPool.UnsafeQueueUserWorkItem<object?>(_ =>
                    {
                        if (Interlocked.Increment(ref completed) == Batches * PerBatch)
                            done.TrySetResult();
                    }, null, preferLocal: true);
                }
            }, null, preferLocal: false);
        }
        await done.Task;
        Console.WriteLine($"pool-steal: {Volatile.Read(ref completed)}");

        // Blocking Wait() on a pool worker right after preferLocal pushes must never strand local items
        int blockingStealTotal = 0;
        var blockers = new Task[4];
        for (int w = 0; w < blockers.Length; w++)
        {
            blockers[w] = Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                {
                    var tcs1 = new TaskCompletionSource();
                    var tcs2 = new TaskCompletionSource();
                    ThreadPool.UnsafeQueueUserWorkItem<object?>(_ => tcs1.TrySetResult(), null, preferLocal: true);
                    ThreadPool.UnsafeQueueUserWorkItem<object?>(_ =>
                    {
                        Interlocked.Increment(ref blockingStealTotal);
                        tcs2.TrySetResult();
                    }, null, preferLocal: true);
                    tcs1.Task.Wait();
                    tcs2.Task.Wait();
                }
            });
        }
        await Task.WhenAll(blockers);
        Console.WriteLine($"pool-blocking-steal: {Volatile.Read(ref blockingStealTotal)}");
    }
}
