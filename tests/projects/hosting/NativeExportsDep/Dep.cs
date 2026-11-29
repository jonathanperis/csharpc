using System.Runtime.InteropServices;

public static class DepExports
{
    public static string Greeting(string name) => "hello, " + name;

    // A referenced assembly's entry point: ILC generates it only for an assembly named by --generateunmanagedentrypoints.
    [UnmanagedCallersOnly(EntryPoint = "dep_value")]
    public static int Value() => 42;
}
