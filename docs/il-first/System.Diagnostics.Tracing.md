# System.Diagnostics.Tracing

CoreLib library served from framework IL ([ADR 0023](../adr/0023-framework-il-first.md#measurements), `#423`).
Deleted `corelib/Tracing/*` and `ModuleCodeGen.EventSource.cs` blobs.

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| `System.Diagnostics.Tracing` (`upstream-types/System.Diagnostics.Tracing.txt`, `#423`) | Samples `446–447`, `846`, `1040–1044`, `1210–1211`, `1470–1471`, `1573–1579`, `1740–1741` byte-identical at `-O0`/`-O2`/IL; `tests/size.sh` `12/12` | `tracing_throughput`: `1,072,456 -> 2,337,640 B` (`2.18x`; non-EventSource apps unchanged) | `22.9 -> 47.7 s` (`4.3k` IL lines vs `1.45k` shadow) | `tracing_throughput`: `0.57 -> 0.50 s` (`3,826M` vs `4,524M` instrs, `0.85x`) | `1,579` deleted (`1,642` del / `1,107` add total) | **From IL, flipped (`#423`, `#454`, `#455`).** `EventSource.IsEnabled()` folds false by default; runtime provider events and reflection attributes match NativeAOT | `tracing_throughput`: 2 337 680 / 3 788 432 B; compile cpu 45.1 / 18.9 s; after #454) **307 / 355 ms (0.86x)**, 2 506 M / 3 026 M instructions |

## Contract & runtime events (`#455`)

- **Reflection & slicer:** `ModuleCodeGen.NoteAnnotatedHierarchy` propagates `[DynamicallyAccessedMembers]`
  across `EventSource` subclasses; `ModuleCodeGen.NestedTypes.cs` keeps `PublicNestedTypes`; the slicer
  preserves `[EventData]`/`[EventField]`/`[EventIgnore]`.
- **Default sources & EventPipe (`corelib/UpstreamTracing.cs`):** When `EventSourceSupport=true`
  (`-DCSRT_RUNTIME_EVENTS`), `ModuleCodeGen.DefaultEventSources.cs` initializes
  `Microsoft-Windows-DotNETRuntime`, `FrameworkEventSource`, `ArrayPoolEventSource`, `System.Runtime` (27
  counters), and `System.Diagnostics.Metrics` (`1578`). Runtime GC, finalizer, contention, and ThreadPool
  events emit via `runtime/events.c` per
  [ADR 0024](../adr/0024-runtime-boundary.md#addendum-runtime-events-455-approved-2026-11-27).
- **Throughput (`#454`):** Persistent `DefineEvent` placeholder handles, value-type `csrt_isinst_class`
  fast-reject, and cached `RuntimePropertyInfo` accessors cut `tracing_throughput` (`383 -> 307 ms` vs
  `355 ms` NativeAOT; `4,029,768 B` stripped after `#578`).
- **Explicit omissions & security:** `TplEventSource`/`AsyncProfilerEventSource` hooks trigger at `.NET`
  creation points (`1575–1577`) without emitting TPL/Parallel events; out-of-process IPC sockets, LTTng, and
  ETW stay absent (smaller attack surface, bounded session buffers, zero `unsafe` parsing in C# contracts).
