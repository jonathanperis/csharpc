// --allow-unsupported (#295, tests/projects.sh): runtime code generation (DynamicMethod) is permanently a
// "not supported by csharpc yet" diagnostic. Without the flag the build fails with it; with the flag only Unsupported is a
// stub, which throws NotSupportedException with the diagnostic's text, and the rest of the program runs.
using System;
using System.Reflection.Emit;

static class Program
{
    static void Unsupported()
    {
        var method = new DynamicMethod("m", typeof(void), Type.EmptyTypes);
        Console.WriteLine(method.Name);
    }

    static int Supported(int n) => n * (n + 1) / 2;

    static void Main()
    {
        Console.WriteLine($"before: {Supported(10)}");
        try { Unsupported(); }
        catch (NotSupportedException e) { Console.WriteLine($"caught: {e.Message}"); }
        Console.WriteLine($"after: {Supported(20)}");
    }
}
