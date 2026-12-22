// I/O completion ports on Windows (ADR 0024, addendum "I/O completion ports", #441).
//
// The Windows builds of CoreLib's overlapped I/O (SafeFileHandle, RandomAccess, ThreadPoolBoundHandle) and of System.Net.Sockets
// complete their operations through an I/O completion port. CoreLib takes the Windows thread pool's path (the slicer folds
// ThreadPool.UseWindowsThreadPool to true), whose kernel32 thread-pool I/O objects (CreateThreadpoolIo, StartThreadpoolIo,
// CancelThreadpoolIo, CloseThreadpoolIo) are csharpc's contract: Windows would call their callbacks on its own pool's threads, which
// csharpc's collector does not know, so these run them on csharpc's thread pool instead. The C# side binds the framework's P/Invokes
// to these functions by name (corelib/UpstreamThreadPoolIo.cs).
//
// One completion port serves the process. One poller thread (a csharpc background thread) dequeues packets in batches
// (GetQueuedCompletionStatusEx) and hands each to csharpc's thread pool (async.c, csrt_pool_queue_io; a program without overlapped
// I/O links none of this), so a callback that blocks never
// stops the dequeueing; .NET's own pool hands completions to its workers the same way. A worker that ran the completion of a bulk
// transfer waits in the port itself instead (async.c), so that the kernel hands it the next one without a thread in between, as it does to
// the Windows thread pool's workers; the port releases the thread that waited last first, and the poller takes whatever no worker waits for. A completion runs without an execution-context
// flow (the managed callback restores the operation's own, as in .NET).
//
// Packets are told apart by their completion key, which only this file hands out: the address of an IoKey, whose kind says how to run it.
//   - KEY_TPIO, a thread-pool I/O object: the packet is the completion of an operation on a bound handle. Its result and byte count are
//     the OVERLAPPED's IO_STATUS_BLOCK (Internal, InternalHigh), an NTSTATUS mapped to the Win32 error GetQueuedCompletionStatus would
//     return (RtlNtStatusToDosError for a failure, 0 for success or an informational status), as .NET's IOCP poller reads it.
//   - KEY_ROUTINE / KEY_CONTEXT, a forwarded completion routine: some Windows APIs complete by calling a routine on a thread of their
//     own (GetAddrInfoExW's LPLOOKUPSERVICE_COMPLETION_ROUTINE, DnsQueryEx's and NotifyStableUnicastIpAddressTable's callbacks). The
//     framework's IL passes an [UnmanagedCallersOnly] method there; csharpc passes a routine of this file instead, which only posts a
//     packet to the port, and the managed method runs on a pool thread when the packet is dequeued, with the arguments Windows gave.
//
// Lifetimes (each record is freed exactly once, after the last packet that can name it has run):
//   - A thread-pool I/O object holds one reference for CreateThreadpoolIo's caller (dropped by CloseThreadpoolIo) and one per started
//     operation (dropped by its completion, or by CancelThreadpoolIo when the operation failed without queueing one).
//   - A routine record (one operation, KEY_ROUTINE) is freed after its packet ran, or by csrt_iocp_routine_abandon when the call did not
//     pend (the routine is then never called).
//   - A context record holds one reference for its registration and one per posted packet. A one-shot registration (DnsQueryEx) drops
//     its reference after its packet ran; a repeating one (NotifyStableUnicastIpAddressTable) when it is cancelled (CancelMibChangeNotify2
//     returns only once no routine call is running or will start) or when the call did not pend.
//
// Security: the records are native memory of this file; their addresses are the completion keys, which nothing else can post (the
// port's handle never leaves this file). A forwarded routine runs on a thread csharpc does not know and therefore touches no managed
// state: it writes into its record and posts. Nothing here allocates managed memory or holds a lock across a callback.
#include "csrt.h"

#ifdef _WIN32
#include "csrt_pthread.h"
#include <stdlib.h>
#include <windows.h>

bool csrt_start_background_thread(void (*loop)(void));  // threads.c
void csrt_pool_queue_io(const csrt_PoolPort* port, void* key, void* packet);  // async.c
void csrt_pool_wake_returned(void);
void csrt_os_thread_name(const char* name);
void* csrt_call_catching_void(void (*fn)(void*), void* arg);
_Noreturn void csrt_unhandled_exception(void* exception);
ULONG WINAPI RtlNtStatusToDosError(LONG status);          // ntdll

enum { KEY_TPIO = 1, KEY_ROUTINE = 2, KEY_CONTEXT = 3 };

typedef struct { uint32_t kind; } IoKey;

// kernel32's PTP_WIN32_IO_CALLBACK: (instance, context, overlapped, result, bytes transferred, io).
typedef void (*TpIoCallback)(void*, void*, void*, uint32_t, uintptr_t, void*);
typedef struct {
    IoKey key;
    volatile LONG references;
    TpIoCallback callback;
    void* context;
} TpIo;

// LPLOOKUPSERVICE_COMPLETION_ROUTINE: (error, bytes, overlapped).
typedef void (*OverlappedRoutine)(uint32_t, uint32_t, OVERLAPPED*);
typedef struct {
    IoKey key;
    OVERLAPPED overlapped;  // what Windows is given in place of the caller's
    OVERLAPPED* caller;     // the caller's, passed back to its routine
    OverlappedRoutine callback;
    uint32_t error, bytes;
} Routine;

// DNS_QUERY_COMPLETION_ROUTINE, PSTABLE_UNICAST_IPADDRESS_TABLE_CALLBACK: (context, argument).
typedef void (*ContextRoutine)(void*, void*);
typedef struct Context {
    IoKey key;
    volatile LONG references;
    ContextRoutine callback;
    void* context;
    bool one_shot;
    HANDLE handle;          // the registration's cancel handle, once bound
    struct Context* next;   // bound registrations
    unsigned char extra[];  // caller-owned bytes that live as long as the record (a copied request), pointer-aligned
} Context;

static pthread_once_t s_once = PTHREAD_ONCE_INIT;
static HANDLE s_port;
static SRWLOCK s_bound_lock = SRWLOCK_INIT;
static Context* s_bound;

static bool dispatch(void* key, void* packet);

// A completion that moved at least this much: more transfers like it keep the CPUs busy copying, so a thread that polls for work, or one more
// thread switch, costs them time. Below it (requests, replies) a polling worker takes the next packet sooner than a sleeping one.
enum { BULK_BYTES = 16384 };

static bool port_wait(void** key, void** packet) {
    OVERLAPPED_ENTRY entry;
    ULONG count = 0;
    // Fails only when the port is gone (never, while the process runs).
    while (!GetQueuedCompletionStatusEx(s_port, &entry, 1, &count, INFINITE, FALSE) || count == 0) SwitchToThread();
    *key = (void*)entry.lpCompletionKey;
    *packet = entry.lpOverlapped;
    return *key != NULL;
}

static bool port_wake(void) { return PostQueuedCompletionStatus(s_port, 0, 0, NULL); }

static const csrt_PoolPort s_pool_port = { dispatch, port_wait, port_wake };

static void poll_loop(void) {
    csrt_os_thread_name(".NET IOCP Poller");
    OVERLAPPED_ENTRY entries[64];
    for (;;) {
        ULONG count = 0;
        // Fails only when the port is gone (never, while the process runs) or with nothing dequeued.
        if (!GetQueuedCompletionStatusEx(s_port, entries, 64, &count, INFINITE, FALSE)) continue;
        for (ULONG i = 0; i < count; i++)
            if (entries[i].lpCompletionKey) csrt_pool_queue_io(&s_pool_port, (void*)entries[i].lpCompletionKey, entries[i].lpOverlapped);
            else csrt_pool_wake_returned();  // meant for a worker in the port
    }
}

static void port_init(void) {
    // The pool decides how many of its threads run; the port releases any that wait.
    HANDLE port = CreateIoCompletionPort(INVALID_HANDLE_VALUE, NULL, 0, 0x7FFF);
    if (!port) return;
    s_port = port;
    if (!csrt_start_background_thread(poll_loop)) {
        CloseHandle(port);
        s_port = NULL;
    }
}

/// The process's completion port, created with its poller on first use; NULL (and the thread's last error) if that failed.
static HANDLE port(void) {
    pthread_once(&s_once, port_init);
    if (!s_port) SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return s_port;
}

static void tpio_release(TpIo* io) {
    if (InterlockedDecrement(&io->references) == 0) free(io);
}

static void context_release(Context* c) {
    if (InterlockedDecrement(&c->references) == 0) free(c);
}

// ---------------------------------------------------------------------------------------------
// Thread-pool I/O objects (kernel32's contract for CoreLib's IL)
// ---------------------------------------------------------------------------------------------

/// CreateThreadpoolIo: binds `file` to the port. NULL with the thread's last error if the port can't be made, or the handle is
/// invalid (ERROR_INVALID_HANDLE) or already bound to a port (ERROR_INVALID_PARAMETER): ThreadPoolBoundHandle turns both into .NET's
/// exceptions.
void* csrt_tpio_create(HANDLE file, void* callback, void* context) {
    HANDLE p = port();
    if (!p) return NULL;
    TpIo* io = malloc(sizeof *io);
    if (!io) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    io->key.kind = KEY_TPIO;
    io->references = 1;
    io->callback = (TpIoCallback)callback;
    io->context = context;
    if (!CreateIoCompletionPort(file, p, (ULONG_PTR)io, 0)) {
        DWORD error = GetLastError();
        free(io);
        SetLastError(error);
        return NULL;
    }
    return io;
}

/// StartThreadpoolIo: one more operation whose completion will name the object.
void csrt_tpio_start(void* io) { InterlockedIncrement(&((TpIo*)io)->references); }

/// CancelThreadpoolIo: the started operation failed without queueing a completion.
void csrt_tpio_cancel(void* io) { tpio_release(io); }

/// CloseThreadpoolIo: the caller's reference; the object lives on until its pending completions have run.
void csrt_tpio_close(void* io) { tpio_release(io); }

// ---------------------------------------------------------------------------------------------
// Forwarded completion routines
// ---------------------------------------------------------------------------------------------

// Run by Windows on a thread of its own: record the result and post. Nothing managed is touched.
static void WINAPI overlapped_routine(DWORD error, DWORD bytes, LPOVERLAPPED overlapped) {
    Routine* r = CONTAINING_RECORD(overlapped, Routine, overlapped);
    r->error = error;
    r->bytes = bytes;
    // A post fails only when the system is out of nonpaged memory: run the routine nowhere rather than on this thread.
    PostQueuedCompletionStatus(s_port, 0, (ULONG_PTR)r, NULL);
}

static void WINAPI context_routine(void* context, void* argument) {
    Context* c = context;
    InterlockedIncrement(&c->references);
    if (!PostQueuedCompletionStatus(s_port, 0, (ULONG_PTR)c, (LPOVERLAPPED)argument)) context_release(c);
}

/// Before a call that completes through an LPLOOKUPSERVICE_COMPLETION_ROUTINE (GetAddrInfoExW): the OVERLAPPED and routine to give
/// Windows in place of the caller's, so that `callback` runs on a pool thread with (error, bytes, caller). NULL (and the thread's last
/// error) if that can't be set up.
OVERLAPPED* csrt_iocp_routine_begin(OVERLAPPED* caller, void* callback, void** routine) {
    if (!port()) return NULL;
    Routine* r = calloc(1, sizeof *r);
    if (!r) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    r->key.kind = KEY_ROUTINE;
    r->caller = caller;
    r->callback = (OverlappedRoutine)callback;
    r->overlapped.hEvent = caller->hEvent;  // signaled by Windows on completion, as the caller's would be
    *routine = (void*)overlapped_routine;
    return &r->overlapped;
}

/// The call did not pend: Windows will not call the routine.
void csrt_iocp_routine_abandon(OVERLAPPED* ours) { free(CONTAINING_RECORD(ours, Routine, overlapped)); }

/// Before a call that completes through a (context, argument) routine (DnsQueryEx, NotifyStableUnicastIpAddressTable): the record to
/// give Windows as the context, with `routine`, so that `callback` runs on a pool thread with (context, argument). `extra` bytes, zeroed,
/// live as long as the record (*extra_out). NULL (and the thread's last error) if that can't be set up.
void* csrt_iocp_context_begin(void* callback, void* context, int32_t one_shot, size_t extra, void** routine, void** extra_out) {
    if (!port()) return NULL;
    if (extra > SIZE_MAX - sizeof(Context)) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    Context* c = calloc(1, sizeof *c + extra);
    if (!c) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    c->key.kind = KEY_CONTEXT;
    c->references = 1;
    c->callback = (ContextRoutine)callback;
    c->context = context;
    c->one_shot = one_shot != 0;
    *routine = (void*)context_routine;
    if (extra_out) *extra_out = c->extra;
    return c;
}

/// The registration is over: the call did not pend, or (repeating) its cancellation returned. Its packets still queued run first.
void csrt_iocp_context_end(void* record) { context_release(record); }

/// A pending repeating registration and the handle that cancels it (csrt_iocp_context_unbind finds it by that handle).
void csrt_iocp_context_bind(void* record, HANDLE handle) {
    Context* c = record;
    c->handle = handle;
    AcquireSRWLockExclusive(&s_bound_lock);
    c->next = s_bound;
    s_bound = c;
    ReleaseSRWLockExclusive(&s_bound_lock);
}

/// The registration bound to `handle`, unlinked, or NULL.
void* csrt_iocp_context_unbind(HANDLE handle) {
    AcquireSRWLockExclusive(&s_bound_lock);
    Context** at = &s_bound;
    while (*at && (*at)->handle != handle) at = &(*at)->next;
    Context* c = *at;
    if (c) *at = c->next;
    ReleaseSRWLockExclusive(&s_bound_lock);
    return c;
}

// ---------------------------------------------------------------------------------------------
// Running a packet on a pool thread
// ---------------------------------------------------------------------------------------------

typedef struct { IoKey* key; void* packet; } Call;

static void call_packet(void* p) {
    Call* call = p;
    switch (call->key->kind) {
        case KEY_TPIO: {
            TpIo* io = (TpIo*)call->key;
            OVERLAPPED* overlapped = call->packet;
            LONG status = (LONG)overlapped->Internal;
            uint32_t error = status >= 0 ? 0 : (uint32_t)RtlNtStatusToDosError(status);
            io->callback(NULL, io->context, overlapped, error, (uintptr_t)overlapped->InternalHigh, io);
            break;
        }
        case KEY_ROUTINE: {
            Routine* r = (Routine*)call->key;
            r->callback(r->error, r->bytes, r->caller);
            break;
        }
        case KEY_CONTEXT: {
            Context* c = (Context*)call->key;
            c->callback(c->context, call->packet);
            break;
        }
    }
}

/// A dequeued packet, on a pool thread (async.c's run_item). The managed callback is an [UnmanagedCallersOnly] method: an exception
/// that escapes it is unhandled, as in .NET.
static bool dispatch(void* key, void* packet) {
    Call call = { key, packet };
    bool bulk = call.key->kind == KEY_TPIO && ((OVERLAPPED*)packet)->InternalHigh >= BULK_BYTES;  // before the callback frees it
    void* exception = csrt_call_catching_void(call_packet, &call);
    switch (call.key->kind) {
        case KEY_TPIO: tpio_release((TpIo*)call.key); break;
        case KEY_ROUTINE: free(call.key); break;
        case KEY_CONTEXT: {
            Context* c = (Context*)call.key;
            if (c->one_shot) context_release(c);  // its registration ends with its one packet
            context_release(c);
            break;
        }
    }
    if (exception) csrt_unhandled_exception(exception);
    return bulk;
}
#endif
