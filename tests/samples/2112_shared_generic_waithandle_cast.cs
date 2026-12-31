// Shared generic type tests and casts against WaitHandle / EventWaitHandle must not route
// through SharedHandle.Cast -> MethodTableFor (their runtime subclasses have flat tables).
using System;
using System.Runtime.CompilerServices;
using System.Threading;

static class GenericWaitHandleCast
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Probe<T>(object? value) where T : class
    {
        bool isT = value is T;
        T? asT = value as T;
        string cast;
        try
        {
            T? c = (T?)value;
            cast = c is null ? "null" : "ok";
        }
        catch (InvalidCastException)
        {
            cast = "invalid";
        }
        return $"is={isT} as={(asT is not null)} cast={cast}";
    }

    static void Main()
    {
        using var mre = new ManualResetEvent(false);
        using var are = new AutoResetEvent(false);
        using var mutex = new Mutex(false);
        string text = "not-a-handle";

        Console.WriteLine($"wh mre: {Probe<WaitHandle>(mre)}");
        Console.WriteLine($"wh mutex: {Probe<WaitHandle>(mutex)}");
        Console.WriteLine($"wh text: {Probe<WaitHandle>(text)}");
        Console.WriteLine($"wh null: {Probe<WaitHandle>(null)}");
        Console.WriteLine($"ewh are: {Probe<EventWaitHandle>(are)}");
        Console.WriteLine($"ewh mutex: {Probe<EventWaitHandle>(mutex)}");
        Console.WriteLine($"str text: {Probe<string>(text)}");
    }
}
