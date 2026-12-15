# ADR 0006 — Closed-world, whole-program compilation

- **Status:** Accepted (2026-10-22)
- **TL;DR:** csharpc compiles the program, referenced assemblies, corelib, and `csrt` as a single closed-world LLVM module with internal linkage everywhere except explicit native exports.
- **Related:** [02-architecture.md](../02-architecture.md), [ADR 0014](0014-compile-time.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0018](0018-reflection-metadata.md)

## Why

Allowing open-world dynamic assembly loading prevents whole-program trimming, constant method tables, and interprocedural optimization. Matching NativeAOT's closed-world assumption unlocks small binaries and aggressive LLVM optimization.

## Decision

- Emit all managed code, method tables, string literals, and static fields with `internal`/`private` linkage in one LLVM module (`ModuleCodeGen.GetFunction`, `EmitMethodTable`); only `main` and explicit `[UnmanagedCallersOnly]` / `--splitinit` hosting symbols are external.
- Apply closed-world devirtualization directly for sealed types/methods, and LTO-link `csrt` bitcode into the module at `-O1`+ so `globaldce` trims unused runtime and BCL code automatically.
- Partition optimization and machine-code emission across worker threads on large programs ([ADR 0014](0014-compile-time.md)), and restrict reflection to compile-time metadata ([ADR 0018](0018-reflection-metadata.md)).

## Trade-offs & alternatives

- **Aggressive trimming & speed:** LLVM specializes calling conventions (`fastcc`), inlines across project/library/runtime boundaries, and dead-strips unused BCL code (`28 KiB` hello world).
- **No runtime code generation:** `Assembly.Load` and `Reflection.Emit` are rejected with explicit diagnostics, matching NativeAOT ([ADR 0016](0016-nativeaot-parity-and-end-state.md)).
- **Alternative rejected:** Separate per-file/per-library object compilation with external linkage (blocks cross-module inlining and dead-stripping without full LTO).
