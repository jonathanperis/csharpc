#:property StackTraceLineNumberSupport=true
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;

static class Program
{
    static void Main()
    {
        var live = CaptureEntry();
        Console.WriteLine("live.ToString hidden omitted: " +
            (!live.ToString().Contains("HiddenMethod", StringComparison.Ordinal)
             && !live.ToString().Contains("HiddenType", StringComparison.Ordinal)
             && !live.ToString().Contains("InlinedHelper", StringComparison.Ordinal)
             && live.ToString().Contains("LeafCapture", StringComparison.Ordinal)));

        bool sawHiddenMethod = false, sawHiddenType = false, sawLeaf = false;
        foreach (StackFrame f in live.GetFrames())
        {
            string s = f.ToString();
            if (s.Contains("HiddenMethod", StringComparison.Ordinal)) sawHiddenMethod = true;
            if (s.Contains("MethodInHiddenType", StringComparison.Ordinal)) sawHiddenType = true;
            if (s.Contains("LeafCapture", StringComparison.Ordinal)) sawLeaf = true;
        }
        Console.WriteLine($"GetFrames keeps hidden: {sawHiddenMethod} {sawHiddenType} {sawLeaf}");
        Console.WriteLine("GetFrame bounds: " + (live.GetFrame(-1) == null) + " " + (live.GetFrame(live.FrameCount) == null) + " " + (live.GetFrame(0) != null));

        // StackTrace(Exception) preserves thrown frames while unthrown exceptions have FrameCount == 0.
        try
        {
            Thrower();
        }
        catch (InvalidOperationException ex)
        {
            var st = new StackTrace(ex);
            Console.WriteLine("ex frames kept: " + (st.FrameCount >= 2 && st.ToString().Contains("Thrower", StringComparison.Ordinal)));
        }

        TestLineNumbers();
        TestManualAndExceptionCtors();
        TestValidation();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static StackTrace CaptureEntry() => HiddenMethod();

    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    static StackTrace HiddenMethod() => HiddenType.MethodInHiddenType();

    [StackTraceHidden]
    static class HiddenType
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static StackTrace MethodInHiddenType() => InlinedHelper();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static StackTrace InlinedHelper() => LeafCapture();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static StackTrace LeafCapture() => new StackTrace();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Thrower() => throw new InvalidOperationException("boom");

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    static void TestLineNumbers()
    {
#line 101 "VirtualFile1.cs"
        var sf1 = new StackFrame(needFileInfo: true);
        var sf2 = new StackFrame(needFileInfo: true);
#line 205 "VirtualFile2.cs"
        var sf3 = new StackFrame(needFileInfo: true);
#line default
        Console.WriteLine($"sf1: {Path.GetFileName(sf1.GetFileName())}:{sf1.GetFileLineNumber()}:{sf1.GetFileColumnNumber()} il={sf1.GetILOffset() == StackFrame.OFFSET_UNKNOWN} nat={sf1.GetNativeOffset() >= 0}");
        Console.WriteLine($"sf2: {Path.GetFileName(sf2.GetFileName())}:{sf2.GetFileLineNumber()}");
        Console.WriteLine($"sf3: {Path.GetFileName(sf3.GetFileName())}:{sf3.GetFileLineNumber()}");
        var sfNoFile = new StackFrame(needFileInfo: false);
        Console.WriteLine($"sfNoFile: {sfNoFile.GetFileName() == null}:{sfNoFile.GetFileLineNumber()}:{sfNoFile.GetFileColumnNumber()}");
        Console.WriteLine("sfNoFile ToString unknown file: " + sfNoFile.ToString().Contains("<filename unknown>:0:0", StringComparison.Ordinal));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void TestManualAndExceptionCtors()
    {
        var manual = new StackFrame("manual.cs", 42, 7);
        Console.WriteLine($"manual: {manual.GetFileName()}:{manual.GetFileLineNumber()}:{manual.GetFileColumnNumber()}");
        var stManual = new StackTrace(manual);
        Console.WriteLine("stManual: " + stManual.FrameCount + " " + stManual.ToString().Contains("in manual.cs:line 42", StringComparison.Ordinal));

        var stEnum = new StackTrace((IEnumerable<StackFrame>)new[] { manual });
        Console.WriteLine("stEnum: " + stEnum.FrameCount);

        var unthrown = new StackTrace(new InvalidOperationException("unthrown"));
        Console.WriteLine("unthrown: count=" + unthrown.FrameCount + " newline=" + (unthrown.ToString() == Environment.NewLine));

        var pastEnd = new StackFrame(9999);
        Console.WriteLine($"pastEnd: nat={pastEnd.GetNativeOffset()} file={pastEnd.GetFileName() == null} str={pastEnd.ToString().TrimEnd()}");
    }

    static void TestValidation()
    {
        CheckThrows<ArgumentOutOfRangeException>(() => _ = new StackTrace(-1));
        CheckThrows<ArgumentNullException>(() => _ = new StackTrace((Exception)null!));
        CheckThrows<ArgumentOutOfRangeException>(() => _ = new StackTrace(new Exception(), -1));
        CheckThrows<ArgumentNullException>(() => _ = new StackTrace((IEnumerable<StackFrame>)null!));
    }

    static void CheckThrows<TEx>(Action action) where TEx : Exception
    {
        try { action(); Console.WriteLine("FAIL expected " + typeof(TEx).Name); }
        catch (TEx) { Console.WriteLine("threw " + typeof(TEx).Name); }
    }
}
