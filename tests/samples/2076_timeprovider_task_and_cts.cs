// TimeProvider overloads on Task.Delay, Task.WaitAsync, Task<TResult>.WaitAsync, and
// CancellationTokenSource (plus derived CTS base constructors and CancelAfter/TryReset semantics).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

sealed class ManualTimer : ITimer
{
    private readonly TimerCallback _callback;
    private readonly object? _state;
    private readonly ManualTimeProvider _owner;
    public TimeSpan DueTime;
    public TimeSpan Period;
    public bool Disposed;
    public int ChangeCalls;

    public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _owner = owner;
        _callback = callback;
        _state = state;
        DueTime = dueTime;
        Period = period;
    }

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        ChangeCalls++;
        if (Disposed) return false;
        DueTime = dueTime;
        Period = period;
        return true;
    }

    public void Fire() => _callback(_state);

    public void Dispose()
    {
        if (!Disposed)
        {
            Disposed = true;
            _owner.DisposedCount++;
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

sealed class ManualTimeProvider : TimeProvider
{
    public readonly List<ManualTimer> Timers = new();
    public int DisposedCount;
    public bool FireImmediatelyInCreate;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, dueTime, period);
        Timers.Add(timer);
        if (FireImmediatelyInCreate) timer.Fire();
        return timer;
    }
}

sealed class DerivedTimeSpanCts : CancellationTokenSource
{
    public DerivedTimeSpanCts(TimeSpan delay) : base(delay) { }
}

sealed class DerivedTimeProviderCts : CancellationTokenSource
{
    public DerivedTimeProviderCts(TimeSpan delay, TimeProvider timeProvider) : base(delay, timeProvider) { }
}

class Program
{
    static void CheckArgException(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"val {name}: NO_THROW");
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"val {name}: {ex.GetType().Name}({ex.ParamName})");
        }
    }

    static void Main()
    {
        // 1. Argument validation and precedence (null timeProvider checked before delay/timeout).
        {
            var tp = new ManualTimeProvider();
            CheckArgException("Delay(null)", () => Task.Delay(TimeSpan.FromMilliseconds(-2), null!));
            CheckArgException("Delay(-2ms)", () => Task.Delay(TimeSpan.FromMilliseconds(-2), tp));
            CheckArgException("Delay(null,ct)", () => Task.Delay(TimeSpan.FromMilliseconds(-2), null!, CancellationToken.None));
            CheckArgException("WaitAsync(null)", () => Task.CompletedTask.WaitAsync(TimeSpan.FromMilliseconds(-2), null!));
            CheckArgException("WaitAsync(-2ms)", () => Task.CompletedTask.WaitAsync(TimeSpan.FromMilliseconds(-2), tp));
            CheckArgException("WaitAsyncT(null)", () => Task.FromResult(1).WaitAsync(TimeSpan.FromMilliseconds(-2), null!));
            CheckArgException("WaitAsyncT(-2ms)", () => Task.FromResult(1).WaitAsync(TimeSpan.FromMilliseconds(-2), tp));
            CheckArgException("CTS(null)", () => new CancellationTokenSource(TimeSpan.FromMilliseconds(-2), null!));
            CheckArgException("CTS(-2ms)", () => new CancellationTokenSource(TimeSpan.FromMilliseconds(-2), tp));
            CheckArgException("DerivedCTS(null)", () => new DerivedTimeProviderCts(TimeSpan.FromMilliseconds(-2), null!));
            using var cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, tp);
            CheckArgException("CancelAfter(-2)", () => cts.CancelAfter(-2));
            CheckArgException("CancelAfter(-2ms)", () => cts.CancelAfter(TimeSpan.FromMilliseconds(-2)));
        }

        // 2. TimeProvider.System fast paths.
        {
            var d0 = Task.Delay(TimeSpan.Zero, TimeProvider.System);
            Console.WriteLine($"sys Delay(0): {d0.Status}");
            using var c1 = new CancellationTokenSource();
            var dinf = Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, c1.Token);
            c1.Cancel();
            Console.WriteLine($"sys Delay(inf,ct): {dinf.Status}");

            var pending = new TaskCompletionSource();
            var w0 = pending.Task.WaitAsync(TimeSpan.Zero, TimeProvider.System);
            Console.WriteLine($"sys WaitAsync(0): {w0.Status} {w0.Exception?.InnerException?.GetType().Name}");

            using var c2 = new CancellationTokenSource();
            var pendingT = new TaskCompletionSource<int>();
            var wt = pendingT.Task.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, c2.Token);
            c2.Cancel();
            Console.WriteLine($"sys WaitAsyncT(inf,ct): {wt.Status}");

            using var cts0 = new CancellationTokenSource(TimeSpan.Zero, TimeProvider.System);
            Console.WriteLine($"sys CTS(0): canceled={cts0.IsCancellationRequested}");
            using var ctsSys = new CancellationTokenSource(TimeSpan.FromSeconds(5), TimeProvider.System);
            Console.WriteLine($"sys CTS(5s): canceled={ctsSys.IsCancellationRequested} reset={ctsSys.TryReset()}");
            using var derivedSys = new DerivedTimeSpanCts(TimeSpan.Zero);
            Console.WriteLine($"sys DerivedCTS(0): canceled={derivedSys.IsCancellationRequested}");
        }

        // 3. Task.Delay with custom TimeProvider.
        {
            var tp = new ManualTimeProvider();
            var canceled = new CancellationToken(true);
            Console.WriteLine($"delay zero: {Task.Delay(TimeSpan.Zero, tp).Status} timers={tp.Timers.Count}");
            Console.WriteLine($"delay zero+canceled: {Task.Delay(TimeSpan.Zero, tp, canceled).Status} timers={tp.Timers.Count}");
            Console.WriteLine($"delay inf: {Task.Delay(Timeout.InfiniteTimeSpan, tp).Status} timers={tp.Timers.Count}");

            using var infCts = new CancellationTokenSource();
            var dinf = Task.Delay(Timeout.InfiniteTimeSpan, tp, infCts.Token);
            infCts.Cancel();
            Console.WriteLine($"delay inf+ct: {dinf.Status} timers={tp.Timers.Count}");

            var d1 = Task.Delay(TimeSpan.FromSeconds(5), tp);
            Console.WriteLine($"delay 5s pre: {d1.Status} timers={tp.Timers.Count} disp={tp.DisposedCount}");
            tp.Timers[0].Fire();
            Console.WriteLine($"delay 5s post: {d1.Status} disp={tp.DisposedCount}");

            using var c = new CancellationTokenSource();
            var d2 = Task.Delay(TimeSpan.FromDays(30), tp, c.Token);
            Console.WriteLine($"delay 30d pre: {d2.Status} timers={tp.Timers.Count} dueDays={tp.Timers[1].DueTime.TotalDays}");
            c.Cancel();
            Console.WriteLine($"delay 30d cancel: {d2.Status} disp={tp.DisposedCount}");

            var syncTp = new ManualTimeProvider { FireImmediatelyInCreate = true };
            var dSync = Task.Delay(TimeSpan.FromSeconds(5), syncTp);
            Console.WriteLine($"delay sync: {dSync.Status} timers={syncTp.Timers.Count} disp={syncTp.DisposedCount}");
        }

        // 4. Task.WaitAsync and Task<T>.WaitAsync with custom TimeProvider.
        {
            var tp = new ManualTimeProvider();
            var canceled = new CancellationToken(true);
            var done = Task.FromResult(7);
            var wDone = done.WaitAsync(TimeSpan.Zero, tp, canceled);
            Console.WriteLine($"wait done: same={ReferenceEquals(done, wDone)} status={wDone.Status} timers={tp.Timers.Count}");

            var p0 = new TaskCompletionSource<int>();
            var wInf = p0.Task.WaitAsync(Timeout.InfiniteTimeSpan, tp, CancellationToken.None);
            Console.WriteLine($"wait inf+none: same={ReferenceEquals(p0.Task, wInf)} timers={tp.Timers.Count}");
            var wZeroCanceled = p0.Task.WaitAsync(TimeSpan.Zero, tp, canceled);
            Console.WriteLine($"wait zero+canceled: {wZeroCanceled.Status} timers={tp.Timers.Count}");

            var p1 = new TaskCompletionSource();
            var wTimeout = p1.Task.WaitAsync(TimeSpan.FromSeconds(5), tp);
            tp.Timers[0].Fire();
            Console.WriteLine($"wait void timeout: {wTimeout.Status} {wTimeout.Exception?.InnerException?.GetType().Name} disp={tp.DisposedCount}");

            var p2 = new TaskCompletionSource();
            var wDoneVoid = p2.Task.WaitAsync(TimeSpan.FromDays(30), tp);
            p2.SetResult();
            Console.WriteLine($"wait void complete: {wDoneVoid.Status} disp={tp.DisposedCount}");

            var p3 = new TaskCompletionSource<string>();
            var wRes = p3.Task.WaitAsync(TimeSpan.FromSeconds(5), tp);
            p3.SetResult("ok");
            Console.WriteLine($"wait T complete: {wRes.Status} val={wRes.Result} disp={tp.DisposedCount}");

            using var c = new CancellationTokenSource();
            var p4 = new TaskCompletionSource<int>();
            var wCancel = p4.Task.WaitAsync(TimeSpan.FromSeconds(5), tp, c.Token);
            c.Cancel();
            Console.WriteLine($"wait T cancel: {wCancel.Status} disp={tp.DisposedCount}");

            var p5 = new TaskCompletionSource<int>();
            var wTimeoutT = p5.Task.WaitAsync(TimeSpan.FromSeconds(5), tp);
            tp.Timers[4].Fire();
            Console.WriteLine($"wait T timeout: {wTimeoutT.Status} {wTimeoutT.Exception?.InnerException?.GetType().Name} disp={tp.DisposedCount}");

            var syncTp = new ManualTimeProvider { FireImmediatelyInCreate = true };
            var pSync = new TaskCompletionSource<int>();
            var wSync = pSync.Task.WaitAsync(TimeSpan.FromSeconds(5), syncTp);
            Console.WriteLine($"wait sync: {wSync.Status} {wSync.Exception?.InnerException?.GetType().Name} disp={syncTp.DisposedCount}");
        }

        // 5. CancellationTokenSource(TimeSpan, TimeProvider) and derived CTS.
        {
            var tp = new ManualTimeProvider();
            var cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, tp);
            Console.WriteLine($"cts inf: timers={tp.Timers.Count} disp={tp.DisposedCount} reset={cts.TryReset()}");
            cts.CancelAfter(2000);
            Console.WriteLine($"cts CancelAfter(2000): timers={tp.Timers.Count} due={tp.Timers[0].DueTime.TotalMilliseconds} disp={tp.DisposedCount} reset={cts.TryReset()}");
            cts.CancelAfter(Timeout.InfiniteTimeSpan);
            Console.WriteLine($"cts CancelAfter(inf): timers={tp.Timers.Count} changes={tp.Timers[0].ChangeCalls} due={tp.Timers[0].DueTime.TotalMilliseconds} disp={tp.DisposedCount} reset={cts.TryReset()}");
            cts.CancelAfter(TimeSpan.FromDays(30));
            Console.WriteLine($"cts CancelAfter(30d): timers={tp.Timers.Count} changes={tp.Timers[0].ChangeCalls} dueDays={tp.Timers[0].DueTime.TotalDays} disp={tp.DisposedCount}");
            cts.Cancel();
            Console.WriteLine($"cts Cancel(): canceled={cts.IsCancellationRequested} disp={tp.DisposedCount} reset={cts.TryReset()}");
            cts.CancelAfter(1000);
            Console.WriteLine($"cts CancelAfter post-cancel: changes={tp.Timers[0].ChangeCalls} disp={tp.DisposedCount}");
            cts.Dispose();
            Console.WriteLine($"cts Dispose(): disp={tp.DisposedCount}");

            var tp2 = new ManualTimeProvider();
            var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5), tp2);
            cts2.CancelAfter(0);
            Console.WriteLine($"cts CancelAfter(0): canceled={cts2.IsCancellationRequested} due={tp2.Timers[0].DueTime.TotalMilliseconds} disp={tp2.DisposedCount}");
            cts2.Dispose();
            Console.WriteLine($"cts2 Dispose(): disp={tp2.DisposedCount}");

            var tp3 = new ManualTimeProvider();
            var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5), tp3);
            tp3.Timers[0].Fire();
            Console.WriteLine($"cts3 Fire(): canceled={cts3.IsCancellationRequested} disp={tp3.DisposedCount}");
            cts3.Dispose();
            Console.WriteLine($"cts3 Dispose(): disp={tp3.DisposedCount}");

            var tp4 = new ManualTimeProvider();
            var cts4 = new CancellationTokenSource(TimeSpan.FromSeconds(5), tp4);
            cts4.Dispose();
            Console.WriteLine($"cts4 Dispose first: canceled={cts4.IsCancellationRequested} disp={tp4.DisposedCount}");
            tp4.Timers[0].Fire();
            Console.WriteLine($"cts4 stale Fire: canceled={cts4.IsCancellationRequested} disp={tp4.DisposedCount}");

            var tp5 = new ManualTimeProvider();
            var cts5 = new CancellationTokenSource(TimeSpan.FromSeconds(5), tp5);
            cts5.CancelAsync().GetAwaiter().GetResult();
            Console.WriteLine($"cts5 CancelAsync: canceled={cts5.IsCancellationRequested} disp={tp5.DisposedCount}");
            cts5.Dispose();

            var tp6 = new ManualTimeProvider { FireImmediatelyInCreate = true };
            var cts6 = new CancellationTokenSource(TimeSpan.FromSeconds(5), tp6);
            Console.WriteLine($"cts6 sync fire: canceled={cts6.IsCancellationRequested} timers={tp6.Timers.Count} disp={tp6.DisposedCount}");
            cts6.Dispose();
            Console.WriteLine($"cts6 Dispose(): disp={tp6.DisposedCount}");

            var tp7 = new ManualTimeProvider();
            using var cts7 = new CancellationTokenSource(TimeSpan.Zero, tp7);
            Console.WriteLine($"cts7 Zero: canceled={cts7.IsCancellationRequested} timers={tp7.Timers.Count} reset={cts7.TryReset()}");

            var tp8 = new ManualTimeProvider();
            using var derived = new DerivedTimeProviderCts(TimeSpan.FromSeconds(5), tp8);
            Console.WriteLine($"derived pre: canceled={derived.IsCancellationRequested} timers={tp8.Timers.Count} disp={tp8.DisposedCount}");
            tp8.Timers[0].Fire();
            Console.WriteLine($"derived post: canceled={derived.IsCancellationRequested} disp={tp8.DisposedCount}");
        }

        // 6. Receiver null-check happens after argument evaluation (C# evaluation order).
        {
            CancellationTokenSource nullCts = null!;
            int intEval = 0;
            try
            {
                nullCts.CancelAfter(((Func<int>)(() => { intEval++; return 10; }))());
            }
            catch (NullReferenceException)
            {
                Console.WriteLine($"null CancelAfter(int): eval={intEval} ex=NullReferenceException");
            }
            try
            {
                nullCts.CancelAfter(((Func<int>)(() => throw new InvalidOperationException("arg-int")))());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"null CancelAfter(int throw): ex={ex.GetType().Name}({ex.Message})");
            }

            int spanEval = 0;
            try
            {
                nullCts.CancelAfter(((Func<TimeSpan>)(() => { spanEval++; return TimeSpan.FromSeconds(1); }))());
            }
            catch (NullReferenceException)
            {
                Console.WriteLine($"null CancelAfter(TimeSpan): eval={spanEval} ex=NullReferenceException");
            }
            try
            {
                nullCts.CancelAfter(((Func<TimeSpan>)(() => throw new InvalidOperationException("arg-span")))());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"null CancelAfter(TimeSpan throw): ex={ex.GetType().Name}({ex.Message})");
            }
        }
    }
}
