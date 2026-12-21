# ADR 0020 — Mostly-concurrent GC marking

- **Status:** Accepted and implemented behind opt-in `--gc-concurrent` (`CSHARPC_GC_CONCURRENT=1`, `src/runtime/gc.c`, `CodeGen/ModuleCodeGen.ConcurrentBarriers.cs`, `ConcurrentBarrierElision.cs`; kept opt-in after `#819`/`#821`/`#835`).
- **TL;DR:** Runs conservative marking on a background thread with an inline incremental-update (Dijkstra) write barrier and short STW initial-mark and remark pauses, cutting 20–30 ms server pauses while staying opt-in for throughput and binary size.
- **Related:** [04-runtime.md](../04-runtime.md#gc), [ADR 0004](0004-memory-management.md), [ADR 0011](0011-wasm32.md), [capabilities.md](../capabilities.md).

## Why

Under 4096-connection TechEmpower loads (1.4M live objects, 36k large objects), STW marking accounted for `21.4–23.8 ms` of `24 ms` pauses (`66–74 ms` p99 vs NativeAOT `60–62 ms`). Parallel STW marking (`-DCSRT_GC_PARALLEL_MARK`) ran slower (`35 ms`), and the nursery card barrier added `+45%` instructions on `strbuild`.

## Decision

```text
[1. Initial Mark (STW, ~0.02 ms)]
  sort large table -> allocate-black caches -> scan roots -> marking=1
  |
  v
[2. Concurrent Mark + 3. Pre-cleaning (Mutators Running)]
  marker thread drains mark stack + 512-entry Dijkstra barrier buffers
  |
  v
[4. Remark (STW, <1 ms typical) -> Lazy Sweep]
  drain partial buffers -> rescan roots & active coro frames -> weak/ephem
```

- **Cycle & trigger (`CSRT_HAS_CONCURRENT`):** Runs on native multithreaded heaps `>= 8 MiB` (`CSRT_GC_CONCURRENT_MIN_MB`), setting mark bits via atomic OR while tolerating torn mutator writes conservatively (`AllocCache.claimed` marked gray at initial mark; allocations during a cycle start black). Small chunks sweep lazily (`32` chunks/step under lock); `wasm32`, `GC.Collect()`, and `CSRT_GC_STRESS` stay stop-the-world.
- **Why Dijkstra over SATB (Yuasa):** An insertion barrier needs no pre-store load and stays sound when `CoroSplit` spills locals or registers hold un-barriered roots (both are rescanned at remark).
- **Inline Dijkstra barrier (`ConcurrentBarriers.cs`, `ConcurrentBarrierElision.cs`):** Pointer stores emit an inline `if (csrt_gc_marking)` load/branch to a cold `preserve_most` `csrt_gc_log(V)` call (`csrt_gc_log_range` for ref-holding copies/atomics; `CSRT_STORE_REF`/`CSRT_DIRTY` in C). Reference-free copies (`csharpc.noref`), `FRESH`-tagged allocations, null stores, and `HeapToStack` stack objects emit zero barriers.
- **Coroutine frames, large objects & weak reads:**
  - Threads push/pop active coroutine frames (`csrt_coro_resume`, `csrt_gc_frame_exit`, 64-deep stack) so suspended connection frames scan once concurrently instead of stalling remark.
  - Large objects sort every `20 ms` concurrently outside the lock (`initial mark` merges only deltas); `WeakReference.Target` logs returned pointers while marking so white targets survive to remark.
- **Why opt-in:** Even after `#819` (`preserve_most`, ref-struct roots, `HeapToStack`) and `#821` (2-pass pre-cleaning, `1.5x` floor cap), `--gc-concurrent` enlarges TechEmpower `Platform` (`16.49 MiB` vs NativeAOT `16.18 MiB`) and trades throughput on 2-vCPU CI runners (`Fortunes`, `arm64` benchmarks).

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Incremental Dijkstra marker (`--gc-concurrent`)** | **Opt-in** | Drops server GC pauses from `13–36 ms` to `p50 0.37–0.64 ms`, at a small size/throughput cost |
| Parallel STW marking (`-DCSRT_GC_PARALLEL_MARK`) | Rejected | Measured slower (`35 ms` vs `21 ms`) on 4 cores; mutators stay stalled |
| Generational nursery (`--gc-nursery`) | Opt-in | Shortens minors, but hurt churn `-37%` and still requires full STW old-gen marks |
| Snapshot-at-the-beginning (Yuasa) barrier | Rejected | Requires pre-store loads and misses `CoroSplit` spills without barriers |
| Lazy sweeping alone | Rejected | Sweep is only `0.2 ms` of a `24 ms` collection pause |

<details>
<summary>Implementation details, barrier cost progression & CI numbers</summary>

| Benchmark (`x86-64` callgrind vs default) | Step 1 (Raw Barrier) | Step 3 (Elision + `noref`) |
|---|---|---|
| `strbuild` | `+0.7%` (aggregates `+36%`) | `+5.5%` |
| `binarytrees` | `+4.5%` (`+12.1%` pre-opt) | **`+0.6%`** |
| `churn` | `+2.7%` (`+8.4%` pre-opt) | **`+1.0%`** |
| `exprtree` | `+8.3%` wall | `+3.1%` |

- **Pacing & RSS:** Starting the next cycle early (by last cycle's allocation, capped at half the budget) and discounting black cycle allocations kept 4-thread median RSS on the GC latency suite at `207 MiB` (vs STW `209 MiB`, down from `256 MiB`).
- **CI `Platform` plaintext (`CSRT_GC_STATS`) & `livemutate`:**
  - `livemutate` pause dropped `32.0 -> 0.21 ms` (x64) and `36.6 -> 0.36 ms` (arm64).
  - `Platform` STW ran 7 pauses (`13–23 ms` each); concurrent ran `p50 0.37 ms` (`max 0.92–3.46 ms`, with `0.00 ms` frame rescan and `< 0.8 ms` STW handshake).

</details>
