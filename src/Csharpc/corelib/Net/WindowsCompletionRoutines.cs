// Completion routines that Windows calls on threads of its own, for the Windows builds of System.Net.NameResolution and
// System.Net.NetworkInformation (#441). Three calls of that IL hand Windows an [UnmanagedCallersOnly] method: GetAddrInfoExW
// (Dns.GetHostAddressesAsync: an LPLOOKUPSERVICE_COMPLETION_ROUTINE), DnsQueryEx (DnsResolver: a DNS_QUERY_COMPLETION_ROUTINE) and
// NotifyStableUnicastIpAddressTable (IPGlobalProperties' Teredo wait: repeating until CancelMibChangeNotify2). Windows would run those
// methods on its own pool's threads, which csharpc's collector does not know. Each P/Invoke binds here by name ([RuntimeExport] with a
// "<library>!" trigger, ModuleCodeGen.PInvoke, for those assemblies only), and the call goes to Windows with a routine of the runtime's
// I/O completion port instead (runtime/iocp.c): that routine only posts a packet, and the framework's method runs on a csharpc pool
// thread with exactly the arguments Windows gave (ADR 0024's addendum "I/O completion ports" states the contract and the lifetimes).
// A call without a routine (the synchronous forms) goes to Windows unchanged.
#if CSHARPC_TARGET_WINDOWS
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    public static unsafe class WindowsCompletionRoutines
    {
        private const int WSA_IO_PENDING = 997, WSA_NOT_ENOUGH_MEMORY = 8;
        private const int ERROR_IO_PENDING = 997, ERROR_NOT_ENOUGH_MEMORY = 8, ERROR_NOT_SUPPORTED = 50, ERROR_PROC_NOT_FOUND = 127;
        private const int DNS_REQUEST_PENDING = 9506, DNS_QUERY_REQUEST_VERSION1 = 1;

        [DllImport("__Internal", EntryPoint = "csrt_iocp_routine_begin")] private static extern NativeOverlapped* RoutineBegin(NativeOverlapped* caller, void* callback, void** routine);
        [DllImport("__Internal", EntryPoint = "csrt_iocp_routine_abandon")] private static extern void RoutineAbandon(NativeOverlapped* ours);
        [DllImport("__Internal", EntryPoint = "csrt_iocp_context_begin")] private static extern void* ContextBegin(void* callback, void* context, int oneShot, nuint extra, void** routine, void** extraOut);
        [DllImport("__Internal", EntryPoint = "csrt_iocp_context_end")] private static extern void ContextEnd(void* record);
        [DllImport("__Internal", EntryPoint = "csrt_iocp_context_bind")] private static extern void ContextBind(void* record, nint handle);
        [DllImport("__Internal", EntryPoint = "csrt_iocp_context_unbind")] private static extern void* ContextUnbind(nint handle);

        // Windows' own entry points, resolved from the System32 DLLs: a direct import would be the symbol this contract defines (the
        // corelib's ws2_32 imports bind by name at link time), so the contract would call itself.
        [DllImport("kernel32", EntryPoint = "LoadLibraryExW")] private static extern nint LoadLibraryExW(char* name, nint file, uint flags);
        [DllImport("kernel32", EntryPoint = "GetProcAddress")] private static extern void* GetProcAddress(nint module, byte* name);
        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;

        private static delegate* unmanaged<char*, char*, int, nint, void*, void**, nint, NativeOverlapped*, void*, nint*, int> s_getAddrInfoExW;
        private static delegate* unmanaged<DnsQueryRequest*, void*, void*, int> s_dnsQueryEx;
        private static delegate* unmanaged<int, nint*, void*, void*, nint*, uint> s_notifyStable;
        private static delegate* unmanaged<nint, uint> s_cancelMibChangeNotify2;

        /// <summary>The export, or null (the thread's last error says why); the module stays loaded, as .NET's DllImport keeps it.</summary>
        private static void* Export(string library, ReadOnlySpan<byte> name)
        {
            nint module;
            fixed (char* l = library) module = LoadLibraryExW(l, 0, LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (module == 0) return null;
            fixed (byte* n = name) return GetProcAddress(module, n);
        }

        private static int SystemGetAddrInfoExW(char* name, char* service, int nameSpace, nint nspId, void* hints, void** result, nint timeout,
            NativeOverlapped* overlapped, void* routine, nint* handle)
        {
            if (s_getAddrInfoExW == null) s_getAddrInfoExW = (delegate* unmanaged<char*, char*, int, nint, void*, void**, nint, NativeOverlapped*, void*, nint*, int>)Export("ws2_32.dll", "GetAddrInfoExW\0"u8);
            if (s_getAddrInfoExW == null) return ERROR_PROC_NOT_FOUND; // never on the Windows versions .NET 11 supports
            return s_getAddrInfoExW(name, service, nameSpace, nspId, hints, result, timeout, overlapped, routine, handle);
        }

        private static int SystemDnsQueryEx(DnsQueryRequest* request, void* result, void* cancel)
        {
            if (s_dnsQueryEx == null) s_dnsQueryEx = (delegate* unmanaged<DnsQueryRequest*, void*, void*, int>)Export("dnsapi.dll", "DnsQueryEx\0"u8);
            if (s_dnsQueryEx == null) return ERROR_PROC_NOT_FOUND; // never on the Windows versions .NET 11 supports
            return s_dnsQueryEx(request, result, cancel);
        }

        private static uint SystemNotifyStableUnicastIpAddressTable(int family, nint* table, void* callback, void* context, nint* handle)
        {
            if (s_notifyStable == null) s_notifyStable = (delegate* unmanaged<int, nint*, void*, void*, nint*, uint>)Export("iphlpapi.dll", "NotifyStableUnicastIpAddressTable\0"u8);
            if (s_notifyStable == null) return ERROR_PROC_NOT_FOUND; // never on the Windows versions .NET 11 supports
            return s_notifyStable(family, table, callback, context, handle);
        }

        private static uint SystemCancelMibChangeNotify2(nint handle)
        {
            if (s_cancelMibChangeNotify2 == null) s_cancelMibChangeNotify2 = (delegate* unmanaged<nint, uint>)Export("iphlpapi.dll", "CancelMibChangeNotify2\0"u8);
            if (s_cancelMibChangeNotify2 == null) return ERROR_PROC_NOT_FOUND; // never on the Windows versions .NET 11 supports
            return s_cancelMibChangeNotify2(handle);
        }

        /// <summary>DNS_QUERY_REQUEST, version 1 (windns.h), the one System.Net.NameResolution passes.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct DnsQueryRequest
        {
            public uint Version;
            public char* QueryName;
            public ushort QueryType;
            public ulong QueryOptions;
            public void* DnsServerList;
            public uint InterfaceIndex;
            public void* Callback;
            public void* Context;
        }

        // The runtime's bookkeeping frees memory: it must not change the error the framework's stub reads after the call (SetLastError).
        private static void AbandonKeepingError(NativeOverlapped* ours)
        {
            int error = Marshal.GetLastSystemError();
            RoutineAbandon(ours);
            Marshal.SetLastSystemError(error);
        }

        private static void EndKeepingError(void* record)
        {
            int error = Marshal.GetLastSystemError();
            ContextEnd(record);
            Marshal.SetLastSystemError(error);
        }

        [RuntimeExport("GetAddrInfoExW", "ws2_32.dll!GetAddrInfoExW")]
        public static int GetAddrInfoExW(char* name, char* service, int nameSpace, nint nspId, void* hints, void** result, nint timeout,
            NativeOverlapped* overlapped, void* routine, nint* handle)
        {
            if (overlapped == null || routine == null) return SystemGetAddrInfoExW(name, service, nameSpace, nspId, hints, result, timeout, overlapped, routine, handle);
            void* forwarder;
            NativeOverlapped* ours = RoutineBegin(overlapped, routine, &forwarder);
            if (ours == null) return WSA_NOT_ENOUGH_MEMORY;
            int status = SystemGetAddrInfoExW(name, service, nameSpace, nspId, hints, result, timeout, ours, forwarder, handle);
            // Anything but WSA_IO_PENDING completed (or failed) synchronously: Windows will not call the routine.
            if (status != WSA_IO_PENDING) AbandonKeepingError(ours);
            return status;
        }

        [RuntimeExport("DnsQueryEx", "dnsapi.dll!DnsQueryEx")]
        public static int DnsQueryEx(void* request, void* result, void* cancel)
        {
            var caller = (DnsQueryRequest*)request;
            if (caller == null || caller->Callback == null) return SystemDnsQueryEx(caller, result, cancel);
            // The framework passes version 1; a later request layout is not copied blind (explicit, never reached by .NET 11's IL).
            if (caller->Version != DNS_QUERY_REQUEST_VERSION1) return ERROR_NOT_SUPPORTED;
            void* forwarder, extra;
            void* record = ContextBegin(caller->Callback, caller->Context, 1, (nuint)sizeof(DnsQueryRequest), &forwarder, &extra);
            if (record == null) return ERROR_NOT_ENOUGH_MEMORY;
            // A copy that lives until the completion has run, as the caller's request does.
            var copy = (DnsQueryRequest*)extra;
            *copy = *caller;
            copy->Callback = forwarder;
            copy->Context = record;
            int status = SystemDnsQueryEx(copy, result, cancel);
            if (status != DNS_REQUEST_PENDING) EndKeepingError(record);
            return status;
        }

        [RuntimeExport("NotifyStableUnicastIpAddressTable", "iphlpapi.dll!NotifyStableUnicastIpAddressTable")]
        public static uint NotifyStableUnicastIpAddressTable(int family, nint* table, void* callback, void* context, nint* handle)
        {
            if (callback == null) return SystemNotifyStableUnicastIpAddressTable(family, table, callback, context, handle);
            void* forwarder;
            void* record = ContextBegin(callback, context, 0, 0, &forwarder, null);
            if (record == null) return ERROR_NOT_ENOUGH_MEMORY;
            // Capture the returned cancel handle into a local and bind record before exposing *handle to the caller;
            // otherwise an immediate callback or CancelMibChangeNotify2 could race ahead of ContextBind and leak record.
            nint localHandle = 0;
            uint status = SystemNotifyStableUnicastIpAddressTable(family, table, forwarder, record, handle != null ? &localHandle : null);
            // Pending: the routine runs each time the table becomes stable, until CancelMibChangeNotify2 on *handle.
            if (status == ERROR_IO_PENDING)
            {
                ContextBind(record, localHandle);
                if (handle != null) *handle = localHandle;
            }
            else
            {
                if (handle != null) *handle = localHandle;
                EndKeepingError(record);
            }
            return status;
        }

        [RuntimeExport("CancelMibChangeNotify2", "iphlpapi.dll!CancelMibChangeNotify2")]
        public static uint CancelMibChangeNotify2(nint handle)
        {
            // Once it returns, no routine call is running or will start; the packets already posted still run, then the record is freed.
            uint status = SystemCancelMibChangeNotify2(handle);
            void* record = ContextUnbind(handle);
            if (record != null) ContextEnd(record);
            return status;
        }
    }
}
#endif
