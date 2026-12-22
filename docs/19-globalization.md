# Globalization (Cultures & ICU)

**At a Glance:** Culture-aware formatting, parsing, calendars, collation, and casing run from .NET 11 CoreLib IL ([ADR 0023](adr/0023-framework-il-first.md)), loading host **ICU** lazily without shipping ICU data.

| Layer | Location | Role |
|---|---|---|
| **CoreLib IL** | `upstream-types/System.Globalization.txt` (`CsharpcUpstream.dll`) | `CultureInfo`, `NumberFormatInfo`, `DateTimeFormatInfo`, `System.Number`, calendars, `CompareInfo`, `TextInfo`, `IcuLocaleData` |
| **C# Contracts** | `corelib/UpstreamGlobalization.cs`, `UpstreamWindows.cs`, `NumberUpstream.cs`, `Globalization/` | Lazy ICU init, Win32 locale/registry (`AddHijriDate`) hooks, `[UnsafeAccessor]` bridges, culture string helpers |
| **Native Shim** | `src/runtime/globalization/` (`csrt`) | Headerless .NET `System.Globalization.Native` ICU shim (`dlopen`/`dlsym`, MIT) |

## Lazy ICU loading

- **Probing (`pal_icushim_internal_android.h`):** `GlobalizationMode.EnsureIcuLoaded` loads `libicuuc.so.NN`/`libicui18n.so.NN` newest-first on Linux (`DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU`), `/usr/lib/libicucore.dylib` on macOS, and `icu.dll` on Windows 10 1903+.
- **Pay-for-play:** Programs without culture calls link zero globalization code. `C`/invariant formatting uses built-in invariant data without loading ICU; `CompareInfo` opens its collator on first use.

## Culture resolution & invariant mode

- **OS defaults:** Linux reads `LC_ALL` -> `LC_MESSAGES` -> `LANG` (`C`/`POSIX`/`C.*` stay invariant); macOS reads `CFLocale`; Windows reads `GetLocaleInfoEx`/`GetUserPreferredUILanguages` plus registry overrides (`UpstreamWindows.cs`).
- **WASI (`wasm32-wasip1`):** Invariant mode without dynamic loading; linguistic comparisons approximate ICU Latin root collation (`csrt_root_collation_compare` in `bclmisc.c`) unless invariant mode is explicitly set.
- **Context flow:** `CurrentCulture`/`CurrentUICulture` and `DefaultThreadCurrent*` flow across `Thread.Start`, `Task.Run`, `QueueUserWorkItem`, and `await` via `csrt_tl_flow` (`threads.c`, `async.c`, `FunctionCodeGen.Async.cs`).
- **Invariant mode (`AppContextConfigHelper` order):** `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` -> `System.Globalization.Invariant` runtimeconfig / `AppContext.SetSwitch` -> `<InvariantGlobalization>true</InvariantGlobalization>` (`CSHARPC_INVARIANT_GLOBALIZATION`; `PredefinedCulturesOnly` matches). Missing ICU without invariant mode aborts (`134`) on first ICU call.

## Size, testing, and gaps

- **Footprint:** Vtable pruning (`VTables.cs`), constant `Ordinal`/`OrdinalIgnoreCase` ASCII folding (`OrdinalComparisons.cs`), lazy `IcuLocaleData` tables, and `.rodata` RVA arrays trim unused paths (`tests/size.sh` enforces budgets).
- **Tests:** Differential runs pin `LC_ALL=C.UTF-8` on Linux and `tests/culture-pin/CulturePin.cs` on macOS/Windows; `NAME.env` samples and `tools/fuzz/corelib.sh culture` verify live ICU parity.
- **Not supported yet:** Windows NLS fallback (`DOTNET_SYSTEM_GLOBALIZATION_USENLS`), setting `CurrentCulture` on an unstarted remote thread, and hex float parsing (`AllowHexSpecifier`).
