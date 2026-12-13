using System;
using System.Threading;
using System.Threading.Tasks;

// Exercises multi-worker ThreadPool handoffs across the yield-before-park and
// sleep/wake paths: repeated bursty fan-out (global + preferLocal:true) with
// brief quiet gaps so workers exercise both yield polling and condvar parking
// without lost wakeups.
sealed class BatchState
{
    public int Remaining;
    public int Checksum;
    public readonly TaskCompletionSource Done = new();

    public BatchState(int count) => Remaining = count;
}

sealed class BatchItem : IThreadPoolWorkItem
{
    private readonly BatchState _state;
    private readonly int _value;
    private readonly bool _chainLocal;

    public BatchItem(BatchState state, int value, bool chainLocal)
    {
        _state = state;
        _value = value;
        _chainLocal = chainLocal;
    }

    public void Execute()
    {
        if (_chainLocal)
        {
            ThreadPool.UnsafeQueueUserWorkItem(new BatchItem(_state, _value, false), preferLocal: true);
            return;
        }
        Interlocked.Add(ref _state.Checksum, _value);
        if (Interlocked.Decrement(ref _state.Remaining) == 0)
            _state.Done.SetResult();
    }
}

class Program
{
    static void Main()
    {
        // 1. 40 rounds of concurrent 16-way fan-out (half direct global, half chained via preferLocal:true).
        long total = 0;
        for (int round = 0; round < 40; round++)
        {
            const int width = 16;
            var batch = new BatchState(width);
            for (int i = 1; i <= width; i++)
                ThreadPool.UnsafeQueueUserWorkItem(new BatchItem(batch, i, (i & 1) == 0), preferLocal: false);
            batch.Done.Task.Wait();
            total += batch.Checksum;
            if ((round & 7) == 7)
                Thread.Sleep(1); // let workers park so next burst tests wakeups from sleep
        }
        Console.WriteLine($"fanout:{total}");

        // 2. 200 sequential global -> preferLocal -> global handoffs.
        int hops = 0;
        for (int i = 0; i < 200; i++)
        {
            var done = new TaskCompletionSource();
            ThreadPool.UnsafeQueueUserWorkItem(static t =>
            {
                ThreadPool.UnsafeQueueUserWorkItem(static t2 =>
                {
                    ThreadPool.UnsafeQueueUserWorkItem(static t3 => t3.SetResult(), t2, preferLocal: false);
                }, t, preferLocal: true);
            }, done, preferLocal: false);
            done.Task.Wait();
            hops++;
        }
        Console.WriteLine($"hops:{hops}");
    }
}
