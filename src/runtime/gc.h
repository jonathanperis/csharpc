// csrt garbage collector — conservative, non-moving mark-sweep. See gc.c.
#ifndef CSRT_GC_H
#define CSRT_GC_H

#include "csrt_pthread.h"
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/// Number of small-object size classes (must match k_size_classes in gc.c).
#define CSRT_GC_NUM_CLASSES 30

/// A managed thread as the collector sees it (registry entry).
typedef struct csrt_GcThread csrt_GcThread;
struct csrt_GcThread {
    csrt_GcThread* next;
    pthread_t thread;
    int state;                  // starting / running
    void* stack_bottom;         // highest address of the stack
    void* volatile stack_top;   // recorded while stopped
    uintptr_t tls_lo, tls_hi;   // static TLS block of the executable
    void* cache;                // the thread's allocation caches
    void* managed;              // GC root: the System.Threading.Thread object
    uint64_t claimed[CSRT_GC_NUM_CLASSES]; // bits claimed from each cache's word_base (protect_caches / concurrent initial mark)
#ifdef _WIN32
    void* handle;               // HANDLE for SuspendThread / GetThreadContext
    void* context;              // CONTEXT: the registers of the stopped thread (scanned as roots)
#endif
#ifdef __ANDROID__
    void* emutls;               // thread's csrt_EmutlsThread (GC-scanned emulated TLS)
    void* log;                  // thread's ThreadLog, so foreign_thread_exit avoids touching TLS
#endif
};

// Thread registration: the creator prepares an entry (rooting `managed`), the new thread attaches
// itself before touching the managed heap and detaches before it exits.
csrt_GcThread* csrt_gc_thread_prepare(void* managed);
void csrt_gc_thread_attach(csrt_GcThread* t);
void csrt_gc_thread_detach(void);
void csrt_gc_thread_abandon(csrt_GcThread* t);
void csrt_gc_attach_native_thread(void);  // an export entered on a host thread (NativeLib): register it (gc.c)
bool csrt_gc_is_multithreaded(void);

void csrt_gc_init(void);
void csrt_gc_shutdown(void);

// Returns zeroed memory of at least `size` bytes, 8-byte aligned (16-byte aligned when `size` is a multiple of 16), or NULL when out of memory.
void* csrt_gc_alloc(size_t size);

// Like csrt_gc_alloc, but small blocks are NOT zeroed: only for objects the caller fully
// initializes and the collector never scans (strings, primitive arrays it then fills).
void* csrt_gc_alloc_noclear(size_t size);

// System.GC.Collect() / System.GC.Collect(int) / System.GC.GetTotalMemory(bool) / NoGCRegion.
void csrt_gc_collect(void);
void csrt_gc_collect_gen(int32_t generation);
int64_t csrt_gc_total_memory(void);
int32_t csrt_gc_start_no_gc_region(int64_t total_size, int32_t disallow_full_blocking);
int32_t csrt_gc_end_no_gc_region(void);
int32_t csrt_gc_no_gc_region_state(void);

// The timer thread's periodic call (async.c): free heap pages back to the OS once allocation is quiet.
void csrt_gc_idle_trim(void);

#if defined(CSRT_GC_NURSERY_DEFAULT)
#ifndef CSRT_PRESERVE_MOST
#if defined(__clang__) && (defined(__x86_64__) || defined(__aarch64__))
#define CSRT_PRESERVE_MOST __attribute__((preserve_most))
#else
#define CSRT_PRESERVE_MOST
#endif
#endif
// Generational write barrier (ADR 0004): dirty the card for `slot`, then store `value`.
// The compiler emits this instead of a plain store for heap reference writes. Dirty-before-store
// so a stop-the-world suspend between the two steps cannot hide a young pointer in an old object.
CSRT_PRESERVE_MOST void csrt_gc_write(void** slot, void* value);
// Dirty every card covering [start, start+n): bulk reference copies (Array.Copy).
CSRT_PRESERVE_MOST void csrt_gc_cards_dirty(void* start, size_t n);
// Coroutine frames are written without barriers (LLVM spills): minors scan every live one instead.
void csrt_gc_remember(void* obj);
bool csrt_gc_remembered_object(const void* obj);  // async.c: is this object a frame (a task or iterator frame)?
#endif

#endif
