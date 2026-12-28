using System;
using System.Threading;
using System.Threading.Tasks;

public static class Program
{
    public static async Task Main()
    {
        // F-09: Task.Delay(ms, token) against a long-lived CTS must release completed delay tasks.
        using (var cts = new CancellationTokenSource())
        {
            int completed = 0;
            for (int i = 0; i < 200; i++)
            {
                await Task.Delay(1, cts.Token);
                completed++;
            }
            cts.Cancel();
            bool cancelled = false;
            try { await Task.Delay(5000, cts.Token); }
            catch (TaskCanceledException) { cancelled = true; }
            Console.WriteLine($"delay_done={completed} delay_cancelled={cancelled}");
        }

        // F-09: linked CTS dispose race smoke test.
        int linkedOk = 0;
        using (var root = new CancellationTokenSource())
        {
            var tasks = new Task[4];
            for (int t = 0; t < tasks.Length; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < 50; i++)
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(root.Token);
                        if (linked.IsCancellationRequested) throw new InvalidOperationException("unexpected cancel");
                    }
                });
            }
            await Task.WhenAll(tasks);
            linkedOk = tasks.Length;
            root.Cancel();
        }
        Console.WriteLine($"linked_ok={linkedOk}");

        // F-10: Task.WhenAny must detach losing continuations from long-lived tasks.
        var never = new TaskCompletionSource<int>();
        int asyncWins = 0;
        for (int i = 0; i < 100; i++)
        {
            var shortDelay = Task.Delay(1);
            var winner = await Task.WhenAny(never.Task, shortDelay);
            if (ReferenceEquals(winner, shortDelay)) asyncWins++;
        }
        int fastWins = 0;
        var doneTask = Task.FromResult(7);
        for (int i = 0; i < 50; i++)
        {
            var winner = await Task.WhenAny(never.Task, doneTask);
            if (ReferenceEquals(winner, doneTask)) fastWins++;
        }
        never.SetResult(99);
        Console.WriteLine($"whenany_async_wins={asyncWins} whenany_fast_wins={fastWins} never={await never.Task}");
    }
}
