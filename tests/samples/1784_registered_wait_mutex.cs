// Registered waits on mutexes (#570): the pool's wait thread acquires and keeps them. Not on Windows, where NativeAOT's thread pool can't
// wait on one (tests/platform-skips.txt).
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
