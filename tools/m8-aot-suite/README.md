# M8 NativeAOT SmokeTests Parity Harness

Compiles and runs `dotnet/runtime`'s `src/tests/nativeaot/SmokeTests` through both real .NET NativeAOT
(`dotnet publish -p:PublishAot=true`) and `csharpc` (`Csharpc.PublishAot.targets`), comparing exit codes
(typically `100` on pass) and stdout byte-for-byte against NativeAOT (ADR 0016).

## Pinned Upstream Source

- Repository: `dotnet/runtime`
- Tag / Commit: `v11.0.0` (`deae2e32bf0e018e09d64597b7c59b62b73bb3ce`) — matches `.NET 11.0.100` / `Microsoft.DotNet.ILCompiler 11.0.0`
- Sparse checkout destination: `/tmp/m8-aot-suite-src` (never inside this repo)
- Build/work/log destination: `/tmp/m8-aot-suite-work`

## Running

```bash
export PATH="$HOME/.dotnet11:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
tools/m8-aot-suite/run.sh            # fetch + build csharpc + run all 25 in-scope SmokeTests
tools/m8-aot-suite/run.sh -j 4       # run 4 tests in parallel
tools/m8-aot-suite/run.sh --no-fetch --no-build AttributeTrimming StackTraceMetadata
```

## Layout & Scope

- `fetch.sh`: Sparsely clones `src/tests/nativeaot/SmokeTests` at the pinned commit into `/tmp/m8-aot-suite-src`.
- `excluded.tsv`: Explicit skip list for the 17 `.csproj` files that are Windows-only (`ControlFlowGuard`, `Win32Resources`), ILCompiler-internal (`Determinism`, `DwarfDump`, `HardwareIntrinsics/*`, `MultiModule/*`, `Preinitialization`), unmanaged-host (`SharedLibrary`), or helper libraries (`TrimmingBehaviors/Library`, `ShimLibrary`).
- `discover.py`: Validates every `.csproj` in `SmokeTests` is accounted for, generates standalone `net11.0` repro projects in `/tmp/m8-aot-suite-work/repros/`, compiles `PInvokeNative` shared library for `PInvoke`, and splits multi-runner suites (`UnitTests` -> 9 tests, `TrimmingBehaviors` -> 6 tests) into independent repros for 25 total in-scope tests.
- `run.sh`: Publishes and runs each repro under NativeAOT and `csharpc`, recording logs and `results/<id>.tsv`.
- `analyze.py`: Summarizes NativeAOT parity (`PASS`, `COMPILE-UNSUPPORTED`, `COMPILE-ERROR`, `COMPILE-CRASH`, `RUNTIME-DIFF`, `RUNTIME-CRASH`), compile time/size vs NativeAOT, and ranked blockers into `/tmp/m8-aot-suite-work/summary.md`.
