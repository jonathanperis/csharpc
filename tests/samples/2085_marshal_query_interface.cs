#:property AllowUnsafeBlocks=true
// Regression sample for System.Runtime.InteropServices.Marshal.QueryInterface(IntPtr, in Guid, out IntPtr).
// Checks ArgumentNullException for IntPtr.Zero and native COM IUnknown vtable slot 0 dispatch.
using System;
using System.Runtime.InteropServices;

static unsafe class Program
{
    private static readonly Guid s_targetGuid = new("11223344-5566-7788-99aa-bbccddeeff00");
    private static readonly Guid s_otherGuid = new("deadbeef-1234-5678-90ab-cdef01234567");

    [UnmanagedCallersOnly]
    private static int FakeQueryInterface(nint self, Guid* iid, nint* ppv)
    {
        if (*iid == s_targetGuid)
        {
            *ppv = self + 0x10;
            return 0;
        }
        *ppv = 0;
        return unchecked((int)0x80004002);
    }

    static void Main()
    {
        try
        {
            Marshal.QueryInterface(IntPtr.Zero, in s_targetGuid, out _);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"null: {ex.GetType().Name}: {ex.Message}");
        }

        nint* vtable = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
        nint* obj = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
        try
        {
            vtable[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&FakeQueryInterface;
            obj[0] = (nint)vtable;

            IntPtr ppv = (IntPtr)0x1234;
            int hrOk = Marshal.QueryInterface((IntPtr)obj, in s_targetGuid, out ppv);
            Console.WriteLine($"match: hr=0x{hrOk:X8}, ppvOffset={(long)ppv - (long)obj}");

            ppv = (IntPtr)0x5678;
            int hrFail = Marshal.QueryInterface((IntPtr)obj, in s_otherGuid, out ppv);
            Console.WriteLine($"mismatch: hr=0x{hrFail:X8}, ppvZero={ppv == IntPtr.Zero}");
        }
        finally
        {
            NativeMemory.Free(obj);
            NativeMemory.Free(vtable);
        }
    }
}
