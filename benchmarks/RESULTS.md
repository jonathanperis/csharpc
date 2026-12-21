# Benchmark results

csharpc against .NET 11 RyuJIT and NativeAOT on identical C# sources (`benchmarks/programs/*.cs`). Every
binary's output must be **byte-identical** to `dotnet run` (`benchmarks/run.sh` flags `MISMATCH` otherwise).
Hosted runners vary a few percent in wall time: compare engines within a run, or compare deterministic
instruction counts (`benchmarks/instructions.sh`, valgrind).

## CI results (clean hosted runners, 2026-10-23)

From the `Benchmarks` workflow run [39908613283](https://github.com/jonathanperis/csharpc/actions/runs/39908613283)
on `main` at `5bb2c53` (`ubuntu-24.04` and `ubuntu-24.04-arm`, 4 vCPUs each; best of 5; `wall/CPU` in ms;
`benchmarks/programs/` now also includes `asyncpool`, `exprtree`, `linqagg`, `sbops`).

- **x86-64 (-O2 CPU, 20 programs):** Beats .NET JIT on **20/20**; beats NativeAOT on **13**, ties (±2 %) on
  **3**, loses `asyncfanout`, `fileio`, `matmul`, `spectralnorm_parallel`. Stripped sizes: `11–161 KiB` vs
  `1.3–1.6 MiB` NativeAOT.
- **arm64 (-O2 CPU, 20 programs):** Beats .NET JIT on **20/20**; beats NativeAOT on **14**, loses
  `asyncfanout`, `fileio`, `quicksort`, `shapes`, `spectralnorm`, `spectralnorm_parallel`. *(4 KiB code
  separation with 64 KiB-congruent segments later trimmed ~80–105 KiB off arm64 executables, e.g. hello world
  `132 -> 28 KiB`, run `40064173548`.)*

### x86-64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 180/598 | 216/584 | 235/628 | 154/504 | 20206 | 54 | 1492 |
| binarytrees | 181/178 | 189/186 | 361/360 | 254/251 | 2311 | 28 | 1301 |
| churn | 142/138 | 143/140 | 199/195 | 171/166 | 2278 | 27 | 1309 |
| fannkuchredux | 246/243 | 260/257 | 278/276 | 243/241 | 2381 | 28 | 1309 |
| fasta | 156/153 | 157/153 | 213/210 | 188/185 | 2202 | 28 | 1301 |
| fib | 55/52 | 55/53 | 119/117 | 85/83 | 2143 | 11 | 1305 |
| fileio | 508/505 | 506/504 | 728/603 | 594/448 | 5357 | 161 | 1648 |
| listsort | 225/222 | 221/219 | 242/242 | 276/274 | 3619 | 85 | 1313 |
| mandelbrot | 106/103 | 105/102 | 134/132 | 110/107 | 2308 | 27 | 1301 |
| mandelbrot_parallel | 355/1369 | 354/1366 | 413/1486 | 371/1392 | 2502 | 36 | 1512 |
| matmul | 51/48 | 47/44 | 74/72 | 49/46 | 2546 | 36 | 1309 |
| nbody | 262/259 | 261/259 | 321/318 | 297/294 | 2525 | 36 | 1309 |
| output | 23/18 | 32/19 | 1440/1486 | 1333/1329 | 2535 | 32 | 1309 |
| quicksort | 568/565 | 567/564 | 671/670 | 593/590 | 2361 | 28 | 1301 |
| shapes | 175/172 | 177/174 | 212/209 | 189/186 | 2541 | 36 | 1309 |
| sieve | 84/82 | 77/74 | 140/137 | 112/109 | 2336 | 28 | 1301 |
| spectralnorm | 125/122 | 125/122 | 153/151 | 130/127 | 2581 | 36 | 1309 |
| spectralnorm_parallel | 250/961 | 250/971 | 415/1448 | 263/935 | 2839 | 40 | 1512 |
| strbuild | 54/51 | 50/48 | 108/105 | 85/81 | 2569 | 53 | 1309 |
| wordfreq | 80/77 | 64/61 | 134/131 | 81/78 | 3304 | 72 | 1330 |

### arm64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 128/377 | 127/372 | 145/382 | 84/260 | 4188 | 134 | 1548 |
| binarytrees | 125/122 | 123/121 | 272/270 | 155/153 | 2226 | 132 | 1353 |
| churn | 102/98 | 100/98 | 205/203 | 131/130 | 2256 | 131 | 1353 |
| fannkuchredux | 147/145 | 143/141 | 187/185 | 152/151 | 2297 | 132 | 1353 |
| fasta | 101/100 | 102/100 | 154/152 | 128/126 | 2123 | 132 | 1353 |
| fib | 36/33 | 36/34 | 88/86 | 56/54 | 2183 | 131 | 1353 |
| fileio | 422/419 | 421/419 | 464/453 | 405/383 | 4558 | 213 | 1740 |
| listsort | 163/160 | 162/160 | 177/175 | 189/187 | 3268 | 141 | 1353 |
| mandelbrot | 92/89 | 91/89 | 143/141 | 121/119 | 2222 | 132 | 1353 |
| mandelbrot_parallel | 258/993 | 269/1039 | 303/1087 | 271/1026 | 2361 | 132 | 1612 |
| matmul | 45/43 | 44/42 | 66/64 | 45/44 | 2461 | 132 | 1353 |
| nbody | 347/345 | 347/344 | 460/458 | 435/434 | 2364 | 132 | 1353 |
| output | 20/18 | 30/18 | 1477/1513 | 1286/1284 | 2378 | 132 | 1353 |
| quicksort | 337/335 | 337/335 | 426/426 | 305/303 | 2257 | 132 | 1353 |
| shapes | 164/161 | 165/161 | 178/176 | 153/151 | 2323 | 133 | 1353 |
| sieve | 50/47 | 49/47 | 89/87 | 87/85 | 2266 | 132 | 1353 |
| spectralnorm | 143/141 | 144/142 | 160/158 | 139/138 | 2506 | 132 | 1353 |
| spectralnorm_parallel | 149/566 | 148/565 | 310/1047 | 150/546 | 2833 | 132 | 1612 |
| strbuild | 51/48 | 50/47 | 87/84 | 61/59 | 2470 | 133 | 1353 |
| wordfreq | 67/65 | 66/64 | 124/121 | 74/72 | 3032 | 140 | 1417 |

## TechEmpower (ASP.NET Core Platform)

Measured against NativeAOT on TechEmpower's unmodified ASP.NET Core Platform entry
(`benchmarks/techempower/`, `TechEmpower` CI workflow on 4-vCPU runners, 456 metrics across 7 workloads
at 37 load levels).

### Standalone `csharpc` CLI

On `main` on 2026-12-16 (`5f9b4bb4`, run [49681026139](https://github.com/jonathanperis/csharpc/actions/runs/49681026139), 14/14 jobs green):

- **Overall:** **212 better, 224 ties, 20 worse** of 456 metrics vs NativeAOT (**95.6 %** beating or tying),
  with zero errors across all 37 load levels and zero runtime RSS regressions (`1.1×–5.9×` lower run peak RSS,
  up to `9.6×` per level).
- **Ahead & tied:** binary size (`15.90 vs 16.18 MiB`), container image (`32.19 vs 32.47 MiB`),
  start-up (`631 vs 669 ms`) (tie), and zero worse metrics on Plaintext (`23/26/0`), JSON (`53/20/0`), and Data
  updates (`19/42/0`).
- **Remaining 20 worse:** idle RSS (`38.5 vs 37.5 MiB`), build time (`84 vs 27 s`), and 18 narrow query/Fortunes
  cells (`Single query` 46/19/8, `Multiple queries` 17/42/2, `Fortunes` 28/38/7, `Cached queries` 24/36/1).
- **Runtime wins included in `5f9b4bb4` (`#890`–`#894`, `#900`–`#902`, `#920`):** SIMD `Span`/`SearchValues`,
  inline sealed `isinst`/`castclass` checks, multi-waiter `WaitHandle` wakeup (`EventMultiWaiter`),
  `--gc-nursery` minor `GC.Collect(0)`, 64 KiB GC small-object classes, inline nursery write barriers, and
  reduced thread-pool contention (`#920`).

### Drop-in PublishAot (zero-ILCompiler .NET 11 SDK)

On `main` on 2026-12-18 (run [50214550289](https://github.com/jonathanperis/csharpc/actions/runs/50214550289), 14/14 jobs green, `.NET 11.0.101`, `zero_ilcompiler: true`):

- **Overall:** **188 better, 234 ties, 34 worse** of 456 metrics vs NativeAOT (**92.5 %** beating or tying), with zero errors across all 37 load levels, `1.2×–5.7×` lower run peak RSS (up to `7.9×` per level), smaller executable (`16,968,232 vs 16,969,400 B`) and container image (`32.46 vs 32.47 MiB`), tied start-up (`641 vs 573 ms`), idle RSS `39.0 vs 37.6 MiB`, and build time (`119 vs 33 s`).
- **Categories (better / tie / worse):** `Plaintext` 14/35/0, `JSON` 25/48/0, `Data updates` 20/41/0,
  `Single query` 36/32/5, `Multiple queries` 21/36/4, `Fortunes` 35/24/14, `Cached queries` 35/17/9.
- **Interim app (`zero_ilcompiler: true`):** 54 better, 55 ties, 18 worse of 127 metrics, `0` errors across
  `10/10` load levels, RPS `5 better / 5 ties / 0 worse` (`+4.1 %–+6.8 %` faster than NativeAOT).

**Sub-suites:** `benchmarks/gc/` (`--gc-nursery` beats NativeAOT `1.3×–4.4×` with `3.2×–11.5×` lower pauses on
`gclatency.cs`), `benchmarks/sockets/`, and `benchmarks/tls/`. See
[docs/benchmarks.md](../docs/benchmarks.md) and
[docs/capabilities.md](../docs/capabilities.md).

## Size, start-up, memory and compile time

**Binary size** (stripped `-O2`/`-Oz` vs NativeAOT publish; measured via `tools/startup.py` and `tools/maxrss.c`):

| program | csharpc -O2 | csharpc -Oz | NativeAOT |
|---|---:|---:|---:|
| hello world | **17 KiB** | 20 KiB | 1,302 KiB |
| fib | 8 KiB | 8 KiB | 1,305 KiB |
| binarytrees | 23 KiB | 21 KiB | 1,301 KiB |
| nbody | 24 KiB | 22 KiB | 1,309 KiB |
| strbuild | 32 KiB | 29 KiB | 1,309 KiB |
| wordfreq (Dictionary, LINQ) | 60 KiB | 51 KiB | 1,330 KiB |
| listsort (List, Comparer) | 68 KiB | 57 KiB | 1,313 KiB |
| tests/programs/interpreter (records, patterns, collections) | 190 KiB | — | 1,641 KiB |

All 19 benchmark programs measured in that 2026-10-22 run were 8–68 KiB at `-O2` (with default security hardening enabled later, hello world is ~28 KiB;
CI budget 32 KiB, see [17-security.md](../docs/17-security.md)); `--static` emits a static-PIE glibc binary (~740 KiB).

**Start-up and memory:**

| program | | csharpc | NativeAOT | .NET JIT |
|---|---|---:|---:|---:|
| hello world | median start-up | **2.8 ms** | 10.5 ms | 145 ms |
| | peak RSS | **1.6 MiB** | 3.6 MiB | 23.2 MiB |
| interpreter | median start-up | **13.3 ms** | 34.6 ms | 279 ms |
| | peak RSS | **3.0 MiB** | 9.4 MiB | 29.4 MiB |

## Remaining gaps

- **Loop checks & aliasing (`quicksort`, `matmul`):** Distinct TBAA tags for array length vs elements and
  loop-unswitched null checks (`-O3` closes `matmul` `60 vs 64 ms`); explicit null checks stay by design for
  predictable semantics and security ([17-security.md](../docs/17-security.md)).
- **Strict FP:** Neither compiler reassociates floating-point reductions (`spectralnorm` stays scalar).
- **Compile time:** Large framework-IL apps still compile slower than NativeAOT (`84 vs 27 s` TechEmpower;
  `8.9 vs 6.5 s` Compatibility median), even with ReadyToRun, cached CoreLib IL, canonical shared generics
  ([ADR 0026](../docs/adr/0026-shared-generics.md)), and tiered Hot/Cold parallel optimization
  ([ADR 0014](../docs/adr/0014-compile-time.md)).
- **Opt-in GC modes:** Default collector is conservative STW mark-sweep; `--gc-concurrent`
  ([ADR 0020](../docs/adr/0020-concurrent-marking.md)) and `--gc-nursery`
  ([ADR 0004](../docs/adr/0004-memory-management.md)) remain opt-in.

## Reproduce

```bash
export PATH=$HOME/.dotnet11:$PATH
RUNS=5 benchmarks/run.sh            # all (NO_AOT=1 skips NativeAOT)
benchmarks/run.sh strbuild          # single benchmark
benchmarks/gc/gc.sh                 # GC suite (GC_BENCH_RUNS, NO_AOT=1)
```
