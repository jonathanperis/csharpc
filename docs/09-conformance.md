# 09 — Conformance: measuring "every C# feature works"

> **At a Glance** · `tests/conformance/<area>/<NNN_name>.cs` — **195 single-feature programs across 20 areas**
> verified byte-identically against `.NET 11`.
> - **Current CI status:** **195 / 195 (100 %)** passing across every `test (<platform>)` gate ([05-testing.md](05-testing.md)).

## Corpus & running

```sh
tests/conformance.sh                # build Release, run 195, summarize
tests/conformance.sh -j 8 linq      # parallel with area/path filter
tests/conformance.sh --opt -O0 -v   # unoptimized + diffs/diagnostics
tests/conformance.sh --regen        # re-record .expected from dotnet run
```

A program passes only when stdout and exit code are byte-identical to `.NET`. Per-run outputs go to
`tests/conformance/results.json` and `tests/conformance/results.md`.

**Area breakdown (20 areas, 195 / 195 passing):** `types` (25), `expressions` (20), `members` (18), `classes`
(15), `bcl` (12), `statements` (12), `lexical` (10), `exceptions` (10), `interfaces` (9), `generics` (8),
`collections` (8), `patterns` (8), `lambdas` (6), `linq` (6), `programs` (6), `delegates` (5), `formatting`
(5), `localfunctions` (4), `iterators` (4), `async` (4).

## Reading a failure

`tests/conformance/results.md` normalizes user symbols (`*`) and generics (`List<>`) and ranks failure
causes (`CSLLVM0001`, `CSLLVM0002`, crashes, diffs).

Because csharpc reports the first unsupported construct per method, fixing one reason can expose another
inside the same method; output mismatches (silent differences) always outrank compile diagnostics. See also
[15-conformance2.md](15-conformance2.md) (`258` edge cases) and [18-compatibility.md](18-compatibility.md).
