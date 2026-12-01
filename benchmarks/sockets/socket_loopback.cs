// System.Net.Sockets over loopback (#441): the operations an HTTP server and client spend their time in, each timed with Stopwatch and
// printed as "bench <metric> <microseconds per operation>" (benchmarks/sockets/run.sh keeps the best of several runs). On Windows these
// are overlapped I/O completed through the I/O completion port; on Linux and macOS, the framework's epoll/kqueue engine.
//   async-roundtrip   64-byte request and reply, both ends asynchronous (Socket.SendAsync/ReceiveAsync)
//   stream-64k        one 64 KiB NetworkStream.WriteAsync, read by the other end with ReadAsync (bulk throughput)
//   sync-roundtrip    16-byte Send/Receive, both ends synchronous
//   connect-accept    ConnectAsync + AcceptAsync of a new connection, then both closed
//   saea-roundtrip    64-byte round trip with reused SocketAsyncEventArgs (the allocation-free path servers use)
//   dns-localhost     Dns.GetHostAddressesAsync("localhost")
// The "info" line carries a checksum, so a wrong result is visible next to the timing.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;

int scale = args.Length > 0 ? int.Parse(args[0]) : 1;
using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
listener.Listen(64);
var endPoint = (IPEndPoint)listener.LocalEndPoint!;
long check = 0;

void Report(string metric, Stopwatch watch, int operations) =>
    Console.WriteLine($"bench {metric} {watch.Elapsed.TotalMicroseconds / operations:F2}");

async Task<(Socket Client, Socket Server)> Pair(bool noDelay)
{
    var accept = listener.AcceptAsync();
    var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = noDelay };
    await client.ConnectAsync(endPoint);
    var server = await accept;
    server.NoDelay = noDelay;
    return (client, server);
}

{
    var (client, server) = await Pair(true);
    using (client) using (server)
    {
        var echo = Task.Run(async () =>
        {
            var buffer = new byte[64];
            int n;
            while ((n = await server.ReceiveAsync(buffer, SocketFlags.None)) > 0) await server.SendAsync(buffer.AsMemory(0, n), SocketFlags.None);
        });
        var message = new byte[64];
        var reply = new byte[64];
        int count = 20_000 * scale;
        for (int pass = 0; pass < 2; pass++) // the first pass warms up
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                message[0] = (byte)i;
                await client.SendAsync(message, SocketFlags.None);
                int got = 0;
                while (got < 64) got += await client.ReceiveAsync(reply.AsMemory(got), SocketFlags.None);
                check += reply[0];
            }
            if (pass == 1) Report("async-roundtrip", watch, count);
        }
        client.Shutdown(SocketShutdown.Send);
        await echo;
    }
}

{
    var (client, server) = await Pair(false);
    using (client) using (server)
    {
        int chunks = 2048 * scale;
        var reader = Task.Run(async () =>
        {
            using var stream = new NetworkStream(server, ownsSocket: false);
            var buffer = new byte[65536];
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0) total += n + buffer[n - 1];
            return total;
        });
        var watch = Stopwatch.StartNew();
        using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            var chunk = new byte[65536];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)i;
            for (int i = 0; i < chunks; i++) await stream.WriteAsync(chunk);
        }
        client.Shutdown(SocketShutdown.Send);
        long read = await reader;
        Report("stream-64k", watch, chunks);
        check += read >= (long)chunks * 65536 ? 1 : 0;
    }
}

{
    var (client, server) = await Pair(true);
    using (client) using (server)
    {
        var buffer = new byte[16];
        var back = new byte[16];
        int count = 20_000 * scale;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            buffer[1] = (byte)(i >> 3);
            client.Send(buffer);
            int n = server.Receive(back);
            server.Send(back, 0, n, SocketFlags.None);
            check += client.Receive(back) + back[1];
        }
        Report("sync-roundtrip", watch, count);
    }
}

{
    int count = 1_000 * scale;
    var watch = Stopwatch.StartNew();
    for (int i = 0; i < count; i++)
    {
        var (client, server) = await Pair(true);
        client.Dispose();
        server.Dispose();
    }
    Report("connect-accept", watch, count);
}

{
    var (client, server) = await Pair(true);
    using (client) using (server)
    {
        var echo = Task.Run(() => Echo(server));
        using var saea = new AwaitableArgs();
        saea.SetBuffer(new byte[64], 0, 64);
        int count = 20_000 * scale;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            saea.Buffer![0] = (byte)i;
            saea.SetBuffer(0, 64);
            await saea.Run(client, send: true);
            int got = 0;
            while (got < 64)
            {
                saea.SetBuffer(got, 64 - got);
                got += await saea.Run(client, send: false);
            }
            check += saea.Buffer[0];
        }
        Report("saea-roundtrip", watch, count);
        client.Shutdown(SocketShutdown.Send);
        await echo;
    }
}

{
    int count = 500 * scale;
    var watch = Stopwatch.StartNew();
    for (int i = 0; i < count; i++) check += (await Dns.GetHostAddressesAsync("localhost")).Length;
    Report("dns-localhost", watch, count);
}

Console.WriteLine($"info checksum {check}");

static void Echo(Socket server)
{
    var buffer = new byte[64];
    int n;
    while ((n = server.Receive(buffer)) > 0) server.Send(buffer, 0, n, SocketFlags.None);
}

/// <summary>A SocketAsyncEventArgs awaited through IValueTaskSource, reused for every operation (no allocation per operation).</summary>
sealed class AwaitableArgs : SocketAsyncEventArgs, IValueTaskSource<int>
{
    private ManualResetValueTaskSourceCore<int> _core;

    public ValueTask<int> Run(Socket socket, bool send)
    {
        _core.Reset();
        bool pending = send ? socket.SendAsync(this) : socket.ReceiveAsync(this);
        if (!pending) OnCompleted(this);
        return new ValueTask<int>(this, _core.Version);
    }

    protected override void OnCompleted(SocketAsyncEventArgs e)
    {
        if (e.SocketError == SocketError.Success) _core.SetResult(e.BytesTransferred);
        else _core.SetException(new SocketException((int)e.SocketError));
    }

    public int GetResult(short token) => _core.GetResult(token);
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
