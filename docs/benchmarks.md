# Benchmarks & Production Proof

Measured comparisons of **csharpc** against .NET 11 NativeAOT (`PublishAot`) and RyuJIT on identical C# sources with **byte-identical** outputs verified against `dotnet run`. Full per-benchmark tables live in [`benchmarks/RESULTS.md`](../benchmarks/RESULTS.md).

## Footprint & Startup

Stripped release builds on Linux x86-64 (`tools/startup.py`, `tools/maxrss.c`; `--static` emits a static-PIE glibc binary at ~`740 KiB`):

| Program | Metric | csharpc | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---|---:|---:|---:|
| **Hello World** | Executable size | **28 KiB** hardened (`17 KiB` unhardened, `32 KiB` CI budget) | 1,302 KiB | — |
| | Median start-up | **2.8 ms** | 10.5 ms | 145 ms |
| | Peak RSS | **1.6 MiB** | 3.6 MiB | 23.2 MiB |
| **Interpreter** (`tests/programs/interpreter`) | Executable size | **190 KiB** | 1,641 KiB | — |
| | Median start-up | **13.3 ms** | 34.6 ms | 279 ms |
| | Peak RSS | **3.0 MiB** | 9.4 MiB | 29.4 MiB |

Default security hardening (Full RELRO, NX, stack canary, `_FORTIFY_SOURCE=3`, stack probe) adds no measurable slowdown on `tools/hardening-bench.py` — see [17-security.md](17-security.md).

## CI Microbenchmarks (20 Programs)

`benchmarks/programs/*.cs` contains **24** programs (**20** in the pinned CI comparison table from run [`39908613283`](https://github.com/jonathanperis/csharpc/actions/runs/39908613283) on `main` at `5bb2c53`, `2026-10-23`, hosted 4-vCPU runners, best of 5):

| Architecture | vs .NET JIT (`-O2` CPU) | vs NativeAOT (`-O2` CPU) | Slower than NativeAOT | Stripped size (`csharpc` vs NativeAOT) |
|---|---|---|---|---|
| **x86-64** | **20 / 20** faster | **16 / 20** beat/tie (`13` faster, `3` tie ±2 %) | `asyncfanout`, `fileio`, `matmul`, `spectralnorm_parallel` | `11–161 KiB` vs `1.3–1.6 MiB` |
| **ARM64** | **20 / 20** faster | **14 / 20** faster | `asyncfanout`, `fileio`, `quicksort`, `shapes`, `spectralnorm`, `spectralnorm_parallel` | `131–213 KiB` at capture; 4 KiB separation later cut ~`80–105 KiB` (hello world `132 -> 28 KiB`, run `40064173548`) |

Full raw wall/CPU timings and `-O3` numbers: [`benchmarks/RESULTS.md`](../benchmarks/RESULTS.md).

## ASP.NET Core TechEmpower (`Platform` & `interim`)

TechEmpower's unmodified ASP.NET Core `Platform` entry (`benchmarks/techempower/`, `57d92fb`, `net11.0`) built against PostgreSQL across **7 workloads / 37 load levels (456 metrics)** and verified byte-identically via `tfb_verify.py` (`pg_stat_statements`), run on 4-vCPU CI runners (`14/14` jobs green in both runs):

| Metric | Standalone `csharpc` CLI (`5f9b4bb4`, run `49681026139`, `2026-12-16`) | Drop-in `dotnet publish -p:PublishAot=true` (zero-ILCompiler SDK, run `50214550289`, `2026-12-18`, `.NET 11.0.101`) |
|---|---|---|
| **Overall vs NativeAOT** | **212 better / 224 ties / 20 worse** (**95.6 %** beat/tie) | **188 better / 234 ties / 34 worse** (**92.5 %** beat/tie) |
| **Errors across 37/37 levels** | **0** | **0** |
| **Executable size** | **15.90 vs 16.18 MiB** | **16,968,232 vs 16,969,400 B** |
| **Container image** | **32.19 vs 32.47 MiB** | **32.46 vs 32.47 MiB** |
| **Start-up time** | **631 vs 669 ms** (tie) | **641 vs 573 ms** (tie) |
| **Idle RSS** | 38.5 vs 37.5 MiB | 39.0 vs 37.6 MiB |
| **Run peak RSS** | **1.1×–5.9×** lower (up to `9.6×` per level; 0 regressions) | **1.2×–5.7×** lower (up to `7.9×` per level; 0 regressions) |
| **Build time** | 84 vs 27 s | 119 vs 33 s |

### Per-category breakdown (better / tie / worse vs NativeAOT)

| Workload | Standalone `csharpc` CLI | Drop-in `PublishAot=true` (fork SDK) |
|---|---|---|
| `Plaintext` | **23 / 26 / 0** | **14 / 35 / 0** |
| `JSON` | **53 / 20 / 0** | **25 / 48 / 0** |
| `Data updates` | **19 / 42 / 0** | **20 / 41 / 0** |
| `Single query` | 46 / 19 / 8 | 36 / 32 / 5 |
| `Multiple queries` | 17 / 42 / 2 | 21 / 36 / 4 |
| `Fortunes` | 28 / 38 / 7 | 35 / 24 / 14 |
| `Cached queries` | 24 / 36 / 1 | 35 / 17 / 9 |

- **`interim` app (`TechEmpower.csproj`, `zero_ilcompiler: true`):** **54 better / 55 ties / 18 worse** of 127 metrics, **0** errors across `10/10` load levels, RPS **5 better / 5 ties / 0 worse** (`+4.1 %–+6.8 %` faster than NativeAOT).
- **Runtime baseline highlights (`#890`–`#894`, `#900`–`#902`, `#920`):** SIMD `Span.IndexOf`/`LastIndexOf`, `ReadOnlySpan<char>.Equals`, and `SearchValues<string>`; inline exact MT checks for sealed `isinst`/`castclass`; `EventMultiWaiter` for `WaitAny`/`WaitAll`; 64 KiB GC small-object classes and lock-free large allocation; inline/LTO nursery write barriers; minor `GC.Collect(0)` under `--gc-nursery`; reduced thread-pool contention.
- **Sub-suites:** `benchmarks/gc/` (`--gc-nursery` beats NativeAOT `1.3×–4.4×` with `3.2×–11.5×` lower pauses on `gclatency.cs`), `benchmarks/sockets/`, and `benchmarks/tls/`.

## Upstream `.NET 11` Parity, Verification & Self-Hosting

| Suite | Result | Key Comparison |
|---|---|---|
| Microsoft `Compatibility` corpus (`320` apps, [18-compatibility.md](18-compatibility.md)) | **247 / 249 (99.2 %)** parity (remaining 2 fixed on `main`: `#657`, `#658`) | Median **286 vs 1,338 KiB** (`237/247` smaller); compile `8.9 vs 6.5 s` |
| `dotnet/sdk` `v11.0.100` `PublishAot` (`tests/sdk-publish-aot.sh`) | **34 / 34 (100 %)** | Separate Linux `.dbg` symbol split, analyzers, TFM diagnostics, `NativeLib` |
| `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` (`tools/m8-aot-suite/`) | **32 / 32 (100 %)** | Median **361 vs 1,716 KiB**; publish `19.8 vs 11.5 s` (24 tracked exclusions) |
| `dotnet/runtime` `v11.0.0` `src/libraries/**/TrimmingTests` (`tools/m8-libs-aot-suite/`) | **59 / 59 (100 %)** across 25 libraries | **58 / 59** smaller; median **1,485 vs 2,455 KiB** (`1.65×` smaller); publish `43.3 vs 9.7 s` (2 tracked exclusions) |
| Zero-ILCompiler fork SDK (`tools/dotnet-fork/`, `tests/dotnet-fork.sh`) | **58 / 58 (100 %)** | Zero `*ilcompiler*`/`*nativeaot*` downloads in `obj/project.assets.json` |
| Self-hosting & Roslyn closure (`Bootstrap` CI) | Green at `-O0` and `-O2` | Self-compile `-O0` `4:25 / 11.64 GB`, `-O2` `14:49 / 11.80 GB` (`3.09×` speedup); `IlRoslynHostApp` ~`4m22s / 8.4 GB` |
| Differential & conformance suites ([05-testing.md](05-testing.md)) | 100 % green on 5 CI platforms | **1,097** samples, **453** conformance (`195` + `258`), **15** real-world programs (`tests/programs/*`) |

## Tuning & Honest Trade-offs

- **Optimization levels:** `-O2` is the default (enables runtime bitcode LTO and escape-analysis stack promotion). Use `-O3` for tighter compute kernels (e.g., `matmul`), or `-Os`/`-Oz` (`OptimizationPreference=Size`) when shrinking large BCL-heavy executables.
- **Target CPU & ISA:** Pass `--cpu <name>` (or MSBuild `IlcInstructionSet`, e.g., `x86-64-v3`) for host/deployment vector tuning; pin `--cpu x86-64-v2` (x86-64) or `generic` (ARM64) for reproducible builds ([05-testing.md](05-testing.md#reproducible-builds)).
- **Garbage collector:** The default conservative non-moving STW mark-sweep collector minimizes footprint and RSS. Opt into `--gc-nursery` (512 B card-marking generational nursery) for allocation-heavy low-pause services, or `--gc-concurrent` for concurrent marking (mutually exclusive with nursery and `wasm32`).
- **Hardening cost:** `--hardening default` sits within benchmark noise; `--hardening max` adds CET (`IBT` + `SHSTK`) / BTI+PAC and Spectre v1 SLH at roughly **+8–16 %** on call-heavy workloads ([17-security.md](17-security.md#cost)).
- **Compile time & remaining gaps:** Whole-program LLVM optimization over framework IL compiles slower than NativeAOT (`84 vs 27 s` TechEmpower CLI, `119 vs 33 s` `PublishAot`, `8.9 vs 6.5 s` compatibility median). Explicit null checks stay by design for deterministic semantics and security; floating-point reductions are not reassociated. Open performance items are tracked in [capabilities.md](capabilities.md#current-trade-offs--active-engineering-focus).
