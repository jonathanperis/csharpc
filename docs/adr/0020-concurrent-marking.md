# ADR 0020 — Mostly-concurrent GC marking

- **State:** Active, opt-in (`--gc-concurrent` / `CSHARPC_GC_CONCURRENT=1`; `src/runtime/gc.c`, `src/Csharpc/CodeGen/ModuleCodeGen.ConcurrentBarriers.cs`, `src/Csharpc/CodeGen/ConcurrentBarrierElision.cs`)
- **Summary:** Runs conservative marking on a background thread with an inline incremental-update (Dijkstra) write barrier, short stop-the-world initial-mark and remark pauses, and lazy sweeping to cut server GC pauses.
- **Related:** [runtime.md](../runtime.md#gc), [ADR 0004](0004-memory-management.md), [ADR 0011](0011-wasm32.md), [capabilities.md](../capabilities.md)

## Rationale

Stop-the-world marking dominates pause times on large multithreaded server heaps. Parallel STW marking keeps mutators stalled throughout marking, while lazy sweeping alone does not shorten mark pauses. An opt-in incremental-update marker overlaps marking with mutators without penalizing default throughput or binary size.

## Current Design

```text
[1. Initial Mark (STW)]
  merge large-object tail -> allocate-black cache bits + gray last slot -> scan roots -> csrt_gc_marking = 1
  -> [2. Concurrent Mark + up to 2 pre-cleaning passes (mutators running)]
       marker drains mark stack + 512-entry per-thread Dijkstra log buffers
  -> [3. Remark (STW)]
       drain partial buffers -> rescan roots & active coroutine frames -> weak/ephemeron/finalizers
  -> [4. Lazy Sweep]
       sweep_some(32) chunks per step under g.lock
```

- **Activation (`CSRT_HAS_CONCURRENT`):** Compiled for native targets with `--gc-concurrent` (mutually exclusive with `--gc-nursery` and disabled on `__wasi__`). `csrt_gc_init()` enables the signal-suspend handshake upfront on multi-core hosts so both single-threaded and multithreaded programs run concurrent cycles once `g.live_bytes >= CSRT_GC_CONCURRENT_MIN_MB` (default `8` MiB); `CSRT_GC_CONCURRENT=0`, `GC.Collect()`, and `CSRT_GC_STRESS` stay stop-the-world. On `4 GiB` live / `6 GiB` churn steady-state benchmarks ([benchmarks/gc/RESULTS.md](../../benchmarks/gc/RESULTS.md)), concurrent marking cuts total pause to `0.4 ms` (`1T`, `0.12 ms` max) and `7.3 ms` (`4T`, `4.38 ms` max) vs `275–416 ms` STW.
- **Inline Dijkstra barrier (`ModuleCodeGen.ConcurrentBarriers.cs`, `src/runtime/csrt.h`):** Reference stores emit a volatile check of `csrt_gc_marking` guarding a cold `preserve_most` call to `csrt_gc_log(value)` (or `csrt_gc_log_range` / `csrt_gc_barrier_range` for large aggregates, copies, and atomics; `CSRT_STORE_REF` / `CSRT_DIRTY` in C). Cold and size-optimized functions call an out-of-line `preserve_most` helper.
- **Barrier elision (`ConcurrentBarrierElision.cs`):** After optimization, removes barriers on null stores and fresh allocations (`/* csrt.fresh */`, `csharpc.alloc.h2s`, and fresh-returning functions); `HeapToStack` and `csharpc.noref` stores emit none. Objects allocated during a cycle start black.
- **Coroutine frames & large objects:** Each thread tracks active coroutine frames in a `64`-entry inline `running[]` stack (growing dynamically on deeper nesting, falling back to `rescan_frames()` on OOM), entered via `csrt_coro_resume` / `csrt_coro_alloc*` and exited via `csrt_gc_frame_exit` after `llvm.coro.end`, so remark rescans only running frames. Large objects are presorted outside `g.lock` every `20 ms` between cycles so initial mark merges only newly appended tails.
- **Pacing & RSS control:** Cycles start early (`cm_start_at`, capped at half the budget), discount black cycle allocations when computing the next trigger, bound pre-cleaning to `2` passes (stopping pass 1 if mutators wait on `cm_done`), and cap `budget_floor` at `1.5× min_trigger`.

## Trade-offs

| Option | Outcome | Reason |
|---|---|---|
| **Incremental Dijkstra marker (`--gc-concurrent`)** | **Opt-in** | Cuts server pauses sharply, but barrier code and checks add binary size and small throughput cost |
| Parallel STW marking (`-DCSRT_GC_PARALLEL_MARK`) | Rejected | Mutators remain stalled throughout the mark phase |
| Generational nursery (`--gc-nursery`) | Opt-in | Shortens minor pauses at card-barrier cost; major collections still stop the world |
| Snapshot-at-the-beginning (Yuasa) barrier | Rejected | Requires pre-store loads and misses un-barriered coroutine spills |
