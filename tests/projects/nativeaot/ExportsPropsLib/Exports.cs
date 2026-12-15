using System.Runtime.InteropServices;

namespace ExportsPropsLib;

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "props_lib_add")]
    public static int Add(int a, int b) => a + b;
}
