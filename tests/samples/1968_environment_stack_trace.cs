using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

static class Program
{
    static void Main()
    {
        string trace = OuterCall();
        Console.WriteLine("ends with newline: " + trace.EndsWith(Environment.NewLine, StringComparison.Ordinal));
        string[] lines = trace.Split(Environment.NewLine);
        Console.WriteLine("starts with get_StackTrace: " + (lines.Length >= 3 && lines[0] == "   at System.Environment.get_StackTrace()"));
        int innerIdx = Array.FindIndex(lines, l => l.Contains("Program.InnerCall(", StringComparison.Ordinal));
        int outerIdx = Array.FindIndex(lines, l => l.Contains("Program.OuterCall(", StringComparison.Ordinal));
        int hiddenIdx = Array.FindIndex(lines, l => l.Contains("HiddenStep(", StringComparison.Ordinal));
        int mainIdx = Array.FindIndex(lines, l => l.Contains("Program.Main(", StringComparison.Ordinal));
        Console.WriteLine($"order: inner={innerIdx == 1} outer_after_inner={outerIdx > innerIdx} hidden_omitted={hiddenIdx < 0} main_after_outer={mainIdx > outerIdx}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string OuterCall() => HiddenStep();

    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string HiddenStep() => InnerCall();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string InnerCall() => Environment.StackTrace;
}
