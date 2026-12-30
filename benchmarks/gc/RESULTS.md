# Multi-Heap Live-Set GC Benchmark (`benchmarks/gc/multi_heap.sh`)

Measured on `t3-dev` (Linux x86-64, 4 vCPUs, 15 GiB RAM, `2026-12-30`, warm-up pass enabled via
`GC_WARMUP=1`) across `default STW`, `--gc-nursery`, `--gc-concurrent`, and `.NET 11` NativeAOT
(`OptimizationPreference=Speed`). All 4 engines produced byte-identical stdout checksums at every heap
size (`100 MiB`, `1 GiB`, `4 GiB`).

## Steady-State 4-Thread Results (`GC_THREADS=4`, `4 KiB` node payloads)

`100 MiB` (`1 GiB` churn) and `1 GiB` (`3 GiB` churn) fit cleanly in RAM; `4 GiB` (`6 GiB` churn)
includes `/proc/vmstat` swap deltas (`pswpin_d` / `pswpout_d` pages) measured on the same host with
`~10 GiB` available RAM.

| Live heap | Churn | Engine | `build_ms` | `steady_ms` | `ops/s` | `p50_us` | `p99_us` | `max_us` | `pause_ms` | `gen0` / `gen2` | Peak RSS (KiB) | `RSS/live` |
|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 MiB | 1 GiB | `stw` (default) | 42 | **75** | **3,495,253** | 0.2 | 4.2 | **2,809** | 7.1 | 5 / 5 | 315,056 | 1.38× |
| 100 MiB | 1 GiB | `--gc-nursery` | **37** | 155 | 1,691,251 | **0.1** | **2.9** | 29,337 | 56.1 | 33 / 6 | 299,208 | **1.24×** |
| 100 MiB | 1 GiB | `--gc-concurrent` | **37** | 80 | 3,276,800 | 0.2 | 4.7 | 5,697 | **2.1** | 5 / 5 | 332,932 | 1.41× |
| 100 MiB | 1 GiB | `.NET 11` NativeAOT | 106 | 514 | 510,007 | 0.4 | 5.7 | 25,917 | 324.9 | 217 / 18 | **232,076** | 1.37× |
| 1 GiB | 3 GiB | `stw` (default) | **423** | **431** | **1,824,668** | 0.4 | 10.6 | 35,030 | 64.9 | 3 / 3 | **2,204,860** | **1.07×** |
| 1 GiB | 3 GiB | `--gc-nursery` | 496 | 1,051 | 748,270 | **0.2** | 7.0 | 54,688 | 243.9 | 98 / 3 | 2,457,352 | 1.35× |
| 1 GiB | 3 GiB | `--gc-concurrent` | 501 | 916 | 858,550 | 0.3 | **6.8** | **33,726** | **4.6** | 3 / 3 | 2,388,816 | 1.17× |
| 1 GiB | 3 GiB | `.NET 11` NativeAOT | 803 | 3,472 | 226,506 | 0.3 | 11.3 | 141,310 | 1,702.6 | 490 / 2 | 2,570,152 | 1.20× |
| 4 GiB | 6 GiB | `stw` (default)¹ | 1,547 | 1,771 | 888,121 | **0.4** | 17.3 | 285,132 | 416.3 | 3 / 3 | **6,607,672** | 1.50× |
| 4 GiB | 6 GiB | `--gc-nursery`² | 1,429 | 1,645 | 956,148 | **0.4** | 24.1 | 105,732 | 431.7 | 194 / 3 | 6,814,288 | 1.11× |
| 4 GiB | 6 GiB | `--gc-concurrent`³ | **1,277** | **661** | **2,379,521** | 0.5 | 14.7 | **15,174** | **7.3** | 2 / 2 | 6,939,760 | **1.10×** |
| 4 GiB | 6 GiB | `.NET 11` NativeAOT⁴ | 1,882 | 26,296 | 59,813 | 0.5 | **14.5** | 22,381,503 | 24,519.9 | 1,385 / 2 | 7,795,804 | 1.48× |

`4 GiB` `/proc/vmstat` swap deltas (`4 KiB` pages):
1. `stw`: `pswpin_d=11,070`, `pswpout_d=200,100` (`6.30 GiB` RSS, `1.13 GiB` lower than NativeAOT).
2. `--gc-nursery`: `pswpin_d=15,183`, `pswpout_d=74,522` (`6.50 GiB` RSS; `minor max 7.87 ms`, `major max 92.19 ms`).
3. `--gc-concurrent`: `pswpin_d=1,287`, `pswpout_d=27,057` (`6.62 GiB` RSS; `8` concurrent cycles, `p50 0.09 ms`, `p99 4.38 ms`, `max 4.38 ms`).
4. `.NET 11` NativeAOT: `pswpin_d=555,482`, `pswpout_d=712,643` (`7.43 GiB` RSS — the extra `0.82–1.13 GiB` pushed the `15 GiB` host into swap, inflating wall and pause times).

## Isolated Single-Thread Results (`GC_THREADS=1`, `CSRT_GC_STATS=1`)

Measured without 4-vCPU preemption to isolate GC algorithm scaling (all runs completed before swap
pressure rose):

| Live heap | Churn | Engine | `build_ms` | `steady_ms` | `ops/s` | `max_us` | `pause_ms` | Key GC stats |
|---:|---:|---|---:|---:|---:|---:|---:|---|
| 100 MiB | 1 GiB | `stw` | **33** | 123 | 2,131,252 | 2,272 | 8.1 | 7 colls, `9.6 ms` total |
| 100 MiB | 1 GiB | `--gc-nursery` | 39 | 120 | 2,184,533 | 2,160 | 16.6 | `minor max 0.55 ms`, `major max 2.16 ms` |
| 100 MiB | 1 GiB | `--gc-concurrent` | **33** | **111** | **2,361,657** | **952** | **0.9** | `6` concurrent cycles, `p50 0.10 ms`, `max 0.15 ms` |
| 1 GiB | 3 GiB | `stw` | **353** | 547 | 1,437,718 | 17,242 | 48.4 | 7 colls, `63.8 ms` total |
| 1 GiB | 3 GiB | `--gc-nursery` | 367 | 591 | 1,330,680 | 15,894 | 106.3 | `minor max 1.02 ms`, `major max 15.82 ms` |
| 1 GiB | 3 GiB | `--gc-concurrent` | 374 | **533** | **1,475,482** | **808** | **0.5** | `6` concurrent cycles, `p50 0.10 ms`, `max 0.15 ms` |
| 4 GiB | 6 GiB | `stw` | 1,437 | 2,065 | 761,677 | 107,058 | 275.1 | 10 colls, `377.4 ms` total, `6,569,576 KiB` RSS |
| 4 GiB | 6 GiB | `--gc-nursery` | 1,504 | 6,155 | 255,542 | 130,940 | 498.4 | `minor max 1.33 ms` (was `26.44 ms`!), `major max 130.93 ms` |
| 4 GiB | 6 GiB | `--gc-concurrent` | **1,292** | **1,339** | **1,174,655** | **376** | **0.4** | `8` concurrent cycles, `p50 0.08 ms`, `max 0.12 ms`, `6,870,996 KiB` RSS |

`gclatency` spot-check (`GC_BENCH_RUNS=1 benchmarks/gc/gc.sh`, `Threads=4`, zero swap):
`livemutate` `96 ms` (`26.44 ms` pause, `5.00M ops/s`) vs `.NET 11` JIT `471 ms` (`402.50 ms` pause)
and NativeAOT `456 ms` (`395.47 ms` pause); `livebuild` `22 ms` (`5.09 ms` pause) vs NativeAOT
`48 ms` (`28.49 ms` pause); `churn` `98 ms` (`2.62 ms` pause) vs NativeAOT `84 ms` (`31.00 ms` pause).

## Root Causes Fixed (`#1351`) & Mode Decision

- **Eliminated the `4 GiB` arena overflow cliff:** Raising `ARENA_SIZE` from `4 GiB` to `64 GiB` (with
  halving fallback down to `1 GiB`) kept `4 GiB` heaps inside the contiguous arena + `MADV_HUGEPAGE` +
  `O(dirty)` `arena_dirty` fast path, cutting isolated `--gc-nursery` `4 GiB` `minor_max` from
  `26.44 ms` to **`1.33 ms`** (`19.9×` faster).
- **Cut nursery major housekeeping & steady-state RSS:** Zeroing only active `marked` words in
  `collect_now()`, clearing `card_bits` only when `c->dirty`, and capping `effective_growth_pct()`
  at `100%` for `256 MiB–2 GiB`, `75%` for `2–4 GiB`, and `50%` for `4+ GiB` capped `4 GiB` peak RSS at `6.30–6.62 GiB` (`0.82–1.13 GiB`
  smaller than NativeAOT's `7.43 GiB`).
- **Activated `--gc-concurrent` on single-threaded programs:** Activating the signal-suspend handshake
  in `csrt_gc_init()` lets explicit `--gc-concurrent` builds run background marking cycles even
  without a second managed thread (`8` cycles at `4 GiB`, `0.4 ms` total pause, `0.12 ms` max GC pause,
  `376 us` max mutator stall).
- **Default GC decision:** Keep conservative STW mark-sweep as the default (smallest default binaries,
  zero barrier cost, zero background thread overhead, all `16/16` `tests/size.sh` budgets unchanged).
  Use `--gc-concurrent` for latency-sensitive native services and large-heap apps (`100 MiB–4+ GiB`,
  both single- and multi-threaded). Keep `--gc-nursery` opt-in for workloads that specifically want
  sub-2 ms minor pauses while tolerating write-barrier and major-sweep overhead.
