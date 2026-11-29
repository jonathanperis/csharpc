using System;
using System.Runtime.CompilerServices;

static class Program
{
    [ModuleInitializer] internal static void Init() => Console.WriteLine("module initializer: App");

    static void Main()
    {
        Console.WriteLine("Main");
        Console.WriteLine("LibC " + LibC.Value);
    }
}
