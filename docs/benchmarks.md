# Benchmarks & Performance Tuning

This page summarizes how **csharpc** compares against .NET 11 NativeAOT (`PublishAot`) and RyuJIT on identical C# programs whose stdout and exit codes match `dotnet run` byte for byte. Full per-benchmark tables and CI run logs live in [`benchmarks/RESULTS.md`](../benchmarks/RESULTS.md).

## Headline Results

| Workload / Metric | csharpc (`-O2`) | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---:|---:|---:|
| **Hello World** (stripped ELF / start-up / peak RSS) | **28 KiB** (`17 KiB` unhardened) / **2.8 ms** / **1.6 MiB** | 1,302 KiB / 10.5 ms / 3.6 MiB | SDK / 145 ms / 23.2 MiB |
| **Interpreter** (stripped ELF / start-up / peak RSS) | **190 KiB** / **13.3 ms** / **3.0 MiB** | 1,641 KiB / 34.6 ms / 9.4 MiB | SDK / 279 ms / 29.4 MiB |
| **24 CI microbenchmarks, x86-64** | Beats JIT **24/24** · beats or ties AOT **23/24** (21 faster, 2 ties) · `234–436 KiB` (`exprtree` `1,823 KiB`) | Faster on 1 test (`matmul`) · `1.3–2.9 MiB` | Loses 24/24 |
| **24 CI microbenchmarks, ARM64** | Beats JIT **23/24** · beats or ties AOT **21/24** (20 faster, 1 tie) · `222–408 KiB` (`exprtree` `1,659 KiB`) | Faster on 3 tests (`matmul`, `quicksort`, `spectralnorm_parallel`) | Loses 23/24 |
| **TechEmpower `Platform`, CLI** (456 metrics) | **212 better, 224 ties, 20 worse** (`95.6 %`) · `15.90 MiB` | Baseline · `16.18 MiB` | — |
| **TechEmpower `Platform`, `PublishAot`** (fork SDK, `51568938590`) | **243 better, 177 ties, 36 worse** (`92.1 %`) · `16.16 MiB` · **`31.4 MiB` idle RSS** · **`318 ms` start-up** | Baseline · `16.17 MiB` · `38.7 MiB` idle RSS · `466 ms` start-up | — |
| **Binary size scaling** (Hello → 247-app median → TechEmpower) | **28 KiB** → **286 KiB** → **15.90 MiB** | 1,302 KiB → 1,338 KiB → 16.18 MiB | — |

Default security hardening stays within measurement noise on `tools/hardening-bench.py`. Passing `--static` links a static-PIE glibc executable of about `740 KiB`.

## ASP.NET Core TechEmpower

Both modes below compile the unmodified ASP.NET Core `Platform` application (`benchmarks/techempower/`, backed by PostgreSQL) across all 7 workloads and 37 load levels, verified with `tfb_verify.py`.

### Standalone CLI vs NativeAOT

- **Errors:** `0` across all `37/37` load levels.
- **Footprint:** Binary `15.90 vs 16.18 MiB`, container image `32.19 vs 32.47 MiB`.
- **Start-up and memory:** Start-up `631 vs 669 ms` (tie), idle RSS `38.5 vs 37.5 MiB`, and run peak RSS **`1.1×–5.9×` lower** with `0` regressions.
- **Build time:** `84 vs 27 s`.
- **Clean sweeps (zero worse metrics):** `Plaintext` (`23/26/0`), `JSON` (`53/20/0`), and `Data updates` (`19/42/0`).

### Drop-in `PublishAot=true` (zero-ILCompiler fork SDK, `51568938590`)

- **Overall:** **243 better, 177 ties, 36 worse** of 456 metrics (`92.1 %`; `+55` more better cells than `50214550289` `188/234/34`), with `0` errors across all `37/37` load levels.
- **Footprint:** Executable `16.16 vs 16.17 MiB` (`better`), container image `32.44 vs 32.45 MiB` (`better`; JIT `125.32 MiB`).
- **Start-up and memory:** Start-up **`318 vs 466 ms`** (`1.47×` faster, `better`; CPU `330 vs 820 ms`, ctx switches `10,060 vs 23,575`), idle RSS **`31.4 vs 38.7 MiB`** (`-7.3 MiB`, `better`; anon `11.5 vs 18.7 MiB`).
- **Build time:** **`76 vs 21 s`** (down `-36.1 %` from `119 s` in `50214550289`).
- **Clean sweeps (zero worse metrics):** `JSON` (`53/20/0`) and `Data updates` (`21/40/0`).

### Additional benchmark suites

TechEmpower `interim` (`51568938590`) achieves **78 better, 34 ties, and 15 worse** out of 127 metrics (`0` errors across `10/10` levels; up from `54/55/18`). Focused micro-suites live in `benchmarks/gc/` (x86-64 default STW `51568945797`: `churn` `1.82 vs 3.91 ms` pause / `665 vs 7,337 µs` max stall, `livebuild` `14 vs 48 ms`, `livemutate` `83 vs 343 ms` / `16.3×` lower pause), `benchmarks/sockets/`, `benchmarks/tls/`, and `benchmarks/wasm/` ([WebAssembly](webassembly.md), [`benchmarks/wasm/RESULTS.md`](../benchmarks/wasm/RESULTS.md)).

## Upstream .NET 11 Parity and Self-Hosting

| Suite | Result | Comparison vs NativeAOT |
|---|---|---|
| Microsoft `Compatibility` corpus ([compatibility.md](compatibility.md)) | **247 / 249 (99.2 %)** | Median **286 vs 1,338 KiB** (smaller on 237/247); compile time `8.9 vs 6.5 s` |
| `dotnet/sdk` `PublishAot` (`tests/sdk-publish-aot.sh`) | **34 / 34 (100 %)** | Separate `.dbg` split, analyzers, TFM diagnostics, and `NativeLib` |
| `dotnet/runtime` `src/tests/nativeaot/` (`tools/m8-aot-suite/`) | **32 / 32 (100 %)** | Median **361 vs 1,716 KiB**; publish time `19.8 vs 11.5 s` |
| `dotnet/runtime` `TrimmingTests` (`tools/m8-libs-aot-suite/`) | **59 / 59 (100 %)** across 25 libs | **58 / 59** smaller; median **1,485 vs 2,455 KiB**; publish time `43.3 vs 9.7 s` |
| Zero-ILCompiler fork SDK (`tests/dotnet-fork.sh`) | **58 / 58 (100 %)** | Zero `ILCompiler` or NativeAOT pack downloads |
| Self-hosting & Roslyn closure (`Bootstrap` CI) | Green at `-O0` and `-O2` | Self-compile at `-O2` runs `3.09×` faster than `-O0`; `IlRoslynHostApp` matches `dotnet run` |
| Differential & conformance ([testing.md](testing.md)) | 100 % green on 5 CI platforms | **1,127** samples, **453** conformance (`195` + `258`), and **15** real programs |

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
