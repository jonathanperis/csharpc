# Benchmarks & Performance Tuning

This page summarizes how **csharpc** compares against .NET 11 NativeAOT (`PublishAot`) and RyuJIT on identical C# programs whose stdout and exit codes match `dotnet run` byte for byte. Full per-benchmark tables and CI run logs live in [`benchmarks/RESULTS.md`](../benchmarks/RESULTS.md).

## Headline Results

| Workload / Metric | csharpc (`-O2`) | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---:|---:|---:|
| **Hello World** (stripped ELF / start-up / peak RSS) | **28 KiB** (`17 KiB` unhardened) / **2.8 ms** / **1.6 MiB** | 1,302 KiB / 10.5 ms / 3.6 MiB | SDK / 145 ms / 23.2 MiB |
| **Interpreter** (stripped ELF / start-up / peak RSS) | **190 KiB** / **13.3 ms** / **3.0 MiB** | 1,641 KiB / 34.6 ms / 9.4 MiB | SDK / 279 ms / 29.4 MiB |
| **24 CI microbenchmarks, x86-64** | Beats JIT **24/24** · beats or ties AOT **24/24** (23 faster, 1 tie, **0 losses**) · `239–456 KiB` (`exprtree` `1,857 KiB`) | Loses 23/24 (1 tie) · `1.3–2.9 MiB` | Loses 24/24 |
| **24 CI microbenchmarks, ARM64** | Beats JIT **23/24** · beats AOT **20/24** (4 losses: `asyncfanout`, `quicksort`, `spectralnorm`, `spectralnorm_parallel`; `matmul` won) · `226–426 KiB` (`exprtree` `1,691 KiB`) | Faster on 4 tests | Loses 23/24 |
| **TechEmpower `Platform`, CLI** (456 metrics) | **212 better, 224 ties, 20 worse** (`95.6 %`) · `15.90 MiB` | Baseline · `16.18 MiB` | — |
| **TechEmpower `Platform`, `PublishAot`** (fork SDK, `51881647095`) | **219 better, 226 ties, 11 worse** (`97.6 %`) · `16.24 MiB` · **`31.2 MiB` idle RSS** · `457 ms` start-up (tie) | Baseline · `16.17 MiB` · `38.6 MiB` idle RSS · `445 ms` start-up | — |
| **TechEmpower `Platform`, PGO** (fork SDK, `51881652145`) | **174 better, 270 ties, 12 worse** (`97.4 %`) · **`15.74 MiB`** · **`30.8 MiB` idle RSS** · **`428 ms` start-up** · `Plaintext 19/30/0` | Baseline · `16.17 MiB` · `38.6 MiB` idle RSS · `445 ms` start-up | — |
| **Binary size scaling** (Hello → 247-app median → TechEmpower) | **28 KiB** → **286 KiB** → **15.90 MiB** CLI / `16.24 MiB` `PublishAot` / **15.74 MiB** PGO | 1,302 KiB → 1,338 KiB → 16.18 MiB (CLI) / 16.17 MiB (`PublishAot`) | — |

Default security hardening stays within measurement noise on `tools/hardening-bench.py`. Passing `--static` links a static-PIE glibc executable of about `740 KiB`.

## ASP.NET Core TechEmpower

Both modes below compile the unmodified ASP.NET Core `Platform` application (`benchmarks/techempower/`, backed by PostgreSQL) across all 7 workloads and 37 load levels, verified with `tfb_verify.py`.

### Standalone CLI vs NativeAOT

- **Errors:** `0` across all `37/37` load levels.
- **Footprint:** Binary `15.90 vs 16.18 MiB`, container image `32.19 vs 32.47 MiB`.
- **Start-up and memory:** Start-up `631 vs 669 ms` (tie), idle RSS `38.5 vs 37.5 MiB`, and run peak RSS **`1.1×–5.9×` lower** with `0` regressions.
- **Build time:** `84 vs 27 s`.
- **Clean sweeps (zero worse metrics):** `Plaintext` (`23/26/0`), `JSON` (`53/20/0`), and `Data updates` (`19/42/0`).

### Drop-in `PublishAot=true` (zero-ILCompiler fork SDK, `51881647095`)

- **Overall:** **219 better, 226 ties, 11 worse** of 456 metrics (`97.6 %`; worse cells cut from `36` in `51568938590` to `11`, **`-69.4 %`**), with `0` errors across all `37/37` load levels and `1.23×–8.97×` lower load-level peak RSS (`37/37` better, `0` worse; `run` peak RSS `1.46×–5.52×` lower, `7/7` better).
- **Footprint:** Executable `16.24 vs 16.17 MiB`, container image `32.52 vs 32.45 MiB` (JIT `125.32 MiB`).
- **Start-up and memory:** Start-up `457 vs 445 ms` (tie; CPU `480 vs 790 ms`, ctx switches `10,070 vs 20,413`), idle RSS **`31.2 vs 38.6 MiB`** (`-7.4 MiB`, `better`; anon `11.3 vs 18.6 MiB`).
- **Build time:** `91 vs 26 s` cold (default `-O2`; default project-local `obj/` two-tier cache cuts warm unchanged `Platform` rebuilds to `1.1–1.7 s` standalone / `0.85 s` `--ilc`, and 1-line edits reuse `8/12` partitions — [ADR 0028](adr/0028-object-cache-and-compile-scaling.md)).
- **Clean sweeps (zero worse metrics):** `JSON` (`61/12/0`), `Single query` (`48/25/0`, down from `16` worse), `Data updates` (`19/42/0`), and `Cached queries` (`16/45/0`). `Fortunes` halved (`8 -> 4` worse, `43/26/4`); `Plaintext` `15/32/2`; `Multiple queries` `16/43/2`.
- *(Note: the `51881647095` `report` job exited `1` solely due to a transient Docker build failure on the `interim` JIT image; all `csharpc` builds, verifications, and measurements succeeded.)*

### Drop-in `PublishAot=true` with 2-pass LLVM PGO (`51881652145`, `14/14` `SUCCESS`)

- **Overall:** **174 better, 270 ties, 12 worse** of 456 metrics (`97.4 %`), with `0` errors across all `37/37` load levels and `7/7` `run` peak RSS wins (`1.44×–5.65×` lower; load-level peak RSS `33` better, `4` tie, `0` worse, up to **`9.19×`** lower).
- **Deployment (`4 better, 0 ties, 1 worse`):** Start-up **`428 vs 445 ms`** (`better`), idle RSS **`30.8 vs 38.6 MiB`** (`-7.8 MiB`, `better`), executable **`15.74 vs 16.17 MiB`** (`better`), container image **`32.03 vs 32.45 MiB`** (`better`), build time `273 vs 34 s` (`gen 142 + train 16 + merge 0 + use 115`, `48,021 reqs / 16.0 s`, `21.1 MB` `.profdata`).
- **Clean sweeps (zero worse metrics):** **`Plaintext` (`19/30/0` — `1024c` p50 `0.42 vs 6.69 ms`)**, `JSON` (`22/51/0`), `Single query` (`23/50/0`), and `Data updates` (`20/41/0`).

### Additional benchmark suites

TechEmpower `interim` achieves **70 better, 38 ties, 19 worse** of 127 metrics on default (`51881647095`, executable `9.39 vs 8.96 MiB`, build `61 vs 16 s`) and **96 better, 15 ties, 16 worse** (`+26` wins, executable `9.16 vs 8.96 MiB`, `+0.20 MiB` vs NativeAOT, container `25.44 vs 25.24 MiB`, build `117 vs 12 s`) with 2-pass PGO (`51881652145`, `0` errors across `10/10` levels). Focused micro-suites live in `benchmarks/gc/` (x86-64 default STW `51881642354`: `churn` `2.14 vs 4.85 ms` pause / **`339 vs 6,724 µs`** max stall, `livebuild` `21 vs 50 ms` / `5,670 vs 35,928 µs`, `livemutate` `116 vs 316 ms` / **`33.12 vs 234.33 ms`** pause), `benchmarks/sockets/`, `benchmarks/tls/`, and `benchmarks/wasm/` ([WebAssembly](webassembly.md), [`benchmarks/wasm/RESULTS.md`](../benchmarks/wasm/RESULTS.md)).

## Upstream .NET 11 Parity and Self-Hosting

| Suite | Result | Comparison vs NativeAOT |
|---|---|---|
| Microsoft `Compatibility` corpus ([compatibility.md](compatibility.md)) | **247 / 249 (99.2 %)** | Median **286 vs 1,338 KiB** (smaller on 237/247); compile time `8.9 vs 6.5 s` |
| `dotnet/sdk` `PublishAot` (`tests/sdk-publish-aot.sh`) | **34 / 34 (100 %)** | Separate `.dbg` split, analyzers, TFM diagnostics, and `NativeLib` |
| `dotnet/runtime` `src/tests/nativeaot/` (`tools/m8-aot-suite/`) | **32 / 32 (100 %)** | Median **361 vs 1,716 KiB**; publish time `19.8 vs 11.5 s` |
| `dotnet/runtime` `TrimmingTests` (`tools/m8-libs-aot-suite/`) | **59 / 59 (100 %)** across 25 libs | **58 / 59** smaller; median **1,485 vs 2,455 KiB**; publish time `43.3 vs 9.7 s` |
| Zero-ILCompiler fork SDK (`tests/dotnet-fork.sh`) | **58 / 58 (100 %)** | Zero `ILCompiler` or NativeAOT pack downloads |
| Self-hosting & Roslyn closure (`Bootstrap` CI) | Green at `-O0` and `-O2` | Self-compile at `-O2` runs `3.09×` faster than `-O0`; `IlRoslynHostApp` matches `dotnet run` |
| Differential & conformance ([testing.md](testing.md)) | 100 % green on 5 CI platforms | **1,175** samples, **453** conformance (`195` + `258`), and **15** real programs |

## Running Benchmarks and Tuning

Run the benchmark suite locally against your installed `.NET 11` SDK:

```bash
benchmarks/run.sh                    # csharpc vs .NET JIT vs NativeAOT (verified output)
benchmarks/instructions.sh           # deterministic instruction counts (valgrind)
```

When tuning your own builds, these flags have the biggest impact:

- **Optimization level (`-O2`, `-O3`, `-Os`, `-Oz`):** `-O2` is the default and turns on both runtime LTO and escape-analysis stack allocation. Try `-O3` for tight compute kernels such as `matmul`, or `-Os` / `-Oz` (MSBuild `OptimizationPreference=Size`) when you want smaller BCL-heavy binaries.
- **Target CPU (`--cpu`):** Pass `--cpu <name>` (or MSBuild `IlcInstructionSet`, for example `x86-64-v3`) to unlock wider vector instructions. For [reproducible builds](testing.md#reproducible-builds), pin `--cpu x86-64-v2` on x86-64 or `--cpu generic` on ARM64.
- **Shared generics (`--shared-generics`):** On by default for reference types to keep binary size down. Pass `--no-shared-generics` if you want to measure full monomorphization for every instantiation.
- **GC mode (`--gc-nursery`, `--gc-concurrent`):** The default conservative stop-the-world mark-sweep collector keeps RSS low. Opt into `--gc-nursery` (a 512-byte card-marking generational nursery) for allocation-heavy services that need shorter pauses, or `--gc-concurrent` for concurrent marking. Note that concurrent marking cannot be combined with the nursery or WebAssembly (`wasm32-wasip1`/`wasm32-wasip2`).
- **Hardening overhead:** Default hardening has negligible cost. Enabling `--hardening max` adds CET / BTI+PAC and Spectre v1 SLH at roughly `+8–16 %` on call-heavy workloads; see [Security cost](security.md#cost).

For the honest list of where `csharpc` still trails NativeAOT (notably compile time and a handful of wake-up-sensitive paths), see [Current Trade-Offs](capabilities.md#current-trade-offs).
