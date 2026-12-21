# ADR 0017 — Runtime boundary between C# and C

- **State:** Active (`src/Csharpc/corelib/`, `src/runtime/`)
- **Summary:** Library logic runs in C# corelib and framework IL, while GC, unwinding, threads, OS boundaries, and ICU shims remain in a compact C11 runtime floor (`src/runtime/`).
- **Related:** [04-runtime.md](../04-runtime.md#the-c--c-boundary), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0023](0023-framework-il-first.md), [ADR 0024](0024-runtime-boundary.md)

## Rationale

The compiler targets NativeAOT parity with security, speed, and binary size ahead of language purity. Ordinary C# and sliced framework IL give type safety, cross-module inlining, and .NET semantics for library code, while low-level runtime subsystems rely on raw memory, unwinding, OS threads, and platform ABIs where managed invariants do not hold or C measures faster and safer.

## Current Design

Current source footprint across the runtime layers:

| Layer | Location | Footprint | Contents |
|---|---|---|---|
| **Managed library** | `src/Csharpc/corelib/**/*.cs` + sliced framework IL | `212` files / `61,448` lines (`~61.4k`) | Contracts, shadows, collections, `System.Number`, reflection readers, `Dynamic/`, `Globalization/`, OS interop wrappers |
| **Native runtime floor** | `src/runtime/*.{c,h}` (excl. `globalization/`) | `22,863` lines (`~22.9k`) | GC (`gc.c`), unwinding (`eh.c`), threads/sync/IOCP/scheduler (`threads.c`, `async.c`, `iocp.c`), startup/ABI (`csrt.c`, `csrt.h`), type/event primitives (`type.c`, `events.c`) |
| **Globalization shim** | `src/runtime/globalization/*.{c,h}` | `6,270` lines (`~6.3k`) | Platform ICU/locale/timezone PAL shims |

- **Policy:** Speed and safety outrank C-free purity. New library logic belongs in C# corelib or framework IL; C stays wherever it is the right tool for GC, unwinding, threading, OS boundaries, or measured performance.
- **Single ABI (`src/runtime/csrt.h`):** Defines the object, string, array, and method-table layout shared across C and mirrored by compiler codegen (`TypeMapper`, `ModuleCodeGen`).

## Trade-offs

| Option | Outcome | Reason |
|---|---|---|
| **C# / IL libraries over a C11 floor** | **Chosen** | Safe, LTO-optimizable library code with full NativeAOT parity and fast, deterministic GC/EH/OS layers |
| C-free runtime rewrite | Rejected | Adds restricted-C# compiler complexity with no security, speed, or parity gain |
| Expanding C runtime with BCL logic | Rejected | Loses type safety, framework IL parity, and cross-module C# inlining |
