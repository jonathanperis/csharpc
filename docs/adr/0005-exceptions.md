# ADR 0005 — Exception handling

- **Status:** Accepted & implemented (Itanium zero-cost EH on native targets; explicit propagation on wasm32).
- **TL;DR:** Native targets use LLVM `invoke`/`landingpad`/`resume` with a small C personality routine (`csrt_personality`) for two-phase C# filter semantics.
- **Related:** [04-runtime.md](../04-runtime.md#exceptions-and-stack-traces), [ADR 0011](0011-wasm32.md), [ADR 0012](0012-stack-traces.md)

## Why

C# exceptions require typed `catch` matching, two-phase `when` filters that execute before inner `finally` unwinding, `finally` cleanup on normal and exceptional exits, and zero overhead on the non-throwing path.

## Decision

- **Zero-cost Itanium EH (`src/runtime/eh.c`):** Managed exception objects wrap an `_Unwind_Exception` header; `throw` calls `csrt_throw` -> `_Unwind_RaiseException`.
- **Two-phase personality (`csrt_personality`):** Protected calls use LLVM `invoke` to a `landingpad` carrying LSDA type/filter metadata. Phase 1 matches catch clauses via `csrt_isinst_class` and invokes filter funclets; phase 2 runs `finally` cleanups and resumes via `_Unwind_Resume`.
- **Target portability:** Linux, macOS, and Windows (LLVM-MinGW `x86_64-w64-windows-gnu` riding on SEH `.pdata`/`.xdata`) share this `invoke`/`landingpad` lowering. WebAssembly lowers the same IR into explicit error-flag checks via `Wasm/ExceptionLowering.cs` ([ADR 0011](0011-wasm32.md)).

## Trade-offs & alternatives

- **Zero non-throwing overhead:** Normal execution pays no per-call branches; stack traces are recorded only when observable ([ADR 0012](0012-stack-traces.md)).
- **Alternatives rejected:** `setjmp`/`longjmp` (taxes every `try` entry and breaks two-phase filters); error-code returns everywhere (adds branches and ABI rewrites on native targets; kept only as the wasm32 whole-module pass); C++ `__gxx_personality_v0` (couples runtime to `libstdc++`/`libc++` RTTI instead of CLR method tables).
