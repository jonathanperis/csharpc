# AGENTS.md

Guidance for automated coding agents (and humans) working on csharpc — a C# front-end for LLVM that
compiles C# source to native executables (Roslyn front-end → Roslyn ControlFlowGraph → LLVM IR).
Human-oriented docs live in [README.md](README.md) and [docs/](docs/).

## Project goal and the one rule

csharpc is an LLVM front-end for C#, used two ways: as a standalone compiler (`csharpc app.cs -o app`,
the way rustc is used), and as the AOT layer of the .NET toolchain — a drop-in replacement for
NativeAOT behind `PublishAot` (ADR 0016) — beating NativeAOT on security first, speed second, size third.
The compiler is written in C#; the runtime uses C where it is the right tool (GC, unwinding, threads,
OS boundaries) and C# for library code (ADR 0017).

The standing goal is to be better than .NET in every area — drop-in compatible, faster, safer and smaller —
and to prove it in CI (docs/capabilities.md#quality-bar); a size or speed regression is a bug.
Priorities, in order: **security, speed, size.** A security measure may cost speed and size; a measured
speed gain may cost size (numbers in the commit, budget raised with that reason); size never justifies
weaker security or a speed loss.
The drop-in target is 100 % parity with .NET NativeAOT: what works under `PublishAot` must work with
csharpc; what NativeAOT can't do (run-time code generation) stays an explicit diagnostic. The JIT is the
test oracle and a benchmark baseline. New driver/SDK options use NativeAOT's MSBuild property names
(ADR 0016), and every feature must also work through the IL front-end. Current verified baselines:
- **Standalone `csharpc` CLI on TechEmpower ASP.NET Core `Platform`** (`2026-12-16`, `5f9b4bb4`, run
  `49681026139`, 14/14 jobs green): **212 better, 224 ties, 20 worse** of 456 metrics vs NativeAOT
  (**95.6 %** beating/tying), `0` errors across `37/37` load levels, binary `15.90 vs 16.18 MiB`,
  container `32.19 vs 32.47 MiB`, start-up `631 vs 669 ms` (tie), build time `84 vs 27 s`.
- **Drop-in zero-ILCompiler `.NET 11` fork SDK (`tools/dotnet-fork/`)**: `tests/dotnet-fork.sh` (`58/58`
  checks), `tests/sdk-publish-aot.sh` passing `dotnet/sdk` `v11.0.100` `PublishAot` (`34/34`),
  `tools/m8-aot-suite/` passing `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` (`32/32`, median
  `361 vs 1,716 KiB`), and `tools/m8-libs-aot-suite/` passing `src/libraries/**/TrimmingTests` (`59/59`,
  `58/59` smaller than NativeAOT, median `1,485 vs 2,455 KiB`).
- **TechEmpower via ordinary `dotnet publish -p:PublishAot=true` on the zero-ILCompiler fork SDK**
  (`2026-12-26`, `87cca083`, default run `51881647095` + PGO run `51881652145`, `.NET 11.0.101`,
  `zero_ilcompiler: true`): default **219 better, 226 ties, 11 worse** of 456 metrics vs NativeAOT
  (**97.6 %** beating/tying; worse cells cut `36 -> 11`), `0` errors across `37/37` load levels, clean
  sweeps on `JSON` (`61/12/0`), `Single query` (`48/25/0`), `Data updates` (`19/42/0`), and `Cached queries`
  (`16/45/0`), `1.23×–8.97×` lower load-level peak RSS (`37/37` better, `0` worse), idle RSS `31.2 vs 38.6 MiB`,
  start-up `457 vs 445 ms` (tie), executable `16.24 vs 16.17 MiB`, container `32.52 vs 32.45 MiB`, build
  `91 vs 26 s` (`report` exited `1` solely on a transient `interim` JIT image build failure). With 2-pass
  LLVM PGO (`51881652145`, `14/14` `SUCCESS`): **174 better, 270 ties, 12 worse** (**97.4 %**), `Deployment
  4/0/1` (`428 vs 445 ms`, `30.8 vs 38.6 MiB`, `15.74 vs 16.17 MiB`, `32.03 vs 32.45 MiB`, build `273 vs 34 s`),
  clean sweep on `Plaintext` (`19/30/0`), and `interim` `96/15/16` (vs `70/38/19` default).
- **CI microbenchmarks** (`2026-12-30`, `47ee6939` / merged `1df9f2dd`, run `52791154207`, 6/6 jobs green, 24 programs):
  x86-64 `-O2` beats `.NET 11 JIT` **`24/24`** and NativeAOT **`23/24`** (`1` tie, **`0` losses**); ARM64 `-O2`
  beats `.NET 11 JIT` `23/24` (`exprtree` `49 vs 45 ms` CPU), sweeps **`24/24` raw wall wins** vs NativeAOT,
  and hits **`20` faster / `4` ties / `0` losses** on CPU vs NativeAOT (`asyncfanout`, `quicksort`,
  `spectralnorm`, `spectralnorm_parallel`).
- **Differential & real-world parity:** `1,191` differential samples (`tests/samples/*.cs`), `453`
  conformance tests (`195` + `258`), `15` larger programs, `247/249` (**99.2 %**) Microsoft compatibility
  corpus parity (remaining 2 resolved on `main` via #1171), and `-O0`/`-O2` self-hosting.

**The rule:** a program compiled by csharpc must behave exactly like the same program under real
.NET — byte-identical stdout and the same exit code. A silent difference (wrong output) is the worst
possible bug; an explicit "not supported by csharpc yet" diagnostic is always preferable to guessing.

## Setup

- Linux x86-64/ARM64, macOS ARM64 or Windows x64/ARM64, .NET 11 SDK (`global.json`: .NET 11 GA,
  SDK 11.0.100 rolling forward to the latest 11.0.1xx patch; CI installs that patch, prereleases never), LLVM 20 primary (`libLLVM-20.so`, Homebrew `llvm@20` on macOS, LLVM-MinGW's
  `libLLVM-20.dll` on Windows; `libLLVM` 18–20 supported, or set `CSHARPC_LIBLLVM`) and `clang` (linker driver, runtime
  compiler; on macOS Homebrew's clang 20, plus the Xcode Command Line Tools for the SDK and linker;
  on Windows LLVM-MinGW's clang, with the test scripts run from Git Bash).
- WebAssembly (`--target wasm32-wasip1` / `wasm32-wasip2` / `browser-wasm`) also needs WASI SDK 27 primary (`WASI_SDK_PATH`; LLVM 20 `clang`; WASI SDK 29+ supported), `wasmtime` (`v48+`) on `PATH`, and `wasm-tools` for Preview 2 component packaging of reactors (plus Node.js / headless Chromium for `browser-wasm`).
- If the SDK is installed side by side: `export PATH=$HOME/.dotnet11:$PATH`.
- Recommended env: `DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`.

## Build and test

```bash
dotnet build src/Csharpc -c Release              # build the compiler
dotnet src/Csharpc/bin/Release/net11.0/csharpc.dll app.cs -o app   # compile a program

tests/run.sh --all-opts        # differential samples at -O0 and -O2 (must stay 100 % green)
tests/run.sh --shard 0/4       # one CI shard of that suite (INDEX/COUNT)
tests/conformance.sh -j 4      # C# conformance corpus 1 (must stay 100 %)
tests/conformance2.sh -j 4     # adversarial edge-case conformance corpus 2 (must stay 100 %)
tests/programs.sh              # larger real-world programs
tests/projects.sh              # .csproj input and dotnet build/run/publish integration
tests/publish-aot.sh           # PublishAot=true integration via Csharpc.PublishAot.targets
tests/dotnet-fork.sh           # zero-ILCompiler patched .NET 11 fork SDK (PublishAot=true)
tests/sdk-publish-aot.sh       # dotnet/sdk v11.0.100 GivenThatWeWantToPublishAnAotApp parity on fork SDK
tools/m8-aot-suite/run.sh      # dotnet/runtime v11.0.0 src/tests/nativeaot/ oracle comparison (--fork-dotnet for fork SDK, 32 suites)
tools/m8-libs-aot-suite/run.sh # dotnet/runtime v11.0.0 src/libraries/**/TrimmingTests NativeAOT comparison (59 tests across 25 libs)
tests/il.sh                    # libraries consumed only as DLLs / NuGet packages (IL front-end)
tests/hosting.sh               # NativeLib, CustomNativeMain, and unmanaged entry points
tests/ilc-compat.sh            # NativeAOT ilc CLI compatibility and response files
tests/framework-native.sh      # --framework-native-path native-shim linking
tests/wasm-reactor.sh          # WASI reactor (--nativelib), WIT exports, and component packaging
tests/wasm-wasip2.sh           # native wasm32-wasip2 components and exnref Wasm EH
tests/browser-wasm.sh          # browser-wasm host generation, [JSImport]/[JSExport], Node/Chromium
tests/android.sh               # Android NDK ELF/link checks (aarch64/x86_64-linux-android)
tests/android-emulator.sh      # live API 34 x86_64 Android emulator tests (including JavaMarshal)
tests/slicer.sh                # local/manual CoreLib slicer checks
tests/debuginfo.sh             # gdb-driven debug-info checks
tests/size.sh                  # binary-size budgets (a size regression is a failure)
benchmarks/run.sh              # csharpc vs .NET JIT vs NativeAOT (Markdown table)
CSHARPC_TEST_TARGET=wasm32-wasip1 tests/run.sh 40_try   # any suite, compiled for WebAssembly, run under wasmtime
```

Run the differential suite (at least the samples related to your change, ideally `--all-opts`)
before every commit that touches `src/`.

## Tests are recorded from real .NET

- Every test is a deterministic C# program plus `.expected` output (and `.exitcode` for non-zero
  exits, `.stdin` for input) recorded by running it under `dotnet run` — real .NET is the oracle.
  Where NativeAOT and the JIT differ, csharpc matches NativeAOT: give the sample a `NAME.aot` file (the
  difference, one line) and `--regen` records it from its PublishAot build (docs/testing.md).
- Add a test: write `tests/samples/NNN_name.cs`, then `tests/run.sh --regen NNN_name`, then
  `tests/run.sh --all-opts NNN_name`. Same pattern for `tests/conformance.sh --regen` and
  `tests/programs.sh --regen`.
- Never edit `.expected` files by hand. If csharpc's output differs, fix csharpc (or fix a
  non-deterministic test program), never the expectation.
- Test programs must be deterministic under real .NET too: no timing-, thread-scheduling-,
  culture- or hash-seed-dependent output, and no compiler warnings (they would end up in the
  recorded output).
- Every fixed miscompilation gets a minimal regression sample in `tests/samples/`.

## Repository layout

| Path | Contents |
|---|---|
| `src/Csharpc/Frontend` | Roslyn integration (parsing, binding, reference assemblies, project loading) |
| `src/Csharpc/CodeGen` | CFG → LLVM IR lowering; one `FunctionCodeGen.<Feature>.cs` partial per feature area |
| `src/Csharpc/CodeGen/Intrinsics.cs` | BCL members mapped directly to LLVM intrinsics / runtime calls |
| `src/Csharpc/corelib` | C# runtime contracts, OS interop shims, and remaining BCL shadows (`[Shadows("System.X")]`, see docs/corelib.md) |
| `src/Csharpc/upstream-types` | Type lists sliced from .NET's `System.Private.CoreLib` into `CsharpcUpstream.dll` (ADR 0023) |
| `src/Csharpc/Wasm` | WebAssembly-only whole-module IR passes (`exnref` Wasm EH, polling fallback, and GC root spilling, ADR 0011) |
| `src/Csharpc/Llvm` | Hand-written LLVM C API bindings (`[LibraryImport]`) |
| `src/Csharpc/Driver` | CLI, pipeline, toolchain/linking, runtime LTO |
| `src/Csharpc.Sdk` | MSBuild integration (`UseCsharpc` / `PublishCsharpc`) |
| `src/runtime` | C runtime (csrt): GC, exceptions, threads, async scheduler, console, remaining helpers |
| `tests/` | samples, conformance corpus, real programs, project tests, debug-info tests |
| `benchmarks/` | benchmark programs, harness, `RESULTS.md` |
| `docs/` | architecture, lowering, runtime, capabilities, benchmarks, ADRs (`docs/adr/`) |
| `tools/` | debugger pretty-printers, checksec, fuzzing harnesses, helper scripts |

## Where to make a change

- WebAssembly-only lowering: `src/Csharpc/Wasm` (`ExnRefLowering` for finalized `exnref` Wasm EH on LLVM 20+, `ExceptionLowering` polling fallback on LLVM 18–19 or `CSHARPC_WASM_EH=polling`, and `RootSpilling` across both `call` and `invoke` safepoints; ADR 0011). C runtime differences are behind `__wasi__`/`__wasm__`, corelib ones behind
  `CSHARPC_TARGET_WASI`. Throwing helpers are `CSRT_THROWS` (they return on polling wasm), and offsets into runtime
  objects must follow the pointer size (wasm32 has 4-byte pointers).

- A CoreLib type served from the framework's IL (`src/Csharpc/upstream-types/<library>.txt`, ADR 0023): no shadow, no `corelib` code for it; the build cuts it out of the
  shared framework's CoreLib (`tools/il-first/slicer`, `CsharpcUpstream.dll`). Corelib code that needs its internals uses `[UnsafeAccessor]`; the contract members it must provide (SR texts, the string-comparer family, throw helpers) are in `corelib/UpstreamSupport.cs`, chosen by the slicer's `csharpc` profile.
- New library surface: prefer C# in `src/Csharpc/corelib`; use `Intrinsics.cs` only for things that
  must map to an LLVM intrinsic or the C runtime. Keep C in `src/runtime` for GC, unwinding,
  threading and OS boundaries.
- New language feature: a focused `FunctionCodeGen.<Feature>.cs` / `ModuleCodeGen.<Feature>.cs`
  partial with small hooks into the existing dispatch, rather than growing shared files.
- Runtime code (ADR 0017): library-level logic goes in the C# corelib; the GC, exception dispatch,
  threads and OS boundaries stay in C, which is fine wherever it is the right tool — moving them to C#
  is an option only when a C# version is measured faster and as safe. New C outside those areas needs a
  reason in the commit. Speed outranks the language: optimize a slower C# port first (code and
  codegen), but keep C wherever it is faster or safer, with the numbers in the commit.
- OS-facing library code (files, environment, native libraries): C# in `src/Csharpc/corelib/IO`
  calling libc through `[DllImport]` (see `corelib/IO/Posix.cs`, docs/interop-io.md), not new C.
  Intrinsics outrank shadows in `CoreLib.Map`, so remove an intrinsic when a shadow replaces it.
- Generic code: always read types through `S(...)` / `TypeOf(op)` so substitution and corelib
  redirection apply.
- Per-OS behaviour: C runtime differences go behind `#ifdef __ANDROID__` / `#ifdef __APPLE__` / `#ifdef _WIN32`
  (docs/runtime.md, "Platforms"); libc constants, struct layouts and OS calls used by C# go behind
  `CSHARPC_TARGET_LINUX` / `CSHARPC_TARGET_ANDROID` / `CSHARPC_TARGET_MACOS` / `CSHARPC_TARGET_WINDOWS` in the corelib, chosen
  from the target triple, never the host. Windows reimplements the `Posix` class (`corelib/IO/Win32.cs`).
- Newlines: anything .NET writes as `Environment.NewLine` (WriteLine, AppendLine, multi-line exception
  messages) must use it (`ModuleCodeGen.NewLine`, `CSRT_NEWLINE` in C); it is `"\r\n"` on Windows.
- Shared runtime ABI (method-table header, object/string/array layout) is defined once in
  `src/runtime/csrt.h` and mirrored in `TypeMapper`/`ModuleCodeGen`; change all sides together.

## Debugging

- `--dump-cfg` prints Roslyn's control-flow graph per method; `--dump-il` prints decoded IL blocks; `--emit llvm-ir -O0` shows generated IR.
- `CSHARPC_TRACE=1` prints which symbol is being lowered (and stack traces of internal errors);
  `CSHARPC_WHY_LOWERED=<substring>` (or `CSHARPC_WHY=<substring>`) prints, for each compiled function whose name contains it, the chain of
  functions (or method-table slots) whose lowering first referenced it — what to look at when a binary grows.
- Optimization and codegen diagnostics: `CSHARPC_OPT_TIERED=0` disables Hot/Cold tiered parallel optimization, `CSHARPC_OPT_UNITS=<n>` overrides partition count, `CSHARPC_GENERIC_REPORT=<file>` writes the shared-generics report (ADR 0026), and `CSHARPC_DYNAMIC_TRACE=1` traces compile-time `dynamic` binding.
- Runtime GC diagnostics: `CSRT_GC_STATS=1` prints collection counts, pause times, and heap totals on exit; `CSRT_GC_STRESS=N` triggers a GC every `N` allocations.
- The system libLLVM is a release build without assertions: crashes inside LLVM usually mean
  malformed IR — use `gdb` and `--emit llvm-ir`.
- `-g` produces DWARF; `tools/gdb/csharpc.py` pretty-prints strings and arrays.
- `--sanitize=address,undefined` builds the runtime with sanitizers; `tools/fuzz/run.sh` fuzzes the
  C runtime's input handling (libFuzzer), `tools/fuzz/corelib.sh` diff-fuzzes the C# corelib against .NET.
- The runtime is cached in `~/.cache/csharpc`, keyed on sources and flags; so is the corelib, compiled
  to `CsharpcCoreLib.dll` and lowered from IL (ADR 0015). `--corelib source` binds its C# sources in the
  program instead; `CSHARPC_CORELIB_SURVEY=1 --il-survey` lowers every corelib method once (what the IL
  front-end can't lower yet).

## Code style

- C# 14, file-scoped namespaces, nullable enabled; match the surrounding code's naming and density.
- Comments explain *why* (semantics, .NET compatibility, LLVM pitfalls), not *what*.
- Exact .NET semantics include exception types and messages, number formatting (invariant
  culture), and evaluation order.

## Workflow: issue, branch, PR, report

Every change to this repository, whether a bug, a roadmap bullet, a docs fix or a CI change, goes through the same
five steps. Nothing is pushed to `main` directly.

**Open-issue WIP cap (max 10):** Keep at most **10 open issues** on GitHub at any time (excluding standing
infrastructure trackers such as `#633`). Whenever an issue is open, work on closing it before starting new work.
Do not open new issues — including follow-ups — while 10 or more issues are already open; finish and close
existing open issues first so the backlog stays small and every open issue is actively being worked on.

1. **Raise the issue first**, before any code, and fill in everything GitHub offers that applies:
   - a title naming the symptom or the capability, and a body with the context, how to reproduce it (or the
     acceptance criteria for a feature), the expected result from real .NET, and what is explicitly out of scope;
   - labels: the kind (`bug`, `enhancement`, `documentation`, `ci`), the area (`area: bcl`, `area: codegen`,
     `area: il-frontend`, `area: json`, `area: resources`, `area: runtime`, `area: drop-in`, `area: toolchain`), the
     platform where it is specific to one (`platform: macos`, `platform: windows`), and `reproduced` /
     `partially fixed` as the work shows it;
   - the assignee, the milestone (when one applies), and links to related issues and PRs.
   A bug is reproduced first (a failing sample or project test), then fixed.
2. **Work on a branch** from current `main`, named for the change (`fix/...`, `feat/...`, `docs/...`), one topic per
   branch. Keep it current by merging `main` into it. `tests/platform-skips.txt` is append-only, so conflicts there
   keep both sides.
3. **Open a PR that references the issue** (`Fixes #N` in the body, so merging closes it), with the same labels,
   assignee and milestone as the issue. The description says what changed and why, what the tests prove, and what stays
   an explicit "not supported by csharpc yet" diagnostic. A stacked PR is retargeted to `main` before its base merges,
   because deleting the base branch closes it.
4. **Merge only on green CI**: the six `test (<platform>)` jobs (below) on the PR's current head, plus, for a
   PR that touches `src/**`, the Bootstrap checks on that head, and no conflict with `main`. Merge with a merge commit, delete the branch and any worktree, and re-check the PRs that were
   waiting, since a merge can make them conflict.
5. **Report back on the issue and close it**: a comment with the fix (what was wrong, what changed, a link to the PR,
   the regression tests, and the limits that remain as diagnostics or follow-up issues), then close it. A follow-up
   found along the way gets its own issue once the open-issue count is under the 10-issue cap (not a silent TODO).
   An issue that is only partly solved stays open, labeled `partially fixed`, with the remainder stated.

## Commits and pull requests

- Imperative summary line; a body explaining what changed and why.
- Commit messages and PR descriptions contain no AI/tool attribution: no `Co-Authored-By` trailers
  for tools or models, no "generated by" footers, and no references to AI tooling in the repository.
- Do not commit build output (`bin/`, `obj/`), caches or local tool configuration.
- Keep `tests/run.sh --all-opts` and `tests/conformance.sh` green on every commit to `main`.
- CI's merge bar is the six `test (<platform>)` jobs and, for a PR that touches `src/**`, the Bootstrap
  checks on the same head ("Roslyn hosted from IL" and "csharpc compiles csharpc (-O2)"; pushes to `main`
  and nightly runs add `-O0`, and the native suite shards run nightly on `main` and on `ci/m6-**` pushes).
  PRs run two-stage (`x86-64` first, then `arm64`, `macos-arm64`, `windows-x64`, `windows-arm64`, `wasm32-wasi`) at `-O2`
  with Roslyn sample batching (`CSHARPC_BATCH=1`, automatic standalone fallback); nightly runs stay unbatched
  at `-O0` and `-O2`. Docs-only and identical-tree pushes skip suites when those checks are already green.
  A targeted run (`CI-Only:` trailer or `ci/targets` on a `ci/**` branch, or the "CI (targeted)" workflow)
  is labeled partial and is not that gate. `gh workflow run` is HTTP 403 from this checkout. See
  [docs/testing.md](docs/testing.md).
