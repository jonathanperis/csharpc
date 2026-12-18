# 06 — Roadmap

> **North Star** · **Security > Speed > Size** · Behaviour byte-identical to .NET 11 (`195` conformance 1 +
> `258` conformance 2 + `997` differential samples at `-O0`/`-O2` across 5 CI platforms).
> - **Order:** `M0–M9 done`.

<a id="standing-goal-better-than-net-in-every-area-always"></a>

## Milestone status

**A milestone is done only when none of its bullets is open.**

| Milestone | Status | Evidence & current gate |
|---|---|---|
| M0–M1 Core & real apps | done | Roslyn CFG -> LLVM IR, `csrt` runtime, structs/generics/EH/async/GC/DWARF, MSBuild integration |
| M2 Library in C# | done | Framework-IL flips complete across Linux, macOS, Windows ([ADR 0023](adr/0023-framework-il-first.md)) |
| M3 Platforms | done | Five green CI gates: `linux-x64`, `linux-arm64`, `macos-arm64`, `windows-x64`, `wasm32-wasi` |
| M4 Real-world validation | done | **247/249 (99.2 %)** NativeAOT parity (2026-12-06); remaining 2 fixed on `main` (`#657`, `#658`), 0 wrong outputs |
| M5 Binary pkgs & IL input | done | `csharpc app.dll` / `--via-il` pass full suite; `-g` PDBs, `calli`, RID assets; `#168` diagnostic boundaries |
| <a id="m6--bootstrapping"></a>M6 Bootstrapping | done | Hosts Roslyn (`IlRoslynHostApp`); self-compiles at `-O0` (`4:25 / 11.64 GB`) and `-O2` (`14:49 / 11.80 GB`, `3.09x` speedup); nightly native suite green |
| M7 TechEmpower (CLI) | done | Signed off 2026-12-16 on `main` `5f9b4bb4` (run `49681026139`, 14/14 jobs green): **212 better, 224 ties, 20 worse** of 456 vs NativeAOT (**95.6 %**), `0` errors across `37/37` levels |
| M8 The dotnet fork | done | Zero-ILCompiler fork SDK (`tools/dotnet-fork/`, `58/58` checks) passing 100 % of `dotnet/sdk` `PublishAot` (`34/34`, `#965`), `dotnet/runtime` `src/tests/nativeaot/` (`32/32`, `#967`), and `src/libraries/**/TrimmingTests` (`59/59`, `#970`) |
| M9 Finish line | done | Signed off 2026-12-18 (run `50214550289`, 14/14 jobs green, zero-ILCompiler fork SDK `dotnet publish -p:PublishAot=true`, `#974`): **188 better, 234 ties, 34 worse** of 456 vs NativeAOT (**92.5 %**), `0` errors across `37/37` levels, smaller binary (`16,968,232 vs 16,969,400` B) & image (`32.46 vs 32.47 MiB`) |

## Capability matrix

Legend: `Supported` (differential-tested against .NET 11) · `Partial` (closed-world / OS boundary) · `Out of scope` (NativeAOT limit)

| Area | Status | Support & explicit diagnostic boundaries |
|---|---|---|
| Program entry & builds | Supported | Top-level/`Main`/`async Task Main`, multi-file, `.csproj`, `ProjectReference` source generators, `#:property`, `Csharpc.Sdk` |
| Binary & IL input | Supported | `-r X.dll`, `PackageReference`, RID assets, `csharpc app.dll` (`--via-il`); `TypedReference`/`arglist`/`jmp`/`ckfinite` stay diagnostics |
| Primitives, structs & tuples | Supported | All primitives, `decimal`, `BigInteger`, `Int128`, `Half`, `DateTime`/`TimeSpan`, `readonly`/`ref struct`, records, flat tuples, C# 14 extensions |
| Strings & globalization | Supported | `StringBuilder` (CoreLib IL), ICU culture behavior ([19-globalization.md](19-globalization.md)); no Win32 NLS |
| Generics & `dynamic` | Supported | Reference generics shared canonically by default ([ADR 0026](adr/0026-shared-generics.md)); value types monomorphized; compile-time `dynamic` ([ADR 0019](adr/0019-dynamic.md)) |
| Delegates, unsafe & `calli` | Supported | Lambdas, closures, events, pointers, `fixed`, `stackalloc`, `Span<T>`/`Memory<T>`, managed/unmanaged `delegate*`/`calli` |
| Control flow, EH & stack traces | Partial | Loops, patterns (slice on arrays/strings/spans), Itanium EH + filters; user/IL stack traces exact (`CSLLVM0006` on corelib internals) |
| Async, iterators & LINQ | Supported | `yield`, `async`/`await`, `await foreach` (LLVM coroutines), `TaskCompletionSource`, framework `System.Linq` & interpreted `System.Linq.Expressions` |
| GC & finalizers | Supported | Conservative non-moving STW mark-sweep, finalizers + `ObjectiveCMarshal` ([ADR 0021](adr/0021-finalizers.md)); opt-in `--gc-concurrent` & `--gc-nursery` |
| Threading & sync | Supported | `Thread`, `Monitor`, `Interlocked`, `Parallel`, thread pool, `WaitHandle` (`EventMultiWaiter`); cross-process named `Mutex` stays a diagnostic |
| Reflection (supported closure) | Partial | `Type` predicates/generics/`Assembly`, members, `Invoke`, `CreateDelegate`, closed-world `MakeGenericType`, `[Nullable]` for annotated/constant `typeof(C)` flows |
| Reflection (explicit limits) | Partial | `NotSupportedException` for unreached types (`obj.GetType()`), non-public ref-assembly fields, fixed/ref fields, `FieldHandle`, `MakeByRefType`, `Reflection.Emit` |
| Debug info | Supported | `-g` DWARF for source and portable PDBs ([13-debugging.md](13-debugging.md#from-the-assemblys-pdb)) |
| Collections, Regex & JSON | Supported | Framework IL (`System.Collections*`, `Regex` incl. `[GeneratedRegex]`, `System.Text.Json` source-gen default; reflection JSON opt-in like NativeAOT) |
| File I/O, sockets & `HttpClient` | Supported | Framework `System.IO`, epoll/kqueue/IOCP sockets, HTTP/1.1, system proxies, gzip/deflate/brotli ([16-interop-io.md](16-interop-io.md)) |
| TLS & X.509 (`https://`) | Partial | Framework IL over OpenSSL 3 (Linux), Apple shim (macOS), SChannel/CNG (Windows); WASI throws `PlatformNotSupportedException` ([ADR 0022](adr/0022-tls.md)) |

## Standing gates (M7–M9 & deliverables)

### M7 — TechEmpower: the csharpc CLI beats NativeAOT

**Status:** done (signed off 2026-12-16 on `5f9b4bb4`, run `49681026139`, 14/14 jobs green). Builds
TechEmpower's unmodified ASP.NET Core `Platform` entry (`benchmarks/techempower/harness.py`, `TechEmpower`
workflow; `57d92fb`, `net11.0`) from the same IL as NativeAOT against PostgreSQL across 7 test types / 37 load
levels (**456 metrics**), verified byte-identically via `tfb_verify.py` (`pg_stat_statements`).

- **Signed-off `main` run (`5f9b4bb4`, 2026-12-16, run `49681026139`, 14/14 jobs green):**
  **212 better, 224 ties, 20 worse** of 456 metrics vs NativeAOT (**95.6 %** beating/tying), **0** errors
  across **37/37** load levels, `1.1×–5.9×` lower run peak RSS (up to `9.6×` per level), and 0 runtime RSS
  regressions.
- **Categories (better / tie / worse):** `Plaintext` 23/26/0, `JSON` 53/20/0, `Data updates` 19/42/0,
  `Single query` 46/19/8, `Multiple queries` 17/42/2, `Fortunes` 28/38/7, `Cached queries` 24/36/1.
- **Deployment (2 better, 1 tie, 2 worse):** Executable `15.90 vs 16.18 MiB`, container `32.19 vs 32.47 MiB`,
  start-up `631 vs 669 ms` (tie), idle RSS `38.5 vs 37.5 MiB`, build time `84 vs 27 s`. Remaining 18 runtime
  worse cells: `Single query` (8), `Fortunes` (7), `Multiple queries` (2), `Cached queries` (1).
- **Runtime baseline in `5f9b4bb4`:** Includes Tier-1 speedups (`#890`–`#894`, `#900`–`#902`, `#920`) — SIMD
  `Span`/`SearchValues`, inline sealed `isinst`/`castclass`, `EventMultiWaiter`, nursery `GC.Collect(0)`,
  64 KiB GC small-object classes, inline/LTO nursery write barriers, and reduced thread-pool contention.
  `--gc-concurrent` and `--gc-nursery` stay opt-in.

### M8 — csharpc as dotnet's AOT backend: the fork

**Status:** done (2026-12-17).

- **Goal:** Fork `dotnet/dotnet` so `dotnet publish -p:PublishAot=true` invokes csharpc instead of
  NativeAOT's `ILCompiler`, honouring NativeAOT MSBuild properties (`OptimizationPreference`,
  `IlcInstructionSet`, `InvariantGlobalization`, `StackTraceSupport`, `StripSymbols`, `NativeLib`,
  `DirectPInvoke`, trimming/feature switches).
- **Delivered on `main`:**
  - `Csharpc.PublishAot.targets` wiring `dotnet publish -p:PublishAot=true` / `UseCsharpcPublishAot=true`
    through `csharpc --ilc` (`#921`, see [08-drop-in.md](08-drop-in.md)), cross-platform `NativeLib`
    (`Shared`/`Static`) on Linux/macOS/Windows and `CustomNativeMain` (`--splitinit`) on Windows (`#922`),
    and CI gating of `tests/publish-aot.sh` across Linux/macOS/Windows plus TechEmpower `Platform.csproj`
    `PublishAot` smoke test (`#927`).
  - Standalone zero-ILCompiler fork SDK builder (`tools/dotnet-fork/build-sdk.sh`, `patch-sdk.py`) +
    [`Csharpc.NativeAot.targets`](../src/Csharpc.Sdk/build/Csharpc.NativeAot.targets) + CI-gated
    `tests/dotnet-fork.sh` (**58/58** checks, plain `dotnet publish -p:PublishAot=true` with zero
    `*ilcompiler*`/`*nativeaot*` NuGet downloads, `#963`/`#967`).
  - **Acceptance suite 1 (`dotnet/sdk` `v11.0.100` `PublishAot` tests):** CI-gated `tests/sdk-publish-aot.sh`
    passing **34/34** `GivenThatWeWantToPublishAnAotApp` scenarios on the fork SDK (including separate Linux
    `.dbg` symbol splitting, analyzer switches, TFM diagnostics, and `NativeLib` checks, `#965`).
  - **Acceptance suite 2 (`dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` runtime tests):**
    `tools/m8-aot-suite/run.sh --fork-dotnet` passing **32/32 (100.0 %)** across all non-mobile suites on
    the fork SDK (median `361 KiB` vs NativeAOT `1,716 KiB`, `19.8 s` vs `11.5 s` publish, `24` tracked
    excluded `.csproj` files — ILCompiler-internal / helper libraries / Windows-only / mobile-only; `#928`,
    `#967`).
  - **Acceptance suite 3 (`dotnet/runtime` `v11.0.0` `src/libraries/**/TrimmingTests` NativeAOT tests):**
    `tools/m8-libs-aot-suite/run.sh --fork-dotnet` passing **59/59 (100.0 %)** across all 25 libraries
    (**58/59** smaller than NativeAOT; median `1,485 KiB` vs NativeAOT `2,455 KiB`, `1.65×` smaller;
    `43.3 s` vs `9.7 s` publish; `2` tracked exclusions — upstream NativeAOT-failing
    `WritePreservesAnonymousProperties` and `ComWrappers` `GeneratedComInterfaceComImportInteropTrimmed`;
    `#970`).

### M9 — The finish line: TechEmpower through the fork

**Status:** done (signed off 2026-12-18, run `50214550289`, 14/14 jobs green, `#974`). Builds TechEmpower's
unmodified ASP.NET Core `Platform` and `interim` entries via ordinary `dotnet publish -p:PublishAot=true`
on the M8 zero-ILCompiler fork SDK (`tools/dotnet-fork/build-sdk.sh`, verified `zero_ilcompiler: true` with
zero `*ilcompiler*`/`*nativeaot*` entries in `obj/project.assets.json`), using the exact same NativeAOT
MSBuild properties (`OptimizationPreference=Speed`, `GarbageCollectionAdaptationMode=0`,
`DatabaseProvider=Npgsql`).

- **Signed-off M9 run (`2026-12-18`, run `50214550289`, 14/14 jobs green, `.NET 11.0.101`):**
  **188 better, 234 ties, 34 worse** of 456 metrics vs NativeAOT (**92.5 %** beating/tying), **0** errors
  across **37/37** load levels, byte-identical TechEmpower verification across all 7 test types, `1.2×–5.7×`
  lower run peak RSS (up to `7.9×` per level), and **0** runtime RSS regressions.
- **Categories (better / tie / worse):** `Plaintext` 14/35/0, `JSON` 25/48/0, `Data updates` 20/41/0,
  `Single query` 36/32/5, `Multiple queries` 21/36/4, `Fortunes` 35/24/14, `Cached queries` 35/17/9.
- **Deployment (2 better, 1 tie, 2 worse):** Executable `16,968,232 vs 16,969,400 B` (**better**, after
  fixing M8's +5.3 MiB size regression in `#972`/`#973`), container image `32.46 vs 32.47 MiB` (**better**),
  start-up `641 vs 573 ms` (tie), idle RSS `39.0 vs 37.6 MiB`, build time `119 vs 33 s`.
- **Interim app (outside M9 verdict, `zero_ilcompiler: true`):** 54 better, 55 ties, 18 worse of 127 metrics,
  0 errors across 10/10 load levels, RPS **5 better / 5 ties / 0 worse** (`+4.1 %–+6.8 %` faster than NativeAOT).

### Credibility deliverables (cross-cutting)

- **Technical report & pinned CI benchmarks:** Roslyn CFG mid-level IR, whole-program LLVM optimization over
  framework IL, and apples-to-apples NativeAOT/JIT measurements.
- **Fixed scope:** `.NET 11 GA` (`global.json` `11.0.100`) and C# 14.
- **Distribution (`.github/workflows/release.yml`):** Green `main` publishes rolling prereleases
  (`latest-main`, `0.1.0-alpha.<run>`) to GitHub Releases/Packages and `ghcr.io/jonathanperis/csharpc`;
  `v*` tags on green commits publish to nuget.org (libLLVM bundled; clang/lld host prerequisite).

## Currently open engineering gaps

- **Runtime vs NativeAOT ([ADR 0024](adr/0024-runtime-boundary.md)):**
  - Linux thread-pool wake-up latency on connect/accept (`1.32x–1.40x`), `Dns` localhost (`1.10x–1.19x`),
    and 4–16 conn loopback queries.
  - `ComponentModel` first-touch page faults at 32 MiB GC trigger (`1.16x–1.21x`); AES-CBC 1 MiB decryption
    (`1.51x–1.92x`); `List.Add` (`+33 %`, `#259`); `TplEventSource`/`Parallel.EventSource` events (`#455`, `#527`).
- **Benchmarks & compile time:** `asyncfanout` (x86-64/arm64), `fileio`/`quicksort`/`shapes`/`spectralnorm`
  (arm64); compile time on async/generic/culture-heavy apps (`8.9 vs 6.5 s` Compatibility median; `84 vs 27 s`
  TechEmpower).
- **Size & trimming:** Culture start-up in number-printing programs (`~80 KB`, `#431`); `typeof`-only struct
  interface slots (`#420`); `EventSource.IsEnabled()` folding (`#429`); Linux TLS/X.509 (`#456`) and framework
  `System.IO` (`#438`) sizes; trimmed release bundle (`#379`); unused `NonBacktracking` regex pruning (`#214`);
  `EventSourceSupport` manifest metadata (`#529`).
- **Hosting, stack alloc, intrinsics & layout:** WASI `NativeLib`/`--splitinit` and macOS/iOS host archive
  (`libxamarin-dotnet-nativeaot.a`) linking (`#528`, `#532`, `#534`; macOS/Windows hosting landed in `#922`);
  non-escaping small arrays / `try`-region stack alloc (`#458`–`#460`) and sNaN quieting parity (`#551`);
  AVX2/`Vector256` under `--cpu`/`--features` (`#434`); ref-struct field reordering & wasm32 struct layout
  measurement (`#603`).
- **Platform limits kept as diagnostics:** `FileSystemWatcher` (macOS/Windows), `PosixSignalRegistration`
  (Windows), and threads/sockets/TLS/OS-crypto/processes on WASI (`tests/platform-skips.txt`).
