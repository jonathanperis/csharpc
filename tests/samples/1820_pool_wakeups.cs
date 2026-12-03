// The thread pool wakes one idle worker at a time, and the woken one wakes the next while work is queued: no queued item may be lost
// or wait for an earlier one to finish.
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

// A burst of items that only finish together: each needs a worker of its own (the pool has at least one per processor).
int parties = Math.Max(2, Environment.ProcessorCount);
int met = 0;
for (int round = 0; round < 200; round++)
{
    using var barrier = new Barrier(parties);
    using var done = new CountdownEvent(parties);
    for (int i = 0; i < parties; i++)
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            if (barrier.SignalAndWait(60_000)) Interlocked.Increment(ref met);
            done.Signal();
        }, null);
    if (!done.Wait(60_000)) Console.WriteLine("lost item in round " + round);
}
Console.WriteLine(met == 200 * parties);

// Items queued one by one to a pool that is falling asleep: after a pause of each length around the workers' polling time.
int ran = 0;
using (var gate = new SemaphoreSlim(0))
    for (int i = 0; i < 3_000; i++)
    {
        ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Increment(ref ran); gate.Release(); }, null);
        if (!gate.Wait(60_000)) { Console.WriteLine("lost item " + i); break; }
        Thread.SpinWait(i % 300 * 20);
    }
Console.WriteLine(ran);

// Several threads queueing at once, each item queueing another from its worker.
long sum = 0;
int remaining = 4 * 2_000 * 2;
using (var all = new ManualResetEventSlim())
{
    var producers = new Thread[4];
    for (int p = 0; p < producers.Length; p++)
    {
        int id = p;
        producers[p] = new Thread(() =>
        {
            for (int i = 0; i < 2_000; i++)
            {
                int value = id * 2_000 + i;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Interlocked.Add(ref sum, value);
                    ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Add(ref sum, -1); if (Interlocked.Decrement(ref remaining) == 0) all.Set(); }, null);
                    if (Interlocked.Decrement(ref remaining) == 0) all.Set();
                });
                if (i % 64 == 0) Thread.Yield();
            }
        });
        producers[p].Start();
    }
    foreach (var t in producers) t.Join();
    Console.WriteLine(all.Wait(60_000));
}
Console.WriteLine(sum);

// A worker that blocks on work it queued: the item behind it runs on another one.
var results = new ConcurrentBag<int>();
await Task.WhenAll(Task.Run(() => Nested(3)), Task.Run(() => Nested(3)));
Console.WriteLine(results.Count);

void Nested(int depth)
{
    results.Add(depth);
    if (depth > 0) Task.Run(() => Nested(depth - 1)).Wait();
}
