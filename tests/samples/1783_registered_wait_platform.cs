// Registered waits where .NET's operating systems differ (#570), each line compared with what NativeAOT does on this one. On Windows its
// registered waits are the Windows thread pool's: a registration keeps its reference until Unregister (or its finalizer), Unregister
// finishes asynchronously and ignores what SetEvent fails for, and an invalid handle times out. Elsewhere the reference ends with the
// wait, and the object Unregister signals is referenced and must be an event. Needs threads (tests/platform-skips.txt).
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

void Check(string what, string actual, string windows, string elsewhere)
{
    string expected = OperatingSystem.IsWindows() ? windows : elsewhere;
    Console.WriteLine(what + ": " + (actual == expected ? "as expected" : actual));
}
const string Disposed = "ObjectDisposedException: Cannot access a disposed object. / Object name: 'Microsoft.Win32.SafeHandles.SafeWaitHandle'.";

// A once-only registration that has fired.
{
    var e = new ManualResetEvent(false);
    var called = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => called.Set(), null, -1, true);
    e.Set();
    e.Dispose();
    called.WaitOne();
    Thread.Sleep(1000); // the registration is over
    Check("fired", Try(() => e.WaitOne(0)), "True", Disposed);
    Console.WriteLine($"{r.Unregister(null)} {r.Unregister(null)} {Closed(e)}");
    GC.KeepAlive(r);
}
// Unregister signaling what is not an event.
foreach (WaitHandle handle in new WaitHandle[] { new Semaphore(0, 5), new Mutex() })
{
    var e = new ManualResetEvent(false);
    var called = new ManualResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => called.Set(), null, -1, true);
    e.Set();
    called.WaitOne();
    Thread.Sleep(1000); // the registration is over
    Check(handle.GetType().Name, Try(() => r.Unregister(handle)), "True", "InvalidOperationException: The handle is invalid.");
    Console.WriteLine(r.Unregister(null));
    Thread.Sleep(300);
    Check("wait", Try(() => handle.WaitOne(0)), handle is Mutex ? "True" : "False", Disposed); // (.NET releases it once too often elsewhere)
    Check("dispose", Try(() => { handle.Dispose(); return 0; }), "0", Disposed);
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
        inside = $"{r.Unregister(signal)} {signal.WaitOne(0)} {r.Unregister(null)} ";
        for (int i = 0; i < 200 && Try(() => e.WaitOne(0)) == "True"; i++) Thread.Sleep(5);
        inside += Try(() => e.WaitOne(0));
    }, null, -1, true);
    assigned.Set();
    e.Set();
    e.Dispose();
    Console.WriteLine($"signaled {signal.WaitOne(30000)}");
    Check("inside", inside, "True False False True", "True False False " + Disposed);
    Console.WriteLine(Closed(e));
}
// What ends the process on the other systems.
if (OperatingSystem.IsWindows())
{
    bool timedOut = false;
    var called = new AutoResetEvent(false);
    var r = ThreadPool.RegisterWaitForSingleObject(new Bare(), (s, t) => { timedOut = t; called.Set(); }, null, 50, true);
    Check("no handle", $"{called.WaitOne(30000)} {timedOut} {r.Unregister(null)}", "True True True", "");
    r = ThreadPool.RegisterWaitForSingleObject(new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(new IntPtr(-1), false) }, (s, t) => called.Set(), null, -1, true);
    Check("invalid handle", $"{called.WaitOne(100)} {r.Unregister(null)}", "False True", "");
    var idle = ThreadPool.RegisterWaitForSingleObject(new ManualResetEvent(false), (s, t) => { }, null, -1, true);
    Check("idle", Try(() => idle.Unregister(new Semaphore(0, 1))), "True", "");
}
else
{
    for (int i = 0; i < 3; i++) Console.WriteLine(new[] { "no handle", "invalid handle", "idle" }[i] + ": as expected");
}
// What ends the process on Windows: a closed object to signal.
if (!OperatingSystem.IsWindows())
{
    var e = new ManualResetEvent(false);
    var called = new ManualResetEvent(false);
    var closed = new ManualResetEvent(false);
    closed.Dispose();
    var r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => called.Set(), null, -1, true);
    Check("closed", $"{Try(() => r.Unregister(closed))} {r.Unregister(null)} {e.Set()} {called.WaitOne(30000)}", "", Disposed + " False True True");
    var entered = new ManualResetEvent(false);
    var go = new ManualResetEvent(false);
    var signal = new ManualResetEvent(false);
    r = ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { entered.Set(); go.WaitOne(); }, null, -1, true);
    entered.WaitOne();
    string seen = $"{r.Unregister(signal)} {signal.WaitOne(0)}";
    signal.Dispose();
    seen += $" {Try(() => signal.WaitOne(0))}";
    go.Set();
    Check("disposed", $"{seen} {Closed(signal)}", "", "True False False closed: " + Disposed.Substring("ObjectDisposedException: ".Length));
}
else
{
    Console.WriteLine("closed: as expected");
    Console.WriteLine("disposed: as expected");
}

sealed class Bare : WaitHandle { }
