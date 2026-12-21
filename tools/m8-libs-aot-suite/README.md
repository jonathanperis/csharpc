# NativeAOT Library `TrimmingTests` Parity Harness

Compiles and runs `dotnet/runtime`'s `src/libraries/**/TrimmingTests` (`RunNativeAotTestApps=true`) through both real `.NET 11` NativeAOT (`dotnet publish -p:PublishAot=true`) and `csharpc` (via `Csharpc.PublishAot.targets` or `--fork-dotnet` with the zero-ILCompiler fork SDK from `tools/dotnet-fork/`), comparing exit codes (expected `100`, matching NativeAOT) and reporting binary size and compile time (ADR 0016).

## Pinned Upstream Source

- Repository: `dotnet/runtime`
- Tag / Commit: `v11.0.0` (`deae2e32bf0e018e09d64597b7c59b62b73bb3ce`) — matches `.NET 11.0.100` / `Microsoft.DotNet.ILCompiler 11.0.0`
- Sparse checkout destination: `/tmp/m8-libs-aot-suite-src` (never inside this repo)
- Build/work/log destination: `/tmp/m8-libs-aot-suite-work`

## Running

```bash
export PATH="$HOME/.dotnet11:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
tools/m8-libs-aot-suite/run.sh                                                  # fetch + build csharpc + run all 59 tests (Csharpc.PublishAot.targets)
tools/m8-libs-aot-suite/run.sh --fork-dotnet /tmp/dotnet-csharpc-sdk/dotnet -j 2 # run through the zero-ILCompiler fork SDK
tools/m8-libs-aot-suite/run.sh --no-fetch --no-build System.Text.Json            # filter by test id or source path
```

Flags: `[-j N] [--src DIR] [--work DIR] [--fork-dotnet BIN] [--no-fetch] [--no-build] [FILTER...]`.

## Layout & Scope

- `fetch.sh`: Sparsely clones `TrimmingTests` directories across **25** `dotnet/runtime` libraries at the pinned commit into `/tmp/m8-libs-aot-suite-src` (6 `Microsoft.Extensions.*` and 19 `System.*` libraries).
- `excluded.tsv`: Explicit skip list for **2** tests:
  - `System.Diagnostics.DiagnosticSource-WritePreservesAnonymousProperties`: upstream `v11.0.0` project omits `EnabledProperties="EventSourceSupport"` and `using System.Collections.Generic`, so NativeAOT itself fails with exit `255`.
  - `System.Runtime.InteropServices-GeneratedComInterfaceComImportInteropTrimmed`: requires runtime `ComWrappers` / `StrategyBasedComWrappers` COM CCW/RCW marshalling (explicit `CSLLVM0001` diagnostic; matches `tools/m8-aot-suite/excluded.tsv`).
- `discover.py`: Parses `*.proj` files under `src/libraries/**/TrimmingTests/`, filters to `RunNativeAotTestApps=true` tests matching the host RID (skipping `NativeAotIncompatible=true` and other-platform entries), adds `11.0.0` NuGet `PackageReference` entries for standalone `Microsoft.Extensions.*` builds, emits `net11.0` `PublishAot=true` projects under `/tmp/m8-libs-aot-suite-work/projects/<id>/`, and writes `manifest.tsv` (**59** tests; currently **59/59** passing on the fork SDK, `58/59` smaller than NativeAOT, median `1,485 vs 2,455 KiB`).
- `run.sh`: Publishes and runs each project under NativeAOT and `csharpc` (via `Csharpc.PublishAot.targets` or `--fork-dotnet BIN`), records `results/<id>.tsv`, classifies outcomes (`PASS`, `PASS_AOT_FAIL`, `BOTH_FAIL`, `WRONG_EXIT`, `CRASH`, `RUN_TIMEOUT`, `DIAG`, `CS_ERR`, `LINK_FAIL`, `ICE`, `BUILD_FAIL`, `BUILD_TIMEOUT`), prints the parity table and failure summary, and exits non-zero on any failure.
