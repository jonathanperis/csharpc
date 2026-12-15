# ADR 0021 — Finalizers and ObjectiveCMarshal

- **Status:** Accepted and implemented (2026-11-06)
- **TL;DR:** Classes declaring `~T()` allocate through `csrt_alloc_finalizable` into an off-heap registry,
  resurrect during GC into a registration-ordered queue, and drain on a lazy finalizer thread.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0011](0011-wasm32.md),
  [ADR 0020](0020-concurrent-marking.md), [04-runtime.md](../04-runtime.md#objective-c-reference-tracking)

## Why

- `~T()` previously compiled to an unreachable method and `GC.WaitForPendingFinalizers` failed to compile.
- Unmanaged handle cleanup, resurrection semantics, and macOS `ObjectiveCMarshal` bindings (`#23`, `#50`)
  require deterministic finalizer queues and `GC.SuppressFinalize` / `ReRegisterForFinalize` parity.

## Decision

- **Zero-cost opt-in allocation:** Any class whose hierarchy declares a finalizer allocates via
  `csrt_alloc_finalizable(mt, size, thunk)` (`ModuleCodeGen.Finalizers.cs`), calling derived-first thunks
  (folding csc's trailing `base.Finalize()` call to a no-op). Non-finalizable classes stay on `csrt_alloc`;
  `MemberwiseClone` registers cloned finalizable instances.
- **Off-heap registry & resurrection:** GC tracks live finalizable objects in an address hash table under
  the collector lock (not keeping them alive). After marking and short weak-handle clearing, unreachable
  registered objects move in registration order onto a pre-sized queue and are marked (resurrected) across
  default, `--gc-nursery`, and `--gc-concurrent` collectors; `TrackResurrection` weak handles clear afterward.
- **Finalizer thread & WASI:** A background managed thread starts lazily on first registration (matching
  `.NET`; WASI drains synchronously in `GC.WaitForPendingFinalizers`). Nothing runs at process exit, and an
  escaping exception aborts with exit `134`.
- **`GC` API & macOS interop:** `SuppressFinalize` cancels pending/queued entries; `ReRegisterForFinalize`
  re-adds at most one registration per object. `ObjectiveCMarshal` reference tracking builds directly on
  this mechanism alongside `objc_msgSend` P/Invoke overrides.

## Trade-offs & alternatives

- **Conservative retention:** Stale stack/register words can delay or skip finalization of individual
  objects (matching weak handles), so tests aggregate counts over batches rather than single instances.
- **Exception behavior vs `csc`:** If a derived finalizer throws, base finalizers do not run first (process
  aborts with `134` either way, differing only if a base finalizer prints before exit).
- **Explicit omissions:** Corelib types (`SafeHandle`, `CriticalFinalizerObject`, streams) declare no
  finalizers, and `RuntimeHelpers.GetUninitializedObject` creates unregistered instances.
