# ADR 0024 — Runtime boundary (keep csrt)

- **Status:** Boundary A accepted (study opened 2026-11-08; EventPipe `#455` and Windows IOCP `#441` addenda
  merged)
- **TL;DR:** csharpc keeps its C runtime (`src/runtime`) and CoreLib contract layer (**Boundary A**) instead of
  becoming an LLVM codegen backend inside NativeAOT's `ILCompiler` and `libRuntime` (**Boundary B**).
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0005](0005-exceptions.md),
  [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0017](0017-runtime-tiers.md),
  [ADR 0023](0023-framework-il-first.md), [04-runtime.md](../04-runtime.md),
  [21-ownership.md](../21-ownership.md)

## Why

- [ADR 0023](0023-framework-il-first.md) delegates higher libraries to upstream IL, leaving ~14k lines of
  `csrt` (`src/runtime`), ~6.7k lines of ICU/OS shims, and the thin CoreLib contract layer.
- Should csharpc stop at **Boundary A** (own runtime + Roslyn CFG front-end, upstream IL above) or move to
  **Boundary B** (replace RyuJIT/object emission inside NativeAOT's `ilc` via `B-ILC` or `--jitpath` `B-JIT`
  and link `libRuntime.WorkstationGC.a`)?

## Decision

**Keep Boundary A.** `csrt` stays small, bitcode-LTO-linked into every program, and fully owned across all
five targets (including `wasm32-wasip1`); framework IL supplies everything above the CoreLib contract.

```text
Boundary A (kept): Roslyn/IL --> csharpc CodeGen --> csrt (LTO bitcode)
Boundary B (no):   ILC       --> csharpc Backend --> libRuntime.a
```

| Dimension | Boundary A (`csrt`, chosen) | Boundary B (`ILCompiler` + `libRuntime`) |
|---|---|---|
| **Compiler & front-end** | Owns Roslyn CFG + `Frontend/Il` (~50k lines); standalone `csharpc app.cs` works | Deletes ~78% of compiler/corelib; becomes a backend against `ILCompiler` `MethodIL` |
| **Object & MT ABI** | Headerless `{mt, fields}`, 40 B MT (`csrt.h`); zero GC frame maps (conservative) | 8 B lock/hash header, NativeAOT `EEType`, `Internal.Runtime.MethodTable`, precise GC info |
| **EH & async lowering** | LLVM `invoke`/`landingpad` (`eh.c`) + LLVM coroutines (`async.c`) | Outlined funclets (`RhpCall*Funclet`), P/Invoke transition frames, `AsyncHelpers` continuations |
| **Hello World size** | **28.5 KB** stripped (runtime LTO dead-strips unused subsystems) | **1,193 KB** floor (`libRuntime.WorkstationGC.a` alone is `361 KB`) |
| **GC speed (`<100 MiB`)** | `gclatency.cs` **1.4x–5.2x** faster wall time than NativeAOT; LTO-inlined `csrt_alloc` | Stub calls (`RhpNewFast`, `RhpAssignRef`); generational/compacting GC for multi-GB heaps |
| **Security & hardening** | Smaller C attack surface; full PIE/RELRO/CET/BTI across runtime + program | Battle-tested runtime + CVE process, but prebuilt archives lack CET unless rebuilt |
| **Platform reach** | Linux x64/ARM64, macOS ARM64, Windows x64, and `wasm32-wasip1` | More native RIDs (musl, FreeBSD, x86), **no wasm32 pack** (upstream uses RyuJIT for wasm) |

## Trade-offs & alternatives

- **Why `B-ILC` / `B-JIT` were rejected:** `B-JIT` (`--jitpath`) compiles one method at a time and forfeits
  whole-program LLVM optimization; `B-ILC` requires maintaining a deep `ILCompiler` fork plus unproven LLVM
  Itanium-target funclet outlining and precise GC stackmaps, while giving up `28 KB` binaries, `wasm32`, and
  the speed/size lead measured in [benchmarks/RESULTS.md](../../benchmarks/RESULTS.md).
- **Risks accepted under A:** Passing `dotnet/runtime` NativeAOT runtime/library test suites at M8 on `csrt`,
  tracking CoreCLR's `528` FCall/QCall entry points across .NET versions, and ensuring conservative/opt-in GC
  modes scale under TechEmpower load.
- **Reopen criteria:** Only if `csrt` hits an unsolvable M8/scale ceiling *and* a spike proves LLVM funclet
  EH and `.llvm_stackmaps` conversion are practical.

<a id="addendum-runtime-events-455-approved-2026-11-27"></a>

<details>
<summary>Implementation details & history (measurements, EventPipe #455 &amp; Windows IOCP #441)</summary>

**Boundary measurements (`2026-11-08`, x86-64 Linux `-O2` stripped, `benchmarks/gc/gclatency.cs`):**

| Phase | csharpc (`wall / pause ms`) | .NET 11 JIT (`wall / pause ms`) | NativeAOT (`wall / pause ms`) |
|---|---:|---:|---:|
| `churn` | `1,290` / `273.9` | `1,402` / `437.4` | `1,832` / `718.8` |
| `livebuild` | `236` / `0.0` | `656` / `432.1` | `1,002` / `622.7` |
| `livemutate` | `997` / `284.6` | `4,897` / `3,889.6` | `5,175` / `4,313.4` |

**Addendum: runtime events (`#455`, approved 2026-11-27)**
- Compiled only when `EventSourceSupport=true` (`-DCSRT_RUNTIME_EVENTS`); zero code/branch cost in default
  builds and excluded on WASI.
- `runtime/events.c` exports `csrt_ev_session_{enable,disable,info}`, `csrt_ev_next`, and
  `csrt_ev_wait`/`signal` backing `corelib/UpstreamTracing.cs` (`Microsoft-Windows-DotNETRuntime` provider:
  GC, finalizer, contention, and ThreadPool Informational events).
- **Safety & omissions:** Events never allocate managed memory or write under stopped-world/monitor locks;
  file/IPC diagnostics sessions and GC-internal/hill-climbing/JIT/loader events remain omitted.

**Addendum: I/O completion ports on Windows (`#441`, approved 2026-11-30)**
- `runtime/iocp.c` (Windows-only) binds `corelib/UpstreamThreadPoolIo.cs` (`csrt_tpio_*`,
  `csrt_iocp_routine_*`, `csrt_iocp_context_*`) so CoreLib `System.IO`, `System.Net.Sockets`,
  `NameResolution`, and `NetworkInformation` run from framework IL.
- One `.NET IOCP Poller` thread dequeues up to `64` packets (`GetQueuedCompletionStatusEx`), hands bulk
  transfers (`>= 16 KiB`) directly to waiting workers, maps negative `NTSTATUS` via `RtlNtStatusToDosError`,
  and posts foreign OS routine callbacks (`GetAddrInfoExW`, `DnsQueryEx`, address change) to the managed pool
  so foreign threads never run managed code.

</details>
