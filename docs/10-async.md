# 10 — async/await and iterators

csharpc compiles `async` methods, iterators (`yield return`) and async iterators
(`IAsyncEnumerable<T>`) to **LLVM coroutines**. It uses the switch-resumed lowering, the same
machinery clang uses for C++20 coroutines. Roslyn's IOperation/CFG doesn't lower any of these:
`await` stays an `IAwaitOperation` inside expressions and `yield return` stays an
`IReturnOperation` (kind `YieldReturn`). The state machine is built by LLVM's `CoroSplit` pass,
not by csharpc.

Code: `src/Csharpc/CodeGen/Coroutines.cs` (classification), `FunctionCodeGen.Async.cs`
(lowering), `ModuleCodeGen.Async.cs` (iterator method tables), `src/runtime/async.c` (tasks,
scheduler, iterator objects).

## Lowering

The method itself is the coroutine "ramp" (it carries the `presplitcoroutine` attribute):

```
start:   promise = csrt_task_new(sizeof T)            ; async: the Task the caller receives
         promise = csrt_iterator_new(MT, sizeof T, …)  ; iterator: the IEnumerable<T> object
         id  = llvm.coro.id(16, null, null, null)
         hdl = llvm.coro.begin(id, csrt_coro_alloc(llvm.coro.size.i64()))
         [iterators: initial suspend; the body runs on the first MoveNext()]

await t: if (!csrt_task_is_completed(t)) { csrt_task_on_completed(t, hdl); suspend }
         result = load T from t.payload                ; completed tasks continue synchronously
yield v: it.current = v; it.state = 1; suspend         ; destroy path runs pending finally blocks
return:  task.payload = v -> finally blocks -> csrt_task_complete(task) -> coro.free -> coro.end
end:     it.state = 2 (async iterator: complete the pending MoveNextAsync with false)

suspend: switch (llvm.coro.suspend(none, false)) { 0: resume, 1: cleanup, default: ret promise }
```

- **Frames** live on the GC heap. An async method's frame shares one object with its task
  (`csrt_coro_alloc_task`: the task first, the frame after its payload), so a call allocates once;
  iterators get theirs from `csrt_coro_alloc`. Everything CoroSplit spills into the frame (locals,
  temporaries, the awaited task) is scanned by the conservative collector. `llvm.coro.free` frees
  nothing.
- **Resuming from C.** The split resume and destroy functions use `fastcc`, so the runtime never
  calls `frame[0]` directly. Modules containing coroutines emit C-ABI `csrt_coro_resume` and
  `csrt_coro_destroy` wrappers around `llvm.coro.resume`/`llvm.coro.destroy`. `src/runtime/async.c`
  has weak fallbacks so programs without coroutines still link.
- **-O0.** CoroSplit is mandatory, so when no optimization pipeline is requested the driver runs
  `coro-early,cgscc(coro-split),coro-cleanup,globaldce` (avoiding `default<O0>`'s always-inliner), and
  for `-O0` executables without `-g` or wasm32 partitions coroutine lowering across threads (#665).
- **Generics.** Value-type generic coroutines are monomorphized like other value-type generics, while
  reference-type instantiations use canonical shared generic bodies by default ([ADR 0026](adr/0026-shared-generics.md),
  `--no-shared-generics` opt-out); element and result types flow through the instantiation's type substitution.

## Runtime-async methods from IL

.NET 11 libraries (ASP.NET Core, System.Net.Http, parts of CoreLib) are compiled with runtime async:
a method marked `MethodImplOptions.Async` (0x2000) has no state machine; its IL returns the
unwrapped result (`ret` with a `T` for `Task<T>`, nothing for `Task`) and awaits by calling
`System.Runtime.CompilerServices.AsyncHelpers.Await(task)` (`Await<T>`, the `ValueTask` and
`Configured*Awaitable` overloads), or — for other awaiters — tests `IsCompleted` and calls
`AsyncHelpers.UnsafeAwaitAwaiter(awaiter)` / `AwaitAwaiter(awaiter)` before `GetResult()`.
csharpc lowers such a method like a C# async method from source (`FunctionCodeGen.RuntimeAsync.cs`):
the same coroutine ramp, `AsyncHelpers.Await(x)` is `await x`, `ret` stores the result and
completes the task, an exception leaving every handler faults it, and a custom awaiter gets an
`Action` bound to the coroutine frame (`csrt_coro_resume`) through `UnsafeOnCompleted`/`OnCompleted`.
`tests/il.sh` runs IlAsyncApp's whole async suite against IlRuntimeAsyncLib, the same library compiled
with `<Features>runtime-async=on</Features>`.

## Tasks and the scheduler

`Task`, `Task<T>`, the non-generic `ValueTask`, the awaiters (`TaskAwaiter`, the non-generic
`ValueTaskAwaiter`, the `Configured*` ones, `YieldAwaitable`) and `CancellationToken` are all represented
by a pointer to one csrt task object (`TypeMapper` maps these library types to `ptr`):

```
{ mt, i32 state, i32 payload_size, conts, i32 ncont, i32 lock, exception, aggregate, i32 id, i32 flags, payload @ +56 }
```

**Classes deriving from `TaskCompletionSource(<T>)`** (System.Net.Http's connection waiters, Kestrel's) are laid
out over that struct (`ModuleCodeGen.TaskSources.cs`): the header, `T`'s payload at the fixed offset, then the
class's own fields; the method table chains to `csrt_Task_MT` (so every task test accepts them, and
`csrt_object_is_task` walks the chain) and the base constructor stores the payload size. The task creation options
passed to `base(...)` are ignored, as for `new TaskCompletionSource(options)`.

**Task<T> is told from Task<U> by the method table the task carries** (`ModuleCodeGen.TaskTypes.cs`). The code that
creates a `Task<T>` (an async method's task, `Task.FromResult`, `new TaskCompletionSource<T>()`, `Task.Run`,
`WhenAll`/`WhenAny`, `FromException<T>`, a class deriving from `TaskCompletionSource<T>`) stores a per-`T` table in the
object's header instead of `csrt_Task_MT`: same flags and `Object` virtuals, the name
`System.Threading.Tasks.Task`1[System.Int32]`, and `csrt_Task_MT` as its base class, so `is Task`, the await fast
paths and `csrt_object_is_task` (which walk the chain) accept it unchanged and `x is Task<string>`, `(Task<int>)o`
(`InvalidCastException` with .NET's message), `as`, patterns and `List<Task<T>>`'s `IList` slots are identity tests like
any class's. The one stored word is the whole cost of a typed task (an async method's allocation, `Task.FromResult` and
`new TaskCompletionSource<T>()` store it inline; nothing is called). It is pay for play in size: creation sites store a
placeholder global, and only a program that can tell task types apart (a type test or cast against a `Task<T>`
or `TaskCompletionSource<T>`, `typeof(Task<T>)`, or `GetType()` on an object, interface or task) gets the tables
defined (a name and 64 bytes per `T`, plus the type metadata); any other program has the placeholders replaced by
`csrt_Task_MT` when code generation ends and emits nothing. The non-generic `Task` and `Task<VoidTaskResult>` (what an
`async Task` method, `Task.Delay` or a result-less `TaskCompletionSource` make in .NET) are one type, the plain table,
so `is Task<VoidTaskResult>` holds for every task, as the framework's IL expects of its own tasks.

What the tables don't give: `GetType()` of a task an async method, `WhenAll`, `ContinueWith`... made is `Task`1[T]`, where
.NET names an internal derived class (`AsyncStateMachineBox`...); the result of `is`/casts agrees, the class name doesn't.
`Task.CompletedTask.GetType()` is `Task` (.NET: `Task`1[VoidTaskResult]`). A `Task<T>` array doesn't check stores through a
covariant `object[]` (the element table of a task array is empty), and `x is TaskCompletionSource<T>` is true of any
`Task<T>`, as a source is its task here.

**`ValueTask<T>` is .NET's struct** (`corelib/Tasks/ValueTaskOfT.cs`, a port of .NET's `ValueTask<T>`,
`ValueTaskAwaiter<T>` and `ConfiguredValueTaskAwaitable<T>`): `{ object _obj, T _result, short _token, bool
_continueOnCapturedContext }`, where `_obj` is null (the result is inline: a synchronously completed
`ValueTask<T>` allocates nothing), a csrt task, or an `IValueTaskSource<T>` called exactly as .NET calls it
(awaiting one twice is the source's error, `AsTask()` makes one task, `Preserve()` keeps an inline result).
`await` of one (`FunctionCodeGen.AwaitValueTask`, also `AsyncHelpers.Await<T>` in runtime-async IL) tests
`IsCompleted`, then resumes the coroutine straight from the task (as `await task` does) or through the
source's `OnCompleted` (`csrt_coro_resume_token` / `csrt_coro_resume_state` keep the await's execution-context
flow), and reads `GetResult()`. An async method returning `ValueTask<T>` returns the struct over its task
(`ValueTaskAwait<T>.OfTask`), as does an async iterator's `MoveNextAsync()`. In the TechEmpower server,
synchronous `ValueTask<T>` results (Pipe.ReadAsync, socket sends and receives) were 64 % of the tasks
allocated before.

(+40 on wasm32.) `default(ValueTask)` is a null pointer, meaning "completed". `id` is `Task.Id`, assigned
on first use from one counter as in .NET; `flags` tells `Task.Status` a pending `Task.Run` delegate task
(`WaitingToRun`, then `Running`) from a promise-style one (`WaitingForActivation`).
`flags` also has the bits for `Created` (`new Task`, not started), `WaitingForChildrenToComplete` (a task whose
body is done while attached children aren't) and "created by `Task.Run`" (`Task.CreationOptions` is
`DenyChildAttach`).

`Task.AsyncState` (an optional trailing slot marked by `TF_HAS_STATE`) and `Task.CreationOptions`
(7 bits in `flags`) live inline on `csrt_Task` (`src/runtime/async.c`). What remains — state on derived
`TaskCompletionSource` subclasses and the `ManualResetEvent` behind `IAsyncResult.AsyncWaitHandle` — lives
in a `ConditionalWeakTable` keyed by the task (`corelib/Tasks/TaskState.cs`), so only tasks that use it
pay. A task implements `IAsyncResult` through slots csrt registers for its method
table (`ModuleCodeGen.TaskAsyncResultMember`); `Task.Dispose` only checks that the task has completed, as
.NET's does. `Task.Exception` and the `AggregateException` that `Wait()`/`Result` throw are new objects on
every read (the task keeps only the inner-exception list), as in .NET; `TaskCanceledException.Task` is a
field of the exception (`data` in `csrt_Exception`) and its `CancellationToken` is the canceled task's own.
The task object is the same csrt struct whatever its type: only the table pointer differs.

**`TaskFactory.ContinueWhenAll` / `ContinueWhenAny` / `FromAsync`** (`corelib/Tasks/TaskFactoryOps.cs`, the public
overloads in `TaskFactoryMembers.cs`; every overload .NET has on `TaskFactory` and `TaskFactory<TResult>`). A multi-task
continuation is a gate task over a private copy of the antecedents (completed when all, or the first in order, have
completed, whatever their outcome) that `TaskSupport.ContinueWith` hooks as for `Task.ContinueWith`: the factory's
default token, continuation options and scheduler apply when the overload does not name them, a token canceled before
the antecedents finish cancels the continuation at once, `NotOn*`/`OnlyOn*` are rejected, and the argument checks keep
.NET's exceptions, messages and order (which differs between All and Any). `FromAsync` over an `IAsyncResult` runs the
end method as a task: inline when the operation is complete (the scheduler is asked through `TryExecuteTaskInline`,
else `QueueTask`), otherwise from `ThreadPool.RegisterWaitForSingleObject` on its wait handle (so on WebAssembly, which
has no threads, an incomplete operation is `PlatformNotSupportedException`); an `OperationCanceledException` from the end
method cancels the task. Begin/End pairs call Begin at once (its exception propagates), complete the promise from the
callback or, for a `CompletedSynchronously` result, right after Begin returns, and `AsyncState` is the state argument.
Left out: the type identity of the returned tasks (`GetType()` names `ContinuationResultTaskFromResultTask<,>` etc.).

**Threading model** (.NET semantics for console apps, `src/runtime/async.c`):

- **Thread pool.** `Task.Run` work items run on a pool of background worker threads
  (processor-count workers, minimum 2; the count is the process's CPU affinity, as .NET's), concurrently
  with the caller. Pool threads never keep the process alive: when `Main` returns, the process exits.
  As in .NET, wake-ups are rationed and workers keep per-worker local LIFO queues with work stealing:
  a worker that runs out of work spins adaptively (default 100 µs budget, `CSRT_POOL_SPIN_US`, halving on
  timeout down to 1/16, with bounded `sched_yield` when CPUs are busy or another worker is pausing) before
  sleeping; queueing wakes a sleeper only when no worker is polling, and a worker that takes an item while
  more wait wakes the next one. `ThreadPool.QueueUserWorkItem` & co. queue a one-argument
  delegate and its reference argument as they are (no closure).
- **Continuations.** An `await` on an already-completed task continues synchronously. Otherwise the
  coroutine registers itself as a continuation (the first one is stored in the task itself, further
  ones in an array) and is resumed by the thread that completes the task, inline, as .NET does. Past 32 nested inlined continuations it is resumed on the pool instead.
  `Task.Yield()` always resumes on the pool. Captured `SynchronizationContext` (unless `ConfigureAwait(false)`
  is used) and custom `TaskScheduler`s are honoured (samples 448, 543, 1020).
- **Publishing a frame safely.** Before handing its frame to the runtime, a coroutine executes
  `llvm.coro.save`. From that point it counts as suspended, so another thread may resume it even
  before it reaches `llvm.coro.suspend`. Without an explicit save, LLVM would place an implicit one
  just before the suspend, after the frame was already published, and a fast resume on another
  thread would use a stale resume index.
- **Blocking.** `.Result`, `.Wait()`, `GetAwaiter().GetResult()` and `async Main` (the native `main`
  calls `csrt_task_wait` on the returned task) block on a condition variable. The waiter marks the
  task (under its lock), and only completing a marked task wakes the waiters: a server's main thread
  waits in `app.Run()` for its whole life. If a pool worker blocks this way and no other worker is
  free, another one is started.
- **Timers.** A timer thread hands expired `Task.Delay` / `CancelAfter` timers to the pool, earliest
  deadline first. Once every 100 ms it also checks for starvation: queued work with no progress and
  no idle worker. When that happens it injects a worker, up to 512. This is the
  `CountdownEvent`/`Monitor.Wait`-on-pool-threads case, which .NET handles with its starvation
  detector.
- **Thread safety.** Each task's state and continuation list are guarded by a per-task spinlock,
  held in the former padding word, so the compiler ABI is unchanged. State reads are atomic;
  `WhenAll` counts down atomically; `WhenAny` picks the first completion under the result's lock.
- **Cancellation.** Callbacks run synchronously inside `Cancel()`, most recently registered first.
  A `Task.Delay(ms, token)` and a linked source register their own cancellation as one of those
  callbacks, as in .NET. `CancellationToken.Register`/`UnsafeRegister` (every overload) and
  `CancellationTokenRegistration` are corelib C# (`corelib/Cancellation.cs`): a registration is a
  callback node in the source's list, so `Dispose`/`Unregister` remove it (and `Dispose` waits for a
  callback running on another thread), and the corelib's `csrt_cts_notify` runs the list with .NET's
  exception handling: `Cancel()` runs every callback and throws an `AggregateException` of what
  they threw, `Cancel(true)` lets the first exception through and leaves the rest unrun. A token
  that is already canceled runs a new callback at once; a disposed source drops it. `Dispose`,
  `TryReset`, `CancelAsync`, `new CancellationToken(bool)` and every `CreateLinkedTokenSource`
  overload follow .NET (`ObjectDisposedException` from `Cancel`/`Token`/`CancelAfter` once disposed;
  a disposed linked source leaves its parents). Programs that never register a callback keep the C
  runtime's own loop.
- **GC.** Work queues, timers and continuation lists are GC arrays rooted by globals. Iterator
  exceptions are parked in thread-local storage, which the collector also scans.

Supported: `await` on tasks, value tasks and configured awaitables; `Task.FromResult`,
`CompletedTask`, `Delay` (with tokens), `Yield`, `WhenAll` (`Task[]` and `Task<T>[]`, with the
result as `T[]`, including loose `params` arguments), `WhenAny`; `Task.Run(Action | Func<T> |
Func<Task> | Func<Task<T>>)` on the pool, where `Func<T>` uses a compiler-generated per-`T` thunk;
`.Result`, `.Wait()`, `GetAwaiter().GetResult()`, `IsCompleted`/`IsFaulted`/`IsCanceled`,
`ConfigureAwait` (respects `SynchronizationContext` and `TaskScheduler` capture); `ValueTask<T>` constructors and
`AsTask()`; async lambdas and local functions; async instance methods; async `void`; faulted and
canceled tasks, `AggregateException`, `TaskCompletionSource`, `CancellationTokenSource`.

## Async state machines compiled from IL

Libraries consumed as assemblies (docs/adr/0010-il-frontend.md) contain what the C# compiler made of
their `async` methods: an `IAsyncStateMachine` (a struct in Release builds, a class in Debug) whose
`MoveNext` drives a method builder and awaiters. Those are library types, implemented in the corelib
(`corelib/AsyncBuilders.cs`, `corelib/AsyncIterators.cs`) on the same csrt task objects:

- **Builders.** `AsyncTaskMethodBuilder(<T>)`, `AsyncValueTaskMethodBuilder(<T>)`, the `Pooling` variants
  and `AsyncVoidMethodBuilder`. `Start` runs `MoveNext` on the caller's thread. The first `await` that
  does not complete synchronously creates the builder's task, then copies the state machine into a heap
  box (.NET's `AsyncStateMachineBox`) whose `MoveNext` delegate is the continuation; the ramp's stack
  copy and the box share the task, later awaits reuse the box. A method that completes synchronously
  never allocates a pending task. The `ValueTask` builders wrap the `Task` ones; the generic ones keep a
  synchronous result inline, so the method returns `new ValueTask<T>(result)`, as .NET's do.
  `PoolingAsyncValueTaskMethodBuilder<T>` is .NET's: a suspending method rents a box per state-machine type
  (state machine, `MoveNext` delegate, `ManualResetValueTaskSourceCore<T>`) from a one-per-thread cache, then
  a small shared one, and returns `new ValueTask<T>(box, version)`; `GetResult` resets the box and returns it,
  so a second await of the same `ValueTask<T>` throws `InvalidOperationException` and the steady state
  allocates nothing. Source methods with that attribute stay coroutines, but hand their task out through a
  pooled box of the same kind (`ValueTaskAwait<T>.OfPooledTask`) for the same one-await semantics. The
  non-generic `PoolingAsyncValueTaskMethodBuilder` is not pooled: the non-generic `ValueTask` is a task pointer
  without a token, so a reused box could not reject a stale await.
- **Awaiters.** `TaskAwaiter`, the non-generic `ValueTaskAwaiter`, the `Configured*` task awaiters (`IsCompleted`,
  `GetResult`, `OnCompleted`, `UnsafeOnCompleted`) and `YieldAwaitable.YieldAwaiter` are intrinsics over
  the task pointer: `OnCompleted(action)` registers an `Action` continuation (`csrt_task_on_completed_action`),
  run inline by the thread that completes the task, or queued to the pool if the task had already
  completed (posting to `SynchronizationContext.Current` when captured). `ValueTaskAwaiter<T>` and its configured
  awaiter are corelib C# (the struct `ValueTask<T>`, above). Custom awaiters work through the
  builders' generic `AwaitOnCompleted`/`AwaitUnsafeOnCompleted` (constrained calls after monomorphization).
- **Exceptions.** `await` inside `catch`/`finally` rethrows through `ExceptionDispatchInfo` (`corelib/ExceptionDispatchInfo.cs`),
  which captures stack-trace frames in `Capture()` and replays them with `--- End of stack trace from previous location ---`
  in `Throw()` ([ADR 0012](adr/0012-stack-traces.md)). Async `void` exceptions end the process
  through `csrt_unhandled_exception`, as in the source path.
- **Async iterators.** `AsyncIteratorMethodBuilder` and `ManualResetValueTaskSourceCore<T>` (a port of
  .NET's, with its execution-context flow and SynchronizationContext / TaskScheduler capture). `MoveNextAsync()` returns `new ValueTask<bool>(this, version)`,
  which keeps the source (the struct `ValueTask<T>`, above). A non-generic `ValueTask` over an
  `IValueTaskSource` is still bridged to a csrt task, completed at once if the source is, otherwise from
  the source's `OnCompleted` continuation (`GetResult` is called once, after completion). `[EnumeratorCancellation]` tokens combine through
  `CancellationTokenSource.CreateLinkedTokenSource`.

**Cancellation (both paths).** An `OperationCanceledException` escaping an async method *cancels* its
task (`IsCanceled`, not `IsFaulted`) and `await` rethrows that same exception object, as .NET does;
`.Result`/`.Wait()` throw an `AggregateException` holding a `TaskCanceledException`
(`csrt_task_fault_async`).

## Iterators

An iterator object is `{ mt, i32 state, i32 taken, frame, args, clone, reserved, current @ +48 }`.
Each element type gets a compiler-emitted method table (`ModuleCodeGen.IteratorMethodTable`) with
a real interface map:

- sync: `IEnumerable<T>`, `IEnumerable`, `IEnumerator<T>`, `IEnumerator`, `IDisposable`;
- async: `IAsyncEnumerable<T>`, `IAsyncEnumerator<T>`, `IAsyncDisposable`.

Each slot is a small thunk over the runtime, so `foreach`, `await foreach` and any code holding
an `IEnumerable<T>` reach iterators through ordinary interface dispatch.

- `MoveNext()` resumes the frame and returns `state == 1`.
- `Dispose()` on a suspended iterator destroys the coroutine. Each `yield` inside `try` has a
  destroy edge through the enclosing `finally` blocks, so early `break`/`return` from a `foreach`
  runs them, as in .NET.
- `GetEnumerator()` returns the object itself the first time. After that it calls the per-method
  `clone` thunk, which re-invokes the iterator with the saved arguments, so enumerating the same
  enumerable twice starts over.
- **Async iterators:** each `MoveNextAsync()` returns a fresh pending `ValueTask<bool>`. The next
  `yield return` completes it with `true`, and the end of the body completes it with `false`.
  Awaits inside the body suspend as in any async method.

## Deviations from .NET

- **Thread injection.** The pool doesn't do .NET's hill-climbing. It starts processor-count workers
  and injects more only when work is starving or a worker blocks on a task.
- **Thread identity.** Which pool thread runs a continuation may differ from .NET. Programs whose
  output depends on thread ids or on interleaving are nondeterministic under both runtimes.
- **Elision.** `CoroElide` doesn't fire for iterators: the frame handle escapes into the heap
  iterator object, and `MoveNext` goes through the runtime. A future optimization could resume
  directly when the enumerator's concrete iterator is statically known.
- **Non-generic `IEnumerator.Current`** on a value-type iterator boxes primitives, enums, tuples, and user structs (`BoxInThunk`).
- **Not supported:** custom awaitables awaited from *source* (user `GetAwaiter` patterns; IL state
  machines handle them). `SynchronizationContext`, custom `TaskScheduler`s, `Task.Wait` timeouts and
  `TaskCreationOptions` are supported (samples 448, 543, 1020). `WithCancellation`/
  `ConfigureAwait` on `IAsyncEnumerable<T>` pass the token to `GetAsyncEnumerator` (IL and hand-written
  enumerables); on csharpc's own (source) async iterators a cancelable token throws
  `NotSupportedException` instead of being ignored: their `[EnumeratorCancellation]` parameter is
  already captured in the coroutine frame.
