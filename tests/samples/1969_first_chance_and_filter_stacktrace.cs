using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

static class Program
{
    static void Main()
    {
        int fceCount = 0;
        Exception? lastSeen = null;

        EventHandler<FirstChanceExceptionEventArgs> handler = (sender, e) =>
        {
            fceCount++;
            lastSeen = e.Exception;
            Console.WriteLine($"FCE #{fceCount}: sameDomain={ReferenceEquals(sender, AppDomain.CurrentDomain)} msg={e.Exception.Message}");
        };

        AppDomain.CurrentDomain.FirstChanceException += handler;

        var thrown = new InvalidOperationException("first");
        try
        {
            throw thrown;
        }
        catch (InvalidOperationException ex) when (FilterCheck(ex, lastSeen == thrown))
        {
            Console.WriteLine($"caught in filter: sameRef={ReferenceEquals(ex, lastSeen)}");
        }

        // Rethrow should also raise FirstChanceException.
        try
        {
            try { throw new ArgumentException("rethrow-msg"); }
            catch (ArgumentException) { throw; }
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"after rethrow msg={ex.Message} fceCount={fceCount}");
        }

        // ExceptionDispatchInfo.Throw should also raise FirstChanceException.
        ExceptionDispatchInfo? edi = null;
        try { throw new FormatException("edi-msg"); }
        catch (FormatException ex) { edi = ExceptionDispatchInfo.Capture(ex); }
        try { edi!.Throw(); }
        catch (FormatException ex) { Console.WriteLine($"after edi msg={ex.Message} fceCount={fceCount}"); }

        AppDomain.CurrentDomain.FirstChanceException -= handler;
        try { throw new InvalidOperationException("unsubscribed"); }
        catch (InvalidOperationException) { }
        Console.WriteLine("after unsubscribe fceCount=" + fceCount);

        // Handler throwing an uncaught exception does not derail original unwind or skip later subscribers.
        EventHandler<FirstChanceExceptionEventArgs> throwingHandler = (_, e) =>
        {
            Console.WriteLine("throwingHandler saw=" + e.Exception.Message);
            if (e.Exception.Message == "outer-trigger")
                throw new Exception("escaped-from-fce");
        };
        EventHandler<FirstChanceExceptionEventArgs> downstreamHandler = (_, e) =>
        {
            Console.WriteLine("downstreamHandler saw=" + e.Exception.Message);
        };
        AppDomain.CurrentDomain.FirstChanceException += throwingHandler;
        AppDomain.CurrentDomain.FirstChanceException += downstreamHandler;
        try { throw new InvalidOperationException("outer-trigger"); }
        catch (InvalidOperationException ex) { Console.WriteLine("escaped fce preserved outer=" + ex.Message); }
        AppDomain.CurrentDomain.FirstChanceException -= downstreamHandler;
        AppDomain.CurrentDomain.FirstChanceException -= throwingHandler;

        TestFilterStackTraceAndUnwind();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool FilterCheck(Exception ex, bool fceAlreadyRan)
    {
        Console.WriteLine($"when filter: fceBeforeFilter={fceAlreadyRan} msg={ex.Message}");
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void TestFilterStackTraceAndUnwind()
    {
        try
        {
            try { throw new InvalidOperationException("filter-trace"); }
            catch (Exception e) when (FilterThrowsAndSwallows() && e.Message == "nope") { }
        }
        catch (Exception e) when (InspectFilterTrace(e))
        {
            MultiparameterCallWithGC(1, 2, 3, 4, 5);
            Console.WriteLine("filter unwind ok");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool FilterThrowsAndSwallows()
    {
        try { throw new Exception("inside-filter"); }
        catch (Exception) { }
        GC.Collect();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool InspectFilterTrace(Exception e)
    {
        var st = new StackTrace(0, true);
        string text = st.ToString();
        int filterIdx = text.IndexOf("InspectFilterTrace", StringComparison.Ordinal);
        int parentIdx = text.IndexOf("TestFilterStackTraceAndUnwind", StringComparison.Ordinal);
        Console.WriteLine($"filter trace: hasFilter={filterIdx >= 0} hasParentAfterFilter={parentIdx > filterIdx}");
        return e.Message == "filter-trace";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MultiparameterCallWithGC(nint a, nint b, nint c, nint d, nint e)
    {
        if (a + b + c + d + e == 15) GC.Collect();
    }
}
