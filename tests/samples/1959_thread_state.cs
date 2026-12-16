// Thread.ThreadState: Unstarted, Background, Running, WaitSleepJoin (events, Task.Wait, pool worker), and Stopped transitions.
using System;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    static void WaitUntilWaiting(Thread thread)
    {
        while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0)
            Thread.Yield();
    }

    static void Main()
    {
        Console.WriteLine($"current: {Thread.CurrentThread.ThreadState}");

        using ManualResetEvent fgStarted = new(false);
        using ManualResetEvent fgRelease = new(false);
        Thread fg = new(() =>
        {
            fgStarted.Set();
            fgRelease.WaitOne();
        });
        Console.WriteLine($"fg unstarted: {fg.ThreadState}");
        fg.IsBackground = true;
        Console.WriteLine($"fg unstarted bg: {fg.ThreadState}");
        fg.IsBackground = false;
        Console.WriteLine($"fg unstarted fg again: {fg.ThreadState}");

        fg.Start();
        fgStarted.WaitOne();
        WaitUntilWaiting(fg);
        Console.WriteLine($"fg waiting: {fg.ThreadState}");
        fgRelease.Set();
        fg.Join();
        Console.WriteLine($"fg stopped: {fg.ThreadState}");

        using ManualResetEvent bgStarted = new(false);
        using ManualResetEvent bgRelease = new(false);
        Thread bg = new(() =>
        {
            bgStarted.Set();
            bgRelease.WaitOne();
        });
        bg.IsBackground = true;
        Console.WriteLine($"bg unstarted: {bg.ThreadState}");
        bg.Start();
        bgStarted.WaitOne();
        WaitUntilWaiting(bg);
        Console.WriteLine($"bg waiting: {bg.ThreadState}");
        bgRelease.Set();
        bg.Join();
        Console.WriteLine($"bg stopped: {bg.ThreadState}");

        var tcs = new TaskCompletionSource();
        using ManualResetEvent twStarted = new(false);
        Thread tw = new(() =>
        {
            twStarted.Set();
            tcs.Task.Wait();
        });
        tw.Start();
        twStarted.WaitOne();
        WaitUntilWaiting(tw);
        Console.WriteLine($"task wait: {tw.ThreadState}");
        tcs.SetResult();
        tw.Join();
        Console.WriteLine($"task wait stopped: {tw.ThreadState}");

        using ManualResetEvent poolStarted = new(false);
        using ManualResetEvent poolRelease = new(false);
        Thread poolThread = null;
        Task poolTask = Task.Run(() =>
        {
            poolThread = Thread.CurrentThread;
            poolStarted.Set();
            poolRelease.WaitOne();
        });
        poolStarted.WaitOne();
        WaitUntilWaiting(poolThread);
        Console.WriteLine($"pool waiting: {poolThread.ThreadState}");
        poolRelease.Set();
        poolTask.Wait();
    }
}
