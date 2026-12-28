// Weak/strong GCHandle double-free, concurrent Dispose, and WeakReference/ConditionalWeakTable
// over immortal string literals bracketed by large heap allocations (regression for weak slot
// freelist corruption and weak_is_marked() glibc heap-gap clearing).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// 1. GCHandle double Free() throws InvalidOperationException on the second call.
var obj1 = new object();
var wh = GCHandle.Alloc(obj1, GCHandleType.Weak);
wh.Free();
Console.WriteLine($"weak IsAllocated after Free: {wh.IsAllocated}");
try { wh.Free(); Console.WriteLine("FAIL: second weak Free succeeded"); }
catch (InvalidOperationException) { Console.WriteLine("second weak Free threw InvalidOperationException"); }

// 2. WeakGCHandle<T> / GCHandle<T> repeated and concurrent Dispose().
var obj2 = new object();
var typedWeak = new WeakGCHandle<object>(obj2);
typedWeak.Dispose();
typedWeak.Dispose();
Console.WriteLine($"WeakGCHandle IsAllocated after double Dispose: {typedWeak.IsAllocated}");

var obj3 = new object();
var typedStrong = new GCHandle<object>(obj3);
typedStrong.Dispose();
typedStrong.Dispose();
Console.WriteLine($"GCHandle<T> IsAllocated after double Dispose: {typedStrong.IsAllocated}");

// 3. Allocate/free many weak handles so any freelist cycle aliases distinct live objects.
const int Count = 64;
var targets = new Box[Count];
var handles = new GCHandle[Count];
for (int i = 0; i < Count; i++)
{
    targets[i] = new Box(i);
    handles[i] = GCHandle.Alloc(targets[i], GCHandleType.Weak);
}
bool distinctOk = true;
for (int i = 0; i < Count; i++)
{
    if (handles[i].Target is not Box b || b.Id != i) distinctOk = false;
}
foreach (var h in handles) h.Free();
Console.WriteLine($"distinct weak handles ok: {distinctOk}");

// 4. Immortal string literals bracketed by large GC heap blocks must survive GC in WeakReference & CWT.
var before = new byte[256 * 1024];
string litA = "csharpc_immortal_pooled_string_alpha_0123456789";
string litB = "csharpc_immortal_pooled_string_beta_9876543210";
var after = new byte[256 * 1024];
before[0] = 1;
after[0] = 2;

var wrA = new WeakReference<string>(litA);
var wrB = new WeakReference<string>(litB, trackResurrection: true);
var cwt = new ConditionalWeakTable<string, Box>();
cwt.Add(litA, new Box(42));
cwt.Add(litB, new Box(99));

GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();

bool wrAOk = wrA.TryGetTarget(out var gotA) && gotA == litA;
bool wrBOk = wrB.TryGetTarget(out var gotB) && gotB == litB;
bool cwtAOk = cwt.TryGetValue(litA, out var boxA) && boxA.Id == 42;
bool cwtBOk = cwt.TryGetValue(litB, out var boxB) && boxB.Id == 99;
Console.WriteLine($"immortal literals: wrA={wrAOk} wrB={wrBOk} cwtA={cwtAOk} cwtB={cwtBOk} keep={before[0] + after[0]}");

// 5. Multithreaded WeakGCHandle<T> / GCHandle<T> concurrent Dispose stress.
bool raceOk = true;
for (int round = 0; round < 32; round++)
{
    var box = new Box(round);
    var holder = new WeakHolder(new WeakGCHandle<Box>(box));
    var start = new ManualResetEventSlim(false);
    var tasks = new Task[4];
    for (int t = 0; t < tasks.Length; t++)
    {
        tasks[t] = Task.Run(() =>
        {
            start.Wait();
            holder.DisposeOnce();
        });
    }
    start.Set();
    Task.WaitAll(tasks);
    start.Dispose();
    var checkA = new Box(1000 + round);
    var checkB = new Box(2000 + round);
    var ha = GCHandle.Alloc(checkA, GCHandleType.Weak);
    var hb = GCHandle.Alloc(checkB, GCHandleType.Weak);
    if (!ReferenceEquals(ha.Target, checkA) || !ReferenceEquals(hb.Target, checkB) || ReferenceEquals(ha.Target, hb.Target))
        raceOk = false;
    ha.Free();
    hb.Free();
    GC.KeepAlive(box);
}
Console.WriteLine($"concurrent Dispose ok: {raceOk}");

sealed class Box(int id)
{
    public int Id { get; } = id;
}

sealed class WeakHolder(WeakGCHandle<Box> handle)
{
    public WeakGCHandle<Box> Handle = handle;
    public void DisposeOnce() => Handle.Dispose();
}
