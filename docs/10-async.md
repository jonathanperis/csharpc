# Async, Await & Iterators

**At a Glance:** `async` methods, `yield` iterators, `IAsyncEnumerable<T>`, and .NET 11 runtime-async IL methods compile to **LLVM switch-resumed coroutines** (`CoroSplit`: `CodeGen/Coroutines.cs`, `FunctionCodeGen.Async.cs`, `FunctionCodeGen.RuntimeAsync.cs`, `ModuleCodeGen.Async.cs`); IL `IAsyncStateMachine` structs run via `corelib/Async*.cs` on `src/runtime/async.c` tasks.

## Coroutine lowering & runtime-async IL

```text
start:   promise = csrt_task_new(T) / csrt_iterator_new(MT, T)
         hdl = llvm.coro.begin(llvm.coro.id(16,...), csrt_coro_alloc(sz))
await t: if (!csrt_task_is_completed(t)) { coro.save; on_completed; susp }
         result = load T from t.payload ; return -> finally -> complete
yield v: it.current = v; it.state = 1; suspend ; destroy runs finally
```

- **Frames & `-O0`:** Async frames co-allocate `{ task, coro frame }` (`csrt_coro_alloc_task`); iterators use `csrt_coro_alloc`. Conservative GC scans spilled locals (`llvm.coro.free` is a no-op); `llvm.coro.save` precedes `csrt_task_on_completed` to avoid racing resumes.
- **Thunks & generics:** Modules emit C-ABI `csrt_coro_resume`/`destroy` wrappers around `fastcc` split functions (`async.c` has weak stubs). `-O0` runs `coro-early,cgscc(coro-split),coro-cleanup,globaldce`. Value generics monomorphize; ref generics share canonical bodies ([ADR 0026](adr/0026-shared-generics.md)).

### Runtime-async methods from IL

.NET 11 marks methods `MethodImplOptions.Async` (`0x2000`) without state machines: IL returns `T`/`void` and calls `AsyncHelpers.Await` or `UnsafeAwaitAwaiter`/`AwaitAwaiter`. `FunctionCodeGen.RuntimeAsync.cs` lowers them with the same LLVM coroutine ramp, faulting tasks on escaping exceptions and binding custom awaiters via `csrt_coro_resume` actions (`tests/il.sh`: `IlRuntimeAsyncLib`).

## Tasks and the scheduler

`Task`, `Task<T>`, non-generic `ValueTask`, built-in awaiters, and `CancellationToken` map to `ptr` -> `csrt_Task` (`src/runtime/async.c`): `{ mt, i32 state, i32 payload_size, conts, i32 ncont, i32 lock, exception, aggregate, i32 id, i32 flags, T payload @ +56 (+40 wasm32) }`.

- **`Task<T>` & `TaskCompletionSource` (`TaskTypes.cs`, `TaskSources.cs`):** Per-`T` MT placeholder chains to `csrt_Task_MT` (collapsed unless observed by type tests/`typeof`/`GetType`; `Task` shares `Task<VoidTaskResult>`'s MT). Subclassed `TaskCompletionSource(<T>)` appends fields after `payload`.
- **`ValueTask<T>` (`corelib/Tasks/ValueTaskOfT.cs`):** `{ object _obj, T _result, short _token, bool _continueOnCapturedContext }`; sync results keep `_obj = null` (zero allocation). `AwaitValueTask` awaits tasks directly or wires `IValueTaskSource<T>.OnCompleted` via `csrt_coro_resume_token`/`state`.
- **State & `TaskFactory`:** `AsyncState`/`CreationOptions` on `csrt_Task`; `AsyncWaitHandle`/extras in `ConditionalWeakTable` (`TaskState.cs`). `ContinueWhenAll`/`ContinueWhenAny`/`FromAsync` (`TaskFactoryOps.cs`, `TaskFactoryMembers.cs`) cover all overloads (`PlatformNotSupportedException` on WASI incomplete `IAsyncResult`).
- **Pool & continuations (`async.c`):** Workers (`max(2, ProcessorCount)`) use LIFO work-stealing queues, `CSRT_POOL_SPIN_US = 100 us`, and `100 ms` starvation injection (cap `512`). Completed awaits continue inline up to depth `32` (`Task.Yield` queues; `SynchronizationContext`/`TaskScheduler` honored).
- **Cancellation:** `CancellationToken.Register` (`corelib/Cancellation.cs`) runs callbacks LIFO; escaping `OperationCanceledException` sets `IsCanceled`.

### Async state machines compiled from IL

IL `IAsyncStateMachine` types ([ADR 0010](adr/0010-il-frontend.md)) run through `corelib/AsyncBuilders.cs` and `AsyncIterators.cs`: `Async*MethodBuilder` / `PoolingAsyncValueTaskMethodBuilder<T>` run `MoveNext` inline on `Start` and box/pool (`AsyncStateMachineBox`) only on suspension (non-generic `PoolingAsyncValueTaskMethodBuilder` does not pool). `await` in `catch`/`finally` preserves traces via `ExceptionDispatchInfo` (`corelib/ExceptionDispatchInfo.cs`, [ADR 0012](adr/0012-stack-traces.md)); `AsyncIteratorMethodBuilder` + `ManualResetValueTaskSourceCore<T>` drive `MoveNextAsync()` and `[EnumeratorCancellation]`.

## Iterators & deviations

- **Iterators (`ModuleCodeGen.IteratorMethodTable`):** `{ mt, i32 state, i32 taken, frame, args, clone, reserved, T current @ +48 }` with `IEnumerable<T>`/`IAsyncEnumerable<T>` maps (`MoveNext` resumes, `Dispose` runs `finally`, `GetEnumerator` clones after first use, async iterators return `ValueTask<bool>`).
- **Deviations:** Starvation/blocking injection (no hill-climbing); `CoroElide` skips iterators; non-generic `IEnumerator.Current` boxes value types (`BoxInThunk`); `GetType()` reports `Task`/`Task`1[T]` rather than box classes (`is TaskCompletionSource<T>` matches any `Task<T>`); source `async` rejects custom `GetAwaiter`; source async iterators throw `NotSupportedException` for cancelable `WithCancellation` tokens.
