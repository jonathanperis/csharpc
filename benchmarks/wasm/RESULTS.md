# WASI WebAssembly Benchmark Results

- Date: 2026-12-24
- Host: Linux x86-64 (`t3-dev`)
- `csharpc` commit: `ab6f01f9` (`.NET 11.0.100`, `--target wasm32-wasip1 -O2` and `--target wasm32-wasip2 -O2`)
- `NativeAOT-LLVM`: `.NET 10.0.402` (`Microsoft.DotNet.ILCompiler.LLVM` `10.0.0-rc.1.26357.1` + `runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM` `10.0.0-rc.1.26357.1` from `dotnet-experimental`; omitted `<PublishAot>true</PublishAot>` due to `NETSDK1203` on `wasi-wasm` and used `UseAppHost=false`, `PublishTrimmed=true`, `InvariantGlobalization=true`, `SelfContained=true`).
  - No `11.0.*` `Microsoft.DotNet.ILCompiler.LLVM` package is published yet, so `NativeAOT-LLVM` ran on `.NET 10.0.402`.
  - Under WASI SDK 27.0, `NativeAOT-LLVM` warned that it expected WASI SDK 29.0; all 5 workloads still built cleanly and matched `.expected` byte-identically.
- WASI SDK: `/home/dev/.local/wasm-20/wasi-sdk-27.0-x86_64-linux` (`clang 20.1.8-wasi-sdk`)
- Wasmtime: `wasmtime 48.0.12 (41bebab12 2026-12-17)`
- Runs per workload: 3 (median wall-clock ms, cold `wasmtime run`)
- Output formats: `wasm32-wasip1` = core Wasm module; `wasm32-wasip2` and `NativeAOT-LLVM` (`wasi-wasm`) = WASI Preview 2 component (`00 61 73 6d 0d 00 01 00`).

## Component-to-Component (`csharpc wasm32-wasip2 -O2` vs `NativeAOT-LLVM wasi-wasm` Preview 2)

| workload | csharpc wasip2 bytes | NativeAOT-LLVM bytes | size ratio | csharpc build (s) | NativeAOT-LLVM build (s) | csharpc run (ms) | NativeAOT-LLVM run (ms) | speed ratio | parity |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| hello | 81,836 | 2,611,618 | 31.9× smaller | 3.52 | 16.53 | 29.1 | 95.2 | 3.27× faster | byte-identical |
| fib | 227,249 | 2,615,029 | 11.5× smaller | 4.34 | 16.90 | 98.8 | 284.5 | 2.88× faster | byte-identical |
| nbody | 250,526 | 2,663,908 | 10.6× smaller | 5.02 | 16.90 | 495.1 | 643.7 | 1.30× faster | byte-identical |
| binarytrees | 230,066 | 2,615,961 | 11.4× smaller | 4.36 | 17.94 | 235.0 | 395.8 | 1.68× faster | byte-identical |
| sieve | 227,487 | 2,614,169 | 11.5× smaller | 4.45 | 16.13 | 123.9 | 270.6 | 2.18× faster | byte-identical |

- `NativeAOT-LLVM` `hello` with `<StripSymbols>true</StripSymbols>` and `<OptimizationPreference>Size</OptimizationPreference>`: `2,575,261 B` (`31.5×` larger than `csharpc wasm32-wasip2`, `51.7×` larger than `csharpc wasm32-wasip1`).

## `OptimizationPreference=Speed` Fairness Probe (`NativeAOT-LLVM 10.0.0-rc.1.26357.1`)

All 5 workloads failed codegen identically under `<OptimizationPreference>Speed</OptimizationPreference>` on both WASI SDK 27.0 and WASI SDK 29.0 (so default Release above is the fastest working `NativeAOT-LLVM` configuration tested):

- `Code generation failed for method '[S.P.CoreLib]<Module>..cctor()'`
- `System.Runtime.RuntimeExports.RhBoxAny(uint8&,MethodTable*)`
- `System.Runtime.CachedInterfaceDispatch.RhpCidResolve(native int,native int)`

## WASI SDK 29.0 (`clang 21.1.4-wasi-sdk`) Hello Verification

| Toolchain / Target | Result | Bytes | Notes |
|---|---|---:|---|
| `csharpc wasm32-wasip1 -O2` | PASS | 50,037 | `+227 B` vs SDK 27 (`49,810 B`); `SupportsRuntimeLto` cleanly falls back from LLVM 21 bitcode to object files |
| `csharpc wasm32-wasip2 -O2` | FAIL (`ab6f01f9`) | n/a | `wasm-ld: error: undefined symbol: __wasi_random_get` (fixed by `#1172` switching `__wasi__` to `getentropy`) |
| `NativeAOT-LLVM` (default Release) | PASS | 2,637,129 | `+25,511 B` vs SDK 27 (`2,611,618 B`); zero warnings |
| `NativeAOT-LLVM` (`OptimizationPreference=Speed`) | FAIL | n/a | Same 3 `ILCompiler.LLVM` codegen errors as SDK 27 |

## Core Module (`csharpc wasm32-wasip1 -O2`, `ab6f01f9`)

| workload | csharpc wasip1 bytes | csharpc build (s) | csharpc run (ms) | parity |
|---|---:|---:|---:|---|
| hello | 49,810 | 6.60 | 51.3 | byte-identical |
| fib | 195,223 | 4.96 | 95.7 | byte-identical |
| nbody | 218,504 | 5.31 | 524.6 | byte-identical |
| binarytrees | 198,039 | 4.66 | 254.6 | byte-identical |
| sieve | 195,462 | 4.56 | 181.3 | byte-identical |

## Phase 7 Local Refresh with Wasm SIMD128 (`87cca083`, `2026-12-26`)

Measured on Linux x86-64 (`t3-dev`), WASI SDK 27.0, Wasmtime `48.0.12`, median cold wall-clock ms (`RUNS=3`; `sieve` `wasip2` re-checked with `RUNS=5`). Every run matched `.expected` byte-identically.

| workload | `wasip1` B / ms | `wasip1 +simd128` B / ms | `wasip2` B / ms | `wasip2 +simd128` B / ms | parity |
|---|---:|---:|---:|---:|---|
| hello | 50,888 / 8.8 | 50,947 / 10.3 | 82,912 / 11.6 | 82,971 / 10.5 | byte-identical |
| fib | 194,979 / 68.3 | 196,752 / 75.0 | 227,005 / 77.7 | 228,777 / 70.3 | byte-identical |
| nbody | 221,140 / 443.5 | 223,267 / 391.6 | 253,162 / 425.0 | 255,289 / 416.4 | byte-identical |
| binarytrees | 198,352 / 260.8 | 200,035 / 211.3 | 230,378 / 217.9 | 232,060 / 211.9 | byte-identical |
| sieve | 195,859 / 103.7 | 197,811 / 109.8 | 227,885 / 111.1 | 229,836 / 86.9 | byte-identical |

## CoreCLR-on-Wasm Comparison (`csharpc wasm32-wasip1 -O2` vs `.NET 11.0.100 browser-wasm`, `2026-12-31`)

Measured on Linux x86-64 (`t3-dev`), commit `3ecb5b9a`, WASI SDK 27.0, Wasmtime `48.0.12`, Node `v26.15.1`, median cold wall-clock ms (`RUNS=3`). Every workload matched `.expected` byte-identically (`5/5`).

**Methodology & caveat:** `csharpc wasm32-wasip1 -O2` runs as a native core Wasm module under `wasmtime`, while `.NET 11.0.100` `browser-wasm` runs CoreCLR under Node.js (`<ImplicitUsings>enable</ImplicitUsings>`, `<PublishTrimmed>true</PublishTrimmed>`, `<InvariantGlobalization>true</InvariantGlobalization>`) using the IL interpreter/jiterpreter rather than Mono AOT. Payload sizes report both `dotnet.native.wasm` (`4,754,941 B`) and the combined JS+Wasm+DLL runtime payload (`*.wasm` + `dotnet*.js` + `*.dll`).

| workload | csharpc `wasip1` B / ms | CoreCLR `dotnet.native.wasm` B (JS+Wasm+DLL payload B) / ms | speed ratio | parity |
|---|---:|---:|---:|---|
| hello | 51,065 / 22.1 | 4,754,941 (6,821,826) / 414.4 | 18.8× faster | byte-identical |
| fib | 195,497 / 70.0 | 4,754,941 (6,821,826) / 2,276.6 | 32.5× faster | byte-identical |
| nbody | 221,632 / 306.1 | 4,754,941 (6,823,874) / 23,629.0 | 77.2× faster | byte-identical |
| binarytrees | 198,870 / 134.2 | 4,754,941 (6,822,850) / 2,908.5 | 21.7× faster | byte-identical |
| sieve | 196,377 / 66.5 | 4,754,941 (6,822,338) / 2,616.5 | 39.3× faster | byte-identical |
