# 01 — Prior art

csharpc borrows proven front-end patterns from `clang`, `rustc`, and `gollvm`, plus lessons from two decades of `.NET` ahead-of-time compilers.

**At a Glance**

| | |
|---|---|
| **What it gives you** | Design rationale behind csharpc's Roslyn CFG lowering, `alloca`+`mem2reg` SSA strategy, custom `csrt` ABI, and source+IL hybrid front-end |
| **Key files in `src/`** | [`ModuleCodeGen.cs`](../src/Csharpc/CodeGen/ModuleCodeGen.cs), [`FunctionCodeGen.cs`](../src/Csharpc/CodeGen/FunctionCodeGen.cs), [`Mangler.cs`](../src/Csharpc/CodeGen/Mangler.cs), [`Toolchain.cs`](../src/Csharpc/Driver/Toolchain.cs), [`Frontend/Il/`](../src/Csharpc/Frontend/Il) |
| **Related ADRs** | [ADR 0001](adr/0001-roslyn-as-frontend.md), [ADR 0003](adr/0003-roslyn-cfg-as-mir.md), [ADR 0010](adr/0010-il-frontend.md), [ADR 0023](adr/0023-framework-il-first.md) |

## LLVM Front-Ends

| Compiler | Pattern Borrowed | csharpc Implementation |
|---|---|---|
| **`clang`** (C/C++/ObjC) | `CodeGenModule` / `CodeGenFunction` split; `alloca` every local and let `mem2reg`/`SROA` build SSA; separate register vs storage types (`_Bool` `i1`/`i8`); invoke `clang` as linker driver | `ModuleCodeGen` + `FunctionCodeGen*.cs`; entry-block `alloca` slots ([03-lowering.md](03-lowering.md#locals-parameters-and-mem2reg)); `TypeMapper.Value` vs `Storage`; `Driver/Toolchain.cs` |
| **`rustc`** (Rust) | CFG-shaped MIR between typed AST and LLVM; 1:1 reachable block lowering; length-prefixed name mangling (`_R...`); C#/std compiled with the program | Roslyn `ControlFlowGraph` + flow captures ([ADR 0003](adr/0003-roslyn-cfg-as-mir.md)); `_CN...E` mangling in `Mangler.cs`; C# corelib contracts + framework IL ([ADR 0023](adr/0023-framework-il-first.md)) |
| **`gollvm`** (Go) | Reuse the real front-end (`gofrontend`) via a typed backend interface instead of re-parsing; evaluate LLVM statepoints vs conservative GC | Consumes Roslyn `IOperation`/`ControlFlowGraph` ([ADR 0001](adr/0001-roslyn-as-frontend.md)); chose conservative mark-sweep + opt-in nursery/concurrent marking ([ADR 0004](adr/0004-memory-management.md)) |

## The .NET Ahead-of-Time Lineage

| Project | Lesson Borrowed | How csharpc Applies It |
|---|---|---|
| **Mono-LLVM** | .NET checks, dispatch, and EH map cleanly to LLVM; conservative stack scanning works reliably | Conservative stack scanning in `csrt` plus explicit bounds/null/cast IR checks |
| **LLILC** (2015–2017) | Matching an existing VM's GC stack-map and EH contracts dominates engineering cost | Owns its runtime (`csrt`) and designs the object/EH ABI directly around LLVM |
| **CoreRT -> NativeAOT** | Closed-world compilation, C# corelib over minimal native layer, method-table/vtable model | Closed-world LTO ([ADR 0006](adr/0006-closed-world-compilation.md)), C# corelib ([ADR 0007](adr/0007-runtime-in-c-first.md)), `__mt`-prefixed objects |
| **NativeAOT-LLVM** | Targets like WebAssembly cannot walk native stacks, requiring an explicit shadow stack | Compiler-spilled GC shadow stack for `wasm32-wasip1` ([ADR 0011](adr/0011-wasm32.md)) |
| **IL2CPP** (Unity) | Conservative GC + platform C++ unwinding scale to large production C# codebases | Itanium-ABI unwinding (`csrt_personality`) and conservative mark-sweep GC |
| **bflat** | Single-command Go-like UX (`bflat build hello.cs`) and lean corelib for small binaries | `csharpc hello.cs -o hello` standalone workflow without requiring a `.csproj` |

## Why source-to-LLVM first, and the hybrid with IL

Every earlier .NET-on-LLVM compiler consumed only IL. csharpc started **source-first** from Roslyn's bound semantic model, then added an **IL front-end** ([ADR 0010](adr/0010-il-frontend.md)) feeding the same `ModuleCodeGen` object model so NuGet packages, framework assemblies ([ADR 0023](adr/0023-framework-il-first.md)), and `csc`-built apps (`csharpc app.dll`) share one runtime and ABI:

| Dimension | IL -> LLVM (LLILC, Mono-LLVM, NativeAOT-LLVM) | Source -> LLVM (csharpc's origin) |
|---|---|---|
| **Library coverage** | Whole BCL and NuGet packages work directly from IL | Requires reimplementing BCL or importing IL |
| **Semantic fidelity** | Stack machine with erased local types/names and early pattern lowering | Full typed tree: symbols, nullability, constants, original locals, syntax locations |
| **Debug info** | Must reconstruct from PDB sequence points | Direct mapping from Roslyn syntax nodes to DWARF (`-g`) |
| **Desugaring** | Frozen into IL state machines (`async`, iterators, closures, `foreach`) | Roslyn CFG lowers control flow; csharpc lowers closures, iterators, and LLVM coroutines directly |
| **Roundtrip cost** | Source -> IL -> re-import into SSA | Source -> CFG -> SSA |
| **Language scope** | Language-agnostic (F#, VB, C#) | C# only |
| **Runtime ABI** | Usually forced to match CoreCLR/Mono GC and EH contracts | Full ownership of `csrt` layout, ABI, and diagnostics |

Starting source-first gave csharpc clean ownership of its object model, ABI, diagnostics, and LLVM pipeline. Layering the IL front-end onto that same object model (M5) unlocked NuGet packages, framework-IL BCL coverage (M2), and `PublishAot` parity ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)) without losing the standalone source path.
