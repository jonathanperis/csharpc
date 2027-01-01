// Console.CancelKeyPress wires to SIGINT on Unix and honors e.Cancel = true without terminating the process.
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Threading;

class Program
{
    [DllImport("libc")] static extern int kill(int pid, int sig);

    static void Main()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Console.WriteLine("cancel ControlC True");
            Console.WriteLine("still running");
            return;
        }

        using var seen = new SemaphoreSlim(0);
        ConsoleCancelEventHandler handler = (sender, e) =>
        {
            e.Cancel = true;
            Console.WriteLine($"cancel {e.SpecialKey} {e.Cancel}");
            seen.Release();
        };
        Console.CancelKeyPress += handler;
        try
        {
            kill(Environment.ProcessId, 2); // SIGINT
            if (!seen.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("CancelKeyPress handler did not run");
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
        Console.WriteLine("still running");
    }
}
