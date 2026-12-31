// csrt threads: System.Threading.Thread, Monitor (`lock`), System.Threading.Lock, wait handles,
// a worker pool for Parallel.For/ForEach/Invoke. Built on pthreads; see docs/13-threading.md.
//
// Every managed thread registers with the collector (gc.c) before it touches the managed heap and
// unregisters before it exits. Blocking calls here are fine during a collection: a blocked thread
// is still stopped by the GC's signal handshake (SA_RESTART restarts interrupted syscalls; sleeps
// resume with their remaining time).
#define _GNU_SOURCE
#include "csrt.h"
#include "gc.h"
#include "events.h"

#include <errno.h>
#include "csrt_pthread.h"
#ifndef _WIN32
#include <sched.h>
#endif
#if !defined(_WIN32) && !defined(__wasi__)
#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <sys/types.h>
#endif
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

csrt_String* csrt_string_from_utf8(const char* text);
CSRT_THROWS void csrt_throw_sync(int32_t which, csrt_String* message);  // eh.c: ApplicationException, AbandonedMutexException, SemaphoreFullException
#ifdef _WIN32
int32_t csrt_win32_named_mutex_claim(int32_t session_only, const uint16_t* name, size_t nlen, void** out_handle);
void csrt_win32_handle_close(void* handle);
#endif

static const csrt_MethodTable mt_thread_state = { NULL, "System.Threading.ThreadStateException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_sync_lock = { NULL, "System.Threading.SynchronizationLockException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_argument_null = { NULL, "System.ArgumentNullException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_argument_out_of_range = { NULL, "System.ArgumentOutOfRangeException", 0, 0, NULL, 0, 0 };
static const csrt_MethodTable mt_invalid_operation = { NULL, "System.InvalidOperationException", 0, 0, NULL, 0, 0 };
#ifdef __wasi__
static const csrt_MethodTable mt_platform_not_supported = { NULL, "System.PlatformNotSupportedException", 0, 0, NULL, 0, 0 };
#endif
static const csrt_MethodTable mt_thread_interrupted = { NULL, "System.Threading.ThreadInterruptedException", 0, 0, NULL, 0, 0 };

CSRT_THROWS static void throw_msg(const csrt_MethodTable* mt, const char* message) {
    csrt_throw(mt, csrt_string_from_utf8(message));
}

// ---------------------------------------------------------------------------------------------
// Delegates: { mt, target, fn, invocation_list } (see delegates.c)
// ---------------------------------------------------------------------------------------------
typedef struct Delegate {
    const csrt_MethodTable* mt;
    void* target;
    void* fn;
    csrt_Array* list;
} Delegate;

static void invoke_void(Delegate* d, bool with_arg, void* arg) {
    if (!d) csrt_throw_null_reference();
    int64_t n = d->list ? d->list->length : 1;
    for (int64_t i = 0; i < n; i++) {
        Delegate* e = d->list ? ((Delegate**)d->list->data)[i] : d;
        if (with_arg) ((void (*)(void*, void*))e->fn)(e->target, arg);
        else ((void (*)(void*))e->fn)(e->target);
    }
}

// ---------------------------------------------------------------------------------------------
// Time helpers
// ---------------------------------------------------------------------------------------------
static void deadline_after(struct timespec* ts, int64_t ms) {
    clock_gettime(CLOCK_REALTIME, ts);
    ts->tv_sec += ms / 1000;
    ts->tv_nsec += (ms % 1000) * 1000000;
    if (ts->tv_nsec >= 1000000000) { ts->tv_sec++; ts->tv_nsec -= 1000000000; }
}

// Pool workers blocked in waits must inject replacements (async.c); otherwise bounded queues or
// contended locks/joins can stall every worker while unblocking work sits queued. Hooks stay NULL
// until pool_start_locked() registers them before spawning workers, so non-async binaries using
// lock/Monitor never pull the thread pool or timer thread under Runtime LTO (#1128).
#ifdef __wasi__
static inline void csrt_pool_enter_blocking_wait(void) {}
static inline void csrt_pool_leave_blocking_wait(void) {}
#else
void (*csrt_pool_blocking_enter_hook)(void) = NULL;
void (*csrt_pool_blocking_leave_hook)(void) = NULL;

static inline void csrt_pool_enter_blocking_wait(void) {
    void (*fn)(void) = __atomic_load_n(&csrt_pool_blocking_enter_hook, __ATOMIC_ACQUIRE);
    if (__builtin_expect(fn != NULL, 0)) fn();
}

static inline void csrt_pool_leave_blocking_wait(void) {
    void (*fn)(void) = __atomic_load_n(&csrt_pool_blocking_leave_hook, __ATOMIC_ACQUIRE);
    if (__builtin_expect(fn != NULL, 0)) fn();
}
#endif

/// Thread.Sleep on a thread nothing can interrupt (csrt_thread_sleep): resumes with the remaining
/// time when a GC signal interrupts it.
static void plain_sleep(int32_t ms) {
#ifdef __wasi__
    extern bool csrt_scheduler_yield(void);
    if (ms == 0) { csrt_scheduler_yield(); return; }
#endif
    if (ms == 0) { sched_yield(); return; }
#ifdef __wasi__
    // The only thread: run what pool threads would run meanwhile (queued tasks, timers).
    if (ms == -1) {
        fflush(stdout);
        fputs("csharpc: deadlock: Thread.Sleep(Timeout.Infinite) on WebAssembly's only thread never returns\n", stderr);
        csrt_fail_unhandled();
    }
    extern int64_t csrt_scheduler_now_ms(void);
    extern void csrt_scheduler_run_until(int64_t deadline);
    csrt_scheduler_run_until(csrt_scheduler_now_ms() + ms);
    return;
#elif defined(_WIN32)
    if (ms == -1) { for (;;) { struct timespec day = { 86400, 0 }; nanosleep(&day, NULL); } }
#else
    if (ms == -1) { for (;;) pause(); }
#endif
    struct timespec req = { ms / 1000, (long)(ms % 1000) * 1000000 }, rem;
    while (nanosleep(&req, &rem) != 0 && errno == EINTR) req = rem;
}

#ifdef __wasi__
/// Thread.Yield on the only thread: let one queued work item run, as another thread would.
bool csrt_thread_yield(void) {
    extern bool csrt_scheduler_yield(void);
    return csrt_scheduler_yield();
}
#else
bool csrt_thread_yield(void) { sched_yield(); return true; }
#endif

// The mutex operations (see "Mutex" below), reached through one pointer that only the mutex constructors set:
// the generic wait and set paths and the end of a thread stay free of the mutex code (and of its size) in
// programs that never create a mutex.
struct csrt_Event;
enum { MUTEX_READY, MUTEX_TAKE, MUTEX_THROW_ABANDONED, MUTEX_RELEASE, MUTEX_CLOSE, MUTEX_ABANDON_ALL, SEMAPHORE_THROW_FULL };
static intptr_t (*s_mutex_op)(int op, struct csrt_Event* e);
static _Thread_local void* tl_owned_mutexes;  // the mutexes this thread owns (a GC root: the TLS block is scanned)

// ---------------------------------------------------------------------------------------------
// System.Threading.Thread
// ---------------------------------------------------------------------------------------------
enum { THREAD_UNSTARTED, THREAD_RUNNING, THREAD_STOPPED };

typedef struct csrt_Thread {
    const csrt_MethodTable* mt;
    Delegate* start;
    void* parameter;
    csrt_String* name;
    int32_t id;
    _Atomic int32_t state;
    atomic_bool background;
    bool parameterized;
    int32_t priority_xor_normal; // Thread.Priority ^ ThreadPriority.Normal (2): the zero-initialised object reads Normal
    bool pool;               // a Parallel.For pool worker (always background)
    bool threadpool;         // Thread.IsThreadPoolThread: an async.c pool worker or a Parallel.For pool worker
    bool pool_dirty;         // a pool thread's Name, IsBackground or Priority changed: restored after the work item, as .NET does
    void* flow;              // the starting thread's execution-context flow (csrt_tl_flow), captured by Start
    atomic_bool interrupted; // Thread.Interrupt pending (consumed by the next interruptible wait)
    pthread_cond_t* wait_cond;    // the interruptible wait in progress (under wait_guard), or NULL
    pthread_mutex_t* wait_mutex;
    atomic_int wait_guard;        // 1 while wait_cond/wait_mutex are being changed or kicked
    _Atomic int32_t wait_depth;   // non-zero while inside a blocking wait (ThreadState.WaitSleepJoin)
} csrt_Thread;

const csrt_BuiltinMethodTable csrt_Thread_MT = {
    { &csrt_Object_MT.header, "System.Threading.Thread", sizeof(csrt_Thread), 0, NULL, 0, 0 },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};

static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) csrt_Thread* tl_current;  // rooted: the GC scans every thread's TLS

// The execution-context flow (csrt.h). Rooted like every TLS slot; work items and continuations keep
// their captured flow in GC objects.
_Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) void* csrt_tl_flow;
void* csrt_flow_get(void) { return csrt_tl_flow; }
void csrt_flow_set(void* flow) { csrt_tl_flow = flow; }
// ExecutionContext.SuppressFlow(): work queued, threads started and awaits registered on this thread
// meanwhile capture no flow (they run with the default context), as .NET's Capture returns null then.
_Thread_local bool csrt_tl_flow_suppressed;
void* csrt_flow_capture(void) { return csrt_tl_flow_suppressed ? NULL : csrt_tl_flow; }
// ints, not bools: P/Invoke passes bool as a 4-byte BOOL (a signature mismatch on WebAssembly).
int32_t csrt_flow_suppressed(void) { return csrt_tl_flow_suppressed; }
void csrt_flow_suppress(int32_t suppressed) { csrt_tl_flow_suppressed = suppressed != 0; }
static atomic_int s_next_id = 2;               // the main thread is 1, like .NET
static pthread_mutex_t s_join_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_join_cond = PTHREAD_COND_INITIALIZER;
static int s_foreground;                       // started, unfinished foreground threads

// ---------------------------------------------------------------------------------------------
// Thread.Interrupt: a thread blocked in Sleep, Monitor.Wait, a wait handle or (Windows) Join (or the next
// time it blocks) wakes with ThreadInterruptedException. Interruptible waits register their
// condition variable; the interrupter sets the flag and, when it can take the waiter's mutex
// without blocking, broadcasts the condition. It never blocks on that mutex (the interrupter may
// own the monitor the target waits on), so waits also re-check the flag every INTERRUPT_POLL_MS.
// ---------------------------------------------------------------------------------------------
// A contended Enter (Monitor or System.Threading.Lock) spins this many pauses before it parks, as .NET's locks spin before they
// block: a lock held for a few hundred cycles (SemaphoreSlim's count, BlockingCollection's hand-offs) is taken without the
// futex sleep and wake a park costs (#350).
#define CONTENDED_SPINS 64

static inline void spin_pause(void) {
#if defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#elif defined(__aarch64__)
    __asm__ __volatile__("isb" ::: "memory");
#endif
}

#ifndef __wasi__
// Thread.SpinWait's unit is .NET's normalized yield (YieldProcessorNormalization, coreclr/vm/yieldprocessornormalizedshared.cpp,
// shared by NativeAOT's RhSpinWait): about 37 ns of pauses, however long one pause takes on this processor (a few cycles on older
// x86, tens on Skylake and Zen 2+, one on ARM64). With one pause per iteration, SpinWait.SpinOnce's spin steps were a fraction of
// .NET's on this host, so SpinUntil and the framework's spin-then-block waits gave up spinning and fell back to sched_yield and
// futex sleeps two to three times as often as NativeAOT (#428). Measured once, at the first Thread.SpinWait, as .NET does at
// start-up: the fastest of 8 short timings of pauses, which a preemption can only make slower.
#define NS_PER_NORMALIZED_YIELD 37.0
#define MAX_NS_PER_SPIN_ITERATION 272.0
static uint32_t s_pauses_per_normalized_yield;  // 0 until measured

static double monotonic_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (double)ts.tv_sec * 1e9 + (double)ts.tv_nsec;
}

__attribute__((noinline)) static uint32_t measure_pauses_per_normalized_yield(void) {
    // Each sample runs for at least 1 us, 4 us when reading the clock itself costs a quarter of that (as .NET picks).
    double clock_cost = monotonic_ns();
    clock_cost = monotonic_ns() - clock_cost;
    double sample_ns = clock_cost >= 250 ? 4000 : 1000;
    double ns_per_pause = MAX_NS_PER_SPIN_ITERATION;
    for (int sample = 0; sample < 8; sample++) {
        uint64_t pauses = 0;
        double start = monotonic_ns(), elapsed;
        do {
            for (int i = 0; i < 16; i++) spin_pause();
            pauses += 16;
            elapsed = monotonic_ns() - start;
        } while (elapsed < sample_ns);
        double ns = elapsed / (double)pauses;
        if (ns < ns_per_pause) ns_per_pause = ns;
    }
    if (ns_per_pause < 0.1) ns_per_pause = 0.1;
    if (ns_per_pause > MAX_NS_PER_SPIN_ITERATION / 1.5 + 1) ns_per_pause = MAX_NS_PER_SPIN_ITERATION / 1.5 + 1;
    uint32_t pauses = (uint32_t)(NS_PER_NORMALIZED_YIELD / ns_per_pause + 0.5);
    if (pauses < 1) pauses = 1;
    __atomic_store_n(&s_pauses_per_normalized_yield, pauses, __ATOMIC_RELAXED);
    return pauses;
}
#endif

/// Thread.SpinWait(iterations): that many normalized yields (above; none on WASI's one thread, where nothing else can change what
/// the caller waits for). The framework's SpinWait spins min(2^count, Thread.OptimalMaxSpinWaitsPerSpinIteration) of them per
/// SpinOnce.
void csrt_thread_spin_wait(int32_t iterations) {
#ifndef __wasi__
    if (iterations <= 0) return;
    uint32_t per = __atomic_load_n(&s_pauses_per_normalized_yield, __ATOMIC_RELAXED);
    if (__builtin_expect(per == 0, 0)) per = measure_pauses_per_normalized_yield();
    for (uint64_t i = (uint64_t)iterations * per; i > 0; i--) spin_pause();
#else
    (void)iterations;
#endif
}

#define INTERRUPT_POLL_MS 50

// The interruptible wait a thread is in (wait_cond / wait_mutex) is guarded by a flag of that thread's own: registering it is
// two uncontended exchanges on every Monitor.Wait and wait-handle wait, where a process-wide mutex made every waiting thread
// contend with every other one (#350). The interrupter holds it while it kicks the wait.
static inline void wait_guard_lock(csrt_Thread* t) {
    while (atomic_exchange_explicit(&t->wait_guard, 1, memory_order_acquire)) spin_pause();
}
static inline void wait_guard_unlock(csrt_Thread* t) { atomic_store_explicit(&t->wait_guard, 0, memory_order_release); }

static bool consume_interrupt(csrt_Thread* t) { return t && atomic_exchange(&t->interrupted, false); }

static bool deadline_passed(const struct timespec* deadline) {
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return now.tv_sec > deadline->tv_sec || (now.tv_sec == deadline->tv_sec && now.tv_nsec >= deadline->tv_nsec);
}

/// pthread_cond_(timed)wait for waits Thread.Interrupt can end: `mutex` is held. Returns 0 when woken
/// (callers re-check their condition), ETIMEDOUT at the deadline (NULL = none), or EINTR when the
/// thread was interrupted (the interrupt is consumed; `mutex` is still held). `kick`: the interrupter
/// may broadcast `cond` (waits that loop on a predicate; not Monitor.Wait, whose wakeups mean Pulse).
static int interruptible_wait_core(pthread_cond_t* cond, pthread_mutex_t* mutex, const struct timespec* deadline, bool kick, bool single);

#ifndef __wasi__
static int interruptible_wait(pthread_cond_t* cond, pthread_mutex_t* mutex, const struct timespec* deadline, bool kick) {
    return interruptible_wait_core(cond, mutex, deadline, kick, false);
}
#endif

static inline csrt_Thread* wait_state_enter(void) {
    csrt_Thread* self = tl_current;
    if (self) atomic_fetch_add_explicit(&self->wait_depth, 1, memory_order_release);
    return self;
}

static inline void wait_state_leave(csrt_Thread* self) {
    if (self) atomic_fetch_sub_explicit(&self->wait_depth, 1, memory_order_release);
}

void csrt_thread_wait_enter(void) {
#ifndef __wasi__
    wait_state_enter();
#endif
}

void csrt_thread_wait_leave(void) {
#ifndef __wasi__
    wait_state_leave(tl_current);
#endif
}

/// `single`: one wait of the condition — a poll slice that expires returns 0 like a wakeup, so a caller
/// with a predicate of its own re-checks it.
static int interruptible_wait_core(pthread_cond_t* cond, pthread_mutex_t* mutex, const struct timespec* deadline, bool kick, bool single) {
    csrt_Thread* t = tl_current;
    // Only a thread whose Thread object exists can be interrupted (Interrupt needs it). A caller that
    // passes `single` (Monitor.Wait) still slices the wait when there is no Thread object: the
    // predicate is the waiter's own flag, and an infinite pthread_cond_wait never re-checks it. A
    // broadcast the C library swallows then parks the thread forever. That hung the main thread
    // (it has no Thread object until something asks for CurrentThread) in BlockingCollection on
    // macOS, nondeterministically, at -O0.
    if (!t && !single) return deadline ? pthread_cond_timedwait(cond, mutex, deadline) : pthread_cond_wait(cond, mutex);
    if (t && consume_interrupt(t)) return EINTR;
    wait_state_enter();
    if (t && kick) {
        wait_guard_lock(t);
        t->wait_cond = cond;
        t->wait_mutex = mutex;
        wait_guard_unlock(t);
    }
    int rc;
    for (;;) {
        struct timespec slice;
        deadline_after(&slice, INTERRUPT_POLL_MS);
        bool last = deadline && (deadline->tv_sec < slice.tv_sec || (deadline->tv_sec == slice.tv_sec && deadline->tv_nsec <= slice.tv_nsec));
        rc = pthread_cond_timedwait(cond, mutex, last ? deadline : &slice);
        if (t && atomic_load(&t->interrupted)) { rc = EINTR; break; }
        if (rc != ETIMEDOUT) { rc = 0; break; }
        if (last || (deadline && deadline_passed(deadline))) break;
        if (single) { rc = 0; break; }
    }
    if (t && kick) {
        wait_guard_lock(t);
        t->wait_cond = NULL;
        t->wait_mutex = NULL;
        wait_guard_unlock(t);
    }
    if (t && rc == EINTR) atomic_store(&t->interrupted, false);
    wait_state_leave(t);
    return rc;
}

/// A wait that was pulsed and interrupted at once returns as pulsed; the interrupt that interruptible_wait_core consumed stays
/// pending for the thread's next blocking call, as in .NET, instead of being lost (#350).
static void keep_interrupt_if(int rc) {
    if (rc == EINTR && tl_current) atomic_store(&tl_current->interrupted, true);
}

CSRT_THROWS static void throw_interrupted(void) {
    throw_msg(&mt_thread_interrupted, "Thread was interrupted from a waiting state.");
}

void csrt_thread_interrupt(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    atomic_store(&t->interrupted, true);
    wait_guard_lock(t);
    if (t->wait_cond && pthread_mutex_trylock(t->wait_mutex) == 0) {
        pthread_cond_broadcast(t->wait_cond);
        pthread_mutex_unlock(t->wait_mutex);
    }
    wait_guard_unlock(t);
}

#ifndef __wasi__
/// Thread.Sleep on a thread that can be interrupted: a wait on a condition nobody signals.
static _Thread_local pthread_mutex_t tl_sleep_mutex = PTHREAD_MUTEX_INITIALIZER;
static _Thread_local pthread_cond_t tl_sleep_cond = PTHREAD_COND_INITIALIZER;

static void interruptible_sleep(int32_t ms) {
    struct timespec deadline;
    if (ms >= 0) deadline_after(&deadline, ms);
    pthread_mutex_lock(&tl_sleep_mutex);
    int rc;
    do rc = interruptible_wait(&tl_sleep_cond, &tl_sleep_mutex, ms >= 0 ? &deadline : NULL, true);
    while (rc == 0);
    pthread_mutex_unlock(&tl_sleep_mutex);
    if (rc == EINTR) throw_interrupted();
}
#endif

void csrt_thread_sleep(int32_t ms) {
    if (ms < -1) throw_msg(&mt_argument_out_of_range, "Number must be either non-negative and less than or equal to Int32.MaxValue or -1. (Parameter 'millisecondsTimeout')");
#ifndef __wasi__
    if (tl_current) {
        // A pending interrupt ends even Sleep(0).
        if (consume_interrupt(tl_current)) throw_interrupted();
        if (ms != 0) { interruptible_sleep(ms); return; }
    }
#endif
    plain_sleep(ms);
}

static csrt_Thread* thread_alloc(void) {
    csrt_Thread* t = csrt_alloc(&csrt_Thread_MT.header, sizeof(csrt_Thread));
    t->id = atomic_fetch_add(&s_next_id, 1);
    return t;
}

csrt_Thread* csrt_thread_new(Delegate* start, bool parameterized) {
    if (!start) throw_msg(&mt_argument_null, "Value cannot be null. (Parameter 'start')");
    csrt_Thread* t = thread_alloc();
    CSRT_STORE_REF(t->start, start);
    t->parameterized = parameterized;
    return t;
}

csrt_Thread* csrt_thread_current(void) {
    if (!tl_current) {
        // The main thread (or any thread csrt didn't start) gets a Thread object on first use.
        csrt_Thread* t = csrt_alloc(&csrt_Thread_MT.header, sizeof(csrt_Thread));
        t->id = 1;
        atomic_store(&t->state, THREAD_RUNNING);
        tl_current = t;
    }
    return tl_current;
}

static void thread_finished(csrt_Thread* t) {
    pthread_mutex_lock(&s_join_lock);
    atomic_store(&t->state, THREAD_STOPPED);
    if (!t->background) s_foreground--;
    pthread_cond_broadcast(&s_join_cond);
    pthread_mutex_unlock(&s_join_lock);
}

static void os_thread_name_from(csrt_String* name);

#if defined(_WIN32) && defined(__aarch64__)
void* csrt_call_catching_void(void (*fn)(void*), void* arg);

static void thread_run_trampoline(void* arg) {
    csrt_Thread* t = arg;
    invoke_void(t->start, t->parameterized, t->parameter);
}
#endif

static void* thread_main(void* arg) {
    csrt_GcThread* gt = arg;
    csrt_gc_thread_attach(gt);
    csrt_Thread* t = gt->managed;
    tl_current = t;
    csrt_tl_flow = t->flow;
    os_thread_name_from(t->name);
    // An exception escaping the delegate is unhandled: eh.c reports it and aborts the process,
    // exactly like an unhandled exception on a .NET thread. On Windows ARM64, LLVM 20 libunwind's
    // _Unwind_ForcedUnwind skips finally blocks, so catch and report through two-pass SEH dispatch.
#if defined(_WIN32) && defined(__aarch64__)
    void* exception = csrt_call_catching_void(thread_run_trampoline, t);
    if (exception) csrt_unhandled_exception(exception);
#else
    invoke_void(t->start, t->parameterized, t->parameter);
#endif
    if (tl_owned_mutexes) __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_ABANDON_ALL, NULL);  // a mutex its thread ends without releasing is abandoned
    thread_finished(t);
    tl_current = NULL;
    csrt_tl_flow = NULL;
    csrt_gc_thread_detach();
    return NULL;
}

static void spawn(csrt_Thread* t) {
    csrt_GcThread* gt = csrt_gc_thread_prepare(t);
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, (size_t)8 * 1024 * 1024);
    pthread_t tid;
    int rc = gt ? pthread_create(&tid, &attr, thread_main, gt) : ENOMEM;
    pthread_attr_destroy(&attr);
    if (rc != 0) {
        if (gt) csrt_gc_thread_abandon(gt);
        thread_finished(t);
        throw_msg(&mt_invalid_operation, "Thread failed to start.");
    }
}

static void thread_start(csrt_Thread* t, void* parameter, bool has_parameter, bool flow) {
    if (!t) csrt_throw_null_reference();
#ifdef __wasi__
    // Like .NET's single-threaded WebAssembly builds (docs/adr/0011-wasm32.md).
    throw_msg(&mt_platform_not_supported, "Operation is not supported on this platform.");
    return;
#endif
    if (has_parameter && !t->parameterized)
        throw_msg(&mt_invalid_operation, "The thread was created with a ThreadStart delegate that does not accept a parameter.");
    pthread_mutex_lock(&s_join_lock);
    if (atomic_load(&t->state) != THREAD_UNSTARTED) {
        pthread_mutex_unlock(&s_join_lock);
        throw_msg(&mt_thread_state, "Thread is running or terminated; it cannot restart.");
    }
    atomic_store(&t->state, THREAD_RUNNING);
    if (!t->background) s_foreground++;
    pthread_mutex_unlock(&s_join_lock);
    CSRT_STORE_REF(t->parameter, parameter);
    // Thread.Start captures the ExecutionContext like .NET; UnsafeStart runs the thread on the default context.
    CSRT_STORE_REF(t->flow, flow ? csrt_flow_capture() : NULL);
    spawn(t);
}

void csrt_thread_start(csrt_Thread* t) { thread_start(t, NULL, false, true); }
void csrt_thread_start_with(csrt_Thread* t, void* parameter) { thread_start(t, parameter, true, true); }
void csrt_thread_unsafe_start(csrt_Thread* t) { thread_start(t, NULL, false, false); }
void csrt_thread_unsafe_start_with(csrt_Thread* t, void* parameter) { thread_start(t, parameter, true, false); }

bool csrt_thread_join_timeout(csrt_Thread* t, int32_t ms) {
    if (!t) csrt_throw_null_reference();
    if (atomic_load(&t->state) == THREAD_UNSTARTED) throw_msg(&mt_thread_state, "Thread has not been started.");
    if (t == tl_current) return ms == -1 ? (csrt_thread_sleep(-1), true) : (csrt_thread_sleep(ms), false);
    if (atomic_load(&t->state) == THREAD_STOPPED) return true;
    struct timespec deadline;
    if (ms >= 0) deadline_after(&deadline, ms);
    bool entered = false;
    csrt_Thread* join_waiter = NULL;
    pthread_mutex_lock(&s_join_lock);
    bool done = true;
    int rc = 0;
    while (atomic_load(&t->state) != THREAD_STOPPED) {
        if (ms == 0) {
#ifdef _WIN32
            if (consume_interrupt(tl_current)) { rc = EINTR; break; }
#endif
            done = false;
            break;
        }
        if (!entered) {
            pthread_mutex_unlock(&s_join_lock);
            csrt_pool_enter_blocking_wait();
            join_waiter = wait_state_enter();
            entered = true;
            pthread_mutex_lock(&s_join_lock);
            continue;
        }
#ifdef _WIN32
        // Windows: Join is an alertable wait, which an interrupt ends (as in .NET there).
        rc = interruptible_wait(&s_join_cond, &s_join_lock, ms < 0 ? NULL : &deadline, true);
        if (rc == EINTR) break;
#else
        // Join is not interruptible in .NET on Unix (CoreCLR): a pending interrupt waits for the next
        // Sleep or wait.
        rc = ms < 0 ? pthread_cond_wait(&s_join_cond, &s_join_lock) : pthread_cond_timedwait(&s_join_cond, &s_join_lock, &deadline);
#endif
        if (rc == ETIMEDOUT) {
            done = atomic_load(&t->state) == THREAD_STOPPED;
            break;
        }
    }
    pthread_mutex_unlock(&s_join_lock);
    if (entered) {
        wait_state_leave(join_waiter);
        csrt_pool_leave_blocking_wait();
    }
#ifdef _WIN32
    if (rc == EINTR) throw_interrupted();
#endif
    return done;
}

void csrt_thread_join(csrt_Thread* t) { csrt_thread_join_timeout(t, -1); }

bool csrt_thread_is_alive(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    return atomic_load(&t->state) == THREAD_RUNNING;
}

enum {
    THREAD_STATE_RUNNING = 0,
    THREAD_STATE_BACKGROUND = 4,
    THREAD_STATE_UNSTARTED = 8,
    THREAD_STATE_STOPPED = 16,
    THREAD_STATE_WAIT_SLEEP_JOIN = 32,
};

int32_t csrt_thread_get_state(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    int32_t s = atomic_load_explicit(&t->state, memory_order_acquire);
    // In .NET, Stopped threads drop the Background bit, while Unstarted/Running preserve it.
    if (s == THREAD_STOPPED) return THREAD_STATE_STOPPED;
    int32_t bg = atomic_load_explicit(&t->background, memory_order_acquire) ? THREAD_STATE_BACKGROUND : 0;
    if (s == THREAD_UNSTARTED) return THREAD_STATE_UNSTARTED | bg;
    int32_t wait = atomic_load_explicit(&t->wait_depth, memory_order_acquire) > 0 ? THREAD_STATE_WAIT_SLEEP_JOIN : 0;
    return THREAD_STATE_RUNNING | wait | bg;
}

int32_t csrt_thread_id(csrt_Thread* t) { if (!t) csrt_throw_null_reference(); return t->id; }

// Thread.Priority (#97): kept per thread and reported back, as .NET on Linux (which leaves the OS priority alone without privileges);
// .NET's errors: a value outside the enum first, then a thread that has finished.
static void priority_check_alive(csrt_Thread* t) {
    if (atomic_load(&t->state) == THREAD_STOPPED) throw_msg(&mt_thread_state, "Thread is dead; priority cannot be accessed.");
}
int32_t csrt_thread_get_priority(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    priority_check_alive(t);
    return t->priority_xor_normal ^ 2;
}
void csrt_thread_set_priority(csrt_Thread* t, int32_t priority) {
    if (!t) csrt_throw_null_reference();
    if ((uint32_t)priority > 4) throw_msg(&mt_argument_out_of_range, "Value of flags is invalid.");
    priority_check_alive(t);
    t->priority_xor_normal = priority ^ 2;
    if (t->threadpool) t->pool_dirty = true;
}
csrt_String* csrt_thread_get_name(csrt_Thread* t) { if (!t) csrt_throw_null_reference(); return t->name; }
/// The OS-level name of the calling thread (what top, perf and debuggers show), as .NET sets it on
/// Linux: the first 15 characters (the kernel's limit), non-ASCII as '?'.
void csrt_os_thread_name(const char* name) {
#ifdef __linux__
    pthread_setname_np(pthread_self(), name);
#else
    (void)name;
#endif
}

static void os_thread_name_from(csrt_String* name) {
    if (!name) return;
    char buf[16];
    int n = name->length < 15 ? name->length : 15;
    for (int i = 0; i < n; i++) buf[i] = name->chars[i] > 0 && name->chars[i] < 128 ? (char)name->chars[i] : '?';
    buf[n] = 0;
    csrt_os_thread_name(buf);
}

// .NET (Core 3.0+) lets Thread.Name be set again, null included.
void csrt_thread_set_name(csrt_Thread* t, csrt_String* name) {
    if (!t) csrt_throw_null_reference();
    if (t->name == name) return;
    CSRT_STORE_REF(t->name, name);
    if (t->threadpool) t->pool_dirty = true;
    if (t == tl_current) os_thread_name_from(name);
}
// A finished thread's IsBackground and IsThreadPoolThread throw in .NET (getter and setter alike).
static void background_check_alive(csrt_Thread* t) {
    if (atomic_load(&t->state) == THREAD_STOPPED) throw_msg(&mt_thread_state, "Thread is dead; state cannot be accessed.");
}
// Read from the Thread object, not the calling thread: someOtherThread.IsThreadPoolThread is that thread's flag.
bool csrt_thread_is_threadpool(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    background_check_alive(t);
    return t->threadpool;
}
void csrt_thread_set_background(csrt_Thread* t, bool background);

static void threadpool_name(csrt_Thread* t) {
    static csrt_String* s_pool_name;  // shared by every pool thread (.bss is a GC root)
    csrt_String* name = __atomic_load_n(&s_pool_name, __ATOMIC_ACQUIRE);
    if (!name) {
        name = csrt_string_from_utf8(".NET TP Worker");
        __atomic_store_n(&s_pool_name, name, __ATOMIC_RELEASE);
    }
    CSRT_STORE_REF(t->name, name);
}

/// Makes the calling thread a thread-pool worker as .NET's pool does: IsThreadPoolThread, background, named ".NET TP Worker".
/// Returns its "changed by the work item" flag, which the worker checks after each item (csrt_thread_threadpool_reset).
bool* csrt_thread_mark_threadpool(void) {
    csrt_Thread* t = csrt_thread_current();
    t->threadpool = true;
    t->background = true;
    threadpool_name(t);
    return &t->pool_dirty;
}

/// .NET's ResetThreadPoolThread: what a work item changed on its pool thread is undone before the next one.
void csrt_thread_threadpool_reset(void) {
    csrt_Thread* t = tl_current;
    t->pool_dirty = false;
    threadpool_name(t);
    csrt_os_thread_name(".NET TP Worker");
    if (!t->background) csrt_thread_set_background(t, true);
    t->priority_xor_normal = 0;
    t->pool_dirty = false;
}
bool csrt_thread_get_background(csrt_Thread* t) {
    if (!t) csrt_throw_null_reference();
    background_check_alive(t);
    return t->background;
}
void csrt_thread_set_background(csrt_Thread* t, bool background) {
    if (!t) csrt_throw_null_reference();
    background_check_alive(t);
    pthread_mutex_lock(&s_join_lock);
    if (t->background != background && atomic_load(&t->state) == THREAD_RUNNING && t->id != 1)
        s_foreground += background ? -1 : 1;
    t->background = background;
    if (t->threadpool) t->pool_dirty = true;
    pthread_cond_broadcast(&s_join_cond);
    pthread_mutex_unlock(&s_join_lock);
}

/// Main returned: like .NET, the process lives on until every foreground thread has finished.
void csrt_threads_wait_foreground(void) {
    pthread_mutex_lock(&s_join_lock);
    while (s_foreground > 0) pthread_cond_wait(&s_join_cond, &s_join_lock);
    pthread_mutex_unlock(&s_join_lock);
}

// ---------------------------------------------------------------------------------------------
// Monitors (`lock`, Monitor.*, System.Threading.Lock). The GC never moves objects, so a side table keyed by address works.
//
// A thin lock in the table (#350): an entry stays for as long as its object lives, so Enter and Exit find it without the
// bucket lock and take or release the monitor with one atomic operation on its owner field, as NativeAOT's thin lock does in
// the object header. The bucket lock is taken only to add an entry, to put a thread to sleep (contended Enter, Wait) and to
// wake one (Exit with sleepers, Pulse); it is also the mutex the entry's condition variables wait with. Entries are never
// unlinked, so a chain can be walked while another thread adds to it; the collector turns the entries of objects that died
// into tombstones (csrt_monitors_prune, with the world stopped), which the next entry added to that bucket reuses. A thread
// that uses an entry holds a reference to its object, so the object, and the entry, outlive that use. The previous design
// took the bucket lock twice per lock/unlock pair and freed the entry when the last holder left: `lock` cost 26-30 ns
// uncontended where NativeAOT's costs 9-10, and BlockingCollection's producers and consumers made 1.2 M futex calls where
// NativeAOT made 1.2 k.
// ---------------------------------------------------------------------------------------------
// A thread in Monitor.Wait, queued in arrival order: Pulse releases the first one, PulseAll all of them,
// as .NET's waiting queue does. The released flag is the condition a waiter re-checks, so a wakeup
// that a timed-out wait of the condition variable swallows (glibc may hand a signal to a waiter whose
// timeout expires at the same moment) or a spurious one never loses or invents a pulse. Each waiter
// sleeps on a condition variable of its own, so Pulse wakes the one thread it releases; with one
// variable per monitor, every Pulse was a broadcast that woke all the waiters to find one released (#350).
typedef struct MonitorWaiter {
    struct MonitorWaiter* next;
    bool released;
    pthread_cond_t* cond;
} MonitorWaiter;

typedef struct {
    pthread_mutex_t mutex;
    pthread_cond_t cond;
    bool in_use;
} ThreadWaiterSync;

#if defined(__wasi__)
static inline ThreadWaiterSync* thread_waiter_sync_acquire(void) { return NULL; }
static inline void thread_waiter_sync_release(ThreadWaiterSync* s) { (void)s; }
#elif defined(_WIN32)
static _Thread_local ThreadWaiterSync tl_waiter_sync;
static inline ThreadWaiterSync* thread_waiter_sync_acquire(void) {
    if (tl_waiter_sync.in_use) return NULL;
    tl_waiter_sync.in_use = true;
    return &tl_waiter_sync;
}
static inline void thread_waiter_sync_release(ThreadWaiterSync* s) {
    if (s) s->in_use = false;
}
#else
static _Thread_local ThreadWaiterSync* tl_waiter_sync;
static pthread_key_t s_waiter_sync_key;
static pthread_once_t s_waiter_sync_once = PTHREAD_ONCE_INIT;
static void waiter_sync_destroy(void* p) {
    ThreadWaiterSync* s = p;
    pthread_cond_destroy(&s->cond);
    pthread_mutex_destroy(&s->mutex);
    free(s);
}
static void waiter_sync_key_init(void) {
    pthread_key_create(&s_waiter_sync_key, waiter_sync_destroy);
}
static ThreadWaiterSync* thread_waiter_sync_acquire(void) {
    ThreadWaiterSync* s = tl_waiter_sync;
    if (!s) {
        pthread_once(&s_waiter_sync_once, waiter_sync_key_init);
        s = calloc(1, sizeof *s);
        if (!s) return NULL;
        if (pthread_mutex_init(&s->mutex, NULL) != 0) { free(s); return NULL; }
        if (pthread_cond_init(&s->cond, NULL) != 0) {
            pthread_mutex_destroy(&s->mutex);
            free(s);
            return NULL;
        }
        if (pthread_setspecific(s_waiter_sync_key, s) != 0) {
            pthread_cond_destroy(&s->cond);
            pthread_mutex_destroy(&s->mutex);
            free(s);
            return NULL;
        }
        tl_waiter_sync = s;
    }
    if (s->in_use) return NULL;
    s->in_use = true;
    return s;
}
static inline void thread_waiter_sync_release(ThreadWaiterSync* s) {
    if (s) s->in_use = false;
}
#endif

typedef struct Monitor {
    void* obj;                // atomic: the object, or NULL for a tombstone (published with release, read with acquire)
    int32_t owner;            // atomic: the owning thread's lock id, 0 when free
    int32_t recursion;        // the owner's count
    int32_t entering;         // atomic: threads asleep (or about to be) in Enter or reacquiring after Wait, on `released`
    int32_t interest;         // threads parked on a System.Threading.Lock here (bucket lock)
    pthread_cond_t released;  // the owner left
    pthread_cond_t lock_released;  // a System.Threading.Lock with waiters parked here was released
    MonitorWaiter* waiters;   // waiting threads, oldest first (bucket lock)
    MonitorWaiter* waiters_tail;
    MonitorWaiter* lock_waiters;  // threads in Lock.Wait on a System.Threading.Lock (its own condition, not Monitor.Wait's)
    MonitorWaiter* lock_waiters_tail;
    struct Monitor* next;     // immutable once published at bucket head (append-only chain, wait-free reads)
#if CSRT_HAS_RUNTIME_EVENTS
    bool announced;           // ContentionLockCreated was written for the entry's object (bucket lock)
#endif
} Monitor;

#ifdef __wasi__
#define MONITOR_BUCKETS 256
#define MONITOR_BUCKET_SHIFT 56
#define MONITOR_LOCK_STRIPES 1
typedef struct {
    pthread_mutex_t lock;
} MonitorLock;
#else
#if defined(__APPLE__) && defined(__aarch64__)
#define CSRT_MONITOR_CACHE_LINE 128
#else
#define CSRT_MONITOR_CACHE_LINE 64
#endif
// 65536 head pointers (512 KiB demand-paged .bss) keep average chains <= 1 even with 16K+ concurrent sockets
// (~32K-64K monitors), while mutexes stay striped across 256 cache-line-aligned locks.
#define MONITOR_BUCKETS 65536
#define MONITOR_BUCKET_SHIFT 48
#define MONITOR_LOCK_STRIPES 256
typedef struct {
    _Alignas(CSRT_MONITOR_CACHE_LINE) pthread_mutex_t lock;  // one cache line per stripe: unrelated locks don't share it
} MonitorLock;
#endif
typedef struct {
    pthread_mutex_t* lock;
    Monitor** head;
    uint32_t index;
} MonitorBucket;
// A zeroed pthread mutex is an initialized one with glibc, Windows' SRW locks and WASI's emulation, so
// the tables live in .bss and need no initialization pass; macOS's initializer isn't all zeros.
static MonitorLock s_monitor_locks[MONITOR_LOCK_STRIPES];
static Monitor* s_monitor_heads[MONITOR_BUCKETS];
static uint64_t s_monitor_nonempty[MONITOR_BUCKETS / 64];  // bitmap so csrt_monitors_prune skips untouched .bss pages
#ifdef __APPLE__
static pthread_once_t s_monitors_once = PTHREAD_ONCE_INIT;
static void monitors_init(void) {
    for (int i = 0; i < MONITOR_LOCK_STRIPES; i++) pthread_mutex_init(&s_monitor_locks[i].lock, NULL);
}
#endif

static inline MonitorBucket bucket_of(void* obj) {
#ifdef __APPLE__
    pthread_once(&s_monitors_once, monitors_init);
#endif
    uint32_t idx = (uint32_t)(((uint64_t)(uintptr_t)obj >> 4) * 0x9E3779B97F4A7C15ull >> MONITOR_BUCKET_SHIFT);
    MonitorBucket b = { &s_monitor_locks[idx & (MONITOR_LOCK_STRIPES - 1)].lock, &s_monitor_heads[idx], idx };
    return b;
}

// A small number per thread (0 = none yet): the owner field of monitors and of System.Threading.Lock objects.
static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) int32_t tl_lock_id;
static int32_t s_lock_ids;

static inline int32_t lock_id(void) {
    int32_t id = tl_lock_id;
    if (__builtin_expect(id == 0, 0)) id = tl_lock_id = __atomic_add_fetch(&s_lock_ids, 1, __ATOMIC_RELAXED);
    return id;
}

/// The entry of obj, added if there is none (bucket locked): a tombstone of the bucket is reused, else a new one is pushed.
static Monitor* monitor_find(MonitorBucket b, void* obj, bool create) {
    Monitor* tomb = NULL;
    for (Monitor* m = *b.head; m; m = m->next) {
        void* o = __atomic_load_n(&m->obj, __ATOMIC_RELAXED);
        if (o == obj) return m;
        if (!o && !tomb) tomb = m;
    }
    if (!create) return NULL;
    Monitor* m = tomb;
    if (!m) {
        m = calloc(1, sizeof *m);
        if (!m) abort();
#ifdef __APPLE__
        // Zeroed condition variables are initialized ones elsewhere (glibc, Windows, WASI), as the mutexes.
        pthread_cond_init(&m->released, NULL);
        pthread_cond_init(&m->lock_released, NULL);
#endif
    }
    m->recursion = m->interest = 0;
    __atomic_store_n(&m->owner, 0, __ATOMIC_RELAXED);
    __atomic_store_n(&m->entering, 0, __ATOMIC_RELAXED);
    m->waiters = m->waiters_tail = m->lock_waiters = m->lock_waiters_tail = NULL;
#if CSRT_HAS_RUNTIME_EVENTS
    m->announced = false;
#endif
    __atomic_store_n(&m->obj, obj, __ATOMIC_RELEASE);
    if (!tomb) {
        __atomic_fetch_or(&s_monitor_nonempty[b.index >> 6], 1ull << (b.index & 63), __ATOMIC_RELAXED);
        m->next = *b.head;
        __atomic_store_n(b.head, m, __ATOMIC_RELEASE);
    }
    return m;
}

/// monitor_lookup when obj's entry is not at the head of its chain. Chains are strictly append-only
/// at the head (with MONITOR_BUCKETS = 65536, average chain length is <= 1) and entries are never
/// unlinked or freed (dead entries become tombstones reused in place), so lock-free traversal is
/// always acyclic and finite. Not found, the entry is searched for (and with `create` added) under
/// the bucket lock.
__attribute__((noinline)) static Monitor* monitor_lookup_slow(MonitorBucket b, void* obj, Monitor* first, bool create) {
    for (Monitor* m = first; m; m = __atomic_load_n(&m->next, __ATOMIC_ACQUIRE)) {
        if (__atomic_load_n(&m->obj, __ATOMIC_ACQUIRE) == obj) return m;
    }
    pthread_mutex_lock(b.lock);
    Monitor* m = monitor_find(b, obj, create);
    pthread_mutex_unlock(b.lock);
    return m;
}

/// The entry of obj (NULL when there is none, and `create` is false): the head of its chain without the bucket lock, the common case.
static inline Monitor* monitor_lookup(MonitorBucket b, void* obj, bool create) {
    Monitor* first = __atomic_load_n(b.head, __ATOMIC_ACQUIRE);
    if (__builtin_expect(first && __atomic_load_n(&first->obj, __ATOMIC_ACQUIRE) == obj, 1)) return first;
    return monitor_lookup_slow(b, obj, first, create);
}

/// The entry of obj, adding it (under the bucket lock) the first time obj is locked.
static inline Monitor* monitor_get(MonitorBucket b, void* obj) { return monitor_lookup(b, obj, true); }

/// A System.Threading.Lock parked on this entry no longer needs it (bucket locked). The entry stays: the collector reclaims it.
static void monitor_release_interest(MonitorBucket b, Monitor* m) {
    (void)b;
    m->interest--;
}

/// With the world stopped, after marking: the entries of objects that died become tombstones (csrt_gc_object_alive is the
/// collector's marked test). An entry still in use (owned, slept on, waited on, or parked on by a Lock) belongs to a live object anyway.
bool csrt_gc_object_alive(uintptr_t obj);  // gc.c
void csrt_monitors_prune(void) {
    for (int w = 0; w < MONITOR_BUCKETS / 64; w++) {
        uint64_t bits = s_monitor_nonempty[w];
        while (bits) {
            int bit = __builtin_ctzll(bits);
            bits &= bits - 1;
            int i = (w << 6) | bit;
            for (Monitor* m = s_monitor_heads[i]; m; m = m->next) {
                void* o = m->obj;
                if (!o || csrt_gc_object_alive((uintptr_t)o)) continue;
                if (m->owner || m->entering || m->interest || m->waiters || m->lock_waiters) continue;
                __atomic_store_n(&m->obj, NULL, __ATOMIC_RELAXED);
            }
        }
    }
}

#if CSRT_HAS_RUNTIME_EVENTS
// The Contention keyword's events (#455, ADR 0024's addendum), as NativeAOT's Lock writes them: ContentionLockCreated the first time a lock
// is contended, ContentionStart when a thread stops spinning and blocks, ContentionStop (with the wait in nanoseconds) once it has the lock or
// gave up. LockID is the lock (the monitor entry, or the System.Threading.Lock object); AssociatedObjectID the locked object; the owner's
// thread id is 0 (csharpc's locks record the owner's lock id, not its OS thread id).
static int64_t contention_start(uintptr_t lock, uintptr_t object, bool* announced) {
    if (!CSRT_EVENTS_ON(CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL)) return 0;
    CsrtEvPayload p = { .length = 0 };
    if (!*announced) {
        *announced = true;
        csrt_ev_ptr(&p, lock);
        csrt_ev_ptr(&p, object);
        csrt_ev_u16(&p, 0);
        csrt_ev_write(CSRT_EV_CONTENTION_LOCK_CREATED, CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
        p.length = 0;
    }
    csrt_ev_u8(&p, 0);  // ContentionFlags: managed
    csrt_ev_u16(&p, 0);
    csrt_ev_ptr(&p, lock);
    csrt_ev_ptr(&p, object);
    csrt_ev_u64(&p, 0);  // LockOwnerThreadID
    csrt_ev_write(CSRT_EV_CONTENTION_START, CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
    int64_t start = csrt_ev_timestamp();
    return start ? start : 1;
}

static void contention_stop(int64_t start) {
    if (!start) return;
    CsrtEvPayload p = { .length = 0 };
    csrt_ev_u8(&p, 0);
    csrt_ev_u16(&p, 0);
    csrt_ev_f64(&p, (double)(csrt_ev_timestamp() - start));
    csrt_ev_write(CSRT_EV_CONTENTION_STOP, CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL, p.bytes, p.length);
}
#endif

static inline bool monitor_try_take(Monitor* m, int32_t self) {
    int32_t expected = 0;
    return __atomic_compare_exchange_n(&m->owner, &expected, self, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED);
}

/// Enter / TryEnter when another thread owns the monitor: spin a little, then sleep on `released` until the owner leaves.
__attribute__((noinline)) static bool monitor_acquire_contended(MonitorBucket b, Monitor* m, int32_t self, int32_t ms) {
    if (ms == 0) return false;
    for (int i = 0; i < CONTENDED_SPINS; i++) {
        spin_pause();
        if (__atomic_load_n(&m->owner, __ATOMIC_RELAXED) == 0 && monitor_try_take(m, self)) return true;
    }
    struct timespec deadline;
    if (ms > 0) deadline_after(&deadline, ms);
    csrt_pool_enter_blocking_wait();
    pthread_mutex_lock(b.lock);
#if CSRT_HAS_RUNTIME_EVENTS
    int64_t contended = 0;
    bool taken = false;  // (the attempt before writing the events took it)
    if (CSRT_EVENTS_ON(CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL) && !(taken = monitor_try_take(m, self))) {
        // (the bucket lock is released while the events are written: the session queue's lock is never taken under it)
        bool announced = m->announced;
        m->announced = true;
        pthread_mutex_unlock(b.lock);
        contended = contention_start((uintptr_t)m, (uintptr_t)__atomic_load_n(&m->obj, __ATOMIC_RELAXED), &announced);
        pthread_mutex_lock(b.lock);
    }
#endif
    // Counted before the last attempt (both sequentially consistent): an Exit that frees the monitor after that attempt fails
    // sees the sleeper and signals, and it can't signal before this thread sleeps, since that needs the bucket lock.
    __atomic_add_fetch(&m->entering, 1, __ATOMIC_SEQ_CST);
    bool acquired = false;
#if CSRT_HAS_RUNTIME_EVENTS
    if (taken) acquired = true; else
#endif
    {
        csrt_Thread* waiter = wait_state_enter();
        for (;;) {
            if (monitor_try_take(m, self)) { acquired = true; break; }
            if (ms < 0) pthread_cond_wait(&m->released, b.lock);
            else if (pthread_cond_timedwait(&m->released, b.lock, &deadline) == ETIMEDOUT) {
                acquired = monitor_try_take(m, self);
                break;
            }
        }
        wait_state_leave(waiter);
    }
    __atomic_sub_fetch(&m->entering, 1, __ATOMIC_SEQ_CST);
    pthread_mutex_unlock(b.lock);
    csrt_pool_leave_blocking_wait();
#if CSRT_HAS_RUNTIME_EVENTS
    contention_stop(contended);
#endif
    return acquired;
}

/// Enter (ms < 0), TryEnter (ms == 0) or TryEnter with a timeout. The caller checked obj.
static inline bool monitor_acquire(void* obj, int32_t ms) {
    MonitorBucket b = bucket_of(obj);
    Monitor* m = monitor_get(b, obj);
    int32_t self = lock_id();
    if (__builtin_expect(monitor_try_take(m, self), 1)) { m->recursion = 1; return true; }
    if (__atomic_load_n(&m->owner, __ATOMIC_RELAXED) == self) { m->recursion++; return true; }
    if (!monitor_acquire_contended(b, m, self, ms)) return false;
    m->recursion = 1;
    return true;
}

__attribute__((noinline)) static void monitor_wake(MonitorBucket b, Monitor* m) {
    pthread_mutex_lock(b.lock);
    pthread_cond_signal(&m->released);
    pthread_mutex_unlock(b.lock);
}

/// Releases the monitor m that the calling thread owns completely (recursion already dropped), waking a sleeper if there is one.
static inline void monitor_release(MonitorBucket b, Monitor* m) {
    __atomic_store_n(&m->owner, 0, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&m->entering, __ATOMIC_SEQ_CST) > 0) monitor_wake(b, m);
}

static inline Monitor* monitor_owned(MonitorBucket b, void* obj) {
    Monitor* m = monitor_lookup(b, obj, false);
    return m && __atomic_load_n(&m->owner, __ATOMIC_RELAXED) == lock_id() ? m : NULL;
}

/// Exit: false (nothing changed) when the calling thread doesn't own the monitor.
static inline bool monitor_exit(void* obj) {
    MonitorBucket b = bucket_of(obj);
    Monitor* m = monitor_owned(b, obj);
    if (!m) return false;
    if (--m->recursion == 0) monitor_release(b, m);
    return true;
}

static void check_obj(void* obj) { if (!obj) throw_msg(&mt_argument_null, "Value cannot be null. (Parameter 'obj')"); }

static const char k_unsynchronized[] = "Object synchronization method was called from an unsynchronized block of code.";

void csrt_monitor_enter(void* obj) {
    check_obj(obj);
    monitor_acquire(obj, -1);
}

/// Monitor.TryEnter(obj[, timeout]). ms < 0 = infinite, 0 = don't wait.
bool csrt_monitor_try_enter(void* obj, int32_t ms) {
    check_obj(obj);
    return monitor_acquire(obj, ms);
}

void csrt_monitor_exit(void* obj) {
    check_obj(obj);
    // .NET 11's Monitor.Exit says this (its monitors are Lock objects); Wait and Pulse keep the older message.
    if (!monitor_exit(obj)) throw_msg(&mt_sync_lock, "The calling thread does not hold the lock.");
}

bool csrt_monitor_is_entered(void* obj) {
    check_obj(obj);
    return monitor_owned(bucket_of(obj), obj) != NULL;
}

/// The calling thread's monitor of obj, with its bucket locked; throws (unlocked) if it isn't the owner.
static Monitor* owned_monitor_locked(void* obj, MonitorBucket* bucket) {
    check_obj(obj);
    MonitorBucket b = bucket_of(obj);
    Monitor* m = monitor_owned(b, obj);
    if (!m) throw_msg(&mt_sync_lock, k_unsynchronized);
    pthread_mutex_lock(b.lock);
    *bucket = b;
    return m;
}

static inline void waiter_push(MonitorWaiter** head, MonitorWaiter** tail, MonitorWaiter* w) {
    w->next = NULL;
    if (*tail) (*tail)->next = w;
    else *head = w;
    *tail = w;
}

static inline MonitorWaiter* waiter_pop(MonitorWaiter** head, MonitorWaiter** tail) {
    MonitorWaiter* w = *head;
    if (!w) return NULL;
    *head = w->next;
    if (!*head) *tail = NULL;
    return w;
}

static void waiter_remove(MonitorWaiter** head, MonitorWaiter** tail, MonitorWaiter* w) {
    MonitorWaiter* prev = NULL;
    for (MonitorWaiter* cur = *head; cur; prev = cur, cur = cur->next) {
        if (cur == w) {
            if (prev) prev->next = cur->next;
            else *head = cur->next;
            if (*tail == cur) *tail = prev;
            return;
        }
    }
}

/// Monitor.Wait(obj[, timeout]): releases the lock (even when held recursively) and reacquires it.
/// True when pulsed, false on timeout; a pulse that arrives with the timeout wins, as in .NET.
bool csrt_monitor_wait(void* obj, int32_t ms) {
    check_obj(obj);
    MonitorBucket b = bucket_of(obj);
    Monitor* m = monitor_owned(b, obj);
    if (!m) throw_msg(&mt_sync_lock, k_unsynchronized);
    csrt_pool_enter_blocking_wait();
    ThreadWaiterSync* sync = thread_waiter_sync_acquire();
    pthread_cond_t fallback_cond;
    pthread_cond_t* cond = sync ? &sync->cond : &fallback_cond;
    if (!sync) pthread_cond_init(&fallback_cond, NULL);
    pthread_mutex_lock(b.lock);
    int32_t self = lock_id();
    int32_t recursion = m->recursion;
    // Queued before the monitor is released, under the bucket lock until the wait: a Pulse needs the monitor and then the bucket
    // lock, so it can't run before this waiter sleeps. A sleeper in Enter is woken directly (monitor_wake would take the bucket
    // lock again).
    struct timespec d;
    if (ms >= 0) deadline_after(&d, ms);
    MonitorWaiter self_waiter = { NULL, false, cond };
    waiter_push(&m->waiters, &m->waiters_tail, &self_waiter);
    m->recursion = 0;
    __atomic_store_n(&m->owner, 0, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&m->entering, __ATOMIC_SEQ_CST) > 0) pthread_cond_signal(&m->released);
    int rc = 0;
    csrt_Thread* wait_self = wait_state_enter();
    while (!self_waiter.released) {
        // Each return of the condition wait (pulse, interrupt kick, poll slice, spurious) re-checks the
        // flag. The bucket lock is the mutex the condition waits with.
        rc = interruptible_wait_core(self_waiter.cond, b.lock, ms < 0 ? NULL : &d, true, true);
        if (self_waiter.released) { keep_interrupt_if(rc); rc = 0; break; }
        if (rc == EINTR || rc == ETIMEDOUT) { waiter_remove(&m->waiters, &m->waiters_tail, &self_waiter); break; }
    }
    wait_state_leave(wait_self);
    // Reacquire before returning or throwing, as .NET's Wait does. Enter itself is not interruptible.
    __atomic_add_fetch(&m->entering, 1, __ATOMIC_SEQ_CST);
    csrt_Thread* reacquire_waiter = wait_state_enter();
    while (!monitor_try_take(m, self)) pthread_cond_wait(&m->released, b.lock);
    wait_state_leave(reacquire_waiter);
    __atomic_sub_fetch(&m->entering, 1, __ATOMIC_SEQ_CST);
    m->recursion = recursion;
    pthread_mutex_unlock(b.lock);
    // No one signals it any more: Pulse dequeued this waiter (or the wait removed itself) under the bucket lock, and the
    // interrupt registration ended inside the wait.
    if (sync) thread_waiter_sync_release(sync);
    else pthread_cond_destroy(&fallback_cond);
    csrt_pool_leave_blocking_wait();
    if (rc == EINTR) throw_interrupted();
    return rc != ETIMEDOUT;
}

void csrt_monitor_pulse(void* obj) {
    MonitorBucket b;
    Monitor* m = owned_monitor_locked(obj, &b);
    MonitorWaiter* w = waiter_pop(&m->waiters, &m->waiters_tail);
    if (w) {
        w->released = true;
        pthread_cond_signal(w->cond);
    }
    pthread_mutex_unlock(b.lock);
}

void csrt_monitor_pulse_all(void* obj) {
    MonitorBucket b;
    Monitor* m = owned_monitor_locked(obj, &b);
    for (MonitorWaiter* w = m->waiters; w; w = w->next) {
        w->released = true;
        pthread_cond_signal(w->cond);
    }
    m->waiters = m->waiters_tail = NULL;
    pthread_mutex_unlock(b.lock);
}

// System.Threading.Lock (.NET 9) keeps its state in the object, as .NET's does: the owner's lock id
// (a small per-thread number, 0 = free), the recursion count and the number of parked waiters. An
// uncontended Enter is one compare-and-swap and Exit one store, where the monitor table took a bucket
// lock twice; Kestrel and System.IO.Pipelines use Lock for every pipe read, write and flush. A
// contended Enter spins briefly, then parks on the monitor-table entry of the Lock object (its
// lock_released condition, under the bucket lock); Exit wakes a parked waiter only when there is
// one. `lock (l)` lowers to l.EnterScope() + Scope.Dispose(); a Scope is the Lock pointer itself.
// Monitor.Enter on a Lock instance stays a separate lock, as in .NET.
typedef struct {
    const csrt_MethodTable* mt;
    int32_t owner;       // lock id of the owning thread, 0 when free (atomic)
    int32_t recursion;   // owner only
    int32_t waiters;     // threads parked in lock_enter_contended (atomic)
    int32_t reserved;
} LockObject;

const csrt_BuiltinMethodTable csrt_Lock_MT = {
    { &csrt_Object_MT.header, "System.Threading.Lock", sizeof(LockObject), CSRT_MT_NO_REFERENCES, NULL, 0, 0 },
    { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default },
};

void* csrt_lock_new(void) { return csrt_alloc(&csrt_Lock_MT.header, sizeof(LockObject)); }

static inline bool lock_try_acquire(LockObject* l, int32_t self) {
    int32_t expected = 0;
    return __atomic_compare_exchange_n(&l->owner, &expected, self, false, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED);
}

__attribute__((noinline)) static bool lock_enter_contended(LockObject* l, int32_t self, int32_t ms) {
    if (ms == 0) return false;
    for (int i = 0; i < CONTENDED_SPINS; i++) {
        spin_pause();
        if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) == 0 && lock_try_acquire(l, self)) goto acquired;
    }
    {
        MonitorBucket b = bucket_of(l);
        struct timespec deadline;
        if (ms > 0) deadline_after(&deadline, ms);
#if CSRT_HAS_RUNTIME_EVENTS
        int64_t contended = 0;
        if (CSRT_EVENTS_ON(CSRT_EV_KW_CONTENTION, CSRT_EV_LEVEL_INFORMATIONAL)) {
            if (lock_try_acquire(l, self)) goto acquired;
            // LockObject.reserved's low bit: ContentionLockCreated was written for this lock.
            bool announced = (__atomic_fetch_or(&l->reserved, 1, __ATOMIC_RELAXED) & 1) != 0;
            contended = contention_start((uintptr_t)l, (uintptr_t)l, &announced);
        }
#endif
        csrt_pool_enter_blocking_wait();
        pthread_mutex_lock(b.lock);
        Monitor* m = monitor_find(b, l, true);
        m->interest++;
        // Registered before the final attempt: an Exit that frees the lock after it fails sees the
        // waiter and signals, and can't signal before we wait, since that needs the bucket lock.
        __atomic_add_fetch(&l->waiters, 1, __ATOMIC_SEQ_CST);
        bool acquired = false;
        csrt_Thread* waiter = wait_state_enter();
        for (;;) {
            if (lock_try_acquire(l, self)) { acquired = true; break; }
            if (ms < 0) pthread_cond_wait(&m->lock_released, b.lock);
            else if (pthread_cond_timedwait(&m->lock_released, b.lock, &deadline) == ETIMEDOUT) {
                acquired = lock_try_acquire(l, self);
                break;
            }
        }
        wait_state_leave(waiter);
        __atomic_sub_fetch(&l->waiters, 1, __ATOMIC_SEQ_CST);
        monitor_release_interest(b, m);
        pthread_mutex_unlock(b.lock);
        csrt_pool_leave_blocking_wait();
#if CSRT_HAS_RUNTIME_EVENTS
        contention_stop(contended);
#endif
        if (!acquired) return false;
    }
acquired:
    l->recursion = 1;
    return true;
}

static inline bool lock_enter(void* lock, int32_t ms) {
    if (!lock) csrt_throw_null_reference();
    LockObject* l = lock;
    int32_t self = lock_id();
    if (__builtin_expect(lock_try_acquire(l, self), 1)) { l->recursion = 1; return true; }
    if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) == self) { l->recursion++; return true; }
    return lock_enter_contended(l, self, ms);
}

__attribute__((noinline)) static void lock_wake(LockObject* l) {
    MonitorBucket b = bucket_of(l);
    pthread_mutex_lock(b.lock);
    Monitor* m = monitor_find(b, l, false);
    if (m) pthread_cond_signal(&m->lock_released);
    pthread_mutex_unlock(b.lock);
}

void csrt_lock_exit(void* lock) {
    if (!lock) csrt_throw_null_reference();
    LockObject* l = lock;
    if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) != lock_id()) throw_msg(&mt_sync_lock, "The calling thread does not hold the lock.");
    if (--l->recursion > 0) return;
    __atomic_store_n(&l->owner, 0, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&l->waiters, __ATOMIC_SEQ_CST) > 0) lock_wake(l);
}

// Lock.Wait / Pulse / PulseAll: CoreLib-internal condition operations of System.Threading.Lock that the framework's
// ManualResetEventSlim waits with (#414). As Monitor.Wait: the waiter queues on the Lock's monitor-table entry (its own list,
// so Monitor.Wait on the same object stays separate), releases the Lock completely (even held recursively), sleeps on a
// condition variable of its own until a Pulse dequeues it, the timeout passes or Thread.Interrupt ends the wait, and takes
// the Lock back with its recursion before returning or throwing.
bool csrt_lock_wait(void* lock, int32_t ms) {
    if (!lock) csrt_throw_null_reference();
    LockObject* l = lock;
    int32_t self_id = lock_id();
    if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) != self_id) throw_msg(&mt_sync_lock, "The calling thread does not hold the lock.");
    csrt_pool_enter_blocking_wait();
    ThreadWaiterSync* sync = thread_waiter_sync_acquire();
    pthread_cond_t fallback_cond;
    pthread_cond_t* cond = sync ? &sync->cond : &fallback_cond;
    if (!sync) pthread_cond_init(&fallback_cond, NULL);
    MonitorBucket b = bucket_of(l);
    pthread_mutex_lock(b.lock);
    Monitor* m = monitor_find(b, l, true);
    m->interest++;
    MonitorWaiter self = { NULL, false, cond };
    waiter_push(&m->lock_waiters, &m->lock_waiters_tail, &self);
    // Release the Lock while the bucket is held: a Pulse needs the Lock and then the bucket, so it can't run before this
    // waiter sleeps. A thread parked in Enter is woken directly (lock_wake would take the bucket lock again).
    int32_t recursion = l->recursion;
    l->recursion = 0;
    __atomic_store_n(&l->owner, 0, __ATOMIC_SEQ_CST);
    if (__atomic_load_n(&l->waiters, __ATOMIC_SEQ_CST) > 0) pthread_cond_signal(&m->lock_released);
    struct timespec d;
    if (ms >= 0) deadline_after(&d, ms);
    int rc = 0;
    csrt_Thread* lock_waiter = wait_state_enter();
    while (!self.released) {
        rc = interruptible_wait_core(self.cond, b.lock, ms < 0 ? NULL : &d, true, true);
        if (self.released) { keep_interrupt_if(rc); rc = 0; break; }
        if (rc == EINTR || rc == ETIMEDOUT) {
            waiter_remove(&m->lock_waiters, &m->lock_waiters_tail, &self);
            break;
        }
    }
    wait_state_leave(lock_waiter);
    monitor_release_interest(b, m);
    pthread_mutex_unlock(b.lock);
    if (sync) thread_waiter_sync_release(sync);
    else pthread_cond_destroy(&fallback_cond);
    // Reacquire (not interruptible, as Monitor.Wait's) with the recursion the caller had.
    lock_enter(l, -1);
    l->recursion = recursion;
    csrt_pool_leave_blocking_wait();
    if (rc == EINTR) throw_interrupted();
    return rc != ETIMEDOUT;
}

static void lock_pulse(void* lock, bool all) {
    if (!lock) csrt_throw_null_reference();
    LockObject* l = lock;
    if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) != lock_id()) throw_msg(&mt_sync_lock, "The calling thread does not hold the lock.");
    MonitorBucket b = bucket_of(l);
    pthread_mutex_lock(b.lock);
    Monitor* m = monitor_find(b, l, false);
    while (m) {
        MonitorWaiter* w = waiter_pop(&m->lock_waiters, &m->lock_waiters_tail);
        if (!w) break;
        w->released = true;
        pthread_cond_signal(w->cond);
        if (!all) break;
    }
    pthread_mutex_unlock(b.lock);
}

void csrt_lock_pulse(void* lock) { lock_pulse(lock, false); }
void csrt_lock_pulse_all(void* lock) { lock_pulse(lock, true); }

void csrt_lock_enter(void* lock) { lock_enter(lock, -1); }
bool csrt_lock_try_enter(void* lock, int32_t ms) { return lock_enter(lock, ms); }
void* csrt_lock_enter_scope(void* lock) { lock_enter(lock, -1); return lock; }
bool csrt_lock_is_held(void* lock) {
    if (!lock) csrt_throw_null_reference();
    return __atomic_load_n(&((LockObject*)lock)->owner, __ATOMIC_RELAXED) == lock_id();
}

// ---------------------------------------------------------------------------------------------
// Wait handles: ManualResetEventSlim / ManualResetEvent / AutoResetEvent / SemaphoreSlim /
// CountdownEvent. One runtime object kind with a count and a mode.
// ---------------------------------------------------------------------------------------------
enum { EVENT_MANUAL, EVENT_AUTO, EVENT_SEMAPHORE, EVENT_COUNTDOWN, EVENT_MUTEX };
enum { EVENT_THIN = 1 /* a handle onto a named mutex's shared state */, EVENT_DISPOSED = 2,
       // An alias (#552): the object waits on the state of `target`, the event its SafeWaitHandle names (WaitHandle.SafeWaitHandle's
       // setter, and every object of a class deriving from WaitHandle, laid out over this struct: ModuleCodeGen.WaitHandles.cs).
       // `name` then holds that SafeWaitHandle object (null: none, as .NET's _waitHandle). ALIAS_INVALID: the SafeWaitHandle is an
       // invalid handle (what the getter makes for an object that has none).
       EVENT_ALIAS = 4, EVENT_ALIAS_INVALID = 8 };

typedef struct EventMultiWaiter {
    pthread_mutex_t* mutex;
    pthread_cond_t* cond;
    bool woken;
} EventMultiWaiter;

typedef struct EventMultiNode {
    EventMultiWaiter* waiter;
    struct EventMultiNode* next;
} EventMultiNode;

typedef struct EventSync {
    pthread_mutex_t mutex;
    pthread_cond_t cond;
    EventMultiNode* multi_waiters;
    int32_t handle_refs;       // atomic: live csrt_Event instances owning this EventSync (1, or >1 if MemberwiseClone'd)
#ifdef _WIN32
    void* os_event;            // Win32 manual/auto-reset event attached when SafeWaitHandle is materialized
    void* win_claim;           // Win32 kernel mutex handle marking a process-local named mutex as claimed
#endif
} EventSync;

typedef struct csrt_Event {
    const csrt_MethodTable* mt;
    EventSync* sync;           // malloc'd { mutex, cond }; NULL when closed / thin / alias
    uintptr_t sync_refs;       // atomic: SYNC_CLOSED | active-user count (keeps sizeof(csrt_Event) matching ModuleCodeGen.WaitHandles.cs)
    int32_t count;             // set (1/0), semaphore count, countdown remaining, or mutex free (1/0)
    int32_t max;
    int32_t initial;
    int32_t kind;
    // Mutex (EVENT_MUTEX), and the dispose state of mutexes and semaphores; see "Mutex" below.
    int32_t flags;             // EVENT_THIN, EVENT_DISPOSED
    int32_t recursion;         // times the owner has acquired it
    int32_t abandoned;         // its owner exited without releasing it
    int32_t refs;              // named state: handles open on it; a runtime wait handle: HANDLE_* ("Handle references" below)
    int32_t scope;             // named state: current-user / current-session bits
    int32_t lock_fd;           // named state: the lock file that marks the name as taken by this process (-1: none)
    void* owner;               // the owning thread's tl_owner_tag (not a heap pointer)
    struct csrt_Event* next_owned;  // the owner's list of owned mutexes (tl_owned)
    struct csrt_Event* target; // a thin handle: the shared state it stands for
    struct csrt_Event* next_named;  // the registry of named mutexes
    csrt_String* name;         // named state: the name; an alias (EVENT_ALIAS): its SafeWaitHandle object
} csrt_Event;

_Static_assert(sizeof(csrt_Event) == 8 * sizeof(void*) + 10 * sizeof(int32_t), "csrt_Event layout is part of the compiler ABI");

// Native pthread lifetime for csrt_Event: sync_refs starts at 1 (the open handle) and each active
// lock user increments/decrements it. Closing sets SYNC_CLOSED and drops the open ref; whoever
// drops the count to 0 destroys and frees EventSync, so waiting or racing threads never UAF.
enum { SYNC_CLOSED = 1u << 30, SYNC_COUNT_MASK = SYNC_CLOSED - 1 };

static EventSync* event_sync_alloc(void) {
    EventSync* sync = malloc(sizeof *sync);
    if (!sync) abort();
    pthread_mutex_init(&sync->mutex, NULL);
    pthread_cond_init(&sync->cond, NULL);
    sync->multi_waiters = NULL;
    __atomic_store_n(&sync->handle_refs, 1, __ATOMIC_RELEASE);
#ifdef _WIN32
    sync->os_event = NULL;
    sync->win_claim = NULL;
#endif
    return sync;
}

/// Wakes single-handle waiters on `sync->cond` and any multi-handle waiters registered on `sync`.
/// Must be called with `sync->mutex` held; preserves strict lock order `sync->mutex` -> `waiter->mutex`.
static inline void event_sync_signal(EventSync* sync) {
    pthread_cond_broadcast(&sync->cond);
    if (__builtin_expect(sync->multi_waiters != NULL, 0)) {
        for (EventMultiNode* n = sync->multi_waiters; n; n = n->next) {
            EventMultiWaiter* w = n->waiter;
            pthread_mutex_lock(w->mutex);
            w->woken = true;
            pthread_cond_signal(w->cond);
            pthread_mutex_unlock(w->mutex);
        }
    }
}

static void event_sync_destroy(csrt_Event* e) {
    EventSync* sync = e->sync;
    e->sync = NULL;
    if (sync && __atomic_sub_fetch(&sync->handle_refs, 1, __ATOMIC_ACQ_REL) == 0) {
#ifdef _WIN32
        if (sync->win_claim) {
            csrt_win32_handle_close(sync->win_claim);
            sync->win_claim = NULL;
        }
#endif
        pthread_cond_destroy(&sync->cond);
        pthread_mutex_destroy(&sync->mutex);
        free(sync);
    }
}

static inline EventSync* event_sync_acquire(csrt_Event* e) {
    uintptr_t v = __atomic_load_n(&e->sync_refs, __ATOMIC_ACQUIRE);
    for (;;) {
        if ((v & SYNC_CLOSED) || (v & SYNC_COUNT_MASK) == 0) return NULL;
        if (__atomic_compare_exchange_n(&e->sync_refs, &v, v + 1, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
            return e->sync;
    }
}

static inline void event_sync_release(csrt_Event* e) {
    if (__atomic_sub_fetch(&e->sync_refs, 1, __ATOMIC_ACQ_REL) == SYNC_CLOSED)
        event_sync_destroy(e);
}

static void event_close_sync(csrt_Event* e) {
    uintptr_t v = __atomic_load_n(&e->sync_refs, __ATOMIC_ACQUIRE);
    for (;;) {
        if ((v & SYNC_CLOSED) || v == 0) return;
        uintptr_t next = (v - 1) | SYNC_CLOSED;
        if (__atomic_compare_exchange_n(&e->sync_refs, &v, next, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
            if (next == SYNC_CLOSED) event_sync_destroy(e);
            return;
        }
    }
}

static void event_finalize(void* obj) {
    csrt_Event* e = obj;
    int32_t old = __atomic_fetch_or(&e->flags, EVENT_DISPOSED, __ATOMIC_ACQ_REL);
    if ((old & (EVENT_DISPOSED | EVENT_THIN)) == EVENT_THIN) {
        intptr_t (*op)(int, struct csrt_Event*) = __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE);
        if (op) op(MUTEX_CLOSE, e);
    }
    event_close_sync(e);
}

#define EVENT_MT(sym, name) \
    const csrt_BuiltinMethodTable sym = { { &csrt_Object_MT.header, name, sizeof(csrt_Event), CSRT_MT_DISPOSABLE, NULL, 0, 0 }, \
        { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default } };
EVENT_MT(csrt_ManualResetEventSlim_MT, "System.Threading.ManualResetEventSlim")
EVENT_MT(csrt_ManualResetEvent_MT, "System.Threading.ManualResetEvent")
EVENT_MT(csrt_AutoResetEvent_MT, "System.Threading.AutoResetEvent")
EVENT_MT(csrt_CountdownEvent_MT, "System.Threading.CountdownEvent")

// Mutex and Semaphore are disposable for real: a disposed handle throws ObjectDisposedException, and a named
// mutex's state lives until its last handle is disposed (csrt_event_dispose is slot 3, IDisposable.Dispose).
void csrt_event_dispose(csrt_Event* e);
#define EVENT_MT_DISPOSE(sym, name) \
    const struct { csrt_MethodTable header; void* vtable[4]; } sym = { \
        { &csrt_Object_MT.header, name, sizeof(csrt_Event), CSRT_MT_DISPOSABLE | CSRT_MT_DISPOSE_SLOT, NULL, 0, 0 }, \
        { (void*)csrt_object_to_string_default, (void*)csrt_object_equals_default, (void*)csrt_object_get_hash_code_default, \
          (void*)csrt_event_dispose } };
EVENT_MT_DISPOSE(csrt_Semaphore_MT, "System.Threading.Semaphore")
EVENT_MT_DISPOSE(csrt_Mutex_MT, "System.Threading.Mutex")

// Type tests against WaitHandle and EventWaitHandle (#97): the events, mutexes and semaphores are runtime objects whose tables
// have no base chain, so the test is "one of these tables" (EventWaitHandle: the two events). The name-only tables let a failed
// cast report .NET's InvalidCastException through csrt_castclass.
// WaitHandle is also the base of classes deriving from it (#552), whose tables chain to it: an abstract class over System.Object.
const csrt_MethodTable csrt_WaitHandle_MT = { &csrt_Object_MT.header, "System.Threading.WaitHandle", sizeof(csrt_Event), CSRT_MT_ABSTRACT, NULL, 0, 0 };
const csrt_MethodTable csrt_EventWaitHandle_MT = { NULL, "System.Threading.EventWaitHandle", 0, 0, NULL, 0, 0 };
static inline bool is_runtime_wait_handle_mt(const csrt_MethodTable* mt) {
    return mt == &csrt_ManualResetEvent_MT.header || mt == &csrt_AutoResetEvent_MT.header || mt == &csrt_Mutex_MT.header
        || mt == &csrt_Semaphore_MT.header;
}

void* csrt_isinst_wait_handle(void* obj, bool events_only) {
    if (!obj) return NULL;
    const csrt_MethodTable* mt = *(const csrt_MethodTable* const*)obj;
    if (mt == &csrt_ManualResetEvent_MT.header || mt == &csrt_AutoResetEvent_MT.header) return obj;
    if (events_only) return NULL;
    if (mt == &csrt_Mutex_MT.header || mt == &csrt_Semaphore_MT.header) return obj;
    // A class deriving from WaitHandle: its method table chains to csrt_WaitHandle_MT (ModuleCodeGen.WaitHandles.cs).
    for (const csrt_MethodTable* m = mt->base; m; m = m->base)
        if (m == &csrt_WaitHandle_MT) return obj;
    return NULL;
}

static CSRT_THROWS void throw_object_disposed(void) {
    static const csrt_MethodTable mt = { NULL, "System.ObjectDisposedException", 0, 0, NULL, 0, 0 };
    csrt_throw(&mt, csrt_object_disposed_message(NULL, csrt_string_from_utf8("Microsoft.Win32.SafeHandles.SafeWaitHandle")));
}

/// .NET's ObjectDisposedException.ThrowIf(_waitHandle is null, this): an alias without a SafeWaitHandle, named by its own type.
static CSRT_THROWS void throw_no_handle(csrt_Event* e) {
    static const csrt_MethodTable mt = { NULL, "System.ObjectDisposedException", 0, 0, NULL, 0, 0 };
    csrt_throw(&mt, csrt_object_disposed_message(NULL, csrt_string_from_utf8(csrt_mt_name(e->mt))));
}

/// The slow path of event_resolve; NULL once it has thrown (on wasm32 a throw returns: callers stop there). `handle`: the runtime
/// handle the operation goes through (an alias's target), what a wait holds a reference on.
static csrt_Event* event_resolve_slow(csrt_Event* e, csrt_Event** handle) {
    int32_t flags = __atomic_load_n(&e->flags, __ATOMIC_ACQUIRE);
    if (flags & EVENT_ALIAS) {
        if (flags & EVENT_ALIAS_INVALID) { throw_msg(&mt_invalid_operation, "The handle is invalid."); return NULL; }
        csrt_Event* t = e->target;
        if (!t) { throw_no_handle(e); return NULL; }
        int32_t tflags = __atomic_load_n(&t->flags, __ATOMIC_ACQUIRE);
        if (tflags & EVENT_ALIAS) {  // its handle was replaced since: what the old SafeWaitHandle names is the object's own state
            if (tflags & EVENT_DISPOSED) { throw_object_disposed(); return NULL; }
            *handle = t;
            return t;
        }
        *handle = t;
        return tflags ? event_resolve_slow(t, handle) : t;  // the named state, or a closed handle's ObjectDisposedException
    }
    if (flags & EVENT_DISPOSED) { throw_object_disposed(); return NULL; }
    *handle = e;
    return e->target ? e->target : e;
}
/// The state an operation applies to: a handle onto a named mutex stands for the shared state, an alias for the event its
/// SafeWaitHandle names; a disposed handle throws. One test of `flags` on the common path.
static inline csrt_Event* event_resolve_handle(csrt_Event* e, csrt_Event** handle) {
    *handle = e;
    return __builtin_expect(__atomic_load_n(&e->flags, __ATOMIC_ACQUIRE) != 0, 0) ? event_resolve_slow(e, handle) : e;
}
static inline csrt_Event* event_resolve(csrt_Event* e) {
    csrt_Event* handle;
    return event_resolve_handle(e, &handle);
}

// Handle references (#570). .NET's SafeWaitHandle counts references: a blocked wait and a ThreadPool registration each hold one, and
// disposing the handle closes it once the last one is gone. Until then every operation on it still works, and only then does one throw
// ObjectDisposedException. A runtime wait handle counts in `refs` (the holds, HANDLE_DISPOSING once it was disposed, HANDLE_CLOSED);
// closing sets EVENT_DISPOSED, so an operation that doesn't block keeps its one test of `flags`. Once a SafeWaitHandle object was made
// for the handle (HANDLE_SAFE, corelib WaitHandleBridge), that object's own count is the one used, so a program sees the holds in it.
enum { HANDLE_CLOSED = 1 << 30, HANDLE_DISPOSING = 1 << 29, HANDLE_SAFE = 1 << 28, HANDLE_HOLDS = HANDLE_SAFE - 1 };

// Weak fallbacks: the corelib exports these (WaitHandleBridge) in programs that make SafeWaitHandle objects (csrt_event_migrate).
__attribute__((weak)) bool csrt_wait_handle_hold_safe(csrt_Event* e) { (void)e; return false; }
__attribute__((weak)) void csrt_wait_handle_release_safe(csrt_Event* e) { (void)e; }
__attribute__((weak)) void csrt_wait_handle_dispose_safe(csrt_Event* e) { (void)e; }
#ifdef _WIN32
__attribute__((weak)) bool csrt_wait_handle_poll_safe(csrt_Event* e) { (void)e; return false; }
void csrt_win32_event_set(void* handle);
void csrt_win32_event_reset(void* handle);
int32_t csrt_win32_event_wait(void* handle, uint32_t ms);
uint64_t csrt_win32_tick_ms(void);
#endif

/// The handle's last reference is gone (its SafeWaitHandle's ReleaseHandle, or below). For an object whose handle was replaced, it is
/// the one it had first: what the object itself uses is its alias's target.
void csrt_event_close(csrt_Event* e) {
    int32_t old = __atomic_fetch_or(&e->flags, EVENT_DISPOSED, __ATOMIC_ACQ_REL);
    if ((old & (EVENT_DISPOSED | EVENT_THIN)) == EVENT_THIN) {
        intptr_t (*op)(int, struct csrt_Event*) = __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE);
        if (op) op(MUTEX_CLOSE, e);  // a named mutex's name lives until its last handle is closed
    }
#ifdef _WIN32
    // Synchronize with any concurrent Set/Reset holding sync->mutex before SafeWaitHandle.ReleaseHandle calls CloseHandle(os_event).
    EventSync* close_sync = event_sync_acquire(e);
    if (close_sync) {
        pthread_mutex_lock(&close_sync->mutex);
        __atomic_store_n(&close_sync->os_event, NULL, __ATOMIC_RELEASE);
        pthread_mutex_unlock(&close_sync->mutex);
        event_sync_release(e);
    }
#endif
    event_close_sync(e);
    csrt_gc_suppress_finalize(e);
}

/// Takes a reference: 1 held, 0 the handle is closed, -1 its SafeWaitHandle counts (handle_hold asks it; the corelib runs then).
static int handle_try_hold(csrt_Event* e) {
    int32_t v = __atomic_load_n(&e->refs, __ATOMIC_ACQUIRE);
    for (;;) {
        if (v & HANDLE_SAFE) return -1;
        if (v & HANDLE_CLOSED) return 0;
        if (__atomic_compare_exchange_n(&e->refs, &v, v + 1, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) return 1;
    }
}
static bool handle_hold(csrt_Event* e) {
    int held = handle_try_hold(e);
    return held < 0 ? csrt_wait_handle_hold_safe(e) : held != 0;
}

/// Gives a reference back; the last one closes a handle disposed meanwhile.
void csrt_event_release(csrt_Event* e) {
    int32_t v = __atomic_load_n(&e->refs, __ATOMIC_ACQUIRE), next;
    do {
        if (v & HANDLE_SAFE) { csrt_wait_handle_release_safe(e); return; }
        // (No hold left: the handle's own reference goes, see RegisteredWaitHandle.Unregister.)
        next = v & HANDLE_HOLDS ? v - 1 : v | HANDLE_CLOSED;
        if (next == HANDLE_DISPOSING) next |= HANDLE_CLOSED;
    } while (!__atomic_compare_exchange_n(&e->refs, &v, next, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE));
    if (next & HANDLE_CLOSED) csrt_event_close(e);
}

/// From now on the handle's SafeWaitHandle counts its references (called under the corelib's lock): 0 when it took over `holds`, the
/// number outstanding; otherwise by how many `holds` is off, with nothing changed.
int32_t csrt_event_migrate(csrt_Event* e, int32_t holds) {
    int32_t v = __atomic_load_n(&e->refs, __ATOMIC_ACQUIRE);
    do {
        if ((v & HANDLE_HOLDS) != holds) return (v & HANDLE_HOLDS) - holds;
    } while (!__atomic_compare_exchange_n(&e->refs, &v, v | HANDLE_SAFE, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE));
    return 0;
}

/// Was the handle disposed (closed or not yet)?
bool csrt_event_disposing(csrt_Event* e) { return (__atomic_load_n(&e->refs, __ATOMIC_ACQUIRE) & HANDLE_DISPOSING) != 0; }

/// Is the event signaled for the calling thread? (`mutex` locked.) A mutex also admits the thread that owns it.
static inline bool event_ready(csrt_Event* e) {
    if (e->kind == EVENT_COUNTDOWN) return e->count == 0;
    return e->count > 0 || (e->kind == EVENT_MUTEX && __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_READY, e));
}
/// Takes what a satisfied wait consumes; 2 when it acquired an abandoned mutex (the caller throws once unlocked).
static inline int event_consume(csrt_Event* e) {
    if (e->kind == EVENT_AUTO) e->count = 0;
    else if (e->kind == EVENT_SEMAPHORE) e->count--;
    else if (e->kind == EVENT_MUTEX) return (int)__atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_TAKE, e);
    return 1;
}

extern void (*csrt_on_memberwise_clone)(const void* src, void* copy);
static void event_after_clone(const void* src_obj, void* copy_obj);

csrt_Event* csrt_event_new(int32_t kind, int32_t count, int32_t max) {
    const csrt_MethodTable* mt = kind == EVENT_AUTO ? &csrt_AutoResetEvent_MT.header
        : kind == EVENT_COUNTDOWN ? &csrt_CountdownEvent_MT.header
        : max == 1 ? &csrt_ManualResetEvent_MT.header : &csrt_ManualResetEventSlim_MT.header;
    if (kind == EVENT_SEMAPHORE && (count < 0 || (max > 0 && count > max)))
        throw_msg(&mt_argument_out_of_range, "Specified argument was out of the range of valid values. (Parameter 'initialCount')");
    if (kind == EVENT_COUNTDOWN && count < 0)
        throw_msg(&mt_argument_out_of_range, "Specified argument was out of the range of valid values. (Parameter 'initialCount')");
    __atomic_store_n(&csrt_on_memberwise_clone, event_after_clone, __ATOMIC_RELEASE);
    csrt_Event* e = csrt_alloc_finalizable(mt, sizeof(csrt_Event), event_finalize);
    e->sync = event_sync_alloc();
    __atomic_store_n(&e->sync_refs, 1, __ATOMIC_RELEASE);
    e->count = count;
    e->initial = count;
    e->max = max;
    e->kind = kind;
    return e;
}

/// Set (events) / Release (semaphore, returns the previous count).
static int32_t event_set_state(csrt_Event* e, int32_t n) {
    if (e->kind == EVENT_MUTEX) return (int32_t)__atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_RELEASE, e);  // ReleaseMutex
    EventSync* sync = event_sync_acquire(e);
    if (!sync) { throw_object_disposed(); return 0; }
    pthread_mutex_lock(&sync->mutex);
    int32_t previous = e->count;
    if (e->kind == EVENT_SEMAPHORE) {
        if (n < 1) {
            pthread_mutex_unlock(&sync->mutex);
            event_sync_release(e);
            throw_msg(&mt_argument_out_of_range, "Non-negative number required. (Parameter 'releaseCount')");
            return 0;
        }
        if (e->max > 0 && n > e->max - e->count) {
            pthread_mutex_unlock(&sync->mutex);
            event_sync_release(e);
            __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(SEMAPHORE_THROW_FULL, NULL);
            return 0;
        }
        e->count += n;
    } else if (e->kind == EVENT_COUNTDOWN) {
        if (n < 1 || n > e->count) {
            pthread_mutex_unlock(&sync->mutex);
            event_sync_release(e);
            throw_msg(&mt_invalid_operation, "Invalid attempt made to decrement the event's count below zero.");
            return 0;
        }
        e->count -= n;
        previous = e->count == 0;  // Signal() returns true when the count reached zero
    } else {
        e->count = 1;
    }
#ifdef _WIN32
    if (sync->os_event) csrt_win32_event_set(sync->os_event);
#endif
    event_sync_signal(sync);
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(e);
    return previous;
}

int32_t csrt_event_set(csrt_Event* e, int32_t n) {
    if (!e) csrt_throw_null_reference();
    if (!(e = event_resolve(e))) return 0;
    return event_set_state(e, n);
}

/// The kind of a wait handle (EVENT_MANUAL 0, EVENT_AUTO 1, EVENT_SEMAPHORE 2, EVENT_COUNTDOWN 3): WaitHandle.WaitAll
/// (corelib/Threading/WaitHandles.cs) gives back what a failed attempt took from auto-reset events and semaphores.
int32_t csrt_event_kind(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    if (!(e = event_resolve(e))) return 0;
    return e->kind;
}

void csrt_event_reset(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    if (!(e = event_resolve(e))) return;
    EventSync* sync = event_sync_acquire(e);
    if (!sync) { throw_object_disposed(); return; }
    pthread_mutex_lock(&sync->mutex);
    e->count = e->kind == EVENT_COUNTDOWN ? e->initial : 0;
#ifdef _WIN32
    if (sync->os_event) csrt_win32_event_reset(sync->os_event);
#endif
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(e);
}

bool csrt_event_is_set(csrt_Event* e) {
    if (!e) { csrt_throw_null_reference(); return false; }
    if (!(e = event_resolve(e))) return false;
    EventSync* sync = event_sync_acquire(e);
    if (!sync) { throw_object_disposed(); return false; }
    pthread_mutex_lock(&sync->mutex);
#ifdef _WIN32
    if (sync->os_event) {
        bool set = csrt_win32_event_wait(sync->os_event, 0) == 1;
        // Win32 has no public non-consuming auto-reset event peek; re-signal under sync->mutex.
        if (set && e->kind == EVENT_AUTO) csrt_win32_event_set(sync->os_event);
        pthread_mutex_unlock(&sync->mutex);
        event_sync_release(e);
        return set;
    }
#endif
    bool set = e->kind == EVENT_COUNTDOWN ? e->count == 0 : e->count > 0;
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(e);
    return set;
}

int32_t csrt_event_count(csrt_Event* e) {
    if (!e) { csrt_throw_null_reference(); return 0; }
    if (!(e = event_resolve(e))) return 0;
    return __atomic_load_n(&e->count, __ATOMIC_ACQUIRE);
}

#ifdef __wasi__
/// An event wait on the only thread (WebAssembly): nobody else can signal the event, so the wait runs the
/// queued work items and timers that would run on pool threads meanwhile (like csrt_task_wait). The
/// mutex isn't held while they run: they may set the event. 1 signalled, 0 timed out, 2 `source` canceled.
static int32_t wasi_event_wait(csrt_Event* e, int32_t ms, const int32_t* source) {
    extern int64_t csrt_scheduler_now_ms(void);
    extern bool csrt_scheduler_step(int64_t limit);
    extern void csrt_scheduler_run_until(int64_t deadline);
    int64_t deadline = ms > 0 ? csrt_scheduler_now_ms() + ms : -1;
    for (;;) {
        EventSync* sync = event_sync_acquire(e);
        if (!sync) { throw_object_disposed(); return 0; }
        pthread_mutex_lock(&sync->mutex);
        bool ready = event_ready(e);
        int taken = ready ? event_consume(e) : 0;
        pthread_mutex_unlock(&sync->mutex);
        event_sync_release(e);
        if (taken == 2) __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_THROW_ABANDONED, NULL);
        if (ready) return 1;
        if (source && __atomic_load_n((const int32_t*)((const char*)source + sizeof(void*)), __ATOMIC_ACQUIRE)) return 2;
        if (ms == 0 || (deadline >= 0 && csrt_scheduler_now_ms() >= deadline)) return 0;
        if (!csrt_scheduler_step(deadline)) {
            if (deadline >= 0) { csrt_scheduler_run_until(deadline); continue; }
            fflush(stdout);
            fputs("csharpc: deadlock: the program waits for a signal from another thread, but WebAssembly (WASI preview 1) "
                  "runs a single thread\n", stderr);
            csrt_fail_unhandled();
        }
    }
}
#endif

#ifdef _WIN32
/// Waits directly on a Windows SafeWaitHandle-backed Win32 event so kernel resets/signals (e.g. ReadFile on
/// OVERLAPPED.hEvent in RandomAccess.ReadSyncUsingAsyncHandle) stay authoritative. Returns 1 signaled,
/// 0 timeout, 2 source canceled, -1 interrupted, -3 handle disposed.
static int32_t event_wait_os_win32(csrt_Event* handle, void* os_event, int32_t ms, const int32_t* source) {
    if (handle && !handle_hold(handle)) return -3;
    // Check ready before cancellation or interrupt, matching event_wait_core.
    if (csrt_win32_event_wait(os_event, 0) == 1) {
        if (handle) csrt_event_release(handle);
        return 1;
    }
    if (source && __atomic_load_n((const int32_t*)((const char*)source + sizeof(void*)), __ATOMIC_ACQUIRE)) {
        if (handle) csrt_event_release(handle);
        return 2;
    }
    if (ms == 0) {
        if (handle) csrt_event_release(handle);
        return 0;
    }
    csrt_Thread* self = tl_current;
    if (consume_interrupt(self)) {
        if (handle) csrt_event_release(handle);
        return -1;
    }
    csrt_pool_enter_blocking_wait();
    csrt_Thread* wait_self = wait_state_enter();
    int32_t result = 0;
    uint64_t deadline = ms > 0 ? csrt_win32_tick_ms() + (uint64_t)ms : 0;
    for (;;) {
        if (csrt_win32_event_wait(os_event, 0) == 1) { result = 1; break; }
        if (source && __atomic_load_n((const int32_t*)((const char*)source + sizeof(void*)), __ATOMIC_ACQUIRE)) { result = 2; break; }
        if (consume_interrupt(self)) { result = -1; break; }
        uint32_t cap = source ? 10u : (uint32_t)INTERRUPT_POLL_MS;
        uint32_t slice;
        if (ms < 0) {
            slice = cap;
        } else {
            uint64_t now = csrt_win32_tick_ms();
            if (now >= deadline) {
                result = csrt_win32_event_wait(os_event, 0) == 1 ? 1 : 0;
                break;
            }
            uint64_t rem = deadline - now;
            slice = rem < cap ? (uint32_t)rem : cap;
        }
        int32_t w = csrt_win32_event_wait(os_event, slice);
        if (w == 1) { result = 1; break; }
        if (w < 0) { result = 0; break; }
    }
    wait_state_leave(wait_self);
    csrt_pool_leave_blocking_wait();
    if (handle) csrt_event_release(handle);
    return result;
}
#endif

/// A wait on the state `e`: 1 signalled, 0 timed out, 2 when `source` was canceled first. `handle`: what a wait that blocks holds a
/// reference on while it does (NULL: the caller holds one), as .NET's WaitOne: a handle disposed meanwhile can still be signaled.
static int32_t event_wait_core(csrt_Event* handle, csrt_Event* e, int32_t ms, const int32_t* source) {
#ifdef __wasi__
    if (ms != 0 && handle) {
        if (!handle_hold(handle)) { throw_object_disposed(); return 0; }
        int32_t result = wasi_event_wait(e, ms, source);
        csrt_event_release(handle);
        return result;
    }
    return wasi_event_wait(e, ms, source);
#endif
    struct timespec deadline;
    if (ms > 0) deadline_after(&deadline, ms);
    EventSync* sync = event_sync_acquire(e);
    if (!sync) { throw_object_disposed(); return 0; }
    bool entered = false;
    csrt_Thread* wait_self = NULL;
    int32_t result;
    pthread_mutex_lock(&sync->mutex);
    for (;;) {
#ifdef _WIN32
        if (sync->os_event) {
            void* os_event = sync->os_event;
            pthread_mutex_unlock(&sync->mutex);
            int32_t os_ms = ms;
            if (entered) {
                wait_state_leave(wait_self);
                csrt_pool_leave_blocking_wait();
                if (ms > 0) {
                    struct timespec now;
                    clock_gettime(CLOCK_REALTIME, &now);
                    int64_t rem = ((int64_t)deadline.tv_sec - now.tv_sec) * 1000 + (deadline.tv_nsec - now.tv_nsec) / 1000000;
                    os_ms = rem > 0 ? (rem > INT32_MAX ? INT32_MAX : (int32_t)rem) : 0;
                }
            }
            result = event_wait_os_win32(entered ? NULL : handle, os_event, os_ms, source);
            event_sync_release(e);
            if (entered && handle) csrt_event_release(handle);
            if (result == -3) { throw_object_disposed(); return 0; }
            if (result == -1) throw_interrupted();
            return result;
        }
#endif
        if (event_ready(e)) {
            int taken = event_consume(e);
            pthread_mutex_unlock(&sync->mutex);
            result = taken == 2 ? -2 : 1;
            break;
        }
        // The source's `canceled` word follows its method-table pointer (async.c, CancellationSource).
        if (source && __atomic_load_n((const int32_t*)((const char*)source + sizeof(void*)), __ATOMIC_ACQUIRE)) {
            pthread_mutex_unlock(&sync->mutex);
            result = 2;
            break;
        }
        if (ms == 0) {
            pthread_mutex_unlock(&sync->mutex);
            result = 0;
            break;
        }
        if (!entered) {
            int held = handle ? handle_try_hold(handle) : 1;
            if (held != 1) {  // (the corelib never runs under the event's lock)
                pthread_mutex_unlock(&sync->mutex);
                if (held == 0 || !handle_hold(handle)) {
                    event_sync_release(e);
                    throw_object_disposed();
                    return 0;
                }
                pthread_mutex_lock(&sync->mutex);
            }
            csrt_pool_enter_blocking_wait();
            wait_self = wait_state_enter();
            entered = true;
            if (held != 1) continue;  // the event may have been signaled while it was unlocked
        }
        // single: every poll slice returns so the ready predicate and source->canceled are re-checked. With a Thread
        // object, interruptible_wait's internal slices only watch Thread.Interrupt — a swallowed Set/kick broadcast then
        // parked forever (macOS 544); CancelAfter sets `canceled` on the timer thread, and a lost kick must not leave
        // Wait(token) parked until the process timeout.
        int rc = interruptible_wait_core(&sync->cond, &sync->mutex, ms > 0 ? &deadline : NULL, true, true);
        if (rc == EINTR || (rc == ETIMEDOUT && !event_ready(e))) {
            pthread_mutex_unlock(&sync->mutex);
            result = rc == EINTR ? -1 : 0;
            break;
        }
    }
    event_sync_release(e);
    if (entered) {
        wait_state_leave(wait_self);
        csrt_pool_leave_blocking_wait();
        if (handle) csrt_event_release(handle);
    }
#ifdef _WIN32
    if (result == 0 && (__atomic_load_n(&e->refs, __ATOMIC_ACQUIRE) & HANDLE_SAFE) && csrt_wait_handle_poll_safe(e))
        result = 1;
#endif
    if (result == -1) throw_interrupted();
    if (result == -2) { __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_THROW_ABANDONED, NULL); return 1; }
    return result;
}

/// Wait(timeout ms, -1 = infinite) / WaitOne: true when signalled.
bool csrt_event_wait(csrt_Event* e, int32_t ms) {
    if (!e) csrt_throw_null_reference();
    csrt_Event* handle;
    if (!(e = event_resolve_handle(e, &handle))) return false;
    return event_wait_core(handle, e, ms, NULL) == 1;
}

/// Wait(timeout, CancellationToken): 1 when signalled, 0 on timeout,
/// 2 when `source` was canceled first. The corelib registers a callback on the token that kicks the
/// event (csrt_event_kick), so a waiter sees the cancellation as soon as Cancel runs it.
int32_t csrt_event_wait_token(csrt_Event* e, int32_t ms, const int32_t* source) {
    if (!e) csrt_throw_null_reference();
    csrt_Event* handle;
    if (!(e = event_resolve_handle(e, &handle))) return 0;
    return event_wait_core(handle, e, ms, source);
}

// ---- ThreadPool registrations (corelib/Threading/WaitRegistrations.cs): a reference held for as long as the registration waits ----

/// The runtime handle behind a wait handle (closed or not); NULL for an object with an invalid handle. One without a handle gets an
/// invalid one, as .NET's SafeWaitHandle getter gives it.
csrt_Event* csrt_event_handle(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    int32_t flags = __atomic_load_n(&e->flags, __ATOMIC_ACQUIRE);
    if (flags & EVENT_ALIAS) {
        if (flags & EVENT_ALIAS_INVALID) return NULL;
        if (!e->target) { __atomic_fetch_or(&e->flags, EVENT_ALIAS_INVALID, __ATOMIC_ACQ_REL); return NULL; }
        e = e->target;
    }
    return e;
}

/// Takes a reference on a handle (csrt_event_handle); ObjectDisposedException when it is closed.
void csrt_event_hold_handle(csrt_Event* e) {
    if ((__atomic_load_n(&e->flags, __ATOMIC_ACQUIRE) & EVENT_DISPOSED) || !handle_hold(e)) throw_object_disposed();
}

/// Both: takes a reference on the runtime handle behind a wait handle, if it has one.
csrt_Event* csrt_event_hold(csrt_Event* e) {
    e = csrt_event_handle(e);
    if (e) csrt_event_hold_handle(e);
    return e;
}

/// The state a wait through a handle from csrt_event_hold uses (kept by the registration: the object may be given another handle).
csrt_Event* csrt_event_state(csrt_Event* handle) { return !(__atomic_load_n(&handle->flags, __ATOMIC_ACQUIRE) & EVENT_ALIAS) && handle->target ? handle->target : handle; }

/// The kind of a state (EVENT_MANUAL, ...), and setting an event's, through a handle the caller holds.
int32_t csrt_event_state_kind(csrt_Event* state) { return state->kind; }
void csrt_event_state_set(csrt_Event* state) {
    EventSync* sync = event_sync_acquire(state);
    if (!sync) return;
    pthread_mutex_lock(&sync->mutex);
    state->count = 1;
#ifdef _WIN32
    if (sync->os_event) csrt_win32_event_set(sync->os_event);
#endif
    event_sync_signal(sync);
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(state);
}

/// Attaches a Win32 OS event to a runtime ManualResetEvent/AutoResetEvent whose SafeWaitHandle was materialized.
void csrt_event_attach_os(csrt_Event* e, intptr_t os_handle) {
#ifdef _WIN32
    if (!e || !os_handle) return;
    void* os = (void*)os_handle;
    csrt_Event* state = csrt_event_state(e);
    EventSync* sync = event_sync_acquire(state);
    if (!sync) return;
    pthread_mutex_lock(&sync->mutex);
    __atomic_store_n(&sync->os_event, os, __ATOMIC_RELEASE);
    if (state->count > 0) csrt_win32_event_set(os);
    event_sync_signal(sync);
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(state);
#else
    (void)e; (void)os_handle;
#endif
}

/// Gives back one signal/release/ownership unit on a captured state (WaitAll rollback).
void csrt_event_state_restore(csrt_Event* state) { event_set_state(state, 1); }

/// A wait on a state whose handle the caller holds, which csrt_event_cancel_wait ends: results as csrt_event_wait_token's.
int32_t csrt_event_wait_state(csrt_Event* state, int32_t ms, const int32_t* source) { return event_wait_core(NULL, state, ms, source); }

/// Ends the wait on `state` whose source is `source` (its first field is the `canceled` word).
void csrt_event_cancel_wait(csrt_Event* state, int32_t* source) {
    EventSync* sync = event_sync_acquire(state);
    if (!sync) {
        __atomic_store_n((int32_t*)((char*)source + sizeof(void*)), 1, __ATOMIC_RELEASE);
        return;
    }
    pthread_mutex_lock(&sync->mutex);
    __atomic_store_n((int32_t*)((char*)source + sizeof(void*)), 1, __ATOMIC_RELEASE);
    event_sync_signal(sync);
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(state);
}

/// Wakes the event's waiters without signalling it (they re-check their cancellation token).
void csrt_event_kick(csrt_Event* e) {
    int32_t flags = __atomic_load_n(&e->flags, __ATOMIC_ACQUIRE);
    if (flags & EVENT_ALIAS) { if (!(flags & EVENT_ALIAS_INVALID) && e->target) csrt_event_kick(e->target); return; }
    EventSync* sync = event_sync_acquire(e);
    if (!sync) return;
    pthread_mutex_lock(&sync->mutex);
    event_sync_signal(sync);
    pthread_mutex_unlock(&sync->mutex);
    event_sync_release(e);
}

/// Waits until any held handle in `handles[0..count-1]` is ready, `ms` expires, or the thread is interrupted.
/// Returns 1 when ready/woken (caller checks which handle and consumes), 0 on timeout, or -2 when the caller
/// should use the slice fallback (WASI or missing handle); throws ThreadInterruptedException / ObjectDisposedException.
int32_t csrt_event_wait_multi(csrt_Array* handles, int32_t count, int32_t ms) {
#ifdef __wasi__
    (void)handles; (void)count; (void)ms;
    return -2;
#else
    if (!handles || count <= 0 || count > 64 || count > handles->length) return -2;
    struct timespec deadline;
    if (ms > 0) deadline_after(&deadline, ms);

    csrt_Event* states[64];
    EventSync* state_syncs[64];
    EventSync* unique_syncs[64];
    int32_t state_count = 0;
    int32_t sync_count = 0;
    csrt_Event** raw = (csrt_Event**)handles->data;
    for (int32_t i = 0; i < count; i++) {
        csrt_Event* h = raw[i];
        if (!h) {
            for (int32_t j = 0; j < state_count; j++) event_sync_release(states[j]);
            return -2;
        }
        csrt_Event* state = csrt_event_state(h);
        bool seen_state = false;
        for (int32_t j = 0; j < state_count; j++) {
            if (states[j] == state) { seen_state = true; break; }
        }
        if (seen_state) continue;

        if (__atomic_load_n(&state->flags, __ATOMIC_ACQUIRE) & EVENT_DISPOSED) {
            for (int32_t j = 0; j < state_count; j++) event_sync_release(states[j]);
            throw_object_disposed();
            return 0;
        }
        EventSync* sync = event_sync_acquire(state);
        if (!sync) {
            for (int32_t j = 0; j < state_count; j++) event_sync_release(states[j]);
            throw_object_disposed();
            return 0;
        }
#ifdef _WIN32
        if (__atomic_load_n(&sync->os_event, __ATOMIC_ACQUIRE)) {
            event_sync_release(state);
            for (int32_t j = 0; j < state_count; j++) event_sync_release(states[j]);
            return -2;
        }
        if ((__atomic_load_n(&state->refs, __ATOMIC_ACQUIRE) & HANDLE_SAFE) && csrt_wait_handle_poll_safe(state)) {
            event_sync_release(state);
            for (int32_t j = 0; j < state_count; j++) event_sync_release(states[j]);
            return 1;
        }
#endif
        states[state_count] = state;
        state_syncs[state_count] = sync;
        state_count++;

        bool seen_sync = false;
        for (int32_t j = 0; j < sync_count; j++) {
            if (unique_syncs[j] == sync) { seen_sync = true; break; }
        }
        if (!seen_sync) unique_syncs[sync_count++] = sync;
    }

    ThreadWaiterSync* waiter_sync = NULL;
    pthread_mutex_t fallback_mutex;
    pthread_cond_t fallback_cond;
    EventMultiWaiter waiter;
    EventMultiNode nodes[64];
    if (ms != 0) {
        waiter_sync = thread_waiter_sync_acquire();
        if (waiter_sync) {
            waiter.mutex = &waiter_sync->mutex;
            waiter.cond = &waiter_sync->cond;
        } else {
            pthread_mutex_init(&fallback_mutex, NULL);
            pthread_cond_init(&fallback_cond, NULL);
            waiter.mutex = &fallback_mutex;
            waiter.cond = &fallback_cond;
        }
        waiter.woken = false;
    }

    int32_t inserted = 0;
    bool ready = false;
    bool fallback = false;
    for (int32_t s = 0; s < sync_count; s++) {
        EventSync* sync = unique_syncs[s];
        pthread_mutex_lock(&sync->mutex);
#ifdef _WIN32
        if (sync->os_event) {
            fallback = true;
            pthread_mutex_unlock(&sync->mutex);
            break;
        }
#endif
        for (int32_t m = 0; m < state_count; m++) {
            if (state_syncs[m] == sync && event_ready(states[m])) {
                ready = true;
                break;
            }
        }
        if (ready) {
            pthread_mutex_unlock(&sync->mutex);
            break;
        }
        if (ms != 0) {
            nodes[s].waiter = &waiter;
            nodes[s].next = sync->multi_waiters;
            sync->multi_waiters = &nodes[s];
            inserted++;
        }
        pthread_mutex_unlock(&sync->mutex);
    }

    int32_t result = fallback ? -2 : ready ? 1 : 0;
    if (!fallback && !ready && ms != 0) {
        csrt_pool_enter_blocking_wait();
        csrt_Thread* multi_waiter = wait_state_enter();
        pthread_mutex_lock(waiter.mutex);
        result = 1;
        while (!waiter.woken) {
            int rc = interruptible_wait_core(waiter.cond, waiter.mutex, ms > 0 ? &deadline : NULL, true, true);
            if (waiter.woken) { keep_interrupt_if(rc); break; }
            if (rc == EINTR) { result = -1; break; }
            if (rc == ETIMEDOUT) { result = 0; break; }
        }
        pthread_mutex_unlock(waiter.mutex);
        wait_state_leave(multi_waiter);
        csrt_pool_leave_blocking_wait();
    }

    for (int32_t s = 0; s < inserted; s++) {
        EventSync* sync = unique_syncs[s];
        pthread_mutex_lock(&sync->mutex);
        for (EventMultiNode** p = &sync->multi_waiters; *p; p = &(*p)->next) {
            if (*p == &nodes[s]) { *p = nodes[s].next; break; }
        }
        pthread_mutex_unlock(&sync->mutex);
    }
    if (ms != 0) {
        if (waiter_sync) thread_waiter_sync_release(waiter_sync);
        else {
            pthread_cond_destroy(&fallback_cond);
            pthread_mutex_destroy(&fallback_mutex);
        }
    }
#ifdef _WIN32
    if (result == 0) {
        for (int32_t m = 0; m < state_count; m++) {
            if ((__atomic_load_n(&states[m]->refs, __ATOMIC_ACQUIRE) & HANDLE_SAFE) && csrt_wait_handle_poll_safe(states[m])) {
                result = 1;
                break;
            }
        }
    }
#endif
    for (int32_t m = 0; m < state_count; m++) event_sync_release(states[m]);
    if (result == -1) throw_interrupted();
    return result;
#endif
}

// ---------------------------------------------------------------------------------------------
// Mutex (System.Threading.Mutex): an event of kind EVENT_MUTEX whose `count` is 1 while nobody owns it. The owner is
// identified by the address of a thread-local byte (not by a Thread object: pool threads and the main thread
// have none until asked), re-acquiring is counted in `recursion`, and the owner's list of owned mutexes
// (tl_owned_mutexes) is walked when its thread ends so that mutexes it still owns become abandoned: the next
// wait acquires them and throws AbandonedMutexException. WaitAny/WaitAll compose it with the other wait
// handles in the corelib (corelib/Threading/WaitHandles.cs).
//
// A named mutex is shared by every handle with the same name and scope in the process: a "state" event in the
// registry (s_named_head) and one thin handle per `new Mutex(..., name)`/`OpenExisting` (flags EVENT_THIN,
// `target` the state). The state is dropped when its last handle is disposed. Between processes, .NET shares
// them through lock files; csharpc does not: it only notices another csharpc process holding the same name
// (flock on a per-name file) and stops with NotSupportedException instead of silently not excluding it.
// ---------------------------------------------------------------------------------------------
static _Thread_local char tl_owner_tag;
#define MUTEX_SELF ((void*)&tl_owner_tag)

static pthread_mutex_t s_named_lock = PTHREAD_MUTEX_INITIALIZER;
static csrt_Event* s_named_head;           // rooted: the executable's writable segments are scanned
static _Thread_local int32_t tl_created_new;

static void mutex_unlink_owned(csrt_Event* e) {
    csrt_Event* head = tl_owned_mutexes;
    if (head == e) tl_owned_mutexes = e->next_owned;
    else
        for (csrt_Event* p = head; p; p = p->next_owned)
            if (p->next_owned == e) { CSRT_STORE_REF(p->next_owned, e->next_owned); break; }
    e->next_owned = NULL;
}

static void mutex_abandon_all(void) {
    csrt_Event* e = tl_owned_mutexes;
    tl_owned_mutexes = NULL;
    while (e) {
        csrt_Event* next = e->next_owned;
        EventSync* sync = event_sync_acquire(e);
        if (sync) {
            pthread_mutex_lock(&sync->mutex);
            e->next_owned = NULL;
            e->owner = NULL;
            e->recursion = 0;
            e->count = 1;
            e->abandoned = 1;
            event_sync_signal(sync);
            pthread_mutex_unlock(&sync->mutex);
            event_sync_release(e);
        } else {
            e->next_owned = NULL;
        }
        e = next;
    }
}

#if !defined(_WIN32) && !defined(__wasi__)
/// Marks the name as taken by this process: an exclusive flock on a file named after (scope, name). Another
/// process holding it means a mutex shared between processes, which isn't implemented. Best effort: when
/// the file can't be made the name is simply not marked.
static bool named_path(csrt_Event* s, char* path, size_t size, bool make_directory) {
    uint64_t hash = 14695981039346656037ull;
    hash = (hash ^ (uint64_t)s->scope) * 1099511628211ull;
    for (int32_t i = 0; i < s->name->length; i++) hash = (hash ^ s->name->chars[i]) * 1099511628211ull;
    const char* tmp = getenv("TMPDIR");
    int n = snprintf(path, size, "%s/.csharpc-sync-%u", tmp && *tmp ? tmp : "/tmp", (unsigned)getuid());
    if (n <= 0 || (size_t)n + 20 > size) return false;
    if (make_directory) {
        if (mkdir(path, 0700) != 0 && errno != EEXIST) return false;
        struct stat st;
        if (lstat(path, &st) != 0 || !S_ISDIR(st.st_mode) || st.st_uid != getuid() || (st.st_mode & 077) != 0)
            return false;
    }
    snprintf(path + n, size - (size_t)n, "/%016llx", (unsigned long long)hash);
    return true;
}

static bool named_claim(csrt_Event* s) {
    char path[512];
    if (!named_path(s, path, sizeof path, true)) return true;
    int fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0600);
    if (fd < 0) return true;
    struct stat st;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_uid != getuid()) {
        close(fd);
        return true;
    }
    if (flock(fd, LOCK_EX | LOCK_NB) != 0) {
        bool taken = errno == EWOULDBLOCK;
        close(fd);
        return !taken;
    }
    s->lock_fd = fd;
    return true;
}

static void named_unclaim(csrt_Event* s) {
    if (s->lock_fd < 0) return;
    // Removed while still locked, so a process that races us for the name fails its own claim rather than
    // sharing an unlinked file.
    char path[512];
    if (named_path(s, path, sizeof path, false)) unlink(path);
    close(s->lock_fd);
    s->lock_fd = -1;
}
#elif defined(_WIN32)
static bool named_claim(csrt_Event* s) {
    if (!s || !s->name || !s->sync) return true;
    void* h = NULL;
    int32_t r = csrt_win32_named_mutex_claim((s->scope & 2) ? 1 : 0, s->name->chars, (size_t)s->name->length, &h);
    if (r == 0) return false;
    if (r == 1) s->sync->win_claim = h;
    return true;
}

static void named_unclaim(csrt_Event* s) {
    if (!s || !s->sync || !s->sync->win_claim) return;
    csrt_win32_handle_close(s->sync->win_claim);
    s->sync->win_claim = NULL;
}
#else
static bool named_claim(csrt_Event* s) { (void)s; return true; }
static void named_unclaim(csrt_Event* s) { (void)s; }
#endif

static intptr_t mutex_op(int op, csrt_Event* e) {
    switch (op) {
    case MUTEX_READY:
        return e->owner == MUTEX_SELF;
    case MUTEX_TAKE: {  // `mutex` locked, the mutex free or owned by this thread
        if (e->owner == MUTEX_SELF) { e->recursion++; return 1; }
        e->owner = MUTEX_SELF;
        e->recursion = 1;
        e->count = 0;
        CSRT_STORE_REF(e->next_owned, tl_owned_mutexes);
        tl_owned_mutexes = e;
        int abandoned = e->abandoned;
        e->abandoned = 0;
        return abandoned ? 2 : 1;
    }
    case MUTEX_THROW_ABANDONED:
        csrt_throw_sync(1, csrt_string_from_utf8("The wait completed due to an abandoned mutex."));
        return 0;
    case SEMAPHORE_THROW_FULL:
        csrt_throw_sync(2, csrt_string_from_utf8("Adding the specified count to the semaphore would cause it to exceed its maximum count."));
        return 0;
    case MUTEX_RELEASE: {  // ReleaseMutex
        EventSync* sync = event_sync_acquire(e);
        if (!sync) { throw_object_disposed(); return 0; }
        pthread_mutex_lock(&sync->mutex);
        if (e->owner != MUTEX_SELF) {
            bool named = e->name != NULL;
            pthread_mutex_unlock(&sync->mutex);
            event_sync_release(e);
#ifndef _WIN32
            // Unix .NET releases named and unnamed mutexes differently: an unnamed one is the managed wait
            // subsystem's (ApplicationException), a named one the shared-memory implementation's.
            if (named) { throw_msg(&mt_invalid_operation, "Cannot release a lock that is not owned by the current thread."); return 0; }
#else
            (void)named;
#endif
            csrt_throw_sync(0, csrt_string_from_utf8(k_unsynchronized));
            return 0;
        }
        if (--e->recursion == 0) {
            e->owner = NULL;
            e->count = 1;
            mutex_unlink_owned(e);
            event_sync_signal(sync);
        }
        pthread_mutex_unlock(&sync->mutex);
        event_sync_release(e);
        return 0;
    }
    case MUTEX_CLOSE: {  // a thin handle is disposed: the last one of a name drops the name
        csrt_Event* s = e->target;
        bool close_state = false;
        pthread_mutex_lock(&s_named_lock);
        if (--s->refs == 0) {
            if (s_named_head == s) s_named_head = s->next_named;
            else
                for (csrt_Event* p = s_named_head; p; p = p->next_named)
                    if (p->next_named == s) { CSRT_STORE_REF(p->next_named, s->next_named); break; }
            named_unclaim(s);
            close_state = true;
        }
        pthread_mutex_unlock(&s_named_lock);
        if (close_state) {
            event_close_sync(s);
            csrt_gc_suppress_finalize(s);
        }
        return 0;
    }
    case MUTEX_ABANDON_ALL:
        mutex_abandon_all();
        return 0;
    }
    return 0;
}

static bool is_event_mt(const csrt_MethodTable* mt) {
    if (mt == &csrt_ManualResetEventSlim_MT.header || mt == &csrt_ManualResetEvent_MT.header
        || mt == &csrt_AutoResetEvent_MT.header || mt == &csrt_CountdownEvent_MT.header
        || mt == &csrt_Semaphore_MT.header || mt == &csrt_Mutex_MT.header)
        return true;
    for (const csrt_MethodTable* m = mt->base; m; m = m->base)
        if (m == &csrt_WaitHandle_MT) return true;
    return false;
}

/// Keeps native EventSync and named-mutex refcounts sound if a WaitHandle / event is shallow-cloned
/// via object.MemberwiseClone() (csrt.c).
static void event_after_clone(const void* src_obj, void* copy_obj) {
    const csrt_MethodTable* mt = ((const csrt_Object*)src_obj)->mt;
    if (!is_event_mt(mt)) return;
    csrt_Event* src = (csrt_Event*)src_obj;
    csrt_Event* copy = (csrt_Event*)copy_obj;
    // Clear per-handle native ownership copied verbatim by memcpy before re-acquiring shared refs.
    copy->sync = NULL;
    copy->sync_refs = 0;
    copy->refs = 0;
    copy->owner = NULL;
    copy->recursion = 0;
    copy->next_owned = NULL;
    copy->next_named = NULL;
    copy->lock_fd = -1;
    int32_t flags = __atomic_load_n(&src->flags, __ATOMIC_ACQUIRE);
    if (flags & EVENT_THIN) {
        if (!(flags & EVENT_DISPOSED) && src->target) {
            pthread_mutex_lock(&s_named_lock);
            csrt_Event* s = src->target;
            if (s->refs > 0) s->refs++;
            else copy->flags |= EVENT_DISPOSED;
            pthread_mutex_unlock(&s_named_lock);
        } else {
            copy->flags |= EVENT_DISPOSED;
        }
        return;
    }
    if (flags & EVENT_ALIAS) return;
    EventSync* sync = event_sync_acquire(src);
    if (sync) {
        __atomic_add_fetch(&sync->handle_refs, 1, __ATOMIC_ACQ_REL);
        copy->sync = sync;
        __atomic_store_n(&copy->sync_refs, 1, __ATOMIC_RELEASE);
        event_sync_release(src);
    } else {
        copy->flags |= EVENT_DISPOSED;
    }
}

static csrt_Event* mutex_alloc(void) {
    __atomic_store_n(&csrt_on_memberwise_clone, event_after_clone, __ATOMIC_RELEASE);
    csrt_Event* e = csrt_alloc_finalizable(&csrt_Mutex_MT.header, sizeof(csrt_Event), event_finalize);
    e->kind = EVENT_MUTEX;
    e->count = 1;
    e->max = 1;
    e->initial = 1;
    e->lock_fd = -1;
    return e;
}

/// A semaphore (System.Threading.Semaphore): the counting kind of csrt_event_new with its own method table. The argument checks
/// are the corelib's (corelib/Threading/MutexHandles.cs).
csrt_Event* csrt_semaphore_new(int32_t initial, int32_t max) {
    __atomic_store_n(&s_mutex_op, mutex_op, __ATOMIC_RELEASE);
    csrt_Event* e = csrt_event_new(EVENT_SEMAPHORE, initial, max);
    e->mt = &csrt_Semaphore_MT.header;
    return e;
}

/// An unnamed mutex, free.
csrt_Event* csrt_mutex_new(void) {
    __atomic_store_n(&s_mutex_op, mutex_op, __ATOMIC_RELEASE);
    csrt_Event* e = mutex_alloc();
    e->sync = event_sync_alloc();
    __atomic_store_n(&e->sync_refs, 1, __ATOMIC_RELEASE);
    tl_created_new = 1;
    return e;
}

/// A handle onto the named mutex `name` in `scope` (current-user and current-session bits), creating it when `create`;
/// NULL when it doesn't exist and `create` is off. csrt_mutex_created_new() tells whether this call created it.
/// When `initially_owned` is set and this call creates the mutex, ownership is assigned before releasing `s_named_lock`.
csrt_Event* csrt_mutex_open(csrt_String* name, int32_t scope, bool create, bool initially_owned) {
    __atomic_store_n(&s_mutex_op, mutex_op, __ATOMIC_RELEASE);
    csrt_Event* handle = mutex_alloc();  // allocated before the lock: an allocation may collect
    csrt_Event* fresh = NULL;
    int32_t created = 0;
    csrt_Event* s = NULL;
    for (;;) {
        pthread_mutex_lock(&s_named_lock);
        s = s_named_head;
#ifdef _WIN32
        while (s && !((s->scope & 2) == (scope & 2) && csrt_string_equals(s->name, name))) s = s->next_named;
        if (s && (scope & 1) && !(s->scope & 1)) {
            pthread_mutex_unlock(&s_named_lock);
            if (fresh) {
                event_close_sync(fresh);
                csrt_gc_suppress_finalize(fresh);
            }
            csrt_gc_suppress_finalize(handle);
            tl_created_new = -1;
            return NULL;
        }
#else
        while (s && !(s->scope == scope && csrt_string_equals(s->name, name))) s = s->next_named;
#endif
        if (s) {
            s->refs++;
            pthread_mutex_unlock(&s_named_lock);
            break;
        }
        if (!create) {
            pthread_mutex_unlock(&s_named_lock);
            csrt_gc_suppress_finalize(handle);
            tl_created_new = 0;
            return NULL;
        }
        if (!fresh) {
            pthread_mutex_unlock(&s_named_lock);
            fresh = csrt_mutex_new();
            continue;
        }
        s = fresh;
        fresh = NULL;
        s->scope = scope;
        CSRT_STORE_REF(s->name, name);
        if (!named_claim(s)) {
            pthread_mutex_unlock(&s_named_lock);
            event_close_sync(s);
            csrt_gc_suppress_finalize(s);
            csrt_gc_suppress_finalize(handle);
            static const csrt_MethodTable mt_not_supported = { NULL, "System.NotSupportedException", 0, 0, NULL, 0, 0 };
            throw_msg(&mt_not_supported, "csharpc: a named mutex shared between processes is not supported yet; the name is in use by another process.");
            return NULL;
        }
        if (initially_owned) {
            s->owner = MUTEX_SELF;
            s->recursion = 1;
            s->count = 0;
            CSRT_STORE_REF(s->next_owned, tl_owned_mutexes);
            tl_owned_mutexes = s;
        }
        CSRT_STORE_REF(s->next_named, s_named_head);
        s_named_head = s;
        s->refs++;
        created = 1;
        pthread_mutex_unlock(&s_named_lock);
        break;
    }
    if (fresh) {
        event_close_sync(fresh);
        csrt_gc_suppress_finalize(fresh);
    }
    handle->flags = EVENT_THIN;
    CSRT_STORE_REF(handle->target, s);
    tl_created_new = created;
    return handle;
}

int32_t csrt_mutex_created_new(void) { return tl_created_new; }

/// Is the wait handle a handle onto a named mutex? (WaitAny/WaitAll refuse those together with other handles.)
bool csrt_event_named(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    if ((e->flags & (EVENT_ALIAS | EVENT_ALIAS_INVALID)) == EVENT_ALIAS && e->target && !(e->target->flags & EVENT_ALIAS)) return csrt_event_named(e->target);
    return (e->flags & EVENT_THIN) != 0;
}

/// Closing the event's handle (Dispose/Close of a ManualResetEvent, AutoResetEvent, Mutex or Semaphore, or of the SafeWaitHandle
/// naming it): later use throws ObjectDisposedException, as .NET's closed SafeWaitHandle does, through every object sharing it,
/// once no wait or registration holds a reference on it ("Handle references" above). An alias (a class deriving from WaitHandle, or a handle whose SafeWaitHandle was replaced) closes nothing here: its Dispose is
/// csrt_wait_handle_dispose.
void csrt_event_dispose(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    if (e->flags & EVENT_ALIAS) return;
    if (e->kind == EVENT_COUNTDOWN || !is_runtime_wait_handle_mt(e->mt)) return;  // ManualResetEventSlim, CountdownEvent: no handle
    int32_t v = __atomic_load_n(&e->refs, __ATOMIC_ACQUIRE), next;
    do {
        if (v & HANDLE_SAFE) { csrt_wait_handle_dispose_safe(e); return; }
        if (v & HANDLE_DISPOSING) return;
        if (v & HANDLE_CLOSED) { throw_object_disposed(); return; }  // closed by a release too many: .NET's SafeHandle.Dispose
        next = v | HANDLE_DISPOSING;
        if (!(v & HANDLE_HOLDS)) next |= HANDLE_CLOSED;
    } while (!__atomic_compare_exchange_n(&e->refs, &v, next, true, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE));
    if (next & HANDLE_CLOSED) csrt_event_close(e);
}

// ---- WaitHandle's SafeWaitHandle and classes deriving from WaitHandle (#552; corelib/Threading/WaitRegistrations.cs) ----------

/// `: base()` of a class deriving from WaitHandle: an alias without a handle (the allocation is zeroed).
void csrt_wait_handle_init(csrt_Event* e) { e->flags = EVENT_ALIAS; }

/// WaitHandle.SafeWaitHandle's setter: from now on the object waits on `target` (the event `safe` names; NULL with `safe`
/// null: no handle; `invalid`: an invalid handle). A runtime event whose handle is replaced becomes an alias of the new one.
void csrt_wait_handle_set(csrt_Event* e, void* safe, csrt_Event* target, bool invalid) {
    if (!e) csrt_throw_null_reference();
    CSRT_STORE_REF(e->target, target);
    CSRT_STORE_REF(e->name, (csrt_String*)safe);
    int32_t old = __atomic_load_n(&e->flags, __ATOMIC_ACQUIRE);
    for (;;) {
        int32_t next = EVENT_ALIAS | (invalid ? EVENT_ALIAS_INVALID : 0) | (old & EVENT_DISPOSED);
        if (__atomic_compare_exchange_n(&e->flags, &old, next, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) break;
    }
}

/// The SafeWaitHandle object an alias holds (NULL: none, or not an alias), for WaitHandle.SafeWaitHandle's getter.
void* csrt_wait_handle_safe(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    return (__atomic_load_n(&e->flags, __ATOMIC_ACQUIRE) & EVENT_ALIAS) ? (void*)e->name : NULL;
}

/// Is it an alias? (Its SafeWaitHandle is the one it holds; a runtime event's is made on demand.)
bool csrt_wait_handle_is_alias(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    return (__atomic_load_n(&e->flags, __ATOMIC_ACQUIRE) & EVENT_ALIAS) != 0;
}

/// The state a wait on the handle uses, without throwing (NULL: no usable handle): WaitAll's duplicate check compares these.
void* csrt_wait_handle_identity(csrt_Event* e) {
    if (!e) return NULL;
    for (int i = 0; i < 4 && e->flags; i++) {
        if (e->flags & EVENT_ALIAS) {
            if (e->flags & EVENT_ALIAS_INVALID) return NULL;
            e = e->target;
            if (!e) return NULL;
            if (e->flags & EVENT_ALIAS) return e->flags & EVENT_DISPOSED ? NULL : e;
        }
        else if (e->flags & EVENT_DISPOSED) return NULL;
        else return e->target ? e->target : e;
    }
    return e;
}

/// Dispose(bool) of WaitHandle itself, the base implementation a deriving class's override calls: _waitHandle?.Close()
/// (the SafeWaitHandle stays referenced, closed, as in .NET). Closing it is the corelib's (a SafeHandle).
// Weak fallbacks: the corelib exports these (WaitHandleBridge) once the program references the functions below that call them.
__attribute__((weak)) void csrt_safe_wait_handle_close(void* safe) { (void)safe; }
void csrt_wait_handle_dispose_bool(csrt_Event* e, bool disposing) {
    if (!e) csrt_throw_null_reference();
    (void)disposing;
    if ((e->flags & EVENT_ALIAS) && e->name) csrt_safe_wait_handle_close(e->name);
}

/// Dispose(bool) through the vtable (slot 4 of a class deriving from WaitHandle).
void csrt_wait_handle_dispose_bool_virtual(csrt_Event* e, bool disposing) {
    if (!e) csrt_throw_null_reference();
    if (is_runtime_wait_handle_mt(e->mt)) { if (disposing) csrt_event_dispose(e); return; }
    void (*dispose)(csrt_Event*, bool) = (void (*)(csrt_Event*, bool))((void* const*)(e->mt + 1))[4];
    dispose(e, disposing);
}

/// WaitHandle.Dispose() / Close(): Dispose(true) through the vtable for a class deriving from WaitHandle; a runtime event closes its
/// handle (through its SafeWaitHandle when one was made: csrt_event_dispose), an alias closes the one it holds.
void csrt_wait_handle_dispose(csrt_Event* e) {
    if (!e) csrt_throw_null_reference();
    if (!is_runtime_wait_handle_mt(e->mt)) { csrt_wait_handle_dispose_bool_virtual(e, true); return; }
    if (e->flags & EVENT_ALIAS) { csrt_wait_handle_dispose_bool(e, true); return; }
    csrt_event_dispose(e);
}

// ---------------------------------------------------------------------------------------------
// Worker pool + Parallel.For / ForEach / Invoke
// ---------------------------------------------------------------------------------------------
// A parallel loop is a shared job: workers (and the calling thread) grab chunks of the index
// range with an atomic counter until it's exhausted. `body(context, i)` is a compiler-generated
// thunk that invokes the user's delegate for index i. The first exception thrown by an
// iteration stops the loop and is rethrown on the calling thread (.NET wraps it in an
// AggregateException; see docs/13-threading.md).
#define JOB_WAITING (1u << 31)

typedef struct Job {
    void (*body)(void* context, int64_t index);
    void (*body_range)(void* context, int64_t from, uint64_t count);
    void* context;
    int64_t base;
    uint64_t count, chunk;
    _Atomic uint64_t next;
    _Atomic uint32_t state;   // low 31 bits: active participants; bit 31: caller waiting on s_job_done_cond
    atomic_bool stop;
    _Atomic(void*) exception; // first exception thrown by an iteration on a pool worker
} Job;

static pthread_mutex_t s_pool_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_pool_cond = PTHREAD_COND_INITIALIZER;
static pthread_mutex_t s_job_done_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_job_done_cond = PTHREAD_COND_INITIALIZER;
static Job* s_pool_job;           // the job workers should help with (one at a time)
static _Atomic uint64_t s_pool_generation;
static int s_pool_size;           // started workers

#if defined(__linux__)
/// The cgroup CPU quota as a processor count, rounded up (at least 1), or 0 when there is none:
/// cpu.max ("quota period", v2) or cpu.cfs_quota_us / cpu.cfs_period_us (v1) of the process's own
/// cgroup, found through /proc/self/mountinfo and /proc/self/cgroup (CoreCLR/NativeAOT's cgroup.cpp).
static long cgroup_cpu_limit(void) {
    char line[4096], mount[1024] = "", root[1024] = "", path[1024] = "";
    int v2 = 0;
    FILE* f = fopen("/proc/self/mountinfo", "r");
    if (!f) return 0;
    while (fgets(line, sizeof line, f)) {
        // "id parent major:minor root mountpoint options... - fstype source superoptions"
        char r[1024], m[1024], type[64], super[1024];
        char* dash = strstr(line, " - ");
        if (!dash || sscanf(line, "%*s %*s %*s %1023s %1023s", r, m) != 2 || sscanf(dash + 3, "%63s %*s %1023s", type, super) != 2) continue;
        if (strcmp(type, "cgroup2") == 0 && !mount[0]) { strcpy(mount, m); strcpy(root, r); v2 = 1; }
        else if (strcmp(type, "cgroup") == 0) {
            // v1: the hierarchy whose super options name the cpu controller wins over v2.
            char* save = NULL;
            for (char* opt = strtok_r(super, ",", &save); opt; opt = strtok_r(NULL, ",", &save))
                if (strcmp(opt, "cpu") == 0) { strcpy(mount, m); strcpy(root, r); v2 = 0; break; }
        }
    }
    fclose(f);
    if (!mount[0] || !(f = fopen("/proc/self/cgroup", "r"))) return 0;
    while (fgets(line, sizeof line, f)) {
        // "hierarchy-id:controllers:path"; v2's is "0::path"
        char* c1 = strchr(line, ':');
        char* c2 = c1 ? strchr(c1 + 1, ':') : NULL;
        if (!c2) continue;
        *c2 = 0;
        int match = 0;
        if (v2) match = c1[1] == 0;
        else {
            char* save = NULL;
            for (char* ctl = strtok_r(c1 + 1, ",", &save); ctl; ctl = strtok_r(NULL, ",", &save))
                if (strcmp(ctl, "cpu") == 0) { match = 1; break; }
        }
        if (!match) continue;
        char* p = c2 + 1;
        p[strcspn(p, "\n")] = 0;
        // The cgroup path is relative to the hierarchy's root; the mount shows the part below its own root.
        size_t rl = strlen(root);
        if (strcmp(root, "/") != 0 && strncmp(p, root, rl) == 0) p += rl;
        snprintf(path, sizeof path, "%s%s", mount, p);
        break;
    }
    fclose(f);
    if (!path[0]) return 0;
    char file[1200];
    long long quota = -1, period = 0;
    if (v2) {
        snprintf(file, sizeof file, "%s/cpu.max", path);
        if (!(f = fopen(file, "r"))) return 0;
        char q[32];
        if (fscanf(f, "%31s %lld", q, &period) == 2 && strcmp(q, "max") != 0) quota = atoll(q);
        fclose(f);
    } else {
        snprintf(file, sizeof file, "%s/cpu.cfs_quota_us", path);
        if ((f = fopen(file, "r"))) { if (fscanf(f, "%lld", &quota) != 1) quota = -1; fclose(f); }
        snprintf(file, sizeof file, "%s/cpu.cfs_period_us", path);
        if ((f = fopen(file, "r"))) { if (fscanf(f, "%lld", &period) != 1) period = 0; fclose(f); }
    }
    if (quota <= 0 || period <= 0) return 0;
    if (quota <= period) return 1;
    return (long)((double)quota / period + 0.999999999);
}
#endif

static int32_t s_processor_count;

/// Environment.ProcessorCount as .NET computes it once at startup: DOTNET_PROCESSOR_COUNT if set
/// (1..65535), else the CPUs the process's affinity mask allows, capped by the cgroup CPU quota.
int32_t csrt_processor_count(void) {
    int32_t cached = __atomic_load_n(&s_processor_count, __ATOMIC_RELAXED);
    if (cached > 0) return cached;
#if defined(__wasi__)
    long n = 1;  // one thread: Parallel loops run inline (Environment.ProcessorCount is 1, as in .NET on wasm)
#else
    long n = 0;
    const char* config = getenv("DOTNET_PROCESSOR_COUNT");
    if (config && *config) {
        char* end;
        long v = strtol(config, &end, 10);
        if (*end == 0 && v > 0 && v <= 0xffff) n = v;
    }
    if (n == 0) {
#if defined(_WIN32)
        n = pthread_num_processors_np();
#elif defined(__linux__)
        cpu_set_t set;
        n = sched_getaffinity(0, sizeof set, &set) == 0 ? CPU_COUNT(&set) : sysconf(_SC_NPROCESSORS_ONLN);
        long limit = cgroup_cpu_limit();
        if (limit > 0 && limit < n) n = limit;
#else
        n = sysconf(_SC_NPROCESSORS_ONLN);
#endif
    }
#endif
    if (n <= 0) n = 1;
    __atomic_store_n(&s_processor_count, (int32_t)n, __ATOMIC_RELAXED);
    return (int32_t)n;
}

/// Runs chunks until the range is exhausted. An exception propagates to the caller.
static void run_chunks(Job* job) {
    while (!atomic_load(&job->stop)) {
        uint64_t start = atomic_load(&job->next);
        uint64_t stop;
        do {
            if (start >= job->count) return;
            uint64_t rem = job->count - start;
            stop = start + (rem < job->chunk ? rem : job->chunk);
        } while (!atomic_compare_exchange_weak(&job->next, &start, stop));
        if (job->body_range) {
            job->body_range(job->context, (int64_t)((uint64_t)job->base + start), stop - start);
        } else {
            for (uint64_t off = start; off < stop; off++)
                job->body(job->context, (int64_t)((uint64_t)job->base + off));
        }
    }
}

static void job_leave(Job* job) {
    if (atomic_fetch_sub_explicit(&job->state, 1u, memory_order_acq_rel) == (JOB_WAITING | 1u)) {
        pthread_mutex_lock(&s_job_done_lock);
        pthread_cond_broadcast(&s_job_done_cond);
        pthread_mutex_unlock(&s_job_done_lock);
    }
}

void* csrt_trap_call(void (*fn)(void*), void* arg);

static void run_chunks_trampoline(void* job) { run_chunks(job); }

/// A pool worker's share of a job. An exception is captured (finally blocks have run) and handed
/// to the calling thread, which rethrows it once the loop has drained.
static void run_worker_share(Job* job) {
    void* exception = csrt_trap_call(run_chunks_trampoline, job);
    if (exception) {
        void* expected = NULL;
        atomic_compare_exchange_strong(&job->exception, &expected, exception);
        atomic_store(&job->stop, true);
    }
}

static void* pool_worker(void* arg) {
    csrt_GcThread* gt = arg;
    csrt_gc_thread_attach(gt);
    tl_current = gt->managed;
    bool* dirty = csrt_thread_mark_threadpool();
    csrt_os_thread_name(".NET TP Worker");
    uint64_t seen = 0;
    for (;;) {
        for (int s = 0; s < 64 && atomic_load_explicit(&s_pool_generation, memory_order_acquire) == seen; s++)
            spin_pause();
        pthread_mutex_lock(&s_pool_lock);
        while (atomic_load_explicit(&s_pool_generation, memory_order_relaxed) == seen) pthread_cond_wait(&s_pool_cond, &s_pool_lock);
        seen = atomic_load_explicit(&s_pool_generation, memory_order_relaxed);
        Job* job = s_pool_job;
        if (job) atomic_fetch_add_explicit(&job->state, 1u, memory_order_relaxed);
        pthread_mutex_unlock(&s_pool_lock);
        if (!job) continue;
        run_worker_share(job);
        if (*dirty) csrt_thread_threadpool_reset();
        job_leave(job);
    }
    return NULL;
}

static void ensure_pool(int workers) {
    pthread_mutex_lock(&s_pool_lock);
    while (s_pool_size < workers) {
        pthread_mutex_unlock(&s_pool_lock);
        csrt_Thread* t = thread_alloc();
        t->background = true;
        t->pool = true;  // .NET runs Parallel.For bodies on thread-pool threads: pool_worker marks it one
        atomic_store(&t->state, THREAD_RUNNING);
        pthread_mutex_lock(&s_pool_lock);
        if (s_pool_size >= workers) break;
        csrt_GcThread* gt = csrt_gc_thread_prepare(t);
        pthread_attr_t attr;
        pthread_attr_init(&attr);
        pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
        pthread_attr_setstacksize(&attr, (size_t)8 * 1024 * 1024);
        pthread_t tid;
        int rc = gt ? pthread_create(&tid, &attr, pool_worker, gt) : ENOMEM;
        pthread_attr_destroy(&attr);
        if (rc != 0) { if (gt) csrt_gc_thread_abandon(gt); break; }
        s_pool_size++;
    }
    pthread_mutex_unlock(&s_pool_lock);
}

// ---------------------------------------------------------------------------------------------
// Background managed threads for the task scheduler (runtime/async.c): thread-pool workers and the
// timer thread. They're `background` (never keep the process alive) and registered with the GC.
// ---------------------------------------------------------------------------------------------
#ifndef __wasi__
typedef struct { csrt_GcThread* gt; void (*loop)(void); } LoopStart;

static void* loop_thread_main(void* arg) {
    LoopStart start = *(LoopStart*)arg;
    free(arg);
    csrt_Thread* t = start.gt->managed;
    csrt_gc_thread_attach(start.gt);
    tl_current = t;
    start.loop();
    if (tl_owned_mutexes) __atomic_load_n(&s_mutex_op, __ATOMIC_ACQUIRE)(MUTEX_ABANDON_ALL, NULL);
    atomic_store(&t->state, THREAD_STOPPED);
    tl_current = NULL;
    csrt_tl_flow = NULL;
    csrt_gc_thread_detach();
    return NULL;
}
#endif

bool csrt_start_background_thread(void (*loop)(void)) {
#ifdef __wasi__
    (void)loop;
    return false;
#else
    csrt_Thread* t = thread_alloc();
    t->background = true;
    atomic_store(&t->state, THREAD_RUNNING);
    csrt_GcThread* gt = csrt_gc_thread_prepare(t);
    LoopStart* start = malloc(sizeof *start);
    if (!gt || !start) { if (gt) csrt_gc_thread_abandon(gt); free(start); return false; }
    start->gt = gt;
    start->loop = loop;
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, (size_t)8 * 1024 * 1024);
    pthread_t tid;
    int rc = pthread_create(&tid, &attr, loop_thread_main, start);
    pthread_attr_destroy(&attr);
    if (rc != 0) { csrt_gc_thread_abandon(gt); free(start); return false; }
    return true;
#endif
}

static pthread_mutex_t s_parallel_lock = PTHREAD_MUTEX_INITIALIZER;  // one parallel job at a time

/// Retires a job: no new helpers, wait for running ones. Runs on normal exit AND when an iteration
/// on the calling thread throws (cleanup attribute + -fexceptions), so the stack-allocated job
/// never outlives this frame.
static void job_retire(Job** slot) {
    Job* job = *slot;
    if (!job) return;
    atomic_store(&job->stop, true);
    pthread_mutex_lock(&s_pool_lock);
    s_pool_job = NULL;
    pthread_mutex_unlock(&s_pool_lock);
    job_leave(job);
    for (int s = 0; s < 64 && (atomic_load_explicit(&job->state, memory_order_acquire) & ~JOB_WAITING) > 0; s++)
        spin_pause();
    if ((atomic_load_explicit(&job->state, memory_order_acquire) & ~JOB_WAITING) > 0) {
        pthread_mutex_lock(&s_job_done_lock);
        uint32_t prev = atomic_fetch_or_explicit(&job->state, JOB_WAITING, memory_order_acq_rel);
        if ((prev & ~JOB_WAITING) > 0) {
            while ((atomic_load_explicit(&job->state, memory_order_acquire) & ~JOB_WAITING) > 0)
                pthread_cond_wait(&s_job_done_cond, &s_job_done_lock);
        }
        pthread_mutex_unlock(&s_job_done_lock);
    }
    pthread_mutex_unlock(&s_parallel_lock);
}

static void parallel_for_impl(int64_t from, int64_t to, void (*body)(void*, int64_t), void (*body_range)(void*, int64_t, uint64_t), void* context) {
    if (to <= from) return;
    uint64_t count = (uint64_t)to - (uint64_t)from;
    int procs = csrt_processor_count();
    // Nested parallel loops (or loops on pool threads) just run inline.
    if (procs == 1 || count == 1 || (tl_current && tl_current->pool) || pthread_mutex_trylock(&s_parallel_lock) != 0) {
        if (body_range) {
            body_range(context, from, count);
        } else {
            for (uint64_t off = 0; off < count; off++)
                body(context, (int64_t)((uint64_t)from + off));
        }
        return;
    }
    ensure_pool(procs - 1);
    Job job;
    memset(&job, 0, sizeof job);
    job.body = body;
    job.body_range = body_range;
    job.context = context;
    job.base = from;
    job.count = count;
    // ~8 chunks per participant balances load without hammering the counter.
    job.chunk = count / ((uint64_t)procs * 8);
    if (job.chunk < 1) job.chunk = 1;
    atomic_store(&job.next, 0);
    atomic_store_explicit(&job.state, 1u, memory_order_relaxed);  // the calling thread
    void* exception = NULL;
    {
        __attribute__((cleanup(job_retire))) Job* active = &job;
        pthread_mutex_lock(&s_pool_lock);
        s_pool_job = &job;
        atomic_store_explicit(&s_pool_generation, atomic_load_explicit(&s_pool_generation, memory_order_relaxed) + 1, memory_order_release);
        pthread_cond_broadcast(&s_pool_cond);
        pthread_mutex_unlock(&s_pool_lock);
        run_chunks(&job);
    }
    exception = atomic_load(&job.exception);
    if (exception) csrt_throw_object(exception);
}

/// A body exception reaches the caller as it was thrown; the corelib's ParallelForSupport.Run wraps it in the
/// AggregateException .NET's loops throw (a catch in C# sees it wherever the loop ran: C can't catch).
void csrt_parallel_for(int64_t from, int64_t to, void (*body)(void*, int64_t), void* context) {
    parallel_for_impl(from, to, body, NULL, context);
}

/// Chunk-batched variant: invokes `body_range(context, start, count)` once per claimed chunk so
/// managed thunks hoist delegate target/fn loads outside the per-iteration loop.
void csrt_parallel_for_range(int64_t from, int64_t to, void (*body_range)(void*, int64_t, uint64_t), void* context) {
    parallel_for_impl(from, to, NULL, body_range, context);
}

/// Parallel.Invoke(params Action[]): actions run as iterations of a parallel loop.
static void invoke_action(void* context, int64_t i) { invoke_void(((Delegate**)((csrt_Array*)context)->data)[i], false, NULL); }

void csrt_parallel_invoke(csrt_Array* actions) {
    if (!actions) throw_msg(&mt_argument_null, "Value cannot be null. (Parameter 'actions')");
    for (int64_t i = 0; i < actions->length; i++)
        if (!((Delegate**)actions->data)[i]) throw_msg(&mt_argument, "One of the actions was null.");
    csrt_parallel_for(0, actions->length, invoke_action, actions);
}

// ---------------------------------------------------------------------------------------------
// Console output under threads: .NET's Console.Out is synchronized, so a WriteLine never
// interleaves with another thread's. The compiler brackets each Console call with these.
// ---------------------------------------------------------------------------------------------
#if defined(__wasi__)
void csrt_console_lock(void) {}
void csrt_console_unlock(void) {}
#elif defined(_WIN32)
void csrt_console_lock(void) { if (csrt_gc_is_multithreaded()) _lock_file(stdout); }
void csrt_console_unlock(void) { if (csrt_gc_is_multithreaded()) _unlock_file(stdout); }
#else
void csrt_console_lock(void) { if (csrt_gc_is_multithreaded()) flockfile(stdout); }
void csrt_console_unlock(void) { if (csrt_gc_is_multithreaded()) funlockfile(stdout); }
#endif

// ---------------------------------------------------------------------------------------------
// Static constructors (CodeGen/ModuleCodeGen.StaticInit.cs). Generated code checks `state` with an
// acquire load and only calls in here while it isn't CLASS_DONE. One initializer runs at a time per
// type; other threads wait for it, and the initializing thread itself may re-enter (a cycle between
// static initializers sees default values, as in .NET).
// ---------------------------------------------------------------------------------------------
typedef struct {
    _Atomic int32_t state;
    int32_t pad;
    void* owner;      // pthread_t of the initializing thread
    void* exception;  // the cached TypeInitializationException (a GC root: writable data)
} csrt_ClassInit;

enum { CLASS_UNINITIALIZED, CLASS_RUNNING, CLASS_DONE, CLASS_FAILED };

typedef struct ClassInitWaiter {
    void* thread;
    csrt_ClassInit* waiting_on;
    struct ClassInitWaiter* next;
} ClassInitWaiter;

static pthread_mutex_t s_class_init_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_class_init_done = PTHREAD_COND_INITIALIZER;
static ClassInitWaiter* s_class_init_waiters;

static bool class_init_would_deadlock(void* self, csrt_ClassInit* target) {
    csrt_ClassInit* cur = target;
    for (int hops = 0; cur && hops < 1024; hops++) {
        if (atomic_load_explicit(&cur->state, memory_order_acquire) != CLASS_RUNNING) return false;
        void* owner = cur->owner;
        if (!owner) return false;
        if (owner == self) return true;
        csrt_ClassInit* next = NULL;
        for (ClassInitWaiter* w = s_class_init_waiters; w; w = w->next) {
            if (w->thread == owner) { next = w->waiting_on; break; }
        }
        cur = next;
    }
    return false;
}

/// 0: the caller runs the initializer now; 1: nothing to do (done, this thread is running it, or a
/// cross-thread .cctor cycle was broken as in ECMA-335 / .NET CoreCLR); 2: it failed (rethrow ci->exception).
int32_t csrt_class_init_begin(csrt_ClassInit* ci) {
    void* self = (void*)pthread_self();
    pthread_mutex_lock(&s_class_init_lock);
    for (;;) {
        int32_t state = atomic_load_explicit(&ci->state, memory_order_acquire);
        if (state == CLASS_DONE || (state == CLASS_RUNNING && ci->owner == self)) {
            pthread_mutex_unlock(&s_class_init_lock);
            return 1;
        }
        if (state == CLASS_FAILED) {
            pthread_mutex_unlock(&s_class_init_lock);
            return 2;
        }
        if (state == CLASS_UNINITIALIZED) {
            ci->owner = self;
            atomic_store_explicit(&ci->state, CLASS_RUNNING, memory_order_relaxed);
            pthread_mutex_unlock(&s_class_init_lock);
            return 0;
        }
        if (class_init_would_deadlock(self, ci)) {
            pthread_mutex_unlock(&s_class_init_lock);
            return 1;
        }
        ClassInitWaiter waiter = { self, ci, s_class_init_waiters };
        s_class_init_waiters = &waiter;
        pthread_cond_wait(&s_class_init_done, &s_class_init_lock);  // another thread is initializing
        for (ClassInitWaiter** p = &s_class_init_waiters; *p; p = &(*p)->next) {
            if (*p == &waiter) { *p = waiter.next; break; }
        }
    }
}

void csrt_class_init_end(csrt_ClassInit* ci, void* exception) {
    pthread_mutex_lock(&s_class_init_lock);
    ci->exception = exception;
    ci->owner = NULL;
    atomic_store_explicit(&ci->state, exception ? CLASS_FAILED : CLASS_DONE, memory_order_release);
    pthread_cond_broadcast(&s_class_init_done);
    pthread_mutex_unlock(&s_class_init_lock);
}
