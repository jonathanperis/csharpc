# Threading & Concurrency

Managed `Thread` objects map directly to OS threads across `src/runtime/threads.c`, `src/runtime/gc.c`, and `corelib/Threading/`. The runtime implements .NET foreground/background lifetime rules, reentrant `Monitor` and `System.Threading.Lock`, multi-handle waits (`EventMultiWaiter`), lock-free GC allocation caches, and a `Parallel` worker pool.

| Area | Surface & Lowering |
|---|---|
| **`Thread` & lifetime** | `Start`, `Join`, `Join(int)`, `Join(TimeSpan)` (skipped on WASI), `IsAlive`, `Name`, `ManagedThreadId` (main = `1`), `IsBackground`, `CurrentThread`, `Sleep`, `Yield`, `SpinWait`, `MemoryBarrier`, and `Interrupt`. Process exit waits for foreground threads; unhandled exceptions abort with code `134`. |
| **`Monitor` & `Lock`** | Reentrant `Enter`, `TryEnter`, and `Exit` (`SynchronizationLockException` on mismatch), `IsEntered`, `Wait` (including `Wait(TimeSpan)`), `Pulse`, and `PulseAll`. `System.Threading.Lock` supports `Enter`, `Exit`, `TryEnter`, `EnterScope`, and `IsHeldByCurrentThread`. |
| **Wait handles & sync** | `Mutex`, `Semaphore`, `ManualResetEvent`, `ManualResetEventSlim`, `AutoResetEvent`, `SemaphoreSlim`, `CountdownEvent`, `WaitHandle.WaitOne`, `WaitAny`, `WaitAll`, `ThreadLocal<T>`, `SpinLock`, `Barrier`, and `ReaderWriterLockSlim`. |
| **Atomics & TLS** | `Interlocked` emits LLVM `atomicrmw`/`cmpxchg` (`seq_cst`). `Volatile` and `volatile` emit acquire/release ops. `[ThreadStatic]` lowers to `thread_local`. |
| **`Parallel` & `Console`** | `Parallel.For`, `ForEach`, `Invoke`, `ForEachAsync`, and `ForAsync` (`ParallelOptions`, `ParallelLoopState`, partitioners; `corelib/Tasks/Parallel*.cs`). Also `ProcessorCount`, `CurrentManagedThreadId`, and atomic `Console.Write`/`WriteLine`. |

## GC, synchronization, and parallel loops

### Thread registry and allocation caches (`gc.c`)

When a thread is created, its parent pre-registers a `csrt_GcThread` entry. The child records its stack bounds (`pthread_getattr_np` on POSIX, `GetCurrentThreadStackLimits` on Windows) and TLS range (`dlpi_tls_data`, TLV, or TEB), then detaches on exit. Each thread allocates small objects lock-free out of its own `tl_cache[]` bitmaps using `ctz` and `blsr`.

### Stop-the-world coordination (`gc.c`)

On POSIX, stop-the-world pauses send `SIGPWR` (Linux/Android) or `SIGUSR1` (macOS). Paused threads capture registers with `setjmp`, wait in `sigsuspend` with `SA_RESTART`, and resume on `SIGXCPU`. On Windows, the collector calls `SuspendThread` and `GetThreadContext`. Marking uses a lock-free `mmap`-backed mark stack, heapsort, deferred frees, and active `tl_cache` pinning.

### `Monitor` and `System.Threading.Lock` (`threads.c`)

`Monitor` hashes object pointers into 256 buckets with per-waiter wake flags. Calling `Interrupt` raises `ThreadInterruptedException` when the waiter reacquires the lock.

`System.Threading.Lock` stores `{ ownerId, recursion, waiters }` inline. An uncontended `Enter` takes a single CAS; contended callers park on its monitor entry.

### Multi-handle waits (`EventMultiWaiter`)

`WaitHandle.WaitAny` and `WaitAll` (`corelib/Threading/WaitHandles.cs`, `threads.c`) push stack-allocated `EventMultiNode` records onto each `EventSync.multi_waiters` list under the strict lock order `sync->mutex -> waiter->mutex`, then sleep on a single condition variable. `WaitAll` rolls back consumed handles atomically if any handle is not ready. WASI falls back to a slice polling loop.

### `Mutex` and `Semaphore` (`corelib/Threading/MutexHandles.cs`)

`Mutex` and `Semaphore` wrap `csrt_Event` (`EVENT_MUTEX` and `EVENT_SEMAPHORE`) with `csrt_Event.refs` and `SafeWaitHandle` reference counting. Ownership is tracked in `tl_owned` so abandoned mutexes throw `AbandonedMutexException`.

`Local\` and `Global\` names are process-local scopes on Linux, macOS, and Windows (throwing `PlatformNotSupportedException` in multi-handle waits on Unix; allowed on Windows). Cross-process named mutexes, Unix `Mutex.SafeWaitHandle`, `GetAccessControl`, and named `Semaphore`/`OpenExisting` fail explicitly.

### `Parallel` (`eh.c`)

`Parallel` shares a stack-allocated job record across `ProcessorCount - 1` workers that claim loop chunks atomically. Nested loops and loops started on pool threads execute inline. Exceptions thrown on worker threads unwind through `csrt_trap_call` and rethrow on the caller.

## Deviations and gaps

- Plain `Parallel.For` and `ForEach` rethrow the first exception encountered. Overloads taking `ParallelOptions`, `ParallelLoopState`, or enumerables wrap exceptions in `AggregateException`. One-by-one chunking can also observe slightly different `Break` behavior.
- `Task.Run` shares the async thread pool ([async.md](async.md)). Concurrent collections run from Framework IL ([corelib.md](corelib.md)).
- Unsupported APIs: `Thread.Abort` and named `EventWaitHandle` (`Thread.Join(TimeSpan)` and `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` are supported; `Thread.Join` is skipped on WASI).
- Using `#nullable enable` around `lock (System.Threading.Lock)` inside a lambda hits a Roslyn CFG bug. The driver works around this by lowering with nullable off while `-W` continues to report warnings.
- Native pthread targets enable the atomic-bitmap work-stealing parallel GC marker by default (auto-engaging on larger marks). Opt-in GC modes include `--gc-nursery` ([ADR 0004](adr/0004-memory-management.md)) and `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md)).
