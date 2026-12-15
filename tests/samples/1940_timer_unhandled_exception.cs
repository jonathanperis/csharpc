// Regression sample for unhandled exceptions thrown from a delayed System.Threading.Timer callback:
// the pool thread reports the callback's own exception directly (not wrapped in AggregateException).
using System;
using System.Threading;

static class Program
{
    static void Main()
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            var ex = (Exception)e.ExceptionObject;
            Console.WriteLine($"unhandled: sender={(sender == null ? "null" : "set")} type={ex.GetType().Name} msg={ex.Message} terminating={e.IsTerminating}");
        };

        using var timer = new Timer(_ => throw new InvalidOperationException("delayed-timer-boom"), null, 20, Timeout.Infinite);
        Thread.Sleep(5000);
        Console.WriteLine("unexpected-return");
    }
}
