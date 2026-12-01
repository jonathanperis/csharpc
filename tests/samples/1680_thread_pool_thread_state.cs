// #556: Thread.IsThreadPoolThread was the constant false. .NET reports true on every thread-pool thread (Task.Run,
// QueueUserWorkItem, Parallel.For bodies, timer callbacks, continuations after await), false on the main thread and on
// `new Thread` threads, and reads the flag of the Thread object it is asked on. Pool threads are also background and
// named ".NET TP Worker", and what a work item changes on its thread (Name, IsBackground, Priority) is undone after it.
// Thread.Name can be set more than once; a finished thread's state throws.
using System;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static string Describe(Thread t) => $"pool={t.IsThreadPoolThread} background={t.IsBackground} name={t.Name ?? "<null>"}";

    static void Try(string label, Func<object> read)
    {
        try { Console.WriteLine($"{label}: {read() ?? "<null>"}"); }
        catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}"); }
    }

    static async Task<string> AfterDelay()
    {
        await Task.Delay(10);
        return Describe(Thread.CurrentThread);
    }

    static void Main()
    {
        // Main blocks instead of awaiting, so it stays on the main thread.
        Thread mainThread = Thread.CurrentThread;
        Console.WriteLine("main: " + Describe(mainThread));
        Console.WriteLine("Task.Run: " + Task.Run(() => Describe(Thread.CurrentThread)).Result);
        Console.WriteLine("main thread seen from the pool: " + Task.Run(() => Describe(mainThread)).Result);

        var done = new ManualResetEventSlim();
        string queued = "";
        ThreadPool.QueueUserWorkItem(_ => { queued = Describe(Thread.CurrentThread); done.Set(); });
        done.Wait();
        Console.WriteLine("QueueUserWorkItem: " + queued);

        int notPool = 0;
        Parallel.For(0, 64, i =>
        {
            var t = Thread.CurrentThread;
            if (!t.IsThreadPoolThread && t != mainThread) Interlocked.Increment(ref notPool);
        });
        Console.WriteLine($"Parallel.For bodies on neither the pool nor the calling thread: {notPool}");

        var fired = new ManualResetEventSlim();
        string timer = "";
        using (new Timer(_ => { timer = Describe(Thread.CurrentThread); fired.Set(); }, null, 5, Timeout.Infinite))
            fired.Wait();
        Console.WriteLine("Timer: " + timer);

        Console.WriteLine("after await Task.Delay: " + AfterDelay().Result);

        var worker = new Thread(() => Console.WriteLine("new Thread, running: " + Describe(Thread.CurrentThread)));
        Console.WriteLine("new Thread, unstarted: " + Describe(worker));
        worker.Start();
        worker.Join();

        // Another thread's object: its flag, not the caller's.
        Thread poolThread = Task.Run(() => Thread.CurrentThread).Result;
        Console.WriteLine("pool thread seen from main: " + Describe(poolThread));
        var other = new Thread(() => Console.WriteLine("seen from a new thread: " + Describe(poolThread) + " / " + Describe(mainThread)));
        other.Start();
        other.Join();

        // A work item's changes to its pool thread are undone once it finishes.
        Thread changed = null;
        string inside = Task.Run(() =>
        {
            changed = Thread.CurrentThread;
            changed.Name = "renamed";
            changed.IsBackground = false;
            changed.Priority = ThreadPriority.Lowest;
            return $"{changed.Name} {changed.IsBackground} {changed.Priority}";
        }).Result;
        Console.WriteLine("changed inside the work item: " + inside);
        for (int i = 0; i < 500 && (changed.Name != ".NET TP Worker" || !changed.IsBackground || changed.Priority != ThreadPriority.Normal); i++)
            Thread.Sleep(10);
        Console.WriteLine($"after the work item: {Describe(changed)} priority={changed.Priority}");

        var named = new Thread(() => { });
        named.Name = "first";
        named.Name = "second";
        Console.WriteLine("renamed: " + named.Name);
        named.Name = null;
        Console.WriteLine("cleared: " + (named.Name ?? "<null>"));

        // A finished thread.
        Try("finished IsThreadPoolThread", () => worker.IsThreadPoolThread);
        Try("finished Name", () => worker.Name);
        Try("finished IsAlive", () => worker.IsAlive);
        Try("finished IsBackground", () => worker.IsBackground);
        Try("finished IsBackground set", () => { worker.IsBackground = true; return "set"; });
        Console.WriteLine($"ThreadCount > 0: {ThreadPool.ThreadCount > 0}");
    }
}
