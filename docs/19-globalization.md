# 19 — Globalization (cultures, ICU)

**At a Glance:** Culture-aware formatting, parsing, calendars, collation, and casing compile from .NET 11 CoreLib IL ([ADR 0023](adr/0023-framework-il-first.md)), loading host **ICU** lazily at run time without shipping ICU data.

| Layer | Where | Role |
|---|---|---|
| **Managed CoreLib IL** | `upstream-types/System.Globalization.txt` (`CsharpcUpstream.dll`) | `CultureInfo`, `NumberFormatInfo`, `DateTimeFormatInfo`, `System.Number`, calendars, `CompareInfo`, `TextInfo`, `IcuLocaleData` |
| **C# Contracts** | `corelib/UpstreamGlobalization.cs`, `UpstreamWindows.cs`, `NumberUpstream.cs`, `Globalization/` | Lazy ICU init, Win32 locale/registry (`AddHijriDate`) hooks, `[UnsafeAccessor]` bridges, culture string helpers |
| **Native Shim** | `src/runtime/globalization/` (`csrt`) | Headerless .NET `System.Globalization.Native` ICU shim (`dlopen`/`dlsym`, MIT) |

## Architecture & lazy ICU loading

- **Headerless probing (`pal_icushim_internal_android.h`):** `GlobalizationMode.EnsureIcuLoaded` loads ICU dynamically: `libicuuc.so.NN`/`libicui18n.so.NN` newest-first (`DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU`) on Linux, `/usr/lib/libicucore.dylib` on macOS, and `icu.dll` on Windows 10 1903+.
- **Pay-for-play:** Programs without culture-sensitive calls link zero globalization code. Formatting/parsing numbers and dates in the `C`/invariant locale uses built-in invariant data without loading ICU; `CompareInfo` opens its ICU collator on first comparison.

## Culture resolution & invariant mode

- **Per-OS defaults:** Linux reads `LC_ALL` -> `LC_MESSAGES` -> `LANG` (`C`/`POSIX`/`C.*` fast-paths straight to invariant without loading ICU); macOS reads `CFLocale`; Windows reads `GetLocaleInfoEx`/`GetUserPreferredUILanguages` plus Win32 locale/registry (`AddHijriDate`) overrides via `UpstreamWindows.cs`.
- **WASI (`wasm32-wasip1`):** Runs invariant mode with no dynamic loading; linguistic string comparisons approximate ICU Latin root collation (`csrt_root_collation_compare` in `bclmisc.c`) unless invariant mode is explicitly requested.
- **Execution-context flow:** `CurrentCulture`/`CurrentUICulture` and `DefaultThreadCurrent*` flow across `Thread.Start`, `Task.Run`, `QueueUserWorkItem`, and `await` via `csrt_tl_flow` (`threads.c`, `async.c`, `FunctionCodeGen.Async.cs`).
- **Invariant mode (`AppContextConfigHelper` order):** `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` -> `System.Globalization.Invariant` runtimeconfig / `AppContext.SetSwitch` -> `<InvariantGlobalization>true</InvariantGlobalization>` (`#:property`, `CSHARPC_INVARIANT_GLOBALIZATION`; `PredefinedCulturesOnly` matches). Missing ICU without invariant mode aborts (`134`) on the first ICU call.

## Size, startup, testing, and gaps

- **Size & startup (Linux x64 `-O2`):** `hello` stays `~28 KB` (budget `32,768 B`); CoreLib IL `tests/size` `numbers / collections / linq` measure `~278 / 300 / 359 KB` (budgets `286,720 / 309,248 / 369,664 B`). Vtable pruning (`VTables.cs`), constant `Ordinal`/`OrdinalIgnoreCase` ASCII folding (`OrdinalComparisons.cs`), lazy `IcuLocaleData` tables, and `.rodata` RVA arrays trim unused paths; startup takes `~1.5 ms` (`hello`), `~2 ms` (C-locale numbers), or `~3.5–5 ms` with ICU (`~1.7 ms` `dlopen` probing).
- **Tests:** Differential runs pin `LC_ALL=C.UTF-8` on Linux and `tests/culture-pin/CulturePin.cs` (`[ModuleInitializer]`) on macOS/Windows; `NAME.env` samples (`366`–`367`, `423`), samples `360`–`422`, and `tools/fuzz/corelib.sh culture` verify live ICU parity.
- **Not supported yet:** Windows NLS fallback (`DOTNET_SYSTEM_GLOBALIZATION_USENLS`), setting `CurrentCulture` of an unstarted remote thread, and hex float parsing (`AllowHexSpecifier`).
