// Kernel32's thread-pool I/O objects for the Windows CoreLib's overlapped I/O (#424, #441). SafeFileHandle and System.Net.Sockets'
// SafeSocketHandle bind an asynchronous handle with ThreadPoolBoundHandle, which, on the Windows thread pool's path NativeAOT takes there
// (the slicer folds ThreadPool.UseWindowsThreadPool to true), calls CreateThreadpoolIo with its [UnmanagedCallersOnly] completion
// callback, StartThreadpoolIo before each operation, CancelThreadpoolIo when one failed without queueing a completion, and
// CloseThreadpoolIo when the handle is released. Windows would run that callback on its own pool's threads, which csharpc's runtime does
// not attach to its GC; the C runtime's I/O completion port runs it on csharpc's thread pool instead (runtime/iocp.c, ADR 0024's
// addendum "I/O completion ports", which states the contract: threading, lifetimes, error mapping). Each P/Invoke of CoreLib's IL to
// those four entry points binds here by name ([RuntimeExport] with a "kernel32.dll!" trigger, ModuleCodeGen.PInvoke), the same way
// libSystem.Native's entry points bind to corelib/IO/SystemNative.cs. The callback receives what Windows passes: no callback instance,
// the context given to CreateThreadpoolIo, the OVERLAPPED, NO_ERROR or the operation's Win32 error, the bytes transferred, and the I/O
// object.
#if CSHARPC_TARGET_WINDOWS
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    /// <summary>
    /// ThreadPoolCallbackWrapper (the slice's references are redirected here): .NET marks a Windows thread-pool thread as a pool thread on
    /// entry and resets its name, priority and background state on exit. Here the completions run as csharpc thread-pool work items, on
    /// csharpc's pool threads, which treat them as any other work item.
    /// </summary>
    public struct UpstreamThreadPoolCallbackWrapper
    {
        public static UpstreamThreadPoolCallbackWrapper Enter() => default;

        public void Exit(bool resetThread) { }
    }

    public static unsafe class UpstreamThreadPoolIo
    {
        private const string Trigger = "kernel32.dll!";

        [DllImport("__Internal", EntryPoint = "csrt_tpio_create")] private static extern nint Create(nint file, void* callback, nint context);
        [DllImport("__Internal", EntryPoint = "csrt_tpio_start")] private static extern void Start(nint io);
        [DllImport("__Internal", EntryPoint = "csrt_tpio_cancel")] private static extern void Cancel(nint io);
        [DllImport("__Internal", EntryPoint = "csrt_tpio_close")] private static extern void Close(nint io);

        /// <summary>NULL with the thread's last error (an invalid handle, one already bound to a port), as kernel32's.</summary>
        [RuntimeExport("CreateThreadpoolIo", Trigger + "CreateThreadpoolIo")]
        public static nint CreateThreadpoolIo(nint fl, delegate* unmanaged<nint, nint, nint, uint, nuint, nint, void> pfnio, nint pv, nint pcbe) =>
            Create(fl, pfnio, pv);

        [RuntimeExport("StartThreadpoolIo", Trigger + "StartThreadpoolIo")]
        public static void StartThreadpoolIo(nint pio) => Start(pio);

        [RuntimeExport("CancelThreadpoolIo", Trigger + "CancelThreadpoolIo")]
        public static void CancelThreadpoolIo(nint pio) => Cancel(pio);

        [RuntimeExport("CloseThreadpoolIo", Trigger + "CloseThreadpoolIo")]
        public static void CloseThreadpoolIo(nint pio) => Close(pio);
    }
}
#endif
