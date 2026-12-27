using System;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async Task Main()
    {
        // CreationOptions must stay None for pending WaitAsync / WhenAny / WhenAll tasks.
        using (var cts = new CancellationTokenSource())
        {
            var never = new TaskCompletionSource<int>();
            var waitToken = never.Task.WaitAsync(cts.Token);
            var waitTimeout = never.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var whenAny = Task.WhenAny(never.Task, Task.Delay(TimeSpan.FromSeconds(10), cts.Token));
            var whenAll = Task.WhenAll(never.Task);
            Console.WriteLine($"opts={waitToken.CreationOptions},{waitTimeout.CreationOptions},{whenAny.CreationOptions},{whenAll.CreationOptions}");
            cts.Cancel();
            never.TrySetResult(0);
        }

        // WaitAsync(ct) must not inline continuations of a RunContinuationsAsynchronously task.
        {
            using var cts = new CancellationTokenSource();
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waited = tcs.Task.WaitAsync(cts.Token);
            int setterThread = Environment.CurrentManagedThreadId;
            int contThread = -1;
            using var done = new ManualResetEventSlim();
            waited.ContinueWith(_ =>
            {
                contThread = Environment.CurrentManagedThreadId;
                done.Set();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            tcs.SetResult(42);
            done.Wait();
            Console.WriteLine($"waitAsyncAsyncInlined={contThread == setterThread}");
        }

        // WhenAny must propagate async continuation dispatch from a RunContinuationsAsynchronously task.
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delay = Task.Delay(Timeout.Infinite);
            var any = Task.WhenAny(tcs.Task, delay);
            int setterThread = Environment.CurrentManagedThreadId;
            int contThread = -1;
            using var done = new ManualResetEventSlim();
            any.ContinueWith(_ =>
            {
                contThread = Environment.CurrentManagedThreadId;
                done.Set();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            tcs.SetResult(7);
            done.Wait();
            Console.WriteLine($"whenAnyAsyncInlined={contThread == setterThread}");
        }

        // Finite timeout WaitAsync must still complete with TimeoutException and cancel cleanly.
        {
            var never = new TaskCompletionSource<int>();
            try
            {
                await never.Task.WaitAsync(TimeSpan.FromMilliseconds(20));
                Console.WriteLine("timeout=missing");
            }
            catch (TimeoutException)
            {
                Console.WriteLine("timeout=ok");
            }
            never.TrySetResult(0);
        }

        // Contended SemaphoreSlim.WaitAsync(CancellationToken) must not lose a permit and deadlock.
        {
            using var cts = new CancellationTokenSource();
            using var sem = new SemaphoreSlim(1, 1);
            for (int iter = 0; iter < 50; iter++)
            {
                var tasks = new Task[8];
                for (int i = 0; i < tasks.Length; i++)
                {
                    tasks[i] = Task.Run(async () =>
                    {
                        for (int j = 0; j < 20; j++)
                        {
                            await sem.WaitAsync(cts.Token);
                            try { await Task.Yield(); }
                            finally { sem.Release(); }
                        }
                    });
                }
                await Task.WhenAll(tasks);
            }
            Console.WriteLine("sem=OK");
        }
    }
}
