#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

// With [assembly: DisableRuntimeMarshalling], bool (1-byte) and char (2-byte UTF-16) are blittable
// across [UnmanagedCallersOnly], unmanaged function pointers, and reverse/forward delegate thunks
// (including delegates with by-value struct parameters).
unsafe class P
{
    struct Pair { public int A, B; }

    delegate int BoolCharDel(bool b, char c);
    delegate int StructBoolCharDel(Pair p, bool b, char c);
    delegate bool ReturnBoolDel(int x);
    delegate char ReturnCharDel(int x);

    [UnmanagedCallersOnly]
    static int UcoBoolChar(bool b, char c) => (b ? 100000 : 0) + c;

    [UnmanagedCallersOnly]
    static int UcoStructBoolChar(Pair p, bool b, char c) => (b ? p.A + p.B : -1000) + c;

    [UnmanagedCallersOnly]
    static bool UcoReturnBool(int x) => x > 0;

    [UnmanagedCallersOnly]
    static char UcoReturnChar(int x) => (char)x;

    static void Main()
    {
        var f1 = (delegate* unmanaged<bool, char, int>)&UcoBoolChar;
        Console.WriteLine($"{f1(false, '\u1234')} {f1(true, '\u4321')}");

        var f2 = (delegate* unmanaged<Pair, bool, char, int>)&UcoStructBoolChar;
        Console.WriteLine($"{f2(new Pair { A = 10, B = 20 }, false, '\u03A9')} {f2(new Pair { A = 10, B = 20 }, true, '\u03A9')}");

        var f3 = (delegate* unmanaged<int, bool>)&UcoReturnBool;
        var f4 = (delegate* unmanaged<int, char>)&UcoReturnChar;
        Console.WriteLine($"{f3(0)} {f3(5)} {(int)f4(0x1234)}");

        // Verify exact 1-byte bool and 2-byte char wire ABI via raw unmanaged pointer signatures.
        var f1Raw = (delegate* unmanaged<byte, ushort, int>)(nint)f1;
        Console.WriteLine($"{f1Raw(0, 0x1234)} {f1Raw(1, 0x1234)}");

        // Reverse delegate thunks (plain and struct-by-value) under DisableRuntimeMarshalling.
        BoolCharDel d1 = (b, c) => (b ? 200000 : 0) + c;
        nint p1 = Marshal.GetFunctionPointerForDelegate(d1);
        var call1 = (delegate* unmanaged<byte, ushort, int>)p1;
        Console.WriteLine($"{call1(0, 0x1234)} {call1(1, 0x4321)}");

        StructBoolCharDel d2 = (p, b, c) => (b ? p.A * 10 + p.B : -500) + c;
        nint p2 = Marshal.GetFunctionPointerForDelegate(d2);
        var call2 = (delegate* unmanaged<Pair, byte, ushort, int>)p2;
        Console.WriteLine($"{call2(new Pair { A = 3, B = 4 }, 0, 0x03A9)} {call2(new Pair { A = 3, B = 4 }, 1, 0x03A9)}");

        ReturnBoolDel d3 = x => x != 0;
        nint p3 = Marshal.GetFunctionPointerForDelegate(d3);
        var call3 = (delegate* unmanaged<int, byte>)p3;
        Console.WriteLine($"{call3(0)} {call3(7)}");

        ReturnCharDel d4 = x => (char)x;
        nint p4 = Marshal.GetFunctionPointerForDelegate(d4);
        var call4 = (delegate* unmanaged<int, ushort>)p4;
        Console.WriteLine($"{call4(0x1234)}");

        // Forward delegate thunks wrapping native pointers under DisableRuntimeMarshalling.
        var fwd1 = Marshal.GetDelegateForFunctionPointer<BoolCharDel>((nint)f1);
        Console.WriteLine($"{fwd1(false, '\u1234')} {fwd1(true, '\u4321')}");
        var fwd2 = Marshal.GetDelegateForFunctionPointer<StructBoolCharDel>((nint)f2);
        Console.WriteLine($"{fwd2(new Pair { A = 5, B = 6 }, false, '\u03A9')} {fwd2(new Pair { A = 5, B = 6 }, true, '\u03A9')}");

        GC.KeepAlive(d1);
        GC.KeepAlive(d2);
        GC.KeepAlive(d3);
        GC.KeepAlive(d4);
    }
}
