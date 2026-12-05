// Threads started, detached by finishing, and joined while other threads collect (#609): on macOS a thread stopped for a
// collection inside pthread_create held libpthread's thread-list lock, which the collector's pthread_kill needs for the
// next thread, and the program hung. Also locks taken around the collections, as 1532_monitor_thin_lock_table does.
using System;
using System.Threading;

static class Program
{
    static void Main()
    {
        int stop = 0;
        long collections = 0;
        var collectors = new Thread[2];
        for (int c = 0; c < collectors.Length; c++)
        {
            collectors[c] = new Thread(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    GC.Collect();
                    Interlocked.Increment(ref collections);
                    Thread.SpinWait(1000);  // collections close together, but not back to back (a starting thread needs the collector's lock too)
                }
            });
            collectors[c].Start();
        }

        var gate = new object();
        long sum = 0;
        for (int round = 0; round < 300; round++)
        {
            var workers = new Thread[4];
            for (int w = 0; w < workers.Length; w++)
            {
                int n = round * 4 + w;
                workers[w] = new Thread(() =>
                {
                    for (int i = 0; i < 50; i++)
                        lock (gate) sum += n % 7 + i;
                    var garbage = new byte[64];
                    garbage[0] = (byte)n;
                });
                workers[w].Start();
            }
            foreach (var w in workers) w.Join();
        }

        Volatile.Write(ref stop, 1);
        foreach (var c in collectors) c.Join();
        Console.WriteLine($"sum {sum}");
        Console.WriteLine($"collected while starting threads: {Interlocked.Read(ref collections) > 0}");
    }
}
