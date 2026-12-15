# ADR 0012 — Stack traces

- **Status:** Accepted and implemented (2026-10-23; IL frames 2026-11-01).
- **TL;DR:** Programs that observe stack traces record per-call-site landing-pad descriptors during Itanium exception search using Roslyn PDB names and lines, at zero cost to programs that never inspect traces.
- **Related:** [04-runtime.md](../04-runtime.md#exceptions-and-stack-traces), [ADR 0005](0005-exceptions.md), [ADR 0011](0011-wasm32.md), [18-compatibility.md](../18-compatibility.md).

## Why

Real-world .NET apps print `Exception.StackTrace` and `Exception.ToString()`. Matching `.NET` at `-O2` hits three constraints:

- **Aggressive inlining:** LLVM inlines hot methods at `-O2`, erasing physical call frames unless call sites retain their own frame identity.
- **Cross-platform unwinding:** Supporting ELF, Mach-O (`dsymutil`), Windows SEH, and `wasm32` (no unwinder) with runtime DWARF/PDB symbolizers requires heavy per-format code.
- **Exact Roslyn naming:** Compiler-generated lambda/closure ordinals (`<>c__DisplayClass7_0`, state machines) and sequence points (`for` headers, switch arms, `using` Dispose) are brittle to re-derive from syntax.

## Decision

```text
throw e / invoke @csharpc.trace.site.N
  |
  v  csrt_personality search phase (eh.c) [or ExceptionLowering on wasm32]
[ append site descriptor if tag matches; deduplicate by CFA ]
  |
  v  StackTrace / ToString() called (lazy)
[ inflate RFC 1951 names -> apply [StackTraceHidden] & async markers ]
```

- **Pay-for-play (`StackTraceInfo.FindObservation`):** Call sites and tables emit only when the program reads `Exception.StackTrace`, turns an exception into text (`ToString()`, interpolation, `object` arg), or passes `--stack-traces`. All other binaries stay byte-identical.
- **Per-call-site landing pads (`FunctionCodeGen.StackTraces.cs`):** Throwing user calls emit as `invoke` instructions whose landing pad carries an 8-byte (no location) or 16-byte (file + line) tagged `@csharpc.trace.site.*` clause:

```llvm
site.12:  %lp = landingpad { ptr, i32 } catch ptr @csharpc.trace.site.12
          br label %continue   ; empty asm anchor keeps pad alive at -O2
```

- **Search-phase recording (`src/runtime/eh.c`):** During the unwind search pass, `csrt_personality` tells descriptors from method tables by tag, records frames from throw point to catching frame (skipping runtime/corelib frames without descriptors), and deduplicates by CFA (`TraceData.frame_last`; `csrt_trace_new_stack` resets across `await`, iterators, and `ExceptionDispatchInfo`). On `wasm32`, `ExceptionLowering` records in the rewritten block (`csrt_trace_frame`).
- **PDB names & lines (`CodeGen/StackTraces.cs`):** Emits user sources once with Roslyn (`PathMap` and config intact) and reads sequence points plus compiler-generated method names (`<>c`, closures, state machines) from the portable PDB.
- **IL frames & ReadyToRun inlining:** IL assemblies format metadata names (`Box`1.Nested`1.Go`), read assembly PDBs (`CopyDebugSymbolFilesFromPackages`), and omit framework frames that `.NET` ReadyToRun inlined or tail-called (`CodeGen/ReadyToRunInlines.cs`, `TRACE_TAILCALL`).
- **Lazy formatting & semantics (`eh.c`):**
  - Name tables DEFLATE-compress (~8:1) and inflate once via an RFC 1951 decoder on first format.
  - Preserves `throw;` vs `throw e;`, `ExceptionDispatchInfo` (`--- End of stack trace from previous location ---` omitted after async or hidden frames), `[StackTraceHidden]`/`AggressiveInlining` filtering, and normal-path `finally` funclet frames (`csrt_trace_finally`).
  - Awaiting a faulted task restores only the frames present when the task faulted so double-awaits never duplicate frames.
- **Corelib boundary (`CSLLVM0006`):** Common corelib throws (`Dictionary`/`List` indexers, `First`/`Last`/`Single`, `Substring`, `ThrowIfNull`, `Task.Wait`, `Socket.ConnectAsync`, Unix `File.OpenText`/`ReadAllText`) preset `.NET` frames (`CoreIntrinsics.LibraryFrames` / `csrt_trace_preset`). Deeper BCL frames (`int.Parse`, `List.ForEach`, LINQ iterators) stay omitted behind warning `CSLLVM0006`.

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Landing-pad descriptors + Roslyn PDB** | **Chosen** | Works across ELF, Mach-O, Windows SEH, and wasm32; preserves inlined frames; zero cost when unused |
| Return-address `_Unwind_Backtrace` + DWARF | Rejected | Needs per-format ELF/Mach-O/PE symbol tables and fails on unwinder-less wasm32 |
| Disabling inlining in traced programs | Rejected | Slows hot paths and still requires runtime line tables |
| Always-on shadow call stack | Rejected | Adds push/pop overhead to every normal-path call |

<details>
<summary>Implementation details & measurements</summary>

- **Microbenchmarks (x64 Linux, `-O2` with `--stack-traces`):**
  - 10-frame throw+catch: `4.7–5.3 us` (`.NET 11 JIT`: `4.9 us`).
  - Single-frame throw+catch: `2.4 us` (`JIT`: `2.4 us`).
  - Compile time: `+0.5–0.9 s` for the Roslyn PDB emit; `fib` stays recursive (`83 ms` vs `117 ms` JIT) because `invoke` inhibits accumulator-recursion elimination.
- **Large IL app (TechEmpower Platform, `-O2`):** Compressed frame names (`12.2k` entries -> `142 KB`), 8-byte locationless descriptors, and empty-asm pad anchors hold binary growth to `+5.3%` (`17.4 MB -> 18.3 MB`).
- **Oracle caveat:** `dotnet run app.cs` can serve cached PDBs missing lines; delete `~/.local/share/dotnet/runfile/<name>-*` before regenerating stack-trace samples.

</details>
