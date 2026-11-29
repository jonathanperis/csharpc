using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public struct Point { public int X, Y; }
public struct Triple { public long A, B, C; }

// Exports of a native library (#294): [UnmanagedCallersOnly(EntryPoint = ...)] methods are symbols a C host calls, before
// anything else initialized the runtime.
public static class Exports
{
    static int s_calls;
    // A static field the collector must see in the library's own data segment, not the host executable's.
    static List<string> s_kept = new();
    [ThreadStatic] static List<int>? t_perThread;

    [ModuleInitializer]
    internal static void Init() => Console.WriteLine("module initializer");

    static Exports() => Console.WriteLine("static constructor");

    [UnmanagedCallersOnly(EntryPoint = "lib_add")]
    public static int Add(int a, int b)
    {
        s_calls++;
        Console.WriteLine($"lib_add({a}, {b}), call {s_calls}");
        return a + b;
    }

    [UnmanagedCallersOnly(EntryPoint = "lib_point")]
    public static Point Mid(Point a, Point b) => new Point { X = (a.X + b.X) / 2, Y = (a.Y + b.Y) / 2 };

    [UnmanagedCallersOnly(EntryPoint = "lib_triple")]
    public static Triple Scale(Triple t, long k) => new Triple { A = t.A * k, B = t.B * k, C = t.C * k };

    [UnmanagedCallersOnly(EntryPoint = "lib_args")]
    public static int Args() => Environment.GetCommandLineArgs().Length;

    // Allocation and collections across calls: what the static field and the thread-static list hold must survive.
    [UnmanagedCallersOnly(EntryPoint = "lib_churn")]
    public static long Churn(int round)
    {
        t_perThread ??= new List<int>();
        t_perThread.Add(round);
        for (var i = 0; i < 20000; i++)
        {
            var s = (round * 100000 + i).ToString();
            if (i % 1000 == 0) s_kept.Add(s);
        }
        GC.Collect();
        long total = 0;
        foreach (var s in s_kept) total += s.Length + s[0];
        foreach (var r in t_perThread) total += r;
        return total;
    }

    [UnmanagedCallersOnly(EntryPoint = "lib_greet")]
    public static int Greet(int n)
    {
        try
        {
            if (n < 0) throw new ArgumentOutOfRangeException(nameof(n));
            Console.WriteLine(DepExports.Greeting("host #" + n));
            return 0;
        }
        catch (ArgumentOutOfRangeException e)
        {
            Console.WriteLine("caught " + e.GetType().Name);
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "lib_cdecl", CallConvs = new[] { typeof(CallConvCdecl) })]
    public static int Cdecl() => 7;

    // No EntryPoint: not exported.
    [UnmanagedCallersOnly]
    public static void NotExported() { }
}
