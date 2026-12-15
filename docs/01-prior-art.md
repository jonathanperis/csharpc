# 01 — Prior art

csharpc borrows proven front-end patterns from `clang`, `rustc`, and `gollvm`, plus architectural lessons from two decades of `.NET` ahead-of-time compilers.

**At a Glance:** Explains csharpc's Roslyn CFG lowering, `alloca`+`mem2reg` SSA, custom `csrt` ABI, and source+IL hybrid ([`ModuleCodeGen.cs`](../src/Csharpc/CodeGen/ModuleCodeGen.cs), [`FunctionCodeGen.cs`](../src/Csharpc/CodeGen/FunctionCodeGen.cs), [`Mangler.cs`](../src/Csharpc/CodeGen/Mangler.cs), [`Toolchain.cs`](../src/Csharpc/Driver/Toolchain.cs), [`Frontend/Il/`](../src/Csharpc/Frontend/Il)).

## Lineage & Borrowed Patterns

| Compiler / Project | Borrowed Pattern or Lesson | csharpc Implementation |
|---|---|---|
| **`clang`** | `CodeGenModule`/`CodeGenFunction` split; `alloca` + `mem2reg`/`SROA`; distinct value/storage bool (`i1`/`i8`); external `clang` driver | `ModuleCodeGen` + `FunctionCodeGen*.cs`; entry-block `alloca` slots ([03-lowering.md](03-lowering.md#locals-parameters-and-mem2reg)); `TypeMapper.Value`/`Storage`; `Driver/Toolchain.cs` |
| **`rustc`** | CFG mid-level IR; 1:1 reachable block lowering; length-prefixed mangling (`_R...`); language-native std | Roslyn `ControlFlowGraph` ([ADR 0003](adr/0003-roslyn-cfg-as-mir.md)); `_CN...E` in `Mangler.cs`; C# corelib + framework IL ([ADR 0023](adr/0023-framework-il-first.md)) |
| **`gollvm`** | Reuse real front-end via typed backend interface; evaluate statepoints vs conservative GC | Public Roslyn `IOperation`/`ControlFlowGraph` ([ADR 0001](adr/0001-roslyn-as-frontend.md)); conservative GC + opt-in nursery ([ADR 0004](adr/0004-memory-management.md)) |
| **Mono-LLVM / IL2CPP** | Conservative stack scanning + platform C++ EH scale cleanly on LLVM | Conservative GC (`gc.c`) + Itanium `csrt_personality` EH + explicit IR checks |
| **LLILC** | Matching an external VM's GC stack maps and EH ABI dominates cost | Owns `csrt` and designs object/EH ABI directly around LLVM |
| **CoreRT -> NativeAOT** | Closed-world compilation, C# corelib over thin native runtime, method-table model | Closed-world LTO ([ADR 0006](adr/0006-closed-world-compilation.md)), C# corelib ([ADR 0007](adr/0007-runtime-in-c-first.md)), `__mt`-prefixed objects |
| **NativeAOT-LLVM / `bflat`** | Shadow-stack GC spilling for wasm; single-command Go-style CLI UX | `Wasm/RootSpilling.cs` ([ADR 0011](adr/0011-wasm32.md)); `csharpc hello.cs -o hello` without `.csproj` |

## Why source-to-LLVM first, and the hybrid with IL

Earlier `.NET`-on-LLVM compilers consumed only IL. csharpc started **source-first** from Roslyn, then layered an **IL front-end** ([ADR 0010](adr/0010-il-frontend.md)) onto `ModuleCodeGen` so NuGet packages, framework IL ([ADR 0023](adr/0023-framework-il-first.md)), and `csharpc app.dll` share one runtime and ABI:

| Dimension | IL -> LLVM (LLILC, Mono-LLVM, NativeAOT-LLVM) | Source -> LLVM (csharpc's origin) |
|---|---|---|
| **Library coverage** | Whole BCL and NuGet packages from IL | Requires reimplementing BCL or importing IL |
| **Semantic & debug fidelity** | Stack machine with erased locals; PDB reconstruction | Full typed tree, syntax DWARF (`-g`), custom async/coroutine lowering |
| **Roundtrip & coupling** | Source -> IL -> SSA; language-agnostic | Source -> CFG -> SSA; C# only (until IL front-end added) |
| **Runtime ABI** | Must match CoreCLR/Mono GC & EH contracts | Full ownership of `csrt` layout, ABI, and diagnostics |
