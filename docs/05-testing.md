# 05 — Testing

> **At a Glance** · Correctness rule: **byte-identical stdout and exit code to real .NET 11** (or `PublishAot`
> where `.aot` notes a JIT difference).
> - **Key runners:** `tests/run.sh`, `tests/conformance.sh`, `tests/conformance2.sh`, `tests/programs.sh`,
>   `tests/projects.sh`, `tests/il.sh`, `tests/size.sh`, `tests/debuginfo.sh`.
> - **CI gate (`#ci`):** Five `test (<platform>)` jobs + three `Bootstrap` checks on PRs touching `src/**`.

## Command cheatsheet

| Goal | Command |
|---|---|
| Run all samples / filter by substring | `tests/run.sh` · `tests/run.sh 06` |
| Run `-O0` and `-O2` (or parallel N jobs) | `tests/run.sh --all-opts` · `CSHARPC_JOBS=4 tests/run.sh` |
| Run one deterministic CI shard | `tests/run.sh --shard 0/4` |
| Flake hunt / list without building | `tests/run.sh --repeat 20 544` · `tests/run.sh --list` |
| Re-record `.expected`/`.exitcode` from `.NET` | `tests/run.sh --regen [name]` |
| Compile via `dotnet build` -> IL (`App.dll`) | `tests/run.sh --via-il -O0 [name]` (`CSHARPC_IL_BUILD=dir`, `CSHARPC_IL_JOBS=2`) |
| Run using self-hosted native compiler | `CSHARPC_NATIVE=path/to/csharpc-native tests/run.sh` |
| Conformance corpora (195 / 258 programs) | `tests/conformance.sh -j 4` · `tests/conformance2.sh -j 4` |
| Programs, `.csproj`, IL libs, hosting, shims | `tests/programs.sh`, `projects.sh`, `il.sh`, `hosting.sh`, `framework-native.sh` |
| Size budgets + `checksec` / DWARF `gdb` / slicer | `tests/size.sh` · `tests/debuginfo.sh` · `tests/slicer.sh` |
| WebAssembly (`wasm32-wasip1`, WASI SDK 24) | `CSHARPC_TEST_TARGET=wasm32-wasip1 tests/run.sh NAME` |
| Verify `.NET` oracle on current OS | `tests/check-oracle.sh` |

Environment variables: `DOTNET` (`.NET 11` first on `PATH`), `CSHARPC_OPT` (default `-O2`),
`CSHARPC_TEST_TIMEOUT` (default `20` s), `CSHARPC_TEST_TARGET`, `CSHARPC_HEAVY_MEMORY_MB` (default `8192`).

## Differential oracle

Real .NET is the oracle — never edit `.expected` files by hand.

```text
tests/samples/sample.cs
  |--[record]--> dotnet run sample.cs --> sample.expected (+ .exitcode)
  '--[check]---> csharpc sample.cs ----> ./sample --> diff stdout + exit
```

- **Recording:** `dotnet run sample.cs` captures stdout into `sample.expected` and nonzero exit status into
  `sample.exitcode`.
- **Checking:** Builds csharpc (Release), compiles each sample, runs within `$CSHARPC_TEST_TIMEOUT`, and diffs
  stdout + exit code (stderr ignored). Failures show compile diagnostics (including `CSLLVM0001`) or unified
  stdout diff.
- **Rejection samples (`.diagnostics`):** Valid C# that csharpc must reject cleanly with exit `1` and exact
  stderr (`283_unsupported_field_in_base`, `284_recursive_generic_expansion`); `--regen` still records
  `sample.expected` from `.NET` to prove validity.

## Parallelism, IL, and native modes

- **Parallel runner (`CSHARPC_JOBS=N`):** Preserves sample-order `PASS`/`FAIL`/`SKIP` output with isolated
  scratch dirs (`--repeat` and `--via-il` run sequentially). Pass 1 warms `~/.cache/csharpc` alone;
  `tests/serial-samples.txt` (port reuse, tight timing, inotify) runs alone at the end of each pass;
  `tests/heavy-samples.txt` runs at most one heavy compile at a time (`CSHARPC_HEAVY_MEMORY_MB`). CI uses `4`
  jobs on Linux/Windows/Wasm and `3` on macOS (`tools/ci-plan.sh`).
- **Program as IL (`--via-il`):** Builds `NAME.cs` with `dotnet build` and compiles `NAME.dll` (`.diagnostics`
  passes on exit `1`; `tests/il-main-known-failures.txt` is empty). Runs on Linux in the informational
  `Program as IL` workflow (`tests/il-main-check.sh`).
- **Self-hosted compiler (`CSHARPC_NATIVE`):** Compiles samples using the native csharpc from
  `tools/bootstrap/selfhost.sh` (`Bootstrap` workflow runs 8 shards at `-O0`/`-O2`;
  `tools/bootstrap/native-known-failures.txt` is empty; `tools/bootstrap/native-diff.sh` diffs IR).

## Platforms and special oracles

- **Cross-platform rules:** Recordings come from Linux (`LC_ALL=C.UTF-8`). OS-dependent `.NET` behaviour
  (e.g., `DllImport("libm.so.6")`) goes in `tests/platform-skips.txt` (`SKIP`), never csharpc bugs. `run.sh`
  resolves `$TMPDIR` symlinks (macOS `/var -> /private/var`). macOS requires `bash 4+` and GNU coreutils
  (`brew install bash coreutils`); `tests/debuginfo.sh` (`gdb`) is Linux-only.
- **Windows:** Runs in Git Bash (`tests/platform.sh`, `core.autocrlf=false`). Expected `\n` converts to
  `\r\n` (csharpc writes streams in binary mode); unhandled exception `0xE0434352` maps from Git Bash `127` to
  `134` in Python conformance runners. `tests/check-oracle.sh` verifies derivations; `live:` entries in
  `tests/platform-skips.txt` record live `.NET` output on-host (bare `\n`, paths, `TZ`, `libc`, ICU diffs).
- **Culture pinning:** macOS/Windows run `.NET` with `tests/oracle-hook` and csharpc with
  `tests/culture-pin/CulturePin.cs` (`InvariantCulture`); `NAME.env` files override both sides
  (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` is not used because it forces ordinal comparisons).
- **NativeAOT oracle (`NAME.aot`):** Where NativeAOT and the JIT differ, csharpc matches NativeAOT; `--regen`
  and `check-oracle.sh` use `dotnet publish -p:PublishAot=true` (`NAME.aot` samples must not print
  culture-dependent text).
- **WebAssembly (`CSHARPC_TEST_TARGET=wasm32-wasip1`):** Uses WASI SDK 24 (`WASI_SDK_PATH`) +
  `tests/wasm-run.sh` (wasmtime, preopened `/`, 8 MiB stack) against Linux recordings (unhandled exceptions
  trap with `134`); unsupported features stay under `wasi` in `tests/platform-skips.txt`. CI runs
  `tests/framework-native.sh` (compression shims via `--framework-native-path`) and `310_gc_roots_in_locals`
  under `CSRT_GC_STRESS=1` ([ADR 0011](adr/0011-wasm32.md)).
- **Manual & informational suites:** `tests/slicer.sh` exercises `tools/il-first/slicer` locally. `GC nursery`
  (`.github/workflows/nursery.yml`, `CSHARPC_GC_NURSERY=1 CSRT_GC_NURSERY_MB=1` + `CSRT_GC_STRESS=50`),
  `GC concurrent`, `Program as IL`, `Benchmarks`, and `TechEmpower` run weekly (Mon 06:00–09:00 UTC), on
  demand, or on matching `ci/<topic>*` branches with per-ref `cancel-in-progress`; none gates merges.

## CI

- **Merge bar:** Five aggregate jobs — `test (x86-64)`, `test (arm64)`, `test (macos-arm64)`,
  `test (windows-x64)`, `test (wasm32-wasi)` (`.github/workflows/ci.yml`) — plus, when `src/**` changes, three
  `Bootstrap` checks (`Roslyn hosted from IL`, `csharpc compiles csharpc (-O0)` and `(-O2)` in
  `.github/workflows/bootstrap.yml`; native-suite shards run nightly and on `ci/m6-**`).
- **Sharding & concurrency:** Shard counts (`tools/ci-plan.sh`): `6` (x86-64, windows-x64), `5` (arm64,
  wasm32-wasi), `4` (macos-arm64). Assigned deterministically by LPT bin-packing (`tests/sample-weights.txt`,
  default weight `10`, heavy `180`), verified by `tools/ci-plan.sh coverage`. `macos-arm64` runs `-O2` only on
  PRs (`REDUCED_PR_PLATFORMS`) and both `-O0`/`-O2` on `main` pushes and nightly `04:00 UTC` runs;
  `check-oracle.sh` runs only on PR-touched tests and fully on `main`.
- **Docs-only & identical-tree skips:** Changes touching only `docs/**`, `*.md`, `.github/workflows/pages.yml`,
  or license files skip the compiler suite if an ancestor has all five `test` checks green (still reporting
  the required check names). Pushes to `main` with a tree identical to an already-green ancestor skip via
  `tree (identical tested tree)` and still trigger `Release` (`tools/ci-plan.sh release-gate`). `main` ignores
  `CI-Only:` trailers and `ci/targets`.

### Targeted runs

Targeted runs report `partial (<platform>)` (never `test (<platform>)` and never trigger releases). Narrowing
(`filter`, `platforms`, `opt`, or `repeat` 1–50 with `filter`) is required; `skip_other` defaults to `true`.

1. **Push a `ci/**` branch** (`gh workflow run` is HTTP 403 from agent checkouts) with a `CI-Only:` trailer
   or a `ci/targets` file (delete `ci/targets` before merging):
   ```text
   CI-Only: filter=544_blocking_collection platforms=macos-arm64 repeat=20
   ```
   Or via `ci/targets`: `filter=...`, `platforms=macos-arm64`, `opt=-O0`, `repeat=20`, `skip_other=true`.
2. **Or dispatch `CI (targeted)`** via GitHub Actions with `actions: write`.

## Adding a sample & exit codes

Write `tests/samples/NN_topic.cs` (deterministic, warning-free, runtime inputs via variables/`args.Length` to
prevent Roslyn folding, explicit `CultureInfo` or `NAME.env` for culture tests, unhandled exceptions to test
exit `134`), verify with `dotnet run`, record with `tests/run.sh --regen NN_topic`, and verify with
`tests/run.sh --all-opts NN_topic`.

| Situation | .NET | csharpc |
|---|---|---|
| Normal completion (`void`/`int Main`) / `Environment.Exit(n)` | `0` / `n` | `0` / `n` (flushes stdout first) |
| Unhandled exception | `134` (`SIGABRT`) | `134` (`abort()` in `csrt`) |
| C# compile error | `1` | `1` (no binary produced) |

## Verifier, size budgets & checksec

- Every LLVM module runs through the LLVM verifier before optimization; invalid IR exits `70` and writes
  `<output>.invalid.ll`. Debug with `--dump-cfg`, `--emit llvm-ir`, `CSHARPC_TRACE=1`, and `gdb`
  ([07-spike-log.md](07-spike-log.md)).
- `tests/size.sh` enforces per-program budgets in `tests/size/budgets/<program>.txt` (`size + max(4 KiB, 3 %)`
  with `--print` printing budget lines) and runs `tools/checksec.sh --check` on Linux (full RELRO, NX stack,
  4 KiB-separated code with 64 KiB-congruent AArch64 segments).
