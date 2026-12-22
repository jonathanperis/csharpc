# csharpc documentation

Guides, internals, and architecture decisions for **csharpc** (C# 14 / .NET 11 to LLVM 18). Browse **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)**, [top README](../README.md), and [AGENTS.md](../AGENTS.md).

## Using csharpc

| Document | Contents |
|---|---|
| [Quick Start & CLI](getting-started.md) | Install, compilation workflows, CLI flags, optimizations, env vars |
| [Drop-in .NET & PublishAot](08-drop-in.md) | `.csproj` input, `Csharpc.Sdk`, NativeAOT MSBuild properties, fork SDK |
| [Capabilities & Platform Support](capabilities.md) | Quality bar, target triples, feature matrix, explicit diagnostics |
| [Debugging (GDB / LLDB / DAP)](13-debugging.md) | `-g` DWARF 4, PDB lowering, pretty-printers, DAP setup, `--allow-unsupported` |
| [Security & Hardening](17-security.md) | Memory safety, `--hardening` checksec table, sanitizers, fuzzing |
| [Benchmarks & Tuning](benchmarks.md) | Footprint, microbenchmarks, TechEmpower, parity summary, tuning |

## Compatibility & Testing

| Document | Contents |
|---|---|
| [Real-World Compatibility & Parity](18-compatibility.md) | NativeAOT parity (`247/249`), upstream suites, IL survey, ASP.NET Core |
| [Testing & CI](05-testing.md) | Differential suite, conformance corpora, CI gates, reproducible builds |
| [Contributing](CONTRIBUTING.md) | WIP cap, bug reports, adding samples, CI rules |
| [Raw Benchmark Results](../benchmarks/RESULTS.md) | Timestamped CI tables and TechEmpower runs |

## Internals

| Document | Contents |
|---|---|
| [Architecture](02-architecture.md) | Pipeline, Roslyn CFG as MIR, flow captures, linking, diagnostics |
| [Lowering](03-lowering.md) | C#-to-LLVM IR lowering strategies and emitters |
| [Runtime (`csrt`)](04-runtime.md) | ABI, exceptions, stack traces, C/C# boundary, GC, platforms, hosting |
| [Async](10-async.md) | `async`/`await` and iterators as LLVM coroutines; thread-pool scheduler |
| [Threading](14-threading.md) | Threads, STW GC handshake, monitors, `Interlocked`, `Parallel`, waits |
| [Corelib & Framework IL](12-corelib.md) | Intrinsics, corelib contracts, framework IL, BCL value types, ownership |
| [Interop and I/O](16-interop-io.md) | P/Invoke, `LibraryImport`, source generators, `System.IO`, sockets |
| [Globalization](19-globalization.md) | ICU cultures, culture selection, invariant mode, size impact |

## Architecture Decisions

All 22 active ADRs live in [`adr/`](adr/), covering the front-end, CFG lowering, GC, exceptions, closed-world compilation, hardening, IL front-end, WASI, stack traces, compile-time scaling, corelib IL, NativeAOT parity, runtime boundary, reflection, `dynamic`, concurrent GC, finalizers, TLS, framework IL, and shared generics.

**Local site:** `cd docs && bun install && bun run dev` (`http://localhost:4321/`).
