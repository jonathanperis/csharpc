// NativeLibrary argument validation: null libraryPath, zero handle, and null export name throw ArgumentNullException.
#nullable disable
using System;
using System.Runtime.InteropServices;

class Program
{
    static void Check(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: ok");
        }
        catch (ArgumentNullException ex)
        {
            Console.WriteLine($"{label}: ArgumentNullException({ex.ParamName})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        Check("Load(null)", () => NativeLibrary.Load(null));
        Check("TryLoad(null)", () => NativeLibrary.TryLoad(null, out _));
        Check("GetExport(0,x)", () => NativeLibrary.GetExport(IntPtr.Zero, "x"));
        Check("GetExport(1,null)", () => NativeLibrary.GetExport(new IntPtr(1), null));
        Check("TryGetExport(0,x)", () => NativeLibrary.TryGetExport(IntPtr.Zero, "x", out _));
        Check("TryGetExport(1,null)", () => NativeLibrary.TryGetExport(new IntPtr(1), null, out _));
    }
}
