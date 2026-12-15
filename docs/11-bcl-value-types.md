# 11 — BCL value types, Type objects and library helpers

**At a Glance:** Core BCL value types, `System.Type` identity objects, and sorting/math primitives combine direct LLVM lowering (`BclValueTypes.cs`), C# corelib implementations (`DecimalOps.cs`, `DateTimeOps.cs`), thin runtime tables (`src/runtime/`), and .NET Framework IL (`System.Number`, `BigInteger`, `Convert`, `StringBuilder`; [ADR 0023](adr/0023-framework-il-first.md)). Verified via differential tests (`tests/samples/80_decimal.cs`–`86_biginteger.cs`).

| Area | Representation / Origin | Key Files |
|---|---|---|
| **Dispatch table** | `Intrinsics` -> `BclValueTypes.TryGetRaw` -> `TryGet` | `CodeGen/BclValueTypes.cs`, `FunctionCodeGen.Bcl.cs` |
| **`System.Decimal`** | `{ i32 flags, i32 hi32, i64 lo64 }` (CLR layout) | `corelib/DecimalOps.cs`, `src/runtime/decimal.c` |
| **`TimeSpan`, `DateTime`, `Stopwatch`** | `i64` ticks / `_dateData`; `CLOCK_MONOTONIC` | `corelib/DateTimeOps.cs`, `src/runtime/datetime.c`, CoreLib IL |
| **`System.Type` identity** | Canonical per-MT `.bss` object (`ptr` equality) | `src/runtime/type.c`, `CodeGen/ModuleCodeGen.Bcl.cs` |
| **`BigInteger`, `Convert`, `StringBuilder`** | Compiled from .NET Framework IL | `System.Runtime.Numerics` IL, `upstream-types/*.txt` |
| **`Array` helpers & sorting** | Ported `IntrospectiveSort` + IR comparers | `src/runtime/bclmisc.c`, `corelib/ArrayExtras.cs` |

## Member dispatch (`BclValueTypes.cs`)

Roslyn binds user code against real reference assemblies; lowering matches `Intrinsics.Key` strings (`"System.TimeSpan.FromMinutes(double)"`, `get_X`, `.ctor`, `op_X`) in priority order:

1. `Intrinsics` (LLVM intrinsics / `libm` / `csrt` calls).
2. `BclValueTypes.TryGetRaw` (unevaluated calls: `params ReadOnlySpan<T>` overloads, 4+ arg `string.Format`/`Console.WriteLine`, collection expressions).
3. `BclValueTypes.TryGet` (evaluated receiver/arguments, plus properties, operators, devirtualized interfaces, and static fields like `string.Empty`).

## `System.Decimal`

- **Layout & arithmetic (`corelib/DecimalOps.cs`):** CLR `{ i32 flags, i32 hi32, i64 lo64 }` (scale in bits 16–23, sign in bit 31). Arithmetic computes exact bignum intermediates and rounds to 96 bits / scale `<= 28` via round-half-to-even (`+`/`-` keep larger scale, `*` adds scales, `/` fits exact quotient up to 28 digits, `%` matches `DecCalc.VarDecMod`). Throws exact `OverflowException` / `DivideByZeroException`.
- **Conversions & formatting:** `int`/`long` -> `decimal` and `double` -> `decimal` are exact (.NET 11 exact expansion); `decimal` -> integer truncates and throws on overflow; `decimal` -> `double` rounds correctly. `ToString()` preserves scale trailing zeros (`1.50m` -> `"1.50"`), prints `-0` unsigned, and format specifiers (`F`/`N`/`E`/`P`/`C`/`G`/custom) round half away from zero. `GetHashCode` normalizes scale (`1.0m` == `1.00m`).

## `TimeSpan`, `DateTime`, `Stopwatch`

- **Representations:** `TimeSpan` is `i64` ticks (`100 ns`); `DateTime` is .NET's 64-bit `_dateData` (ticks in bits 0–61, `Kind` in bits 62–63: `Unspecified=0`, `Utc=1`, `Local=2`, `KindLocalAmbiguousDst=3`). Equality, comparison, and hashing ignore `Kind` (including boxed values, records, tuples, and struct fields).
- **Calendars & time zones (`corelib/DateTimeOps.cs`):** Proleptic Gregorian math (years 1–9999; `AddDays(double)` splits integral/fractional parts as in .NET 7+). Local zones resolve via libc `localtime_r` (`TZ` env var): skipped times use the base offset (`IsDaylightSavingTime() == false`); `ToUniversalTime()` treats Unspecified as Local and adds the offset on skipped times; `ToLocalTime()` treats Unspecified as UTC and tracks `KindLocalAmbiguousDst`; LMTs keep hours/minutes and clamp offsets to `+-14 h`. `DateTime` P/Invoke parameters/returns are rejected as unsupported.
- **Formatting & `Stopwatch`:** Invariant formats (`TimeSpan` `c`/`g`/`G`/custom; `DateTime` `d D f F g G M Y t T s u U o R`/custom including `K`/`z` rules) and culture-aware `NumberFormatInfo` / `DateTimeFormatInfo` ([19-globalization.md](19-globalization.md)). `Stopwatch` reads `CLOCK_MONOTONIC` with `Frequency = 1_000_000_000` (nanoseconds).

## `System.Type` (reflection-lite)

- **Canonical identity (`src/runtime/type.c`):** One `Type` object per method table cached in GC-scanned `.bss`, making `typeof(X) == obj.GetType()` a single pointer comparison. `Name`, `FullName`, and `Namespace` derive from the MT's CLR name (`"Program+Nested"`, `"System.Int32[]"`).
- **Method-table coverage:** Classes/structs reuse their MT, primitives use boxed MTs, enums get a boxed-enum MT (named `ToString`), uninstantiated library types get name-only MTs, and 1-D arrays stamp an element-typed MT (`CSRT_MT_NO_REFERENCES` skips GC scanning on reference-free arrays). Full member/attribute reflection uses compile-time metadata ([12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection), [ADR 0018](adr/0018-reflection-metadata.md)).

## `BigInteger`, `Array` helpers, and sorting

- **`BigInteger` & corelib IL:** `System.Numerics.BigInteger` (`System.Runtime.Numerics`), `System.Number` formatting/parsing (`upstream-types/System.Globalization.txt`, `corelib/NumberUpstream.cs`), `Convert` (`System.Convert.txt`), `StringBuilder` (`System.Text.StringBuilder.txt`), and generic-math float predicates (`System.Math.txt`) compile directly from .NET IL.
- **`Array` helpers & sorting:** `Reverse`/`Copy`/`Clear`/`Fill`/`IndexOf`/`Resize`/`BinarySearch`/`Empty` and predicate loops (`Exists`/`Find*`/`TrueForAll`/`ForEach`). `Array.Sort` ports .NET's `ArraySortHelper<T>.IntrospectiveSort` (`src/runtime/bclmisc.c`) with per-element-type IR comparers (`Comparer<T>.Default`, nulls first, NaN first for `double`), preserving .NET's exact equal-key order.
- **Culture-sensitive collation:** `string.Compare`, `Array.Sort`, `StringComparer.*Culture*`, and `CompareInfo` dispatch to ICU collators (`corelib/Globalization/CultureStrings.cs`, exported as `csrt_string_compare_culture`; [19-globalization.md](19-globalization.md)).
- **Other intrinsics:** `BitOperations` (`ctpop`/`ctlz`/`cttz`/`fshl`/`fshr`), `Math.Round(double, ..., MidpointRounding)` on exact decimal expansion, `Environment.*`, `object.ReferenceEquals`, and `positive;negative;zero` numeric format sections.

## Known gaps

- Local-zone DST fallbacks in `DateTimeOps` use the zone's *current* base offset for historical gaps (`TimeZoneInfo` comes from CoreLib IL; `DateTimeOffset` is supported without binary serialization).
- `Array.Sort` of non-comparable reference arrays without an explicit `IComparer<T>` (`IComparer<T>` overloads live in `corelib/ArrayExtras.cs`).
