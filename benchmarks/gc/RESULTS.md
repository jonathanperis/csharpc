# Multi-Heap Live-Set GC Benchmark (`benchmarks/gc/multi_heap.sh`)

Measured on `t3-dev` (Linux x86-64, 4 vCPUs, 15 GiB RAM, `2026-12-28`, 1 run per size) across
`default STW`, `--gc-nursery`, `--gc-concurrent`, and `.NET 11` NativeAOT (`OptimizationPreference=Speed`).
All 4 engines produced byte-identical stdout checksums at every heap size (`100 MiB`, `1 GiB`, `4 GiB`).

| Live heap | Engine | `build_ms` | `mutate_ms` | `max_stall_us` | `gen0` (mutate) | Peak RSS (KiB) |
|---:|---|---:|---:|---:|---:|---:|
| 100 MiB | `stw` (default) | 35 | **31** | 966 | 0 | 220,720 |
| 100 MiB | `--gc-nursery` | **33** | 35 | 1,012 | 4 | 220,552 |
| 100 MiB | `--gc-concurrent` | **33** | 36 | **159** | 0 | 220,716 |
| 100 MiB | `.NET 11` NativeAOT | 67 | 59 | 4,871 | 14 | **213,888** |
| 1 GiB | `stw` (default) | 588 | 147 | 17,524 | 1 | 1,252,100 |
| 1 GiB | `--gc-nursery` | **410** | 228 | 21,763 | 7 | 1,308,904 |
| 1 GiB | `--gc-concurrent` | 437 | **97** | 16,006 | 1 | **1,251,936** |
| 1 GiB | `.NET 11` NativeAOT | 479 | 155 | **13,298** | 24 | 1,284,736 |
| 4 GiB | `stw` (default) | 4,809 | 397 | **2,235** | 0 | 4,587,176 |
| 4 GiB | `--gc-nursery` | 1,651 | 454 | 123,609 | 6 | 4,597,264 |
| 4 GiB | `--gc-concurrent` | **1,624** | 293 | 49,928 | 0 | 4,587,632 |
| 4 GiB | `.NET 11` NativeAOT | 2,202 | **178** | 15,629 | 25 | **4,511,616** |

## Takeaways & Default-GC Decision

- **Keep `default STW` unchanged:**
  - `--gc-nursery` is consistently slower on `mutate_ms` and worse on `max_stall_us` and peak RSS at `1 GiB` and `4 GiB` (`123.6 ms` max stall at `4 GiB`), confirming the earlier `gclatency` evaluation (`docs/adr/0004`).
  - `--gc-concurrent` is promising for large heaps (`2.96×` faster `4 GiB` build than STW, `1.52×` faster `1 GiB` mutate than STW and `1.60×` faster than NativeAOT, `6.1×` lower `100 MiB` stall than STW, and `32.8 MiB` lower `1 GiB` RSS than NativeAOT), **but** it hit a `49.9 ms` `max_stall_us` during the `4 GiB` mutate phase (vs `2.2 ms` STW and `15.6 ms` NativeAOT) with `gen0=0`. Do not graduate it as default until multi-collection steady-state mutate pauses and `tests/size.sh` budgets are validated together.
- **Follow-up signal:** Investigate why `stw` `build_ms` jumped to `4,809 ms` at `4 GiB` while `--gc-concurrent` and `--gc-nursery` built in `1.62–1.65 s` (likely heap-growth/threshold collection frequency during pure live-object build).
