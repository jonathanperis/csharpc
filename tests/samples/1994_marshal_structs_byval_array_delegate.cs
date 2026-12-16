#:property AllowUnsafeBlocks=true
// Complex Marshal struct layouts: nested [StructLayout] classes (inline flattening), ByValTStr (Ansi/Unicode,
// truncated & non-NUL-terminated max length), ByValArray (elements & structs), and Delegate fields.
using System;
using System.Globalization;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Explicit)]
class ExpInnerClass
{
    [FieldOffset(0)] public int Code;
    [FieldOffset(12)] public float Scale;
    [FieldOffset(24)] [MarshalAs(UnmanagedType.LPStr)] public string Text;
}

[StructLayout(LayoutKind.Sequential)]
struct NestedWithClass
{
    public int Header;
    public ExpInnerClass Inner;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 4)]
struct InlineAnsiStruct
{
    public int F0;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
    public short[] Numbers;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 11)]
    public string InlineAnsi;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
struct InlineWideStruct
{
    public int F0;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)]
    public string InlineWide;
}

delegate int OpCallback(int x);

[StructLayout(LayoutKind.Sequential)]
struct CallbackBag
{
    public OpCallback Typed;
    public Delegate Untyped;
    public MulticastDelegate Multi;
}

unsafe class P
{
    static int DoubleIt(int x) => x * 2;

    static void Main()
    {
        Console.WriteLine($"NestedWithClass ok={(Marshal.SizeOf<NestedWithClass>() == 24 + IntPtr.Size * 2)} offsetOk={(Marshal.OffsetOf<NestedWithClass>("Inner") == (IntPtr)IntPtr.Size)}");
        var nwc = new NestedWithClass
        {
            Header = 10,
            Inner = new ExpInnerClass { Code = 77, Scale = 2.25f, Text = "nested-str" }
        };
        IntPtr mem = Marshal.AllocHGlobal(256);
        try
        {
            Marshal.StructureToPtr(nwc, mem, false);
            var back = Marshal.PtrToStructure<NestedWithClass>(mem);
            Console.WriteLine($"nested: {back.Header} {back.Inner.Code} {back.Inner.Scale.ToString(CultureInfo.InvariantCulture)} {back.Inner.Text}");
            Marshal.DestroyStructure<NestedWithClass>(mem);

            var ia = new InlineAnsiStruct
            {
                F0 = 3,
                Numbers = [10, 20, 30, 40, 50, 60],
                InlineAnsi = "Hello",
            };
            Marshal.StructureToPtr(ia, mem, false);
            // Overwrite all 11 bytes of InlineAnsi without trailing NUL (as PInvokeNative InlineArrayTest does).
            int ansiOff = (int)Marshal.OffsetOf<InlineAnsiStruct>("InlineAnsi");
            byte[] full = "Hello World"u8.ToArray();
            for (int i = 0; i < full.Length; i++) Marshal.WriteByte(mem + ansiOff + i, full[i]);
            var iaBack = Marshal.PtrToStructure<InlineAnsiStruct>(mem);
            Console.WriteLine($"byValAnsi: {iaBack.F0} [{string.Join(",", iaBack.Numbers)}] '{iaBack.InlineAnsi}'");

            // Unicode ByValTStr with exact truncation at SizeConst-1 on write, SizeConst on read.
            var iw = new InlineWideStruct { F0 = 9, InlineWide = "1234567890" };
            Marshal.StructureToPtr(iw, mem, false);
            var iwBack = Marshal.PtrToStructure<InlineWideStruct>(mem);
            Console.WriteLine($"byValWide: {iwBack.F0} '{iwBack.InlineWide}' len={iwBack.InlineWide.Length}");

            OpCallback typed = DoubleIt;
            var bag = new CallbackBag { Typed = typed, Untyped = typed, Multi = typed };
            Marshal.StructureToPtr(bag, mem, false);
            IntPtr p0 = Marshal.ReadIntPtr(mem, 0);
            IntPtr p1 = Marshal.ReadIntPtr(mem, IntPtr.Size);
            IntPtr p2 = Marshal.ReadIntPtr(mem, IntPtr.Size * 2);
            Console.WriteLine($"bag ptrs non-null={(p0 != 0 && p1 != 0 && p2 != 0)} typed={((delegate* unmanaged<int, int>)p0)(21)}");
            var bag2 = new CallbackBag { Typed = typed };
            Marshal.StructureToPtr(bag2, mem, false);
            var restoredTyped = Marshal.PtrToStructure<CallbackBag>(mem).Typed;
            Console.WriteLine($"restoredTyped={restoredTyped(15)}");
            GC.KeepAlive(typed);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }
}
