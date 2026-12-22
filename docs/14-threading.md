# Threading & Concurrency

**At a Glance:** Managed `Thread` instances map to OS threads (`src/runtime/threads.c`, `gc.c`, `corelib/Threading/`) with .NET foreground/background lifetime, reentrant `Monitor`/`Lock`, `EventMultiWaiter`, lock-free GC caches, and a `Parallel` worker pool.

| Area | Surface & Lowering |
|---|---|
| **`Thread` & lifetime** | `Start`, `Join`/`Join(int)`, `IsAlive`, `Name`, `ManagedThreadId` (main = `1`), `IsBackground`, `CurrentThread`, `Sleep`/`Yield`/`SpinWait`/`MemoryBarrier`, `Interrupt`; waits for foreground threads; unhandled exceptions abort (`134`) |
| **`Monitor` & `Lock`** | Reentrant `Enter`/`TryEnter`/`Exit` (`SynchronizationLockException`), `IsEntered`, `Wait`/`Pulse`/`PulseAll`; `System.Threading.Lock` (`Enter`, `Exit`, `TryEnter`, `EnterScope`, `IsHeldByCurrentThread`) |
| **Wait handles & sync** | `Mutex`, `Semaphore`, `ManualResetEvent[Slim]`, `AutoResetEvent`, `SemaphoreSlim`, `CountdownEvent`, `WaitHandle.WaitOne`/`WaitAny`/`WaitAll`, `ThreadLocal<T>`, `SpinLock`, `Barrier`, `ReaderWriterLockSlim` |
| **Atomics & TLS** | `Interlocked` -> LLVM `atomicrmw`/`cmpxchg` (`seq_cst`); `Volatile`/`volatile` -> acquire/release; `[ThreadStatic]` -> `thread_local` |
| **`Parallel` & `Console`** | `Parallel.For`/`ForEach`/`Invoke` (`ParallelOptions`, `ParallelLoopState`, partitioners, `ForEachAsync`/`ForAsync`, `corelib/Tasks/Parallel*.cs`); `ProcessorCount`/`CurrentManagedThreadId`; atomic `Console.Write`/`WriteLine` |

## GC, synchronization, and parallel loops

- **Thread registry (`gc.c`):** Creator pre-registers `csrt_GcThread`; child attaches stack (`pthread_getattr_np`/`GetCurrentThreadStackLimits`) and TLS (`dlpi_tls_data`/TLV/TEB), detaching on exit. Per-thread `tl_cache[]` bitmaps allocate lock-free (`ctz`/`blsr`).
- **Stop-the-world (`gc.c`):** `SIGPWR`/`SIGUSR1` + `setjmp`/`sigsuspend` (`SIGXCPU` resume, `SA_RESTART`) on POSIX; `SuspendThread`+`GetThreadContext` on Windows. Lock-free mark stack (`mmap`), heapsort, deferred frees, active `tl_cache` pinning.
- **`Monitor` & `Lock` (`threads.c`):** `Monitor` hashes object pointers into 256 buckets with per-waiter wake flags (`Interrupt` throws `ThreadInterruptedException` on reacquire). `System.Threading.Lock` holds `{ ownerId, recursion, waiters }` inline (uncontended `Enter` = 1 CAS; contended waits park on its monitor entry).
- **Multi-handle waits (`EventMultiWaiter`):** `WaitAny`/`WaitAll` (`corelib/Threading/WaitHandles.cs`, `threads.c`) register stack `EventMultiNode` links on each `EventSync.multi_waiters` list under strict lock order `sync->mutex -> waiter->mutex` and sleep on one condvar (`WaitAll` rolls back consumed handles atomically; WASI uses slice loop).
- **`Mutex` & `Semaphore` (`corelib/Threading/MutexHandles.cs`):** Backed by `csrt_Event` (`EVENT_MUTEX`/`EVENT_SEMAPHORE`) with `tl_owned` abandonment (`AbandonedMutexException`), process-local `Local\`/`Global\` scopes (`PlatformNotSupportedException` in multi-waits), and `csrt_Event.refs` / `SafeWaitHandle` refcounting. Cross-process/Windows named mutexes, Unix `Mutex.SafeWaitHandle`, `GetAccessControl`, and named `Semaphore`/`OpenExisting` fail explicitly.
- **`Parallel` (`eh.c`):** Stack job shared across `ProcessorCount - 1` workers claiming chunks atomically (nested/pool loops run inline); worker exceptions unwind via `csrt_trap_call` and rethrow on the caller.

## Deviations and gaps

- Plain `Parallel.For`/`ForEach` rethrow the first exception (`Options`/`LoopState`/enumerable overloads wrap `AggregateException`); 1-by-1 chunking can differ on `Break`. `Task.Run` shares the async pool ([10-async.md](10-async.md)); concurrent collections run from IL ([12-corelib.md](12-corelib.md)).
- Unsupported: `Thread.Join(TimeSpan)`, `Thread.Abort`, named `EventWaitHandle`, and `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` (`CSLLVM0002`). `#nullable enable` around `lock (System.Threading.Lock)` in lambdas hits a Roslyn CFG bug (driver lowers with nullable off while `-W` keeps warnings). Parallel GC marking (`-DCSRT_GC_PARALLEL_MARK`), `--gc-nursery` ([ADR 0004](adr/0004-memory-management.md)), and `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md)) are opt-in.
