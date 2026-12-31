# Benchmark results

csharpc against .NET 11 RyuJIT and NativeAOT on identical C# sources (`benchmarks/programs/*.cs`). Every
binary's output must be **byte-identical** to `dotnet run` (`benchmarks/run.sh` flags `MISMATCH` otherwise).
Hosted runners vary a few percent in wall time: compare engines within a run, or compare deterministic
instruction counts (`benchmarks/instructions.sh`, valgrind).

## CI results (clean hosted runners, 2026-12-30)

From the `Benchmarks` workflow run [52791154207](https://github.com/jonathanperis/csharpc/actions/runs/52791154207)
on PR `#1358` (`47ee6939`, merged to `main` as `1df9f2dd`; `ubuntu-24.04` AMD EPYC 7763 and
`ubuntu-24.04-arm` Neoverse-N2 with `PR_SVE_GET_VL: 16`, 4 vCPUs each; best of 5; `wall/CPU` in ms;
24 programs including `asyncpool`, `exprtree`, `linqagg`, `sbops`).

- **x86-64 (-O2 CPU, 24 programs):** Beats .NET JIT on **24/24**; beats NativeAOT on **23**, ties (±2 %) on
  **1** (`mandelbrot_parallel`: `1,333 vs 1,343 ms`), loses **0** (`24/24` raw wall & CPU wins). Stripped sizes:
  `239–468 KiB` (`exprtree`: `1,865 KiB`) vs `1,301–2,922 KiB` NativeAOT.
- **arm64 (-O2 CPU, 24 programs):** Beats .NET JIT on **23/24** (loses `exprtree`: `52/49 vs 48/45`, while
  beating NativeAOT `52/49 vs 71/68`); beats NativeAOT on **20**, ties (±2 %) on **4**
  (`asyncfanout`: `271 vs 266 ms`, `quicksort`: `301 vs 305 ms`, `spectralnorm`: `136 vs 138 ms`,
  `spectralnorm_parallel`: `537 vs 547 ms`), loses **0** (**24/24** raw wall wins vs NativeAOT). Stripped
  sizes: `227–435 KiB` (`exprtree`: `1,688 KiB`) vs `1,353–3,030 KiB` NativeAOT.

### x86-64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 148/534 | 149/539 | 292/753 | 166/590 | 6229 | 284 | 1492 |
| asyncpool | 265/262 | 255/252 | 589/628 | 409/407 | 6051 | 348 | 1480 |
| binarytrees | 103/100 | 104/101 | 277/277 | 192/188 | 4863 | 243 | 1305 |
| churn | 81/79 | 84/81 | 236/234 | 191/189 | 4810 | 239 | 1309 |
| exprtree | 50/48 | 49/46 | 57/54 | 69/67 | 26799 | 1865 | 2922 |
| fannkuchredux | 177/174 | 177/174 | 254/252 | 215/212 | 4962 | 243 | 1309 |
| fasta | 151/149 | 149/147 | 212/209 | 208/207 | 4795 | 239 | 1305 |
| fib | 50/48 | 50/48 | 142/139 | 86/84 | 4741 | 239 | 1305 |
| fileio | 426/423 | 426/423 | 655/665 | 480/478 | 8775 | 468 | 1648 |
| linqagg | 70/67 | 69/67 | 353/441 | 99/97 | 6847 | 325 | 1351 |
| listsort | 180/177 | 178/175 | 232/227 | 271/269 | 5151 | 248 | 1313 |
| mandelbrot | 107/104 | 106/104 | 140/136 | 110/107 | 4840 | 239 | 1305 |
| mandelbrot_parallel | 352/1333 | 353/1331 | 400/1427 | 357/1343 | 5092 | 260 | 1512 |
| matmul | 64/62 | 64/62 | 94/91 | 67/65 | 5573 | 267 | 1309 |
| nbody | 337/334 | 336/333 | 411/408 | 365/362 | 5695 | 267 | 1305 |
| output | 993/990 | 999/997 | 2432/2485 | 2446/2444 | 5615 | 267 | 1309 |
| quicksort | 441/438 | 440/438 | 570/568 | 455/452 | 4969 | 239 | 1305 |
| sbops | 92947/92929 | 93342/93330 | 176656/176689 | 150010/150003 | 5495 | 268 | 1321 |
| shapes | 97/94 | 98/95 | 290/290 | 244/245 | 5581 | 268 | 1309 |
| sieve | 51/49 | 48/45 | 110/107 | 69/67 | 4820 | 239 | 1301 |
| spectralnorm | 90/88 | 90/88 | 169/163 | 139/136 | 5523 | 267 | 1309 |
| spectralnorm_parallel | 125/444 | 123/447 | 452/1472 | 288/1043 | 5832 | 288 | 1512 |
| strbuild | 76/73 | 76/73 | 122/120 | 100/98 | 5365 | 278 | 1309 |
| wordfreq | 61/59 | 61/58 | 123/119 | 84/81 | 5289 | 263 | 1330 |

### arm64

Times are wall/CPU (user+sys) in ms, best of 5.

| benchmark | csharpc -O2 | csharpc -O3 | .NET JIT | NativeAOT | csharpc compile (ms) | csharpc size (KiB, stripped) | NativeAOT size (KiB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| asyncfanout | 79/271 | 80/272 | 162/387 | 87/266 | 8373 | 272 | 1548 |
| asyncpool | 292/289 | 290/287 | 727/754 | 449/446 | 5550 | 336 | 1548 |
| binarytrees | 134/131 | 134/132 | 283/281 | 184/180 | 4244 | 227 | 1353 |
| churn | 114/111 | 114/111 | 243/240 | 146/144 | 4380 | 235 | 1353 |
| exprtree | 52/49 | 52/49 | 48/45 | 71/68 | 22992 | 1688 | 3030 |
| fannkuchredux | 137/134 | 137/134 | 191/189 | 155/152 | 4412 | 235 | 1353 |
| fasta | 101/98 | 101/99 | 158/156 | 129/127 | 4439 | 227 | 1353 |
| fib | 36/34 | 37/34 | 93/91 | 56/54 | 4360 | 235 | 1353 |
| fileio | 407/356 | 403/346 | 583/584 | 422/404 | 7914 | 435 | 1740 |
| linqagg | 68/66 | 63/61 | 327/400 | 89/86 | 5825 | 293 | 1419 |
| listsort | 129/126 | 130/127 | 184/183 | 195/192 | 4673 | 240 | 1353 |
| mandelbrot | 93/90 | 93/90 | 148/145 | 122/120 | 4371 | 227 | 1353 |
| mandelbrot_parallel | 263/994 | 263/994 | 311/1093 | 273/1027 | 4338 | 252 | 1612 |
| matmul | 47/45 | 48/45 | 71/68 | 48/46 | 4987 | 251 | 1353 |
| nbody | 345/342 | 348/345 | 465/463 | 437/435 | 4998 | 251 | 1353 |
| output | 565/564 | 568/558 | 1648/1682 | 1504/1501 | 4857 | 251 | 1353 |
| quicksort | 304/301 | 301/299 | 432/430 | 308/305 | 4305 | 235 | 1353 |
| sbops | 114673/114661 | 117060/117053 | 239115/239141 | 234040/234043 | 4791 | 252 | 1353 |
| shapes | 82/79 | 81/78 | 200/196 | 164/161 | 5096 | 248 | 1353 |
| sieve | 53/51 | 53/50 | 98/95 | 90/88 | 4421 | 227 | 1353 |
| spectralnorm | 139/136 | 138/136 | 165/162 | 140/138 | 4858 | 251 | 1353 |
| spectralnorm_parallel | 146/537 | 144/537 | 330/982 | 153/547 | 5197 | 268 | 1612 |
| strbuild | 64/61 | 63/60 | 104/99 | 68/65 | 4758 | 253 | 1353 |
| wordfreq | 58/55 | 54/52 | 133/128 | 75/73 | 4955 | 251 | 1418 |

### GC (x86-64, default STW, 4 threads, median of 3)

From the same `Benchmarks` run (`52791154207`, stripped `316,848 B` vs NativeAOT `1,394,880 B`):

| phase | csharpc wall / pause (ms) | csharpc max stall (µs) | NativeAOT wall / pause (ms) | NativeAOT max stall (µs) |
|---|---:|---:|---:|---:|
| churn | **106 / 2.19** | **955** | 115 / 21.94 | 6,358 |
| livebuild | **22 / 6.21** | **6,485** | 39 / 20.41 | 10,226 |
| livemutate | **119 / 35.56** | **18,868** | 455 / 370.68 | 37,368 |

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

- **ARM64 microbenchmarks (`52791154207`):** x86-64 sweeps **24/24** vs both `.NET 11 JIT` and NativeAOT (`23` faster, `1` tie, **`0` losses**). ARM64 now sweeps **`24/24` raw wall wins** and **`20` faster / `4` ties / `0` losses** on CPU vs NativeAOT (`asyncfanout` `271 vs 266 ms`, `quicksort` `301 vs 305 ms`, `spectralnorm` `136 vs 138 ms`, `spectralnorm_parallel` `537 vs 547 ms`), with `exprtree` (`49 vs 45 ms` CPU) as the single remaining loss vs `.NET 11 JIT` (still beating NativeAOT `49 vs 68 ms`).
- **Explicit safety checks & FP ordering:** Explicit null checks stay by design for predictable semantics and security ([security.md](../docs/security.md)); strict IEEE-754 `-force-ordered-reductions` (`CSHARPC_ORDERED_REDUCTIONS=0` to disable) vectorizes ordered FP reductions without reassociation.
- **Compile time:** Large framework-IL apps still compile slower than NativeAOT (`91 vs 26 s` CI TechEmpower `PublishAot` / `80.6 s` cold on 3-core host after Wave 9A, `273 vs 34 s` with 2-pass PGO; `8.9 vs 6.5 s` Compatibility median). Project and MSBuild builds default to a project-local `obj/` two-tier cache (`--no-cache` / `CsharpcUseCache=false` opts out), bringing warm unchanged `Platform` rebuilds down to `1.1–1.7 s` standalone and `0.85 s` under `--ilc` ([ADR 0028](adr/0028-object-cache-and-compile-scaling.md)).
- **Remaining TechEmpower gaps (`51881647095`):** `11` worse of `456` (`Fortunes` `4`, `Deployment` `3`, `Plaintext` `2`, `Multiple queries` `2`; `Single query`, `JSON`, `Data updates`, and `Cached queries` all `0` worse). With PGO (`51881652145`), `Plaintext` clears to `0` worse and `Deployment` improves to `4/0/1`, while `Multiple queries` (`7`), `Fortunes` (`3`), `Cached queries` (`1`), and build time (`1`) remain.
- **Opt-in GC and PGO modes:** Default collector is conservative STW mark-sweep with `CSRT_MT_REF_BITMAP`, Linux `MADV_HUGEPAGE` ([ADR 0029](adr/0029-precise-methodtable-bitmaps.md)), and a `64 GiB` native virtual arena (`benchmarks/gc/RESULTS.md`). `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md): `0.4 ms` `1T` / `7.3 ms` `4T` pause at `4 GiB`), `--gc-nursery` ([ADR 0004](adr/0004-memory-management.md): `1.33 ms` `1T` `4 GiB` minor max), and PGO/BOLT ([ADR 0027](adr/0027-pgo-and-layout.md)) remain opt-in.

## Reproduce

```bash
export PATH=$HOME/.dotnet11:$PATH
RUNS=5 benchmarks/run.sh            # all (NO_AOT=1 skips NativeAOT)
benchmarks/run.sh strbuild          # single benchmark
benchmarks/gc/gc.sh                 # GC suite (GC_BENCH_RUNS, NO_AOT=1)
```
