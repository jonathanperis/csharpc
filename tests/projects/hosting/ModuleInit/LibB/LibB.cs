using System.Runtime.CompilerServices;
public static class LibB
{
    public static string Name = Log("LibB static field, " + Weaved.Registry.Count + " registration(s)");
    internal static string Log(string s) { System.Console.WriteLine("init: " + s); return s; }
    [ModuleInitializer] internal static void First() => System.Console.WriteLine("module initializer: LibB.First");
    [ModuleInitializer] internal static void Second() => System.Console.WriteLine("module initializer: LibB.Second");
}
