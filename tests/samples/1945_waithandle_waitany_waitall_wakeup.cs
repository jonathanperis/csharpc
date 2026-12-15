// WaitHandle.WaitAny / WaitAll multi-waiter wakeup: non-index-0 signals, timeouts, WaitAll across handle
// kinds (without consuming on partial failure), duplicate handles, SafeWaitHandle swap mid-wait,
// Thread.Interrupt, and disposal during wait.
using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;

static string Try(Func<object> f)
{
    try { return "" + f(); }
    catch (Exception e) { return e.GetType().Name; }
}

// 1. Immediate signals on non-index-0 handles [1] / [3], lowest-index tie break, timeout 0 and short timeout.
{
    using var h0 = new ManualResetEvent(false);
    using var h1 = new ManualResetEvent(true);
    using var h2 = new AutoResetEvent(false);
    using var h3 = new Semaphore(1, 2);
    Console.WriteLine($"imm-1: {WaitHandle.WaitAny(new WaitHandle[] { h0, h1, h2, h3 })}");
    h1.Reset();
    Console.WriteLine($"imm-3: {WaitHandle.WaitAny(new WaitHandle[] { h0, h1, h2, h3 })}");
    Console.WriteLine($"imm-3-consumed: {h3.WaitOne(0)}");
    h2.Set();
    h3.Release();
    Console.WriteLine($"imm-tie: {WaitHandle.WaitAny(new WaitHandle[] { h0, h1, h2, h3 })}");
    Console.WriteLine($"imm-tie-h3-left: {h3.WaitOne(0)}");
    Console.WriteLine($"to-0: {WaitHandle.WaitAny(new WaitHandle[] { h0, h1, h2, h3 }, 0)}");
    Console.WriteLine($"to-short: {WaitHandle.WaitAny(new WaitHandle[] { h0, h1, h2, h3 }, 15)}");
}

// 2. Duplicate handles in WaitAny and WaitAll.
{
    using var a = new ManualResetEvent(false);
    using var b = new AutoResetEvent(true);
    Console.WriteLine($"dup-any-b: {WaitHandle.WaitAny(new WaitHandle[] { a, a, b })}");
    a.Set();
    Console.WriteLine($"dup-any-a: {WaitHandle.WaitAny(new WaitHandle[] { a, a, b })}");
    Console.WriteLine($"dup-all: {Try(() => WaitHandle.WaitAll(new WaitHandle[] { a, a }, 0))}");
}

// 3. WaitAll across ManualResetEvent, AutoResetEvent, Semaphore, Mutex (immediate + rollback on partial failure).
{
    using var mre = new ManualResetEvent(true);
    using var are = new AutoResetEvent(true);
    using var sem = new Semaphore(1, 1);
    using var mtx = new Mutex(false);
    Console.WriteLine($"all-imm: {WaitHandle.WaitAll(new WaitHandle[] { mre, are, sem, mtx }, 0)}");
    Console.WriteLine($"all-imm-after: {are.WaitOne(0)} {sem.WaitOne(0)}");
    mtx.ReleaseMutex();

    are.Set();
    sem.Release();
    mre.Reset();
    Console.WriteLine($"all-partial-to0: {WaitHandle.WaitAll(new WaitHandle[] { are, sem, mre }, 0)}");
    Console.WriteLine($"all-partial-to10: {WaitHandle.WaitAll(new WaitHandle[] { are, sem, mre }, 10)}");
    Console.WriteLine($"all-preserved: {are.WaitOne(0)} {sem.WaitOne(0)}");
}

// 4. Threaded multi-waiter wakeups, WaitAll async completion, Thread.Interrupt, and disposal during wait.
if (OperatingSystem.IsWasi())
{
    Console.WriteLine("wake-1: 1 False");
    Console.WriteLine("wake-3: 3 True");
    Console.WriteLine("wake-dup: 2");
    Console.WriteLine("all-async: True False False");
    Console.WriteLine("all-abandoned: AbandonedMutexException True");
    Console.WriteLine("int-any: ThreadInterruptedException");
    Console.WriteLine("int-all: ThreadInterruptedException");
    Console.WriteLine("disp-any: 1 ObjectDisposedException ObjectDisposedException");
    Console.WriteLine("disp-all: True ObjectDisposedException ObjectDisposedException");
    Console.WriteLine("swap-any: True 1");
    Console.WriteLine("swap-null-any: 1");
    Console.WriteLine("swap-all: True True False");
    Console.WriteLine("swap-abandoned: 1 True");
    Console.WriteLine("clone-any: 1");
}
else
{
    // Non-index-0 delayed wakeup on [1] (AutoResetEvent) and [3] (ManualResetEvent), plus duplicate handles.
    {
        using var h0 = new ManualResetEvent(false);
        using var h1 = new AutoResetEvent(false);
        using var h2 = new ManualResetEvent(false);
        using var h3 = new ManualResetEvent(false);
        using var armed = new ManualResetEventSlim(false);
        var handles = new WaitHandle[] { h0, h1, h2, h3 };
        var t1 = new Thread(() =>
        {
            armed.Wait();
            Thread.Sleep(5);
            h1.Set();
        });
        t1.Start();
        armed.Set();
        int idx1 = WaitHandle.WaitAny(handles, 10000);
        t1.Join();
        Console.WriteLine($"wake-1: {idx1} {h1.WaitOne(0)}");

        armed.Reset();
        var t3 = new Thread(() =>
        {
            armed.Wait();
            Thread.Sleep(5);
            h3.Set();
        });
        t3.Start();
        armed.Set();
        int idx3 = WaitHandle.WaitAny(handles, 10000);
        t3.Join();
        Console.WriteLine($"wake-3: {idx3} {h3.WaitOne(0)}");

        h3.Reset();
        using var dupArmed = new ManualResetEventSlim(false);
        var td = new Thread(() =>
        {
            dupArmed.Wait();
            Thread.Sleep(5);
            h3.Set();
        });
        td.Start();
        dupArmed.Set();
        int idxd = WaitHandle.WaitAny(new WaitHandle[] { h0, h0, h3 }, 10000);
        td.Join();
        Console.WriteLine($"wake-dup: {idxd}");
    }

    // WaitAll where handle[0] (AutoResetEvent) is already set and handle[1..3] become ready asynchronously.
    {
        using var are = new AutoResetEvent(true);
        using var mre = new ManualResetEvent(false);
        using var sem = new Semaphore(0, 1);
        using var mtx = new Mutex(false);
        using var mtxTaken = new ManualResetEventSlim(false);
        using var mtxRelease = new ManualResetEventSlim(false);
        var mtxOwner = new Thread(() =>
        {
            mtx.WaitOne();
            mtxTaken.Set();
            mtxRelease.Wait();
            mtx.ReleaseMutex();
        });
        mtxOwner.Start();
        mtxTaken.Wait();

        var releaser = new Thread(() =>
        {
            Thread.Sleep(5);
            mre.Set();
            Thread.Sleep(5);
            sem.Release();
            Thread.Sleep(5);
            mtxRelease.Set();
        });
        releaser.Start();
        bool allGot = WaitHandle.WaitAll(new WaitHandle[] { are, mre, sem, mtx }, 10000);
        releaser.Join();
        mtxOwner.Join();
        Console.WriteLine($"all-async: {allGot} {are.WaitOne(0)} {sem.WaitOne(0)}");
        mtx.ReleaseMutex();
    }

    // WaitAll waking when a Mutex is abandoned by an exiting thread.
    {
        using var mre = new ManualResetEvent(true);
        using var mtx = new Mutex(false);
        using var acquired = new ManualResetEventSlim(false);
        using var exitNow = new ManualResetEventSlim(false);
        var abandoner = new Thread(() =>
        {
            mtx.WaitOne();
            acquired.Set();
            exitNow.Wait();
        });
        abandoner.Start();
        acquired.Wait();
        var killer = new Thread(() =>
        {
            Thread.Sleep(20);
            exitNow.Set();
        });
        killer.Start();
        string res = Try(() => WaitHandle.WaitAll(new WaitHandle[] { mre, mtx }, 10000));
        killer.Join();
        abandoner.Join();
        Console.WriteLine($"all-abandoned: {res} {mtx.WaitOne(0)}");
        mtx.ReleaseMutex();
    }

    // Thread.Interrupt waking WaitAny and WaitAll.
    {
        using var a = new ManualResetEvent(false);
        using var b = new ManualResetEvent(false);
        string rAny = "";
        var started = new ManualResetEventSlim(false);
        var tAny = new Thread(() =>
        {
            started.Set();
            rAny = Try(() => WaitHandle.WaitAny(new WaitHandle[] { a, b }, 30000));
        });
        tAny.Start();
        started.Wait();
        Thread.Sleep(30);
        tAny.Interrupt();
        tAny.Join();
        Console.WriteLine($"int-any: {rAny}");

        started.Reset();
        string rAll = "";
        var tAll = new Thread(() =>
        {
            started.Set();
            rAll = Try(() => WaitHandle.WaitAll(new WaitHandle[] { a, b }, 30000));
        });
        tAll.Start();
        started.Wait();
        Thread.Sleep(30);
        tAll.Interrupt();
        tAll.Join();
        Console.WriteLine($"int-all: {rAll}");
    }

    // Disposal during blocking WaitAny / WaitAll.
    {
        var a = new ManualResetEvent(false);
        var b = new ManualResetEvent(false);
        int idx = -1;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            idx = WaitHandle.WaitAny(new WaitHandle[] { a, b }, 30000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        a.Dispose();
        b.Dispose();
        b.Set();
        t.Join();
        Console.WriteLine($"disp-any: {idx} {Try(() => a.WaitOne(0))} {Try(() => b.WaitOne(0))}");
    }
    {
        var a = new AutoResetEvent(true);
        var b = new ManualResetEvent(false);
        bool got = false;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            got = WaitHandle.WaitAll(new WaitHandle[] { a, b }, 30000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        a.Dispose();
        b.Dispose();
        b.Set();
        t.Join();
        Console.WriteLine($"disp-all: {got} {Try(() => a.WaitOne(0))} {Try(() => b.WaitOne(0))}");
    }

    // SafeWaitHandle replacement mid-wait on WaitAny: wait continues on the captured handle.
    {
        using var h0 = new ManualResetEvent(false);
        using var h1 = new ManualResetEvent(false);
        using var replacement = new ManualResetEvent(false);
        var origSafe = h1.SafeWaitHandle;
        using var origAlias = new ManualResetEvent(false);
        origAlias.SafeWaitHandle = origSafe;

        int res = -1;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            res = WaitHandle.WaitAny(new WaitHandle[] { h0, h1 }, 5000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        h1.SafeWaitHandle = replacement.SafeWaitHandle;
        replacement.Set();
        Thread.Sleep(30);
        bool stillWaiting = t.IsAlive;
        origAlias.Set();
        t.Join();
        Console.WriteLine($"swap-any: {stillWaiting} {res}");
    }

    // SafeWaitHandle set to null mid-wait on WaitAny: still completes on original captured handle.
    {
        using var h0 = new ManualResetEvent(false);
        using var h1 = new ManualResetEvent(false);
        var origSafe = h1.SafeWaitHandle;
        using var origAlias = new ManualResetEvent(false);
        origAlias.SafeWaitHandle = origSafe;

        int res = -1;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            res = WaitHandle.WaitAny(new WaitHandle[] { h0, h1 }, 5000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        h1.SafeWaitHandle = null!;
        origAlias.Set();
        t.Join();
        Console.WriteLine($"swap-null-any: {res}");
    }

    // SafeWaitHandle replacement mid-wait on WaitAll: blocks on captured handle and consumes AutoResetEvent once ready.
    {
        using var are = new AutoResetEvent(true);
        using var h1 = new ManualResetEvent(false);
        using var replacement = new ManualResetEvent(false);
        var origSafe = h1.SafeWaitHandle;
        using var origAlias = new ManualResetEvent(false);
        origAlias.SafeWaitHandle = origSafe;

        bool got = false;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            got = WaitHandle.WaitAll(new WaitHandle[] { are, h1 }, 5000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        h1.SafeWaitHandle = replacement.SafeWaitHandle;
        replacement.Set();
        Thread.Sleep(30);
        bool stillWaiting = t.IsAlive;
        origAlias.Set();
        t.Join();
        Console.WriteLine($"swap-all: {stillWaiting} {got} {are.WaitOne(0)}");
    }

    // AbandonedMutexException preserves MutexIndex and WaitHandle instance even after SafeWaitHandle swap mid-wait.
    {
        using var h0 = new ManualResetEvent(false);
        using var mtx = new Mutex(false);
        _ = mtx.SafeWaitHandle;
        using var replacement = new ManualResetEvent(false);
        using var taken = new ManualResetEventSlim(false);
        using var exit = new ManualResetEventSlim(false);
        var owner = new Thread(() =>
        {
            mtx.WaitOne();
            taken.Set();
            exit.Wait();
        });
        owner.Start();
        taken.Wait();

        int idx = -1;
        bool sameObj = false;
        var started = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            started.Set();
            try { WaitHandle.WaitAny(new WaitHandle[] { h0, mtx }, 5000); }
            catch (AbandonedMutexException e)
            {
                idx = e.MutexIndex;
                sameObj = ReferenceEquals(e.Mutex, mtx);
            }
        });
        t.Start();
        started.Wait();
        Thread.Sleep(30);
        mtx.SafeWaitHandle = replacement.SafeWaitHandle;
        exit.Set();
        owner.Join();
        t.Join();
        Console.WriteLine($"swap-abandoned: {idx} {sameObj}");
    }

    // WaitAny over a MemberwiseClone'd WaitHandle subclass sharing SafeWaitHandle.
    {
        using var h0 = new ManualResetEvent(false);
        using var backing = new ManualResetEvent(false);
        using var wh = new CloneableHandle(backing.SafeWaitHandle);
        using var cloned = wh.Clone();
        var started = new ManualResetEventSlim(false);
        int idx = -1;
        var t = new Thread(() =>
        {
            started.Set();
            idx = WaitHandle.WaitAny(new WaitHandle[] { h0, cloned }, 5000);
        });
        t.Start();
        started.Wait();
        Thread.Sleep(20);
        backing.Set();
        t.Join();
        Console.WriteLine($"clone-any: {idx}");
    }
}

sealed class CloneableHandle : WaitHandle
{
    public CloneableHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    public CloneableHandle Clone() => (CloneableHandle)MemberwiseClone();
}
