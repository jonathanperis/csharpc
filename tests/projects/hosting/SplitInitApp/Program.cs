using System;
using System.Runtime.InteropServices;

public static class Program
{
    static int s_calls;
    static string s_state = Init();

    static string Init() { Console.WriteLine("static initializer"); return "ready"; }

    [UnmanagedCallersOnly(EntryPoint = "app_callback")]
    public static int Callback(int x)
    {
        s_calls++;
        Console.WriteLine($"app_callback({x}), call {s_calls}, {s_state}");
        return x * 2;
    }

    static int Main(string[] args)
    {
        Console.WriteLine("Main: [" + string.Join(", ", args) + "], " + Environment.GetCommandLineArgs().Length + " command-line args");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine("ProcessExit");
        return 3;
    }
}
