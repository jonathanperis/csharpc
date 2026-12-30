// Regression coverage for Wave 10A optimizations (#1357):
// - Even-product sdiv 2 -> ashr 1 (while keeping odd negative products exact)
// - Task.Run<T> trailing-slot thunk execution, exceptions, cancellation, and Task.CurrentId
// - Task.WhenAll batched registration (pre-completed, mixed pending/completed, faulted/canceled order, empty)
// - ValueTask<T> async sync completion vs suspended completion (TF_SUSPENDED)
// - [ThreadStatic] isolation across threads (ELF LocalExecTLSModel)
// - Parallel.For back-to-back loops, exception wrapping (AggregateException), and nested loops
// - Recursive array Sort edge cases (SelfRecursionOpt null/empty/bounds/small-array)
using System;
using System.Threading;
using System.Threading.Tasks;

static int Tri(int x) => (x * (x + 1)) / 2;
static int Tri2(int i, int j) => ((i + j) * (i + j + 1)) / 2 + i + 1;
static long TriL(long x) => (x * (x + 1)) / 2;
static int Div2Exact(int a, int b) => (a * b) / 2;

static async ValueTask<int> ValueTaskSync(int x)
{
    await Task.CompletedTask;
    return x + 1;
}

static async ValueTask<int> ValueTaskAsync(TaskCompletionSource<int> tcs, int x)
{
    int v = await tcs.Task;
    return v + x;
}

static async Task RunAsyncChecks()
{
    var vtSync = ValueTaskSync(41);
    Console.WriteLine($"vt_sync={vtSync.IsCompleted}:{await vtSync}");

    var tcs = new TaskCompletionSource<int>();
    var vtAsync = ValueTaskAsync(tcs, 10);
    bool completedBefore = vtAsync.IsCompleted;
    tcs.SetResult(32);
    Console.WriteLine($"vt_async={completedBefore}:{await vtAsync}");

    // Task.Run<T> value type, reference type, Task.CurrentId, and exception.
    int valRes = await Task.Run(() => 100 + 23);
    string refRes = await Task.Run(() => "ok-" + 42);
    bool hadCurrentId = await Task.Run(() => Task.CurrentId is > 0);
    Console.WriteLine($"run={valRes}:{refRes}:{hadCurrentId}");

    try
    {
        int _ = await Task.Run((Func<int>)(() => throw new InvalidOperationException("boom-run")));
        Console.WriteLine("run_ex=MISSING");
    }
    catch (InvalidOperationException ex)
    {
        Console.WriteLine($"run_ex={ex.Message}");
    }

    var runAgg = Task.Run((Func<int>)(() => throw new ArgumentException("agg-run")));
    try
    {
        runAgg.Wait();
        Console.WriteLine("run_wait=MISSING");
    }
    catch (AggregateException ae)
    {
        Console.WriteLine($"run_wait={ae.InnerExceptions.Count}:{ae.InnerExceptions[0].GetType().Name}:{ae.InnerExceptions[0].Message}");
    }

    var preCanceled = new CancellationTokenSource();
    preCanceled.Cancel();
    var canceledTask = Task.Run(() => 7, preCanceled.Token);
    Console.WriteLine($"run_cancel={canceledTask.IsCanceled}");

    // Task.WhenAll: empty, pre-completed, mixed pending/completed, faulted/canceled ordering.
    await Task.WhenAll(Array.Empty<Task>());
    int[] emptyInts = await Task.WhenAll(Array.Empty<Task<int>>());
    Console.WriteLine($"whenall_empty={emptyInts.Length}");

    int[] preInts = await Task.WhenAll(Task.FromResult(3), Task.FromResult(1), Task.FromResult(4));
    Console.WriteLine($"whenall_pre={string.Join(",", preInts)}");

    var p1 = new TaskCompletionSource<int>();
    var p2 = new TaskCompletionSource<int>();
    var mix = Task.WhenAll(Task.FromResult(10), p1.Task, Task.FromResult(30), p2.Task);
    p2.SetResult(40);
    p1.SetResult(20);
    Console.WriteLine($"whenall_mix={string.Join(",", await mix)}");

    // Task.WhenAll(Task[]) records faults in completion order.
    var f1 = new TaskCompletionSource();
    var f2 = new TaskCompletionSource();
    var allFaults = Task.WhenAll(f1.Task, Task.CompletedTask, f2.Task);
    f2.SetException(new InvalidOperationException("second-first"));
    f1.SetException(new InvalidOperationException("first-second"));
    try
    {
        allFaults.Wait();
        Console.WriteLine("whenall_fault_order=MISSING");
    }
    catch (AggregateException ae)
    {
        Console.WriteLine($"whenall_fault_order={ae.InnerExceptions.Count}:{ae.InnerExceptions[0].Message}:{ae.InnerExceptions[1].Message}");
    }

    // Task.WhenAll(Task<int>[]) records faults in array order.
    var ft1 = new TaskCompletionSource<int>();
    var ft2 = new TaskCompletionSource<int>();
    var allTypedFaults = Task.WhenAll(ft1.Task, Task.FromResult(1), ft2.Task);
    ft2.SetException(new InvalidOperationException("typed-second"));
    ft1.SetException(new InvalidOperationException("typed-first"));
    try
    {
        allTypedFaults.Wait();
        Console.WriteLine("whenall_typed_fault_order=MISSING");
    }
    catch (AggregateException ae)
    {
        Console.WriteLine($"whenall_typed_fault_order={ae.InnerExceptions.Count}:{ae.InnerExceptions[0].Message}:{ae.InnerExceptions[1].Message}");
    }

    // Task.WhenAll canceled (no faults).
    var ct1 = new TaskCompletionSource<int>();
    var allCancel = Task.WhenAll(Task.FromResult(5), ct1.Task);
    ct1.SetCanceled();
    Console.WriteLine($"whenall_cancel={allCancel.IsCanceled}");
}

int[] xs = [0, 1, -1, 2, -2, 46340, 46341, int.MaxValue - 1, int.MaxValue, int.MinValue];
foreach (int x in xs)
    Console.WriteLine($"tri({x})={Tri(x)}");
Console.WriteLine($"tri2={Tri2(0, 0)},{Tri2(3, 5)},{Tri2(1499, 1499)}");
Console.WriteLine($"tril={TriL(0)},{TriL(1)},{TriL(-1)},{TriL(long.MaxValue)},{TriL(long.MinValue)}");
// Negative odd products: sdiv 2 rounds toward zero (-1), whereas ashr 1 would yield -2.
Console.WriteLine($"odd={Div2Exact(-3, 1)},{Div2Exact(-5, 3)},{Div2Exact(3, -1)},{Div2Exact(5, -3)}");

await RunAsyncChecks();

// [ThreadStatic] isolation across threads.
ThreadStateBox.Value = 111;
int t1Val = 0, t2Val = 0;
var t1 = new Thread(() =>
{
    int before = ThreadStateBox.Value;
    ThreadStateBox.Value = 222;
    t1Val = before * 1000 + ThreadStateBox.Value;
});
var t2 = new Thread(() =>
{
    int before = ThreadStateBox.Value;
    ThreadStateBox.Value = 333;
    t2Val = before * 1000 + ThreadStateBox.Value;
});
t1.Start();
t2.Start();
t1.Join();
t2.Join();
Console.WriteLine($"tls={ThreadStateBox.Value}:{t1Val}:{t2Val}");

// Parallel.For back-to-back loops + nested loop + exception wrapping.
int[] buf = new int[256];
for (int round = 0; round < 5; round++)
{
    Parallel.For(0, buf.Length, i =>
    {
        int acc = 0;
        Parallel.For(0, 4, k => Interlocked.Add(ref acc, i + k + round));
        buf[i] += acc;
    });
}
long pSum = 0;
foreach (int v in buf) pSum += v;
Console.WriteLine($"parallel_sum={pSum}");

try
{
    Parallel.For(0, 16, i =>
    {
        if (i == 7) throw new InvalidOperationException("par-boom");
    });
    Console.WriteLine("parallel_ex=MISSING");
}
catch (AggregateException ae)
{
    Console.WriteLine($"parallel_ex={ae.InnerExceptions.Count}:{ae.InnerExceptions[0].GetType().Name}:{ae.InnerExceptions[0].Message}");
}

// Recursive array Sort edge cases (matches SelfRecursionOpt shape).
SortSlice(null!, 1, 0);
Console.WriteLine("sort_null_empty=OK");
try
{
    SortSlice(null!, 0, 1);
    Console.WriteLine("sort_null_nre=MISSING");
}
catch (NullReferenceException)
{
    Console.WriteLine("sort_null_nre=OK");
}
try
{
    SortSlice(Array.Empty<int>(), 0, 1);
    Console.WriteLine("sort_oob=MISSING");
}
catch (IndexOutOfRangeException)
{
    Console.WriteLine("sort_oob=OK");
}
int[] sortArr = [9, -3, 7, 1, 4, 4, -8, 2, 0, 6];
SortSlice(sortArr, 0, sortArr.Length - 1);
Console.WriteLine($"sort_res={string.Join(",", sortArr)}");

static void SortSlice(int[] a, int lo, int hi)
{
    while (lo < hi)
    {
        int pivot = a[lo + (hi - lo) / 2];
        int i = lo, j = hi;
        while (i <= j)
        {
            while (a[i] < pivot) i++;
            while (a[j] > pivot) j--;
            if (i <= j)
            {
                int t = a[i]; a[i] = a[j]; a[j] = t;
                i++; j--;
            }
        }
        if (j - lo < hi - i) { SortSlice(a, lo, j); lo = i; }
        else { SortSlice(a, i, hi); hi = j; }
    }
}

static class ThreadStateBox
{
    [ThreadStatic]
    public static int Value;
}
