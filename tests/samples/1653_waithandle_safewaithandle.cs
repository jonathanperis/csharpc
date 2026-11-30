// WaitHandle.SafeWaitHandle, GetSafeWaitHandle/SetSafeWaitHandle and classes deriving from WaitHandle (#552): a handle shared by
// two objects (what .NET's Process does with its exit event), waits through the derived object (WaitOne, WaitAny over a mix,
// WaitAll; RegisterWaitForSingleObject is 1654, which needs threads), type tests, and what Dispose and Close do to a handle and to the objects sharing it.
using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;

static void Try(string what, Func<object> action)
{
    try { Console.WriteLine($"{what}: {action()}"); }
    catch (Exception e) { Console.WriteLine($"{what}: {e.GetType().Name}: {e.Message.Replace(Environment.NewLine, " | ")}"); }
}

// Borrows another handle's SafeWaitHandle and gives it back on Dispose, as .NET's ProcessWaitHandle does.
var mre = new ManualResetEvent(false);
var borrowed = new BorrowingHandle(mre);
Try("borrowed, unset", () => borrowed.WaitOne(0));
mre.Set();
Try("borrowed, set", () => borrowed.WaitOne(0));
Try("borrowed, timeout overload", () => borrowed.WaitOne(TimeSpan.FromMilliseconds(10)));
mre.Reset();
Try("borrowed, reset again", () => borrowed.WaitOne(0));
Try("same SafeWaitHandle each time", () => ReferenceEquals(mre.SafeWaitHandle, mre.GetSafeWaitHandle()));
Try("shared SafeWaitHandle", () => ReferenceEquals(borrowed.SafeWaitHandle, mre.SafeWaitHandle));
Try("closed, invalid", () => $"{mre.SafeWaitHandle.IsClosed} {mre.SafeWaitHandle.IsInvalid}");
Try("same handle value", () => borrowed.SafeWaitHandle.DangerousGetHandle() == mre.SafeWaitHandle.DangerousGetHandle() && mre.SafeWaitHandle.DangerousGetHandle() != IntPtr.Zero);

// An auto-reset event's state is shared too: a wait through either object consumes it.
var are = new AutoResetEvent(false);
var shared = new SharedHandle(are.SafeWaitHandle);
are.Set();
Try("auto-reset through the derived object", () => shared.WaitOne(0));
Try("then through the event", () => are.WaitOne(0));

// Type tests.
WaitHandle asBase = shared;
Try("is WaitHandle", () => asBase is WaitHandle);
Try("is EventWaitHandle", () => asBase is EventWaitHandle);
Try("is IDisposable", () => asBase is IDisposable);
Try("cast to EventWaitHandle", () => (EventWaitHandle)asBase);
Try("type", () => asBase.GetType().Name);

// WaitAny over a mix of runtime handles and derived ones, WaitAll.
var semaphore = new Semaphore(0, 2);
var fromSemaphore = new SharedHandle(semaphore.SafeWaitHandle);
Try("WaitAny, none", () => WaitHandle.WaitAny([mre, shared, fromSemaphore], 0));
semaphore.Release();
Try("WaitAny, the semaphore through a derived object", () => WaitHandle.WaitAny([mre, shared, fromSemaphore], 0));
are.Set();
Try("WaitAny, the auto-reset event", () => WaitHandle.WaitAny([mre, shared, fromSemaphore], 0));
mre.Set();
Try("WaitAll", () => WaitHandle.WaitAll([mre, borrowed], 0));
mre.Reset();
Try("WaitAll, one unset", () => WaitHandle.WaitAll([mre, borrowed], 0));

// A derived object without a handle.
var empty = new SharedHandle();
Try("no handle: SafeWaitHandle", () => empty.SafeWaitHandle is null ? "null" : "a handle");
Try("no handle: WaitOne", () => empty.WaitOne(0));
Try("no handle: WaitAny", () => WaitHandle.WaitAny([empty], 0));

// Dispose: the borrowing object gives the handle back, so the event goes on working.
borrowed.Dispose();
Try("disposed borrower: WaitOne", () => borrowed.WaitOne(0));
Try("disposed borrower: event still works", () => { mre.Set(); return mre.WaitOne(0); });
Try("disposed borrower: handle open", () => mre.SafeWaitHandle.IsClosed);

// Dispose of a sharer that does not give the handle back closes it for the event too.
var second = new ManualResetEvent(true);
var closer = new SharedHandle(second.SafeWaitHandle);
closer.Dispose();
Try("closer: Dispose(bool) ran", () => closer.Disposed);
Try("closer: handle closed", () => second.SafeWaitHandle.IsClosed);
Try("closer: WaitOne on it", () => closer.WaitOne(0));
Try("closer: WaitOne on the event", () => second.WaitOne(0));
Try("closer: Set on the event", () => second.Set());
Try("closer: Dispose again", () => { closer.Dispose(); return "ok"; });

// Dispose and Close of the runtime handles themselves.
var third = new ManualResetEvent(true);
var handleOfThird = third.SafeWaitHandle;
third.Dispose();
Try("disposed event: WaitOne", () => third.WaitOne(0));
Try("disposed event: Set", () => third.Set());
Try("disposed event: Reset", () => third.Reset());
Try("disposed event: its handle", () => handleOfThird.IsClosed);
Try("disposed event: SafeWaitHandle", () => third.SafeWaitHandle is null ? "null" : "a handle");
var fourth = new AutoResetEvent(false);
fourth.Close();
Try("closed event: WaitOne", () => fourth.WaitOne(0));
var mutex = new Mutex();
var fromMutex = new SharedHandle(mutex.SafeWaitHandle);
Try("mutex through a derived object", () => fromMutex.WaitOne(0));
mutex.ReleaseMutex();
semaphore.Dispose();
Try("disposed semaphore through a derived object", () => fromSemaphore.WaitOne(0));

sealed class SharedHandle : WaitHandle
{
    public bool Disposed;
    public SharedHandle() { }
    public SharedHandle(SafeWaitHandle handle) { SafeWaitHandle = handle; }
    protected override void Dispose(bool explicitDisposing) { Disposed = true; base.Dispose(explicitDisposing); }
}

sealed class BorrowingHandle : WaitHandle
{
    public BorrowingHandle(WaitHandle source) => this.SetSafeWaitHandle(source.GetSafeWaitHandle());
    protected override void Dispose(bool explicitDisposing)
    {
        SafeWaitHandle = null!;
        base.Dispose(explicitDisposing);
    }
}
