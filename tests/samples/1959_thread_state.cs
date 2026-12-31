// Thread.ThreadState: Unstarted, Background, Running, WaitSleepJoin (events, Task.Wait, pool worker), and Stopped transitions.
using System;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    static ThreadState WaitUntilWaiting(Thread thread)
    {
        // Task.Wait (SpinThenBlockingWait -> ManualResetEventSlim.Wait) transiently enters WaitSleepJoin
        // during SpinWait's Sleep(0)/Sleep(1) before blocking in Monitor.Wait; return the observed state
        // directly so a spin wakeup cannot flip back to Running before Console.WriteLine reads it again.
        while (true)
        {
            ThreadState state = thread.ThreadState;
            if ((state & ThreadState.WaitSleepJoin) != 0)
                return state;
            Thread.Yield();
        }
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
        Console.WriteLine($"fg waiting: {WaitUntilWaiting(fg)}");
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
        Console.WriteLine($"bg waiting: {WaitUntilWaiting(bg)}");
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
        Console.WriteLine($"task wait: {WaitUntilWaiting(tw)}");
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
        Console.WriteLine($"pool waiting: {WaitUntilWaiting(poolThread)}");
        poolRelease.Set();
        poolTask.Wait();
    }
}
