#:property AllowUnsafeBlocks=true
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

void Try(string label, Action action)
{
    try
    {
        action();
        Console.WriteLine($"{label}: ok");
    }
    catch (Exception e)
    {
        Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}");
    }
}

// 1. Pooled AsyncValueTaskMethodBuilder<T> double completion / stale token / AsyncLocal restoration
var local = new AsyncLocal<string>();
local.Value = "outer";

var pb = PoolingAsyncValueTaskMethodBuilder<int>.Create();
pb.SetResult(42);
Try("pool double SetResult", () => pb.SetResult(99));
Try("pool SetException after SetResult", () => pb.SetException(new InvalidOperationException("boom")));
Console.WriteLine($"pool sync result: {pb.Task.Result}");

var avb = AsyncValueTaskMethodBuilder<int>.Create();
avb.SetResult(7);
Try("avb double SetResult", () => avb.SetResult(8));
Try("avb SetException after SetResult", () => avb.SetException(new InvalidOperationException("boom")));
Console.WriteLine($"avb sync result: {avb.Task.Result}");

var avbNull = AsyncValueTaskMethodBuilder<int>.Create();
Try("avb null SetException", () => avbNull.SetException(null!));

// Pending GetResult on PoolingBox throws InvalidOperationException; valid SetResult + double GetResult
var pendingBuilder = PoolingAsyncValueTaskMethodBuilder<int>.Create();
var pendingVt = pendingBuilder.Task;
Try("pending GetResult", () => _ = pendingVt.GetAwaiter().GetResult());
var liveBuilder = PoolingAsyncValueTaskMethodBuilder<int>.Create();
var liveVt = liveBuilder.Task;
liveBuilder.SetResult(123);
Console.WriteLine($"live result: {liveVt.GetAwaiter().GetResult()}");
Try("double GetResult after complete", () => _ = liveVt.GetAwaiter().GetResult());

// Faulted PoolingBox must still recycle/advance version on first GetResult
var faultBuilder = PoolingAsyncValueTaskMethodBuilder<int>.Create();
var faultVt = faultBuilder.Task;
faultBuilder.SetException(new FormatException("faulted"));
Try("faulted first GetResult", () => _ = faultVt.GetAwaiter().GetResult());
Try("faulted second GetResult", () => _ = faultVt.GetAwaiter().GetResult());

// SynchronizationContext + ExecutionContext preservation on builder AwaitOnCompleted
var prevCtx = SynchronizationContext.Current;
var custom = new RecordingContext();
SynchronizationContext.SetSynchronizationContext(custom);
local.Value = "captured";
var sm = new TestStateMachine { Builder = PoolingAsyncValueTaskMethodBuilder<int>.Create(), Tcs = new TaskCompletionSource<int>() };
sm.Builder.Start(ref sm);
local.Value = "completer";
SynchronizationContext.SetSynchronizationContext(null);
sm.Tcs.SetResult(55);
Console.WriteLine($"after complete: ctx={(SynchronizationContext.Current == null ? "null" : SynchronizationContext.Current.GetType().Name)} local={local.Value} res={sm.Builder.Task.GetAwaiter().GetResult()}");
SynchronizationContext.SetSynchronizationContext(prevCtx);

// SynchronizationContext normal vs ExecutionContext.SuppressFlow() for await and TaskAwaiter.OnCompleted
var queueCtx = new QueueContext();
SynchronizationContext.SetSynchronizationContext(queueCtx);
async Task AwaitGate(Task gate, string label, bool mutateCtx)
{
    await gate;
    Console.WriteLine($"{label}: local={local.Value ?? "null"}");
    if (mutateCtx) SynchronizationContext.SetSynchronizationContext(new RecordingContext());
}
var g1 = new TaskCompletionSource();
local.Value = "normal-cap";
var t1 = AwaitGate(g1.Task, "await normal", true);
local.Value = "completer";
g1.SetResult();
queueCtx.Drain();
t1.Wait();
Console.WriteLine($"after await normal ctx={ReferenceEquals(SynchronizationContext.Current, queueCtx)}");

var g2 = new TaskCompletionSource();
local.Value = "suppressed-cap";
Task t2;
using (ExecutionContext.SuppressFlow())
    t2 = AwaitGate(g2.Task, "await suppressed", false);
local.Value = "poster";
g2.SetResult();
queueCtx.Drain();
t2.Wait();
Console.WriteLine($"after await suppressed local={local.Value ?? "null"}");

var g3 = new TaskCompletionSource();
local.Value = "oncomp-cap";
g3.Task.GetAwaiter().OnCompleted(() => Console.WriteLine($"OnCompleted normal: local={local.Value ?? "null"}"));
local.Value = "completer2";
g3.SetResult();
queueCtx.Drain();

var g4 = new TaskCompletionSource();
local.Value = "oncomp-sup-cap";
using (ExecutionContext.SuppressFlow())
    g4.Task.GetAwaiter().OnCompleted(() => Console.WriteLine($"OnCompleted suppressed: local={local.Value ?? "null"}"));
local.Value = "poster2";
g4.SetResult();
queueCtx.Drain();
SynchronizationContext.SetSynchronizationContext(prevCtx);

// 2. Interop: DestroyStructure check order, GetExceptionForHR, PtrToString*, ReAlloc*, NativeMemory overflow, UTF-8 maximal subpart
static Type GetNullType() => null!;
Try("DestroyStructure(0, runtime null)", () => Marshal.DestroyStructure(IntPtr.Zero, GetNullType()));
Try("GetExceptionForHR E_FAIL", () => throw Marshal.GetExceptionForHR(unchecked((int)0x80004005))!);
var unknownHr = Marshal.GetExceptionForHR(unchecked((int)0x80001234));
Console.WriteLine($"GetExceptionForHR unknown: {unknownHr is COMException && unknownHr.Message == (OperatingSystem.IsWindows() ? "0x80001234" : "Error 2147488308 (0x80001234)")}");
Try("PtrToStringUTF8(0, 0)", () => _ = Marshal.PtrToStringUTF8(IntPtr.Zero, 0));
Try("PtrToStringAnsi(0, 0)", () => _ = Marshal.PtrToStringAnsi(IntPtr.Zero, 0));
Try("PtrToStringUni(0, 0)", () => _ = Marshal.PtrToStringUni(IntPtr.Zero, 0));
Try("PtrToStringUTF8(1, -1)", () => _ = Marshal.PtrToStringUTF8(1, -1));
Try("PtrToStringAnsi(1, -1)", () => _ = Marshal.PtrToStringAnsi(1, -1));
Try("PtrToStringUni(1, -1)", () => _ = Marshal.PtrToStringUni(1, -1));
Try("ReAllocHGlobal(0, -1)", () => _ = Marshal.ReAllocHGlobal(IntPtr.Zero, (IntPtr)(-1)));
unsafe
{
    Try("NativeMemory.Alloc(max, 2)", () => _ = NativeMemory.Alloc(nuint.MaxValue, 2));
    Try("NativeMemory.AlignedAlloc(max, 16)", () => _ = NativeMemory.AlignedAlloc(nuint.MaxValue, 16));
    Try("NativeMemory.AlignedAlloc(16, maxPow2)", () => _ = NativeMemory.AlignedAlloc(16, (nuint)1 << (IntPtr.Size * 8 - 1)));
    byte[][] utf8Cases =
    [
        [0xC0, 0x80],
        [0xE0, 0x80, 0x80],
        [0xED, 0xA0, 0x80],
        [0xF4, 0x90, 0x80, 0x80],
        [0xF0, 0x80, 0x80, 0x80],
        [0xE1, 0x80, 0x41],
        [0xF1, 0x80, 0x80, 0x41],
    ];
    foreach (var bytes in utf8Cases)
    {
        fixed (byte* p = bytes)
        {
            string s = Marshal.PtrToStringUTF8((IntPtr)p, bytes.Length)!;
            Console.WriteLine($"utf8 {BitConverter.ToString(bytes)}: len={s.Length} last={(int)s[^1]}");
        }
    }
}

// 3. SafeBuffer unaligned + ref-containing struct rejection + MemoryMappedFile view bounds
using (var buf = new TestSafeBuffer(16))
{
    buf.Write<int>(3, 0x12345678);
    Console.WriteLine($"unaligned int: 0x{buf.Read<int>(3):x8}");
    int[] arr = [0x11223344, unchecked((int)0x55667788)];
    buf.WriteArray(1, arr, 0, 2);
    int[] back = new int[2];
    buf.ReadArray(1, back, 0, 2);
    Console.WriteLine($"unaligned array: 0x{back[0]:x8} 0x{back[1]:x8}");
    Try("SafeBuffer.Read<WithRef>", () => _ = buf.Read<WithRef>(0));
    Try("SafeBuffer.Write<WithRef>", () => buf.Write(0, new WithRef()));
}

string tmpPath = Path.Combine(Path.GetTempPath(), $"csharpc_2022_{Environment.ProcessId}.bin");
try
{
    File.WriteAllBytes(tmpPath, [1, 2, 3, 4, 5, 6, 7, 8]);
    using var fs = new FileStream(tmpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (OperatingSystem.IsWasi())
    {
        try
        {
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
            Console.WriteLine("mmf: fail expected PlatformNotSupportedException");
        }
        catch (PlatformNotSupportedException)
        {
            Console.WriteLine("mmf: ok");
        }
    }
    else
    {
        using var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        using var acc = mmf.CreateViewAccessor(0, 8, MemoryMappedFileAccess.Read);
        bool readOk = acc.ReadInt32(0) == 0x04030201;
        bool overflowOk = false;
        try
        {
            _ = mmf.CreateViewAccessor(long.MaxValue - 1, 8, MemoryMappedFileAccess.Read);
        }
        catch (Exception ex)
        {
            overflowOk = ex is ArgumentOutOfRangeException || (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException);
        }
        Console.WriteLine(readOk && overflowOk ? "mmf: ok" : $"mmf: fail read={readOk} overflow={overflowOk}");
    }
}
finally
{
    if (File.Exists(tmpPath)) File.Delete(tmpPath);
}

struct WithRef { public string? S; }

sealed class RecordingContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => d(state);
}

sealed class QueueContext : SynchronizationContext
{
    private readonly System.Collections.Generic.Queue<(SendOrPostCallback d, object? s)> _q = new();
    public override void Post(SendOrPostCallback d, object? state) => _q.Enqueue((d, state));
    public void Drain()
    {
        while (_q.TryDequeue(out var item))
            item.d(item.s);
    }
}

struct TestStateMachine : IAsyncStateMachine
{
    public PoolingAsyncValueTaskMethodBuilder<int> Builder;
    public TaskCompletionSource<int> Tcs;
    private int _state;

    public void MoveNext()
    {
        if (_state == 0)
        {
            _state = 1;
            var awaiter = Tcs.Task.GetAwaiter();
            SynchronizationContext.SetSynchronizationContext(new RecordingContext());
            Builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
            return;
        }
        SynchronizationContext.SetSynchronizationContext(new RecordingContext());
        Builder.SetResult(Tcs.Task.Result);
    }

    public void SetStateMachine(IAsyncStateMachine stateMachine) { }
}

sealed class TestSafeBuffer : SafeBuffer
{
    public TestSafeBuffer(ulong size) : base(true)
    {
        SetHandle(Marshal.AllocHGlobal((int)size));
        Initialize(size);
    }

    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(handle);
        return true;
    }
}
