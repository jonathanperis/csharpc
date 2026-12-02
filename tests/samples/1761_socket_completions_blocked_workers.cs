// Pool workers that block where the pool cannot see it (Thread.Sleep, a synchronous receive) until a socket completion's continuation,
// which needs a pool worker, releases them: the pool adds a worker for the completion. More workers block than the pool starts with.
using System.Net;
using System.Net.Sockets;

using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
listener.Listen(16);
var endPoint = (IPEndPoint)listener.LocalEndPoint!;

async Task<(Socket Client, Socket Server)> Pair()
{
    var accept = listener.AcceptAsync();
    var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await client.ConnectAsync(endPoint);
    return (client, await accept);
}

int workers = Environment.ProcessorCount * 2;

// Thread.Sleep: an ordinary thread sends once every worker is blocked (and the queue empty); the receive's continuation releases them.
{
    var (client, server) = await Pair();
    int blocked = 0, released = 0, woken = 0;
    async Task Receive()
    {
        int n = await server.ReceiveAsync(new byte[8], SocketFlags.None);
        Volatile.Write(ref released, n);
    }
    var receive = Receive();
    var tasks = new Task[workers];
    for (int i = 0; i < workers; i++)
        tasks[i] = Task.Run(() =>
        {
            Interlocked.Increment(ref blocked);
            while (Volatile.Read(ref released) == 0) Thread.Sleep(10);
            Interlocked.Increment(ref woken);
        });
    var sender = new Thread(() =>
    {
        while (Volatile.Read(ref blocked) < workers) Thread.Sleep(10);
        client.Send(new byte[5]);
    });
    sender.Start();
    while (!receive.IsCompleted) Thread.Sleep(10); // this code runs on a pool worker too: it must not be the one that is free
    await receive;
    await Task.WhenAll(tasks);
    Console.WriteLine($"asleep: received {released}, all woken {woken == workers}");
    client.Dispose();
    server.Dispose();
}

// A synchronous receive, half of the workers inside an I/O continuation themselves: what they wait for is sent by another completion.
{
    var pairs = new (Socket Client, Socket Server)[workers];
    for (int i = 0; i < workers; i++) pairs[i] = await Pair();
    var (client, server) = await Pair();
    int blocked = 0;
    async Task Release()
    {
        int n = await server.ReceiveAsync(new byte[8], SocketFlags.None);
        foreach (var pair in pairs) pair.Client.Send(new byte[n]);
    }
    async Task<int> AfterCompletion(int i)
    {
        await pairs[i].Server.ReceiveAsync(new byte[1], SocketFlags.None);
        Interlocked.Increment(ref blocked);
        return pairs[i].Server.Receive(new byte[8]);
    }
    var release = Release();
    var tasks = new Task<int>[workers];
    for (int i = 0; i < workers; i++)
    {
        int index = i;
        tasks[i] = i % 2 == 0 ? AfterCompletion(index) : Task.Run(() =>
        {
            Interlocked.Increment(ref blocked);
            return pairs[index].Server.Receive(new byte[8]);
        });
    }
    var sender = new Thread(() =>
    {
        for (int i = 0; i < workers; i += 2) pairs[i].Client.Send(new byte[1]);
        while (Volatile.Read(ref blocked) < workers) Thread.Sleep(10);
        client.Send(new byte[3]);
    });
    sender.Start();
    while (!release.IsCompleted) Thread.Sleep(10);
    await release;
    Console.WriteLine($"receiving: {(await Task.WhenAll(tasks)).All(n => n == 3)}");
    foreach (var pair in pairs) { pair.Client.Dispose(); pair.Server.Dispose(); }
    client.Dispose();
    server.Dispose();
}
