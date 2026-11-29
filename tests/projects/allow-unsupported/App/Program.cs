// --allow-unsupported (#295, tests/projects.sh): RunClassConstructor with a handle that is not typeof(X).TypeHandle is a
// "not supported by csharpc yet" diagnostic. Without the flag the build fails with it; with the flag only Unsupported is a
// stub, which throws NotSupportedException with the diagnostic's text, and the rest of the program runs.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    static void Unsupported(Type type)
    {
        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        Console.WriteLine("ran the class constructor");
    }

    static int Supported(int n) => n * (n + 1) / 2;

    static void Main()
    {
        Console.WriteLine($"before: {Supported(10)}");
        try { Unsupported(typeof(Program)); }
        catch (NotSupportedException e) { Console.WriteLine($"caught: {e.Message}"); }
        Console.WriteLine($"after: {Supported(20)}");
    }
}
