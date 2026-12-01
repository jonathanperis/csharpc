#:property AllowUnsafeBlocks=true
// ThreadPoolBoundHandle, NativeOverlapped and PreAllocatedOverlapped used directly, with kernel32's ReadFile/WriteFile/CancelIoEx on an
// overlapped file and named pipe: the I/O completion port contract of csharpc's runtime (runtime/iocp.c, ADR 0024's addendum). Windows
// only; elsewhere .NET has no overlapped I/O (BindHandle throws PlatformNotSupportedException). Recorded from real .NET on Windows
// (tests/platform-skips.txt, "live:").
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class Program
{
    const int ERROR_IO_PENDING = 997;

    [DllImport("kernel32", SetLastError = true)] static extern unsafe int ReadFile(SafeHandle file, byte* buffer, int count, IntPtr read, NativeOverlapped* overlapped);
    [DllImport("kernel32", SetLastError = true)] static extern unsafe int WriteFile(SafeHandle file, byte* buffer, int count, IntPtr written, NativeOverlapped* overlapped);
    [DllImport("kernel32", SetLastError = true)] static extern unsafe int CancelIoEx(SafeHandle file, IntPtr overlapped);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint instances, uint outSize, uint inSize, uint timeout, IntPtr security);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    sealed class Op
    {
        public readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ThreadPoolBoundHandle Bound = null!;
    }

    // The IOCompletionCallback: runs with the operation's error, byte count and overlapped.
    static readonly unsafe IOCompletionCallback s_complete = (errorCode, numBytes, overlapped) =>
    {
        var op = (Op)ThreadPoolBoundHandle.GetNativeOverlappedState(overlapped)!;
        op.Bound.FreeNativeOverlapped(overlapped);
        op.Done.SetResult($"error {errorCode}, bytes {numBytes}");
    };

    static async Task Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                using var file = File.OpenHandle(Path.GetTempFileName(), FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.DeleteOnClose);
                ThreadPoolBoundHandle.BindHandle(file);
            }
            catch (Exception e)
            {
                Console.WriteLine($"BindHandle: {e.GetType().Name}");
            }
            return;
        }
        await Files();
        await Pipes();
        Arguments();
    }

    // Starts a read or write; the task completes with what the completion callback saw, or at once when the call failed without
    // queueing a completion (the overlapped is then freed here: CancelThreadpoolIo behind it).
    static unsafe Task<string> Issue(ThreadPoolBoundHandle bound, bool write, SafeHandle handle, byte[] buffer, long offset, PreAllocatedOverlapped? preallocated = null)
    {
        var op = new Op { Bound = bound };
        NativeOverlapped* overlapped = preallocated is null ? bound.AllocateNativeOverlapped(s_complete, op, buffer) : bound.AllocateNativeOverlapped(preallocated);
        if (preallocated is not null) s_state = op;
        overlapped->OffsetLow = (int)offset;
        overlapped->OffsetHigh = (int)(offset >> 32);
        int ok;
        fixed (byte* p = buffer) ok = write ? WriteFile(handle, p, buffer.Length, IntPtr.Zero, overlapped) : ReadFile(handle, p, buffer.Length, IntPtr.Zero, overlapped);
        int error = ok != 0 ? 0 : Marshal.GetLastPInvokeError();
        if (ok == 0 && error != ERROR_IO_PENDING)
        {
            bound.FreeNativeOverlapped(overlapped);
            return Task.FromResult($"failed at once with error {error}");
        }
        return op.Done.Task;
    }

    // Starts a read that may pend: the overlapped (for CancelIoEx), ReadFile's immediate result, and the completion's task.
    static unsafe (IntPtr Overlapped, int Immediate, Task<string> Done) StartRead(ThreadPoolBoundHandle bound, SafeHandle handle, byte[] buffer)
    {
        var op = new Op { Bound = bound };
        NativeOverlapped* overlapped = bound.AllocateNativeOverlapped(s_complete, op, buffer);
        int ok;
        fixed (byte* p = buffer) ok = ReadFile(handle, p, buffer.Length, IntPtr.Zero, overlapped);
        return ((IntPtr)overlapped, ok == 0 ? Marshal.GetLastPInvokeError() : 0, op.Done.Task);
    }

    static unsafe bool WriteSync(SafeHandle handle, byte[] data)
    {
        fixed (byte* p = data) return WriteFile(handle, p, data.Length, IntPtr.Zero, null) != 0;
    }

    static unsafe void AllocateTwice(ThreadPoolBoundHandle bound, PreAllocatedOverlapped preallocated)
    {
        NativeOverlapped* held = bound.AllocateNativeOverlapped(preallocated);
        try
        {
            bound.AllocateNativeOverlapped(preallocated);
        }
        catch (ArgumentException e)
        {
            Console.WriteLine($"preallocated in use: {e.GetType().Name} ({e.ParamName})");
        }
        bound.FreeNativeOverlapped(held);
    }

    static unsafe void NullOverlapped(ThreadPoolBoundHandle bound)
    {
        try { ThreadPoolBoundHandle.GetNativeOverlappedState(null); }
        catch (ArgumentNullException e) { Console.WriteLine($"GetNativeOverlappedState(null): {e.GetType().Name} ({e.ParamName})"); }
        try { bound.FreeNativeOverlapped(null); }
        catch (ArgumentNullException e) { Console.WriteLine($"FreeNativeOverlapped(null): {e.GetType().Name} ({e.ParamName})"); }
        try { bound.AllocateNativeOverlapped(null!, null, null); }
        catch (ArgumentNullException e) { Console.WriteLine($"AllocateNativeOverlapped(null callback): {e.GetType().Name} ({e.ParamName})"); }
    }

    static Op? s_state;

    // An overlapped file the program binds itself (File.OpenHandle with FileOptions.Asynchronous is bound by .NET already).
    static SafeFileHandle OpenOverlapped(string path)
    {
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, CREATE_ALWAYS = 2, FILE_FLAG_OVERLAPPED = 0x40000000, FILE_FLAG_DELETE_ON_CLOSE = 0x04000000;
        return new SafeFileHandle(CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, CREATE_ALWAYS, FILE_FLAG_OVERLAPPED | FILE_FLAG_DELETE_ON_CLOSE, IntPtr.Zero), true);
    }

    static async Task Files()
    {
        string path = Path.Combine(Path.GetTempPath(), "csharpc-1671-" + Environment.ProcessId + ".bin");
        using (var file = OpenOverlapped(path))
        using (var bound = ThreadPoolBoundHandle.BindHandle(file))
        {
            Console.WriteLine($"bound to its handle: {bound.Handle == file}");
            try
            {
                ThreadPoolBoundHandle.BindHandle(file);
            }
            catch (ArgumentException e)
            {
                Console.WriteLine($"bound twice: {e.GetType().Name} ({e.ParamName})");
            }
            Console.WriteLine($"write: {await Issue(bound, true, file, Encoding.ASCII.GetBytes("overlapped hello"), 0)}");
            var buffer = new byte[64];
            Console.WriteLine($"read: {await Issue(bound, false, file, buffer, 0)}, \"{Encoding.ASCII.GetString(buffer, 0, 16)}\"");
            Console.WriteLine($"read at an offset: {await Issue(bound, false, file, buffer, 11)}");
            Console.WriteLine($"read past the end: {await Issue(bound, false, file, buffer, 4096)}");

            // A preallocated overlapped, reused for one operation after another, and refused while it is in use.
            var op = new Op { Bound = bound };
            using var preallocated = new PreAllocatedOverlapped(PreallocatedCallback(bound, op), op, null);
            for (int i = 0; i < 3; i++)
                Console.WriteLine($"preallocated write {i}: {await Issue(bound, true, file, new byte[100 * (i + 1)], 16 + 100 * i, preallocated)}");
            AllocateTwice(bound, preallocated);
        }
    }

    static unsafe IOCompletionCallback PreallocatedCallback(ThreadPoolBoundHandle bound, Op op) => (errorCode, numBytes, overlapped) =>
            {
                var state = ThreadPoolBoundHandle.GetNativeOverlappedState(overlapped);
                bound.FreeNativeOverlapped(overlapped);
                s_state!.Done.SetResult($"error {errorCode}, bytes {numBytes}, state is the op {ReferenceEquals(state, op)}");
            };

    static async Task Pipes()
    {
        string name = @"\\.\pipe\csharpc-1671-" + Environment.ProcessId;
        const uint PIPE_ACCESS_DUPLEX = 3, FILE_FLAG_OVERLAPPED = 0x40000000, GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3;
        using var server = new SafeFileHandle(CreateNamedPipeW(name, PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED, 0, 1, 4096, 4096, 0, IntPtr.Zero), true);
        Console.WriteLine($"pipe created: {!server.IsInvalid}");
        var client = new SafeFileHandle(CreateFileW(name, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero), true);
        Console.WriteLine($"client connected: {!client.IsInvalid}");
        using var bound = ThreadPoolBoundHandle.BindHandle(server);

        // A read with no data pends; CancelIoEx completes it with ERROR_OPERATION_ABORTED.
        var buffer = new byte[32];
        var (overlapped, immediate, done) = StartRead(bound, server, buffer);
        Console.WriteLine($"read with no data: {immediate}");
        Console.WriteLine($"CancelIoEx: {CancelIoEx(server, overlapped) != 0}");
        Console.WriteLine($"canceled read: {await done}");

        // A pending read completed by the client's write.
        (_, immediate, done) = StartRead(bound, server, buffer);
        Console.WriteLine($"second read: {immediate}");
        Console.WriteLine($"client write: {WriteSync(client, Encoding.ASCII.GetBytes("ping"))}");
        Console.WriteLine($"read by the write: {await done}, \"{Encoding.ASCII.GetString(buffer, 0, 4)}\"");

        // A pending read when the client goes away: ERROR_BROKEN_PIPE.
        (_, immediate, done) = StartRead(bound, server, buffer);
        Console.WriteLine($"third read: {immediate}");
        client.Dispose();
        Console.WriteLine($"read when the client closed: {await done}");
    }

    static void Arguments()
    {
        try { ThreadPoolBoundHandle.BindHandle(null!); }
        catch (ArgumentNullException e) { Console.WriteLine($"BindHandle(null): {e.GetType().Name} ({e.ParamName})"); }
        try { ThreadPoolBoundHandle.BindHandle(new SafeFileHandle(IntPtr.Zero, false)); }
        catch (ArgumentException e) { Console.WriteLine($"BindHandle(invalid): {e.GetType().Name} ({e.ParamName})"); }

        string path = Path.Combine(Path.GetTempPath(), "csharpc-1671b-" + Environment.ProcessId + ".bin");
        using var file = OpenOverlapped(path);
        var bound = ThreadPoolBoundHandle.BindHandle(file);
        NullOverlapped(bound);
        bound.Dispose();
        bound.Dispose();
        try { AllocateAfterDispose(bound); }
        catch (ObjectDisposedException e) { Console.WriteLine($"after Dispose: {e.GetType().Name}"); }
    }

    static unsafe void AllocateAfterDispose(ThreadPoolBoundHandle bound) => bound.AllocateNativeOverlapped(s_complete, null, null);
}
