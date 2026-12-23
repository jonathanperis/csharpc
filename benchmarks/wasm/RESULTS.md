# WASI WebAssembly Benchmark Results

- Date: 2026-12-23
- Host: Linux 6.8.0-147-generic x86_64
- Commit: `b1a0f9e3`
- .NET SDK: `11.0.100`
- WASI SDK: `/home/dev/.local/wasm-20/wasi-sdk-27.0-x86_64-linux`
- Wasmtime: `wasmtime 48.0.12 (41bebab12 2026-12-17)`
- Runs per workload: 3 (median wall-clock ms, cold `wasmtime run`)
- NativeAOT-LLVM (`wasi-wasm`): unavailable for net11.0: /home/dev/.dotnet11/sdk/11.0.100/Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.FrameworkReferenceResolution.targets(121,5): error NETSDK1203: Ahead-of-time compilation is not supported for the target runtime identifier 'wasi-wasm'. [/tmp/tmp.Cs4JvGNKil/probe/Probe.csproj] 

| workload | csharpc bytes | csharpc build (s) | csharpc run (ms) | NativeAOT-LLVM bytes | NativeAOT-LLVM build (s) | NativeAOT-LLVM run (ms) | parity |
|---|---:|---:|---:|---:|---:|---:|---|
| hello | 49810 | 2.63 | 71.7 | n/a | n/a | n/a | csharpc=oracle |
| fib | 194943 | 4.40 | 96.2 | n/a | n/a | n/a | csharpc=oracle |
| nbody | 218208 | 4.89 | 482.4 | n/a | n/a | n/a | csharpc=oracle |
| binarytrees | 197671 | 6.50 | 332.5 | n/a | n/a | n/a | csharpc=oracle |
| sieve | 195181 | 6.50 | 171.3 | n/a | n/a | n/a | csharpc=oracle |
