# ADR 0005 — Exception Handling

- **State:** Active (`src/runtime/eh.c`, `src/Csharpc/CodeGen/FunctionCodeGen.Filters.cs`, `src/Csharpc/Wasm/ExnRefLowering.cs`, `src/Csharpc/Wasm/ExceptionLowering.cs`)
- **Summary:** Native targets use LLVM `invoke`/`landingpad`/`resume` backed by `csrt_personality` for two-phase C# exception semantics; WebAssembly uses finalized `exnref` Wasm EH on LLVM 20+ with an automatic pending-exception polling fallback on LLVM 18–19.
- **Related:** [04-runtime.md](../04-runtime.md#exceptions-and-stack-traces), [ADR 0011](0011-wasm32.md), [ADR 0012](0012-stack-traces.md)

## Rationale

C# exceptions require typed `catch` matching over CLR inheritance hierarchies, two-phase `when` filters that execute before inner `finally` unwinding, `finally` cleanup on normal and exceptional exits, and zero branch overhead on the non-throwing native path.

## Current Design

- **Native object & unwind model (`src/runtime/eh.c`):** Managed exceptions are ordinary GC objects (`csrt_Exception`) wrapped in a `csrt_Throw` carrying an `_Unwind_Exception` header; `throw` calls `_Unwind_RaiseException`.
- **Two-phase personality (`csrt_personality`):** Protected calls emit LLVM `invoke` to a `landingpad` carrying LSDA metadata in `.gcc_except_table` with method-table pointers as type-info. The search phase records observable stack-trace sites ([ADR 0012](0012-stack-traces.md)), matches catch clauses against the thrown object's base chain, and evaluates `when` filter funclets; the cleanup phase runs `finally` cleanups and resumes via `_Unwind_Resume`. Unhandled exceptions force-unwind `finally` blocks, print the formatted exception, and call `abort()`.
- **Target matrix:**
  - **Linux, Android, macOS:** Direct Itanium ABI `_Unwind_Reason_Code csrt_personality`.
  - **Windows (LLVM-MinGW `x86_64-w64-windows-gnu`):** SEH `EXCEPTION_DISPOSITION csrt_personality` over `.pdata`/`.xdata`, delegating to `_GCC_specific_handler` after verifying frame ownership (`win32_frame_uses_csrt_personality`).
  - **WebAssembly (`wasm32-wasip1`, `wasm32-wasip2`):** `src/Csharpc/Wasm/ExnRefLowering.cs` (default on LLVM 20+) keeps Itanium IR through optimization and lowers landing pads to finalized `exnref` funclet stubs (`try_table` + `throw`); `src/Csharpc/Wasm/ExceptionLowering.cs` falls back to `csrt_pending_exception` polling on LLVM 18–19 or when `CSHARPC_WASM_EH=polling` is set ([ADR 0011](0011-wasm32.md)).

## Trade-offs

- **Zero non-throwing native and Wasm (`exnref`) cost:** Normal execution pays no per-call branches on native targets or LLVM 20+ WebAssembly, and stack traces are collected only when observable ([ADR 0012](0012-stack-traces.md)).
- **Alternatives rejected:** `setjmp`/`longjmp` (taxes every `try` entry and breaks two-phase filters); error-code returns on native targets (adds branches and ABI rewrites; retained only as the LLVM 18–19 / opt-in Wasm polling fallback); C++ `__gxx_personality_v0` (couples the runtime to C++ RTTI instead of CLR method tables).
