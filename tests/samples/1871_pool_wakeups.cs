// Thread-pool wakeups under bursts, idle sleep/wake transitions, nested continuations, blocking waits,
// non-generic ValueTask(IValueTaskSource, short) completion paths, and Dns.GetHostAddressesAsync (#642).
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

static class Program
{
    static async Task Main()
    {
        int workers = Environment.ProcessorCount;
        long total = 0;

        // 1. Bursts of `workers` items sharing a CountdownEvent barrier: all items in a wave must make progress
        long expectedTotal = 0;
        for (int wave = 0; wave < 120; wave++)
        {
            using var barrier = new CountdownEvent(workers);
            var tasks = new Task<int>[workers];
            for (int w = 0; w < workers; w++)
            {
                int v = wave + w;
                expectedTotal += v;
                tasks[w] = Task.Run(() =>
                {
                    barrier.Signal();
                    barrier.Wait();
                    return v;
                });
            }
            int[] res = await Task.WhenAll(tasks);
            for (int i = 0; i < res.Length; i++) total += res[i];
            // Periodically let workers go to sleep so subsequent waves exercise sleeper wakeups
            if ((wave & 31) == 31) Thread.Sleep(2);
        }
        Console.WriteLine($"waves ok={total == expectedTotal}");

        // 2. Concurrent producers queuing ContinueWith + StartNew items with mixed options
        long contTotal = 0;
        var producers = new Task[4];
        for (int p = 0; p < producers.Length; p++)
        {
            int pid = p;
            producers[p] = Task.Run(async () =>
            {
                long local = 0;
                for (int i = 0; i < 40; i++)
                {
                    var t = Task.CompletedTask.ContinueWith(
                        static (_, s) => (int)s! + 1,
                        pid * 100 + i,
                        CancellationToken.None,
                        TaskContinuationOptions.DenyChildAttach,
                        TaskScheduler.Default);
                    local += await t;
                }
                Interlocked.Add(ref contTotal, local);
            });
        }
        await Task.WhenAll(producers);
        Console.WriteLine($"cont sum={contTotal}");

        // 3. Nested blocking waits through SemaphoreSlim across pool workers
        using var sem = new SemaphoreSlim(1, 1);
        int shared = 0;
        var waiters = new Task[16];
        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i] = Task.Run(() =>
            {
                sem.Wait();
                try { shared++; }
                finally { sem.Release(); }
            });
        }
        await Task.WhenAll(waiters);
        Console.WriteLine($"sem={shared}");

        // 4. Non-generic ValueTask(IValueTaskSource, short) bridge: sync, async, fault, cancel
        var syncSrc = new ManualSource();
        syncSrc.Reset();
        syncSrc.SetResult();
        await new ValueTask(syncSrc, syncSrc.Version);
        Console.WriteLine("vt sync ok");

        var asyncSrc = new ManualSource();
        asyncSrc.Reset();
        var vt = new ValueTask(asyncSrc, asyncSrc.Version);
        var setTask = Task.Run(() => asyncSrc.SetResult());
        await vt;
        await setTask;
        Console.WriteLine("vt async ok");

        var faultSrc = new ManualSource();
        faultSrc.Reset();
        var fvt = new ValueTask(faultSrc, faultSrc.Version);
        _ = Task.Run(() => faultSrc.SetException(new InvalidOperationException("src-err")));
        try { await fvt; }
        catch (InvalidOperationException e) { Console.WriteLine($"vt fault={e.Message}"); }

        var cancelSrc = new ManualSource();
        cancelSrc.Reset();
        var cvt = new ValueTask(cancelSrc, cancelSrc.Version);
        _ = Task.Run(() => cancelSrc.SetException(new OperationCanceledException()));
        try { await cvt; }
        catch (OperationCanceledException) { Console.WriteLine("vt cancel ok"); }

        // 5. Dns.GetHostAddressesAsync("localhost") end-to-end check
        var addresses = await Dns.GetHostAddressesAsync("localhost");
        Console.WriteLine($"localhost resolved={addresses.Length > 0}");
    }

    sealed class ManualSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core;
        public short Version => _core.Version;
        public void Reset() => _core.Reset();
        public void SetResult() => _core.SetResult(0);
        public void SetException(Exception e) => _core.SetException(e);
        public void GetResult(short token) => _core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}
