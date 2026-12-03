// RegisteredWaitHandle.Unregister (#570): the object is signaled once the callbacks are done, and semaphores are waited on. Needs threads
// (tests/platform-skips.txt). What differs between operating systems is 1783's; registered mutexes are 1784's.
using System;
using System.Threading;

static string Try(Func<object> f)
{
    try { return "" + f(); }
    catch (Exception e) { return e.GetType().Name + ": " + e.Message.Replace(Environment.NewLine, " / "); }
}

// The thread that waited may hold its reference a moment longer than the registration, as in .NET.
static string Closed(WaitHandle handle)
{
    for (int i = 0; i < 10000; i++)
    {
        try { if (handle.WaitOne(0) && handle is Mutex mutex) mutex.ReleaseMutex(); }
        catch (ObjectDisposedException e) { return "closed: " + e.Message.Replace(Environment.NewLine, " / "); }
        Thread.Sleep(1);
    }
    return "still open";
}

// The object is signaled once the running callback is done.
foreach (EventWaitHandle signal in new EventWaitHandle[] { new ManualResetEvent(false), new AutoResetEvent(false) })
{
    var e = new ManualResetEvent(false);
    var entered = new ManualResetEvent(false);
    var go = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { entered.Set(); go.WaitOne(); }, null, -1, true);
    e.Set();
    entered.WaitOne();
    Console.WriteLine($"{signal.GetType().Name}: {r.Unregister(signal)}, pending {signal.WaitOne(0)}");
    var watched = new ManualResetEvent(false);
    var watch = ThreadPool.RegisterWaitForSingleObject(signal, (s, t) => { Console.WriteLine($"signaled, timed out {t}"); watched.Set(); }, null, 30000, true);
    go.Set();
    watched.WaitOne();
    watch.Unregister(null);
    signal.Dispose();
    Console.WriteLine($"after: {Closed(signal)}");
}
// No callback running: signaled by the time the wait was removed.
{
    var e = new ManualResetEvent(false);
    var signal = new AutoResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { }, null, -1, false);
    Console.WriteLine($"idle: {r.Unregister(signal)}, {signal.WaitOne(30000)}, again {r.Unregister(signal)}, {signal.WaitOne(0)}");
}
// Semaphores.
{
    var semaphore = new Semaphore(0, 10);
    var three = new CountdownEvent(3);
    var r = ThreadPool.RegisterWaitForSingleObject(semaphore, (s, t) => three.Signal(), null, -1, false);
    semaphore.Dispose();
    Console.WriteLine($"semaphore: {Try(() => semaphore.Release(3))}, {three.Wait(30000)}, {r.Unregister(null)}, {Closed(semaphore)}");
    var held = new Semaphore(0, 1);
    var timed = new ManualResetEvent(false);
    bool timedOut = false;
    r = ThreadPool.RegisterWaitForSingleObject(held, (s, t) => { timedOut = t; timed.Set(); }, null, 20, true);
    Console.WriteLine($"{timed.WaitOne(30000)} {timedOut}, {r.Unregister(null)}, {held.Release()}, {held.WaitOne(0)}");
}
