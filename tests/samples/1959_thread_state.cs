// Thread.ThreadState: Unstarted, Background, Running, WaitSleepJoin, and Stopped transitions.
using System;
using System.Threading;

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
    }
}
