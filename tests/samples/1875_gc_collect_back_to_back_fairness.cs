// Back-to-back GC.Collect() calls on two threads must not starve thread start/attach/detach
// or slow-path allocations on other threads (#616).
using System;
using System.Threading;

static class Program
{
    static long s_sink;

    static void Main()
    {
        int stop = 0;
        int ready = 0;
        long collections = 0;
        long allocRounds = 0;

        var collectors = new Thread[2];
        for (int c = 0; c < collectors.Length; c++)
        {
            collectors[c] = new Thread(() =>
            {
                Interlocked.Increment(ref ready);
                while (Volatile.Read(ref stop) == 0)
                {
                    GC.Collect();
                    Interlocked.Increment(ref collections);
                }
            });
            collectors[c].Start();
        }

        var allocator = new Thread(() =>
        {
            long local = 0;
            Interlocked.Increment(ref ready);
            while (Volatile.Read(ref stop) == 0)
            {
                for (int i = 0; i < 128; i++)
                {
                    var small = new byte[48];
                    small[0] = (byte)i;
                    local += small[0];
                }
                var large = new byte[4096];
                large[0] = 1;
                local += large[0];
                Interlocked.Increment(ref allocRounds);
            }
            Volatile.Write(ref s_sink, local);
        });
        allocator.Start();

        while (Volatile.Read(ref ready) < 3)
            Thread.Yield();

        var gate = new object();
        long sum = 0;
        for (int round = 0; round < 150; round++)
        {
            var workers = new Thread[4];
            for (int w = 0; w < workers.Length; w++)
            {
                int n = round * 4 + w;
                workers[w] = new Thread(() =>
                {
                    long local = 0;
                    for (int i = 0; i < 128; i++)
                    {
                        var small = new byte[48];
                        small[0] = (byte)((n + i) & 0xff);
                        local += small[0];
                    }
                    var large = new byte[4096];
                    large[0] = (byte)(n & 0xff);
                    local += large[0];
                    lock (gate) sum += local;
                });
                workers[w].Start();
            }
            foreach (var w in workers) w.Join();
        }

        while (Volatile.Read(ref collections) == 0 || Volatile.Read(ref allocRounds) == 0)
            Thread.Yield();

        Volatile.Write(ref stop, 1);
        foreach (var c in collectors) c.Join();
        allocator.Join();

        Console.WriteLine($"sum {sum}");
        Console.WriteLine($"collected: {Volatile.Read(ref collections) > 0}");
        Console.WriteLine($"allocated: {Volatile.Read(ref allocRounds) > 0}");
    }
}
