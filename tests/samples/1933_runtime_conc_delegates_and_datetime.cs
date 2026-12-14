using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

// Regression tests for runtime concurrency, delegates, datetime formatting, and core memory safety (#876).

// 1. Delegate.Combine / Delegate.Remove type mismatch checks (delegates.c)
int sum = 0;
Action a1 = () => sum += 1;
Action a2 = () => sum += 10;
Action a3 = () => sum += 100;
Action<int> b1 = x => sum += x;

try
{
    Delegate.Combine(a1, b1);
    Console.WriteLine("FAIL combine mismatch");
}
catch (ArgumentException ex)
{
    Console.WriteLine($"combine-mismatch: {ex.Message}");
}

try
{
    Delegate.Remove(a1, b1);
    Console.WriteLine("FAIL remove mismatch");
}
catch (ArgumentException ex)
{
    Console.WriteLine($"remove-mismatch: {ex.Message}");
}

var combined = (Action)Delegate.Combine(Delegate.Combine(a1, a2), a3)!;
combined();
var removed = (Action)Delegate.Remove(combined, a2)!;
removed();
var single = (Action)Delegate.Remove(removed, a3)!;
single();
Console.WriteLine($"delegates: sum={sum} count={combined.GetInvocationList().Length}/{removed.GetInvocationList().Length}/{single.GetInvocationList().Length}");

// 2. Composite formatting of non-DateTime/TimeSpan boxed objects + boxed DateTime/TimeSpan (datetime.c)
object plainObj = new object();
object boxedByte = (byte)7;
object boxedBool = true;
object boxedInt = 42;
object boxedDt = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
object boxedTs = new TimeSpan(1, 2, 3);
Console.WriteLine(string.Format(
    CultureInfo.InvariantCulture,
    "fmt: {0}|{1}|{2}|{3}|{4:yyyy-MM-dd}|{5:c}",
    plainObj, boxedByte, boxedBool, boxedInt, boxedDt, boxedTs));

// 3. Span<T>.Reverse on structs > 64 bytes (span.c)
var big = new BigStruct[]
{
    new BigStruct(1, 11),
    new BigStruct(2, 22),
    new BigStruct(3, 33),
};
big.AsSpan().Reverse();
Console.WriteLine($"span-reverse: {big[0].A}:{big[0].I},{big[1].A}:{big[1].I},{big[2].A}:{big[2].I}");

// 4. Array.Clear negative length bounds check (bclmisc.c)
int[] arr = { 1, 2, 3, 4 };
try
{
    Array.Clear(arr, 1, -1);
    Console.WriteLine("FAIL clear-1");
}
catch (IndexOutOfRangeException)
{
    Console.WriteLine($"clear-neg1: {arr[0]},{arr[1]},{arr[2]},{arr[3]}");
}
try
{
    Array.Clear(arr, 0, -2);
    Console.WriteLine("FAIL clear-2");
}
catch (IndexOutOfRangeException)
{
    Console.WriteLine($"clear-neg2: {arr[0]},{arr[1]},{arr[2]},{arr[3]}");
}

// 5. MemberwiseClone on object, array, and derived WaitHandle (csrt.c + threads.c)
var cloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
object clonedObj = cloneMethod.Invoke(new object(), null)!;
int[] origArr = { 10, 20, 30 };
int[] clonedArr = (int[])cloneMethod.Invoke(origArr, null)!;
clonedArr[1] = 99;
using (var backing = new ManualResetEvent(true))
{
    var wh1 = new CloneableWaitHandle(backing.SafeWaitHandle);
    var wh2 = wh1.Clone();
    if (!wh2.WaitOne(0)) throw new Exception("cloned WaitHandle wait failed");
    wh1.Dispose();
    wh2.Dispose();
}
Console.WriteLine($"clone: obj={clonedObj.GetType().FullName} orig={origArr[0]},{origArr[1]},{origArr[2]} copy={clonedArr[0]},{clonedArr[1]},{clonedArr[2]}");

// 6. WaitHandle / Mutex create + dispose + GC finalizer stress (threads.c)
for (int i = 0; i < 64; i++)
{
    using var mre = new ManualResetEvent(false);
    mre.Set();
    if (!mre.WaitOne(0)) throw new Exception("mre failed");
    using var are = new AutoResetEvent(true);
    if (!are.WaitOne(0)) throw new Exception("are failed");
    using var sem = new Semaphore(1, 2);
    if (!sem.WaitOne(0)) throw new Exception("sem failed");
    sem.Release(1);
    using var mtx = new Mutex(false);
    if (!mtx.WaitOne(0)) throw new Exception("mtx failed");
    mtx.ReleaseMutex();
}

static void AllocateUnclosedHandles()
{
    for (int i = 0; i < 32; i++)
    {
        var mre = new ManualResetEvent(true);
        mre.WaitOne(0);
        var mtx = new Mutex(false);
        mtx.WaitOne(0);
        mtx.ReleaseMutex();
    }
}
AllocateUnclosedHandles();
GC.Collect();
GC.WaitForPendingFinalizers();
Console.WriteLine("handles-basic: ok");

// 7. Multi-threaded concurrency checks (skipped on single-threaded WASI, same output)
if (!OperatingSystem.IsWasi())
{
    // 7a. TaskCreationOptions.RunContinuationsAsynchronously must not inline on completing thread
    int mainThreadId = Environment.CurrentManagedThreadId;

    var tcsAsync = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var awaitDone = new ManualResetEventSlim(false);
    int awaitContThreadId = -1;
    int awaitValue = 0;
    var awaitingTask = Task.Run(async () =>
    {
        int v = await tcsAsync.Task.ConfigureAwait(false);
        awaitValue = v;
        awaitContThreadId = Environment.CurrentManagedThreadId;
        awaitDone.Set();
    });
    // Ensure the continuation is registered before completing, or test OnCompleted directly too:
    var tcsInvoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var invokeDone = new ManualResetEventSlim(false);
    int invokeContThreadId = -1;
    tcsInvoke.Task.GetAwaiter().OnCompleted(() =>
    {
        invokeContThreadId = Environment.CurrentManagedThreadId;
        invokeDone.Set();
    });

    tcsInvoke.SetResult();
    if (!invokeDone.Wait(10000)) throw new Exception("OnCompleted continuation timed out");
    if (invokeContThreadId == mainThreadId)
        throw new Exception($"OnCompleted ran inline on completing thread {mainThreadId}");

    tcsAsync.SetResult(42);
    if (!awaitDone.Wait(10000)) throw new Exception("await continuation timed out");
    awaitingTask.Wait(10000);
    if (awaitValue != 42 || awaitContThreadId == mainThreadId)
        throw new Exception($"await continuation ran inline on completing thread {mainThreadId}");

    // 7b. TF_WAITED waiter must be woken before inline continuation runs (otherwise deadlocks)
    var tcsWake = new TaskCompletionSource();
    var waiterStarted = new ManualResetEventSlim(false);
    var waiterWoke = new ManualResetEventSlim(false);
    var waiterThread = new Thread(() =>
    {
        waiterStarted.Set();
        tcsWake.Task.Wait();
        waiterWoke.Set();
    });
    waiterThread.Start();
    waiterStarted.Wait();
    Thread.Sleep(20);
    tcsWake.Task.GetAwaiter().OnCompleted(() =>
    {
        if (!waiterWoke.Wait(10000))
            throw new Exception("TF_WAITED waiter was not woken before inline continuation");
    });
    tcsWake.SetResult();
    waiterThread.Join();

    // 7c. Named mutex open/re-open without leaking speculative native primitives (Unix only; unsupported on Windows)
    if (!OperatingSystem.IsWindows())
    {
        string mutexName = "csharpc_test_1933_" + Environment.ProcessId;
        using (var m1 = new Mutex(false, mutexName, out bool created1))
        using (var m2 = new Mutex(false, mutexName, out bool created2))
        {
            if (!created1 || created2) throw new Exception($"unexpected named mutex flags: {created1}/{created2}");
            if (!m1.WaitOne(1000)) throw new Exception("named mutex acquire failed");
            m1.ReleaseMutex();
        }
    }

    // 7d. Monitor contention across threads with many distinct lock objects (no lookup livelock)
    object sharedLock = new object();
    int sharedCounter = 0;
    object[] bucketLocks = new object[64];
    for (int i = 0; i < bucketLocks.Length; i++) bucketLocks[i] = new object();
    Thread[] workers = new Thread[4];
    for (int w = 0; w < workers.Length; w++)
    {
        int id = w;
        workers[w] = new Thread(() =>
        {
            for (int iter = 0; iter < 500; iter++)
            {
                lock (bucketLocks[(iter + id) & 63])
                {
                    lock (sharedLock) sharedCounter++;
                }
            }
        });
        workers[w].Start();
    }
    foreach (var w in workers) w.Join();
    if (sharedCounter != 2000) throw new Exception($"unexpected sharedCounter: {sharedCounter}");
}
Console.WriteLine("conc: ok");

struct BigStruct
{
    public long A, B, C, D, E, F, G, H, I;
    public BigStruct(long a, long i)
    {
        A = a; B = 0; C = 0; D = 0; E = 0; F = 0; G = 0; H = 0; I = i;
    }
}

sealed class CloneableWaitHandle : WaitHandle
{
    public CloneableWaitHandle(Microsoft.Win32.SafeHandles.SafeWaitHandle handle) => SafeWaitHandle = handle;
    public CloneableWaitHandle Clone() => (CloneableWaitHandle)MemberwiseClone();
}
