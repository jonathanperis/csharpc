# NativeAOT Runtime Suite Parity Harness

Compiles and runs `dotnet/runtime`'s non-mobile `src/tests/nativeaot/` suites through both real .NET NativeAOT
(`dotnet publish -p:PublishAot=true`) and `csharpc` (via `Csharpc.PublishAot.targets` or `--fork-dotnet` with the
zero-ILCompiler fork SDK from `tools/dotnet-fork/`), comparing exit codes (typically `100` on pass) and stdout
byte-for-byte against NativeAOT (ADR 0016).

## Pinned Upstream Source

- Repository: `dotnet/runtime`
- Tag / Commit: `v11.0.0` (`deae2e32bf0e018e09d64597b7c59b62b73bb3ce`) — matches `.NET 11.0.100` / `Microsoft.DotNet.ILCompiler 11.0.0`
- Sparse checkout destination: `/tmp/m8-aot-suite-src` (never inside this repo)
- Build/work/log destination: `/tmp/m8-aot-suite-work`

## Running

```bash
export PATH="$HOME/.dotnet11:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
tools/m8-aot-suite/run.sh            # fetch + build csharpc + run all 32 in-scope suites (Csharpc.PublishAot.targets)
tools/m8-aot-suite/run.sh --fork-dotnet /tmp/dotnet-csharpc-sdk/dotnet -j 2  # run through the zero-ILCompiler fork SDK
tools/m8-aot-suite/run.sh -j 4       # run 4 tests in parallel
tools/m8-aot-suite/run.sh --no-fetch --no-build AttributeTrimming StackTraceMetadata
```

Flags: `[-j N] [--src DIR] [--work DIR] [--fork-dotnet BIN] [--no-fetch] [--no-build] [FILTER...]`.

## Layout & Scope

- `fetch.sh`: Sparsely clones `src/tests/nativeaot` at the pinned commit into `/tmp/m8-aot-suite-src`.
- `excluded.tsv`: Explicit skip list for **24** `.csproj` files: `nativeaot.csproj` (`merged-runner`), `MobileSmokeTest` (`mobile-only`), 8 helper libraries (`Runtime112629`, `GenerateUnmanagedEntryPoints`, `AggregateExecutableLibrary`, and `TrimmingBehaviors` dependencies), 2 Windows-only (`ControlFlowGuard`, `Win32Resources`), 11 ILCompiler-internal (`Determinism`, `DwarfDump`, 7 `HardwareIntrinsics/*`, 2 `MultiModule/*`), and `Preinitialization` (`ILCompiler-internal / COM`).
- `discover.py`: Validates every `.csproj` in `src/tests/nativeaot` is accounted for, generates standalone `net11.0` repro projects in `/tmp/m8-aot-suite-work/repros/`, builds native helpers (`PInvokeNative`, C++ drivers for `SharedLibrary` and `CustomMainWithStubExe`, and static library `CustomMainNative` for `CustomMain`), and splits multi-runner suites (`UnitTests` -> 9 tests, `TrimmingBehaviors` -> 6 tests) into independent repros for **32** total in-scope tests (currently **32/32** passing on the fork SDK, median `361 vs 1,716 KiB`).
- `run.sh`: Publishes and runs each repro under NativeAOT and `csharpc` (via `Csharpc.PublishAot.targets` or `--fork-dotnet BIN`), recording logs and `results/<id>.tsv`.
- `analyze.py`: Summarizes NativeAOT parity (`PASS`, `COMPILE-UNSUPPORTED`, `COMPILE-ERROR`, `COMPILE-CRASH`, `RUNTIME-DIFF`, `RUNTIME-CRASH`), compile time/size vs NativeAOT, and ranked blockers into `/tmp/m8-aot-suite-work/summary.md`.
