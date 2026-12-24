#:property AllowUnsafeBlocks=true
using System;
using System.Globalization;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;

// 1. Canonical generic library-interface delegate (IObserver<T>.OnError)
var obs1 = new Recorder<string>();
var obs2 = new Recorder<object>();
TriggerOnError(obs1, new InvalidOperationException("err1"));
TriggerOnError(obs2, new ArgumentException("err2"));

// 2. Untyped Array.Clear(Array) and MD array Array.Clear
int[,] grid = { { 1, 2 }, { 3, 4 } };
Array.Clear(grid);
Console.WriteLine($"md:{grid[0, 0]},{grid[0, 1]},{grid[1, 0]},{grid[1, 1]}");

Array untyped = new int[] { 10, 20, 30, 40 };
Array.Clear(untyped, 1, 2);
Console.WriteLine($"untyped:{untyped.GetValue(0)},{untyped.GetValue(1)},{untyped.GetValue(2)},{untyped.GetValue(3)}");
Array.Clear(untyped);
Console.WriteLine($"untyped-all:{untyped.GetValue(0)},{untyped.GetValue(3)}");

try { Array.Clear(null!); Console.WriteLine("BAD"); }
catch (ArgumentNullException ex) { Console.WriteLine($"clear-null:{ex.ParamName}"); }

try { Array.Clear(untyped, 0, -1); Console.WriteLine("BAD"); }
catch (IndexOutOfRangeException) { Console.WriteLine("clear-neg:IndexOutOfRangeException"); }

// 3. System.Globalization.ISOWeek
var d1 = new DateTime(2020, 12, 31);
var d2 = new DateTime(2026, 1, 1);
Console.WriteLine($"iso:{ISOWeek.GetYear(d1)}-{ISOWeek.GetWeekOfYear(d1)}-{ISOWeek.GetWeeksInYear(2020)}");
Console.WriteLine($"iso2:{ISOWeek.GetYear(d2)}-{ISOWeek.GetWeekOfYear(d2)}-{ISOWeek.ToDateTime(2020, 53, DayOfWeek.Thursday):yyyy-MM-dd}");

// 4. GC.AddMemoryPressure / RemoveMemoryPressure
GC.AddMemoryPressure(1024);
GC.RemoveMemoryPressure(1024);
GC.RemoveMemoryPressure(512);
try { GC.AddMemoryPressure(0); Console.WriteLine("BAD"); }
catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"gc-add0:{ex.ParamName}"); }
try { GC.RemoveMemoryPressure(-1); Console.WriteLine("BAD"); }
catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"gc-remneg:{ex.ParamName}"); }

// 5. Thread data slots
var slot = Thread.AllocateDataSlot();
var named = Thread.AllocateNamedDataSlot("avalonia-slot-test");
Thread.SetData(slot, "main-val");
Thread.SetData(named, 42);
string otherVal = "unset";
var t = new Thread(() =>
{
    otherVal = (Thread.GetData(slot) ?? "null") + "|" + (Thread.GetData(Thread.GetNamedDataSlot("avalonia-slot-test")) ?? "null");
    Thread.SetData(slot, "worker-val");
    otherVal += "|" + Thread.GetData(slot);
});
t.Start();
t.Join();
Console.WriteLine($"tls:{Thread.GetData(slot)}|{Thread.GetData(named)}|{otherVal}");
try { Thread.AllocateNamedDataSlot("avalonia-slot-test"); Console.WriteLine("BAD"); }
catch (ArgumentException ex) { Console.WriteLine($"tls-dup:{ex.Message}"); }
Thread.FreeNamedDataSlot("avalonia-slot-test");
try { Thread.GetData(null!); Console.WriteLine("BAD"); }
catch (ArgumentNullException ex) { Console.WriteLine($"tls-getnull:{ex.ParamName}"); }
try { Thread.SetData(null!, 1); Console.WriteLine("BAD"); }
catch (ArgumentNullException ex) { Console.WriteLine($"tls-setnull:{ex.ParamName}"); }

// 6. PointerArrayMarshaller<T, TUnmanagedElement>
unsafe
{
    int a = 11, b = 22;
    int*[] arr = [ &a, &b ];
    var ptr = PointerArrayMarshaller<int, IntPtr>.AllocateContainerForUnmanagedElements(arr, out int count);
    var src = PointerArrayMarshaller<int, IntPtr>.GetManagedValuesSource(arr);
    var dst = PointerArrayMarshaller<int, IntPtr>.GetUnmanagedValuesDestination(ptr, count);
    for (int i = 0; i < count; i++) dst[i] = src[i];
    var back = PointerArrayMarshaller<int, IntPtr>.AllocateContainerForManagedElements(ptr, count);
    var rsrc = PointerArrayMarshaller<int, IntPtr>.GetUnmanagedValuesSource(ptr, count);
    var rdst = PointerArrayMarshaller<int, IntPtr>.GetManagedValuesDestination(back);
    for (int i = 0; i < count; i++) rdst[i] = rsrc[i];
    Console.WriteLine($"pam:{count}|{*back[0]}|{*back[1]}");
    PointerArrayMarshaller<int, IntPtr>.Free(ptr);

    Span<IntPtr> stackBuf = stackalloc IntPtr[4];
    var m = new PointerArrayMarshaller<int, IntPtr>.ManagedToUnmanagedIn();
    m.FromManaged(arr, stackBuf);
    var mSrc = m.GetManagedValuesSource();
    var mDst = m.GetUnmanagedValuesDestination();
    for (int i = 0; i < mSrc.Length; i++) mDst[i] = mSrc[i];
    fixed (byte* pinned = &PointerArrayMarshaller<int, IntPtr>.ManagedToUnmanagedIn.GetPinnableReference(arr))
    {
        Console.WriteLine($"pam-in:{m.ToUnmanaged() != null}|{pinned != null}|{*(int*)m.GetPinnableReference()}|{*(int*)mDst[1]}");
    }
    m.Free();
    Console.WriteLine($"pam-buf:{PointerArrayMarshaller<int, IntPtr>.ManagedToUnmanagedIn.BufferSize}");
}

static void TriggerOnError<T>(IObserver<T> observer, Exception error)
{
    Action<Exception> cb = observer.OnError;
    cb(error);
}

sealed class Recorder<T> : IObserver<T>
{
    public void OnCompleted() { }
    public void OnError(Exception error) => Console.WriteLine($"obs:{typeof(T).Name}:{error.Message}");
    public void OnNext(T value) { }
}
