// Cross-platform parity check for PosixSignalRegistration (Windows SetConsoleCtrlHandler / Unix signals)
// and UnmanagedType.VariantBool struct marshaling (2-byte VARIANT_BOOL -1/0 on Windows, ArgumentException elsewhere).
using System;
using System.Runtime.InteropServices;

try { PosixSignalRegistration.Create(PosixSignal.SIGINT, null!); Console.WriteLine("null=ok"); }
catch (ArgumentNullException e) { Console.WriteLine($"null={e.ParamName}"); }

var reg = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => { });
reg.Dispose();
reg.Dispose();
Console.WriteLine("sigint_dispose=ok");

try { using var bad = PosixSignalRegistration.Create((PosixSignal)9999, _ => { }); Console.WriteLine("unsupported=ok"); }
catch (Exception e) { Console.WriteLine($"unsupported={e.GetType().Name}"); }

if (OperatingSystem.IsWindows())
{
    int size = Marshal.SizeOf<VariantFlag>();
    IntPtr mem = Marshal.AllocHGlobal(size);
    try
    {
        Marshal.StructureToPtr(new VariantFlag { Flag = true }, mem, false);
        short rawTrue = Marshal.ReadInt16(mem);
        bool backTrue = Marshal.PtrToStructure<VariantFlag>(mem).Flag;
        Marshal.StructureToPtr(new VariantFlag { Flag = false }, mem, false);
        short rawFalse = Marshal.ReadInt16(mem);
        bool backFalse = Marshal.PtrToStructure<VariantFlag>(mem).Flag;
        Console.WriteLine($"variant_bool={(size == 2 && rawTrue == -1 && backTrue && rawFalse == 0 && !backFalse ? "ok" : "bad")}");
    }
    finally
    {
        Marshal.FreeHGlobal(mem);
    }
}
else
{
    try { Marshal.SizeOf<VariantFlag>(); Console.WriteLine("variant_bool=unexpected"); }
    catch (ArgumentException) { Console.WriteLine("variant_bool=ok"); }
}

struct VariantFlag { [MarshalAs(UnmanagedType.VariantBool)] public bool Flag; }
