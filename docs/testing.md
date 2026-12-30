# Testing & CI

`csharpc` follows one strict rule: every compiled program must match real **`.NET 11`** (`dotnet run`) byte for byte on stdout and exit code. Where NativeAOT intentionally differs from the JIT, a `.aot` marker records the difference and `PublishAot` becomes the oracle instead. Never edit `.expected` files by hand.

## Common test commands

| Goal | Command |
|---|---|
| Run all samples, filter by prefix, or run both `-O0` and `-O2` | `tests/run.sh`, `tests/run.sh 06`, `tests/run.sh --all-opts` |
| Run in parallel, execute a CI shard, or hunt flakes | `CSHARPC_JOBS=4 tests/run.sh`, `--shard 0/4`, `--repeat 20 544` |
| Re-record `.expected` and `.exitcode` from real `.NET` | `tests/run.sh --regen [name]` |
| Compile via `dotnet build` and lower from IL (`App.dll`) | `tests/run.sh --via-il -O0 [name]` (set `CSHARPC_IL_BUILD=dir` to reuse builds) |
| Test with a self-hosted native compiler | `CSHARPC_NATIVE=path tests/run.sh` |
| Verify recorded expectations still match `.NET` | `tests/check-oracle.sh` |
| Run conformance corpora (`195` and `258` programs) | `tests/conformance.sh -j 4`, `tests/conformance2.sh -j 4` |
| Run larger apps, `.csproj`, IL libs, hosting, and native shims | `tests/programs.sh`, `projects.sh`, `il.sh`, `hosting.sh`, `framework-native.sh` |
| Test `PublishAot` and the zero-ILCompiler fork SDK | `tests/publish-aot.sh`, `tests/dotnet-fork.sh`, `tests/sdk-publish-aot.sh` |
| Run upstream `dotnet/runtime` NativeAOT parity suites | `tools/m8-aot-suite/run.sh` (`32` suites), `tools/m8-libs-aot-suite/run.sh` (`59` tests) |
| Check size budgets, `checksec`, DWARF, slicer, and reproducibility | `tests/size.sh`, `tests/debuginfo.sh`, `tests/slicer.sh`, `tests/reproducible.sh` |
| Run under WebAssembly (`wasm32-wasip1`, `wasm32-wasip2`, `browser-wasm`; WASI SDK 27 + `wasmtime v48+` / Node / Chromium) | `CSHARPC_TEST_TARGET=wasm32-wasip1 tests/run.sh NAME`, `tests/wasm-reactor.sh`, `tests/wasm-wasip2.sh`, `tests/browser-wasm.sh` |
| Check Android NDK targets (`aarch64` / `x86_64-linux-android`) | `tests/android.sh` (NDK ELF/link checks), `tests/android-emulator.sh` (API 34 KVM emulator execution in `.github/workflows/android-emulator.yml`) |

Useful test-runner environment variables: `DOTNET`, `CSHARPC_OPT` (defaults to `-O2`), `CSHARPC_TEST_TIMEOUT` (defaults to `20` s), `CSHARPC_TEST_TARGET`, and `CSHARPC_HEAVY_MEMORY_MB` (`8192`).

## How the differential oracle works

```text
tests/samples/sample.cs
  |--[record]--> dotnet run sample.cs --> sample.expected (+ .exitcode)
  '--[check]---> csharpc sample.cs ----> ./sample --> diff stdout + exit
```

- **Expectations and diagnostics:** `dotnet run sample.cs` records stdout and any non-zero exit status (`.exitcode`). Negative tests carry a `.diagnostics` file requiring `csharpc` to exit `1` with matching stderr while `--regen` still verifies the source compiles under real `.NET`.
- **Alternate front-ends:** `--via-il` compiles through `dotnet build` and feeds `NAME.dll` to `csharpc`. Setting `CSHARPC_NATIVE` runs the suite using the self-hosted native `csharpc` binary (`native-known-failures.txt` is empty).
- **Parallel runs (`CSHARPC_JOBS=N`):** Pass 1 warms `~/.cache/csharpc`. Samples listed in `tests/serial-samples.txt` run serially at the end of a pass, and memory-heavy tests in `tests/heavy-samples.txt` run alone (`CSHARPC_HEAVY_MEMORY_MB`). CI uses `4` jobs on Linux, Windows, and Wasm, and `3` on macOS.

### Conformance corpora

- **Conformance 1 (`tests/conformance.sh`, 195 programs across 20 areas):** Focused single-feature tests covering language rules, generics, exceptions, patterns, async, iterators, LINQ, BCL APIs, and interop. All **195 / 195 (100 %)** pass across every CI platform.
- **Conformance 2 (`tests/conformance2.sh`, 258 programs across 32 areas):** Adversarial spec and edge-case tests covering two-pass exception filters, evaluation order, `.cctor` cycles, array covariance, delegate thunks, and `Type.FullName`. All **258 / 258 (100 %)** pass, with an empty `tests/conformance2/known-failures.txt`.
- **Documented intentional differences:** Lazy per-type static initialization ([lowering.md](lowering.md#static-initialization)), host culture ([globalization.md](globalization.md); pinned invariant during tests), and closed-world assembly-qualified generic `FullName` ([ADR 0018](adr/0018-reflection-metadata.md), [corelib.md](corelib.md#type-metadata-systemtype-reflection)).

## Platforms and special oracles

- **Culture pinning and `.aot`:** Reference recordings are generated on Linux with `LC_ALL=C.UTF-8`. On macOS and Windows, `tests/oracle-hook` and `tests/culture-pin/CulturePin.cs` pin `InvariantCulture`; a `NAME.env` file overrides environment variables for both runs. Samples with a `NAME.aot` file record and compare against `dotnet publish -p:PublishAot=true` instead of the JIT.
- **OS-specific differences (`tests/platform-skips.txt`):** When `.NET` itself behaves differently across operating systems, record it in `platform-skips.txt` using `SKIP` or `live:` (which runs `.NET` on the host at test time) rather than treating it as a `csharpc` bug.
- **macOS and Windows notes:** macOS needs `bash 4+` and GNU coreutils; `tests/debuginfo.sh` runs `gdb` on Linux, `lldb` on macOS, and Python pretty-printer unit tests on all platforms. Windows runs under Git Bash with `core.autocrlf=false`, normalizing `\n` to `\r\n` and mapping exit code `0xE0434352` (`127` to `134`).
- **WebAssembly (`wasm32-wasip1`, `wasm32-wasip2`, `browser-wasm`):** `tests/wasm-run.sh` executes modules under `wasmtime v48+` with an `8 MiB` stack against Linux recordings. CI also runs `tests/wasm-reactor.sh`, `tests/wasm-wasip2.sh`, `tests/browser-wasm.sh`, `tests/framework-native.sh`, and `310_gc_roots_in_locals` under `CSRT_GC_STRESS=1` ([WebAssembly](webassembly.md), [ADR 0011](adr/0011-wasm32.md)). Additional workflows (`android-emulator.yml`, `GC nursery`, `GC concurrent`, `Program as IL`, `Benchmarks`, `TechEmpower`) run on matching path filters, weekly, or on matching `ci/<topic>*` branches.

## CI

- **Merge gate:** Every pull request must pass six platform jobs — `test (x86-64)`, `test (arm64)`, `test (macos-arm64)`, `test (windows-x64)`, `test (windows-arm64)`, and `test (wasm32-wasi)` (`.github/workflows/ci.yml`). Changes touching `src/**` must also pass `Bootstrap` (`Roslyn hosted from IL` and `csharpc compiles csharpc (-O2)` on PRs; `-O0` and `-O2` on `main`/nightly; identical-tree pushes skip on `main`).
- **Two-stage PR gate, batching, and caching:** Pull requests build `csharpc` and `tools/batch-merger` once per native platform, cache toolchains, NuGet packages, `~/.cache/csharpc`, ReadyToRun images, and `ObjectCache` (`CSHARPC_CACHE_DIR`), and run `x86-64` first before launching `arm64`, `macos-arm64`, `windows-x64`, `windows-arm64`, and `wasm32-wasi`. PRs run `-O2` only in `2` batched shards per platform (`CSHARPC_BATCH=1`, per-sample isolated process execution with automatic standalone fallback on any compile error or diff mismatch) and `-O2` in `tests/il.sh`. Nightly `04:00 UTC` runs stay unbatched across `-O0` and `-O2` (`4` shards Linux x64/Windows, `3` Linux ARM64/Wasm/macOS). `check-oracle.sh` checks PR-touched tests on PRs and full suites on `main`.
- **Satellite schedules:** `Program as IL` (`il-main.yml`) runs nightly at `05:00 UTC` (with parallel `CSHARPC_JOBS=4` and cached IL builds) and on `ci/il-**`. `Release` (`release.yml`) publishes rolling `latest-main` builds nightly at `08:00 UTC` when `main` advances past a green full gate, with `retention-days: 1` on intermediate artifacts.
- **Fast skips:** Docs-only changes (`docs/**`, `*.md`, license files) skip compiler suites when an ancestor already has all six green `test` jobs. Identical-tree pushes to `main` pass via `tree (identical tested tree)` (and skip `Bootstrap` and `Android Emulator` when already green on the merged PR head).
- **Targeted runs (`partial (<platform>)`):** For focused debugging, push a `ci/**` branch with a `CI-Only:` commit trailer or a `ci/targets` file (remove it before merging), or dispatch `CI (targeted)`. Targeted runs never gate merges or trigger releases:

```text
CI-Only: filter=544_blocking_collection platforms=macos-arm64 repeat=20
```

## Writing samples, exit codes, and binary checks

- **Authoring a sample:** Write a deterministic, warning-free program in `tests/samples/NN_topic.cs` (use variables or `args.Length` so `-O2` cannot constant-fold away the test). Record its output with `tests/run.sh --regen NN_topic`, then verify with `tests/run.sh --all-opts NN_topic`.
- **Exit codes and IR verification:** Normal exit returns `0` or the requested code, an unhandled exception returns `134`, and a compile error returns `1`. Every LLVM module runs through the LLVM verifier; invalid IR exits `70` and writes `<out>.invalid.ll`.
- **Size and hardening budgets:** `tests/size.sh` enforces per-program budgets in `tests/size/budgets/<prog>.txt` (`size + max(4 KiB, 3 %)`) and runs `tools/checksec.sh --check` on Linux (Full RELRO, NX, 4 KiB separate code, and 64 KiB-congruent segments on AArch64).

## Reproducible builds

`tests/reproducible.sh` runs in CI on Linux (`x86-64` and `arm64`), macOS (`arm64`), and Windows (`x64`). It compiles representative programs twice using separate fresh `XDG_CACHE_HOME` directories and distinct output paths, then asserts identical `sha256sum` / `shasum -a 256` hashes:

```bash
CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$(git log -1 --format=%ct)" \
  XDG_CACHE_HOME=/tmp/csharpc-cache csharpc -c Release -O2 --cpu x86-64-v2 \
  -p:PathMap="$PWD=/src" App.csproj -o out/App
```

To reproduce a build bit for bit, pin these inputs:

- Toolchain versions: `.NET 11` SDK (`11.0.1xx`), `libLLVM 20`, `clang 20`, `lld 20`, plus target triple, sysroot, and libc.
- Target CPU: `--cpu x86-64-v2` on x86-64, or `--cpu generic` on ARM64.
- Compiler determinism flags: `CSHARPC_OPT_UNITS=1`, `SOURCE_DATE_EPOCH`, and a fixed or isolated `XDG_CACHE_HOME` so cached corelib and runtime artifacts match the pinned toolchain.

Common sources of non-determinism include host `--cpu` auto-detection, varying parallel optimization unit counts (`CSHARPC_OPT_UNITS != 1`), unmapped absolute source paths embedded in stack traces (normalize them with `<PathMap>` or `StackTraceSupport=false`), `-g` DWARF debug info, and non-Linux linker metadata (macOS `ld64` UUID/codesign or Windows PE timestamps unless pinned via `--linker-arg`).
