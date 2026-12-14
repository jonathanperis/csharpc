# 14 — Threading

csharpc programs can run on real OS threads with .NET semantics. This page describes how the
garbage collector, the runtime and the compiler cooperate, what is supported, and what still
isn't.

## What works

| Area | Supported |
|---|---|
| `System.Threading.Thread` | `new Thread(ThreadStart / ParameterizedThreadStart / lambda)`, `Start()`, `Start(obj)`, `Join()`, `Join(int)`, `IsAlive`, `Name`, `ManagedThreadId` (main thread = 1), `IsBackground`, `Thread.CurrentThread`, `Thread.Sleep(int)`, `Thread.Yield()`, `Thread.SpinWait`, `Thread.MemoryBarrier()` |
| Process lifetime | like .NET, the process outlives `Main` until every *foreground* thread has finished; background threads are abandoned |
| Unhandled exceptions | an exception escaping a thread's delegate is reported ("Unhandled exception. …") and aborts the process (exit 134), as in .NET |
| `lock` / `Monitor` | real reentrant monitors: `Enter`, `Enter(o, ref taken)`, `TryEnter` (+timeout / `ref taken`), `Exit` (`SynchronizationLockException` when not owned), `IsEntered`, `Wait` (+timeout), `Pulse`, `PulseAll` |
| `System.Threading.Lock` (.NET 9) | `lock (l)`, `Enter`, `Exit`, `TryEnter`, `EnterScope`, `IsHeldByCurrentThread` |
| Wait handles | `Mutex` and `Semaphore` (see "Mutex and Semaphore" below), `ManualResetEventSlim`, `ManualResetEvent`, `AutoResetEvent` (`Set`/`Reset`/`Wait`/`WaitOne`/`IsSet`), `SemaphoreSlim` (`Wait`/`Release`/`CurrentCount`), `CountdownEvent` (`Signal`/`AddCount`/`Wait`/`IsSet`/`CurrentCount`) |
| `Interlocked` | `Increment`, `Decrement`, `Add`, `Exchange`, `CompareExchange` (int, long, float, double, references, generic `T`), `And`, `Or`, `Read`, `MemoryBarrier` — inline LLVM `atomicrmw`/`cmpxchg`, sequentially consistent |
| `Volatile` / `volatile` | `Volatile.Read`/`Write` and `volatile` fields lower to acquire loads / release stores |
| `[ThreadStatic]` | static fields become LLVM `thread_local` globals (one copy per thread, default-initialized on new threads) |
| `Parallel` | `Parallel.For`/`ForEach`/`Invoke` in every overload: plain loops on the runtime's worker pool, loops with `ParallelOptions`, `ParallelLoopState` (`Stop`, `Break`), thread-local state, partitioners and `ForEachAsync`/`ForAsync` in the corelib (`corelib/Tasks/Parallel*.cs`) |
| Other synchronization | `ThreadLocal<T>`, `SpinLock`, `Barrier`, `ReaderWriterLockSlim`, `CountdownEvent`, `SemaphoreSlim`, `Thread.Interrupt` |
| `Environment` | `ProcessorCount`, `CurrentManagedThreadId` |
| Console | each `Console.Write`/`WriteLine` is atomic with respect to other threads (as `Console.Out` is synchronized in .NET) |

## Garbage collection with threads (src/runtime/gc.c)

The collector stays conservative, non-moving, mark-sweep; threads add four things:

1. **Registration.** Every managed thread has a registry entry (`csrt_GcThread`): stack bounds,
   the address of its thread-local allocation caches, its static TLS block and a root for its
   `Thread` object. The creator *prepares* the entry (so the `Thread` object and its delegate stay
   rooted while the OS thread starts); the new thread *attaches* (records its stack via
   `pthread_getattr_np` and its TLS block via `dl_iterate_phdr`'s `dlpi_tls_data`) before it
   touches the managed heap, and *detaches* before it exits, handing unused cached slots back.
2. **Thread-local allocation.** Each thread owns one claimed bitmap word per size class
   (`_Thread_local AllocCache tl_cache[]`, `local-exec` TLS model). The inlined fast path is the
   same ctz/blsr sequence as before plus a `%fs`-relative base — no atomics, no lock. Claiming a new
   word, large objects and collections take one global lock, which is skipped entirely until the
   program creates its first thread.
3. **Stop the world.** The collecting thread sends `SIGPWR` on Linux (`SIGUSR1` on macOS/Darwin) to every running thread. The signal
   handler spills the callee-saved registers (`setjmp` + `__builtin_unwind_init`; the kernel's
   signal frame above it holds the rest), records its stack pointer, acks on a semaphore and waits
   in `sigsuspend` until `SIGXCPU` resumes it. Handlers use `SA_RESTART`; `Thread.Sleep` resumes
   with the remaining time after an interruption. Threads blocked in locks, joins or I/O are
   stopped the same way.
4. **No allocation while stopped.** A stopped thread may hold the malloc, stdio or loader lock, so
   the collector never calls them with the world stopped: the mark stack grows with `mmap`, large
   objects are sorted in place (heapsort), root segments are cached at startup, and large blocks
   freed by the sweep are released only after the world restarts.

Roots are the writable segments of the executable, every thread's stack (from its recorded stack
pointer, or the collector's own frame) and every thread's TLS block (which covers `[ThreadStatic]`
fields, the in-flight exception of each thread and the current `Thread` object).

A stopped thread may be in the middle of the non-atomic allocation fast path, holding a fresh slot
only in a register. So after marking, every slot of each thread's currently cached word is kept
allocated for this cycle ("cache protection"); dead objects there are reclaimed by a later
collection. Thread caches are never reset by the collector.

## Monitors (src/runtime/threads.c)

Objects never move, so monitors live in a hash table of 256 buckets keyed by object address. Every
field of an entry (owner, recursion count, the number of threads with an interest in it, the
condition variables and the `Wait` queue) is guarded by its bucket's mutex, which is also the mutex
the condition variables wait with: an uncontended `Enter`/`Exit` pair is one short critical section
each. An entry lives while some thread owns, enters or waits for it, then goes to its bucket's spare
list (zeroed mutexes and condition variables are initialized ones on glibc, Windows and WASI; macOS
initializes them). `Wait` queues its thread in arrival order; `Pulse` releases the first waiter and
`PulseAll` every waiter, each re-checking its own flag so a signal a timed-out wait swallows, or a
spurious one, neither loses nor invents a pulse. `Thread.Interrupt` ends that wait (and `Sleep` and
wait-handle waits) with `ThreadInterruptedException`, after `Wait` has reacquired the lock.

`System.Threading.Lock` keeps its state in the object, as .NET's does: the owner's lock id (a small
per-thread number, 0 = free), the recursion count and the number of parked waiters. An uncontended
`Enter` is one compare-and-swap, `Exit` one store plus a load of the waiter count; a contended `Enter`
spins briefly, then parks on the `Lock`'s monitor-table entry (its `lock_released` condition). Kestrel
and System.IO.Pipelines take a `Lock` a dozen times per request. `Monitor` on a `Lock` instance is a
separate lock, as in .NET. A `Lock.Scope` value is represented by the `Lock` pointer itself.

## Mutex and Semaphore

`System.Threading.Mutex` and `Semaphore` are two more kinds of the runtime's one wait-handle object (`csrt_Event`,
`EVENT_MUTEX` / `EVENT_SEMAPHORE`), so they are real `WaitHandle`s: `WaitOne`, `WaitAny` and `WaitAll` compose them with
events and each other (`corelib/Threading/WaitHandles.cs`), `ReleaseMutex` and `Release` are `csrt_event_set`, and
`Dispose`/`Close` (also through `IDisposable`) are real: later use throws `ObjectDisposedException`. The argument
checks, name handling and scopes are C# (`corelib/Threading/MutexHandles.cs`); the type tests `is Mutex` /
`is Semaphore` are method-table tests.

* **Ownership.** A mutex is owned by the thread that acquired it, identified by the address of a thread-local byte (pool
  threads and the main thread have no `Thread` object until asked). Re-acquiring counts; `ReleaseMutex` by another thread, or
  once too often, is `ApplicationException` ("Object synchronization method was called from an unsynchronized block of code.");
  for a named mutex .NET's Unix implementation throws `InvalidOperationException` ("Cannot release a lock that is not owned by
  the current thread."), and so do we.
* **Abandonment.** Each thread keeps the list of the mutexes it owns; when a managed thread's delegate returns they are
  marked abandoned and their waiters woken (`mutex_abandon_all`, called through `s_mutex_op` so that programs without a mutex
  don't link it). The next wait acquires the mutex and throws `AbandonedMutexException` (`MutexIndex` -1 and `Mutex` null
  for `WaitOne`/`WaitAll`, the index and handle for `WaitAny`; `WaitAll` acquires every handle first).
* **Named mutexes.** Handles with one name and scope in the process are one mutex: the registry holds one state per
  (scope, name) and each `new Mutex(..., name)`/`OpenExisting` is a thin handle onto it, so ownership, recursion and
  abandonment are shared and the name is dropped when its last handle is disposed. The scope follows .NET 11: `Local\x` is
  `x`, `Global\x` is another mutex, and the `NamedWaitHandleOptions` overloads select (CurrentUserOnly, CurrentSessionOnly)
  and reject a prefix that contradicts `CurrentSessionOnly`; `initiallyOwned` counts only for the call that creates the
  mutex. As on Unix in .NET, a named mutex may be waited on alone but not together with other handles
  (`PlatformNotSupportedException`).
* **Semaphore.** Unnamed only: `new Semaphore(initial, max)`, `Release()`/`Release(n)` (the previous count;
  `SemaphoreFullException` above the maximum), the same checks and messages as .NET. Named semaphores and
  `OpenExisting`/`TryOpenExisting` are `PlatformNotSupportedException` ("The named version of this synchronization primitive
  is not supported on this platform."), which is what .NET throws on Linux and macOS.
* **Disposing a handle in use** (#570). As .NET's `SafeWaitHandle`, a handle counts references: a blocked wait
  (`WaitOne`/`WaitAny`/`WaitAll`) and a `ThreadPool.RegisterWaitForSingleObject` registration each hold one, and a disposed handle
  closes (later use throws `ObjectDisposedException`) only once the last is given back; registering on a closed one throws in the
  caller. The count is `csrt_Event.refs`, or that of the handle's `SafeWaitHandle` object once the program asked for it. Registered
  waits on mutexes share one thread, which acquires and owns them, as .NET's wait thread does.
  On Windows registrations behave as NativeAOT's, which are the Windows thread pool's: one keeps its reference until `Unregister` (or its
  finalizer), `Unregister` finishes on a pool thread and doesn't reference the object it signals (a closed one ends the process, a
  mutex or semaphore is ignored), and an invalid handle just times out. Registering a mutex, which ends the process there, is an
  explicit `NotSupportedException`.
* **Not implemented (explicit diagnostics).** A mutex shared *between processes*: .NET shares it through lock files in
  shared memory; csharpc keeps a per-name `flock`ed file under `$TMPDIR/.csharpc-sync-<uid>` only to notice that another
  process holds the name and then stops with `NotSupportedException` instead of silently not excluding it (a real .NET
  process using the same name is not noticed). Named mutexes on Windows (`NotSupportedException`), `SafeWaitHandle` of a
  mutex on Unix, and `Mutex.GetAccessControl`.

## Parallel loops

`Parallel.For` builds a job on the calling thread's stack (`{ body thunk, context, range,
counter }`) and publishes it to a pool of `ProcessorCount - 1` background workers created on first
use. The calling thread and the workers claim chunks (about 8 per participant) with an atomic
counter. The compiler emits a small thunk per call site that loads the delegate (and, for
`ForEach`, the array element) from the context and invokes it — including multicast delegates.
Nested parallel loops, and loops started on pool threads, run inline.

Exceptions: an iteration that throws on the calling thread propagates out of `Parallel.For` (a
C `cleanup` handler retires the job first, so workers never see a dead frame). An exception on a
pool worker is captured with an *exception trap* (src/runtime/eh.c: if no C# handler catches it on
that thread, its finally blocks run and control returns to `csrt_trap_call`) and rethrown on the
calling thread after the loop drains.

## Deviations from .NET and known gaps

- The plain `Parallel.For`/`ForEach` loops on the runtime's pool rethrow the first exception from the calling
  thread; the overloads with a loop state, options or an enumerable surface every exception in one
  `AggregateException`, as .NET does. With a loop state, workers claim indices one by one rather than in .NET's
  growing ranges, so which iterations a `Break` lets through above its index can differ.
- `Task.Run` and `await` continuations run on the task scheduler's own pool (src/runtime/async.c,
  see [10-async.md](10-async.md)). Those workers are started through `csrt_start_background_thread`
  and are separate from the `Parallel.*` workers here, so `Parallel.For` inside `Task.Run` still
  fans out.
- `Thread.Join(TimeSpan)` and `Thread.Abort` (obsolete) are not supported (`Thread.Sleep(TimeSpan)`
  and `Thread.Priority` get/set are implemented; the current culture is per thread and flows like in .NET,
  see [19 — Globalization](19-globalization.md)). Named `EventWaitHandle`s are not implemented, and `Mutex`
  shared between processes and named `Mutex` on Windows are explicit diagnostics (see "Mutex and Semaphore"
  above). The concurrent collections come from the framework's IL ([12-corelib.md](12-corelib.md)).
- Monitor `Wait` may wake spuriously (pthread condition variables); idiomatic `while` loops are
  unaffected.
- With nullable analysis enabled, Roslyn's CFG drops `lock (System.Threading.Lock)` inside lambdas
  to an Invalid operation. The driver lowers with the nullable context disabled (warnings still use
  the real settings with `-W`); a `#nullable enable` directive around such a `lock` is reported as a
  compile error instead of silently losing the lock.
- By default the collector is stop-the-world and single-threaded while marking. An ownership-based
  parallel marker was slower than one thread on a 4-core machine (the serial scan is already about
  1.5–2 GB/s, and handing each object to its owner cost more than scanning it) and is compiled in
  only with `-DCSRT_GC_PARALLEL_MARK`. Both an opt-in non-moving nursery (`--gc-nursery`,
  [ADR 0004](adr/0004-memory-management.md)) and an opt-in mostly-concurrent marker (`--gc-concurrent`,
  [ADR 0020](adr/0020-concurrent-marking.md)) are implemented and kept off by default.
