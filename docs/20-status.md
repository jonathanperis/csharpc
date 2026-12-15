# 20 — Status

> **At a Glance** (`2026-12-15`) · Standalone C#-to-LLVM AOT compiler and drop-in replacement for .NET
> NativeAOT behind `PublishAot` ([00-vision.md](00-vision.md),
> [ADR 0016](adr/0016-nativeaot-parity-and-end-state.md), [ADR 0017](adr/0017-runtime-tiers.md)).
> - **Priorities:** **Security > Speed > Size**; byte-identical to .NET (explicit diagnostic over silent diffs).
> - **Canonical roadmap & matrix:** [06-roadmap.md](06-roadmap.md) · **Compatibility:**
>   [18-compatibility.md](18-compatibility.md) · **Testing:** [05-testing.md](05-testing.md).

## Milestone summary

Order is fixed: **M0–M6 (done) -> M7 CLI TechEmpower (awaiting sign-off) -> M8 dotnet fork -> M9
TechEmpower via fork**.

| Milestone | Status | Snapshot |
|---|---|---|
| M0–M1 Core & real apps | done | 997 differential samples, 195 conformance 1 + 258 conformance 2, 15 larger apps, 20+ benchmarks |
| M2 Library in C# | done | Framework-IL flips complete across Linux, macOS, Windows ([ADR 0023](adr/0023-framework-il-first.md)) |
| M3 Platforms | done | Five `test (<platform>)` CI gates green (Linux x86-64/ARM64, macOS ARM64, Windows x64, WASI wasm32) |
| M4 Real-world validation | done | **247/249 (99.2 %)** NativeAOT parity (2026-12-06); remaining 2 fixed on `main` (`#657`, `#658`), 0 wrong outputs |
| M5 Packages & IL input | done | `csharpc app.dll` / `--via-il` pass full suite; `-g` PDBs, `calli`, RID assets, `NativeLib`/`CustomNativeMain` |
| M6 Bootstrapping | done | Self-compiles `-O0` (`4:25 / 11.64 GB`) and `-O2` (`14:49 / 11.80 GB`); nightly native suite green ([details](06-roadmap.md#m6--bootstrapping)) |
| M7 TechEmpower (CLI) | open | `main` `df76a1eb` (2026-12-14): **203 better, 237 ties, 16 worse** of 456 vs NativeAOT (**96.5 %**); Tier-1 speedups (`#890`–`#894`, `#900`–`#902`) landed; awaiting sign-off ([details](06-roadmap.md#m7--techempower-the-csharpc-cli-beats-nativeaot)) |
| M8, M9 Fork & finish line | not started | Gated on M7 sign-off |

## Measured state

- **CI & releases:** All five `test (<platform>)` jobs and three `Bootstrap` checks (`Roslyn hosted from IL`,
  `-O0`/`-O2` self-compile) are green on `main`. Canonical shared generics
  ([ADR 0026](adr/0026-shared-generics.md)) and framework-IL BCL ([ADR 0023](adr/0023-framework-il-first.md))
  are default-ON. Rolling `0.1.0-alpha.<run>` builds publish to GitHub Releases (`latest-main`), Packages, and
  GHCR; `v*` tags publish to nuget.org ([deliverables](06-roadmap.md#credibility-deliverables-cross-cutting)).
- **TechEmpower (M7, `df76a1eb`, 2026-12-14, run `49183981119`):** **203 better, 237 ties, 16 worse** of
  456 metrics vs NativeAOT (**96.5 %**), 0 errors across 37 levels, `1.6×–11×` lower peak RSS, and 0 worse on
  Plaintext (`2.69M vs 2.59M req/s`), JSON, Multiple queries, and Data updates. Beats NativeAOT on start-up
  (`343 vs 551 ms`), binary (`15.94 vs 16.18 MiB`), and container (`32.22 vs 32.47 MiB`). Remaining 16 worse:
  build time (`76 vs 25 s`) and 15 narrow tail-latency/peak-conn cells.
- **Post-`df76a1eb` Tier-1 speedups landed on `main` (`#890`–`#894`, `#900`–`#902`):** SIMD
  `Span.IndexOf`/`LastIndexOf`, `ReadOnlySpan<char>.Equals`, and `SearchValues<string>` (`#896`, `#899`);
  inline exact MT checks for sealed `isinst`/`castclass` (`#897`); `EventMultiWaiter` for `WaitAny`/`WaitAll`
  (`#895`); `--gc-nursery` minor `GC.Collect(0)` (`#903`), 64 KiB small-object classes + lock-free large
  alloc (`#904`), and inline/LTO nursery write barriers (`#898`, `#905`). `--gc-concurrent` and `--gc-nursery`
  stay opt-in.
- **NativeAOT parity & benchmarks:** **247/249 (99.2 %)** NativeAOT parity (`286 vs 1,338 KiB` median, `8.9 vs
  6.5 s` compile, [18-compatibility.md](18-compatibility.md)); beats .NET JIT on 20/20 and beats/ties NativeAOT
  on 16/20 x86-64 benchmarks ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md); hello world ~28 KiB hardened).
- **Next up:** M7 owner sign-off -> M8 `dotnet/dotnet` fork (`PublishAot`) -> M9 TechEmpower via fork. See
  [05-testing.md#ci](05-testing.md#ci) for test gates and [AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)
  for workflow rules (max **5 open issues**, `--regen` sample per fix, zero AI attribution).
