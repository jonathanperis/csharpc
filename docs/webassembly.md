# WebAssembly (WASI)

`csharpc` compiles C# source files, `.csproj` projects, and `.dll` assemblies to single-threaded WebAssembly modules targeting **WASI Preview 1** (`wasm32-wasip1` command modules and `--nativelib` reactors) and native **WASI Preview 2 components** (`wasm32-wasip2`). See [ADR 0011](adr/0011-wasm32.md) and [Runtime (`csrt`)](runtime.md#webassembly-wasm32-wasip1-wasm32-wasip2) for design internals.

## Prerequisites

- **WASI SDK 27** (`LLVM 20` `clang`), exported via `WASI_SDK_PATH` (for example `/opt/wasi-sdk`).
- **`wasmtime` (`v48+`)** on `PATH` to execute modules and components with finalized `exnref` Wasm EH.
- **`wasm-tools` + `wasi_snapshot_preview1.reactor.wasm`** (optional) to validate modules or wrap Preview 1 reactors into Preview 2 components.

## Command modules (`wasm32-wasip1` and `wasm32-wasip2`)

```bash
# WASI Preview 1 command module (-O2 default; pass -Os or -Oz to minimize size)
csharpc --target wasm32-wasip1 App.cs -O2 -o app.wasm
wasmtime run --dir=. app.wasm

# Native WASI Preview 2 component
csharpc --target wasm32-wasip2 App.cs -O2 -o app.wasm
wasm-tools validate --features all app.wasm
wasmtime run --dir=. app.wasm
```

Pre-compiled `.dll` inputs and `.csproj` projects work the same way — pass `App.dll` or `App.csproj` in place of `App.cs`. Normal exit codes are `0–125`; unhandled exceptions print `Unhandled exception. ...` to stderr and trap with exit code `134`.

## WASI reactors and Component Model (`--nativelib`)

Passing `--nativelib` links with `-mexec-model=reactor` and exports `[UnmanagedCallersOnly(EntryPoint = ...)]` methods, including WIT-formatted export names (`tests/wasm-reactor.sh`):

```csharp
using System.Runtime.InteropServices;

public static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "add")]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly(EntryPoint = "example:calc/ops@0.1.0#add")]
    public static int WitAdd(int a, int b) => a + b;
}
```

```bash
# Build a reactor and write its newline-separated exports list
csharpc --target wasm32-wasip1 --nativelib Exports.cs \
  --exportsfile:exports.txt --export-unmanaged-entrypoints -O2 -o reactor.wasm

# Invoke core reactor exports directly
wasmtime run --invoke add reactor.wasm 19 23

# Wrap into a WASI Preview 2 component with WIT metadata
wasm-tools component embed calc.wit reactor.wasm -o embedded.wasm
wasm-tools component new embedded.wasm \
  --adapt wasi_snapshot_preview1=wasi_snapshot_preview1.reactor.wasm \
  -o component.wasm
wasm-tools validate --features all component.wasm
wasmtime run --invoke 'add(19, 23)' component.wasm
```

Use `--generateunmanagedentrypoints:<assembly>,HIDDEN` to keep helper exports unexported while still linking them internally.

## Exceptions, GC, and native shims

- **Exception handling:** LLVM 20+ defaults to finalized `exnref` Wasm EH (`try_table` + `throw`, `CSRT_WASM_EXNREF`), leaving non-throwing paths branch-free. Older LLVM 18–19 builds — or `CSHARPC_WASM_EH=polling` — fall back to explicit `csrt_pending_exception` polling.
- **GC and stack:** Post-opt `RootSpilling` spills live managed references across `call` and `invoke` safepoints onto an `8 MiB` linear-memory stack (`-Wl,--stack-first`). Verify root liveness with `CSRT_GC_STRESS=1`, or trap on first throw with `CSRT_TRAP_ON_THROW=1`:

  ```bash
  CSRT_GC_STRESS=1 wasmtime run -S inherit-env=y app.wasm
  ```

- **Native shims:** Pass `--framework-native-path <dir>` to link `.NET` native shim archives built for `wasm32-wasip1` (`tests/framework-native.sh`).

## Footprint & runtime (`b1a0f9e3`)

Measured at `-O2` (stripped) with WASI SDK 27 and `wasmtime 48.0.12` (`benchmarks/wasm/RESULTS.md`, 3-run cold median wall time, all 5/5 matching `.NET`):

| Workload | Stripped `.wasm` | Build (s) | Cold `wasmtime run` (ms) |
|---|---:|---:|---:|
| `hello` | `49,810 B` (`48.6 KiB`) | `2.63` | `71.7` |
| `fib` | `194,943 B` (`190.4 KiB`) | `4.40` | `96.2` |
| `nbody` | `218,208 B` (`213.1 KiB`) | `4.89` | `482.4` |
| `binarytrees` | `197,671 B` (`193.0 KiB`) | `6.50` | `332.5` |
| `sieve` | `195,181 B` (`190.6 KiB`) | `6.50` | `171.3` |

## Current boundaries

- **Single-threaded & invariant culture:** `Thread.Start` throws `PlatformNotSupportedException`, `Environment.ProcessorCount` is `1`, `Environment.ProcessId` is `42`, and `Environment.MachineName` is `"localhost"`.
- **Unsupported APIs:** Sockets, TLS (`https://`), OS crypto, and child processes throw `PlatformNotSupportedException`.
- **Explicit compile-time diagnostics:** `wasm64` (memory64), `wasi-threads`, `--splitinit`, `--gc-concurrent`, `--hardening max`, and `--sanitize` are rejected.
- **Stack traces inside filters:** Capturing a stack trace inside a `when` filter on Wasm is not yet implemented.
