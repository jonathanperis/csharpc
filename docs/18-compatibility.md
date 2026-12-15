# 18 — Real-world compatibility report

> **At a Glance** · Measures unmodified C# programs, pure-IL NuGet closures, Roslyn/self-hosting, and ASP.NET
> Core / TechEmpower against .NET 11 and NativeAOT (`PublishAot`).

| Measure | Latest verdict | Key comparison vs NativeAOT |
|---|---|---|
| Microsoft corpus (`Compatibility`) | **247 / 249 (99.2 %)** parity (last 2 fixed on `main`: `#657`, `#658`) | Median size **286 vs 1,338 KiB** (`237/247` smaller); compile `8.9 vs 6.5 s` |
| NuGet IL survey (52 pure-IL pkgs) | `#146` closed; major libraries report 0 missing members | `#168` keeps `jmp`, `arglist`, `TypedReference`, `ckfinite` as diagnostics |
| Roslyn + csharpc IL closure | `IlRoslynHostApp` matches `dotnet run`; self-compile green | Only `Assembly.LoadFrom` diagnostic remains (`4` -> `0` blockers) |
| ASP.NET Core TechEmpower (`Platform`) | **203 better, 237 ties, 16 worse** of 456 metrics (0 errors) | Start-up `343 vs 551 ms`, size `15.94 vs 16.18 MiB`, `1.6×–11×` lower RSS |

## NativeAOT parity

The headline metric ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)): of the programs NativeAOT
(`dotnet publish -p:PublishAot=true`) builds and runs identically to the JIT, how many does csharpc match
([Method](#method), step 5)?

Latest run (scheduled `Compatibility` run of 2026-12-06 on `main`, hosted `ubuntu-24.04` runner, .NET SDK
`11.0.100`, Linux x86-64, 320 programs):

| Metric | Count |
|---|---:|
| compared (not skipped under .NET) | 276 |
| NativeAOT-unsupported (out of the denominator) | 27 |
| **NativeAOT-working (the denominator)** | **249** |
| **parity: csharpc PASS among them** | **247 (99.2 %)** |
| csharpc COMPILE-UNSUPPORTED among them | 1 |
| csharpc RUNTIME-DIFF among them | 1 |
| csharpc COMPILE-ERROR / COMPILE-CRASH / RUNTIME-CRASH among them | 0 / 0 / 0 |

- **Remaining 2 in-scope items fixed on `main`:** `SystemTextJsonSamples` (`#655` / PR `#658`, verified
  `PASS NATIVEAOT-OK`) and `samples-parallel-PLINQ-PLINQ` (`#656` / PR `#657`, excluded as
  `SCHEDULING_DEPENDENT`).
- **Size and compile time (247 shared programs):** executable size median 286 KiB vs 1,338 KiB (median ratio
  `0.22`, smaller on 237 of 247; max `7,180 vs 7,515 KiB`); compile time median 8.9 s vs 6.5 s (ratio `1.48`,
  faster on 32 of 247; earlier 2026-10-25 run measured `5.7 vs 7.1 s`).
- **JIT baseline:** **259 of 276 (93.8 %)** pass against the JIT (`94.5 %` of the 274 compiled; 12
  `RUNTIME-CRASH` are reflection-based `System.Text.Json` apps matching NativeAOT's default). 7 in-scope apps
  publish with trim/AOT warnings (`IL2026`, `IL3050`, `IL2075`) and run identically; expression trees
  ([Expression trees](#expression-trees)) and `dynamic` ([ADR 0019](adr/0019-dynamic.md)) are in scope.

<details>
<summary>Run history (2026-10-22 to 2026-12-06) and NativeAOT exclusion breakdown (27 programs)</summary>

| Run | JIT pass rate | NativeAOT parity |
|---|---|---|
| 2026-10-22 (first, 283 compared) | 40.6 % (115) | n/a |
| After globalization & JSON rounds | 52.5 % -> 65.0 % -> 67.5 % | n/a |
| First parity run & rounds 1–3 | 86.2 % -> 93.8 % | 80.6 % -> 88.7 % -> 95.9 % -> 97.2 % |
| 2026-10-30 | | **100 % (249 of 249)** |
| 2026-11-01 (fixed in `#163`) | 96.0 % | 98.4 % (242 of 246) |
| 2026-12-06 (latest; remaining 2 fixed in `#657`, `#658`) | 93.8 % | **99.2 % (247 of 249)** |

Of the 27 NativeAOT-unsupported programs (15 crashes: 13 reflection `System.Text.Json`, `built-in-types`,
`generics`; 12 output diffs: stack traces, finalizers, exception texts, converter fallbacks, async background
ordering), **csharpc passes 12** (`2` crashes, `10` diffs). Of the remaining 15, 12 are reflection-based
`System.Text.Json` crashes matching NativeAOT, 1 (`generics`) stops at `COMPILE-UNSUPPORTED`, 1 (`converters`)
matches NativeAOT's trimmed reflection fallback, and 1 (`KeepingAsyncMethodsAlive`) prints a background
ordering difference.

</details>

## Method

Corpus: 320 candidate SDK-style `Exe` projects (`net5.0+`, retargeted to `net11.0`) from pinned commits of
[dotnet/samples](https://github.com/dotnet/samples) (`ab42c8a4`) and
[dotnet/docs](https://github.com/dotnet/docs) (`705acf6d`), discovered by `tools/compat/discover.py`
(`tools/compat/programs.tsv` and `excluded.tsv`, excluding NuGet packages, libraries, Worker/Web/GUI/Framework
targets, networking, hosting, and process loading).

1. **Oracle:** `dotnet build -c Release` + two `dotnet app.dll` runs (`TZ=UTC`, invariant culture, `/dev/null`
   stdin, 30 s timeout). Non-deterministic (30), interactive timeout (5), broken upstream (4), or
   `PlatformNotSupportedException` (1) apps are **SKIPPED**.
2. **csharpc:** `csharpc App.csproj -c Release -o app` (`-O2`, 600 s timeout) -> `PASS`,
   `COMPILE-UNSUPPORTED` (`CSLLVM0001`/`0002`/`0005`), `COMPILE-CRASH` (timeout/signal/exit 70),
   `COMPILE-ERROR`, `RUNTIME-CRASH`, or `RUNTIME-DIFF`.
3. **NativeAOT parity:** `dotnet publish -c Release -r <rid> -p:PublishAot=true`, run twice; marked
   `NATIVEAOT-OK` only if output matches JIT on both runs (ignoring non-fatal `IL2xxx`/`IL3xxx` warnings).
   Non-deterministic single-case diffs trigger a 3rd JIT run to filter out clock/timing flakes.

## Re-running

On CI, `.github/workflows/compat.yml` runs weekly and manually (~20 min), publishing `results.tsv`,
`summary.md`, and diffs/logs. Locally (`tools/compat/run.sh`):

```bash
export PATH=$HOME/.dotnet11:$PATH
tools/compat/run.sh -j 2                         # fetch corpus + run all (~hours)
tools/compat/run.sh --no-fetch --no-aot -j 2 linq # filter without NativeAOT
python3 -I tools/compat/analyze.py /tmp/compat-work
tools/compat/repro.sh tools/compat/repros/*.cs
```

<details>
<summary>Historical corpus blocker log and fixed bugs (samples 220–555)</summary>

Every blocker found in compatibility runs received a minimal reproducer (`tools/compat/repros/`) and a
regression sample recorded from `.NET`:

- **Early corelib blockers (`samples 250–258`, 32 apps unblocked):** `StringBuilder.Append($"...")`,
  `Console.ReadKey`/`KeyAvailable`/UTF-8 encoding, `Argument*Exception.ThrowIf*` & `ObjectDisposedException`,
  `string.Split`/`Create`/windowed searches, enum formatting & `ValueType` boxing, deriving from
  `EventArgs`/`Attribute`, property/indexer deconstruction, `DateTime.ParseExact`/`DateOnly`/`TimeOnly`, and
  `Nullable<T>` boxing fixes.
- **JSON & library members (`samples 310–326`, `480–487`):** `System.Text.Json` migrated to .NET's framework IL
  (`#286`, [12-corelib.md](12-corelib.md#systemtextjson)), plus `DateTimeOffset`, `MemoryPool<T>`,
  `MemoryExtensions`, `Convert`, `Task.WaitAsync`, `extern` `BadImageFormatException`, and
  `Array.GetEnumerator`.
- **NativeAOT parity rounds 1 & 2 (`samples 490–555`, 80.6 % -> 95.9 % -> 100 %):** Boxed primitives as
  `IFormattable`/`IComparable`, `Task.Status`/`Id`/`WaitAll`/`WaitAny`, `Convert`/`IConvertible`, small-int
  `CompareTo`, `TaskExtensions.Unwrap`, `System.Uri` framework IL (`#442`), `CancellationTokenSource(TimeSpan)`,
  list patterns on `List<T>`, `FileStream` async, `ArrayList`/`Hashtable`/`OrderedDictionary`, `SearchValues`,
  `[FieldOffset]` explicit layout, `System.IO.Compression` & `System.Formats.Tar` IL, OS crypto (`Aes`, `RSA`,
  HMAC, PBKDF2), `Encoding` fallbacks, `System.Xml`/`System.Xml.Linq`, `SynchronizationContext`/`AsyncLocal<T>`,
  `Partitioner`/`Barrier`/PLINQ, and `Monitor.Wait` pulse race.
- **Fixed silent wrong-output & crash bugs (`samples 220–229`, `tools/compat/repros/`):** Arrays implementing
  non-generic `IEnumerable`/`IList` (`oftype_object_array.cs`), `NaN` pattern `Equals` semantics
  (`nan_constant_pattern.cs`), implicit SDK `NET*` defines (`tfm_define_constants.cs`), lazy CoreCLR static
  ctors (`static_ctor_eager.cs`), Unicode `OrdinalIgnoreCase` (`ordinal_ignore_case_non_ascii.cs`),
  `Array.Copy` exception text (`array_copy_negative_length_message.cs`), `Exception.ToString()` stack traces
  (`exception_tostring_stack_trace.cs`, [ADR 0012](adr/0012-stack-traces.md)), C# 14 extension-member
  lambdas/static calls, C# 15 `union` lowering, `<StartupObject>`, and `ProjectReference` per-project
  diagnostics.

</details>

<a id="il-survey"></a>
## IL front-end survey

`tools/il-survey/survey.py` compiles the 52 most-downloaded pure-IL NuGet packages (`tools/il-survey/packages.txt`)
with `csharpc --il-survey -O0 --emit llvm-bc`, lowering every non-generic method cleanly from IL
([ADR 0010](adr/0010-il-frontend.md)).

- **Status (`#146` closed, `#168` decided):** All 52 survey packages and ranked BCL work (`MathF`, reflection
  lookups, generic local functions, `System.Numerics` vectors) are closed. `Newtonsoft.Json`, `Dapper`,
  `NodaTime`, `AutoMapper`, `HtmlAgilityPack`, `RestSharp`, and `ImageSharp` report zero missing library
  members; `jmp`, `arglist`, `TypedReference`, and `ckfinite` stay explicit diagnostics (`#168`).
- **Re-run:** `python3 -I tools/il-survey/survey.py --jobs 1 --out il-survey.md` (`--only Id1,Id2` for a
  subset; CI `IL survey` shards across 13 jobs).

<details>
<summary>Initial 52-package NuGet survey breakdown (2026-10-23 to 2026-11-07)</summary>

The 2026-10-23 run hit 26,030 diagnostics (reflection `System.Type` in 40 packages, BCL value types in 29,
small BCL helpers in 10–23, derived BCL classes in 8–17, runtime codegen in 9–10). All except runtime
`Reflection.Emit` are now implemented (expression trees are interpreted). Note: `System.Xml.Linq` diagnostics
reported on trivial consumers come from `System.ComponentModel.TypeConverter`'s unreached designer component;
real LINQ-to-XML consumers compile `System.Xml.Linq` from framework IL cleanly (sample `1235`).

</details>

### Roslyn and csharpc

`--il-survey=Microsoft.CodeAnalysis,Microsoft.CodeAnalysis.CSharp,csharpc` (`target: roslyn`, 16 shards) lowers
every non-generic method of Roslyn and `csharpc.dll` itself:

| Survey run (CI) | Roslyn | csharpc | Framework IL | Total failing methods |
|---|---:|---:|---:|---:|
| 2026-10-24 (start -> corelib IL) | 994 -> 170 | 102 -> 77 | 25 -> 41 (+1) | 1,111 -> 289 |
| 2026-10-31 (Roslyn 5.12 -> final) | 73 -> 32 | 17 -> 2 | 3 -> 2 (+2) | 101 -> 38 |
| 2026-11-07 (`main` -> `fix/m5-il-leftovers`) | 27 -> 4 | 3 -> 0 | 2 -> 0 | 32 -> 4 |

The final 4 methods were 3 `Mutex` calls (implemented in `#174`) and 1 `Assembly.LoadFrom` call (intentional
closed-world diagnostic). End-to-end validation: `tests/projects/il/IlRoslynHostApp` compiles Roslyn from
NuGet, parses/binds/emits an image in memory, and prints byte-identical output and PE hash to `dotnet run` (CI
`Bootstrap`, ~4m22s / 8.4 GB on 2 threads); `csharpc` compiling itself (`159,693` IL + `144,969` corelib
methods) is tracked under [06-roadmap.md](06-roadmap.md#m6--bootstrapping).

<details>
<summary>Fixed Roslyn/IL survey blockers (2026-10-31 to 2026-11-07)</summary>

Omitted layout primitives (overlapping explicit fields, low `Pack`), `Parallel.For`/`ForEach`, nested tuple
arguments in generics, pointer arrays/fields in generic equality, COM stubs (`CSLLVM0008`), SHA-2/3/MD5,
`CollectionsMarshal.GetValueRefOrAddDefault`, `BigInteger`, `Encoding.RegisterProvider`,
`Assembly.GetManifestResourceStream`, `DeflateStream` restore heap limits, `Debugger.Break`,
`RuntimeReflectionExtensions`, `Delegate.CreateDelegate`, `ComTypes` structs, and two latent verifier/codegen
fixes (ref-struct `Equals`, `IntPtr + int`, sample `1238`; variance sample `726`, `StringBuilder` IL `#304`
sample `732`, static ctor before P/Invoke `730`, `Process.Start` `731`).

</details>

### ASP.NET Core and the TechEmpower app

csharpc handles `<FrameworkReference Include="Microsoft.AspNetCore.App">` (`--framework
Microsoft.AspNetCore.App`), taking 95 ASP.NET Core assemblies from framework IL
([ADR 0013](adr/0013-framework-il.md)) and compiling TechEmpower's unmodified `Platform` entry
(`benchmarks/techempower/app`, `57d92fb`, `net11.0`) both via `dotnet build` + `csharpc Platform.dll` and
`csharpc Platform.csproj` (with Razor/RazorSlices and `[InterceptsLocation]` config-binding interceptors,
`tests/projects/cli/ConfigBinding`). All 7 test types pass `tfb_verify.py` (`pg_stat_statements`) and match
NativeAOT/JIT transcripts (`203 better, 237 ties, 16 worse` of 456 metrics on 2026-12-14,
[06-roadmap.md](06-roadmap.md#m7--techempower-the-csharpc-cli-beats-nativeaot)).

**Networking, HTTP, TLS, and X.509 surface (Linux, macOS, Windows):**

| Area | Implementation | Verification & explicit diagnostics |
|---|---|---|
| `HttpClient` & HTTP/1.1 | Framework `System.Net.Http` IL (`SocketsHttpHandler`, `System.Net.Http.Json`), `System.Uri`, `Sockets`, `NameResolution` (`#423`, `#441`, `#442`) | Samples `1000–1009` (`TcpListener` loopback); HTTP/2 requires server ALPN `h2`; HTTP/3/QUIC & NTLM/Negotiate throw `NotSupportedException` |
| System proxies | Framework `MacProxy` (CFNetwork + `GetFunctionPointerForDelegate`) & `HttpWindowsProxy` (WinINet + registry watcher) | macOS `NetworkInterface` uses `getifaddrs` shadow (`corelib/Net/NetworkInterfaces.cs`); Linux/Windows use framework IL |
| TLS (`SslStream`, `https://`) | Framework `System.Net.Security` IL over OpenSSL 3 (Linux), Security.framework (macOS), SChannel/CNG (Windows) ([ADR 0022](adr/0022-tls.md)) | Samples `1101–1103`, `1180–1182` (`localhost` `::1 -> 127.0.0.1` fallback); WASI throws `PlatformNotSupportedException` |
| X.509 certificates | Framework `System.Security.Cryptography` IL (PEM/DER/PKCS#12, `X509Chain`, `X509Store`, ECDSA/DSA/RSA) | Sample `1100_x509_certificates` and crypto/TLS suites per OS |
| Host logging & reflection gaps | Explicit stops matching NativeAOT trim rules | `AddConsole` config binding (`Array.CreateInstance` on unseen array type); `MemberInfo`-typed `Type` queries throw `NotSupportedException` |

<details>
<summary>ASP.NET Core, Kestrel, Npgsql, and HTTP lowering details (samples 840–849, 1000–1182)</summary>

- **`aspnetcore` IL survey (`tools/il-survey/aspnetcore.sh`, 58 assemblies):** Cut failures from `2,974 ->
  1,806` (`Stream` virtual/async surface, runtime-async `MethodImplOptions.Async` methods via
  [10-async.md](10-async.md#runtime-async-methods-from-il), `ReadOnlySequence<T>`/`SequenceReader<T>`,
  `SearchValues`, `RuntimeFeature.IsDynamicCode*` = false folding, `DateTimeOffset`, `MemoryPool<T>`,
  `SocketAsyncEventArgs`, `AsyncLocal<T>`).
- **Platform entry fixes (`samples 840–849`):** TCP `SO_REUSEADDR`/`SO_REUSEPORT`, non-blocking
  `Connect`/`Select`, async `NetworkStream` cancellation, Npgsql `Dns.GetHostAddressesAsync`/SCRAM
  `string.Normalize`/HMACSHA256/`EventCounters` (`#455`), `MemoryCache` `AlternateLookup<ReadOnlySpan<char>>`,
  RazorSlices `[DynamicDependency]` lazy invokers (`ModuleCodeGen.LazyInvokers.cs`), `NullabilityInfoContext`
  ([ADR 0018](adr/0018-reflection-metadata.md)), and `Assembly.DefinedTypes`/`GetTypes()`.
- **`HttpClient` & socket details:** `TaskCompletionSource` derivations over `csrt` task structs
  ([10-async.md](10-async.md#tasks-and-the-scheduler)), epoll continuations dispatched to the thread pool to
  prevent `Send` deadlocks (sample `1008`), `Span(null, 0)` empty spans (`1004`), and Windows zlib-ng/brotli
  decompression ([16-interop-io.md](16-interop-io.md#binding)). A minimal `GetStringAsync` binary is `3.2 MB` at
  `-O2`.

</details>

## Expression trees

`System.Linq.Expressions` compiles from framework IL ([ADR 0013](adr/0013-framework-il.md)) and `Compile()`
uses the interpreter (`RuntimeFeature.IsDynamicCodeSupported = false`), matching NativeAOT. Lambdas converted
to `Expression<T>` / `LambdaExpression` lower through `FunctionCodeGen.ExpressionTrees.cs` and
`RoslynClosureModel` (`ModuleCodeGen.DisplayClasses.cs`) using Roslyn's closure layout
(`value(Program+<>c__DisplayClass1_0).y`) and `DynamicDelegateAugments.CreateObjectArrayDelegate` thunks
(`ModuleCodeGen.ObjectArrayDelegates.cs`).

- **Explicit diagnostics (`CSLLVM0001` / `NotSupportedException`):** Anonymous types, interpolated strings,
  method-group conversions, rectangular array indexing, `ref`/`out` args, delegate combination, trees inside
  capturing lambdas or generic display classes, merged release closure scopes, non-block/loop/using variable
  declarations, and dynamic name-based `Expression.Field/Property/Call` or `MakeArrayType(rank)`.
- **Pay for play & verification:** Programs without expression trees link none of the interpreter; pruning
  (`csrt_LazyInterface`, [03-lowering.md](03-lowering.md)) keeps `lambda-expressions` at `2.24 MB / 29.7 s`
  (NativeAOT `2.34 MB`), `ExpressionTreeExample` at `2.40 MB / 46.6 s` (NativeAOT `3.04 MB`), and
  `benchmarks/programs/exprtree.cs` at `2.09 MB / ~31 s`. Tested by samples `672–676` and
  `tests/projects/il/IlExpressionTreesApp`.
