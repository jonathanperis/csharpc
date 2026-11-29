using System.Runtime.CompilerServices;
public static class LibA
{
    // Not inlined: NativeAOT runs a module's initializers only when its code is used, and an inlined call does not count.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Describe() => "LibA uses " + LibB.Name;
    [ModuleInitializer] internal static void Init() => System.Console.WriteLine("module initializer: LibA");
}
