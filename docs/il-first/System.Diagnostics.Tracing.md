# System.Diagnostics.Tracing

A CoreLib library served from the framework's IL: its row of the per-library table of [ADR 0023](../adr/0023-framework-il-first.md)
(columns explained there, under "Measurements"). Flipped by #423: the shadows `corelib/Tracing/EventSource.cs`, `EventListener.cs`,
`Counters.cs` and `SelfDescribing.cs` are deleted, and so is the compile-time event table they read (`ModuleCodeGen.EventSource.cs`'s
`EventsBlob`, `CoreIntrinsics.EventSourceAttribute`).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| System.Diagnostics.Tracing (`src/Csharpc/upstream-types/System.Diagnostics.Tracing.txt`, #423): `EventSource` with the manifest, `WriteEvent*`, `Write<T>` (TraceLogging), `GenerateManifest`, `SendCommand`, `GetSources`; `EventListener` and its event args; `EventCounter`, `IncrementingEventCounter`, `PollingCounter`, `IncrementingPollingCounter` with the counters' polling thread; the attributes | the tracing samples (446, 447, 1040 to 1044, 1210, 1211, 846) and the two new ones byte-identical to real .NET at -O0 and -O2 (24 runs) and via IL (12); `tests/size.sh` 12 of 12, none grown (hello 28 544 B, exceptions 36 928 and typeinfo 43 784 unchanged, async 266 128 to 266 032, json 1 661 656 to 1 661 224); `tests/slicer.sh` (see the commit). New samples, recorded from .NET: 1470 (event counters delivered to a listener: the four counter kinds' payloads, metadata, the polling thread), **silently different on the shadow** (`EventCounter.ToString` printed `Mean NaN`, and no counter payload ever arrived); 1471 (`GenerateManifest` with keywords, tasks, opcodes, enum maps and the string table, the Strict errors, `SendCommand`, `GetSources`), a compile error on the shadow (CSLLVM0002) | `tracing_throughput` 1 072 456 to 2 337 640 B (2.18x: the framework's manifest builder, TraceLogging's type analysis and the counters, the reflection metadata of the event source's methods; **NativeAOT 3 788 432**). Programs that never touch EventSource do not grow (above) | 22.9 / 47.7 s user (the framework's EventSource is 4 300 lines of IL against the shadow's 1 450) | `tracing_throughput`: median of 7 0.57 to 0.50 s, **4 524 M to 3 826 M instructions (0.85x)** | 1 579 (`corelib/Tracing/*`, the compile-time event blob); the whole change 1 642 deleted, 1 107 added | **From IL, flipped.** What the IL asks of the runtime is csharpc's (below): reflection over the event source class, EventPipe's QCalls as a disabled EventPipe, and four small contract members | `tracing_throughput`: 2 337 680 / 3 788 432 B; compile cpu 45.1 / 18.9 s; run 454 / 354 ms (1.28x) (median of 3, loaded host); after #454 (below) **307 / 355 ms (0.86x)**, 2 506 M / 3 026 M instructions |

## What stays csharpc's (the contract)

- **Reflection** (csharpc's own layer, ADR 0018). `EventSource` carries `[DynamicallyAccessedMembers(PublicMethods | NonPublicMethods |
  PublicNestedTypes)]` on the class; csharpc now applies a class-level annotation to every class derived from it, as ILLink and NativeAOT
  do (`ModuleCodeGen.NoteAnnotatedHierarchy`), and keeps the enum types of the kept methods' parameters with their fields (the manifest
  maps them). `Type.GetNestedType(s)` is new: the nested types reaching a `PublicNestedTypes` location are kept whole
  (`ModuleCodeGen.NestedTypes.cs`, `corelib/Reflection/NestedTypes.cs`); for any other type it stays an explicit NotSupportedException.
  `Type.FindInterfaces` is new. The slicer now copies `[DynamicallyAccessedMembers]`, `[DynamicDependency]` (generic parameters included)
  and TraceLogging's `[EventData]`/`[EventField]`/`[EventIgnore]`, keeps an `[EventData]` type's property accessors and what a
  `[DynamicDependency(PublicProperties)]` names; the slice's own types answer the framework's attribute queries with the attributes kept.
- **EventPipe** (`corelib/UpstreamTracing.cs`): CoreLib's QCalls bind by name to C# exports, like the libSystem.Native contract. No session
  ever exists (`Enable` answers 0, which the framework's dispatcher takes as "not enabled"), events are never written (`WriteEventData`
  does nothing), `CreateProvider` and `DefineEvent` answer handles that are never dereferenced (`DefineEvent`'s is non-zero, so
  TraceLogging defines each `Write<T>` event once, #454), and the thread's activity id is kept per thread with
  `eventpipeinternal.cpp`'s semantics. A QCall without a contract is now a stub that ends the program with the "not supported by csharpc
  yet" diagnostic, never a dlopen of "QCall".
- **Contract members** (slicer profile): `GetHelperCallFirstArg` answers -1 (NativeAOT's CoreLib has no IL to read for the WriteEvent id
  check); `InitializeDefaultEventSources`' `[UnmanagedCallersOnly]` overload (CoreCLR's entry from native start-up) does nothing, while the
  framework's own `InitializeDefaultEventSources()` runs at start-up (below); LTTng's persistent listener is null (CoreCLR-only); TraceLogging's
  `IsGenericMatch` does not ask a non-public type for its definition; its reference-type property getter reads through
  `PropertyInfo.GetValue` (no `MakeGenericType`/`CreateDelegate` at run time), wrapped so a null container is the delegate's
  NullReferenceException.

Fixes this flip needed outside tracing, each general: the slicer wrote a type reference nested in a type definition of its own
module (dead code naming a nested type left outside the slice), which made the writer give the next type's property map the wrong
parent (EventSource lost all its properties); class-hierarchy devirtualization ignored program classes deriving from a type the slice
serves (a program `EventListener` was missing from the subtree, so the framework's `OnEventSourceCreated` call went to
`XplatEventLogger`'s override); unions of reference-free structs (TraceLogging's `PropertyValue.Scalar` overlays Guid, DateTimeOffset
and decimal); slice types are named as the BCL names them (an InvalidCastException to `System.Diagnostics.Tracing.EventPayload`); the
slice counts as framework IL for attribute queries; `ResourceManager` creates non-string resource objects (date, time-span and Guid
parsing, the TypeConverters) only in a program that has such a resource (`CoreIntrinsics.HasNonStringResources`, folded like a feature
switch), which is what kept the manifest builder's `ResourceManager` from linking System.ComponentModel. With event sources turned off (the
file-based and PublishAot default), `EventSource.IsEnabled()` in the framework's IL folds to false, as CoreLib's ILLink substitutions
stub it for ILCompiler, so a ConcurrentBag's `CDSCollectionETWBCLProvider` events do not link EventSource's writing paths.

Checked besides the tracing samples: the full differential suite at -O2 (799 of 800 before the IsEnabled fold, 1030 the failure it fixes) and the concurrent-collection samples at -O0,
-O2 and via IL.

## The default event sources (#455, phase 1)

With event sources on (`EventSourceSupport=true`, the `System.Diagnostics.Tracing.EventSource.IsSupported` switch set to true), the program's
start-up calls the framework's `EventSource.InitializeDefaultEventSources()` after the static initialization and before the program's module
initializers (`ModuleCodeGen.DefaultEventSources.cs`, through `corelib/UpstreamTracing.cs`), as NativeAOT runs it as CoreLib's
`[ModuleInitializer]`. So `EventSource.GetSources()` lists `Microsoft-Windows-DotNETRuntime`, `System.Diagnostics.Eventing.FrameworkEventSource`,
`System.Buffers.ArrayPoolEventSource` and `System.Runtime` before Main, and the first `EventListener` also creates the preregistered
`System.Diagnostics.Metrics` (`EventSourceInitHelper.GetMetricsEventSource`, an `[UnsafeAccessor]` naming System.Diagnostics.DiagnosticSource's
`MetricsEventSource`: that assembly is compiled from IL when event sources are on, and the accessor is bound at compile time, as ILCompiler does).
With the switch off or unset nothing is emitted: the file-based and PublishAot default (NativeAOT's) pays nothing (`tests/size.sh` unchanged).
A project that leaves the switch unset (a build without PublishAot, where .NET's JIT would create them) does not get them either.

`System.Runtime`'s 27 counters are the framework's `RuntimeEventSource` over public APIs csharpc has, plus these contract members:
`GC.GetGenerationSize` (generation 0 is csharpc's whole heap: its collector has one generation), `GC.GetGenerationBudget` (the allocation
budget, `csrt_gc_budget`), `GC.GetLastGCPercentTimeInGC` (the last pause over the time since the previous collection ended,
`csrt_gc_last_percent_time_in_gc`), `Exception.GetExceptionCount` (every new dispatch, not a rethrow, as NativeAOT counts:
`csrt_exception_count`), `Assembly.GetAssemblyCount` (the assemblies compiled in), `AppContext.LogSwitchValues` (the AppContextSwitch events,
over csharpc's AppContext) and libSystem.Native's `SystemNative_GetCpuUtilization` (pal_time.c's, over getrusage). The JIT counters are zero, as
in NativeAOT. The runtime events `NativeRuntimeEventSource` hands to the runtime (`NativeRuntimeEventSource_Log*` QCalls: thread pool,
contention, waits) are bound as no-ops: csharpc's thread pool and locks are its C runtime's, which writes those events itself (phase 2, below).

Samples: 1573 (the sources before Main and as listeners see them), 1574 (the 27 counters' names, kinds, display names and units, the
ProcessorCount and AppContextSwitch events), recorded from .NET; NativeAOT prints the same.

Size, `EventSourceSupport=true` hello world on linux-x64 (-O2, stripped): 28 544 B before (nothing referenced EventSource), 3 268 448 B after;
NativeAOT 3 726 368 B. A default hello world stays 28 544 B.

## Differences from NativeAOT (explicit, or the runtime's)

### TplEventSource and AsyncProfilerEventSource (#455)

.NET's Task creates `System.Threading.Tasks.TplEventSource` the first time one of its paths reads `TplEventSource.Log`, and
`System.Runtime.CompilerServices.AsyncProfilerEventSource` (after TplEventSource) the first time `AsyncInstrumentation` loads its flags. Both
are the framework's classes from the upstream slice; csharpc's tasks are its runtime's (csrt), so the code generator and the corelib's task
members create them at the same points (`corelib/UpstreamTracing.cs`, `UpstreamTaskEventSources`; `FunctionCodeGen.TaskEventSources.cs`),
only with event sources on (`CoreIntrinsics.EventSourcesOn`, a compile-time constant: a default build emits nothing). Probed one operation
per process under .NET and NativeAOT (identical):

- TplEventSource: `Task.Id`, `Start`, `RunSynchronously`, `Task.Run`, `Task.Factory.StartNew`, `ContinueWith`, `Wait`/`Result`/`GetResult`
  of a task not complete yet, `Task.Delay` other than 0 or with a canceled token, `WhenAll` of more than one task, `WhenAny`,
  `FromException`, `Task.Yield()`'s awaiter's `OnCompleted`;
- TplEventSource then AsyncProfilerEventSource: an async method's first real suspension (any awaiter), a `TaskAwaiter`'s (configured or not)
  `OnCompleted`/`UnsafeOnCompleted`, an async method that faults;
- neither: `new Task`, `Status`, `TaskCompletionSource.SetResult`, `FromResult`, `FromCanceled`, `Delay(0)`, `WhenAll` of one task, waits
  on completed tasks, async methods completing synchronously, awaits of completed tasks, `ThreadPool.QueueUserWorkItem`, `Timer`, `Thread`.

csharpc's own corelib builds some of those members from the same runtime calls (its `ContinueWith` and `Timer` register awaiter
continuations, its scheduler queues with `Task.Run`): there the member .NET implements calls the hook where .NET reads the log, and the
calls it is made of do not, and an async state machine of csharpc's own corelib (Timer's loop) creates nothing
(`CoreIntrinsics.EventSourcesOnFor<TStateMachine>`). Samples 1575 to 1577.

Differences that remain, explicit here: the two sources' events are not raised (csharpc's scheduler has no TPL instrumentation points:
a listener enabling TplEventSource receives nothing; `AsyncProfilerEventSource.OnEventCommand` is csharpc's and configures nothing, since
csharpc's async methods have no async-profiler instrumentation points, which also keeps `AsyncProfiler` out of the slice); `Parallel`'s
loops are csharpc's own, so `System.Threading.Tasks.Parallel.EventSource` (System.Threading.Tasks.Parallel's `ParallelEtwProvider`) and the
TplEventSource its tasks would create do not appear on a `Parallel.For`; an IL async method of csharpc's corelib that faults (a socket or
crypto stream operation) creates the two sources, which .NET's own implementation of that operation may not.

### System.Diagnostics.Metrics listeners (#455)

A `MeterListener` and an `EventListener` on `System.Diagnostics.Metrics` work as in NativeAOT (sample 1578). Two causes, both general:
the System.Runtime meter's `dotnet.assembly.count` gauge reads `AppDomain.GetAssemblies()`, which was a "not supported" diagnostic and is
now the closed world's loaded assemblies (CoreLib's, then the program's own and its IL assemblies; which assemblies a runtime lists and in
what order is its own: the JIT lists them as they load, NativeAOT adds its `System.Private.*` parts), with `Assembly.GetAssemblyCount` (the
`assembly-count` counter) its length; and the aggregation's `typeof(InstrumentState<>).MakeGenericType(aggregatorType)`, whose argument is
the aggregators' base class `Aggregator` (the type argument of a `Func<Aggregator?>`): csharpc's closed-world MakeGenericType now also
instantiates every definition it sees over the classes its type parameters are constrained to (`ModuleCodeGen.ReflectionRoots.cs`), the
instantiation NativeAOT serves from the definition's shared code.

### The runtime's events (#455, phase 2)

With event sources on, an `EventListener` that enables `Microsoft-Windows-DotNETRuntime` gets the runtime's own events, as in NativeAOT:
the framework's `EventPipeEventDispatcher` opens a session through csharpc's EventPipe contract, whose sessions are the C runtime's
(`runtime/events.c`), and hands each event to `NativeRuntimeEventSource.ProcessEvent`, which decodes it by the source's manifest. For that manifest the slice
now carries `NativeRuntimeEventSource` whole and copies `[Event]`, `[NonEvent]` and `[EventSource]` (before, a framework source's events
got sequential ids, which no listener of one had noticed); its `[NonEvent]` overloads over CoreLib's managed `Lock` and
`RegisteredWaitHandle` are contract no-ops (csharpc's are its runtime's); and a method whose parameter carries `[MarshalAs]` (its QCall
declarations) stays listed by reflection, with that parameter's attribute list the run-time "not supported" error, as a `[MarshalAs]`
return value already was. The contract, what the runtime writes and when, and what it does not write, is the
addendum to [ADR 0024](../adr/0024-runtime-boundary.md#addendum-runtime-events-455-approved-2026-11-27): each collection's
GCSuspendEEBegin, GCSuspendEEEnd, GCTriggered, GCStart, GCEnd, GCHeapStats, GCRestartEEBegin, GCRestartEEEnd and the finalizer thread's
GCFinalizersBegin/End (GC keyword); ContentionLockCreated, ContentionStart and ContentionStop (Contention); ThreadPoolWorkerThreadStart,
ThreadPoolWorkerThreadWait and ThreadPoolMinMaxThreads (Threading). The runtime is compiled with these event points only for such a program
(`-DCSRT_RUNTIME_EVENTS`), so a default build carries none of them. Sample 1579 (the order of one induced collection's events and the shape
of each event, recorded from .NET; NativeAOT prints the same). Not written, explicit in the ADR: the .NET GC's internal events (heap
histories, mark phases, dynamic events, segments, allocation ticks), hill climbing, and the opt-in concurrent collector's cycles; on WASI no
session exists.

The probe of 2026-11-20 (a listener created at start, `EventSourceSupport=true`): .NET and NativeAOT both show
`Microsoft-Windows-DotNETRuntime`, `System.Diagnostics.Eventing.FrameworkEventSource`, `System.Buffers.ArrayPoolEventSource`,
`System.Runtime` and `System.Diagnostics.Metrics` (later `TplEventSource`), deliver the runtime's GC events through EventPipe and the 27
`System.Runtime` counters. Before #455 a csharpc listener saw the program's own sources only; the sources and counters are served now
(above), and the runtime's GC, contention and thread-pool events (phase 2). Out-of-process sessions (EventPipe files, the diagnostics port,
LTTng, ETW on Linux) do not exist.

## Throughput against NativeAOT (#454)

`tracing_throughput` (`tools/il-first/bench/`), x86-64 Linux, median of 15 runs, csharpc at the same main commit before and after
interleaved with NativeAOT's build (`EventSourceSupport=true`), instructions by callgrind. The host is shared: another round, with load,
gave 475 / 411 / 412 ms (after: 1.00x). The instruction counts do not move.

| | before | after | NativeAOT |
|---|---|---|---|
| run, median of 15 | 383 ms (1.08x) | 307 ms (0.86x) | 355 ms |
| instructions | 3 037 M | 2 506 M | 3 026 M |
| stripped size | 4 286 056 B | 4 281 960 B | 3 788 432 B |

Since #578's change (the events' `CustomAttributeData` as constant tables instead of a generated function per attribute, about 1 KB
each) the stripped size is 4 029 768 B.

The two binaries ran about as many instructions (NativeAOT spends 12 % of its own clearing allocation contexts, csharpc's collector
does not), but csharpc spent them in three places NativeAOT does not, each fixed in general:

- `EventSource.Write<T>`: TraceLogging's `NameInfo.GetOrCreateEventHandle` keeps each event's EventPipe handle and defines it again while
  the handle is 0, which csharpc's `DefineEvent` answered, so every self-describing event generated its EventPipe metadata anew under a lock
  (188 M, 6 %). `DefineEvent` now answers a placeholder handle and each event is defined once, as in NativeAOT. The framework now calls
  `WriteEventData` for these events, which it skipped at handle 0: an empty function, where NativeAOT's finds no session.
- Type tests against a value type (`value switch { int i => .., long l => .., string s => .. }` over the payload in the listener): a failed
  test walked the object's base chain and called the runtime's out-of-line `isinst_slow` (198 M, of which 176 M from the listener's
  switch and 22 M from the repeated metadata generation above). A box is only ever its own type's (struct,
  enum and primitive tables have no subclasses, and `System.ValueType`/`System.Enum` are abstract tables without the value-type flag), so
  `csrt_isinst_class` now answers after the exact compare when the target is a value type; casts (`csrt_castclass`) share it.
- `PropertyInfo.GetValue` (TraceLogging reads each payload property of a `Write<T>` through it): every call looked its getter's `MethodInfo`
  up in the reflection layer's member table under a lock (116 M). `RuntimePropertyInfo` now keeps its accessors once found (the same
  instances, so `==` between `GetGetMethod()` results still holds).

Other programs, before to after: `json_throughput` 414.2 M instructions unchanged, `linq_throughput` 15 292 to 15 289 M,
`collections_throughput` 2 820.9 to 2 821.9 M (+0.04 %, the added flag test); their times and sizes are the same.

Samples: 1740 (type tests and casts over boxes of every kind, also through generic code), 1741 (repeated `Write<T>` of interleaved
events and sources, a name reused with another payload type, `PropertyInfo` accessor identity), recorded from .NET.

## Security review

- **Less attack surface than NativeAOT with `EventSourceSupport=true`**: no EventPipe, no diagnostics IPC socket (`DOTNET_DiagnosticPorts`),
  no LTTng listener driven by environment variables; nothing outside the process can enable a source or read events.
- **Native boundary**: the native writes the contract makes are the activity id through the caller's `Guid*`, null-checked, and, for a
  session of the runtime provider, the framework's own `EventPipeSessionInfo` and `EventPipeEventInstanceData` out-structs (ADR 0024's
  addendum); a session's events are copied into memory the session owns and are never written while the world is stopped. Every other
  export ignores its pointers. `WriteEventCore`'s `EventData` pointers are the caller's, read by the framework's IL exactly as
  in .NET (an unsafe API by design; the shadow read them the same way).
- **Text the framework builds**: the manifest XML is the framework's ManifestBuilder (escaping, string table), not csharpc's.
- **Reflection exposure**: an event source class's methods, nested types and its enum parameters' fields are visible to reflection, as
  under NativeAOT; nothing else is kept for it. The polling thread is the framework's background thread.
