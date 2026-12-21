# csharpc documentation

Guides, internals, benchmarks, and ADRs for **csharpc** (C# 14 / .NET 11 to LLVM 18). Browse **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)**, [top README](../README.md), [Contributing](CONTRIBUTING.md), and [AGENTS.md](../AGENTS.md).

## Using csharpc

| Document | Contents |
|---|---|
| [Quick Start & CLI](getting-started.md) | 30-second install, compilation workflows, CLI flags, optimizations, diagnostic env vars |
| [Capabilities & Platform Support](capabilities.md) | Quality bar, 7 target triples, distribution modes, C# 14 / .NET 11 matrix, explicit diagnostics |
| [Drop-in .NET & PublishAot](08-drop-in.md) | `.csproj` input, `dotnet build/run/publish` (`Csharpc.Sdk`), NativeAOT MSBuild properties, fork SDK |
| [Security & Hardening](17-security.md) | Memory safety, `--hardening` checksec table, sanitizers, fuzzing, reproducible builds |
| [Debugging Native C# (DWARF)](13-debugging.md) | `-g` DWARF 4 debug info, PDB lowering, bundled gdb/lldb helpers, DAP setup, `--allow-unsupported` |

## Compiler & Runtime

| Document | Contents |
|---|---|
| [02 — Architecture](02-architecture.md) | Pipeline, Roslyn CFG as MIR, flow captures, linking, diagnostics |
| [03 — Lowering](03-lowering.md) | C#-to-LLVM IR lowering strategies and emitters |
| [04 — Runtime](04-runtime.md) | `csrt` ABI, exceptions, stack traces, C/C# boundary, GC, platforms, native hosting |
| [10 — Async](10-async.md) | `async`/`await` and iterators as LLVM coroutines; thread-pool scheduler |
| [14 — Threading](14-threading.md) | Threads, stop-the-world GC handshake, monitors, `Interlocked`, `Parallel`, `EventMultiWaiter` |
| [12 — Corelib](12-corelib.md) | 3-tier resolution: intrinsics, C# corelib contracts, and framework IL ([ADR 0023](adr/0023-framework-il-first.md)) |
| [16 — Interop and I/O](16-interop-io.md) | P/Invoke, `LibraryImport`, source generators, `System.IO`, sockets |
| [19 — Globalization](19-globalization.md) | Cultures via ICU, culture selection, invariant mode, size impact |

## Benchmarks & Quality

| Document | Contents |
|---|---|
| [Benchmarks & Production Proof](benchmarks.md) | Footprint, 20 CI microbenchmarks, TechEmpower (CLI & `PublishAot`), upstream `.NET 11` parity, tuning |
| [Real-World Compatibility & Parity](18-compatibility.md) | NativeAOT parity (`247/249`), upstream suites, IL survey, ASP.NET Core / TechEmpower |
| [Testing & CI](05-testing.md) | Differential testing against `dotnet run`, parity suites, CI gates, reproducible builds |
| [Contributing](CONTRIBUTING.md) | WIP cap, bug reports, adding differential samples, CI rules |

## Reference & History

| Document | Contents |
|---|---|
| [Design Principles](00-vision.md) | Architecture goals, non-goals, priority order, entry points |
| [01 — Prior art](01-prior-art.md) | Lessons from `clang`, `rustc`, `gollvm`, and `.NET` AOT compilers |
| [11 — BCL value types](11-bcl-value-types.md) | `decimal`, `DateTime`/`TimeSpan`/`Stopwatch`, `BigInteger`, `Type`, array sorting |
| [21 — Ownership](21-ownership.md) | Corelib ownership mapped against upstream framework IL (`tools/il-first/ownership.sh`) |
| [09 — Conformance](09-conformance.md) | 195-program C# conformance corpus |
| [15 — Conformance corpus 2](15-conformance2.md) | 258-program adversarial edge-case conformance corpus |
| [07 — Spike log](07-spike-log.md) | Early engineering lessons and compiler invariants |
| [IL-first flip notes](il-first/) | Per-library measurement and flip records for 39 libraries ([ADR 0023](adr/0023-framework-il-first.md)) |

## Architecture decision records

<details><summary>ADR 0001–0026 index</summary>

| ADR | Decision | ADR | Decision |
|---|---|---|---|
| [0001](adr/0001-roslyn-as-frontend.md) | Roslyn as the C# front-end | [0014](adr/0014-compile-time.md) | Compile-time scalability |
| [0002](adr/0002-llvm-c-api-via-libraryimport.md) | Bind LLVM with `[LibraryImport]` | [0015](adr/0015-corelib-il.md) | Precompiled corelib as IL |
| [0003](adr/0003-roslyn-cfg-as-mir.md) | Roslyn CFG as the mid-level IR | [0016](adr/0016-nativeaot-parity-and-end-state.md) | NativeAOT parity and dotnet integration |
| [0004](adr/0004-memory-management.md) | Memory management and GC | [0017](adr/0017-runtime-tiers.md) | Three-tier runtime architecture |
| [0005](adr/0005-exceptions.md) | Exception handling | [0018](adr/0018-reflection-metadata.md) | Compile-time reflection metadata |
| [0006](adr/0006-closed-world-compilation.md) | Closed-world, whole-program compilation | [0019](adr/0019-dynamic.md) | Compile-time dynamic binding |
| [0007](adr/0007-runtime-in-c-first.md) | Bootstrap runtime in C first | [0020](adr/0020-concurrent-marking.md) | Mostly-concurrent GC marking |
| [0008](adr/0008-runtime-in-csharp.md) | Move library code to C# corelib | [0021](adr/0021-finalizers.md) | Finalizers and `ObjectiveCMarshal` |
| [0009](adr/0009-hardening-by-default.md) | Hardening on by default | [0022](adr/0022-tls.md) | TLS and X.509 (superseded by framework IL) |
| [0010](adr/0010-il-frontend.md) | IL front-end | [0023](adr/0023-framework-il-first.md) | Framework IL first |
| [0011](adr/0011-wasm32.md) | WebAssembly (`wasm32-wasip1`) | [0024](adr/0024-runtime-boundary.md) | Runtime boundary (keep `csrt`) |
| [0012](adr/0012-stack-traces.md) | Stack traces | [0025](adr/0025-optimizer-before-flips.md) | Optimize compiler before CoreLib flips |
| [0013](adr/0013-framework-il.md) | Framework assemblies from IL | [0026](adr/0026-shared-generics.md) | Shared generics for reference types |

</details>

**Local site:** `cd docs && bun install && bun run dev` (`http://localhost:4321/`; deployed on push via `.github/workflows/pages.yml`).
