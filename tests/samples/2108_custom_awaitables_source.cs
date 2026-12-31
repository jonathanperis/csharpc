// Source custom awaitables via a deterministic single-threaded continuation pump:
// sync-completed and suspended struct awaiter (INotifyCompletion, verifying struct mutation),
// class awaiter (ICriticalNotifyCompletion.UnsafeOnCompleted), generic awaitable, faulted GetResult
// in try/catch/finally, classic static extension GetAwaiter returning TaskAwaiter, and C# 14/15
// extension-block GetAwaiter returning a custom awaiter.
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

static class Pump
{
    private static readonly Queue<Action> s_queue = new();
    public static void Post(Action a) => s_queue.Enqueue(a);
    public static void Drain()
    {
        while (s_queue.Count > 0)
            s_queue.Dequeue()();
    }
}

public readonly struct StructAwaitable
{
    private readonly int _value;
    private readonly bool _completed;
    public StructAwaitable(int value, bool completed) { _value = value; _completed = completed; }
    public StructAwaiter GetAwaiter() => new(_value, _completed);
}

public struct StructAwaiter : INotifyCompletion
{
    private int _value;
    private readonly bool _completed;
    private int _onCompletedCalls;
    public StructAwaiter(int value, bool completed) { _value = value; _completed = completed; _onCompletedCalls = 0; }
    public bool IsCompleted => _completed;
    public void OnCompleted(Action continuation)
    {
        _onCompletedCalls++;
        _value += 10;
        Pump.Post(continuation);
    }
    public int GetResult() => _value + (_onCompletedCalls * 100);
}

public sealed class ClassAwaitable<T>
{
    private readonly T _value;
    private readonly Exception? _error;
    private readonly bool _completed;
    public ClassAwaitable(T value, bool completed, Exception? error = null)
    {
        _value = value;
        _completed = completed;
        _error = error;
    }
    public ClassAwaiter<T> GetAwaiter() => new(_value, _completed, _error);
}

public sealed class ClassAwaiter<T> : ICriticalNotifyCompletion
{
    private readonly T _value;
    private readonly bool _completed;
    private readonly Exception? _error;
    public static int UnsafeCalls;
    public static int SafeCalls;
    public ClassAwaiter(T value, bool completed, Exception? error)
    {
        _value = value;
        _completed = completed;
        _error = error;
    }
    public bool IsCompleted => _completed;
    private static void RecordSafe() => SafeCalls++;
    private static void RecordUnsafe() => UnsafeCalls++;
    public void OnCompleted(Action continuation)
    {
        RecordSafe();
        Pump.Post(continuation);
    }
    public void UnsafeOnCompleted(Action continuation)
    {
        RecordUnsafe();
        Pump.Post(continuation);
    }
    public T GetResult()
    {
        if (_error is not null) throw _error;
        return _value;
    }
}

public readonly struct ExtTaskTag(int value)
{
    public int Value { get; } = value;
}

public readonly struct ExtBlockTag(int value)
{
    public int Value { get; } = value;
}

public static class AwaitableExtensions
{
    public static TaskAwaiter<int> GetAwaiter(this ExtTaskTag tag)
    {
        if (tag.Value < 0)
        {
            var tcs = new TaskCompletionSource<int>();
            Pump.Post(() => tcs.SetResult(-tag.Value * 10));
            return tcs.Task.GetAwaiter();
        }
        return Task.FromResult(tag.Value + 1).GetAwaiter();
    }

    extension(ExtBlockTag tag)
    {
        public StructAwaiter GetAwaiter() => new(tag.Value, completed: false);
    }
}

static class Program
{
    static async Task RunAll()
    {
        int s1 = await new StructAwaitable(5, completed: true);
        int s2 = await new StructAwaitable(5, completed: false);
        Console.WriteLine($"struct={s1},{s2}");

        string c1 = await new ClassAwaitable<string>("sync", completed: true);
        string c2 = await new ClassAwaitable<string>("async", completed: false);
        Console.WriteLine($"class={c1},{c2} unsafe={ClassAwaiter<string>.UnsafeCalls} safe={ClassAwaiter<string>.SafeCalls}");

        bool fin = false;
        try
        {
            _ = await new ClassAwaitable<int>(0, completed: false, error: new InvalidOperationException("boom"));
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine($"caught={ex.Message}");
        }
        finally
        {
            fin = true;
        }
        Console.WriteLine($"finally={fin}");

        int e1 = await new ExtTaskTag(4);
        int e2 = await new ExtTaskTag(-3);
        int e3 = await new ExtBlockTag(2);
        Console.WriteLine($"ext={e1},{e2},{e3}");
    }

    static void Main()
    {
        var task = RunAll();
        Pump.Drain();
        task.GetAwaiter().GetResult();
    }
}
