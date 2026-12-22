# Benchmarks & Performance Tuning

Measured comparisons of **csharpc** against .NET 11 NativeAOT (`PublishAot`) and RyuJIT on identical C# sources with byte-identical outputs verified against `dotnet run`. Full timestamped CI runs and per-benchmark tables live in [`benchmarks/RESULTS.md`](../benchmarks/RESULTS.md).

## Headline Results

| Workload / Metric | csharpc (`-O2`) | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---:|---:|---:|
| **Hello World** (stripped ELF / start-up / peak RSS) | **28 KiB** (`17 KiB` unhardened) / **2.8 ms** / **1.6 MiB** | 1,302 KiB / 10.5 ms / 3.6 MiB | SDK / 145 ms / 23.2 MiB |
| **Interpreter** (stripped ELF / start-up / peak RSS) | **190 KiB** / **13.3 ms** / **3.0 MiB** | 1,641 KiB / 34.6 ms / 9.4 MiB | SDK / 279 ms / 29.4 MiB |
| **20 CI microbenchmarks, x86-64** (CPU time / size) | **20/20** vs JIT · **16/20** beat/tie AOT (`13` faster, `3` tie) · `11–161 KiB` | Faster on `asyncfanout`, `fileio`, `matmul`, `spectralnorm_parallel` · `1.3–1.6 MiB` | Loses 20/20 |
| **20 CI microbenchmarks, ARM64** (CPU time / size) | **20/20** vs JIT · **14/20** faster than AOT · `~28–130 KiB` (4 KiB sep) | Faster on 6 tests (`asyncfanout`, `fileio`, `quicksort`, `shapes`, `spectralnorm*`) | Loses 20/20 |
| **TechEmpower `Platform`, CLI** (456 metrics) | **212 better / 224 ties / 20 worse** (`95.6 %`) · `15.90 MiB` | Baseline · `16.18 MiB` | — |
| **TechEmpower `Platform`, `PublishAot`** (fork SDK) | **188 better / 234 ties / 34 worse** (`92.5 %`) · `16,968,232 B` | Baseline · `16,969,400 B` | — |
| **Binary size scaling** (Hello → `247`-app median → TechEmpower) | **28 KiB** → **286 KiB** → **15.90 MiB** | 1,302 KiB → 1,338 KiB → 16.18 MiB | — |

Default security hardening sits within noise on `tools/hardening-bench.py`; `--static` emits a static-PIE glibc binary at ~`740 KiB`.

## ASP.NET Core TechEmpower

Unmodified ASP.NET Core `Platform` (`benchmarks/techempower/`, PostgreSQL, 7 workloads / 37 load levels, verified via `tfb_verify.py`):

- **CLI vs NativeAOT:** `0` errors across `37/37` levels; container `32.19 vs 32.47 MiB`; start-up `631 vs 669 ms` (tie); idle RSS `38.5 vs 37.5 MiB`; run peak RSS **`1.1×–5.9×` lower** (`0` regressions); build `84 vs 27 s`. Zero worse metrics on `Plaintext` (`23/26/0`), `JSON` (`53/20/0`), and `Data updates` (`19/42/0`).
- **Drop-in `PublishAot=true` (zero-ILCompiler fork SDK):** `0` errors across `37/37` levels; container `32.46 vs 32.47 MiB`; start-up `641 vs 573 ms` (tie); idle RSS `39.0 vs 37.6 MiB`; run peak RSS **`1.2×–5.7×` lower** (`0` regressions); build `119 vs 33 s`. Zero worse metrics on `Plaintext` (`14/35/0`), `JSON` (`25/48/0`), and `Data updates` (`20/41/0`).
- **Additional suites:** TechEmpower `interim` hits **54/55/18** of 127 metrics (`0` errors, RPS `5` better / `5` ties / `0` worse). Sub-suites live in `benchmarks/gc/` (`--gc-nursery` cuts pauses `3.2×–11.5×` on `gclatency.cs`), `benchmarks/sockets/`, and `benchmarks/tls/`.

## Upstream .NET 11 Parity and Self-Hosting

| Suite | Verdict | Key Comparison vs NativeAOT |
|---|---|---|
| Microsoft `Compatibility` corpus ([18-compatibility.md](18-compatibility.md)) | **247 / 249 (99.2 %)** | Median **286 vs 1,338 KiB** (`237/247` smaller); compile `8.9 vs 6.5 s` |
| `dotnet/sdk` `PublishAot` (`tests/sdk-publish-aot.sh`) | **34 / 34 (100 %)** | Separate `.dbg` split, analyzers, TFM diagnostics, `NativeLib` |
| `dotnet/runtime` `src/tests/nativeaot/` (`tools/m8-aot-suite/`) | **32 / 32 (100 %)** | Median **361 vs 1,716 KiB**; publish `19.8 vs 11.5 s` |
| `dotnet/runtime` `TrimmingTests` (`tools/m8-libs-aot-suite/`) | **59 / 59 (100 %)** across 25 libs | **58 / 59** smaller; median **1,485 vs 2,455 KiB**; publish `43.3 vs 9.7 s` |
| Zero-ILCompiler fork SDK (`tests/dotnet-fork.sh`) | **58 / 58 (100 %)** | Zero `*ilcompiler*`/`*nativeaot*` downloads |
| Self-hosting & Roslyn closure (`Bootstrap` CI) | Green at `-O0` and `-O2` | Self-compile `-O2` `3.09×` faster than `-O0`; `IlRoslynHostApp` matches `dotnet run` |
| Differential & conformance ([05-testing.md](05-testing.md)) | 100 % green (5 CI platforms) | **1,097** samples, **453** conformance (`195` + `258`), **15** real programs |

## Running Benchmarks and Tuning

```bash
benchmarks/run.sh                    # csharpc vs .NET JIT vs NativeAOT (verified output)
benchmarks/instructions.sh           # deterministic instruction counts (valgrind)
```

- **Opt level & size:** `-O2` is default (enables runtime LTO and escape-analysis stack allocation). Use `-O3` for compute kernels (e.g., `matmul`), or `-Os`/`-Oz` (`OptimizationPreference=Size`) to shrink large BCL-heavy binaries.
- **CPU & generics:** Tune vectorization with `--cpu <name>` (MSBuild `IlcInstructionSet`, e.g., `x86-64-v3`); pin `--cpu x86-64-v2` (x86-64) or `generic` (ARM64) for [reproducible builds](05-testing.md#reproducible-builds). `--shared-generics` is on by default for reference types; `--no-shared-generics` monomorphizes all instantiations.
- **GC & hardening:** Default conservative STW mark-sweep minimizes RSS. Opt into `--gc-nursery` (512 B card-marking generational nursery) for allocation-heavy low-pause services, or `--gc-concurrent` for concurrent marking (mutually exclusive with nursery and `wasm32`). `--hardening max` adds CET/BTI+PAC and SLH at ~`+8–16 %` on call-heavy workloads ([17-security.md](17-security.md#cost)).
- **Trade-offs:** Whole-program LLVM optimization compiles slower than NativeAOT and preserves explicit null checks and IEEE FP ordering — see [capabilities.md](capabilities.md#current-trade-offs).
