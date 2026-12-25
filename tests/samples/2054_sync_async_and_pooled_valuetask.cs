using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

#pragma warning disable CS1998

internal sealed class SyncCompleteSource : IValueTaskSource<int>
{
    private bool _done;
    private readonly int _value;
    public SyncCompleteSource(int value) => _value = value;
    public int GetResult(short token) => _value;
    public ValueTaskSourceStatus GetStatus(short token) => _done ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _done = true;
        continuation(state);
    }
}

internal sealed class DummyAsyncDisposable : IAsyncDisposable
{
    public int Disposed;
    public ValueTask DisposeAsync()
    {
        Disposed++;
        return ValueTask.CompletedTask;
    }
}

internal static class Program
{
    private static readonly AsyncLocal<string?> s_local = new();

    private static async Task SyncVoidAsync(int[] box)
    {
        box[0] += 10;
    }

    private static async Task<int> SyncIntAsync(int x) => x;
    private static async Task<bool> SyncBoolAsync(bool b) => b;
    private static async Task<string> SyncStringAsync(string s) => s + "!";

    private static async ValueTask SyncValueVoidAsync(int[] box)
    {
        box[0] += 5;
    }

    private static async ValueTask<int> SyncValueIntAsync(int x) => x * 3;
    private static async ValueTask<string> SyncValueStringAsync(string s) => "vt:" + s;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> SyncPooledValueIntAsync(int x) => x + 7;

    private static async Task ThrowTaskAsync(bool cancel)
    {
        if (cancel) throw new OperationCanceledException("cancel-task");
        throw new InvalidOperationException("boom-task");
    }

    private static async Task<int> ThrowTaskIntAsync(bool cancel)
    {
        if (cancel) throw new OperationCanceledException("cancel-tint");
        throw new InvalidOperationException("boom-tint");
    }

    private static async ValueTask ThrowValueTaskAsync(bool cancel)
    {
        if (cancel) throw new OperationCanceledException("cancel-vt");
        throw new InvalidOperationException("boom-vt");
    }

    private static async ValueTask<int> ThrowValueTaskIntAsync(bool cancel)
    {
        if (cancel) throw new OperationCanceledException("cancel-vtint");
        throw new InvalidOperationException("boom-vtint");
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ThrowPooledValueTaskIntAsync(bool cancel)
    {
        if (cancel) throw new OperationCanceledException("cancel-pvt");
        throw new InvalidOperationException("boom-pvt");
    }

    private static async Task<int> FinallyOverridesReturnAsync(int[] log)
    {
        try
        {
            log[0] = 1;
            return 42;
        }
        finally
        {
            log[1] = 2;
            throw new InvalidOperationException("from-finally");
        }
    }

    private static async Task MutateAsyncLocalAsync(string inner, string[] seen)
    {
        s_local.Value = inner;
        seen[0] = s_local.Value ?? "";
    }

    private static async Task<int> OuterAwaitFreeWithNestedAwaitAsync(Task<int> pending, int[] holder)
    {
        async Task<int> Inner()
        {
            return await pending + 1;
        }
        holder[0] = Inner().GetAwaiter().GetResult();
        return 99;
    }

    private static async Task<int> UsesAwaitUsingAsync()
    {
        await using var d = new DummyAsyncDisposable();
        await using (var d2 = new DummyAsyncDisposable())
        {
            return d.Disposed + d2.Disposed;
        }
    }

    private static async Task<int> UsesAwaitForeachAsync()
    {
        static async IAsyncEnumerable<int> Gen()
        {
            await Task.Yield();
            yield return 4;
            yield return 6;
        }
        int sum = 0;
        await foreach (var x in Gen())
            sum += x;
        return sum;
    }

    private static async ValueTask<int> AwaitSyncValueTaskAsync(int x)
    {
        int a = await Task.FromResult(x);
        return a + 100;
    }

    private static async ValueTask<int> AwaitPendingValueTaskAsync(Task<int> pending)
    {
        int a = await pending;
        return a + 200;
    }

    private static async ValueTask<int> AwaitInlineResumeValueTaskAsync(int v)
    {
        int a = await new ValueTask<int>(new SyncCompleteSource(v), 0);
        return a + 1;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> AwaitInlineResumePooledValueTaskAsync(int v)
    {
        int a = await new ValueTask<int>(new SyncCompleteSource(v), 0);
        return a + 2;
    }

    private static string StatusOf(Task t) =>
        $"{t.IsCompletedSuccessfully}/{t.IsCanceled}/{t.IsFaulted}/{(t.Exception?.InnerException?.Message ?? "-")}";

    private static string StatusOfVt(ValueTask vt)
    {
        if (vt.IsCompletedSuccessfully) return "True/False/False/-";
        return StatusOf(vt.AsTask());
    }

    private static string StatusOfVtInt(ValueTask<int> vt)
    {
        if (vt.IsCompletedSuccessfully) return $"ok={vt.Result}";
        return StatusOf(vt.AsTask());
    }

    public static void Main()
    {
        var box = new int[1];
        var tVoid = SyncVoidAsync(box);
        var vtVoid = SyncValueVoidAsync(box);
        var tCached1 = SyncIntAsync(3);
        var tCached2 = SyncIntAsync(3);
        var tUncached = SyncIntAsync(1234);
        var tTrue = SyncBoolAsync(true);
        var tFalse = SyncBoolAsync(false);
        var tStr = SyncStringAsync("hi");
        var vtInt = SyncValueIntAsync(11);
        var vtStr = SyncValueStringAsync("ok");
        var pvtInt = SyncPooledValueIntAsync(15);

        Console.WriteLine($"box={box[0]} sameVoid={ReferenceEquals(tVoid, Task.CompletedTask)} sameCached={ReferenceEquals(tCached1, tCached2)} sameBool={ReferenceEquals(tTrue, Task.FromResult(true))}");
        Console.WriteLine($"vals={tCached1.Result},{tUncached.Result},{tTrue.Result},{tFalse.Result},{tStr.Result},{vtInt.Result},{vtStr.Result},{pvtInt.Result},{vtVoid.IsCompletedSuccessfully}");

        Console.WriteLine($"errT={StatusOf(ThrowTaskAsync(false))}|{StatusOf(ThrowTaskAsync(true))}");
        Console.WriteLine($"errTi={StatusOf(ThrowTaskIntAsync(false))}|{StatusOf(ThrowTaskIntAsync(true))}");
        Console.WriteLine($"errVt={StatusOfVt(ThrowValueTaskAsync(false))}|{StatusOfVt(ThrowValueTaskAsync(true))}");
        Console.WriteLine($"errVti={StatusOfVtInt(ThrowValueTaskIntAsync(false))}|{StatusOfVtInt(ThrowValueTaskIntAsync(true))}");
        Console.WriteLine($"errPvti={StatusOfVtInt(ThrowPooledValueTaskIntAsync(false))}|{StatusOfVtInt(ThrowPooledValueTaskIntAsync(true))}");

        var flog = new int[2];
        Console.WriteLine($"fin={StatusOf(FinallyOverridesReturnAsync(flog))}:{flog[0]},{flog[1]}");

        s_local.Value = "outer";
        var seen = new string[1];
        MutateAsyncLocalAsync("inner", seen).GetAwaiter().GetResult();
        Console.WriteLine($"ctx={seen[0]},{s_local.Value}");

        var tcs1 = new TaskCompletionSource<int>();
        tcs1.SetResult(7);
        var holder = new int[1];
        var outerT = OuterAwaitFreeWithNestedAwaitAsync(tcs1.Task, holder);
        Console.WriteLine($"nested={outerT.Result},{holder[0]}");

        Console.WriteLine($"awaitUsing={UsesAwaitUsingAsync().GetAwaiter().GetResult()}");
        Console.WriteLine($"awaitForeach={UsesAwaitForeachAsync().GetAwaiter().GetResult()}");

        var vtSync = AwaitSyncValueTaskAsync(5);
        Console.WriteLine($"vtSync={vtSync.IsCompletedSuccessfully},{vtSync.Result}");

        var tcs3 = new TaskCompletionSource<int>();
        var vtPend = AwaitPendingValueTaskAsync(tcs3.Task);
        bool beforeDone = vtPend.IsCompleted;
        tcs3.SetResult(9);
        Console.WriteLine($"vtPend={beforeDone},{vtPend.Result}");

        var rawTask = Task.FromResult(5555);
        var wrapped = new ValueTask<int>(rawTask);
        Console.WriteLine($"vtId={ReferenceEquals(wrapped.AsTask(), rawTask)}");

        // A ValueTask<T> coroutine that completes without suspending unwraps inline; one that suspends and completes
        // synchronously inside OnCompleted stays task/source-backed (matching .NET).
        var vtSyncEq = vtSync.Equals(new ValueTask<int>(105));
        var vtInline = AwaitInlineResumeValueTaskAsync(41);
        var vtInlineEq = vtInline.Equals(new ValueTask<int>(42));
        var vtInlineSameTask = ReferenceEquals(vtInline.AsTask(), vtInline.AsTask());
        var pvtInline = AwaitInlineResumePooledValueTaskAsync(40);
        var pvtInlineEq = pvtInline.Equals(new ValueTask<int>(42));
        Console.WriteLine($"vtSusp={vtSyncEq},{vtInline.IsCompletedSuccessfully},{vtInlineEq},{vtInlineSameTask},{vtInline.Result},{pvtInline.IsCompletedSuccessfully},{pvtInlineEq},{pvtInline.Result}");
    }
}
#pragma warning restore CS1998
