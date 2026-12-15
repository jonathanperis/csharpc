# 15 — Conformance corpus 2 (adversarial edge cases)

> **At a Glance** · `tests/conformance2/<area>/NNN_name.cs` — **258 adversarial programs** targeting C# spec
> corners and BCL edge cases where silent miscompilations hide.
> - **Current CI status:** **258 / 258 (100 %)** passing on Linux (`x86-64`, `arm64`) and `wasm32-wasi`;
>   `tests/conformance2/known-failures.txt` is empty.
> - **Run locally:** `tests/conformance2.sh -j 4` (`CONF_CORPUS=conformance2`; same flags as
>   `tests/conformance.sh`, `--regen` from `.NET 11`).

## Methodology & results

Every program tests one edge case against real `.NET 11` recordings. Triage prioritizes silent wrong outputs
first (each receiving a regression sample in `tests/samples/`), then explicit diagnostics.

| Stage | Programs | Passing | Notes |
|---|---:|---:|---|
| Initial run (`241` compiled under `.NET`; `17` fixed) | 241 | 190 (78.8 %) | Caught **14 silent wrong-output bugs** |
| After bug fixes + delegate thunks | 258 | 257 (99.6 %) | Only `exceptions/003_filter_side_effect_order` remained |
| Current `main` (filter pass fix, [04-runtime.md](04-runtime.md#exceptions-and-stack-traces)) | **258** | **258 (100 %)** | CI-gated with empty `known-failures.txt` |

Covered areas: `evalorder`, `overloads`, `conversions`, `interpolation`, `switches`, `structs`, `boxing`,
`dispatch`, `interfaces`, `generics`, `generics2`, `exceptions`, `closures`, `lambdas2`, `iterators`, `async`,
`linq`, `records`, `tuples`, `nullable`, `strings`, `formatting`, `collections`, `spans`, `operators`,
`misc`, `misc2`, `patterns`, `members`, `numerics`, `inheritance`, `initializers`.

## Intentional deviations (documented)

- **Static initialization:** Lazy per-type CoreCLR triggers; only side-effect-free constant initializers run
  eagerly at startup ([03-lowering.md](03-lowering.md#static-initialization)).
- **Culture:** Follows host culture like `.NET` ([19-globalization.md](19-globalization.md)); tests pin
  invariant culture.
- **Reflection:** Closed-world compile-time metadata ([ADR 0018](adr/0018-reflection-metadata.md)); generic
  `FullName` is assembly-qualified ([12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection)).
- **Threading:** Semantics follow [14-threading.md](14-threading.md).

<details>
<summary>Fixed edge-case bugs and corelib merge notes (samples 140–179)</summary>

| Bug fixed | Regression sample |
|---|---|
| `c[i++] += v` evaluated indexer args twice | `140_indexer_compound_eval_once` |
| Mutating call on `in` / `ref readonly` struct missed defensive copy | `141_in_param_defensive_copy` |
| `long.MaxValue.ToString("N0")` routed via `double`; `-0.0` lost sign in `G17`/`E` | `142_numeric_format_exact_integers` |
| Custom numeric formats ignored quoted literals, `\`, `,` scaling, interleaving | `143_custom_format_literals_scaling` |
| Negative currency used `¤-3` instead of invariant `(¤3)` | `144_currency_negative_pattern` |
| Generic `Type.Name` printed `Int32]`; `typeof(List<string>)` dropped type args | `145_generic_type_names` |
| Interface static field initializers never ran | `146_interface_static_initializers` |
| `x is IComparable` / `IEnumerable<int>` was false on boxed primitives/strings/arrays | `147_is_interface_on_builtins` |
| `char.IsDigit`/`IsUpper`/casing beyond Latin-1 wrong | `148_unicode_char_classes` |
| Runtime `ArgumentOutOfRangeException` dropped `ParamName` | `149_argument_exception_paramname` |
| `"x".Replace("", "y")` threw `ArgumentNullException` instead of `ArgumentException` | `177_replace_empty_argument_exception` |
| Different tuple arrays shared one MT keyed by `System.ValueTuple`2[]` | `178_tuple_array_method_tables` |
| `CreateSaturating` truncation; `N++` on interface property in DIM crashed | `179_conformance2_merge_fixes` |

**Other edge-case additions & corelib merge:** When formatting/parsing and strings moved from C
(`strings2.c`) to the C# corelib — and later mostly to framework IL
([ADR 0023](adr/0023-framework-il-first.md)) — the formatting/Unicode fixes carried over cleanly. Also
added: closed-world generic virtual dispatch, static abstract interface properties, tuple/nullable equality
& boxing, nested tuple deconstruction, user `++`/`--`, `sizeof(T)` in generics, `list[^1]` indexing,
`StringBuilder` interpolation, generic variance on builtins, `Delegate.GetInvocationList`,
`Environment.ExitCode`, `MemoryExtensions.Min`/`Max`, substitution-aware generic spans, and two-pass
exception filter execution before inner `finally` blocks.

</details>
