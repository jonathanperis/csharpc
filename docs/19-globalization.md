# 19 — Globalization (cultures, ICU)

**At a Glance:** Culture-aware formatting, parsing, calendars, collation, and casing compile directly from .NET 11 CoreLib IL ([ADR 0023](adr/0023-framework-il-first.md)) and load the host's **ICU** library lazily at run time without shipping ICU data.

| Layer | Where | Role |
|---|---|---|
| **Managed CoreLib IL** | `src/Csharpc/upstream-types/System.Globalization.txt` (`CsharpcUpstream.dll`) | `CultureInfo`, `CultureData`, `NumberFormatInfo`, `DateTimeFormatInfo`, `DateTime`/`TimeSpan`/`System.Number` format & parse, calendars, `CompareInfo`, `TextInfo`, `RegionInfo`, `CharUnicodeInfo`, `IcuLocaleData` |
| **Runtime & OS Contracts** | `corelib/UpstreamGlobalization.cs`, `UpstreamWindows.cs`, `NumberUpstream.cs`, `Globalization/` | Lazy ICU init, Win32 locale/registry (`AddHijriDate`) hooks, `[UnsafeAccessor]` bridges, culture string helpers |
| **Native ICU Shim** | `src/runtime/globalization/` (`csrt`) | Headerless .NET `System.Globalization.Native` shim (`dlopen`/`dlsym`, MIT) |

## Architecture & lazy ICU loading

The native shim compiles headerless (`pal_icushim_internal_android.h`) and binds ICU dynamically on first ICU call (`GlobalizationMode.EnsureIcuLoaded`):

- **Probing:** Linux checks `libicuuc.so.NN` / `libicui18n.so.NN` newest-first (`DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU` overrides); macOS loads `/usr/lib/libicucore.dylib`; Windows 10 1903+ loads `icu.dll`.
- **Pay-for-play:** Programs that never use culture-sensitive APIs link zero globalization code. Formatting/parsing numbers and dates in the invariant/`C` locale uses built-in invariant data and never loads ICU; collation (`CompareInfo`) opens its ICU collator on first comparison.

## Culture resolution & execution-context flow

- **Linux:** Reads ICU default locale (`LC_ALL` -> `LC_MESSAGES` -> `LANG`); `C`/`POSIX`/`C.*` fast-paths straight to invariant culture without loading ICU (unless `@` modifiers or app-local ICU are set).
- **macOS:** Reads `CFLocale` system settings (`language-country`); env vars do not apply.
- **Windows:** Reads `GetLocaleInfoEx` / `GetUserPreferredUILanguages`, taking number/currency/date/first-day-of-week/registry `AddHijriDate` settings from Win32 (`corelib/UpstreamWindows.cs`) and the rest from ICU (matching .NET's `($0.75)` negative currency formatting).
- **WASI (`wasm32-wasip1`):** No dynamic loading -> invariant mode (`Interop.Globalization` imports are stubs); linguistic string comparisons approximate ICU Latin root collation (`csrt_root_collation_compare` in `src/runtime/bclmisc.c`) unless invariant mode is explicitly requested.
- **Per-thread & async flow:** `CultureInfo.CurrentCulture` / `CurrentUICulture` and `DefaultThreadCurrent*` flow across `Thread.Start`, `Task.Run`, `ThreadPool.QueueUserWorkItem`, and `await` via `csrt_tl_flow` (`src/runtime/threads.c`, `async.c`, `FunctionCodeGen.Async.cs`).

## Invariant mode

Enabled in .NET's precedence order (`AppContextConfigHelper.GetBooleanConfig`): `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`/`true`, `System.Globalization.Invariant` runtimeconfig / `AppContext.SetSwitch`, or `<InvariantGlobalization>true</InvariantGlobalization>` (`#:property InvariantGlobalization=true`, defining `CSHARPC_INVARIANT_GLOBALIZATION`). `PredefinedCulturesOnly` follows the same lookup (`DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY`).

If ICU is missing without invariant mode enabled, csharpc aborts with .NET's error message (exit `134`) on the first ICU call (rather than at startup, so C-locale number/date formatting still runs).

## Size, startup, and testing

- **Binary sizes (Linux x64 `-O2`, stripped):** `hello` stays `~28 KB` (budget `32,768 B`); CoreLib IL `tests/size` programs `numbers / collections / linq` measure `~278 / 300 / 359 KB` (budgets `286,720 / 309,248 / 369,664 B`).
- **Size & startup guards:** Vtable pruning (`ModuleCodeGen.VTables.cs`) strips unused `CompareInfo`/`TextInfo`/calendar virtuals; constant `StringComparison.Ordinal`/`OrdinalIgnoreCase` routes through ASCII/ordinal helpers (`FunctionCodeGen.OrdinalComparisons.cs`); `IcuLocaleData` tables load lazily; constant RVA arrays emit directly in `.rodata`. Startup takes `~1.5 ms` (`hello`), `~2 ms` (C-locale numbers without ICU), or `~3.5–5 ms` when ICU loads (`~1.7 ms` in `dlopen` version probing).
- **Tests:** Differential runs pin `LC_ALL=C.UTF-8` on Linux and `tests/culture-pin/CulturePin.cs` (`[ModuleInitializer]`) on macOS/Windows, with `NAME.env` files (`366`–`367`, `423`) and `tools/fuzz/corelib.sh culture` testing live ICU behavior (`360`–`422`).

<details>
<summary>Historical pre-ADR-0023 shadow-port size progression (Linux x64 -O2)</summary>

| Program | Invariant-only corelib | First shadow port | Tuned shadow port |
|---|---:|---:|---:|
| `Console.WriteLine("Hello, World!")` | 28,440 B | 28,440 B | 28,520 B |
| Signed `int` loop sum | 28,752 B | 28,752 B | 114,872 B |
| `double`, `int`, `{d:N2}` | 36,792 B | 237,032 B | 127,288 B |
| `DateTime` (two formats) | — | 369,624 B | 253,960 B |
| `tests/size` numbers / collections / linq | 37 / 69 / 65 KB | 237 / 257 / 281 KB | 123 / 126 / 167 KB |

</details>

## Not supported yet

- Windows NLS fallback (`icu.dll` missing or `DOTNET_SYSTEM_GLOBALIZATION_USENLS`, explicit diagnostic).
- Setting `CurrentCulture` of another thread before it starts.
- Hexadecimal float parsing (`NumberStyles.AllowHexSpecifier` on floats).
