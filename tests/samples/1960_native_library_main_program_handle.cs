// NativeLibrary.GetMainProgramHandle: returns stable handle, TryGetExport/GetExport error handling, and Free.
using System;
using System.Runtime.InteropServices;

class Program
{
    static void Main()
    {
        IntPtr handle = NativeLibrary.GetMainProgramHandle();
        IntPtr handleAgain = NativeLibrary.GetMainProgramHandle();
        Console.WriteLine($"nonzero: {handle != IntPtr.Zero}");
        Console.WriteLine($"stable: {handle == handleAgain}");

        bool found = NativeLibrary.TryGetExport(handle, "csharpc_nonexistent_main_export_1960", out IntPtr addr);
        Console.WriteLine($"try missing: {found} zero={addr == IntPtr.Zero}");

        try
        {
            NativeLibrary.GetExport(handle, "csharpc_nonexistent_main_export_1960");
            Console.WriteLine("get missing: no exception");
        }
        catch (EntryPointNotFoundException)
        {
            Console.WriteLine("get missing: EntryPointNotFoundException");
        }

        NativeLibrary.Free(handle);
        Console.WriteLine($"after free: {NativeLibrary.GetMainProgramHandle() == handle}");
    }
}
