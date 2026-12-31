// .NET 11 Runtime Async (runtime-async=on) matrix covering Task, Task<T>, ValueTask, ValueTask<T>,
// try/finally, catch ... when, IAsyncEnumerable<T>, and awaiting a custom awaitable deterministically.
#:property Features=runtime-async=on
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

static class ManualPump
{
    private static readonly Queue<Action> s_queue = new();
    public static void Post(Action a) => s_queue.Enqueue(a);
    public static void Drain()
    {
        while (s_queue.Count > 0)
            s_queue.Dequeue()();
    }
}

public readonly struct DelayedInt(int value)
{
    public DelayedAwaiter GetAwaiter() => new(value);
}

public struct DelayedAwaiter(int value) : INotifyCompletion
{
    public bool IsCompleted => false;
    public void OnCompleted(Action continuation) => ManualPump.Post(continuation);
    public int GetResult() => value;
}

static class Program
{
    static async Task PlainTask(int x)
    {
        int v = await new DelayedInt(x);
        Console.WriteLine($"task={v}");
    }

    static async Task<int> IntTask(int a, int b)
    {
        int x = await new DelayedInt(a);
        int y = await Task.FromResult(b);
        return x + y;
    }

    static async ValueTask PlainValueTask(int x)
    {
        int v = await new DelayedInt(x);
        Console.WriteLine($"vt={v}");
    }

    static async ValueTask<int> IntValueTask(int x)
    {
        int v = await new DelayedInt(x);
        return v * 3;
    }

    static async Task<string> TryCatchWhen(int code)
    {
        bool exited = false;
        try
        {
            int v = await new DelayedInt(code);
            if (v > 0) throw new InvalidOperationException($"err:{v}");
            return "ok";
        }
        catch (InvalidOperationException ex) when (ex.Message == "err:2")
        {
            return "matched:" + ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            return "other:" + ex.Message;
        }
        finally
        {
            exited = true;
            Console.WriteLine($"finally:{code}={exited}");
        }
    }

    static async IAsyncEnumerable<int> Stream(int count)
    {
        for (int i = 1; i <= count; i++)
        {
            int v = await new DelayedInt(i * 10);
            yield return v;
        }
    }

    static async Task RunAll()
    {
        await PlainTask(11);
        Console.WriteLine($"intTask={await IntTask(20, 22)}");
        await PlainValueTask(13);
        Console.WriteLine($"intVt={await IntValueTask(7)}");
        Console.WriteLine(await TryCatchWhen(0));
        Console.WriteLine(await TryCatchWhen(2));
        Console.WriteLine(await TryCatchWhen(9));
        var items = new List<int>();
        await foreach (var item in Stream(3))
            items.Add(item);
        Console.WriteLine($"stream={string.Join(",", items)}");
    }

    static void Main()
    {
        var t = RunAll();
        ManualPump.Drain();
        t.GetAwaiter().GetResult();
    }
}
