// A monitor entry found behind others in its chain moves to the front, while other threads walk the same chains without the lock.
// A thousand locked objects fill every chain of the table several deep; threads then lock them in different orders, check
// ownership (a lookup that must never miss an entry being moved) and pulse waiters parked on entries deep in their chains.
using System;
using System.Threading;

static class Program
{
    const int Objects = 1024, Threads = 4, Rounds = 40;
    static readonly object[] s_locks = new object[Objects];
    static readonly int[] s_counts = new int[Objects];
    static int s_ownershipErrors;

    static void Main()
    {
        for (int i = 0; i < Objects; i++) s_locks[i] = new object();
        for (int i = 0; i < Objects; i++) lock (s_locks[i]) s_counts[i]++;

        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int seed = t;
            threads[t] = new Thread(() => Work(seed));
        }
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();

        long total = 0; bool even = true;
        for (int i = 0; i < Objects; i++) { total += s_counts[i]; even &= s_counts[i] == 1 + Threads * Rounds; }
        Console.WriteLine($"total {total}, every object {1 + Threads * Rounds} times: {even}, ownership errors {s_ownershipErrors}");

        // A collection while the chains are reordered: entries of dead objects become tombstones, live ones stay findable.
        for (int i = 0; i < Objects; i += 2) s_locks[i] = null!;
        GC.Collect();
        int found = 0;
        for (int i = 1; i < Objects; i += 2) { lock (s_locks[i]) if (Monitor.IsEntered(s_locks[i])) found++; }
        Console.WriteLine($"after collection: {found} of {Objects / 2} still entered under lock");
        for (int i = 0; i < Objects; i += 2) s_locks[i] = new object();

        // Wait and pulse on entries deep in their chains, while another thread keeps moving entries to the front. The waiter checks
        // `handed` under the same lock the pulse is sent under, so no pulse is lost however far ahead the main thread runs.
        int handed = 0;
        var waiter = new Thread(() =>
        {
            for (int k = 0; k < 50; k++)
            {
                var o = s_locks[(k * 37) % Objects];
                lock (o) { while (Volatile.Read(ref handed) == k) Monitor.Wait(o); }
            }
        });
        var noise = new Thread(() => { for (int r = 0; r < 20; r++) for (int i = Objects - 1; i >= 0; i--) lock (s_locks[i]) { } });
        waiter.Start(); noise.Start();
        for (int k = 0; k < 50; k++)
        {
            var o = s_locks[(k * 37) % Objects];
            lock (o) { Volatile.Write(ref handed, k + 1); Monitor.PulseAll(o); }
        }
        waiter.Join(); noise.Join();
        Console.WriteLine($"hand-offs {handed}");
    }

    static void Work(int seed)
    {
        var rng = new Random(seed * 7919 + 1);
        var order = new int[Objects];
        for (int round = 0; round < Rounds; round++)
        {
            for (int i = 0; i < Objects; i++) order[i] = i;
            for (int i = Objects - 1; i > 0; i--) { int j = rng.Next(i + 1); (order[i], order[j]) = (order[j], order[i]); }
            foreach (int i in order)
            {
                var o = s_locks[i];
                lock (o)
                {
                    if (!Monitor.IsEntered(o)) Interlocked.Increment(ref s_ownershipErrors);
                    lock (o) s_counts[i]++;
                    if (!Monitor.IsEntered(o)) Interlocked.Increment(ref s_ownershipErrors);
                }
                if (Monitor.IsEntered(o)) Interlocked.Increment(ref s_ownershipErrors);
            }
        }
    }
}
