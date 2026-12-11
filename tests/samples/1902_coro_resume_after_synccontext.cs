using System;
using System.Threading;
using System.Threading.Tasks;

// Regression for #734: SynchronizationContext.SetSynchronizationContext lowers its
// P/Invoke declaration of csrt_coro_resume before the first coroutine (an upstream
// runtime-async method, SemaphoreSlim.WaitUntilCountOrTimeoutAsync) is discovered
// deeper in the lowering worklist, which previously caused EnsureCoroutineSupport()
// to emit csrt_coro_resume.N and leave async.c's weak abort() stub active.
class Program
{
    static void Main()
    {
        SynchronizationContext.SetSynchronizationContext(null);
        Console.WriteLine(Chain<int>.D1());

        var ctx = new InlineSyncContext();
        Console.WriteLine(Chain<string>.D1WithContext(ctx));
        Console.WriteLine(ctx.Posted);
    }
}

sealed class InlineSyncContext : SynchronizationContext
{
    public int Posted;
    public override void Post(SendOrPostCallback d, object? state)
    {
        Posted++;
        d(state);
    }
}

static class Chain<T>
{
    public static bool D1() => D2();
    static bool D2() => D3();
    static bool D3() => D4();
    static bool D4() => D5();
    static bool D5() => D6();
    static bool D6() => D7();
    static bool D7() => D8();

    static bool D8()
    {
        using var sem = new SemaphoreSlim(0, 1);
        Task<bool> wait = sem.WaitAsync(5000);
        sem.Release();
        return wait.GetAwaiter().GetResult();
    }

    public static int D1WithContext(SynchronizationContext ctx) => D2WithContext(ctx);
    static int D2WithContext(SynchronizationContext ctx) => D3WithContext(ctx);
    static int D3WithContext(SynchronizationContext ctx) => D4WithContext(ctx);
    static int D4WithContext(SynchronizationContext ctx) => D5WithContext(ctx);
    static int D5WithContext(SynchronizationContext ctx) => D6WithContext(ctx);
    static int D6WithContext(SynchronizationContext ctx) => D7WithContext(ctx);
    static int D7WithContext(SynchronizationContext ctx) => D8WithContext(ctx);

    static int D8WithContext(SynchronizationContext ctx)
    {
        var tcs = new TaskCompletionSource<int>();
        SynchronizationContext.SetSynchronizationContext(ctx);
        Task<int> task = AwaitOnContext(tcs.Task);
        // Clear current context before completing so both .NET and csharpc must Post to ctx.
        SynchronizationContext.SetSynchronizationContext(null);
        tcs.SetResult(41);
        return task.GetAwaiter().GetResult();
    }

    static async Task<int> AwaitOnContext(Task<int> pending)
    {
        int x = await pending;
        return x + 1;
    }
}
