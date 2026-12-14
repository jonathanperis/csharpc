# 20 — Status

Where the project stands today. The plan and the milestone definitions are in [06-roadmap.md](06-roadmap.md); the
direction is [00-vision.md](00-vision.md), [ADR 0016](adr/0016-nativeaot-parity-and-end-state.md) (NativeAOT parity,
the dotnet fork, TechEmpower as the finish line) and [ADR 0017](adr/0017-runtime-tiers.md). Last updated 2026-12-14.

## What csharpc is, and the order of priorities

An LLVM front-end for C#, used standalone (like rustc) and as .NET's AOT layer in NativeAOT's place
behind `PublishAot`. The compiler is C#; the runtime keeps C where it is the right tool (GC, unwinding,
threads, OS boundaries). Priorities, in order: **security, speed, size**; behaviour byte-identical to
.NET (an explicit "not supported" over any silent difference); every fix with a regression sample
recorded from real .NET.

## Milestone status

The roadmap order is M2–M6 first, then M7 (TechEmpower with the standalone `csharpc` CLI), M8 (the dotnet fork with
csharpc in NativeAOT's place, accepted by dotnet's own AOT test suites) and M9 (the finish line: TechEmpower again,
built through the fork's `PublishAot`). A milestone is done only when none of its bullets is open.

| Milestone | Status | Evidence | Open |
|---|---|---|---|
| M0, M1 | done | 997 differential samples, 195 + 258 conformance programs, 15 larger programs, benchmarks | |
| M2 library | done | Framework-IL-first flips complete ([ADR 0023](adr/0023-framework-il-first.md)): collections, LINQ, Regex, JSON, strings, `StringBuilder`, `System.Number`, globalization, `DateTime`/`TimeSpan`, `BigInteger`, `Guid`, `Convert`, `System.IO`, sockets (epoll/kqueue/IOCP), HTTP, TLS & crypto on Linux/macOS/Windows, Process, Pipes, EventSource/EventPipe | |
| M3 platforms | done | five `test (<platform>)` CI jobs green on `main` (Linux x86-64/ARM64, macOS ARM64, Windows x64, WASI wasm32) | |
| M4 validation | done | NativeAOT parity 247 of 249 (99.2 %) in the 2026-12-06 scheduled `Compatibility` run, with the last 2 in-scope failures fixed on `main` (#657, #658) and zero wrong outputs | |
| M5 packages and program as IL | done | `csharpc app.dll` and `--via-il` pass the suite; `-g` from PDBs; `calli`; RID assets; `NativeLib`/`CustomNativeMain` hosting | |
| M6 bootstrapping | done | csharpc compiles itself at `-O0` (4:25, 11.64 GB) and `-O2` (14:49, 11.80 GB) on every PR touching `src/**`; native compilers pass the differential suite nightly | |
| M7 TechEmpower (CLI) | active | 2026-12-14 `main` (`df76a1eb`, run `49183981119`): **203 better, 237 ties, 16 worse** of 456 metrics vs NativeAOT (96.5 % beating or tying); 0 worse on Plaintext, JSON, Multiple queries, and Data updates; beats NativeAOT on startup (`343 vs 551 ms`), binary size (`15.94 vs 16.18 MiB`), container image size, and 1.6×–11× lower peak RSS | Awaiting owner sign-off before M8; remaining 16 worse are build time (76 vs 25 s) and 15 narrow tail-latency/peak-conn cells |
| M8, M9 | not started | Wait for M7 sign-off before starting M8 | |

## `main`

`main` is green on all five `test (<platform>)` jobs and on the `Bootstrap` merge-bar checks (`Roslyn hosted from IL`,
`csharpc compiles csharpc (-O0)` and `(-O2)`). Versions are `0.MINOR.PATCH-alpha`: `main` builds publish
`0.1.0-alpha.<run>` to GitHub Releases (`latest-main`), GitHub Packages and GHCR; only `v*` tags on a commit with a
green full-gate CI publish to nuget.org ([06-roadmap.md](06-roadmap.md#credibility-deliverables-cross-cutting)).

Canonical shared generic code for reference types ([ADR 0026](adr/0026-shared-generics.md), #613/#664) is enabled by
default (`--no-shared-generics` opt-out), and most of the BCL is compiled directly from .NET's own framework IL
(`CsharpcUpstream.dll` and `shared/Microsoft.NETCore.App/`, [ADR 0023](adr/0023-framework-il-first.md)).

## Measured state

**NativeAOT parity** (`Compatibility` workflow, scheduled run of 2026-12-06, 320 programs from `dotnet/samples` and
`dotnet/docs`): 247 of 249 programs NativeAOT publishes and runs like the JIT also match with csharpc (99.2 %), with
zero wrong outputs; the remaining 2 in-scope failures were fixed on `main` (#657, #658). Against NativeAOT on the 247:
executable median 286 KiB vs 1,338 KiB (smaller on 237 of 247); compile time median 8.9 s vs 6.5 s (faster on 32 of 247).
Details: [18-compatibility.md](18-compatibility.md).

**TechEmpower** (`TechEmpower` workflow, 4-vCPU runners, TechEmpower's ASP.NET Core Platform entry, 456 compared
metrics): on `main` on 2026-12-14 (`df76a1eb`, run `49183981119`), **203 beat NativeAOT, 237 tied, and 16 were worse**
(**96.5 %** beating or tying NativeAOT), with zero errors across all 37 load levels and zero RSS regressions.
- **Ahead:** start-up (`343 vs 551 ms`), binary size (`15.94 vs 16.18 MiB`), container image size (`32.22 vs 32.47 MiB`),
  1.6×–11× lower peak RSS at every load level, and zero worse metrics on Plaintext, JSON, Multiple queries, and Data updates.
- **Remaining 16 worse:** build time (`76 vs 25 s`, down from `98 s`) and 15 narrow tail-latency/peak-connection cells (`Single query` 7, `Fortunes` 4, `Cached queries` 4).
- **Opt-in collectors:** `--gc-concurrent` ([ADR 0020](adr/0020-concurrent-marking.md), #819/#821) and `--gc-nursery`
  (#825/#834/#837/#843; beats NativeAOT `1.3×–4.4×` with `3.2×–11.5×` lower pauses on `benchmarks/gc/gclatency.cs`).

**Self-compile** (`Bootstrap` workflow): 4:25 (264 s) / 11.64 GB peak at `-O0`, and 14:49 (889 s) / 11.80 GB peak at
`-O2` on GitHub-hosted runners (`ubuntu-24.04`), running as a merge-bar check on every PR that touches `src/**`. The
native compilers pass the differential suite in nightly `Bootstrap` runs ([06-roadmap.md](06-roadmap.md#m6--bootstrapping)).

**Benchmarks:** [benchmarks/RESULTS.md](../benchmarks/RESULTS.md) — csharpc beats the .NET JIT on all 20 programs and
beats or ties NativeAOT on 16 of 20 on x86-64, with stripped binaries 8–120× smaller (hello world ~28 KiB hardened, CI
budget 32 KiB).

## What is open

- **M7 TechEmpower (CLI):** awaiting owner sign-off at **203 better, 237 ties, 16 worse** of 456 metrics (96.5 % beating or tying NativeAOT; build time `76 vs 25 s` and 15 narrow tail-latency/peak-connection cells).
- **Platform limits that stay explicit diagnostics:** `FileSystemWatcher` on macOS/Windows; `PosixSignalRegistration` on
  Windows; `NativeLib` on macOS/Windows/WASI; no threads, sockets, TLS, OS ciphers or processes on WebAssembly
  (`tests/platform-skips.txt`; compression works on WebAssembly via `--framework-native-path`, `tests/framework-native.sh`).
- **M8 & M9:** not started yet (gated on finishing M7).

## History

- 2026-10-22..30: first compatibility report (40.6 % identical to .NET), NativeAOT parity as the metric (80.6 % → 100 %),
  expression trees, `dynamic`, the program as IL, release pipeline, versions restarted at `0.1.0-alpha`.
- 2026-10-31..11-02: M7 harness and initial TechEmpower runs, stack traces through IL-compiled code, concurrent marking,
  first self-compile.
- 2026-11-05..11-30: finalizers and `ObjectiveCMarshal`, reflection metadata, `calli`, RID assets, `-g` from PDBs,
  self-compile at `-O2`, native compiler on all samples, `Bootstrap` added to the PR merge bar, parallel CI sharding.
- 2026-12-01..12-14: [ADR 0023](adr/0023-framework-il-first.md)–[ADR 0026](adr/0026-shared-generics.md) completed —
  canonical shared generics on by default, full CoreLib and framework-IL flips (collections, LINQ, Regex, JSON,
  `StringBuilder`, `System.Number`, globalization, `System.IO`, sockets with kqueue/IOCP, native TLS/crypto on all
  three desktop OSes, Process, Pipes, EventPipe), finishing M2–M6; M7 resumed and cut worse metrics from 101 to 16.

## How to resume

### The rules

- **Workflow:** [AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report): keep at most **5 open issues** at any time;
  raise an issue first (labels, assignee, milestone), work on a branch, open a PR with `Fixes #N`, merge only on green
  CI (the five `test (<platform>)` jobs plus the three `Bootstrap` checks when `src/**` changes), then comment on and
  close the issue. Nothing goes to `main` directly. `tests/platform-skips.txt` is append-only: on a conflict keep both
  sides.
- **Every fix has a regression sample recorded from real .NET** (`tests/run.sh --regen NNN_name`); never edit a
  `.expected` file; a silent difference is the worst bug, an explicit "not supported by csharpc yet" is always better
  than guessing.
- **Commits and pull requests carry no AI or tool attribution** and no `Co-Authored-By` trailers.
- **Resources:** build with `dotnet build src/Csharpc -c Release`, run the differential suite (`tests/run.sh --all-opts`)
  locally for targeted changes and use CI for full cross-platform runs. After corelib edits run `CSHARPC_CHECK_CORELIB=1`.
  Merge only CI-verified branches and delete merged ones.

### Running the suites

Locally (the full commands and environment are in [AGENTS.md](../AGENTS.md) and [05-testing.md](05-testing.md)):

| What | Command |
|---|---|
| Differential samples, -O0 and -O2 | `tests/run.sh --all-opts [name]` (`--shard I/N` for one CI shard, `CSHARPC_JOBS=N` for parallel samples) |
| The program as IL | `tests/run.sh --via-il -O0 [name]` |
| The native compiler (csharpc compiled by csharpc) | `tools/bootstrap/selfhost.sh`, then `CSHARPC_NATIVE=path tests/run.sh` |
| Conformance corpora | `tests/conformance.sh -j 4`, `tests/conformance2.sh -j 4` |
| Real-world programs, projects, IL libraries, hosting | `tests/programs.sh`, `tests/projects.sh`, `tests/il.sh`, `tests/hosting.sh` |
| Debug info, size budgets | `tests/debuginfo.sh` (Linux, gdb), `tests/size.sh` |
| WebAssembly | `CSHARPC_TEST_TARGET=wasm32-wasip1 tests/run.sh NAME` (WASI SDK 24 and wasmtime) |
| Benchmarks | `benchmarks/run.sh` |
| Compatibility corpus | `tools/compat/run.sh -j 2` (hours; use CI) |

On GitHub Actions (`.github/workflows/`): `CI` (five `test (<platform>)` jobs, on PRs and pushes to `main` and `ci/**`),
`Bootstrap` (three PR merge-bar checks on `src/**` plus nightly native-suite shards), `Compatibility` (weekly parity),
`Program as IL`, `IL survey`, `Benchmarks`, `TechEmpower`, `GC concurrent`, `GC nursery`, `Release`, and `Pages`
(deploys the docs site to [jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)). A docs-only change skips
the compiler suite when an ancestor's five checks are green; a targeted run (`CI-Only:` trailer or `ci/targets` on a
`ci/**` branch) is partial and not the bar ([05-testing.md](05-testing.md#ci)).
