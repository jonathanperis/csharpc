# 11 — BCL value types, Type objects and library helpers

**At a Glance:** Core BCL value types, `System.Type` identity objects, and sorting/math helpers combine direct LLVM lowering, C# corelib implementations, thin `src/runtime/` tables, and .NET Framework IL ([ADR 0023](adr/0023-framework-il-first.md)). Differential samples: `tests/samples/80_decimal.cs`–`86_biginteger.cs`.

| Area | Representation / Origin | Key Files |
|---|---|---|
| **Dispatch** | `Intrinsics` -> `BclValueTypes.TryGetRaw` -> `TryGet` | `CodeGen/BclValueTypes.cs`, `FunctionCodeGen.Bcl.cs` |
| **`System.Decimal`** | `{ i32 flags, i32 hi32, i64 lo64 }` (CLR layout) | `corelib/DecimalOps.cs`, `src/runtime/decimal.c` |
| **`TimeSpan`, `DateTime`, `Stopwatch`** | `i64` ticks / `_dateData`; `CLOCK_MONOTONIC` | `corelib/DateTimeOps.cs`, `src/runtime/datetime.c` |
| **`System.Type` & `Array.Sort`** | Canonical `.bss` MT objects; `IntrospectiveSort` | `src/runtime/type.c`, `bclmisc.c`, `corelib/ArrayExtras.cs` |
| **`BigInteger`, `System.Number`, `Convert`** | Compiled from .NET Framework / CoreLib IL | `System.Runtime.Numerics`, `upstream-types/*.txt` |

## Dispatch & value types

- **Member dispatch (`BclValueTypes.cs`):** Matches `Intrinsics.Key` (`"System.TimeSpan.FromMinutes(double)"`, `get_X`, `.ctor`, `op_X`) via `Intrinsics` -> `TryGetRaw` (`params ReadOnlySpan<T>`, 4+ arg `Format`/`WriteLine`, collection expressions) -> `TryGet` (properties, operators, devirtualized interfaces, static fields).
- **`System.Decimal` (`corelib/DecimalOps.cs`):** Arithmetic computes exact bignum intermediates rounded to 96 bits / scale `<= 28` (round-half-to-even; `%` matches `DecCalc.VarDecMod`; exact `OverflowException`/`DivideByZeroException`). `int`/`long`/`double` -> `decimal` are exact; `ToString()` keeps trailing scale zeros (`-0` unsigned), formats round half away from zero, and `GetHashCode` normalizes scale (`1.0m` == `1.00m`).
- **`TimeSpan` & `DateTime` (`corelib/DateTimeOps.cs`):** `TimeSpan` is `i64` ticks (`100 ns`); `DateTime` is 64-bit `_dateData` (62-bit ticks + 2-bit `Kind`, incl. `KindLocalAmbiguousDst = 3`; equality/ordering/hashing ignore `Kind` across boxes/records/tuples/structs).
  - Proleptic Gregorian math (years 1–9999, `AddDays(double)` split per .NET 7+); local time zones use libc `localtime_r`/`TZ` (skipped times take base offset; `ToUniversalTime` adds skipped offset; LMTs keep hours/minutes and clamp `+-14 h`; `DateTime` P/Invoke rejected).
  - Invariant formatting (`K`/`z` rules) + `CLOCK_MONOTONIC` `Stopwatch` (`Frequency = 1e9`).

## Type objects, sorting, and gaps

- **`System.Type` (`src/runtime/type.c`):** One canonical `Type` object per MT cached in GC-scanned `.bss` (`typeof(X) == obj.GetType()` is pointer equality; names derive from CLR MT name). Enums use boxed-enum MTs; 1-D arrays stamp element MTs (`CSRT_MT_NO_REFERENCES` skips primitive array GC scans). Full reflection uses compile-time metadata ([12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection), [ADR 0018](adr/0018-reflection-metadata.md)).
- **`BigInteger`, `Array.Sort`, collation & math:** `BigInteger` (`System.Runtime.Numerics`), `System.Number`, `Convert`, `StringBuilder`, and generic-math float predicates compile from IL. `Array.Sort` ports `ArraySortHelper<T>.IntrospectiveSort` (`bclmisc.c`) with per-type IR comparers (`NaN` first); culture collation dispatches to ICU (`CultureStrings.cs` / `csrt_string_compare_culture`, [19-globalization.md](19-globalization.md)); `BitOperations` lowers to `ctpop`/`ctlz`/`cttz`/`fshl`/`fshr`; `Math.Round` uses exact decimal expansion.
- **Known gaps:** Historical DST gaps in `DateTimeOps` local fallback use current base offset (`TimeZoneInfo` is CoreLib IL; `DateTimeOffset` omits binary serialization); `Array.Sort` on non-comparable reference arrays without `IComparer<T>` (`IComparer<T>` overloads live in `ArrayExtras.cs`).
