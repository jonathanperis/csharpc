# ADR 0012 — Stack traces

- **State:** Active (`src/Csharpc/CodeGen/StackTraces.cs`, `src/Csharpc/CodeGen/FunctionCodeGen.StackTraces.cs`, `src/Csharpc/CodeGen/ReadyToRunInlines.cs`, `src/runtime/eh.c`)
- **Summary:** Programs that observe stack traces emit per-call-site landing-pad descriptors recorded during exception search using Roslyn PDB names and lines, IL metadata, and RFC 1951-compressed name tables, at zero cost to programs that never inspect traces.
- **Related:** [runtime.md](../runtime.md#exceptions-and-stack-traces), [ADR 0005](0005-exceptions.md), [ADR 0010](0010-il-frontend.md), [ADR 0011](0011-wasm32.md)

## Rationale

Matching `.NET` `Exception.StackTrace` and `Exception.ToString()` at `-O2` requires preserving logical frames across LLVM inlining, matching Roslyn's compiler-generated ordinals and sequence points, and working uniformly across ELF, Mach-O, Windows SEH, and unwinder-less `wasm32`.

## Current Design

```text
throw e / invoke @csharpc.trace.site.N
  |
  v  csrt_personality search phase (eh.c) [or ExnRefLowering / ExceptionLowering on wasm32]
[ record site descriptor; reset across async / ExceptionDispatchInfo ]
  |
  v  StackTrace / ToString() (lazy)
[ inflate RFC 1951 tables -> apply [StackTraceHidden], tailcall, & async markers ]
```

- **Pay-for-play (`StackTraceInfo.FindObservation`):** Call-site descriptors and metadata tables emit only when a program reads `Exception.StackTrace`, converts an exception to text, or passes `--stack-traces` / `--stacktracedata`. All other binaries carry no trace metadata.
- **Per-call-site landing pads (`src/Csharpc/CodeGen/FunctionCodeGen.StackTraces.cs`):** Throwing user calls emit as `invoke` instructions whose landing pads prepend a tagged `@csharpc.trace.site.*` clause — 8 bytes (`i64` tag/flags/method) without location, or 16 bytes (plus `i32 file`, `i32 line`) with location. On native targets, an empty inline-asm anchor (`TracePadAnchor`) keeps record-only pads alive at `-O2`.
- **Search-phase recording (`src/runtime/eh.c`):** During the unwind search phase, `csrt_personality` records descriptors from throw site to catcher while skipping frames without descriptors. It supports `csrt_trace_new_stack` across `await`/iterator/`ExceptionDispatchInfo` boundaries, `csrt_trace_finally` for normal-path `finally` funclets, and `TRACE_TAILCALL` elision. On `wasm32`, `ExnRefLowering` (LLVM 20+) and `ExceptionLowering` (LLVM 18–19 / polling fallback) record frames via `csrt_trace_frame`.
- **Metadata and compression (`src/Csharpc/CodeGen/StackTraces.cs`, `src/Csharpc/CodeGen/ReadyToRunInlines.cs`):** User source names and sequence points come from emitting sources once with Roslyn and reading the portable PDB. IL assemblies format metadata names, read assembly PDBs, and consult ReadyToRun inlining tables (sections `114` and `119`) to omit frames `.NET` pre-inlined. Frame-name and inlined-pair tables compress with `DeflateStream` (RFC 1951) and inflate lazily on first format.
- **Corelib and fallback boundary (`CSLLVM0006`):** Common corelib throws attach `.NET` frames via `CoreIntrinsics.LibraryFrames` and `csrt_trace_preset`. `CSLLVM0006` warns when unmodeled BCL frames are omitted (`src/Csharpc/CodeGen/ModuleCodeGen.cs`), when Roslyn PDB emit fails, or when an assembly PDB cannot be read.

## Trade-offs

| Option | Decision | Reason |
|---|---|---|
| Landing-pad descriptors + Roslyn PDB | Chosen | Uniform across ELF, Mach-O, Windows SEH, and `wasm32`; preserves inlined frames; zero cost when unused |
| `_Unwind_Backtrace` + DWARF symbolizer | Rejected | Requires per-format symbol tables and fails without an unwinder on `wasm32` |
| Disabling inlining in traced programs | Rejected | Slows hot paths and still needs runtime line tables |
| Always-on shadow call stack | Rejected | Adds push/pop overhead to every normal-path call |
