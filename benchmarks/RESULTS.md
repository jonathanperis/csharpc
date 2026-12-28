# Benchmark results

csharpc against .NET 11 RyuJIT and NativeAOT on identical C# sources (`benchmarks/programs/*.cs`). Every
binary's output must be **byte-identical** to `dotnet run` (`benchmarks/run.sh` flags `MISMATCH` otherwise).
Hosted runners vary a few percent in wall time: compare engines within a run, or compare deterministic
instruction counts (`benchmarks/instructions.sh`, valgrind).

## CI results (clean hosted runners, 2026-12-26)

From the `Benchmarks` workflow run [51881642354](https://github.com/jonathanperis/csharpc/actions/runs/51881642354)
on `main` at `87cca083` (`ubuntu-24.04` and `ubuntu-24.04-arm`, 4 vCPUs each; best of 5; `wall/CPU` in ms;
24 programs including `asyncpool`, `exprtree`, `linqagg`, `sbops`).

- **x86-64 (-O2 CPU, 24 programs):** Beats .NET JIT on **24/24**; beats NativeAOT on **23**, ties (±2 %) on
  **1** (`mandelbrot_parallel`: `964 vs 980 ms`), loses **0**. Stripped sizes: `239–456 KiB`
  (`exprtree`: `1,857 KiB`) vs `1,301–2,922 KiB` NativeAOT.
- **arm64 (-O2 CPU, 24 programs):** Beats .NET JIT on **23/24** (loses `exprtree`: `53/51 vs 49/46`, while
  beating NativeAOT `53/51 vs 70/67`); beats NativeAOT on **20**, ties (±2 %) on **0**, loses **4**
  (`asyncfanout`, `quicksort`, `spectralnorm`, `spectralnorm_parallel`; `matmul` won `45 vs 46 ms`). Stripped
  sizes: `226–426 KiB` (`exprtree`: `1,691 KiB`) vs `1,353–3,030 KiB` NativeAOT.

### x86-64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 105/363 | 103/368 | 155/448 | 116/397 | 11787 | 276 | 1492 |
| asyncpool | 167/164 | 169/166 | 429/455 | 270/268 | 4272 | 340 | 1480 |
| binarytrees | 84/81 | 81/79 | 337/334 | 247/245 | 3404 | 243 | 1305 |
| churn | 88/85 | 73/69 | 156/153 | 135/132 | 3463 | 239 | 1309 |
| exprtree | 32/28 | 31/29 | 35/33 | 74/72 | 19168 | 1857 | 2922 |
| fannkuchredux | 164/162 | 164/162 | 201/198 | 172/169 | 3344 | 243 | 1309 |
| fasta | 116/113 | 119/117 | 157/153 | 138/136 | 3337 | 239 | 1305 |
| fib | 37/35 | 37/35 | 79/77 | 64/62 | 3339 | 239 | 1305 |
| fileio | 495/284 | 477/280 | 582/409 | 521/332 | 6133 | 456 | 1648 |
| linqagg | 56/54 | 56/54 | 298/365 | 78/76 | 4736 | 324 | 1351 |
| listsort | 151/149 | 150/148 | 185/183 | 208/205 | 3574 | 247 | 1313 |
| mandelbrot | 73/71 | 72/70 | 95/93 | 76/74 | 3383 | 239 | 1305 |
| mandelbrot_parallel | 258/964 | 253/951 | 299/1062 | 264/980 | 3530 | 256 | 1512 |
| matmul | 35/32 | 36/33 | 55/53 | 42/39 | 3829 | 267 | 1309 |
| nbody | 191/189 | 190/188 | 233/231 | 214/211 | 3963 | 267 | 1305 |
| output | 339/336 | 352/334 | 1001/1039 | 932/913 | 3768 | 267 | 1309 |
| quicksort | 401/398 | 398/395 | 521/520 | 486/484 | 3274 | 243 | 1305 |
| sbops | 124281/124252 | 124590/124579 | 273998/274018 | 275287/275271 | 3692 | 268 | 1321 |
| shapes | 58/55 | 60/57 | 154/151 | 128/125 | 3953 | 267 | 1309 |
| sieve | 71/69 | 71/69 | 116/113 | 93/91 | 3445 | 243 | 1301 |
| spectralnorm | 61/59 | 61/59 | 117/113 | 96/94 | 3861 | 267 | 1309 |
| spectralnorm_parallel | 111/395 | 112/394 | 336/1057 | 193/697 | 4022 | 284 | 1512 |
| strbuild | 63/60 | 58/56 | 93/91 | 73/71 | 3636 | 278 | 1309 |
| wordfreq | 45/42 | 48/46 | 99/96 | 57/55 | 3643 | 263 | 1330 |

### arm64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 81/271 | 79/271 | 155/378 | 80/253 | 10063 | 264 | 1548 |
| asyncpool | 258/255 | 257/254 | 728/756 | 451/449 | 5473 | 328 | 1548 |
| binarytrees | 134/130 | 132/129 | 299/298 | 179/177 | 4277 | 227 | 1353 |
| churn | 115/112 | 114/111 | 231/228 | 151/147 | 4443 | 231 | 1353 |
| exprtree | 53/51 | 53/50 | 49/46 | 70/67 | 22752 | 1691 | 3030 |
| fannkuchredux | 139/136 | 139/136 | 192/189 | 155/152 | 4456 | 231 | 1353 |
| fasta | 102/98 | 101/98 | 159/155 | 129/127 | 4425 | 226 | 1353 |
| fib | 37/34 | 37/34 | 94/91 | 57/55 | 4290 | 231 | 1353 |
| fileio | 473/373 | 483/371 | 687/600 | 528/423 | 7819 | 426 | 1740 |
| linqagg | 69/67 | 64/62 | 330/401 | 90/87 | 6048 | 296 | 1419 |
| listsort | 131/128 | 129/126 | 187/184 | 197/193 | 4726 | 239 | 1353 |
| mandelbrot | 95/93 | 94/92 | 148/145 | 123/120 | 4369 | 226 | 1353 |
| mandelbrot_parallel | 264/994 | 264/994 | 310/1093 | 274/1029 | 4559 | 248 | 1612 |
| matmul | 48/45 | 49/46 | 71/69 | 49/46 | 4851 | 251 | 1353 |
| nbody | 346/343 | 349/346 | 466/464 | 438/435 | 4885 | 251 | 1353 |
| output | 570/567 | 572/563 | 1659/1683 | 1515/1507 | 4876 | 251 | 1353 |
| quicksort | 320/317 | 320/317 | 434/431 | 310/307 | 4455 | 231 | 1353 |
| sbops | 118623/118604 | 116111/116101 | 241571/241594 | 239257/239250 | 4869 | 251 | 1353 |
| shapes | 80/78 | 82/78 | 193/190 | 167/163 | 5116 | 247 | 1353 |
| sieve | 52/49 | 54/49 | 97/95 | 93/90 | 4424 | 227 | 1353 |
| spectralnorm | 146/143 | 146/143 | 165/162 | 141/138 | 4951 | 251 | 1353 |
| spectralnorm_parallel | 156/576 | 156/577 | 360/971 | 153/547 | 5331 | 263 | 1612 |
| strbuild | 63/60 | 64/60 | 102/97 | 71/67 | 4680 | 253 | 1353 |
| wordfreq | 58/55 | 54/52 | 132/127 | 75/73 | 4715 | 251 | 1418 |

### GC (x86-64, default STW, 4 threads, median of 3)

From the same `Benchmarks` run (`51881642354`, stripped `308,224 B` vs NativeAOT `1,394,880 B`):

| phase | csharpc wall / pause (ms) | csharpc max stall (µs) | NativeAOT wall / pause (ms) | NativeAOT max stall (µs) |
|---|---:|---:|---:|---:|
| churn | 110 / **2.14** | **339** | 94 / 4.85 | 6,724 |
| livebuild | **21 / 5.64** | **5,670** | 50 / 9.60 | 35,928 |
| livemutate | **116 / 33.12** | **16,851** | 316 / 234.33 | 91,191 |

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

On `main` on 2026-12-26 (`87cca083` / `8e761da`, run [51881647095](https://github.com/jonathanperis/csharpc/actions/runs/51881647095), 13/14 jobs green — `report` exited `1` solely on a transient `interim` JIT Docker image build failure; `.NET 11.0.101`, `zero_ilcompiler: true`, 3 rounds × 15 s):

- **Overall:** **219 better, 226 ties, 11 worse** of 456 metrics vs NativeAOT (**97.6 %** beating or tying; worse cells cut from `36` in [51568938590](https://github.com/jonathanperis/csharpc/actions/runs/51568938590) to `11`, `-69.4 %`), with zero errors across all 37 load levels, byte-identical verification across all 8 suites, `1.23×–8.97×` lower load-level peak RSS (`37` better, `0` tie, `0` worse), and `1.46×–5.52×` lower `run` peak RSS (`7/7` better).
- **Deployment (`1 better, 1 tie, 3 worse`):** start-up (`457 vs 445 ms`) (tie; CPU `480 vs 790 ms`, ctx switches `10,070 vs 20,413`), idle RSS (`31.2 vs 38.6 MiB`) (`-7.4 MiB`, `better`; anon `11.3 vs 18.6 MiB`), executable (`16.24 vs 16.17 MiB`), container image (`32.52 vs 32.45 MiB`) (JIT `125.32 MiB`), and build time (`91 vs 26 s`).
- **Categories (better / tie / worse):** `Plaintext` 15/32/2 (`4096c`: `2.193M vs 2.070M` RPS), `JSON` 61/12/0, `Single query` 48/25/0 (down from `16` worse), `Multiple queries` 16/43/2, `Fortunes` 43/26/4 (down from `8` worse; peak RSS `99–121 vs 659–665 MiB`), `Data updates` 19/42/0, `Cached queries` 16/45/0 (down from `3` worse).
- **Interim app (`51881647095`):** **70 better, 38 ties, 19 worse** of 127 metrics (`0` errors across `10/10` levels), `deploy` `21.9 vs 27.4 ms` startup (tie) and `15.5 vs 17.9 MiB` idle RSS (`better`; JIT `600 ms` / `52.6 MiB`), `build` `61 vs 16 s`.

**Sub-suites:** `benchmarks/gc/` (`--gc-nursery` and `CSRT_MT_REF_BITMAP` / `MADV_HUGEPAGE`, [ADR 0029](../docs/adr/0029-precise-methodtable-bitmaps.md)), `benchmarks/sockets/` (`s_handoff`, [ADR 0030](../docs/adr/0030-async-handoff-and-socket-io.md)), `benchmarks/tls/`, and `benchmarks/wasm/` ([benchmarks/wasm/RESULTS.md](wasm/RESULTS.md)). See [docs/benchmarks.md](../docs/benchmarks.md) and [docs/capabilities.md](../docs/capabilities.md).

## TechEmpower PGO (ASP.NET Core Platform)

Measured with 2-pass LLVM IR instrumentation PGO (`CSHARPC_PGO=1`, [ADR 0027](../docs/adr/0027-pgo-and-layout.md)) on `87cca083` (`e67fc89`, run [51881652145](https://github.com/jonathanperis/csharpc/actions/runs/51881652145), 14/14 jobs green, `.NET 11.0.101`, `zero_ilcompiler: true`, 3 rounds × 15 s, AMD EPYC 7763):

- **Overall:** **174 better, 270 ties, 12 worse** of 456 metrics vs NativeAOT (**97.4 %** beating or tying), with zero errors across all 37 load levels, byte-identical verification across all 8 suites, `7/7` `run` peak RSS wins (`1.44×–5.65×` lower), and load-level peak RSS `33` better, `4` tie, `0` worse (up to `9.19×` lower).
- **Deployment (`4 better, 0 ties, 1 worse`):** start-up (`428 vs 445 ms`) (`better`), idle RSS (`30.8 vs 38.6 MiB`) (`-7.8 MiB`, `better`), executable (`15.74 vs 16.17 MiB`) (`better`), container image (`32.03 vs 32.45 MiB`) (`better`), and build time (`273 vs 34 s` = `gen 142 + train 16 + merge 0 + use 115`; trained on `48,021 reqs` in `16.0 s`, `21.1 MB` `.profdata`).
- **Categories (better / tie / worse):** `Plaintext` **19/30/0** (clean sweep; `1024c` p50 `0.42 vs 6.69 ms`, avg `1.14 vs 5.49 ms`), `JSON` 22/51/0, `Single query` 23/50/0, `Multiple queries` 20/34/7, `Fortunes` 34/36/3 (peak RSS `106–118 vs 659–665 MiB`), `Data updates` 20/41/0, `Cached queries` 32/28/1.
- **Interim app (`51881652145`):** **96 better, 15 ties, 16 worse** of 127 metrics (`+26` wins vs default `51881647095`; `0` errors across `10/10` levels), executable `9.16 vs 8.96 MiB`, container `25.44 vs 25.24 MiB`, idle RSS `15.3 vs 17.8 MiB`, build `117 vs 12 s`.

## Size, start-up, memory and compile time

**Binary size (historical pre-hardening / pre-CoreLib-IL baseline, 2026-10-22)** — do not compare directly against the 2026-12-26 hardened CI table above (`239–456 KiB`; measured via `tools/startup.py` and `tools/maxrss.c`):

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

- **ARM64 microbenchmarks (`51881642354`):** x86-64 now sweeps **24/24** vs both `.NET 11 JIT` and NativeAOT (`23` faster, `1` tie, `0` losses). On ARM64, `matmul` closed (`45 vs 46 ms`), leaving 4 narrow losses vs NativeAOT (`asyncfanout` `271 vs 253 ms`, `quicksort` `317 vs 307 ms`, `spectralnorm` `143 vs 138 ms`, `spectralnorm_parallel` `576 vs 547 ms`) and `exprtree` vs JIT (`51 vs 46 ms`).
- **Explicit safety checks & FP ordering:** Explicit null checks stay by design for predictable semantics and security ([security.md](../docs/security.md)); strict IEEE-754 `-force-ordered-reductions` (`CSHARPC_ORDERED_REDUCTIONS=0` to disable) vectorizes ordered FP reductions without reassociation.
- **Compile time:** Large framework-IL apps still compile slower than NativeAOT (`91 vs 26 s` TechEmpower `PublishAot`, `273 vs 34 s` with 2-pass PGO; `8.9 vs 6.5 s` Compatibility median), even with ReadyToRun, cached CoreLib IL, canonical shared generics ([ADR 0026](../docs/adr/0026-shared-generics.md)), Cold `llc` rebalancing, and opt-in `--cache-dir` ([ADR 0028](../docs/adr/0028-object-cache-and-compile-scaling.md)).
- **Remaining TechEmpower gaps (`51881647095`):** `11` worse of `456` (`Fortunes` `4`, `Deployment` `3`, `Plaintext` `2`, `Multiple queries` `2`; `Single query`, `JSON`, `Data updates`, and `Cached queries` all `0` worse). With PGO (`51881652145`), `Plaintext` clears to `0` worse and `Deployment` improves to `4/0/1`, while `Multiple queries` (`7`), `Fortunes` (`3`), `Cached queries` (`1`), and build time (`1`) remain.
- **Opt-in GC and PGO modes:** Default collector is conservative STW mark-sweep with `CSRT_MT_REF_BITMAP` and Linux `MADV_HUGEPAGE` ([ADR 0029](../docs/adr/0029-precise-methodtable-bitmaps.md)); `--gc-concurrent` ([ADR 0020](../docs/adr/0020-concurrent-marking.md)), `--gc-nursery` ([ADR 0004](../docs/adr/0004-memory-management.md)), and PGO/BOLT ([ADR 0027](../docs/adr/0027-pgo-and-layout.md)) remain opt-in.

## Reproduce

```bash
export PATH=$HOME/.dotnet11:$PATH
RUNS=5 benchmarks/run.sh            # all (NO_AOT=1 skips NativeAOT)
benchmarks/run.sh strbuild          # single benchmark
benchmarks/gc/gc.sh                 # GC suite (GC_BENCH_RUNS, NO_AOT=1)
```
