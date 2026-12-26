// System.Runtime.ExceptionServices.ExceptionHandling.RaiseAppDomainUnhandledExceptionEvent and
// SetUnhandledExceptionHandler match .NET 11 behavior, including per-handler exception isolation.
using System;
using System.Runtime.ExceptionServices;

static class Program
{
    static void Main()
    {
        try
        {
            ExceptionHandling.RaiseAppDomainUnhandledExceptionEvent(null!);
            Console.WriteLine("raise-null:ok");
        }
        catch (ArgumentNullException e)
        {
            Console.WriteLine($"raise-null:{e.ParamName}");
        }

        try
        {
            ExceptionHandling.SetUnhandledExceptionHandler(null!);
            Console.WriteLine("set-null:ok");
        }
        catch (ArgumentNullException e)
        {
            Console.WriteLine($"set-null:{e.ParamName}");
        }

        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            Console.WriteLine($"h1:senderNull={sender == null} isTerm={args.IsTerminating} ex={args.ExceptionObject}");
            throw new Exception("from-handler");
        };
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            Console.WriteLine($"h2:{args.ExceptionObject}");
        };

        ExceptionHandling.RaiseAppDomainUnhandledExceptionEvent(new InvalidOperationException("boom"));
        ExceptionHandling.RaiseAppDomainUnhandledExceptionEvent("non-ex-obj");

        ExceptionHandling.SetUnhandledExceptionHandler(_ => false);
        try
        {
            ExceptionHandling.SetUnhandledExceptionHandler(_ => true);
            Console.WriteLine("set-twice:ok");
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"set-twice:{e.Message}");
        }
    }
}
