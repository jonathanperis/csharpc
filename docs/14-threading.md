# 14 — Threading & Concurrency

**At a Glance:** csharpc runs managed `Thread` instances on native OS threads with .NET foreground/background lifetime rules, reentrant monitors, lock-free thread-local GC allocation, and a dedicated worker pool for `Parallel.*`.

| Component | Purpose | Key Files |
|---|---|---|
| **Threads, Monitors, WaitHandles** | OS thread lifecycle, `Monitor` table, `System.Threading.Lock`, `csrt_Event` + `EventMultiWaiter` | [`src/runtime/threads.c`](../src/runtime/threads.c), `corelib/Threading/` |
| **Multithreaded GC** | Per-thread `tl_cache`, STW signals / `SuspendThread`, cache protection | [`src/runtime/gc.c`](../src/runtime/gc.c) |
| **Parallel & Async Pools** | `Parallel.*` work pool + `csrt_trap_call`; `Task` thread pool | `corelib/Tasks/Parallel*.cs`, `src/runtime/eh.c`, `async.c` |

## Supported surface

| Area | Supported APIs & Semantics |
|---|---|
| **`Thread` & lifetime** | `new Thread(...)`, `Start`, `Join`/`Join(int)`, `IsAlive`, `Name`, `ManagedThreadId` (main = `1`), `IsBackground`, `CurrentThread`, `Sleep`, `Yield`, `SpinWait`, `MemoryBarrier`, `Interrupt`; process exits only after all foreground threads finish; unhandled delegate exceptions abort (exit `134`) |
| **`Monitor` & `Lock`** | Reentrant `Enter`/`TryEnter`/`Exit` (`SynchronizationLockException`), `IsEntered`, `Wait`/`Pulse`/`PulseAll`; .NET 9 `System.Threading.Lock` (`Enter`, `Exit`, `TryEnter`, `EnterScope`, `IsHeldByCurrentThread`) |
| **Wait handles & sync** | `Mutex`, `Semaphore`, `ManualResetEvent[Slim]`, `AutoResetEvent`, `SemaphoreSlim`, `CountdownEvent`, `WaitHandle.WaitOne`/`WaitAny`/`WaitAll`, `ThreadLocal<T>`, `SpinLock`, `Barrier`, `ReaderWriterLockSlim` |
| **Atomics & TLS** | `Interlocked` (`Increment`/`Decrement`/`Add`/`Exchange`/`CompareExchange`/`And`/`Or`/`Read`/`MemoryBarrier`) -> inline LLVM `atomicrmw`/`cmpxchg`; `Volatile` / `volatile` -> acquire/release; `[ThreadStatic]` -> `thread_local` |
| **`Parallel` & `Console`** | `Parallel.For`/`ForEach`/`Invoke` (`ParallelOptions`, `ParallelLoopState`, partitioners, `ForEachAsync`/`ForAsync`); `Environment.ProcessorCount` / `CurrentManagedThreadId`; synchronized `Console.Write`/`WriteLine` |

## Garbage collection with threads (`src/runtime/gc.c`)

- **Thread registry (`csrt_GcThread`):** Creator pre-registers the entry so the `Thread` and delegate stay rooted during OS thread startup; the child attaches its stack (`pthread_getattr_np` / `GetCurrentThreadStackLimits`) and TLS block (`dlpi_tls_data` / TLV / TEB) before touching the heap, and detaches on exit.
- **Thread-local allocation:** Each thread holds one claimed bitmap word per size class (`_Thread_local AllocCache tl_cache[]`, `local-exec` TLS). The fast path is lock-free (`ctz`/`blsr` + TLS offset); refilling words, large objects, and GC take a single global lock (skipped before the first thread spawns).
- **Stop-the-world (STW):** On Linux/macOS, GC signals threads (`SIGPWR`/`SIGUSR1`), handlers spill registers (`setjmp` + `__builtin_unwind_init`), ack on a semaphore, and park in `sigsuspend` until `SIGXCPU` (`SA_RESTART` preserves sleep remaining time). On Windows, GC calls `SuspendThread` + `GetThreadContext`. While stopped, GC never touches `malloc`/stdio/loader locks (`mmap` mark stack, in-place heapsort, deferred large frees).
- **Cache protection:** Because a stopped thread may hold a freshly claimed slot only in a register, GC keeps every slot in every thread's currently cached word alive for that cycle.

## Monitors and wait handles (`src/runtime/threads.c`)

- **Monitors & `System.Threading.Lock`:** Because objects never move, `Monitor` hashes object pointers into a 256-bucket table (spare entries pooled per bucket; ordered `Wait` queue with per-waiter wake flags against spurious wakeups; `Thread.Interrupt` throws `ThreadInterruptedException` after lock reacquisition). `System.Threading.Lock` stores `{ ownerId, recursion, waiters }` inline: uncontended `Enter` is one CAS, `Exit` one store + waiter check, and contended waiters park on the `Lock`'s monitor entry.
- **Multi-handle waits (`WaitHandle.WaitAny` / `WaitAll`):** `corelib/Threading/WaitHandles.cs` and `src/runtime/threads.c` implement blocking multi-object waits via **`EventMultiWaiter`**: the caller registers stack-allocated `EventMultiNode` links on each distinct `EventSync.multi_waiters` list and blocks on a single condition variable. Any handle signaled via `event_sync_signal` wakes the waiter directly (strict lock order `sync->mutex -> waiter->mutex`) with no polling loop. On `WaitAll`, consumed auto-reset events, semaphores, and mutexes are rolled back atomically on failure; WASI / non-threaded fallback paths keep the slice loop.
- **Mutex & Semaphore:** `Mutex` (`EVENT_MUTEX`) and `Semaphore` (`EVENT_SEMAPHORE`) share `csrt_Event` (`corelib/Threading/MutexHandles.cs`). Threads track owned mutexes (`tl_owned`) to detect abandonment (`AbandonedMutexException`) and enforce ownership (`ApplicationException` unnamed, `InvalidOperationException` named). Named mutexes support process-local `Local\`/`Global\` scopes (`NamedWaitHandleOptions`) and throw `PlatformNotSupportedException` in multi-handle waits (as on .NET Unix). Handle disposal uses `csrt_Event.refs` / `SafeWaitHandle` refcounting so active waits and `ThreadPool.RegisterWaitForSingleObject` keep handles alive until release.
- **Explicit threading diagnostics:** Cross-process named mutexes (probed via `flock` in `$TMPDIR/.csharpc-sync-<uid>`), Windows named mutexes, Unix `Mutex.SafeWaitHandle`, `Mutex.GetAccessControl`, and named `Semaphore`/`OpenExisting` (`PlatformNotSupportedException`, matching Unix .NET) fail explicitly.

## Parallel loops

`Parallel.For` pushes `{ body thunk, context, range, counter }` onto the caller's stack and wakes a pool of `ProcessorCount - 1` background workers; participants claim chunks atomically (nested loops and pool-thread calls run inline). Exceptions on the calling thread clean up the job first; worker exceptions unwind through `csrt_trap_call` (`src/runtime/eh.c`) and rethrow on the caller after the loop drains.

## Deviations and gaps

- **Loop state & exceptions:** Plain `Parallel.For`/`ForEach` rethrow the first worker exception on the caller, while `ParallelOptions` / `ParallelLoopState` / enumerable overloads aggregate all exceptions into `AggregateException`; workers claim indices 1-by-1 rather than growing ranges, so iterations past `Break` may differ. `Task.Run` uses a separate scheduler pool ([10-async.md](10-async.md)), so `Parallel.For` inside `Task.Run` still fans out.
- **Unsupported APIs:** `Thread.Join(TimeSpan)`, `Thread.Abort`, named `EventWaitHandle`, and `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` (`CSLLVM0002`). Concurrent collections come from Framework IL ([12-corelib.md](12-corelib.md)).
- **`lock (System.Threading.Lock)` in lambdas:** Under `#nullable enable`, Roslyn's CFG drops `lock (l)` inside lambdas to `Invalid`; csharpc disables nullable during lowering (warnings still use `-W`) and flags `#nullable enable` directives around such locks as compile errors.
- **Parallel GC marking:** Disabled by default because serial scanning (~1.5–2 GB/s) beat ownership-based parallel marking on 4 cores; opt in via `-DCSRT_GC_PARALLEL_MARK`, `--gc-nursery` ([ADR 0004](adr/0004-memory-management.md)), or `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md)).
