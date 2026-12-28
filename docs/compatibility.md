# Real-World Compatibility & Parity

To measure real-world compatibility rather than just synthetic samples, `csharpc` is tested against unmodified Microsoft console apps, upstream `.NET 11` NativeAOT suites, the most-downloaded pure-IL NuGet packages, Roslyn self-hosting, and the ASP.NET Core TechEmpower benchmark.

| Measure | Latest verdict | Comparison vs NativeAOT |
|---|---|---|
| Microsoft corpus (`Compatibility`) | **247 / 249 (99.2 %)** parity (remaining 2 resolved on `main`) | Median size **286 vs 1,338 KiB** (smaller on 237/247); compile time `8.9 vs 6.5 s` |
| `dotnet/sdk` `v11.0.100` `PublishAot` | **34 / 34 (100 %)** (`tests/sdk-publish-aot.sh`) | Separate Linux `.dbg` split, analyzers, TFM diagnostics, and `NativeLib` |
| `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` | **32 / 32 (100 %)** (`tools/m8-aot-suite/`) | Median **361 vs 1,716 KiB** (`19.8 vs 11.5 s` publish; 24 tracked exclusions) |
| `dotnet/runtime` `v11.0.0` `TrimmingTests` | **59 / 59 (100 %)** across 25 libraries (`tools/m8-libs-aot-suite/`) | **58 / 59** smaller; median **1,485 vs 2,455 KiB** (`1.65×` smaller; `43.3 vs 9.7 s` publish) |
| NuGet IL survey (52 pure-IL packages) | Major libraries report 0 missing members | IL `TypedReference` opcodes supported; `jmp`, `arglist`, `ckfinite`, and source `__makeref`/`__reftype`/`__refvalue` stay diagnostics |
| Roslyn and `csharpc` IL closure | `IlRoslynHostApp` matches `dotnet run`; self-compile green | Only the intentional `Assembly.LoadFrom` diagnostic remains |
| ASP.NET Core TechEmpower (`Platform`, CLI) | **212 better, 224 ties, 20 worse** of 456 metrics (`0` errors, `37/37` levels) | Executable `15.90 vs 16.18 MiB`, container `32.19 vs 32.47 MiB`, start-up `631 vs 669 ms` (tie), `1.1×–5.9×` lower peak RSS |
| ASP.NET Core TechEmpower (`Platform`, `PublishAot`) | **219 better, 226 ties, 11 worse** of 456 metrics (`0` errors, `37/37` levels; zero-ILCompiler fork SDK, `51881647095` — `report` exited `1` solely on a transient `interim` JIT Docker failure; PGO `51881652145`: `174/270/12`, `Plaintext 19/30/0`) | Default: exe `16.24 vs 16.17 MiB`, image `32.52 vs 32.45 MiB`, start-up `457 vs 445 ms` (tie), idle RSS `31.2 vs 38.6 MiB`, build `91 vs 26 s` · PGO: exe `15.74`, image `32.03`, `428 ms`, `30.8 MiB`, `273 vs 34 s` |

## NativeAOT parity

The headline metric ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)) asks a straightforward question: out of the programs that NativeAOT (`dotnet publish -p:PublishAot=true`) compiles and runs identically to the JIT, how many does `csharpc` match? See [Method & re-running](#method--re-running) for how the corpus is built and scored.

Baseline snapshot: scheduled `Compatibility` run of `2026-12-06` on `main` (hosted `ubuntu-24.04` runner, .NET SDK `11.0.100`, Linux x86-64, 320 programs; subsequent `standard-query-operators` mismatch from run `50605726433` resolved in [#1171](https://github.com/jonathanperis/csharpc/pull/1171)):

| Metric | Count |
|---|---:|
| compared (not skipped under .NET) | 276 |
| NativeAOT-unsupported (out of the denominator) | 27 |
| **NativeAOT-working (the denominator)** | **249** |
| **parity: csharpc PASS among them** | **247 (99.2 %)** |
| csharpc COMPILE-UNSUPPORTED among them | 1 |
| csharpc RUNTIME-DIFF among them | 1 |
| csharpc COMPILE-ERROR / COMPILE-CRASH / RUNTIME-CRASH among them | 0 / 0 / 0 |

What stands out in those numbers:

- **Zero compiler or runtime crashes:** Neither `COMPILE-ERROR`, `COMPILE-CRASH`, nor `RUNTIME-CRASH` occurred on any of the 249 NativeAOT-working programs.
- **Remaining NativeAOT-working items are resolved on `main`:** `SystemTextJsonSamples` passes (`PASS NATIVEAOT-OK`), `samples-parallel-PLINQ-PLINQ` and `KeepingAsyncMethodsAlive` are excluded as `SCHEDULING_DEPENDENT`, and the `standard-query-operators` shared-generic anonymous-type array `MethodTable` mismatch from run `50605726433` is fixed in [#1171](https://github.com/jonathanperis/csharpc/pull/1171).
- **Size and compile time across the 247 shared apps:** executable size median 286 KiB vs 1,338 KiB (median ratio `0.22`, smaller on 237 of 247; max `7,180 vs 7,515 KiB`); compile time median 8.9 s vs 6.5 s (faster on 32 of 247).
- **Against the JIT baseline:** `csharpc` passes **259/276 (93.8 %)** compared to the JIT (`94.5 %` of the 274 compiled; 12 `RUNTIME-CRASH` cases are reflection-based `System.Text.Json` apps that NativeAOT also rejects by default). `csharpc` also passes 12 of the 27 programs NativeAOT cannot run. Seven in-scope apps publish with trim/AOT warnings (`IL2026`, `IL3050`, `IL2075`) and still produce identical output. Expression trees and `dynamic` are included in the corpus.

<a id="method"></a>
## Method & re-running

The corpus collects 320 SDK-style `Exe` projects (`net5.0+`, retargeted to `net11.0`) from pinned commits of `dotnet/samples` (`ab42c8a4`) and `dotnet/docs` (`705acf6d`) using `tools/compat/discover.py` (`programs.tsv` and `excluded.tsv`).

Each project runs twice under `dotnet app.dll` (`TZ=UTC`, invariant culture, 30 s timeout). Programs that are non-deterministic, interactive, broken upstream, or throw `PlatformNotSupportedException` are marked **SKIPPED**. The remaining projects are built with `csharpc App.csproj -c Release` (`-O2`, 600 s timeout) and run twice under `dotnet publish -p:PublishAot=true`.

GitHub Actions runs `.github/workflows/compat.yml` weekly (~20 min). You can run it locally too:

```bash
export PATH=$HOME/.dotnet11:$PATH
tools/compat/run.sh -j 2                            # fetch and run the full corpus
tools/compat/run.sh --no-fetch --no-aot -j 2 linq   # filter by name, skip NativeAOT
python3 -I tools/compat/analyze.py /tmp/compat-work
tools/compat/repro.sh tools/compat/repros/*.cs
```

<a id="il-survey"></a>
## IL front-end survey

To stress-test the IL front-end beyond small samples, `tools/il-survey/survey.py` compiles the 52 most-downloaded pure-IL NuGet packages (`packages.txt`) via `csharpc --il-survey -O0 --emit llvm-bc` ([ADR 0010](adr/0010-il-frontend.md)).

Major libraries — including `Newtonsoft.Json`, `Dapper`, `NodaTime`, `AutoMapper`, `HtmlAgilityPack`, `RestSharp`, and `ImageSharp` — report zero missing library members. In the IL front-end, `TypedReference` opcodes (`mkrefany`, `refanytype`, and `refanyval`) are supported. Only `jmp`, `arglist`, `ckfinite`, and undocumented C# source keywords (`__makeref`, `__reftype`, and `__refvalue`) remain explicit diagnostics.

To re-run the survey locally:

```bash
python3 -I tools/il-survey/survey.py --jobs 1 --out il-survey.md
```

### Roslyn and `csharpc`

Running `--il-survey=Microsoft.CodeAnalysis,Microsoft.CodeAnalysis.CSharp,csharpc` (`target: roslyn`, 16 shards) leaves only the intentional `Assembly.LoadFrom` diagnostic. End to end, `tests/projects/il/IlRoslynHostApp` matches `dotnet run` byte for byte in CI's `Bootstrap` job, and self-compiling `csharpc` itself (`159,693` IL methods plus `144,969` corelib methods) passes at both `-O0` and `-O2` ([benchmarks.md](benchmarks.md#upstream-net-11-parity-and-self-hosting)).

### ASP.NET Core and the TechEmpower app

`csharpc` supports `<FrameworkReference Include="Microsoft.AspNetCore.App">` (`--framework Microsoft.AspNetCore.App`), loading 95 ASP.NET Core assemblies straight from framework IL ([ADR 0023](adr/0023-framework-il-first.md)).

It compiles TechEmpower's unmodified `Platform` app (`benchmarks/techempower/app`, `net11.0`) through every integration mode:

- Direct IL (`csharpc Platform.dll`)
- Direct project (`csharpc Platform.csproj`, including Razor/RazorSlices and `[InterceptsLocation]` configuration binding)
- `dotnet publish -p:PublishAot=true` via `Csharpc.PublishAot.targets` (`tests/publish-aot.sh platform`)
- Plain `dotnet publish -p:PublishAot=true` on the zero-ILCompiler fork SDK (`tools/dotnet-fork/`, `58/58` checks in `tests/dotnet-fork.sh`)

All 7 TechEmpower test types pass `tfb_verify.py` (`pg_stat_statements`) and match NativeAOT and JIT transcripts ([benchmarks.md](benchmarks.md#aspnet-core-techempower)). Separately, `tools/m8-aot-suite/` passes `32/32` `dotnet/runtime` `v11.0.0` `src/tests/nativeaot/` suites and `tools/m8-libs-aot-suite/` passes `59/59` `TrimmingTests`.

| Area | How it works | Verification & boundaries |
|---|---|---|
| `HttpClient` & HTTP/1.1 | Framework `System.Net.Http` IL (`SocketsHttpHandler`, `System.Net.Http.Json`), `Uri`, `Sockets`, and `NameResolution`. | Samples `1000–1009` (`TcpListener` loopback). HTTP/2 requires server ALPN `h2`; HTTP/3/QUIC and NTLM/Negotiate throw `NotSupportedException`. |
| System proxies | Framework `MacProxy` (CFNetwork with reverse thunk) and `HttpWindowsProxy` (WinINet with registry watcher). | macOS `NetworkInterface` uses a `getifaddrs` shadow; Linux and Windows use framework IL directly. |
| TLS (`SslStream`, `https://`) | Framework `System.Net.Security` IL over OpenSSL 3 (Linux), Apple's shim (macOS), and SChannel/CNG (Windows) ([ADR 0022](adr/0022-tls.md)). | Samples `1101–1103` and `1180–1182` (with `localhost` `::1` to `127.0.0.1` fallback). WASI throws `PlatformNotSupportedException`. |
| X.509 certificates | Framework `System.Security.Cryptography` IL covering PEM, DER, PKCS#12, `X509Chain`, `X509Store`, ECDSA, DSA, and RSA. | Sample `1100_x509_certificates` plus per-OS crypto and TLS suites. |
| Logging & reflection | Follows NativeAOT's trim boundaries. | `AddConsole` config binding (`Array.CreateInstance` on unseen array types) and `MemberInfo`-typed `Type` queries throw `NotSupportedException`. |

## Expression trees

`System.Linq.Expressions` compiles from framework IL ([ADR 0023](adr/0023-framework-il-first.md)), and `Compile()` executes through its interpreter (`RuntimeFeature.IsDynamicCodeSupported = false`), matching NativeAOT. Lambda expression trees lower through Roslyn's closure model and `DynamicDelegateAugments.CreateObjectArrayDelegate` thunks.

A few expression-tree shapes remain explicit `CSLLVM0001` or `NotSupportedException` diagnostics: anonymous types, interpolated strings, method groups, rectangular array indexing, `ref`/`out` arguments, delegate combination, capturing-lambda or generic closures, and dynamic name-based `Expression.Field`, `Property`, or `Call`. Thanks to pay-for-play pruning (`csrt_LazyInterface`, [lowering.md](lowering.md)), `lambda-expressions` compiles smaller than NativeAOT (`2.24 vs 2.34 MB`), covered by samples `672–676` and `IlExpressionTreesApp`.
