#nullable enable
using System;
using System.Runtime.CompilerServices;

class CustomTraceException : Exception
{
    public CustomTraceException(string message) : base(message) { }
    public override string? StackTrace => "CUSTOM_TRACE:" + (base.StackTrace is { Length: > 0 } ? "HAS_BASE" : "NO_BASE");
}

class ChildEx : Exception
{
    public ChildEx(string message) : base(message) { }
    public override string? StackTrace => "CHILD_TRACE";
}

class GrandChildEx : ChildEx
{
    public GrandChildEx(string message) : base(message) { }
    public override string? StackTrace => base.StackTrace + "+GRAND";
}

class PlainEx : Exception
{
    public PlainEx(string message) : base(message) { }
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ThrowIt(Exception ex) => throw ex;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string? ReadStackTrace(Exception ex) => ex.StackTrace;

    static void Main()
    {
        Exception unthrownCustom = new CustomTraceException("u1");
        Console.WriteLine("unthrown-custom=" + ReadStackTrace(unthrownCustom));
        Console.WriteLine("unthrown-custom-tostring=" + unthrownCustom.ToString());

        try { ThrowIt(new CustomTraceException("t1")); }
        catch (Exception ex)
        {
            Console.WriteLine("thrown-custom=" + ReadStackTrace(ex));
            Console.WriteLine("thrown-custom-tostring=" + ex.ToString());
        }

        Exception child = new ChildEx("c");
        Console.WriteLine("child=" + ReadStackTrace(child));
        Console.WriteLine("child-tostring=" + child.ToString());

        Exception grand = new GrandChildEx("g");
        Console.WriteLine("grand=" + ReadStackTrace(grand));
        Console.WriteLine("grand-tostring=" + grand.ToString());

        Exception plain = new PlainEx("p");
        Console.WriteLine("plain-unthrown=" + (ReadStackTrace(plain) is null));
        try { ThrowIt(new PlainEx("p2")); }
        catch (Exception ex)
        {
            Console.WriteLine("plain-thrown-has-throwit=" + (ReadStackTrace(ex)?.Contains("ThrowIt", StringComparison.Ordinal) ?? false));
        }
    }
}
