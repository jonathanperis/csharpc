using System.Runtime.CompilerServices;
public static class LibC
{
    public static int Value { [MethodImpl(MethodImplOptions.NoInlining)] get => LibA.Describe().Length; }
    [ModuleInitializer] internal static void Init() => System.Console.WriteLine("module initializer: LibC");
}
