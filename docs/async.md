# Async, Await & Iterators

C# `async` methods, `yield` iterators, `IAsyncEnumerable<T>`, and .NET 11 runtime-async IL methods compile to **LLVM switch-resumed coroutines** (`CoroSplit`). Lowering lives in `CodeGen/Coroutines.cs`, `FunctionCodeGen.Async.cs`, `FunctionCodeGen.RuntimeAsync.cs`, and `ModuleCodeGen.Async.cs`. Pre-compiled IL `IAsyncStateMachine` structs execute through `corelib/Async*.cs` on top of `src/runtime/async.c` tasks.

## Coroutine lowering & runtime-async IL

```text
start:   promise = csrt_task_new(T) / csrt_iterator_new(MT, T)
         hdl = llvm.coro.begin(llvm.coro.id(16,...), csrt_coro_alloc(sz))
await t: if (!csrt_task_is_completed(t)) { coro.save; on_completed; susp }
         result = load T from t.payload ; return -> finally -> complete
yield v: it.current = v; it.state = 1; suspend ; destroy runs finally
```

- **Frames and `-O0`:** Async coroutines co-allocate the task and coroutine frame together via `csrt_coro_alloc_task`. Iterators allocate their frame via `csrt_coro_alloc`. Because the conservative GC scans spilled locals inside frames, `llvm.coro.free` is a no-op. `llvm.coro.save` runs before `csrt_task_on_completed` so a concurrent completion cannot race the suspension.
- **Thunks and generics:** Each module emits C-ABI `csrt_coro_resume` and `csrt_coro_destroy` wrappers around the `fastcc` split functions (`async.c` supplies weak stubs). At `-O0`, LLVM still runs `coro-early,cgscc(coro-split),coro-cleanup,globaldce`. Value-type generics monomorphize; reference-type generics share canonical bodies ([ADR 0026](adr/0026-shared-generics.md)).

### Runtime-async methods from IL

.NET 11 marks runtime-async methods with `MethodImplOptions.Async` (`0x2000`) and omits compiler-generated state machines. Their IL returns `T` or `void` directly and suspends by calling `AsyncHelpers.Await`, `UnsafeAwaitAwaiter`, or `AwaitAwaiter`.

`FunctionCodeGen.RuntimeAsync.cs` lowers these methods onto the same LLVM coroutine ramp used for source `async`. Escaping exceptions fault the returned task, and custom awaiters hook up through `csrt_coro_resume` actions (tested by `IlRuntimeAsyncLib` in `tests/il.sh`).

## Tasks and the scheduler

`Task`, `Task<T>`, non-generic `ValueTask`, built-in awaiters, and `CancellationToken` all lower to a `ptr` referencing `csrt_Task` (`src/runtime/async.c`):

```c
// payload sits at +56 on 64-bit targets (+40 on wasm32)
{ mt, i32 state, i32 payload_size, conts, i32 ncont, i32 lock,
  exception, aggregate, i32 id, i32 flags, T payload }
```

- **`Task<T>` and `TaskCompletionSource` (`TaskTypes.cs`, `TaskSources.cs`):** Each `T` gets a method-table placeholder chained to `csrt_Task_MT`. These placeholders collapse unless observed by type tests, `typeof`, or `GetType`. Non-generic `Task` shares `Task<VoidTaskResult>`'s method table. Subclasses of `TaskCompletionSource` and `TaskCompletionSource<T>` append fields directly after `payload`.
- **`ValueTask<T>` (`corelib/Tasks/ValueTaskOfT.cs`):** Stored as `{ object _obj, T _result, short _token, bool _continueOnCapturedContext }`. Synchronous results keep `_obj = null` with zero heap allocation. `AwaitValueTask` awaits `Task` instances directly and wires `IValueTaskSource<T>.OnCompleted` through `csrt_coro_resume_token` and `state`.
- **State and `TaskFactory`:** `AsyncState` and `CreationOptions` live on `csrt_Task`, while `AsyncWaitHandle` and extra fields sit in a `ConditionalWeakTable` (`TaskState.cs`). `ContinueWhenAll`, `ContinueWhenAny`, and `FromAsync` (`TaskFactoryOps.cs`, `TaskFactoryMembers.cs`) cover all overloads. On WASI, incomplete `IAsyncResult` waits throw `PlatformNotSupportedException`.
- **Thread pool and continuations (`async.c`):** The pool spawns `max(2, ProcessorCount)` workers with LIFO work-stealing queues, a lock-free single-slot producer-to-worker handoff (`s_handoff` using `SEQ_CST` Dekker ordering, `HO_ARMED` spinner counting, and `handoff_busy` guarding, [ADR 0030](adr/0030-async-handoff-and-socket-io.md)), `CSRT_POOL_SPIN_US = 100 us`, and `100 ms` starvation injection (capped at `512` workers). Completed awaits run continuations inline up to depth `32`, and sync-completing `async` methods lower await-free (`csrt_task_complete_unpublished`, `ValueTaskAwait<T>.OfAsyncTask` gated by `TF_SUSPENDED`). `Task.Yield` always queues, and both `SynchronizationContext` and `TaskScheduler` are honored.
- **Cancellation:** `CancellationToken.Register` (`corelib/Cancellation.cs`) invokes callbacks in LIFO order. An escaping `OperationCanceledException` transitions the task to `IsCanceled`.

### Async state machines compiled from IL

When libraries supply compiled `IAsyncStateMachine` structs ([ADR 0010](adr/0010-il-frontend.md)), they run through `corelib/AsyncBuilders.cs` and `corelib/AsyncIterators.cs`:

- `Async*MethodBuilder` and `PoolingAsyncValueTaskMethodBuilder<T>` execute `MoveNext` inline inside `Start`. They box (or pool into `AsyncStateMachineBox`) only if the method actually suspends. Non-generic `PoolingAsyncValueTaskMethodBuilder` does not pool.
- `await` inside `catch` or `finally` preserves original stack traces through `ExceptionDispatchInfo` (`corelib/ExceptionDispatchInfo.cs`, [ADR 0012](adr/0012-stack-traces.md)).
- `AsyncIteratorMethodBuilder` and `ManualResetValueTaskSourceCore<T>` drive `MoveNextAsync()` and `[EnumeratorCancellation]`.

## Iterators & deviations

Source iterators use `ModuleCodeGen.IteratorMethodTable` with the layout `{ mt, i32 state, i32 taken, frame, args, clone, reserved, T current @ +48 }` and attach `IEnumerable<T>` or `IAsyncEnumerable<T>` interface maps. `MoveNext` resumes the coroutine, `Dispose` runs pending `finally` blocks, and `GetEnumerator` clones the iterator after first use. Async iterators return `ValueTask<bool>`.

Known deviations from CoreCLR:

- The thread pool uses starvation and blocking injection rather than hill-climbing.
- `CoroElide` skips iterators.
- Non-generic `IEnumerator.Current` boxes value types through `BoxInThunk`.
- `GetType()` reports `Task` or ``Task`1[T]`` instead of internal box classes, and `is TaskCompletionSource<T>` matches any `Task<T>`.
- Source `async` methods reject custom `GetAwaiter` implementations.
- Source async iterators throw `NotSupportedException` for cancelable `WithCancellation` tokens.
