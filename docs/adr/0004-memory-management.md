# ADR 0004 — Memory management and GC

- **Status:** Accepted & implemented (`src/runtime/gc.c`); opt-in 512 B card-marking nursery updated 2026-12.
- **TL;DR:** csharpc uses a conservative, non-moving mark-sweep GC by default, with an opt-in 512 B card-marking nursery (`--gc-nursery`) and experimental concurrent marking ([ADR 0020](0020-concurrent-marking.md)).
- **Related:** [04-runtime.md](../04-runtime.md#gc), [14-threading.md](../14-threading.md), [ADR 0011](0011-wasm32.md), [ADR 0020](0020-concurrent-marking.md)

## Why

LLVM tracks SSA values in registers without GC stack maps by default. csharpc needed a collector that integrates safely with every LLVM optimization pass, keeps C interop pinning zero-cost, and avoids moving-GC complexity until benchmarks justify it.

## Decision

### Default conservative mark-sweep collector (`src/runtime/gc.c`)

- **Non-moving 256 KiB chunks + large-object list:** Small objects allocate lock-free into thread-local claimed bitmap words (`claimed` bitmaps); large objects come from a separate table.
- **Conservative roots + precise payload skips:** Scans native thread stacks, `setjmp`-spilled registers, and static globals conservatively (recognizing interior pointers), while marking strings and primitive arrays `CSRT_MT_NO_REFERENCES` so their payloads are never scanned.
- **Non-moving guarantees:** Objects never relocate, keeping P/Invoke and `fixed` pinning trivial; on `wasm32-wasip1`, `Wasm/RootSpilling.cs` spills live references to a linear-memory shadow stack ([ADR 0011](0011-wasm32.md)).

### Opt-in 512 B card-marking nursery (`--gc-nursery` / `CSHARPC_GC_NURSERY=1`)

Replaced the earlier coarse per-chunk dirty-bit prototype in 2026-12 (`src/runtime/gc.c`, `ModuleCodeGen.WriteBarriers.cs`):

- **Fine-grained card tables:** Small `256 KiB` chunks use `512 B` cards (`CARD_SHIFT = 9`), and large objects use `4 KiB` cards (`LARGE_CARD_SHIFT = 12`), avoiding sparse ASLR reservation OOM and whole-chunk rescans.
- **Sticky-mark reuse & adaptive promotion:** Minor collections keep mark bits sticky, reuse partially occupied chunks, and trigger a major mark-sweep after 32 minors, on `GC.Collect`, or when the heap reaches twice the previous major's live set (adaptive `16–32 MiB` nursery trigger; `8 MiB` on wasm32).
- **Pre-opt write barriers:** `ModuleCodeGen.WriteBarriers.cs` lowers heap pointer/aggregate/`memcpy`/atomic stores to `csrt_gc_write` and `csrt_gc_cards_dirty` pre-opt (eliding non-heap `csrt.root` stores) so LLVM never drops a needed barrier.
- **Why opt-in:** Beats NativeAOT across all three `benchmarks/gc/gclatency.cs` phases (**1.3x–4.4x faster**, **3.2x–11.5x lower pauses**), yet out-of-line barriers cost `-8–10 %` CPU on TechEmpower `JSON`/`Plaintext` and grow the binary to `16.22 MiB` (vs `16.18 MiB` NativeAOT), so the barrier-free collector remains default.

## Trade-offs & alternatives

| Approach | Outcome | Reason |
|---|---|---|
| **Conservative mark-sweep + `CSRT_MT_NO_REFERENCES`** | Default | Compatible with every LLVM pass; beats NativeAOT on large-heap pause (`30` vs `118 ms`) |
| **512 B card-marking nursery (`--gc-nursery`)** | Opt-in | Big `gclatency` wins, but out-of-line barriers cost size/throughput on TechEmpower |
| **Parallel marker (`-DCSRT_GC_PARALLEL_MARK`)** | Gated off | Lost on 4-vCPU runs (`53–158 ms` vs `47 ms` serial) due to cache-line bouncing; grew hello > `32 KiB` |
| **LLVM `gc.statepoint` / moving GC** | Deferred | Needs C++ pass shims and unmeasured codegen overhead before moving wins benchmarks |
| **Boehm `libgc` / ARC reference counting** | Rejected | `libgc` lacks `csrt` layout knowledge; ARC breaks on reference cycles and barrier traffic |
| **Page-protection (`mprotect`) write barrier** | Rejected | Fault cost on scattered old-object writes exceeds minor-mark savings |

<details><summary>Implementation details & history</summary>

### Nursery soundness store matrix

| Store path | Coverage mechanism |
|---|---|
| Pointer / aggregate / `memcpy` / atomic stores | `ModuleCodeGen.WriteBarriers.cs` inserts `csrt_gc_write` / `csrt_gc_cards_dirty` pre-opt |
| Coroutine frames (`CoroSplit` spills) | `csrt_coro_alloc[_task]` calls `csrt_gc_remember` for minor root scanning |
| C runtime (`Array.Resize`/`Copy`, tasks, timers, EH) | `CSRT_STORE_REF` / `CSRT_DIRTY` macros in `csrt.h` |
| Objects born old (reused chunks, large allocations) | Chunk/large dirty bits set at word claim and collection boundaries |

### Baseline collector vs NativeAOT / JIT (`benchmarks/gc/gc.sh`, 4-vCPU VM)

| Engine | Phase | Ops/s | Pause | Collections | Heap | RSS |
|---|---|---:|---:|---:|---:|---:|
| csharpc | churn | 16.5M | 2.73 ms | 14 | 40 MiB | 205 MiB |
| csharpc | livemutate | 4.29M | 30.3 ms | 2 | 99 MiB | 205 MiB |
| JIT | churn | 24.4M | 1.68 ms | 3 | 89 MiB | 258 MiB |
| JIT | livemutate | 2.98M | 118.8 ms | 1 | 164 MiB | 258 MiB |
| NativeAOT | churn | 20.8M | 2.08 ms | 3 | 89 MiB | 235 MiB |
| NativeAOT | livemutate | 3.04M | 117.4 ms | 1 | 164 MiB | 235 MiB |

- **Stress CI:** `nursery.yml` runs differential and conformance suites under `CSHARPC_GC_NURSERY=1 CSRT_GC_NURSERY_MB=1` and `CSRT_GC_STRESS=50`.

</details>
