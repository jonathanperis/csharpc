#:property AllowUnsafeBlocks=true
// Reverse-P/Invoke delegates with strings (Ansi/UTF8/Unicode), out/ref string, LPArray(SizeParamIndex),
// untyped Delegate/MulticastDelegate lookup, SetLastError on forward delegates, Delegate return, and Decimal ABI.
using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
delegate bool StringCheckDelegate(string s);

[UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
delegate bool OutUtf8Delegate([MarshalAs(UnmanagedType.LPUTF8Str)] out string s);

[UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
delegate bool RefUniDelegate(ref string s);

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
delegate int SumArrayDelegate([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] int[] arr, IntPtr len);

[UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
delegate int SetErrForwardDelegate(int code);

delegate decimal DecOpDelegate(decimal a, decimal b);
delegate StringCheckDelegate GetCallbackDelegate(int mode);

unsafe class P
{
    [UnmanagedCallersOnly]
    static int NativeCheckUtf8(byte* p)
    {
        if (p == null) return 0;
        int n = 0;
        while (p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n) == "Hello Reverse!" ? 1 : 0;
    }

    [UnmanagedCallersOnly]
    static int NativeOutUtf8(byte** outPtr)
    {
        byte[] msg = "FromNativeUTF8"u8.ToArray();
        byte* buf = (byte*)Marshal.AllocCoTaskMem(msg.Length + 1);
        for (int i = 0; i < msg.Length; i++) buf[i] = msg[i];
        buf[msg.Length] = 0;
        outPtr[0] = buf;
        return 1;
    }

    [UnmanagedCallersOnly]
    static int NativeRefUni(char** refPtr)
    {
        string incoming = Marshal.PtrToStringUni((IntPtr)refPtr[0]);
        Marshal.FreeCoTaskMem((IntPtr)refPtr[0]);
        refPtr[0] = (char*)Marshal.StringToCoTaskMemUni(incoming + "+Native");
        return 1;
    }

    [UnmanagedCallersOnly]
    static int NativeSum(int* p, nint n)
    {
        int total = 0;
        for (int i = 0; i < (int)n; i++) total += p[i];
        return total;
    }

    [UnmanagedCallersOnly]
    static decimal NativeDecAdd(decimal a, decimal b) => a + b;

    static void Main()
    {
        // Reverse P/Invoke: string parameter
        StringCheckDelegate sc = s => s == "Hello Reverse!";
        IntPtr scPtr = Marshal.GetFunctionPointerForDelegate(sc);
        byte[] hello = "Hello Reverse!\0"u8.ToArray();
        fixed (byte* hp = hello)
            Console.WriteLine("rev str: " + ((delegate* unmanaged<byte*, int>)scPtr)(hp));

        // Untyped Delegate GetFunctionPointerForDelegate
        Delegate untyped = sc;
        Console.WriteLine("untyped same: " + (Marshal.GetFunctionPointerForDelegate(untyped) == scPtr));

        // Forward wrapping NativeCheckUtf8 as StringCheckDelegate
        var fwdCheck = Marshal.GetDelegateForFunctionPointer<StringCheckDelegate>((IntPtr)(delegate* unmanaged<byte*, int>)&NativeCheckUtf8);
        Console.WriteLine("fwd str: " + fwdCheck("Hello Reverse!") + " " + fwdCheck("Other"));

        // Reverse P/Invoke: out UTF8 string
        OutUtf8Delegate outDel = (out string s) => { s = "café-out"; return true; };
        IntPtr outPtrFn = Marshal.GetFunctionPointerForDelegate(outDel);
        byte* nativeOut = null;
        int ok = ((delegate* unmanaged<byte**, int>)outPtrFn)(&nativeOut);
        string decoded = Marshal.PtrToStringUTF8((IntPtr)nativeOut);
        Marshal.FreeCoTaskMem((IntPtr)nativeOut);
        Console.WriteLine($"rev out utf8: {ok} {decoded}");

        // Forward: out UTF8 string
        var fwdOut = Marshal.GetDelegateForFunctionPointer<OutUtf8Delegate>((IntPtr)(delegate* unmanaged<byte**, int>)&NativeOutUtf8);
        fwdOut(out string gotOut);
        Console.WriteLine($"fwd out utf8: {gotOut}");

        // Forward: ref Unicode string
        var fwdRef = Marshal.GetDelegateForFunctionPointer<RefUniDelegate>((IntPtr)(delegate* unmanaged<char**, int>)&NativeRefUni);
        string sRef = "Seed";
        fwdRef(ref sRef);
        Console.WriteLine($"fwd ref uni: {sRef}");

        // Reverse P/Invoke: LPArray(SizeParamIndex)
        SumArrayDelegate sumDel = (arr, len) =>
        {
            if (arr == null) return -1;
            int s = 0;
            for (int i = 0; i < arr.Length; i++) s += arr[i];
            return s + (int)len;
        };
        IntPtr sumPtr = Marshal.GetFunctionPointerForDelegate(sumDel);
        int* natArr = stackalloc int[4] { 10, 20, 30, 40 };
        Console.WriteLine("rev arr: " + ((delegate* unmanaged<int*, nint, int>)sumPtr)(natArr, 4)
            + " null=" + ((delegate* unmanaged<int*, nint, int>)sumPtr)(null, 0));

        // Forward: LPArray(SizeParamIndex)
        var fwdSum = Marshal.GetDelegateForFunctionPointer<SumArrayDelegate>((IntPtr)(delegate* unmanaged<int*, nint, int>)&NativeSum);
        Console.WriteLine("fwd arr: " + fwdSum([1, 2, 3, 4, 5], 5));

        // Reverse P/Invoke returning a Delegate
        GetCallbackDelegate getCb = m => m == 1 ? sc : null;
        IntPtr getCbPtr = Marshal.GetFunctionPointerForDelegate(getCb);
        byte* returnedFnPtr = (byte*)((delegate* unmanaged<int, IntPtr>)getCbPtr)(1);
        Console.WriteLine("rev ret del: " + (returnedFnPtr == (byte*)scPtr));
        var viaRet = Marshal.GetDelegateForFunctionPointer<StringCheckDelegate>((IntPtr)returnedFnPtr);
        Console.WriteLine("call ret del: " + viaRet("Hello Reverse!"));

        // Decimal ABI via UnmanagedCallersOnly + Forward Delegate
        var decDel = Marshal.GetDelegateForFunctionPointer<DecOpDelegate>((IntPtr)(delegate* unmanaged<decimal, decimal, decimal>)&NativeDecAdd);
        Console.WriteLine("dec: " + decDel(new decimal(100, 2, 0, false, 1), new decimal(50, 3, 0, false, 1)).ToString(CultureInfo.InvariantCulture));

        GC.KeepAlive(sc);
        GC.KeepAlive(outDel);
        GC.KeepAlive(sumDel);
        GC.KeepAlive(getCb);
    }
}
