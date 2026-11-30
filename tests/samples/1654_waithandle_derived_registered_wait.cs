// ThreadPool.RegisterWaitForSingleObject on a class deriving from WaitHandle that shares another handle's SafeWaitHandle (#552), as
// .NET's Process registers its exit wait: the callback runs once the shared event is set, a timeout is reported as one, and
// Unregister signals the given handle. Needs threads (tests/platform-skips.txt).
using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;

var exited = new ManualResetEvent(false);
var borrowed = new BorrowingHandle(exited);
var done = new ManualResetEvent(false);
string? seen = null;
var registration = ThreadPool.RegisterWaitForSingleObject(borrowed, (state, timedOut) => { seen = $"{state} timedOut={timedOut}"; done.Set(); }, "callback", 5000, true);
exited.Set();
done.WaitOne();
var unregistered = new ManualResetEvent(false);
Console.WriteLine($"registered wait: {seen}, unregister: {registration.Unregister(unregistered)}, signaled: {unregistered.WaitOne(5000)}");

var never = new BorrowingHandle(new ManualResetEvent(false));
done.Reset();
var timeout = ThreadPool.RegisterWaitForSingleObject(never, (state, timedOut) => { seen = $"{state} timedOut={timedOut}"; done.Set(); }, "timeout", 20, true);
done.WaitOne();
timeout.Unregister(null);
Console.WriteLine($"timed out: {seen}");
borrowed.Dispose();
Console.WriteLine($"event after the borrower's Dispose: {exited.WaitOne(0)}");

sealed class BorrowingHandle : WaitHandle
{
    public BorrowingHandle(WaitHandle source) => this.SetSafeWaitHandle(source.GetSafeWaitHandle());
    protected override void Dispose(bool explicitDisposing)
    {
        SafeWaitHandle = null!;
        base.Dispose(explicitDisposing);
    }
}
