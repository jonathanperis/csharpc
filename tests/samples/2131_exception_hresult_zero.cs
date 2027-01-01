// Exception.HResult set to 0 (S_OK) reads back as 0, not as the type's default; other values and resets
// behave as before. ExceptionDispatchInfo.SetRemoteStackTrace fails once the exception has been thrown.
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

class CustomException : Exception
{
    public CustomException(int hr) : base("custom") { HResult = hr; }
}

static class Program
{
    static void Main()
    {
        var plain = new Exception();
        Console.WriteLine(plain.HResult);
        plain.HResult = 0;
        Console.WriteLine(plain.HResult);
        plain.HResult = 5;
        Console.WriteLine(plain.HResult);
        plain.HResult = 0;
        Console.WriteLine(plain.HResult);

        var arg = new ArgumentException("x");
        Console.WriteLine(arg.HResult);
        arg.HResult = 0;
        Console.WriteLine(arg.HResult);

        Console.WriteLine(new InvalidOperationException().HResult);
        Console.WriteLine(new CustomException(0).HResult);
        Console.WriteLine(new CustomException(-1).HResult);

        // Many exceptions with HResult 0 that die, then fresh ones: each reads its own value.
        var keep = new List<Exception>();
        for (int i = 0; i < 200; i++)
        {
            var e = new FormatException();
            e.HResult = 0;
            if (i % 50 == 0) keep.Add(e);
        }
        GC.Collect();
        int zeros = 0;
        foreach (var e in keep) if (e.HResult == 0) zeros++;
        Console.WriteLine(zeros);
        Console.WriteLine(new FormatException().HResult);

        try
        {
            ExceptionDispatchInfo.SetRemoteStackTrace(new Exception("fresh"), "remote frames");
            Console.WriteLine("fresh: OK");
        }
        catch (Exception e) { Console.WriteLine($"fresh: {e.GetType().Name}"); }

        Exception thrown = null;
        try { throw new Exception("thrown"); }
        catch (Exception e) { thrown = e; }
        try
        {
            ExceptionDispatchInfo.SetRemoteStackTrace(thrown, "remote frames");
            Console.WriteLine("thrown: OK");
        }
        catch (Exception e) { Console.WriteLine($"thrown: {e.GetType().Name}"); }
    }
}
