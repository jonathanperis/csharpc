# 20 — Status

> **At a Glance** (`2026-12-18`) · Standalone C#-to-LLVM AOT compiler and drop-in replacement for .NET
> NativeAOT behind `PublishAot` ([00-vision.md](00-vision.md),
> [ADR 0016](adr/0016-nativeaot-parity-and-end-state.md), [ADR 0017](adr/0017-runtime-tiers.md)).
> - **Priorities:** **Security > Speed > Size**; byte-identical to .NET (explicit diagnostic over silent diffs).
> - **Canonical roadmap & matrix:** [06-roadmap.md](06-roadmap.md) · **Compatibility:**
>   [18-compatibility.md](18-compatibility.md) · **Testing:** [05-testing.md](05-testing.md).

## Milestone summary

Order is fixed: **M0–M9 (done)**.

| Milestone | Status | Snapshot |
|---|---|---|
| M0–M1 Core & real apps | done | 997 differential samples, 195 conformance 1 + 258 conformance 2, 15 larger apps, 20+ benchmarks |
| M2 Library in C# | done | Framework-IL flips complete across Linux, macOS, Windows ([ADR 0023](adr/0023-framework-il-first.md)) |
| M3 Platforms | done | Five `test (<platform>)` CI gates green (Linux x86-64/ARM64, macOS ARM64, Windows x64, WASI wasm32) |
| M4 Real-world validation | done | **247/249 (99.2 %)** NativeAOT parity (2026-12-06); remaining 2 fixed on `main` (`#657`, `#658`), 0 wrong outputs |
| M5 Packages & IL input | done | `csharpc app.dll` / `--via-il` pass full suite; `-g` PDBs, `calli`, RID assets, `NativeLib`/`CustomNativeMain` |
| M6 Bootstrapping | done | Self-compiles `-O0` (`4:25 / 11.64 GB`) and `-O2` (`14:49 / 11.80 GB`); nightly native suite green ([details](06-roadmap.md#m6--bootstrapping)) |
| M7 TechEmpower (CLI) | done | Signed off 2026-12-16 on `main` `5f9b4bb4` (run `49681026139`, 14/14 jobs green): **212 better, 224 ties, 20 worse** of 456 vs NativeAOT (**95.6 %**), `0` errors across `37/37` levels ([details](06-roadmap.md#m7--techempower-the-csharpc-cli-beats-nativeaot)) |
| M8 The dotnet fork | done | Zero-ILCompiler fork SDK (`tools/dotnet-fork/`, `58/58` checks) passing all 3 upstream suites: `dotnet/sdk` `PublishAot` (`34/34`, `#965`), `dotnet/runtime` `src/tests/nativeaot/` (`32/32`, median `361 vs 1,716 KiB`, `#967`), and `dotnet/runtime` `src/libraries/**/TrimmingTests` NativeAOT (`59/59`, median `1,485 vs 2,455 KiB`, `#970`) ([details](06-roadmap.md#m8--csharpc-as-dotnets-aot-backend-the-fork)) |
| M9 Finish line | done | Signed off 2026-12-18 (run `50214550289`, 14/14 jobs green, zero-ILCompiler fork SDK `dotnet publish -p:PublishAot=true`, `#974`): **188 better, 234 ties, 34 worse** of 456 vs NativeAOT (**92.5 %**), `0` errors across `37/37` levels, smaller binary & image ([details](06-roadmap.md#m9--the-finish-line-techempower-through-the-fork)) |

## Measured state

- **CI & releases:** All five `test (<platform>)` jobs and three `Bootstrap` checks (`Roslyn hosted from IL`,
  `-O0`/`-O2` self-compile) are green on `main`. Canonical shared generics
  ([ADR 0026](adr/0026-shared-generics.md)) and framework-IL BCL ([ADR 0023](adr/0023-framework-il-first.md))
  are default-ON. Rolling `0.1.0-alpha.<run>` builds publish to GitHub Releases (`latest-main`), Packages, and
  GHCR; `v*` tags publish to nuget.org ([deliverables](06-roadmap.md#credibility-deliverables-cross-cutting)).
- **TechEmpower via M8 fork SDK (M9, signed off `2026-12-18`, run `50214550289`, 14/14 jobs green, `#974`):**
  Both `Platform.csproj` and `TechEmpower.csproj` built via ordinary `dotnet publish -p:PublishAot=true` on
  `tools/dotnet-fork/build-sdk.sh` (`zero_ilcompiler: true`, identical NativeAOT MSBuild properties): **188
  better, 234 ties, 34 worse** of 456 metrics vs NativeAOT (**92.5 %** beating/tying), **0** errors across
  **37/37** load levels, byte-identical verification across all 7 test types, `1.2×–5.7×` lower run peak RSS
  (up to `7.9×` per level, 0 runtime RSS regressions), 0 worse on `Plaintext` (14/35/0), `JSON` (25/48/0),
  and `Data updates` (20/41/0), and smaller executable (`16,968,232 vs 16,969,400 B`) and container image
  (`32.46 vs 32.47 MiB`).
- **TechEmpower (M7 CLI baseline, signed off `2026-12-16` on `5f9b4bb4`, run `49681026139`, 14/14 jobs green):** **212 better,
  224 ties, 20 worse** of 456 metrics vs NativeAOT (**95.6 %** beating/tying), **0** errors across
  **37/37** load levels, `1.1×–5.9×` lower run peak RSS (up to `9.6×` per level), and 0 worse on
  `Plaintext` (23/26/0), `JSON` (53/20/0), and `Data updates` (19/42/0). Beats NativeAOT on executable
  (`15.90 vs 16.18 MiB`) and container (`32.19 vs 32.47 MiB`), ties on start-up (`631 vs 669 ms`), and trails
  on idle RSS (`38.5 vs 37.5 MiB`), build time (`84 vs 27 s`), and 18 narrow query/Fortunes cells (`Single query`
  46/19/8, `Multiple queries` 17/42/2, `Fortunes` 28/38/7, `Cached queries` 24/36/1).
- **M8 `PublishAot` complete (`#921`, `#922`, `#927`, `#928`, `#963`, `#965`, `#967`, `#970`):** `Csharpc.PublishAot.targets` wiring
  `dotnet publish -p:PublishAot=true` to `csharpc --ilc` (`#921`); cross-platform `NativeLib` and Windows
  `CustomNativeMain` (`#922`); CI gating of `tests/publish-aot.sh` across Linux/macOS/Windows plus
  TechEmpower `Platform` smoke validation (`#927`); the standalone zero-ILCompiler `tools/dotnet-fork/` SDK +
  `Csharpc.NativeAot.targets` (`tests/dotnet-fork.sh`, `58/58` checks with zero `*ilcompiler*`/`*nativeaot*`
  downloads, `#963`/`#967`); CI-gated `tests/sdk-publish-aot.sh` passing `dotnet/sdk` `v11.0.100`
  `GivenThatWeWantToPublishAnAotApp` scenarios on the fork SDK (`34/34` checks, `#965`, with separate `.dbg`
  debug symbols on Linux); **32/32 (100.0 %)** parity across all non-mobile `dotnet/runtime` `v11.0.0`
  `src/tests/nativeaot/` suites on the fork SDK (`tools/m8-aot-suite/`, median `361 vs 1,716 KiB`, `#928`/`#967`);
  and **59/59 (100.0 %)** parity across all 25 `dotnet/runtime` `v11.0.0` `src/libraries/**/TrimmingTests`
  NativeAOT suites (`tools/m8-libs-aot-suite/`, `58/59` smaller than NativeAOT, median `1,485 vs 2,455 KiB`, `#970`).
- **Runtime speedups in `5f9b4bb4` (`#890`–`#894`, `#900`–`#902`, `#920`):** SIMD `Span.IndexOf`/`LastIndexOf`,
  `ReadOnlySpan<char>.Equals`, and `SearchValues<string>` (`#896`, `#899`); inline exact MT checks for sealed
  `isinst`/`castclass` (`#897`); `EventMultiWaiter` for `WaitAny`/`WaitAll` (`#895`); `--gc-nursery` minor
  `GC.Collect(0)` (`#903`), 64 KiB small-object classes + lock-free large alloc (`#904`), inline/LTO nursery
  write barriers (`#898`, `#905`), and reduced thread-pool contention (`#920`). `--gc-concurrent` and
  `--gc-nursery` stay opt-in.
- **NativeAOT parity & benchmarks:** **247/249 (99.2 %)** NativeAOT parity (`286 vs 1,338 KiB` median, `8.9 vs
  6.5 s` compile, [18-compatibility.md](18-compatibility.md)); beats .NET JIT on 20/20 and beats/ties NativeAOT
  on 16/20 x86-64 benchmarks ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md); hello world ~28 KiB hardened).
- **Status:** All roadmap milestones (**M0–M9**) are complete. Standing focus continues on closing open
  engineering gaps ([06-roadmap.md#currently-open-engineering-gaps](06-roadmap.md#currently-open-engineering-gaps)).
  See [05-testing.md#ci](05-testing.md#ci) for test gates and [AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)
  for workflow rules (max **5 open issues**, `--regen` sample per fix, zero AI attribution).
