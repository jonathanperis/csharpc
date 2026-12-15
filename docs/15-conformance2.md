# 15 — Conformance corpus 2 (adversarial edge cases)

> **At a Glance** · `tests/conformance2/<area>/NNN_name.cs` — **258 adversarial programs** targeting C# spec
> corners and BCL edge cases where silent miscompilations hide.
> - **Current CI status:** **258 / 258 (100 %)** passing on Linux (`x86-64`, `arm64`) and `wasm32-wasi`;
>   `tests/conformance2/known-failures.txt` is empty.
> - **Run locally:** `tests/conformance2.sh -j 4` (`--opt -O0`, `-v <area>`, `--regen` from `.NET 11`).

## Results & progression

| Stage | Programs | Passing | Notes |
|---|---:|---:|---|
| Initial run (`241` compiled under `.NET`; `17` fixed) | 241 | 190 (78.8 %) | Caught **14 silent wrong-output bugs** |
| After bug fixes + delegate thunks | 258 | 257 (99.6 %) | Regression samples `140–149`, `177–179` recorded |
| Current `main` (two-pass exception filters, [04-runtime.md](04-runtime.md#exceptions-and-stack-traces)) | **258** | **258 (100 %)** | CI-gated with empty `known-failures.txt` |

Covers 32 areas (`evalorder`, `overloads`, `conversions`, `interpolation`, `switches`, `structs`, `boxing`,
`dispatch`, `interfaces`, `generics`, `generics2`, `exceptions`, `closures`, `lambdas2`, `iterators`, `async`,
`linq`, `records`, `tuples`, `nullable`, `strings`, `formatting`, `collections`, `spans`, `operators`,
`misc`, `misc2`, `patterns`, `members`, `numerics`, `inheritance`, `initializers`).

## Intentional deviations (documented)

- **Static initialization:** Lazy per-type CoreCLR triggers; only side-effect-free constants run eagerly
  ([03-lowering.md](03-lowering.md#static-initialization)).
- **Culture:** Follows host culture ([19-globalization.md](19-globalization.md)); tests pin invariant
  culture.
- **Reflection:** Closed-world compile-time metadata ([ADR 0018](adr/0018-reflection-metadata.md)); generic
  `FullName` is assembly-qualified ([12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection)).
- **Threading:** Semantics follow [14-threading.md](14-threading.md).
