// Socket completions while the thread pool is kept busy: self-requeueing work items and workers that block on asynchronous I/O must not
// keep a completion from running (on Windows idle workers sleep in the I/O completion port; busy ones poll it), nor must sockets keep
// queued work from running.
using System.Net;
using System.Net.Sockets;

using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
listener.Listen(16);
var endPoint = (IPEndPoint)listener.LocalEndPoint!;

async Task<long> Exchange(int rounds)
{
    var accept = listener.AcceptAsync();
    using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    await client.ConnectAsync(endPoint);
    using var server = await accept;
    var echo = Task.Run(async () =>
    {
        var buffer = new byte[256];
        int n;
        while ((n = await server.ReceiveAsync(buffer, SocketFlags.None)) > 0) await server.SendAsync(buffer.AsMemory(0, n), SocketFlags.None);
    });
    var data = new byte[16];
    long sum = 0;
    for (int i = 0; i < rounds; i++)
    {
        data[3] = (byte)i;
        await client.SendAsync(data, SocketFlags.None);
        int got = 0;
        while (got < 16) got += await client.ReceiveAsync(data.AsMemory(got), SocketFlags.None);
        sum += data[3];
    }
    client.Shutdown(SocketShutdown.Send);
    await echo;
    return sum;
}

Console.WriteLine($"idle pool: {await Exchange(200)}");

// Every worker runs items that requeue themselves: the queue is never empty.
bool stop = false;
int spinners = Environment.ProcessorCount * 2, live = spinners;
void Requeue(object? _)
{
    if (Volatile.Read(ref stop)) { Interlocked.Decrement(ref live); return; }
    Thread.SpinWait(200);
    ThreadPool.UnsafeQueueUserWorkItem(Requeue, null);
}
for (int i = 0; i < spinners; i++) ThreadPool.UnsafeQueueUserWorkItem(Requeue, null);
Console.WriteLine($"busy pool: {await Exchange(20)}");
Volatile.Write(ref stop, true);
while (Volatile.Read(ref live) > 0) Thread.Sleep(1);
Console.WriteLine("requeueing items done");

// Workers block on asynchronous I/O whose completions need a worker.
var blocked = Enumerable.Range(0, 3).Select(_ => Task.Run(() => Exchange(20).GetAwaiter().GetResult())).ToArray();
Console.WriteLine($"blocked workers: {string.Join(" ", await Task.WhenAll(blocked))}");

// Queued work alone still runs while a receive is pending.
{
    var accept = listener.AcceptAsync();
    using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await client.ConnectAsync(endPoint);
    using var server = await accept;
    var pending = server.ReceiveAsync(new byte[8], SocketFlags.None);
    int ran = 0;
    for (int i = 0; i < 100; i++) await Task.Run(() => ran++);
    var burst = Enumerable.Range(0, 100).Select(i => Task.Run(() => i)).ToArray();
    Console.WriteLine($"work beside a pending receive: {ran} {(await Task.WhenAll(burst)).Sum()} {pending.IsCompleted}");
    await client.SendAsync(new byte[5], SocketFlags.None);
    Console.WriteLine($"received {await pending}");
}
