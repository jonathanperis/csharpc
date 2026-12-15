# 06 — Roadmap

> **North Star** · **Security > Speed > Size** · Behaviour byte-identical to .NET 11 (`195` conformance 1 +
> `258` conformance 2 + `997` differential samples at `-O0`/`-O2` across 5 CI platforms).
> - **Order:** `M0–M6 done` -> **M7 CLI TechEmpower (awaiting sign-off)** -> **M8 dotnet fork** -> **M9
>   TechEmpower via fork**.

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
| M7 TechEmpower (CLI) | open | `main` `df76a1eb` (2026-12-14): **203 better, 237 ties, 16 worse** of 456 vs NativeAOT (**96.5 %**); post-snapshot Tier-1 speedups (`#890`–`#894`, `#900`–`#902`) landed; awaiting sign-off |
| M8 The dotnet fork | next | Place csharpc behind `dotnet publish -p:PublishAot=true`; pass dotnet NativeAOT test suites |
| M9 Finish line | planned | Repeat M7 TechEmpower win through `dotnet publish -p:PublishAot=true` on the M8 fork |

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

**Status:** open (awaiting owner sign-off). Builds TechEmpower's unmodified ASP.NET Core `Platform` entry
(`benchmarks/techempower/harness.py`, `TechEmpower` workflow; `57d92fb`, `net11.0`) from the same IL as
NativeAOT against PostgreSQL across 7 test types / 37 load levels (**456 metrics**), verified byte-identically
via `tfb_verify.py` (`pg_stat_statements`).

- **Latest verified `main` run (`df76a1eb`, 2026-12-14, run `49183981119`):** **203 better, 237 ties, 16 worse**
  of 456 metrics vs NativeAOT (**96.5 %** beating/tying), 0 errors across all 37 levels, `1.6×–11×` lower peak
  RSS, and 0 worse metrics on `Plaintext` (`2.69M vs 2.59M req/s`), `JSON`, `Multiple queries`, and `Data updates`.
- **Deployment (3 better, 1 tie, 1 worse):** Start-up `343 vs 551 ms` (`1.61×` faster), binary `15.94 vs
  16.18 MiB`, container `32.22 vs 32.47 MiB`, idle RSS tie (`38.1 vs 37.7 MiB`), build time `76 vs 25 s`.
  Remaining 15 runtime worse cells: `Single query` `p90`/`p99` (7), `Fortunes` (4), `Cached queries` (4).
- **Post-`df76a1eb` Tier-1 speedups landed on `main`:** `#890`–`#894` and `#900`–`#902` (PRs `#895`–`#899`,
  `#903`–`#905`) — SIMD `Span`/`SearchValues`, inline sealed `isinst`/`castclass`, `EventMultiWaiter` for
  `WaitAny`/`WaitAll`, nursery `GC.Collect(0)`, 64 KiB GC small-object classes, and inline/LTO nursery write
  barriers. `--gc-concurrent` and `--gc-nursery` stay opt-in.

### M8 — csharpc as dotnet's AOT backend: the fork

**Status:** not started (gated on M7 sign-off).

- **Goal:** Fork `dotnet/dotnet` so `dotnet publish -p:PublishAot=true` invokes csharpc instead of
  NativeAOT's `ILCompiler`, honouring NativeAOT MSBuild properties (`OptimizationPreference`,
  `IlcInstructionSet`, `InvariantGlobalization`, `StackTraceSupport`, `StripSymbols`, `NativeLib`,
  `DirectPInvoke`, trimming/feature switches).
- **Acceptance gate:** Remove `ILCompiler` from the fork, build the fork, and pass dotnet/runtime
  NativeAOT runtime tests, libraries NativeAOT tests, and SDK `PublishAot` suites (excluding only
  ILCompiler-internal tests). Until then, `Csharpc.Sdk` tracks NativeAOT property names.

### M9 — The finish line: TechEmpower through the fork

**Status:** not started.

- **Goal:** Build TechEmpower's unmodified ASP.NET Core entries via ordinary `dotnet publish -p:PublishAot=true`
  on the M8 fork and beat NativeAOT in TechEmpower's benchmark environment.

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
  (arm64); compile time on async/generic/culture-heavy apps (`8.9 vs 6.5 s` Compatibility median; `76 vs 25 s`
  TechEmpower).
- **Size & trimming:** Culture start-up in number-printing programs (`~80 KB`, `#431`); `typeof`-only struct
  interface slots (`#420`); `EventSource.IsEnabled()` folding (`#429`); Linux TLS/X.509 (`#456`) and framework
  `System.IO` (`#438`) sizes; trimmed release bundle (`#379`); unused `NonBacktracking` regex pruning (`#214`);
  `EventSourceSupport` manifest metadata (`#529`).
- **Hosting, stack alloc, intrinsics & layout:** `[UnmanagedCallersOnly(EntryPoint)]`/`--splitinit` on
  Windows/WASI (`#528`); `NativeLib` on macOS/Windows/WASI and macOS/iOS host archive linking (`#532`, `#534`);
  non-escaping small arrays / `try`-region stack alloc (`#458`–`#460`) and sNaN quieting parity (`#551`);
  AVX2/`Vector256` under `--cpu`/`--features` (`#434`); ref-struct field reordering & wasm32 struct layout
  measurement (`#603`).
- **Platform limits kept as diagnostics:** `FileSystemWatcher` (macOS/Windows), `PosixSignalRegistration`
  (Windows), and threads/sockets/TLS/OS-crypto/processes on WASI (`tests/platform-skips.txt`).
