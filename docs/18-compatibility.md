# Real-World Compatibility & Parity

Measures unmodified Microsoft console apps, upstream `.NET 11` NativeAOT suites, pure-IL NuGet packages, Roslyn/self-hosting, and ASP.NET Core / TechEmpower against .NET 11 and NativeAOT (`PublishAot`).

| Measure | Latest verdict | Key comparison vs NativeAOT |
|---|---|---|
| Microsoft corpus (`Compatibility`) | **247 / 249 (99.2 %)** parity (remaining 2 resolved on `main`) | Median size **286 vs 1,338 KiB** (`237/247` smaller); compile `8.9 vs 6.5 s` |
| `dotnet/sdk` `v11.0.100` `PublishAot` | **34 / 34 (100 %)** (`tests/sdk-publish-aot.sh`) | Separate Linux `.dbg` split, analyzers, TFM diagnostics, `NativeLib` |
| `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` | **32 / 32 (100 %)** (`tools/m8-aot-suite/`) | Median **361 vs 1,716 KiB** (`19.8 vs 11.5 s` publish; 24 tracked exclusions) |
| `dotnet/runtime` `v11.0.0` `src/libraries/**/TrimmingTests` | **59 / 59 (100 %)** across 25 libraries (`tools/m8-libs-aot-suite/`) | **58 / 59** smaller; median **1,485 vs 2,455 KiB** (`1.65×` smaller; `43.3 vs 9.7 s` publish) |
| NuGet IL survey (52 pure-IL pkgs) | Major libraries report 0 missing members | `jmp`, `arglist`, `ckfinite`, and undocumented source `__makeref`/`__reftype`/`__refvalue` stay diagnostics (`TypedReference` IL opcodes supported) |
| Roslyn + csharpc IL closure | `IlRoslynHostApp` matches `dotnet run`; self-compile green | Only intentional `Assembly.LoadFrom` diagnostic remains |
| ASP.NET Core TechEmpower (`Platform`, CLI) | **212 better, 224 ties, 20 worse** of 456 metrics (`0` errors, `37/37` levels) | Executable `15.90 vs 16.18 MiB`, container `32.19 vs 32.47 MiB`, start-up `631 vs 669 ms` (tie), `1.1×–5.9×` lower run peak RSS |
| ASP.NET Core TechEmpower (`Platform`, `PublishAot`) | **188 better, 234 ties, 34 worse** of 456 metrics (`0` errors, `37/37` levels; zero-ILCompiler fork SDK) | Executable `16,968,232 vs 16,969,400 B`, container `32.46 vs 32.47 MiB`, start-up `641 vs 573 ms` (tie), `1.2×–5.7×` lower run peak RSS |

## NativeAOT parity

The headline metric ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)): of the programs NativeAOT (`dotnet publish -p:PublishAot=true`) builds and runs identically to the JIT, how many does csharpc match ([Method](#method))?

Latest run (scheduled `Compatibility` run of 2026-12-06 on `main`, hosted `ubuntu-24.04` runner, .NET SDK `11.0.100`, Linux x86-64, 320 programs):

| Metric | Count |
|---|---:|
| compared (not skipped under .NET) | 276 |
| NativeAOT-unsupported (out of the denominator) | 27 |
| **NativeAOT-working (the denominator)** | **249** |
| **parity: csharpc PASS among them** | **247 (99.2 %)** |
| csharpc COMPILE-UNSUPPORTED among them | 1 |
| csharpc RUNTIME-DIFF among them | 1 |
| csharpc COMPILE-ERROR / COMPILE-CRASH / RUNTIME-CRASH among them | 0 / 0 / 0 |

- **Remaining items resolved on `main`:** `SystemTextJsonSamples` passes (`PASS NATIVEAOT-OK`) and `samples-parallel-PLINQ-PLINQ` is excluded as `SCHEDULING_DEPENDENT`.
- **Size & compile time (247 shared apps):** executable size median 286 KiB vs 1,338 KiB (median ratio `0.22`, smaller on 237 of 247; max `7,180 vs 7,515 KiB`); compile time median 8.9 s vs 6.5 s (faster on 32 of 247).
- **JIT baseline & exclusions:** **259/276 (93.8 %)** pass vs JIT (`94.5 %` of the 274 compiled; 12 `RUNTIME-CRASH` are NativeAOT-unsupported reflection `System.Text.Json` apps matching NativeAOT's default). csharpc also passes 12 of the 27 NativeAOT-unsupported programs; 7 in-scope apps publish with trim/AOT warnings (`IL2026`, `IL3050`, `IL2075`) and run identically; expression trees and `dynamic` are in scope.

<a id="method"></a>
## Method & re-running

Corpus: 320 candidate SDK-style `Exe` projects (`net5.0+`, retargeted to `net11.0`) from pinned commits of `dotnet/samples` (`ab42c8a4`) and `dotnet/docs` (`705acf6d`) via `tools/compat/discover.py` (`programs.tsv` / `excluded.tsv`). Each runs twice under `dotnet app.dll` (`TZ=UTC`, invariant culture, 30 s timeout — non-deterministic, interactive, broken upstream, or `PlatformNotSupportedException` apps are **SKIPPED**), then under `csharpc App.csproj -c Release` (`-O2`, 600 s timeout), then twice under `dotnet publish -p:PublishAot=true`. CI runs `.github/workflows/compat.yml` weekly (~20 min); locally:

```bash
export PATH=$HOME/.dotnet11:$PATH
tools/compat/run.sh -j 2                            # fetch + full corpus
tools/compat/run.sh --no-fetch --no-aot -j 2 linq   # filter, skip AOT
python3 -I tools/compat/analyze.py /tmp/compat-work
tools/compat/repro.sh tools/compat/repros/*.cs
```

<a id="il-survey"></a>
## IL front-end survey

`tools/il-survey/survey.py` compiles the 52 most-downloaded pure-IL NuGet packages (`packages.txt`) via `csharpc --il-survey -O0 --emit llvm-bc` ([ADR 0010](adr/0010-il-frontend.md)). `Newtonsoft.Json`, `Dapper`, `NodaTime`, `AutoMapper`, `HtmlAgilityPack`, `RestSharp`, and `ImageSharp` report zero missing library members. `TypedReference` IL opcodes (`mkrefany`, `refanytype`, `refanyval`) are supported in the IL front-end, while `jmp`, `arglist`, `ckfinite`, and undocumented source `__makeref`/`__reftype`/`__refvalue` remain explicit diagnostics. Re-run: `python3 -I tools/il-survey/survey.py --jobs 1 --out il-survey.md`.

### Roslyn and csharpc

`--il-survey=Microsoft.CodeAnalysis,Microsoft.CodeAnalysis.CSharp,csharpc` (`target: roslyn`, 16 shards) leaves only the intentional `Assembly.LoadFrom` diagnostic. End-to-end, `tests/projects/il/IlRoslynHostApp` matches `dotnet run` byte-for-byte in CI `Bootstrap`, and self-compiling `csharpc` (`159,693` IL + `144,969` corelib methods) passes at `-O0` and `-O2` ([benchmarks.md](benchmarks.md#upstream-net-11-parity-and-self-hosting)).

### ASP.NET Core and the TechEmpower app

csharpc handles `<FrameworkReference Include="Microsoft.AspNetCore.App">` (`--framework Microsoft.AspNetCore.App`), loading 95 ASP.NET Core assemblies from framework IL ([ADR 0023](adr/0023-framework-il-first.md)). It compiles TechEmpower's unmodified `Platform` entry (`benchmarks/techempower/app`, `net11.0`) via `csharpc Platform.dll`, `csharpc Platform.csproj` (with Razor/RazorSlices and `[InterceptsLocation]` config binding), `dotnet publish -p:PublishAot=true` via `Csharpc.PublishAot.targets` (`tests/publish-aot.sh platform`), and plain `dotnet publish -p:PublishAot=true` on the zero-ILCompiler fork SDK (`tools/dotnet-fork/`, `58/58` checks in `tests/dotnet-fork.sh`). All 7 test types pass `tfb_verify.py` (`pg_stat_statements`) and match NativeAOT/JIT transcripts ([benchmarks.md](benchmarks.md#aspnet-core-techempower)); `tools/m8-aot-suite/` passes `32/32` `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` suites and `tools/m8-libs-aot-suite/` passes `59/59` `TrimmingTests`.

| Area | Implementation | Verification & explicit diagnostics |
|---|---|---|
| `HttpClient` & HTTP/1.1 | Framework `System.Net.Http` IL (`SocketsHttpHandler`, `System.Net.Http.Json`), `Uri`, `Sockets`, `NameResolution` | Samples `1000–1009` (`TcpListener` loopback); HTTP/2 needs server ALPN `h2`; HTTP/3/QUIC & NTLM/Negotiate throw `NotSupportedException` |
| System proxies | Framework `MacProxy` (CFNetwork + reverse thunk) & `HttpWindowsProxy` (WinINet + registry watcher) | macOS `NetworkInterface` uses `getifaddrs` shadow (`corelib/Net/NetworkInterfaces.cs`); Linux/Windows use framework IL |
| TLS (`SslStream`, `https://`) | Framework `System.Net.Security` IL over OpenSSL 3 (Linux), Apple shim (macOS), SChannel/CNG (Windows) ([ADR 0022](adr/0022-tls.md)) | Samples `1101–1103`, `1180–1182` (`localhost` `::1 -> 127.0.0.1` fallback); WASI throws `PlatformNotSupportedException` |
| X.509 certificates | Framework `System.Security.Cryptography` IL (PEM/DER/PKCS#12, `X509Chain`, `X509Store`, ECDSA/DSA/RSA) | Sample `1100_x509_certificates` and per-OS crypto/TLS suites |
| Logging & reflection limits | NativeAOT-aligned trim boundaries | `AddConsole` config binding (`Array.CreateInstance` unseen array type); `MemberInfo`-typed `Type` queries throw `NotSupportedException` |

## Expression trees

`System.Linq.Expressions` compiles from framework IL ([ADR 0023](adr/0023-framework-il-first.md)) and `Compile()` runs its interpreter (`RuntimeFeature.IsDynamicCodeSupported = false`), matching NativeAOT. Lambda trees lower through `FunctionCodeGen.ExpressionTrees.cs` and `RoslynClosureModel` (`ModuleCodeGen.DisplayClasses.cs`) plus `DynamicDelegateAugments.CreateObjectArrayDelegate` thunks. Anonymous types, interpolated strings, method groups, rectangular array indexing, `ref`/`out` args, delegate combination, capturing-lambda/generic closures, and dynamic name-based `Expression.Field/Property/Call` stay explicit `CSLLVM0001` / `NotSupportedException` diagnostics. Pay-for-play pruning (`csrt_LazyInterface`, [03-lowering.md](03-lowering.md)) keeps `lambda-expressions` smaller than NativeAOT (`2.24 vs 2.34 MB`), tested by samples `672–676` and `IlExpressionTreesApp`.
