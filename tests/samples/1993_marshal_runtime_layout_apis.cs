#:property AllowUnsafeBlocks=true
// Runtime Marshal.SizeOf/StructureToPtr/PtrToStructure/DestroyStructure on non-sealed classes,
// boxed structs, runtime Types, non-marshalable/generic refusal, and GetExceptionForHR / ThrowExceptionForHR / COMException.
using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
class SeqClass
{
    public short Tag;
    public int Count;
    public bool Flag;
    [MarshalAs(UnmanagedType.LPStr)] public string Ansi;
    [MarshalAs(UnmanagedType.LPUTF8Str)] public string Utf8;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
class DerivedSeqClass : SeqClass
{
    public char Wide;
}

[StructLayout(LayoutKind.Explicit)]
class ExpClass
{
    [FieldOffset(0)] public int First;
    [FieldOffset(12)] public double Ratio;
    [FieldOffset(24)] [MarshalAs(UnmanagedType.LPUTF8Str)] public string Label;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
struct AutoCharStruct
{
    public int Id;
    public char Letter;
}

[StructLayout(LayoutKind.Sequential)]
struct BoxedSeqStruct
{
    public int X;
    public bool Ok;
    [MarshalAs(UnmanagedType.LPUTF8Str)] public string Note;
}

class GenericPair<T> { public int X; }

unsafe class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type PickType(int i) => i switch
    {
        1 => typeof(SeqClass),
        2 => typeof(DerivedSeqClass),
        3 => typeof(ExpClass),
        4 => typeof(BoxedSeqStruct),
        5 => typeof(string),
        6 => typeof(AutoCharStruct),
        _ => null,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object PickObject(int i) => i switch
    {
        1 => new SeqClass { Tag = 7, Count = 42, Flag = true, Ansi = "abc", Utf8 = "u8-café" },
        2 => new ExpClass { First = 99, Ratio = 3.5, Label = "exp" },
        3 => new BoxedSeqStruct { X = 11, Ok = true, Note = "boxed" },
        _ => null,
    };

    static void Main()
    {
        int p = IntPtr.Size;
        int seqSize = p == 8 ? 32 : 20;
        int derivedSeqSize = p == 8 ? 40 : 24;
        Console.WriteLine("sizes ok: "
            + (Marshal.SizeOf(PickType(1)) == seqSize) + " "
            + (Marshal.SizeOf(PickType(2)) == derivedSeqSize) + " "
            + (Marshal.SizeOf(PickType(3)) == 32) + " "
            + (Marshal.SizeOf(PickType(4)) == 8 + p) + " "
            + (Marshal.SizeOf(PickType(6)) == 8));

        SeqClass nonSealed = (SeqClass)PickObject(1);
        Console.WriteLine("nonSealed size ok: "
            + (Marshal.SizeOf<SeqClass>(nonSealed) == seqSize) + " "
            + (Marshal.SizeOf((object)nonSealed) == seqSize));

        IntPtr mem = Marshal.AllocHGlobal(128);
        try
        {
            Marshal.StructureToPtr(nonSealed, mem, false);
            var read1 = (SeqClass)Marshal.PtrToStructure(mem, PickType(1));
            Console.WriteLine($"read1: {read1.Tag} {read1.Count} {read1.Flag} {read1.Ansi} {read1.Utf8}");

            var target = new SeqClass();
            Marshal.PtrToStructure(mem, (object)target);
            Console.WriteLine($"fill: {target.Tag} {target.Count} {target.Flag} {target.Ansi} {target.Utf8}");

            // fDeleteOld = true frees prior CoTaskMem strings before overwriting.
            var replacement = new SeqClass { Tag = 8, Count = 100, Flag = false, Ansi = "next", Utf8 = "two" };
            Marshal.StructureToPtr(replacement, mem, true);
            var read2 = Marshal.PtrToStructure<SeqClass>(mem);
            Console.WriteLine($"read2: {read2.Tag} {read2.Count} {read2.Flag} {read2.Ansi} {read2.Utf8}");
            Marshal.DestroyStructure(mem, PickType(1));

            object boxed = PickObject(3);
            Marshal.StructureToPtr(boxed, mem, false);
            var boxedRead = (BoxedSeqStruct)Marshal.PtrToStructure(mem, PickType(4));
            Console.WriteLine($"boxedRead: {boxedRead.X} {boxedRead.Ok} {boxedRead.Note}");
            Marshal.DestroyStructure<BoxedSeqStruct>(mem);

            object exp = PickObject(2);
            Marshal.StructureToPtr(exp, mem, false);
            var expRead = (ExpClass)Marshal.PtrToStructure(mem, typeof(ExpClass));
            Console.WriteLine($"exp: {expRead.First} {expRead.Ratio.ToString(CultureInfo.InvariantCulture)} {expRead.Label}");
            Marshal.DestroyStructure<ExpClass>(mem);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }

        // Non-marshalable runtime/generic types and boxed struct PtrToStructure(IntPtr, object) must refuse cleanly.
        try { Marshal.SizeOf(PickType(5)); }
        catch (ArgumentException ex) { Console.WriteLine($"nonMarshalable: {ex.GetType().Name}"); }
        try { Marshal.SizeOf<GenericPair<int>>(); }
        catch (ArgumentException ex) { Console.WriteLine($"generic<T>: {ex.GetType().Name}"); }
        try { Marshal.PtrToStructure(new IntPtr(1), PickObject(3)); }
        catch (ArgumentException ex) { Console.WriteLine($"boxFill: {ex.GetType().Name} param={ex.ParamName}"); }

        // Auto-char struct layout rounds cleanly.
        var ac = new AutoCharStruct { Id = 5, Letter = 'Z' };
        IntPtr acMem = Marshal.AllocHGlobal(Marshal.SizeOf<AutoCharStruct>());
        try
        {
            Marshal.StructureToPtr(ac, acMem, false);
            var ac2 = Marshal.PtrToStructure<AutoCharStruct>(acMem);
            Console.WriteLine($"autoChar: {ac2.Id} {ac2.Letter}");
        }
        finally
        {
            Marshal.FreeHGlobal(acMem);
        }

        // GetExceptionForHR / ThrowExceptionForHR / COMException.
        Console.WriteLine("hr0 null: " + (Marshal.GetExceptionForHR(0) == null));
        Console.WriteLine("E_NOTIMPL: " + Marshal.GetExceptionForHR(unchecked((int)0x80004001)).GetType().Name);
        Console.WriteLine("E_OUTOFMEMORY: " + Marshal.GetExceptionForHR(unchecked((int)0x8007000E)).GetType().Name);
        var com = Marshal.GetExceptionForHR(unchecked((int)0x80040154));
        Console.WriteLine($"COMException: {com is COMException} hr=0x{com.HResult:X8}");
        try { Marshal.ThrowExceptionForHR(unchecked((int)0x80004002)); }
        catch (InvalidCastException ex) { Console.WriteLine($"throwHR: {ex.GetType().Name} hr=0x{ex.HResult:X8}"); }
    }
}
