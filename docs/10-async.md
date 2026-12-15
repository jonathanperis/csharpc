# 10 — async/await and iterators

**At a Glance:** `async` methods, `yield` iterators, `IAsyncEnumerable<T>`, and .NET 11 runtime-async IL methods compile to **LLVM switch-resumed coroutines** (`CoroSplit`: `CodeGen/Coroutines.cs`, `FunctionCodeGen.Async.cs`, `FunctionCodeGen.RuntimeAsync.cs`, `ModuleCodeGen.Async.cs`), while IL `IAsyncStateMachine` structs run via `corelib/Async*.cs` on `src/runtime/async.c` tasks.

## Coroutine lowering & runtime-async IL

```text
start:   promise = csrt_task_new(T) / csrt_iterator_new(MT, T)
         hdl = llvm.coro.begin(llvm.coro.id(16,...), csrt_coro_alloc(sz))
await t: if (!csrt_task_is_completed(t)) { coro.save; on_completed; susp }
         result = load T from t.payload ; return -> finally -> complete
yield v: it.current = v; it.state = 1; suspend ; destroy runs finally
```

- **Frames & `-O0`:** Async frames co-allocate `{ task, coro frame }` (`csrt_coro_alloc_task`); iterators use `csrt_coro_alloc`; conservative GC scans spilled locals (`llvm.coro.free` is a no-op). Calling `llvm.coro.save` before `csrt_task_on_completed` prevents racing resumes from reading stale indices.
- **C-ABI thunks & generics:** Modules emit C-ABI `csrt_coro_resume`/`destroy` wrappers around `fastcc` split functions (`async.c` has weak stubs). At `-O0`, the driver runs `coro-early,cgscc(coro-split),coro-cleanup,globaldce` (partitioned on native builds without `-g`). Value generics monomorphize; ref generics share canonical bodies ([ADR 0026](adr/0026-shared-generics.md)).

### Runtime-async methods from IL

.NET 11 libraries flag methods `MethodImplOptions.Async` (`0x2000`) without state machines: IL returns `T`/`void` directly and calls `AsyncHelpers.Await(task)` or `UnsafeAwaitAwaiter`/`AwaitAwaiter`. `FunctionCodeGen.RuntimeAsync.cs` lowers these identically to source `async` methods using the same LLVM coroutine ramp, faulting tasks on escaping exceptions and binding custom awaiters via `csrt_coro_resume` actions (`tests/il.sh` tests `IlRuntimeAsyncLib`).

## Tasks and the scheduler

`Task`, `Task<T>`, non-generic `ValueTask`, built-in awaiters, and `CancellationToken` map to `ptr` -> `csrt_Task` (`src/runtime/async.c`): `{ mt, i32 state, i32 payload_size, conts, i32 ncont, i32 lock, exception, aggregate, i32 id, i32 flags, T payload @ +56 (+40 wasm32) }`.

- **`Task<T>` identity & `TaskCompletionSource` (`TaskTypes.cs`, `TaskSources.cs`):** Typed tasks store a per-`T` MT placeholder chaining to `csrt_Task_MT` (collapsed unless type tests/`typeof`/`GetType` observe `Task<T>`; `Task` and `Task<VoidTaskResult>` share one MT). Subclassed `TaskCompletionSource(<T>)` lays fields after `payload` (`TaskCreationOptions` in `base(...)` ignored).
- **`ValueTask<T>` (`corelib/Tasks/ValueTaskOfT.cs`):** `{ object _obj, T _result, short _token, bool _continueOnCapturedContext }`. Inline sync results keep `_obj = null` with zero heap allocation (eliminating ~64% of task allocations in TechEmpower); `FunctionCodeGen.AwaitValueTask` awaits tasks directly or wires `IValueTaskSource<T>.OnCompleted` via `csrt_coro_resume_token`/`state`.
- **State & `TaskFactory`:** `Task.AsyncState`/`CreationOptions` sit on `csrt_Task`; `AsyncWaitHandle`/subclass extras sit in a `ConditionalWeakTable` (`TaskState.cs`). `TaskFactory.ContinueWhenAll`/`ContinueWhenAny`/`FromAsync` (`TaskFactoryOps.cs`, `TaskFactoryMembers.cs`) cover all overloads (`PlatformNotSupportedException` on WASI incomplete `IAsyncResult`).
- **Thread pool & continuations (`src/runtime/async.c`):** Workers (`max(2, ProcessorCount)` affinity) use local LIFO work-stealing queues + adaptive spinning (`CSRT_POOL_SPIN_US = 100 us`) + `100 ms` starvation injection up to `512` workers. Completed awaits continue inline; continuations run inline up to depth `32` before queuing (`Task.Yield` queues; `SynchronizationContext`/`TaskScheduler` honored, samples `448`/`543`/`1020`).
- **Cancellation:** `CancellationToken.Register` callbacks (`corelib/Cancellation.cs`) run LIFO in `Cancel()`; escaping `OperationCanceledException` marks tasks `IsCanceled`.

### Async state machines compiled from IL

Pre-compiled IL libraries ([ADR 0010](adr/0010-il-frontend.md)) run `IAsyncStateMachine` structs/classes through `corelib/AsyncBuilders.cs` and `AsyncIterators.cs`: `Async*MethodBuilder` / `PoolingAsyncValueTaskMethodBuilder<T>` execute `MoveNext` inline on `Start` and box/pool (`AsyncStateMachineBox`) only on suspension (non-generic `PoolingAsyncValueTaskMethodBuilder` does not pool since `ValueTask` lacks a version token). Built-in awaiters use task intrinsics; `ValueTaskAwaiter<T>` runs in corelib; `await` inside `catch`/`finally` preserves traces via `ExceptionDispatchInfo` (`corelib/ExceptionDispatchInfo.cs`, [ADR 0012](adr/0012-stack-traces.md)); `AsyncIteratorMethodBuilder` + `ManualResetValueTaskSourceCore<T>` drive `MoveNextAsync()` and `[EnumeratorCancellation]`.

## Iterators & deviations

- **Iterators (`ModuleCodeGen.IteratorMethodTable`):** `{ mt, i32 state, i32 taken, frame, args, clone, reserved, T current @ +48 }` with `IEnumerable<T>`/`IAsyncEnumerable<T>` maps (`MoveNext` resumes, `Dispose` runs `finally` edges, `GetEnumerator` clones after first use, async iterators return pending `ValueTask<bool>`).
- **Deviations:** Pool uses starvation/blocking injection (not hill-climbing); `CoroElide` skips iterators; non-generic `IEnumerator.Current` boxes value types (`BoxInThunk`); `GetType()` reports `Task`/`Task`1[T]` rather than internal box classes (`x is TaskCompletionSource<T>` matches any `Task<T>`); source `async` methods reject custom `GetAwaiter` types; source async iterators throw `NotSupportedException` if `WithCancellation` passes a cancelable token.
