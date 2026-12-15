# 20 — Status

> **At a Glance** (`2026-12-15`)
> - **Role:** Standalone C#-to-LLVM AOT compiler and drop-in replacement for .NET NativeAOT behind
>   `PublishAot` ([00-vision.md](00-vision.md), [ADR 0016](adr/0016-nativeaot-parity-and-end-state.md),
>   [ADR 0017](adr/0017-runtime-tiers.md)).
> - **Priorities:** **security > speed > size**; behaviour byte-identical to .NET (explicit
>   `NotSupported`/diagnostic over silent differences).
> - **Details:** [06-roadmap.md](06-roadmap.md) (plan & feature matrix) ·
>   [18-compatibility.md](18-compatibility.md) (parity & IL surveys) ·
>   [05-testing.md](05-testing.md) (suites & CI).

## Milestone status

Order is fixed: **M0–M6 (done) -> M7 CLI TechEmpower (awaiting sign-off) -> M8 dotnet fork -> M9
TechEmpower via fork**.

| Milestone | Status | Snapshot |
|---|---|---|
| M0, M1 Core & real programs | ✅ done | 997 differential samples, 195 conformance 1 + 258 conformance 2, 15 larger programs, 20+ benchmarks |
| M2 Library in C# | ✅ done | Framework-IL flips complete ([ADR 0023](adr/0023-framework-il-first.md)): collections, LINQ, Regex, JSON, formatting, globalization, `System.IO`, sockets, HTTP, TLS/crypto on Linux/macOS/Windows, Process, Pipes, EventPipe |
| M3 Platforms | ✅ done | Five `test (<platform>)` CI gates green: Linux x86-64/ARM64, macOS ARM64, Windows x64, WASI wasm32 |
| M4 Real-world validation | ✅ done | **247/249 (99.2 %)** NativeAOT parity (2026-12-06); last 2 in-scope items fixed on `main` (`#657`, `#658`), 0 wrong outputs |
| M5 Packages & program as IL | ✅ done | `csharpc app.dll` / `--via-il` pass the full suite; `-g` from PDBs, `calli`, RID assets, `NativeLib`/`CustomNativeMain` |
| M6 Bootstrapping | ✅ done | Self-compiles at `-O0` (`4:25 / 11.64 GB`) and `-O2` (`14:49 / 11.80 GB`) on every `src/**` PR; nightly native differential suite green ([details](06-roadmap.md#m6--bootstrapping)) |
| M7 TechEmpower (CLI) | 🟡 open | `main` `df76a1eb` (2026-12-14, run `49183981119`): **203 better, 237 ties, 16 worse** of 456 vs NativeAOT (**96.5 %** beating/tying); follow-up Tier-1 speedups (`#890`–`#894`, `#900`–`#902`) landed; awaiting sign-off ([details](06-roadmap.md#m7--techempower-the-csharpc-cli-beats-nativeaot)) |
| M8, M9 Fork & finish line | ⬜ not started | Gated on M7 sign-off |

## Measured state

- **CI & releases:** All five `test (<platform>)` jobs and three `Bootstrap` checks (`Roslyn hosted
  from IL`, `-O0`/`-O2` self-compile) are green on `main`. Canonical shared generics
  ([ADR 0026](adr/0026-shared-generics.md)) and framework-IL BCL
  ([ADR 0023](adr/0023-framework-il-first.md)) are on by default. Rolling `0.1.0-alpha.<run>` builds
  publish to GitHub Releases (`latest-main`), GitHub Packages, and GHCR; `v*` tags on green `main`
  publish to nuget.org ([06-roadmap.md](06-roadmap.md#credibility-deliverables-cross-cutting)).
- **TechEmpower (M7):** On `main` (`df76a1eb`, 2026-12-14, run `49183981119`), **203 better, 237
  ties, 16 worse** of 456 metrics vs NativeAOT (**96.5 %**), with 0 errors across all 37 load
  levels, 0 RSS regressions (`1.6×–11×` lower peak RSS), and 0 worse metrics on Plaintext (`2.69M vs
  2.59M req/s`), JSON, Multiple queries, and Data updates. Ahead on start-up (`343 vs 551 ms`),
  executable (`15.94 vs 16.18 MiB`), and container image (`32.22 vs 32.47 MiB`). Remaining 16 worse:
  build time (`76 vs 25 s`) and 15 narrow tail-latency/peak-conn cells.
- **M7 follow-up Tier-1 runtime speedups on `main` (`#890`–`#894`, `#900`–`#902`):** Landed after
  `df76a1eb` via PRs `#895`–`#899` and `#903`–`#905`:
  - SIMD `Span.IndexOf`/`LastIndexOf`, `ReadOnlySpan<char>.Equals`, and `SearchValues<string>`
    (`#896`, `#899`).
  - Inline exact method-table checks for sealed `isinst`/`castclass` (`#897`).
  - Multi-waiter `WaitHandle.WaitAny`/`WaitAll` event wakeup (`#895`), replacing polling.
  - `--gc-nursery` minor `GC.Collect(0)` (`#903`), 64 KiB small-object GC classes with lock-free
    large OS allocation (`#904`), and inline/LTO nursery write barriers (`#898`, `#905`).
  - `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md)) and `--gc-nursery` remain
    opt-in while the barrier-free collector leads on speed and binary size.
- **NativeAOT parity (`Compatibility`, 2026-12-06):** **247 of 249 (99.2 %)** matching NativeAOT
  with 0 compile/runtime errors or crashes (last 2 fixed on `main` via `#657`, `#658`); executable
  median `286 KiB vs 1,338 KiB` (smaller on 237/247), compile median `8.9 s vs 6.5 s`
  ([18-compatibility.md](18-compatibility.md)).
- **Microbenchmarks:** Beats .NET JIT on 20/20 and beats/ties NativeAOT on 16/20 x86-64 programs
  ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md)); hello world ~28 KiB hardened (CI budget 32 KiB).
- **Explicit platform diagnostics:** `FileSystemWatcher` (macOS/Windows), `PosixSignalRegistration`
  (Windows), `NativeLib` (macOS/Windows/WASI), and threads/sockets/TLS/OS-crypto/processes on WASI
  (`tests/platform-skips.txt`; compression works on WASI via `--framework-native-path`).

## Next up: M7 sign-off -> M8 -> M9

1. **M7 sign-off:** Confirm TechEmpower readiness with the post-`df76a1eb` Tier-1 runtime speedups
   (`#890`–`#894`, `#900`–`#902`) and remaining 16/456 delta.
2. **M8 (dotnet fork):** Place csharpc behind `dotnet publish -p:PublishAot=true` in a `dotnet/dotnet`
   fork and pass dotnet's NativeAOT runtime, library, and SDK test suites
   ([06-roadmap.md](06-roadmap.md)).
3. **M9 (finish line):** Run the unmodified TechEmpower ASP.NET Core entries through the fork's
   `PublishAot` and beat NativeAOT.

**Contributor pointers:** Run tests and check CI gates via [05-testing.md](05-testing.md) and
[05-testing.md#ci](05-testing.md#ci) (`tests/run.sh --all-opts`, `--via-il`, `CSHARPC_CHECK_CORELIB=1`
after corelib edits). Follow the 5-step workflow ([AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)):
max **5 open issues**, branch from `main`, `Fixes #N` PRs, regression sample recorded from `.NET`
(`--regen`), and zero AI/tool attribution.
