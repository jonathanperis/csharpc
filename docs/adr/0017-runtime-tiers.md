# ADR 0017 — Three-tier runtime architecture

- **Status:** Accepted (2026-10-24; clarified 2026-10-30). Extends [ADR 0008](0008-runtime-in-csharp.md).
- **TL;DR:** Library code lives in C# corelib and framework IL, while GC, unwinding, threads, and OS boundaries stay in C (`src/runtime`) unless a C# replacement measures faster and equally safe.
- **Related:** [04-runtime.md](../04-runtime.md#the-c--c-boundary), [ADR 0008](0008-runtime-in-csharp.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0023](0023-framework-il-first.md), [ADR 0024](0024-runtime-boundary.md).

## Why

Moving library logic out of C ([ADR 0008](0008-runtime-in-csharp.md)) and adopting framework IL ([ADR 0023](0023-framework-il-first.md)) left `src/runtime` at `~19k` lines of C plus `.NET`'s ICU shim against `~58.3k` lines of C# corelib contracts/shims. The project needs a durable boundary between C# and C.

## Decision

Runtime responsibilities divide into three tiers, governed by **speed and safety first** (not "C-free at any cost"):

| Tier | Language | Contents | Policy |
|---|---|---|---|
| **Tier 1** | Ordinary C# & Framework IL | Library logic, collections, `System.Number`, reflection metadata, `DecimalOps`/`DateTimeOps`, OS interop contracts | Preferred tier; migrate C helpers when behavior, size, and speed match or beat C |
| **Tier 2** | Restricted `[RuntimeCritical]` C# | Hypothetical non-allocating GC/EH/thread code | Optional experiment; keep in C unless C# measures faster and equally safe |
| **Tier 3** | C11 + platform glue (`src/runtime`) | GC (`gc.c`), unwinding (`eh.c`), threads/sync/IOCP/scheduler core (`threads.c`, `async.c`, `iocp.c`), startup/ABI (`csrt.h`), `.NET`'s ICU shim | Permanent native floor where managed invariants do not hold or C is faster/safer |

- **Clarification (2026-10-30):** C in Tier 3 is the right tool wherever it performs better or handles OS/ABI boundaries cleanly; the compiler front-end is in C#, and a C-free runtime is not a product goal.
- **Single ABI (`src/runtime/csrt.h`):** Defines one shared object/array/string/method-table contract mirrored by `TypeMapper`, shrinking only when Tier 1 helpers move cleanly to C#.

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Three tiers (`speed > language`)** | **Chosen** | Safe, LTO-optimizable C# libraries without sacrificing GC/EH/OS performance |
| Mandatory C# rewrite of GC/EH/threads | Rejected | Requires `[RuntimeCritical]` compiler checks and delays `PublishAot` parity with zero user gain |
| Expanding C runtime with BCL logic | Rejected | Loses type safety, cross-module C# inlining, and .NET IL parity |
