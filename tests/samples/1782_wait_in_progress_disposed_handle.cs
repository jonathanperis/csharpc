// A wait in progress holds a reference on its handles (#570): disposing one meanwhile leaves it usable until the wait is over, then it is
// closed. Needs threads (tests/platform-skips.txt).
using System;
using System.Threading;

static string Try(Func<object> f)
{
    try { return "" + f(); }
    catch (Exception e) { return e.GetType().Name + ": " + e.Message.Replace(Environment.NewLine, " / "); }
}

static Thread Blocked(Action wait)
{
    var thread = new Thread(() => wait());
    thread.Start();
    Thread.Sleep(300); // in its wait by now
    return thread;
}

bool got = false;
{
    var e = new ManualResetEvent(false);
    var thread = Blocked(() => got = e.WaitOne(30000));
    e.Dispose();
    Console.WriteLine($"WaitOne: {Try(() => e.WaitOne(0))}, closed {e.SafeWaitHandle.IsClosed}, set {Try(() => e.Set())}");
    thread.Join();
    Console.WriteLine($"{got}, closed {e.SafeWaitHandle.IsClosed}, {Try(() => e.WaitOne(0))}, {Try(() => e.Reset())}");
}
{
    var e = new AutoResetEvent(false);
    var thread = Blocked(() => got = e.WaitOne(600));
    e.Dispose();
    thread.Join();
    Console.WriteLine($"timeout: {got}, {Try(() => e.Set())}");
}
{
    var e = new AutoResetEvent(false);
    var safe = e.SafeWaitHandle;
    var thread = Blocked(() => got = e.WaitOne(30000));
    safe.Dispose();
    Console.WriteLine($"SafeWaitHandle: closed {safe.IsClosed}, set {Try(() => e.Set())}");
    thread.Join();
    Console.WriteLine($"{got}, closed {safe.IsClosed}, {Try(() => e.Set())}");
}
{
    var e = new AutoResetEvent(false);
    string result = "";
    var thread = Blocked(() => result = Try(() => e.WaitOne()));
    e.Dispose();
    thread.Interrupt();
    thread.Join();
    Console.WriteLine($"{result} / {Try(() => e.Set())}");
}
{
    var mutex = new Mutex(true);
    var thread = Blocked(() => got = mutex.WaitOne(30000));
    ((IDisposable)mutex).Dispose();
    Console.WriteLine($"Mutex: {Try(() => { mutex.ReleaseMutex(); return "released"; })}");
    thread.Join();
    Console.WriteLine($"{got}, {Try(() => mutex.WaitOne(0))}");
}
{
    var semaphore = new Semaphore(0, 2);
    var thread = Blocked(() => got = semaphore.WaitOne(30000));
    semaphore.Dispose();
    Console.WriteLine($"Semaphore: {Try(() => semaphore.Release())}");
    thread.Join();
    Console.WriteLine($"{got}, {Try(() => semaphore.Release())}");
}
{
    var a = new ManualResetEvent(false);
    var b = new ManualResetEvent(false);
    int index = -1;
    var thread = Blocked(() => index = WaitHandle.WaitAny(new WaitHandle[] { a, b }, 30000));
    a.Dispose();
    b.Dispose();
    Console.WriteLine($"WaitAny: set {Try(() => b.Set())}");
    thread.Join();
    Console.WriteLine($"{index}, {Try(() => a.WaitOne(0))}, {Try(() => b.WaitOne(0))}");
}
{
    var a = new AutoResetEvent(true);
    var b = new ManualResetEvent(false);
    var thread = Blocked(() => got = WaitHandle.WaitAll(new WaitHandle[] { a, b }, 30000));
    a.Dispose();
    b.Dispose();
    Console.WriteLine($"WaitAll: set {Try(() => b.Set())}");
    thread.Join();
    Console.WriteLine($"{got}, {Try(() => a.WaitOne(0))}, {Try(() => b.WaitOne(0))}");
}
{
    var closed = new ManualResetEvent(false);
    closed.Dispose();
    var set = new ManualResetEvent(true);
    Console.WriteLine($"closed: {Try(() => WaitHandle.WaitAny(new WaitHandle[] { set, closed }))}");
    Console.WriteLine($"closed: {Try(() => WaitHandle.WaitAll(new WaitHandle[] { set, closed }, 0))}");
}
