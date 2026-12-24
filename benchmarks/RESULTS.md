# Benchmark results

csharpc against .NET 11 RyuJIT and NativeAOT on identical C# sources (`benchmarks/programs/*.cs`). Every
binary's output must be **byte-identical** to `dotnet run` (`benchmarks/run.sh` flags `MISMATCH` otherwise).
Hosted runners vary a few percent in wall time: compare engines within a run, or compare deterministic
instruction counts (`benchmarks/instructions.sh`, valgrind).

## CI results (clean hosted runners, 2026-12-24)

From the `Benchmarks` workflow run [51568945797](https://github.com/jonathanperis/csharpc/actions/runs/51568945797)
on `main` at `f0d19c9d` (`ubuntu-24.04` and `ubuntu-24.04-arm`, 4 vCPUs each; best of 5; `wall/CPU` in ms;
24 programs including `asyncpool`, `exprtree`, `linqagg`, `sbops`).

- **x86-64 (-O2 CPU, 24 programs):** Beats .NET JIT on **24/24**; beats NativeAOT on **21**, ties (±2 %) on
  **2** (`spectralnorm`, `spectralnorm_parallel`), loses **1** (`matmul`). Stripped sizes: `234–436 KiB`
  (`exprtree`: `1,823 KiB`) vs `1,301–2,922 KiB` NativeAOT.
- **arm64 (-O2 CPU, 24 programs):** Beats .NET JIT on **23/24** (loses `exprtree`: `48/46 vs 43/41`); beats
  NativeAOT on **20**, ties (±2 %) on **1** (`spectralnorm`), loses **3** (`matmul`, `quicksort`,
  `spectralnorm_parallel`). Stripped sizes: `222–408 KiB` (`exprtree`: `1,659 KiB`) vs `1,353–3,030 KiB`
  NativeAOT.

### x86-64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 109/381 | 109/386 | 159/454 | 118/407 | 10874 | 271 | 1492 |
| asyncpool | 174/172 | 172/170 | 447/476 | 281/279 | 3869 | 332 | 1480 |
| binarytrees | 82/80 | 82/80 | 305/304 | 242/239 | 3042 | 238 | 1305 |
| churn | 76/74 | 72/69 | 145/142 | 128/126 | 3029 | 234 | 1309 |
| exprtree | 32/30 | 32/30 | 37/34 | 71/70 | 18604 | 1823 | 2922 |
| fannkuchredux | 156/154 | 156/154 | 209/207 | 179/177 | 3033 | 238 | 1309 |
| fasta | 126/124 | 125/123 | 162/160 | 144/142 | 2986 | 234 | 1305 |
| fib | 39/37 | 38/36 | 82/80 | 67/64 | 2966 | 234 | 1305 |
| fileio | 307/306 | 304/302 | 384/383 | 341/339 | 5589 | 436 | 1648 |
| linqagg | 59/56 | 58/56 | 304/377 | 81/79 | 4121 | 304 | 1351 |
| listsort | 161/159 | 155/153 | 189/186 | 217/214 | 3228 | 243 | 1313 |
| mandelbrot | 77/75 | 77/76 | 100/96 | 80/78 | 3003 | 234 | 1305 |
| mandelbrot_parallel | 271/1006 | 265/995 | 311/1110 | 278/1039 | 3170 | 251 | 1512 |
| matmul | 41/40 | 41/39 | 57/54 | 37/34 | 3471 | 259 | 1309 |
| nbody | 201/198 | 200/198 | 243/241 | 224/222 | 3438 | 259 | 1305 |
| output | 320/319 | 321/319 | 975/1020 | 871/869 | 3392 | 259 | 1309 |
| quicksort | 420/418 | 421/418 | 539/538 | 456/454 | 3058 | 234 | 1305 |
| sbops | 131326/131304 | 131475/131466 | 278146/278171 | 261364/261360 | 3389 | 263 | 1321 |
| shapes | 56/54 | 71/69 | 151/149 | 131/129 | 3451 | 259 | 1309 |
| sieve | 72/71 | 72/70 | 117/113 | 94/93 | 2997 | 234 | 1301 |
| spectralnorm | 99/97 | 100/97 | 119/116 | 99/98 | 3456 | 259 | 1309 |
| spectralnorm_parallel | 195/732 | 197/727 | 343/1055 | 201/730 | 3548 | 275 | 1512 |
| strbuild | 65/63 | 55/54 | 85/83 | 67/65 | 3186 | 251 | 1309 |
| wordfreq | 56/54 | 42/41 | 89/87 | 59/57 | 3254 | 259 | 1330 |

### arm64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 77/269 | 77/267 | 152/376 | 85/277 | 10764 | 259 | 1548 |
| asyncpool | 254/252 | 258/256 | 730/758 | 460/458 | 4594 | 320 | 1548 |
| binarytrees | 123/120 | 125/122 | 265/264 | 166/163 | 3610 | 222 | 1353 |
| churn | 108/105 | 106/103 | 202/200 | 135/133 | 3658 | 230 | 1353 |
| exprtree | 48/46 | 48/47 | 43/41 | 68/65 | 19436 | 1659 | 3030 |
| fannkuchredux | 144/142 | 138/136 | 189/186 | 154/152 | 3665 | 230 | 1353 |
| fasta | 106/103 | 105/103 | 155/153 | 128/126 | 3647 | 222 | 1353 |
| fib | 36/34 | 36/34 | 91/88 | 55/54 | 3552 | 230 | 1353 |
| fileio | 413/364 | 409/359 | 567/568 | 421/405 | 6683 | 408 | 1740 |
| linqagg | 68/66 | 62/61 | 324/391 | 88/85 | 4862 | 288 | 1419 |
| listsort | 131/128 | 130/128 | 181/177 | 191/188 | 3980 | 235 | 1353 |
| mandelbrot | 92/89 | 92/90 | 144/141 | 121/119 | 3653 | 222 | 1353 |
| mandelbrot_parallel | 260/986 | 261/985 | 308/1089 | 272/1025 | 3855 | 243 | 1612 |
| matmul | 50/47 | 50/47 | 67/64 | 47/45 | 4187 | 243 | 1353 |
| nbody | 347/344 | 347/344 | 462/458 | 436/434 | 4304 | 247 | 1353 |
| output | 555/552 | 563/552 | 1634/1670 | 1494/1491 | 4181 | 247 | 1353 |
| quicksort | 317/315 | 319/317 | 428/428 | 307/304 | 3591 | 230 | 1353 |
| sbops | 116903/116890 | 116659/116654 | 232334/232347 | 227200/227190 | 3930 | 247 | 1353 |
| shapes | 74/71 | 71/69 | 188/186 | 159/156 | 4344 | 243 | 1353 |
| sieve | 50/48 | 51/49 | 96/94 | 92/90 | 3676 | 222 | 1353 |
| spectralnorm | 143/140 | 143/140 | 162/160 | 140/138 | 4289 | 247 | 1353 |
| spectralnorm_parallel | 156/577 | 155/576 | 355/963 | 151/545 | 4370 | 259 | 1612 |
| strbuild | 64/61 | 60/56 | 93/90 | 67/65 | 3986 | 235 | 1353 |
| wordfreq | 58/55 | 56/54 | 126/122 | 76/73 | 4083 | 247 | 1418 |

### GC (x86-64, default STW, 4 threads, median of 3)

From the same `Benchmarks` run (`51568945797`, stripped `299,616 B` vs NativeAOT `1,394,880 B`):

| phase | csharpc wall / pause (ms) | csharpc max stall (µs) | NativeAOT wall / pause (ms) | NativeAOT max stall (µs) |
|---|---:|---:|---:|---:|
| churn | 94 / **1.82** | **665** | 94 / 3.91 | 7,337 |
| livebuild | **14 / 1.17** | **130** | 48 / 8.90 | 32,242 |
| livemutate | **83 / 15.71** | **15,761** | 343 / 255.78 | 97,811 |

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

On `main` on 2026-12-24 (`f0d19c9d` / `5dd034b`, run [51568938590](https://github.com/jonathanperis/csharpc/actions/runs/51568938590), 14/14 jobs green, `.NET 11.0.101`, `zero_ilcompiler: true`, 3 rounds × 15 s):

- **Overall:** **243 better, 177 ties, 36 worse** of 456 metrics vs NativeAOT (**92.1 %** beating or tying; `+55` more better cells than the `2026-12-18` run [50214550289](https://github.com/jonathanperis/csharpc/actions/runs/50214550289) `188/234/34`), with zero errors across all 37 load levels, byte-identical verification across all 8 suites, and `1.05×–7.23×` lower run peak RSS (`36` better, `1` tie, `0` worse).
- **Deployment (`4 better, 0 ties, 1 worse`):** start-up (`318 vs 466 ms`) (`1.47×` faster, `better`; CPU `330 vs 820 ms`, ctx switches `10,060 vs 23,575`), idle RSS (`31.4 vs 38.7 MiB`) (`-7.3 MiB`, `better`; anon `11.5 vs 18.7 MiB`), executable (`16.16 vs 16.17 MiB`), container image (`32.44 vs 32.45 MiB`) (JIT `125.32 MiB`), and build time (`76 vs 21 s`) (`-36.1 %` vs `119 s` in `50214550289`).
- **Categories (better / tie / worse):** `Plaintext` 13/30/6 (all 6 worse at `4096` conns: `1.049M vs 1.088M` RPS), `JSON` 53/20/0, `Single query` 23/34/16 (`15 %` lower CPU/req, `22–71 MiB` lower peak RSS, `-2.5 %` RPS), `Multiple queries` 49/10/2, `Fortunes` 55/10/8 (`+2.0 %..+8.1 %` RPS, `-41 %` CPU/req, `5.6×–7.2×` lower peak RSS `91–119 vs 659–669 MiB`; 7/8 worse are `p99`/`stdev`), `Data updates` 21/40/0, `Cached queries` 25/33/3.
- **Interim app (`51568938590`):** **78 better, 34 ties, 15 worse** of 127 metrics (`0` errors across `10/10` levels; up from `54/55/18` in `50214550289`), `deploy` `21.5 vs 21.8 ms` startup (tie) and `15.5 vs 17.8 MiB` idle RSS (`better`; JIT `447 ms` / `52.8 MiB`), `build` `56 vs 16 s`.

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
CI budget 32 KiB, see [security.md](../docs/security.md)); `--static` emits a static-PIE glibc binary (~740 KiB).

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
  predictable semantics and security ([security.md](../docs/security.md)).
- **Strict FP:** Neither compiler reassociates floating-point reductions (`spectralnorm` stays scalar).
- **Compile time:** Large framework-IL apps still compile slower than NativeAOT (`76 vs 21 s` TechEmpower `PublishAot`, down from `119 s`; `8.9 vs 6.5 s` Compatibility median), even with ReadyToRun, cached CoreLib IL, canonical shared generics ([ADR 0026](../docs/adr/0026-shared-generics.md)), and tiered Hot/Cold parallel optimization ([ADR 0014](../docs/adr/0014-compile-time.md)).
- **Remaining TechEmpower gaps (`51568938590`):** `Single query` (`db`, `16` worse: `15 %` lower CPU/req and `22–71 MiB` lower RSS, `-2.5 %` RPS / `+10 µs` `p50` wakeup tail), `Fortunes` (`8` worse: `p99`/`stdev` from ~225 STW pauses at `64 MiB` adaptive floor while beating NativeAOT on RPS and `5.6×–7.2×` lower RSS), and `Plaintext` at `4096` conns (`6` worse, `-3.6 %` RPS).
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
