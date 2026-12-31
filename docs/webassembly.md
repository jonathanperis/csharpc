# WebAssembly (WASI & Browser)

`csharpc` compiles C# source files, `.csproj` projects, and `.dll` assemblies to single-threaded WebAssembly modules targeting **WASI Preview 1** (`wasm32-wasip1` command modules and `--nativelib` reactors), native **WASI Preview 2 components** (`wasm32-wasip2`), and **browser hosts** (`browser-wasm`). See [ADR 0011](adr/0011-wasm32.md) and [Runtime (`csrt`)](runtime.md#webassembly-wasm32-wasip1-wasm32-wasip2) for design internals.

## Prerequisites

- **WASI SDK 27** (`LLVM 20` `clang`), exported via `WASI_SDK_PATH` (for example `/opt/wasi-sdk`). WASI SDK 29+ is also supported (`getentropy` entropy path and automatic object-file fallback when clang's LLVM major exceeds `libLLVM-20`).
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

## Browser (`browser-wasm`) and JS interop

Passing `--target browser-wasm` compiles a `wasm32-wasip1` core module alongside a zero-dependency ES module host (`<output>.mjs`) that implements the 14 `wasi_snapshot_preview1` imports used by `csharpc`'s runtime plus the `[JSImport]` / `[JSExport]` bridge for Node.js and browsers (`WebAssembly.instantiateStreaming` with `BufferSource` fallback):

```bash
csharpc --target browser-wasm app.csproj -O2 -o app.wasm
```

```js
import { instantiate } from "./app.mjs";
const app = await instantiate(fetch("./app.wasm"), {
  imports: { calc: { add: (a, b) => a + b } },
});
console.log(app.exports.Mul(6, 7));
```

- **Zero overhead on plain modules:** `csharpc_js_*` bridge exports are emitted only when the program uses `[JSImport]` or `[JSExport]`, and `csharpc_js_pump` / `csharpc_js_settle_task` are emitted only when `Task` / `Task<T>` crosses the JS boundary.
- **Supported marshaling types:** `void`, `bool`, `byte`, `char`, `short`, `int`, `long` (`Int52` and `BigInt64`), `float`, `double`, `nint`, `void*`, UTF-16 `string`, `Exception` (propagated both ways as `JSException` / `Error`), nullable primitives, `byte[]` / `int[]` / `float[]` / `double[]` / `string[]`, `Span<T>` / `ArraySegment<T>` (`[JSMarshalAs<JSType.MemoryView>]` for `byte`/`int`/`float`/`double`, copying in-place `Span<T>` mutations back to caller `TypedArray`s), and `Task` / `Task<T>` ↔ JS `Promise` (including Wasm timer pumping via `csharpc_js_pump`).
- **Explicit `PlatformNotSupportedException` boundaries:** `JSObject`, `Object`, `Action` / `Func` callbacks, `DateTime` / `DateTimeOffset`, unsupported element/result types (such as nested `Task` or arbitrary object arrays), and dynamic `JSHost.ImportAsync` (pass imported modules via `instantiate(..., { imports })` instead).
- **Verified in CI:** `tests/browser-wasm.sh` checks payload size (`< 100 KiB` uncompressed `.wasm` + `.mjs`, `< 150 KiB` gzipped), source and IL (`.dll`) `[JSImport]`/`[JSExport]` round-trips in Node.js (primitives, strings, arrays, `Span<byte>`/`ArraySegment<byte>`, `Task`/`Task<T>` ↔ `Promise` with `Task.Delay`), and `instantiateStreaming` in headless Chromium.

## Exceptions, GC, and native shims

- **Exception handling:** LLVM 20+ defaults to finalized `exnref` Wasm EH (`try_table` + `throw`, `CSRT_WASM_EXNREF`), leaving non-throwing paths branch-free. Older LLVM 18–19 builds — or `CSHARPC_WASM_EH=polling` — fall back to explicit `csrt_pending_exception` polling. `when`-filter stack traces are supported on both `exnref` and polling paths via conditional `TraceShadowStack` (emitted only when a module uses both traces and filters).
- **GC and stack:** Post-opt `RootSpilling` spills live managed references across `call` and `invoke` safepoints onto an `8 MiB` linear-memory stack (`-Wl,--stack-first`). Verify root liveness with `CSRT_GC_STRESS=1`, or trap on first throw with `CSRT_TRAP_ON_THROW=1`:

  ```bash
  CSRT_GC_STRESS=1 wasmtime run -S inherit-env=y app.wasm
  ```

- **Native shims:** Pass `--framework-native-path <dir>` to link `.NET` native shim archives built for `wasm32-wasip1` (`tests/framework-native.sh`).

## Footprint & runtime (`ab6f01f9`)

Measured at `-O2` (stripped) with WASI SDK 27 and `wasmtime 48.0.12` (`benchmarks/wasm/RESULTS.md`, 3-run cold median wall time, all 5/5 byte-identical to `.NET`). Component-to-component compares `csharpc wasm32-wasip2 -O2` against `NativeAOT-LLVM` `10.0.0-rc.1.26357.1` (`.NET 10.0.402`, default Release; no `11.0.*` `ILCompiler.LLVM` package exists yet, and `<OptimizationPreference>Speed</OptimizationPreference>` fails inside `ILCompiler.LLVM` on both WASI SDK 27 and 29):

| Workload | `csharpc wasip2` | `NativeAOT-LLVM` | Size ratio | `csharpc` run (ms) | `NativeAOT-LLVM` run (ms) | Speed ratio | `csharpc wasip1` |
|---|---:|---:|---:|---:|---:|---:|---:|
| `hello` | `81,836 B` | `2,611,618 B` | `31.9×` smaller | `29.1` | `95.2` | `3.27×` faster | `49,810 B` (`51.3 ms`) |
| `fib` | `227,249 B` | `2,615,029 B` | `11.5×` smaller | `98.8` | `284.5` | `2.88×` faster | `195,223 B` (`95.7 ms`) |
| `nbody` | `250,526 B` | `2,663,908 B` | `10.6×` smaller | `495.1` | `643.7` | `1.30×` faster | `218,504 B` (`524.6 ms`) |
| `binarytrees` | `230,066 B` | `2,615,961 B` | `11.4×` smaller | `235.0` | `395.8` | `1.68×` faster | `198,039 B` (`254.6 ms`) |
| `sieve` | `227,487 B` | `2,614,169 B` | `11.5×` smaller | `123.9` | `270.6` | `2.18×` faster | `195,462 B` (`181.3 ms`) |

A separate `.NET 11.0.100` CoreCLR-on-Wasm track (`benchmarks/wasm/run.sh --coreclr-wasm`, Node.js `v26.15.1` running the IL interpreter/jiterpreter rather than Mono AOT, `PublishTrimmed=true`, `InvariantGlobalization=true`) is recorded in [`benchmarks/wasm/RESULTS.md`](../benchmarks/wasm/RESULTS.md): across the same 5 byte-identical workloads (`2026-12-31`, `3ecb5b9a`), `csharpc wasm32-wasip1 -O2` (`51–222 KiB`) ran **`18.8×–77.2×` faster** than CoreCLR `browser-wasm` (`4,754,941 B` `dotnet.native.wasm`, `6.82 MiB` combined JS+Wasm+DLL runtime payload).

## Current boundaries

- **Single-threaded & invariant culture:** `Thread.Start` throws `PlatformNotSupportedException`, `Environment.ProcessorCount` is `1`, `Environment.ProcessId` is `42`, and `Environment.MachineName` is `"localhost"`.
- **Unsupported APIs:** Sockets, TLS (`https://`), OS crypto, and child processes throw `PlatformNotSupportedException`.
- **Explicit compile-time diagnostics:** `wasm64` (memory64), `wasi-threads`, `--splitinit`, `--gc-concurrent`, `--hardening max`, and `--sanitize` are rejected.
