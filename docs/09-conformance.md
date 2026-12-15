# 09 — Conformance: measuring "every C# feature works"

> **At a Glance** · `tests/conformance/<area>/<NNN_name>.cs` — **195 single-feature programs across 20 areas**
> measuring language and everyday BCL coverage.
> - **Current CI status:** **195 / 195 (100 %)** passing on every `test (<platform>)` gate
>   ([05-testing.md](05-testing.md)); zero silent wrong outputs allowed.
> - **Run locally:** `tests/conformance.sh -j 4` (`--opt -O0`, `-v <area>`, `--regen` from `.NET 11`).

## The corpus & running it

Every program is deterministic (no randomness, wall-clock time, hash codes, or culture-sensitive output) and
checked against `.NET 11` recordings (`tests/conformance.sh --regen` runs `dotnet run`, filters build
warnings, and records stdout + nonzero exit codes):

```sh
tests/conformance.sh                # build Release, compile + run all 195, summarize
tests/conformance.sh -j 8 linq      # parallel with area/path filter
tests/conformance.sh --opt -O0 -v   # unoptimized + failure diffs/diagnostics
```

A program passes only when stdout and exit code are byte-identical to `.NET`. Results write to
`tests/conformance/results.json` and `tests/conformance/results.md` ([Reading a failure](#reading-a-failure)).

## Current results

All **195 / 195 (100 %)** programs pass in CI; regressions block merges.

<details>
<summary>All 20 conformance areas (195 / 195 passing)</summary>

| Area | Programs | What it covers |
|---|---:|---|
| `lexical` | 10 | integer/real/char literals, digit separators, verbatim/raw/UTF-8 strings, preprocessor |
| `types` | 25 | primitives, `decimal`, `nint`, enums/`[Flags]`, `Nullable<T>`, 1D/multi/jagged arrays, tuples, records, structs, `ref struct`/`Span<T>`, boxing |
| `classes` | 15 | fields, ctors/chaining, inheritance, virtual/abstract/sealed/`new`, static/nested/partial types, finalizers, primary ctors |
| `members` | 18 | properties (`init`/`required`/`field`), indexers, static ctors, operators, conversions, C# 14 extension members, `ref`/`out`/`in`, `params` spans, generic math |
| `interfaces` | 9 | dispatch, multiple/explicit impl, default methods, static abstract members, `IComparable<T>`, `IDisposable`, `IEnumerable<T>` |
| `generics` | 8 | generic classes/methods/structs, constraints, nested instantiations, variance, generic interfaces, per-instantiation statics |
| `delegates` | 5 | `Func`/`Action`, custom delegates, multicast, events, method groups |
| `lambdas` | 6 | closures, loop-capture semantics, higher-order functions, static and natural-type lambdas |
| `localfunctions` | 4 | capturing and generic local functions |
| `statements` | 12 | loops, `goto`, `switch` (patterns, `goto case`, strings), `checked`, `lock` (`System.Threading.Lock`), `unsafe`/pointers/`stackalloc`/`fixed`, `using` |
| `expressions` | 20 | precedence, `?.`/`??`/`??=`, `ref` conditionals, `nameof`/`typeof`/`sizeof`, `Index`/`Range`, collection expressions, `with`, interpolation |
| `patterns` | 8 | type, relational/logical, property, positional, list, tuple, `is not null`, `when` guards |
| `exceptions` | 10 | try/catch/finally, filters, rethrow, inner exceptions, runtime exceptions, unhandled exit `134` |
| `iterators` | 4 | `yield return`/`yield break`, lazy pipelines, iterator `finally` |
| `async` | 4 | `async Main`, `Task.WhenAll`, `ValueTask`, async exceptions, `IAsyncEnumerable` |
| `linq` | 6 | method and query syntax, grouping/ordering, joins, `ToDictionary`, `Aggregate`/`Distinct`/`Zip`/`Chunk`, `SelectMany`/`let` |
| `formatting` | 5 | standard and custom numeric format strings, composite formatting, alignment, round-trip `double` |
| `collections` | 8 | `List`, `Dictionary`, `HashSet`, `Queue`/`Stack`, `SortedDictionary`/`SortedSet`/`LinkedList`, `PriorityQueue`, `Array` helpers |
| `bcl` | 12 | `StringBuilder`, strings, `Math`, `Span`/`Memory`, `Console`, `Environment`, `DateTime`/`TimeSpan`, `GC`, `Convert`, `BitOperations`, `BigInteger`, `Tuple` |
| `programs` | 6 | end-to-end mini apps (sorting, linked lists, decimal bank simulation, struct matrices, LINQ word count, enum FSM) |

</details>

## Reading a failure

`tests/conformance/results.md` normalizes user symbols (`*`) and generics (`List<>`) and ranks failure
causes (`CSLLVM0001`, `CSLLVM0002`, crashes, diffs). Because csharpc stops at the first unsupported construct
per method, fixing one reason can expose another inside the same method. Output mismatches (silent
differences) always outrank compile-time diagnostics.

See also: [15-conformance2.md](15-conformance2.md) (258 adversarial edge cases) and
[18-compatibility.md](18-compatibility.md) (Microsoft compatibility corpus and IL surveys).
