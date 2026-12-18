# 00 — Vision

**csharpc** is a C# 14 / .NET 11 front-end for LLVM written in C#. It uses Roslyn for parsing and binding, lowers `ControlFlowGraph` IR and IL assemblies to LLVM IR, and links native binaries with `csrt` and framework IL.

**At a Glance:** Priority order **Security -> Speed -> Size**; correctness bar **byte-identical stdout & exit code vs `dotnet run`** (or explicit `CSLLVM0001`). Key dirs: [`Frontend`](../src/Csharpc/Frontend), [`CodeGen`](../src/Csharpc/CodeGen), [`corelib`](../src/Csharpc/corelib), [`runtime`](../src/runtime).

## North Star & Entry Points

- **Standalone CLI (`csharpc hello.cs -o hello`):** Compiles `.cs` files, `.csproj` projects, or `.dll` assemblies to native executables or `wasm32-wasip1` without a runtime VM.
- **Drop-in .NET AOT backend ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)):** Replaces ILCompiler behind `dotnet publish -p:PublishAot=true`, honoring NativeAOT MSBuild properties.
- **C# + LLVM architecture:** Systems reach (`Span<T>`, `unsafe`, `stackalloc`), cross-language LLVM bitcode LTO, default exploit hardening (`--hardening`), and sanitizers share one compiler; GC, unwinding, threads, and OS calls stay in C while libraries live in C# and framework IL ([ADR 0017](adr/0017-runtime-tiers.md)).

## Goals and Non-Goals

| Goals | Non-Goals |
|---|---|
| **Exact .NET semantics:** verified by [05-testing.md](05-testing.md); refuse cleanly (`CSLLVM0001`) instead of guessing | **Moving .NET targets:** pinned to **.NET 11 GA / C# 14** so quality converges |
| **Drop-in compatibility:** unchanged `.csproj` files, NuGet/framework IL ([ADR 0010](adr/0010-il-frontend.md), [ADR 0023](adr/0023-framework-il-first.md)) | **Runtime codegen:** no `Reflection.Emit` or dynamic assembly loading (NativeAOT closed world) |
| **Measured wins:** harder security, faster execution, smaller binaries ([17-security.md](17-security.md), [RESULTS.md](../benchmarks/RESULTS.md)) | **Rewriting Roslyn or adding a JIT:** Roslyn parses/binds ([ADR 0001](adr/0001-roslyn-as-frontend.md)); strictly AOT |

## Milestones (`M0–M9 done`)

| Milestone | Status & Target |
|---|---|
| **M0–M6** | Done: core language, framework IL, async/threading, IL front-end, self-hosting bootstrap |
| **M7** | Done (signed off `2026-12-16`, run `49681026139`): TechEmpower via standalone `csharpc` — **212 better / 224 ties / 20 worse of 456 metrics vs NativeAOT** (**95.6 %**, `0` errors across `37/37` levels) |
| **M8** | Done (`2026-12-17`): zero-ILCompiler `.NET 11` fork SDK behind `PublishAot=true` (`58/58` fork checks, `34/34` `dotnet/sdk`, `32/32` `nativeaot`, `59/59` `TrimmingTests`) |
| **M9** | Done (signed off `2026-12-18`, run `50214550289`): TechEmpower via ordinary `dotnet publish -p:PublishAot=true` on the M8 fork SDK — **188 better / 234 ties / 34 worse of 456 metrics vs NativeAOT** (**92.5 %**, `0` errors across `37/37` levels, smaller binary & container image) |

See [06-roadmap.md](06-roadmap.md), [20-status.md](20-status.md), [18-compatibility.md](18-compatibility.md), and [01-prior-art.md](01-prior-art.md).
