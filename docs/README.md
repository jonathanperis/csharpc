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
| [0001](adr/0001-roslyn-as-frontend.md) | Roslyn as the C# front-end |
| [0002](adr/0002-llvm-c-api-via-libraryimport.md) | Bind LLVM with `[LibraryImport]` |
| [0003](adr/0003-roslyn-cfg-as-mir.md) | Roslyn CFG as the mid-level IR |
| [0004](adr/0004-memory-management.md) | Memory management and GC (mark-sweep default, opt-in 512 B card-marking nursery) |
| [0005](adr/0005-exceptions.md) | Exception handling (Itanium zero-cost EH + `csrt_personality`) |
| [0006](adr/0006-closed-world-compilation.md) | Closed-world, whole-program compilation |
| [0007](adr/0007-runtime-in-c-first.md) | Bootstrap runtime in C first (completed; superseded for library code by ADR 0008 / 0017) |
| [0008](adr/0008-runtime-in-csharp.md) | Move library code to C# corelib (largely superseded for BCL surface by ADR 0023) |
| [0009](adr/0009-hardening-by-default.md) | Hardening on by default (`--hardening default`; CET/SLH opt-in) |
| [0010](adr/0010-il-frontend.md) | IL front-end (stack-machine IL -> CFG/IR over Roslyn PE symbols) |
| [0011](adr/0011-wasm32.md) | WebAssembly (`wasm32-wasip1`): explicit EH propagation, spilled GC roots, single-thread WASI |
| [0012](adr/0012-stack-traces.md) | Stack traces (landing-pad shadow stack + PDB line lookup) |
| [0013](adr/0013-framework-il.md) | Framework assemblies from IL (superseded/expanded by ADR 0023) |
| [0014](adr/0014-compile-time.md) | Compile-time scalability (ReadyToRun compiler, `-j` parallel front-end, partitioned codegen/opt) |
| [0015](adr/0015-corelib-il.md) | Precompiled corelib as IL (cached `CsharpcCoreLib.dll`) |
| [0016](adr/0016-nativeaot-parity-and-end-state.md) | NativeAOT parity and `dotnet` integration (`PublishAot` end state) |
| [0017](adr/0017-runtime-tiers.md) | Three-tier runtime architecture (compiler & libraries in C#, GC/EH/threads/OS in C) |
| [0018](adr/0018-reflection-metadata.md) | Compile-time reflection metadata (packed tables, zero-cost until accessed) |
| [0019](adr/0019-dynamic.md) | Compile-time `dynamic` binding (Roslyn-bound per-type dispatch) |
| [0020](adr/0020-concurrent-marking.md) | Mostly-concurrent GC marking (`--gc-concurrent`) |
| [0021](adr/0021-finalizers.md) | Finalizers and `ObjectiveCMarshal` reference tracking |
| [0022](adr/0022-tls.md) | TLS and X.509 (superseded by framework IL on native targets; WASI keeps corelib copies) |
| [0023](adr/0023-framework-il-first.md) | Framework IL first (upstream CoreLib slicer + `[UnsafeAccessor]` contracts) |
| [0024](adr/0024-runtime-boundary.md) | Runtime boundary (keep `csrt`, plus EventPipe and Windows IOCP addenda) |
| [0025](adr/0025-optimizer-before-flips.md) | Optimize compiler before remaining CoreLib flips |
| [0026](adr/0026-shared-generics.md) | Shared generics for reference types (`__Canon` default-on; `--no-shared-generics` opt-out) |

</details>

## Local documentation site

The Astro site in `docs/` renders these Markdown files directly and builds on every push to `main` (`.github/workflows/pages.yml`).

```bash
cd docs
bun install
bun run dev        # http://localhost:4321/
```
