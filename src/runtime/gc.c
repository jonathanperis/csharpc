// csrt garbage collector: conservative, non-moving, stop-the-world mark-sweep with an optional
// sticky nursery (docs/adr/0004-memory-management.md).
//
// Design:
//   * Small objects (<= 65552 bytes) live in 256 KiB chunks, aligned to their size, each serving a
//     single size class. A chunk starts with a header holding the per-slot "allocated" and "mark"
//     bitmaps, so any candidate pointer maps to (chunk, slot) with a mask, a hash lookup and a
//     division — interior pointers included.
//   * Allocation works directly on the allocated bitmap: each size class caches one 64-slot
//     bitmap word's free mask, and the fast path is ctz + clear-lowest-bit + multiply (no free
//     lists to thread or rebuild). A whole word is claimed at once; before marking, the unused
//     part of each claimed word is handed back. Sweeping is just `allocated &= marked`.
//   * Large objects get their own calloc'd block and are tracked in an array that is sorted at the
//     start of each collection, so candidate pointers are resolved by binary search. They are born
//     old: a minor collection finds young pointers in them only through the card table.
//   * Roots are scanned conservatively: the main thread's stack (with callee-saved registers
//     spilled by setjmp) and the writable segments (.data/.bss) of the main executable, which is
//     where the compiler puts static fields. Pointers outside the heap — e.g. string literals in
//     .rodata — are ignored. Every word of a reachable object is scanned conservatively, too.
//   * Nursery (opt-in via --gc-nursery / CSHARPC_GC_NURSERY=1, which compiles with
//     -DCSRT_GC_NURSERY_DEFAULT): small objects are allocated into young chunks. A minor
//     collection marks only young objects from stacks, statics, dirty old chunks/large objects
//     and remembered coroutine frames, then sweeps young chunks. Survivors stay in place but their
//     chunks are promoted to old (so old→young edges from this collection become old→old and cards
//     can be cleared). A major collection is today's full mark-sweep. CSRT_GC_NURSERY=0 disables
//     the nursery in a nursery-built binary. The default binary does not compile nursery/card code
//     in: barriers blow the async size budget and churn throughput drops (docs/adr/0004).
//   * Cards: per-chunk and per-large-object dirty bits (mmap heaps are sparse; a flat table over
//     [heap_min, heap_max) is not viable). csharpc turns heap reference stores into csrt_gc_write
//     (dirty, then store) and dirties before copies (ModuleCodeGen.WriteBarriers.cs); the runtime
//     uses CSRT_STORE_REF / CSRT_DIRTY (csrt.h). A minor runs every CSRT_GC_NURSERY_MB (32) MiB
//     of allocation; a major after 32 minors or once the heap doubles since the last major.
//     CSRT_GC_STRESS collections are minors too.
//
// Threads (docs/13-threading.md): every managed thread registers itself (stack bounds, TLS block,
// allocation cache). Allocation caches are thread-local, so the fast path stays lock-free; slow
// paths take one global lock. A collection stops the world with a signal handshake (as Boehm GC
// does): each mutator spills its registers in a signal handler, records its stack pointer, acks and
// sleeps in sigsuspend until the collector resumes it. While the world is stopped the collector
// never calls malloc/free, stdio or the dynamic loader (a stopped thread may hold their locks).
//
// Limitations: conservative scanning can retain garbage that happens to look like a pointer (so a
// finalizer may run later than precise .NET's, or never, for an object a stale word still names); empty chunks are kept mapped for reuse by any size class (with the thread pool, its
// timer thread gives their pages and other free slot pages back to the OS once allocation goes quiet).
// On native pthread targets, the atomic-bitmap work-stealing parallel marker is enabled by default
// and auto-engages on larger marks (docs/adr/0004-memory-management.md).
//
// Environment: CSRT_GC=0 disables collection; CSRT_GC_STATS=1 prints statistics at exit;
// CSRT_GC_STRESS=N collects on every N-th allocation (every allocation takes the slow path), a test
// mode for root discovery. CSRT_GC_PARALLEL=0 forces serial marking, =1 forces parallel marking,
// and CSRT_GC_MARK_THREADS caps the worker count.
//
// Platforms: root discovery is per object format. Linux (ELF) finds the data segments and the
// static TLS block with dl_iterate_phdr; macOS (Mach-O) walks the main image's load commands and
// finds each thread's thread-local block through a TLV descriptor (see the __APPLE__ blocks).
// Windows (PE/COFF) has no signals to stop threads with: the collector suspends each one with
// SuspendThread and reads its registers with GetThreadContext instead (see the _WIN32 blocks).
// WASI (wasm32) has one thread and no registers in memory: values the program keeps in wasm locals
// are invisible to a scan of linear memory, so csharpc spills every reference that is live across
// a call that may collect into a stack slot (src/Csharpc/Wasm/RootSpilling.cs; docs/adr/0011-wasm32.md),
// and the collector scans the linear-memory stack and the data segment (see the __wasi__ blocks).
#define _GNU_SOURCE
#define _WIN32_WINNT 0x0A00  // Windows 10 (GetCurrentThreadStackLimits)
#include "gc.h"
#include "csrt.h"

#include <errno.h>
#include "csrt_pthread.h"
#if defined(_WIN32)
#include <windows.h>
#include <io.h>
#elif defined(__APPLE__)
#include <dlfcn.h>
#include <mach/mach.h>
#include <mach-o/dyld.h>
#include <mach-o/loader.h>
#include <sys/sysctl.h>
#elif defined(__wasi__)
#include <unistd.h>
#else
#include <link.h>
#include <semaphore.h>
#include <sys/syscall.h>  // SYS_gettid: is the runtime initialized on the process's main thread?
#endif
#ifndef __wasi__
#include <setjmp.h>
#include <signal.h>
#endif
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#if defined(__GLIBC__)
#include <limits.h>
#include <malloc.h>  // malloc_trim, mallopt
#endif
#include <string.h>
#if !defined(_WIN32) && !defined(__wasi__)
#include <sys/mman.h>
#include <unistd.h>
#endif
#include <time.h>

#define CHUNK_SHIFT  18
#define CHUNK_SIZE   ((size_t)1 << CHUNK_SHIFT)
#define CHUNK_HEADER ((size_t)4096)
#if defined(__SANITIZE_ADDRESS__) || (defined(__has_feature) && __has_feature(address_sanitizer))
#define CSRT_ASAN 1
#else
#define CSRT_ASAN 0
#endif
// Nursery support is compiled only into --gc-nursery / CSHARPC_GC_NURSERY=1 binaries so the default
// runtime stays inside the size budgets (async is ~176 bytes under).
#if defined(CSRT_GC_NURSERY_DEFAULT)
#define CSRT_HAS_NURSERY 1
#else
#define CSRT_HAS_NURSERY 0
#endif
#if CSRT_HAS_NURSERY
// 512-byte bitmapped cards inside each chunk's 4096-byte header (512 bits = 64 bytes). Capping
// MAX_SLOTS at 248 * 64 (15,872, only affecting the 16-byte class by 1.6%) keeps Chunk <= 4096 bytes.
#define CARD_SHIFT   9
#define CARD_SIZE    ((size_t)1 << CARD_SHIFT)
#define CARD_WORDS   (CHUNK_SIZE / CARD_SIZE / 64)
#define MAX_SLOTS    (248 * 64)
#else
#define MAX_SLOTS    ((CHUNK_SIZE - CHUNK_HEADER) / 16)
#endif
#define LARGE_LIMIT  ((size_t)65552)
// Released slot pages (release_chunk) read as zero when touched again with Linux's MADV_DONTNEED and Windows'
// decommit + recommit; macOS's MADV_FREE_REUSABLE may leave their old contents.
#if defined(__APPLE__) || defined(__wasi__)
#define RELEASED_PAGES_READ_ZERO 0
#else
#define RELEASED_PAGES_READ_ZERO 1
#endif
#define MIN_TRIGGER  ((size_t)32 * 1024 * 1024)
// 16 MiB nursery on native 64-bit fits inside typical L3 caches, halves startup and steady-state minor
// frequency relative to 8 MiB, and still keeps minor pauses sub-millisecond with 512-byte cards;
// wasm32 stays at 8 MiB for its 32-bit address space.
#ifdef __wasi__
#define NURSERY_MIN  ((size_t)8 * 1024 * 1024)
#else
#define NURSERY_MIN  ((size_t)16 * 1024 * 1024)
#endif
// On 64-bit native targets (excluding ASan), reserve a contiguous 64 GiB virtual arena (PROT_NONE /
// MEM_RESERVE, 0 RSS for untouched space, committed per 256 KiB chunk on demand, halving down to
// 1 GiB if reservation fails) so marking and write barriers check chunk membership in two
// instructions instead of probing the chunk hash set.
#if !defined(__wasi__) && UINTPTR_MAX > 0xFFFFFFFFu && !CSRT_ASAN
#define CSRT_HAS_ARENA 1
#define ARENA_SIZE ((size_t)64 * 1024 * 1024 * 1024)
#define ARENA_MIN_SIZE ((size_t)1024 * 1024 * 1024)
#define ARENA_HUGE_SIZE ((size_t)2 * 1024 * 1024)
#define ARENA_HUGEPAGE_MIN_BYTES ((size_t)16 * 1024 * 1024)
#define ARENA_CHUNKS (ARENA_SIZE >> CHUNK_SHIFT)
#define ARENA_BITMAP_WORDS (ARENA_CHUNKS / 64)
#else
#define CSRT_HAS_ARENA 0
#endif
// Concurrent marking (--gc-concurrent, docs/adr/0020-concurrent-marking.md): native targets only, and not
// together with the nursery.
#if defined(CSRT_GC_CONCURRENT) && !defined(__wasi__) && !CSRT_HAS_NURSERY
#define CSRT_HAS_CONCURRENT 1
#else
#define CSRT_HAS_CONCURRENT 0
#endif
#if !defined(__wasi__) && !defined(_WIN32) && !defined(CSRT_GC_NO_PARALLEL_MARK)
#define CSRT_HAS_PARALLEL_MARK 1
#else
#define CSRT_HAS_PARALLEL_MARK 0
#endif
#define CALLOC_THRESHOLD ((size_t)128 * 1024)
#ifdef __clang__
#define CSRT_MINSIZE __attribute__((minsize))
#else
#define CSRT_MINSIZE
#endif
#define BYTE_POOL_OFFSET 17
#define BYTE_POOL_SLOTS  10

// On glibc, mallopt keeps blocks < 32 MiB in the coalescing arena; other native targets (Windows NT Heap > 508 KiB,
// macOS libmalloc medium/large) use a small bounded, zeroed-on-recycle cache for freed large blocks.
#ifndef CSRT_HAS_LARGE_CACHE
#if !defined(__GLIBC__) && !defined(__wasi__)
#define CSRT_HAS_LARGE_CACHE 1
#else
#define CSRT_HAS_LARGE_CACHE 0
#endif
#endif
#if CSRT_HAS_LARGE_CACHE
#define LARGE_CACHE_SLOTS 64
#define LARGE_CACHE_MAX   ((size_t)8 * 1024 * 1024)
#define LARGE_CACHE_ALIGN ((size_t)4096)
#ifdef _WIN32
// Windows NT Heap already reuses blocks <= 508 KiB; only larger blocks go straight to VirtualAlloc/VirtualFree.
#define LARGE_CACHE_MIN   ((size_t)512 * 1024)
#else
#define LARGE_CACHE_MIN   CALLOC_THRESHOLD
#endif
typedef struct { void* ptr; size_t size; } DeferredLarge;
// Pointers are stored bit-inverted so conservative scanning of .bss (g) never pins cached or recycled blocks alive.
typedef struct { uintptr_t ptr_inv; size_t size; } LargeCacheEntry;
#endif
// A new object, as the compiler sees it after the allocator is inlined (runtime LTO): an empty asm that
// ConcurrentBarrierElision.cs recognizes, after the optimizer, to drop the barriers of stores of objects
// that were held since they were allocated (they are marked whenever a cycle runs), and then removes.
#if CSRT_HAS_CONCURRENT || CSRT_HAS_NURSERY
#define FRESH(p) __asm__("/* csrt.fresh */" : "+r"(p))
#else
#define FRESH(p) ((void)0)
#endif

// 8-byte steps through 64 keep distinct small-object sizes (e.g. 24 B objects, 40 B StringBuilder
// chunks, 48 B char[16] buffers, 56 B Tasks) from aliasing in the same slabs; classes 12..29 add the
// 16-byte array header (16-byte-aligned, 272..65552 B) so 256 B..64 KiB byte[]/char[]/string slabs
// fit their exact classes instead of rounding up 18-49 % or falling through to malloc'd large objects.
static const uint32_t k_size_classes[30] = {16, 24, 32, 40, 48, 56, 64, 80, 96, 128, 160, 192, 272, 336, 400, 528, 784, 1040, 1552, 2064, 3088, 4112, 6160, 8208, 12304, 16400, 24592, 32784, 49168, 65552};
#define NUM_CLASSES (sizeof k_size_classes / sizeof k_size_classes[0])
_Static_assert(NUM_CLASSES == CSRT_GC_NUM_CLASSES, "size class count mismatch");

typedef struct Chunk Chunk;
struct Chunk {
    uint32_t object_size;  // 0 = empty chunk, available for any size class
    uint32_t slots;
    uint32_t live;         // live slots after the last sweep
    uint32_t size_class;
    uint32_t slot_magic;   // floor(2^35 / object_size) + 1: offset / object_size as a multiply (slot_of)
#if CSRT_HAS_NURSERY
    uint32_t old_live;     // sticky-marked old slots from the last sweep (for exact promotion accounting)
    uint8_t young;         // 1: has young allocations since last sweep (minor collections mark/sweep these)
    uint8_t old;           // 1: has sticky-marked old survivors (write barrier dirties cards here)
    uint8_t dirty;         // old→young card: set by the write barrier, cleared when scanned
    uint8_t remembered;    // may hold a coroutine frame: minors scan those objects (csrt_gc_remember)
#endif
#if CSRT_HAS_CONCURRENT
    uint8_t remembered;    // may hold a coroutine frame: the remark rescans those objects (csrt_gc_remember)
#endif
    uint8_t released;      // empty, and its slot pages were given back to the OS (release_chunk)
    uint8_t empty_age;     // collections this chunk has stayed empty (hysteresis before release_chunk)
    Chunk* next;           // all chunks
    Chunk* next_free;      // per-class list of chunks with free slots / list of empty chunks
#if CSRT_HAS_NURSERY
    Chunk* next_young;     // list of young chunks to sweep on the next minor GC
    uint64_t card_bits[CARD_WORDS];  // 512-byte dirty cards for old->young references
#endif
    uint64_t allocated[MAX_SLOTS / 64];
    uint64_t marked[MAX_SLOTS / 64];
};
_Static_assert(sizeof(Chunk) <= CHUNK_HEADER, "chunk header too large");

/// Per-thread allocation cache: one claimed bitmap word per size class. Only its owner writes it.
/// Kept at 16 bytes (power-of-2 stride) so fast-path `tl_cache[cls]` indexing is a shift and TLS
/// stays compact (on Windows PE, `.tls` is file-backed); `claimed` lives on `csrt_GcThread`.
typedef struct {
    uint64_t free_bits;   // unallocated slots of the claimed word: bit i -> word_base + i * size
    uint8_t* word_base;
} AllocCache;

// local-exec in an executable: TLS is a direct %fs-relative access (CSRT_TLS_MODEL, csrt.h).
#define CSRT_TLS _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL)))
static CSRT_TLS AllocCache tl_cache[NUM_CLASSES];

/// Shared per-class state (guarded by g.lock).
typedef struct {
    Chunk* chunk;         // chunk currently being claimed from
    size_t word;          // next bitmap word to look at in `chunk`
    Chunk* partial;       // other chunks of this class that have free slots
} SizeClass;

enum { THREAD_STARTING, THREAD_RUNNING };

static CSRT_TLS csrt_GcThread* tl_self;
static bool thread_alloc_active;
static CSRT_TLS size_t tl_allocated_claimed;
static CSRT_TLS bool tl_alloc_tracking_seen;

/// Seeds tl_allocated_claimed with pre-existing unused cache slots on the first observation after
/// GC.GetAllocatedBytesForCurrentThread() turns tracking on mid-process.
static inline void thread_alloc_seed_if_needed(void) {
    if (__builtin_expect(tl_alloc_tracking_seen, 1)) return;
    size_t unused = 0;
    for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
        uint64_t free_bits = tl_cache[cls].free_bits;
        if (free_bits) unused += (size_t)__builtin_popcountll(free_bits) * k_size_classes[cls];
    }
    tl_allocated_claimed = unused;
    tl_alloc_tracking_seen = true;
}

#if defined(__APPLE__)
#define SIG_SUSPEND SIGUSR1  // Darwin has no SIGPWR; .NET programs can't handle SIGUSR1 themselves
#define SIG_RESUME  SIGXCPU
#elif !defined(_WIN32) && !defined(__wasi__)
#define SIG_SUSPEND SIGPWR
#define SIG_RESUME  SIGXCPU
#endif
#define MAX_SEGMENTS 16

typedef struct {
    uint8_t* start;
    size_t size;
    bool marked;
    uint8_t no_refs;  // 0 = unknown, 1 = CSRT_MT_NO_REFERENCES (skip mark stack), 2 = may hold refs
#if CSRT_HAS_NURSERY
    bool dirty;  // write barrier: any store into this large object since the last minor
#endif
} LargeObject;

static struct {
    bool enabled, stats, initialized, collecting;
#if CSRT_HAS_CONCURRENT
    bool large_remembered; // a large coroutine frame may exist (csrt_gc_remember)
#endif
#if CSRT_HAS_NURSERY
    bool nursery;          // generational mode (--gc-nursery build; CSRT_GC_NURSERY=0 disables)
    bool minor;            // true while a minor collection is marking/sweeping
    bool force_major;      // next collect is major (GC.Collect, promotion pressure)
    bool large_dirty;      // any large-object card dirty (scanned wholesale on minor)
    bool large_remembered; // a large coroutine frame may exist (csrt_gc_remember)
#endif
    csrt_GcThread main_thread;
    csrt_GcThread* threads;           // registry (includes main_thread)
    atomic_int stop_epoch, world_stopped;
#if defined(__APPLE__)
    semaphore_t ack;  // macOS has no unnamed POSIX semaphores (sem_init fails with ENOSYS)
#elif !defined(_WIN32) && !defined(__wasi__)
    sem_t ack;
#endif

    // Roots cached at init: dl_iterate_phdr takes the loader lock, which a stopped thread may hold.
    struct { uintptr_t lo, hi; } segments[MAX_SEGMENTS];
    size_t segment_count;
    size_t tls_size, tls_align;
#ifdef __APPLE__
    struct TlvDescriptor* tlv;  // any thread-local variable of the executable (NULL: none)
    uintptr_t tlv_template;     // start of the TLV template (__thread_data / __thread_bss)
#endif

    // Large blocks freed by a sweep, released after the world restarts (malloc locks!).
#if CSRT_HAS_LARGE_CACHE
    DeferredLarge* deferred_free;
#else
    void** deferred_free;
#endif
    size_t deferred_count, deferred_capacity;

    Chunk* chunks;
    Chunk* empty;          // warm empty chunks (pages still mapped), reusable by any size class
    Chunk* empty_released; // empty chunks whose slot pages were returned to the OS
    SizeClass classes[NUM_CLASSES];

    // Open-addressing hash set of chunk base addresses (chunks are never unmapped, so no deletes).
    uintptr_t* chunk_set;
    size_t chunk_set_capacity, chunk_count;
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    // Retired chunk_set tables freed once an STW verifies no stopped thread references them.
    struct { uintptr_t* raw; size_t bytes; } retired_chunk_sets[32];
    size_t retired_chunk_set_count;
#endif

    LargeObject* large;
    size_t large_count, large_capacity;
    size_t large_sorted;  // large[0, large_sorted) is sorted by address; later allocations are appended after it

    uintptr_t heap_min, heap_max;  // quick range filter over everything we own
    uintptr_t chunk_min, chunk_max;  // range of mmap'd small-object chunks
#if CSRT_HAS_ARENA
    uintptr_t arena_base;   // CHUNK_SIZE-aligned start of the reserved virtual arena (0 if unavailable)
    size_t arena_size;      // reserved span of the virtual arena (ARENA_SIZE, halved down to ARENA_MIN_SIZE)
    size_t arena_used;      // committed prefix [arena_base, arena_base + arena_used); published with RELEASE
    bool arena_overflow;    // true once any chunk was mapped outside the arena
#if defined(__linux__) && defined(MADV_HUGEPAGE)
    bool hugepage_enabled;  // disabled via CSRT_GC_HUGEPAGE=0
    size_t hugepage_advised; // 2 MiB-aligned prefix already passed to madvise(MADV_HUGEPAGE)
#endif
#endif
    uintptr_t large_min, large_max;  // range of sorted large objects for this collection
    uintptr_t large_gap_lo, large_gap_hi;  // widest empty gap in sorted large objects (e.g. brk-to-mmap on Linux)

    void* stack_bottom;

    // mark stack: object start + size pairs
    struct { uint8_t* start; size_t size; }* mark_stack;
    size_t mark_count, mark_capacity;

    size_t allocated_since_gc, live_bytes, trigger, prev_trigger, min_trigger;
    size_t growth_pct, budget_floor;  // the budget after a collection: growth_pct % of live, at least budget_floor (adapt_budget)
    double last_gc_end;               // CLOCK_MONOTONIC seconds when the previous collection resumed the world
    const void* own_stack_top;        // the collecting thread's scan starts here (csrt_gc_collect_now)
    size_t released_chunks;           // empty chunks whose pages went back to the OS (release_surplus_chunks)
#if CSRT_HAS_NURSERY
    // Minors run every nursery_trigger bytes of allocation; a collection is major once old-generation
    // promotion/allocation reaches major_old_budget or live_bytes reaches major_trigger.
    Chunk* young_chunks;              // chunks with young allocations since the last sweep
    size_t old_chunk_bytes;           // sum of live bytes across all pure-old chunks (!c->young)
    size_t large_live_bytes;          // sum of sizes across all g.large entries
#if CSRT_HAS_ARENA
    uint64_t arena_dirty[ARENA_BITMAP_WORDS];       // 1 bit per arena chunk with dirty cards
    uint64_t arena_remembered[ARENA_BITMAP_WORDS];  // 1 bit per arena chunk with remembered frames
#endif
    size_t nursery_trigger, nursery_trigger_min, major_trigger;
    size_t old_promoted_since_major, major_old_budget;
    size_t minors_since_major;
    double last_minor_end;
    bool nursery_trigger_pinned;      // CSRT_GC_NURSERY_MB was explicitly set: do not adapt nursery_trigger
#endif
    size_t stress, stress_count;  // CSRT_GC_STRESS
    size_t collections, peak_heap, total_allocated;
#if CSRT_HAS_NURSERY
    size_t major_collections;  // CollectionCount(gen>0); equals collections when nursery is off
    double minor_gc_seconds, minor_max_ms, major_max_ms;
#endif
    double total_gc_seconds;
    int32_t last_gc_percent;          // the last collection's share of the time since the one before it (csrt_gc_last_percent_time_in_gc)
    bool trigger_pinned;              // CSRT_GC_TRIGGER_MB was explicitly set: cap budget_floor at min_trigger
    int32_t no_gc_region;             // 0: off, 1: active, 2: exited because a non-induced GC occurred
    bool no_gc_induced;
    size_t no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
    size_t no_gc_saved_nursery_trigger;
#endif
} g;

// Kept outside `g` (whose address escapes) so LTO folds it to false in single-threaded programs
// and strips the lock/fairness slow paths and condition variable completely.
static bool s_multithreaded;
#if defined(_WIN32)
#define OS_PAGE_SIZE ((size_t)4096)  // Windows virtual memory page size is fixed at 4 KiB on x86/x64/ARM64
#elif !defined(__wasi__)
static size_t s_page_size = 4096;  // cached OS page size (csrt_gc_init); used for madvise alignment
#define OS_PAGE_SIZE s_page_size
#endif
#if CSRT_HAS_LARGE_CACHE
static LargeCacheEntry s_large_cache[LARGE_CACHE_SLOTS];
static size_t s_large_cache_count, s_large_cache_bytes;
#endif
static pthread_mutex_t g_lock = PTHREAD_MUTEX_INITIALIZER;  // allocation slow paths, collections, thread registry
#if !defined(__wasi__)
static pthread_cond_t s_collect_cv = PTHREAD_COND_INITIALIZER;  // csrt_gc_collect yields here when non-collector waiters are queued (#616)
static _Atomic uint32_t s_non_gc_waiters;                       // non-collector threads currently waiting to acquire g.lock
static uint32_t s_collect_waiters;                              // csrt_gc_collect threads currently sleeping on s_collect_cv (under g.lock)
static uint64_t s_non_gc_served;                                // non-collector acquisitions completed (under g.lock)
#endif
#if CSRT_HAS_CONCURRENT
// The large-object table marking searches: g.large as sorted when the cycle (or collection) began.
static LargeObject* cm_large;
static size_t cm_large_count;
static void defer_free(void* table);
static bool cm_sweeping;          // the remark is over; chunks are being swept (lazily, and by the marker)
static bool cm_active;            // between the initial mark and the end of the remark
static bool sweep_some(size_t chunks);
static void sort_large_appended(LargeObject* a, size_t sorted, size_t n);
static bool concurrent_trigger(void);
static void concurrent_wait(void);
static size_t cm_alloc_at_start, cm_cycle_alloc;  // allocation before the initial mark, and during the cycle
static size_t cm_start_at;        // allocation that starts a cycle (cm_pace): below the trigger, 0 = the trigger
static inline size_t cm_threshold(void) { return cm_start_at && cm_start_at < g.trigger ? cm_start_at : g.trigger; }
static void cm_pace(void);
static void cm_idle_trim_locked(void);
static void cm_spare_trim(void);
static void* thread_log_detach_locked(csrt_GcThread* t, bool clear_tl, void** out_buf, void*** out_running);
bool csrt_gc_remembered_object(const void* obj);  // async.c
#endif

/// Size -> class index. Written as compact shifts/comparisons so it stays small at dynamic sites
/// and constant-folds completely for constant sizes after runtime LTO inlines csrt_alloc.
static inline uint32_t size_class_of(size_t size) {
    uint32_t s = (uint32_t)size;
    if (s <= 64) return s <= 16 ? 0 : ((s + 7) >> 3) - 2;
    if (s <= 192) return s <= 96 ? (s <= 80 ? 7 : 8) : 9 + ((s - 97) >> 5);
    if (s <= 400) return s <= 272 ? 12 : 13 + ((s - 273) >> 6);
    // Classes 15..29 step by 0.5x per power of two (528..65552), shifted by 16 so
    // 512 B..64 KiB array/string slabs stay in their exact classes without extra branches.
    uint32_t u = s - 17u;
    uint32_t b = 30u - (uint32_t)__builtin_clz(u);
    return (b << 1) + ((u >> b) & 1u);
}

// ---------------------------------------------------------------------------------------------
// Bitmaps / chunk lookup
// ---------------------------------------------------------------------------------------------
static inline bool bit_get(const uint64_t* bits, size_t i) { return (bits[i >> 6] >> (i & 63)) & 1; }
static inline void bit_set(uint64_t* bits, size_t i) { bits[i >> 6] |= (uint64_t)1 << (i & 63); }

static inline size_t hash_ptr(uintptr_t p) { return (size_t)((p >> 18) * 0x9E3779B97F4A7C15ull); }

static void chunk_set_insert_raw(uintptr_t* table, size_t capacity, uintptr_t base) {
    size_t i = hash_ptr(base) & (capacity - 1);
    while (table[i]) i = (i + 1) & (capacity - 1);
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    __atomic_store_n(&table[i], base, __ATOMIC_RELEASE);
#else
    table[i] = base;
#endif
}

CSRT_MINSIZE static void chunk_set_insert(uintptr_t base) {
    if ((g.chunk_count + 1) * 2 > g.chunk_set_capacity) {
        size_t capacity = g.chunk_set_capacity ? g.chunk_set_capacity * 2 : 64;
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
        // Write barriers (and the concurrent marker) look chunks up without the lock: the capacity
        // travels with the table, and replaced tables are retired and freed at the next STW once
        // no stopped thread references them.
        uintptr_t* old = g.chunk_set;
        size_t old_cap = g.chunk_set_capacity;
        uintptr_t* table = calloc(capacity + 1, sizeof *table);
        if (!table) { fputs("csrt: out of memory (gc metadata)\n", stderr); abort(); }
        *table++ = capacity;
        for (size_t i = 0; i < old_cap; i++)
            if (old[i]) chunk_set_insert_raw(table, capacity, old[i]);
        __atomic_store_n(&g.chunk_set, table, __ATOMIC_RELEASE);
        if (old) {
            uintptr_t* raw = old - 1;
            if (!s_multithreaded) {
                free(raw);
            } else if (g.retired_chunk_set_count < sizeof g.retired_chunk_sets / sizeof g.retired_chunk_sets[0]) {
                g.retired_chunk_sets[g.retired_chunk_set_count].raw = raw;
                g.retired_chunk_sets[g.retired_chunk_set_count].bytes = (old_cap + 1) * sizeof *raw;
                g.retired_chunk_set_count++;
            }
        }
#else
        uintptr_t* table = calloc(capacity, sizeof *table);
        if (!table) { fputs("csrt: out of memory (gc metadata)\n", stderr); abort(); }
        for (size_t i = 0; i < g.chunk_set_capacity; i++)
            if (g.chunk_set[i]) chunk_set_insert_raw(table, capacity, g.chunk_set[i]);
        free(g.chunk_set);
        g.chunk_set = table;
#endif
        g.chunk_set_capacity = capacity;
    }
    chunk_set_insert_raw(g.chunk_set, g.chunk_set_capacity, base);
    g.chunk_count++;
}

static inline bool chunk_set_contains(uintptr_t base) {
    if (!g.chunk_set_capacity) return false;
    size_t i = hash_ptr(base) & (g.chunk_set_capacity - 1);
    for (;;) {
        uintptr_t v = g.chunk_set[i];
        if (v == base) return true;
        if (!v) return false;
        i = (i + 1) & (g.chunk_set_capacity - 1);
    }
}

#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
/// chunk_set_contains for mutators and the concurrent marker, which read the table without the lock
/// while another thread may be growing the set: a table is published together with its capacity (the
/// word before it) and old tables are never freed (chunk_set_insert), so a racing lookup reads a
/// complete, consistent table.
static inline bool chunk_set_contains_unlocked(uintptr_t base) {
    const uintptr_t* table = __atomic_load_n(&g.chunk_set, __ATOMIC_ACQUIRE);
    if (!table) return false;
    size_t mask = (size_t)table[-1] - 1;
    for (size_t i = hash_ptr(base) & mask;; i = (i + 1) & mask) {
        uintptr_t v = __atomic_load_n(&table[i], __ATOMIC_ACQUIRE);
        if (v == base) return true;
        if (!v) return false;
    }
}
#endif

static void note_range(uintptr_t lo, uintptr_t hi) {
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    if (!g.heap_min || lo < g.heap_min) __atomic_store_n(&g.heap_min, lo, __ATOMIC_RELEASE);
    if (hi > g.heap_max) __atomic_store_n(&g.heap_max, hi, __ATOMIC_RELEASE);
#else
    if (!g.heap_min || lo < g.heap_min) g.heap_min = lo;
    if (hi > g.heap_max) g.heap_max = hi;
#endif
}

#if CSRT_HAS_NURSERY
#if CSRT_HAS_ARENA
static inline void arena_set_bit_atomic(uint64_t* bitmap, Chunk* c) {
    uintptr_t aoff = (uintptr_t)c - g.arena_base;
    if (__builtin_expect(aoff < __atomic_load_n(&g.arena_used, __ATOMIC_RELAXED), 1)) {
        size_t idx = aoff >> CHUNK_SHIFT;
        uint64_t bit = (uint64_t)1 << (idx & 63);
        uint64_t* w = &bitmap[idx >> 6];
        if (!(__atomic_load_n(w, __ATOMIC_RELAXED) & bit))
            __atomic_fetch_or(w, bit, __ATOMIC_RELEASE);
    }
}

static inline void arena_set_bit_locked(uint64_t* bitmap, Chunk* c) {
    uintptr_t aoff = (uintptr_t)c - g.arena_base;
    if (aoff < g.arena_used) {
        size_t idx = aoff >> CHUNK_SHIFT;
        bitmap[idx >> 6] |= (uint64_t)1 << (idx & 63);
    }
}

static inline void arena_clear_bit_locked(uint64_t* bitmap, Chunk* c) {
    uintptr_t aoff = (uintptr_t)c - g.arena_base;
    if (aoff < g.arena_used) {
        size_t idx = aoff >> CHUNK_SHIFT;
        bitmap[idx >> 6] &= ~((uint64_t)1 << (idx & 63));
    }
}
#endif

static inline void mark_card_atomic(Chunk* c, uintptr_t addr) {
    size_t card = (addr & (CHUNK_SIZE - 1)) >> CARD_SHIFT;
    uint64_t bit = (uint64_t)1 << (card & 63);
    uint64_t* word = &c->card_bits[card >> 6];
    // Monotone card -> dirty -> arena_dirty publication so a STW clearing summaries+cards
    // mid-update can never leave a stale card_bits bit with summary == 0.
    if (!(__atomic_load_n(word, __ATOMIC_RELAXED) & bit))
        __atomic_fetch_or(word, bit, __ATOMIC_RELAXED);
    if (!__atomic_load_n(&c->dirty, __ATOMIC_RELAXED))
        __atomic_store_n(&c->dirty, 1, __ATOMIC_RELEASE);
#if CSRT_HAS_ARENA
    arena_set_bit_atomic(g.arena_dirty, c);
#endif
}

static inline void mark_cards_range_atomic(Chunk* c, size_t off_lo, size_t off_hi) {
    if (off_hi <= CHUNK_HEADER) return;
    if (off_lo < CHUNK_HEADER) off_lo = CHUNK_HEADER;
    if (off_hi > CHUNK_SIZE) off_hi = CHUNK_SIZE;
    if (off_lo >= off_hi) return;
    size_t first = off_lo >> CARD_SHIFT;
    size_t last = (off_hi - 1) >> CARD_SHIFT;
    for (size_t w = first >> 6; w <= last >> 6; w++) {
        uint64_t mask = ~(uint64_t)0;
        if (w == (first >> 6)) mask &= ~(uint64_t)0 << (first & 63);
        if (w == (last >> 6) && (last & 63) != 63) mask &= ((uint64_t)1 << ((last & 63) + 1)) - 1;
        if ((__atomic_load_n(&c->card_bits[w], __ATOMIC_RELAXED) & mask) != mask)
            __atomic_fetch_or(&c->card_bits[w], mask, __ATOMIC_RELAXED);
    }
    if (!__atomic_load_n(&c->dirty, __ATOMIC_RELAXED))
        __atomic_store_n(&c->dirty, 1, __ATOMIC_RELEASE);
#if CSRT_HAS_ARENA
    arena_set_bit_atomic(g.arena_dirty, c);
#endif
}

/// Non-atomic card range mark (called under g.lock or with the world stopped).
static inline void mark_cards_range_locked(Chunk* c, size_t off_lo, size_t off_hi) {
    if (off_hi <= CHUNK_HEADER) return;
    if (off_lo < CHUNK_HEADER) off_lo = CHUNK_HEADER;
    if (off_hi > CHUNK_SIZE) off_hi = CHUNK_SIZE;
    if (off_lo >= off_hi) return;
    size_t first = off_lo >> CARD_SHIFT;
    size_t last = (off_hi - 1) >> CARD_SHIFT;
    for (size_t w = first >> 6; w <= last >> 6; w++) {
        uint64_t mask = ~(uint64_t)0;
        if (w == (first >> 6)) mask &= ~(uint64_t)0 << (first & 63);
        if (w == (last >> 6) && (last & 63) != 63) mask &= ((uint64_t)1 << ((last & 63) + 1)) - 1;
        c->card_bits[w] |= mask;
    }
    c->dirty = 1;
#if CSRT_HAS_ARENA
    arena_set_bit_locked(g.arena_dirty, c);
#endif
}

// Lock-free 4 KiB card filter for large objects: card_dirty_slow sets one byte without locking,
// and scan_cards skips clean 4 KiB slices of large reference arrays instead of scanning them whole.
#define LARGE_CARD_SHIFT 12
#define LARGE_CARD_SIZE  ((size_t)1 << LARGE_CARD_SHIFT)
#define LARGE_CARD_MASK  4095
static uint8_t g_large_cards[4096];

#if CSRT_HAS_ARENA
/// Slow path for an old->young store into an arena chunk: kept out-of-line with preserve_most
/// and taking `slot` in arg 0 (%rdi) so csrt_gc_write never modifies %rdi/%rsi on the fast path.
CSRT_PRESERVE_MOST __attribute__((noinline, cold)) static void mark_card_slow(void* slot) {
    Chunk* sc = (Chunk*)((uintptr_t)slot & ~(CHUNK_SIZE - 1));
    mark_card_atomic(sc, (uintptr_t)slot);
}
#endif

/// Slow path for a store target outside the contiguous arena (large objects or overflow chunks).
CSRT_PRESERVE_MOST __attribute__((noinline, cold)) static void card_dirty_slow(void* slot) {
    uintptr_t p = (uintptr_t)slot;
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    if (p < hmin || p >= hmax) return;
    uintptr_t base = p & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_ARENA
    if (__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE) && chunk_set_contains_unlocked(base)) {
#else
    if (chunk_set_contains_unlocked(base)) {
#endif
        Chunk* c = (Chunk*)base;
        if (c->old) mark_card_atomic(c, p);
        return;
    }
    size_t idx = (p >> LARGE_CARD_SHIFT) & LARGE_CARD_MASK;
    __atomic_store_n(&g_large_cards[idx], 1, __ATOMIC_RELAXED);
    if (!__atomic_load_n(&g.large_dirty, __ATOMIC_RELAXED))
        __atomic_store_n(&g.large_dirty, true, __ATOMIC_RELEASE);
}

CSRT_PRESERVE_MOST __attribute__((noinline, cold)) static void card_dirty_range_slow(uintptr_t lo, uintptr_t hi) {
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    if (hi <= hmin || lo >= hmax) return;
    uintptr_t base = lo & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_ARENA
    if (__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE) && chunk_set_contains_unlocked(base)) {
#else
    if (chunk_set_contains_unlocked(base)) {
#endif
        Chunk* c = (Chunk*)base;
        if (c->old) mark_cards_range_atomic(c, lo - base, hi - base);
        return;
    }
    uintptr_t first = lo >> LARGE_CARD_SHIFT;
    uintptr_t last = (hi - 1) >> LARGE_CARD_SHIFT;
    if (last - first >= LARGE_CARD_MASK) {
        for (size_t i = 0; i <= LARGE_CARD_MASK; i++)
            __atomic_store_n(&g_large_cards[i], 1, __ATOMIC_RELAXED);
    } else {
        for (uintptr_t c = first; c <= last; c++)
            __atomic_store_n(&g_large_cards[c & LARGE_CARD_MASK], 1, __ATOMIC_RELAXED);
    }
    __atomic_store_n(&g.large_dirty, true, __ATOMIC_RELEASE);
}

#if CSRT_HAS_ARENA
CSRT_PRESERVE_MOST __attribute__((noinline, cold)) static void card_dirty_overflow(void* slot, void* value) {
    if (!g.nursery) return;
    uintptr_t v = (uintptr_t)value;
    uintptr_t cmin = __atomic_load_n(&g.chunk_min, __ATOMIC_ACQUIRE);
    uintptr_t cmax = __atomic_load_n(&g.chunk_max, __ATOMIC_ACQUIRE);
    if (v < cmin || v >= cmax) return;
    uintptr_t vbase = v & ~(CHUNK_SIZE - 1);
    if (!chunk_set_contains_unlocked(vbase) || !__atomic_load_n(&((Chunk*)vbase)->young, __ATOMIC_RELAXED)) return;
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
    uintptr_t soff = (uintptr_t)slot - g.arena_base;
    if (soff < used) {
        Chunk* sc = (Chunk*)((uintptr_t)slot & ~(CHUNK_SIZE - 1));
        if (sc->old) mark_card_atomic(sc, (uintptr_t)slot);
    } else {
        card_dirty_slow(slot);
    }
}
#endif

/// Coroutine frames (async methods' tasks, iterators): LLVM's coroutine lowering stores spilled locals
/// into them with plain stores, after csharpc placed its write barriers, so no card is dirtied for
/// those. Instead the chunk (or the large-object list) is remembered: every minor collection scans the
/// frames in it for as long as one is allocated there (scan_cards). Called right after allocation.
void csrt_gc_remember(void* obj) {
    if (!g.nursery) return;
#if CSRT_HAS_ARENA
    uintptr_t off = (uintptr_t)obj - g.arena_base;
    if (off < __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE)) {
        Chunk* c = (Chunk*)((uintptr_t)obj & ~(CHUNK_SIZE - 1));
        c->remembered = 1;
        arena_set_bit_atomic(g.arena_remembered, c);
        return;
    }
    if (!__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE)) {
        g.large_remembered = true;
        return;
    }
#endif
    uintptr_t base = (uintptr_t)obj & ~(CHUNK_SIZE - 1);
    if (chunk_set_contains_unlocked(base)) ((Chunk*)base)->remembered = 1;
    else g.large_remembered = true;
}

CSRT_PRESERVE_MOST __attribute__((noinline)) void csrt_gc_cards_dirty(void* start, size_t n) {
    if (!g.nursery || n == 0) return;
    uintptr_t p = (uintptr_t)start;
    uintptr_t end = p + n;
#if CSRT_HAS_ARENA
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
#endif
    for (;;) {
        uintptr_t next = (p & ~(CHUNK_SIZE - 1)) + CHUNK_SIZE;
        uintptr_t seg_end = (next > p && next < end) ? next : end;
#if CSRT_HAS_ARENA
        uintptr_t soff = p - g.arena_base;
        if (__builtin_expect(soff < used, 1)) {
            Chunk* sc = (Chunk*)(p & ~(CHUNK_SIZE - 1));
            if (__builtin_expect(sc->old, 0)) mark_cards_range_atomic(sc, p - (uintptr_t)sc, seg_end - (uintptr_t)sc);
        } else {
            card_dirty_range_slow(p, seg_end);
        }
#else
        card_dirty_range_slow(p, seg_end);
#endif
        if (seg_end == end) break;
        p = seg_end;
    }
}

CSRT_PRESERVE_MOST __attribute__((noinline)) void csrt_gc_write(void** slot, void* value) {
    // Filter null first: a null store can never create an old->young edge.
    if (!value) { *slot = NULL; return; }
    // Filter by value next: string literals, large objects, and old objects cannot create
    // old->young edges. Dirty before the store (with a compiler barrier) so a STW suspend between
    // the two steps cannot hide an old->young edge; if suspended before the store, `value` is a
    // live register root and is promoted to old.
#if CSRT_HAS_ARENA
    uintptr_t base = g.arena_base;
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
    uintptr_t voff = (uintptr_t)value - base;
    if (voff < used) {
        Chunk* vc = (Chunk*)((uintptr_t)value & ~(CHUNK_SIZE - 1));
        if (__atomic_load_n(&vc->young, __ATOMIC_RELAXED)) {
            uintptr_t soff = (uintptr_t)slot - base;
            if (__builtin_expect(soff < used, 1)) {
                Chunk* sc = (Chunk*)((uintptr_t)slot & ~(CHUNK_SIZE - 1));
                if (__builtin_expect(__atomic_load_n(&sc->old, __ATOMIC_RELAXED), 0)) {
                    size_t chunk_idx = soff >> CHUNK_SHIFT;
                    size_t card = ((uintptr_t)slot & (CHUNK_SIZE - 1)) >> CARD_SHIFT;
                    uint64_t bit = (uint64_t)1 << (card & 63);
                    if (__builtin_expect(
                            !(__atomic_load_n(&g.arena_dirty[chunk_idx >> 6], __ATOMIC_ACQUIRE) & ((uint64_t)1 << (chunk_idx & 63)))
                            || !__atomic_load_n(&sc->dirty, __ATOMIC_ACQUIRE)
                            || !(__atomic_load_n(&sc->card_bits[card >> 6], __ATOMIC_RELAXED) & bit), 0))
                        mark_card_slow(slot);
                }
            } else {
                if (__builtin_expect(
                        __atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE)
                        || !__atomic_load_n(&g.large_dirty, __ATOMIC_ACQUIRE)
                        || !__atomic_load_n(&g_large_cards[((uintptr_t)slot >> LARGE_CARD_SHIFT) & LARGE_CARD_MASK], __ATOMIC_RELAXED), 0))
                    card_dirty_slow(slot);
            }
        }
    } else if (__builtin_expect(__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE), 0)) {
        card_dirty_overflow(slot, value);
    }
#else
    if (g.nursery) {
        uintptr_t v = (uintptr_t)value;
        uintptr_t cmin = __atomic_load_n(&g.chunk_min, __ATOMIC_ACQUIRE);
        uintptr_t cmax = __atomic_load_n(&g.chunk_max, __ATOMIC_ACQUIRE);
        if (v >= cmin && v < cmax) {
            uintptr_t vbase = v & ~(CHUNK_SIZE - 1);
            if (chunk_set_contains_unlocked(vbase) && __atomic_load_n(&((Chunk*)vbase)->young, __ATOMIC_RELAXED))
                card_dirty_slow(slot);
        }
    }
#endif
    __atomic_signal_fence(__ATOMIC_RELEASE);
    *slot = value;
}
#endif
// Without CSRT_HAS_NURSERY the barrier symbols are not defined: default binaries must not
// reference them (codegen emits calls only under --gc-nursery; bclmisc gates Array.Copy).

#if defined(CSRT_GC_CONCURRENT)
// The concurrent marker's barrier (docs/adr/0020-concurrent-marking.md, step 1: the barrier and its
// cost). Generated code and CSRT_STORE_REF test `csrt_gc_marking` inline and call these only while a
// cycle marks; no cycle sets it yet, so they are never reached.
volatile uint8_t csrt_gc_marking;
#if !CSRT_HAS_CONCURRENT
__attribute__((noinline, cold)) CSRT_PRESERVE_MOST void csrt_gc_log(void* value) { (void)value; }
__attribute__((noinline, cold)) CSRT_PRESERVE_MOST void csrt_gc_log_range(void* start, size_t bytes) { (void)start; (void)bytes; }
#endif
__attribute__((noinline)) CSRT_PRESERVE_MOST void csrt_gc_barrier(void* value) {
    if (__builtin_expect(csrt_gc_marking, 0)) csrt_gc_log(value);
}
__attribute__((noinline)) CSRT_PRESERVE_MOST void csrt_gc_barrier_range(void* start, size_t bytes) {
    if (__builtin_expect(csrt_gc_marking, 0)) csrt_gc_log_range(start, bytes);
}
#endif

// ---------------------------------------------------------------------------------------------
// Chunks
// ---------------------------------------------------------------------------------------------
#if CSRT_HAS_ARENA
CSRT_MINSIZE static void arena_init(void) {
#ifdef _WIN32
    for (size_t sz = ARENA_SIZE; sz >= ARENA_MIN_SIZE; sz >>= 1) {
        uint8_t* raw = VirtualAlloc(NULL, sz + CHUNK_SIZE, MEM_RESERVE, PAGE_NOACCESS);
        if (!raw) continue;
        g.arena_base = ((uintptr_t)raw + CHUNK_SIZE - 1) & ~(CHUNK_SIZE - 1);
        g.arena_size = sz;
        return;
    }
#else
#ifdef MAP_NORESERVE
    int flags = MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE;
#else
    int flags = MAP_PRIVATE | MAP_ANONYMOUS;
#endif
#if defined(__linux__) && defined(MADV_HUGEPAGE)
    const size_t align = ARENA_HUGE_SIZE;
#else
    const size_t align = CHUNK_SIZE;
#endif
    for (size_t sz = ARENA_SIZE; sz >= ARENA_MIN_SIZE; sz >>= 1) {
        uint8_t* raw = mmap(NULL, sz + align, PROT_NONE, flags, -1, 0);
        if (raw == MAP_FAILED) continue;
        uintptr_t base = ((uintptr_t)raw + align - 1) & ~(align - 1);
        size_t head = base - (uintptr_t)raw;
        if (head) munmap(raw, head);
        size_t tail = align - head;
        if (tail) munmap((uint8_t*)base + sz, tail);
        g.arena_base = base;
        g.arena_size = sz;
        return;
    }
#endif
}
#endif

static Chunk* chunk_map(void) {
    uintptr_t aligned = 0;
#if CSRT_HAS_ARENA
    bool from_arena = false;
    if (g.arena_used + CHUNK_SIZE <= g.arena_size) {
        uintptr_t addr = g.arena_base + g.arena_used;
#ifdef _WIN32
        if (!VirtualAlloc((void*)addr, CHUNK_SIZE, MEM_COMMIT, PAGE_READWRITE)) return NULL;
#else
        if (mmap((void*)addr, CHUNK_SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED) return NULL;
#endif
        aligned = addr;
        from_arena = true;
    }
    if (!from_arena) {
#endif
#ifdef _WIN32
    // VirtualFree can't trim part of a reservation: reserve twice the size to find an aligned
    // address, release it, and map exactly there (retrying if another thread took the range).
    for (;;) {
        uint8_t* raw = VirtualAlloc(NULL, CHUNK_SIZE * 2, MEM_RESERVE, PAGE_NOACCESS);
        if (!raw) return NULL;
        aligned = ((uintptr_t)raw + CHUNK_SIZE - 1) & ~(CHUNK_SIZE - 1);
        VirtualFree(raw, 0, MEM_RELEASE);
        if (VirtualAlloc((void*)aligned, CHUNK_SIZE, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)) break;
    }
#elif defined(__wasi__)
    // Linear memory only grows: take aligned blocks from wasi-libc's allocator (memory.grow).
    aligned = (uintptr_t)aligned_alloc(CHUNK_SIZE, CHUNK_SIZE);
    if (!aligned) return NULL;
    // Unlike a fresh mapping, the block can be memory the allocator handed out before (a large object a
    // sweep freed, a native buffer the program freed), so its bytes are stale. Slots claimed but not handed
    // out yet count as allocated, and marking reads a slot's first word as its method table (claim_word):
    // a fresh chunk must read as zero, as a mapped one does.
    memset((void*)aligned, 0, CHUNK_SIZE);
#else
    // Over-allocate and trim so the chunk is CHUNK_SIZE-aligned.
    size_t span = CHUNK_SIZE * 2;
    uint8_t* raw = mmap(NULL, span, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (raw == MAP_FAILED) return NULL;
    aligned = ((uintptr_t)raw + CHUNK_SIZE - 1) & ~(CHUNK_SIZE - 1);
    size_t head = aligned - (uintptr_t)raw;
    if (head) munmap(raw, head);
    size_t tail = span - head - CHUNK_SIZE;
    if (tail) munmap((uint8_t*)aligned + CHUNK_SIZE, tail);
#endif
#if CSRT_HAS_ARENA
    }
#endif
    Chunk* c = (Chunk*)aligned;
#if CSRT_HAS_NURSERY
    // Publish young/old flags before making this chunk visible in chunk_set or arena_used.
    c->young = g.nursery ? 1 : 0;
    c->old = 0;
#endif
    c->next = g.chunks;
    g.chunks = c;
    chunk_set_insert(aligned);
    note_range(aligned, aligned + CHUNK_SIZE);
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    if (!g.chunk_min || aligned < g.chunk_min) __atomic_store_n(&g.chunk_min, aligned, __ATOMIC_RELEASE);
    if (aligned + CHUNK_SIZE > g.chunk_max) __atomic_store_n(&g.chunk_max, aligned + CHUNK_SIZE, __ATOMIC_RELEASE);
#else
    if (!g.chunk_min || aligned < g.chunk_min) g.chunk_min = aligned;
    if (aligned + CHUNK_SIZE > g.chunk_max) g.chunk_max = aligned + CHUNK_SIZE;
#endif
#if CSRT_HAS_ARENA
    if (from_arena) {
        size_t new_used = g.arena_used + CHUNK_SIZE;
        __atomic_store_n(&g.arena_used, new_used, __ATOMIC_RELEASE);
#if defined(__linux__) && defined(MADV_HUGEPAGE)
        if (g.hugepage_enabled && new_used >= ARENA_HUGEPAGE_MIN_BYTES) {
            size_t target = new_used & ~(ARENA_HUGE_SIZE - 1);
            if (target > g.hugepage_advised) {
                madvise((void*)(g.arena_base + g.hugepage_advised), target - g.hugepage_advised, MADV_HUGEPAGE);
                g.hugepage_advised = target;
            }
        }
#endif
    } else __atomic_store_n(&g.arena_overflow, true, __ATOMIC_RELEASE);
#endif
    return c;
}

/// Gives an empty (or fresh) chunk a size class. Slots are zeroed at allocation time.
CSRT_MINSIZE static void chunk_format(Chunk* c, uint32_t cls) {
    uint32_t size = k_size_classes[cls];
    c->size_class = cls;
    uint32_t slots = (uint32_t)((CHUNK_SIZE - CHUNK_HEADER) / size);
    if (slots > MAX_SLOTS) slots = MAX_SLOTS;
    c->slots = slots;
    c->slot_magic = (uint32_t)((((uint64_t)1 << 35) / size) + 1);
    c->live = 0;
#if CSRT_HAS_NURSERY
    c->old_live = 0;
    c->young = g.nursery ? 1 : 0;
    c->old = 0;
    c->dirty = 0;
    c->remembered = 0;
    c->next_young = NULL;
    memset(c->card_bits, 0, sizeof c->card_bits);
#endif
    memset(c->allocated, 0, sizeof c->allocated);
    memset(c->marked, 0, sizeof c->marked);
#if CSRT_HAS_CONCURRENT
    c->remembered = 0;
    // Publish object_size last with release semantics so the concurrent marker never reads
    // stale slots/slot_magic/bitmaps when an empty chunk is formatted for a new size class.
    __atomic_store_n(&c->object_size, size, __ATOMIC_RELEASE);
#else
    c->object_size = size;
#endif
}

static inline uint64_t valid_mask(const Chunk* c, size_t w) {
    size_t last = c->slots / 64;
    if (w < last) return ~(uint64_t)0;
    return w == last ? (((uint64_t)1 << (c->slots % 64)) - 1) : 0;
}

/// Acquires a chunk with free slots for `sc` (once per 256 KiB chunk: cold slow path).
static Chunk* chunk_acquire(SizeClass* sc, uint32_t cls) {
    Chunk* c;
    if (sc->partial) {
        c = sc->partial;
        sc->partial = c->next_free;
#if CSRT_HAS_NURSERY
        // Reused partial chunks keep sticky mark bits on their old survivors; free slots
        // have marked=0 and are born young. Publish young=1 before claiming slots.
        if (g.nursery) {
            g.old_chunk_bytes -= (size_t)c->live * c->object_size;
            c->next_young = g.young_chunks;
            g.young_chunks = c;
            __atomic_store_n(&c->young, 1, __ATOMIC_RELEASE);
        }
#endif
        return c;
    }
    if (g.empty || g.empty_released) {
        // Always reuse warm (mapped) empty chunks before re-faulting released ones, and prefer one
        // that last held this size class (among the first few) so it needs no clearing below.
        Chunk** list = g.empty ? &g.empty : &g.empty_released;
        Chunk** link = list;
        for (int n = 0; n < 8 && *link && (*link)->size_class != cls; n++) link = &(*link)->next_free;
        if (!*link || (*link)->size_class != cls) link = list;
        c = *link;
        *link = c->next_free;
        c->empty_age = 0;
        // Slots claimed but not handed out yet count as allocated, and so does the one a stopped
        // thread is halfway through allocating: a stale pointer into one (a conservative root, a
        // register) makes the collector read its first word as a method table. Within one size
        // class that is a dead object's, or zero; across classes it can be any field of an old
        // object, so each new slot starts with a null method table, which marking skips. Without it
        // the 4-thread GC benchmark (benchmarks/gc/gclatency.cs) crashed in about one run in ten,
        // reading flags through a garbage "method table".
        // Slot starts of a class whose size is a multiple of the old one's are old slot starts.
        uint32_t old_size = k_size_classes[c->size_class], new_size = k_size_classes[cls];
#if !defined(__wasi__)
        // Only all-zero if the OS page size covers the full slot area starting at CHUNK_HEADER.
        bool zeroed = c->released && RELEASED_PAGES_READ_ZERO && OS_PAGE_SIZE <= CHUNK_HEADER;
#else
        bool zeroed = c->released && RELEASED_PAGES_READ_ZERO;
#endif
        if (c->released) { c->released = 0; g.released_chunks--; }
        if (zeroed) {}  // its pages read as zero: nothing to clear
        else if (new_size % old_size != 0)
            for (uint8_t *slot = (uint8_t*)c + CHUNK_HEADER, *end = slot + (CHUNK_SIZE - CHUNK_HEADER) / new_size * new_size;
                 slot < end; slot += new_size)
                *(void**)slot = NULL;
    } else {
        c = chunk_map();
        if (!c) return NULL;
    }
    chunk_format(c, cls);
#if CSRT_HAS_NURSERY
    if (g.nursery) { c->next_young = g.young_chunks; g.young_chunks = c; }
#endif
    return c;
}

/// Claims the next bitmap word with free slots for `sc`, moving to other chunks as needed.
static bool claim_word(SizeClass* sc, AllocCache* cache, uint32_t cls) {
    for (;;) {
        Chunk* c = sc->chunk;
        if (!c) {
#if CSRT_HAS_CONCURRENT
            // Chunks the last cycle hasn't swept yet may free slots: sweep some before mapping more.
            if (!sc->partial && !g.empty && !g.empty_released && cm_sweeping && sweep_some(16)) continue;
#endif
            c = chunk_acquire(sc, cls);
            if (!c) return false;
            sc->chunk = c;
            sc->word = 0;
        }
        size_t words = (c->slots + 63) / 64;
        for (size_t w = sc->word; w < words; w++) {
            uint64_t avail = ~c->allocated[w] & valid_mask(c, w);
            if (!avail) continue;
            uint64_t free_bits = avail;
            // For 3-8 KiB classes (31-84 slots per chunk), claim at most 8 slots per refill so
            // multiple threads share a chunk and allocated_since_gc stays within 32-64 KiB/refill.
            if (c->object_size > 2048) {
                uint64_t take = 0;
                for (int k = 0; k < 8 && avail; k++) {
                    uint64_t lsb = avail & -avail;
                    take |= lsb;
                    avail ^= lsb;
                }
                free_bits = take;
            }
#if CSRT_HAS_CONCURRENT
            // Allocation is black while a cycle marks: the cycle never frees what was allocated during it.
            // Mark black BEFORE publishing the allocated bits (release/acquire with mark_candidate) so the
            // concurrent marker never observes an allocated-but-unmarked slot before the mutator initializes it.
            // Not while the chunks are swept: claim_word then only takes swept chunks (the lists are rebuilt
            // by the sweep) or new ones, which this sweep never visits, so marks set there would outlive it
            // and the next cycle would take those objects as already traced.
            if (__atomic_load_n(&csrt_gc_marking, __ATOMIC_ACQUIRE))
                __atomic_fetch_or(&c->marked[w], free_bits, __ATOMIC_RELAXED);
            __atomic_fetch_or(&c->allocated[w], free_bits, __ATOMIC_RELEASE);
#else
            c->allocated[w] |= free_bits;  // claim the bits for this thread's cache
#endif
            if (__builtin_expect(__atomic_load_n(&thread_alloc_active, __ATOMIC_RELAXED), 0))
                thread_alloc_seed_if_needed();
            cache->free_bits = free_bits;
            if (tl_self) tl_self->claimed[cls] = free_bits;
            cache->word_base = (uint8_t*)c + CHUNK_HEADER + w * 64 * (size_t)c->object_size;
            sc->word = (~c->allocated[w] & valid_mask(c, w)) ? w : w + 1;
            size_t count = (size_t)__builtin_popcountll(free_bits);
            size_t bytes = count * c->object_size;
            g.allocated_since_gc += bytes;
#if CSRT_HAS_NURSERY
            c->live += (uint32_t)count;
#endif
            __atomic_store_n(&g.total_allocated, g.total_allocated + bytes, __ATOMIC_RELAXED);
            if (__builtin_expect(__atomic_load_n(&thread_alloc_active, __ATOMIC_RELAXED), 0))
                tl_allocated_claimed += bytes;
            return true;
        }
        sc->chunk = NULL;
    }
}

/// Chunk + bitmap word index of a cache's claimed word.
static inline Chunk* cache_word(const AllocCache* cache, size_t* word) {
    Chunk* c = (Chunk*)((uintptr_t)cache->word_base & ~(CHUNK_SIZE - 1));
    *word = (size_t)(cache->word_base - (uint8_t*)c - CHUNK_HEADER) / c->object_size / 64;
    return c;
}

/// Hands a thread's unused claimed slots back to their chunks (thread exit). Caller holds g.lock.
/// `touch_tls` is false when a foreign thread is detached from its pthread key destructor (clear_tl = false):
/// there, reading any CSRT_TLS variable (tl_self, the per-thread allocation counter) re-allocates the thread's
/// emulated TLS block on Android (emutls_get_slow) while bionic tears the keys down. The exiting thread's
/// allocation counter dies with it, so nothing needs adjusting then.
static void release_cache(csrt_GcThread* t, bool touch_tls) {
    AllocCache* cache = (AllocCache*)t->cache;
    for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
        AllocCache* ac = &cache[cls];
        if (ac->word_base && ac->free_bits) {
            size_t w;
            Chunk* c = cache_word(ac, &w);
            if (touch_tls && __builtin_expect(__atomic_load_n(&thread_alloc_active, __ATOMIC_RELAXED), 0) && t == tl_self) {
                thread_alloc_seed_if_needed();
                size_t returned = (size_t)__builtin_popcountll(ac->free_bits) * c->object_size;
                tl_allocated_claimed = tl_allocated_claimed > returned ? tl_allocated_claimed - returned : 0;
            }
#if CSRT_HAS_NURSERY
            uint64_t back = c->allocated[w] & ac->free_bits;
            uint64_t old_back = c->marked[w] & back;
            uint32_t n_back = (uint32_t)__builtin_popcountll(back);
            c->allocated[w] &= ~back;
            c->marked[w] &= ~back;
            c->live -= n_back;
            if (!c->young) g.old_chunk_bytes -= (size_t)n_back * c->object_size;
            if (old_back) {
                uint32_t n_old = (uint32_t)__builtin_popcountll(old_back);
                c->old_live = c->old_live > n_old ? c->old_live - n_old : 0;
            }
#else
            c->allocated[w] &= ~ac->free_bits;
#endif
        }
        ac->free_bits = 0;
        ac->word_base = NULL;
        t->claimed[cls] = 0;
    }
}

/// After marking: keep every slot this thread claimed in its current cache word (`t->claimed[cls]`)
/// allocated through this sweep. Inlined fast-path allocations clear `free_bits` with plain stores
/// and may consume several claimed bits before their slot pointers appear in registers or stack
/// roots, so every bit in `t->claimed[cls]` must survive while `word_base` is active. Intersecting
/// with `t->claimed[cls]` (rather than `c->allocated[w]`) ensures threads sharing a bitmap word in
/// the 3–8 KiB classes never pin other threads' unreachable slots.
CSRT_MINSIZE static void protect_caches(void) {
    for (csrt_GcThread* t = g.threads; t; t = t->next) {
        if (t->state != THREAD_RUNNING || !t->cache) continue;
        for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
            AllocCache* ac = &((AllocCache*)t->cache)[cls];
            if (!ac->word_base) continue;
            size_t w;
            Chunk* c = cache_word(ac, &w);
#if CSRT_HAS_NURSERY
            // A minor neither sweeps nor unmarks old chunks: a mark set here would survive into the next
            // major, which would then take those slots as already traced and never scan them.
            if (g.minor && !c->young) continue;
#endif
            c->marked[w] |= t->claimed[cls] & c->allocated[w];
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Allocation
// ---------------------------------------------------------------------------------------------
/// Named and never inlined: csharpc's wasm root spiller (RootSpilling.cs) finds the calls that may
/// collect by looking for the callers of this function.
__attribute__((noinline)) void csrt_gc_collect_now(void);
#define collect csrt_gc_collect_now

// The lock only matters once a second thread exists. s_multithreaded flips once, set by the only
// running thread (in csrt_gc_thread_prepare, before the new thread starts), and never resets.
#if !defined(__wasi__)
// Non-collector callers advertise themselves before taking g.lock and bump s_non_gc_served once they
// hold it, so csrt_gc_collect yields at least one turn when waiters are queued (#616: unfair
// first-fit mutexes such as macOS pthread_mutex otherwise let back-to-back collections starve them).
// Kept noinline so slow-path call sites (notably alloc_small_slow) stay compact.
__attribute__((noinline)) static void gc_lock_non_gc(void) {
    atomic_fetch_add_explicit(&s_non_gc_waiters, 1, memory_order_acq_rel);
    pthread_mutex_lock(&g_lock);
    atomic_fetch_sub_explicit(&s_non_gc_waiters, 1, memory_order_acq_rel);
    s_non_gc_served++;
    if (__builtin_expect(s_collect_waiters > 0, 0)) pthread_cond_broadcast(&s_collect_cv);
}
static inline __attribute__((always_inline)) void gc_lock(void) { if (s_multithreaded) gc_lock_non_gc(); }
static inline __attribute__((always_inline)) void gc_unlock(void) { if (s_multithreaded) pthread_mutex_unlock(&g_lock); }
#else
static inline void gc_lock_non_gc(void) { pthread_mutex_lock(&g_lock); }
static inline __attribute__((always_inline)) void gc_lock(void) { if (s_multithreaded) pthread_mutex_lock(&g_lock); }
static inline __attribute__((always_inline)) void gc_unlock(void) { if (s_multithreaded) pthread_mutex_unlock(&g_lock); }
#endif

#if defined(_WIN32)
/// The PE module (EXE or DLL) containing csrt and the compiled program.
static const IMAGE_NT_HEADERS* image_headers(const uint8_t** base) {
    HMODULE hmod = NULL;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCWSTR)&image_headers, &hmod) || !hmod)
        hmod = GetModuleHandleW(NULL);
    *base = (const uint8_t*)hmod;
    return (const IMAGE_NT_HEADERS*)(*base + ((const IMAGE_DOS_HEADER*)*base)->e_lfanew);
}

/// The executable's writable sections (.data, .bss: static fields) and the size of its TLS block.
CSRT_MINSIZE static void cache_segments(void) {
    const uint8_t* base;
    const IMAGE_NT_HEADERS* nt = image_headers(&base);
    const IMAGE_SECTION_HEADER* section = IMAGE_FIRST_SECTION(nt);
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections && g.segment_count < MAX_SEGMENTS; i++, section++) {
        if (!(section->Characteristics & IMAGE_SCN_MEM_WRITE)) continue;
        g.segments[g.segment_count].lo = (uintptr_t)(base + section->VirtualAddress);
        g.segments[g.segment_count].hi = (uintptr_t)(base + section->VirtualAddress + section->Misc.VirtualSize);
        g.segment_count++;
    }
    const IMAGE_DATA_DIRECTORY* dir = &nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_TLS];
    if (dir->VirtualAddress && dir->Size) {
        const IMAGE_TLS_DIRECTORY* tls = (const IMAGE_TLS_DIRECTORY*)(base + dir->VirtualAddress);
        g.tls_size = (size_t)(tls->EndAddressOfRawData - tls->StartAddressOfRawData) + tls->SizeOfZeroFill;
    }
}

/// The calling thread's copy of this module's TLS block: TEB.ThreadLocalStoragePointer[_tls_index].
static void tls_bounds(csrt_GcThread* t) {
    extern ULONG _tls_index;  // this module's TLS slot (mingw-w64 tlssup.c)
    if (!g.tls_size) return;
    // Materialize implicit TLS in a dynamically loaded DLL before indexing TEB.ThreadLocalStoragePointer.
    (void)*(void* volatile*)&tl_self;
#if defined(__x86_64__) || defined(_M_X64)
    void** blocks = (void**)__readgsqword(0x58);
#elif defined(__aarch64__) || defined(_M_ARM64)
    void** blocks = *(void***)((char*)NtCurrentTeb() + 0x58);
#else
    return;
#endif
    if (!blocks || !blocks[_tls_index]) return;
    t->tls_lo = (uintptr_t)blocks[_tls_index];
    t->tls_hi = t->tls_lo + g.tls_size;
}

/// Highest address of the calling thread's stack.
static void* own_stack_bottom(void) {
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    return (void*)high;
}

/// A handle that can suspend the calling thread and read its registers, plus a buffer for them.
CSRT_MINSIZE static void thread_handles(csrt_GcThread* t) {
    HANDLE self;
    if (!DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &self,
                         THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION, FALSE, 0)) {
        fputs("csrt: cannot register a thread with the garbage collector\n", stderr);
        abort();
    }
    t->handle = self;
    if (!t->context) t->context = _aligned_malloc(sizeof(CONTEXT), 16);
    if (!t->context) { fputs("csrt: out of memory (gc metadata)\n", stderr); abort(); }
}
#elif defined(__APPLE__)
// Mach-O thread-locals: each one has a TLV descriptor { thunk, key, offset } in a
// S_THREAD_LOCAL_VARIABLES section. dyld gives every thread one block holding all of the image's
// thread-locals, laid out like the template sections (__thread_data, __thread_bss); a descriptor's
// thunk returns the variable's address in the calling thread's block (allocating it on first use).
struct TlvDescriptor {
    void* (*thunk)(struct TlvDescriptor*);
    unsigned long key;
    unsigned long offset;  // (dyld4 rewrites key/offset at load time; see tls_bounds)
};

/// This Mach-O image's writable segments (static fields) and its TLV template, from its load commands.
CSRT_MINSIZE static void cache_segments(void) {
    Dl_info dli;
    const struct mach_header_64* header = NULL;
    intptr_t slide = 0;
    if (dladdr((const void*)&cache_segments, &dli) && dli.dli_fbase) {
        header = (const struct mach_header_64*)dli.dli_fbase;
        uint32_t count = _dyld_image_count();
        for (uint32_t i = 0; i < count; i++) {
            if ((const void*)_dyld_get_image_header(i) == dli.dli_fbase) {
                slide = _dyld_get_image_vmaddr_slide(i);
                break;
            }
        }
    } else {
        header = (const struct mach_header_64*)_dyld_get_image_header(0);
        slide = _dyld_get_image_vmaddr_slide(0);
    }
    uintptr_t tls_lo = UINTPTR_MAX, tls_hi = 0;
    const uint8_t* cmd = (const uint8_t*)(header + 1);
    for (uint32_t i = 0; i < header->ncmds; i++, cmd += ((const struct load_command*)cmd)->cmdsize) {
        const struct segment_command_64* seg = (const struct segment_command_64*)cmd;
        if (seg->cmd != LC_SEGMENT_64) continue;
        // Skip __DATA_CONST (Mach-O counterpart to ELF PT_GNU_RELRO: dyld makes it read-only after
        // load, so it holds method tables/vtables/GOT and cannot contain heap pointers).
        if ((seg->initprot & VM_PROT_WRITE) && strncmp(seg->segname, "__DATA_CONST", 16) != 0 && g.segment_count < MAX_SEGMENTS) {
            g.segments[g.segment_count].lo = (uintptr_t)(seg->vmaddr + slide);
            g.segments[g.segment_count].hi = (uintptr_t)(seg->vmaddr + slide + seg->vmsize);
            g.segment_count++;
        }
        const struct section_64* sect = (const struct section_64*)(seg + 1);
        for (uint32_t s = 0; s < seg->nsects; s++, sect++) {
            uint32_t type = sect->flags & SECTION_TYPE;
            uintptr_t addr = (uintptr_t)(sect->addr + slide);
            if (type == S_THREAD_LOCAL_VARIABLES && sect->size >= sizeof(struct TlvDescriptor)) {
                g.tlv = (struct TlvDescriptor*)addr;
            } else if (type == S_THREAD_LOCAL_REGULAR || type == S_THREAD_LOCAL_ZEROFILL) {
                if (addr < tls_lo) tls_lo = addr;
                if (addr + sect->size > tls_hi) tls_hi = addr + sect->size;
            }
        }
    }
    if (g.tlv && tls_hi > tls_lo) { g.tlv_template = tls_lo; g.tls_size = tls_hi - tls_lo; }
    else g.tlv = NULL;
}

/// The calling thread's thread-local block ([ThreadStatic] fields, csrt TLS). Called at
/// registration, never while the world is stopped (the thunk may allocate the block).
static void tls_bounds(csrt_GcThread* t) {
    if (!g.tlv) return;
    // The thunk allocates the block on first use. dyld keeps the block's start under a pthread key
    // held in the low 32 bits of the descriptor's second word (dyld4 rewrites the rest of the
    // descriptor into its own format, so `offset` can't be used to get back to the start).
    uintptr_t variable = (uintptr_t)g.tlv->thunk(g.tlv);
    uintptr_t block = (uintptr_t)pthread_getspecific((pthread_key_t)(g.tlv->key & 0xFFFFFFFFu));
    if (!block || variable < block || variable >= block + g.tls_size) {
        static const char m[] = "csrt: unsupported thread-local storage layout (cannot find this thread's TLV block)\n";
        (void)!write(2, m, sizeof m - 1);
        abort();
    }
    t->tls_lo = block;
    t->tls_hi = block + g.tls_size;
}

/// Highest address of the calling thread's stack.
static void* own_stack_bottom(void) { return pthread_get_stackaddr_np(pthread_self()); }

static void ack_init(void) { semaphore_create(mach_task_self(), &g.ack, SYNC_POLICY_FIFO, 0); }
static void ack_post(void) { semaphore_signal(g.ack); }  // a Mach trap: async-signal-safe
static void ack_wait(void) { while (semaphore_wait(g.ack) == KERN_ABORTED) {} }
#elif defined(__wasi__)
// wasm-ld's layout with --stack-first: [stack | data (.data, .bss) | heap], the stack growing down
// from __stack_high. Static fields live in the data segment; there is no thread-local storage
// without the threads proposal (the compiler turns _Thread_local into ordinary globals).
extern char __stack_high, __global_base, __data_end;

CSRT_MINSIZE static void cache_segments(void) {
    g.segments[0].lo = (uintptr_t)&__global_base;
    g.segments[0].hi = (uintptr_t)&__data_end;
    g.segment_count = 1;
}

static void tls_bounds(csrt_GcThread* t) { (void)t; }

static void* own_stack_bottom(void) { return &__stack_high; }
#else
static void ack_init(void) { sem_init(&g.ack, 0, 0); }
static void ack_post(void) { sem_post(&g.ack); }
static void ack_wait(void) { while (sem_wait(&g.ack) != 0 && errno == EINTR) {} }

/// Does this loaded object hold the runtime (and so the program's static fields and TLS)? The main executable, or the
/// shared library a NativeLib=Shared build made (docs/04-runtime.md, "Native hosting"), which dl_iterate_phdr lists later.
CSRT_MINSIZE static bool holds_runtime(const struct dl_phdr_info* info) {
    uintptr_t self = (uintptr_t)&holds_runtime;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        const ElfW(Phdr)* ph = &info->dlpi_phdr[i];
        uintptr_t start = (uintptr_t)(info->dlpi_addr + ph->p_vaddr);
        if (ph->p_type == PT_LOAD && self >= start && self < start + ph->p_memsz) return true;
    }
    return false;
}

CSRT_MINSIZE static int cache_segments(struct dl_phdr_info* info, size_t size, void* data) {
    (void)size; (void)data;
    if (!holds_runtime(info)) return 0;
    // The image holding the runtime (the main executable, the first entry, unless this is a shared library); static
    // fields live in its writable PT_LOAD segments.
    // The RELRO range (method tables, vtables, interface maps, the GOT) is read-only once the loader has
    // relocated it, so it can't point into the heap: it is cut from the segment it starts.
    // In a large program it is most of the writable image (megabytes for an ASP.NET Core app).
    uintptr_t relro_lo = 0, relro_hi = 0;
    for (int i = 0; i < info->dlpi_phnum; i++) {
        const ElfW(Phdr)* ph = &info->dlpi_phdr[i];
        uintptr_t start = (uintptr_t)(info->dlpi_addr + ph->p_vaddr);
        if (ph->p_type == PT_TLS) { g.tls_size = ph->p_memsz; g.tls_align = ph->p_align ? ph->p_align : 1; }
        if (ph->p_type == PT_GNU_RELRO) { relro_lo = start; relro_hi = start + ph->p_memsz; }
        if (ph->p_type != PT_LOAD || !(ph->p_flags & PF_W) || g.segment_count == MAX_SEGMENTS) continue;
        g.segments[g.segment_count].lo = start;
        g.segments[g.segment_count].hi = start + ph->p_memsz;
        g.segment_count++;
    }
    // PT_GNU_RELRO starts a writable segment (and may cover all of it).
    for (size_t i = 0; i < g.segment_count; i++)
        if (relro_lo <= g.segments[i].lo && g.segments[i].lo < relro_hi) g.segments[i].lo = relro_hi < g.segments[i].hi ? relro_hi : g.segments[i].hi;
    return 1;  // stop after the runtime's image
}

CSRT_MINSIZE static int tls_of_main(struct dl_phdr_info* info, size_t size, void* data) {
    (void)size;
    if (!holds_runtime(info)) return 0;
    *(void**)data = info->dlpi_tls_data;  // the calling thread's copy of the runtime image's TLS
    return 1;
}

#ifdef __ANDROID__
// Android API < 29 (and .NET 11's NativeAOT Android runtime pack) lack ELF TLS __tls_get_addr.
// EmulatedTlsLowering rewrites all LLVM thread_local globals to __emutls_get_address calls, which
// allocate per-thread slots tracked directly in csrt_GcThread so the GC scans [ThreadStatic] roots
// without touching ELF PT_TLS. Lock order: g.lock -> cm_lock -> s_emutls_lock.
typedef struct {
    size_t size;
    size_t align;
    union { uintptr_t index; void* address; } object;
    void* value;
} csrt_EmutlsControl;

typedef struct csrt_EmutlsThread csrt_EmutlsThread;
struct csrt_EmutlsThread {
    csrt_EmutlsThread* prev;
    csrt_EmutlsThread* next;
    csrt_GcThread* gc_thread;
    bool deferred_free;
    size_t cap;
    void** slots;
};

static pthread_mutex_t s_emutls_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_once_t s_emutls_once = PTHREAD_ONCE_INIT;
static pthread_key_t s_emutls_key;
static int s_emutls_ready;
static size_t s_emutls_count, s_emutls_ctrl_cap;
static csrt_EmutlsControl** s_emutls_ctrls;
static csrt_EmutlsThread* s_emutls_threads;
static size_t s_emutls_cache_idx;

static void emutls_gc_lock(void) { pthread_mutex_lock(&s_emutls_lock); }
static void emutls_gc_unlock(void) { pthread_mutex_unlock(&s_emutls_lock); }

static void emutls_unlink_locked(csrt_EmutlsThread* et) {
    if (et->prev) et->prev->next = et->next;
    else if (s_emutls_threads == et) s_emutls_threads = et->next;
    if (et->next) et->next->prev = et->prev;
    et->prev = et->next = NULL;
}

static void emutls_free_thread(csrt_EmutlsThread* et) {
    if (!et) return;
    if (et->slots) {
        for (size_t i = 1; i <= et->cap; i++) free(et->slots[i]);
        free(et->slots);
    }
    free(et);
}

static void emutls_thread_destroy(void* arg) {
    csrt_EmutlsThread* et = (csrt_EmutlsThread*)arg;
    pthread_mutex_lock(&s_emutls_lock);
    if (et->gc_thread != NULL) {
        // Thread is still attached to the GC registry (foreign_thread_exit hasn't released
        // tl_cache yet): keep slots linked and alive until detach completes.
        et->deferred_free = true;
        pthread_mutex_unlock(&s_emutls_lock);
        return;
    }
    emutls_unlink_locked(et);
    pthread_mutex_unlock(&s_emutls_lock);
    emutls_free_thread(et);
}

static void emutls_key_init(void) {
    pthread_key_create(&s_emutls_key, emutls_thread_destroy);
    __atomic_store_n(&s_emutls_ready, 1, __ATOMIC_RELEASE);
}

__attribute__((noinline)) static void* emutls_get_slow(csrt_EmutlsControl* c) {
    pthread_once(&s_emutls_once, emutls_key_init);
    uintptr_t idx = __atomic_load_n(&c->object.index, __ATOMIC_ACQUIRE);
    if (!idx) {
        pthread_mutex_lock(&s_emutls_lock);
        idx = c->object.index;
        if (!idx) {
            if (s_emutls_count + 1 >= s_emutls_ctrl_cap) {
                size_t next = s_emutls_ctrl_cap ? s_emutls_ctrl_cap * 2 : 64;
                if (s_emutls_count + 1 >= next) next = s_emutls_count + 2;
                csrt_EmutlsControl** grown = realloc(s_emutls_ctrls, next * sizeof(*grown));
                if (!grown) { fputs("csrt: out of memory (emutls control table)\n", stderr); abort(); }
                s_emutls_ctrls = grown;
                s_emutls_ctrl_cap = next;
            }
            idx = ++s_emutls_count;
            s_emutls_ctrls[idx] = c;
            __atomic_store_n(&c->object.index, idx, __ATOMIC_RELEASE);
        }
        pthread_mutex_unlock(&s_emutls_lock);
    }

    csrt_EmutlsThread* et = (csrt_EmutlsThread*)pthread_getspecific(s_emutls_key);
    if (!et) {
        et = calloc(1, sizeof *et);
        if (!et) { fputs("csrt: out of memory (emutls thread table)\n", stderr); abort(); }
        pthread_mutex_lock(&s_emutls_lock);
        et->next = s_emutls_threads;
        if (s_emutls_threads) s_emutls_threads->prev = et;
        s_emutls_threads = et;
        pthread_mutex_unlock(&s_emutls_lock);
        pthread_setspecific(s_emutls_key, et);
    }

    if (idx > et->cap) {
        size_t old_cap = et->cap;
        size_t new_cap = old_cap ? old_cap * 2 : 16;
        if (new_cap < idx) new_cap = idx;
        void** new_slots = calloc(new_cap + 1, sizeof(void*));
        if (!new_slots) { fputs("csrt: out of memory (emutls slots)\n", stderr); abort(); }
        if (et->slots && old_cap) memcpy(new_slots + 1, et->slots + 1, old_cap * sizeof(void*));
        pthread_mutex_lock(&s_emutls_lock);
        void** old_slots = et->slots;
        // Publish slots before raising cap so the lock-free fast path never reads past slots.
        __atomic_store_n(&et->slots, new_slots, __ATOMIC_RELEASE);
        __atomic_store_n(&et->cap, new_cap, __ATOMIC_RELEASE);
        pthread_mutex_unlock(&s_emutls_lock);
        free(old_slots);
    }

    void* mem = et->slots[idx];
    if (!mem) {
        size_t sz = c->size ? c->size : 1;
        size_t al = sizeof(void*);
        while (al < c->align && al <= (SIZE_MAX >> 1)) al <<= 1;
        if (posix_memalign(&mem, al, sz) != 0 || !mem) {
            fputs("csrt: out of memory (emutls storage)\n", stderr);
            abort();
        }
        if (c->value && c->size) memcpy(mem, c->value, c->size);
        else memset(mem, 0, sz);
        pthread_mutex_lock(&s_emutls_lock);
        __atomic_store_n(&et->slots[idx], mem, __ATOMIC_RELEASE);
        pthread_mutex_unlock(&s_emutls_lock);
    }
    return mem;
}

// Fast path must stay lock-free and never touch any _Thread_local variable.
__attribute__((visibility("hidden"))) void* __emutls_get_address(void* control) {
    csrt_EmutlsControl* c = (csrt_EmutlsControl*)control;
    uintptr_t idx = __atomic_load_n(&c->object.index, __ATOMIC_ACQUIRE);
    if (idx && __atomic_load_n(&s_emutls_ready, __ATOMIC_ACQUIRE)) {
        csrt_EmutlsThread* et = (csrt_EmutlsThread*)pthread_getspecific(s_emutls_key);
        if (et) {
            size_t cap = __atomic_load_n(&et->cap, __ATOMIC_ACQUIRE);
            void** slots = __atomic_load_n(&et->slots, __ATOMIC_ACQUIRE);
            if (idx <= cap && slots && slots[idx]) return slots[idx];
        }
    }
    return emutls_get_slow(c);
}

static void tls_bounds(csrt_GcThread* t) {
    if (!__atomic_load_n(&s_emutls_ready, __ATOMIC_ACQUIRE)) return;
    csrt_EmutlsThread* et = (csrt_EmutlsThread*)pthread_getspecific(s_emutls_key);
    if (!et) return;
    pthread_mutex_lock(&s_emutls_lock);
    et->gc_thread = t;
    t->emutls = et;
    if (s_emutls_cache_idx == 0 && t->cache != NULL && et->slots) {
        for (size_t idx = 1; idx <= et->cap; idx++) {
            if (et->slots[idx] == t->cache) { s_emutls_cache_idx = idx; break; }
        }
    }
    pthread_mutex_unlock(&s_emutls_lock);
}

static void* emutls_detach_thread_locked(csrt_GcThread* t, bool* out_deferred) {
    *out_deferred = false;
    csrt_EmutlsThread* et = (csrt_EmutlsThread*)t->emutls;
    if (!et) return NULL;
    pthread_mutex_lock(&s_emutls_lock);
    et->gc_thread = NULL;
    *out_deferred = et->deferred_free;
    if (et->deferred_free) emutls_unlink_locked(et);
    t->emutls = NULL;
    pthread_mutex_unlock(&s_emutls_lock);
    return et;
}
#else
/// The calling thread's TLS block for the runtime's image ([ThreadStatic] fields, csrt TLS).
/// Called at registration, never while the world is stopped (dl_iterate_phdr takes the loader lock).
static void tls_bounds(csrt_GcThread* t) {
    if (!g.tls_size) return;
    // A dlopen'ed library's TLS is allocated per thread on its first access: touch it, so the block exists to be found.
    (void)*(void* volatile*)&tl_self;
    void* block = NULL;
    dl_iterate_phdr(tls_of_main, &block);
    if (!block) return;
    t->tls_lo = (uintptr_t)block;
    t->tls_hi = (uintptr_t)block + g.tls_size;
}
#endif

/// Highest address of the calling thread's stack (NULL if unknown).
static void* own_stack_bottom(void) {
    pthread_attr_t attr;
    void* stack_addr = NULL;
    size_t stack_size = 0;
    if (pthread_getattr_np(pthread_self(), &attr) == 0) {
        pthread_attr_getstack(&attr, &stack_addr, &stack_size);
        pthread_attr_destroy(&attr);
    }
    return stack_addr ? (uint8_t*)stack_addr + stack_size : NULL;
}
#endif

#ifndef __ANDROID__
static inline void emutls_gc_lock(void) {}
static inline void emutls_gc_unlock(void) {}
#endif

/// Lowest usable address of the calling thread's stack (0 if unknown).
static uintptr_t own_stack_limit(void) {
#if defined(_WIN32)
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    return (uintptr_t)low;
#elif defined(__APPLE__)
    pthread_t self = pthread_self();
    return (uintptr_t)pthread_get_stackaddr_np(self) - pthread_get_stacksize_np(self);
#elif defined(__wasi__)
    return 0;  // one fixed stack the engine bounds itself
#else
    pthread_attr_t attr;
    void* stack_addr = NULL;
    size_t stack_size = 0;
    if (pthread_getattr_np(pthread_self(), &attr) == 0) {
        pthread_attr_getstack(&attr, &stack_addr, &stack_size);
        pthread_attr_destroy(&attr);
    }
    return (uintptr_t)stack_addr;
#endif
}

/// Bytes of stack left below the caller (SIZE_MAX if the limit is unknown): RuntimeHelpers.
/// TryEnsureSufficientExecutionStack compares it with .NET's minimum (128 KiB on 64-bit targets).
size_t csrt_stack_remaining(void) {
    static _Thread_local uintptr_t limit;
    static _Thread_local bool known;
    if (!known) { limit = own_stack_limit(); known = true; }
    uintptr_t here = (uintptr_t)__builtin_frame_address(0);
    if (!limit) return SIZE_MAX;
    return here > limit ? here - limit : 0;
}

#if !defined(__wasi__)
static void note_init_thread(void);
extern bool csrt_runtime_hosted;  // csrt.c: NativeLib / --splitinit (docs/04-runtime.md, "Native hosting")
#endif

static bool parse_env_mb(const char* name, size_t* out_bytes) {
    const char* env = getenv(name);
    if (!env) return false;
    while (*env == ' ' || *env == '\t' || *env == '\n' || *env == '\v' || *env == '\f' || *env == '\r') env++;
    if (*env < '0' || *env > '9') return false;
    // Parse base-10 directly without strtoull so wasm32 does not pull in wasi-libc's __intscan/shgetc/FILE (~2.7 KiB).
    const size_t max_mb = SIZE_MAX / (1024u * 1024u);
    size_t mb = 0;
    while (*env >= '0' && *env <= '9') {
        size_t d = (size_t)(*env++ - '0');
        if (mb > (max_mb - d) / 10) { mb = max_mb; break; }
        mb = mb * 10 + d;
    }
    *out_bytes = mb * (1024u * 1024u);
    return true;
}

CSRT_MINSIZE static void exclude_root_range(uintptr_t ex_lo, uintptr_t ex_hi) {
    for (size_t i = 0; i < g.segment_count; i++) {
        uintptr_t lo = g.segments[i].lo, hi = g.segments[i].hi;
        if (ex_hi <= lo || ex_lo >= hi) continue;
        if (ex_lo <= lo && ex_hi >= hi) {
            g.segments[i] = g.segments[--g.segment_count];
            i--;
        } else if (ex_lo <= lo) {
            g.segments[i].lo = ex_hi;
        } else if (ex_hi >= hi) {
            g.segments[i].hi = ex_lo;
        } else if (g.segment_count < MAX_SEGMENTS) {
            g.segments[g.segment_count].lo = ex_hi;
            g.segments[g.segment_count].hi = hi;
            g.segment_count++;
            g.segments[i].hi = ex_lo;
        }
    }
}

#if CSRT_HAS_CONCURRENT
static void install_signal_handlers(void);
extern int32_t csrt_processor_count(void);
#endif

__attribute__((noinline)) CSRT_MINSIZE void csrt_gc_init(void) {
    pthread_mutex_lock(&g_lock);
    if (!__atomic_load_n(&g.initialized, __ATOMIC_RELAXED)) {
#if !defined(_WIN32) && !defined(__wasi__)
    long ps = sysconf(_SC_PAGESIZE);
    if (ps >= 4096 && ((size_t)ps & ((size_t)ps - 1)) == 0) s_page_size = (size_t)ps;
#endif
    const char* env = getenv("CSRT_GC");
    g.enabled = !(env && env[0] == '0');
    env = getenv("CSRT_GC_STATS");
    g.stats = env && env[0] == '1';
    size_t trigger_bytes = 0;
    g.trigger_pinned = parse_env_mb("CSRT_GC_TRIGGER_MB", &trigger_bytes) && trigger_bytes > 0;
    g.min_trigger = g.trigger_pinned ? trigger_bytes : MIN_TRIGGER;
    g.trigger = g.min_trigger;
    g.growth_pct = 200;
    g.budget_floor = g.min_trigger;
#if CSRT_HAS_NURSERY
    // Built with --gc-nursery: on unless CSRT_GC_NURSERY=0.
    env = getenv("CSRT_GC_NURSERY");
    g.nursery = !(env && env[0] == '0');
    size_t nursery_bytes = 0;
    g.nursery_trigger_pinned = parse_env_mb("CSRT_GC_NURSERY_MB", &nursery_bytes) && nursery_bytes > 0;
    g.nursery_trigger_min = g.nursery_trigger_pinned ? nursery_bytes : NURSERY_MIN;
    g.nursery_trigger = g.nursery_trigger_min;
    g.major_old_budget = g.min_trigger;
    g.major_trigger = g.min_trigger;
#endif
#if CSRT_HAS_ARENA
#if defined(__linux__) && defined(MADV_HUGEPAGE)
    env = getenv("CSRT_GC_HUGEPAGE");
    g.hugepage_enabled = !(env && env[0] == '0');
#endif
    arena_init();
#endif
    env = getenv("CSRT_GC_STRESS");
    long stress = env ? atol(env) : 0;
    g.stress = stress > 0 ? (size_t)stress : 0;
#if defined(__GLIBC__)
#if !CSRT_HAS_LARGE_CACHE
    // Large objects (calloc from CALLOC_THRESHOLD up) come from glibc's heap rather than a fresh mapping each, so a sweep's freed blocks
    // are reused by the next ones, as NativeAOT reuses its large-object heap and as glibc already reuses every smaller block. Mapped
    // afresh, every large array paid a page fault per 4 KiB on first touch, and the 32 MiB of them a collection cycle frees went back to
    // the OS and were faulted in again. The trim threshold keeps up to two collection budgets of freed top-of-heap memory (the idle
    // trimmer still gives it back once allocation goes quiet); objects from 32 MiB up stay separate mappings. Not when a host loaded the
    // runtime (NativeLib): its allocator settings are the host's.
    if (!csrt_runtime_hosted) {
        mallopt(M_MMAP_THRESHOLD, 32 * 1024 * 1024);
        mallopt(M_TRIM_THRESHOLD, 2 * g.min_trigger < INT_MAX ? (int)(2 * g.min_trigger) : INT_MAX);
    }
#endif
    extern void* __libc_stack_end;
    g.stack_bottom = __libc_stack_end;
    // The process's main thread, unless a host first entered a library (NativeLib) on another of its threads.
    if (csrt_runtime_hosted && getpid() != (pid_t)syscall(SYS_gettid)) {
        g.stack_bottom = own_stack_bottom();
        if (!g.stack_bottom) g.stack_bottom = __builtin_frame_address(0);
    }
#elif defined(__APPLE__) || defined(_WIN32) || defined(__wasi__) || defined(__linux__)
    g.stack_bottom = own_stack_bottom();
    if (!g.stack_bottom) g.stack_bottom = __builtin_frame_address(0);
#else
    g.stack_bottom = __builtin_frame_address(0);
#endif
#if defined(_WIN32)
    cache_segments();
    thread_handles(&g.main_thread);
#elif defined(__APPLE__)
    ack_init();
    cache_segments();
#elif defined(__wasi__)
    cache_segments();
#else
    ack_init();
    dl_iterate_phdr(cache_segments, NULL);
#endif
    // g holds heap bounds (heap_min, large_min, large_gap_hi) that otherwise pin the lowest-addressed
    // large object forever; g.main_thread.managed is scanned explicitly through g.threads.
    exclude_root_range((uintptr_t)&g, (uintptr_t)(&g + 1));
    g.main_thread.thread = pthread_self();
    g.main_thread.stack_bottom = g.stack_bottom;
    g.main_thread.cache = tl_cache;
    tl_self = &g.main_thread;
    tls_bounds(&g.main_thread);
    g.main_thread.state = THREAD_RUNNING;
    g.threads = &g.main_thread;
#if !defined(__wasi__)
    if (csrt_runtime_hosted) note_init_thread();
#endif
#if CSRT_HAS_CONCURRENT
    {
        // Activate the signal-suspend world-stop handshake upfront on single-threaded binaries
        // compiled explicitly with --gc-concurrent so concurrent cycles run without waiting for
        // a second managed thread to attach.
        const char* ce = getenv("CSRT_GC_CONCURRENT");
        if ((!ce || atoi(ce) != 0) && !g.stress && csrt_processor_count() > 1) {
            install_signal_handlers();
            s_multithreaded = true;
        }
    }
#endif
    __atomic_store_n(&g.initialized, true, __ATOMIC_RELEASE);
    }
    pthread_mutex_unlock(&g_lock);
}

#if CSRT_HAS_LARGE_CACHE
__attribute__((noinline, cold)) CSRT_MINSIZE static void large_cache_drain(void) {
#ifdef __clang__
#pragma clang loop unroll(disable) vectorize(disable)
#endif
    for (size_t i = 0; i < s_large_cache_count; i++) {
        free((void*)~s_large_cache[i].ptr_inv);
        s_large_cache[i].ptr_inv = 0;
    }
    s_large_cache_count = 0;
    s_large_cache_bytes = 0;
}
#endif

static inline size_t large_alloc_size(size_t size) {
    // Keep at least one trailing slack byte so an interior pointer folded to obj+size-1 with a
    // negative offset (e.g. AArch64 ldurb [x20, #-1]) stays strictly inside [start, start+size).
#if CSRT_HAS_LARGE_CACHE
    if (size >= SIZE_MAX - LARGE_CACHE_ALIGN) return 0;
    if (size >= LARGE_CACHE_MIN && size <= LARGE_CACHE_MAX)
        return (size + LARGE_CACHE_ALIGN) & ~(LARGE_CACHE_ALIGN - 1);
#else
    if (size >= SIZE_MAX - 16) return 0;
#endif
    return (size + 16) & ~(size_t)15;
}

#if CSRT_HAS_LARGE_CACHE
static void* large_cache_take(size_t* size) {
    if (*size < LARGE_CACHE_MIN || *size > LARGE_CACHE_MAX) return NULL;
    size_t max_size = *size + (*size >> 2);
#ifdef __clang__
#pragma clang loop unroll(disable) vectorize(disable)
#endif
    for (size_t i = s_large_cache_count; i-- > 0; ) {
        size_t es = s_large_cache[i].size;
        if (es >= *size && es <= max_size) {
            void* p = (void*)~s_large_cache[i].ptr_inv;
            *size = es;
            s_large_cache_bytes -= es;
            s_large_cache[i] = s_large_cache[--s_large_cache_count];
            s_large_cache[s_large_cache_count].ptr_inv = 0;
            return p;
        }
    }
    return NULL;
}
#endif

__attribute__((noinline)) CSRT_MINSIZE static void* large_os_alloc(size_t size, bool clear) {
    void* p = NULL;
    if (clear && size >= CALLOC_THRESHOLD) {
        // calloc: glibc clears only memory that was used before (a block a sweep freed); fresh heap or mapped pages come zeroed.
        p = calloc(1, size);
    } else {
#ifdef _WIN32
        p = malloc(size);  // 16-byte aligned on Win64 (MEMORY_ALLOCATION_ALIGNMENT)
#else
        if (posix_memalign(&p, 16, size) != 0) p = NULL;
#endif
        if (p) {
            if (clear) memset(p, 0, size);
            // A collection can run before the caller stores the method table (after the lock is released):
            // the block is registered and the caller's registers point at it, so marking reads its first word,
            // which is malloc's free-list data until then.
            else *(void**)p = NULL;
        }
    }
    return p;
}

static inline void large_maybe_collect_locked(void) {
#if CSRT_HAS_NURSERY
    if (g.stress && ++g.stress_count % g.stress == 0) collect();
    else if (g.allocated_since_gc >= (g.nursery ? g.nursery_trigger : g.trigger)) collect();
#elif CSRT_HAS_CONCURRENT
    if (g.stress && ++g.stress_count % g.stress == 0) collect();
    else if (g.allocated_since_gc >= cm_threshold() && !g.collecting && !concurrent_trigger()) collect();
#else
    if (g.allocated_since_gc >= g.trigger || (g.stress && ++g.stress_count % g.stress == 0)) collect();
#endif
}

CSRT_MINSIZE static bool large_register_locked(void* p, size_t size) {
    if (g.large_count == g.large_capacity) {
        size_t capacity = g.large_capacity ? g.large_capacity * 2 : 64;
#if CSRT_HAS_CONCURRENT
        // The marker may be reading the old table: copy, and free the old one after the cycle.
        LargeObject* grown = malloc(capacity * sizeof *grown);
        if (!grown) return false;
        if (g.large_count) memcpy(grown, g.large, g.large_count * sizeof *grown);
        if (g.large && csrt_gc_marking) defer_free(g.large);
        else free(g.large);
#else
        LargeObject* grown = realloc(g.large, capacity * sizeof *grown);
        if (!grown) return false;
#endif
        g.large = grown;
        g.large_capacity = capacity;
    }
#if CSRT_HAS_NURSERY
    // Large objects are born old, and the runtime may fill one before any barrier runs.
    g.large[g.large_count++] = (LargeObject){ p, size, false, 0, true };
    g.old_promoted_since_major += size;
    g.large_live_bytes += size;
    g.large_dirty = true;
#elif CSRT_HAS_CONCURRENT
    g.large[g.large_count++] = (LargeObject){ p, size, csrt_gc_marking != 0, 0 };  // black during a cycle
#else
    g.large[g.large_count++] = (LargeObject){ p, size, false, 0 };
#endif
    note_range((uintptr_t)p, (uintptr_t)p + size);
    g.allocated_since_gc += size;
    __atomic_store_n(&g.total_allocated, g.total_allocated + size, __ATOMIC_RELAXED);
    if (__builtin_expect(__atomic_load_n(&thread_alloc_active, __ATOMIC_RELAXED), 0)) {
        thread_alloc_seed_if_needed();
        tl_allocated_claimed += size;
    }
    size_t heap = g.live_bytes + g.allocated_since_gc;
    if (heap > g.peak_heap) g.peak_heap = heap;
    return true;
}

static inline void* large_finish_locked(void* p, size_t size) {
    bool ok = large_register_locked(p, size);
    gc_unlock();
    if (!ok) { free(p); return NULL; }
    return p;
}

#if CSRT_HAS_NURSERY
__attribute__((noinline, cold)) CSRT_MINSIZE static void* alloc_small_slow(uint32_t cls) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    SizeClass* sc = &g.classes[cls];
    AllocCache* cache = &tl_cache[cls];
    bool collected = false;
    void* result = NULL;
    // Stress collections are minors too (a major every 32): they exercise the write barriers.
    if (g.stress && g.enabled && ++g.stress_count % g.stress == 0 && !g.collecting) { collect(); collected = true; }
    for (;;) {
        if (g.enabled && !g.collecting) {
            if (g.nursery) {
                if (g.allocated_since_gc >= g.nursery_trigger) { collect(); collected = true; }
            } else if (g.allocated_since_gc >= g.trigger) {
                collect(); collected = true; }
        }
        if (cache->free_bits || claim_word(sc, cache, cls)) break;
        if (!g.enabled || collected) goto out;
        g.force_major = true;
        collect();
        collected = true;
    }
    size_t heap = g.live_bytes + g.allocated_since_gc;
    if (heap > g.peak_heap) g.peak_heap = heap;
    uint64_t bits = cache->free_bits;
    if (g.stress) {
        size_t w;
        Chunk* c = cache_word(cache, &w);
        uint64_t back = bits & (bits - 1);
        c->allocated[w] &= ~back;
        c->live -= (uint32_t)__builtin_popcountll(back);
        if (__builtin_expect(thread_alloc_active, 0)) {
            size_t returned = (size_t)__builtin_popcountll(back) * k_size_classes[cls];
            tl_allocated_claimed = tl_allocated_claimed > returned ? tl_allocated_claimed - returned : 0;
        }
        bits &= -bits;
        if (tl_self) tl_self->claimed[cls] = bits;
    }
    cache->free_bits = bits & (bits - 1);
    result = cache->word_base + (size_t)__builtin_ctzll(bits) * k_size_classes[cls];
out:
    gc_unlock();
    return result;
}
#else
// Keep the single-generation shapes identical to main: a shared `!g.collecting` wrapper around the
// trigger check grew alloc_small_slow by ~60 bytes on aarch64 and tipped typeinfo's RX LOAD over a
// 64 KiB file boundary (+4 KiB file size).
__attribute__((noinline, cold)) CSRT_MINSIZE static void* alloc_small_slow(uint32_t cls) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    SizeClass* sc = &g.classes[cls];
    AllocCache* cache = &tl_cache[cls];
    bool collected = false;
    void* result = NULL;
    if (g.stress && g.enabled && ++g.stress_count % g.stress == 0 && !g.collecting) { collect(); collected = true; }
    for (;;) {
#if CSRT_HAS_CONCURRENT
        if (g.enabled && g.allocated_since_gc >= cm_threshold() && !g.collecting && !concurrent_trigger()) { collect(); collected = true; }
#else
        if (g.enabled && g.allocated_since_gc >= g.trigger && !g.collecting) { collect(); collected = true; }
#endif
        if (cache->free_bits || claim_word(sc, cache, cls)) break;
        if (!g.enabled || collected) goto out;
        collect();
        collected = true;
    }
    size_t heap = g.live_bytes + g.allocated_since_gc;
    if (heap > g.peak_heap) g.peak_heap = heap;
    uint64_t bits = cache->free_bits;
    if (g.stress) {
        // Hand back all but one slot, so that the next allocation of this class is slow too.
        size_t w;
        Chunk* c = cache_word(cache, &w);
        uint64_t back = bits & (bits - 1);
        c->allocated[w] &= ~back;
        if (__builtin_expect(thread_alloc_active, 0)) {
            size_t returned = (size_t)__builtin_popcountll(back) * k_size_classes[cls];
            tl_allocated_claimed = tl_allocated_claimed > returned ? tl_allocated_claimed - returned : 0;
        }
        bits &= -bits;
        if (tl_self) tl_self->claimed[cls] = bits;
    }
    cache->free_bits = bits & (bits - 1);
    result = cache->word_base + (size_t)__builtin_ctzll(bits) * k_size_classes[cls];
out:
    gc_unlock();
    return result;
}
#endif

__attribute__((noinline)) CSRT_MINSIZE static void* alloc_large_slow(size_t size, bool clear) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    size_t alloc_size = large_alloc_size(size);
    if (!alloc_size) return NULL;

#if CSRT_HAS_LARGE_CACHE
    gc_lock();
    if (g.enabled) large_maybe_collect_locked();
    void* cached = large_cache_take(&alloc_size);
    if (cached) return large_finish_locked(cached, alloc_size);
    gc_unlock();
#else
    if (g.enabled) {
        gc_lock();
        large_maybe_collect_locked();
        gc_unlock();
    }
#endif

    // Allocate and zero OS memory outside g.lock so other threads do not stall behind calloc/memset.
    void* p = large_os_alloc(alloc_size, clear);
#if CSRT_HAS_LARGE_CACHE
    if (!p) {
        bool drained = false;
        gc_lock();
        if (s_large_cache_count) { large_cache_drain(); drained = true; }
        gc_unlock();
        if (drained) p = large_os_alloc(alloc_size, clear);
    }
#endif
    if (!p && g.enabled) {
        gc_lock();
#if CSRT_HAS_NURSERY
        g.force_major = true;
#endif
        collect();
#if CSRT_HAS_LARGE_CACHE
        p = large_cache_take(&alloc_size);
        if (p) return large_finish_locked(p, alloc_size);
        if (s_large_cache_count) large_cache_drain();
#endif
        gc_unlock();
        p = large_os_alloc(alloc_size, clear);
    }
    if (!p) return NULL;

    gc_lock();
    return large_finish_locked(p, alloc_size);
}

static inline void* gc_alloc(size_t size, bool clear) {
    if (__builtin_expect(size > LARGE_LIMIT, 0)) {
        void* large = alloc_large_slow(size, clear);
#if CSRT_HAS_CONCURRENT
        // Under --gc-concurrent, large objects allocate black during a cycle so ConcurrentBarrierElision
        // can still elide logging stores of them. Under --gc-nursery, large objects are NOT kept in
        // tl_cache and another thread's preemptive minor GC clears obj->dirty/g_large_cards without
        // re-dirtying them, so NurseryBarrierElision must never treat large allocations as fresh.
        FRESH(large);
#endif
        return large;
    }
    uint32_t cls = size_class_of(size);
    AllocCache* cache = &tl_cache[cls];
    uint64_t bits = cache->free_bits;
    void* slot;
    if (__builtin_expect(bits != 0, 1)) {
        cache->free_bits = bits & (bits - 1);
        slot = cache->word_base + (size_t)__builtin_ctzll(bits) * k_size_classes[cls];
    } else {
        slot = alloc_small_slow(cls);
        if (!slot) return NULL;
    }
    FRESH(slot);
    if (clear) {
        // Zero word 0 (MethodTable*) with a single pointer-width store before memset, with a
        // signal fence so the compiler cannot sink the NULL store past memset; otherwise STW
        // (SIG_SUSPEND / SuspendThread) interrupting a bytewise ERMS rep stosb could expose a
        // half-zeroed non-null MethodTable* or torn field pointers under the old MethodTable*.
        __atomic_store_n((void**)slot, NULL, __ATOMIC_RELAXED);
        __atomic_signal_fence(__ATOMIC_SEQ_CST);
        memset((uint8_t*)slot + sizeof(void*), 0, k_size_classes[cls] - sizeof(void*));
    }
    return slot;
}

void* csrt_gc_alloc(size_t size) { return gc_alloc(size, true); }

void* csrt_gc_alloc_noclear(size_t size) { return gc_alloc(size, false); }

/// GC.CollectionCount(generation): gen 0 counts every collection; higher gens count majors only
/// (majors == all collections when the nursery is not compiled in).
int64_t csrt_gc_collection_count(int32_t generation) {
    gc_lock();
#if CSRT_HAS_NURSERY
    int64_t n = generation <= 0 ? (int64_t)g.collections : (int64_t)g.major_collections;
#else
    (void)generation;
    int64_t n = (int64_t)g.collections;
#endif
    gc_unlock();
    return n;
}

/// GC.GetTotalAllocatedBytes: every byte handed out so far (allocation caches count when they claim slots).
int64_t csrt_gc_total_allocated(void) { return (int64_t)__atomic_load_n(&g.total_allocated, __ATOMIC_RELAXED); }

/// Enables per-thread claimed-byte tracking when the program calls GC.GetAllocatedBytesForCurrentThread().
/// Programs that never reference this helper keep thread_alloc_active constant false so LTO folds the updates away.
void csrt_gc_enable_thread_alloc_tracking(void) {
    __atomic_store_n(&thread_alloc_active, true, __ATOMIC_RELEASE);
}

/// GC.GetAllocatedBytesForCurrentThread: bytes allocated on the managed heap by the calling thread.
/// Computed from thread-local claimed bytes minus unused slots still in tl_cache (zero hot-path cost).
int64_t csrt_gc_allocated_bytes_for_current_thread(void) {
    if (!__atomic_load_n(&thread_alloc_active, __ATOMIC_RELAXED))
        csrt_gc_enable_thread_alloc_tracking();
    thread_alloc_seed_if_needed();
    size_t unused = 0;
    for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
        uint64_t free_bits = tl_cache[cls].free_bits;
        if (free_bits) unused += (size_t)__builtin_popcountll(free_bits) * k_size_classes[cls];
    }
    size_t claimed = tl_allocated_claimed;
    return (int64_t)(claimed > unused ? claimed - unused : 0);
}

/// GC.GetTotalPauseDuration in 100-ns ticks: the collections' stop-the-world time.
int64_t csrt_gc_total_pause_ticks(void) {
    gc_lock();
    int64_t ticks = (int64_t)(g.total_gc_seconds * 1e7);
    gc_unlock();
    return ticks;
}

/// GC.GetGenerationBudget(0), the System.Runtime counter gen-0-gc-budget (#455): what may be allocated before the next collection.
int64_t csrt_gc_budget(void) {
    gc_lock();
    int64_t budget = (int64_t)g.trigger;
    gc_unlock();
    return budget;
}

/// GC.GetLastGCPercentTimeInGC, the counter time-in-gc: the last collection's pause as a percentage of the time from the end of the
/// collection before it to the end of this one (adapt_budget measures both).
int32_t csrt_gc_last_percent_time_in_gc(void) {
    gc_lock();
    int32_t percent = g.last_gc_percent;
    gc_unlock();
    return percent;
}

int64_t csrt_gc_total_memory(void) {
    gc_lock();
    int64_t total = (int64_t)(g.live_bytes + g.allocated_since_gc);
    gc_unlock();
    return total;
}

// ---------------------------------------------------------------------------------------------
// Marking
// ---------------------------------------------------------------------------------------------
__attribute__((noinline, cold)) CSRT_MINSIZE static void* mmap_grow(void* old, size_t old_bytes, size_t new_bytes) {
#if defined(__wasi__)
    // One thread: nothing can hold the allocator's lock while the collector runs.
    (void)old_bytes;
    void* grown = realloc(old, new_bytes);
    if (!grown) { static const char m[] = "csrt: out of memory (gc metadata)\n"; (void)!write(2, m, sizeof m - 1); abort(); }
#elif defined(_WIN32)
    void* grown = VirtualAlloc(NULL, new_bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!grown) { static const char m[] = "csrt: out of memory (gc metadata)\n"; (void)!_write(2, m, sizeof m - 1); abort(); }
    if (old) { memcpy(grown, old, old_bytes); VirtualFree(old, 0, MEM_RELEASE); }
#else
    void* grown = mmap(NULL, new_bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (grown == MAP_FAILED) { static const char m[] = "csrt: out of memory (gc metadata)\n"; (void)!write(2, m, sizeof m - 1); abort(); }
    if (old) { memcpy(grown, old, old_bytes); munmap(old, old_bytes); }
#endif
    return grown;
}

#if !defined(__wasi__)
CSRT_MINSIZE static void mmap_free(void* p, size_t bytes) {
    if (!p) return;
#if defined(_WIN32)
    (void)bytes;
    VirtualFree(p, 0, MEM_RELEASE);
#else
    munmap(p, bytes);
#endif
}
#endif

static void defer_large(void* ptr, size_t size) {
    if (g.deferred_count == g.deferred_capacity) {
        size_t capacity = g.deferred_capacity ? g.deferred_capacity * 2 : 1024;
        g.deferred_free = mmap_grow(g.deferred_free, g.deferred_capacity * sizeof *g.deferred_free, capacity * sizeof *g.deferred_free);
        g.deferred_capacity = capacity;
    }
#if CSRT_HAS_LARGE_CACHE
    g.deferred_free[g.deferred_count++] = (DeferredLarge){ ptr, size };
#else
    (void)size;
    g.deferred_free[g.deferred_count++] = ptr;
#endif
}

CSRT_MINSIZE static void flush_deferred_large(bool evict_stale) {
#if CSRT_HAS_LARGE_CACHE
    // Every entry still in large_cache survived an entire mutator phase unused; evict it before caching newly freed blocks.
    if (evict_stale && s_large_cache_count) large_cache_drain();
#ifdef __clang__
#pragma clang loop unroll(disable) vectorize(disable)
#endif
    for (size_t i = 0; i < g.deferred_count; i++) {
        void* p = g.deferred_free[i].ptr;
        size_t sz = g.deferred_free[i].size;
        if (sz >= LARGE_CACHE_MIN && sz <= LARGE_CACHE_MAX
            && s_large_cache_count < LARGE_CACHE_SLOTS
            && s_large_cache_bytes + sz <= g.min_trigger) {
            // Wipe dead object contents before caching so no stale data lingers in recycled blocks.
            memset(p, 0, sz);
            s_large_cache[s_large_cache_count++] = (LargeCacheEntry){ ~(uintptr_t)p, sz };
            s_large_cache_bytes += sz;
        } else {
            free(p);
        }
    }
#else
    (void)evict_stale;
    for (size_t i = 0; i < g.deferred_count; i++) free(g.deferred_free[i]);
#endif
    g.deferred_count = 0;
}

__attribute__((noinline, cold)) CSRT_MINSIZE static void mark_stack_grow(void) {
    // mmap, not realloc: this runs with the world stopped.
    size_t capacity = g.mark_capacity ? g.mark_capacity * 2 : 4096;
    g.mark_stack = mmap_grow(g.mark_stack, g.mark_capacity * sizeof *g.mark_stack, capacity * sizeof *g.mark_stack);
    g.mark_capacity = capacity;
}


static inline __attribute__((always_inline)) void mark_push(uint8_t* start, size_t size) {
    if (__builtin_expect(g.mark_count == g.mark_capacity, 0)) mark_stack_grow();
    g.mark_stack[g.mark_count].start = start;
    g.mark_stack[g.mark_count].size = size;
    g.mark_count++;
}

/// Heapsort by start address (in place, no allocation: glibc's qsort may malloc).
CSRT_MINSIZE static void sort_large(LargeObject* a, size_t n) {
    if (n < 2) return;
    // Between collections the table is almost sorted (survivors stay in order, new objects are
    // appended, malloc mostly hands out rising addresses): then an insertion sort is a few passes
    // over the table, where the heapsort took ~n log n swaps (36,000 large objects in a server).
    size_t descents = 0;
    for (size_t i = 1; i < n && descents <= 64; i++) descents += a[i].start < a[i - 1].start;
    if (descents <= 64) {
        for (size_t i = 1; i < n; i++) {
            if (a[i].start >= a[i - 1].start) continue;
            LargeObject t = a[i];
            size_t j = i;
            while (j > 0 && a[j - 1].start > t.start) { a[j] = a[j - 1]; j--; }
            a[j] = t;
        }
        return;
    }
    for (size_t start = n / 2; start-- > 0;)
        for (size_t root = start, child; (child = 2 * root + 1) < n; root = child) {
            if (child + 1 < n && a[child].start < a[child + 1].start) child++;
            if (a[root].start >= a[child].start) break;
            LargeObject t = a[root]; a[root] = a[child]; a[child] = t;
        }
    for (size_t end = n - 1; end > 0; end--) {
        LargeObject t = a[0]; a[0] = a[end]; a[end] = t;
        for (size_t root = 0, child; (child = 2 * root + 1) < end; root = child) {
            if (child + 1 < end && a[child].start < a[child + 1].start) child++;
            if (a[root].start >= a[child].start) break;
            t = a[root]; a[root] = a[child]; a[child] = t;
        }
    }
}

// Conservative scanning reads every word of stacks, TLS and data segments on purpose; under
// AddressSanitizer (csharpc --sanitize=address) those reads must not be checked.
#if CSRT_ASAN
#define CSRT_GC_NO_SANITIZE __attribute__((no_sanitize("address")))
// The fake stack (use-after-return detection) moves locals off the real stack, where a conservative
// collector can't see them; leak detection doesn't understand GC-managed memory.
const char* __asan_default_options(void) { return "detect_stack_use_after_return=0:detect_leaks=0"; }
#else
#define CSRT_GC_NO_SANITIZE
#endif

/// Tight range and widest empty gap over the sorted large-object table, so mark_candidate skips
/// binary-searching g.large for pointers in the brk-to-mmap gap or outside all large objects.
CSRT_MINSIZE static void update_large_bounds(const LargeObject* a, size_t n) {
    if (n == 0) {
        g.large_min = g.large_max = g.large_gap_lo = g.large_gap_hi = 0;
        return;
    }
    g.large_min = (uintptr_t)a[0].start;
    uintptr_t max_end = (uintptr_t)a[0].start + a[0].size;
    uintptr_t best_lo = 0, best_hi = 0, best_gap = 0;
    for (size_t i = 1; i < n; i++) {
        uintptr_t cur_start = (uintptr_t)a[i].start;
        if (cur_start > max_end) {
            uintptr_t gap = cur_start - max_end;
            if (gap > best_gap) { best_gap = gap; best_lo = max_end; best_hi = cur_start; }
        }
        uintptr_t end = cur_start + a[i].size;
        if (end > max_end) max_end = end;
    }
    g.large_max = max_end;
    g.large_gap_lo = best_lo;
    g.large_gap_hi = best_hi;
}

/// The slot an offset into a chunk's slot area falls in, without a division: exact for offsets below
/// 2^18 (CHUNK_SIZE) and sizes up to 65552 (2^35 scaling keeps the error under 1/size across all slots).
static inline __attribute__((always_inline)) size_t slot_of(const Chunk* c, size_t offset) {
    return (size_t)(((uint64_t)offset * c->slot_magic) >> 35);
}

/// Out-of-line large-object lookup for mark_candidate: binary searches the sorted large table
/// and caches CSRT_MT_NO_REFERENCES on first mark so subsequent collections mark pointer-free
/// slabs/buffers without pushing them onto the mark stack or touching their pages.
CSRT_GC_NO_SANITIZE __attribute__((noinline)) CSRT_MINSIZE static void mark_large_candidate(uintptr_t word) {
#if CSRT_HAS_CONCURRENT
    // The table the cycle sorted: mutators may append to (or regrow) g.large while the marker reads it.
    LargeObject* table = cm_large;
    size_t lo = 0, hi = cm_large_count;
#else
    LargeObject* table = g.large;
    size_t lo = 0, hi = g.large_count;
#endif
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &table[mid];
        if (word < (uintptr_t)obj->start) hi = mid;
        else if (word >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else {
            if (!obj->marked) {
                obj->marked = true;
                if (obj->no_refs == 1) return;
                if (obj->no_refs == 0) {
#if CSRT_HAS_CONCURRENT
                    const csrt_MethodTable* mt = __atomic_load_n((const csrt_MethodTable* const*)obj->start, __ATOMIC_ACQUIRE);
#else
                    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)obj->start;
#endif
                    if (!mt) return;
                    if (mt->flags & CSRT_MT_NO_REFERENCES) { obj->no_refs = 1; return; }
                    obj->no_refs = 2;
                }
                mark_push(obj->start, obj->size);
            }
            return;
        }
    }
}

static inline __attribute__((always_inline)) void mark_chunk_slot(Chunk* c, uintptr_t word, uintptr_t base) {
#if CSRT_HAS_NURSERY
    if (g.minor && !c->young) return;
#endif
    size_t offset = word - base;
#if CSRT_HAS_CONCURRENT
    uint32_t obj_size = __atomic_load_n(&c->object_size, __ATOMIC_ACQUIRE);
    if (obj_size == 0 || offset < CHUNK_HEADER) return;
    size_t index = slot_of(c, offset - CHUNK_HEADER);
    if (index >= c->slots) return;
    uint64_t bit = (uint64_t)1 << (index & 63);
    if (!(__atomic_load_n(&c->allocated[index >> 6], __ATOMIC_ACQUIRE) & bit)) return;
    if (__atomic_load_n(&c->marked[index >> 6], __ATOMIC_RELAXED) & bit) return;
    // Mutators set mark bits too while a cycle runs (allocation is black, claim_word): atomically
    // then, and with a plain store in stop-the-world collections (a locked OR per object cost
    // single-threaded allocation benchmarks several % of their wall time).
    if (__builtin_expect(__atomic_load_n(&cm_active, __ATOMIC_RELAXED), 0)) {
        if (__atomic_fetch_or(&c->marked[index >> 6], bit, __ATOMIC_RELAXED) & bit) return;
    } else bit_set(c->marked, index);
    mark_push((uint8_t*)base + CHUNK_HEADER + index * obj_size, obj_size);
#else
    if (c->object_size == 0 || offset < CHUNK_HEADER) return;
    size_t index = slot_of(c, offset - CHUNK_HEADER);
    if (index >= c->slots || !bit_get(c->allocated, index) || bit_get(c->marked, index)) return;
    bit_set(c->marked, index);
    mark_push((uint8_t*)base + CHUNK_HEADER + index * c->object_size, c->object_size);
#endif
}

#if CSRT_HAS_ARENA
__attribute__((noinline, cold)) CSRT_MINSIZE static Chunk* find_overflow_chunk(uintptr_t word) {
#if CSRT_HAS_CONCURRENT
    uintptr_t cmin = __atomic_load_n(&g.chunk_min, __ATOMIC_ACQUIRE);
    uintptr_t cmax = __atomic_load_n(&g.chunk_max, __ATOMIC_ACQUIRE);
#else
    uintptr_t cmin = g.chunk_min, cmax = g.chunk_max;
#endif
    if (word < cmin || word >= cmax) return NULL;
    uintptr_t base = word & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_CONCURRENT
    return chunk_set_contains_unlocked(base) ? (Chunk*)base : NULL;
#else
    return chunk_set_contains(base) ? (Chunk*)base : NULL;
#endif
}
#endif

/// If `word` points into a live, unmarked heap object, marks it and queues it for scanning.
static inline __attribute__((always_inline)) void mark_candidate(uintptr_t word) {
    if (!word) return;
#if CSRT_HAS_ARENA
#if CSRT_HAS_CONCURRENT
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
#else
    uintptr_t used = g.arena_used;
#endif
    Chunk* c = NULL;
    if (__builtin_expect(word - g.arena_base < used, 1)) {
        c = (Chunk*)(word & ~(CHUNK_SIZE - 1));
    } else {
#if CSRT_HAS_CONCURRENT
        uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
        uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
        if (word < hmin || word >= hmax) return;
        if (__builtin_expect(__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE), 0))
            c = find_overflow_chunk(word);
#else
        if (word < g.heap_min || word >= g.heap_max) return;
        if (__builtin_expect(g.arena_overflow, 0))
            c = find_overflow_chunk(word);
#endif
    }
    if (c) {
        mark_chunk_slot(c, word, (uintptr_t)c);
        return;
    }
#if CSRT_HAS_NURSERY
    if (g.minor) return;
#endif
    if (word >= g.large_min && word < g.large_max && (word < g.large_gap_lo || word >= g.large_gap_hi))
        mark_large_candidate(word);
#else
#if CSRT_HAS_CONCURRENT
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    if (word < hmin || word >= hmax) return;
    uintptr_t cmin = __atomic_load_n(&g.chunk_min, __ATOMIC_ACQUIRE);
    uintptr_t cmax = __atomic_load_n(&g.chunk_max, __ATOMIC_ACQUIRE);
#else
    if (word < g.heap_min || word >= g.heap_max) return;
    uintptr_t cmin = g.chunk_min, cmax = g.chunk_max;
#endif
    if (word >= cmin && word < cmax) {
        uintptr_t base = word & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_CONCURRENT
        if (chunk_set_contains_unlocked(base)) {
#else
        if (chunk_set_contains(base)) {
#endif
            mark_chunk_slot((Chunk*)base, word, base);
            return;
        }
    }

#if CSRT_HAS_NURSERY
    // Large objects are old: a minor collection ignores them as mark roots (cards scan their bodies).
    if (g.minor) return;
#endif

    // Large objects: range + widest-gap filter before binary search.
    if (word >= g.large_min && word < g.large_max && (word < g.large_gap_lo || word >= g.large_gap_hi))
        mark_large_candidate(word);
#endif
}

/// The start of the live heap object `p` points into, or NULL (MemoryMarshal.TryGetArray: Memory<T> is a
/// bare { pointer, length }, and the collector knows which array an interior pointer belongs to).
/// The large object containing `word`, outside a collection: the table is sorted at each collection, and
/// objects allocated since then are appended unsorted (a short tail, scanned; sorted once it grows).
static LargeObject* find_large_between_collections(uintptr_t word) {
#if CSRT_HAS_CONCURRENT
    if (g.large_count - g.large_sorted > 64 && !csrt_gc_marking) {
        sort_large_appended(g.large, g.large_sorted, g.large_count);
#else
    if (g.large_count - g.large_sorted > 64) {
        sort_large(g.large, g.large_count);
#endif
        g.large_sorted = g.large_count;
    }
    size_t lo = 0, hi = g.large_sorted;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &g.large[mid];
        if (word < (uintptr_t)obj->start) hi = mid;
        else if (word >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else return obj;
    }
    for (size_t i = g.large_sorted; i < g.large_count; i++)
        if (word >= (uintptr_t)g.large[i].start && word < (uintptr_t)g.large[i].start + g.large[i].size) return &g.large[i];
    return NULL;
}

void* csrt_gc_object_base(const void* p) {
    uintptr_t word = (uintptr_t)p;
    void* result = NULL;
    gc_lock();
    if (word >= g.heap_min && word < g.heap_max) {
        uintptr_t base = word & ~(CHUNK_SIZE - 1);
        if (chunk_set_contains(base)) {
            Chunk* c = (Chunk*)base;
            size_t offset = word - base;
            if (c->object_size != 0 && offset >= CHUNK_HEADER) {
                size_t index = (offset - CHUNK_HEADER) / c->object_size;
                if (index < c->slots && bit_get(c->allocated, index)) result = (uint8_t*)base + CHUNK_HEADER + index * c->object_size;
            }
        } else {
            LargeObject* obj = find_large_between_collections(word);
            if (obj) result = obj->start;
        }
    }
    gc_unlock();
    return result;
}

CSRT_GC_NO_SANITIZE static void scan_range(const void* from, const void* to) {
    uintptr_t lo = ((uintptr_t)from + sizeof(void*) - 1) & ~(uintptr_t)(sizeof(void*) - 1);
    for (const uintptr_t* p = (const uintptr_t*)lo; (const void*)(p + 1) <= to; p++) mark_candidate(*p);
}

static inline __attribute__((always_inline)) void scan_object(uint8_t* start, size_t size) {
    // Word 0 is the method-table pointer (static data, never a heap reference); strings and
    // arrays of primitives hold no references, so they have nothing to scan at all.
    // (The compiler also emits element-typed array method tables, e.g. "System.Int32[]", with the flag.)
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)start;
    // mt == NULL: freshly allocated block whose caller has not stored the method table yet (no fields written; unzeroed noclear large blocks hold malloc data until then).
    if (!mt) return;
    uint32_t flags = mt->flags;
    if (flags & CSRT_MT_NO_REFERENCES) return;
    if (flags & CSRT_MT_REF_BITMAP) {
        uint32_t bits = mt->reserved;
        size_t max_words = size > sizeof(void*) ? (size - sizeof(void*)) / sizeof(void*) : 0;
        if (max_words < 32) bits &= ((uint32_t)1u << max_words) - 1u;
        const uintptr_t* words = (const uintptr_t*)start + 1;
        while (bits) {
            int idx = __builtin_ctz(bits);
            bits &= bits - 1u;
            mark_candidate(words[idx]);
        }
        return;
    }
    if ((flags & (CSRT_MT_REFERENCE_ELEMENTS | CSRT_MT_MDARRAY | CSRT_MT_SYNTHESIZED_ARRAY)) == CSRT_MT_REFERENCE_ELEMENTS
        && mt->reserved == sizeof(void*)) {
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        int64_t len = ((const csrt_Array*)start)->length;
        if (len <= 0) return;
        size_t max_bytes = size > sizeof(csrt_Array) ? size - sizeof(csrt_Array) : 0;
        size_t used = (size_t)len <= max_bytes / sizeof(void*) ? (size_t)len * sizeof(void*) : max_bytes;
        scan_range(start + sizeof(csrt_Array), start + sizeof(csrt_Array) + used);
        return;
    }
    scan_range(start + sizeof(void*), start + size);
}

/// Marks everything reachable from the mark stack. Objects popped go through a small FIFO and are
/// prefetched when they enter it, so each is in cache by the time it is scanned: the marker is
/// bound by misses on the objects it visits (OpenJDK's and Boehm's prefetch-on-grey).
#define MARK_PREFETCH 8
__attribute__((noinline)) static void drain(void) {
    struct { uint8_t* start; size_t size; } fifo[MARK_PREFETCH];
    size_t head = 0, filled = 0;
    for (;;) {
        while (filled < MARK_PREFETCH && g.mark_count) {
            g.mark_count--;
            size_t slot = (head + filled) % MARK_PREFETCH;
            fifo[slot].start = g.mark_stack[g.mark_count].start;
            fifo[slot].size = g.mark_stack[g.mark_count].size;
            __builtin_prefetch(fifo[slot].start);
            filled++;
        }
        if (!filled) return;
        uint8_t* start = fifo[head].start;
        size_t size = fifo[head].size;
        head = (head + 1) % MARK_PREFETCH;
        filled--;
        scan_object(start, size);
    }
}

// Parallel marking (native pthread targets). Uses atomic mark-bit claiming (fast non-atomic read
// check before relaxed atomic fetch_or) with thread-local mark stacks + prefetch FIFO and a coarse
// mutex-guarded shared work-stealing stack, avoiding per-object ownership routing and hardware
// division. Supports both major STW and nursery minor collections.
// CSRT_GC_PARALLEL=0 forces serial, =1 forces always-parallel, unset/-1 auto-engages once
// g_mark_heavy or live_bytes >= 32 MiB (and mark_count >= 64 so tiny minors stay serial).
#if CSRT_HAS_PARALLEL_MARK
typedef struct { uint8_t* start; size_t size; } MarkItem;
#define MAX_HELPERS 7
#define SHARED_PUBLISH_THRESH 256
#define SHARED_PUBLISH_BATCH  128
#define SHARED_STEAL_BATCH    64
#define RAW_SCAN ((size_t)1 << (sizeof(size_t) * 8 - 1))

extern int32_t csrt_processor_count(void);

typedef struct {
    MarkItem* items;
    size_t count, capacity;
} MarkBuf;

static int g_mark_heavy;
static int g_nworkers;
static int nwait;
static atomic_int nwait_hint;
static atomic_int mark_done;
static pthread_mutex_t work_mu = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t work_cv = PTHREAD_COND_INITIALIZER;
static MarkBuf shared_work;

static struct {
    int n, idle, epoch, exit_flag, ready;
    atomic_int finished, exited;
    pthread_mutex_t mu;
    pthread_cond_t cv;
    pthread_t threads[MAX_HELPERS];
    MarkBuf bufs[MAX_HELPERS];
    MarkBuf self;
} pool = { .mu = PTHREAD_MUTEX_INITIALIZER, .cv = PTHREAD_COND_INITIALIZER };

static void cpu_relax(void) {
#if defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#elif defined(__aarch64__)
    __asm__ __volatile__("isb" ::: "memory");
#else
    ;
#endif
}

static bool (*g_parallel_prepare_fn)(void);
static void (*g_parallel_drain_fn)(void);
static void (*g_parallel_after_fn)(double mark_s, bool was_parallel);
static void (*g_parallel_shutdown_fn)(void);

CSRT_MINSIZE static int parallel_setting(void) {
    static int cached = -2;
    if (cached != -2) return cached;
    const char* e = getenv("CSRT_GC_PARALLEL");
    cached = (e && *e) ? atoi(e) : -1;
    return cached;
}

CSRT_MINSIZE static bool want_parallel(void) {
    if (g.stress) return false;
    int mode = parallel_setting();
    if (mode == 0 || csrt_processor_count() < 2) return false;
    if (mode > 0) return true;
    return g_mark_heavy || g.live_bytes >= (size_t)48 * 1024 * 1024;
}

static LargeObject* find_large(uintptr_t word, size_t* index_out) {
    size_t lo = 0, hi = g.large_count;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &g.large[mid];
        if (word < (uintptr_t)obj->start) hi = mid;
        else if (word >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else {
            if (index_out) *index_out = mid;
            return obj;
        }
    }
    return NULL;
}

static inline void markbuf_grow(MarkBuf* b, size_t need) {
    size_t cap = b->capacity ? b->capacity * 2 : 4096;
    while (cap < need) cap *= 2;
    b->items = mmap_grow(b->items, b->capacity * sizeof(MarkItem), cap * sizeof(MarkItem));
    b->capacity = cap;
}

static inline void local_push(MarkBuf* b, uint8_t* start, size_t size) {
    if (__builtin_expect(b->count == b->capacity, 0))
        markbuf_grow(b, b->count + 1);
    b->items[b->count].start = start;
    b->items[b->count].size = size;
    b->count++;
}

static inline void shared_publish(MarkBuf* b, size_t max_batch) {
    if (b->count < 2) return;
    size_t batch = b->count / 2;
    if (batch > max_batch) batch = max_batch;
    if (!batch) return;
    pthread_mutex_lock(&work_mu);
    if (shared_work.count + batch > shared_work.capacity)
        markbuf_grow(&shared_work, shared_work.count + batch);
    memcpy(shared_work.items + shared_work.count, b->items + b->count - batch, batch * sizeof(MarkItem));
    shared_work.count += batch;
    b->count -= batch;
    pthread_cond_broadcast(&work_cv);
    pthread_mutex_unlock(&work_mu);
}

static inline bool chunk_exists_stw(uintptr_t base) {
#if CSRT_HAS_ARENA
    if (base - g.arena_base < g.arena_used) return true;
    return __builtin_expect(g.arena_overflow, 0) && chunk_set_contains(base);
#else
    return chunk_set_contains(base);
#endif
}

static inline void mark_candidate_parallel(MarkBuf* b, uintptr_t word) {
    if (!word) return;
#if CSRT_HAS_ARENA
    Chunk* c = NULL;
    if (__builtin_expect(word - g.arena_base < g.arena_used, 1)) {
        c = (Chunk*)(word & ~(CHUNK_SIZE - 1));
    } else {
        if (word < g.heap_min || word >= g.heap_max) return;
        if (__builtin_expect(g.arena_overflow, 0)) {
            uintptr_t base = word & ~(CHUNK_SIZE - 1);
            if (word >= g.chunk_min && word < g.chunk_max && chunk_set_contains(base))
                c = (Chunk*)base;
        }
    }
    if (c) {
#if CSRT_HAS_NURSERY
        if (g.minor && !c->young) return;
#endif
        size_t offset = word - (uintptr_t)c;
        uint32_t obj_size = c->object_size;
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        uint64_t bit = (uint64_t)1 << (index & 63);
        size_t wi = index >> 6;
        if (!(c->allocated[wi] & bit)) return;
        if (__atomic_load_n(&c->marked[wi], __ATOMIC_RELAXED) & bit) return;
        if (__atomic_fetch_or(&c->marked[wi], bit, __ATOMIC_RELAXED) & bit) return;
        local_push(b, (uint8_t*)c + CHUNK_HEADER + index * obj_size, obj_size);
        return;
    }
#else
    if (word < g.heap_min || word >= g.heap_max) return;
    uintptr_t base = word & ~(CHUNK_SIZE - 1);
    if (word >= g.chunk_min && word < g.chunk_max && chunk_set_contains(base)) {
        Chunk* c = (Chunk*)base;
#if CSRT_HAS_NURSERY
        if (g.minor && !c->young) return;
#endif
        size_t offset = word - base;
        uint32_t obj_size = c->object_size;
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        uint64_t bit = (uint64_t)1 << (index & 63);
        size_t wi = index >> 6;
        if (!(c->allocated[wi] & bit)) return;
        if (__atomic_load_n(&c->marked[wi], __ATOMIC_RELAXED) & bit) return;
        if (__atomic_fetch_or(&c->marked[wi], bit, __ATOMIC_RELAXED) & bit) return;
        local_push(b, (uint8_t*)base + CHUNK_HEADER + index * obj_size, obj_size);
        return;
    }
#endif
#if CSRT_HAS_NURSERY
    if (g.minor) return;
#endif
    if (word < g.large_min || word >= g.large_max || (word >= g.large_gap_lo && word < g.large_gap_hi)) return;
    LargeObject* obj = find_large(word, NULL);
    if (!obj) return;
    if (__atomic_load_n(&obj->marked, __ATOMIC_RELAXED)) return;
    if (__atomic_exchange_n(&obj->marked, true, __ATOMIC_RELAXED)) return;
    uint8_t nr = __atomic_load_n(&obj->no_refs, __ATOMIC_RELAXED);
    if (nr == 1) return;
    if (nr == 0) {
        const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)obj->start;
        if (!mt) return;
        if (mt->flags & CSRT_MT_NO_REFERENCES) {
            __atomic_store_n(&obj->no_refs, 1, __ATOMIC_RELAXED);
            return;
        }
        __atomic_store_n(&obj->no_refs, 2, __ATOMIC_RELAXED);
    }
    local_push(b, obj->start, obj->size);
}

CSRT_GC_NO_SANITIZE static void scan_range_parallel(MarkBuf* b, const void* from, const void* to) {
    uintptr_t lo = ((uintptr_t)from + sizeof(void*) - 1) & ~(uintptr_t)(sizeof(void*) - 1);
    for (const uintptr_t* p = (const uintptr_t*)lo; (const void*)(p + 1) <= to; p++)
        mark_candidate_parallel(b, *p);
}

CSRT_GC_NO_SANITIZE static void scan_object_parallel(MarkBuf* b, uint8_t* start, size_t size) {
    if (size & RAW_SCAN) {
        scan_range_parallel(b, start, start + (size & ~RAW_SCAN));
        return;
    }
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)start;
    if (!mt) return;
    uint32_t flags = mt->flags;
    if (flags & CSRT_MT_NO_REFERENCES) return;
    if (flags & CSRT_MT_REF_BITMAP) {
        uint32_t bits = mt->reserved;
        size_t max_words = size > sizeof(void*) ? (size - sizeof(void*)) / sizeof(void*) : 0;
        if (max_words < 32) bits &= ((uint32_t)1u << max_words) - 1u;
        const uintptr_t* words = (const uintptr_t*)start + 1;
        while (bits) {
            int idx = __builtin_ctz(bits);
            bits &= bits - 1u;
            mark_candidate_parallel(b, words[idx]);
        }
        return;
    }
    uintptr_t scan_from = (uintptr_t)(start + sizeof(void*));
    uintptr_t scan_to = (uintptr_t)start + size;
    if ((flags & (CSRT_MT_REFERENCE_ELEMENTS | CSRT_MT_MDARRAY | CSRT_MT_SYNTHESIZED_ARRAY)) == CSRT_MT_REFERENCE_ELEMENTS
        && mt->reserved == sizeof(void*)) {
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        int64_t len = ((const csrt_Array*)start)->length;
        if (len <= 0) return;
        size_t max_bytes = size > sizeof(csrt_Array) ? size - sizeof(csrt_Array) : 0;
        size_t used = (size_t)len <= max_bytes / sizeof(void*) ? (size_t)len * sizeof(void*) : max_bytes;
        scan_from = (uintptr_t)(start + sizeof(csrt_Array));
        scan_to = scan_from + used;
    }
    if (size >= 8192 && g_nworkers > 1) {
        uintptr_t from = (scan_from + sizeof(void*) - 1) & ~(uintptr_t)(sizeof(void*) - 1);
        size_t bytes = scan_to > from ? scan_to - from : 0;
        size_t slice = (bytes / (size_t)(g_nworkers * 2)) & ~(sizeof(void*) - 1);
        if (slice < 4096) slice = 4096;
        if (bytes >= slice * 2) {
            for (uintptr_t s = from; s < scan_to; s += slice) {
                uintptr_t e = s + slice < scan_to ? s + slice : scan_to;
                local_push(b, (uint8_t*)s, (e - s) | RAW_SCAN);
            }
            if (atomic_load_explicit(&nwait_hint, memory_order_relaxed) > 0)
                shared_publish(b, SHARED_PUBLISH_BATCH);
            return;
        }
    }
    scan_range_parallel(b, (const void*)scan_from, (const void*)scan_to);
}

static void worker_loop(MarkBuf* b) {
    MarkItem fifo[MARK_PREFETCH];
    size_t head = 0, filled = 0;
    for (;;) {
        while (filled < MARK_PREFETCH && b->count) {
            b->count--;
            size_t slot = (head + filled) % MARK_PREFETCH;
            fifo[slot] = b->items[b->count];
            __builtin_prefetch(fifo[slot].start);
            filled++;
        }
        if (filled) {
            uint8_t* start = fifo[head].start;
            size_t size = fifo[head].size;
            head = (head + 1) % MARK_PREFETCH;
            filled--;
            scan_object_parallel(b, start, size);
            if (__builtin_expect(b->count >= SHARED_PUBLISH_THRESH
                    && atomic_load_explicit(&nwait_hint, memory_order_relaxed) > 0, 0))
                shared_publish(b, SHARED_PUBLISH_BATCH);
            continue;
        }
        pthread_mutex_lock(&work_mu);
        if (shared_work.count > 0) {
            size_t steal = shared_work.count < SHARED_STEAL_BATCH ? shared_work.count : SHARED_STEAL_BATCH;
            if (steal > b->capacity) markbuf_grow(b, steal);
            memcpy(b->items, shared_work.items + shared_work.count - steal, steal * sizeof(MarkItem));
            shared_work.count -= steal;
            b->count = steal;
            pthread_mutex_unlock(&work_mu);
            continue;
        }
        nwait++;
        atomic_store_explicit(&nwait_hint, nwait, memory_order_relaxed);
        if (nwait == g_nworkers) {
            atomic_store_explicit(&mark_done, 1, memory_order_release);
            pthread_cond_broadcast(&work_cv);
            pthread_mutex_unlock(&work_mu);
            return;
        }
        while (!atomic_load_explicit(&mark_done, memory_order_acquire) && shared_work.count == 0)
            pthread_cond_wait(&work_cv, &work_mu);
        if (atomic_load_explicit(&mark_done, memory_order_acquire)) {
            pthread_mutex_unlock(&work_mu);
            return;
        }
        nwait--;
        atomic_store_explicit(&nwait_hint, nwait, memory_order_relaxed);
        if (shared_work.count > 0) {
            size_t steal = shared_work.count < SHARED_STEAL_BATCH ? shared_work.count : SHARED_STEAL_BATCH;
            if (steal > b->capacity) markbuf_grow(b, steal);
            memcpy(b->items, shared_work.items + shared_work.count - steal, steal * sizeof(MarkItem));
            shared_work.count -= steal;
            b->count = steal;
        }
        pthread_mutex_unlock(&work_mu);
    }
}

CSRT_MINSIZE static void block_gc_signals(void) {
    sigset_t set;
    sigemptyset(&set);
    sigaddset(&set, SIG_SUSPEND);
    sigaddset(&set, SIG_RESUME);
    pthread_sigmask(SIG_BLOCK, &set, NULL);
}

CSRT_MINSIZE static void* helper_main(void* arg) {
    MarkBuf* b = arg;
    block_gc_signals();
    int seen = 0;
    pthread_mutex_lock(&pool.mu);
    pool.idle++;
    pthread_cond_broadcast(&pool.cv);
    while (!pool.exit_flag) {
        while (pool.epoch == seen && !pool.exit_flag) pthread_cond_wait(&pool.cv, &pool.mu);
        if (pool.exit_flag) break;
        seen = pool.epoch;
        pool.idle--;
        pthread_mutex_unlock(&pool.mu);
        worker_loop(b);
        pthread_mutex_lock(&pool.mu);
        pool.idle++;
        atomic_fetch_add_explicit(&pool.finished, 1, memory_order_release);
        pthread_cond_broadcast(&work_cv);
        pthread_cond_broadcast(&pool.cv);
    }
    pthread_mutex_unlock(&pool.mu);
    atomic_fetch_add_explicit(&pool.exited, 1, memory_order_release);
    return NULL;
}

CSRT_MINSIZE static MarkBuf mark_buf_new(void) {
    MarkBuf b = { NULL, 0, 4096 };
    b.items = mmap_grow(NULL, 0, b.capacity * sizeof(MarkItem));
    return b;
}

CSRT_MINSIZE static int ensure_pool(void) {
    if (pool.ready) return pool.n;
    int n = csrt_processor_count() - 1;
    const char* e = getenv("CSRT_GC_MARK_THREADS");
    if (e && *e) {
        int v = atoi(e);
        if (v < 1) v = 1;
        n = v - 1;
    }
    if (n < 1) { pool.ready = 1; pool.n = 0; return 0; }
    if (n > MAX_HELPERS) n = MAX_HELPERS;
    shared_work = mark_buf_new();
    pool.self = mark_buf_new();
    for (int i = 0; i < n; i++) {
        pool.bufs[i] = mark_buf_new();
        pthread_attr_t attr;
        pthread_attr_init(&attr);
        pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
        pthread_attr_setstacksize(&attr, 128 * 1024);
        if (pthread_create(&pool.threads[i], &attr, helper_main, &pool.bufs[i]) != 0) {
            n = i;
            pthread_attr_destroy(&attr);
            break;
        }
        pthread_attr_destroy(&attr);
    }
    pool.n = n;
    pthread_mutex_lock(&pool.mu);
    while (pool.idle < pool.n) pthread_cond_wait(&pool.cv, &pool.mu);
    pthread_mutex_unlock(&pool.mu);
    pool.ready = 1;
    return pool.n;
}

CSRT_MINSIZE static void parallel_drain(void) {
    atomic_store_explicit(&mark_done, 0, memory_order_relaxed);
    atomic_store_explicit(&nwait_hint, 0, memory_order_relaxed);
    nwait = 0;
    g_nworkers = pool.n + 1;
    pool.self.count = 0;
    for (int i = 0; i < pool.n; i++) pool.bufs[i].count = 0;
    shared_work.count = 0;

    size_t self_seed = g.mark_count < SHARED_STEAL_BATCH ? g.mark_count : SHARED_STEAL_BATCH;
    if (self_seed > pool.self.capacity) markbuf_grow(&pool.self, self_seed);
    for (size_t i = 0; i < self_seed; i++)
        pool.self.items[i] = (MarkItem){ g.mark_stack[i].start, g.mark_stack[i].size };
    pool.self.count = self_seed;

    size_t rem = g.mark_count - self_seed;
    if (rem > 0) {
        if (rem > shared_work.capacity) markbuf_grow(&shared_work, rem);
        for (size_t i = 0; i < rem; i++)
            shared_work.items[i] = (MarkItem){ g.mark_stack[self_seed + i].start, g.mark_stack[self_seed + i].size };
        shared_work.count = rem;
    }
    g.mark_count = 0;

    atomic_thread_fence(memory_order_seq_cst);
    pthread_mutex_lock(&pool.mu);
    while (pool.idle < pool.n) pthread_cond_wait(&pool.cv, &pool.mu);
    atomic_store_explicit(&pool.finished, 0, memory_order_relaxed);
    pool.epoch++;
    pthread_cond_broadcast(&pool.cv);
    pthread_mutex_unlock(&pool.mu);
    worker_loop(&pool.self);
    pthread_mutex_lock(&pool.mu);
    while (atomic_load_explicit(&pool.finished, memory_order_acquire) < pool.n) pthread_cond_wait(&pool.cv, &pool.mu);
    pthread_mutex_unlock(&pool.mu);
    atomic_thread_fence(memory_order_seq_cst);
}

CSRT_MINSIZE static void pool_shutdown(void) {
    if (!pool.ready || pool.n == 0 || pool.exit_flag) return;
    pthread_mutex_lock(&pool.mu);
    pool.exit_flag = 1;
    pthread_cond_broadcast(&pool.cv);
    pthread_mutex_unlock(&pool.mu);
    while (atomic_load_explicit(&pool.exited, memory_order_acquire) < pool.n) cpu_relax();
}

CSRT_MINSIZE static bool parallel_prepare(void) {
#if CSRT_HAS_NURSERY
    if (g.minor && parallel_setting() <= 0) return false;
#endif
    return want_parallel() && ensure_pool() > 0;
}

CSRT_MINSIZE static void parallel_after(double mark_s, bool was_parallel) {
    if (mark_s >= 0.005) g_mark_heavy = 1;
    // The pool is created after the pause, and only once a mark was already expensive or large.
    if ((g_mark_heavy || g.live_bytes >= (size_t)48 * 1024 * 1024) && !was_parallel && !g.stress && parallel_setting() != 0 && csrt_processor_count() > 1)
        ensure_pool();
}

CSRT_MINSIZE static void register_parallel_mark(void) {
    g_parallel_drain_fn = parallel_drain;
    g_parallel_after_fn = parallel_after;
    g_parallel_shutdown_fn = pool_shutdown;
    // Publish prepare_fn last with release semantics so readers acquiring it always see
    // initialized drain, after, and shutdown pointers.
    __atomic_store_n(&g_parallel_prepare_fn, parallel_prepare, __ATOMIC_RELEASE);
}
#endif

/// noinline so the caller's frame (and every frame above it) lies inside the scanned range.
CSRT_GC_NO_SANITIZE __attribute__((noinline)) CSRT_MINSIZE static void scan_own_stack(const void* bottom) {
#ifdef __wasi__
    // The wasm stack's locals live outside linear memory; references live across the call that
    // got here were spilled into their frames' slots by csharpc (RootSpilling), which lie above us.
    volatile uintptr_t marker = 0;
    const void* top = (const void*)&marker;
#else
    // From where the collection was entered (csrt_gc_collect_now saved the caller's registers there),
    // not from here: the collector's own frames below it hold only its values, and their unwritten
    // slots still hold whatever the program's returned calls left there, which kept whole dead
    // structures alive (a 50 MB list built by a method that had returned, in tests/samples/833).
    const void* top = g.own_stack_top;
#endif
    scan_range(top, bottom);
}

CSRT_MINSIZE static void scan_roots(void) {
    for (size_t i = 0; i < g.segment_count; i++) {
#ifdef __wasi__
        // On wasm32, _Thread_local compiles to an ordinary global inside __global_base..__data_end
        // (t->tls_hi is 0), so exclude tl_cache here just as native platforms exclude it from TLS:
        // its word_base points directly at slot 0 of the claimed word and would pin that object alive.
        uintptr_t lo = g.segments[i].lo, hi = g.segments[i].hi;
        uintptr_t cache = (uintptr_t)tl_cache, cache_end = cache + sizeof tl_cache;
        if (cache >= lo && cache_end <= hi) {
            scan_range((const void*)lo, (const void*)cache);
            scan_range((const void*)cache_end, (const void*)hi);
            continue;
        }
#endif
        scan_range((const void*)g.segments[i].lo, (const void*)g.segments[i].hi);
    }
    for (csrt_GcThread* t = g.threads; t; t = t->next) {
        scan_range(&t->managed, &t->managed + 1);  // e.g. the Thread object of a starting thread
        if (t->state != THREAD_RUNNING) continue;
        if (t->tls_hi) {
            // Not the thread's allocation caches (tl_cache, in its TLS block): a cache's word_base is the
            // first slot of the bitmap word it claimed, whatever object sits there, and as a root it kept
            // that object and everything it reaches alive (one per size class and thread).
            uintptr_t cache = (uintptr_t)t->cache, cache_end = cache + sizeof tl_cache;
            if (cache >= t->tls_lo && cache_end <= t->tls_hi) {
                scan_range((const void*)t->tls_lo, (const void*)cache);
                scan_range((const void*)cache_end, (const void*)t->tls_hi);
            } else scan_range((const void*)t->tls_lo, (const void*)t->tls_hi);
        }
        if (t == tl_self) scan_own_stack(t->stack_bottom);
        else {
#ifdef _WIN32
            scan_range(t->context, (const CONTEXT*)t->context + 1);  // registers (GetThreadContext)
#endif
            scan_range((const void*)t->stack_top, t->stack_bottom);
        }
    }
#ifdef __ANDROID__
    // Scan every live emutls table (including tables created after csrt_gc_thread_attach);
    // callers hold s_emutls_lock via emutls_gc_lock().
    for (const csrt_EmutlsThread* et = s_emutls_threads; et; et = et->next) {
        if (et->gc_thread && et->gc_thread->state != THREAD_RUNNING) continue;
        size_t cap = et->cap;
        void* const* slots = et->slots;
        void* skip_cache = et->gc_thread ? et->gc_thread->cache : NULL;
        for (size_t idx = 1; idx <= cap && idx <= s_emutls_count && slots; idx++) {
            void* p = slots[idx];
            if (!p || idx == s_emutls_cache_idx || p == skip_cache) continue;
            size_t sz = s_emutls_ctrls[idx]->size;
            if (sz) scan_range(p, (const uint8_t*)p + sz);
        }
    }
#endif
}

// ---------------------------------------------------------------------------------------------
// Stop the world
// ---------------------------------------------------------------------------------------------
#if defined(__wasi__)
// WASI preview 1 has no threads: the world is always stopped.
static void install_signal_handlers(void) {}
static int stop_world(void) { return 0; }
static void resume_world(void) {}
#elif defined(_WIN32)
// SuspendThread is asynchronous; GetThreadContext only returns once the thread is really stopped,
// and yields the registers to scan (all of CONTEXT: pointers can sit in vector registers too).
// On ARM64 the 16 bytes below Sp are reserved for instrumentation, not live stack slots.
static void install_signal_handlers(void) {}

static int stop_world(void) {
    if (!s_multithreaded) return 0;
    int stopped = 0;
    for (csrt_GcThread* t = g.threads; t; t = t->next) {
        if (t->state != THREAD_RUNNING || t == tl_self) continue;
        if (SuspendThread(t->handle) == (DWORD)-1) goto fail;
        CONTEXT* context = t->context;
        memset(context, 0, sizeof *context);
        context->ContextFlags = CONTEXT_FULL | CONTEXT_FLOATING_POINT;
        if (!GetThreadContext(t->handle, context)) goto fail;
#if defined(_M_ARM64) || defined(__aarch64__)
        t->stack_top = (void*)(uintptr_t)context->Sp;
#elif defined(_M_IX86) || defined(__i386__)
        t->stack_top = (void*)(uintptr_t)context->Esp;
#else
        t->stack_top = (void*)(uintptr_t)context->Rsp;
#endif
        stopped++;
    }
    return stopped;
fail:
    fputs("csrt: cannot suspend a thread for garbage collection\n", stderr);
    abort();
}

static void resume_world(void) {
    if (!s_multithreaded) return;
    for (csrt_GcThread* t = g.threads; t; t = t->next)
        if (t->state == THREAD_RUNNING && t != tl_self) ResumeThread(t->handle);
}
#else
CSRT_MINSIZE static void suspend_handler(int sig) {
    (void)sig;
    int saved_errno = errno;
    csrt_GcThread* me = tl_self;
    int epoch = atomic_load(&g.stop_epoch);
    jmp_buf registers;
    setjmp(registers);       // callee-saved registers -> this frame; the kernel's signal frame above
    __builtin_unwind_init(); // holds the rest of the interrupted register state
    volatile uintptr_t marker = 0;
    const void* top = (const void*)&marker;
    if ((const void*)registers < top) top = (const void*)registers;
    if (me) me->stack_top = (void*)top;
    ack_post();
    sigset_t mask;
    sigfillset(&mask);
    sigdelset(&mask, SIG_RESUME);
    while (atomic_load(&g.world_stopped) && atomic_load(&g.stop_epoch) == epoch) sigsuspend(&mask);
    errno = saved_errno;
}

static void resume_handler(int sig) { (void)sig; }

static void install_signal_handlers(void) {
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_flags = SA_RESTART;
    sigfillset(&sa.sa_mask);
    sa.sa_handler = suspend_handler;
    sigaction(SIG_SUSPEND, &sa, NULL);
    sa.sa_handler = resume_handler;
    sigaction(SIG_RESUME, &sa, NULL);
}

static int stop_world(void) {
    if (!s_multithreaded) return 0;
    atomic_fetch_add(&g.stop_epoch, 1);
    atomic_store(&g.world_stopped, 1);
    int signalled = 0;
    for (csrt_GcThread* t = g.threads; t; t = t->next)
        if (t->state == THREAD_RUNNING && t != tl_self && pthread_kill(t->thread, SIG_SUSPEND) == 0) signalled++;
    for (int i = 0; i < signalled; i++) ack_wait();
    return signalled;
}

static void resume_world(void) {
    if (!s_multithreaded) return;
    atomic_store(&g.world_stopped, 0);
    for (csrt_GcThread* t = g.threads; t; t = t->next)
        if (t->state == THREAD_RUNNING && t != tl_self) pthread_kill(t->thread, SIG_RESUME);
}
#endif

// ---------------------------------------------------------------------------------------------
// Thread registry
// ---------------------------------------------------------------------------------------------
// ---------------------------------------------------------------------------------------------
// Idle trimming
// ---------------------------------------------------------------------------------------------
// Sweeping never unmaps a chunk: the heap stays at its peak, which until the next collection is what
// the program needs again. A server that went quiet after start-up keeps that peak resident, though:
// TechEmpower's Platform entry fills its cache with 37 MiB of allocations, one collection leaves 8 MiB
// live, and 31 MiB of chunks stayed resident at idle (NativeAOT, which compacts, kept 16 MiB). Once the
// allocation rate falls below TRIM_QUIET_BYTES in half a second, the timer thread gives the pages that
// hold no allocated slot back to the OS. Free slots are never read (marking follows allocated slots; a
// stale pointer into a free slot reads its first word, which reads as zero on a given-back page, a null
// method table that marking skips) and are zeroed when allocated, so the pages may come back zeroed or,
// on macOS, unchanged. Under load the allocation rate keeps it from ever trimming, so no allocation pays a
// page fault for it. Only programs with the thread pool's timer thread link this (servers, async code).
#if !defined(__wasi__)
#define TRIM_QUIET_BYTES ((size_t)1024 * 1024)
// Startup may finish below MIN_TRIGGER (32 MiB) so no collection runs automatically; collect once
// allocation goes quiet past this threshold so startup garbage and glibc heap can be returned.
#define STARTUP_IDLE_GC_BYTES ((size_t)4 * 1024 * 1024)

CSRT_MINSIZE static void gc_collect_ex(bool force_major, bool induced, bool only_if_first);

CSRT_MINSIZE static bool release_pages(uint8_t* from, uint8_t* to) {
    size_t page = OS_PAGE_SIZE;
    uintptr_t lo = ((uintptr_t)from + page - 1) & ~(page - 1);
    uintptr_t hi = (uintptr_t)to & ~(page - 1);
    if (lo >= hi) return true;
    from = (uint8_t*)lo;
    to = (uint8_t*)hi;
#if defined(_WIN32)
    // Decommit + recommit: the range stays usable and reads as zero, but holds no memory until touched.
    // Abort if recommit fails: leaving PAGE_NOACCESS pages in a live chunk would fault on next access.
    if (!VirtualFree(from, (size_t)(to - from), MEM_DECOMMIT)) return false;
    if (!VirtualAlloc(from, (size_t)(to - from), MEM_COMMIT, PAGE_READWRITE)) abort();
    return true;
#elif defined(__APPLE__)
    return madvise(from, (size_t)(to - from), MADV_FREE_REUSABLE) == 0;  // Darwin's MADV_DONTNEED frees nothing
#else
    return madvise(from, (size_t)(to - from), MADV_DONTNEED) == 0;
#endif
}

/// An empty chunk's slot pages go back to the OS (its header, with the bitmaps and links, stays). Both the
/// collector's surplus release and the idle trim use it; `released` keeps a chunk from being released twice
/// and tells claim_word that, where RELEASED_PAGES_READ_ZERO, its slots need no clearing when it is reused.
CSRT_MINSIZE static bool release_chunk(Chunk* c) {
    if (c->released) return true;
    if (OS_PAGE_SIZE >= CHUNK_SIZE) return false;
    if (!release_pages((uint8_t*)c + CHUNK_HEADER, (uint8_t*)c + CHUNK_SIZE)) return false;
    c->released = 1;
    g.released_chunks++;
    return true;
}

/// Any allocated slot among [first, last]?
static bool any_allocated(const Chunk* c, size_t first, size_t last) {
    for (size_t w = first >> 6; w <= last >> 6; w++) {
        uint64_t bits = c->allocated[w];
        if (w == first >> 6) bits &= ~(uint64_t)0 << (first & 63);
        if (w == last >> 6 && (last & 63) != 63) bits &= ((uint64_t)1 << ((last & 63) + 1)) - 1;
        if (bits) return true;
    }
    return false;
}

/// Gives back every OS page of slot memory that holds no allocated slot. Caller holds g.lock (so no
/// collection or claim runs); slots claimed into a thread's allocation cache count as allocated.
CSRT_MINSIZE static void trim_free_pages(void) {
    const size_t page = OS_PAGE_SIZE;
    if (page >= CHUNK_SIZE) return;
    // Start at the first OS-page-aligned offset inside the slot area (>= CHUNK_HEADER) so
    // madvise/VirtualFree never rounds up into a live slot on 16 KiB / 64 KiB page platforms.
    const size_t start_off = ((CHUNK_HEADER + page - 1) & ~(page - 1)) - CHUNK_HEADER;
    const size_t data_size = CHUNK_SIZE - CHUNK_HEADER;
    g.empty = NULL;
    g.empty_released = NULL;
    for (Chunk* c = g.chunks; c; c = c->next) {
        uint8_t* data = (uint8_t*)c + CHUNK_HEADER;
        if (c->object_size == 0) {
            release_chunk(c);
            if (c->released) { c->next_free = g.empty_released; g.empty_released = c; }
            else { c->next_free = g.empty; g.empty = c; }
            continue;
        }
        if (c->live == c->slots) continue;
        size_t size = c->object_size, used = (size_t)c->slots * size;
        uint8_t* run = NULL;  // start of the current run of free OS pages
        size_t off;
        for (off = start_off; off + page <= data_size; off += page) {
            bool free_page;
            if (off >= used) {
                free_page = true;
            } else {
                size_t end = off + page < used ? off + page : used;
                free_page = !any_allocated(c, off / size, (end - 1) / size);
            }
            if (free_page && !run) run = data + off;
            if (!free_page && run) { release_pages(run, data + off); run = NULL; }
        }
        if (run) release_pages(run, data + off);
    }
}

/// Called by the task scheduler's timer thread (async.c) every TRIM_PERIOD_MS: trims once the allocation
/// of the last period was under TRIM_QUIET_BYTES and something was freed since the last trim.
CSRT_MINSIZE void csrt_gc_idle_trim(void) {
    static size_t seen, trimmed_at;
    size_t now = __atomic_load_n(&g.total_allocated, __ATOMIC_RELAXED);
    size_t recent = now - seen;
    seen = now;
    if (recent >= TRIM_QUIET_BYTES || now == trimmed_at) return;
    // Before the first collection no slot was ever freed; if startup finished below MIN_TRIGGER, run
    // one non-induced quiet-startup collection so temporary startup objects and malloc pages release.
    if (__atomic_load_n(&g.collections, __ATOMIC_RELAXED) == 0) {
        if (now < STARTUP_IDLE_GC_BYTES) return;
#if CSRT_HAS_CONCURRENT
        if (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE) || cm_sweeping) return;
#endif
        gc_collect_ex(true, false, true);
        now = __atomic_load_n(&g.total_allocated, __ATOMIC_RELAXED);
        seen = now;
        if (__atomic_load_n(&g.collections, __ATOMIC_RELAXED) == 0) return;
    }
    gc_lock();
#if CSRT_HAS_CONCURRENT
    // A concurrent cycle or lazy sweep is still in flight; leave trimmed_at unchanged so the next
    // idle tick retries once sweep_end() finishes both page trimming and budget decay.
    if (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE) || cm_sweeping) { gc_unlock(); return; }
#endif
    trim_free_pages();
    // Release oversized auxiliary buffers back to the OS when allocation goes quiet; they re-grow lazily on the next GC.
    if (g.mark_stack && g.mark_count == 0 && g.mark_capacity > 4096) {
        mmap_free(g.mark_stack, g.mark_capacity * sizeof *g.mark_stack);
        g.mark_stack = NULL;
        g.mark_capacity = 0;
    }
    if (g.deferred_free && g.deferred_count == 0 && g.deferred_capacity > 1024) {
        mmap_free(g.deferred_free, g.deferred_capacity * sizeof *g.deferred_free);
        g.deferred_free = NULL;
        g.deferred_capacity = 0;
    }
#if CSRT_HAS_CONCURRENT
    cm_idle_trim_locked();
#endif
#if CSRT_HAS_LARGE_CACHE
    large_cache_drain();
#endif
    // Decay any burst-elevated budget back to baseline once allocation goes quiet, so a low-load
    // phase after a warm-up or spike starts compact instead of keeping the burst trigger.
    // Only lower g.trigger (never raise it above a concurrent cycle's discounted trigger).
    if (!g.trigger_pinned && g.no_gc_region != 1) {
        if (g.budget_floor > g.min_trigger) g.budget_floor = g.min_trigger;
        if (g.growth_pct > 100) g.growth_pct = 100;
        size_t grown = g.live_bytes / 100 * g.growth_pct;
        size_t next = grown > g.budget_floor ? grown : g.budget_floor;
        if (next < g.trigger) {
            g.trigger = next;
#if CSRT_HAS_CONCURRENT
            cm_pace();
#endif
        }
    }
#if CSRT_HAS_NURSERY
    if (!g.nursery_trigger_pinned && g.no_gc_region != 1 && g.nursery_trigger > g.nursery_trigger_min)
        g.nursery_trigger = g.nursery_trigger_min;
#endif
    gc_unlock();
#if CSRT_HAS_CONCURRENT
    cm_spare_trim();
#endif
#if defined(__GLIBC__)
    malloc_trim(0);  // large objects freed by sweeps are glibc's free memory
#endif
    trimmed_at = now;
}
#endif

CSRT_MINSIZE csrt_GcThread* csrt_gc_thread_prepare(void* managed) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    csrt_GcThread* t = calloc(1, sizeof *t);
    if (!t) return NULL;
    t->managed = managed;
    t->state = THREAD_STARTING;
    gc_lock_non_gc();
    if (!s_multithreaded) { install_signal_handlers(); s_multithreaded = true; }
    t->next = g.threads;
    g.threads = t;
    pthread_mutex_unlock(&g_lock);
    return t;
}

static void unlink_thread(csrt_GcThread* t) {
    for (csrt_GcThread** p = &g.threads; *p; p = &(*p)->next)
        if (*p == t) { *p = t->next; break; }
}

CSRT_MINSIZE void csrt_gc_thread_attach(csrt_GcThread* t) {
    void* bottom = own_stack_bottom();
    gc_lock_non_gc();  // never attach in the middle of a collection
    t->thread = pthread_self();
    t->stack_bottom = bottom ? bottom : __builtin_frame_address(0);
    t->cache = tl_cache;
    tl_self = t;
    tls_bounds(t);
#ifdef _WIN32
    thread_handles(t);
#endif
#if defined(__APPLE__)
    // The creating thread held the suspend signal back around pthread_create (csrt_pthread_create below), and a new thread
    // starts with its creator's mask: take it back before the collector may signal this thread.
    sigset_t suspend;
    sigemptyset(&suspend);
    sigaddset(&suspend, SIG_SUSPEND);
    pthread_sigmask(SIG_UNBLOCK, &suspend, NULL);
#endif
    t->state = THREAD_RUNNING;
#if CSRT_HAS_PARALLEL_MARK
    if (!g_parallel_prepare_fn) register_parallel_mark();
#endif
    pthread_mutex_unlock(&g_lock);
}

CSRT_MINSIZE static void gc_thread_detach_entry(csrt_GcThread* t, bool clear_tl) {
    if (!t || t == &g.main_thread) return;
#if CSRT_HAS_CONCURRENT
    void *detached_log = NULL, *detached_buf = NULL;
    void** detached_running = NULL;
#endif
#ifdef __ANDROID__
    bool emutls_deferred = false;
    void* detached_emutls = NULL;
#endif
    if (s_multithreaded) gc_lock_non_gc(); else pthread_mutex_lock(&g_lock);
    release_cache(t, clear_tl);
    unlink_thread(t);
    if (clear_tl) tl_self = NULL;
#if CSRT_HAS_CONCURRENT
    detached_log = thread_log_detach_locked(t, clear_tl, &detached_buf, &detached_running);
#endif
#ifdef __ANDROID__
    detached_emutls = emutls_detach_thread_locked(t, &emutls_deferred);
#endif
    pthread_mutex_unlock(&g_lock);
#if CSRT_HAS_CONCURRENT
    free(detached_running);
    free(detached_buf);
    free(detached_log);
#endif
#ifdef __ANDROID__
    if (emutls_deferred) emutls_free_thread((csrt_EmutlsThread*)detached_emutls);
#endif
#ifdef _WIN32
    CloseHandle(t->handle);
    _aligned_free(t->context);
#endif
    free(t);
}

CSRT_MINSIZE void csrt_gc_thread_detach(void) {
    gc_thread_detach_entry(tl_self, true);
}

#if !defined(__wasi__)
CSRT_MINSIZE static void detach_main_foreign_thread(csrt_GcThread* t, bool clear_tl) {
#if CSRT_HAS_CONCURRENT
    void *detached_log = NULL, *detached_buf = NULL;
    void** detached_running = NULL;
#endif
#ifdef __ANDROID__
    bool emutls_deferred = false;
    void* detached_emutls = NULL;
#endif
    if (s_multithreaded) gc_lock_non_gc(); else pthread_mutex_lock(&g_lock);
    release_cache(t, clear_tl);
    unlink_thread(t);
    if (clear_tl) tl_self = NULL;
#if CSRT_HAS_CONCURRENT
    detached_log = thread_log_detach_locked(t, clear_tl, &detached_buf, &detached_running);
#endif
#ifdef __ANDROID__
    detached_emutls = emutls_detach_thread_locked(t, &emutls_deferred);
#endif
    pthread_mutex_unlock(&g_lock);
#if CSRT_HAS_CONCURRENT
    free(detached_running);
    free(detached_buf);
    free(detached_log);
#endif
#ifdef __ANDROID__
    if (emutls_deferred) emutls_free_thread((csrt_EmutlsThread*)detached_emutls);
#endif
}
#endif

#if defined(_WIN32)
// A host thread entering an [UnmanagedCallersOnly] export on Windows (NativeLib): attach on first
// entry and detach automatically when the thread exits via an FLS callback.
static DWORD s_foreign_fls = FLS_OUT_OF_INDEXES;
static INIT_ONCE s_foreign_once = INIT_ONCE_STATIC_INIT;

CSRT_MINSIZE static VOID WINAPI foreign_thread_exit(PVOID entry) {
    csrt_GcThread* t = (csrt_GcThread*)entry;
    if (!t) return;
    // Process teardown (ExitProcess) terminates worker threads abruptly and may leave GC locks held;
    // avoid taking g.lock from FLS callbacks during shutdown.
    typedef BOOLEAN (WINAPI *RtlDllShutdownInProgressFn)(void);
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    RtlDllShutdownInProgressFn shutdown_fn = ntdll ? (RtlDllShutdownInProgressFn)(void*)GetProcAddress(ntdll, "RtlDllShutdownInProgress") : NULL;
    if (shutdown_fn && shutdown_fn()) return;
    if (t != &g.main_thread) { tl_self = t; csrt_gc_thread_detach(); return; }
    detach_main_foreign_thread(t, true);
    if (t->handle) { CloseHandle(t->handle); t->handle = NULL; }
    _aligned_free(t->context);
    t->context = NULL;
}

CSRT_MINSIZE static BOOL CALLBACK foreign_fls_init(PINIT_ONCE once, PVOID param, PVOID* ctx) {
    (void)once; (void)param; (void)ctx;
    s_foreign_fls = FlsAlloc(foreign_thread_exit);
    return s_foreign_fls != FLS_OUT_OF_INDEXES;
}

static void note_init_thread(void) {
    InitOnceExecuteOnce(&s_foreign_once, foreign_fls_init, NULL, NULL);
    if (s_foreign_fls != FLS_OUT_OF_INDEXES) FlsSetValue(s_foreign_fls, &g.main_thread);
}

CSRT_MINSIZE void csrt_gc_attach_native_thread(void) {
    if (tl_self) return;
    csrt_GcThread* t = csrt_gc_thread_prepare(NULL);
    if (!t) { fputs("csrt: out of memory (registering a thread with the garbage collector)\n", stderr); abort(); }
    csrt_gc_thread_attach(t);
    InitOnceExecuteOnce(&s_foreign_once, foreign_fls_init, NULL, NULL);
    if (s_foreign_fls != FLS_OUT_OF_INDEXES) FlsSetValue(s_foreign_fls, t);
}
#elif !defined(__wasi__)
// A host thread the runtime didn't start entering an [UnmanagedCallersOnly] export (docs/04-runtime.md, "Native
// hosting"): registered with the collector on its first entry, as NativeAOT's reverse P/Invoke attaches it, so its frames
// and TLS are scanned, and unregistered when the thread exits (a pthread key's destructor). The thread that initialized
// the runtime is registered already (g.main_thread); if it is not the process's main thread, it is unregistered the same way.
static pthread_key_t s_foreign_key;
static pthread_once_t s_foreign_once = PTHREAD_ONCE_INIT;

CSRT_MINSIZE static void foreign_thread_exit(void* entry) {
    csrt_GcThread* t = entry;
    if (t != &g.main_thread) { gc_thread_detach_entry(t, false); return; }
    detach_main_foreign_thread(t, false);
}

static void foreign_key_init(void) { pthread_key_create(&s_foreign_key, foreign_thread_exit); }

/// Called by csrt_gc_init on the thread that initializes the runtime.
static void note_init_thread(void) {
#if defined(__APPLE__)
    bool main_thread = pthread_main_np() != 0;
#else
    bool main_thread = getpid() == (pid_t)syscall(SYS_gettid);
#endif
    if (main_thread) return;
    pthread_once(&s_foreign_once, foreign_key_init);
    pthread_setspecific(s_foreign_key, &g.main_thread);
}

void csrt_gc_attach_native_thread(void) {
    if (tl_self) return;
    csrt_GcThread* t = csrt_gc_thread_prepare(NULL);
    if (!t) { fputs("csrt: out of memory (registering a thread with the garbage collector)\n", stderr); abort(); }
    csrt_gc_thread_attach(t);
    pthread_once(&s_foreign_once, foreign_key_init);
    pthread_setspecific(s_foreign_key, t);
}
#endif

CSRT_MINSIZE void csrt_gc_thread_abandon(csrt_GcThread* t) {
    gc_lock_non_gc();
    unlink_thread(t);
    pthread_mutex_unlock(&g_lock);
    free(t);
}

bool csrt_gc_is_multithreaded(void) { return s_multithreaded; }

// ---------------------------------------------------------------------------------------------
// Sweeping
// ---------------------------------------------------------------------------------------------
#ifdef CSRT_ALLOC_PROFILE
// Allocation profile (a runtime built with CSHARPC_RUNTIME_CFLAGS=-DCSRT_ALLOC_PROFILE, printed at exit
// with CSRT_GC_STATS=1): every object a sweep frees is counted under its method table, so the table
// shows what the program allocates and drops, by type, without touching the allocation fast path.
// Static storage: the world is stopped while it is updated (no malloc).
#define PROFILE_SLOTS 4096
static struct { const csrt_MethodTable* mt; uint64_t count, bytes; } s_profile[PROFILE_SLOTS];

static void profile_dead(const void* object, size_t size) {
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)object;
    if (!mt) return;
    size_t h = ((uintptr_t)mt >> 4) & (PROFILE_SLOTS - 1);
    for (size_t probe = 0; probe < PROFILE_SLOTS; probe++, h = (h + 1) & (PROFILE_SLOTS - 1)) {
        if (s_profile[h].mt == mt || !s_profile[h].mt) {
            s_profile[h].mt = mt;
            s_profile[h].count++;
            s_profile[h].bytes += size;
            return;
        }
    }
}

static void profile_print(void) {
    fprintf(stderr, "csrt gc: objects freed by collections, by type (top 40 by bytes):\n");
    for (int n = 0; n < 40; n++) {
        size_t best = PROFILE_SLOTS;
        for (size_t i = 0; i < PROFILE_SLOTS; i++)
            if (s_profile[i].mt && s_profile[i].bytes && (best == PROFILE_SLOTS || s_profile[i].bytes > s_profile[best].bytes)) best = i;
        if (best == PROFILE_SLOTS) break;
        const char* mt_name = csrt_mt_name(s_profile[best].mt);
        fprintf(stderr, "  %12llu objects %10.1f MiB  %s\n", (unsigned long long)s_profile[best].count,
                s_profile[best].bytes / 1048576.0, mt_name ? mt_name : "?");
        s_profile[best].bytes = 0;
    }
}
#endif

#if CSRT_HAS_NURSERY
/// Scan only the dirty 512-byte cards of an old chunk, skipping dead slots and pointer-free objects.
CSRT_GC_NO_SANITIZE static void scan_chunk_dirty_cards(Chunk* c) {
    c->dirty = 0;
    uint8_t* data = (uint8_t*)c + CHUNK_HEADER;
    size_t obj_size = c->object_size;
    size_t used_end = CHUNK_HEADER + (size_t)c->slots * obj_size;
    for (size_t cw = 0; cw < CARD_WORDS; cw++) {
        uint64_t bits = c->card_bits[cw];
        if (!bits) continue;
        c->card_bits[cw] = 0;
        while (bits) {
            size_t card = cw * 64 + (size_t)__builtin_ctzll(bits);
            bits &= bits - 1;
            size_t card_lo = card << CARD_SHIFT;
            size_t card_hi = card_lo + CARD_SIZE;
            if (card_hi <= CHUNK_HEADER || card_lo >= used_end) continue;
            if (card_lo < CHUNK_HEADER) card_lo = CHUNK_HEADER;
            if (card_hi > used_end) card_hi = used_end;
            size_t first_slot = slot_of(c, card_lo - CHUNK_HEADER);
            size_t last_slot = slot_of(c, card_hi - 1 - CHUNK_HEADER);
            if (last_slot >= c->slots) last_slot = c->slots - 1;
            uint8_t* clo = (uint8_t*)c + card_lo;
            uint8_t* chi = (uint8_t*)c + card_hi;
            for (size_t w = first_slot >> 6; w <= last_slot >> 6; w++) {
                uint64_t abits = c->marked[w];
                if (w == (first_slot >> 6)) abits &= ~(uint64_t)0 << (first_slot & 63);
                if (w == (last_slot >> 6) && (last_slot & 63) != 63) abits &= ((uint64_t)1 << ((last_slot & 63) + 1)) - 1;
                while (abits) {
                    size_t idx = w * 64 + (size_t)__builtin_ctzll(abits);
                    abits &= abits - 1;
                    uint8_t* start = data + idx * obj_size;
                    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)start;
                    if (!mt || (mt->flags & CSRT_MT_NO_REFERENCES)) continue;
                    if (mt->flags & CSRT_MT_REF_BITMAP) {
                        uint32_t rbits = mt->reserved;
                        size_t max_words = obj_size > sizeof(void*) ? (obj_size - sizeof(void*)) / sizeof(void*) : 0;
                        if (max_words < 32) rbits &= ((uint32_t)1u << max_words) - 1u;
                        const uintptr_t* words = (const uintptr_t*)start + 1;
                        while (rbits) {
                            int bi = __builtin_ctz(rbits);
                            rbits &= rbits - 1u;
                            const uint8_t* faddr = (const uint8_t*)&words[bi];
                            if (faddr >= clo && faddr < chi) mark_candidate(words[bi]);
                        }
                        continue;
                    }
                    uint8_t* scan_lo = start + sizeof(void*);
                    uint8_t* scan_hi = start + obj_size;
                    if (clo > scan_lo) scan_lo = clo;
                    if (chi < scan_hi) scan_hi = chi;
                    if (scan_lo < scan_hi) scan_range(scan_lo, scan_hi);
                }
            }
        }
    }
}

/// Scan remembered coroutine frames in an old chunk and clear its remembered flag when none remain.
CSRT_GC_NO_SANITIZE static void scan_chunk_remembered(Chunk* c) {
    bool any = false;
    size_t words = (c->slots + 63) / 64;
    for (size_t w = 0; w < words; w++)
        for (uint64_t bits = c->marked[w]; bits; bits &= bits - 1) {
            const uint8_t* start = (const uint8_t*)c + CHUNK_HEADER + (w * 64 + (size_t)__builtin_ctzll(bits)) * c->object_size;
            if (!csrt_gc_remembered_object(start)) continue;
            any = true;
            scan_range(start + sizeof(void*), start + c->object_size);
        }
    // Only clear `remembered` on pure-old chunks: a mixed chunk may hold a young remembered
    // frame that has not been marked yet when scan_cards visits this chunk.
    if (!c->young && !any) {
        c->remembered = 0;
#if CSRT_HAS_ARENA
        arena_clear_bit_locked(g.arena_remembered, c);
#endif
    }
}

/// Scan dirty 512-byte cards in old chunks, remembered coroutine frames, and dirty large objects
/// for pointers into the nursery.
CSRT_GC_NO_SANITIZE static void scan_cards(void) {
#if CSRT_HAS_ARENA
    if (__builtin_expect(!g.arena_overflow, 1)) {
        size_t nwords = ((g.arena_used >> CHUNK_SHIFT) + 63) >> 6;
        for (size_t w = 0; w < nwords; w++) {
            uint64_t bits = g.arena_dirty[w];
            if (!bits) continue;
            g.arena_dirty[w] = 0;
            while (bits) {
                size_t idx = (w << 6) + (size_t)__builtin_ctzll(bits);
                bits &= bits - 1;
                Chunk* c = (Chunk*)(g.arena_base + (idx << CHUNK_SHIFT));
                if (!c->old || c->object_size == 0) {
                    if (c->dirty) { c->dirty = 0; memset(c->card_bits, 0, sizeof c->card_bits); }
                    continue;
                }
                if (c->dirty) scan_chunk_dirty_cards(c);
            }
        }
        for (size_t w = 0; w < nwords; w++) {
            uint64_t bits = g.arena_remembered[w];
            if (!bits) continue;
            while (bits) {
                size_t idx = (w << 6) + (size_t)__builtin_ctzll(bits);
                bits &= bits - 1;
                Chunk* c = (Chunk*)(g.arena_base + (idx << CHUNK_SHIFT));
                if (c->object_size == 0 || !c->remembered) {
                    g.arena_remembered[w] &= ~((uint64_t)1 << (idx & 63));
                    continue;
                }
                if (!c->old) continue;  // still young; keep bit set until promoted to old
                scan_chunk_remembered(c);
            }
        }
    } else
#endif
    {
        for (Chunk* c = g.chunks; c; c = c->next) {
            if (!c->old || c->object_size == 0) {
                if (c->dirty) { c->dirty = 0; memset(c->card_bits, 0, sizeof c->card_bits); }
                continue;
            }
            if (c->dirty) scan_chunk_dirty_cards(c);
            if (c->remembered) scan_chunk_remembered(c);
        }
#if CSRT_HAS_ARENA
        size_t nwords = ((g.arena_used >> CHUNK_SHIFT) + 63) >> 6;
        if (nwords) memset(g.arena_dirty, 0, nwords * sizeof(uint64_t));
#endif
    }
    if (!g.large_dirty && !g.large_remembered) return;
    bool all = g.large_dirty, any = false;
    g.large_dirty = false;
    for (size_t i = 0; i < g.large_count; i++) {
        LargeObject* obj = &g.large[i];
        if (obj->no_refs == 1) { obj->dirty = false; continue; }
        const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)obj->start;
        if (!mt) { obj->dirty = false; continue; }
        if (mt->flags & CSRT_MT_NO_REFERENCES) { obj->no_refs = 1; obj->dirty = false; continue; }
        obj->no_refs = 2;
        bool frame = csrt_gc_remembered_object(obj->start);
        any |= frame;
        if (frame || obj->dirty) {
            obj->dirty = false;
            scan_range(obj->start + sizeof(void*), obj->start + obj->size);
            continue;
        }
        if (!all) continue;
        // Scan only 4 KiB slices whose hash-indexed large card was dirtied since the last minor.
        uintptr_t p = (uintptr_t)(obj->start + sizeof(void*));
        uintptr_t end = (uintptr_t)(obj->start + obj->size);
        while (p < end) {
            uintptr_t page_end = (p & ~(LARGE_CARD_SIZE - 1)) + LARGE_CARD_SIZE;
            if (page_end > end || page_end <= p) page_end = end;
            if (g_large_cards[(p >> LARGE_CARD_SHIFT) & LARGE_CARD_MASK])
                scan_range((const void*)p, (const void*)page_end);
            p = page_end;
        }
    }
    if (all) memset(g_large_cards, 0, sizeof g_large_cards);
    g.large_remembered = any;
}
#endif

static inline void empty_push(Chunk* c, bool newly_empty) {
    if (newly_empty) c->empty_age = 1;
    else if (c->empty_age < 255) c->empty_age++;
    if (c->released) {
        c->next_free = g.empty_released;
        g.empty_released = c;
    } else {
        c->next_free = g.empty;
        g.empty = c;
    }
}

/// Caps burst growth_pct on large live heaps (< 128 MiB: 200%, 128–255 MiB: 150%,
/// 256 MiB–2 GiB: 100%, 2–4 GiB: 75%, >= 4 GiB: 50%) using a branchless packed table
/// so hello stays inside the 32 KiB size budget on both x86-64 and aarch64.
static inline size_t effective_growth_pct(size_t live_bytes, size_t growth_pct) {
    unsigned idx = 63u - (unsigned)__builtin_clzll(((unsigned long long)(live_bytes >> 26)) | 1ull);
    if (idx > 6u) idx = 6u;
    size_t max_growth = (size_t)((0x324B64646496C8ull >> (idx * 8u)) & 0xFFu);
    return growth_pct < max_growth ? growth_pct : max_growth;
}

#if CSRT_HAS_NURSERY
__attribute__((noinline)) static size_t sweep(bool major) {
    if (!major) {
        // Minor sweep: walk only young chunks (O(young) instead of O(total heap)).
        // Pure-old partial chunks stay on sc->partial and empty chunks stay on g.empty.
        for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
            g.classes[cls].chunk = NULL;
            g.classes[cls].word = 0;
        }
        size_t promoted = 0;
        Chunk* list = g.young_chunks;
        g.young_chunks = NULL;
        while (list) {
            Chunk* c = list;
            list = c->next_young;
            c->next_young = NULL;
            if (c->object_size == 0) {
                c->young = 0; c->old = 0; c->old_live = 0; c->dirty = 0; c->remembered = 0;
                empty_push(c, false);
                continue;
            }
            uint32_t old_live = c->old_live;
            uint32_t still_live = 0;
            size_t words = (c->slots + 63) / 64;
            for (size_t w = 0; w < words; w++) {
#ifdef CSRT_ALLOC_PROFILE
                for (uint64_t dead = c->allocated[w] & ~c->marked[w]; dead; dead &= dead - 1)
                    profile_dead((uint8_t*)c + CHUNK_HEADER + (w * 64 + (size_t)__builtin_ctzll(dead)) * c->object_size, c->object_size);
#endif
                c->allocated[w] &= c->marked[w];
                still_live += (uint32_t)__builtin_popcountll(c->allocated[w]);
                c->marked[w] = c->allocated[w];
            }
            c->live = still_live;
            if (still_live == 0) {
                c->object_size = 0;
                c->young = 0;
                c->old = 0;
                c->old_live = 0;
                c->dirty = 0;
                c->remembered = 0;
                memset(c->card_bits, 0, sizeof c->card_bits);
#if CSRT_HAS_ARENA
                arena_clear_bit_locked(g.arena_dirty, c);
                arena_clear_bit_locked(g.arena_remembered, c);
#endif
                empty_push(c, true);
                continue;
            }
            // Survivors are sticky-marked as old: after a minor this turns old->young edges into
            // old->old so cards can clear, while free slots (marked=0) can accept fresh young objects.
            if (still_live > old_live) promoted += (size_t)(still_live - old_live) * c->object_size;
            c->old_live = still_live;
            c->young = 0;
            c->old = 1;
            if (c->dirty) {
                c->dirty = 0;
                memset(c->card_bits, 0, sizeof c->card_bits);
            }
#if CSRT_HAS_ARENA
            arena_clear_bit_locked(g.arena_dirty, c);
#endif
            if (still_live * 2 < c->slots) {
                SizeClass* sc = &g.classes[c->size_class];
                c->next_free = sc->partial;
                sc->partial = c;
            }
            g.old_chunk_bytes += (size_t)still_live * c->object_size;
        }
        g.old_promoted_since_major += promoted;
        return g.old_chunk_bytes + g.large_live_bytes;
    }

    // Major sweep: walk all chunks, rebuild free/partial lists with a higher 75% reuse cutoff so
    // chunks with 50%–75% occupancy aren't permanently stranded after major GC.
    size_t chunk_live = 0, large_live = 0;
    memset(g.classes, 0, sizeof g.classes);
    g.empty = NULL;
    g.empty_released = NULL;
    g.young_chunks = NULL;
#if CSRT_HAS_ARENA
    {
        size_t nwords = ((g.arena_used >> CHUNK_SHIFT) + 63) >> 6;
        if (nwords) memset(g.arena_dirty, 0, nwords * sizeof(uint64_t));
    }
#endif

    for (Chunk* c = g.chunks; c; c = c->next) {
        c->next_young = NULL;
        if (c->object_size == 0) {
            c->young = 0; c->old = 0; c->old_live = 0; c->dirty = 0; c->remembered = 0;
#if CSRT_HAS_ARENA
            arena_clear_bit_locked(g.arena_remembered, c);
#endif
            empty_push(c, false);
            continue;
        }
        uint32_t still_live = 0;
        size_t words = (c->slots + 63) / 64;
        for (size_t w = 0; w < words; w++) {
#ifdef CSRT_ALLOC_PROFILE
            for (uint64_t dead = c->allocated[w] & ~c->marked[w]; dead; dead &= dead - 1)
                profile_dead((uint8_t*)c + CHUNK_HEADER + (w * 64 + (size_t)__builtin_ctzll(dead)) * c->object_size, c->object_size);
#endif
            c->allocated[w] &= c->marked[w];
            still_live += (uint32_t)__builtin_popcountll(c->allocated[w]);
            c->marked[w] = c->allocated[w];
        }
        c->live = still_live;
        if (still_live == 0) {
            c->object_size = 0;
            c->young = 0;
            c->old = 0;
            c->old_live = 0;
            c->dirty = 0;
            c->remembered = 0;
            memset(c->card_bits, 0, sizeof c->card_bits);
#if CSRT_HAS_ARENA
            arena_clear_bit_locked(g.arena_remembered, c);
#endif
            empty_push(c, true);
            continue;
        }
        c->old_live = still_live;
        c->young = 0;
        c->old = 1;
        if (c->dirty) {
            c->dirty = 0;
            memset(c->card_bits, 0, sizeof c->card_bits);
        }
        if (still_live * 4 < c->slots * 3) {
            SizeClass* sc = &g.classes[c->size_class];
            c->next_free = sc->partial;
            sc->partial = c;
        }
        chunk_live += (size_t)still_live * c->object_size;
    }

    size_t kept = 0;
    for (size_t i = 0; i < g.large_count; i++) {
        LargeObject obj = g.large[i];
        if (obj.marked) {
            obj.marked = false;
            g.large[kept++] = obj;
            large_live += obj.size;
        } else {
            defer_large(obj.start, obj.size);
#ifdef CSRT_ALLOC_PROFILE
            profile_dead(obj.start, obj.size);
#endif
        }
    }
    g.large_count = kept;
    g.large_sorted = kept;
    g.old_chunk_bytes = chunk_live;
    g.large_live_bytes = large_live;
    return chunk_live + large_live;
}
#else
__attribute__((noinline)) static size_t sweep(void) {
    size_t live = 0;
    memset(g.classes, 0, sizeof g.classes);
    g.empty = NULL;
    g.empty_released = NULL;

    for (Chunk* c = g.chunks; c; c = c->next) {
        if (c->object_size == 0) { empty_push(c, false); continue; }
        uint32_t still_live = 0;
        size_t words = (c->slots + 63) / 64;
        for (size_t w = 0; w < words; w++) {
#ifdef CSRT_ALLOC_PROFILE
            for (uint64_t dead = c->allocated[w] & ~c->marked[w]; dead; dead &= dead - 1)
                profile_dead((uint8_t*)c + CHUNK_HEADER + (w * 64 + (size_t)__builtin_ctzll(dead)) * c->object_size, c->object_size);
#endif
            c->allocated[w] &= c->marked[w];
            still_live += (uint32_t)__builtin_popcountll(c->allocated[w]);
            c->marked[w] = 0;
        }
        c->live = still_live;
        if (still_live == 0) {
            c->object_size = 0;
            empty_push(c, true);
            continue;
        }
        if (still_live < c->slots) {
            SizeClass* sc = &g.classes[c->size_class];
            c->next_free = sc->partial;
            sc->partial = c;
        }
        live += (size_t)still_live * c->object_size;
    }

    size_t kept = 0;
    for (size_t i = 0; i < g.large_count; i++) {
        LargeObject obj = g.large[i];
        if (obj.marked) {
            obj.marked = false;
            g.large[kept++] = obj;
            live += obj.size;
        } else {
            defer_large(obj.start, obj.size);
#ifdef CSRT_ALLOC_PROFILE
            profile_dead(obj.start, obj.size);
#endif
        }
    }
    g.large_count = kept;
    g.large_sorted = kept;
    return live;
}
#endif

// ---------------------------------------------------------------------------------------------
// Weak references and ephemerons (WeakReference, ConditionalWeakTable: corelib/WeakReferences.cs)
// ---------------------------------------------------------------------------------------------
// A table outside the managed heap, so the conservative scan never sees the targets it holds. After
// marking, a slot whose target wasn't reached is cleared. An ephemeron slot (a ConditionalWeakTable
// entry) also keeps its value alive, but only while its key is reachable some other way. A slot
// with an owner (the WeakReference object, the table's storage) is freed when the owner dies, which
// is how .NET's finalizers release these handles (the corelib's own types have none).

// Set by the first registration only: a program that never allocates a finalizable object (nothing references
// csrt_alloc_finalizable) has this constant false at link time, and the whole finalization machinery folds away
// (binary size is a budget: tests/size.sh). objc_active likewise for Objective-C reference tracking.
static bool fin_active;
static bool objc_active;
#if (defined(__ANDROID__) || defined(CSRT_ENABLE_JAVA_MARSHAL)) && !defined(__wasi__)
static bool java_active;
#endif

#if UINTPTR_MAX == 0xFFFFFFFFu
#define WEAK_INDEX_BITS 20
#define WEAK_INDEX_MASK 0xFFFFFu
#define WEAK_GEN_BITS   9
#define WEAK_GEN_MASK   0x1FFu
#else
#define WEAK_INDEX_BITS 32
#define WEAK_INDEX_MASK 0xFFFFFFFFULL
#define WEAK_GEN_BITS   29
#define WEAK_GEN_MASK   0x1FFFFFFFu
#endif
#define WEAK_GEN_SHIFT  WEAK_INDEX_BITS
#define WEAK_HANDLE_BITS (WEAK_INDEX_BITS + WEAK_GEN_BITS)

typedef struct {
    uintptr_t target, value, owner;
    int32_t kind;       // 0 free, 1 weak, 2 ephemeron, 3 weak that tracks resurrection (cleared after finalization)
    uint32_t gen;       // per-slot generation counter so stale copies cannot alias/double-free reused slots
    int32_t next_free;  // free list (index), -1 at the end
    int32_t ephem_prev, ephem_next;  // intrusive doubly-linked list of active ephemerons (kind == 2)
    uint8_t objc_tracked;  // 1 when allocated via ObjectiveCMarshal.CreateReferenceTrackingHandle (value holds original obj)
} WeakSlot;

static void objc_release_handle_locked(void* obj);

static struct {
    WeakSlot* slots;
    size_t count, capacity;
    int32_t free_head;
    int32_t ephem_head;
    bool any;
} weak = { .free_head = -1, .ephem_head = -1 };

/// Whether a candidate pointer's object was marked by this collection (pointers outside the heap —
/// string literals, static data — are always alive). Valid between marking and sweeping.
/// During a minor collection, old objects are treated as marked (they are not re-traced).
static bool weak_is_marked(uintptr_t word) {
#if CSRT_HAS_ARENA
    Chunk* c = NULL;
    if (word - g.arena_base < g.arena_used) {
        c = (Chunk*)(word & ~(CHUNK_SIZE - 1));
    } else {
        if (word < g.heap_min || word >= g.heap_max) return true;
        if (__builtin_expect(g.arena_overflow, 0)) c = find_overflow_chunk(word);
    }
    if (c) {
#if CSRT_HAS_NURSERY
        if (g.minor && !c->young) return true;
#endif
        size_t offset = word - (uintptr_t)c;
        if (c->object_size == 0 || offset < CHUNK_HEADER) return false;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        return index < c->slots && bit_get(c->allocated, index) && bit_get(c->marked, index);
    }
#else
    if (word < g.heap_min || word >= g.heap_max) return true;
    uintptr_t base = word & ~(CHUNK_SIZE - 1);
    if (chunk_set_contains(base)) {
        Chunk* c = (Chunk*)base;
#if CSRT_HAS_NURSERY
        if (g.minor && !c->young) return true;
#endif
        size_t offset = word - base;
        if (c->object_size == 0 || offset < CHUNK_HEADER) return false;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        return index < c->slots && bit_get(c->allocated, index) && bit_get(c->marked, index);
    }
#endif
#if CSRT_HAS_NURSERY
    if (g.minor) return true;  // large objects are old
#endif
    size_t sorted = g.large_sorted <= g.large_count ? g.large_sorted : g.large_count;
    size_t lo = 0, hi = sorted;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &g.large[mid];
        if (word < (uintptr_t)obj->start) hi = mid;
        else if (word >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else return obj->marked;
    }
    for (size_t i = sorted; i < g.large_count; i++) {
        LargeObject* obj = &g.large[i];
        if (word >= (uintptr_t)obj->start && word < (uintptr_t)obj->start + obj->size)
            return obj->marked;
    }
    return true;  // non-GC pointer inside [heap_min, heap_max), e.g. malloc()-pooled immortal string literal
}

/// The marked test for threads.c's monitor table (csrt_monitors_prune), with the world stopped after marking. A direct call, not a
/// function pointer: on WebAssembly, passing weak_is_marked by pointer from here made every later exception's stack trace empty.
bool csrt_gc_object_alive(uintptr_t obj) { return weak_is_marked(obj); }
void csrt_monitors_prune(void);  // threads.c

static void weak_release(size_t i) {
    if (weak.slots[i].kind == 0) return;
    if (weak.slots[i].kind == 2) {
        int32_t prev = weak.slots[i].ephem_prev;
        int32_t next = weak.slots[i].ephem_next;
        if (prev >= 0) weak.slots[prev].ephem_next = next;
        else weak.ephem_head = next;
        if (next >= 0) weak.slots[next].ephem_prev = prev;
    }
    if (weak.slots[i].objc_tracked && weak.slots[i].value)
        objc_release_handle_locked((void*)weak.slots[i].value);
    uint32_t gen = weak.slots[i].gen;
    weak.slots[i] = (WeakSlot){ .kind = 0, .gen = gen, .next_free = weak.free_head, .ephem_prev = -1, .ephem_next = -1 };
    weak.free_head = (int32_t)i;
}

/// Marks ephemeron values whose key (and owning table) are reachable, to a fixed point.
/// Walking only the active ephemeron list avoids rescanning non-ephemeron weak slots.
static void weak_mark_ephemerons(void) {
    if (!weak.any || weak.ephem_head < 0) return;
    for (bool again = true; again;) {
        again = false;
        for (int32_t idx = weak.ephem_head; idx >= 0; idx = weak.slots[idx].ephem_next) {
            WeakSlot* s = &weak.slots[idx];
            if (!s->target || !s->value) continue;
            if (s->owner && !weak_is_marked(s->owner)) continue;
            if (weak_is_marked(s->target) && !weak_is_marked(s->value)) {
                mark_candidate(s->value);
                drain();
                again = true;
            }
        }
    }
}

/// A slot whose target died is cleared. A reference-tracking slot (ObjectiveCMarshal.CreateReferenceTrackingHandle)
/// keeps the object it was created for in `value` while that object lives, even after a retarget whose new target
/// died: freeing the handle must still drop that object's handle count, or the count leaks and the native side is
/// asked about the object forever. Once that object dies its ObjcEntry goes too (objc_sweep_entries), so forget it.
static inline void weak_clear_dead(WeakSlot* s) {
    if (s->target && !weak_is_marked(s->target)) {
        s->target = 0;
        if (!s->objc_tracked) s->value = 0;
    }
    if (s->objc_tracked && s->value && !weak_is_marked(s->value)) s->value = 0;
}

/// Runs with the world stopped, after the roots are drained and before the sweep.
/// With finalizers, finalize_process may still resurrect an owner (a ConditionalWeakTable or WeakReference only a
/// finalizable object reaches) or an ephemeron key, so, as .NET's GcWeakPtrScan after finalization, releasing
/// the slots of dead owners and clearing ephemerons and long weak slots wait for weak_process_long; short weak
/// slots are cleared now (their targets are not resurrected for them).
static void weak_process(void) {
    if (!weak.any) return;
    weak_mark_ephemerons();
    for (size_t i = 0; i < weak.count; i++) {
        WeakSlot* s = &weak.slots[i];
        if (s->kind == 0) continue;
        if (!fin_active && s->owner && !weak_is_marked(s->owner)) { weak_release(i); continue; }
        if (s->kind != 1 && fin_active) continue;  // ephemeron / long weak: after finalization, see weak_process_long (nothing resurrects without finalizers)
        weak_clear_dead(s);
    }
}

/// After finalization has resurrected what it will run on: slots whose owner is gone for good are released,
/// ephemerons whose key is gone and weak slots that track resurrection (WeakReference(trackResurrection: true),
/// GCHandleType.WeakTrackResurrection) whose object is gone are cleared.
static void weak_process_long(void) {
    if (!fin_active || !weak.any) return;
    for (size_t i = 0; i < weak.count; i++) {
        WeakSlot* s = &weak.slots[i];
        if (s->kind == 0) continue;
        if (s->owner && !weak_is_marked(s->owner)) { weak_release(i); continue; }
        if (s->kind == 1) continue;
        weak_clear_dead(s);
    }
}

// Separate from `g` (whose address escapes) so runtime LTO folds large_byte_pool_clear away
// completely in programs that never call csrt_byte_pool_put (e.g. hello).
static void* s_byte_pool[BYTE_POOL_SLOTS];
static bool s_byte_pool_any;

/// Drops cached large ArrayPool<byte> buffers while the world is stopped, before scan_roots
/// runs, so full collections reclaim idle 2 MiB+ buffers without WeakSlots or growing csrt_GcThread.
CSRT_MINSIZE static void large_byte_pool_clear(void) {
    if (!s_byte_pool_any) return;
    memset(s_byte_pool, 0, sizeof s_byte_pool);
    s_byte_pool_any = false;
}

CSRT_MINSIZE void* csrt_byte_pool_take(int32_t bucket) {
    uint32_t i = (uint32_t)(bucket - BYTE_POOL_OFFSET);
    if (i >= BYTE_POOL_SLOTS) return NULL;
    return __atomic_exchange_n(&s_byte_pool[i], NULL, __ATOMIC_ACQ_REL);
}

CSRT_MINSIZE void csrt_byte_pool_put(int32_t bucket, void* array) {
    uint32_t i = (uint32_t)(bucket - BYTE_POOL_OFFSET);
    if (i >= BYTE_POOL_SLOTS || !array) return;
    // Store slot before flag unconditionally: the second release store cannot be reordered
    // before the slot store, and eliminating the conditional load removes any StoreLoad race
    // across a STW clear. If STW suspends between the two stores while s_byte_pool_any is
    // false, .bss scanning retains the buffer for that single collection and the resumed
    // thread immediately sets s_byte_pool_any so the next full collection clears the slot.
    __atomic_store_n(&s_byte_pool[i], array, __ATOMIC_RELEASE);
    __atomic_store_n(&s_byte_pool_any, true, __ATOMIC_RELEASE);
}

intptr_t csrt_weak_alloc(void* target, void* value, void* owner, int32_t ephemeron) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    if (weak.free_head < 0) {
        if (weak.count >= (size_t)WEAK_INDEX_MASK) {
            static const char m[] = "csrt: weak handle table exhausted\n";
            (void)!write(2, m, sizeof m - 1);
            abort();
        }
        if (weak.count == weak.capacity) {
            size_t capacity = weak.capacity ? weak.capacity * 2 : 256;
            if (capacity > (size_t)WEAK_INDEX_MASK) capacity = (size_t)WEAK_INDEX_MASK;
            weak.slots = mmap_grow(weak.slots, weak.capacity * sizeof(WeakSlot), capacity * sizeof(WeakSlot));
            weak.capacity = capacity;
        }
        weak.slots[weak.count] = (WeakSlot){ .next_free = -1 };
        weak.free_head = (int32_t)weak.count++;
    }
    size_t i = (size_t)weak.free_head;
    weak.free_head = weak.slots[i].next_free;
    int32_t kind = (ephemeron == 2 || ephemeron == 3) ? 3 : ephemeron ? 2 : 1;
    uint8_t objc_tracked = ephemeron == 3 ? 1 : 0;
    uint32_t gen = (weak.slots[i].gen + 1u) & WEAK_GEN_MASK;
    uintptr_t slot_value = objc_tracked ? (uintptr_t)target : (uintptr_t)value;
    weak.slots[i] = (WeakSlot){ (uintptr_t)target, slot_value, (uintptr_t)owner, kind, gen, -1, -1, -1, objc_tracked };
    if (kind == 2) {
        int32_t head = weak.ephem_head;
        weak.slots[i].ephem_next = head;
        if (head >= 0) weak.slots[head].ephem_prev = (int32_t)i;
        weak.ephem_head = (int32_t)i;
    }
    weak.any = true;
    uint64_t encoded = ((uint64_t)gen << WEAK_GEN_SHIFT) | ((uint64_t)i + 1ULL);
    gc_unlock();
    return (intptr_t)(uintptr_t)encoded;
}

static inline WeakSlot* weak_decode_slot(intptr_t handle, size_t* out_idx) {
    uint64_t raw = (uint64_t)(uintptr_t)handle;
    if ((raw >> WEAK_HANDLE_BITS) != 0) return NULL;
    uint64_t one_based = raw & WEAK_INDEX_MASK;
    if (one_based == 0) return NULL;
    size_t i = (size_t)(one_based - 1);
    if (i >= weak.count) return NULL;
    WeakSlot* s = &weak.slots[i];
    if (s->kind == 0) return NULL;
    uint32_t gen = (uint32_t)((raw >> WEAK_GEN_SHIFT) & WEAK_GEN_MASK);
    if (s->gen != gen) return NULL;
    if (out_idx) *out_idx = i;
    return s;
}

void* csrt_weak_target(intptr_t handle) {
    gc_lock();
    WeakSlot* s = weak_decode_slot(handle, NULL);
    void* target = s ? (void*)s->target : NULL;
    gc_unlock();
    return target;
}

/// An ephemeron's value (NULL once its key is gone).
void* csrt_weak_value(intptr_t handle) {
    gc_lock();
    WeakSlot* s = weak_decode_slot(handle, NULL);
    void* value = s && s->kind == 2 ? (void*)s->value : NULL;
    gc_unlock();
    return value;
}

void csrt_weak_set(intptr_t handle, void* target, void* value) {
    gc_lock();
    WeakSlot* s = weak_decode_slot(handle, NULL);
    if (s) {
        s->target = (uintptr_t)target;
        if (s->kind == 2) s->value = (uintptr_t)value;
    }
    gc_unlock();
}

int32_t csrt_weak_set_target(intptr_t handle, void* target, void* value) {
    gc_lock();
    WeakSlot* s = weak_decode_slot(handle, NULL);
    if (s) {
        s->target = (uintptr_t)target;
        if (s->kind == 2) s->value = (uintptr_t)value;
    }
    gc_unlock();
    return s != NULL;
}

void csrt_weak_free(intptr_t handle) {
    gc_lock();
    size_t i = 0;
    if (weak_decode_slot(handle, &i)) weak_release(i);
    gc_unlock();
}

// ---------------------------------------------------------------------------------------------
// Objective-C reference tracking (System.Runtime.InteropServices.ObjectiveC.ObjectiveCMarshal, corelib/ObjectiveCMarshal.cs)
// ---------------------------------------------------------------------------------------------
// A type with [ObjectiveCTrackedType] and a finalizer (CSRT_MT_TRACKED_REFERENCE) can be given tagged memory (two
// words the native side owns: GetOrCreateReferenceTrackingMemory) and reference-tracking handles. Like NativeAOT, each
// collection brackets one pass over the objects that have a handle but weren't reached with the registered
// beginEnd callback; for each of them it asks isReferenced(taggedMemory), and an object the native side still
// references is marked (with what it reaches). When such an object enters the finalizer queue, the
// entered-finalization callback gets its tagged memory. The callbacks run with the world stopped, on the
// collecting thread, and mustn't call managed code. The tagged memory is freed once the object is gone for good.
// The table is outside the heap and guarded by g.lock, like the finalizer registry; nothing allocates while
// the world is stopped (freed blocks are collected for the mutator side to free).
#ifndef __wasi__
typedef struct { uintptr_t obj; void* tagged; uint32_t handles; } ObjcEntry;

static struct {
    void (*begin_end)(void);
    int (*is_referenced)(void*);
    void (*entered_finalization)(void*);
    ObjcEntry* table;
    size_t count, cap;
    void** dead;  // tagged memory of objects that are gone, freed by the next call from managed code
    size_t dead_count, dead_cap;
    bool initialized;
} objc;

static ObjcEntry* objc_find(uintptr_t obj) {
    for (size_t i = 0; i < objc.count; i++) if (objc.table[i].obj == obj) return &objc.table[i];
    return NULL;
}

static void objc_free_dead(void) {
    // Under g.lock.
    for (size_t i = 0; i < objc.dead_count; i++) free(objc.dead[i]);
    objc.dead_count = 0;
}

/// ObjectiveCMarshal.Initialize: false when it was initialized already.
bool csrt_objc_initialize(void (*begin_end)(void), int (*is_referenced)(void*), void (*entered_finalization)(void*)) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    bool first = !objc.initialized;
    if (first) {
        objc.begin_end = begin_end;
        objc.is_referenced = is_referenced;
        objc.entered_finalization = entered_finalization;
        objc.initialized = true;
        objc_active = true;
    }
    gc_unlock();
    return first;
}

/// Whether the object's class is tracked and has a finalizer (what CreateReferenceTrackingHandle requires).
bool csrt_objc_is_tracked_type(void* obj) {
    return (((csrt_Object*)obj)->mt->flags & CSRT_MT_TRACKED_REFERENCE) != 0;
}

/// The object's tagged memory (two words, zeroed on creation), created on first use; `handle` counts a
/// reference-tracking handle on it (CreateReferenceTrackingHandle), which makes the collector ask isReferenced.
void* csrt_objc_tagged_memory(void* obj, int32_t handle) {
    gc_lock();
    objc_free_dead();
    ObjcEntry* e = objc_find((uintptr_t)obj);
    if (!e) {
        if (objc.count == objc.cap) {
            size_t cap = objc.cap ? objc.cap * 2 : 64;
            ObjcEntry* table = realloc(objc.table, cap * sizeof *table);
            void** dead = realloc(objc.dead, cap * sizeof *dead);  // room for every entry to die in one collection
            if (!table || !dead) abort();
            objc.table = table;
            objc.dead = dead;
            objc.cap = objc.dead_cap = cap;
        }
        void* tagged = calloc(2, sizeof(void*));
        if (!tagged) abort();
        e = &objc.table[objc.count++];
        *e = (ObjcEntry){ (uintptr_t)obj, tagged, 0 };
    }
    if (handle) e->handles++;
    void* tagged = e->tagged;
    gc_unlock();
    return tagged;
}

static void objc_release_handle_locked(void* obj) {
    ObjcEntry* e = objc_find((uintptr_t)obj);
    if (e && e->handles) e->handles--;
}

/// Frees a reference-tracking handle (GCHandle.Free on the handle CreateReferenceTrackingHandle returned).
void csrt_objc_release_handle(void* obj) {
    gc_lock();
    objc_release_handle_locked(obj);
    gc_unlock();
}

// objc_msgSend overrides (ObjectiveCMarshal.SetMessageSendCallback): the P/Invoke stubs of libobjc's message-send entry
// points (kind 0 objc_msgSend, 1 _fpret, 2 _stret, 3 Super, 4 Super_stret: ObjectiveCMarshal.MessageSendFunction) call
// the registered function instead of the resolved symbol, and throw the exception SetMessageSendPendingException left
// on this thread once the call returns.
static void* objc_msgsend_override[5];
static _Thread_local void* tl_objc_pending;

/// Sets an override once; false if one was set already.
bool csrt_objc_set_msgsend(int32_t kind, void* fn) {
    if ((uint32_t)kind >= 5) return false;
    void* expected = NULL;
    return __atomic_compare_exchange_n(&objc_msgsend_override[kind], &expected, fn, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
}

void* csrt_objc_msgsend_select(int32_t kind, void* resolved) {
    if ((uint32_t)kind >= 5) return resolved;
    void* fn = __atomic_load_n(&objc_msgsend_override[kind], __ATOMIC_ACQUIRE);
    return fn ? fn : resolved;
}

void csrt_objc_set_pending(void* exception) { tl_objc_pending = exception; }

void csrt_objc_throw_pending(void) {
    void* exception = tl_objc_pending;
    if (exception) {
        tl_objc_pending = NULL;
        csrt_throw_object(exception);
    }
}

/// Runs with the world stopped, after marking: ask for each tracked object nothing else reached.
static void objc_process(void) {
    if (!objc_active || !objc.count) return;
    objc.begin_end();
    for (size_t i = 0; i < objc.count; i++) {
        ObjcEntry* e = &objc.table[i];
        if (!e->handles || weak_is_marked(e->obj)) continue;
        if (objc.is_referenced(e->tagged)) {
            mark_candidate(e->obj);
            drain();
        }
    }
    objc.begin_end();
}

/// An object entering the finalizer queue (finalize_process): tell the native side.
static void objc_entering_finalization(uintptr_t obj) {
    if (!objc_active || !(((csrt_Object*)obj)->mt->flags & CSRT_MT_TRACKED_REFERENCE)) return;
    ObjcEntry* e = objc_find(obj);
    if (e) objc.entered_finalization(e->tagged);
}

/// After finalization has marked what it resurrects: entries whose object is gone for good give up their memory.
static void objc_sweep_entries(void) {
    if (!objc_active || !objc.count) return;
    size_t keep = 0;
    for (size_t i = 0; i < objc.count; i++) {
        ObjcEntry e = objc.table[i];
        if (weak_is_marked(e.obj)) objc.table[keep++] = e;
        else objc.dead[objc.dead_count++] = e.tagged;
    }
    objc.count = keep;
}
#else
// WebAssembly has no Objective-C: the entry points exist for the corelib to link, and do nothing. (The callbacks the real
// ones call through function pointers would make the wasm exception lowering treat the collector, and so every
// allocation, as able to throw: ExceptionLowering.cs.)
bool csrt_objc_initialize(void (*begin_end)(void), int (*is_referenced)(void*), void (*entered_finalization)(void*)) { (void)begin_end; (void)is_referenced; (void)entered_finalization; return false; }
bool csrt_objc_is_tracked_type(void* obj) { (void)obj; return false; }
void* csrt_objc_tagged_memory(void* obj, int32_t handle) { (void)obj; (void)handle; return NULL; }
static void objc_release_handle_locked(void* obj) { (void)obj; }
void csrt_objc_release_handle(void* obj) { (void)obj; }
bool csrt_objc_set_msgsend(int32_t kind, void* fn) { (void)kind; (void)fn; return false; }
void* csrt_objc_msgsend_select(int32_t kind, void* resolved) { (void)kind; return resolved; }
void csrt_objc_set_pending(void* exception) { (void)exception; }
void csrt_objc_throw_pending(void) {}
static void objc_process(void) {}
static void objc_entering_finalization(uintptr_t obj) { (void)obj; }
static void objc_sweep_entries(void) {}
#endif

// ---------------------------------------------------------------------------------------------
// Java cross-reference tracking (System.Runtime.InteropServices.Java.JavaMarshal, corelib/JavaMarshal.cs)
// ---------------------------------------------------------------------------------------------
// Mirrors NativeAOT's GC bridge: JavaMarshal.Initialize registers a markCrossReferences callback,
// CreateReferenceTrackingHandle attaches an opaque native context pointer to a managed peer object,
// and each collection builds the strongly connected components (Tarjan's algorithm) and inter-SCC
// cross-references of unreached peer objects, contracting non-bridge SCCs unless they are heavy
// (fanin > 2 && fanout > 2 && fanin * fanout >= 60).
//
// The callback runs while the world is stopped (holding g.lock) and must not allocate managed memory,
// call managed code, or call FinishCrossReferenceProcessing synchronously; it hands `args` to a
// background thread (like dotnet/android's gc-bridge.cc), which later calls
// FinishCrossReferenceProcessing to null weak references targeting unreachable handles, free those
// handles, release `args`, and wake any WeakReference reads waiting on pending bridge objects.
// All allocations inside java_process use mmap_grow/mmap_free (never malloc/free) so STW cannot
// deadlock on allocator locks. Guarded by java_active and compiled only for Android (or host tests
// passing -DCSRT_ENABLE_JAVA_MARSHAL) so non-Android binaries pay zero size cost.
#if (defined(__ANDROID__) || defined(CSRT_ENABLE_JAVA_MARSHAL)) && !defined(__wasi__)

typedef struct { size_t count; void** contexts; } csrt_JavaScc;
typedef struct { size_t source_group_index; size_t destination_group_index; } csrt_JavaCrossRef;
typedef struct {
    size_t component_count;
    csrt_JavaScc* components;
    size_t cross_reference_count;
    csrt_JavaCrossRef* cross_references;
} csrt_JavaMarkCrossRefArgs;

#if UINTPTR_MAX == 0xFFFFFFFFu
#define JAVA_INDEX_BITS 20
#define JAVA_INDEX_MASK 0xFFFFFu
#define JAVA_GEN_MASK   0x1FFu
#else
#define JAVA_INDEX_BITS 32
#define JAVA_INDEX_MASK 0xFFFFFFFFULL
#define JAVA_GEN_MASK   0x1FFFFFFFu
#endif
#define JAVA_GEN_SHIFT (3 + JAVA_INDEX_BITS)
#define JAVA_HANDLE_TAG 7u

typedef struct {
    uintptr_t obj;
    void* context;
    uint32_t gen;
    int32_t next_free;
    uint8_t live;
} JavaHandleSlot;

static pthread_cond_t java_bridge_cv = PTHREAD_COND_INITIALIZER;

static struct {
    void (*mark_cross_references)(csrt_JavaMarkCrossRefArgs*);
    JavaHandleSlot* slots;
    size_t count, cap;
    size_t live_count;
    int32_t free_head;
    // Open-addressing hash set of distinct bridge objects awaiting FinishCrossReferenceProcessing.
    uintptr_t* pending_ht;
    size_t pending_cap, pending_count;
    csrt_JavaMarkCrossRefArgs* active_args;
    size_t active_args_bytes;
    bool initialized;
    bool bridge_active;
} java = { .free_head = -1 };

static inline uint64_t java_hash_ptr(uintptr_t p) {
    uint64_t x = (uint64_t)p;
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33;
    x *= 0xc4ceb9fe1a85ec53ULL;
    x ^= x >> 33;
    return x;
}

static JavaHandleSlot* java_decode_slot(intptr_t handle, size_t* out_idx) {
    uint64_t raw = (uint64_t)(uintptr_t)handle;
    if ((raw & 7ULL) != JAVA_HANDLE_TAG) return NULL;
    uint64_t one_based = (raw >> 3) & JAVA_INDEX_MASK;
    if (one_based == 0) return NULL;
    size_t idx = (size_t)(one_based - 1);
    if (idx >= java.count) return NULL;
    JavaHandleSlot* s = &java.slots[idx];
    if (!s->live) return NULL;
    uint32_t gen = (uint32_t)((raw >> JAVA_GEN_SHIFT) & JAVA_GEN_MASK);
    if (s->gen != gen) return NULL;
    if (out_idx) *out_idx = idx;
    return s;
}

static void java_release_slot_locked(size_t idx) {
    JavaHandleSlot* s = &java.slots[idx];
    if (!s->live) return;
    s->live = 0;
    s->obj = 0;
    s->context = NULL;
    s->next_free = java.free_head;
    java.free_head = (int32_t)idx;
    java.live_count--;
}

static bool java_pending_contains(uintptr_t obj) {
    if (!obj || !java.pending_count || !java.pending_cap) return false;
    size_t mask = java.pending_cap - 1;
    size_t pos = (size_t)java_hash_ptr(obj) & mask;
    for (;;) {
        uintptr_t cur = java.pending_ht[pos];
        if (!cur) return false;
        if (cur == obj) return true;
        pos = (pos + 1) & mask;
    }
}

static void java_pending_clear(void) {
    if (java.pending_ht && java.pending_cap && java.pending_count)
        memset(java.pending_ht, 0, java.pending_cap * sizeof(uintptr_t));
    java.pending_count = 0;
}

static void java_pending_insert(uintptr_t obj) {
    if (!obj) return;
    if (java.pending_count * 2 >= java.pending_cap) {
        size_t old_cap = java.pending_cap;
        size_t new_cap = old_cap ? old_cap * 2 : 128;
        uintptr_t* old_ht = java.pending_ht;
        uintptr_t* new_ht = mmap_grow(NULL, 0, new_cap * sizeof(uintptr_t));
        size_t mask = new_cap - 1;
        for (size_t i = 0; i < old_cap; i++) {
            uintptr_t k = old_ht[i];
            if (!k) continue;
            size_t pos = (size_t)java_hash_ptr(k) & mask;
            while (new_ht[pos]) pos = (pos + 1) & mask;
            new_ht[pos] = k;
        }
        if (old_ht) mmap_free(old_ht, old_cap * sizeof(uintptr_t));
        java.pending_ht = new_ht;
        java.pending_cap = new_cap;
    }
    size_t mask = java.pending_cap - 1;
    size_t pos = (size_t)java_hash_ptr(obj) & mask;
    while (java.pending_ht[pos]) {
        if (java.pending_ht[pos] == obj) return;
        pos = (pos + 1) & mask;
    }
    java.pending_ht[pos] = obj;
    java.pending_count++;
}

bool csrt_java_initialize(void (*mark_cross_references)(csrt_JavaMarkCrossRefArgs*)) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock_non_gc();
    if (!s_multithreaded) { install_signal_handlers(); s_multithreaded = true; }
    bool first = !java.initialized;
    if (first) {
        java.mark_cross_references = mark_cross_references;
        java.initialized = true;
        java_active = true;
    }
    pthread_mutex_unlock(&g_lock);
    return first;
}

intptr_t csrt_java_alloc_handle(void* obj, void* context) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock_non_gc();
    size_t idx;
    if (java.free_head >= 0) {
        idx = (size_t)java.free_head;
        java.free_head = java.slots[idx].next_free;
    } else {
        if (java.count >= (size_t)JAVA_INDEX_MASK) {
            static const char m[] = "csrt: Java cross-reference handle table exhausted\n";
            (void)!write(2, m, sizeof m - 1);
            abort();
        }
        if (java.count == java.cap) {
            size_t new_cap = java.cap ? java.cap * 2 : 64;
            if (new_cap > (size_t)JAVA_INDEX_MASK) new_cap = (size_t)JAVA_INDEX_MASK;
            java.slots = mmap_grow(java.slots, java.cap * sizeof(JavaHandleSlot), new_cap * sizeof(JavaHandleSlot));
            java.cap = new_cap;
        }
        idx = java.count++;
    }
    JavaHandleSlot* s = &java.slots[idx];
    uint32_t gen = (s->gen + 1u) & JAVA_GEN_MASK;
    s->obj = (uintptr_t)obj;
    s->context = context;
    s->gen = gen;
    s->next_free = -1;
    s->live = 1;
    java.live_count++;
    java_active = true;
    uint64_t encoded = ((uint64_t)gen << JAVA_GEN_SHIFT) | (((uint64_t)idx + 1ULL) << 3) | JAVA_HANDLE_TAG;
    pthread_mutex_unlock(&g_lock);
    return (intptr_t)(uintptr_t)encoded;
}

void* csrt_java_handle_target(intptr_t handle) {
    gc_lock_non_gc();
    JavaHandleSlot* s = java_decode_slot(handle, NULL);
    void* target = s ? (void*)s->obj : NULL;
    pthread_mutex_unlock(&g_lock);
    return target;
}

void csrt_java_handle_set(intptr_t handle, void* obj) {
    gc_lock_non_gc();
    JavaHandleSlot* s = java_decode_slot(handle, NULL);
    if (s) s->obj = (uintptr_t)obj;
    pthread_mutex_unlock(&g_lock);
}

void csrt_java_handle_free(intptr_t handle) {
    gc_lock_non_gc();
    size_t idx = 0;
    if (java_decode_slot(handle, &idx)) java_release_slot_locked(idx);
    pthread_mutex_unlock(&g_lock);
}

bool csrt_java_get_context(intptr_t handle, void** out_context) {
    gc_lock_non_gc();
    JavaHandleSlot* s = java_decode_slot(handle, NULL);
    bool ok = s != NULL;
    if (ok && out_context) *out_context = s->context;
    pthread_mutex_unlock(&g_lock);
    return ok;
}

void* csrt_weak_target_bridge_wait(intptr_t handle) {
    bool locked = s_multithreaded;
    if (locked) gc_lock_non_gc();
    WeakSlot* s = weak_decode_slot(handle, NULL);
    void* target = s ? (void*)s->target : NULL;
    if (__builtin_expect(java_active, 0) && target && java.bridge_active && java_pending_contains((uintptr_t)target)) {
        if (!locked) { gc_lock_non_gc(); locked = true; }
        while (java.bridge_active) pthread_cond_wait(&java_bridge_cv, &g_lock);
        s = weak_decode_slot(handle, NULL);
        target = s ? (void*)s->target : NULL;
    }
    if (locked) pthread_mutex_unlock(&g_lock);
    return target;
}

void csrt_java_finish_cross_references(csrt_JavaMarkCrossRefArgs* args, size_t count, const intptr_t* unreachable_handles) {
    csrt_JavaMarkCrossRefArgs* free_args = NULL;
    size_t free_args_bytes = 0;
    gc_lock_non_gc();
    if (count > 0 && unreachable_handles) {
        // A table at most half full, sized without overflow: `count * 2` and the doubling both stay in range
        // (count above SIZE_MAX / 4 used to wrap into an undersized table or loop forever).
        size_t limit = SIZE_MAX / (2 * sizeof(uintptr_t));
        if (count > limit / 2) {
            static const char m[] = "csrt: Java cross-reference count too large\n";
            (void)!write(2, m, sizeof m - 1);
            abort();
        }
        size_t ht_cap = 64;
        while (ht_cap < count * 2) ht_cap *= 2;
        uintptr_t* ht = mmap_grow(NULL, 0, ht_cap * sizeof(uintptr_t));
        size_t mask = ht_cap - 1;
        size_t unreach_objs = 0;
        for (size_t i = 0; i < count; i++) {
            JavaHandleSlot* s = java_decode_slot(unreachable_handles[i], NULL);
            if (!s || !s->obj) continue;
            uintptr_t obj = s->obj;
            size_t pos = (size_t)java_hash_ptr(obj) & mask;
            while (ht[pos] && ht[pos] != obj) pos = (pos + 1) & mask;
            if (!ht[pos]) { ht[pos] = obj; unreach_objs++; }
        }
        if (weak.any && unreach_objs > 0) {
            for (size_t i = 0; i < weak.count; i++) {
                WeakSlot* ws = &weak.slots[i];
                if ((ws->kind != 1 && ws->kind != 3) || !ws->target) continue;
                size_t pos = (size_t)java_hash_ptr(ws->target) & mask;
                while (ht[pos] && ht[pos] != ws->target) pos = (pos + 1) & mask;
                if (ht[pos] == ws->target) { ws->target = 0; if (!ws->objc_tracked) ws->value = 0; }
            }
        }
        mmap_free(ht, ht_cap * sizeof(uintptr_t));
        for (size_t i = 0; i < count; i++) {
            size_t idx = 0;
            if (java_decode_slot(unreachable_handles[i], &idx)) java_release_slot_locked(idx);
        }
    }
    java_pending_clear();
    if (args && args == java.active_args) {
        free_args = java.active_args;
        free_args_bytes = java.active_args_bytes;
        java.active_args = NULL;
        java.active_args_bytes = 0;
    }
    java.bridge_active = false;
    pthread_cond_broadcast(&java_bridge_cv);
    pthread_mutex_unlock(&g_lock);
    if (free_args) mmap_free(free_args, free_args_bytes);
}

// Temporary Tarjan / DAG structures (all mmap-backed for STW safety).
typedef struct { uintptr_t obj; void* context; int32_t next_for_obj; } JavaUnreached;
typedef struct {
    uint8_t* start;
    size_t size;
    int32_t index;
    int32_t lowlink;
    int32_t scc_id;
    int32_t first_ctx;
    int32_t next_in_scc;
    uint8_t on_stack;
} JavaNode;
typedef struct { uint32_t node; size_t scan_off; uint32_t waiting_child; } JavaDfsFrame;
typedef struct {
    int32_t first_node;
    size_t edge_off;
    uint32_t edge_count;
    uint32_t fanin;
    size_t bridge_count;
    int32_t api_index;
    uint8_t reaches_bridge;
    uint8_t visible;
} JavaSccInfo;
typedef struct { uintptr_t key; uint32_t val; } JavaObjMapEntry;
typedef struct { JavaObjMapEntry* entries; size_t cap, count; } JavaObjMap;

static uint32_t java_obj_map_get(const JavaObjMap* m, uintptr_t key) {
    if (!m->cap) return UINT32_MAX;
    size_t mask = m->cap - 1;
    size_t pos = (size_t)java_hash_ptr(key) & mask;
    for (;;) {
        uintptr_t k = m->entries[pos].key;
        if (!k) return UINT32_MAX;
        if (k == key) return m->entries[pos].val;
        pos = (pos + 1) & mask;
    }
}

static void java_obj_map_put(JavaObjMap* m, uintptr_t key, uint32_t val) {
    if (m->count * 2 >= m->cap) {
        size_t old_cap = m->cap;
        size_t new_cap = old_cap ? old_cap * 2 : 256;
        JavaObjMapEntry* old_entries = m->entries;
        JavaObjMapEntry* new_entries = mmap_grow(NULL, 0, new_cap * sizeof(JavaObjMapEntry));
        size_t mask = new_cap - 1;
        for (size_t i = 0; i < old_cap; i++) {
            if (!old_entries[i].key) continue;
            size_t pos = (size_t)java_hash_ptr(old_entries[i].key) & mask;
            while (new_entries[pos].key) pos = (pos + 1) & mask;
            new_entries[pos] = old_entries[i];
        }
        if (old_entries) mmap_free(old_entries, old_cap * sizeof(JavaObjMapEntry));
        m->entries = new_entries;
        m->cap = new_cap;
    }
    size_t mask = m->cap - 1;
    size_t pos = (size_t)java_hash_ptr(key) & mask;
    while (m->entries[pos].key) pos = (pos + 1) & mask;
    m->entries[pos].key = key;
    m->entries[pos].val = val;
    m->count++;
}

static inline size_t java_align16(size_t n) { return (n + 15u) & ~(size_t)15u; }

/// Resolves `word` to `(start, size)` ONLY if it points into an allocated, unmarked heap object.
CSRT_GC_NO_SANITIZE static bool java_find_unmarked_object(uintptr_t word, uint8_t** out_start, size_t* out_size) {
    if (!word) return false;
    Chunk* c = NULL;
#if CSRT_HAS_ARENA
    if (word - g.arena_base < g.arena_used) {
        c = (Chunk*)(word & ~(CHUNK_SIZE - 1));
    } else {
        if (word < g.heap_min || word >= g.heap_max) return false;
        if (__builtin_expect(g.arena_overflow, 0)) c = find_overflow_chunk(word);
    }
#else
    if (word < g.heap_min || word >= g.heap_max) return false;
    uintptr_t base = word & ~(CHUNK_SIZE - 1);
    if (chunk_set_contains(base)) c = (Chunk*)base;
#endif
    if (c) {
#if CSRT_HAS_NURSERY
        if (g.minor && !c->young) return false;
#endif
        size_t offset = word - (uintptr_t)c;
        if (c->object_size == 0 || offset < CHUNK_HEADER) return false;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots || !bit_get(c->allocated, index) || bit_get(c->marked, index)) return false;
        *out_start = (uint8_t*)c + CHUNK_HEADER + index * c->object_size;
        *out_size = c->object_size;
        return true;
    }
#if CSRT_HAS_NURSERY
    if (g.minor) return false;
#endif
    if (g.large_count == 0) return false;
    size_t sorted = g.large_sorted <= g.large_count ? g.large_sorted : g.large_count;
    size_t lo = 0, hi = sorted;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &g.large[mid];
        if (word < (uintptr_t)obj->start) hi = mid;
        else if (word >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else {
            if (obj->marked) return false;
            *out_start = obj->start;
            *out_size = obj->size;
            return true;
        }
    }
    for (size_t i = sorted; i < g.large_count; i++) {
        LargeObject* obj = &g.large[i];
        if (word >= (uintptr_t)obj->start && word < (uintptr_t)obj->start + obj->size) {
            if (obj->marked) return false;
            *out_start = obj->start;
            *out_size = obj->size;
            return true;
        }
    }
    return false;
}

static size_t java_initial_scan_off(const uint8_t* start, size_t size) {
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)start;
    if (!mt || (mt->flags & CSRT_MT_NO_REFERENCES)) return size;
    return sizeof(void*);
}

/// Runs with the world stopped, after normal root marking and before weak/finalizer processing.
CSRT_GC_NO_SANITIZE CSRT_MINSIZE static void java_process(void) {
    if (!java_active || java.live_count == 0) return;

    JavaUnreached* unreached = NULL;
    size_t unreached_count = 0, unreached_cap = 0;
    for (size_t i = 0; i < java.count; i++) {
        JavaHandleSlot* s = &java.slots[i];
        if (!s->live || !s->obj || weak_is_marked(s->obj)) continue;
        if (unreached_count == unreached_cap) {
            size_t new_cap = unreached_cap ? unreached_cap * 2 : 64;
            unreached = mmap_grow(unreached, unreached_cap * sizeof(JavaUnreached), new_cap * sizeof(JavaUnreached));
            unreached_cap = new_cap;
        }
        unreached[unreached_count++] = (JavaUnreached){ s->obj, s->context, -1 };
    }
    if (unreached_count == 0) return;

    if (!java.initialized || java.bridge_active) {
        for (size_t i = 0; i < unreached_count; i++) { mark_candidate(unreached[i].obj); drain(); }
        mmap_free(unreached, unreached_cap * sizeof(JavaUnreached));
        return;
    }

    JavaObjMap omap = { 0 };
    JavaNode* nodes = NULL;
    size_t node_count = 0, node_cap = 0;
    for (size_t i = 0; i < unreached_count; i++) {
        uint8_t* start = NULL;
        size_t size = 0;
        if (!java_find_unmarked_object(unreached[i].obj, &start, &size)) continue;
        uint32_t id = java_obj_map_get(&omap, (uintptr_t)start);
        if (id == UINT32_MAX) {
            if (node_count == node_cap) {
                size_t new_cap = node_cap ? node_cap * 2 : 64;
                nodes = mmap_grow(nodes, node_cap * sizeof(JavaNode), new_cap * sizeof(JavaNode));
                node_cap = new_cap;
            }
            id = (uint32_t)node_count++;
            nodes[id] = (JavaNode){ start, size, -1, -1, -1, -1, -1, 0 };
            java_obj_map_put(&omap, (uintptr_t)start, id);
        }
        unreached[i].next_for_obj = nodes[id].first_ctx;
        nodes[id].first_ctx = (int32_t)i;
    }

    size_t bridge_node_count = node_count;
    if (bridge_node_count == 0) {
        if (omap.entries) mmap_free(omap.entries, omap.cap * sizeof(JavaObjMapEntry));
        if (nodes) mmap_free(nodes, node_cap * sizeof(JavaNode));
        for (size_t i = 0; i < unreached_count; i++) { mark_candidate(unreached[i].obj); drain(); }
        mmap_free(unreached, unreached_cap * sizeof(JavaUnreached));
        return;
    }

    // Iterative Tarjan's SCC over unmarked objects reachable from unreached bridge nodes.
    JavaDfsFrame* dfs = NULL;
    size_t dfs_len = 0, dfs_cap = 0;
    uint32_t* tstack = NULL;
    size_t tstack_len = 0, tstack_cap = 0;
    JavaSccInfo* sccs = NULL;
    size_t scc_count = 0, scc_cap = 0;
    int32_t next_index = 0;

    for (size_t start_id = 0; start_id < bridge_node_count; start_id++) {
        if (nodes[start_id].index >= 0) continue;
        nodes[start_id].index = nodes[start_id].lowlink = next_index++;
        nodes[start_id].on_stack = 1;
        if (tstack_len == tstack_cap) {
            size_t new_cap = tstack_cap ? tstack_cap * 2 : 64;
            tstack = mmap_grow(tstack, tstack_cap * sizeof(uint32_t), new_cap * sizeof(uint32_t));
            tstack_cap = new_cap;
        }
        tstack[tstack_len++] = (uint32_t)start_id;
        if (dfs_len == dfs_cap) {
            size_t new_cap = dfs_cap ? dfs_cap * 2 : 64;
            dfs = mmap_grow(dfs, dfs_cap * sizeof(JavaDfsFrame), new_cap * sizeof(JavaDfsFrame));
            dfs_cap = new_cap;
        }
        dfs[dfs_len++] = (JavaDfsFrame){ (uint32_t)start_id, java_initial_scan_off(nodes[start_id].start, nodes[start_id].size), UINT32_MAX };

        while (dfs_len > 0) {
            uint32_t u = dfs[dfs_len - 1].node;
            if (dfs[dfs_len - 1].waiting_child != UINT32_MAX) {
                uint32_t w = dfs[dfs_len - 1].waiting_child;
                dfs[dfs_len - 1].waiting_child = UINT32_MAX;
                if (nodes[w].lowlink < nodes[u].lowlink) nodes[u].lowlink = nodes[w].lowlink;
            }
            bool pushed = false;
            while (dfs[dfs_len - 1].scan_off + sizeof(void*) <= nodes[u].size) {
                size_t off = dfs[dfs_len - 1].scan_off;
                dfs[dfs_len - 1].scan_off = off + sizeof(void*);
                uintptr_t word = *(const uintptr_t*)(nodes[u].start + off);
                uint8_t* child_start = NULL;
                size_t child_size = 0;
                if (!java_find_unmarked_object(word, &child_start, &child_size)) continue;
                uint32_t v = java_obj_map_get(&omap, (uintptr_t)child_start);
                if (v == UINT32_MAX) {
                    const csrt_MethodTable* cmt = *(const csrt_MethodTable* const*)child_start;
                    if (!cmt || (cmt->flags & CSRT_MT_NO_REFERENCES)) continue;
                    if (node_count == node_cap) {
                        size_t new_cap = node_cap ? node_cap * 2 : 64;
                        nodes = mmap_grow(nodes, node_cap * sizeof(JavaNode), new_cap * sizeof(JavaNode));
                        node_cap = new_cap;
                    }
                    v = (uint32_t)node_count++;
                    nodes[v] = (JavaNode){ child_start, child_size, -1, -1, -1, -1, -1, 0 };
                    java_obj_map_put(&omap, (uintptr_t)child_start, v);
                }
                if (nodes[v].index < 0) {
                    nodes[v].index = nodes[v].lowlink = next_index++;
                    nodes[v].on_stack = 1;
                    if (tstack_len == tstack_cap) {
                        size_t new_cap = tstack_cap ? tstack_cap * 2 : 64;
                        tstack = mmap_grow(tstack, tstack_cap * sizeof(uint32_t), new_cap * sizeof(uint32_t));
                        tstack_cap = new_cap;
                    }
                    tstack[tstack_len++] = v;
                    dfs[dfs_len - 1].waiting_child = v;
                    if (dfs_len == dfs_cap) {
                        size_t new_cap = dfs_cap ? dfs_cap * 2 : 64;
                        dfs = mmap_grow(dfs, dfs_cap * sizeof(JavaDfsFrame), new_cap * sizeof(JavaDfsFrame));
                        dfs_cap = new_cap;
                    }
                    dfs[dfs_len++] = (JavaDfsFrame){ v, java_initial_scan_off(child_start, child_size), UINT32_MAX };
                    pushed = true;
                    break;
                } else if (nodes[v].on_stack) {
                    if (nodes[v].index < nodes[u].lowlink) nodes[u].lowlink = nodes[v].index;
                }
            }
            if (pushed) continue;
            if (nodes[u].lowlink == nodes[u].index) {
                if (scc_count == scc_cap) {
                    size_t new_cap = scc_cap ? scc_cap * 2 : 64;
                    sccs = mmap_grow(sccs, scc_cap * sizeof(JavaSccInfo), new_cap * sizeof(JavaSccInfo));
                    scc_cap = new_cap;
                }
                uint32_t sid = (uint32_t)scc_count++;
                sccs[sid] = (JavaSccInfo){ -1, 0, 0, 0, 0, -1, 0, 0 };
                for (;;) {
                    uint32_t w = tstack[--tstack_len];
                    nodes[w].on_stack = 0;
                    nodes[w].scc_id = (int32_t)sid;
                    nodes[w].next_in_scc = sccs[sid].first_node;
                    sccs[sid].first_node = (int32_t)w;
                    for (int32_t ci = nodes[w].first_ctx; ci >= 0; ci = unreached[ci].next_for_obj)
                        sccs[sid].bridge_count++;
                    if (w == u) break;
                }
                if (sccs[sid].bridge_count > 0) sccs[sid].reaches_bridge = 1;
            }
            dfs_len--;
        }
    }

    if (dfs) mmap_free(dfs, dfs_cap * sizeof(JavaDfsFrame));
    if (tstack) mmap_free(tstack, tstack_cap * sizeof(uint32_t));

    // Bottom-up DAG build (SCCs were emitted in reverse topological order: every edge s -> t has t < s).
    uint32_t* stamp = mmap_grow(NULL, 0, scc_count * sizeof(uint32_t));
    uint32_t* scc_edges = NULL;
    size_t edge_len = 0, edge_cap = 0;
    for (size_t s = 0; s < scc_count; s++) {
        uint32_t sv = (uint32_t)(s + 1);
        sccs[s].edge_off = edge_len;
        uint32_t ec = 0;
        for (int32_t wi = sccs[s].first_node; wi >= 0; wi = nodes[wi].next_in_scc) {
            size_t off = java_initial_scan_off(nodes[wi].start, nodes[wi].size);
            for (; off + sizeof(void*) <= nodes[wi].size; off += sizeof(void*)) {
                uintptr_t word = *(const uintptr_t*)(nodes[wi].start + off);
                uint8_t* child_start = NULL;
                size_t child_size = 0;
                if (!java_find_unmarked_object(word, &child_start, &child_size)) continue;
                uint32_t v = java_obj_map_get(&omap, (uintptr_t)child_start);
                if (v == UINT32_MAX) continue;
                int32_t t = nodes[v].scc_id;
                if (t < 0 || (size_t)t == s || !sccs[t].reaches_bridge || stamp[t] == sv) continue;
                stamp[t] = sv;
                if (edge_len == edge_cap) {
                    size_t new_cap = edge_cap ? edge_cap * 2 : 128;
                    scc_edges = mmap_grow(scc_edges, edge_cap * sizeof(uint32_t), new_cap * sizeof(uint32_t));
                    edge_cap = new_cap;
                }
                scc_edges[edge_len++] = (uint32_t)t;
                ec++;
                sccs[s].reaches_bridge = 1;
                sccs[t].fanin++;
            }
        }
        sccs[s].edge_count = ec;
    }

    size_t visible_count = 0, total_bridge_ctxs = 0;
    for (size_t s = 0; s < scc_count; s++) {
        if (sccs[s].bridge_count > 0 || (sccs[s].reaches_bridge && sccs[s].fanin > 2 && sccs[s].edge_count > 2 && (uint64_t)sccs[s].fanin * sccs[s].edge_count >= 60)) {
            sccs[s].visible = 1;
            sccs[s].api_index = (int32_t)visible_count++;
            total_bridge_ctxs += sccs[s].bridge_count;
        }
    }

    // Contract invisible SCCs via per-source BFS to emit deduplicated visible cross-references.
    memset(stamp, 0, scc_count * sizeof(uint32_t));
    uint32_t* queue = NULL;
    size_t q_cap = 0;
    csrt_JavaCrossRef* xrefs = NULL;
    size_t xref_count = 0, xref_cap = 0;
    for (size_t s = 0; s < scc_count; s++) {
        if (!sccs[s].visible || sccs[s].edge_count == 0) continue;
        uint32_t sv = (uint32_t)(s + 1);
        size_t q_head = 0, q_tail = 0;
        for (uint32_t i = 0; i < sccs[s].edge_count; i++) {
            uint32_t t = scc_edges[sccs[s].edge_off + i];
            if (stamp[t] == sv) continue;
            stamp[t] = sv;
            if (q_tail == q_cap) {
                size_t new_cap = q_cap ? q_cap * 2 : 64;
                queue = mmap_grow(queue, q_cap * sizeof(uint32_t), new_cap * sizeof(uint32_t));
                q_cap = new_cap;
            }
            queue[q_tail++] = t;
        }
        while (q_head < q_tail) {
            uint32_t x = queue[q_head++];
            if (sccs[x].visible) {
                if (xref_count == xref_cap) {
                    size_t new_cap = xref_cap ? xref_cap * 2 : 64;
                    xrefs = mmap_grow(xrefs, xref_cap * sizeof(csrt_JavaCrossRef), new_cap * sizeof(csrt_JavaCrossRef));
                    xref_cap = new_cap;
                }
                xrefs[xref_count++] = (csrt_JavaCrossRef){ (size_t)sccs[s].api_index, (size_t)sccs[x].api_index };
            } else {
                for (uint32_t i = 0; i < sccs[x].edge_count; i++) {
                    uint32_t y = scc_edges[sccs[x].edge_off + i];
                    if (stamp[y] == sv) continue;
                    stamp[y] = sv;
                    if (q_tail == q_cap) {
                        size_t new_cap = q_cap ? q_cap * 2 : 64;
                        queue = mmap_grow(queue, q_cap * sizeof(uint32_t), new_cap * sizeof(uint32_t));
                        q_cap = new_cap;
                    }
                    queue[q_tail++] = y;
                }
            }
        }
    }

    // Pack MarkCrossReferencesArgs and its arrays into a single mmap block (non-NULL pointers even when empty).
    size_t hdr_sz = java_align16(sizeof(csrt_JavaMarkCrossRefArgs));
    size_t scc_sz = java_align16((visible_count ? visible_count : 1) * sizeof(csrt_JavaScc));
    size_t ctx_sz = java_align16((total_bridge_ctxs ? total_bridge_ctxs : 1) * sizeof(void*));
    size_t ref_sz = java_align16((xref_count ? xref_count : 1) * sizeof(csrt_JavaCrossRef));
    size_t total_bytes = hdr_sz + scc_sz + ctx_sz + ref_sz;
    uint8_t* block = mmap_grow(NULL, 0, total_bytes);
    csrt_JavaMarkCrossRefArgs* args = (csrt_JavaMarkCrossRefArgs*)block;
    csrt_JavaScc* api_sccs = (csrt_JavaScc*)(block + hdr_sz);
    void** api_ctxs = (void**)(block + hdr_sz + scc_sz);
    csrt_JavaCrossRef* api_refs = (csrt_JavaCrossRef*)(block + hdr_sz + scc_sz + ctx_sz);

    size_t ctx_pos = 0;
    for (size_t s = 0; s < scc_count; s++) {
        if (!sccs[s].visible) continue;
        size_t ai = (size_t)sccs[s].api_index;
        api_sccs[ai].count = sccs[s].bridge_count;
        api_sccs[ai].contexts = &api_ctxs[ctx_pos];
        for (int32_t wi = sccs[s].first_node; wi >= 0; wi = nodes[wi].next_in_scc) {
            for (int32_t ci = nodes[wi].first_ctx; ci >= 0; ci = unreached[ci].next_for_obj)
                api_ctxs[ctx_pos++] = unreached[ci].context;
        }
    }
    if (xref_count > 0) memcpy(api_refs, xrefs, xref_count * sizeof(csrt_JavaCrossRef));
    args->component_count = visible_count;
    args->components = api_sccs;
    args->cross_reference_count = xref_count;
    args->cross_references = api_refs;

    // Track pending bridge objects and promote them before weak/finalizer processing.
    java_pending_clear();
    for (size_t i = 0; i < bridge_node_count; i++)
        java_pending_insert((uintptr_t)nodes[i].start);

    if (queue) mmap_free(queue, q_cap * sizeof(uint32_t));
    if (xrefs) mmap_free(xrefs, xref_cap * sizeof(csrt_JavaCrossRef));
    if (scc_edges) mmap_free(scc_edges, edge_cap * sizeof(uint32_t));
    mmap_free(stamp, scc_count * sizeof(uint32_t));
    mmap_free(sccs, scc_cap * sizeof(JavaSccInfo));
    mmap_free(omap.entries, omap.cap * sizeof(JavaObjMapEntry));
    mmap_free(nodes, node_cap * sizeof(JavaNode));

    for (size_t i = 0; i < unreached_count; i++) { mark_candidate(unreached[i].obj); drain(); }
    mmap_free(unreached, unreached_cap * sizeof(JavaUnreached));

    java.active_args = args;
    java.active_args_bytes = total_bytes;
    java.bridge_active = true;
    java.mark_cross_references(args);
}

#else
static inline void java_process(void) {}
#endif

// ---------------------------------------------------------------------------------------------
// Finalizers (System.Object.Finalize: ~T() in C#, GC.SuppressFinalize / ReRegisterForFinalize /
// WaitForPendingFinalizers)
// ---------------------------------------------------------------------------------------------
// An object whose class declares a finalizer is registered when it is allocated (csrt_alloc_finalizable:
// the compiler passes the function that runs the finalizers of its class chain). Like the weak table,
// the registry lives outside the collected heap, so it never keeps its objects alive. After marking,
// every registered object nobody reached moves, oldest first, to the queue of objects waiting to be
// finalized, and the queue is marked: those objects, and everything they reach, survive this collection
// (resurrection) and are finalized by a dedicated finalizer thread (as in .NET) once the world runs again.
// Pending objects stay marked until their finalizer has run; the next collection that finds them
// unreachable frees them, and a finalizer runs once unless ReRegisterForFinalize says otherwise.
// Programs without finalizable objects skip all of this (fin.live and fin.q_len stay 0).
//
// The registry and the queue are guarded by g.lock, which a collection holds; the collector only moves
// entries between them while the world is stopped and never allocates then (the queue is grown at
// registration to hold every registered object). Without threads (WASI) there is no finalizer thread:
// GC.WaitForPendingFinalizers runs what is pending on the calling thread.
typedef struct { uintptr_t obj; void (*fn)(void*); uint64_t seq; } FinEntry;
typedef struct { const csrt_MethodTable* mt; void (*fn)(void*); } FinType;

#define FIN_EMPTY ((uintptr_t)0)
#define FIN_DELETED ((uintptr_t)1)

static struct {
    FinEntry* table;                // open-addressing hash keyed by object address
    size_t cap, used, live;         // slots, slots not empty (live + deleted), live registrations
    FinEntry* queue;                // unreachable objects waiting for their finalizer: [q_head, q_head + q_len)
    size_t q_head, q_len, q_cap;
    uint64_t seq;
    FinType* types;                 // class method table -> finalizer chain, for ReRegisterForFinalize
    size_t type_count, type_cap;
    int running;                    // the finalizer thread is inside a finalizer
    int thread;                     // 0 not started, 1 running, -1 unavailable (no threads)
    pthread_t self;                 // the finalizer thread, once `has_self`
    bool has_self;
    pthread_cond_t work, idle;
} fin = { .work = PTHREAD_COND_INITIALIZER, .idle = PTHREAD_COND_INITIALIZER };

static inline size_t fin_hash(uintptr_t obj, size_t cap) { return (size_t)(((obj >> 3) * (uintptr_t)0x9E3779B97F4A7C15ull) >> 20) & (cap - 1); }

static FinEntry* fin_find(uintptr_t obj) {
    if (!fin.cap) return NULL;
    for (size_t i = fin_hash(obj, fin.cap);; i = (i + 1) & (fin.cap - 1)) {
        FinEntry* e = &fin.table[i];
        if (e->obj == obj) return e;
        if (e->obj == FIN_EMPTY) return NULL;
    }
}

/// Under g.lock (the mutator side: this allocates).
static void fin_reserve(void) {
    if ((fin.used + 1) * 10 > fin.cap * 7) {
        size_t cap = fin.cap ? fin.cap : 256;
        while ((fin.live + 1) * 10 > cap * 5) cap *= 2;
        FinEntry* table = calloc(cap, sizeof *table);
        if (!table) { static const char m[] = "csrt: out of memory (finalizer registry)\n"; (void)!write(2, m, sizeof m - 1); abort(); }
        for (size_t i = 0; i < fin.cap; i++) {
            FinEntry* e = &fin.table[i];
            if (e->obj == FIN_EMPTY || e->obj == FIN_DELETED) continue;
            size_t j = fin_hash(e->obj, cap);
            while (table[j].obj != FIN_EMPTY) j = (j + 1) & (cap - 1);
            table[j] = *e;
        }
        free(fin.table);
        fin.table = table;
        fin.cap = cap;
        fin.used = fin.live;
    }
    // The collector queues at most every registered object and never allocates: keep room for all of them.
    size_t need = fin.q_len + fin.live + 1;
    if (fin.q_head + need > fin.q_cap) {
        if (fin.q_head) { memmove(fin.queue, fin.queue + fin.q_head, fin.q_len * sizeof *fin.queue); fin.q_head = 0; }
        if (need > fin.q_cap) {
            size_t cap = fin.q_cap ? fin.q_cap : 256;
            while (cap < need) cap *= 2;
            FinEntry* queue = realloc(fin.queue, cap * sizeof *queue);
            if (!queue) { static const char m[] = "csrt: out of memory (finalizer queue)\n"; (void)!write(2, m, sizeof m - 1); abort(); }
            fin.queue = queue;
            fin.q_cap = cap;
        }
    }
}

static void (*fin_type_fn(const csrt_MethodTable* mt))(void*) {
    for (size_t i = 0; i < fin.type_count; i++) if (fin.types[i].mt == mt) return fin.types[i].fn;
    return NULL;
}

/// Under g.lock.
static void fin_insert(uintptr_t obj, void (*fn)(void*)) {
    if (fin_find(obj)) return;
    fin_reserve();
    size_t i = fin_hash(obj, fin.cap);
    while (fin.table[i].obj != FIN_EMPTY && fin.table[i].obj != FIN_DELETED) i = (i + 1) & (fin.cap - 1);
    if (fin.table[i].obj == FIN_EMPTY) fin.used++;
    fin.table[i] = (FinEntry){ obj, fn, ++fin.seq };
    fin.live++;
}

static void fin_remove(FinEntry* e) {
    e->obj = FIN_DELETED;
    fin.live--;
}

static void finalizer_loop(void);
bool csrt_start_background_thread(void (*loop)(void));  // threads.c

/// Registers an object for finalization; `fn` runs its finalizers (it takes the object).
static void fin_register(void* obj, void (*fn)(void*)) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    fin_active = true;
    if (!fin_type_fn(((csrt_Object*)obj)->mt)) {
        if (fin.type_count == fin.type_cap) {
            size_t cap = fin.type_cap ? fin.type_cap * 2 : 16;
            FinType* types = realloc(fin.types, cap * sizeof *types);
            if (!types) abort();
            fin.types = types;
            fin.type_cap = cap;
        }
        fin.types[fin.type_count++] = (FinType){ ((csrt_Object*)obj)->mt, fn };
    }
    fin_insert((uintptr_t)obj, fn);
#ifndef __wasi__
    // The first registration claims and starts the finalizer thread (the program becomes multithreaded then, as in .NET).
    bool start_fin = false;
    if (fin.thread == 0) {
        fin.thread = -1;
        start_fin = true;
    }
    gc_unlock();
    if (start_fin) {
        bool started = csrt_start_background_thread(finalizer_loop);
        gc_lock();
        fin.thread = started ? 1 : 0;
        if (started) pthread_cond_broadcast(&fin.work);
        pthread_cond_broadcast(&fin.idle);
        gc_unlock();
    }
#else
    fin.thread = -1;
    gc_unlock();
#endif
}

void* csrt_alloc_finalizable(const csrt_MethodTable* mt, int64_t size, void (*fn)(void*)) {
    void* obj = csrt_alloc(mt, size);
    fin_register(obj, fn);
    return obj;
}

/// GC.SuppressFinalize: the object's finalizer does not run (also when it is already waiting in the queue).
void csrt_gc_suppress_finalize(void* obj) {
    if (!obj || !fin_active) return;
    gc_lock();
    FinEntry* e = fin_find((uintptr_t)obj);
    if (e) fin_remove(e);
    else for (size_t i = 0; i < fin.q_len; i++) {
        FinEntry* q = &fin.queue[fin.q_head + i];
        if (q->obj == (uintptr_t)obj) q->fn = NULL;
    }
    gc_unlock();
}

/// GC.ReRegisterForFinalize: the object's finalizer runs again once it becomes unreachable. A type that
/// never had a registered instance has no finalizer.
void csrt_gc_reregister_finalizer(void* obj) {
    if (!obj || !fin_active || !fin.type_count) return;  // no class with a finalizer was ever instantiated
    gc_lock();
    void (*fn)(void*) = fin_type_fn(((csrt_Object*)obj)->mt);
    if (fn) {
        bool queued = false;
        for (size_t i = 0; i < fin.q_len; i++) {
            FinEntry* q = &fin.queue[fin.q_head + i];
            if (q->obj == (uintptr_t)obj) { queued = true; if (!q->fn) q->fn = fn; }
        }
        if (!queued) fin_insert((uintptr_t)obj, fn);
    }
    gc_unlock();
}

static void fin_sort(FinEntry* a, size_t n) {
    // Shell sort by registration order (the collector never allocates; batches are usually small).
    for (size_t gap = n / 2; gap > 0; gap /= 2)
        for (size_t i = gap; i < n; i++) {
            FinEntry t = a[i];
            size_t j = i;
            for (; j >= gap && a[j - gap].seq > t.seq; j -= gap) a[j] = a[j - gap];
            a[j] = t;
        }
}

/// Marks objects already waiting in the finalizer queue from earlier collections (CoreCLR
/// FinalizeQueue::GcScanRoots) before ephemeron and Java bridge processing.
static void fin_mark_queued(void) {
    if (!fin_active || !fin.q_len) return;
    for (size_t i = 0; i < fin.q_len; i++) {
        mark_candidate(fin.queue[fin.q_head + i].obj);
        drain();
    }
}

/// Runs with the world stopped, after weak references were cleared and before the sweep.
static void finalize_process(void) {
    if (!fin_active || (!fin.live && !fin.q_len)) return;
    size_t first = fin.q_head + fin.q_len;
    for (size_t i = 0; i < fin.cap; i++) {
        FinEntry* e = &fin.table[i];
        if (e->obj == FIN_EMPTY || e->obj == FIN_DELETED || weak_is_marked(e->obj)) continue;
        objc_entering_finalization(e->obj);
        fin.queue[fin.q_head + fin.q_len++] = *e;
        e->obj = FIN_DELETED;
        fin.live--;
    }
    fin_sort(fin.queue + first, fin.q_head + fin.q_len - first);
    // Everything waiting survives, with what it reaches.
    for (size_t i = 0; i < fin.q_len; i++) {
        mark_candidate(fin.queue[fin.q_head + i].obj);
        drain();
    }
}

/// After the world restarts: wake the finalizer thread if a collection queued work for it.
static void finalizer_wake(void) {
    if (fin_active && fin.q_len && fin.thread == 1) pthread_cond_broadcast(&fin.work);
}

/// Takes the next pending object off the queue (under g.lock); false when there is none.
static bool fin_next(FinEntry* out) {
    if (!fin.q_len) return false;
    size_t idx = fin.q_head++;
    *out = fin.queue[idx];
    fin.queue[idx].obj = 0;
    fin.queue[idx].fn = NULL;
    fin.q_len--;
    if (!fin.q_len) fin.q_head = 0;
    return true;
}

static void fin_run(void* arg) {
    FinEntry* e = arg;
    e->fn((void*)e->obj);
}

/// Runs one finalizer (no lock held); an exception out of it is unhandled, as in .NET.
static void fin_call(FinEntry* e) {
    if (!e->fn) return;
#ifdef __wasm__
    // Exceptions are explicit returns there: look at the pending one.
    void* exception = csrt_trap_call(fin_run, e);
    if (exception) csrt_unhandled_exception(exception);
#else
    // Nothing on this thread catches it, so it reaches the top of the stack and ends the process (eh.c), as on any thread.
    fin_run(e);
#endif
}

/// Pops and runs one pending finalizer (called and returns with g.lock held).
/// Out-of-line so no pointer to the finalized object remains in finalizer_loop's
/// stack frame or callee-saved registers while parked in pthread_cond_wait (#981).
__attribute__((noinline)) static bool fin_run_one(void) {
    FinEntry e;
    if (!fin_next(&e)) {
        fin.running = 0;
        return false;
    }
    fin.running = 1;
    gc_unlock();
    fin_call(&e);
    volatile uintptr_t* clear_obj = (volatile uintptr_t*)&e.obj;
    *clear_obj = 0;
    gc_lock();
    fin.running = 0;
    return true;
}

/// Wipes stack slots below the caller's frame (covering the red zone) and zeros
/// caller-saved general-purpose and vector/SIMD registers before the finalizer thread
/// sleeps in pthread_cond_wait, so conservative GC scanning cannot pin a re-registered
/// object alive (#981).
#if defined(__x86_64__) && !defined(__AVX__)
static bool x86_has_avx_state(void) {
    uint32_t eax, ebx, ecx, edx;
    __asm__ volatile("cpuid" : "=a"(eax), "=b"(ebx), "=c"(ecx), "=d"(edx) : "a"(1), "c"(0));
    if ((ecx & ((1u << 27) | (1u << 28))) != ((1u << 27) | (1u << 28))) return false;
    uint32_t xlo, xhi;
    __asm__ volatile(".byte 0x0f, 0x01, 0xd0" : "=a"(xlo), "=d"(xhi) : "c"(0));  // xgetbv
    return (xlo & 0x6u) == 0x6u;  // OS enabled XMM + YMM state
}
#endif
#if defined(__x86_64__)
#if !defined(__AVX512F__)
static bool x86_has_avx512_state(void) {
    uint32_t eax, ebx, ecx, edx;
    __asm__ volatile("cpuid" : "=a"(eax), "=b"(ebx), "=c"(ecx), "=d"(edx) : "a"(0), "c"(0));
    if (eax < 7) return false;
    __asm__ volatile("cpuid" : "=a"(eax), "=b"(ebx), "=c"(ecx), "=d"(edx) : "a"(1), "c"(0));
    if ((ecx & (1u << 27)) == 0) return false;  // OSXSAVE
    __asm__ volatile("cpuid" : "=a"(eax), "=b"(ebx), "=c"(ecx), "=d"(edx) : "a"(7), "c"(0));
    if ((ebx & (1u << 16)) == 0) return false;  // AVX-512F
    uint32_t xlo, xhi;
    __asm__ volatile(".byte 0x0f, 0x01, 0xd0" : "=a"(xlo), "=d"(xhi) : "c"(0));  // xgetbv
    return (xlo & 0xe6u) == 0xe6u;  // XMM + YMM + opmask + ZMM_Hi256 + Hi16_ZMM
}
#endif
CSRT_GC_NO_SANITIZE __attribute__((noinline, target("avx512f"))) static void fin_scrub_zmm16_31(void) {
    // zmm16..zmm31 are volatile on both SysV x86-64 and Win64 ABIs and are not cleared by vzeroupper.
    __asm__ volatile(
        "vpxord %%zmm16, %%zmm16, %%zmm16\n"
        "vpxord %%zmm17, %%zmm17, %%zmm17\n"
        "vpxord %%zmm18, %%zmm18, %%zmm18\n"
        "vpxord %%zmm19, %%zmm19, %%zmm19\n"
        "vpxord %%zmm20, %%zmm20, %%zmm20\n"
        "vpxord %%zmm21, %%zmm21, %%zmm21\n"
        "vpxord %%zmm22, %%zmm22, %%zmm22\n"
        "vpxord %%zmm23, %%zmm23, %%zmm23\n"
        "vpxord %%zmm24, %%zmm24, %%zmm24\n"
        "vpxord %%zmm25, %%zmm25, %%zmm25\n"
        "vpxord %%zmm26, %%zmm26, %%zmm26\n"
        "vpxord %%zmm27, %%zmm27, %%zmm27\n"
        "vpxord %%zmm28, %%zmm28, %%zmm28\n"
        "vpxord %%zmm29, %%zmm29, %%zmm29\n"
        "vpxord %%zmm30, %%zmm30, %%zmm30\n"
        "vpxord %%zmm31, %%zmm31, %%zmm31\n"
        ::: "zmm16", "zmm17", "zmm18", "zmm19", "zmm20", "zmm21", "zmm22", "zmm23",
            "zmm24", "zmm25", "zmm26", "zmm27", "zmm28", "zmm29", "zmm30", "zmm31", "memory");
}
#endif
#if defined(__x86_64__)
#ifdef __AVX__
#define CSRT_ZERO_XMM(n) "vxorps %%xmm" #n ", %%xmm" #n ", %%xmm" #n "\n"
#else
#define CSRT_ZERO_XMM(n) "xorps %%xmm" #n ", %%xmm" #n "\n"
#endif
#endif
CSRT_GC_NO_SANITIZE __attribute__((noinline)) static void fin_scrub_frame(void) {
    uintptr_t buf[128];
    volatile uintptr_t* p = buf;
    // Escape `buf`'s address through an asm barrier so LLVM's SROA cannot split the array into
    // separate padded stack slots and leave unscrubbed holes across the frame (#981).
    __asm__ volatile("" : "+r"(p) :: "memory");
    for (size_t i = 0; i < 128; i++) p[i] = 0;
#if defined(__x86_64__)
#ifdef __AVX512F__
    fin_scrub_zmm16_31();
#else
    if (x86_has_avx512_state()) fin_scrub_zmm16_31();
#endif
#ifdef __AVX__
    __asm__ volatile("vzeroupper\n" ::: "memory");
#else
    // Clear upper YMM/ZMM halves (volatile on both SysV and Win64 ABIs) before legacy xorps
    // so AVX2/AVX-512 state left by memcpy/vectorized copies cannot pin finalized objects,
    // while avoiding AVX-SSE transition penalties.
    if (x86_has_avx_state()) __asm__ volatile(".byte 0xc5, 0xf8, 0x77\n" ::: "memory");
#endif
#endif
#if defined(__x86_64__) && !defined(_WIN32)
    __asm__ volatile(
        "xorl %%eax, %%eax\n"
        "xorl %%ecx, %%ecx\n"
        "xorl %%edx, %%edx\n"
        "xorl %%esi, %%esi\n"
        "xorl %%edi, %%edi\n"
        "xorl %%r8d, %%r8d\n"
        "xorl %%r9d, %%r9d\n"
        "xorl %%r10d, %%r10d\n"
        "xorl %%r11d, %%r11d\n"
        CSRT_ZERO_XMM(0)  CSRT_ZERO_XMM(1)  CSRT_ZERO_XMM(2)  CSRT_ZERO_XMM(3)
        CSRT_ZERO_XMM(4)  CSRT_ZERO_XMM(5)  CSRT_ZERO_XMM(6)  CSRT_ZERO_XMM(7)
        CSRT_ZERO_XMM(8)  CSRT_ZERO_XMM(9)  CSRT_ZERO_XMM(10) CSRT_ZERO_XMM(11)
        CSRT_ZERO_XMM(12) CSRT_ZERO_XMM(13) CSRT_ZERO_XMM(14) CSRT_ZERO_XMM(15)
        ::: "rax", "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11",
            "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "xmm6", "xmm7",
            "xmm8", "xmm9", "xmm10", "xmm11", "xmm12", "xmm13", "xmm14", "xmm15",
            "cc", "memory");
#elif defined(__x86_64__) && defined(_WIN32)
    // On Win64 ABI, rsi, rdi, and xmm6..xmm15 are callee-saved; only zero caller-saved regs.
    __asm__ volatile(
        "xorl %%eax, %%eax\n"
        "xorl %%ecx, %%ecx\n"
        "xorl %%edx, %%edx\n"
        "xorl %%r8d, %%r8d\n"
        "xorl %%r9d, %%r9d\n"
        "xorl %%r10d, %%r10d\n"
        "xorl %%r11d, %%r11d\n"
        CSRT_ZERO_XMM(0) CSRT_ZERO_XMM(1) CSRT_ZERO_XMM(2)
        CSRT_ZERO_XMM(3) CSRT_ZERO_XMM(4) CSRT_ZERO_XMM(5)
        ::: "rax", "rcx", "rdx", "r8", "r9", "r10", "r11",
            "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5",
            "cc", "memory");
#elif defined(__aarch64__)
    // Never touch x18 (platform-reserved on macOS/Windows) or v8..v15 (lower 64 bits callee-saved).
    __asm__ volatile(
        "mov x0, #0\n"  "mov x1, #0\n"  "mov x2, #0\n"  "mov x3, #0\n"
        "mov x4, #0\n"  "mov x5, #0\n"  "mov x6, #0\n"  "mov x7, #0\n"
        "mov x8, #0\n"  "mov x9, #0\n"  "mov x10, #0\n" "mov x11, #0\n"
        "mov x12, #0\n" "mov x13, #0\n" "mov x14, #0\n" "mov x15, #0\n"
        "mov x16, #0\n" "mov x17, #0\n"
        "movi v0.16b, #0\n"  "movi v1.16b, #0\n"  "movi v2.16b, #0\n"  "movi v3.16b, #0\n"
        "movi v4.16b, #0\n"  "movi v5.16b, #0\n"  "movi v6.16b, #0\n"  "movi v7.16b, #0\n"
        "movi v16.16b, #0\n" "movi v17.16b, #0\n" "movi v18.16b, #0\n" "movi v19.16b, #0\n"
        "movi v20.16b, #0\n" "movi v21.16b, #0\n" "movi v22.16b, #0\n" "movi v23.16b, #0\n"
        "movi v24.16b, #0\n" "movi v25.16b, #0\n" "movi v26.16b, #0\n" "movi v27.16b, #0\n"
        "movi v28.16b, #0\n" "movi v29.16b, #0\n" "movi v30.16b, #0\n" "movi v31.16b, #0\n"
        ::: "x0", "x1", "x2", "x3", "x4", "x5", "x6", "x7",
            "x8", "x9", "x10", "x11", "x12", "x13", "x14", "x15", "x16", "x17",
            "v0", "v1", "v2", "v3", "v4", "v5", "v6", "v7",
            "v16", "v17", "v18", "v19", "v20", "v21", "v22", "v23",
            "v24", "v25", "v26", "v27", "v28", "v29", "v30", "v31", "memory");
#endif
}
#ifdef CSRT_ZERO_XMM
#undef CSRT_ZERO_XMM
#endif

static void finalizer_loop(void) {
    gc_lock();
#ifndef __wasi__
    fin.self = pthread_self();
    fin.has_self = true;
#endif
#if CSRT_HAS_RUNTIME_EVENTS
    uint32_t finalized = 0;  // in this pass: GCFinalizersBegin_V1 before its first finalizer, GCFinalizersEnd_V1 (with the count) once the queue is empty
    bool in_pass = false;
#endif
    // Scrub on initial entry too: on Linux x86-64, clone(2) inherits the creator's caller-saved/SIMD
    // registers (potentially holding the first finalizable object pointer), so SIG_SUSPEND would
    // otherwise spill it into rt_sigframe xstate and pin the object alive during the first sleep.
    bool ran = true;
    for (;;) {
        while (!fin.q_len) {
#if CSRT_HAS_RUNTIME_EVENTS
            if (in_pass) {
                in_pass = false;
                if (CSRT_EVENTS_ON(CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL)) {
                    gc_unlock();
                    CsrtEvPayload p = { .length = 0 };
                    csrt_ev_u32(&p, finalized);
                    csrt_ev_u16(&p, 0);
                    csrt_ev_write(CSRT_EV_GC_FINALIZERS_END, CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
                    gc_lock();
                    continue;  // (the queue may have grown meanwhile)
                }
            }
#endif
            if (ran) { ran = false; fin_scrub_frame(); }
            pthread_cond_broadcast(&fin.idle);
            pthread_cond_wait(&fin.work, &g_lock);
        }
#if CSRT_HAS_RUNTIME_EVENTS
        if (!in_pass) {
            in_pass = true;
            finalized = 0;
            if (CSRT_EVENTS_ON(CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL)) {
                fin.running = 1;  // (WaitForPendingFinalizers must not see an empty queue and an idle thread meanwhile)
                gc_unlock();
                CsrtEvPayload p = { .length = 0 };
                csrt_ev_u16(&p, 0);
                csrt_ev_write(CSRT_EV_GC_FINALIZERS_BEGIN, CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
                gc_lock();
            }
        }
#endif
        if (fin_run_one()) {
            ran = true;
#if CSRT_HAS_RUNTIME_EVENTS
            finalized++;
#endif
        }
    }
}

/// GC.WaitForPendingFinalizers: returns once every object queued so far has been finalized.
void csrt_gc_wait_for_pending_finalizers(void) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE) || !fin_active) return;
    gc_lock();
#ifndef __wasi__
    while (fin.thread == -1) pthread_cond_wait(&fin.idle, &g_lock);
#endif
    if (fin.thread == 1) {
        // .NET (FinalizerThread::FinalizerThreadWait): a finalizer that waits for pending finalizers returns at
        // once; waiting for the thread it runs on to go idle would never end.
#ifndef __wasi__
        if (fin.has_self && pthread_equal(fin.self, pthread_self())) { gc_unlock(); return; }
#endif
        while (fin.q_len || fin.running) pthread_cond_wait(&fin.idle, &g_lock);
        gc_unlock();
        return;
    }
    // No finalizer thread: run them here.
    bool ran = false;
    while (fin_run_one()) ran = true;
    if (ran) fin_scrub_frame();
    gc_unlock();
}

/// The allocation budget follows what collecting costs. Single-threaded programs step between twice the
/// live heap (at least min_trigger) and the live heap (at least min_trigger / 2) using a 2 %–4 % overhead
/// band so batch workloads keep their working set compact. Multi-threaded programs (servers) keep
/// budget_floor at least min_trigger, target a 0.2 %–0.5 % pause-overhead band, and allow budget_floor
/// to grow up to 2x min_trigger (unless CSRT_GC_TRIGGER_MB pinned it) while csrt_gc_idle_trim decays
/// burst budgets back to min_trigger when allocation goes quiet; growth_pct stays capped at 200 % so
/// larger live sets scale proportionally and low-allocation servers still shrink to their live size.
#if CSRT_HAS_CONCURRENT
CSRT_MINSIZE static void adapt_budget_work(struct timespec start, struct timespec end, double work) {
#else
CSRT_MINSIZE static void adapt_budget(struct timespec start, struct timespec end) {
#endif
    double now = (double)end.tv_sec + (double)end.tv_nsec / 1e9;
    double pause = now - ((double)start.tv_sec + (double)start.tv_nsec / 1e9);
    double since = now - g.last_gc_end;
    bool first = g.last_gc_end == 0;
    g.last_gc_end = now;
    if (first || since <= pause) return;
    g.last_gc_percent = (int32_t)((pause / since) * 100);
#if CSRT_HAS_CONCURRENT
    double overhead = (work > pause ? work : pause) / since;
#else
    double overhead = pause / since;
#endif
    size_t step = g.min_trigger / 8;
#ifdef __wasi__
    bool mt = false;
#else
    bool mt = s_multithreaded;
#endif
    size_t floor_min = mt ? g.min_trigger : g.min_trigger / 2;
    double low = mt ? 0.002 : 0.02;
    double high = mt ? 0.005 : 0.04;
#if CSRT_HAS_CONCURRENT
    // Concurrent cycles retain floating black garbage allocated during the cycle on top of the budget,
    // so cap the adaptive floor at 1.5x min_trigger (48 MiB) instead of 2x (64 MiB) to bound peak RSS.
    size_t floor_max = mt && !g.trigger_pinned && g.collections >= 4 ? (3 * g.min_trigger) / 2 : g.min_trigger;
#else
    size_t floor_max = mt && !g.trigger_pinned && g.collections >= 4 ? 2 * g.min_trigger : g.min_trigger;
#endif
    if (overhead < low) {
        if (g.growth_pct > 100) g.growth_pct -= 25;
        g.budget_floor = g.budget_floor > floor_min && g.budget_floor - floor_min > step ? g.budget_floor - step : floor_min;
    } else if (overhead > high) {
        g.growth_pct = g.growth_pct + 50 < 200 ? g.growth_pct + 50 : 200;
        size_t grow = 2 * step;
        g.budget_floor = g.budget_floor < floor_max && floor_max - g.budget_floor > grow ? g.budget_floor + grow : floor_max;
    }
}
#if CSRT_HAS_CONCURRENT
static void adapt_budget(struct timespec start, struct timespec end) { adapt_budget_work(start, end, 0.0); }
#endif
#if CSRT_HAS_NURSERY
/// Adapts g.nursery_trigger between nursery_trigger_min (16 MiB) and 2x nursery_trigger_min (32 MiB)
/// during allocation bursts so heavy server traffic avoids excessive minor-GC frequency while keeping
/// individual minor pauses short and decaying back to nursery_trigger_min on idle trim.
static void adapt_nursery(struct timespec start, struct timespec end) {
    double now = (double)end.tv_sec + (double)end.tv_nsec / 1e9;
    double pause = now - ((double)start.tv_sec + (double)start.tv_nsec / 1e9);
    double since = now - g.last_minor_end;
    bool first = g.last_minor_end == 0;
    g.last_minor_end = now;
    if (first || since <= pause) return;
    g.last_gc_percent = (int32_t)((pause / since) * 100);
    if (g.nursery_trigger_pinned) return;
    double overhead = pause / since;
#ifdef __wasi__
    bool mt = false;
#else
    bool mt = s_multithreaded;
#endif
    double low = mt ? 0.002 : 0.015;
    double high = mt ? 0.005 : 0.03;
    size_t max_trigger = 2 * g.nursery_trigger_min;
    size_t grow_step = g.nursery_trigger_min / 4;
    size_t shrink_step = g.nursery_trigger_min / 8;
    if (overhead > high) {
        g.nursery_trigger = g.nursery_trigger < max_trigger && max_trigger - g.nursery_trigger > grow_step
            ? g.nursery_trigger + grow_step : max_trigger;
    } else if (overhead < low) {
        g.nursery_trigger = g.nursery_trigger > g.nursery_trigger_min && g.nursery_trigger - g.nursery_trigger_min > shrink_step
            ? g.nursery_trigger - shrink_step : g.nursery_trigger_min;
    }
}
#endif

/// Empty chunks beyond what the next allocation budget can fill give their pages back to the OS, so the
/// process shrinks after a burst: a server's heap peaks under its warm-up's connections and, without
/// this, its RSS never came down again (TechEmpower JSON: 52 MiB at every later load level, against
/// NativeAOT's 30-44). In a steady state the empty chunks a sweep finds are about the budget, so none
/// are released and none fault in again (release_chunk; claim_word skips clearing a released chunk where
/// its pages come back zeroed).
CSRT_MINSIZE static void release_surplus_chunks(void) {
#if !defined(__wasi__)
    size_t keep_trigger = g.trigger > g.prev_trigger ? g.trigger : g.prev_trigger;
    size_t budget = keep_trigger + 4 * CHUNK_SIZE, kept_bytes = 0;
    Chunk** link = &g.empty;
    while (*link) {
        Chunk* c = *link;
        size_t cap = c->slots ? (size_t)c->slots * k_size_classes[c->size_class] : CHUNK_SIZE - CHUNK_HEADER;
        if (kept_bytes < budget) {
            kept_bytes += cap;
            link = &c->next_free;
            continue;
        }
        if (c->empty_age < 2) {
            link = &c->next_free;
            continue;
        }
        if (!release_chunk(c)) return;
        *link = c->next_free;
        c->next_free = g.empty_released;
        g.empty_released = c;
    }
#endif
}

#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
CSRT_GC_NO_SANITIZE CSRT_MINSIZE static bool range_has_ptr(const void* from, const void* to, uintptr_t lo, uintptr_t hi) {
    uintptr_t p = ((uintptr_t)from + sizeof(void*) - 1) & ~(uintptr_t)(sizeof(void*) - 1);
    for (const uintptr_t* cur = (const uintptr_t*)p; (const void*)(cur + 1) <= to; cur++) {
        uintptr_t w = *cur;
        if (w >= lo && w < hi) return true;
    }
    return false;
}

/// Runs while the world is stopped: collects retired chunk_set tables that no stopped thread's
/// stack or registers reference, so the caller can free them safely after resume_world().
CSRT_GC_NO_SANITIZE CSRT_MINSIZE static void retired_chunk_sets_collect(uintptr_t** out, size_t* out_count) {
    *out_count = 0;
    if (__builtin_expect(g.retired_chunk_set_count == 0, 1)) return;
    size_t keep = 0;
    for (size_t i = 0; i < g.retired_chunk_set_count; i++) {
        uintptr_t lo = (uintptr_t)g.retired_chunk_sets[i].raw;
        uintptr_t hi = lo + g.retired_chunk_sets[i].bytes;
        bool pinned = false;
        for (csrt_GcThread* t = g.threads; t && !pinned; t = t->next) {
            if (t->state != THREAD_RUNNING || t == tl_self) continue;
#ifdef _WIN32
            if (t->context && range_has_ptr(t->context, (const CONTEXT*)t->context + 1, lo, hi)) pinned = true;
#endif
            if (!pinned && t->stack_top && t->stack_bottom && range_has_ptr(t->stack_top, t->stack_bottom, lo, hi)) pinned = true;
        }
        if (pinned) g.retired_chunk_sets[keep++] = g.retired_chunk_sets[i];
        else out[(*out_count)++] = g.retired_chunk_sets[i].raw;
    }
    g.retired_chunk_set_count = keep;
}
#endif

#if CSRT_HAS_CONCURRENT
// ---------------------------------------------------------------------------------------------
// Concurrent marking (docs/adr/0020-concurrent-marking.md)
// ---------------------------------------------------------------------------------------------
// A cycle: the allocating thread that reaches the trigger stops the world for the initial mark
// (roots, the threads' allocation words made black, the large-object table sorted and snapshotted),
// sets csrt_gc_marking and wakes the marker thread. The marker drains the mark stack while the
// mutators run; their barrier logs what they store into the heap (values, and ranges for copies)
// into per-thread buffers, which the marker takes as they fill. Objects allocated during the cycle
// are black. When the marker runs dry it stops the world for the remark: the threads' partial
// buffers, the roots again, every live coroutine frame (LLVM's coroutine lowering writes frames
// without barriers), the ephemerons and weak handles, then the sweep. A mutator that allocates
// another full budget before the cycle ends waits for it.
#define LOG_ENTRIES 512
#define LOG_RANGE_TAG ((uintptr_t)1)  // an entry with the low bit set is a range start; the next is its length
#define LOG_FRAME_TAG ((uintptr_t)2)  // else bit 1: a coroutine frame (or its task) to rescan whole
#define RUNNING_FRAMES 64

typedef struct LogBuffer { struct LogBuffer* next; size_t count; size_t scanned; uintptr_t entries[LOG_ENTRIES]; } LogBuffer;
// A thread's log, and the coroutine frames it is running: resumed (csrt_coro_resume) or being created
// (an async method's or iterator's first run), not yet suspended. LLVM's coroutine lowering writes
// frames without barriers, so a frame is logged when it suspends, and the remark rescans the frames
// still running then. Starts inline for <= RUNNING_FRAMES nested frames and grows dynamically on
// deeper nesting (falling back to rescan_frames() only on OOM).
typedef struct ThreadLog {
    struct ThreadLog* next;
    LogBuffer* current;
    void** running;
    uint32_t depth;
    uint32_t running_cap;
    bool overflow;
    void* inline_running[RUNNING_FRAMES];
} ThreadLog;

#define CM_SPARE_MAX 32
#define CM_PAUSE_CAP 4096
static pthread_mutex_t cm_lock = PTHREAD_MUTEX_INITIALIZER;  // the lists below
static pthread_cond_t cm_start = PTHREAD_COND_INITIALIZER;   // a cycle began (the marker waits)
static pthread_cond_t cm_done = PTHREAD_COND_INITIALIZER;    // a cycle ended (waits on g.lock)
static LogBuffer* cm_full;        // filled buffers for the marker
static LogBuffer* cm_spare;       // empty buffers to reuse (no malloc while the world is stopped)
static size_t cm_spare_count;     // number of buffers currently on cm_spare
static ThreadLog* cm_logs;        // live threads' logs (unlinked and freed on thread detach)
static bool cm_overflow;          // an exited thread hit running-frame overflow during this cycle
static bool cm_presorting;        // marker thread is currently sorting cm_presort outside g.lock
static CSRT_TLS ThreadLog* tl_log;
static bool cm_marker_started;
static uint64_t cm_cycles;
static double cm_pause_max_ms, cm_pause_total_ms;
// The longest remark's phases (CSRT_GC_STATS=1): buffers, roots, frames, drain, weak+sweep; and the longest initial mark.
static double cm_phase_ms[5], cm_initial_max_ms, cm_remark_max_ms;
static double* cm_pauses;         // lazily allocated when g.stats is enabled (avoids 32 KiB static .bss)
static size_t cm_pause_count;
static void* cm_old_tables[64];   // large-object tables replaced during the cycle (the marker may read them)
static size_t cm_old_count;
static struct timespec cm_cycle_start;  // initial mark start (used by adapt_budget_work for total cycle overhead)
static uint32_t cm_waiters;             // mutators blocked waiting for the active cycle to finish

static void defer_free(void* table) {
    if (cm_old_count < sizeof cm_old_tables / sizeof cm_old_tables[0]) cm_old_tables[cm_old_count++] = table;
    // More than 64 doublings of the table in one cycle cannot happen (2^64 entries); keep it anyway.
}

static LogBuffer* log_buffer_new(void) {
    LogBuffer* b = NULL;
    pthread_mutex_lock(&cm_lock);
    if (cm_spare) { b = cm_spare; cm_spare = b->next; cm_spare_count--; }
    pthread_mutex_unlock(&cm_lock);
    if (!b) {
        b = malloc(sizeof *b);
        if (!b) { fputs("csrt: out of memory (gc metadata)\n", stderr); abort(); }
    }
    b->next = NULL;
    b->count = 0;
    b->scanned = 0;
    return b;
}

/// Frees excess spare log buffers above CM_SPARE_MAX outside cm_lock.
CSRT_MINSIZE static void cm_spare_trim(void) {
    LogBuffer* excess = NULL;
    pthread_mutex_lock(&cm_lock);
    while (cm_spare_count > CM_SPARE_MAX && cm_spare) {
        LogBuffer* b = cm_spare;
        cm_spare = b->next;
        cm_spare_count--;
        b->next = excess;
        excess = b;
    }
    pthread_mutex_unlock(&cm_lock);
    while (excess) {
        LogBuffer* next = excess->next;
        free(excess);
        excess = next;
    }
}

/// Unlinks the detaching thread's ThreadLog under g.lock -> cm_lock, handing any unscanned
/// barrier entries to the active cycle and returning heap memory to free outside all locks.
CSRT_MINSIZE static void* thread_log_detach_locked(csrt_GcThread* t, bool clear_tl, void** out_buf, void*** out_running) {
    *out_buf = NULL;
    *out_running = NULL;
#ifdef __ANDROID__
    ThreadLog* tl = clear_tl ? tl_log : (ThreadLog*)t->log;
#else
    (void)t; (void)clear_tl;
    ThreadLog* tl = tl_log;
#endif
    if (!tl) return NULL;
    pthread_mutex_lock(&cm_lock);
    for (ThreadLog** p = &cm_logs; *p; p = &(*p)->next)
        if (*p == tl) { *p = tl->next; break; }
    if (tl->overflow) cm_overflow = true;
    LogBuffer* b = tl->current;
    if (b) {
        size_t count = __atomic_load_n(&b->count, __ATOMIC_ACQUIRE);
        if (b->scanned < count && __atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) {
            b->next = cm_full;
            cm_full = b;
        } else if (cm_spare_count < CM_SPARE_MAX) {
            b->count = 0;
            b->scanned = 0;
            b->next = cm_spare;
            cm_spare = b;
            cm_spare_count++;
        } else {
            *out_buf = b;
        }
    }
    if (tl->running != tl->inline_running) *out_running = tl->running;
#ifdef __ANDROID__
    t->log = NULL;
    if (clear_tl) tl_log = NULL;
#else
    tl_log = NULL;
#endif
    pthread_mutex_unlock(&cm_lock);
    return tl;
}

static ThreadLog* thread_log(void) {
    ThreadLog* t = tl_log;
    if (t) return t;
    t = malloc(sizeof *t);
    if (!t) { fputs("csrt: out of memory (gc metadata)\n", stderr); abort(); }
    t->current = log_buffer_new();
    t->running = t->inline_running;
    t->depth = 0;
    t->running_cap = RUNNING_FRAMES;
    t->overflow = false;
    pthread_mutex_lock(&cm_lock);
    t->next = cm_logs;
    cm_logs = t;
    pthread_mutex_unlock(&cm_lock);
    tl_log = t;
#ifdef __ANDROID__
    if (tl_self) tl_self->log = t;
#endif
    return t;
}

/// Hands a full buffer to the marker and starts a new one. The entries were all logged before stores
/// that came before this call in program order, so the marker reads finished stores.
static void log_flush(ThreadLog* t) {
    LogBuffer* full = t->current;
    LogBuffer* fresh = log_buffer_new();
    pthread_mutex_lock(&cm_lock);
    t->current = fresh;
    full->next = cm_full;
    cm_full = full;
    pthread_mutex_unlock(&cm_lock);
}

__attribute__((noinline, cold)) CSRT_PRESERVE_MOST void csrt_gc_log(void* value) {
    if (!value) return;
    ThreadLog* t = thread_log();
    if (t->current->count >= LOG_ENTRIES) log_flush(t);
    LogBuffer* b = t->current;
    size_t c = b->count;
    b->entries[c] = (uintptr_t)value & ~(LOG_RANGE_TAG | LOG_FRAME_TAG);
    __atomic_store_n(&b->count, c + 1, __ATOMIC_RELEASE);
}

static bool range_may_be_managed(uintptr_t p) {
#if CSRT_HAS_ARENA
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
    if (p - g.arena_base < used) return true;
#endif
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    return p >= hmin && p < hmax;
}

__attribute__((noinline, cold)) CSRT_PRESERVE_MOST void csrt_gc_log_range(void* start, size_t bytes) {
    if (!start || !bytes || !range_may_be_managed((uintptr_t)start)) return;
    ThreadLog* t = thread_log();
    if (t->current->count + 2 > LOG_ENTRIES) log_flush(t);
    LogBuffer* b = t->current;
    size_t c = b->count;
    b->entries[c] = (uintptr_t)start | LOG_RANGE_TAG;
    b->entries[c + 1] = (uintptr_t)bytes;
    __atomic_store_n(&b->count, c + 2, __ATOMIC_RELEASE);
}

// Large objects allocated during a cycle (g.large[cm_large_count, g.large_count)) are born black and are
// not in cm_large, the table the marker searches. They are never traced themselves, so what the mutators
// store into them without a per-reference barrier (bulk copies logged as ranges, coroutine frames logged
// whole) must still be scanned, or a white object reachable only from them is freed while referenced.
// The marker can't read g.large outside the pause (mutators append to and regrow it under g.lock), so a
// miss during concurrent marking is deferred (mmap'd: the marker must not take the allocator's lock),
// and the remark resolves it against a sorted copy of those objects, taken with the world stopped.
typedef struct { uintptr_t start; size_t bytes; } CmDeferredScan;  // bytes == 0: the whole object
static CmDeferredScan* cm_deferred;
static size_t cm_deferred_count, cm_deferred_capacity;
static LargeObject* cm_tail;          // at the remark: the large objects allocated during the cycle, sorted
static size_t cm_tail_count, cm_tail_capacity;
static bool cm_remarking;             // the marker runs the remark (world stopped, g.lock held)

CSRT_GC_NO_SANITIZE static void scan_tail_object(uintptr_t p, size_t bytes) {
    size_t lo = 0, hi = cm_tail_count;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        const LargeObject* obj = &cm_tail[mid];
        uintptr_t obj_start = (uintptr_t)obj->start;
        uintptr_t obj_end = obj_start + obj->size;
        if (p < obj_start) hi = mid;
        else if (p >= obj_end) lo = mid + 1;
        else {
            if (!bytes) scan_range(obj->start + sizeof(void*), obj->start + obj->size);
            else {
                size_t len = bytes < obj_end - p ? bytes : obj_end - p;
                scan_range((const uint8_t*)p, (const uint8_t*)p + len);
            }
            return;
        }
    }
}

/// `p` is in no chunk and in no large object of cm_large: it may be in one allocated during the cycle.
CSRT_GC_NO_SANITIZE __attribute__((noinline, cold)) static void large_tail_miss(uintptr_t p, size_t bytes) {
    if (cm_remarking) { scan_tail_object(p, bytes); return; }
    if (cm_deferred_count == cm_deferred_capacity) {
        size_t capacity = cm_deferred_capacity ? cm_deferred_capacity * 2 : 512;
        cm_deferred = mmap_grow(cm_deferred, cm_deferred_capacity * sizeof *cm_deferred, capacity * sizeof *cm_deferred);
        cm_deferred_capacity = capacity;
    }
    cm_deferred[cm_deferred_count++] = (CmDeferredScan){ p, bytes };
}

/// At the remark, world stopped: sorts the large objects allocated during the cycle and scans what the
/// concurrent phase deferred into them. Later misses (the remark's own log entries, running frames)
/// resolve against the same copy while cm_remarking holds.
CSRT_GC_NO_SANITIZE static void remark_large_tail_begin(void) {
    cm_tail_count = g.large_count > cm_large_count ? g.large_count - cm_large_count : 0;
    if (cm_tail_count) {
        if (cm_tail_capacity < cm_tail_count) {
            size_t capacity = cm_tail_capacity ? cm_tail_capacity : 256;
            while (capacity < cm_tail_count) capacity *= 2;
            cm_tail = mmap_grow(cm_tail, cm_tail_capacity * sizeof *cm_tail, capacity * sizeof *cm_tail);
            cm_tail_capacity = capacity;
        }
        memcpy(cm_tail, g.large + cm_large_count, cm_tail_count * sizeof *cm_tail);
        sort_large(cm_tail, cm_tail_count);
    }
    cm_remarking = true;
    for (size_t i = 0; i < cm_deferred_count; i++) scan_tail_object(cm_deferred[i].start, cm_deferred[i].bytes);
    cm_deferred_count = 0;
}

static void remark_large_tail_end(void) {
    cm_remarking = false;
    cm_tail_count = 0;
    cm_deferred_count = 0;
}

/// Scans the heap object `p` points into, whole (a coroutine frame, or the task holding one), if it is
/// allocated; unmarked ones are scanned too (harmless: marking them later scans them again).
CSRT_GC_NO_SANITIZE static void scan_object_at(uintptr_t p) {
#if CSRT_HAS_ARENA
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
    if (p - g.arena_base < used) {
        uintptr_t base = p & ~(CHUNK_SIZE - 1);
        Chunk* c = (Chunk*)base;
        size_t offset = p - base;
        uint32_t obj_size = __atomic_load_n(&c->object_size, __ATOMIC_ACQUIRE);
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        if (!((__atomic_load_n(&c->allocated[index >> 6], __ATOMIC_ACQUIRE) >> (index & 63)) & 1)) return;
        const uint8_t* start = (const uint8_t*)base + CHUNK_HEADER + index * obj_size;
        scan_range(start + sizeof(void*), start + obj_size);
        return;
    }
#endif
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    if (p < hmin || p >= hmax) return;
    uintptr_t base = p & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_ARENA
    if (__builtin_expect(__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE), 0) && chunk_set_contains_unlocked(base)) {
#else
    if (chunk_set_contains_unlocked(base)) {
#endif
        Chunk* c = (Chunk*)base;
        size_t offset = p - base;
        uint32_t obj_size = __atomic_load_n(&c->object_size, __ATOMIC_ACQUIRE);
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        if (!((__atomic_load_n(&c->allocated[index >> 6], __ATOMIC_ACQUIRE) >> (index & 63)) & 1)) return;
        const uint8_t* start = (const uint8_t*)base + CHUNK_HEADER + index * obj_size;
        scan_range(start + sizeof(void*), start + obj_size);
        return;
    }
    size_t lo = 0, hi = cm_large_count;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &cm_large[mid];
        if (p < (uintptr_t)obj->start) hi = mid;
        else if (p >= (uintptr_t)obj->start + obj->size) lo = mid + 1;
        else { scan_range(obj->start + sizeof(void*), obj->start + obj->size); return; }
    }
    large_tail_miss(p, 0);
}

/// Scans a logged range only if `p` lies inside an allocated managed object, clamping `bytes` to
/// the object's end so stack/native memory is never dereferenced by the asynchronous marker.
CSRT_GC_NO_SANITIZE static void scan_logged_range(uintptr_t p, size_t bytes) {
    if (!bytes) return;
#if CSRT_HAS_ARENA
    uintptr_t used = __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE);
    if (p - g.arena_base < used) {
        uintptr_t base = p & ~(CHUNK_SIZE - 1);
        Chunk* c = (Chunk*)base;
        size_t offset = p - base;
        uint32_t obj_size = __atomic_load_n(&c->object_size, __ATOMIC_ACQUIRE);
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        if (!((__atomic_load_n(&c->allocated[index >> 6], __ATOMIC_ACQUIRE) >> (index & 63)) & 1)) return;
        uintptr_t obj_end = base + CHUNK_HEADER + (index + 1) * (size_t)obj_size;
        if (p >= obj_end) return;
        size_t len = bytes < obj_end - p ? bytes : obj_end - p;
        scan_range((const uint8_t*)p, (const uint8_t*)p + len);
        return;
    }
#endif
    uintptr_t hmin = __atomic_load_n(&g.heap_min, __ATOMIC_ACQUIRE);
    uintptr_t hmax = __atomic_load_n(&g.heap_max, __ATOMIC_ACQUIRE);
    if (p < hmin || p >= hmax) return;
    uintptr_t base = p & ~(CHUNK_SIZE - 1);
#if CSRT_HAS_ARENA
    if (__builtin_expect(__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE), 0) && chunk_set_contains_unlocked(base)) {
#else
    if (chunk_set_contains_unlocked(base)) {
#endif
        Chunk* c = (Chunk*)base;
        size_t offset = p - base;
        uint32_t obj_size = __atomic_load_n(&c->object_size, __ATOMIC_ACQUIRE);
        if (obj_size == 0 || offset < CHUNK_HEADER) return;
        size_t index = slot_of(c, offset - CHUNK_HEADER);
        if (index >= c->slots) return;
        if (!((__atomic_load_n(&c->allocated[index >> 6], __ATOMIC_ACQUIRE) >> (index & 63)) & 1)) return;
        uintptr_t obj_end = base + CHUNK_HEADER + (index + 1) * (size_t)obj_size;
        if (p >= obj_end) return;
        size_t len = bytes < obj_end - p ? bytes : obj_end - p;
        scan_range((const uint8_t*)p, (const uint8_t*)p + len);
        return;
    }
    size_t lo = 0, hi = cm_large_count;
    while (lo < hi) {
        size_t mid = (lo + hi) / 2;
        LargeObject* obj = &cm_large[mid];
        uintptr_t obj_start = (uintptr_t)obj->start;
        uintptr_t obj_end = obj_start + obj->size;
        if (p < obj_start) hi = mid;
        else if (p >= obj_end) lo = mid + 1;
        else {
            size_t len = bytes < obj_end - p ? bytes : obj_end - p;
            scan_range((const uint8_t*)p, (const uint8_t*)p + len);
            return;
        }
    }
    large_tail_miss(p, bytes);
}

CSRT_GC_NO_SANITIZE static void log_process(const LogBuffer* b, size_t from, size_t count) {
    for (size_t i = from; i < count; i++) {
        uintptr_t e = b->entries[i];
        if (e & LOG_RANGE_TAG) {
            uintptr_t start = e & ~LOG_RANGE_TAG;
            size_t bytes = i + 1 < count ? (size_t)b->entries[++i] : 0;
            scan_logged_range(start, bytes);
        } else if (e & LOG_FRAME_TAG) {
            uintptr_t frame = e & ~LOG_FRAME_TAG;
            mark_candidate(frame);
            scan_object_at(frame);
        } else mark_candidate(e);
    }
}

/// Grows `t->running` so arbitrarily deep coroutine nesting stays tracked exactly without dropping
/// frames. Allocates/frees outside `cm_lock` and swaps `t->running` under `cm_lock` so STW remark
/// (which holds `cm_lock`) always observes a consistent array.
__attribute__((noinline, cold)) static bool running_grow(ThreadLog* t) {
    if (t->running_cap > UINT32_MAX / 2) return false;
    uint32_t cap = t->running_cap * 2;
    void** grown = malloc((size_t)cap * sizeof(void*));
    if (!grown) return false;
    memcpy(grown, t->running, (size_t)t->depth * sizeof(void*));
    pthread_mutex_lock(&cm_lock);
    void** old = t->running;
    t->running = grown;
    t->running_cap = cap;
    pthread_mutex_unlock(&cm_lock);
    if (old != t->inline_running) free(old);
    return true;
}

/// A coroutine frame starts running on this thread: csrt_coro_resume, or its creation (csrt_coro_alloc*).
CSRT_PRESERVE_MOST void csrt_gc_frame_enter(void* frame) {
    ThreadLog* t = thread_log();
    if (t->depth >= t->running_cap && !running_grow(t)) {
        t->overflow = true;
        return;
    }
    t->running[t->depth] = frame;
    __atomic_store_n(&t->depth, t->depth + 1, __ATOMIC_RELEASE);
}

/// ...and suspends, or finishes: logged for the marker while a cycle runs (it was written without
/// barriers). Frames above it that never exited (an exception unwound through them) are popped too; a
/// frame not on the stack (a first run whose frame LLVM put on the caller's stack) pops nothing.
CSRT_PRESERVE_MOST void csrt_gc_frame_exit(void* frame) {
    ThreadLog* t = tl_log;
    if (!t) return;
    // A frame created by csrt_coro_alloc* is entered with its object and exited with what its first
    // run returns: the task (the same object) or the frame (16 bytes into it).
    uint32_t old_depth = t->depth;
    uint32_t new_depth = old_depth;
    for (uint32_t i = old_depth; i > 0; i--)
        if ((uintptr_t)frame - (uintptr_t)t->running[i - 1] < 64) {
            new_depth = i - 1;
            break;
        }
    // Log the exited frame and any exception-unwound frames popped above it, publishing b->count
    // with RELEASE before popping t->depth so a STW remark sees every popped frame in one place.
    if (__atomic_load_n(&csrt_gc_marking, __ATOMIC_ACQUIRE)) {
        if (frame) {
            if (t->current->count >= LOG_ENTRIES) log_flush(t);
            LogBuffer* b = t->current;
            size_t c = b->count;
            b->entries[c] = ((uintptr_t)frame & ~(LOG_RANGE_TAG | LOG_FRAME_TAG)) | LOG_FRAME_TAG;
            __atomic_store_n(&b->count, c + 1, __ATOMIC_RELEASE);
        }
        for (uint32_t k = new_depth + 1; k < old_depth; k++) {
            void* unwound = t->running[k];
            if (!unwound) continue;
            if (t->current->count >= LOG_ENTRIES) log_flush(t);
            LogBuffer* b = t->current;
            size_t c = b->count;
            b->entries[c] = ((uintptr_t)unwound & ~(LOG_RANGE_TAG | LOG_FRAME_TAG)) | LOG_FRAME_TAG;
            __atomic_store_n(&b->count, c + 1, __ATOMIC_RELEASE);
        }
    }
    __atomic_store_n(&t->depth, new_depth, __ATOMIC_RELEASE);
}

/// The marker's side of the full buffers: drains one snapshot of all currently queued full buffers
/// and returns the batch to cm_spare. Bounded to a finite snapshot so sustained mutation cannot turn
/// pre-cleaning into an unbounded loop.
static bool drain_full_snapshot(void) {
    pthread_mutex_lock(&cm_lock);
    LogBuffer* batch = cm_full;
    cm_full = NULL;
    pthread_mutex_unlock(&cm_lock);
    if (!batch) return false;
    LogBuffer* tail = batch;
    size_t n = 0;
    for (LogBuffer* b = batch; b; b = b->next) {
        if (b->scanned < b->count) log_process(b, b->scanned, b->count);
        b->count = 0;
        b->scanned = 0;
        tail = b;
        n++;
    }
    pthread_mutex_lock(&cm_lock);
    tail->next = cm_spare;
    cm_spare = batch;
    cm_spare_count += n;
    bool trim = cm_spare_count > CM_SPARE_MAX;
    pthread_mutex_unlock(&cm_lock);
    if (trim) cm_spare_trim();
    return true;
}

/// Every live coroutine frame (and task: an async method's frame is inside its task), from the
/// remembered chunks and large objects. Unmarked ones are not live yet; marking them later scans them.
CSRT_GC_NO_SANITIZE static void rescan_frames(void) {
    for (Chunk* c = g.chunks; c; c = c->next) {
        if (!c->remembered || c->object_size == 0) continue;
        size_t words = (c->slots + 63) / 64;
        for (size_t w = 0; w < words; w++)
            for (uint64_t bits = c->allocated[w] & c->marked[w]; bits; bits &= bits - 1) {
                const uint8_t* start = (const uint8_t*)c + CHUNK_HEADER + (w * 64 + (size_t)__builtin_ctzll(bits)) * c->object_size;
                if (csrt_gc_remembered_object(start)) scan_range(start + sizeof(void*), start + c->object_size);
            }
    }
    if (!g.large_remembered) return;
    for (size_t i = 0; i < cm_large_count; i++) {
        LargeObject* obj = &cm_large[i];
        if (obj->marked && csrt_gc_remembered_object(obj->start)) scan_range(obj->start + sizeof(void*), obj->start + obj->size);
    }
    for (size_t i = cm_large_count; i < g.large_count; i++) {
        LargeObject* obj = &g.large[i];
        if (obj->marked && csrt_gc_remembered_object(obj->start)) scan_range(obj->start + sizeof(void*), obj->start + obj->size);
    }
}

static double elapsed_ms(struct timespec a, struct timespec b) {
    return (double)(b.tv_sec - a.tv_sec) * 1e3 + (double)(b.tv_nsec - a.tv_nsec) / 1e6;
}

static void note_pause(struct timespec a, struct timespec b) {
    double ms = elapsed_ms(a, b);
    if (g.stats) {
        if (!cm_pauses) cm_pauses = malloc(CM_PAUSE_CAP * sizeof *cm_pauses);
        if (cm_pauses && cm_pause_count < CM_PAUSE_CAP) cm_pauses[cm_pause_count++] = ms;
    }
    cm_pause_total_ms += ms;
    if (ms > cm_pause_max_ms) cm_pause_max_ms = ms;
    g.total_gc_seconds += ms / 1e3;
}

static void* marker_main(void* arg);
extern int32_t csrt_processor_count(void);
void csrt_os_thread_name(const char* name);

/// Whether a collection runs concurrently: a heap worth it, threads, and no stress mode.
static bool concurrent_wanted(void) {
    // CSRT_GC_CONCURRENT=0 turns cycles off; CSRT_GC_CONCURRENT_MIN_MB (default 8) is the live heap
    // below which collections stay stop-the-world (tests set 0 to run cycles on small heaps).
    static int setting = -2;
    static size_t min_live;
    if (setting == -2) {
        const char* e = getenv("CSRT_GC_CONCURRENT");
        setting = e ? atoi(e) : 1;
        size_t parsed_min = 0;
        min_live = parse_env_mb("CSRT_GC_CONCURRENT_MIN_MB", &parsed_min) ? parsed_min : (8u * 1024u * 1024u);
    }
    return setting != 0 && !g.stress && s_multithreaded && csrt_processor_count() > 1 && g.live_bytes >= min_live;
}

// Sweeping after the remark, outside the pause: chunks are swept a batch at a time under g.lock, by the
// marker and by allocations that would otherwise map a new chunk. Until a chunk is swept its dead
// objects stay allocated, and no word is claimed in it: the size classes' lists hold swept chunks only.
static Chunk* cm_sweep_cursor;
static size_t cm_sweep_live;

/// Under g.lock, at the remark: start sweeping. Large objects are swept now (their table is small).
static void sweep_begin(void) {
    memset(g.classes, 0, sizeof g.classes);
    g.empty = NULL;
    g.empty_released = NULL;
    size_t live = 0, kept = 0, sorted_kept = 0;
    for (size_t i = 0; i < g.large_count; i++) {
        LargeObject obj = g.large[i];
        if (obj.marked) {
            obj.marked = false;
            g.large[kept++] = obj;
            if (i < cm_large_count) sorted_kept = kept;
            live += obj.size;
        } else {
            defer_large(obj.start, obj.size);
        }
    }
    g.large_count = kept;
    g.large_sorted = sorted_kept;
    cm_sweep_live = live;
    cm_sweep_cursor = g.chunks;
    cm_sweeping = true;
}

static void sweep_end(void) {
    cm_sweeping = false;
    g.live_bytes = cm_sweep_live;
    // The budget grows from the live heap less what the cycle allocated: that is black, survives this
    // cycle whether reachable or not, and would otherwise compound into every next budget.
    size_t base = cm_cycle_alloc < g.live_bytes / 2 ? g.live_bytes - cm_cycle_alloc : g.live_bytes / 2;
    size_t grown = base / 100 * effective_growth_pct(base, g.growth_pct);
    g.prev_trigger = g.trigger;
    g.trigger = grown > g.budget_floor ? grown : g.budget_floor;
    cm_pace();
    release_surplus_chunks();
}

/// Under g.lock: sweeps up to `chunks` chunks; false once nothing is left to sweep.
static bool sweep_some(size_t chunks) {
    if (!cm_sweeping) return false;
    for (size_t n = 0; n < chunks && cm_sweep_cursor; n++) {
        Chunk* c = cm_sweep_cursor;
        cm_sweep_cursor = c->next;
        if (c->object_size == 0) { empty_push(c, false); continue; }
        uint32_t still_live = 0;
        size_t words = (c->slots + 63) / 64;
        for (size_t w = 0; w < words; w++) {
            c->allocated[w] &= c->marked[w];
            still_live += (uint32_t)__builtin_popcountll(c->allocated[w]);
            c->marked[w] = 0;
        }
        c->live = still_live;
        if (still_live == 0) {
            c->object_size = 0;
            empty_push(c, true);
            continue;
        }
        if (still_live < c->slots) {
            SizeClass* sc = &g.classes[c->size_class];
            c->next_free = sc->partial;
            sc->partial = c;
        }
        cm_sweep_live += (size_t)still_live * c->object_size;
    }
    if (!cm_sweep_cursor) { sweep_end(); return false; }
    return true;
}

static void sweep_all(void) { while (sweep_some(256)) {} }

/// The large-object table sorted for the initial mark: [0, sorted) is sorted already (sweeps keep the
/// order), so only the objects appended since are sorted, then merged into it through a scratch table
/// (mmap'd: this runs with the world stopped). The full heapsort took 5-6 ms for 56,000 objects.
static LargeObject* cm_scratch;
static size_t cm_scratch_capacity;

static void sort_large_appended(LargeObject* a, size_t sorted, size_t n) {
    if (sorted > n) sorted = 0;
    if (n == sorted) return;
    bool tail_sorted = true;
    for (size_t i = sorted + 1; i < n && tail_sorted; i++) tail_sorted = a[i - 1].start <= a[i].start;
    if (!tail_sorted) sort_large(a + sorted, n - sorted);
    if (sorted == 0 || a[sorted - 1].start <= a[sorted].start) return;
    if (cm_scratch_capacity < n) {
        size_t capacity = cm_scratch_capacity ? cm_scratch_capacity : 1024;
        while (capacity < n) capacity *= 2;
        cm_scratch = mmap_grow(cm_scratch, cm_scratch_capacity * sizeof *cm_scratch, capacity * sizeof *cm_scratch);
        cm_scratch_capacity = capacity;
    }
    size_t i = 0, j = sorted, k = 0;
    while (i < sorted && j < n) cm_scratch[k++] = a[i].start <= a[j].start ? a[i++] : a[j++];
    while (i < sorted) cm_scratch[k++] = a[i++];
    while (j < n) cm_scratch[k++] = a[j++];
    memcpy(a, cm_scratch, n * sizeof *a);
}

/// On the marker, after the sweep: sorts the large objects allocated since the table was last sorted
/// outside the lock (a copy), then merges them in under it, so the next initial mark only sorts what was
/// allocated since. Gives up if a collection or a cycle ran meanwhile.
static LargeObject* cm_presort;
static size_t cm_presort_capacity;

static void presort_large(void) {
    gc_lock();
    size_t sorted = g.large_sorted, count = g.large_count, collections = g.collections;
    if (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE) || cm_sweeping || count - sorted < 64 || sorted > count) { gc_unlock(); return; }
    size_t tail = count - sorted;
    if (cm_presort_capacity < tail) {
        size_t capacity = cm_presort_capacity ? cm_presort_capacity : 1024;
        while (capacity < tail) capacity *= 2;
        cm_presort = mmap_grow(cm_presort, cm_presort_capacity * sizeof *cm_presort, capacity * sizeof *cm_presort);
        cm_presort_capacity = capacity;
    }
    memcpy(cm_presort, g.large + sorted, tail * sizeof *cm_presort);
    cm_presorting = true;
    gc_unlock();
    sort_large(cm_presort, tail);
    gc_lock();
    // Only appends happen between collections: [sorted, count) still holds what was copied.
    if (!__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE) && !cm_sweeping && g.collections == collections && g.large_sorted == sorted && g.large_count >= count) {
        memcpy(g.large + sorted, cm_presort, tail * sizeof *cm_presort);
        sort_large_appended(g.large, sorted, count);  // [sorted, count) is sorted: a merge
        g.large_sorted = count;
    }
    cm_presorting = false;
    gc_unlock();
}

/// Called from csrt_gc_idle_trim under g.lock (when !cm_active && !cm_sweeping): shrinks oversized
/// concurrent-GC auxiliary buffers back to the OS.
CSRT_MINSIZE static void cm_idle_trim_locked(void) {
    if (cm_scratch && cm_scratch_capacity > 1024) {
        mmap_free(cm_scratch, cm_scratch_capacity * sizeof *cm_scratch);
        cm_scratch = NULL;
        cm_scratch_capacity = 0;
    }
    if (!cm_presorting && cm_presort && cm_presort_capacity > 1024) {
        mmap_free(cm_presort, cm_presort_capacity * sizeof *cm_presort);
        cm_presort = NULL;
        cm_presort_capacity = 0;
    }
    if (cm_tail && cm_tail_capacity > 1024) {
        mmap_free(cm_tail, cm_tail_capacity * sizeof *cm_tail);
        cm_tail = NULL;
        cm_tail_capacity = 0;
    }
    if (cm_deferred && !cm_deferred_count && cm_deferred_capacity > 4096) {
        mmap_free(cm_deferred, cm_deferred_capacity * sizeof *cm_deferred);
        cm_deferred = NULL;
        cm_deferred_capacity = 0;
    }
}

/// Under g.lock: the initial mark. Returns false (nothing started) if the marker thread can't run.
/// Like csrt_gc_collect_now, it spills the caller's registers into its frame and scans the calling
/// thread's stack from there (scan_own_stack).
CSRT_GC_NO_SANITIZE __attribute__((noinline)) static bool cycle_begin(void) {
    jmp_buf registers;
    setjmp(registers);
    __builtin_unwind_init();
    volatile uintptr_t own = 0;
    const void* top = (const void*)&own;
    if ((const void*)registers < top) top = (const void*)registers;
    g.own_stack_top = top;
    if (!cm_marker_started) {
        pthread_t thread;
        if (pthread_create(&thread, NULL, marker_main, NULL) != 0) return false;
        pthread_detach(thread);
        cm_marker_started = true;
    }
    // A cycle is a collection: one starting inside a no-GC region (the region's budget is spent) ends it, as
    // csrt_gc_collect_now does, so GC.EndNoGCRegion reports it. Cycles only start from allocation (never induced).
    if (g.no_gc_region == 1) {
        g.no_gc_region = 2;
        g.trigger = g.no_gc_saved_trigger;
    }
    struct timespec t0, t1;
    clock_gettime(CLOCK_MONOTONIC, &t0);
    cm_cycle_start = t0;
    g.collecting = true;
    // Acquire cm_lock before stopping the world (lock order: g.lock -> cm_lock) so no mutator
    // is suspended mid-list-update in log_flush / log_buffer_new / thread_log.
    pthread_mutex_lock(&cm_lock);
    emutls_gc_lock();
    stop_world();
    // Discard any barrier entries left over from a previous cycle (e.g. a mutator that completed
    // a log store after the previous remark cleared csrt_gc_marking) so a stale range entry
    // pointing at an object freed by an intervening STW collection is never scanned.
    for (ThreadLog* t = cm_logs; t; t = t->next) {
        LogBuffer* b = t->current;
        b->scanned = __atomic_load_n(&b->count, __ATOMIC_ACQUIRE);
    }
    for (LogBuffer* b = cm_full; b; ) {
        LogBuffer* next = b->next;
        b->count = 0;
        b->scanned = 0;
        b->next = cm_spare;
        cm_spare = b;
        cm_spare_count++;
        b = next;
    }
    cm_full = NULL;
    sort_large_appended(g.large, g.large_sorted, g.large_count);
    g.large_sorted = g.large_count;
    cm_large = g.large;
    cm_large_count = g.large_count;
    update_large_bounds(cm_large, cm_large_count);
    cm_old_count = 0;
    cm_deferred_count = 0;
    __atomic_store_n(&csrt_gc_marking, 1, __ATOMIC_SEQ_CST);
    // The slots the threads' allocation words still hold are black too: they are handed out during the cycle.
    // The last one handed out is a root: a thread stopped in the inlined fast path may have taken its bit
    // out of free_bits without holding the slot's address anywhere yet, and the compiler drops the barriers
    // of stores of new objects (ConcurrentBarrierElision.cs), so it must not stay white. Slots go out
    // lowest first: the last is the highest of the claimed ones no longer free. (Gray, not black: it may
    // be an older object, with references.)
    for (csrt_GcThread* t = g.threads; t; t = t->next) {
        if (t->state != THREAD_RUNNING || !t->cache) continue;
        for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
            AllocCache* ac = &((AllocCache*)t->cache)[cls];
            if (!ac->word_base) continue;
            size_t w;
            Chunk* c = cache_word(ac, &w);
            if (ac->free_bits) __atomic_fetch_or(&c->marked[w], ac->free_bits, __ATOMIC_RELAXED);
            uint64_t handed = t->claimed[cls] & ~ac->free_bits;
            if (handed) mark_candidate((uintptr_t)(ac->word_base + (size_t)(63 - __builtin_clzll(handed)) * c->object_size));
        }
    }
    large_byte_pool_clear();
    scan_roots();
    cm_alloc_at_start = g.allocated_since_gc;
    __atomic_store_n(&cm_active, true, __ATOMIC_RELEASE);
    g.collecting = false;
    resume_world();
    emutls_gc_unlock();
    pthread_cond_signal(&cm_start);
    pthread_mutex_unlock(&cm_lock);
    clock_gettime(CLOCK_MONOTONIC, &t1);
    note_pause(t0, t1);
    if (elapsed_ms(t0, t1) > cm_initial_max_ms) cm_initial_max_ms = elapsed_ms(t0, t1);
    __asm__ volatile("" : : "r"(&registers), "r"(&own) : "memory");
    return true;
}

/// The remark, on the marker thread: stop the world, finish marking, sweep.
CSRT_GC_NO_SANITIZE static void cycle_finish(void) {
    gc_lock();
    struct timespec t0, t1;
    clock_gettime(CLOCK_MONOTONIC, &t0);
    g.collecting = true;
    // Acquire cm_lock before stopping the world so cm_logs/cm_full/cm_spare are consistent and
    // no stopped mutator holds cm_lock.
    pthread_mutex_lock(&cm_lock);
    emutls_gc_lock();
    stop_world();
    struct timespec tp[6];
    clock_gettime(CLOCK_MONOTONIC, &tp[0]);
    remark_large_tail_begin();
    // The threads' partial buffers and anything flushed since the marker last looked.
    // Advance b->scanned instead of zeroing b->count in place so a mutator suspended mid-barrier
    // cannot resurrect already-scanned entries when it completes its count store.
    for (ThreadLog* t = cm_logs; t; t = t->next) {
        LogBuffer* b = t->current;
        size_t count = __atomic_load_n(&b->count, __ATOMIC_ACQUIRE);
        if (b->scanned < count) {
            log_process(b, b->scanned, count);
            b->scanned = count;
        }
    }
    for (LogBuffer* b = cm_full; b; ) {
        LogBuffer* next = b->next;
        if (b->scanned < b->count) log_process(b, b->scanned, b->count);
        b->count = 0;
        b->scanned = 0;
        b->next = cm_spare;
        cm_spare = b;
        cm_spare_count++;
        b = next;
    }
    cm_full = NULL;
    drain();
    clock_gettime(CLOCK_MONOTONIC, &tp[1]);
    large_byte_pool_clear();
    scan_roots();
    drain();
    clock_gettime(CLOCK_MONOTONIC, &tp[2]);
    // The frames still running: written since they were last logged, or not logged yet.
    bool overflow = cm_overflow;
    cm_overflow = false;
    for (ThreadLog* t = cm_logs; t; t = t->next) {
        uint32_t depth = __atomic_load_n(&t->depth, __ATOMIC_ACQUIRE);
        for (uint32_t i = 0; i < depth; i++) { mark_candidate((uintptr_t)t->running[i]); scan_object_at((uintptr_t)t->running[i]); }
        overflow |= t->overflow;
    }
    if (overflow) rescan_frames();
    clock_gettime(CLOCK_MONOTONIC, &tp[3]);
    drain();
    clock_gettime(CLOCK_MONOTONIC, &tp[4]);
    // The marker set bits in the table it searched; a table regrown during the cycle is a copy.
    // Merge into g.large AND redirect cm_large to g.large BEFORE objc/weak/finalize_process so
    // any large objects marked by ephemerons, Objective-C tracking, or finalizer resurrection
    // update g.large directly and are seen by weak_process_long, monitors, and sweep_begin.
    if (g.large != cm_large) {
        for (size_t i = 0; i < cm_large_count; i++) {
            g.large[i].marked |= cm_large[i].marked;
            if (cm_large[i].no_refs) g.large[i].no_refs = cm_large[i].no_refs;
        }
        cm_large = g.large;
    }
    // No sort here: the sweep keeps the order, so the survivors of the sorted part stay sorted, and
    // what was allocated during the cycle is sorted (and merged) at the next initial mark.
    __atomic_store_n(&csrt_gc_marking, 0, __ATOMIC_SEQ_CST);
    fin_mark_queued();
    objc_process();
    weak_mark_ephemerons();
    java_process();
    weak_process();
    finalize_process();
    weak_mark_ephemerons();
    weak_process_long();
    csrt_monitors_prune();  // monitor entries of objects that died become reusable (threads.c)
    objc_sweep_entries();
    protect_caches();
    sweep_begin();
    uintptr_t* retired_free[32];
    size_t retired_free_count = 0;
    retired_chunk_sets_collect(retired_free, &retired_free_count);
    __atomic_store_n(&cm_active, false, __ATOMIC_RELEASE);
    remark_large_tail_end();
    clock_gettime(CLOCK_MONOTONIC, &tp[5]);
    resume_world();
    emutls_gc_unlock();
    pthread_mutex_unlock(&cm_lock);
    finalizer_wake();
    clock_gettime(CLOCK_MONOTONIC, &t1);
    note_pause(t0, t1);
    if (elapsed_ms(t0, t1) >= cm_remark_max_ms) {
        cm_remark_max_ms = elapsed_ms(t0, t1);
        for (int k = 0; k < 5; k++) cm_phase_ms[k] = elapsed_ms(tp[k], tp[k + 1]);
    }
    adapt_budget_work(t0, t1, elapsed_ms(cm_cycle_start, t1) / 1e3);
    flush_deferred_large(true);
    for (size_t i = 0; i < cm_old_count; i++) free(cm_old_tables[i]);
    cm_old_count = 0;
    for (size_t i = 0; i < retired_free_count; i++) free(retired_free[i]);
    cm_spare_trim();
    cm_cycle_alloc = g.allocated_since_gc - cm_alloc_at_start;
    g.allocated_since_gc = 0;
    __atomic_store_n(&g.collections, g.collections + 1, __ATOMIC_RELAXED);
    cm_cycles++;
    g.collecting = false;
    gc_unlock();
    // The sweep, a batch at a time: allocations take the lock between batches.
    for (bool more = true; more; ) {
        gc_lock();
        more = sweep_some(32);
        if (!more && s_multithreaded) pthread_cond_broadcast(&cm_done);
        gc_unlock();
    }
    presort_large();
}

CSRT_GC_NO_SANITIZE static void* marker_main(void* arg) {
    (void)arg;
    csrt_os_thread_name(".NET GC");
    for (;;) {
        // Between cycles, every 20 ms: keep the large-object table sorted, so the initial mark sorts
        // only what was allocated in the last few milliseconds.
        pthread_mutex_lock(&cm_lock);
        while (!__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) {
            struct timespec until;
            clock_gettime(CLOCK_REALTIME, &until);
            until.tv_nsec += 20 * 1000000;
            if (until.tv_nsec >= 1000000000) { until.tv_sec++; until.tv_nsec -= 1000000000; }
            if (pthread_cond_timedwait(&cm_start, &cm_lock, &until) != 0 && !__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) {
                pthread_mutex_unlock(&cm_lock);
                presort_large();
                pthread_mutex_lock(&cm_lock);
            }
        }
        pthread_mutex_unlock(&cm_lock);
        // Concurrent marking and pre-cleaning: drain the initial mark stack, then drain up to two
        // snapshots of filled barrier buffers (pass 0 drains everything queued during initial marking;
        // pass 1 drains what arrived during pass 0 unless a mutator is waiting on cm_done). Bounded
        // to two passes so sustained mutation cannot extend a cycle until mutators stall on cm_done.
        drain();
        for (int pass = 0; pass < 2; pass++) {
            if (pass > 0 && __atomic_load_n(&cm_waiters, __ATOMIC_RELAXED) != 0) break;
            if (!drain_full_snapshot()) break;
            drain();
        }
        cycle_finish();
    }
    return NULL;
}

/// Under g.lock, from an allocation that reached the trigger: start a cycle, keep allocating while it
/// runs, or wait for it after another full budget. Returns false when a stop-the-world collection
/// should run instead.
static uint64_t cm_waits;
static double cm_wait_max_ms;

/// Cycles start early enough to end near the trigger: the budget less what the mutators allocated
/// during the last cycle (at most half of it). Starting at the trigger, the heap reached live + the
/// budget + a cycle's allocation, which is black and survives it. With sweep_end's discount, the GC
/// suite's peak RSS went from 256 to 207 MiB (stop-the-world: 209).
static void cm_pace(void) {
    size_t early = cm_cycle_alloc < g.trigger / 2 ? cm_cycle_alloc : g.trigger / 2;
    cm_start_at = g.trigger - early;
}

static bool concurrent_trigger(void) {
    if (cm_sweeping) sweep_all();
    bool active = __atomic_load_n(&cm_active, __ATOMIC_ACQUIRE);
    if (!active && g.allocated_since_gc < g.trigger && !concurrent_wanted()) return true;  // early start: cycles only
    if (active) {
        if (g.allocated_since_gc < 2 * g.trigger) return true;
        // The mutators outran the marker by another full budget: wait for the cycle (counted: a stall).
        struct timespec a, b;
        clock_gettime(CLOCK_MONOTONIC, &a);
        __atomic_fetch_add(&cm_waiters, 1, __ATOMIC_RELAXED);
        while (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) pthread_cond_wait(&cm_done, &g_lock);
        __atomic_fetch_sub(&cm_waiters, 1, __ATOMIC_RELAXED);
        clock_gettime(CLOCK_MONOTONIC, &b);
        cm_waits++;
        if (elapsed_ms(a, b) > cm_wait_max_ms) cm_wait_max_ms = elapsed_ms(a, b);
        return true;
    }
    if (!concurrent_wanted()) return false;
    return cycle_begin();
}

/// Under g.lock: a stop-the-world collection waits for a running cycle first (GC.Collect, out of memory).
static void concurrent_wait(void) {
    if (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) {
        __atomic_fetch_add(&cm_waiters, 1, __ATOMIC_RELAXED);
        while (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE)) pthread_cond_wait(&cm_done, &g_lock);
        __atomic_fetch_sub(&cm_waiters, 1, __ATOMIC_RELAXED);
    }
    sweep_all();
}

/// Coroutine frames: LLVM's coroutine lowering stores into them without barriers, so the remark
/// rescans every live one. Called right after allocation.
void csrt_gc_remember(void* obj) {
#if CSRT_HAS_ARENA
    uintptr_t off = (uintptr_t)obj - g.arena_base;
    if (off < __atomic_load_n(&g.arena_used, __ATOMIC_ACQUIRE)) {
        ((Chunk*)((uintptr_t)obj & ~(CHUNK_SIZE - 1)))->remembered = 1;
        return;
    }
    if (!__atomic_load_n(&g.arena_overflow, __ATOMIC_ACQUIRE)) {
        g.large_remembered = true;
        return;
    }
#endif
    uintptr_t base = (uintptr_t)obj & ~(CHUNK_SIZE - 1);
    if (chunk_set_contains_unlocked(base)) ((Chunk*)base)->remembered = 1;
    else g.large_remembered = true;
}
#endif

static void collect_now(void);

#include "events.h"
#if CSRT_HAS_RUNTIME_EVENTS
// The GC keyword's events of one collection (#455, ADR 0024's addendum), in NativeAOT's order: GCSuspendEEBegin_V1, GCSuspendEEEnd_V1,
// GCTriggered, GCStart_V2, GCEnd_V1, GCHeapStats_V2, GCRestartEEBegin_V1, GCRestartEEEnd_V1. Recorded with their time stamps while the world
// is stopped (a stopped thread may hold the session queue's lock or malloc's) and written once it runs again.
typedef struct { uint32_t id; int64_t time_stamp; CsrtEvPayload p; } GcEvent;
static GcEvent gc_events[8];
static int gc_event_count;
static bool gc_induced;  // csrt_gc_collect: GC.Collect (reason 1, Induced); otherwise an allocation (reason 0, AllocSmall)

static CsrtEvPayload* gc_event(uint32_t id) {
    GcEvent* e = &gc_events[gc_event_count++];
    e->id = id;
    e->time_stamp = csrt_ev_timestamp();
    e->p.length = 0;
    return &e->p;
}

static void gc_events_write(void) {
    uint32_t thread = csrt_ev_thread_id();
    for (int i = 0; i < gc_event_count; i++)
        csrt_ev_write_at(gc_events[i].id, CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL, gc_events[i].p.bytes, gc_events[i].p.length, gc_events[i].time_stamp, thread);
    gc_event_count = 0;
}
#endif

/// Every collection starts here. The caller's callee-saved registers are spilled into this frame (the
/// jmp_buf, and the prologue's saves that __builtin_unwind_init forces), and the collecting thread's
/// stack is scanned from this frame up (scan_own_stack).
CSRT_GC_NO_SANITIZE __attribute__((noinline)) CSRT_MINSIZE void csrt_gc_collect_now(void) {
    if (g.collecting) return;
    if (g.no_gc_region == 1) {
        g.no_gc_region = g.no_gc_induced ? 0 : 2;
        g.trigger = g.no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
        g.nursery_trigger = g.no_gc_saved_nursery_trigger;
#endif
    }
#if CSRT_HAS_CONCURRENT
    // Before taking the stack's top: waiting releases the lock, and the cycle's initial mark (another
    // thread) sets g.own_stack_top for its own stack meanwhile.
    concurrent_wait();
    if (g.collecting) return;
#endif
#ifndef __wasi__
    jmp_buf registers;
    setjmp(registers);
    __builtin_unwind_init();
    volatile uintptr_t marker = 0;
    const void* top = (const void*)&marker;
    if ((const void*)registers < top) top = (const void*)registers;
    g.own_stack_top = top;
#endif
    collect_now();
#ifndef __wasi__
    // Keeps the frame (and so the saved registers) alive until the collection is over.
    __asm__ volatile("" : : "r"(&registers), "r"(&marker) : "memory");
#endif
}

__attribute__((noinline)) CSRT_MINSIZE static void collect_now(void) {
    g.collecting = true;
#if CSRT_HAS_NURSERY
    // Explicit Collect, stress cadence, or old-generation growth triggers a major collection.
    // Minors reclaim young chunks only; once promoted/old-allocated bytes reach major_old_budget
    // (or live_bytes reaches major_trigger), run a major to sweep old chunks and large objects.
    bool major = !g.nursery || g.force_major
        || (g.stress && g.minors_since_major >= 32)
        || g.old_promoted_since_major >= g.major_old_budget
        || g.live_bytes >= g.major_trigger;
    g.force_major = false;
    g.minor = g.nursery && !major;
    bool was_minor = g.minor;
#endif
#if CSRT_HAS_PARALLEL_MARK
    // Registered only once a program attaches a second thread, keeping single-threaded tiny
    // binaries free of the parallel marker and thread-pool setup.
    bool (*prepare_fn)(void) = __atomic_load_n(&g_parallel_prepare_fn, __ATOMIC_ACQUIRE);
    bool parallel = prepare_fn && prepare_fn();
    double mark_s = 0.0;
#endif
    struct timespec t0, t1;
    clock_gettime(CLOCK_MONOTONIC, &t0);  // GC.GetTotalPauseDuration

#if CSRT_HAS_RUNTIME_EVENTS
    bool gc_events_on = CSRT_EVENTS_ON(CSRT_EV_KW_GC, CSRT_EV_LEVEL_INFORMATIONAL);
    uint32_t gc_reason = gc_induced ? 1 : 0;
    gc_induced = false;
    // Depth: the generation collected. csharpc's heap is one generation unless the nursery is on (GC.GetGenerationSize's contract), and
    // that is collected as generation 2, as .NET's full collection; a nursery collection is generation 0.
#if CSRT_HAS_NURSERY
    uint32_t gc_depth = g.minor ? 0 : 2;
#else
    uint32_t gc_depth = 2;
#endif
    uint32_t gc_count = (uint32_t)g.collections + 1;  // GCStart's Count is 1-based, GCSuspendEEBegin's the collections before it
    if (gc_events_on) {
        CsrtEvPayload* p = gc_event(CSRT_EV_GC_SUSPEND_EE_BEGIN);
        csrt_ev_u32(p, 1);  // SUSPEND_FOR_GC
        csrt_ev_u32(p, gc_count - 1);
        csrt_ev_u16(p, 0);  // ClrInstanceID
    }
#endif
    emutls_gc_lock();
    stop_world();
#if CSRT_HAS_RUNTIME_EVENTS
    if (gc_events_on) {
        csrt_ev_u16(gc_event(CSRT_EV_GC_SUSPEND_EE_END), 0);
        CsrtEvPayload* p = gc_event(CSRT_EV_GC_TRIGGERED);
        csrt_ev_u32(p, gc_reason);
        csrt_ev_u16(p, 0);
        p = gc_event(CSRT_EV_GC_START);
        csrt_ev_u32(p, gc_count);
        csrt_ev_u32(p, gc_depth);
        csrt_ev_u32(p, gc_reason);
        csrt_ev_u32(p, 0);  // Type: a blocking collection
        csrt_ev_u16(p, 0);
        csrt_ev_u64(p, 0);  // ClientSequenceNumber
    }
#endif
#if CSRT_HAS_NURSERY
    if (!g.minor) {
        for (Chunk* c = g.chunks; c; c = c->next)
            if (c->object_size != 0) memset(c->marked, 0, ((c->slots + 63) / 64) * sizeof(uint64_t));
        sort_large(g.large, g.large_count);
        g.large_sorted = g.large_count;
        update_large_bounds(g.large, g.large_count);
    }
#else
    sort_large(g.large, g.large_count);
    g.large_sorted = g.large_count;
    update_large_bounds(g.large, g.large_count);
#endif
#if CSRT_HAS_CONCURRENT
    cm_large = g.large;
    cm_large_count = g.large_count;
#endif
#if CSRT_HAS_NURSERY
    if (!g.minor) large_byte_pool_clear();
#else
    large_byte_pool_clear();
#endif
    scan_roots();
#if CSRT_HAS_NURSERY
    if (g.minor) scan_cards();
#endif
#if CSRT_HAS_PARALLEL_MARK
    struct timespec tm0, tm1;
    bool time_mark = prepare_fn != NULL;
    if (time_mark) clock_gettime(CLOCK_MONOTONIC, &tm0);
    if (parallel && g.mark_count >= 64) g_parallel_drain_fn();
    else drain();
    if (time_mark) {
        clock_gettime(CLOCK_MONOTONIC, &tm1);
        mark_s = (double)(tm1.tv_sec - tm0.tv_sec) + (double)(tm1.tv_nsec - tm0.tv_nsec) / 1e9;
    }
#else
    drain();
#endif
    fin_mark_queued();
    objc_process();
    weak_mark_ephemerons();
    java_process();
    weak_process();
    finalize_process();
    weak_mark_ephemerons();
    weak_process_long();
    csrt_monitors_prune();  // monitor entries of objects that died become reusable (threads.c)
    objc_sweep_entries();
    protect_caches();
#if CSRT_HAS_NURSERY
    g.live_bytes = sweep(!g.minor);
    if (!g.minor) {
        g.large_dirty = false;
        memset(g_large_cards, 0, sizeof g_large_cards);
        for (size_t i = 0; i < g.large_count; i++) g.large[i].dirty = false;
    }
    // Every survivor is old now, the chunks of the threads' claimed allocation words included. Their
    // remaining slots are still handed out (a stopped thread may be inside the lock-free fast path, so
    // its cache cannot be taken away): those objects are born old, so keep only the cards covering
    // each active cache word dirty until the next minor has seen what was stored into them.
    for (csrt_GcThread* t = g.threads; t; t = t->next) {
        if (t->state != THREAD_RUNNING || !t->cache) continue;
        for (size_t cls = 0; cls < NUM_CLASSES; cls++) {
            AllocCache* ac = &((AllocCache*)t->cache)[cls];
            if (!ac->word_base) continue;
            size_t w;
            Chunk* c = cache_word(ac, &w);
            if (c->old) {
                uint64_t claimed = t->claimed[cls];
                if (claimed) {
                    size_t first_bit = (size_t)__builtin_ctzll(claimed);
                    size_t last_bit = 63 - (size_t)__builtin_clzll(claimed);
                    size_t base_off = (size_t)(ac->word_base - (uint8_t*)c);
                    mark_cards_range_locked(c, base_off + first_bit * (size_t)c->object_size,
                                            base_off + (last_bit + 1) * (size_t)c->object_size);
                }
            }
        }
    }
#else
    g.live_bytes = sweep();
#endif
#if CSRT_HAS_RUNTIME_EVENTS
    if (gc_events_on) {
        CsrtEvPayload* p = gc_event(CSRT_EV_GC_END);
        csrt_ev_u32(p, gc_count);
        csrt_ev_u32(p, gc_depth);
        csrt_ev_u16(p, 0);
        // GCHeapStats_V2: generation 0 is csharpc's whole heap (GC.GetGenerationSize's contract), all of it survivors of this collection;
        // the other generations, the large and pinned object heaps and the counts csharpc does not keep are 0.
        p = gc_event(CSRT_EV_GC_HEAP_STATS);
        csrt_ev_u64(p, g.live_bytes);  // GenerationSize0
        csrt_ev_u64(p, g.live_bytes);  // TotalPromotedSize0
        for (int i = 0; i < 8; i++) csrt_ev_u64(p, 0);  // generations 1-3 (size, promoted), FinalizationPromotedSize, FinalizationPromotedCount
        csrt_ev_u32(p, 0);  // PinnedObjectCount
        csrt_ev_u32(p, 0);  // SinkBlockCount
        csrt_ev_u32(p, 0);  // GCHandleCount
        csrt_ev_u16(p, 0);  // ClrInstanceID
        csrt_ev_u64(p, 0);  // GenerationSize4 (pinned object heap)
        csrt_ev_u64(p, 0);  // TotalPromotedSize4
        csrt_ev_u16(gc_event(CSRT_EV_GC_RESTART_EE_BEGIN), 0);
    }
#endif
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    uintptr_t* retired_free[32];
    size_t retired_free_count = 0;
    retired_chunk_sets_collect(retired_free, &retired_free_count);
#endif
    resume_world();
    emutls_gc_unlock();
#if CSRT_HAS_NURSERY || CSRT_HAS_CONCURRENT
    for (size_t i = 0; i < retired_free_count; i++) free(retired_free[i]);
#endif
#if CSRT_HAS_RUNTIME_EVENTS
    if (gc_events_on) {
        csrt_ev_u16(gc_event(CSRT_EV_GC_RESTART_EE_END), 0);
        gc_events_write();
    }
#endif
    finalizer_wake();
    clock_gettime(CLOCK_MONOTONIC, &t1);
    double pause_s = (double)(t1.tv_sec - t0.tv_sec) + (double)(t1.tv_nsec - t0.tv_nsec) / 1e9;
#if CSRT_HAS_NURSERY
    if (!was_minor || !g.nursery) adapt_budget(t0, t1);
    else adapt_nursery(t0, t1);
#else
    adapt_budget(t0, t1);
#endif
    g.allocated_since_gc = 0;
    size_t grown = g.live_bytes / 100 * effective_growth_pct(g.live_bytes, g.growth_pct);
    g.prev_trigger = g.trigger;
    g.trigger = grown > g.budget_floor ? grown : g.budget_floor;
#if CSRT_HAS_NURSERY
    flush_deferred_large(!was_minor);
#else
    flush_deferred_large(true);
#endif
#if CSRT_HAS_CONCURRENT
    cm_pace();
#endif
#if CSRT_HAS_NURSERY
    if (!was_minor) release_surplus_chunks();
#else
    release_surplus_chunks();
#endif
#if CSRT_HAS_NURSERY
    if (!was_minor) {
        g.old_promoted_since_major = 0;
        size_t old_budget = g.live_bytes / 100 * effective_growth_pct(g.live_bytes, 100);
        g.major_old_budget = old_budget > g.min_trigger ? old_budget : g.min_trigger;
        g.major_trigger = g.live_bytes + g.major_old_budget;
        g.major_collections++;
        g.minors_since_major = 0;
        if (pause_s * 1000.0 > g.major_max_ms) g.major_max_ms = pause_s * 1000.0;
    } else {
        g.minors_since_major++;
        g.minor_gc_seconds += pause_s;
        if (pause_s * 1000.0 > g.minor_max_ms) g.minor_max_ms = pause_s * 1000.0;
    }
    __atomic_store_n(&g.collections, g.collections + 1, __ATOMIC_RELAXED);
    g.minor = false;
#else
    __atomic_store_n(&g.collections, g.collections + 1, __ATOMIC_RELAXED);
#endif

    g.total_gc_seconds += pause_s;
#if CSRT_HAS_PARALLEL_MARK
    if (prepare_fn) g_parallel_after_fn(mark_s, parallel);
#endif
    g.collecting = false;
}

/// Zeros dead stack slots below gc_collect before entering csrt_gc_collect_now so unwritten
/// alignment padding inside csrt_gc_collect_now (between jmp_buf and the stack canary) cannot
/// conservatively pin pointers left by recently returned calls (#981).
CSRT_GC_NO_SANITIZE __attribute__((noinline)) CSRT_MINSIZE static void gc_scrub_below_sp(void) {
    uintptr_t buf[64];
    volatile uintptr_t* p = buf;
    __asm__ volatile("" : "+r"(p) :: "memory");
    for (size_t i = 0; i < 64; i++) p[i] = 0;
}

CSRT_MINSIZE static void gc_collect_ex(bool force_major, bool induced, bool only_if_first) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    if (!g.enabled) return;
#if !defined(__wasi__)
    bool locked = s_multithreaded;
    if (locked) {
        pthread_mutex_lock(&g_lock);
        if (atomic_load_explicit(&s_non_gc_waiters, memory_order_acquire) > 0) {
            uint64_t seen = s_non_gc_served;
            s_collect_waiters++;
            while (s_non_gc_served == seen && atomic_load_explicit(&s_non_gc_waiters, memory_order_acquire) > 0)
                pthread_cond_wait(&s_collect_cv, &g_lock);
            s_collect_waiters--;
        }
    }
#else
    gc_lock();
#endif
    if (only_if_first && (g.collections != 0 || g.no_gc_region == 1)) {
#if !defined(__wasi__)
        if (locked) pthread_mutex_unlock(&g_lock);
#else
        gc_unlock();
#endif
        return;
    }
#if CSRT_HAS_NURSERY
    if (force_major) g.force_major = true;
#else
    (void)force_major;
#endif
#if CSRT_HAS_RUNTIME_EVENTS
    gc_induced = induced;
#else
    (void)induced;
#endif
    g.no_gc_induced = induced;
    gc_scrub_below_sp();
    collect();
    g.no_gc_induced = false;
#if !defined(__wasi__)
    if (locked) pthread_mutex_unlock(&g_lock);
#else
    gc_unlock();
#endif
}

CSRT_MINSIZE void csrt_gc_collect(void) { gc_collect_ex(true, true, false); }

CSRT_MINSIZE void csrt_gc_collect_gen(int32_t generation) { gc_collect_ex(generation > 0, true, false); }

CSRT_MINSIZE static size_t no_gc_max_budget(void) {
#if defined(_WIN32)
    MEMORYSTATUSEX st;
    st.dwLength = sizeof(st);
    if (GlobalMemoryStatusEx(&st) && st.ullTotalPhys > 0)
        return st.ullTotalPhys > (unsigned long long)SIZE_MAX ? SIZE_MAX : (size_t)st.ullTotalPhys;
#elif defined(__APPLE__)
    uint64_t mem = 0;
    size_t len = sizeof(mem);
    if (sysctlbyname("hw.memsize", &mem, &len, NULL, 0) == 0 && mem > 0)
        return mem > (uint64_t)SIZE_MAX ? SIZE_MAX : (size_t)mem;
#elif !defined(__wasi__)
    long pages = sysconf(_SC_PHYS_PAGES);
    long page_size = sysconf(_SC_PAGESIZE);
    if (pages > 0 && page_size > 0) {
        uint64_t p = (uint64_t)pages, ps = (uint64_t)page_size;
        return p > (uint64_t)SIZE_MAX / ps ? SIZE_MAX : (size_t)(p * ps);
    }
#endif
    return SIZE_MAX / 2;
}

CSRT_MINSIZE int32_t csrt_gc_start_no_gc_region(int64_t total_size, int32_t disallow_full_blocking) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) csrt_gc_init();
    gc_lock();
    if (g.no_gc_region == 1) {
        g.no_gc_region = 0;
        g.trigger = g.no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
        g.nursery_trigger = g.no_gc_saved_nursery_trigger;
#endif
        gc_unlock();
        return -1;
    }
    size_t max_budget = no_gc_max_budget();
    if ((uint64_t)total_size > (uint64_t)max_budget) {
        gc_unlock();
        return 0;
    }
    size_t req = (size_t)total_size;
    if (!disallow_full_blocking) {
        gc_unlock();
        gc_collect_ex(true, true, false);
        gc_lock();
        if (g.no_gc_region == 1) {
            g.no_gc_region = 0;
            g.trigger = g.no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
            g.nursery_trigger = g.no_gc_saved_nursery_trigger;
#endif
            gc_unlock();
            return -1;
        }
    }
#if CSRT_HAS_CONCURRENT
    // A background cycle still marking or sweeping would end inside the region: it would count as a collection
    // and reset the trigger (sweep_end) while the region stays entered, so EndNoGCRegion could not tell. Finish it
    // first, as .NET collects before entering the region (disallowFullBlockingGC included: this is no full
    // blocking collection, only the end of the one already running). Waiting releases the lock: re-check.
    if (__atomic_load_n(&cm_active, __ATOMIC_ACQUIRE) || cm_sweeping) {
        concurrent_wait();
        if (g.no_gc_region == 1) {
            g.no_gc_region = 0;
            g.trigger = g.no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
            g.nursery_trigger = g.no_gc_saved_nursery_trigger;
#endif
            gc_unlock();
            return -1;
        }
    }
#endif
    size_t used = g.live_bytes + g.allocated_since_gc;
    if (req > max_budget || used > max_budget - req) {
        gc_unlock();
        return 0;
    }
    size_t limit = (SIZE_MAX - g.allocated_since_gc < req) ? SIZE_MAX : g.allocated_since_gc + req;
    g.no_gc_saved_trigger = g.trigger;
    if (limit > g.trigger) g.trigger = limit;
#if CSRT_HAS_NURSERY
    g.no_gc_saved_nursery_trigger = g.nursery_trigger;
    if (limit > g.nursery_trigger) g.nursery_trigger = limit;
#endif
#if CSRT_HAS_CONCURRENT
    cm_start_at = 0;
#endif
    g.no_gc_region = 1;
    gc_unlock();
    return 1;
}

CSRT_MINSIZE int32_t csrt_gc_end_no_gc_region(void) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) return 0;
    gc_lock();
    int32_t state = g.no_gc_region;
    if (state == 1) {
        g.no_gc_region = 0;
        g.trigger = g.no_gc_saved_trigger;
#if CSRT_HAS_NURSERY
        g.nursery_trigger = g.no_gc_saved_nursery_trigger;
#endif
        gc_unlock();
        return 1;
    }
    if (state == 2) {
        g.no_gc_region = 0;
        gc_unlock();
        return 2;
    }
    gc_unlock();
    return 0;
}

CSRT_MINSIZE int32_t csrt_gc_no_gc_region_state(void) {
    if (!__atomic_load_n(&g.initialized, __ATOMIC_ACQUIRE)) return 0;
    gc_lock();
    int32_t state = g.no_gc_region;
    gc_unlock();
    return state;
}

CSRT_MINSIZE void csrt_gc_shutdown(void) {
#if CSRT_HAS_PARALLEL_MARK
    if (__atomic_load_n(&g_parallel_prepare_fn, __ATOMIC_ACQUIRE)) g_parallel_shutdown_fn();
#endif
    if (!g.stats) return;
#if CSRT_HAS_NURSERY
    fprintf(stderr,
            "csrt gc: %zu collections (%zu major), %.1f ms total (minor %.1f ms, minor max %.2f ms, major max %.2f ms), allocated %.1f MiB, peak heap %.1f MiB, live %.1f MiB, %zu chunks (%zu released), %zu large objects%s\n",
            g.collections, g.major_collections, g.total_gc_seconds * 1000.0, g.minor_gc_seconds * 1000.0,
            g.minor_max_ms, g.major_max_ms, g.total_allocated / 1048576.0, g.peak_heap / 1048576.0,
            (g.live_bytes + g.allocated_since_gc) / 1048576.0, g.chunk_count, g.released_chunks, g.large_count,
            g.nursery ? ", nursery on" : "");
#else
    fprintf(stderr,
            "csrt gc: %zu collections, %.1f ms total, allocated %.1f MiB, peak heap %.1f MiB, live %.1f MiB, %zu chunks (%zu released), %zu large objects\n",
            g.collections, g.total_gc_seconds * 1000.0, g.total_allocated / 1048576.0, g.peak_heap / 1048576.0,
            (g.live_bytes + g.allocated_since_gc) / 1048576.0, g.chunk_count, g.released_chunks, g.large_count);
#endif
#if CSRT_HAS_CONCURRENT
    fprintf(stderr, "csrt gc: %llu allocation waits for a cycle, %.2f ms max\n", (unsigned long long)cm_waits, cm_wait_max_ms);
    fprintf(stderr, "csrt gc: %llu concurrent cycles, pauses %.1f ms total, %.2f ms max (initial mark max %.2f; longest remark %.2f: buffers %.2f, roots %.2f, frames %.2f, drain %.2f, weak+sweep %.2f)\n",
            (unsigned long long)cm_cycles, cm_pause_total_ms, cm_pause_max_ms, cm_initial_max_ms, cm_remark_max_ms,
            cm_phase_ms[0], cm_phase_ms[1], cm_phase_ms[2], cm_phase_ms[3], cm_phase_ms[4]);
    if (cm_pauses && cm_pause_count) {
        for (size_t i = 1; i < cm_pause_count; i++)
            for (size_t j = i; j > 0 && cm_pauses[j - 1] > cm_pauses[j]; j--) { double t = cm_pauses[j]; cm_pauses[j] = cm_pauses[j - 1]; cm_pauses[j - 1] = t; }
        fprintf(stderr, "csrt gc: pause p50 %.2f ms, p99 %.2f ms, max %.2f ms (%zu pauses)\n", cm_pauses[cm_pause_count / 2],
                cm_pauses[cm_pause_count * 99 / 100], cm_pauses[cm_pause_count - 1], cm_pause_count);
    }
#endif
#ifdef CSRT_ALLOC_PROFILE
    profile_print();
    void csrt_task_sites_print(void);  // async.c
    csrt_task_sites_print();
    void csrt_dispatch_print(void);    // csrt.c
    csrt_dispatch_print();
#endif
}

#if defined(__APPLE__)
// pthread_create and pthread_detach with the collector's suspend signal held back (csrt_pthread.h, #609). Both take Darwin's
// thread-list lock, which the collector's pthread_kill needs for every thread it stops: a thread suspended while holding it
// deadlocked the collection (seen as 1532_monitor_thin_lock_table hanging in about 1 % of macOS runs, the main thread stopped
// in _pthread_create starting a thread while a worker collected). Held back, the signal waits until the call has returned and
// the lock is free; the collector waits for the acknowledgement as for any thread. Neither call needs anything a stopped
// thread could hold (the stack and thread structure come from the kernel, not malloc).
#undef pthread_create
#undef pthread_detach
static void suspend_held(sigset_t* saved) {
    sigset_t suspend;
    sigemptyset(&suspend);
    sigaddset(&suspend, SIG_SUSPEND);
    pthread_sigmask(SIG_BLOCK, &suspend, saved);
}

int csrt_pthread_create(pthread_t* thread, const pthread_attr_t* attr, void* (*start)(void*), void* arg) {
    sigset_t saved;
    suspend_held(&saved);
    int rc = pthread_create(thread, attr, start, arg);
    pthread_sigmask(SIG_SETMASK, &saved, NULL);
    return rc;
}

int csrt_pthread_detach(pthread_t thread) {
    sigset_t saved;
    suspend_held(&saved);
    int rc = pthread_detach(thread);
    pthread_sigmask(SIG_SETMASK, &saved, NULL);
    return rc;
}
#endif
