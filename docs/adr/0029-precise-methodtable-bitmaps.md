# ADR 0029 — Precise `MethodTable` pointer bitmaps, THP arena, and expanded stack allocation

- **State:** Active (default-on on 64-bit targets; graceful fallback elsewhere)
- **Summary:** Repurposes `csrt_MethodTable.reserved` as a zero-overhead reference-field bitmap (`CSRT_MT_REF_BITMAP`), adds bounded 1D reference-array scanning, advises Linux `MADV_HUGEPAGE` on large GC arena segments, and expands `HeapToStack` escape analysis to cover `select`-merged objects and small primitive arrays.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0020](0020-concurrent-marking.md), [runtime.md](../runtime.md#gc)

## Rationale

Previously, the conservative mark loop scanned every pointer-sized word in any object without `CSRT_MT_NO_REFERENCES`, wasting cache bandwidth on scalar fields (ints, doubles, structs) mixed with object references. Growing `csrt_MethodTable` would increase binary size and touch ABI offsets; reusing the existing 32-bit `reserved` field (unused on non-array class/boxed method tables) stores a precise bitmap with zero bytes of metadata growth. Similarly, heap-allocating short-lived primitive arrays and `select`-merged non-escaping objects creates avoidable GC pressure.

## Current Design

- **`CSRT_MT_REF_BITMAP` (`src/runtime/csrt.h`, `CodeGen/ModuleCodeGen.VTables.cs`, `src/runtime/gc.c`):** Non-array types carrying both references and scalars set `CSRT_MT_REF_BITMAP` and record a pointer-slot bitmask in `MethodTable.reserved` (accumulated in a local before writing the `out` parameter so early `false` returns leave `reserved == 0`). When set, the GC mark loop skips every zero bit instead of reading scalar words.
- **Bounded 1D reference-array scan (`src/runtime/gc.c`):** Caps scan range to the array's live element region rather than trailing slack words.
- **Linux `MADV_HUGEPAGE` (`src/runtime/gc.c`):** Advises 2 MiB-aligned GC arena chunks with `MADV_HUGEPAGE` when supported, leaving small heaps (`AnonHugePages: 0 kB`) untouched and avoiding idle RSS regressions.
- **Expanded `HeapToStack` (`CodeGen/HeapToStack.cs`):** Promotes non-escaping `select`-merged allocations and small fixed-size primitive arrays onto the stack. `CheckWrapper` only invokes `LLVMReplaceAllUsesWith` when the original allocation function is a declaration or `External` with a matching function type (avoiding `ccc`/`fastcc` mismatches under single-module Runtime LTO while still removing trampolines under `--no-runtime-lto`, `--sanitize`, and `ParallelOptimize`).

## Trade-offs

- **Rejected — enlarging `csrt_MethodTable` to add a 64-bit bitmap:** Would add 8 bytes to every method table in every binary. Reusing `reserved` covers typical objects with `0 B` MT growth and falls back to full conservative scanning for oversized layouts.
- **Rejected — enabling `--gc-nursery` by default:** Earlier evaluation regressed throughput (`20.6%–59.7%`), pauses (`2.8×–10.3×`), and binary size (`+41 KiB`). It remains opt-in.
- **Accepted costs:** Slightly more logic in `ModuleCodeGen.VTables.cs` and `HeapToStack.cs`, bounded by existing size budgets and verified across `CSRT_GC_STRESS=1`, `--gc-nursery`, and `--gc-concurrent`.

## Verification Summary

- Isolated microbenchmark (`p3a_micro`, 7-round interleaved): `bitmap_gc_25_ms` `187.27 -> 82.56 ms` (`2.27×` med / `2.38×` min; `CSRT_GC_STATS` total GC `196.3 -> 94.2 ms`), `h2s_arr_4M_ms` `173.25 -> 11.56 ms` (`14.99×`, `gc_delta 23 -> 0`), `h2s_select_8M_ms` `105.65 -> 21.07 ms` (`5.01×`, `gc_delta 13 -> 0`).
- `benchmarks/programs/`: `exprtree` `1.11×` med (`-4,096 B`), `wordfreq` `1.11×` med, `strbuild` `1.15×` med (`-4,096 B`), `binarytrees` `1.04×` min.
- `tests/samples/2053_gc_bitmaps_and_stack_arrays.cs` across `--all-opts`, `--via-il`, `CSRT_GC_STRESS=1`, `wasm32-wasip1`, `--gc-nursery -O2`, `--gc-concurrent -O2`; `tests/size.sh` (`16/16` + full checksec). Merged via PR #1200 (`897e19c3`).
