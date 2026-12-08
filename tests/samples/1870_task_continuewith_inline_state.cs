// Covers Task.ContinueWith, Task.Factory.StartNew, inline Task.AsyncState/CreationOptions,
// ExecuteSynchronously inline dispatch vs RunContinuationsAsynchronously, DenyChildAttach vs
// AttachedToParent, AsyncLocal flow across ContinueWith, and CancellationToken.None registration (#642).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static readonly AsyncLocal<string?> s_flow = new();
    [ThreadStatic] static bool t_inCaller;

    static async Task Main()
    {
        // 1. Completed antecedent + state + DenyChildAttach (the Dns.RunAsync pattern)
        var t1 = Task.CompletedTask.ContinueWith(
            static (prev, key) => Task.FromResult($"{key}:{prev.IsCompletedSuccessfully}"),
            "localhost",
            CancellationToken.None,
            TaskContinuationOptions.DenyChildAttach,
            TaskScheduler.Default);
        Console.WriteLine($"cont state={t1.AsyncState} opts={t1.CreationOptions} res={(await t1).Result}");
        try { t1.Start(); } catch (InvalidOperationException) { Console.WriteLine("cont start rejected"); }

        // Value-type and tuple results from ContinueWith with state
        var t2 = Task.FromResult(21).ContinueWith(
            static (prev, state) => (prev.Result * (int)state!, prev.CreationOptions),
            2,
            CancellationToken.None,
            TaskContinuationOptions.DenyChildAttach,
            TaskScheduler.Default);
        var r2 = await t2;
        Console.WriteLine($"cont<T> state={t2.AsyncState} opts={t2.CreationOptions} tuple=({r2.Item1},{r2.Item2})");

        // 2. ExecuteSynchronously on already-completed antecedent runs inline and does not leak AsyncLocal
        s_flow.Value = "outer";
        t_inCaller = true;
        bool ranInline = false;
        string? seenInside = null;
        var inlineTask = Task.CompletedTask.ContinueWith(_ =>
        {
            ranInline = t_inCaller;
            seenInside = s_flow.Value;
            s_flow.Value = "inner-mutated";
        }, TaskContinuationOptions.ExecuteSynchronously);
        t_inCaller = false;
        inlineTask.Wait();
        Console.WriteLine($"inline={ranInline} inside={seenInside} after={s_flow.Value}");

        // Deep ExecuteSynchronously chain must not overflow the stack
        Task<int> chain = Task.FromResult(0);
        for (int i = 0; i < 64; i++)
            chain = chain.ContinueWith(static t => t.Result + 1, TaskContinuationOptions.ExecuteSynchronously);
        Console.WriteLine($"chain={await chain}");

        // 3. Pending antecedent with RunContinuationsAsynchronously honors async continuations
        var rcaTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool rcaSawCaller = false;
        var rcaCont = rcaTcs.Task.ContinueWith(t =>
        {
            rcaSawCaller = t_inCaller;
            return t.Result + 1;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        t_inCaller = true;
        rcaTcs.SetResult(99);
        t_inCaller = false;
        Console.WriteLine($"rca inline={rcaSawCaller} res={await rcaCont}");

        // 4. AsyncLocal flows into deferred ContinueWith from registration context
        s_flow.Value = "deferred-ctx";
        var gate = new TaskCompletionSource();
        var deferredCont = gate.Task.ContinueWith(static _ => s_flow.Value);
        s_flow.Value = "changed-later";
        gate.SetResult();
        Console.WriteLine($"deferred flow={await deferredCont}");
        s_flow.Value = null;

        // 5. Filtering, LazyCancellation, and cancellation on ContinueWith
        var cts = new CancellationTokenSource();
        var canceledEarly = new CancellationToken(true);
        var filtered = Task.FromException(new InvalidOperationException("x"))
            .ContinueWith(_ => 1, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        Console.WriteLine($"filtered={filtered.Status} contOpts={filtered.CreationOptions}");

        var precanceled = Task.CompletedTask.ContinueWith(_ => 1, canceledEarly);
        Console.WriteLine($"precanceled={precanceled.Status}");

        var lazyGate = new TaskCompletionSource();
        var lazyCts = new CancellationTokenSource();
        var lazyCont = lazyGate.Task.ContinueWith(_ => 1, lazyCts.Token, TaskContinuationOptions.LazyCancellation, TaskScheduler.Default);
        lazyCts.Cancel();
        bool doneBeforeAntecedent = lazyCont.IsCompleted;
        lazyGate.SetResult();
        try { await lazyCont; }
        catch (TaskCanceledException) { Console.WriteLine($"lazy early={doneBeforeAntecedent} final={lazyCont.Status}"); }

        var eagerGate = new TaskCompletionSource();
        var eagerCont = eagerGate.Task.ContinueWith(_ => 1, cts.Token);
        cts.Cancel();
        Console.WriteLine($"eager={eagerCont.Status}");
        eagerGate.SetResult();

        // 6. StartNew with/without state and DenyChildAttach vs AttachedToParent
        int attachedDone = 0;
        var parentWithChild = Task.Factory.StartNew(() =>
        {
            Task.Factory.StartNew(() =>
            {
                Thread.SpinWait(1000);
                Volatile.Write(ref attachedDone, 1);
            }, TaskCreationOptions.AttachedToParent);
        });
        await parentWithChild;
        Console.WriteLine($"attached child waited={Volatile.Read(ref attachedDone) == 1}");

        var denyGate = new ManualResetEventSlim();
        Task? detachedChild = null;
        var parentDeny = Task.Factory.StartNew(() =>
        {
            detachedChild = Task.Factory.StartNew(() => denyGate.Wait(), TaskCreationOptions.AttachedToParent);
        }, TaskCreationOptions.DenyChildAttach);
        await parentDeny;
        bool finishedBeforeChild = parentDeny.IsCompleted && !detachedChild!.IsCompleted;
        denyGate.Set();
        await detachedChild!;
        Console.WriteLine($"deny child skipped={finishedBeforeChild} opts={parentDeny.CreationOptions}");

        // 7. Derived TaskCompletionSource with state + options + StartNew Task.CurrentId
        var myTcs = new DerivedTcs("sub-state", TaskCreationOptions.AttachedToParent);
        myTcs.SetResult(7);
        Console.WriteLine($"derived state={myTcs.Task.AsyncState} opts={myTcs.Task.CreationOptions} res={await myTcs.Task}");
        Console.WriteLine($"null state opts={new TaskCompletionSource<int>(null, TaskCreationOptions.RunContinuationsAsynchronously).Task.CreationOptions}");

        int? cid = await Task.Factory.StartNew(static s =>
        {
            var inner = Task.CurrentId;
            return inner.HasValue && s!.Equals("id-check") ? 1 : 0;
        }, "id-check", CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        Console.WriteLine($"currentId ok={cid == 1}");

        // 8. CancellationToken.None registrations (fast no-alloc path + argument validation)
        CancellationToken.None.Register(() => Console.WriteLine("never")).Dispose();
        CancellationToken.None.Register(() => Console.WriteLine("never"), true).Unregister();
        CancellationToken.None.Register(_ => Console.WriteLine("never"), "st").Dispose();
        CancellationToken.None.Register(_ => Console.WriteLine("never"), "st", false).Dispose();
        CancellationToken.None.Register((_, _) => Console.WriteLine("never"), "st").Dispose();
        try { CancellationToken.None.Register((Action)null!); }
        catch (ArgumentNullException) { Console.WriteLine("null reg rejected"); }
    }

    sealed class DerivedTcs : TaskCompletionSource<int>
    {
        public DerivedTcs(object? state, TaskCreationOptions options) : base(state, options) { }
    }
}
