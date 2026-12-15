# 10 — async/await and iterators

**At a Glance:** csharpc compiles C# `async` methods, iterators (`yield return`), async iterators (`IAsyncEnumerable<T>`), and .NET 11 runtime-async IL methods to **LLVM switch-resumed coroutines** (`CoroSplit`), while pre-compiled IL state machines (`IAsyncStateMachine`) run on the same `csrt_Task` runtime objects.

| Mechanism | Role | Key Files |
|---|---|---|
| **Source coroutines** | `async`/`yield` classification & LLVM coroutine ramp | `CodeGen/Coroutines.cs`, `FunctionCodeGen.Async.cs`, `ModuleCodeGen.Async.cs` |
| **Runtime-async IL** | .NET 11 `MethodImplOptions.Async` (`0x2000`) bodies | `CodeGen/FunctionCodeGen.RuntimeAsync.cs` |
| **IL state machines** | `Async*MethodBuilder`, `PoolingAsyncValueTaskMethodBuilder<T>` | `corelib/AsyncBuilders.cs`, `AsyncIterators.cs`, `ExceptionDispatchInfo.cs` |
| **Tasks & pool** | `csrt_Task` layout, LIFO work-stealing pool, timers, `ValueTask<T>` | `src/runtime/async.c`, `ModuleCodeGen.TaskTypes.cs`, `corelib/Tasks/` |

## Coroutine lowering

Roslyn's CFG keeps `IAwaitOperation` and `IReturnOperation(YieldReturn)` unlowered, so `FunctionCodeGen.Async.cs` emits a `presplitcoroutine` ramp and lets LLVM's `CoroSplit` pass synthesize the state machine:

```text
start:   promise = csrt_task_new(sizeof T)           ; async Task
         promise = csrt_iterator_new(MT, sizeof T)   ; iterator
         id  = llvm.coro.id(16, null, null, null)
         hdl = llvm.coro.begin(id, csrt_coro_alloc(llvm.coro.size.i64()))

await t: if (!csrt_task_is_completed(t)) {
           llvm.coro.save(hdl); csrt_task_on_completed(t, hdl); suspend
         }
         result = load T from t.payload
yield v: it.current = v; it.state = 1; suspend
return:  task.payload = v -> finally -> csrt_task_complete -> coro.end
suspend: switch (llvm.coro.suspend(none, false)) { 0: resume, 1: cleanup }
```

- **GC-allocated frames:** Async methods pack `{ task, coro frame }` in one allocation (`csrt_coro_alloc_task`); iterators allocate via `csrt_coro_alloc`. Conservative GC scans all spilled locals and awaited tasks inside the frame; `llvm.coro.free` is a no-op.
- **C-ABI thunks & `-O0`:** Because split resume/destroy functions use `fastcc`, coroutine modules emit C-ABI `csrt_coro_resume` / `csrt_coro_destroy` wrappers (`src/runtime/async.c` provides weak stubs when unused). At `-O0`, the driver runs `coro-early,cgscc(coro-split),coro-cleanup,globaldce` (partitioned across threads for native `-O0` executables without `-g`).
- **Publishing safely (`llvm.coro.save`):** Emitting `llvm.coro.save` *before* registering the frame with `csrt_task_on_completed` prevents another thread from resuming the frame with a stale suspend index.
- **Generics:** Value-type generic coroutines monomorphize; reference-type instantiations share canonical bodies by default ([ADR 0026](adr/0026-shared-generics.md), opt out with `--no-shared-generics`).

## Runtime-async methods from IL

.NET 11 libraries (ASP.NET Core, `System.Net.Http`, CoreLib) emit methods flagged `MethodImplOptions.Async` (`0x2000`) with no state-machine struct: their IL returns `T`/`void` directly and suspends via `AsyncHelpers.Await(task)` (or `IsCompleted` + `UnsafeAwaitAwaiter`/`AwaitAwaiter` for custom awaiters). `FunctionCodeGen.RuntimeAsync.cs` lowers these identically to source `async` methods using the same LLVM coroutine ramp, faulting the task on unhandled exceptions and binding custom awaiters via an `Action` calling `csrt_coro_resume` (`tests/il.sh` tests `IlRuntimeAsyncLib`).

## Tasks and the scheduler

`Task`, `Task<T>`, non-generic `ValueTask`, built-in awaiters (`TaskAwaiter`, `ValueTaskAwaiter`, `Configured*`, `YieldAwaitable`), and `CancellationToken` all lower to a pointer to `csrt_Task` (`TypeMapper` -> `ptr`, `src/runtime/async.c`):

```text
csrt_Task: { ptr mt, i32 state, i32 payload_size, ptr conts, i32 ncont,
             i32 lock, ptr exception, ptr aggregate, i32 id, i32 flags,
             T payload @ +56 (+40 on wasm32) }
```

- **Pay-for-play `Task<T>` identity (`ModuleCodeGen.TaskTypes.cs`):** Typed task creators (`async` methods, `Task.FromResult`, `TaskCompletionSource<T>`, `WhenAll`/`WhenAny`) store a per-`T` method-table placeholder chaining to `csrt_Task_MT`. Programs without `Task<T>` type tests/`typeof`/`GetType()` collapse placeholders to `csrt_Task_MT`; otherwise each distinct `T` emits a 64-byte table (`is Task<T>`, casts, and `List<Task<T>>` covariant checks work inline). Non-generic `Task` and `Task<VoidTaskResult>` share one table so `is Task<VoidTaskResult>` holds for framework IL.
- **`TaskCompletionSource(<T>)` subclasses (`ModuleCodeGen.TaskSources.cs`):** Lay out their fields after `payload` on `csrt_Task` and chain their MT to `csrt_Task_MT` (`TaskCreationOptions` in `base(...)` is ignored).
- **`ValueTask<T>` (`corelib/Tasks/ValueTaskOfT.cs`):** Uses .NET's value-type struct `{ object _obj, T _result, short _token, bool _continueOnCapturedContext }`. Synchronous results store `_obj = null` with zero heap allocation (eliminating ~64% of task allocations in TechEmpower); `FunctionCodeGen.AwaitValueTask` awaits tasks directly or wires `IValueTaskSource<T>.OnCompleted` via `csrt_coro_resume_token`/`csrt_coro_resume_state` (preserving execution-context flow).
- **Flags, `IAsyncResult`, and `TaskFactory`:** `Task.AsyncState` (optional trailing slot via `TF_HAS_STATE`) and `Task.CreationOptions` live on `csrt_Task`; `ManualResetEvent` (`IAsyncResult.AsyncWaitHandle`) and subclass extras use a `ConditionalWeakTable` (`corelib/Tasks/TaskState.cs`). `TaskFactory.ContinueWhenAll`, `ContinueWhenAny`, and `FromAsync` (`corelib/Tasks/TaskFactoryOps.cs`, `TaskFactoryMembers.cs`) cover all .NET overloads (including `IAsyncResult` via `RegisterWaitForSingleObject` and Begin/End pairs; incomplete `FromAsync` on WASI throws `PlatformNotSupportedException`).
- **Thread pool (`src/runtime/async.c`):** Background workers (`max(2, ProcessorCount)` honoring CPU affinity) use local LIFO queues with work stealing and adaptive spinning (`CSRT_POOL_SPIN_US`, default `100 us`, halving down to `1/16` with bounded `sched_yield`). A dedicated timer thread drives `Task.Delay` / `CancelAfter` and checks every `100 ms` for starvation, injecting workers up to `512` if queued work stalls or a pool worker blocks.
- **Inline continuations & synchronization:** Already-completed `await` expressions continue synchronously; otherwise the completer runs continuations inline up to depth `32` before spilling to the pool (`Task.Yield()` always queues to the pool). Captured `SynchronizationContext` and custom `TaskScheduler` instances are honored (samples `448`, `543`, `1020`). Each task uses a per-task spinlock in the padding word.
- **Cancellation:** `CancellationToken.Register`/`UnsafeRegister` and linked tokens (`corelib/Cancellation.cs`) execute callbacks synchronously in LIFO order inside `Cancel()` (`AggregateException` by default, first exception on `Cancel(true)`). Escaping `OperationCanceledException` transitions async tasks to `IsCanceled` (`.Result`/`.Wait()` wrap `TaskCanceledException` in `AggregateException`).

## Async state machines compiled from IL

Pre-compiled libraries ([ADR 0010](adr/0010-il-frontend.md)) contain Roslyn-generated `IAsyncStateMachine` structs/classes driven by corelib builders (`corelib/AsyncBuilders.cs`, `corelib/AsyncIterators.cs`):

- **Builders:** `AsyncTaskMethodBuilder(<T>)`, `AsyncValueTaskMethodBuilder(<T>)`, `AsyncVoidMethodBuilder`, and `PoolingAsyncValueTaskMethodBuilder<T>` run `MoveNext` inline on `Start` and allocate/box the state machine (`AsyncStateMachineBox`) only on the first suspending `await` (pooling per-thread + shared boxes for `PoolingAsyncValueTaskMethodBuilder<T>`, enforcing single-await via version token; non-generic `PoolingAsyncValueTaskMethodBuilder` does not pool because non-generic `ValueTask` is an un-tokenized `csrt_Task` pointer).
- **Awaiters & EH:** `TaskAwaiter`, `ValueTaskAwaiter`, `Configured*`, and `YieldAwaiter` map to task intrinsics (`csrt_task_on_completed_action` + `SynchronizationContext.Current` capture); `ValueTaskAwaiter<T>` runs in C# corelib; custom awaiters monomorphize via `AwaitOnCompleted`/`AwaitUnsafeOnCompleted`. `await` inside `catch`/`finally` flows stack traces via `ExceptionDispatchInfo` (`corelib/ExceptionDispatchInfo.cs`; [ADR 0012](adr/0012-stack-traces.md)).
- **Async iterators:** `AsyncIteratorMethodBuilder` and `ManualResetValueTaskSourceCore<T>` drive `MoveNextAsync()` -> `new ValueTask<bool>(this, version)` and link `[EnumeratorCancellation]` tokens (`CreateLinkedTokenSource`).

## Iterators

Iterator objects (`{ ptr mt, i32 state, i32 taken, ptr frame, ptr args, ptr clone, ptr reserved, T current @ +48 }`) carry compiler-generated interface maps (`ModuleCodeGen.IteratorMethodTable`) for `IEnumerable<T>`/`IEnumerator<T>`/`IDisposable` or `IAsyncEnumerable<T>`/`IAsyncEnumerator<T>`/`IAsyncDisposable`:

- `MoveNext()` resumes the coroutine (`state == 1` while yielding, `2` at end).
- `Dispose()` destroys suspended frames along destroy edges so `finally` blocks run on early `break`/`return`.
- `GetEnumerator()` returns `this` once, then invokes the saved-args `clone` thunk for subsequent enumerations.
- Async iterators return a fresh pending `ValueTask<bool>` from each `MoveNextAsync()`, completed with `true` at `yield return` or `false` on return.

## Deviations from .NET

- **Pool scaling & thread identity:** Injects workers only on starvation/blocking rather than .NET's hill-climbing; continuation worker thread identity may differ.
- **Iterator elision & `GetType()`:** `CoroElide` does not run on iterators; non-generic `IEnumerator.Current` boxes value types (`BoxInThunk`). `GetType()` on async/continuation/TCS-derived tasks reports `Task`/`Task`1[T]` rather than CLR-internal box names (`AsyncStateMachineBox`, `ContinuationResultTaskFromResultTask`, etc.), and `x is TaskCompletionSource<T>` matches any `Task<T>`.
- **Source custom awaitables & async-iterator tokens:** Custom `GetAwaiter` awaitables are supported in IL state machines and runtime-async IL, not yet from C# source `async` methods. Source async iterators throw `NotSupportedException` if `WithCancellation` passes a cancelable token (since `[EnumeratorCancellation]` is already captured in the frame).
