using System;
using System.Threading.Tasks;

static class Program
{
    static async Task<T> MakeAndAwait<T>(T value)
    {
        var tcs = new TaskCompletionSource<T>();
        tcs.SetResult(value);
        return await tcs.Task;
    }

    static async Task Main()
    {
        Console.WriteLine(await MakeAndAwait("ok"));
        Console.WriteLine(await MakeAndAwait(42));
        var box = new TaskCompletionSource<object?>();
        box.SetResult(null);
        Console.WriteLine(box.Task is Task<object?>);
        Console.WriteLine(box.Task is Task<string>);
    }
}
