# Testing & CI

Correctness rule: **byte-identical stdout and exit code to real .NET 11** (or `PublishAot` where `.aot` notes a JIT difference). Never edit `.expected` files by hand.

## Command cheatsheet

| Goal | Command |
|---|---|
| Run all samples / filter / `--all-opts` (`-O0` & `-O2`) | `tests/run.sh` · `tests/run.sh 06` · `tests/run.sh --all-opts` |
| Parallel jobs / deterministic CI shard / flake hunt | `CSHARPC_JOBS=4 tests/run.sh` · `--shard 0/4` · `--repeat 20 544` |
| Re-record `.expected`/`.exitcode` from `.NET` | `tests/run.sh --regen [name]` |
| Compile via `dotnet build` -> IL (`App.dll`) | `tests/run.sh --via-il -O0 [name]` (`CSHARPC_IL_BUILD=dir`) |
| Run with self-hosted native compiler / verify oracle | `CSHARPC_NATIVE=path tests/run.sh` · `tests/check-oracle.sh` |
| Conformance corpora (`195` / `258` programs) | `tests/conformance.sh -j 4` · `tests/conformance2.sh -j 4` |
| Programs, `.csproj`, IL libs, hosting, native shims | `tests/programs.sh`, `projects.sh`, `il.sh`, `hosting.sh`, `framework-native.sh` |
| `PublishAot` & zero-ILCompiler fork SDK suites | `tests/publish-aot.sh`, `tests/dotnet-fork.sh`, `tests/sdk-publish-aot.sh` |
| Upstream `dotnet/runtime` NativeAOT parity suites | `tools/m8-aot-suite/run.sh` (`32` suites) · `tools/m8-libs-aot-suite/run.sh` (`59` tests) |
| Size budgets + `checksec` / DWARF `gdb`/`lldb` / CoreLib slicer / Repro | `tests/size.sh` · `tests/debuginfo.sh` · `tests/slicer.sh` · `tests/reproducible.sh` |
| WebAssembly (`wasm32-wasip1`, WASI SDK 24 + wasmtime) | `CSHARPC_TEST_TARGET=wasm32-wasip1 tests/run.sh NAME` |
| Android (`aarch64-linux-android`, `x86_64-linux-android`) | `tests/android.sh` (IR/triple checks everywhere; full NDK ELF + `--nativelib` checks when NDK present) |

Env vars: `DOTNET`, `CSHARPC_OPT` (`-O2`), `CSHARPC_TEST_TIMEOUT` (`20` s), `CSHARPC_TEST_TARGET`, `CSHARPC_HEAVY_MEMORY_MB` (`8192`).

## Differential oracle & execution modes

```text
tests/samples/sample.cs
  |--[record]--> dotnet run sample.cs --> sample.expected (+ .exitcode)
  '--[check]---> csharpc sample.cs ----> ./sample --> diff stdout + exit
```

- **Oracle & diagnostics:** `dotnet run sample.cs` records stdout and nonzero exit status (`.exitcode`). Rejection samples (`.diagnostics`) require csharpc to exit `1` with exact stderr while `--regen` still checks `.NET` validity. `--via-il` tests `dotnet build` -> `csharpc NAME.dll`; `CSHARPC_NATIVE` tests self-hosted `csharpc` (`native-known-failures.txt` is empty).
- **Parallelism (`CSHARPC_JOBS=N`):** Pass 1 warms `~/.cache/csharpc`; `tests/serial-samples.txt` runs serially at pass end; `tests/heavy-samples.txt` runs alone (`CSHARPC_HEAVY_MEMORY_MB`). CI uses `4` jobs (Linux/Windows/Wasm) and `3` (macOS).

### Conformance corpora

- **Conformance 1 (`tests/conformance.sh`, 195 programs, 20 areas):** Single-feature language, generics, exceptions, patterns, async, iterators, LINQ, BCL, and interop checks; **195 / 195 (100 %)** passing across all `test (<platform>)` gates.
- **Conformance 2 (`tests/conformance2.sh`, 258 programs, 32 areas):** Adversarial spec and edge-case checks (two-pass exception filters, evaluation order, `.cctor` cycles, array covariance, delegate thunks, `Type.FullName`); **258 / 258 (100 %)** passing with empty `tests/conformance2/known-failures.txt`.
- **Documented intentional differences:** Lazy per-type static init ([03-lowering.md](03-lowering.md#static-initialization)), host culture ([19-globalization.md](19-globalization.md); pinned invariant in tests), and closed-world assembly-qualified generic `FullName` ([ADR 0018](adr/0018-reflection-metadata.md), [12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection)).

## Platforms & special oracles

- **Culture & `.aot`:** Recordings come from Linux (`LC_ALL=C.UTF-8`). macOS/Windows pin `InvariantCulture`
  via `tests/oracle-hook` and `tests/culture-pin/CulturePin.cs`; `NAME.env` overrides both sides. Samples
  with `NAME.aot` record/verify from `dotnet publish -p:PublishAot=true` instead of the JIT.
- **OS rules (`tests/platform-skips.txt`):** OS-dependent `.NET` differences go in `platform-skips.txt`
  (`SKIP` or `live:`, which runs `.NET` on-host at test time), never csharpc bugs. macOS needs `bash 4+` +
  GNU coreutils; `tests/debuginfo.sh` runs `gdb` on Linux, `lldb` on macOS, and Python formatter unit tests on
  all platforms. Windows (Git Bash, `core.autocrlf=false`) converts `\n`
  -> `\r\n` and maps exit `0xE0434352` (`127` -> `134`).
- **WebAssembly (`wasm32-wasip1`):** `tests/wasm-run.sh` runs under wasmtime (`8 MiB` stack) against Linux
  recordings; CI runs `tests/framework-native.sh` (`--framework-native-path`) and `310_gc_roots_in_locals`
  with `CSRT_GC_STRESS=1` ([ADR 0011](adr/0011-wasm32.md)). Informational workflows (`GC nursery`, `GC
  concurrent`, `Program as IL`, `Benchmarks`, `TechEmpower`) run weekly or on matching `ci/<topic>*` branches.

## CI

- **Merge bar:** Five jobs — `test (x86-64)`, `test (arm64)`, `test (macos-arm64)`, `test (windows-x64)`,
  `test (wasm32-wasi)` (`.github/workflows/ci.yml`) — plus, on `src/**` changes, three `Bootstrap` checks
  (`Roslyn hosted from IL`, `csharpc compiles csharpc (-O0)` and `(-O2)`).
- **Sharding & PR optimizations:** LPT bin-packing (`tests/sample-weights.txt`, `tools/ci-plan.sh coverage`)
  across `6` (x64/win), `5` (arm64/wasi), and `4` (macos) shards. `macos-arm64` runs `-O2` only on PRs
  (`REDUCED_PR_PLATFORMS`) and `-O0`/`-O2` on `main` pushes and nightly `04:00 UTC`; `check-oracle.sh` checks
  PR-touched tests on PRs and full suites on `main`.
- **Skips:** `docs/**`/`*.md`/license-only changes skip compiler suites when an ancestor's 5 `test` jobs are
  green; identical-tree pushes to `main` skip via `tree (identical tested tree)` and still trigger `Release`.
- **Targeted runs (`partial (<platform>)`):** Push a `ci/**` branch with a `CI-Only:` trailer or `ci/targets`
  file (delete before merge), or dispatch `CI (targeted)`. Never gates merges or triggers releases:
  ```text
  CI-Only: filter=544_blocking_collection platforms=macos-arm64 repeat=20
  ```

## Sample rules, exit codes & binary checks

- **Authoring:** Write deterministic, warning-free `tests/samples/NN_topic.cs` (use variables/`args.Length` to prevent folding), record with `tests/run.sh --regen NN_topic`, and verify with `tests/run.sh --all-opts NN_topic`.
- **Exit codes & checks:** Normal exit `0`/`n`, unhandled exception `134`, compile error `1`. Every LLVM module passes the LLVM verifier (invalid IR exits `70` writing `<out>.invalid.ll`). `tests/size.sh` enforces `tests/size/budgets/<prog>.txt` (`size + max(4 KiB, 3 %)`) plus Linux `tools/checksec.sh --check` (Full RELRO, NX, 4 KiB separate-code, 64 KiB-congruent AArch64).

## Reproducible builds

`tests/reproducible.sh` (gated in Linux CI on `x86-64` and `arm64`) compiles representative samples twice from
separate fresh `XDG_CACHE_HOME` directories and distinct output directories and asserts identical `sha256sum`:

```sh
CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH="$(git log -1 --format=%ct)" \
  XDG_CACHE_HOME=/tmp/csharpc-cache csharpc -c Release -O2 --cpu x86-64-v2 \
  -p:PathMap="$PWD=/src" App.csproj -o out/App
```

- **Pinned inputs:** `.NET 11` SDK (`11.0.1xx`), `libLLVM 18`, `clang 18`, `lld 18`, target triple/sysroot/libc,
  `--cpu` (`x86-64-v2` on x86-64, `generic` on ARM64), `CSHARPC_OPT_UNITS=1`, `SOURCE_DATE_EPOCH`, and a fixed
  or isolated `XDG_CACHE_HOME` (so cached corelib/runtime artifacts match the pinned toolchain).
- **Known sources of non-determinism:** host `--cpu` auto-detection, varying parallel optimization unit counts
  (`CSHARPC_OPT_UNITS != 1`), unmapped absolute source paths embedded in stack traces (`<PathMap>` or
  `StackTraceSupport=false` normalizes them) and `-g` DWARF debug info, and non-Linux linker metadata (macOS
  `ld64` UUID/codesign and Windows PE timestamps unless pinned via `--linker-arg`).
