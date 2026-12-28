# csharpc documentation

Guides, references, internals, and architecture decisions for **csharpc** (.NET 11 / C# 14 with C# 15 preview tracking to LLVM 20). You can also browse the hosted site at **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)**, return to the [repository README](../README.md), or read the contributor rules in [AGENTS.md](../AGENTS.md).

## Using csharpc

| Document | What it covers |
|---|---|
| [Quick Start](getting-started.md) | Installing `csharpc`, compiling your first program, and choosing a workflow |
| [CLI Reference](cli-reference.md) | Every command-line flag, recipes, optimization option, GC flag, and environment variable |
| [Drop-in .NET & PublishAot](drop-in.md) | Building `.csproj` projects, `Csharpc.Sdk`, NativeAOT MSBuild properties, and the fork SDK |
| [WebAssembly (WASI & Browser)](webassembly.md) | Preview 1 command modules, `--nativelib` reactors with WIT exports, `wasm32-wasip2` components, and `browser-wasm` with `[JSImport]`/`[JSExport]` |
| [Capabilities & Platform Support](capabilities.md) | Quality bar, supported targets, feature support, and explicit diagnostic boundaries |
| [Debugging with GDB, LLDB & Editors](debugging.md) | DWARF 4 with `-g`, portable PDBs, pretty-printers, DAP setup, and `--allow-unsupported` |
| [Security & Hardening](security.md) | Exploit mitigations (`--hardening`), memory-safety checks, sanitizers, and fuzzing |
| [Benchmarks & Tuning](benchmarks.md) | Footprint, microbenchmarks, TechEmpower results, parity summary, and tuning advice |

## Compatibility & Testing

| Document | What it covers |
|---|---|
| [Real-World Compatibility & Parity](compatibility.md) | Microsoft corpus (`247/249`), upstream `.NET 11` suites, IL survey, and ASP.NET Core |
| [Testing & CI](testing.md) | Differential oracle, conformance corpora, CI merge gates, and reproducible builds |
| [Contributing](CONTRIBUTING.md) | Issue workflow, running suites, adding regression samples, and coding style |
| [Raw Benchmark Results](../benchmarks/RESULTS.md) | Timestamped CI tables and TechEmpower runs |

## Internals

| Document | What it covers |
|---|---|
| [Architecture](architecture.md) | Compiler pipeline, Roslyn CFG as MIR, flow captures, linking, and diagnostics |
| [Lowering](lowering.md) | C#-to-LLVM IR lowering strategies and emitters |
| [Runtime (`csrt`)](runtime.md) | Object ABI, exceptions, stack traces, C/C# boundary, GC, platforms, and hosting |
| [Async](async.md) | `async`/`await` and iterators as LLVM coroutines, plus the thread-pool scheduler |
| [Threading](threading.md) | Threads, stop-the-world GC handshakes, monitors, `Interlocked`, `Parallel`, and waits |
| [Corelib & Framework IL](corelib.md) | Intrinsics, corelib contracts, framework IL, BCL value types, and ownership |
| [Interop & I/O](interop-io.md) | P/Invoke, `LibraryImport`, source generators, `System.IO`, and sockets |
| [Globalization](globalization.md) | ICU cultures, culture selection, invariant mode, and binary size impact |

## Architecture Decisions

All 26 active ADRs live in [`adr/`](adr/). They record the design choices behind the front-end, CFG lowering, GC, exceptions, closed-world compilation, hardening, the IL front-end, WASI, stack traces, compile-time scaling, corelib IL, NativeAOT parity, the runtime boundary, reflection, `dynamic`, concurrent GC, finalizers, TLS, framework IL, shared generics, PGO/layout, object cache/rebalancing, precise `MethodTable` bitmaps, and async handoff/socket I/O.

**Preview the site locally:** `cd docs && bun install && bun run dev` (`http://localhost:4321/`).
