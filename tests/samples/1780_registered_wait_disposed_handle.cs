// A ThreadPool registration holds a reference on its wait handle (#570): disposing the handle meanwhile leaves it usable until the wait
// is over, when it closes; registering on a closed one throws in the caller. Needs threads (tests/platform-skips.txt).
using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;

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

// Disposed right after registering: every one still times out.
using (var done = new ManualResetEvent(false))
{
    int ran = 0;
    for (int i = 0; i < 50; i++)
    {
        var e = new ManualResetEvent(false);
        ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { if (t && Interlocked.Increment(ref ran) == 50) done.Set(); }, null, 50, true);
        e.Dispose();
    }
    Console.WriteLine($"timed out after dispose: {done.WaitOne(30000)} {ran}");
}
// Signaled, then disposed.
using (var done = new ManualResetEvent(false))
{
    int ran = 0;
    for (int i = 0; i < 50; i++)
    {
        var e = new ManualResetEvent(false);
        ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { if (!t && Interlocked.Increment(ref ran) == 50) done.Set(); }, null, -1, true);
        e.Set();
        e.Dispose();
    }
    Console.WriteLine($"signaled then disposed: {done.WaitOne(30000)} {ran}");
}
var called = new AutoResetEvent(false);
bool timedOut = false;
WaitOrTimerCallback callback = (s, t) => { timedOut = t; called.Set(); };

// Until the registration ends the disposed handle works, for waits, signals and more registrations.
{
    var e = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, true);
    e.Dispose();
    e.Close();
    Console.WriteLine($"disposed: wait {Try(() => e.WaitOne(0))}, closed {e.SafeWaitHandle.IsClosed}, register {Try(() => ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, true).Unregister(null))}");
    Console.WriteLine($"set {Try(() => e.Set())}, called {called.WaitOne(30000)}, timed out {timedOut}, unregister {r.Unregister(null)} {r.Unregister(null)}");
    Console.WriteLine($"ended: {Closed(e)}; set {Try(() => e.Set())}; closed {e.SafeWaitHandle.IsClosed}; register {Try(() => ThreadPool.RegisterWaitForSingleObject(e, callback, null, 0, true))}");
}
// A repeating registration goes on after the dispose; Unregister ends it.
{
    var e = new AutoResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, false);
    e.Dispose();
    for (int i = 0; i < 3; i++) Console.WriteLine($"repeat: set {Try(() => e.Set())}, called {called.WaitOne(30000)}, timed out {timedOut}");
    Console.WriteLine($"unregister: {r.Unregister(null)}, {Closed(e)}");
    e = new AutoResetEvent(false);
    r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, 20, false);
    e.Dispose();
    for (int i = 0; i < 3; i++) Console.WriteLine($"repeat: called {called.WaitOne(30000)}, timed out {timedOut}");
    var ended = new ManualResetEvent(false);
    Console.WriteLine($"unregister: {r.Unregister(ended)}, {Closed(e)}");
    ended.WaitOne();
    called.Reset();
}
// Never fired: Unregister gives the reference back, and nothing consumes the signal any more.
for (int i = 0; i < 200; i++)
{
    var e = new AutoResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { }, null, -1, (i & 1) == 0);
    if (i % 4 < 2) r.Unregister(null);
    e.Set();
    if (i % 4 < 2 && !e.WaitOne(0)) Console.WriteLine("signal lost");
    e.Dispose();
    r.Unregister(null);
    if (Closed(e) == "still open") Console.WriteLine("leaked");
}
// A signal racing with Unregister is either reported or left.
{
    int lost = 0;
    for (int i = 0; i < 200; i++)
    {
        int n = 0;
        var e = new AutoResetEvent(false);
        var ended = new ManualResetEvent(false);
        var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => n++, null, -1, false);
        if ((i & 1) == 0) Thread.Yield();
        e.Set();
        r.Unregister(ended);
        ended.WaitOne();
        if (n == 0 && !e.WaitOne(0)) lost++;
    }
    Console.WriteLine($"lost: {lost}");
}
// The SafeWaitHandle itself disposed, and one referenced by the program.
{
    var e = new ManualResetEvent(false);
    SafeWaitHandle safe = e.SafeWaitHandle;
    var r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, true);
    safe.Dispose();
    bool added = false;
    Console.WriteLine($"safe: closed {safe.IsClosed}, wait {Try(() => e.WaitOne(0))}, add {Try(() => { safe.DangerousAddRef(ref added); return added; })}, set {Try(() => e.Set())}, called {called.WaitOne(30000)} {timedOut}");
    r.Unregister(null);
    Console.WriteLine($"own reference: closed {safe.IsClosed}, wait {Try(() => e.WaitOne(0))}");
    safe.DangerousRelease();
    Console.WriteLine($"released: {Closed(e)}, {safe.IsClosed}");
    e = new ManualResetEvent(false);
    r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, true);
    e.Dispose();
    safe = e.SafeWaitHandle; // first asked for after the dispose
    Console.WriteLine($"late: closed {safe.IsClosed}, {r.Unregister(null)}, {Closed(e)} {safe.IsClosed}, {Try(() => { safe.DangerousRelease(); return 0; })}");
    e = new ManualResetEvent(false);
    e.SafeWaitHandle.Dispose();
    Console.WriteLine($"closed: {Try(() => ThreadPool.RegisterWaitForSingleObject(e, callback, null, 0, true))}");
}
// Objects deriving from WaitHandle (as Process's exit handle) share the event's handle.
{
    var source = new ManualResetEvent(false);
    var borrowed = new Borrowed(source);
    var r = ThreadPool.RegisterWaitForSingleObject(borrowed, callback, null, -1, true);
    borrowed.Dispose();
    Console.WriteLine($"borrower disposed: {Try(() => borrowed.WaitOne(0))}, source {source.WaitOne(0)}, set {source.Set()}, called {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}, source {Try(() => source.WaitOne(0))}");
    source = new ManualResetEvent(false);
    borrowed = new Borrowed(source);
    r = ThreadPool.RegisterWaitForSingleObject(borrowed, callback, null, -1, true);
    source.Dispose();
    Console.WriteLine($"source disposed: {Try(() => borrowed.WaitOne(0))}, set {Try(() => source.Set())}, called {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}, {Closed(borrowed)}");
    Console.WriteLine($"register: {Try(() => ThreadPool.RegisterWaitForSingleObject(borrowed, callback, null, 0, true))}");
}
// The registration goes on waiting on the handle it was made with.
{
    var e = new ManualResetEvent(false);
    var other = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, 100, true);
    var own = e.SafeWaitHandle;
    e.SafeWaitHandle = other.SafeWaitHandle;
    e.Set();
    Console.WriteLine($"replaced: called {called.WaitOne(30000)}, timed out {timedOut}, other {other.WaitOne(0)}, {r.Unregister(null)}");
    other.Reset();
    r = ThreadPool.RegisterWaitForSingleObject(e, callback, null, -1, true);
    e.SafeWaitHandle = own;
    var sharing = new ManualResetEvent(false) { SafeWaitHandle = own };
    Console.WriteLine($"own again: {sharing.Set()} {e.WaitOne(0)} {other.WaitOne(0)}, set {other.Set()}, called {called.WaitOne(30000)} {timedOut}, {r.Unregister(null)}");
    own.Dispose();
    Console.WriteLine($"own closed: {Closed(e)}, {Closed(sharing)}, {other.WaitOne(0)}");
    e.SafeWaitHandle = other.SafeWaitHandle;
    r = ThreadPool.RegisterWaitForSingleObject(new ManualResetEvent(false), callback, null, -1, true);
    Console.WriteLine($"blocking: {r.Unregister(new Bare())}, bare: {Try(() => new Bare().WaitOne(0))}");
}
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(null!, null!, null, -2, true)));
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(null!, null!, null, 3000000000u, true)));
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(null!, null!, null, 3000000000L, true)));
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(null!, null!, null, TimeSpan.FromMilliseconds(-2), true)));
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(null!, null!, null, TimeSpan.FromDays(40), true)));
Console.WriteLine(Try(() => ThreadPool.RegisterWaitForSingleObject(called, null!, null, -1, true)));

sealed class Bare : WaitHandle { }

sealed class Borrowed : WaitHandle
{
    public Borrowed(WaitHandle source) => SafeWaitHandle = source.SafeWaitHandle;

    protected override void Dispose(bool explicitDisposing)
    {
        SafeWaitHandle = null!;
        base.Dispose(explicitDisposing);
    }
}
