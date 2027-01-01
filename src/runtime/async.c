// csrt async: tasks, a thread-pool scheduler, timers, and iterator objects.
//
// async methods and iterators are LLVM coroutines (switch-resumed lowering, the machinery clang
// uses for C++20 coroutines). The compiler emits C-ABI wrappers csrt_coro_resume/destroy around
// llvm.coro.resume/destroy (the split resume functions are fastcc, so we never call frame[0]
// directly). Coroutine frames, tasks and the scheduler's queues are GC objects; the queues are
// reachable from globals in .bss, which the conservative collector scans.
//
// Threading model (docs/10-async.md, .NET semantics for console apps):
//   * Task.Run work items and `await` continuations run on a pool of background worker threads
//     (processor-count workers; more are injected when all of them are blocked or starving).
//   * An await on an already-completed task continues synchronously; otherwise the awaiting
//     coroutine is resumed by the thread that completes the task (inline, like .NET), falling back
//     to the pool when inlined continuations nest too deeply.
//   * .Result / .Wait() / GetResult() / async Main block the calling thread on a condition variable.
//   * A timer thread hands expired Task.Delay / CancelAfter timers to the pool.
// Each task's state and continuation list are guarded by a per-task spinlock (the `lock` word).
//
// WebAssembly (WASI preview 1) has a single thread (docs/adr/0011-wasm32.md): work items and timers
// queue up the same way, and whoever blocks — .Wait()/.Result, async Main, Thread.Sleep — runs them
// on the main thread meanwhile (csrt_task_wait, csrt_scheduler_run_until; the __wasi__ blocks).
#define _GNU_SOURCE
#include "csrt.h"

#include "csrt_pthread.h"
#include "events.h"
#ifndef _WIN32
#include <sched.h>
#endif
#include <errno.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

bool csrt_start_background_thread(void (*loop)(void));
void csrt_gc_idle_trim(void);  // gc.c
int32_t csrt_processor_count(void);

// Emitted by csharpc in modules that contain coroutines; these weak fallbacks are never reached.
__attribute__((weak)) void csrt_coro_resume(void* frame) { (void)frame; abort(); }
__attribute__((weak)) void csrt_coro_destroy(void* frame) { (void)frame; abort(); }

const csrt_BuiltinMethodTable csrt_Task_MT = {
    { &csrt_Object_MT.header, "System.Threading.Tasks.Task", 0, CSRT_MT_DISPOSABLE /* Task.Dispose: nothing to release */ },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};
static const csrt_BuiltinMethodTable csrt_CoroFrame_MT = {
    { &csrt_Object_MT.header, "<coroutine frame>", 0, 0 },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};

// Layout shared with the compiler (FunctionCodeGen.Async.cs): payload at offset 56.
typedef struct csrt_Task {
    const csrt_MethodTable* mt;
    int32_t state;            // 0 pending, 1 ran to completion, 2 faulted, 3 canceled (atomic)
    int32_t payload_size;
    csrt_Array* conts;        // pairs (kind, ptr); with ncont < 0: the one continuation's ptr itself
    int32_t ncont;            // < 0: one continuation of kind -ncont, stored inline (no array)
    int32_t lock;             // spinlock guarding state transitions + conts
    void* exception;          // faulted: the exception `await` rethrows (the first one)
    void* aggregate;          // faulted: Task.Exception (AggregateException), created lazily
    int32_t id;               // Task.Id: assigned on first use from a global counter, as .NET (atomic)
    int32_t flags;            // TF_* below: what Task.Status reports while the task is pending
    _Alignas(8) uint8_t payload[];  // Task<T> result
} csrt_Task;

// 64-bit targets: payload at 56; wasm32: 40 (FunctionCodeGen.Async.cs, TaskPayloadOffset).
_Static_assert(offsetof(csrt_Task, payload) == (sizeof(void*) == 8 ? 56 : 40), "task payload offset is part of the compiler ABI");

// A task that runs a delegate on the pool (Task.Run, not the unwrapping Func<Task> forms) is
// WaitingToRun, then Running; every other pending task (async methods, TaskCompletionSource,
// Delay, WhenAll, unwrap promises) is WaitingForActivation, as in .NET.
// TF_WAITED: a thread blocks on the task (csrt_task_wait), so completing it must wake the waiters;
// set under the task's lock while it is pending. TF_CREATED: new Task(...) not started yet
// (TaskStatus.Created). Distinct bits: a created task can also be waited on.
// The bits from TF_TRACE_SHIFT up: the number of stack-trace frames the exception of a faulted task had
// when it faulted it (csrt_trace_await).
// TF_HAS_STATE: csrt_task_new_with_state appended a pointer-aligned AsyncState slot after payload.
// TF_CONTINUATION: ContinueWith's task.
// TF_SUSPENDED: set before an async coroutine hands its frame out to suspend, so ValueTask<T> stays task/box-backed.
// TF_OPTIONS_SHIFT..+7: TaskCreationOptions stored inline (7 bits, up to 0x40 RunContinuationsAsynchronously).
// TF_ASYNC_CONTS: internal flag propagating async continuation dispatch without altering CreationOptions.
// TF_TRACE_SHIFT up: exception stack-trace frame depth (csrt_trace_await).
enum {
    TF_DELEGATE = 1,
    TF_RUNNING = 2,
    TF_WAITED = 4,
    TF_CREATED = 8,
    TF_HAS_STATE = 16,
    TF_WAIT_CHILDREN = 32,
    TF_CONTINUATION = 64,
    TF_SUSPENDED = 128,
    TF_OPTIONS_SHIFT = 8,
    TF_OPTIONS_MASK = 0x7F,
    TF_ASYNC_CONTS = (1 << 15),
    TF_TRACE_SHIFT = 16
};

typedef struct csrt_Iterator {
    const csrt_MethodTable* mt;
    int32_t state;            // 0 not started / running, 1 has current, 2 finished
    int32_t taken;            // GetEnumerator() already returned this object
    void* frame;
    void* args;               // saved arguments, for GetEnumerator() on an already-used enumerable
    void* (*clone)(void* args);
    void* reserved;
    _Alignas(8) uint8_t payload[];  // Current
} csrt_Iterator;

_Static_assert(offsetof(csrt_Iterator, payload) == (sizeof(void*) == 8 ? 48 : 32), "iterator payload offset is part of the compiler ABI");
_Static_assert(offsetof(csrt_Iterator, state) == sizeof(void*), "iterator state offset is part of the compiler ABI");

enum { K_RESUME = 1, K_WHEN_ALL = 2, K_CHAIN = 3, K_WHEN_ANY = 4, K_RUN_ACTION = 5, K_RUN_FUNC_TASK = 6,
       K_TIMER_TASK = 7, K_TIMER_CANCEL = 8, K_RUN_THUNK = 9,
       K_INVOKE = 10 /* an Action continuation (awaiter.OnCompleted) */, K_RESUME_FLOW = 11,
       K_INVOKE_STATE = 12 /* a one-argument delegate and its argument (ThreadPool work items) */,
       K_IO = 13 /* an I/O completion port packet: its completion key and OVERLAPPED (iocp.c, Windows) */ };

// An await continuation registered while a non-default execution-context flow was current (csrt.h):
// the coroutine resumes with that flow, as .NET restores the captured ExecutionContext.
typedef struct { const csrt_MethodTable* mt; void* frame; void* flow; } ResumeWithFlow;

typedef struct { const csrt_MethodTable* mt; void* target; void* fn; } Delegate;

enum { T_PENDING = 0, T_DONE = 1, T_FAULTED = 2, T_CANCELED = 3 };

// Calls fn(arg) and returns the managed exception it threw (or null). Defined by csharpc in LLVM IR
// (invoke + catch-all landing pad — C can't catch); these weak fallbacks don't catch, except on
// wasm32, where a thrown exception is just pending when fn returns (eh.c).
#if defined(__wasm__) && !defined(CSRT_WASM_EXNREF)
// The barrier record tells the first pass (eh.c, "Exception filters") that this catches everything.
void csrt_eh_push_barrier(csrt_EhFrame* frame);
typedef struct { void* prev; const void* owner; } EhBarrier;
__attribute__((weak)) void* csrt_call_catching_void(void (*fn)(void*), void* arg) {
    EhBarrier barrier;
    csrt_eh_push_barrier((csrt_EhFrame*)&barrier);
    fn(arg);
    csrt_eh_pop((csrt_EhFrame*)&barrier);
    return csrt_begin_catch(NULL);
}
__attribute__((weak)) void* csrt_call_catching_ptr(void* (*fn)(void*), void* arg, void** result) {
    EhBarrier barrier;
    csrt_eh_push_barrier((csrt_EhFrame*)&barrier);
    *result = fn(arg);
    csrt_eh_pop((csrt_EhFrame*)&barrier);
    return csrt_begin_catch(NULL);
}
#else
__attribute__((weak)) void* csrt_call_catching_void(void (*fn)(void*), void* arg) { fn(arg); return NULL; }
__attribute__((weak)) void* csrt_call_catching_ptr(void* (*fn)(void*), void* arg, void** result) { *result = fn(arg); return NULL; }
#endif

static const csrt_MethodTable mt_invalid_operation = { NULL, "System.InvalidOperationException", 0, 0 };
static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0 };
static const csrt_MethodTable mt_argument_null = { NULL, "System.ArgumentNullException", 0, 0 };
static const char k_already_completed[] = "An attempt was made to transition a task to a final state when it had already completed.";

typedef struct {
    const csrt_MethodTable* mt;
    csrt_Task* result;
    csrt_Array* tasks;
    int32_t remaining;        // atomic
    int32_t element_size;     // 0: WhenAll(Task[]) ; otherwise Task<T>[] -> T[]
    // WhenAll(Task[]): the inputs that didn't run to completion, in the order they completed (as .NET's
    // WhenAllPromise records them). malloc'ed on the first one; the tasks stay reachable through `tasks`,
    // and the collector doesn't move objects.
    csrt_Task** failed;       // atomic pointer
    int32_t nfailed;          // atomic
} WhenAllState;

typedef struct {
    csrt_Object header;
    csrt_Task* result;
    csrt_Array* tasks;
    int32_t won;              // atomic 0 -> 1
} WhenAnyState;

static _Noreturn void async_fail(const char* message) {
    fflush(stdout);
    fprintf(stderr, "Unhandled exception. System.InvalidOperationException: %s\n", message);
    fflush(stderr);
    abort();
}

static void** words(csrt_Array* a) { return (void**)a->data; }

static int64_t now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

// ---------------------------------------------------------------------------------------------
// Thread pool: a FIFO of work items (kind, a, b, flow) in a GC array rooted by a global; each item runs
// with the execution-context flow captured when it was queued.
//
// Wake-ups are what a busy pool pays for (a futex wake and a context switch each), so, as .NET's
// pool does, a worker that runs out of work polls the queue for a few microseconds before sleeping,
// and queueing wakes a sleeper only when no worker is polling. A worker that takes an item while
// more are queued and nobody polls wakes the next sleeper, so a burst still fans out. At most one
// wake-up is under way at a time (s_waking): the woken worker takes an item and wakes the next one
// if more are queued, so an item queued meanwhile is never lost. The last worker to sleep wakes
// first (its stack and caches are warm, as .NET's LIFO semaphore), and is signalled after the lock
// is released so a woken worker does not sleep again on the lock.
// ---------------------------------------------------------------------------------------------
#ifndef __wasi__
#if defined(__APPLE__) && defined(__aarch64__)
#define CSRT_CACHE_LINE 128
#else
#define CSRT_CACHE_LINE 64
#endif
#endif

#if defined(__GLIBC__) && defined(PTHREAD_ADAPTIVE_MUTEX_INITIALIZER_NP)
// Held for a few instructions, and the polling worker takes it the moment it sees an item, while
// the thread that queued it is still inside: spin briefly before sleeping in the kernel.
static pthread_mutex_t s_qlock = PTHREAD_ADAPTIVE_MUTEX_INITIALIZER_NP;
#else
static pthread_mutex_t s_qlock = PTHREAD_MUTEX_INITIALIZER;
#endif
static csrt_Array* s_queue;     // ring buffer of (kind, a, b, flow)
static int64_t s_qhead, s_qcount;
static int64_t s_dequeued;                 // progress counter (starvation detection)
static bool s_pool_started;
enum { POOL_FLAG_FLOW = 1, POOL_FLAG_PREFER_LOCAL = 2 };

#ifndef __wasi__
typedef struct Sleeper Sleeper;            // a worker asleep on its own stack
struct Sleeper { Sleeper* next; bool woken; pthread_cond_t cond; };
static Sleeper* s_sleepers;                // last in, first out; sleeping workers (s_wake.idle - s_port_idle on Windows)
static int s_workers, s_blocked;           // pool workers; blocked in Wait (guarded by s_qlock)
static int s_retired_workers;              // workers that exited after idle timeout (guarded by s_qlock)
static int s_pausing;                      // workers in the adaptive pause-spin (at most 1; guarded by s_qlock)
static int64_t s_pool_spin_budget_ns;      // how long the next one polls: halved by a poll that found nothing

// Lock-free wake-check state isolated on its own cache line from s_qlock, s_queue writes, and s_solo.
_Alignas(CSRT_CACHE_LINE) static struct {
    int idle;                              // idle workers (waiting for work)
    int spinning;                          // workers polling the queue before they sleep
    int waking;                            // workers popped from s_sleepers that have not acquired s_qlock yet
} s_wake;

// Read-mostly startup config isolated from hot queue writes.
_Alignas(CSRT_CACHE_LINE) static struct {
    int cpus;                              // logical CPUs at pool startup (caps polling when workers already saturate CPUs)
    int min_workers;                       // workers kept alive permanently (never retired when idle)
    int64_t spin_ns;                       // how long an idle worker polls at most (0 on one CPU)
    int64_t retire_ms;                     // idle timeout before excess workers exit (0 disables retirement)
    int local_count;
} s_cfg;

// Lock-free solo-worker tracker isolated from s_qlock, s_sleepers, and s_wake.
_Alignas(CSRT_CACHE_LINE) static struct {
    void* last_worker;                     // Sleeper* of the worker that dequeued last
    int solo_streak;                       // consecutive dequeues by the same worker (capped at 16)
} s_solo;

// Hot cross-worker local-queue total isolated on its own cache line.
_Alignas(CSRT_CACHE_LINE) static int64_t s_local_total;

enum { HO_IDLE = 0, HO_ARMED = 1, HO_CLAIMED = 2, HO_READY = 3 };
// Single-slot lock-free handoff from any producer to one polling worker: avoids s_qlock acquire/release
// on both sides for low-latency I/O and task continuations. Lives in .bss so STW and nursery GC scan
// a/b/flow as roots; concurrent marking logs them before publishing HO_READY.
_Alignas(CSRT_CACHE_LINE) static struct {
    int state;
    intptr_t kind;
    void* a;
    void* b;
    void* flow;
} s_handoff;
static int64_t s_handoff_completed;

static _Thread_local bool tl_worker;       // this thread is a pool worker
static _Thread_local int tl_worker_id = -1;
static _Thread_local int tl_blocking_depth;
enum { MAX_WORKERS = 512, LOCAL_CAP = 256, LOCAL_MASK = LOCAL_CAP - 1, LOCAL_FAIRNESS_CAP = 64 };

// Per-worker work-stealing deque for ThreadPool preferLocal:true (e.g. .NET 11's SocketIOEvent
// binary-tree fan-out, async iterators, System.IO.Pipelines). Owner pushes/pops LIFO at tail;
// stealers take FIFO from head with trylock (retrying on brief EBUSY rather than blocking on
// healthy owners' locks). Backing GC arrays live here in .bss so the conservative collector roots them.
typedef struct {
    _Alignas(CSRT_CACHE_LINE) pthread_mutex_t lock;
    csrt_Array* items;       // LOCAL_CAP * 4 words: (kind, a, b, flow)
    uint64_t head;           // steal index (FIFO)
    uint64_t tail;           // owner push/pop index (LIFO)
    int64_t completed;       // local/stolen dequeues by this worker
    bool inited;             // lock + items allocated once, reused across worker retirements
    bool ready;              // atomic release once lock + items initialized
} LocalQueue;

static LocalQueue s_local_queues[MAX_WORKERS];
static uint64_t s_lq_used[(MAX_WORKERS + 63) / 64];  // guarded by s_qlock

static inline uint64_t local_count_approx(const LocalQueue* lq) {
    uint64_t t = __atomic_load_n(&lq->tail, __ATOMIC_ACQUIRE);
    uint64_t h = __atomic_load_n(&lq->head, __ATOMIC_ACQUIRE);
    return t > h ? t - h : 0;
}

static int64_t total_completed_locked(void) {
    int64_t sum = s_dequeued + __atomic_load_n(&s_handoff_completed, __ATOMIC_RELAXED);
    int n = __atomic_load_n(&s_cfg.local_count, __ATOMIC_ACQUIRE);
    if (n > MAX_WORKERS) n = MAX_WORKERS;
    for (int i = 0; i < n; i++) sum += __atomic_load_n(&s_local_queues[i].completed, __ATOMIC_RELAXED);
    return sum;
}

static inline void pool_cpu_relax(void) {
#if defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#elif defined(__aarch64__)
    __asm__ __volatile__("isb" ::: "memory");
#endif
}

static int64_t now_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
}

static int pool_start_locked(void);
static void spawn_workers_unlocked(int count, bool start_timer);

#ifdef _WIN32
// The I/O completion port (iocp.c), installed with its first packet, so a program without overlapped I/O links none of it. A worker that ran
// a bulk completion sleeps in the port instead of on s_sleepers; an empty packet wakes it for queued work.
static const csrt_PoolPort* s_port;
static int s_port_idle;                    // the workers of s_idle that sleep in the port
static int s_wakes;                        // empty packets posted to it and not dequeued yet: at most one per sleeper
static _Thread_local bool tl_bulk;         // the packet this worker ran last moved many bytes
#endif

/// True when idle sleepers exist and unclaimed work exceeds workers already spinning or waking
/// (bounded by s_cfg.cpus so bursts wake peers in parallel without daisy-chaining or over-waking).
static inline bool needs_worker_locked(void) {
    if (s_wake.idle <= 0) return false;
    int64_t pending = s_qcount + __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST);
    int waking = s_wake.waking;
#ifdef _WIN32
    waking += s_wakes;
#endif
    int spinning = s_wake.spinning + (__atomic_load_n(&s_handoff.state, __ATOMIC_SEQ_CST) == HO_ARMED ? 1 : 0);
    return pending > spinning + waking && waking < s_cfg.cpus;
}

/// Pops a sleeping worker to wake when unclaimed work exceeds in-flight wake-ups/spinners;
/// the caller signals after unlocking.
static inline Sleeper* wake_worker_locked(bool* need_spawn) {
    if (!needs_worker_locked()) return NULL;
#ifdef _WIN32
    if (!s_sleepers) {  // every idle worker sleeps in the port
        if (s_wakes >= s_port_idle) return NULL;
        if (s_port->wake()) __atomic_store_n(&s_wakes, s_wakes + 1, __ATOMIC_RELAXED);
        else if (s_workers < MAX_WORKERS) { __atomic_store_n(&s_workers, s_workers + 1, __ATOMIC_RELAXED); *need_spawn = true; }  // no memory for a packet: a new worker finds the item
        return NULL;
    }
#else
    (void)need_spawn;
#endif
    Sleeper* sleeper = s_sleepers;
    s_sleepers = sleeper->next;
    __atomic_store_n(&s_wake.idle, s_wake.idle - 1, __ATOMIC_RELAXED);
    __atomic_store_n(&s_wake.waking, s_wake.waking + 1, __ATOMIC_RELAXED);
    sleeper->woken = true;
    return sleeper;
}

static inline void unlock_and_signal(Sleeper* sleeper) {
    pthread_mutex_unlock(&s_qlock);
    if (sleeper) pthread_cond_signal(&sleeper->cond);
}

static __attribute__((noinline, cold)) void maybe_wake_for_local_slow(void) {
    bool spawn = false;
    pthread_mutex_lock(&s_qlock);
    unlock_and_signal(wake_worker_locked(&spawn));
    if (spawn) spawn_workers_unlocked(1, false);
}

static inline void maybe_wake_for_local_seq(void) {
    if (__atomic_load_n(&s_wake.idle, __ATOMIC_SEQ_CST) > 0) {
        int64_t pending = __atomic_load_n(&s_qcount, __ATOMIC_SEQ_CST) + __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST);
        int waking = __atomic_load_n(&s_wake.waking, __ATOMIC_SEQ_CST);
#ifdef _WIN32
        waking += __atomic_load_n(&s_wakes, __ATOMIC_SEQ_CST);
#endif
        int spinning = __atomic_load_n(&s_wake.spinning, __ATOMIC_SEQ_CST)
            + (__atomic_load_n(&s_handoff.state, __ATOMIC_SEQ_CST) == HO_ARMED ? 1 : 0);
        if (pending > spinning + waking
            && waking < __atomic_load_n(&s_cfg.cpus, __ATOMIC_RELAXED))
            maybe_wake_for_local_slow();
    }
}

static inline void maybe_wake_for_local(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    maybe_wake_for_local_seq();
}

static bool local_push(LocalQueue* lq, intptr_t kind, void* a, void* b, void* flow) {
    pthread_mutex_lock(&lq->lock);
    uint64_t t = lq->tail;
    if (t - lq->head >= LOCAL_CAP) {
        pthread_mutex_unlock(&lq->lock);
        return false;
    }
    int64_t at = (int64_t)(t & LOCAL_MASK) * 4;
    CSRT_DIRTY_BEFORE(words(lq->items) + at, 4 * sizeof(void*));
    words(lq->items)[at] = (void*)kind;
    words(lq->items)[at + 1] = a;
    words(lq->items)[at + 2] = b;
    words(lq->items)[at + 3] = flow;
    CSRT_DIRTY_AFTER(words(lq->items) + at, 4 * sizeof(void*));
    __atomic_store_n(&lq->tail, t + 1, __ATOMIC_RELEASE);
    __atomic_fetch_add(&s_local_total, 1, __ATOMIC_SEQ_CST);
    pthread_mutex_unlock(&lq->lock);
    maybe_wake_for_local_seq();
    return true;
}

static bool local_pop(LocalQueue* lq, intptr_t* kind, void** a, void** b, void** flow, bool* has_more) {
    if (local_count_approx(lq) == 0) return false;
    pthread_mutex_lock(&lq->lock);
    uint64_t t = lq->tail, h = lq->head;
    if (t == h) {
        pthread_mutex_unlock(&lq->lock);
        return false;
    }
    t--;
    int64_t at = (int64_t)(t & LOCAL_MASK) * 4;
    *kind = (intptr_t)words(lq->items)[at];
    *a = words(lq->items)[at + 1];
    *b = words(lq->items)[at + 2];
    *flow = words(lq->items)[at + 3];
    words(lq->items)[at + 1] = words(lq->items)[at + 2] = words(lq->items)[at + 3] = NULL;
    __atomic_fetch_sub(&s_local_total, 1, __ATOMIC_RELAXED);
    __atomic_store_n(&lq->tail, t, __ATOMIC_RELEASE);
    __atomic_store_n(&lq->completed, lq->completed + 1, __ATOMIC_RELAXED);
    *has_more = t > h;
    pthread_mutex_unlock(&lq->lock);
    return true;
}

static bool try_steal(int self_id, int* cursor, intptr_t* kind, void** a, void** b, void** flow, bool* busy_out, bool blocking) {
    if (busy_out) *busy_out = false;
    if (__atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) <= 0) return false;
    int n = __atomic_load_n(&s_cfg.local_count, __ATOMIC_ACQUIRE);
    if (n > MAX_WORKERS) n = MAX_WORKERS;
    if (n <= 1) return false;
    int start = *cursor % n;
    for (int i = 0; i < n; i++) {
        int idx = (start + i) % n;
        if (idx == self_id) continue;
        LocalQueue* v = &s_local_queues[idx];
        if (!__atomic_load_n(&v->ready, __ATOMIC_ACQUIRE) || local_count_approx(v) == 0) continue;
        if (blocking) pthread_mutex_lock(&v->lock);
        else if (pthread_mutex_trylock(&v->lock) != 0) {
            if (busy_out) *busy_out = true;
            continue;
        }
        uint64_t h = v->head, t = v->tail;
        if (t != h) {
            int64_t at = (int64_t)(h & LOCAL_MASK) * 4;
            *kind = (intptr_t)words(v->items)[at];
            *a = words(v->items)[at + 1];
            *b = words(v->items)[at + 2];
            *flow = words(v->items)[at + 3];
            words(v->items)[at + 1] = words(v->items)[at + 2] = words(v->items)[at + 3] = NULL;
            __atomic_fetch_sub(&s_local_total, 1, __ATOMIC_RELAXED);
            __atomic_store_n(&v->head, h + 1, __ATOMIC_RELEASE);
            pthread_mutex_unlock(&v->lock);
            if (self_id >= 0 && self_id < MAX_WORKERS) {
                LocalQueue* self_lq = &s_local_queues[self_id];
                __atomic_store_n(&self_lq->completed, self_lq->completed + 1, __ATOMIC_RELAXED);
            }
            *cursor = (idx + 1) % n;
            return true;
        }
        pthread_mutex_unlock(&v->lock);
    }
    return false;
}
#else
static int64_t total_completed_locked(void) { return s_dequeued; }
static int pool_start_locked(void) {
    __atomic_store_n(&s_pool_started, true, __ATOMIC_RELEASE);
    return 0;
}
#endif

static __attribute__((noinline, cold)) bool enqueue_grow_locked(int init_workers, bool start_timer) {
    csrt_Array* spare = NULL;
    for (;;) {
        int64_t cap = s_queue ? s_queue->length / 4 : 0;
        if (s_qcount < cap) return true;
        int64_t ncap = cap ? cap * 2 : 64;
        if (!spare || spare->length < ncap * 4) {
            pthread_mutex_unlock(&s_qlock);
            spare = csrt_new_array(sizeof(void*), ncap * 4);
            if (!spare) {
#ifdef __wasi__
                (void)init_workers; (void)start_timer;
#else
                if (init_workers > 0 || start_timer) spawn_workers_unlocked(init_workers, start_timer);
#endif
                return false;  // wasm32: OOM throw returns (CSRT_THROWS)
            }
            pthread_mutex_lock(&s_qlock);
            continue;
        }
        if (s_qcount > 0) {
            CSRT_DIRTY_BEFORE(spare->data, (size_t)s_qcount * 4 * sizeof(void*));
            for (int64_t i = 0; i < s_qcount; i++) {
                int64_t from = ((s_qhead + i) & (cap - 1)) * 4;
                memcpy(words(spare) + i * 4, words(s_queue) + from, 4 * sizeof(void*));
            }
            CSRT_DIRTY_AFTER(spare->data, (size_t)s_qcount * 4 * sizeof(void*));
        }
        s_queue = spare;
        s_qhead = 0;
        return true;
    }
}

static void enqueue_flow_opts(intptr_t kind, void* a, void* b, void* flow, bool prefer_local) {
#ifndef __wasi__
    if (prefer_local && tl_worker_id >= 0) {
        if (local_push(&s_local_queues[tl_worker_id], kind, a, b, flow)) return;
    }
    if (__atomic_load_n(&s_handoff.state, __ATOMIC_RELAXED) == HO_ARMED
        && __atomic_load_n(&s_pool_started, __ATOMIC_ACQUIRE)) {
        int expected = HO_ARMED;
        if (__atomic_compare_exchange_n(&s_handoff.state, &expected, HO_CLAIMED, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
            s_handoff.kind = kind;
            s_handoff.a = a;
            s_handoff.b = b;
            s_handoff.flow = flow;
#if defined(CSRT_GC_CONCURRENT) && !defined(CSRT_GC_NURSERY_DEFAULT)
            if (csrt_gc_marking) {
                if (a) csrt_gc_log(a);
                if (b) csrt_gc_log(b);
                if (flow) csrt_gc_log(flow);
            }
#endif
            __atomic_store_n(&s_handoff.state, HO_READY, __ATOMIC_RELEASE);
            return;
        }
    }
#else
    (void)prefer_local;
#endif
    int init_workers = 0;
    bool start_timer = false;
    pthread_mutex_lock(&s_qlock);
    if (__builtin_expect(!s_pool_started, 0)) {
        init_workers = pool_start_locked();
#ifndef __wasi__
        start_timer = true;
#endif
    }
    int64_t cap = s_queue ? s_queue->length / 4 : 0;
    if (__builtin_expect(s_qcount >= cap, 0)) {
        if (!enqueue_grow_locked(init_workers, start_timer)) return;
        cap = s_queue->length / 4;
    }
    int64_t at = ((s_qhead + s_qcount) & (cap - 1)) * 4;
    CSRT_DIRTY_BEFORE(words(s_queue) + at, 4 * sizeof(void*));
    words(s_queue)[at] = (void*)kind;
    words(s_queue)[at + 1] = a;
    words(s_queue)[at + 2] = b;
    words(s_queue)[at + 3] = flow;
    CSRT_DIRTY_AFTER(words(s_queue) + at, 4 * sizeof(void*));
    __atomic_store_n(&s_qcount, s_qcount + 1, __ATOMIC_SEQ_CST);
#ifdef __wasi__
    (void)init_workers; (void)start_timer;
    pthread_mutex_unlock(&s_qlock);
#else
    bool spawn = false;
    Sleeper* sleeper = wake_worker_locked(&spawn);
    if (!sleeper && !spawn && s_wake.idle == 0 && s_wake.waking == 0 && s_wake.spinning == 0 && s_workers - s_blocked <= 0 && s_workers < MAX_WORKERS) {
        __atomic_store_n(&s_workers, s_workers + 1, __ATOMIC_RELAXED);
        spawn = true;
    }
    unlock_and_signal(sleeper);
    if (__builtin_expect(init_workers > 0 || spawn || start_timer, 0))
        spawn_workers_unlocked(init_workers + (spawn ? 1 : 0), start_timer);
#endif
}

/// Queues work to the global FIFO queue with the specified execution-context flow.
static void enqueue_flow(intptr_t kind, void* a, void* b, void* flow) { enqueue_flow_opts(kind, a, b, flow, false); }

/// Queues work with the calling code's execution-context flow.
static void enqueue(intptr_t kind, void* a, void* b) { enqueue_flow_opts(kind, a, b, csrt_flow_capture(), false); }

static bool dequeue_locked(intptr_t* kind, void** a, void** b, void** flow) {
    if (s_qcount == 0) return false;
    int64_t cap = s_queue->length / 4;
    int64_t at = s_qhead * 4;
    *kind = (intptr_t)words(s_queue)[at];
    *a = words(s_queue)[at + 1];
    *b = words(s_queue)[at + 2];
    *flow = words(s_queue)[at + 3];
    words(s_queue)[at + 1] = words(s_queue)[at + 2] = words(s_queue)[at + 3] = NULL;
    s_qhead = (s_qhead + 1) & (cap - 1);
    __atomic_store_n(&s_qcount, s_qcount - 1, __ATOMIC_RELAXED);
    s_dequeued++;
    return true;
}

static void run_item(intptr_t kind, void* a, void* b);

#ifndef __wasi__
#if CSRT_HAS_RUNTIME_EVENTS
// The Threading keyword's thread-pool events (#455, ADR 0024's addendum): ThreadPoolWorkerThreadStart when a worker starts,
// ThreadPoolWorkerThreadWait when one runs out of work and sleeps (counts: active and retired workers),
// ThreadPoolMinMaxThreads when the pool starts (ThreadPool.GetMinThreads' and GetMaxThreads' values, as .NET's pool reports them).
static void pool_worker_event(uint32_t id, int active) {
    if (!CSRT_EVENTS_ON(CSRT_EV_KW_THREADING, CSRT_EV_LEVEL_INFORMATIONAL)) return;
    CsrtEvPayload p = { .length = 0 };
    csrt_ev_u32(&p, (uint32_t)(active > 0 ? active : 0));
    csrt_ev_u32(&p, (uint32_t)__atomic_load_n(&s_retired_workers, __ATOMIC_RELAXED));
    csrt_ev_u16(&p, 0);
    csrt_ev_write(id, CSRT_EV_KW_THREADING, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
}
#endif

void csrt_os_thread_name(const char* name);
bool* csrt_thread_mark_threadpool(void);  // threads.c
void csrt_thread_threadpool_reset(void);

static inline void note_active_worker(void* self, bool count_solo) {
    if (__atomic_load_n(&s_solo.last_worker, __ATOMIC_RELAXED) == self) {
        if (count_solo) {
            int streak = __atomic_load_n(&s_solo.solo_streak, __ATOMIC_RELAXED);
            if (streak < 16) __atomic_store_n(&s_solo.solo_streak, streak + 1, __ATOMIC_RELAXED);
        }
    } else {
        __atomic_store_n(&s_solo.last_worker, self, __ATOMIC_RELAXED);
        __atomic_store_n(&s_solo.solo_streak, 1, __ATOMIC_RELAXED);
    }
}

static bool steal_with_retry(int self_id, int* cursor, intptr_t* kind, void** a, void** b, void** flow) {
    bool busy = false;
    for (int retries = 0;; retries++) {
        bool blocking = retries >= 32;
        if (try_steal(self_id, cursor, kind, a, b, flow, &busy, blocking)) return true;
        if (!busy || blocking) return false;
        if (retries < 8) pool_cpu_relax();
        else sched_yield();
    }
}

static void init_sleeper_cond(pthread_cond_t* cond) {
#if defined(__APPLE__) || defined(_WIN32)
    pthread_cond_init(cond, NULL);
#else
    pthread_condattr_t attr;
    pthread_condattr_init(&attr);
    pthread_condattr_setclock(&attr, CLOCK_MONOTONIC);
    pthread_cond_init(cond, &attr);
    pthread_condattr_destroy(&attr);
#endif
}

static int sleeper_timedwait_locked(pthread_cond_t* cond, int64_t wait_ms) {
#if defined(__APPLE__) || defined(_WIN32)
    struct timespec relative = { (time_t)(wait_ms / 1000), (long)(wait_ms % 1000) * 1000000 };
    return pthread_cond_timedwait_relative_np(cond, &s_qlock, &relative);
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    ts.tv_sec += wait_ms / 1000;
    ts.tv_nsec += (wait_ms % 1000) * 1000000;
    if (ts.tv_nsec >= 1000000000) { ts.tv_sec++; ts.tv_nsec -= 1000000000; }
    return pthread_cond_timedwait(cond, &s_qlock, &ts);
#endif
}

static void unlink_sleeper_locked(Sleeper* target) {
    for (Sleeper** pp = &s_sleepers; *pp; pp = &(*pp)->next) {
        if (*pp == target) {
            *pp = target->next;
            target->next = NULL;
            return;
        }
    }
}

static int acquire_local_queue_slot(LocalQueue** out_lq) {
    int id = -1;
    bool need_init = false;
    pthread_mutex_lock(&s_qlock);
    for (int w = 0; w < (MAX_WORKERS + 63) / 64; w++) {
        uint64_t free_mask = ~s_lq_used[w];
        if (free_mask) {
            int bit = __builtin_ctzll(free_mask);
            int cand = w * 64 + bit;
            if (cand < MAX_WORKERS) {
                s_lq_used[w] |= 1ULL << bit;
                id = cand;
                need_init = !s_local_queues[id].inited;
            }
            break;
        }
    }
    pthread_mutex_unlock(&s_qlock);
    if (id < 0) {
        *out_lq = NULL;
        return -1;
    }
    LocalQueue* lq = &s_local_queues[id];
    if (need_init) {
        csrt_Array* items = csrt_new_array(sizeof(void*), LOCAL_CAP * 4);
        pthread_mutex_init(&lq->lock, NULL);
        lq->items = items;
        lq->inited = true;
        __atomic_store_n(&lq->ready, true, __ATOMIC_RELEASE);
    }
    pthread_mutex_lock(&s_qlock);
    if (id + 1 > s_cfg.local_count)
        __atomic_store_n(&s_cfg.local_count, id + 1, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&s_qlock);
    *out_lq = lq;
    return id;
}

static void worker_loop(void) {
    tl_worker = true;
    LocalQueue* self_lq = NULL;
    int self_id = acquire_local_queue_slot(&self_lq);
    tl_worker_id = self_id;
    int steal_cursor = self_id >= 0 ? self_id + 1 : 0;
    int local_streak = 0;
    bool* dirty = csrt_thread_mark_threadpool();  // Thread.IsThreadPoolThread, Name, IsBackground
    csrt_os_thread_name(".NET TP Worker");
#if CSRT_HAS_RUNTIME_EVENTS
    pool_worker_event(CSRT_EV_TP_WORKER_START, __atomic_load_n(&s_workers, __ATOMIC_RELAXED) - __atomic_load_n(&s_wake.idle, __ATOMIC_RELAXED));
#endif
    Sleeper self = { 0 };
    init_sleeper_cond(&self.cond);
    for (;;) {
        intptr_t kind; void* a; void* b; void* flow;
        bool has_more_local = false;
        if (self_lq && (local_streak < LOCAL_FAIRNESS_CAP || __atomic_load_n(&s_qcount, __ATOMIC_RELAXED) == 0)
            && local_pop(self_lq, &kind, &a, &b, &flow, &has_more_local)) {
            local_streak++;
            note_active_worker(&self, false);
            if (has_more_local && __atomic_load_n(&s_wake.idle, __ATOMIC_ACQUIRE) > 0) maybe_wake_for_local();
            csrt_tl_flow = flow;
            run_item(kind, a, b);
            if (*dirty) csrt_thread_threadpool_reset();
            csrt_tl_flow = NULL;
            a = b = flow = NULL;
            continue;
        }
        local_streak = 0;
        bool got = false;
        if (__atomic_load_n(&s_qcount, __ATOMIC_ACQUIRE) > 0) {
            pthread_mutex_lock(&s_qlock);
            got = dequeue_locked(&kind, &a, &b, &flow);
            if (got) {
                note_active_worker(&self, true);
                bool spawn = false;
                Sleeper* w = wake_worker_locked(&spawn);
                unlock_and_signal(w);
                if (spawn) spawn_workers_unlocked(1, false);
                goto run_work;
            }
            pthread_mutex_unlock(&s_qlock);
        }
        if (self_lq && local_count_approx(self_lq) > 0) continue;
        if (try_steal(self_id, &steal_cursor, &kind, &a, &b, &flow, NULL, false)) {
            note_active_worker(&self, false);
            if (__atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) > 0) maybe_wake_for_local();
            goto run_work;
        }
        bool poll = true;
#ifdef _WIN32
        bool in_port = tl_bulk;  // what this worker waits for next is most likely another bulk completion
        tl_bulk = false;
        poll = !in_port;
#endif
        bool already_spun = false;
        int w_total = __atomic_load_n(&s_workers, __ATOMIC_RELAXED);
        int w_idle = __atomic_load_n(&s_wake.idle, __ATOMIC_RELAXED);
        int w_blocked = __atomic_load_n(&s_blocked, __ATOMIC_RELAXED);
        int w_spin = __atomic_load_n(&s_wake.spinning, __ATOMIC_RELAXED);
        int w_wake = __atomic_load_n(&s_wake.waking, __ATOMIC_RELAXED);
        int other_active_approx = w_total - w_idle - w_blocked - w_spin - w_wake - 1;
        bool cpus_busy_approx = other_active_approx + 1 >= s_cfg.cpus && __atomic_load_n(&s_solo.solo_streak, __ATOMIC_RELAXED) < 16;
        if (poll && !cpus_busy_approx && s_cfg.spin_ns > 0 && w_wake == 0
            && __atomic_load_n(&s_handoff.state, __ATOMIC_RELAXED) == HO_IDLE) {
            int expected = HO_IDLE;
            if (__atomic_compare_exchange_n(&s_handoff.state, &expected, HO_ARMED, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED)) {
                int64_t budget = __atomic_load_n(&s_pool_spin_budget_ns, __ATOMIC_RELAXED);
                int64_t deadline = now_ns() + budget;
                bool got_handoff = false;
                bool timed_out = false;
                for (int i = 1;; i++) {
                    int st = __atomic_load_n(&s_handoff.state, __ATOMIC_ACQUIRE);
                    if (st != HO_ARMED) { got_handoff = true; break; }
                    if (__atomic_load_n(&s_qcount, __ATOMIC_ACQUIRE) > 0 || __atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) > 0) break;
                    if ((i & 31) == 0 && now_ns() >= deadline) { timed_out = true; break; }
                    pool_cpu_relax();
                }
                if (!got_handoff) {
                    int armed = HO_ARMED;
                    if (!__atomic_compare_exchange_n(&s_handoff.state, &armed, HO_IDLE, false, __ATOMIC_SEQ_CST, __ATOMIC_ACQUIRE))
                        got_handoff = true;
                }
                if (got_handoff) {
                    while (__atomic_load_n(&s_handoff.state, __ATOMIC_ACQUIRE) != HO_READY) pool_cpu_relax();
                    kind = s_handoff.kind;
                    a = s_handoff.a;
                    b = s_handoff.b;
                    flow = s_handoff.flow;
                    s_handoff.a = s_handoff.b = s_handoff.flow = NULL;
                    __atomic_store_n(&s_handoff.state, HO_IDLE, __ATOMIC_SEQ_CST);
                    __atomic_store_n(&s_pool_spin_budget_ns, s_cfg.spin_ns, __ATOMIC_RELAXED);
                    if (self_lq) __atomic_store_n(&self_lq->completed, self_lq->completed + 1, __ATOMIC_RELAXED);
                    else __atomic_fetch_add(&s_handoff_completed, 1, __ATOMIC_RELAXED);
                    note_active_worker(&self, true);
                    // A producer may have observed HO_ARMED as spinning and suppressed waking a
                    // sleeper right before another producer claimed s_handoff; re-check after HO_IDLE.
                    if (__atomic_load_n(&s_qcount, __ATOMIC_SEQ_CST) > 0 || __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST) > 0)
                        maybe_wake_for_local_seq();
                    goto run_work;
                }
                if (timed_out) {
                    already_spun = true;
                    if (budget > s_cfg.spin_ns / 16)
                        __atomic_store_n(&s_pool_spin_budget_ns, budget / 2, __ATOMIC_RELAXED);
                } else {
                    continue;
                }
            }
        }
        pthread_mutex_lock(&s_qlock);
        bool locked = true;
        got = dequeue_locked(&kind, &a, &b, &flow);
        if (!got && self_lq && local_count_approx(self_lq) > 0) {
            pthread_mutex_unlock(&s_qlock);
            continue;
        }
        // One idle worker at a time polls: it takes the next item, and the others sleep. When every idle
        // worker polled, a start-up that hands each of 10,000 database replies to the pool kept all the
        // server's CPUs spinning for the one that worked (TechEmpower's start-up 0.63 -> 1.4 s).
        // Do not busy-spin when active workers already cover all CPUs on concurrent multi-worker workloads
        // (avoids starving epoll on 2-CPU hosts under concurrent connections), while keeping adaptive
        // pause-polling for solo-worker sequential/roundtrip patterns where one worker stays blocked
        // outside the pool (SAEA). When CPUs are busy or another worker is already polling, yield briefly
        // instead of parking immediately in pthread_cond_wait: sched_yield hands the CPU directly to the
        // I/O poller (.NET Sockets) and catches the next work batch without a futex sleep/wake cycle.
        int handoff_busy = __atomic_load_n(&s_handoff.state, __ATOMIC_RELAXED) != HO_IDLE ? 1 : 0;
        int other_active = s_workers - s_wake.idle - s_blocked - s_wake.spinning - s_wake.waking - handoff_busy - 1;
        bool cpus_busy = other_active + 1 >= s_cfg.cpus && __atomic_load_n(&s_solo.solo_streak, __ATOMIC_RELAXED) < 16;
        if (!got && !already_spun && !handoff_busy && poll && s_cfg.spin_ns > 0 && s_wake.waking == 0 && s_pausing == 0 && s_wake.spinning < s_cfg.cpus) {
            bool pause_spin = !cpus_busy;
            __atomic_store_n(&s_wake.spinning, s_wake.spinning + 1, __ATOMIC_RELEASE);
            if (pause_spin) s_pausing++;
            int64_t budget = __atomic_load_n(&s_pool_spin_budget_ns, __ATOMIC_RELAXED);
            pthread_mutex_unlock(&s_qlock);
            bool found = true;
            if (pause_spin) {
                int64_t deadline = now_ns() + budget;
                for (int i = 1; __atomic_load_n(&s_qcount, __ATOMIC_RELAXED) == 0 && __atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) == 0; i++) {
                    pool_cpu_relax();
                    if ((i & 31) == 0 && now_ns() >= deadline) { found = false; break; }
                }
            } else {
#ifdef __clang__
#pragma clang loop unroll(disable)
#endif
                for (int i = 0; i < 16 && __atomic_load_n(&s_qcount, __ATOMIC_RELAXED) == 0 && __atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) == 0; i++)
                    sched_yield();
            }
            bool stole = false;
            if (__atomic_load_n(&s_qcount, __ATOMIC_ACQUIRE) == 0 && __atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE) > 0)
                stole = try_steal(self_id, &steal_cursor, &kind, &a, &b, &flow, NULL, false);
            pthread_mutex_lock(&s_qlock);
            if (pause_spin) s_pausing--;
            __atomic_store_n(&s_wake.spinning, s_wake.spinning - 1, __ATOMIC_SEQ_CST);
            got = stole || dequeue_locked(&kind, &a, &b, &flow);
            if (pause_spin) {
                if (got && found) __atomic_store_n(&s_pool_spin_budget_ns, s_cfg.spin_ns, __ATOMIC_RELAXED);
                else if (!found && budget > s_cfg.spin_ns / 16) __atomic_store_n(&s_pool_spin_budget_ns, budget / 2, __ATOMIC_RELAXED);
            }
        }
        int64_t sleep_start = 0;
        while (!got) {
            if (!sleep_start && s_cfg.spin_ns > 0 && __atomic_load_n(&s_pool_spin_budget_ns, __ATOMIC_RELAXED) < s_cfg.spin_ns) sleep_start = now_ns();
            __atomic_store_n(&s_wake.idle, s_wake.idle + 1, __ATOMIC_SEQ_CST);
            // Dekker check against local_push/local_pop: either the producer sees s_wake.idle > 0
            // after local_push's SEQ_CST increment, or we see s_local_total > 0 and unlock to steal.
            if (__atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST) > 0) {
                __atomic_store_n(&s_wake.idle, s_wake.idle - 1, __ATOMIC_RELAXED);
                pthread_mutex_unlock(&s_qlock);
                if (steal_with_retry(self_id, &steal_cursor, &kind, &a, &b, &flow)) {
                    got = true;
                    locked = false;
                    break;
                }
                pthread_mutex_lock(&s_qlock);
                got = dequeue_locked(&kind, &a, &b, &flow);
                continue;
            }
#if CSRT_HAS_RUNTIME_EVENTS
            pool_worker_event(CSRT_EV_TP_WORKER_WAIT, s_workers - s_wake.idle);
#endif
#ifdef _WIN32
            if (in_port) {
                s_port_idle++;
                pthread_mutex_unlock(&s_qlock);
                bool packet = s_port->wait(&a, &b);
                pthread_mutex_lock(&s_qlock);
                s_port_idle--;
                __atomic_store_n(&s_wake.idle, s_wake.idle - 1, __ATOMIC_RELAXED);
                if (packet) {
                    kind = K_IO;
                    flow = NULL;
                    s_dequeued++;
                    got = true;
                } else {
                    __atomic_store_n(&s_wakes, s_wakes - 1, __ATOMIC_RELAXED);
                    got = dequeue_locked(&kind, &a, &b, &flow);
                    if (!got && __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST) > 0) {
                        pthread_mutex_unlock(&s_qlock);
                        if (steal_with_retry(self_id, &steal_cursor, &kind, &a, &b, &flow)) {
                            got = true;
                            locked = false;
                            break;
                        }
                        pthread_mutex_lock(&s_qlock);
                        got = dequeue_locked(&kind, &a, &b, &flow);
                    }
                }
                continue;
            }
#endif
            self.woken = false;
            self.next = s_sleepers;
            s_sleepers = &self;
            bool timed_out = false;
            int64_t retire_deadline = 0;
            while (!self.woken) {
                if (s_workers > s_cfg.min_workers && s_cfg.retire_ms > 0) {
                    if (!retire_deadline) retire_deadline = now_ms() + s_cfg.retire_ms;
                    int64_t rem = retire_deadline - now_ms();
                    if (rem <= 0 || sleeper_timedwait_locked(&self.cond, rem) == ETIMEDOUT) {
                        if (!self.woken) { timed_out = true; break; }
                    }
                } else {
                    retire_deadline = 0;
                    pthread_cond_wait(&self.cond, &s_qlock);
                }
            }
            if (timed_out) {
                unlink_sleeper_locked(&self);
                __atomic_store_n(&s_wake.idle, s_wake.idle - 1, __ATOMIC_SEQ_CST);
                if (s_workers > s_cfg.min_workers && s_qcount == 0
                    && __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST) == 0
                    && (!self_lq || local_count_approx(self_lq) == 0)) {
                    __atomic_store_n(&s_workers, s_workers - 1, __ATOMIC_RELEASE);
                    s_retired_workers++;
                    if (self_id >= 0) s_lq_used[self_id >> 6] &= ~(1ULL << (self_id & 63));
                    void* self_ptr = &self;
                    __atomic_compare_exchange_n(&s_solo.last_worker, &self_ptr, NULL, false, __ATOMIC_RELAXED, __ATOMIC_RELAXED);
                    pthread_mutex_unlock(&s_qlock);
                    pthread_cond_destroy(&self.cond);
                    tl_worker = false;
                    tl_worker_id = -1;
                    return;
                }
            } else {
                __atomic_store_n(&s_wake.waking, s_wake.waking - 1, __ATOMIC_SEQ_CST);
            }
            got = dequeue_locked(&kind, &a, &b, &flow);
            if (!got && __atomic_load_n(&s_local_total, __ATOMIC_SEQ_CST) > 0) {
                pthread_mutex_unlock(&s_qlock);
                if (steal_with_retry(self_id, &steal_cursor, &kind, &a, &b, &flow)) {
                    got = true;
                    locked = false;
                    break;
                }
                pthread_mutex_lock(&s_qlock);
                got = dequeue_locked(&kind, &a, &b, &flow);
            }
        }
        if (locked) {
            if (sleep_start && !cpus_busy && now_ns() - sleep_start < s_cfg.spin_ns) __atomic_store_n(&s_pool_spin_budget_ns, s_cfg.spin_ns, __ATOMIC_RELAXED);
            note_active_worker(&self, true);
            // More work than this thread takes and nobody polling for it: wake the next sleeper after unlocking.
            bool spawn = false;
            Sleeper* w = wake_worker_locked(&spawn);
            unlock_and_signal(w);
            if (spawn) spawn_workers_unlocked(1, false);
        } else {
            note_active_worker(&self, false);
            maybe_wake_for_local_seq();
        }
    run_work:
        csrt_tl_flow = flow;
        run_item(kind, a, b);
        if (*dirty) csrt_thread_threadpool_reset();
        csrt_tl_flow = NULL;
        a = b = flow = NULL;  // don't keep finished work reachable from this stack
    }
}

static void timer_loop(void);
static void pool_enter_blocking_wait(void);
static void pool_leave_blocking_wait(void);
extern void (*csrt_pool_blocking_enter_hook)(void);
extern void (*csrt_pool_blocking_leave_hook)(void);

static __attribute__((noinline, cold)) void spawn_workers_unlocked(int count, bool start_timer) {
    int failed = 0;
    for (int i = 0; i < count; i++) {
        if (!csrt_start_background_thread(worker_loop)) failed++;
    }
    if (failed > 0) {
        pthread_mutex_lock(&s_qlock);
        __atomic_store_n(&s_workers, s_workers - failed, __ATOMIC_RELAXED);
        pthread_mutex_unlock(&s_qlock);
    }
    if (start_timer && !csrt_start_background_thread(timer_loop))
        async_fail("csharpc: could not start the timer thread.");
}

static __attribute__((noinline, cold)) int pool_start_locked(void) {
    __atomic_store_n(&s_pool_started, true, __ATOMIC_RELEASE);
    int n = csrt_processor_count();
    s_cfg.cpus = n;
    // 100 us: longer than a futex sleep + wake round trip on a VM (30 us was that), and than a
    // database round trip on a local network, so the worker that will run a query's continuation is
    // usually still polling when the reply arrives instead of asleep (TechEmpower's /db at 16-32
    // connections made about one more context switch per query than NativeAOT). CSRT_POOL_SPIN_US
    // overrides it.
    const char* spin = getenv("CSRT_POOL_SPIN_US");
    s_cfg.spin_ns = n > 1 ? (spin && atol(spin) >= 0 ? (int64_t)atol(spin) * 1000 : 100000) : 0;
    __atomic_store_n(&s_pool_spin_budget_ns, s_cfg.spin_ns, __ATOMIC_RELAXED);
#if CSRT_HAS_RUNTIME_EVENTS
    if (CSRT_EVENTS_ON(CSRT_EV_KW_THREADING, CSRT_EV_LEVEL_INFORMATIONAL)) {
        CsrtEvPayload p = { .length = 0 };
        csrt_ev_u16(&p, (uint16_t)n);  // MinWorkerThreads: one per processor (ThreadPool.GetMinThreads)
        csrt_ev_u16(&p, 32767);        // MaxWorkerThreads: .NET's portable pool's default
        csrt_ev_u16(&p, 1);            // MinIOCompletionThreads
        csrt_ev_u16(&p, 1000);         // MaxIOCompletionThreads
        csrt_ev_u16(&p, 0);
        csrt_ev_write(CSRT_EV_TP_MIN_MAX, CSRT_EV_KW_THREADING, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
    }
#endif
    if (n < 2) n = 2;
    if (n > MAX_WORKERS) n = MAX_WORKERS;
    s_cfg.min_workers = n;
    const char* retire = getenv("CSRT_POOL_RETIRE_MS");
    s_cfg.retire_ms = retire && atoll(retire) >= 0 ? (int64_t)atoll(retire) : 20000;
    // Publish blocking-wait hooks before any worker thread can be spawned (#1128).
    __atomic_store_n(&csrt_pool_blocking_enter_hook, pool_enter_blocking_wait, __ATOMIC_RELEASE);
    __atomic_store_n(&csrt_pool_blocking_leave_hook, pool_leave_blocking_wait, __ATOMIC_RELEASE);
    __atomic_store_n(&s_workers, s_workers + n, __ATOMIC_RELAXED);
    return n;
}
#endif

// ---------------------------------------------------------------------------------------------
// Tasks
// ---------------------------------------------------------------------------------------------
/// A coroutine frame: LLVM writes its own header (the resume and destroy functions) at the start of the
/// memory it gets, so the frame lives one word after the object's method-table pointer. Handing LLVM
/// the object itself would overwrite that word, and the collector would read a method table's flags
/// from the resume function's code: frames whose code bytes happen to say "no references" were never
/// scanned, and everything only they kept alive (the tasks they await) was swept while still in use.
/// The frame pointer is an interior pointer, which the conservative collector maps to its object. The
/// offset and rounding to 16 keep the frame 16-byte aligned (multiple-of-16 allocations stay 16-byte
/// aligned in gc.c), as optimized code may assume of its spills.
#define CORO_FRAME_OFFSET 16
void* csrt_coro_alloc(int64_t size) {
    int64_t total = (size + CORO_FRAME_OFFSET + 15) & ~(int64_t)15;
    void* frame = csrt_alloc(&csrt_CoroFrame_MT.header, total);
#if defined(CSRT_GC_NURSERY_DEFAULT) || (defined(CSRT_GC_CONCURRENT) && !defined(__wasi__))
    // LLVM's coroutine lowering spills locals into the frame with plain stores (after csharpc's write
    // barriers were placed): every minor collection scans the frame instead (gc.c, "remembered").
    csrt_gc_remember(frame);
#endif
#if defined(CSRT_GC_CONCURRENT) && !defined(__wasi__)
    csrt_gc_frame_enter(frame);  // the coroutine's first run; exited when it first suspends (gc.c)
#endif
    return (uint8_t*)frame + CORO_FRAME_OFFSET;
}

/// A task, or an object of a class deriving from TaskCompletionSource (laid out over csrt_Task, whose
/// method table chains to csrt_Task_MT: the compiler's ModuleCodeGen.TaskSources.cs).
static inline bool is_task_mt(const csrt_MethodTable* mt) {
    for (; mt; mt = mt->base)
        if (mt == &csrt_Task_MT.header) return true;
    return false;
}

#if defined(CSRT_GC_NURSERY_DEFAULT) || (defined(CSRT_GC_CONCURRENT) && !defined(__wasi__))
/// The objects csrt_gc_remember is called for: iterator frames and tasks (an async method's frame is
/// inside its task; other tasks are scanned too, which is only conservative).
bool csrt_gc_remembered_object(const void* obj) {
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)obj;
    if (!mt) return false;
    // A Task<T> carries its own table, derived from csrt_Task_MT (compiler: ModuleCodeGen.TaskTypes.cs).
    return mt == &csrt_CoroFrame_MT.header || mt == &csrt_Task_MT.header || mt->base == &csrt_Task_MT.header;
}
#endif

/// An async method's task and coroutine frame in one object: the task (method table first, so the
/// object is a Task), then its payload, then the frame at the next 16-byte boundary. The frame pointer
/// is an interior pointer of the task, so the frame lives exactly as long as the task does.
#ifdef CSRT_ALLOC_PROFILE
// Task allocation sites (profiling builds, -DCSRT_ALLOC_PROFILE, printed at exit with CSRT_GC_STATS=1):
// the return address of each csrt_task_new / csrt_coro_alloc_task call, counted in a lock-free table, as
// offsets from the executable's start (`nm` on the unstripped binary names them). Tasks are most of what
// a server allocates and share one method table, so the by-type profile can't tell them apart.
#define SITE_SLOTS 4096
static struct { uintptr_t site; uint64_t count; } s_task_sites[SITE_SLOTS];
extern char __executable_start[];

static void note_task_site(void* address) {
    uintptr_t site = (uintptr_t)address;
    for (size_t i = (site * 0x9E3779B97F4A7C15ull) >> 52, n = 0; n < SITE_SLOTS; i = (i + 1) & (SITE_SLOTS - 1), n++) {
        uintptr_t seen = __atomic_load_n(&s_task_sites[i].site, __ATOMIC_RELAXED);
        if (seen == 0 && __atomic_compare_exchange_n(&s_task_sites[i].site, &seen, site, false, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) seen = site;
        if (seen == site) { __atomic_fetch_add(&s_task_sites[i].count, 1, __ATOMIC_RELAXED); return; }
    }
}

void csrt_task_sites_print(void) {
    fprintf(stderr, "csrt gc: task allocation sites (top 40; return address - __executable_start):\n");
    for (int n = 0; n < 40; n++) {
        size_t best = SITE_SLOTS;
        for (size_t i = 0; i < SITE_SLOTS; i++)
            if (s_task_sites[i].count && (best == SITE_SLOTS || s_task_sites[i].count > s_task_sites[best].count)) best = i;
        if (best == SITE_SLOTS) break;
        fprintf(stderr, "  %12llu  0x%llx\n", (unsigned long long)s_task_sites[best].count,
                (unsigned long long)(s_task_sites[best].site - (uintptr_t)__executable_start));
        s_task_sites[best].count = 0;
    }
}
#define CSRT_TASK_SITE() note_task_site(__builtin_return_address(0))
#define CSRT_PROFILED_ALLOCATOR __attribute__((noinline))
#else
#define CSRT_TASK_SITE() ((void)0)
#define CSRT_PROFILED_ALLOCATOR
#endif

CSRT_PROFILED_ALLOCATOR void* csrt_coro_alloc_task(int64_t size, int32_t payload_size, csrt_Task** task) {
    CSRT_TASK_SITE();
    int64_t head = ((int64_t)sizeof(csrt_Task) + (payload_size > 0 ? payload_size : 0) + 15) & ~(int64_t)15;
    int64_t total = (head + size + 15) & ~(int64_t)15;
    csrt_Task* t = csrt_alloc(&csrt_Task_MT.header, total);
#if defined(CSRT_GC_NURSERY_DEFAULT) || (defined(CSRT_GC_CONCURRENT) && !defined(__wasi__))
    csrt_gc_remember(t);  // the frame part: see csrt_coro_alloc
#endif
#if defined(CSRT_GC_CONCURRENT) && !defined(__wasi__)
    csrt_gc_frame_enter(t);
#endif
    t->payload_size = payload_size;
    *task = t;
    return (uint8_t*)t + head;
}

CSRT_PROFILED_ALLOCATOR csrt_Task* csrt_task_new(int32_t payload_size) {
    CSRT_TASK_SITE();
    csrt_Task* t = csrt_alloc(&csrt_Task_MT.header, (int64_t)sizeof(csrt_Task) + (payload_size > 0 ? payload_size : 0));
    t->payload_size = payload_size;
    return t;
}

static inline int64_t task_state_offset(int32_t payload_size) {
    int64_t end = (int64_t)sizeof(csrt_Task) + (payload_size > 0 ? payload_size : 0);
    return (end + (int64_t)sizeof(void*) - 1) & ~((int64_t)sizeof(void*) - 1);
}

/// A task with a trailing AsyncState slot (when state != NULL), avoiding ConditionalWeakTable and ephemerons.
CSRT_PROFILED_ALLOCATOR csrt_Task* csrt_task_new_with_state(int32_t payload_size, void* state) {
    if (!state) return csrt_task_new(payload_size);
    CSRT_TASK_SITE();
    int64_t off = task_state_offset(payload_size);
    csrt_Task* t = csrt_alloc(&csrt_Task_MT.header, off + (int64_t)sizeof(void*));
    t->payload_size = payload_size;
    t->flags = TF_HAS_STATE;
    CSRT_STORE_REF(*(void**)((uint8_t*)t + off), state);
    return t;
}

static uint8_t s_zero_payload[64];

static inline int32_t task_state(const csrt_Task* t) { return __atomic_load_n(&t->state, __ATOMIC_ACQUIRE); }
static inline void task_lock(csrt_Task* t) {
#ifdef __wasi__
    while (__atomic_exchange_n(&t->lock, 1, __ATOMIC_ACQUIRE)) sched_yield();
#else
    int spins = 0;
    while (__atomic_exchange_n(&t->lock, 1, __ATOMIC_ACQUIRE)) {
        if (spins < 32) { spins++; pool_cpu_relax(); }
        else sched_yield();
    }
#endif
}
static inline void task_unlock(csrt_Task* t) { __atomic_store_n(&t->lock, 0, __ATOMIC_RELEASE); }

void* csrt_task_result_ptr(csrt_Task* t) { return t && t->payload_size > 0 ? (void*)t->payload : (void*)s_zero_payload; }

bool csrt_task_is_completed(csrt_Task* t) { return !t || task_state(t) != T_PENDING; }
bool csrt_task_is_faulted(csrt_Task* t) { return t && task_state(t) == T_FAULTED; }
bool csrt_task_is_canceled(csrt_Task* t) { return t && task_state(t) == T_CANCELED; }
bool csrt_task_is_completed_successfully(csrt_Task* t) { return !t || task_state(t) == T_DONE; }

/// Task.Status as System.Threading.Tasks.TaskStatus (a null task is a default, completed ValueTask).
int32_t csrt_task_status(csrt_Task* t) {
    enum { WaitingForActivation = 1, WaitingToRun = 2, Running = 3, WaitingForChildrenToComplete = 4, RanToCompletion = 5, Canceled = 6, Faulted = 7 };
    if (!t) return RanToCompletion;
    switch (task_state(t)) {
        case T_DONE: return RanToCompletion;
        case T_FAULTED: return Faulted;
        case T_CANCELED: return Canceled;
    }
    int32_t flags = __atomic_load_n(&t->flags, __ATOMIC_ACQUIRE);
    if (flags & TF_CREATED) return 0; // Created
    if (flags & TF_WAIT_CHILDREN) return WaitingForChildrenToComplete;
    if (!(flags & TF_DELEGATE)) return WaitingForActivation;
    return flags & TF_RUNNING ? Running : WaitingToRun;
}

/// Delegate tasks the corelib starts on top of a TaskCompletionSource (TaskFactory.StartNew, Task.Run with
/// a token, scheduled continuations, custom schedulers): queued, then running, as Task.Status reports.
void csrt_task_mark_queued(csrt_Task* t) {
    if (!t) return;
    __atomic_and_fetch(&t->flags, ~TF_CREATED, __ATOMIC_RELEASE);
    __atomic_or_fetch(&t->flags, TF_DELEGATE, __ATOMIC_RELEASE);
}
/// Task.CreationOptions and Task.AsyncState stored inline in csrt_Task (7 option bits + optional trailing slot).
int32_t csrt_task_creation_options(csrt_Task* t) {
    return t ? ((__atomic_load_n(&t->flags, __ATOMIC_ACQUIRE) >> TF_OPTIONS_SHIFT) & TF_OPTIONS_MASK) : 0;
}
void csrt_task_set_creation_options(csrt_Task* t, int32_t options) {
    if (!t) return;
    int32_t encoded = (options & TF_OPTIONS_MASK) << TF_OPTIONS_SHIFT;
    int32_t cur = __atomic_load_n(&t->flags, __ATOMIC_RELAXED);
    for (;;) {
        int32_t next = (cur & ~(TF_OPTIONS_MASK << TF_OPTIONS_SHIFT)) | encoded;
        if (__atomic_compare_exchange_n(&t->flags, &cur, next, false, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) break;
    }
}
void* csrt_task_async_state(csrt_Task* t) {
    if (!t || !(__atomic_load_n(&t->flags, __ATOMIC_ACQUIRE) & TF_HAS_STATE)) return NULL;
    return *(void**)((uint8_t*)t + task_state_offset(t->payload_size));
}
void csrt_task_mark_waiting_children(csrt_Task* t) { if (t) __atomic_or_fetch(&t->flags, TF_WAIT_CHILDREN, __ATOMIC_RELEASE); }
void csrt_task_mark_created(csrt_Task* t) { if (t) __atomic_or_fetch(&t->flags, TF_CREATED, __ATOMIC_RELEASE); }
void csrt_task_clear_created(csrt_Task* t) { if (t) __atomic_and_fetch(&t->flags, ~TF_CREATED, __ATOMIC_RELEASE); }
/// ContinueWith's task: Start and RunSynchronously refuse it with a message of its own (ColdTasks.cs).
void csrt_task_mark_continuation(csrt_Task* t) { if (t) __atomic_or_fetch(&t->flags, TF_CONTINUATION, __ATOMIC_RELEASE); }
int32_t csrt_task_is_continuation(csrt_Task* t) { return t && (__atomic_load_n(&t->flags, __ATOMIC_ACQUIRE) & TF_CONTINUATION) ? 1 : 0; }
void csrt_task_mark_suspended(csrt_Task* t) { if (t) __atomic_or_fetch(&t->flags, TF_SUSPENDED, __ATOMIC_RELEASE); }
int32_t csrt_task_was_suspended(csrt_Task* t) { return t && (__atomic_load_n(&t->flags, __ATOMIC_ACQUIRE) & TF_SUSPENDED) ? 1 : 0; }
void csrt_task_mark_running(csrt_Task* t) { if (t) __atomic_or_fetch(&t->flags, TF_DELEGATE | TF_RUNNING, __ATOMIC_RELEASE); }

static int32_t s_task_id_counter;

/// Task.Id: .NET assigns ids lazily, on first request, from one counter that skips 0.
int32_t csrt_task_id(csrt_Task* t) {
    if (!t) { csrt_throw_null_reference(); return 0; }  // returns on wasm32 (CSRT_THROWS)
    int32_t id = __atomic_load_n(&t->id, __ATOMIC_ACQUIRE);
    if (id) return id;
    int32_t fresh;
    do fresh = __atomic_add_fetch(&s_task_id_counter, 1, __ATOMIC_SEQ_CST); while (fresh == 0);
    __atomic_compare_exchange_n(&t->id, &id, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
    return __atomic_load_n(&t->id, __ATOMIC_ACQUIRE);
}

/// Registers a continuation; false if the task already completed (the caller runs it itself).
static __attribute__((noinline)) bool add_continuation_slow(csrt_Task* t, intptr_t kind, void* p) {
    csrt_Array* spare = NULL;
    for (;;) {
        task_lock(t);
        if (task_state(t) != T_PENDING) { task_unlock(t); return false; }
        // Most tasks get at most one continuation (the awaiting coroutine): it is stored inline, and an
        // array only appears with the second (an array per suspended await was 18 M of the TechEmpower
        // server's allocations in a profiling run).
        if (t->ncont == 0) {
            CSRT_STORE_REF(t->conts, p);
            t->ncont = -(int32_t)kind;
            task_unlock(t);
            return true;
        }
        if (t->ncont < 0) {
            if (!spare || spare->length < 4 * 2) {
                task_unlock(t);
                spare = csrt_new_array(sizeof(void*), 4 * 2);
                if (!spare) return true;  // wasm32: OOM throw returns (CSRT_THROWS); do not report task as completed
                continue;
            }
            words(spare)[0] = (void*)(intptr_t)-t->ncont;
            CSRT_STORE_REF(words(spare)[1], t->conts);
            CSRT_STORE_REF(t->conts, spare);
            t->ncont = 1;
            spare = NULL;
        }
        int64_t cap = t->conts->length / 2;
        if (t->ncont == cap) {
            int64_t ncap = cap ? cap * 2 : 2;
            if (!spare || spare->length < ncap * 2) {
                task_unlock(t);
                spare = csrt_new_array(sizeof(void*), ncap * 2);
                if (!spare) return true;  // wasm32: OOM throw returns (CSRT_THROWS); do not report task as completed
                continue;
            }
            size_t bytes = (size_t)t->ncont * 2 * sizeof(void*);
            if (t->conts && bytes > 0) {
                CSRT_DIRTY_BEFORE(spare->data, bytes);
                memcpy(spare->data, t->conts->data, bytes);
                CSRT_DIRTY_AFTER(spare->data, bytes);
            }
            CSRT_STORE_REF(t->conts, spare);
            spare = NULL;
        }
        words(t->conts)[t->ncont * 2] = (void*)kind;
        CSRT_STORE_REF(words(t->conts)[t->ncont * 2 + 1], p);
        t->ncont++;
        task_unlock(t);
        return true;
    }
}

static bool add_continuation(csrt_Task* t, intptr_t kind, void* p) {
    task_lock(t);
    if (task_state(t) != T_PENDING) { task_unlock(t); return false; }
    if (__builtin_expect(t->ncont == 0, 1)) {
        CSRT_STORE_REF(t->conts, p);
        t->ncont = -(int32_t)kind;
        task_unlock(t);
        return true;
    }
    task_unlock(t);
    return add_continuation_slow(t, kind, p);
}

static void remove_continuation(csrt_Task* t, intptr_t kind, void* p) {
    task_lock(t);
    if (task_state(t) != T_PENDING || t->ncont == 0) {
        task_unlock(t);
        return;
    }
    if (t->ncont < 0) {
        if (t->ncont == -(int32_t)kind && (void*)t->conts == p) {
            t->conts = NULL;
            t->ncont = 0;
        }
        task_unlock(t);
        return;
    }
    csrt_Array* conts = t->conts;
    int32_t n = t->ncont;
    int32_t write = 0;
    void** entries = words(conts);
    for (int32_t i = 0; i < n; i++) {
        if ((intptr_t)entries[i * 2] == kind && entries[i * 2 + 1] == p) continue;
        if (write != i) {
            entries[write * 2] = entries[i * 2];
            CSRT_STORE_REF(entries[write * 2 + 1], entries[i * 2 + 1]);
        }
        write++;
    }
    for (int32_t i = write; i < n; i++) {
        entries[i * 2] = NULL;
        entries[i * 2 + 1] = NULL;
    }
    t->ncont = write;
    if (write == 0) t->conts = NULL;
    task_unlock(t);
}

static void detach_when_any_losers(WhenAnyState* s, csrt_Task* winner) {
    csrt_Array* tasks = s->tasks;
    if (!tasks) return;
    for (int64_t i = 0; i < tasks->length; i++) {
        csrt_Task* other = words(tasks)[i];
        if (other && other != winner) remove_continuation(other, K_WHEN_ANY, s);
    }
}

// Threads blocked in csrt_task_wait. Only completing a task someone waits for (TF_WAITED) touches
// these: a server's main thread blocks in app.Run() for its whole life, and waking it on every task
// completion cost a futex wake and a context switch per request (18 % of the TechEmpower profile).
static pthread_mutex_t s_wlock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_wcond = PTHREAD_COND_INITIALIZER;

static __attribute__((noinline, cold)) void wake_task_waiters(void) {
    pthread_mutex_lock(&s_wlock);
    pthread_cond_broadcast(&s_wcond);
    pthread_mutex_unlock(&s_wlock);
}

static void run_continuations(csrt_Task* t, csrt_Array* conts, int32_t n, uint32_t flags);

/// The one place a task leaves the pending state. False if it had already completed. `aggregate`: the
/// Task.Exception of a task faulted with several exceptions (null: made from `exception` when asked for).
/// When `payload` is non-null and `payload_bytes > 0`, copies it into `t->payload` under `t`'s lock before
/// publishing completion so concurrent SetResult/TrySetResult callers cannot race on the payload.
static bool try_finish_impl(csrt_Task* t, int32_t state, void* exception, void* aggregate,
                            const void* payload, int32_t payload_bytes, bool payload_has_refs) {
    task_lock(t);
    if (task_state(t) != T_PENDING) { task_unlock(t); return false; }
    if (payload && payload_bytes > 0) {
        int32_t n = payload_bytes < t->payload_size ? payload_bytes : t->payload_size;
        if (n > 0) {
            if (payload_has_refs) CSRT_DIRTY_BEFORE(t->payload, (size_t)n);
            memcpy(t->payload, payload, (size_t)n);
            if (payload_has_refs) CSRT_DIRTY_AFTER(t->payload, (size_t)n);
        }
    }
    if (exception) {
        CSRT_STORE_REF(t->exception, exception);
        // The stack-trace frames the exception has now are what each await of this task rethrows it
        // with (csrt_trace_await); 0 in programs without stack traces.
        int32_t depth = csrt_trace_depth(exception);
        if (depth > 0) {
            uint32_t clamped = (uint32_t)depth > 0xFFFFu ? 0xFFFFu : (uint32_t)depth;
            __atomic_or_fetch(&t->flags, (int32_t)(clamped << TF_TRACE_SHIFT), __ATOMIC_RELAXED);
        }
    }
    if (aggregate) CSRT_STORE_REF(t->aggregate, aggregate);
    csrt_Array* conts = t->conts;
    int32_t n = t->ncont;
    t->conts = NULL;
    t->ncont = 0;
    __atomic_store_n(&t->state, state, __ATOMIC_RELEASE);  // under the lock; readers acquire (a seq_cst store is a full fence)
    uint32_t flags = (uint32_t)__atomic_load_n(&t->flags, __ATOMIC_RELAXED);
    task_unlock(t);
    // Wake blocked Task.Wait()/Result threads before running inline continuations so an inline
    // continuation that synchronizes with a waiter cannot deadlock.
    if (__builtin_expect((flags & TF_WAITED) != 0, 0)) wake_task_waiters();
    if (n != 0) run_continuations(t, conts, n, flags);
    return true;
}

static bool try_finish_aggregate(csrt_Task* t, int32_t state, void* exception, void* aggregate) {
    return try_finish_impl(t, state, exception, aggregate, NULL, 0, false);
}

bool csrt_task_try_complete_with_result(void* task, const void* payload, int32_t bytes, bool has_refs) {
    if (!task) { csrt_throw_null_reference(); return false; }
    return try_finish_impl((csrt_Task*)task, T_DONE, NULL, NULL, payload, bytes, has_refs);
}

void csrt_task_complete_with_result(void* task, const void* payload, int32_t bytes, bool has_refs) {
    if (!task) { csrt_throw_null_reference(); return; }
    if (!try_finish_impl((csrt_Task*)task, T_DONE, NULL, NULL, payload, bytes, has_refs))
        csrt_throw(&mt_invalid_operation, csrt_string_from_utf8(k_already_completed));
}

static bool try_finish(csrt_Task* t, int32_t state, void* exception) { return try_finish_aggregate(t, state, exception, NULL); }

/// TaskCompletionSource.TrySetException(IEnumerable<Exception>): faulted with all of them (Task.Exception's
/// InnerExceptions); `await` rethrows the first, as in .NET.
bool csrt_task_try_fault_many(csrt_Task* t, csrt_Array* exceptions) {
    if (!t || !exceptions) { csrt_throw_null_reference(); return false; }
    if (exceptions->length <= 0) {
        csrt_throw(&mt_argument, csrt_string_from_utf8("The exceptions collection was empty. (Parameter 'exceptions')"));
        return false;
    }
    void** items = (void**)exceptions->data;
    return try_finish_aggregate(t, T_FAULTED, items[0], csrt_aggregate_exception_new(items, (int32_t)exceptions->length));
}

static void finish(csrt_Task* t, int32_t state, void* exception) {
    if (!try_finish(t, state, exception)) csrt_throw(&mt_invalid_operation, csrt_string_from_utf8(k_already_completed));
}

void csrt_task_complete(csrt_Task* t) { finish(t, T_DONE, NULL); }

/// Marks a freshly allocated, still-unpublished task completed (no lock, waiters, or continuations).
void csrt_task_complete_unpublished(void* task) {
    __atomic_store_n(&((csrt_Task*)task)->state, T_DONE, __ATOMIC_RELEASE);
}

/// Stores an exception that escaped an async method (or SetException) and completes the task.
static bool exception_given(void* exception) {
    if (exception) return true;
    csrt_throw(&mt_argument_null, csrt_string_from_utf8("Value cannot be null. (Parameter 'exception')"));
    return false;
}

void csrt_task_fault(csrt_Task* t, void* exception) { if (exception_given(exception)) finish(t, T_FAULTED, exception); }

void csrt_task_cancel(csrt_Task* t) { finish(t, T_CANCELED, NULL); }

/// An exception escaping an async method (source coroutine or IL builder): an OperationCanceledException
/// cancels the task and is kept, so `await` rethrows that same exception (.NET's TrySetCanceled(token, oce));
/// anything else faults it.
bool csrt_task_try_fault_async(csrt_Task* t, void* exception) {
    return try_finish(t, csrt_is_operation_canceled(exception) ? T_CANCELED : T_FAULTED, exception);
}

void csrt_task_fault_async(csrt_Task* t, void* exception) {
    if (!csrt_task_try_fault_async(t, exception)) csrt_throw(&mt_invalid_operation, csrt_string_from_utf8(k_already_completed));
}

bool csrt_task_try_complete(csrt_Task* t) { return try_finish(t, T_DONE, NULL); }
bool csrt_task_try_fault(csrt_Task* t, void* e) { return exception_given(e) && try_finish(t, T_FAULTED, e); }
bool csrt_task_try_cancel(csrt_Task* t) { return try_finish(t, T_CANCELED, NULL); }

void csrt_exception_set_data(void* exception, void* data);
/// TrySetCanceled(token): awaiting the task throws a TaskCanceledException whose CancellationToken is `token`.
bool csrt_task_try_cancel_token(csrt_Task* t, void* token) {
    if (!token) return csrt_task_try_cancel(t);
    void* e = csrt_task_canceled_exception_new();
    csrt_exception_set_token(e, token);
    csrt_exception_set_data(e, t);  // TaskCanceledException.Task
    return try_finish(t, T_CANCELED, e);
}

// All exceptions of a faulted task (TrySetException(IEnumerable) stores several), as GetExceptionDispatchInfos.
static bool append_exceptions(csrt_Task* t, void*** items, int64_t* count, int64_t* capacity) {
    int32_t k = t->aggregate ? csrt_exception_inner_count(t->aggregate) : 1;
    if (k < 0 || *count > INT64_MAX - k) {
        free(*items); *items = NULL; *count = 0; *capacity = 0;
        csrt_throw_out_of_memory(NULL);
        return false;
    }
    int64_t need = *count + k;
    if (need > *capacity) {
        if ((uint64_t)need > SIZE_MAX / (2 * sizeof(void*))) {
            free(*items); *items = NULL; *count = 0; *capacity = 0;
            csrt_throw_out_of_memory(NULL);
            return false;
        }
        int64_t ncap = need * 2;
        void** grown = realloc(*items, sizeof(void*) * (size_t)ncap);
        if (!grown) {
            free(*items); *items = NULL; *count = 0; *capacity = 0;
            csrt_throw_out_of_memory(NULL);
            return false;
        }
        *items = grown;
        *capacity = ncap;
    }
    if (t->aggregate) for (int32_t i = 0; i < k; i++) (*items)[(*count)++] = csrt_exception_inner_at(t->aggregate, i);
    else (*items)[(*count)++] = t->exception;
    return true;
}

static bool when_all_record_failed(WhenAllState* s, csrt_Task* completed) {
    csrt_Task** failed = __atomic_load_n(&s->failed, __ATOMIC_ACQUIRE);
    if (!failed) {
        size_t cap = (size_t)(s->tasks->length > 0 ? s->tasks->length : 1);
        if (cap > SIZE_MAX / sizeof(csrt_Task*)) { csrt_throw_out_of_memory(NULL); return false; }
        csrt_Task** fresh = malloc(sizeof(csrt_Task*) * cap);
        if (!fresh) { csrt_throw_out_of_memory(NULL); return false; }
        if (__atomic_compare_exchange_n(&s->failed, &failed, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) failed = fresh;
        else free(fresh);
    }
    failed[__atomic_fetch_add(&s->nfailed, 1, __ATOMIC_ACQ_REL)] = completed;
    return true;
}

static void when_all_finish(WhenAllState* s, bool async_conts) {
    if (async_conts && s->result)
        __atomic_or_fetch(&s->result->flags, TF_ASYNC_CONTS, __ATOMIC_RELEASE);
    // Faulted inputs: the result faults with all their exceptions (await rethrows the first); otherwise
    // the first canceled input cancels it, with that input's token and exception. WhenAll(Task[]) takes
    // them in completion order, WhenAll(Task<T>[]) in array order, as .NET does.
    int64_t n = s->tasks->length;
    csrt_Task** order = s->element_size == 0 ? s->failed : NULL;
    int64_t norder = s->element_size == 0 ? s->nfailed : n;
    void** inners = NULL;
    int64_t faulted = 0, capacity = 0;
    csrt_Task* canceled = NULL;
    for (int64_t i = 0; i < norder; i++) {
        csrt_Task* t = order ? order[i] : words(s->tasks)[i];
        int32_t st = task_state(t);
        if (st == T_FAULTED) {
            if (!append_exceptions(t, &inners, &faulted, &capacity)) {
                free(order);
                return;
            }
        }
        else if (st == T_CANCELED && !canceled) canceled = t;
    }
    if (order) free(order);
    if (faulted > 0) {
        void* first = inners[0];
        // The aggregate is created before the result completes (nobody can observe it earlier).
        CSRT_STORE_REF(s->result->aggregate, csrt_aggregate_exception_new(inners, faulted));
        free(inners);
        finish(s->result, T_FAULTED, first);
        return;
    }
    free(inners);
    if (canceled) { finish(s->result, T_CANCELED, canceled->exception); return; }
    if (s->element_size > 0) {
        csrt_Array* values = csrt_new_array(s->element_size, n);
        if (!values) return;  // wasm32: OOM throw returns (CSRT_THROWS)
        if (n > 0) {
            size_t bytes = (size_t)n * (size_t)s->element_size;
            CSRT_DIRTY_BEFORE(values->data, bytes);
            for (int64_t i = 0; i < n; i++)
                memcpy(values->data + i * s->element_size, csrt_task_result_ptr(words(s->tasks)[i]), (size_t)s->element_size);
            CSRT_DIRTY_AFTER(values->data, bytes);
        }
        CSRT_DIRTY_BEFORE(s->result->payload, sizeof(void*));
        memcpy(s->result->payload, &values, sizeof(void*));
        CSRT_DIRTY_AFTER(s->result->payload, sizeof(void*));
    }
    csrt_task_complete(s->result);
}

/// One input of a WhenAll completed (`completed`; NULL for the registration guard).
static void when_all_step(WhenAllState* s, csrt_Task* completed, bool async_conts) {
    if (completed && s->element_size == 0 && task_state(completed) != T_DONE) {
        if (!when_all_record_failed(s, completed)) return;
    }
    if (__atomic_sub_fetch(&s->remaining, 1, __ATOMIC_ACQ_REL) > 0) return;
    when_all_finish(s, async_conts);
}

static void chain(csrt_Task* from, csrt_Task* to) {
    int32_t st = from ? task_state(from) : T_DONE;
    if (st == T_FAULTED) { finish(to, T_FAULTED, from->exception); return; }
    if (st == T_CANCELED) { finish(to, T_CANCELED, from->exception); return; }
    int32_t n = to->payload_size < (from ? from->payload_size : 0) ? to->payload_size : (from ? from->payload_size : 0);
    if (n > 0) {
        CSRT_DIRTY_BEFORE(to->payload, (size_t)n);
        memcpy(to->payload, from->payload, (size_t)n);
        CSRT_DIRTY_AFTER(to->payload, (size_t)n);
    }
    csrt_task_complete(to);
}

static void when_any_complete_direct(csrt_Task* any, csrt_Task* winner) {
    task_lock(any);
    bool first = task_state(any) == T_PENDING && *(void**)any->payload == NULL;
    if (first) {
        CSRT_DIRTY_BEFORE(any->payload, sizeof(void*));
        memcpy(any->payload, &winner, sizeof(void*));
        CSRT_DIRTY_AFTER(any->payload, sizeof(void*));
    }
    task_unlock(any);
    if (first) csrt_task_try_complete(any);
}

static void when_any_hit(WhenAnyState* s, csrt_Task* winner, bool async_conts) {
    csrt_Task* any = s->result;
    // Only the first completion wins; the payload is written under the result task's lock.
    task_lock(any);
    bool first = task_state(any) == T_PENDING && *(void**)any->payload == NULL;
    if (first) {
        if (async_conts)
            __atomic_or_fetch(&any->flags, TF_ASYNC_CONTS, __ATOMIC_RELEASE);
        CSRT_DIRTY_BEFORE(any->payload, sizeof(void*));
        memcpy(any->payload, &winner, sizeof(void*));
        CSRT_DIRTY_AFTER(any->payload, sizeof(void*));
        __atomic_store_n(&s->won, 1, __ATOMIC_RELEASE);
    }
    task_unlock(any);
    if (first) {
        detach_when_any_losers(s, winner);
        csrt_task_try_complete(any);
    }
}

// Like .NET, `await` continuations run synchronously on the thread that completes the task (the
// completing thread "inlines" them) — unless the stack of inlined continuations gets too deep, in
// which case they go to the pool.
static _Thread_local int tl_inline_depth;
enum { MAX_INLINE_DEPTH = 32 };

/// Runs an Action continuation. An exception escaping it is unhandled, as on .NET's thread pool.
static void invoke_action(void* del) {
    Delegate* d = del;
    void* exception = csrt_call_catching_void((void (*)(void*))d->fn, d->target);
    if (exception) csrt_unhandled_exception(exception);
}

static inline void run_one_continuation(csrt_Task* t, intptr_t kind, void* p, bool async_conts) {
    switch (kind) {
        case K_RESUME:
        case K_RESUME_FLOW: {
            // The continuation runs with the flow captured by its await (the default one for K_RESUME).
            void* frame = kind == K_RESUME ? p : ((ResumeWithFlow*)p)->frame;
            void* flow = kind == K_RESUME ? NULL : ((ResumeWithFlow*)p)->flow;
            if (!async_conts && tl_inline_depth < MAX_INLINE_DEPTH) {
                void* saved = csrt_tl_flow;
                csrt_tl_flow = flow;
                tl_inline_depth++;
                csrt_coro_resume(frame);
                tl_inline_depth--;
                csrt_tl_flow = saved;
            } else enqueue_flow(K_RESUME, frame, NULL, flow);
            break;
        }
        case K_INVOKE:
            if (!async_conts && tl_inline_depth < MAX_INLINE_DEPTH) {
                tl_inline_depth++;
                invoke_action(p);
                tl_inline_depth--;
            } else enqueue(K_INVOKE, p, NULL);
            break;
        case K_WHEN_ALL: when_all_step(p, t, async_conts); break;
        case K_CHAIN: {
            csrt_Task* to = p;
            if (async_conts && to)
                __atomic_or_fetch(&to->flags, TF_ASYNC_CONTS, __ATOMIC_RELEASE);
            chain(t, to);
            break;
        }
        case K_WHEN_ANY: when_any_hit(p, t, async_conts); break;
    }
}

static __attribute__((noinline)) void run_continuations_many(csrt_Task* t, csrt_Array* conts, int32_t n, bool async_conts) {
    for (int32_t i = 0; i < n; i++) {
        intptr_t kind = (intptr_t)words(conts)[i * 2];
        void* p = words(conts)[i * 2 + 1];
        run_one_continuation(t, kind, p, async_conts);
    }
}

static void run_continuations(csrt_Task* t, csrt_Array* conts, int32_t n, uint32_t flags) {
    bool async_conts = ((flags >> TF_OPTIONS_SHIFT) & 0x40) != 0 || (flags & TF_ASYNC_CONTS) != 0;
    if (__builtin_expect(n < 0, 1)) {
        run_one_continuation(t, -(intptr_t)n, (void*)conts, async_conts);
        return;
    }
    if (n > 0) run_continuations_many(t, conts, n, async_conts);
}

/// `await t` / GetAwaiter().GetResult(): rethrow the original exception; canceled -> TaskCanceledException.
void csrt_task_throw_if_faulted(csrt_Task* t) {
    if (!t) return;
    int32_t st = task_state(t);
    // The awaiting frame is elsewhere on the stack than the frames recorded so far (eh.c).
    int32_t depth = (int32_t)((uint32_t)__atomic_load_n(&t->flags, __ATOMIC_RELAXED) >> TF_TRACE_SHIFT);
    if (st == T_FAULTED) { csrt_trace_await(t->exception, depth); csrt_rethrow(t->exception); }
    if (st == T_CANCELED) {
        if (t->exception) { csrt_trace_await(t->exception, depth); csrt_rethrow(t->exception); } // canceled by an OperationCanceledException
        csrt_throw_object(csrt_task_canceled_exception_for(t));
    }
}

/// The token a canceled task was canceled with (the one of its TaskCanceledException / OperationCanceledException): Task.CancellationToken.
void* csrt_task_cancellation_token(void* task) {
    csrt_Task* t = task;
    return t && task_state(t) == T_CANCELED && t->exception ? csrt_exception_get_token(t->exception) : NULL;
}

/// Task.Exception: an AggregateException for faulted tasks, else null. Like .NET's (Task.GetExceptions) a new
/// one on every read, over the same inner exceptions: t->aggregate only keeps that list.
void* csrt_task_exception(csrt_Task* t) {
    if (!t || task_state(t) != T_FAULTED) return NULL;
    if (!__atomic_load_n(&t->aggregate, __ATOMIC_ACQUIRE)) {
        void* created = csrt_aggregate_exception_new(&t->exception, 1);
        void* expected = NULL;
        CSRT_DIRTY_BEFORE(&t->aggregate, sizeof(void*));
#if defined(CSRT_GC_CONCURRENT) && !defined(CSRT_GC_NURSERY_DEFAULT)
        // Log before publishing via CAS so concurrent remark cannot observe `created` unlogged.
        if (csrt_gc_marking) csrt_gc_log(created);
#endif
        __atomic_compare_exchange_n(&t->aggregate, &expected, created, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
    }
    csrt_Exception* kept = t->aggregate;
    return kept->inners ? csrt_aggregate_exception_new((void**)kept->inners->data, kept->inners->length)
                        : csrt_aggregate_exception_new(&t->exception, 1);
}

/// .Result / .Wait(): failures surface wrapped in an AggregateException.
void csrt_task_throw_aggregate_if_faulted(csrt_Task* t) {
    if (!t) return;
    int32_t st = task_state(t);
    if (st == T_FAULTED) csrt_throw_object(csrt_task_exception(t));
    if (st == T_CANCELED) {
        void* inner = csrt_task_canceled_exception_for(t);
        csrt_throw_object(csrt_aggregate_exception_new(&inner, 1));
    }
}

/// The same in a program that records stack traces: the AggregateException starts its trace with the
/// frames .NET's Wait()/Result throw it from (CoreIntrinsics.LibraryFrames).
void csrt_task_throw_aggregate_if_faulted_traced(csrt_Task* t, const void* const* sites, int32_t count) {
    if (!t) return;
    int32_t st = task_state(t);
    if (st != T_FAULTED && st != T_CANCELED) return;
    void* aggregate;
    if (st == T_FAULTED) aggregate = csrt_task_exception(t);
    else {
        void* inner = csrt_task_canceled_exception_for(t);
        aggregate = csrt_aggregate_exception_new(&inner, 1);
    }
    csrt_trace_preset(aggregate, sites, count);
    csrt_throw_object(aggregate);
}

/// Task.FromException(e) / FromException<T>(e)
csrt_Task* csrt_task_from_exception(void* exception, int32_t payload_size) {
    if (!exception_given(exception)) return NULL;
    csrt_Task* t = csrt_task_new(payload_size);
    CSRT_STORE_REF(t->exception, exception);
    t->state = T_FAULTED;
    return t;
}

// SynchronizationContext (corelib/Tasks/SynchronizationContext.cs): while a thread's current context is
// of a derived type, an await that captures it continues by posting to it. The corelib keeps that
// context here and gives the hook that turns a continuation into an Action that Posts it.
_Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) void* csrt_tl_sync_context;
static void* (*s_sync_context_capture)(void* context, void* frame, void* action, void* flow);

void csrt_sync_context_set(void* context) { csrt_tl_sync_context = context; }
void csrt_sync_context_hook(void* hook) { s_sync_context_capture = (void* (*)(void*, void*, void*, void*))hook; }

/// The Action that posts the continuation to the current thread's captured context, or null (none).
static void* sync_context_continuation(void* frame, void* action) {
    void* context = csrt_tl_sync_context;
    if (!context || !s_sync_context_capture) return NULL;
    return s_sync_context_capture(context, frame, action, csrt_flow_capture());
}

static void on_completed_no_context(csrt_Task* t, void* frame) {
    void* flow = csrt_flow_capture();
    bool added;
    if (flow) {
        ResumeWithFlow* r = csrt_alloc(&csrt_Object_MT.header, sizeof(ResumeWithFlow));
        CSRT_STORE_REF(r->frame, frame);
        CSRT_STORE_REF(r->flow, flow);
        added = add_continuation(t, K_RESUME_FLOW, r);
    } else added = add_continuation(t, K_RESUME, frame);
    if (!added) enqueue(K_RESUME, frame, NULL);
}

/// `await t` when t wasn't complete: resume `frame` once it is — posted to the captured
/// SynchronizationContext if there is one, else on the completing thread (or the pool). The coroutine
/// has already executed llvm.coro.save, so a resume from another thread (or this one, from a Post that
/// runs the callback right away) before it actually suspends is fine.
void csrt_task_on_completed(csrt_Task* t, void* frame) {
    void* post = sync_context_continuation(frame, NULL);
    if (!post) { on_completed_no_context(t, frame); return; }
    if (!add_continuation(t, K_INVOKE, post)) invoke_action(post);
}

/// `await t.ConfigureAwait(false)`: no context to post to.
void csrt_task_on_completed_no_context(csrt_Task* t, void* frame) { on_completed_no_context(t, frame); }

/// ValueTask<T>'s object (corelib/Tasks/ValueTaskOfT.cs): a csrt task, as opposed to an IValueTaskSource.
int32_t csrt_object_is_task(void* obj) { return obj && is_task_mt(((csrt_Object*)obj)->mt); }

/// `await` of a pending source-backed ValueTask: the state the source hands back to csrt_coro_resume_state,
/// the frame itself or, when the await has an execution-context flow, the frame and that flow (as
/// on_completed_no_context does for a task).
void* csrt_coro_resume_token(void* frame) {
    void* flow = csrt_flow_capture();
    if (!flow) return frame;
    ResumeWithFlow* r = csrt_alloc(&csrt_Object_MT.header, sizeof(ResumeWithFlow));
    CSRT_STORE_REF(r->frame, frame);
    CSRT_STORE_REF(r->flow, flow);
    return r;
}

/// The source's continuation: resumes the coroutine with its flow (a frame starts with its resume function,
/// never with a method table).
void csrt_coro_resume_state(void* state) {
    bool withFlow = ((csrt_Object*)state)->mt == &csrt_Object_MT.header;
    void* frame = withFlow ? ((ResumeWithFlow*)state)->frame : state;
    void* saved = csrt_tl_flow;
    csrt_tl_flow = withFlow ? ((ResumeWithFlow*)state)->flow : NULL;
    csrt_coro_resume(frame);
    csrt_tl_flow = saved;
}

/// `await` of a configured awaitable whose setting isn't known at the await (one kept in a variable).
void csrt_task_on_completed_unknown_context(csrt_Task* t, void* frame) {
    if (csrt_tl_sync_context)
        async_fail("not supported by csharpc yet: awaiting a configured awaitable that is not a direct ConfigureAwait(...) call while a SynchronizationContext is set");
    on_completed_no_context(t, frame);
}

/// awaiter.OnCompleted(action) / UnsafeOnCompleted(action) (IL async state machines, custom awaiter
/// patterns): run the action when `t` completes — inline on the completing thread, or on the pool if
/// `t` already completed; TaskAwaiter posts it to the captured SynchronizationContext instead.
void csrt_task_on_completed_action(csrt_Task* t, void* action) {
    if (!action) csrt_throw_null_reference();
    void* post = sync_context_continuation(NULL, action);
    if (!post) {
        if (!t || !add_continuation(t, K_INVOKE, action)) enqueue(K_INVOKE, action, NULL);
        return;
    }
    if (!t || !add_continuation(t, K_INVOKE, post)) invoke_action(post);
}

/// ConfiguredTaskAwaiter.OnCompleted(action): as above, never posting to a context.
void csrt_task_on_completed_action_no_context(csrt_Task* t, void* action) {
    if (!action) csrt_throw_null_reference();
    if (!t || !add_continuation(t, K_INVOKE, action)) enqueue(K_INVOKE, action, NULL);
}

/// ThreadPool.ThreadCount / PendingWorkItemCount / CompletedWorkItemCount (work items started).
int32_t csrt_pool_thread_count(void) {
#ifdef __wasi__
    return 0;
#else
    pthread_mutex_lock(&s_qlock); int32_t n = s_workers; pthread_mutex_unlock(&s_qlock); return n;
#endif
}
int64_t csrt_pool_pending_count(void) {
    pthread_mutex_lock(&s_qlock);
#ifdef __wasi__
    int64_t n = s_qcount;
#else
    int64_t n = s_qcount + __atomic_load_n(&s_local_total, __ATOMIC_ACQUIRE)
        + (__atomic_load_n(&s_handoff.state, __ATOMIC_ACQUIRE) >= HO_CLAIMED ? 1 : 0);
#endif
    pthread_mutex_unlock(&s_qlock);
    return n < 0 ? 0 : n;
}
int64_t csrt_pool_completed_count(void) {
    pthread_mutex_lock(&s_qlock);
    int64_t n = total_completed_locked();
    pthread_mutex_unlock(&s_qlock);
    return n;
}

/// ThreadPool.QueueUserWorkItem (bit 0: flowContext, bit 1: preferLocal) and
/// UnsafeQueueUserWorkItem: the corelib wraps the work in an Action.
// flags: an int, not a bool — P/Invoke passes bool as a 4-byte BOOL (a signature mismatch on WebAssembly).
void csrt_pool_queue_action(void* action, int32_t flags) {
    if (!action) csrt_throw_null_reference();
    enqueue_flow_opts(K_INVOKE, action, NULL, (flags & POOL_FLAG_FLOW) ? csrt_flow_capture() : NULL, (flags & POOL_FLAG_PREFER_LOCAL) != 0);
}

/// The same for a delegate taking one reference argument and that argument (WaitCallback,
/// Action<TState> with a reference-type TState, IThreadPoolWorkItem.Execute): no closure to allocate.
void csrt_pool_queue_state(void* action, void* state, int32_t flags) {
    if (!action) csrt_throw_null_reference();
    enqueue_flow_opts(K_INVOKE_STATE, action, state, (flags & POOL_FLAG_FLOW) ? csrt_flow_capture() : NULL, (flags & POOL_FLAG_PREFER_LOCAL) != 0);
}

#ifdef _WIN32
/// A packet the poller dequeued from the I/O completion port (iocp.c): run on a pool thread, without an execution-context flow (the
/// managed callback restores the operation's own, as in .NET).
void csrt_pool_queue_io(const csrt_PoolPort* port, void* key, void* packet) {
    if (!__atomic_load_n(&s_port, __ATOMIC_ACQUIRE)) {
        pthread_mutex_lock(&s_qlock);
        __atomic_store_n(&s_port, port, __ATOMIC_RELEASE);
        pthread_mutex_unlock(&s_qlock);
    }
    enqueue_flow(K_IO, key, packet, NULL);
}

/// The poller took a wake-up meant for a worker in the port: one that still sleeps there may be all that can run the item it was posted for.
void csrt_pool_wake_returned(void) {
    bool spawn = false;
    pthread_mutex_lock(&s_qlock);
    __atomic_store_n(&s_wakes, s_wakes - 1, __ATOMIC_RELAXED);
    unlock_and_signal((s_qcount > 0 || __atomic_load_n(&s_local_total, __ATOMIC_RELAXED) > 0) ? wake_worker_locked(&spawn) : NULL);
    if (spawn) spawn_workers_unlocked(1, false);
}
#endif

typedef struct { const csrt_MethodTable* mt; void* target; void* fn; csrt_Array* list; } MulticastDelegate;
typedef struct { MulticastDelegate* d; void* state; } StateCall;

static void invoke_with_state(void* p) {
    StateCall* call = p;
    MulticastDelegate* d = call->d;
    int64_t n = d->list ? d->list->length : 1;
    for (int64_t i = 0; i < n; i++) {
        MulticastDelegate* e = d->list ? ((MulticastDelegate**)d->list->data)[i] : d;
        ((void (*)(void*, void*))e->fn)(e->target, call->state);
    }
}

/// YieldAwaiter.OnCompleted(action): post it to the current SynchronizationContext, or run it on the pool.
void csrt_yield_action(void* action) {
    if (!action) csrt_throw_null_reference();
    void* post = sync_context_continuation(NULL, action);
    if (post) invoke_action(post); else enqueue(K_INVOKE, action, NULL);
}

/// `await Task.Yield()`: post to the current SynchronizationContext, else resume on the pool, after work already queued.
void csrt_async_yield(void* frame) {
    void* post = sync_context_continuation(frame, NULL);
    if (post) invoke_action(post); else enqueue(K_RESUME, frame, NULL);
}

static csrt_Task* s_completed;  // Task.CompletedTask

csrt_Task* csrt_task_completed_task(void) {
    csrt_Task* t = __atomic_load_n(&s_completed, __ATOMIC_ACQUIRE);
    if (t) return t;
    t = csrt_task_new(0);
    t->state = T_DONE;
    csrt_Task* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_completed, &expected, t, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) t = expected;
    return t;
}

// ---------------------------------------------------------------------------------------------
// Timers + cancellation (guarded by s_tlock)
// ---------------------------------------------------------------------------------------------
typedef struct CancellationSource {
    const csrt_MethodTable* mt;
    int32_t canceled;
    int32_t ncallbacks;
    csrt_Array* callbacks;   // registrations, oldest first: delay tasks, linked sources, corelib callback nodes
    int32_t disposed;        // bit flags: CTS_DISPOSED | CTS_HAS_TIMER | CTS_HAS_PARENTS (atomic)
    int32_t nparents;
    csrt_Array* parents;     // a linked source: the sources it is registered on (left by Dispose)
    void* executing;         // the registration whose callback Cancel is running (null: none)
    pthread_t executing_thread;
} CancellationSource;

enum {
    CTS_DISPOSED = 1,
    CTS_HAS_TIMER = 2,
    CTS_HAS_PARENTS = 4,
    CTS_CUSTOM_TIMER = 8
};

void csrt_cts_dispose(CancellationSource* cts);
void csrt_cts_dispose_bool(CancellationSource* cts, bool disposing);
// IDisposable.Dispose (`using var cts = ...` through the interface) is a real Dispose: slot 3; slot 4 is
// the protected virtual Dispose(bool) classes deriving from CancellationTokenSource override
// (ModuleCodeGen.Cancellation.cs lays them out over this struct).
const struct { csrt_MethodTable header; void* vtable[5]; } csrt_CancellationTokenSource_MT = {
    { &csrt_Object_MT.header, "System.Threading.CancellationTokenSource", sizeof(CancellationSource), CSRT_MT_DISPOSABLE | CSRT_MT_DISPOSE_SLOT },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default,
      (void*)csrt_cts_dispose, (void*)csrt_cts_dispose_bool },
};

typedef struct {
    int64_t deadline;
    uint64_t seq;
} TimerKey;

#ifndef __wasi__
_Alignas(CSRT_CACHE_LINE)
#endif
static pthread_mutex_t s_tlock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_tcond;
static pthread_once_t s_tcond_once = PTHREAD_ONCE_INIT;
// Binary min-heap of timers ordered by (deadline, seq) for O(log N) insert/pop and FIFO tie-breaking:
// GC-scanned pairs (task, token) in s_timers and an unscanned TimerKey[] in s_timer_deadlines
// (keeps full 64-bit monotonic deadlines on 32-bit wasm32).
static csrt_Array* s_timers;
static csrt_Array* s_timer_deadlines;
static int64_t s_ntimers;
static uint64_t s_timer_seq;
// While the timer thread sleeps, the deadline it sleeps until; INT64_MIN while it runs (it rescans the
// timers before it sleeps again). A timer due later needs no wake-up: Npgsql arms its 30 s command
// timeout per query (CancelAfter), and signalling the timer thread for each one cost futex calls and a
// context switch per query of the TechEmpower entry's 10,000-query start-up.
static int64_t s_timer_wake = INT64_MIN;

static void init_tcond(void) {
#if defined(__APPLE__) || defined(_WIN32)
    // macOS and csrt_pthread.h (Windows) have no pthread_condattr_setclock (absolute timeouts are
    // wall-clock): timer_loop waits with a relative timeout there.
    pthread_cond_init(&s_tcond, NULL);
#else
    pthread_condattr_t attr;
    pthread_condattr_init(&attr);
    pthread_condattr_setclock(&attr, CLOCK_MONOTONIC);
    pthread_cond_init(&s_tcond, &attr);
    pthread_condattr_destroy(&attr);
#endif
}

static inline bool timer_key_less(TimerKey a, TimerKey b) {
    return a.deadline < b.deadline || (a.deadline == b.deadline && a.seq < b.seq);
}

static inline void timer_set_slot(int64_t idx, TimerKey key, void* task, void* token) {
    ((TimerKey*)s_timer_deadlines->data)[idx] = key;
    void** dst = words(s_timers) + idx * 2;
    CSRT_DIRTY_BEFORE(dst, 2 * sizeof(void*));
    dst[0] = task;
    dst[1] = token;
    CSRT_DIRTY_AFTER(dst, 2 * sizeof(void*));
}

static void timer_sift_up(int64_t idx) {
    TimerKey* keys = (TimerKey*)s_timer_deadlines->data;
    void** refs = words(s_timers);
    TimerKey k = keys[idx];
    void* task = refs[idx * 2];
    void* token = refs[idx * 2 + 1];
    while (idx > 0) {
        int64_t parent = (idx - 1) >> 1;
        if (!timer_key_less(k, keys[parent])) break;
        timer_set_slot(idx, keys[parent], refs[parent * 2], refs[parent * 2 + 1]);
        idx = parent;
    }
    timer_set_slot(idx, k, task, token);
}

static void timer_sift_down(int64_t idx) {
    TimerKey* keys = (TimerKey*)s_timer_deadlines->data;
    void** refs = words(s_timers);
    TimerKey k = keys[idx];
    void* task = refs[idx * 2];
    void* token = refs[idx * 2 + 1];
    int64_t n = s_ntimers;
    for (;;) {
        int64_t left = (idx << 1) + 1;
        if (left >= n) break;
        int64_t right = left + 1;
        int64_t smallest = (right < n && timer_key_less(keys[right], keys[left])) ? right : left;
        if (!timer_key_less(keys[smallest], k)) break;
        timer_set_slot(idx, keys[smallest], refs[smallest * 2], refs[smallest * 2 + 1]);
        idx = smallest;
    }
    timer_set_slot(idx, k, task, token);
}

static void remove_timer_locked(int64_t index) {
    int64_t last = --s_ntimers;
    void** refs = words(s_timers);
    if (index < last) {
        TimerKey* keys = (TimerKey*)s_timer_deadlines->data;
        TimerKey moved = keys[last];
        void* task = refs[last * 2];
        void* token = refs[last * 2 + 1];
        refs[last * 2] = refs[last * 2 + 1] = NULL;
        timer_set_slot(index, moved, task, token);
        if (index > 0 && timer_key_less(moved, keys[(index - 1) >> 1])) timer_sift_up(index);
        else timer_sift_down(index);
    } else {
        refs[last * 2] = refs[last * 2 + 1] = NULL;
    }
}

static void drop_timers_locked(CancellationSource* cts, bool clear_flag) {
    void** refs = s_timers ? words(s_timers) : NULL;
    for (int64_t i = 0; i < s_ntimers; i++) {
        if (refs[i * 2 + 1] == cts && !refs[i * 2]) {
            remove_timer_locked(i);
            break;
        }
    }
    if (clear_flag) __atomic_and_fetch(&cts->disposed, ~CTS_HAS_TIMER, __ATOMIC_RELEASE);
}

static bool add_timer_core(int64_t deadline, csrt_Task* task, CancellationSource* token, bool fail_if_canceled) {
    pthread_once(&s_tcond_once, init_tcond);
    if (!__atomic_load_n(&s_pool_started, __ATOMIC_ACQUIRE)) {  // set once, under s_qlock
        int init_workers = 0;
        bool start_timer = false;
        pthread_mutex_lock(&s_qlock);
        if (!s_pool_started) {
            init_workers = pool_start_locked();
#ifndef __wasi__
            start_timer = true;
#endif
        }
        pthread_mutex_unlock(&s_qlock);
#ifndef __wasi__
        if (init_workers > 0 || start_timer) spawn_workers_unlocked(init_workers, start_timer);
#else
        (void)init_workers; (void)start_timer;
#endif
    }
    csrt_Array* spare_refs = NULL;
    csrt_Array* spare_deadlines = NULL;
    pthread_mutex_lock(&s_tlock);
    for (;;) {
        int64_t cap = s_timers ? s_timers->length / 2 : 0;
        if (s_ntimers < cap) break;
        int64_t ncap = cap ? cap * 2 : 16;
        if (!spare_refs || spare_refs->length < ncap * 2 || !spare_deadlines || spare_deadlines->length < ncap) {
            pthread_mutex_unlock(&s_tlock);
            spare_refs = csrt_new_array(sizeof(void*), ncap * 2);
            if (!spare_refs) return false;  // wasm32: OOM throw returns (CSRT_THROWS)
            spare_deadlines = csrt_new_array_primitive(sizeof(TimerKey), ncap);
            if (!spare_deadlines) return false;
            pthread_mutex_lock(&s_tlock);
            continue;
        }
        if (s_ntimers > 0) {
            size_t ref_bytes = (size_t)s_ntimers * 2 * sizeof(void*);
            CSRT_DIRTY_BEFORE(spare_refs->data, ref_bytes);
            memcpy(spare_refs->data, s_timers->data, ref_bytes);
            CSRT_DIRTY_AFTER(spare_refs->data, ref_bytes);
            memcpy(spare_deadlines->data, s_timer_deadlines->data, (size_t)s_ntimers * sizeof(TimerKey));
        }
        s_timers = spare_refs;
        s_timer_deadlines = spare_deadlines;
        break;
    }
    if (!task && token) {
        if (fail_if_canceled && token->canceled) {
            pthread_mutex_unlock(&s_tlock);
            return false;
        }
        int32_t prev = __atomic_fetch_or(&token->disposed, CTS_HAS_TIMER, __ATOMIC_ACQ_REL);
        if (prev & CTS_DISPOSED) {
            __atomic_and_fetch(&token->disposed, ~CTS_HAS_TIMER, __ATOMIC_RELEASE);
            pthread_mutex_unlock(&s_tlock);
            return false;
        }
        // Keep CTS_HAS_TIMER set while replacing so concurrent csrt_cts_dispose cannot bypass s_tlock.
        if (prev & CTS_HAS_TIMER) drop_timers_locked(token, false);
    }
    // Task.Delay(ms, token): the token registration comes first, so a cancellation between it and this insert
    // already ran csrt_cts_cancel_delay (and canceled the task) without finding the timer. `canceled` flips
    // under s_tlock: seen here, the timer is not inserted; flipped later, csrt_cts_cancel_delay removes it.
    if (task && token && __atomic_load_n(&token->canceled, __ATOMIC_ACQUIRE)) {
        pthread_mutex_unlock(&s_tlock);
        return false;
    }
    TimerKey key = { deadline, ++s_timer_seq };
    int64_t idx = s_ntimers++;
    timer_set_slot(idx, key, task, token);
    timer_sift_up(idx);
    if (deadline < s_timer_wake) pthread_cond_signal(&s_tcond);
    pthread_mutex_unlock(&s_tlock);
    return true;
}

static void add_timer(int64_t deadline, csrt_Task* task, CancellationSource* token) {
    add_timer_core(deadline, task, token, false);
}

bool csrt_cts_transition(CancellationSource* cts);
static bool remove_word_locked(csrt_Array* array, int32_t* count, void* value);

/// Hands every timer due at `now` to the pool, earliest first (ties in creation order). Caller holds s_tlock.
static void fire_due_timers_locked(int64_t now) {
    while (s_ntimers > 0) {
        TimerKey* keys = (TimerKey*)s_timer_deadlines->data;
        if (keys[0].deadline > now) break;
        csrt_Task* t = words(s_timers)[0];
        CancellationSource* token = words(s_timers)[1];
        remove_timer_locked(0);
        bool should_notify = false;
        if (!t && token) {
            __atomic_and_fetch(&token->disposed, ~CTS_HAS_TIMER, __ATOMIC_RELEASE);
            // Flip canceled under s_tlock before unlocking so Wait(token) does not depend on a free
            // pool worker (544 on macOS) and rescheduling sees the transition atomically.
            should_notify = !token->canceled;
            if (should_notify) __atomic_store_n(&token->canceled, 1, __ATOMIC_RELEASE);
        } else if (t && token && token->callbacks) {
            // Detach completed Task.Delay(ms, token) tasks immediately so long-lived tokens do not retain them.
            remove_word_locked(token->callbacks, &token->ncallbacks, t);
        }
        pthread_mutex_unlock(&s_tlock);
        if (t) enqueue(K_TIMER_TASK, t, NULL);
        else if (should_notify) enqueue(K_TIMER_CANCEL, token, NULL);
        pthread_mutex_lock(&s_tlock);
    }
}

#ifndef __wasi__
/// The timer thread: hands expired timers to the pool (earliest first, ties in creation order) and
/// injects a worker when queued work makes no progress for a while (all workers blocked).
static void timer_loop(void) {
    pthread_once(&s_tcond_once, init_tcond);
    int64_t last_progress = -1, last_check = now_ms();
    int64_t last_trim = last_check;
    pthread_mutex_lock(&s_tlock);
    for (;;) {
        int64_t now = now_ms();
        fire_due_timers_locked(now);
        // Give the heap's free pages back once allocation goes quiet (gc.c, "Idle trimming").
        if (now - last_trim >= 500) {
            last_trim = now;
            pthread_mutex_unlock(&s_tlock);
            csrt_gc_idle_trim();
            pthread_mutex_lock(&s_tlock);
        }
        // Starvation: queued work but no dequeue since the last check -> add a worker.
        if (now - last_check >= 100) {
            last_check = now;
            bool spawn = false;
            pthread_mutex_lock(&s_qlock);
            int64_t progress = total_completed_locked();
            if ((s_qcount > 0 || __atomic_load_n(&s_local_total, __ATOMIC_RELAXED) > 0)
                && s_wake.idle == 0 && progress == last_progress && s_workers < MAX_WORKERS) {
                __atomic_store_n(&s_workers, s_workers + 1, __ATOMIC_RELAXED);
                spawn = true;
            }
            last_progress = progress;
            pthread_mutex_unlock(&s_qlock);
            if (spawn) {
                pthread_mutex_unlock(&s_tlock);
                spawn_workers_unlocked(1, false);
                pthread_mutex_lock(&s_tlock);
            }
        }
        // Sleep until the next deadline (at most 100 ms, for the starvation check).
        int64_t next = now + 100;
        if (s_ntimers > 0) {
            int64_t earliest = ((TimerKey*)s_timer_deadlines->data)[0].deadline;
            if (earliest < next) next = earliest;
        }
        int64_t wait = next - now_ms();
        if (wait > 0) s_timer_wake = next;
#if defined(__APPLE__) || defined(_WIN32)
        if (wait > 0) {
            struct timespec relative = { (time_t)(wait / 1000), (long)(wait % 1000) * 1000000 };
            pthread_cond_timedwait_relative_np(&s_tcond, &s_tlock, &relative);
        }
#else
        if (wait > 0) {
            struct timespec ts;
            clock_gettime(CLOCK_MONOTONIC, &ts);
            ts.tv_sec += wait / 1000;
            ts.tv_nsec += (wait % 1000) * 1000000;
            if (ts.tv_nsec >= 1000000000) { ts.tv_sec++; ts.tv_nsec -= 1000000000; }
            pthread_cond_timedwait(&s_tcond, &s_tlock, &ts);
        }
#endif
        s_timer_wake = INT64_MIN;
    }
}
#endif

csrt_Task* csrt_task_delay_token(int32_t ms, CancellationSource* token);
void csrt_token_register(CancellationSource* token, void* entry);

csrt_Task* csrt_task_delay(int32_t ms) { return csrt_task_delay_token(ms, NULL); }

csrt_Task* csrt_task_delay_token(int32_t ms, CancellationSource* token) {
    if (ms < -1) {
        static const csrt_MethodTable mt_range = { NULL, "System.ArgumentOutOfRangeException", 0, 0 };
        csrt_throw(&mt_range, csrt_string_from_utf8("The value needs to be either -1 (signifying an infinite timeout), 0 or a positive integer. (Parameter 'millisecondsDelay')"));
        return NULL;
    }
    if (token && __atomic_load_n(&token->canceled, __ATOMIC_ACQUIRE)) { csrt_Task* t = csrt_task_new(0); t->state = T_CANCELED; return t; }
    if (ms == 0) return csrt_task_completed_task();
    csrt_Task* t = csrt_task_new(0);
    if (ms == -1 && !token) return t;  // never completes
    if (token) csrt_token_register(token, t);  // .NET: the delay's cancellation is a token callback
    if (ms != -1) add_timer(now_ms() + ms, t, token);
    return t;
}

// ---------------------------------------------------------------------------------------------
// CancellationTokenSource / CancellationToken (a token is its source pointer; default = null)
// ---------------------------------------------------------------------------------------------
CancellationSource* csrt_cts_new(void) { return csrt_alloc(&csrt_CancellationTokenSource_MT.header, sizeof(CancellationSource)); }

static bool try_push_word_locked(csrt_Array** array, int32_t* count, void* value, csrt_Array** spare, int64_t* needed) {
    int64_t cap = *array ? (*array)->length : 0;
    if (*count == cap) {
        int64_t ncap = cap ? cap * 2 : 4;
        if (!*spare || (*spare)->length < ncap) { *needed = ncap; return false; }
        csrt_Array* grown = *spare;
        *spare = NULL;
        if (*array && *count > 0) {
            size_t bytes = (size_t)*count * sizeof(void*);
            CSRT_DIRTY_BEFORE(grown->data, bytes);
            memcpy(grown->data, (*array)->data, bytes);
            CSRT_DIRTY_AFTER(grown->data, bytes);
        }
        CSRT_STORE_REF(*array, grown);
    }
    CSRT_STORE_REF(words(*array)[(*count)++], value);
    return true;
}

static bool remove_word_locked(csrt_Array* array, int32_t* count, void* value) {
    for (int32_t i = *count - 1; i >= 0; i--)
        if (words(array)[i] == value) {
            int32_t tail = *count - i - 1;
            if (tail > 0) {
                size_t bytes = (size_t)tail * sizeof(void*);
                CSRT_DIRTY_BEFORE(words(array) + i, bytes);
                memmove(words(array) + i, words(array) + i + 1, bytes);
                CSRT_DIRTY_AFTER(words(array) + i, bytes);
            }
            words(array)[--*count] = NULL;
            return true;
        }
    return false;
}

// Custom-TimeProvider CTS hooks: weak no-ops unless CancellationTokenSource(TimeSpan, TimeProvider)
// links corelib's implementations via csrt_cts_mark_custom_timer. Never called while holding s_tlock.
__attribute__((weak)) void csrt_cts_custom_dispose(CancellationSource* cts) { (void)cts; }
__attribute__((weak)) void csrt_cts_custom_cancel_after(CancellationSource* cts, int64_t ms) { (void)cts; (void)ms; }

void csrt_cts_mark_custom_timer(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    __atomic_fetch_or(&cts->disposed, CTS_CUSTOM_TIMER, __ATOMIC_ACQ_REL);
}

void csrt_cts_clear_custom_timer(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    __atomic_and_fetch(&cts->disposed, ~CTS_CUSTOM_TIMER, __ATOMIC_RELEASE);
}

bool csrt_cts_has_custom_timer(CancellationSource* cts) {
    return cts && (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_CUSTOM_TIMER) != 0;
}

/// The state change of Cancel (callbacks not run yet): false when the source was already canceled.
bool csrt_cts_transition(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    pthread_mutex_lock(&s_tlock);
    bool first = !cts->canceled;
    if (first) __atomic_store_n(&cts->canceled, 1, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&s_tlock);
    if (first && (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_CUSTOM_TIMER))
        csrt_cts_custom_dispose(cts);
    return first;
}

/// Removes the most recently registered callback that hasn't run (registrations run newest first,
/// as in .NET) and marks it as executing on this thread; null (and nothing executing) when none is left.
void* csrt_cts_next_callback(CancellationSource* cts) {
    pthread_mutex_lock(&s_tlock);
    void* entry = NULL;
    if (cts->ncallbacks > 0) {
        entry = words(cts->callbacks)[--cts->ncallbacks];
        words(cts->callbacks)[cts->ncallbacks] = NULL;
        cts->executing_thread = pthread_self();
    }
    CSRT_STORE_REF(cts->executing, entry);
    pthread_mutex_unlock(&s_tlock);
    return entry;
}

/// Cancel's callbacks stopped (the last one threw with throwOnFirstException): nothing executes now.
void csrt_cts_callbacks_done(CancellationSource* cts) {
    pthread_mutex_lock(&s_tlock);
    cts->executing = NULL;
    pthread_mutex_unlock(&s_tlock);
}

/// What a registration is: 1 a Task.Delay task, 2 a linked source, 0 a callback (corelib node).
int32_t csrt_cts_entry_kind(void* entry) {
    const csrt_MethodTable* mt = ((csrt_Object*)entry)->mt;
    return mt == &csrt_Task_MT.header ? 1 : mt == &csrt_CancellationTokenSource_MT.header ? 2 : 0;
}

/// A delay bound to the token is canceled (and its timer dropped).
void csrt_cts_cancel_delay(csrt_Task* task) {
    pthread_mutex_lock(&s_tlock);
    for (int64_t i = 0; i < s_ntimers; i++)
        if (words(s_timers)[i * 2] == task) { remove_timer_locked(i); break; }
    pthread_mutex_unlock(&s_tlock);
    csrt_task_try_cancel(task);
}

bool csrt_cts_is_disposed(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    return (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_DISPOSED) != 0;
}

/// Runs the registrations of a source that was just canceled. This fallback handles the runtime's own
/// registrations (delays, linked sources); programs that register callbacks link the corelib's
/// version instead (CsharpcCoreLib.CancellationRuntime.Notify: exceptions aggregated like .NET's).
__attribute__((weak)) void csrt_cts_notify(CancellationSource* cts, int32_t throw_on_first_exception) {
    (void)throw_on_first_exception;
    void* entry;
    while ((entry = csrt_cts_next_callback(cts))) {
        if (csrt_cts_entry_kind(entry) == 1) csrt_cts_cancel_delay(entry);
        else if (csrt_cts_entry_kind(entry) == 2 && csrt_cts_transition(entry)) csrt_cts_notify(entry, 0);
    }
}

/// Cancel from a timer (CancelAfter) or the runtime: no disposed check (a disposed source has no timers).
void csrt_cts_cancel(CancellationSource* cts) {
    if (csrt_cts_transition(cts)) csrt_cts_notify(cts, 0);
}

static CSRT_THROWS void throw_cts_disposed(void) {
    csrt_throw_object(csrt_object_disposed_exception_new("The CancellationTokenSource has been disposed."));
}

/// CancellationTokenSource.Cancel() / Cancel(bool).
void csrt_cts_cancel_checked(CancellationSource* cts, bool throw_on_first_exception) {
    if (csrt_cts_is_disposed(cts)) { throw_cts_disposed(); return; }
    if (csrt_cts_transition(cts)) csrt_cts_notify(cts, throw_on_first_exception ? 1 : 0);
}

/// CancellationTokenSource.Token: the source itself; ObjectDisposedException once disposed.
CancellationSource* csrt_cts_token(CancellationSource* cts) {
    if (csrt_cts_is_disposed(cts)) throw_cts_disposed();
    return cts;
}

/// CancellationTokenSource.Dispose(): pending CancelAfter timers stop, a linked source leaves the
/// sources it is registered on. Registrations stay (Unregister still finds them, as in .NET).
void csrt_cts_dispose(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    int32_t flags = __atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE);
    if (flags & CTS_DISPOSED) return;
    // Fast path: no armed timer and no linked parents -> publish CTS_DISPOSED without taking s_tlock.
    if (flags == 0 && __atomic_compare_exchange_n(&cts->disposed, &flags, CTS_DISPOSED, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        return;
    bool dispose_custom = false;
    pthread_mutex_lock(&s_tlock);
    flags = __atomic_fetch_or(&cts->disposed, CTS_DISPOSED, __ATOMIC_ACQ_REL);
    if (!(flags & CTS_DISPOSED)) {
        dispose_custom = (flags & CTS_CUSTOM_TIMER) != 0;
        if (flags & CTS_HAS_TIMER) drop_timers_locked(cts, true);
        for (int32_t i = 0; i < cts->nparents; i++) {
            CancellationSource* parent = words(cts->parents)[i];
            if (parent->callbacks) remove_word_locked(parent->callbacks, &parent->ncallbacks, cts);
        }
    }
    pthread_mutex_unlock(&s_tlock);
    if (dispose_custom) csrt_cts_custom_dispose(cts);
}

/// CancellationTokenSource.Dispose(bool): the base implementation (disposing: Dispose's work).
void csrt_cts_dispose_bool(CancellationSource* cts, bool disposing) {
    if (!cts) csrt_throw_null_reference();
    if (disposing) csrt_cts_dispose(cts);
}

/// CancellationTokenSource.Dispose(): Dispose(true) through the vtable, so a derived class's override runs.
void csrt_cts_dispose_virtual(CancellationSource* cts) {
    if (!cts) csrt_throw_null_reference();
    void (*dispose)(CancellationSource*, bool) = (void (*)(CancellationSource*, bool))((void* const*)(cts->mt + 1))[4];
    dispose(cts, true);
}

/// A virtual call of Dispose(bool) (from a class deriving from CancellationTokenSource).
void csrt_cts_dispose_bool_virtual(CancellationSource* cts, bool disposing) {
    if (!cts) csrt_throw_null_reference();
    void (*dispose)(CancellationSource*, bool) = (void (*)(CancellationSource*, bool))((void* const*)(cts->mt + 1))[4];
    dispose(cts, disposing);
}

/// `: base(millisecondsDelay)` of a class deriving from CancellationTokenSource: the timer of the
/// CancellationTokenSource(int) constructor on the already allocated (zeroed) source.
void csrt_cts_init_after(CancellationSource* cts, int32_t ms) {
    if (ms == 0) cts->canceled = 1;
    else if (ms > 0) add_timer(now_ms() + ms, NULL, cts);
}

/// CancellationTokenSource.TryReset(): an uncanceled source forgets its registrations and timers.
bool csrt_cts_try_reset(CancellationSource* cts) {
    if (csrt_cts_is_disposed(cts)) throw_cts_disposed();
    pthread_mutex_lock(&s_tlock);
    int32_t flags = __atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE);
    bool reset = !cts->canceled && !(flags & CTS_CUSTOM_TIMER);
    if (reset) {
        if (flags & CTS_HAS_TIMER)
            drop_timers_locked(cts, true);
        for (int32_t i = 0; i < cts->ncallbacks; i++) words(cts->callbacks)[i] = NULL;
        cts->ncallbacks = 0;
    }
    pthread_mutex_unlock(&s_tlock);
    return reset;
}

CancellationSource* csrt_cts_new_after(int32_t ms) {
    CancellationSource* cts = csrt_cts_new();
    if (ms == 0) cts->canceled = 1;
    else if (ms > 0) add_timer(now_ms() + ms, NULL, cts);
    return cts;
}

void csrt_cts_cancel_after(CancellationSource* cts, int32_t ms) {
    if (csrt_cts_is_disposed(cts)) { throw_cts_disposed(); return; }
    if (__atomic_load_n(&cts->canceled, __ATOMIC_ACQUIRE)) return;
    if (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_CUSTOM_TIMER) {
        csrt_cts_custom_cancel_after(cts, (int64_t)ms);
        return;
    }
    if (ms > 0) {
        // add_timer_core drops any prior timer on cts under the same s_tlock acquisition.
        add_timer(now_ms() + ms, NULL, cts);
        return;
    }
    if (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_HAS_TIMER) {
        pthread_mutex_lock(&s_tlock);
        if (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_HAS_TIMER)
            drop_timers_locked(cts, true);
        pthread_mutex_unlock(&s_tlock);
    }
    if (ms == 0) csrt_cts_cancel(cts);
}

void csrt_cts_cancel_after_custom(CancellationSource* cts, int64_t ms) {
    if (csrt_cts_is_disposed(cts)) { throw_cts_disposed(); return; }
    if (__atomic_load_n(&cts->canceled, __ATOMIC_ACQUIRE)) return;
    csrt_cts_custom_cancel_after(cts, ms);
}

/// Re-arms an uncanceled, undisposed CTS timer in place (used by System.Threading.Timer.Change);
/// returns 0 if the source was already canceled or disposed so the caller can allocate a fresh one.
int32_t csrt_cts_try_cancel_after(CancellationSource* cts, int32_t ms) {
    if (!cts || ms <= 0 || __atomic_load_n(&cts->canceled, __ATOMIC_ACQUIRE)
        || (__atomic_load_n(&cts->disposed, __ATOMIC_ACQUIRE) & CTS_DISPOSED))
        return 0;
    return add_timer_core(now_ms() + ms, NULL, cts, true) ? 1 : 0;
}

bool csrt_token_is_cancellation_requested(CancellationSource* token) { return token && __atomic_load_n(&token->canceled, __ATOMIC_ACQUIRE); }

void csrt_token_throw_if_cancellation_requested(CancellationSource* token) {
    if (csrt_token_is_cancellation_requested(token)) csrt_throw_object(csrt_operation_canceled_exception_new(token));
}

/// new CancellationToken(true): one canceled source shared by every such token (.NET's s_canceledSource).
static CancellationSource* s_canceled_source;
CancellationSource* csrt_token_new(bool canceled) {
    if (!canceled) return NULL;
    CancellationSource* source = __atomic_load_n(&s_canceled_source, __ATOMIC_ACQUIRE);
    if (source) return source;
    CancellationSource* created = csrt_cts_new();
    created->canceled = 1;
    if (!__atomic_compare_exchange_n(&s_canceled_source, &source, created, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) return source;
    return created;
}

/// A registration of the runtime's own (a Task.Delay task or a linked source): canceled at once when
/// the token already is.
void csrt_token_register(CancellationSource* token, void* entry) {
    if (!token) return;  // CancellationToken.None never cancels
    csrt_Array* spare = NULL;
    for (;;) {
        pthread_mutex_lock(&s_tlock);
        if (token->canceled) {
            pthread_mutex_unlock(&s_tlock);
            if (csrt_cts_entry_kind(entry) == 1) csrt_task_try_cancel(entry);
            else csrt_cts_cancel(entry);
            return;
        }
        int64_t needed = 0;
        if (try_push_word_locked(&token->callbacks, &token->ncallbacks, entry, &spare, &needed)) {
            pthread_mutex_unlock(&s_tlock);
            return;
        }
        pthread_mutex_unlock(&s_tlock);
        spare = csrt_new_array(sizeof(void*), needed);
        if (!spare) return;  // wasm32: OOM throw returns (CSRT_THROWS)
    }
}

/// CancellationToken.Register's node (corelib): 0 registered, 1 the token is canceled already (the
/// caller runs the callback now), 2 not registered (the source was disposed: .NET drops the callback).
int32_t csrt_cts_register_node(CancellationSource* token, void* node) {
    csrt_Array* spare = NULL;
    for (;;) {
        pthread_mutex_lock(&s_tlock);
        int32_t result = token->canceled ? 1 : (__atomic_load_n(&token->disposed, __ATOMIC_ACQUIRE) & CTS_DISPOSED) ? 2 : 0;
        if (result != 0) {
            pthread_mutex_unlock(&s_tlock);
            return result;
        }
        int64_t needed = 0;
        if (try_push_word_locked(&token->callbacks, &token->ncallbacks, node, &spare, &needed)) {
            pthread_mutex_unlock(&s_tlock);
            return 0;
        }
        pthread_mutex_unlock(&s_tlock);
        spare = csrt_new_array(sizeof(void*), needed);
        if (!spare) return -1;  // wasm32: OOM throw returns (CSRT_THROWS); -1 is distinct from 0/1/2 (disposed)
    }
}

/// CancellationTokenRegistration.Unregister(): true when the callback was removed before it ran.
bool csrt_cts_unregister(CancellationSource* token, void* node) {
    pthread_mutex_lock(&s_tlock);
    bool removed = token->callbacks && remove_word_locked(token->callbacks, &token->ncallbacks, node);
    pthread_mutex_unlock(&s_tlock);
    return removed;
}

/// CancellationTokenRegistration.Dispose() of a callback that is running: waits for it to finish,
/// unless it is running on this thread (Dispose from inside the callback).
void csrt_cts_wait_for_callback(CancellationSource* token, void* node) {
    for (;;) {
        pthread_mutex_lock(&s_tlock);
        bool running = token->executing == node && !pthread_equal(token->executing_thread, pthread_self());
        pthread_mutex_unlock(&s_tlock);
        if (!running) return;
        sched_yield();
    }
}

/// Registers `linked` on `token`, remembering the token for Dispose.
void csrt_cts_link(CancellationSource* linked, CancellationSource* token) {
    if (!token) return;
    __atomic_fetch_or(&linked->disposed, CTS_HAS_PARENTS, __ATOMIC_ACQ_REL);
    csrt_Array* spare = NULL;
    for (;;) {
        pthread_mutex_lock(&s_tlock);
        if (__atomic_load_n(&linked->disposed, __ATOMIC_ACQUIRE) & CTS_DISPOSED) {
            pthread_mutex_unlock(&s_tlock);
            return;
        }
        int64_t needed = 0;
        if (try_push_word_locked(&linked->parents, &linked->nparents, token, &spare, &needed)) {
            pthread_mutex_unlock(&s_tlock);
            break;
        }
        pthread_mutex_unlock(&s_tlock);
        spare = csrt_new_array(sizeof(void*), needed);
        if (!spare) return;  // wasm32: OOM throw returns (CSRT_THROWS)
    }
    csrt_token_register(token, linked);
    if (__atomic_load_n(&linked->disposed, __ATOMIC_ACQUIRE) & CTS_DISPOSED)
        csrt_cts_unregister(token, linked);
}

/// CancellationTokenSource.CreateLinkedTokenSource(a, b): canceled when either token is (registered
/// on both as a callback entry; canceled at once if one already is).
CancellationSource* csrt_cts_new_linked(CancellationSource* a, CancellationSource* b) {
    CancellationSource* cts = csrt_cts_new();
    csrt_cts_link(cts, a);
    csrt_cts_link(cts, b);
    return cts;
}

// ---------------------------------------------------------------------------------------------
// Combinators and Task.Run
// ---------------------------------------------------------------------------------------------
/// Task.WhenAll / WhenAny's argument checks, before anything is registered: no null array (ArgumentNullException),
/// no null element (ArgumentException), and for WhenAny at least one task. False where wasm32 returns from the throw.
static bool check_when_tasks(csrt_Array* tasks, bool require_any) {
    if (!tasks) { csrt_throw(&mt_argument_null, csrt_string_from_utf8("Value cannot be null. (Parameter 'tasks')")); return false; }
    if (require_any && tasks->length == 0) {
        csrt_throw(&mt_argument, csrt_string_from_utf8("The tasks argument contains no tasks. (Parameter 'tasks')"));
        return false;
    }
    for (int64_t i = 0; i < tasks->length; i++)
        if (!words(tasks)[i]) {
            csrt_throw(&mt_argument, csrt_string_from_utf8("The tasks argument included a null value. (Parameter 'tasks')"));
            return false;
        }
    return true;
}

csrt_Task* csrt_task_when_all(csrt_Array* tasks, int32_t element_size) {
    if (!check_when_tasks(tasks, false)) return NULL;
    csrt_Task* result = csrt_task_new(element_size > 0 ? (int32_t)sizeof(void*) : 0);
    WhenAllState* s = csrt_alloc(&csrt_Object_MT.header, sizeof(WhenAllState));
    CSRT_STORE_REF(s->result, result);
    CSRT_STORE_REF(s->tasks, tasks);
    s->element_size = element_size;
    int64_t len = tasks->length;
    if (len <= INT32_MAX - 1) {
        // Reserve all slots plus the +1 registration guard up front so completed tasks avoid
        // task_lock and per-item atomic contention on s->remaining.
        s->remaining = (int32_t)len + 1;
        int32_t completed_early = 1;
        for (int64_t i = 0; i < len; i++) {
            csrt_Task* t = words(tasks)[i];
            int32_t st = task_state(t);
            if (st == T_DONE) { completed_early++; continue; }
            if (st != T_PENDING) {
                if (s->element_size == 0 && !when_all_record_failed(s, t)) return NULL;
                completed_early++;
                continue;
            }
            if (!add_continuation(t, K_WHEN_ALL, s)) {
                if (s->element_size == 0 && task_state(t) != T_DONE && !when_all_record_failed(s, t)) return NULL;
                completed_early++;
            }
        }
        if (__atomic_sub_fetch(&s->remaining, completed_early, __ATOMIC_ACQ_REL) == 0)
            when_all_finish(s, false);
        return result;
    }
    s->remaining = 1;  // guard: completes only after registration
    for (int64_t i = 0; i < len; i++) {
        csrt_Task* t = words(tasks)[i];
        __atomic_add_fetch(&s->remaining, 1, __ATOMIC_ACQ_REL);
        if (!add_continuation(t, K_WHEN_ALL, s)) when_all_step(s, t, false);
    }
    when_all_step(s, NULL, false);
    return result;
}

csrt_Task* csrt_task_when_any(csrt_Array* tasks) {
    if (!check_when_tasks(tasks, true)) return NULL;
    csrt_Task* result = csrt_task_new(sizeof(void*));
    for (int64_t i = 0; i < tasks->length; i++) {
        csrt_Task* t = words(tasks)[i];
        if (task_state(t) != T_PENDING) { when_any_complete_direct(result, t); return result; }
    }
    WhenAnyState* s = csrt_alloc(&csrt_Object_MT.header, sizeof(WhenAnyState));
    CSRT_STORE_REF(s->result, result);
    CSRT_STORE_REF(s->tasks, tasks);
    for (int64_t i = 0; i < tasks->length; i++) {
        if (__atomic_load_n(&s->won, __ATOMIC_ACQUIRE)) break;
        csrt_Task* t = words(tasks)[i];
        if (!add_continuation(t, K_WHEN_ANY, s)) { when_any_hit(s, t, false); break; }
    }
    if (__atomic_load_n(&s->won, __ATOMIC_ACQUIRE))
        detach_when_any_losers(s, *(csrt_Task**)result->payload);
    return result;
}

/// Task.Run(Action): runs on the thread pool.
csrt_Task* csrt_task_run_action(void* del) {
    if (!del) csrt_throw_null_reference();
    csrt_Task* t = csrt_task_new(0);
    t->flags = TF_DELEGATE | (8 /* DenyChildAttach */ << TF_OPTIONS_SHIFT);
    enqueue(K_RUN_ACTION, del, t);
    return t;
}

/// Task.Run(Func<Task>) / Task.Run(Func<Task<T>>): the returned task is unwrapped.
csrt_Task* csrt_task_run_func_task(void* del, int32_t payload_size) {
    if (!del) csrt_throw_null_reference();
    csrt_Task* t = csrt_task_new(payload_size);
    enqueue(K_RUN_FUNC_TASK, del, t);
    return t;
}

/// Task.Run(Func<T>) for a non-task T: `thunk(&call)` (compiler-generated per T) invokes the
/// delegate and stores the result into the task's payload. The delegate and thunk live in two
/// trailing pointer slots on the task until dequeued (no separate wrapper allocation);
/// csrt_Task_MT scans conservatively so GC keeps `del` alive while queued.
typedef struct { void* del; csrt_Task* task; } RunThunkCall;

csrt_Task* csrt_task_run_thunk(void (*thunk)(void*), void* del, int32_t payload_size) {
    if (!del) csrt_throw_null_reference();
    CSRT_TASK_SITE();
    int64_t off = task_state_offset(payload_size);
    csrt_Task* t = csrt_alloc(&csrt_Task_MT.header, off + 2 * (int64_t)sizeof(void*));
    if (!t) return NULL;
    t->payload_size = payload_size;
    t->flags = TF_DELEGATE | (8 /* DenyChildAttach */ << TF_OPTIONS_SHIFT);
    void** slots = (void**)((uint8_t*)t + off);
    CSRT_STORE_REF(slots[0], del);
    slots[1] = (void*)thunk;
    enqueue(K_RUN_THUNK, t, NULL);
    return t;
}

// Task.CurrentId: the delegate task this thread is executing (its inline continuations included, as in
// .NET, where they run before the task's execution scope ends); null outside one.
static _Thread_local csrt_Task* tl_current_task;

int32_t csrt_task_current_id(void) { return tl_current_task ? csrt_task_id(tl_current_task) : 0; }
void* csrt_task_swap_current(void* task) { void* saved = tl_current_task; tl_current_task = task; return saved; }

static void invoke_cts_notify(void* cts) { csrt_cts_notify(cts, 0); }

static void run_item(intptr_t kind, void* a, void* b) {
    csrt_Task* saved_current = tl_current_task;
    switch (kind) {
        case K_RESUME: csrt_coro_resume(a); break;
        case K_INVOKE: invoke_action(a); break;
        case K_INVOKE_STATE: {
            StateCall call = { a, b };
            void* exception = csrt_call_catching_void(invoke_with_state, &call);
            if (exception) csrt_unhandled_exception(exception);
            break;
        }
        case K_RUN_ACTION: {
            Delegate* d = a;
            tl_current_task = b;
            __atomic_or_fetch(&((csrt_Task*)b)->flags, TF_RUNNING, __ATOMIC_RELEASE);
            void* exception = csrt_call_catching_void((void (*)(void*))d->fn, d->target);
            if (exception) csrt_task_fault(b, exception);
            else csrt_task_complete(b);
            break;
        }
        case K_RUN_FUNC_TASK: {
            Delegate* d = a;
            csrt_Task* inner = NULL;
            tl_current_task = csrt_task_new(0); // .NET's hidden delegate task behind the unwrapping proxy
            void* exception = csrt_call_catching_ptr((void* (*)(void*))d->fn, d->target, (void**)&inner);
            // Task.Run's proxy looks for an OperationCanceledException (UnwrapPromise lookForOce): it cancels the
            // proxy, as it does an async method.
            if (exception) csrt_task_try_fault_async(b, exception);
            else if (!inner) csrt_task_cancel(b);  // a null task is a cancellation (UnwrapPromise)
            else if (!add_continuation(inner, K_CHAIN, b)) chain(inner, b);
            break;
        }
        case K_RUN_THUNK: {
            csrt_Task* t = a;
            void** slots = (void**)((uint8_t*)t + task_state_offset(t->payload_size));
            void* del = slots[0];
            void (*thunk)(void*) = (void (*)(void*))slots[1];
            slots[0] = NULL;
            slots[1] = NULL;
            RunThunkCall call = { del, t };
            tl_current_task = t;
            __atomic_or_fetch(&t->flags, TF_RUNNING, __ATOMIC_RELEASE);
            void* exception = csrt_call_catching_void(thunk, &call);
            if (exception) csrt_task_fault(t, exception);
            else csrt_task_complete(t);
            break;
        }
#ifdef _WIN32
        case K_IO: tl_bulk = s_port->run(a, b); break;
#endif
        case K_TIMER_TASK: csrt_task_try_complete(a); break;
        // Timer thread already transitioned the source; only run registrations here.
        case K_TIMER_CANCEL: {
            void* exception = csrt_call_catching_void(invoke_cts_notify, a);
            if (exception) csrt_unhandled_exception(exception);
            break;
        }
    }
    tl_current_task = saved_current;
}

#ifdef __wasi__
// A work item runs with the execution-context flow captured when it was queued; the only thread may be
// inside other code (Thread.Sleep, a wait), whose flow comes back afterwards.
static void run_flowed_item(intptr_t kind, void* a, void* b, void* flow) {
    void* saved = csrt_tl_flow;
    csrt_tl_flow = flow;
    run_item(kind, a, b);
    csrt_tl_flow = saved;
}

static void sleep_ms_until(int64_t deadline) {
    int64_t wait = deadline - now_ms();
    if (wait <= 0) return;
    struct timespec ts = { (time_t)(wait / 1000), (long)(wait % 1000) * 1000000 };
    nanosleep(&ts, NULL);
}

/// One step of the single-threaded scheduler: run a queued work item, or else wait for the earliest
/// timer (but not past `limit`, -1 = no limit) and fire the timers due. False: nothing to wait for.
static bool scheduler_step(int64_t limit) {
    intptr_t kind; void* a; void* b; void* flow;
    if (dequeue_locked(&kind, &a, &b, &flow)) {
        run_flowed_item(kind, a, b, flow);
        return true;
    }
    if (s_ntimers == 0) return false;
    int64_t next = ((TimerKey*)s_timer_deadlines->data)[0].deadline;
    if (limit >= 0 && next > limit) next = limit;
    sleep_ms_until(next);
    pthread_mutex_lock(&s_tlock);
    fire_due_timers_locked(now_ms());
    pthread_mutex_unlock(&s_tlock);
    return true;
}

/// Blocks until `t` completes (async Main, .Result, .Wait(), GetResult()), running the queued work
/// and timers that would run on pool threads meanwhile.
void csrt_task_wait(csrt_Task* t) {
    while (!csrt_task_is_completed(t))
        if (!scheduler_step(-1))
            async_fail("csharpc: deadlock: waiting for a task that no queued work or timer can complete "
                       "(WebAssembly runs a single thread).");
}

/// One scheduler step for waits on the only thread (threads.c's events): false when nothing is queued and
/// no timer is due before `limit` (-1 = no limit) could change what the caller waits for.
bool csrt_scheduler_step(int64_t limit) { return scheduler_step(limit); }

/// Thread.Sleep on the only thread: what pool threads would do meanwhile happens here.
void csrt_scheduler_run_until(int64_t deadline) {
    while (now_ms() < deadline && scheduler_step(deadline)) {}
    sleep_ms_until(deadline);
}

int64_t csrt_scheduler_now_ms(void) { return now_ms(); }

/// Thread.Yield / Sleep(0): run one queued work item or due timer, if any.
bool csrt_scheduler_yield(void) {
    pthread_mutex_lock(&s_tlock);
    fire_due_timers_locked(now_ms());
    pthread_mutex_unlock(&s_tlock);
    intptr_t kind; void* a; void* b; void* flow;
    if (!dequeue_locked(&kind, &a, &b, &flow)) return false;
    run_flowed_item(kind, a, b, flow);
    return true;
}

/// Drains ready queued work and due timers without blocking (browser-wasm JS event loop pump).
/// Returns -1 if no timers remain pending, or milliseconds (>= 0) until the earliest timer.
int64_t csrt_scheduler_pump(void) {
    for (;;) {
        pthread_mutex_lock(&s_tlock);
        fire_due_timers_locked(now_ms());
        pthread_mutex_unlock(&s_tlock);
        intptr_t kind; void* a; void* b; void* flow;
        if (!dequeue_locked(&kind, &a, &b, &flow)) break;
        run_flowed_item(kind, a, b, flow);
    }
    pthread_mutex_lock(&s_tlock);
    int64_t next = -1;
    if (s_ntimers > 0) {
        int64_t wait = ((TimerKey*)s_timer_deadlines->data)[0].deadline - now_ms();
        next = wait > 0 ? wait : 0;
    }
    pthread_mutex_unlock(&s_tlock);
    return next;
}
#else
/// A pool worker is about to block outside the queue (Task.Wait, SemaphoreSlim, …): count it as
/// blocked and inject another worker if every worker would otherwise be stuck. Without this,
/// BlockingCollection producers that fill a bounded collection can occupy every pool thread in
/// SemaphoreSlim.Wait while consumers sit queued — a hang under load (macOS CI flake on 544).
static void pool_enter_blocking_wait(void) {
    if (!tl_worker) return;
    if (tl_blocking_depth++ > 0) return;
    bool has_local = tl_worker_id >= 0 && local_count_approx(&s_local_queues[tl_worker_id]) > 0;
    bool spawn = false;
    pthread_mutex_lock(&s_qlock);
    __atomic_store_n(&s_blocked, s_blocked + 1, __ATOMIC_RELAXED);
    Sleeper* sleeper = has_local ? wake_worker_locked(&spawn) : NULL;
    if (!sleeper && !spawn && s_wake.idle == 0 && s_workers - s_blocked <= 0 && s_workers < MAX_WORKERS) {
        __atomic_store_n(&s_workers, s_workers + 1, __ATOMIC_RELAXED);
        spawn = true;
    }
    unlock_and_signal(sleeper);
    if (spawn) spawn_workers_unlocked(1, false);
}

static void pool_leave_blocking_wait(void) {
    if (!tl_worker) return;
    if (--tl_blocking_depth > 0) return;
    pthread_mutex_lock(&s_qlock);
    __atomic_store_n(&s_blocked, s_blocked - 1, __ATOMIC_RELAXED);
    pthread_mutex_unlock(&s_qlock);
}

/// Blocks the calling thread until `t` completes (async Main, .Result, .Wait(), GetResult()).
void csrt_task_wait(csrt_Task* t) {
    if (csrt_task_is_completed(t)) return;
    if (__builtin_expect(!__atomic_load_n(&s_pool_started, __ATOMIC_ACQUIRE), 0)) {
        int init_workers = 0;
        bool start_timer = false;
        pthread_mutex_lock(&s_qlock);
        if (!s_pool_started) { init_workers = pool_start_locked(); start_timer = true; }
        pthread_mutex_unlock(&s_qlock);
        if (init_workers > 0 || start_timer) spawn_workers_unlocked(init_workers, start_timer);
    }
    pool_enter_blocking_wait();
    // Under the task's lock: either try_finish sees the flag, or we see the task completed.
    task_lock(t);
    if (task_state(t) == T_PENDING) __atomic_or_fetch(&t->flags, TF_WAITED, __ATOMIC_RELAXED);
    task_unlock(t);
    pthread_mutex_lock(&s_wlock);
    if (!csrt_task_is_completed(t)) {
        csrt_thread_wait_enter();
        while (!csrt_task_is_completed(t)) pthread_cond_wait(&s_wcond, &s_wlock);
        csrt_thread_wait_leave();
    }
    pthread_mutex_unlock(&s_wlock);
    pool_leave_blocking_wait();
}
#endif

// ---------------------------------------------------------------------------------------------
// Iterators
// ---------------------------------------------------------------------------------------------
/// `mt` is a compiler-emitted iterator method table (ModuleCodeGen.Async.cs) whose interface map
/// implements IEnumerable<T>/IEnumerator<T>/IDisposable (or the async counterparts).
csrt_Iterator* csrt_iterator_new(const csrt_MethodTable* mt, int32_t payload_size, void* clone, void* args) {
    csrt_Iterator* it = csrt_alloc(mt, (int64_t)sizeof(csrt_Iterator) + (payload_size > 0 ? payload_size : 0));
    it->clone = (void* (*)(void*))clone;
    CSRT_STORE_REF(it->args, args);
    return it;
}

void csrt_iterator_set_frame(csrt_Iterator* it, void* frame) { CSRT_STORE_REF(it->frame, frame); }

bool csrt_is_iterator(void* obj) { return obj && (((csrt_Object*)obj)->mt->flags & CSRT_MT_ITERATOR); }

static csrt_Iterator* require_iterator(void* obj) {
    if (!obj) csrt_throw_null_reference();
    if (!csrt_is_iterator(obj)) {
        fflush(stdout);
        fprintf(stderr, "Unhandled exception. System.NotSupportedException: csharpc: enumerating a '%s' is not supported yet.\n",
                csrt_mt_name(((csrt_Object*)obj)->mt));
        abort();
    }
    return obj;
}

void* csrt_iterator_get_enumerator(void* obj) {
    csrt_Iterator* it = require_iterator(obj);
    if (!it->taken && it->state == 0) { it->taken = 1; return it; }
    if (!it->clone) return it;
    csrt_Iterator* fresh = it->clone(it->args);
    fresh->taken = 1;
    return fresh;
}

// An exception that escaped an iterator body during MoveNext()/Dispose(): the coroutine catches it,
// finishes, and parks it here; the C caller (same thread) rethrows it to the foreach. Thread-local,
// and the GC scans every thread's TLS.
static _Thread_local void* s_iterator_exception;

void csrt_iterator_fault(csrt_Iterator* it, void* exception) {
    it->state = 2;
    s_iterator_exception = exception;
}

static void rethrow_iterator_exception(void) {
    void* e = s_iterator_exception;
    if (!e) return;
    s_iterator_exception = NULL;
    // No csrt_trace_new_stack: the search already walked on into MoveNext's callers, recording them.
    csrt_propagate(e);  // the same dispatch: .NET's MoveNext doesn't catch (eh.c, csrt_eh_iterator_clause)
}

bool csrt_iterator_move_next(void* obj) {
    csrt_Iterator* it = require_iterator(obj);
    if (it->state == 2) return false;
    it->state = 0;
    csrt_coro_resume(it->frame);
    rethrow_iterator_exception();
    return it->state == 1;
}

void* csrt_iterator_current_ptr(void* obj) { return require_iterator(obj)->payload; }

_Noreturn void csrt_iterator_reset(void* obj) {
    (void)obj;
    fflush(stdout);
    fputs("Unhandled exception. System.NotSupportedException: Specified method is not supported.\n", stderr);
    abort();
}

/// Dispose(): a suspended iterator is destroyed, which runs its pending finally blocks.
void csrt_iterator_dispose(void* obj) {
    if (!obj || !csrt_is_iterator(obj)) return;
    csrt_Iterator* it = obj;
    if (it->state == 2) return;
    it->state = 2;
    csrt_coro_destroy(it->frame);
    rethrow_iterator_exception();
}

/// ValueTask.AsTask(): default(ValueTask) is a null task pointer meaning "completed, default result".
csrt_Task* csrt_valuetask_as_task(csrt_Task* t, int32_t payload_size) {
    if (t) return t;
    // A completed non-generic ValueTask's AsTask() is Task.CompletedTask in .NET, not a new task: Kestrel's
    // response writes end in WriteAsync(...).AsTask() on every request.
    if (payload_size == 0) return csrt_task_completed_task();
    csrt_Task* done = csrt_task_new(payload_size);
    done->state = T_DONE;
    return done;
}

// ---------------------------------------------------------------------------------------------
// Async iterators (IAsyncEnumerable<T>): each MoveNextAsync() returns a pending ValueTask<bool>
// (a csrt task) that the next `yield return` completes with true, or the end with false.
// The pending task lives in the iterator's `reserved` slot.
// ---------------------------------------------------------------------------------------------
static void complete_pending(csrt_Iterator* it, bool value) {
    csrt_Task* t = it->reserved;
    if (!t) return;
    it->reserved = NULL;
    t->payload[0] = value;
    csrt_task_complete(t);
}

void csrt_async_iterator_yielded(csrt_Iterator* it) { complete_pending(it, true); }

/// An exception escaped an async iterator: the pending MoveNextAsync() task faults with it.
void csrt_async_iterator_fault(csrt_Iterator* it, void* exception) {
    it->state = 2;
    csrt_Task* t = it->reserved;
    if (!t) { s_iterator_exception = exception; return; }
    it->reserved = NULL;
    csrt_task_fault(t, exception);
}
void csrt_async_iterator_finished(csrt_Iterator* it) { complete_pending(it, false); }

csrt_Task* csrt_async_iterator_move_next(void* obj) {
    csrt_Iterator* it = require_iterator(obj);
    csrt_Task* t = csrt_task_new(1);
    if (it->state == 2) { t->state = T_DONE; return t; }
    if (it->reserved) async_fail("MoveNextAsync() called while a previous MoveNextAsync() is still pending.");
    CSRT_STORE_REF(it->reserved, t);
    it->state = 0;
    csrt_coro_resume(it->frame);
    return t;
}

csrt_Task* csrt_async_iterator_dispose(void* obj) {
    csrt_iterator_dispose(obj);
    return NULL;  // default(ValueTask): already completed
}
