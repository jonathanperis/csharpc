# ADR 0021 — Finalizers and ObjectiveCMarshal

- **State:** Active (`src/Csharpc/CodeGen/ModuleCodeGen.Finalizers.cs`, `src/runtime/gc.c`, `src/runtime/csrt.c`, `src/Csharpc/corelib/ObjectiveCMarshal.cs`)
- **Summary:** Classes with finalizers allocate via `csrt_alloc_finalizable` into an off-heap registry, resurrect into a registration-ordered queue during GC, and execute on a lazy finalizer thread.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0011](0011-wasm32.md), [ADR 0020](0020-concurrent-marking.md), [04-runtime.md](../04-runtime.md#objective-c-reference-tracking)

## Rationale

Unmanaged resource cleanup, resurrection semantics, `GC.SuppressFinalize` / `ReRegisterForFinalize`, and macOS `ObjectiveCMarshal` tracking require ordered finalizer execution without taxing programs or types that declare no finalizers.

## Current Design

- **Zero-cost opt-in allocation (`ModuleCodeGen.Finalizers.cs`, `src/runtime/csrt.c`):** Classes whose hierarchy declares a finalizer allocate through `csrt_alloc_finalizable(mt, size, thunk)`, passing a derived-first chain thunk. `FinalizerChain` stops after an IL-compiled finalizer (since `csc` emits `finally { base.Finalize(); }`) and walks past source finalizers (whose Roslyn CFGs omit that call). Non-finalizable classes remain on `csrt_alloc`; `csrt_object_memberwise_clone` calls `csrt_gc_reregister_finalizer(copy)`.
- **Off-heap registry & resurrection (`src/runtime/gc.c`):** Registered instances live in an off-heap address hash table (`fin.table`) guarded by `g.lock` without keeping them alive. Programs that never register an instance leave `fin_active` false and bypass finalization completely. After marking and short weak-handle clearing, `finalize_process` moves unreachable entries in registration order onto `fin.queue` and marks them plus their reachable graph across default, `--gc-nursery`, and `--gc-concurrent` collectors; `weak_process_long` (`TrackResurrection`) clears afterward.
- **Finalizer thread & WASI:** First registration lazily starts a managed background thread (`finalizer_loop`). Before blocking in `pthread_cond_wait`, `fin_scrub_frame` zeros stack slots and caller-saved registers so conservative scanning does not pin re-registered objects. On WASI, `GC.WaitForPendingFinalizers` drains pending entries synchronously. Nothing runs at process exit, and an escaping exception aborts as unhandled.
- **GC API & `ObjectiveCMarshal`:** `SuppressFinalize` cancels pending or queued entries; `ReRegisterForFinalize` keeps at most one entry per object for types that have registered an instance. `ObjectiveCMarshal` reference tracking builds on `CSRT_MT_TRACKED_REFERENCE` (`[ObjectiveCTrackedType]` plus a finalizer) and `csrt_objc_initialize`.

## Trade-offs

- **Conservative retention:** Stale stack or register words can delay or skip finalization of individual objects (matching weak handles), so finalizer tests aggregate counts across batches.
- **Derived source finalizer exceptions:** If a derived source finalizer throws, base finalizers do not run before the process aborts (unlike `csc`'s `finally` wrapper).
- **Scope boundaries:** `RuntimeHelpers.GetUninitializedObject` produces unregistered instances, and corelib wrapper types such as `WeakReference` and `ConditionalWeakTable` declare no finalizers (their collector slots are owner-tracked).
