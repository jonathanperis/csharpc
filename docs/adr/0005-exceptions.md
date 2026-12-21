# ADR 0005 — Exception Handling

- **State:** Active (`src/runtime/eh.c`, `src/Csharpc/CodeGen/FunctionCodeGen.Filters.cs`, `src/Csharpc/Wasm/ExceptionLowering.cs`)
- **Summary:** Native targets use LLVM `invoke`/`landingpad`/`resume` backed by `csrt_personality` for two-phase C# exception semantics, while `wasm32-wasip1` lowers exceptions to explicit pending-exception checks.
- **Related:** [04-runtime.md](../04-runtime.md#exceptions-and-stack-traces), [ADR 0011](0011-wasm32.md), [ADR 0012](0012-stack-traces.md)

## Rationale

C# exceptions require typed `catch` matching over CLR inheritance hierarchies, two-phase `when` filters that execute before inner `finally` unwinding, `finally` cleanup on normal and exceptional exits, and zero branch overhead on the non-throwing native path.

## Current Design

- **Native object & unwind model (`src/runtime/eh.c`):** Managed exceptions are ordinary GC objects (`csrt_Exception`) wrapped in a `csrt_Throw` carrying an `_Unwind_Exception` header; `throw` calls `_Unwind_RaiseException`.
- **Two-phase personality (`csrt_personality`):** Protected calls emit LLVM `invoke` to a `landingpad` carrying LSDA metadata in `.gcc_except_table` with method-table pointers as type-info. The search phase records observable stack-trace sites ([ADR 0012](0012-stack-traces.md)), matches catch clauses against the thrown object's base chain, and evaluates `when` filter funclets; the cleanup phase runs `finally` cleanups and resumes via `_Unwind_Resume`. Unhandled exceptions force-unwind `finally` blocks, print the formatted exception, and call `abort()`.
- **Target matrix:**
  - **Linux, Android, macOS:** Direct Itanium ABI `_Unwind_Reason_Code csrt_personality`.
  - **Windows (LLVM-MinGW `x86_64-w64-windows-gnu`):** SEH `EXCEPTION_DISPOSITION csrt_personality` over `.pdata`/`.xdata`, delegating to `_GCC_specific_handler` after verifying frame ownership (`win32_frame_uses_csrt_personality`).
  - **WebAssembly (`wasm32-wasip1`):** `src/Csharpc/Wasm/ExceptionLowering.cs` rewrites `invoke`/`landingpad` into checks on `csrt_pending_exception` ([ADR 0011](0011-wasm32.md)).

## Trade-offs

- **Zero non-throwing native cost:** Normal execution pays no per-call branches, and stack traces are collected only when observable ([ADR 0012](0012-stack-traces.md)).
- **Alternatives rejected:** `setjmp`/`longjmp` (taxes every `try` entry and breaks two-phase filters); error-code returns on native targets (adds branches and ABI rewrites; used only as the wasm32 pass); C++ `__gxx_personality_v0` (couples the runtime to C++ RTTI instead of CLR method tables).
