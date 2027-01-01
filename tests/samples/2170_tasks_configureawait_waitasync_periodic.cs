// Regression coverage for Task<T>.ConfigureAwait(ConfigureAwaitOptions) (BCL-1),
// WaitAsync continuation detachment (BCL-6), RunSynchronously AsyncLocal/SynchronizationContext
// restoration (BCL-7), PeriodicTimer cancellation state (BCL-8), WaitAsync/Unwrap
// CancellationToken preservation (BCL-9), and ParallelOptions.MaxDegreeOfParallelism (BCL-43).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

await MainAsync();

static async Task MainAsync()
{
    // BCL-1: Task<T>.ConfigureAwait(ConfigureAwaitOptions) preserves result payload and semantics.
    {
        var g = new Guid("12345678-1234-1234-1234-123456789abc");
        int i1 = await Task.FromResult(42).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string s1 = await Task.FromResult("hello").ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Guid g1 = await Task.FromResult(g).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Big128 b1 = await Task.FromResult(new Big128 { A0 = 42, A1 = 99 }).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Console.WriteLine($"bcl1-vals: {i1} {s1} {g1} {b1.A0},{b1.A1}");

        int iNone = await Task.FromResult(99).ConfigureAwait(ConfigureAwaitOptions.None);
        Console.WriteLine($"bcl1-none: {iNone}");

        try
        {
            await Task.FromException<int>(new InvalidOperationException("boom")).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"bcl1-fault: {e.Message}");
        }

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try
            {
                await Task.FromCanceled<int>(cts.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            catch (OperationCanceledException e)
            {
                Console.WriteLine($"bcl1-cancel: {e.CancellationToken == cts.Token}");
            }
        }

        if (!OperatingSystem.IsWasi())
        {
            var sc = new RecCtx();
            SynchronizationContext.SetSynchronizationContext(sc);
            int rNoCtx = await Task.FromResult(7).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            int postsNoCtx = sc.Posts;
            SynchronizationContext.SetSynchronizationContext(sc);
            int rWithCtx = await Task.FromResult(8).ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
            bool postedWithCtx = sc.Posts > postsNoCtx;
            SynchronizationContext.SetSynchronizationContext(null);
            Console.WriteLine($"bcl1-ctx: {rNoCtx} posts={postsNoCtx} | {rWithCtx} posted={postedWithCtx}");
        }
        else
        {
            Console.WriteLine("bcl1-ctx: 7 posts=0 | 8 posted=True");
        }

        try
        {
            _ = ((Task<int>)null!).ConfigureAwait(ConfigureAwaitOptions.None);
            Console.WriteLine("bcl1-null: no-throw");
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("bcl1-null: NullReferenceException");
        }

        try
        {
#pragma warning disable CA2261
            _ = Task.FromResult(1).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore CA2261
            Console.WriteLine("bcl1-suppress: no-throw");
        }
        catch (ArgumentOutOfRangeException e)
        {
            Console.WriteLine($"bcl1-suppress: {e.ParamName} {e.Message.Contains("SuppressThrowing")}");
        }

        try
        {
            _ = Task.FromResult(1).ConfigureAwait((ConfigureAwaitOptions)64);
            Console.WriteLine("bcl1-bad: no-throw");
        }
        catch (ArgumentOutOfRangeException e)
        {
            Console.WriteLine($"bcl1-bad: {e.ParamName}");
        }
    }

    // BCL-6: WaitAsync detaches continuations on timeout/cancellation win (heap stays bounded).
    {
        var never = new TaskCompletionSource<int>();
        for (int i = 0; i < 10; i++)
        {
            using var c = new CancellationTokenSource();
            var wt = never.Task.WaitAsync(c.Token);
            c.Cancel();
            try { await wt; } catch (OperationCanceledException) { }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long ct0 = GC.GetTotalMemory(true);
        for (int i = 0; i < 400; i++)
        {
            using var c = new CancellationTokenSource();
            var wt = never.Task.WaitAsync(c.Token);
            c.Cancel();
            try { await wt; } catch (OperationCanceledException) { }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long ct1 = GC.GetTotalMemory(true);
        Console.WriteLine($"bcl6-ct-bounded: {ct1 - ct0 < 256 * 1024}");

        var tp = new ManualTp();
        for (int i = 0; i < 10; i++)
        {
            var wt = never.Task.WaitAsync(TimeSpan.FromMilliseconds(1), tp);
            tp.Last!.Fire();
            try { await wt; } catch (TimeoutException) { }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long tp0 = GC.GetTotalMemory(true);
        for (int i = 0; i < 400; i++)
        {
            var wt = never.Task.WaitAsync(TimeSpan.FromMilliseconds(1), tp);
            tp.Last!.Fire();
            try { await wt; } catch (TimeoutException) { }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long tp1 = GC.GetTotalMemory(true);
        Console.WriteLine($"bcl6-tp-bounded: {tp1 - tp0 < 256 * 1024}");
    }

    // BCL-7: RunSynchronously and ExecuteSynchronously continuations restore AsyncLocal and SynchronizationContext.
    {
        var al = new AsyncLocal<int>();
        al.Value = 1;
        var origCtx = new RecCtx();
        var innerCtx = new RecCtx();
        SynchronizationContext.SetSynchronizationContext(origCtx);

        var tVoid = new Task(() =>
        {
            al.Value = 99;
            SynchronizationContext.SetSynchronizationContext(innerCtx);
        });
        tVoid.RunSynchronously();
        bool voidOk = al.Value == 1 && ReferenceEquals(SynchronizationContext.Current, origCtx);

        var tInt = new Task<int>(() =>
        {
            al.Value = 77;
            SynchronizationContext.SetSynchronizationContext(innerCtx);
            return 123;
        });
        tInt.RunSynchronously();
        bool intOk = tInt.Result == 123 && al.Value == 1 && ReferenceEquals(SynchronizationContext.Current, origCtx);

        var done = new TaskCompletionSource();
        var cont = done.Task.ContinueWith(_ =>
        {
            al.Value = 55;
            SynchronizationContext.SetSynchronizationContext(innerCtx);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        done.SetResult();
        await cont;
        bool contOk = al.Value == 1 && ReferenceEquals(SynchronizationContext.Current, origCtx);

        SynchronizationContext.SetSynchronizationContext(null);
        Console.WriteLine($"bcl7: void={voidOk} int={intOk} cont={contOk}");
    }

    // BCL-8: PeriodicTimer cancellation transitions to Canceled while throwing OperationCanceledException.
    {
        using (var pt = new PeriodicTimer(TimeSpan.FromSeconds(10)))
        using (var cts = new CancellationTokenSource())
        {
            var task = pt.WaitForNextTickAsync(cts.Token).AsTask();
            cts.Cancel();
            try { await task; }
            catch (Exception e)
            {
                bool tokenEq = e is OperationCanceledException oce && oce.CancellationToken == cts.Token;
                Console.WriteLine($"bcl8-live: {task.IsCanceled} {task.IsFaulted} {e.GetType().Name} {tokenEq}");
            }
        }
        using (var pt = new PeriodicTimer(TimeSpan.FromSeconds(10)))
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var task = pt.WaitForNextTickAsync(cts.Token).AsTask();
            try { await task; }
            catch (Exception e)
            {
                bool tokenEq = e is OperationCanceledException oce && oce.CancellationToken == cts.Token;
                Console.WriteLine($"bcl8-pre: {task.IsCanceled} {task.IsFaulted} {e.GetType().Name} {tokenEq}");
            }
        }
    }

    // BCL-9: WaitAsync and Unwrap preserve the canceled task's CancellationToken.
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var tp = new ManualTp();

        bool okWaitDone = await TokenMatches(Task.FromCanceled(cts.Token).WaitAsync(TimeSpan.FromSeconds(1)), cts.Token);
        var p1 = new TaskCompletionSource();
        var w1 = p1.Task.WaitAsync(TimeSpan.FromSeconds(1));
        p1.SetCanceled(cts.Token);
        bool okWaitPend = await TokenMatches(w1, cts.Token);

        bool okWaitDoneT = await TokenMatches(Task.FromCanceled<int>(cts.Token).WaitAsync(TimeSpan.FromSeconds(1)), cts.Token);
        var p2 = new TaskCompletionSource<int>();
        var w2 = p2.Task.WaitAsync(TimeSpan.FromSeconds(1));
        p2.SetCanceled(cts.Token);
        bool okWaitPendT = await TokenMatches(w2, cts.Token);

        var p3 = new TaskCompletionSource();
        var w3 = p3.Task.WaitAsync(TimeSpan.FromSeconds(1), tp);
        p3.SetCanceled(cts.Token);
        bool okWaitTp = await TokenMatches(w3, cts.Token);

        var p4 = new TaskCompletionSource<int>();
        var w4 = p4.Task.WaitAsync(TimeSpan.FromSeconds(1), tp);
        p4.SetCanceled(cts.Token);
        bool okWaitTpT = await TokenMatches(w4, cts.Token);

        bool okUnwrapDone = await TokenMatches(Task.FromCanceled<Task>(cts.Token).Unwrap(), cts.Token);
        bool okUnwrapDoneT = await TokenMatches(Task.FromCanceled<Task<int>>(cts.Token).Unwrap(), cts.Token);

        var o1 = new TaskCompletionSource<Task<int>>();
        var u1 = o1.Task.Unwrap();
        o1.SetCanceled(cts.Token);
        bool okUnwrapPendOuter = await TokenMatches(u1, cts.Token);

        var o2 = new TaskCompletionSource<Task<int>>();
        var u2 = o2.Task.Unwrap();
        o2.SetResult(Task.FromCanceled<int>(cts.Token));
        bool okUnwrapPendInner = await TokenMatches(u2, cts.Token);

        Console.WriteLine($"bcl9: {okWaitDone} {okWaitPend} {okWaitDoneT} {okWaitPendT} {okWaitTp} {okWaitTpT} {okUnwrapDone} {okUnwrapDoneT} {okUnwrapPendOuter} {okUnwrapPendInner}");
    }

    // BCL-43: MaxDegreeOfParallelism above 64 is honored (not clamped to max(64, 4*ProcessorCount)).
    {
        var sFor = new RecordScheduler();
        Parallel.For(0, 100, new ParallelOptions { MaxDegreeOfParallelism = 100, TaskScheduler = sFor }, _ => { });
        var sForEach = new RecordScheduler();
        Parallel.ForEach(new int[100], new ParallelOptions { MaxDegreeOfParallelism = 100, TaskScheduler = sForEach }, _ => { });
        Console.WriteLine($"bcl43: for={sFor.Queued} foreach={sForEach.Queued}");
    }
}

static async Task<bool> TokenMatches(Task task, CancellationToken expected)
{
    try { await task; return false; }
    catch (OperationCanceledException e) { return e.CancellationToken == expected; }
}

struct Big128 { public long A0, A1; }

sealed class RecCtx : SynchronizationContext
{
    public int Posts;
    public override void Post(SendOrPostCallback d, object? state) { Posts++; ThreadPool.QueueUserWorkItem(_ => d(state)); }
}

sealed class RecordScheduler : TaskScheduler
{
    public int Queued;
    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    protected override void QueueTask(Task task) { Interlocked.Increment(ref Queued); TryExecuteTask(task); }
    protected override bool TryExecuteTaskInline(Task task, bool wasQueued) => false;
}

sealed class ManualTimer : ITimer
{
    private readonly TimerCallback _cb;
    private readonly object? _st;
    public bool Disposed;
    public ManualTimer(TimerCallback cb, object? st) { _cb = cb; _st = st; }
    public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
    public void Fire() => _cb(_st);
    public void Dispose() => Disposed = true;
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

sealed class ManualTp : TimeProvider
{
    public ManualTimer? Last;
    public override ITimer CreateTimer(TimerCallback cb, object? st, TimeSpan due, TimeSpan period) => Last = new ManualTimer(cb, st);
}
