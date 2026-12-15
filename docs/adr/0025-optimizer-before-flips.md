# ADR 0025 — Optimize compiler before CoreLib flips

- **Status:** Accepted and implemented (2026-11-10; Phases 1–3, `#310`, `#320`, and
  [ADR 0026](0026-shared-generics.md) complete on `main`)
- **TL;DR:** Pause new large CoreLib flips until shared generics, devirtualization, inlining hints, and
  feature-switch folding catch up to NativeAOT, keeping NativeAOT as the benchmark baseline.
- **Related:** [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0023](0023-framework-il-first.md),
  [ADR 0024](0024-runtime-boundary.md), [ADR 0026](0026-shared-generics.md),
  [03-lowering.md](../03-lowering.md#generics), [21-ownership.md](../21-ownership.md)

## Why

Upstream .NET IL is tuned for NativeAOT (`ILCompiler`), which shares canonical generics, honors
`AggressiveInlining`/`NoInlining`, and folds feature switches. Early [ADR 0023](0023-framework-il-first.md)
flips paid heavily for compiler gaps:

| Flip | Cost measured vs old C# shadow |
|---|---|
| `List<T>` | `Add` `+33 %` instructions (`NoInlining` `AddWithResize` blocks field promotion) |
| `StringBuilder` | `Append(string)` `+99 %`, interpolated append `+75 %` (`memmove` call overhead) |
| `System.Text.Json` | Reflection serializer `18x` binary size, `~12x` compile CPU |
| `System.Linq` | Per-element iterator expansion exhausted 16 GB CI runner on `-O0` self-compile (`#290`) |

## Decision

1. **Three-phase sequence:**
   - **Phase 1:** Finish in-flight flips (`JSON`, `ComponentModel`, `StringBuilder`, `Memory`, `Random`, `SR`
     literals, `Net.Primitives`, `memmove`) before starting new large CoreLib flips.
   - **Phase 2 (compiler catch-up):** Implement canonical shared generics for reference types
     ([ADR 0026](0026-shared-generics.md)), whole-program devirtualization/sealed analysis, `AggressiveInlining`
     / `NoInlining` handling, feature-switch folding, and self-compile memory headroom.
   - **Phase 3:** Resume remaining flips (culture, formatting, `DateTime`, text/encodings) against NativeAOT.
2. **NativeAOT as yardstick:** Every `docs/il-first/<library>.md` row measures NativeAOT size, compile CPU,
   and speed beside shadow/IL numbers (`tools/il-first/measure-aot.sh`).
3. **Observable defaults (`#290`, `#320`):** Match .NET's `UseSizeOptimizedLinq` per app mode (`true` for
   single-file apps, `PublishAot`, and csharpc's self-compile; `false` for normal projects) and match
   NativeAOT's `JsonSerializer.IsReflectionEnabledByDefault = false` ([12-corelib.md](../12-corelib.md#systemtextjson)).
4. **Parallel-friendly tracking (`#333`, `#303`):** Split shared files per library
   (`tests/size/budgets/<program>.txt`, `docs/il-first/<library>.md`, `src/Csharpc/upstream-types/<library>.txt`,
   git-ignored `ownership.tsv`) and require `Bootstrap` checks on every `src/**` PR.

## Trade-offs & alternatives

- **Temporary pause on corelib shrinkage:** Growing the compiler before deleting the remaining ~50k CoreLib
  lines matches Boundary A ([ADR 0024](0024-runtime-boundary.md)) and prevented culture/text flips from
  compounding 18x size and OOM failures.
- **Reflection JSON opt-in vs default-on:** Disabling reflection-based `System.Text.Json` by default avoids
  18x size overhead while preserving exact NativeAOT parity.
