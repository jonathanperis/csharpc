# 14 — Threading & Concurrency

**At a Glance:** Managed `Thread` instances run on OS threads (`src/runtime/threads.c`, `gc.c`, `corelib/Threading/`) with .NET foreground/background lifetime, reentrant `Monitor`/`Lock`, `EventMultiWaiter` wait handles, lock-free thread-local GC caches, and a `Parallel` worker pool.

| Area | Supported Surface & Lowering |
|---|---|
| **`Thread` & lifetime** | `Start`, `Join`/`Join(int)`, `IsAlive`, `Name`, `ManagedThreadId` (main = `1`), `IsBackground`, `CurrentThread`, `Sleep`/`Yield`/`SpinWait`/`MemoryBarrier`, `Interrupt`; exits only after all foreground threads finish; unhandled thread exceptions abort (`134`) |
| **`Monitor` & `Lock`** | Reentrant `Enter`/`TryEnter`/`Exit` (`SynchronizationLockException`), `IsEntered`, `Wait`/`Pulse`/`PulseAll`; .NET 9 `System.Threading.Lock` (`Enter`, `Exit`, `TryEnter`, `EnterScope`, `IsHeldByCurrentThread`) |
| **Wait handles & sync** | `Mutex`, `Semaphore`, `ManualResetEvent[Slim]`, `AutoResetEvent`, `SemaphoreSlim`, `CountdownEvent`, `WaitHandle.WaitOne`/`WaitAny`/`WaitAll`, `ThreadLocal<T>`, `SpinLock`, `Barrier`, `ReaderWriterLockSlim` |
| **Atomics & TLS** | `Interlocked` -> inline LLVM `atomicrmw`/`cmpxchg` (seq_cst); `Volatile`/`volatile` -> acquire/release; `[ThreadStatic]` -> `thread_local` |
| **`Parallel` & `Console`** | `Parallel.For`/`ForEach`/`Invoke` (`ParallelOptions`, `ParallelLoopState`, partitioners, `ForEachAsync`/`ForAsync`, `corelib/Tasks/Parallel*.cs`); `ProcessorCount`/`CurrentManagedThreadId`; atomic `Console.Write`/`WriteLine` |

## GC, synchronization, and parallel loops

- **Thread registry & caches (`src/runtime/gc.c`):** Creator pre-registers `csrt_GcThread` (`Thread` + delegate rooted); child attaches stack (`pthread_getattr_np` / `GetCurrentThreadStackLimits`) and TLS (`dlpi_tls_data` / TLV / TEB) before heap use and detaches on exit. Each thread owns one `_Thread_local AllocCache tl_cache[]` word per size class (lock-free `ctz`/`blsr` fast path; global lock skipped before first thread).
- **Stop-the-world & cache protection (`gc.c`):** Uses `SIGPWR`/`SIGUSR1` + `setjmp` + `sigsuspend` (`SIGXCPU` resume, `SA_RESTART`) on POSIX or `SuspendThread`+`GetThreadContext` on Windows; avoids `malloc`/stdio locks (`mmap` mark stack, in-place heapsort, deferred large frees) and keeps all slots in every active `tl_cache` word alive ("cache protection").
- **Monitors & `System.Threading.Lock` (`src/runtime/threads.c`):** `Monitor` hashes non-moving object pointers into 256 buckets with per-waiter wake flags against spurious wakeups (`Thread.Interrupt` throws `ThreadInterruptedException` after reacquire). `System.Threading.Lock` keeps `{ ownerId, recursion, waiters }` inline (uncontended `Enter` = 1 CAS; `Exit` = store + waiter check; contended waits park on the `Lock` monitor entry).
- **Multi-handle waits (`EventMultiWaiter`):** `WaitHandle.WaitAny`/`WaitAll` (`corelib/Threading/WaitHandles.cs`, `src/runtime/threads.c`) register stack `EventMultiNode` links on each distinct `EventSync.multi_waiters` list and sleep on a single condvar; `event_sync_signal` wakes the waiter directly (strict lock order `sync->mutex -> waiter->mutex`, no 1 ms polling loop; WASI/fallback uses slice loop; `WaitAll` rolls back consumed auto-events/semaphores/mutexes atomically).
- **`Mutex` & `Semaphore` (`corelib/Threading/MutexHandles.cs`):** Built on `csrt_Event` (`EVENT_MUTEX`/`EVENT_SEMAPHORE`) with `tl_owned` abandonment (`AbandonedMutexException`), `Local\`/`Global\` process-local named scopes (`PlatformNotSupportedException` in multi-handle waits), and `csrt_Event.refs` / `SafeWaitHandle` refcounting (`RegisterWaitForSingleObject`). Cross-process named mutexes (`flock` in `$TMPDIR`), Windows named mutexes, Unix `Mutex.SafeWaitHandle`, `GetAccessControl`, and named `Semaphore`/`OpenExisting` fail explicitly.
- **`Parallel` (`eh.c`):** `Parallel.For` pushes a stack job for `ProcessorCount - 1` workers claiming chunks atomically (nested/pool loops run inline); worker exceptions unwind via `csrt_trap_call` and rethrow on the caller.

## Deviations and gaps

- `Parallel.For`/`ForEach` plain loops rethrow the first exception (`Options`/`LoopState`/enumerable overloads wrap `AggregateException`); 1-by-1 index claiming can differ on `Break`. `Task.Run` uses the async pool ([10-async.md](10-async.md)); concurrent collections come from IL ([12-corelib.md](12-corelib.md)).
- Unsupported: `Thread.Join(TimeSpan)`, `Thread.Abort`, named `EventWaitHandle`, and `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` (`CSLLVM0002`). `#nullable enable` directives around `lock (System.Threading.Lock)` in lambdas error (Roslyn CFG drops the op; driver lowers with nullable off while `-W` keeps warnings). Parallel GC marking (`-DCSRT_GC_PARALLEL_MARK`), `--gc-nursery` ([ADR 0004](adr/0004-memory-management.md)), and `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md)) are opt-in.
