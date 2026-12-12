using System;
using System.Threading;
using System.Threading.Tasks;

// Exercises ThreadPool preferLocal:true across IThreadPoolWorkItem binary-tree fan-out,
// work stealing while the producing worker blocks in Task.Wait, local-queue overflow (>256),
// ExecutionContext flow preservation, and CompletedWorkItemCount tracking.
sealed class TreeState
{
    public readonly int[] Hits;
    public int Remaining;
    public readonly TaskCompletionSource Done = new();
    public TreeState(int total) { Hits = new int[total]; Remaining = total; }
}

sealed class TreeNode : IThreadPoolWorkItem
{
    private readonly int _depth;
    private readonly int _index;
    private readonly TreeState _state;

    public TreeNode(int depth, int index, TreeState state)
    {
        _depth = depth;
        _index = index;
        _state = state;
    }

    public void Execute()
    {
        if (_depth > 0)
        {
            int left = _index * 2 + 1;
            int right = _index * 2 + 2;
            ThreadPool.UnsafeQueueUserWorkItem(new TreeNode(_depth - 1, left, _state), preferLocal: true);
            ThreadPool.UnsafeQueueUserWorkItem(new TreeNode(_depth - 1, right, _state), preferLocal: true);
        }
        Interlocked.Increment(ref _state.Hits[_index]);
        if (Interlocked.Decrement(ref _state.Remaining) == 0)
            _state.Done.SetResult();
    }
}

class Program
{
    static readonly AsyncLocal<string?> Tag = new();

    static void Main()
    {
        long before = ThreadPool.CompletedWorkItemCount;

        // 1. Binary-tree fan-out via IThreadPoolWorkItem + preferLocal:true (127 nodes).
        const int depth = 6;
        int totalNodes = (1 << (depth + 1)) - 1;
        var tree = new TreeState(totalNodes);
        ThreadPool.UnsafeQueueUserWorkItem(new TreeNode(depth, 0, tree), preferLocal: false);
        tree.Done.Task.Wait();
        int sum = 0;
        foreach (int h in tree.Hits) sum += h;
        Console.WriteLine($"tree:{sum == totalNodes}:{sum}");

        // 2. Producing worker queues preferLocal:true work then blocks in Task.Wait():
        // another worker must steal and complete the child item to unblock the producer.
        var outerDone = new TaskCompletionSource();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var inner = new TaskCompletionSource();
            ThreadPool.UnsafeQueueUserWorkItem(static tcs => tcs.SetResult(), inner, preferLocal: true);
            inner.Task.Wait();
            outerDone.SetResult();
        });
        outerDone.Task.Wait();
        Console.WriteLine("steal-while-blocked:ok");

        // 3. Overflow past a 256-slot local deque from one worker (300 items, both value & ref TState).
        const int overflowCount = 300;
        int overflowSum = 0;
        var overflowDone = new TaskCompletionSource();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            int remaining = overflowCount;
            for (int i = 1; i <= overflowCount; i++)
            {
                int val = i;
                ThreadPool.UnsafeQueueUserWorkItem(v =>
                {
                    Interlocked.Add(ref overflowSum, v);
                    if (Interlocked.Decrement(ref remaining) == 0) overflowDone.SetResult();
                }, val, preferLocal: true);
            }
        });
        overflowDone.Task.Wait();
        int expectedSum = overflowCount * (overflowCount + 1) / 2;
        Console.WriteLine($"overflow:{overflowSum == expectedSum}:{overflowSum}");

        // 4. ExecutionContext flow on QueueUserWorkItem(..., preferLocal:true) vs UnsafeQueueUserWorkItem.
        Tag.Value = "flow-tag";
        var flowTcs = new TaskCompletionSource<string>();
        var unsafeTcs = new TaskCompletionSource<string>();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            ThreadPool.QueueUserWorkItem(static tcs => tcs.SetResult(Tag.Value ?? "null"), flowTcs, preferLocal: true);
            ThreadPool.UnsafeQueueUserWorkItem(static tcs => tcs.SetResult(Tag.Value ?? "null"), unsafeTcs, preferLocal: true);
        });
        Console.WriteLine($"flow:{flowTcs.Task.Result}");
        Console.WriteLine($"unsafe:{unsafeTcs.Task.Result}");

        long after = ThreadPool.CompletedWorkItemCount;
        Console.WriteLine($"completed-grew:{after > before}");
    }
}
