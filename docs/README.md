# csharpc documentation

Guides, internals, benchmarks, and architecture decisions for **csharpc** — a C# 14 / .NET 11 front-end for LLVM.

**At a Glance**

| | |
|---|---|
| **Start** | [Quick Start & CLI](getting-started.md), [Drop-in Toolchain](08-drop-in.md), [top-level README](../README.md) |
| **Workflow & Rules** | [Contributing](CONTRIBUTING.md) and [AGENTS.md](../AGENTS.md) |
| **Published Site** | [jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/) |

## Start

| Document | Contents |
|---|---|
| [Quick Start & CLI](getting-started.md) | 30-second install, 4 compile modes, CLI flags, optimizations, diagnostic env vars |
| [08 — Drop-in toolchain](08-drop-in.md) | `.csproj` input, `dotnet build/run/publish` (`Csharpc.Sdk`), NativeAOT MSBuild properties |
| [17 — Security](17-security.md) | Memory safety, `--hardening` checksec table, sanitizers, fuzzing, reproducible builds |
| [13 — Debugging](13-debugging.md) | `-g` DWARF debug info, PDB lowering, gdb/lldb helpers, profiling, `--allow-unsupported` |

## Compiler & Runtime

| Document | Contents |
|---|---|
| [02 — Architecture](02-architecture.md) | Pipeline, Roslyn CFG as MIR, flow captures, linking, diagnostics |
| [03 — Lowering](03-lowering.md) | C# construct-to-LLVM IR lowering strategies and emitters |
| [04 — Runtime](04-runtime.md) | `csrt` ABI, exceptions, stack traces, C/C# boundary, GC, platforms, native hosting |
| [10 — Async](10-async.md) | `async`/`await`, iterators, and async iterators as LLVM coroutines; thread-pool scheduler |
| [14 — Threading](14-threading.md) | Threads, stop-the-world GC handshake, monitors, `Interlocked`, `Parallel`, multi-waiters |
| [12 — Corelib](12-corelib.md) | 3-tier resolution: intrinsics, C# corelib contracts, and framework IL ([ADR 0023](adr/0023-framework-il-first.md)) |
| [16 — Interop and I/O](16-interop-io.md) | P/Invoke, `LibraryImport`, source generators, `System.IO`, sockets |
| [19 — Globalization](19-globalization.md) | Cultures via ICU, culture selection, invariant mode, size impact |

## Status & Quality

| Document | Contents |
|---|---|
| [20 — Status](20-status.md) | Milestone snapshot, TechEmpower M7 standing, and next steps |
| [06 — Roadmap](06-roadmap.md) | M0–M9 roadmap, feature-support matrix, standing goal (`security > speed > size`) |
| [18 — Compatibility](18-compatibility.md) | NativeAOT parity (`247/249`), IL survey, ASP.NET Core / TechEmpower |
| [05 — Testing](05-testing.md) | Differential testing against `dotnet run`, suites, CI gates |
| [Contributing](CONTRIBUTING.md) | WIP cap, bug reports, adding differential samples, CI rules |

## Reference & Archive

| Document | Contents |
|---|---|
| [00 — Vision](00-vision.md) | Project goals, non-goals, priority order, milestones |
| [01 — Prior art](01-prior-art.md) | Lessons from `clang`, `rustc`, `gollvm`, and `.NET` AOT compilers |
| [11 — BCL value types](11-bcl-value-types.md) | `decimal`, `DateTime`/`TimeSpan`/`Stopwatch`, `BigInteger`, `Type`, array sorting |
| [21 — Ownership](21-ownership.md) | Corelib ownership mapped against upstream framework IL (`tools/il-first/ownership.sh`) |
| [09 — Conformance](09-conformance.md) | 195-program C# conformance corpus |
| [15 — Conformance corpus 2](15-conformance2.md) | Adversarial edge-case conformance corpus |
| [07 — Spike log](07-spike-log.md) | Early engineering journal and lessons learned |
| [IL-first flip notes](il-first/) | Per-library measurement and flip records under [ADR 0023](adr/0023-framework-il-first.md) |

## Architecture decision records

<details><summary>ADR 0001–0026 index</summary>

| ADR | Decision |
|---|---|
| [0001](adr/0001-roslyn-as-frontend.md) | Roslyn is the C# front-end |
| [0002](adr/0002-llvm-c-api-via-libraryimport.md) | Bind the LLVM C API with `[LibraryImport]` |
| [0003](adr/0003-roslyn-cfg-as-mir.md) | Roslyn's `ControlFlowGraph` is the mid-level IR |
| [0004](adr/0004-memory-management.md) | Memory management: none -> conservative GC -> precise GC; the opt-in nursery |
| [0005](adr/0005-exceptions.md) | Exceptions: LLVM EH with an Itanium-style personality |
| [0006](adr/0006-closed-world-compilation.md) | Closed-world, whole-program compilation |
| [0007](adr/0007-runtime-in-c-first.md) | Bootstrap runtime in C, corelib in C# later |
| [0008](adr/0008-runtime-in-csharp.md) | Runtime library in C# (corelib), C only at the OS boundary |
| [0009](adr/0009-hardening-by-default.md) | Exploit mitigations on by default, CET opt-in |
| [0010](adr/0010-il-frontend.md) | IL front-end: IL as the method-body source for Roslyn's metadata symbols; the program as IL |
| [0011](adr/0011-wasm32.md) | WebAssembly: explicit exception propagation, compiler-spilled GC roots, one thread |
| [0012](adr/0012-stack-traces.md) | Stack traces: a landing pad per call site, names and lines from Roslyn's own PDB |
| [0013](adr/0013-framework-il.md) | Framework assemblies the program uses compiled from the shared framework's IL (`--framework-il`) |
| [0014](adr/0014-compile-time.md) | Compile-time scale: a ReadyToRun compiler, parallel parsing/binding/CFGs (`-j`), machine code per module partition, bounded memory |
| [0015](adr/0015-corelib-il.md) | The corelib compiled to IL once (cached) and lowered through the IL front-end (`--corelib il`, default) |
| [0016](adr/0016-nativeaot-parity-and-end-state.md) | NativeAOT parity as the support target; csharpc as the AOT backend of a dotnet fork as the end state |
| [0017](adr/0017-runtime-tiers.md) | The runtime boundary: library code in C#, while GC, unwinding, threads and OS boundaries stay in C where C is the right tool |
| [0018](adr/0018-reflection-metadata.md) | Member reflection over compile-time metadata, kept as NativeAOT keeps it |
| [0019](adr/0019-dynamic.md) | `dynamic` bound at compile time with Roslyn, per run-time type, in a dispatch function per site |
| [0020](adr/0020-concurrent-marking.md) | Mostly-concurrent marking behind `--gc-concurrent` |
| [0021](adr/0021-finalizers.md) | Finalizers, `GC.SuppressFinalize`, and the `ObjectiveCMarshal` reference tracking |
| [0022](adr/0022-tls.md) | TLS and X.509: initially corelib over OpenSSL; superseded by its addenda to compile .NET's framework IL on Linux, macOS and Windows (WASI keeps copies) |
| [0023](adr/0023-framework-il-first.md) | Framework IL first: hand-implement only the runtime-coupled core, compile the rest of the framework from its IL, per library by measurement |
| [0024](adr/0024-runtime-boundary.md) | Where the runtime boundary sits: keep our C runtime (Boundary A), with approved C addenda for EventPipe and Windows IOCP |
| [0025](adr/0025-optimizer-before-flips.md) | Optimizer before the remaining CoreLib flips: shared generics and optimizer passes first, then the big CoreLib flips |
| [0026](adr/0026-shared-generics.md) | Canonical shared generic code for reference-type instantiations (on by default; `--no-shared-generics` opt-out) |

</details>

## Local documentation site

The Astro site in `docs/` renders these Markdown files directly and builds on every push to `main` (`.github/workflows/pages.yml`).

```bash
cd docs
bun install
bun run dev        # http://localhost:4321/
```
