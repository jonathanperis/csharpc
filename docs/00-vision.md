# 00 — Vision

**csharpc** is a C# front-end for LLVM written in C#. It uses Roslyn for parsing and semantic analysis, lowers Roslyn's `ControlFlowGraph` and referenced IL assemblies to LLVM IR, and links native binaries with a compact C/C# runtime (`csrt` + framework IL).

**At a Glance**

| | |
|---|---|
| **Priority order** | **Security** -> **Speed** -> **Size** (measured in CI against NativeAOT and the .NET JIT) |
| **Correctness bar** | Byte-identical stdout and exit code vs `dotnet run`, or an explicit `CSLLVM0001` diagnostic |
| **Key files in `src/`** | [`src/Csharpc/Frontend`](../src/Csharpc/Frontend), [`src/Csharpc/CodeGen`](../src/Csharpc/CodeGen), [`src/Csharpc/corelib`](../src/Csharpc/corelib), [`src/runtime`](../src/runtime) |
| **Primary commands** | `csharpc hello.cs -o hello` (standalone) / `dotnet publish -p:PublishCsharpc=true` (drop-in) |

## Two entry points, one compiler

- **Standalone CLI (like `rustc`):** compile `.cs` files, `.csproj` projects, or `.dll` assemblies directly (`csharpc hello.cs -o hello`) with no `.NET` SDK runtime needed at execution time.
- **Drop-in .NET AOT layer (end state, [ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)):** replace ILCompiler behind `dotnet publish -p:PublishAot=true`, honoring NativeAOT's MSBuild properties, inputs, and outputs.

The compiler is C#. The runtime keeps GC, stack unwinding, threads, and OS boundaries in C where C fits best, while library code lives in C# and framework IL ([ADR 0017](adr/0017-runtime-tiers.md)).

## Why LLVM + C#

- **Systems reach:** `Span<T>`, `ref struct`, function pointers, `stackalloc`, and `unsafe` compile without a JIT or VM into small static or hosted binaries.
- **Target portability:** AArch64, x86-64, and `wasm32-wasip1` share one IR and optimizer; new architectures only need a runtime port.
- **Cross-language LTO:** LLVM bitcode from `csharpc`, `clang`, and `rustc` links and optimizes in one LTO pass, inlining across C#/C boundaries.
- **LLVM tooling:** sanitizers (`address,undefined`), DWARF debugging (`-g`), `perf`, and pass experimentation work out of the box.
- **Roslyn CFG as MIR:** Roslyn's `ControlFlowGraph` already lowers control flow and short-circuiting into basic blocks ([ADR 0003](adr/0003-roslyn-cfg-as-mir.md)).

## Goals and Non-Goals

| Goals | Non-Goals |
|---|---|
| **Faithful .NET semantics:** verified by [05-testing.md](05-testing.md); refuse cleanly (`CSLLVM0001`) instead of guessing | **Tracking moving .NET releases:** pinned to **.NET 11 GA / C# 14** so quality converges |
| **Drop-in toolchain:** unchanged `.csproj` files, NuGet/framework IL ([ADR 0010](adr/0010-il-frontend.md), [ADR 0023](adr/0023-framework-il-first.md)) | **Unrestricted runtime codegen:** no `Reflection.Emit` or dynamic assembly loading (same limits as NativeAOT) |
| **Measured wins:** smaller binaries, faster start-up, lower RSS, default exploit hardening ([17-security.md](17-security.md)) | **Rewriting C# parsing/binding:** delegated entirely to Roslyn ([ADR 0001](adr/0001-roslyn-as-frontend.md)) |
| **Multi-platform CI:** Linux x86-64/ARM64, macOS ARM64, Windows x64, and `wasm32-wasip1` checked against real .NET | **JIT or interpreter execution:** strictly ahead-of-time closed-world compilation |

## Current Milestones & Next Steps

- **M0–M6:** Complete (core language, framework IL, async/threading, IL front-end, self-hosting bootstrap).
- **M7 (TechEmpower via standalone `csharpc`):** **203 better / 237 ties / 16 worse of 456 metrics vs NativeAOT** (96.5 % beating or tying; [benchmarks/RESULTS.md](../benchmarks/RESULTS.md)).
- **Next:** **M8** (dotnet fork behind `PublishAot=true`) and **M9** (TechEmpower via the fork). See [06-roadmap.md](06-roadmap.md), [20-status.md](20-status.md), and [18-compatibility.md](18-compatibility.md).

<details><summary>Further reading and background</summary>

- [Why LLVM is a Game Changer for Compilers](https://www.youtube.com/watch?v=3WojCM9r0Ls) (The Coding Gopher, video): the front-end / LLVM IR / back-end split.
- [01 — Prior art](01-prior-art.md): design choices borrowed from `clang`, `rustc`, `gollvm`, and `.NET` AOT systems.

</details>
