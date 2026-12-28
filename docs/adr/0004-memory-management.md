# ADR 0004 — Memory Management and Garbage Collection

- **State:** Active (`src/runtime/gc.c`, `src/Csharpc/CodeGen/ModuleCodeGen.WriteBarriers.cs`, `src/Csharpc/CodeGen/NurseryBarrierElision.cs`; conservative mark-sweep default, opt-in `--gc-nursery` / `CSHARPC_GC_NURSERY=1` and `--gc-concurrent` / `CSHARPC_GC_CONCURRENT=1`)
- **Summary:** csharpc uses a conservative, non-moving mark-sweep GC by default, with an opt-in card-marking sticky nursery (`--gc-nursery`) and opt-in concurrent marking (`--gc-concurrent`).
- **Related:** [runtime.md](../runtime.md#gc), [threading.md](../threading.md), [ADR 0011](0011-wasm32.md), [ADR 0020](0020-concurrent-marking.md)

## Rationale

LLVM tracks SSA values in registers without GC stack maps by default. A conservative, non-moving collector works cleanly with every LLVM optimization pass, keeps `fixed` and P/Invoke pinning zero-cost, and avoids moving-GC barriers and statepoint shims.

## Current Design

- **Default mark-sweep (`src/runtime/gc.c`):**
  - 30 size classes (`16 B`..`65,552 B`: 8-byte steps through `64 B`, 16-byte-aligned through `65,552 B` so 4–64 KiB `byte[]` I/O slabs fit inside chunks) in `256 KiB` chunks with `4,096 B` headers holding `allocated` and `marked` bitmaps.
  - 4 GiB contiguous virtual arena (`CSRT_HAS_ARENA`) on 64-bit native targets without ASan, committing `256 KiB` chunks on demand for two-instruction chunk membership checks (hash-set fallback on overflow, 32-bit, wasm32, or ASan).
  - Large objects (`> 65,552 B`) use dedicated allocations sorted for binary-search lookup; non-glibc native targets recycle freed blocks (`128 KiB`–`8 MiB`, `512 KiB`–`8 MiB` on Windows) via a 64-slot bit-inverted pointer cache (`LARGE_CACHE_SLOTS = 64`).
  - Lock-free thread-local allocation caches (`16 B` per-class `AllocCache` claiming one 64-slot bitmap word) allocate via `ctz` + clear-lowest-bit; sweeping is `allocated &= marked`.
  - Conservative root scanning covers thread stacks, spilled registers (signal + `setjmp` on POSIX, `SuspendThread` + `GetThreadContext` on Windows), and static/TLS data, while skipping `CSRT_MT_NO_REFERENCES` payloads; `wasm32` (`wasm32-wasip1`/`wasm32-wasip2`) spills live references to a linear-memory shadow stack (`src/Csharpc/Wasm/RootSpilling.cs`, [ADR 0011](0011-wasm32.md)).
- **Opt-in nursery (`--gc-nursery` / `CSHARPC_GC_NURSERY=1`, `-DCSRT_GC_NURSERY_DEFAULT`; runtime override `CSRT_GC_NURSERY=0`):**
  - `512 B` per-chunk cards (`CARD_SHIFT = 9`, `MAX_SLOTS = 248 * 64`) and a lock-free 4,096-entry `4 KiB` large-object card filter (`LARGE_CARD_SHIFT = 12`).
  - `src/Csharpc/CodeGen/ModuleCodeGen.WriteBarriers.cs` emits pre-opt `csrt_gc_write` / `csrt_gc_cards_dirty` for heap pointer, aggregate, atomic, and `memcpy`/`memmove` stores; runtime stores use `CSRT_STORE_REF` / `CSRT_DIRTY` (`src/runtime/csrt.h`) and coroutine frames use `csrt_gc_remember`.
  - `src/Csharpc/CodeGen/NurseryBarrierElision.cs` runs post-opt to remove barriers on constants, root/alloca/`csrt.root` addresses, and fresh small allocations (`<= 65,552 B`) with no intervening safepoint, cleans up touched alloca functions, and inlines surviving `csrt_gc_write` fast paths on linked non-wasm arena targets (keeping `preserve_most` slow paths out of line).
  - Sticky marks promote surviving young chunks in place; `GC.Collect(0)` runs a minor collection (`csrt_gc_collect_gen(0)`), and the adaptive trigger spans `16–32 MiB` on native 64-bit (`8–16 MiB` on wasm32; pinned via `CSRT_GC_NURSERY_MB`). Major collections fire on `GC.Collect()`/`generation > 0`, `old_promoted_since_major >= major_old_budget`, `live_bytes >= major_trigger`, or stress cadence (`g.stress && minors_since_major >= 32`).
- **Opt-in concurrent marking (`--gc-concurrent`):** Native-only alternative to the nursery using SATB barriers ([ADR 0020](0020-concurrent-marking.md), `src/Csharpc/CodeGen/ConcurrentBarrierElision.cs`).

## Trade-offs

| Approach | Outcome | Reason |
|---|---|---|
| **Conservative mark-sweep** | Default | Compatible with every LLVM pass, zero write-barrier overhead, smallest default binary |
| **512 B card-marking nursery** | Opt-in (`--gc-nursery`) | Short minor pauses and post-opt barrier elision/inlining; trades barrier code size and store checks for latency |
| **Concurrent marking** | Opt-in (`--gc-concurrent`) | Low pause times on native targets; mutually exclusive with `--gc-nursery` ([ADR 0020](0020-concurrent-marking.md)) |
| **Parallel marker (default on native pthread targets)** | Default (auto-engaging) | Atomic-bitmap work-stealing marker enabled by default on native pthread targets (`472c92d0`, `c279336d`), replacing the earlier gated-off ownership marker (`0 B` single-thread growth; engages at `mark_s >= 5 ms` or `live_bytes >= 48 MiB`). |
| **LLVM `gc.statepoint` / moving GC** | Rejected | Requires C++ pass shims and extra lowering overhead without proven net benefit |
| **Boehm `libgc`, ARC, `mprotect` barriers** | Rejected | `libgc` lacks `csrt` layout metadata; ARC fails on cycles; page faults cost more than card marks |
