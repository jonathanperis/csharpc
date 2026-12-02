// RegisteredWaitHandle.Unregister (#570): the signaled object is held until it is set, only an event can be, Unregister works from inside
// the callback, and semaphores and mutexes are waited on. Needs threads (tests/platform-skips.txt).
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

// The object is signaled once the running callback is done, even when it was disposed meanwhile.
foreach (EventWaitHandle signal in new EventWaitHandle[] { new ManualResetEvent(false), new AutoResetEvent(false) })
{
    var e = new ManualResetEvent(false);
    var entered = new ManualResetEvent(false);
    var go = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { entered.Set(); go.WaitOne(); }, null, -1, true);
    e.Set();
    entered.WaitOne();
    Console.WriteLine($"{signal.GetType().Name}: {r.Unregister(signal)}, pending {signal.WaitOne(0)}");
    signal.Dispose();
    Console.WriteLine($"disposed: {Try(() => signal.WaitOne(0))}");
    var watched = new ManualResetEvent(false);
    var watch = ThreadPool.RegisterWaitForSingleObject(signal, (s, t) => { Console.WriteLine($"signaled, timed out {t}"); watched.Set(); }, null, 30000, true);
    go.Set();
    watched.WaitOne();
    watch.Unregister(null);
    Console.WriteLine($"after: {Closed(signal)}");
}
// No callback running: signaled by the time the wait was removed.
{
    var e = new ManualResetEvent(false);
    var signal = new AutoResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { }, null, -1, false);
    Console.WriteLine($"idle: {r.Unregister(signal)}, {signal.WaitOne(30000)}, again {r.Unregister(signal)}, {signal.WaitOne(0)}");
}
// A closed object throws and the wait goes on, but the registration counts as unregistered.
{
    var e = new ManualResetEvent(false);
    var called = new ManualResetEvent(false);
    var closed = new ManualResetEvent(false);
    closed.Dispose();
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => called.Set(), null, -1, true);
    Console.WriteLine($"closed: {Try(() => r.Unregister(closed))}, again {r.Unregister(null)}");
    e.Set();
    Console.WriteLine($"called {called.WaitOne(30000)}");
}
// A semaphore or a mutex is not an event.
foreach (WaitHandle handle in new WaitHandle[] { new Semaphore(0, 5), new Mutex() })
{
    var e = new ManualResetEvent(false);
    var called = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => called.Set(), null, -1, true);
    e.Set();
    called.WaitOne();
    Thread.Sleep(1000); // the registration is over
    Console.WriteLine($"{handle.GetType().Name}: {Try(() => r.Unregister(handle))}, again {r.Unregister(null)}, {Try(() => handle.WaitOne(0))}; {Try(() => { handle.Dispose(); return 0; })}"); // (.NET released it once too often)
}
// From inside the callback, of a handle disposed before it.
{
    RegisteredWaitHandle r = null!;
    var assigned = new ManualResetEvent(false);
    var e = new ManualResetEvent(false);
    var signal = new ManualResetEvent(false);
    string inside = "";
    r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) =>
    {
        assigned.WaitOne();
        if (inside == "") inside = $"{r.Unregister(signal)}, signaled {signal.WaitOne(0)}, {Closed(e)}";
    }, null, -1, true);
    assigned.Set();
    e.Set();
    e.Dispose();
    Console.WriteLine($"{signal.WaitOne(30000)}: {inside}");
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
// Mutexes: the pool's wait thread acquires and keeps them.
{
    var mutex = new Mutex();
    var called = new AutoResetEvent(false);
    bool timedOut = true;
    WaitOrTimerCallback callback = (s, t) => { timedOut = t; called.Set(); };
    var r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, -1, true);
    Console.WriteLine($"mutex: {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}, here {mutex.WaitOne(100)}, {Try(() => { mutex.ReleaseMutex(); return ""; })}");
    r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, 30000, true);
    Console.WriteLine($"again: {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}");
    mutex = new Mutex(true);
    r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, -1, true);
    mutex.Dispose();
    Console.WriteLine($"disposed: {Try(() => { mutex.ReleaseMutex(); return "released"; })}, {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}, {Closed(mutex)}");
    mutex = new Mutex(true);
    r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, 30, true);
    Console.WriteLine($"owned: {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}");
    r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, -1, true);
    mutex.Dispose();
    Console.WriteLine($"never: {r.Unregister(null)}, {Closed(mutex)}");
    mutex = new Mutex();
    var owner = new Thread(() => mutex.WaitOne());
    owner.Start();
    owner.Join();
    r = ThreadPool.RegisterWaitForSingleObject(mutex, callback, null, -1, true);
    Console.WriteLine($"abandoned: {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}");
    int count = 0;
    var five = new ManualResetEvent(false);
    mutex = new Mutex();
    r = ThreadPool.RegisterWaitForSingleObject(mutex, (s, t) => { if (Interlocked.Increment(ref count) == 5) five.Set(); }, null, -1, false);
    Console.WriteLine($"repeating: {five.WaitOne(30000)}, {r.Unregister(null)}");
}
