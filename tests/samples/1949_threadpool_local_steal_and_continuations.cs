// Regression sample covering ThreadPool preferLocal deque stealing under EBUSY retry and Dekker wakeup,
// single/multi continuation registration & completion (RunContinuationsAsynchronously + TF_WAITED),
// pooled ValueTask sequential chains with AsyncLocal + CTS churn, and null-field GC root/object scanning.
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

static class Program
{
    sealed class Node
    {
        public int Value;
        public Node? Left;
        public Node? Right;
        public string? Tag;
    }

    sealed class SignalSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        public ValueTask<int> WaitAsync() => new ValueTask<int>(this, _core.Version);
        public void Set(int v) => _core.SetResult(v);
        public int GetResult(short token)
        {
            int r = _core.GetResult(token);
            _core.Reset();
            return r;
        }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<int> HopAsync(SignalSource sig, AsyncLocal<string?>[] locals, int idx)
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(30_000);
        int v = await sig.WaitAsync();
        int sum = v;
        for (int i = 0; i < locals.Length; i++)
            sum += locals[i].Value?.Length ?? 0;
        return sum + (idx & 7);
    }

    static async Task Main()
    {
        // 1. High-concurrency preferLocal queueing mixed with blocking Wait() (stealing under Dekker + retry).
        long beforeCompleted = ThreadPool.CompletedWorkItemCount;
        long stealSum = 0;
        var workers = new Task[4];
        for (int w = 0; w < workers.Length; w++)
        {
            int wid = w;
            workers[w] = Task.Run(() =>
            {
                for (int iter = 0; iter < 50; iter++)
                {
                    var t1 = new TaskCompletionSource();
                    var t2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    int val = wid * 100 + iter;
                    ThreadPool.UnsafeQueueUserWorkItem<object?>(_ =>
                    {
                        Interlocked.Add(ref stealSum, val);
                        t1.TrySetResult();
                    }, null, preferLocal: true);
                    ThreadPool.UnsafeQueueUserWorkItem<object?>(_ =>
                    {
                        Interlocked.Increment(ref stealSum);
                        t2.TrySetResult();
                    }, null, preferLocal: true);
                    t1.Task.Wait();
                    t2.Task.Wait();
                }
            });
        }
        await Task.WhenAll(workers);
        long afterCompleted = ThreadPool.CompletedWorkItemCount;
        long pending = ThreadPool.PendingWorkItemCount;
        Console.WriteLine($"steal: {stealSum} monotonic={afterCompleted > beforeCompleted} pending_ok={pending >= 0}");

        // 2. Zero, single, and multi-continuation completion paths + TF_WAITED + RunContinuationsAsynchronously.
        var noAwait = new TaskCompletionSource();
        noAwait.SetResult();

        var single = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var singleAwaiter = single.Task.ContinueWith(t => t.Result + 10, TaskContinuationOptions.ExecuteSynchronously);
        single.SetResult(32);
        Console.WriteLine($"single: {await singleAwaiter}");

        var multi = new TaskCompletionSource<int>();
        int multiAccum = 0;
        var waitDone = new ManualResetEventSlim(false);
        var waiterTask = Task.Run(() =>
        {
            int r = multi.Task.Result;
            Interlocked.Add(ref multiAccum, r);
            waitDone.Set();
        });
        var c1 = multi.Task.ContinueWith(t => Interlocked.Add(ref multiAccum, t.Result * 2));
        var c2 = multi.Task.ContinueWith(t => Interlocked.Add(ref multiAccum, t.Result * 3));
        var c3 = multi.Task.ContinueWith(t => Interlocked.Add(ref multiAccum, t.Result * 4));
        var c4 = multi.Task.ContinueWith(t => Interlocked.Add(ref multiAccum, t.Result * 5));
        multi.SetResult(7);
        await Task.WhenAll(waiterTask, c1, c2, c3, c4);
        waitDone.Wait();
        Console.WriteLine($"multi: {Volatile.Read(ref multiAccum)}");

        var faulted = new TaskCompletionSource<int>();
        var faultCont = faulted.Task.ContinueWith(t => t.Exception?.InnerException?.Message ?? "none", TaskContinuationOptions.ExecuteSynchronously);
        faulted.SetException(new InvalidOperationException("boom"));
        Console.WriteLine($"fault: {await faultCont}");

        // 3. Sequential pooled ValueTask hops + AsyncLocal (0..4 keys) + CTS CancelAfter/Dispose.
        var sig = new SignalSource();
        var locals = new AsyncLocal<string?>[4];
        for (int k = 0; k < locals.Length; k++)
            locals[k] = new AsyncLocal<string?> { Value = "k" + k };

        long hopSum = 0;
        for (int i = 0; i < 200; i++)
        {
            ValueTask<int> vt = HopAsync(sig, locals, i);
            sig.Set(i & 15);
            hopSum += vt.Result;
        }
        for (int k = 0; k < locals.Length; k++) locals[k].Value = null;
        Console.WriteLine($"hops: {hopSum}");

        // 4. Null-pointer heavy object graphs across GC collections (exercises mark_candidate !word path).
        var keep = new Node[64];
        for (int i = 0; i < 4000; i++)
        {
            var n = new Node
            {
                Value = i,
                Left = (i & 3) == 0 ? new Node { Value = i + 1 } : null,
                Right = null,
                Tag = (i & 7) == 0 ? "t" : null
            };
            keep[i & 63] = n;
        }
        GC.Collect();
        int liveSum = 0;
        for (int i = 0; i < keep.Length; i++)
            liveSum += keep[i].Value + (keep[i].Left?.Value ?? 0);
        Console.WriteLine($"gc: {liveSum}");
    }
}
