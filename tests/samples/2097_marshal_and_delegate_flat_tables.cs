using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
struct FlatPair
{
    public int A;
    public int B;
}

delegate int BinaryOp(int x, int y);

public static class Program
{
    static int Add(int x, int y) => x + y;

    public static void Main()
    {
        // Runtime Marshal.SizeOf / StructureToPtr / PtrToStructure / DestroyStructure via flat sentinel-terminated table (H20)
        Type t = typeof(FlatPair);
        int size = Marshal.SizeOf(t);
        IntPtr mem = Marshal.AllocHGlobal(size);
        try
        {
            object src = new FlatPair { A = 17, B = 25 };
            Marshal.StructureToPtr(src, mem, fDeleteOld: false);
            var dst = (FlatPair)Marshal.PtrToStructure(mem, t)!;
            Console.WriteLine($"size={size} a={dst.A} b={dst.B}");
            Marshal.DestroyStructure(mem, t);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }

        // Untyped delegate thunk lookup via flat sentinel-terminated table (H21)
        Delegate del = (BinaryOp)Add;
        IntPtr fnPtr = Marshal.GetFunctionPointerForDelegate(del);
        var roundTrip = Marshal.GetDelegateForFunctionPointer<BinaryOp>(fnPtr);
        Console.WriteLine($"del={roundTrip(19, 23)}");
    }
}
