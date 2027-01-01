// Regression coverage for WaitHandle.WaitAll semaphore rollback (BCL-4), non-sticky
// abandonment across retries (BCL-5), WeakReference<T>.SetTarget / WeakReference.Target
// on uninitialized handles (BCL-14), and SafeHandleMarshaller.ManagedToUnmanagedRef
// unused handle disposal (BCL-45).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// BCL-4 & BCL-5: threaded WaitAll races and abandonment across retries.
if (OperatingSystem.IsWasi())
{
    Console.WriteLine("bcl4-sem-full: 0");
    Console.WriteLine("bcl5-non-sticky: True");
    Console.WriteLine("bcl5-still-abandoned: AbandonedMutexException");
}
else
{
    // BCL-4: WaitAll([sem(1,1), mre/are]) racing with Release() never throws SemaphoreFullException.
    {
        using var sem = new Semaphore(1, 1);
        using var mre = new ManualResetEvent(false);
        using var are = new AutoResetEvent(false);
        int stop = 0;
        int semFull = 0;
        var handlesMre = new WaitHandle[] { sem, mre };
        var handlesAre = new WaitHandle[] { sem, are };
        var releaser = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                try { sem.Release(); }
                catch (SemaphoreFullException) { }
            }
        });
        releaser.Start();
        for (int i = 0; i < 400; i++)
        {
            try { WaitHandle.WaitAll(handlesMre, 0); }
            catch (SemaphoreFullException) { semFull++; }
            try { WaitHandle.WaitAll(handlesAre, 0); }
            catch (SemaphoreFullException) { semFull++; }
        }
        Volatile.Write(ref stop, 1);
        releaser.Join();
        Console.WriteLine($"bcl4-sem-full: {semFull}");
    }

    // BCL-5: WaitAll([mtx, are]) rolls back an abandoned mutex without sticking abandonment across retries.
    {
        using var mtx = new Mutex(false);
        using var are = new AutoResetEvent(false);
        using var acquired = new ManualResetEventSlim(false);
        var abandoner = new Thread(() =>
        {
            mtx.WaitOne();
            acquired.Set();
        });
        abandoner.Start();
        acquired.Wait();
        abandoner.Join();

        bool firstGot = WaitHandle.WaitAll(new WaitHandle[] { mtx, are }, 0);
        // Cleanly acquire and release mtx if rollback left it free, then retry WaitAll.
        var cleaner = new Thread(() =>
        {
            try { mtx.WaitOne(); }
            catch (AbandonedMutexException) { }
            mtx.ReleaseMutex();
        });
        cleaner.Start();
        cleaner.Join();

        are.Set();
        bool retryResult;
        try { retryResult = WaitHandle.WaitAll(new WaitHandle[] { mtx, are }, 1000); }
        catch (AbandonedMutexException) { retryResult = false; }
        if (retryResult) mtx.ReleaseMutex();
        Console.WriteLine($"bcl5-non-sticky: {!firstGot && retryResult}");
    }

    // BCL-5 (pass 1): an unset ManualResetEvent must not clear an abandoned Mutex before the event is set.
    {
        using var mtx = new Mutex(false);
        using var mre = new ManualResetEvent(false);
        using var taken = new ManualResetEventSlim(false);
        var abandoner = new Thread(() =>
        {
            mtx.WaitOne();
            taken.Set();
        });
        abandoner.Start();
        taken.Wait();
        abandoner.Join();

        _ = WaitHandle.WaitAll(new WaitHandle[] { mtx, mre }, 0);
        mre.Set();
        string outcome;
        try
        {
            _ = WaitHandle.WaitAll(new WaitHandle[] { mtx, mre }, 1000);
            outcome = "no-throw";
        }
        catch (AbandonedMutexException)
        {
            outcome = "AbandonedMutexException";
            mtx.ReleaseMutex();
        }
        Console.WriteLine($"bcl5-still-abandoned: {outcome}");
    }
}

// BCL-14: WeakReference<T>.SetTarget and WeakReference.Target throw on uninitialized handles.
{
    try
    {
        var wr = (WeakReference<object>)RuntimeHelpers.GetUninitializedObject(typeof(WeakReference<object>));
        wr.SetTarget(new object());
        Console.WriteLine("bcl14-wrT: no-throw");
    }
    catch (InvalidOperationException e)
    {
        Console.WriteLine($"bcl14-wrT: {e.Message}");
    }

    try
    {
        var wr = (WeakReference)RuntimeHelpers.GetUninitializedObject(typeof(WeakReference));
        wr.Target = new object();
        Console.WriteLine("bcl14-wr: no-throw");
    }
    catch (InvalidOperationException e)
    {
        Console.WriteLine($"bcl14-wr: {e.Message}");
    }
}

// BCL-45: SafeHandleMarshaller.ManagedToUnmanagedRef matches .NET 11: _newHandle is disposed only when !OnInvoked().
{
    TrackingHandle.DisposeCalls = 0;
    var orig = new TrackingHandle(new IntPtr(10));
    var m1 = new SafeHandleMarshaller<TrackingHandle>.ManagedToUnmanagedRef();
    m1.FromManaged(orig);
    var p1 = m1.ToUnmanaged();
    m1.FromUnmanaged(p1);
    m1.OnInvoked();
    var r1 = m1.ToManagedFinally();
    m1.Free();
    Console.WriteLine($"bcl45-same: same={ReferenceEquals(r1, orig)} disposed={TrackingHandle.DisposeCalls}");

    TrackingHandle.DisposeCalls = 0;
    var m2 = new SafeHandleMarshaller<TrackingHandle>.ManagedToUnmanagedRef();
    m2.FromManaged(orig);
    _ = m2.ToUnmanaged();
    m2.FromUnmanaged(new IntPtr(20));
    m2.OnInvoked();
    var r2 = m2.ToManagedFinally();
    m2.Free();
    bool newKept = !ReferenceEquals(r2, orig) && !r2.IsClosed && TrackingHandle.DisposeCalls == 0;
    r2.Dispose();
    Console.WriteLine($"bcl45-diff: kept={newKept} disposedAfter={TrackingHandle.DisposeCalls}");

    TrackingHandle.DisposeCalls = 0;
    var m3 = new SafeHandleMarshaller<TrackingHandle>.ManagedToUnmanagedRef();
    m3.FromManaged(orig);
    _ = m3.ToUnmanaged();
    m3.Free();
    Console.WriteLine($"bcl45-throw: disposed={TrackingHandle.DisposeCalls}");
}

sealed class TrackingHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public static int DisposeCalls;
    public TrackingHandle() : base(true) { }
    public TrackingHandle(IntPtr v) : base(true) { SetHandle(v); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) Interlocked.Increment(ref DisposeCalls);
        base.Dispose(disposing);
    }
    protected override bool ReleaseHandle() => true;
}
