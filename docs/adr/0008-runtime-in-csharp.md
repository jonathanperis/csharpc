# ADR 0008 — Move library code to C# corelib

- **Status:** Implemented (M2); largely superseded for BCL surface by [ADR 0023](0023-framework-il-first.md) and clarified by [ADR 0017](0017-runtime-tiers.md).
- **TL;DR:** Library algorithms moved from C (`csrt`) into bounds-checked C# in `src/Csharpc/corelib/` — and later into .NET's own framework IL — leaving only GC, unwinding, threads, and OS boundaries in C.
- **Related:** [ADR 0007](0007-runtime-in-c-first.md), [ADR 0017](0017-runtime-tiers.md), [ADR 0023](0023-framework-il-first.md), [12-corelib.md](../12-corelib.md)

## Why

Keeping formatting, parsing, string routines, and `decimal`/`BigInteger` in C (`src/runtime/`) made them opaque to LLVM optimization, relied on fixed C buffers, and diverged from .NET semantics (`printf`/`strtod` rounding, thresholds, and overflow messages).

## Decision

- **Current reality:** Most BCL libraries (`System.Text.Json`, `Regex`, formatting, parsing, `Decimal`, `BigInteger`, collections) now compile straight from .NET's framework IL ([ADR 0023](0023-framework-il-first.md)), deleting earlier C# shadow implementations once flipped.
- **What stays in C (`src/runtime/`):** Low-level native subsystems: GC/allocator, `csrt_personality` unwinding, OS threads and sync, async scheduler core, console/OS syscalls, and type-system dispatch primitives ([ADR 0017](0017-runtime-tiers.md)).
- **What stays in `src/Csharpc/corelib/`:** The runtime-contract layer (`CoreLibRuntime`, `[ShadowInstance]`, `[RuntimeExport]`, `CoreIntrinsics`), OS interop shims, and remaining CoreLib pieces compiled on demand and dead-stripped with the user program.

## Trade-offs & alternatives

- **Exact semantics & specialization:** Managed library code lowers into the same LLVM module, enabling constant folding, inlining, bounds checking, and dead-stripping.
- **Compile-time & language subset limits:** Lowering managed library code per program adds front-end work (later mitigated by precompiled corelib IL, [ADR 0015](0015-corelib-il.md)), and corelib sources avoid `unsafe` where user flags disable it.
- **Alternatives rejected:** Fixing C `printf`/`strtod` edge cases in `csrt` (keeps fixed-buffer risks and optimizer opacity); compiling unmodified `System.Private.CoreLib` from source (too tightly coupled to CoreCLR internals — solved later via selective framework-IL slicing in [ADR 0023](0023-framework-il-first.md)).

<details><summary>Implementation details & history</summary>

- **C-to-C# mechanisms (`CodeGen/CoreLibRuntime.cs`):** `CoreLibRuntime` redirected former C entry points (`csrt_format_f64`) to C# corelib methods; `[ShadowInstance]` implemented BCL instance methods via static receiver helpers; `[RuntimeExport("csrt_symbol", "trigger")]` allowed C vtables (e.g., boxed `double.ToString`) to call C# lazily without linking formatters into programs that never box those types.
- **Original M2 impact:** Shrank `src/runtime` from `7,286` to `4,727` C lines while porting `Number` formatting/parsing, `BigNum`, `StringOps`, `StringBuilder`, `Decimal`, `BigInteger`, and `DateTime`/`TimeSpan` before their later `ADR 0023` framework-IL flips.

</details>
