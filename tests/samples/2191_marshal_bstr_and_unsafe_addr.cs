#:property AllowUnsafeBlocks=true
// Marshal.PtrToStringBSTR negative prefix throws OutOfMemoryException; UnsafeAddrOfPinnedArrayElement zero-extends negative index.
#nullable disable
using System;
using System.Runtime.InteropServices;

unsafe class Program
{
    static void Main()
    {
        try
        {
            Marshal.PtrToStringBSTR(IntPtr.Zero);
            Console.WriteLine("bstr null: ok");
        }
        catch (ArgumentNullException ex)
        {
            Console.WriteLine("bstr null: ArgumentNullException(" + ex.ParamName + ")");
        }

        IntPtr ok = Marshal.StringToBSTR("hello");
        try
        {
            Console.WriteLine("bstr ok: " + Marshal.PtrToStringBSTR(ok));
        }
        finally
        {
            Marshal.FreeBSTR(ok);
        }

        byte* fake = stackalloc byte[16];
        *(int*)fake = -2;
        try
        {
            Marshal.PtrToStringBSTR((IntPtr)(fake + 4));
            Console.WriteLine("bstr neg: ok");
        }
        catch (Exception ex)
        {
            Console.WriteLine("bstr neg: " + ex.GetType().Name);
        }

        int[] arr = new int[4];
        fixed (int* _ = arr)
        {
            IntPtr a0 = Marshal.UnsafeAddrOfPinnedArrayElement(arr, 0);
            IntPtr am1 = Marshal.UnsafeAddrOfPinnedArrayElement(arr, -1);
            long diff = (long)am1 - (long)a0;
            bool expected = IntPtr.Size == 8 ? diff == 17179869180L : diff == -4L;
            Console.WriteLine("unsafe addr(-1) match: " + expected);
        }
    }
}
