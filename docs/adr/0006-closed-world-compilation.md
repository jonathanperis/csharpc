# ADR 0006 — Closed-World Whole-Program Compilation

- **State:** Active (`src/Csharpc/Driver/RuntimeLto.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.Devirtualization.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.cs`)
- **Summary:** csharpc compiles user code, referenced assemblies, corelib, and `csrt` bitcode as one closed-world LLVM module with internal linkage everywhere except the entry point and explicit native exports.
- **Related:** [02-architecture.md](../02-architecture.md), [ADR 0014](0014-compile-time.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0018](0018-reflection-metadata.md)

## Rationale

Open-world dynamic assembly loading prevents aggressive trimming, static method tables, and interprocedural optimization. Adopting NativeAOT's closed-world assumption enables whole-program dead-code elimination, devirtualization, and runtime inlining in a single LLVM pipeline.

## Current Design

- **Internal linkage (`src/Csharpc/Driver/RuntimeLto.cs`):** Codegen emits generated helpers, method tables, string literals, and static fields with `internal`/`private` linkage. At `-O1`+, `RuntimeLto.LinkInto` merges `csrt` bitcode into the module and `Internalize` flips all defined functions and globals (including `WeakAny` fallbacks, excluding `llvm.*`) to `LLVMLinkage.Internal`, leaving only `main`, `roundeven`/`roundevenf` (libm gap fillers), and explicit exports (`[UnmanagedCallersOnly(EntryPoint)]`, `--splitinit` `__managed__Main`, `--nativelib` exports) external.
- **Closed-world devirtualization (`src/Csharpc/CodeGen/ModuleCodeGen.Devirtualization.cs`):** Class hierarchy analysis resolves non-generic virtual calls whose concrete class subtree shares a single implementation directly to static calls; coroutine resume/destroy functions use `fastcc`.
- **Scaling & reflection:** Large modules partition optimization and code emission across worker threads (`src/Csharpc/Driver/ParallelOptimize.cs`, `src/Csharpc/Driver/ParallelCodegen.cs`, [ADR 0014](0014-compile-time.md)); reflection uses compile-time metadata only ([ADR 0018](0018-reflection-metadata.md)).

## Trade-offs

- **Trimming & cross-boundary optimization:** `GlobalDCE` strips unused BCL and runtime code automatically, and LLVM inlines `csrt` allocator fast paths directly into managed call sites.
- **No runtime code generation:** `Assembly.Load` and `Reflection.Emit` produce explicit diagnostics, matching NativeAOT ([ADR 0016](0016-nativeaot-parity-and-end-state.md)).
- **Alternative rejected:** Separate per-assembly object compilation with external linkage (blocks cross-module inlining and whole-program dead-stripping without full LTO).
