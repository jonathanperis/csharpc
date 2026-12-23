# WASI WebAssembly Benchmark Results

- Date: 2026-12-23
- Host: Linux 6.8.0-147-generic x86_64
- Commit: `97c1a398`
- .NET SDK: `11.0.100`
- WASI SDK: `/home/dev/.local/wasm-18/wasi-sdk-24.0-x86_64-linux`
- Wasmtime: `wasmtime 36.0.19 (0d6b8ead4 2026-10-19)`
- Runs per workload: 3 (median wall-clock ms, cold `wasmtime run`)
- NativeAOT-LLVM (`wasi-wasm`): unavailable for net11.0: /home/dev/.dotnet11/sdk/11.0.100/Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.FrameworkReferenceResolution.targets(121,5): error NETSDK1203: Ahead-of-time compilation is not supported for the target runtime identifier 'wasi-wasm'. [/tmp/tmp.0AEeX7y3sP/probe/Probe.csproj] 

| workload | csharpc bytes | csharpc build (s) | csharpc run (ms) | NativeAOT-LLVM bytes | NativeAOT-LLVM build (s) | NativeAOT-LLVM run (ms) | parity |
|---|---:|---:|---:|---:|---:|---:|---|
| hello | 51995 | 1.64 | 72.4 | n/a | n/a | n/a | csharpc=oracle |
| fib | 237345 | 12.25 | 153.5 | n/a | n/a | n/a | csharpc=oracle |
| nbody | 265915 | 7.64 | 602.0 | n/a | n/a | n/a | csharpc=oracle |
| binarytrees | 238969 | 5.72 | 580.6 | n/a | n/a | n/a | csharpc=oracle |
| sieve | 241851 | 6.19 | 382.0 | n/a | n/a | n/a | csharpc=oracle |
