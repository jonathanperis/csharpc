// Overlapped file I/O through public APIs: FileStream with FileOptions.Asynchronous and RandomAccess on an asynchronous handle. On
// Windows every operation below is overlapped I/O completed through csharpc's I/O completion port (ThreadPoolBoundHandle on the Windows
// thread pool's path, runtime/iocp.c): many operations in flight at once, reads at and past the end of the file (ERROR_HANDLE_EOF from
// the completion), a canceled token, a disposed handle, and completions that block on other completions.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class Program
{
    static async Task Main()
    {
        string path = Path.Combine(Path.GetTempPath(), "csharpc-1670-" + Environment.ProcessId + ".bin");
        try
        {
            await Stream(path);
            await Concurrent(path);
            await EndOfFile(path);
            await Canceled(path);
            await Chained(path);
            Disposed(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    static async Task Stream(string path)
    {
        var data = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7)).ToArray();
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            for (int i = 0; i < data.Length; i += 10_000) await fs.WriteAsync(data.AsMemory(i, 10_000));
            await fs.FlushAsync();
            Console.WriteLine($"written: {fs.Length}, position {fs.Position}");
        }
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
        {
            var back = new byte[data.Length];
            int total = 0, reads = 0;
            while (total < back.Length)
            {
                int n = await fs.ReadAsync(back.AsMemory(total, Math.Min(7_777, back.Length - total)));
                if (n == 0) break;
                total += n;
                reads++;
            }
            Console.WriteLine($"read back: {total} bytes in {reads} reads, equal {back.AsSpan().SequenceEqual(data)}");
            Console.WriteLine($"read at end: {await fs.ReadAsync(new byte[16])}");
        }
    }

    static async Task Concurrent(string path)
    {
        // 64 writes and then 64 reads of 4 KiB blocks at their own offsets, all in flight together.
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);
        const int Blocks = 64, Size = 4096;
        var writes = new Task[Blocks];
        for (int b = 0; b < Blocks; b++)
        {
            var block = new byte[Size];
            block.AsSpan().Fill((byte)b);
            writes[b] = RandomAccess.WriteAsync(handle, block, (long)b * Size).AsTask();
        }
        await Task.WhenAll(writes);
        Console.WriteLine($"length after {Blocks} concurrent writes: {RandomAccess.GetLength(handle)}");

        var buffers = new byte[Blocks][];
        var reads = new Task<int>[Blocks];
        for (int b = Blocks - 1; b >= 0; b--)
        {
            buffers[b] = new byte[Size];
            reads[b] = RandomAccess.ReadAsync(handle, buffers[b], (long)b * Size).AsTask();
        }
        int[] counts = await Task.WhenAll(reads);
        bool ok = true;
        for (int b = 0; b < Blocks; b++) ok &= counts[b] == Size && buffers[b].All(x => x == (byte)b);
        Console.WriteLine($"concurrent reads: {counts.Sum()} bytes, every block intact {ok}");

        // Scatter/gather: several buffers in one operation.
        var parts = new[] { new byte[100], new byte[3000], new byte[996] };
        long gathered = await RandomAccess.ReadAsync(handle, parts.Select(p => (Memory<byte>)p).ToArray(), Size * 2);
        Console.WriteLine($"gathered: {gathered}, first {parts[0][0]}, last {parts[2][995]}");
    }

    static async Task EndOfFile(string path)
    {
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("0123456789"));
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        var buffer = new byte[64];
        Console.WriteLine($"read straddling the end: {await RandomAccess.ReadAsync(handle, buffer, 6)} ({Encoding.ASCII.GetString(buffer, 0, 4)})");
        Console.WriteLine($"read at the end: {await RandomAccess.ReadAsync(handle, buffer, 10)}");
        Console.WriteLine($"read past the end: {await RandomAccess.ReadAsync(handle, buffer, 1_000_000)}");
        Console.WriteLine($"empty read: {await RandomAccess.ReadAsync(handle, Memory<byte>.Empty, 0)}");
    }

    static async Task Canceled(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await fs.ReadAsync(new byte[16], cts.Token);
            Console.WriteLine("canceled read: completed");
        }
        catch (OperationCanceledException e)
        {
            Console.WriteLine($"canceled read: {e.GetType().Name}, token matches {e.CancellationToken == cts.Token}");
        }
        Console.WriteLine($"read after the canceled one: {await fs.ReadAsync(new byte[4])}");
    }

    static async Task Chained(string path)
    {
        // A completion's continuation that waits for another operation's completion: the port's poller must keep dequeuing while a pool
        // thread blocks.
        File.WriteAllBytes(path, new byte[8192]);
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);
        int sum = 0;
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            var one = new byte[] { (byte)(i + 1) };
            await RandomAccess.WriteAsync(handle, one, i);
            var back = new byte[1];
            int n = RandomAccess.ReadAsync(handle, back, i).AsTask().GetAwaiter().GetResult();  // blocks a pool thread on purpose
            Interlocked.Add(ref sum, n == 1 ? back[0] : -1000);
        })).ToArray();
        await Task.WhenAll(tasks);
        Console.WriteLine($"chained completions: sum {sum}");
    }

    static void Disposed(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        handle.Dispose();
        try
        {
            RandomAccess.ReadAsync(handle, new byte[4], 0).AsTask().GetAwaiter().GetResult();
        }
        catch (ObjectDisposedException e)
        {
            Console.WriteLine($"read on a disposed handle: {e.GetType().Name}");
        }
    }
}
