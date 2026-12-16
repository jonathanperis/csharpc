#:property AllowUnsafeBlocks=true
// Portable P/Invoke marshalling via NativeLibrary.SetDllImportResolver over OS libc/UCRT:
// HandleRef + GC.KeepAlive, PreserveSig = false, StringBuilder, char[] ANSI, string[],
// SequentialClass [In, Out], SequentialStruct[], AsAny, SafeHandle, AutoStruct MarshalDirectiveException.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[StructLayout(LayoutKind.Auto)]
struct AutoOnlyStruct
{
    public int A;
    public string B;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
class SeqPInvokeClass
{
    public int A;
    public short B;
    public bool Flag;
    [MarshalAs(UnmanagedType.LPStr)] public string Text;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
struct SeqPInvokeItem
{
    public int Key;
    [MarshalAs(UnmanagedType.LPStr)] public string Label;
}

sealed class TestSafePtrHandle : SafeHandle
{
    public TestSafePtrHandle() : base(IntPtr.Zero, true) { }
    public override bool IsInvalid => handle == IntPtr.Zero;
    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(handle);
        return true;
    }
}

unsafe static class NativeC
{
    [DllImport("clibrary", EntryPoint = "strlen")]
    public static extern nuint StrlenHandleRef(HandleRef hr);

    [DllImport("clibrary", EntryPoint = "strlen", CharSet = CharSet.Ansi)]
    public static extern nuint StrlenAnsiChars(char[] chars);

    [DllImport("clibrary", EntryPoint = "atoi", PreserveSig = false)]
    public static extern void CheckHResult(string number);

    [DllImport("clibrary", EntryPoint = "memcpy", CharSet = CharSet.Ansi)]
    public static extern IntPtr MemcpyToSb([Out] StringBuilder dst, byte[] src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy", CharSet = CharSet.Ansi)]
    public static extern IntPtr MemcpyToSbDefault(StringBuilder dst, byte[] src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy", CharSet = CharSet.Ansi)]
    public static extern IntPtr MemcpyToSbIn([In] StringBuilder dst, byte[] src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy", CharSet = CharSet.Unicode)]
    public static extern IntPtr MemcpyToSbUni([Out] StringBuilder dst, byte[] src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy", CharSet = CharSet.Ansi)]
    public static extern IntPtr MemcpyOutAnsiChars([Out] char[] dst, byte[] src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy")]
    public static extern IntPtr CopyClassOut([Out] SeqPInvokeClass dst, IntPtr src, nuint n);

    [DllImport("clibrary", EntryPoint = "memcpy")]
    public static extern IntPtr CopyAsAnyOut([Out, MarshalAs(40 /* UnmanagedType.AsAny */)] object dst, IntPtr src, nuint n);

    [DllImport("clibrary", EntryPoint = "qsort")]
    public static extern void SortStrings([In, Out, MarshalAs(UnmanagedType.LPArray)] string[] arr, nuint count, nuint elemSize,
        delegate* unmanaged<void*, void*, int> cmp);

    [DllImport("clibrary", EntryPoint = "qsort")]
    public static extern void SortStructs([In, Out] SeqPInvokeItem[] arr, nuint count, nuint elemSize,
        delegate* unmanaged<void*, void*, int> cmp);

    [DllImport("clibrary", EntryPoint = "atoi")]
    public static extern int CallAuto(AutoOnlyStruct s);

    [DllImport("clibrary", EntryPoint = "memcpy", SetLastError = true)]
    public static extern IntPtr CopyPtr(TestSafePtrHandle dst, IntPtr src, nuint n);
}

unsafe class P
{
    [UnmanagedCallersOnly]
    static int CompareNativeStrings(void* a, void* b)
    {
        byte* s1 = ((byte**)a)[0];
        byte* s2 = ((byte**)b)[0];
        while (*s1 != 0 && *s1 == *s2) { s1++; s2++; }
        return *s1 - *s2;
    }

    [UnmanagedCallersOnly]
    static int CompareNativeStructs(void* a, void* b) => *(int*)a - *(int*)b;

    static void Main()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeC).Assembly, (name, _, _) =>
        {
            if (name != "clibrary") return IntPtr.Zero;
            return NativeLibrary.Load(OperatingSystem.IsWindows() ? "ucrtbase.dll"
                : OperatingSystem.IsMacOS() ? "/usr/lib/libSystem.B.dylib"
                : "libc.so.6");
        });

        // HandleRef
        var holder = new object();
        IntPtr hrMem = Marshal.StringToHGlobalAnsi("HandleRefOK");
        try
        {
            var hr = new HandleRef(holder, hrMem);
            Console.WriteLine("hr strlen: " + NativeC.StrlenHandleRef(hr));
        }
        finally
        {
            Marshal.FreeHGlobal(hrMem);
        }

        // PreserveSig = false
        NativeC.CheckHResult("0");
        try { NativeC.CheckHResult("-2147467263"); }
        catch (NotImplementedException) { Console.WriteLine("hr E_NOTIMPL ok"); }

        // StringBuilder Ansi In/Out/Default and Unicode Out
        byte[] worldBytes = "World!\0"u8.ToArray();
        var sbOut = new StringBuilder();
        NativeC.MemcpyToSb(sbOut, worldBytes, (nuint)worldBytes.Length);
        var sbDef = new StringBuilder("xxxxxx");
        NativeC.MemcpyToSbDefault(sbDef, worldBytes, (nuint)worldBytes.Length);
        var sbIn = new StringBuilder("KeepMe");
        NativeC.MemcpyToSbIn(sbIn, worldBytes, (nuint)worldBytes.Length);
        var sbUni = new StringBuilder();
        byte[] uniBytes = Encoding.Unicode.GetBytes("UniOK\0");
        NativeC.MemcpyToSbUni(sbUni, uniBytes, (nuint)uniBytes.Length);
        Console.WriteLine($"sb: '{sbOut}' '{sbDef}' '{sbIn}' '{sbUni}'");

        // char[] ANSI In and Out
        Console.WriteLine("char[] strlen: " + NativeC.StrlenAnsiChars("Hello\0".ToCharArray()));
        char[] outChars = new char[6];
        NativeC.MemcpyOutAnsiChars(outChars, worldBytes, 6);
        Console.WriteLine("char[] out: '" + new string(outChars) + "'");

        // SafeHandle parameter
        IntPtr shBuf = Marshal.AllocHGlobal(8);
        using (var sh = new TestSafePtrHandle())
        {
            Marshal.InitHandle(sh, shBuf);
            byte[] pBytes = [1, 2, 3, 4];
            fixed (byte* pb = pBytes) NativeC.CopyPtr(sh, (IntPtr)pb, 4);
            Console.WriteLine("sh byte[2]: " + Marshal.ReadByte(shBuf, 2));
        }

        // Class [Out] & AsAny [Out]
        int clsSize = Marshal.SizeOf<SeqPInvokeClass>();
        IntPtr staging = Marshal.AllocHGlobal(clsSize);
        try
        {
            var srcCls = new SeqPInvokeClass { A = 77, B = 9, Flag = true, Text = "from-class" };
            Marshal.StructureToPtr(srcCls, staging, false);
            var outCls = new SeqPInvokeClass();
            NativeC.CopyClassOut(outCls, staging, (nuint)clsSize);
            Console.WriteLine($"clsOut: {outCls.A} {outCls.B} {outCls.Flag} {outCls.Text}");

            Marshal.StructureToPtr(new SeqPInvokeClass { A = 88, B = 5, Flag = false, Text = "from-any" }, staging, false);
            var anyCls = new SeqPInvokeClass();
            NativeC.CopyAsAnyOut(anyCls, staging, (nuint)clsSize);
            Console.WriteLine($"asAnyCls: {anyCls.A} {anyCls.B} {anyCls.Flag} {anyCls.Text}");
        }
        finally
        {
            Marshal.FreeHGlobal(staging);
        }

        // string[] [In, Out]
        string[] words = ["pear", "apple", "orange"];
        NativeC.SortStrings(words, (nuint)words.Length, (nuint)IntPtr.Size, &CompareNativeStrings);
        Console.WriteLine("sorted strings: " + string.Join(",", words));

        // Non-blittable Struct[] [In, Out]
        SeqPInvokeItem[] items =
        [
            new SeqPInvokeItem { Key = 30, Label = "thirty" },
            new SeqPInvokeItem { Key = 10, Label = "ten" },
            new SeqPInvokeItem { Key = 20, Label = "twenty" },
        ];
        NativeC.SortStructs(items, (nuint)items.Length, (nuint)Marshal.SizeOf<SeqPInvokeItem>(), &CompareNativeStructs);
        Console.WriteLine($"sorted structs: {items[0].Key}:{items[0].Label},{items[1].Key}:{items[1].Label},{items[2].Key}:{items[2].Label}");

        // Auto-layout struct runtime exception
        try { NativeC.CallAuto(default); Console.WriteLine("auto unexpected"); }
        catch (MarshalDirectiveException) { Console.WriteLine("auto MarshalDirectiveException ok"); }
    }
}
