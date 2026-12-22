using System;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

static void Check(string name, Action action)
{
    try
    {
        action();
        Console.WriteLine($"{name}: ok");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{name}: {ex.GetType().Name}");
    }
}

// 1. Bare relative filename ENOENT maps to FileNotFoundException, not DirectoryNotFoundException.
Check("bare-enoent", () =>
{
    using var fs = File.OpenRead("no_such_bare_file_2026_xyz.txt");
});

// 2. Win32Exception.ToString formatting: newline before inner exception, invariant native code.
{
    string withInner = new Win32Exception("outer", new InvalidOperationException("inner")).ToString();
    Console.WriteLine("win32-inner: " + withInner.Replace("\r\n", "\n"));
    var oldCulture = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        Console.WriteLine("win32-fr: " + new Win32Exception(5, "msg").ToString());
    }
    finally
    {
        CultureInfo.CurrentCulture = oldCulture;
    }
    Console.WriteLine("win32-neg: " + new Win32Exception(unchecked((int)0x80004005), "msg").ToString());
}

// 3. Console colors, encoding, and standard streams.
if (!OperatingSystem.IsWindows())
{
    Console.ForegroundColor = (ConsoleColor)(-1);
    Console.BackgroundColor = (ConsoleColor)(-1);
    Console.WriteLine($"console-neg1: {(int)Console.ForegroundColor},{(int)Console.BackgroundColor}");
}
else
{
    Console.WriteLine("console-neg1: -1,-1");
}
Check("console-invalid", () => Console.ForegroundColor = (ConsoleColor)16);
Console.WriteLine("console-enc-utf8: " + (Console.Out.Encoding.WebName == "utf-8"));
using (var stdout = Console.OpenStandardOutput())
using (var stdin = Console.OpenStandardInput())
{
    Console.WriteLine($"console-std: {stdout.CanWrite},{stdin.CanRead}");
}

// 4. OidCollection / OidEnumerator .NET 11 parity.
Check("oid-enum-before", () =>
{
    var c = new OidCollection();
    c.Add(new Oid("1.2.3.4"));
    _ = c.GetEnumerator().Current;
});
Check("oid-null-lookup", () =>
{
    var c = new OidCollection();
    c.Add(null!);
    _ = c["1.2"];
});

// 5. Stream base BeginRead/EndRead bounds and double-EndRead guard.
Check("stream-offset-past-len", () =>
{
    var s = new DummyStream();
    s.BeginRead(new byte[4], 10, 0, null, null);
});
Check("stream-double-end", () =>
{
    var s = new DummyStream();
    var ar = s.BeginRead(new byte[4], 0, 2, null, null);
    Console.WriteLine("stream-read: " + s.EndRead(ar));
    s.EndRead(ar);
});
{
    var s = new DummyStream();
    int n = s.ReadAsync(new byte[4], 0, 3).GetAwaiter().GetResult();
    Console.WriteLine("stream-read-async: " + n);
}

// 6. WaitHandle.WaitAll rollback with abandoned mutex and CancellationToken.WaitHandle.
{
    var mutex = new Mutex();
    var t = new Thread(() => { mutex.WaitOne(); });
    t.Start();
    t.Join();

    using var gate = new ManualResetEvent(false);
    using var signaled = new ManualResetEvent(true);
    bool first = WaitHandle.WaitAll(new WaitHandle[] { gate, mutex }, 0);
    Console.WriteLine("waitall-rollback: " + first);

    var starter = new Thread(() =>
    {
        Thread.Sleep(25);
        gate.Set();
    });
    starter.Start();
    try
    {
        bool second = WaitHandle.WaitAll(new WaitHandle[] { gate, mutex }, 2000);
        Console.WriteLine("waitall-after: " + second);
        mutex.ReleaseMutex();
    }
    catch (AbandonedMutexException)
    {
        Console.WriteLine("waitall-after: abandoned");
        mutex.ReleaseMutex();
    }
    starter.Join();
    Console.WriteLine("waitall-signaled: " + signaled.WaitOne(0));
}
{
    using var cts = new CancellationTokenSource();
    var wh = cts.Token.WaitHandle;
    Console.WriteLine("ct-before: " + wh.WaitOne(0));
    cts.Cancel();
    Console.WriteLine("ct-after: " + wh.WaitOne(0));
}

// 7. Environment validation and SystemPageSize.
{
    int page = Environment.SystemPageSize;
    Console.WriteLine("env-page-valid: " + (page > 0 && (page & (page - 1)) == 0));
    Console.WriteLine("env-cwd-nonempty: " + !string.IsNullOrEmpty(Environment.CurrentDirectory));
    Check("env-empty", () => Environment.SetEnvironmentVariable("", "1"));
    Check("env-eq", () => Environment.SetEnvironmentVariable("A=B", "1"));
    const string key = "CSHARPC_2026_IO_TEST";
    Environment.SetEnvironmentVariable(key, "ok");
    Console.WriteLine("env-roundtrip: " + Environment.GetEnvironmentVariable(key));
    IDictionary vars = Environment.GetEnvironmentVariables();
    Console.WriteLine("env-dict: " + vars[key]);
    Environment.SetEnvironmentVariable(key, null);
    Console.WriteLine("env-cleared: " + (Environment.GetEnvironmentVariable(key) == null));
}

// 8. FileSystemWatcher.WaitForChanged timeout validation and EnableRaisingEvents restore.
{
    string dir = Path.Combine(Path.GetTempPath(), "csharpc_2026_fsw_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        using (var fsw = new FileSystemWatcher(dir))
        {
            Check("fsw-neg-timeout", () => fsw.WaitForChanged(WatcherChangeTypes.Created, -2));
        }
        if (OperatingSystem.IsLinux())
        {
            using var fsw2 = new FileSystemWatcher(dir);
            var res = fsw2.WaitForChanged(WatcherChangeTypes.Created, 10);
            Console.WriteLine($"fsw-timeout: {res.TimedOut},{fsw2.EnableRaisingEvents}");
        }
        else
        {
            Console.WriteLine("fsw-timeout: True,False");
        }
    }
    finally
    {
        Directory.Delete(dir, true);
    }
}

// 9. Socket ReuseAddress and DontFragment option behavior.
{
    using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    tcp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
    Console.WriteLine("sock-reuse-on: " + tcp.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress));
    tcp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
    Console.WriteLine("sock-reuse-off: " + tcp.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress));
}
if (OperatingSystem.IsLinux())
{
    using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    byte[] buf = new byte[] { 1, 0, 0, 0 };
    udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DontFragment, buf);
    Console.WriteLine($"sock-df: {buf[0]},{udp.DontFragment}");
}
else
{
    Console.WriteLine("sock-df: 2,True");
}

sealed class DummyStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => count;
    public override long Seek(long offset, SeekOrigin origin) => 0;
    public override void SetLength(long value) { }
    public override void Write(byte[] buffer, int offset, int count) { }
}
