# Globalization (Cultures & ICU)

Culture-aware formatting, parsing, calendars, collation, and casing run from .NET 11 CoreLib IL ([ADR 0023](adr/0023-framework-il-first.md)). Rather than bundling ICU data, `csharpc` loads the host's **ICU** libraries lazily on demand.

| Layer | Location | Role |
|---|---|---|
| **CoreLib IL** | `upstream-types/System.Globalization.txt` (`CsharpcUpstream.dll`) | `CultureInfo`, `NumberFormatInfo`, `DateTimeFormatInfo`, `System.Number`, calendars, `CompareInfo`, `TextInfo`, and `IcuLocaleData` |
| **C# contracts** | `corelib/UpstreamGlobalization.cs`, `UpstreamWindows.cs`, `NumberUpstream.cs`, `Globalization/` | Lazy ICU initialization, Win32 locale and registry (`AddHijriDate`) hooks, `[UnsafeAccessor]` bridges, and culture string helpers |
| **Native shim** | `src/runtime/globalization/` (linked in `csrt`) | Headerless .NET `System.Globalization.Native` ICU shim using `dlopen`/`dlsym` (MIT) |

## Lazy ICU loading

- **Library probing (`pal_icushim_internal_android.h`):** `GlobalizationMode.EnsureIcuLoaded` resolves ICU at runtime:
  - **Linux:** Loads `libicuuc.so.NN` and `libicui18n.so.NN` newest-version first (honors `DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU`).
  - **macOS:** Loads `/usr/lib/libicucore.dylib`.
  - **Windows:** Loads `icu.dll` (Windows 10 1903+).
- **Pay-for-play:** Programs that never touch culture APIs link zero globalization code. Formatting under `C` or invariant culture uses built-in invariant data without loading ICU. `CompareInfo` opens its collator lazily on first use.

## Culture resolution & invariant mode

- **OS defaults:** Linux checks `LC_ALL`, then `LC_MESSAGES`, then `LANG` (`C`, `POSIX`, and `C.*` stay invariant). macOS queries `CFLocale`. Windows calls `GetLocaleInfoEx` and `GetUserPreferredUILanguages`, applying registry overrides via `UpstreamWindows.cs`.
- **WASI (`wasm32-wasip1`, `wasm32-wasip2`):** Runs in invariant mode without dynamic library loading. Linguistic comparisons approximate ICU Latin root collation (`csrt_root_collation_compare` in `bclmisc.c`) unless invariant mode is explicitly enabled.
- **Context flow:** `CurrentCulture`, `CurrentUICulture`, and `DefaultThreadCurrent*` flow across `Thread.Start`, `Task.Run`, `QueueUserWorkItem`, and `await` through `csrt_tl_flow` (`threads.c`, `async.c`, `FunctionCodeGen.Async.cs`).
- **Invariant mode (`AppContextConfigHelper` precedence):** Checked in order:
  1. `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT`
  2. `System.Globalization.Invariant` in runtimeconfig or `AppContext.SetSwitch`
  3. `<InvariantGlobalization>true</InvariantGlobalization>` (`CSHARPC_INVARIANT_GLOBALIZATION`; `PredefinedCulturesOnly` matches the same behavior)

  If ICU is missing and invariant mode is not enabled, the process aborts with code `134` on the first ICU call.

## Size, testing, and gaps

- **Footprint:** Vtable pruning (`VTables.cs`), constant `Ordinal`/`OrdinalIgnoreCase` ASCII folding (`OrdinalComparisons.cs`), lazy `IcuLocaleData` tables, and `.rodata` RVA arrays keep unused paths out of the binary. `tests/size.sh` enforces size budgets.
- **Tests:** Differential runs pin `LC_ALL=C.UTF-8` on Linux and use `tests/culture-pin/CulturePin.cs` on macOS and Windows. `NAME.env` samples and `tools/fuzz/corelib.sh culture` verify live ICU parity.
- **Not supported yet:** Windows NLS fallback (`DOTNET_SYSTEM_GLOBALIZATION_USENLS`), setting `CurrentCulture` on an unstarted remote thread, and hexadecimal float parsing (`AllowHexSpecifier`).
