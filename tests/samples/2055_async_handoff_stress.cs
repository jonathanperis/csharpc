using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

internal static class Program
{
    private sealed class WorkState
    {
        public int Value;
        public long[] Sum = null!;
        public CountdownEvent Done = null!;
    }

    private sealed class PayloadToken
    {
        public readonly int Id;
        public PayloadToken(int id) => Id = id;
    }

    private static readonly AsyncLocal<string?> s_flowTag = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RunWeakHandoffBatch(int count)
    {
        var weak = new WeakReference[count];
        var tokens = new PayloadToken[count];
        for (int i = 0; i < count; i++)
        {
            tokens[i] = new PayloadToken(i + 1);
            weak[i] = new WeakReference(tokens[i]);
        }
        using var done = new CountdownEvent(count);
        var producer = new Thread(() =>
        {
            for (int i = 0; i < count; i++)
            {
                var tok = tokens[i];
                tokens[i] = null!;
                ThreadPool.UnsafeQueueUserWorkItem(static st =>
                {
                    var (t, ev) = ((PayloadToken, CountdownEvent))st!;
                    if (t.Id <= 0) throw new InvalidOperationException("bad token");
                    ev.Signal();
                }, (tok, done), preferLocal: false);
            }
        });
        producer.IsBackground = true;
        producer.Start();
        producer.Join();
        if (!done.Wait(TimeSpan.FromSeconds(15)))
            throw new TimeoutException("weak handoff batch timed out");
        return weak;
    }

    private static int CountAlive(WeakReference[] refs)
    {
        int alive = 0;
        for (int i = 0; i < refs.Length; i++)
            if (refs[i].IsAlive) alive++;
        return alive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PumpPoolItems(int count)
    {
        using var done = new CountdownEvent(count);
        for (int i = 0; i < count; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static ev =>
            {
                ((CountdownEvent)ev!).Signal();
            }, done, preferLocal: false);
        }
        if (!done.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("pump timed out");
    }

    private static long RunExternalProducerBursts()
    {
        const int rounds = 4;
        const int perRound = 200;
        long total = 0;
        for (int r = 0; r < rounds; r++)
        {
            var sum = new long[1];
            using var done = new CountdownEvent(perRound * 3);
            var producer = new Thread(() =>
            {
                for (int i = 1; i <= perRound; i++)
                {
                    int v = r * perRound + i;
                    ThreadPool.UnsafeQueueUserWorkItem(static state =>
                    {
                        var s = (WorkState)state!;
                        Interlocked.Add(ref s.Sum[0], s.Value);
                        s.Done.Signal();
                    }, new WorkState { Value = v, Sum = sum, Done = done }, preferLocal: false);

                    ThreadPool.UnsafeQueueUserWorkItem(_ =>
                    {
                        Interlocked.Add(ref sum[0], v * 2L);
                        done.Signal();
                    }, null);

                    _ = Task.Run(() =>
                    {
                        Interlocked.Add(ref sum[0], v * 3L);
                        done.Signal();
                    });
                }
            });
            producer.IsBackground = true;
            producer.Start();
            producer.Join();
            if (!done.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("producer burst timed out");
            total += sum[0];
        }
        return total;
    }

    private static bool CheckFlowPropagation()
    {
        s_flowTag.Value = "outer-flow";
        string? seenFlow = null;
        string? seenNoFlow = null;
        using var done = new CountdownEvent(2);
        var producer = new Thread(() =>
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                seenFlow = s_flowTag.Value;
                done.Signal();
            });
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                seenNoFlow = s_flowTag.Value;
                done.Signal();
            }, null);
        });
        producer.IsBackground = true;
        producer.Start();
        producer.Join();
        if (!done.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("flow check timed out");
        return seenFlow == "outer-flow" && seenNoFlow is null;
    }

    private static async Task<long> RunLoopbackSocketsAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);
        var ep = (IPEndPoint)listener.LocalEndPoint!;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        var acceptTask = listener.AcceptAsync();
        await client.ConnectAsync(ep);
        using var server = await acceptTask;
        server.NoDelay = true;

        long checksum = 0;
        var tx = new byte[64];
        var rx = new byte[64];
        for (int i = 0; i < 40; i++)
        {
            for (int b = 0; b < tx.Length; b++) tx[b] = (byte)((i * 31 + b * 7) & 0xFF);
            int sent = await client.SendAsync(tx, SocketFlags.None);
            int recvd = 0;
            while (recvd < sent)
            {
                int n = await server.ReceiveAsync(rx.AsMemory(recvd, sent - recvd), SocketFlags.None);
                if (n == 0) throw new InvalidOperationException("unexpected EOF");
                recvd += n;
            }
            for (int b = 0; b < recvd; b++) checksum += rx[b];
        }

        // Reuse SocketAsyncEventArgs across send/receive roundtrips to exercise epoll registration updates.
        using var sendArgs = new SocketAsyncEventArgs();
        using var recvArgs = new SocketAsyncEventArgs();
        var saeaBuf = new byte[32];
        var saeaRx = new byte[32];
        sendArgs.SetBuffer(saeaBuf, 0, saeaBuf.Length);
        recvArgs.SetBuffer(saeaRx, 0, saeaRx.Length);
        using var sendDone = new ManualResetEventSlim(false);
        using var recvDone = new ManualResetEventSlim(false);
        sendArgs.Completed += (_, _) => sendDone.Set();
        recvArgs.Completed += (_, _) => recvDone.Set();

        for (int i = 0; i < 30; i++)
        {
            for (int b = 0; b < saeaBuf.Length; b++) saeaBuf[b] = (byte)((i * 13 + b * 5 + 3) & 0xFF);
            int recvd = 0;
            while (recvd < saeaBuf.Length)
            {
                recvDone.Reset();
                recvArgs.SetBuffer(recvd, saeaRx.Length - recvd);
                bool recvPending = server.ReceiveAsync(recvArgs);
                if (recvd == 0)
                {
                    sendDone.Reset();
                    sendArgs.SetBuffer(0, saeaBuf.Length);
                    bool sendPending = client.SendAsync(sendArgs);
                    if (sendPending && !sendDone.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("saea send timed out");
                    if (sendArgs.SocketError != SocketError.Success)
                        throw new InvalidOperationException($"saea send error {sendArgs.SocketError}");
                }
                if (recvPending && !recvDone.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("saea recv timed out");
                if (recvArgs.SocketError != SocketError.Success || recvArgs.BytesTransferred == 0)
                    throw new InvalidOperationException($"saea recv error {recvArgs.SocketError}/{recvArgs.BytesTransferred}");
                recvd += recvArgs.BytesTransferred;
            }
            for (int b = 0; b < recvd; b++) checksum += saeaRx[b];
        }
        return checksum;
    }

    private static bool RunHandoffNoStrand()
    {
        for (int r = 0; r < 16; r++)
        {
            using var gate = new ManualResetEventSlim(false);
            using var done = new CountdownEvent(2);
            bool ok = true;
            var producer = new Thread(() =>
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    if (!gate.Wait(5000)) Volatile.Write(ref ok, false);
                    done.Signal();
                }, null);
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    gate.Set();
                    done.Signal();
                }, null);
            });
            producer.IsBackground = true;
            producer.Start();
            producer.Join();
            if (!done.Wait(TimeSpan.FromSeconds(10)) || !Volatile.Read(ref ok))
                return false;
        }
        return true;
    }

    public static void Main()
    {
        long before = ThreadPool.CompletedWorkItemCount;
        long burstSum = RunExternalProducerBursts();
        long after = ThreadPool.CompletedWorkItemCount;
        bool completedIncreased = after >= before + 2400;

        bool flowOk = CheckFlowPropagation();
        bool handoffNoStrand = RunHandoffNoStrand();
        long sockSum = RunLoopbackSocketsAsync().GetAwaiter().GetResult();

        const int weakCount = 64;
        var weak = RunWeakHandoffBatch(weakCount);
        PumpPoolItems(16);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        // Counted across a batch because conservative stack scanning can retain a stale word.
        bool weakReleased = CountAlive(weak) <= weakCount / 4;

        Console.WriteLine($"burst={burstSum} completedOk={completedIncreased} flow={flowOk} handoffNoStrand={handoffNoStrand} sock={sockSum} weakReleased={weakReleased}");
    }
}
