# 06 — Roadmap

Status legend: ✅ supported (differential-tested against .NET 11) · 🟡 partial · ⬜ planned · ❌ out of scope (same limits as NativeAOT)

The measuring stick is the conformance corpus ([09-conformance.md](09-conformance.md)): **100 %** of its 195
feature programs, with **zero wrong-output cases** — every failure is a clean "not supported by csharpc yet"
diagnostic. The differential suite (`tests/samples`, 991 programs recorded from real .NET) runs at -O0 and -O2 on
five platforms in CI ([05-testing.md](05-testing.md)).

## Milestone status

The order is fixed by the owner: M2–M6 first, then M7, M8, M9. **A milestone is done only when none of its bullets
is open**; M7 and later are not worked on until M2–M6 are done. Where a bullet has no issue of its own, the section
of the milestone below says where it is tracked.

| Milestone | Status | What is open |
|---|---|---|
| M0 Spike | ✅ done | |
| M1 Real programs | ✅ done | |
| M2 Library in C# | ✅ done | all desktop/server libraries served from framework IL across Linux, macOS, and Windows including Windows `System.IO.Pipes` (#679/#680) and `System.Diagnostics.Process` (#681/#682); WASI keeps `#if CSHARPC_TARGET_WASI` crypto/TLS/process stubs and documented platform limits stay explicit diagnostics (closed: #89, #95–#104, #143, #144, #146, #152, #157, #159, #162, #423, #449, #451, #654, #673, #679, #681) |
| M3 Platforms | ✅ done | per-platform limits are documented, see M3 below |
| M4 Real-world validation | 🟡 open | parity is 99.2 % (247 of 249) in the 2026-12-06 Compatibility run; remaining 2 in-scope items fixed on `main` (#657, #658; plus `DataTable.Copy()`/`Clone()`/`DataSet.Clone()` in #673/#674), awaiting the next scheduled Compatibility run to confirm 100 % |
| M5 Binary packages and the program as IL | ✅ done | all #146 NuGet survey items closed; out-of-scope IL opcodes decided in #168 |
| M6 Bootstrapping | ✅ done | shared generics default-ON across all 5 targets (#613 / PR #664, #422 audit), `-O0` partitioned coroutine lowering (#665 / PR #666), pre-LLVM memory release (#667 / PR #670), and 4-thread Bootstrap (#675 / PR #676); `-O0` self-compile `4:25 / 11.64 GB`, `-O2` `14:49 / 11.80 GB` (`3.09x` faster than ADR 0026 baseline); #93 closed |
| M7 TechEmpower with the `csharpc` CLI | 🟡 open | un-held by owner after M1–M6 closed (M4 awaiting scheduled confirmation); latest verified `main` run (2026-12-14, `df76a1eb`, run `49183981119`) measured **203 better, 237 ties, 16 worse** of 456 metrics vs NativeAOT (**96.5 %** beating or tying; 0 errors across all 37 levels, 0 worse on Plaintext/JSON/Multiple queries/Data updates, 1.6×–11× lower peak RSS; beats NativeAOT on start-up `343 vs 551 ms`, executable size `15.94 vs 16.18 MiB`, container image size `32.22 vs 32.47 MiB`; build time cut `98 → 76 s`); awaiting owner sign-off before M8 |
| M8 The dotnet fork | ⬜ not started | |
| M9 TechEmpower through the fork | ⬜ not started | |

## Feature-support matrix

### Program structure

| Feature | Status | Notes |
|---|---|---|
| Top-level statements, `Main` (void/int, `string[] args`) | ✅ | |
| `async Task Main` / `async Task<int> Main` | ✅ | |
| Namespaces, nested types, partial classes/methods/properties | ✅ | |
| Multi-file programs, `.csproj` input, `ProjectReference` | ✅ | whole-program, see [08-drop-in.md](08-drop-in.md); each referenced project's source generators run on that project's own compilation, with its options and additional files |
| `dotnet build -p:UseCsharpc=true`, `dotnet publish -p:PublishCsharpc=true` | ✅ | `Csharpc.Sdk` package |
| File-based apps (`#:property` directives) | ✅ | |
| Assemblies without sources: `-r X.dll`, `<Reference>`, NuGet `PackageReference` | ✅ | IL front-end (M5): complete except TypedReference, `jmp` and `ckfinite` (explicit diagnostics decided in #168, no package needs them); RID-specific assemblies and native assets are selected for the target; #146 closed |
| The program as IL: `csharpc app.dll` (csc's output, the dotnet pipeline's input) | ✅ | every sample passes through `tests/run.sh --via-il` (`tests/il-main-known-failures.txt` is empty); gaps between the two front-ends are bugs |

### Types

| Feature | Status | Notes |
|---|---|---|
| Primitives, enums (incl. names in `ToString`) | ✅ | |
| `decimal`, `DateTime`, `TimeSpan`, `BigInteger`, `Half`, `Int128`/`UInt128` | ✅ | formatting and parsing served from CoreLib's `System.Number` IL (`upstream-types/System.Globalization.txt`, #426); `BigInteger` from `System.Runtime.Numerics` IL (#423) |
| Strings, `StringBuilder`, string library, `char` | ✅ | culture-aware comparison and casing via ICU; `StringBuilder` is .NET's chunked builder |
| Cultures (`CultureInfo`, `RegionInfo`, calendars), invariant mode | ✅ | .NET's ICU implementation ([19](19-globalization.md)); no NLS on Windows |
| Arrays (1-D, jagged, multi-dimensional), `Index`/`Range` | ✅ | |
| Classes, inheritance, virtual/abstract/sealed, `base` | ✅ | |
| Primary constructors, `required`, `init`, `field` keyword | ✅ | |
| Structs, `readonly`/`ref struct`, generic structs | ✅ | |
| `Nullable<T>` incl. lifted operators and three-valued `bool?` | ✅ | |
| Tuples, deconstruction (tuples and user `Deconstruct`) | ✅ | any number of elements: stored flat, the `Rest` nesting is only the CLR type name; `Rest` through IL's `ldflda` only where the layouts agree (explicit diagnostic otherwise); sample 975 |
| Records (class and struct), `with` | ✅ | synthesized members generated by csharpc |
| Anonymous types | ✅ | |
| Interfaces, default methods, static abstract members | ✅ | |
| Generics (types, methods, constraints, generic math, variance) | ✅ | canonical sharing for reference-type instantiations by default ([ADR 0026](adr/0026-shared-generics.md), `--no-shared-generics` opt-out); monomorphized for value types |
| Delegates, lambdas, closures, events (also in generic classes), multicast | ✅ | |
| Pointers, `fixed`, `stackalloc`, function pointers, `calli` | ✅ | managed and unmanaged signatures, see M5 |
| `Span<T>`, `ReadOnlySpan<T>`, `Memory<T>`, UTF-8 literals | ✅ | |
| `dynamic` | ✅ | bound at compile time with Roslyn, per run-time type that can reach the operation, with the runtime binder's rules and `RuntimeBinderException` messages; ExpandoObject and DynamicObject ([ADR 0019](adr/0019-dynamic.md)); from IL too (csc's call sites decoded into the same bindings) |

### Statements and expressions

| Feature | Status | Notes |
|---|---|---|
| All loops, `switch` statements/expressions, `goto` | ✅ | |
| Patterns: type, constant, relational, logical, property, positional, list, `var` | ✅ | list patterns with `.. var rest` slices on arrays, strings and spans (sample 133); a slice capture on any other type is an explicit diagnostic |
| `try`/`catch`/`finally`, filters, rethrow, custom exceptions | ✅ | Itanium EH |
| `Exception.StackTrace`, traces in `ToString()` | 🟡 | user and IL-compiled frames exact incl. lambdas, async, inlining, hidden frames, async markers ([ADR 0012](adr/0012-stack-traces.md)); frames inside the corelib's BCL code only for common members (`CSLLVM0006`) |
| `checked`/`unchecked` | ✅ | |
| `using` statements/declarations, `lock` | ✅ | real monitors |
| Iterators (`yield`), `async`/`await`, `await foreach` | ✅ | LLVM coroutines |
| Exceptions inside async methods, `TaskCompletionSource`, cancellation | ✅ | |
| Object/collection initializers, collection expressions (incl. spreads) | ✅ | |
| Interpolation with alignment/format, composite formatting | ✅ | current culture or provider; `FormattableString` |
| C# 14 extension members | ✅ | |
| Query expressions / LINQ | ✅ | Roslyn's query lowering over the framework's `System.Linq` IL |
| Expression trees | ✅ | System.Linq.Expressions from IL, interpreted as under NativeAOT; lambdas lowered as Roslyn does ([18](18-compatibility.md#expression-trees)) |

### Semantics and runtime

| Feature | Status | Notes |
|---|---|---|
| Garbage collection | ✅ | conservative, non-moving mark-sweep; thread-safe (stop-the-world); opt-in nursery and concurrent marker ([ADR 0004](adr/0004-memory-management.md), [ADR 0020](adr/0020-concurrent-marking.md)) |
| Finalizers | ✅ | `~T()` and IL `Finalize` overrides of the program's classes, `GC.SuppressFinalize`/`ReRegisterForFinalize`/`WaitForPendingFinalizers`, resurrection, a finalizer thread ([ADR 0021](adr/0021-finalizers.md)); the corelib's own types declare none |
| Multithreading (`Thread`, `Monitor`, `Interlocked`, `Parallel`, thread pool, wait handles incl. `Mutex` and `Semaphore`) | ✅ | `Task.Run` and continuations run on the runtime's thread pool; named mutexes in one process ([14](14-threading.md)); shared between processes stays an explicit diagnostic (#174) |
| Unhandled exceptions (message + exit 134) | ✅ | |
| Static initialization | ✅ | lazy per type with CoreCLR's triggers, `TypeInitializationException`, separate statics per generic instantiation (sample 381) |
| Reflection | 🟡 | `GetType()`, `typeof`, names; `System.Type` predicates, generics, assignability and `Type.Assembly` over compile-time metadata ([12-corelib.md](12-corelib.md#type-metadata-systemtype-reflection)); constructors, methods, properties, attributes (including the `[Nullable]`/`[NullableContext]` csc writes for `#nullable enable` source, [ADR 0018](adr/0018-reflection-metadata.md)), `Invoke`, `CreateDelegate`, closed-world `MakeGenericType`, fields (with `GetValue`/`SetValue`, including the compiler-generated backing field of field-like events, as `Type.GetFields` lists it), events and `GetInterfaces`, for the types `[DynamicallyAccessedMembers]` or a constant `typeof(C).GetX(...)` pattern reaches, also through a local assigned `typeof(C)`. Explicit `NotSupportedException` where csharpc can't answer as .NET does: a type no such flow reaches (also `typeof(C)` reached through a field, a parameter without the annotation or `obj.GetType()`, a lambda-captured local in IL), non-public fields of reference-assembly types, fixed buffers and ref fields, the `[Nullable]`/`[NullableContext]` attributes of the shapes csharpc doesn't model (records, delegates, indexers, primary constructors, constrained type parameters, type aliases...: the untyped attribute queries throw), a struct's event field, `FieldInfo.FieldHandle`, `MakeByRefType`, `Reflection.Emit` |
| Debug info (DWARF, gdb/lldb) | ✅ | `-g`; from IL, line tables and names come from the assembly's portable PDB ([13-debugging.md](13-debugging.md)) |

### Library (BCL)

| Area | Status | Notes |
|---|---|---|
| `Console`, `Math`, `Environment`, `GC` | ✅ | intrinsics + csrt |
| Reflection handles and member lookup (`RuntimeTypeHandle`, `ParameterModifier`, `DefaultValueAttribute`, `Type.GetMember`, `TypeInfo.GetDeclaredProperty`, nested types) | 🟡 | nested types kept for types reaching `[DynamicallyAccessedMembers(PublicNestedTypes \| NonPublicNestedTypes)]` (`corelib/Reflection/NestedTypes.cs`); run-time-only handle for `RunClassConstructor` stays a diagnostic ([12-corelib.md](12-corelib.md), samples 1232–1234) |
| `System.MathF`, `float`/`double` generic-math statics (`Sin`, `Hypot`, `Lerp`, `SinPi`, ...) | ✅ | all public `MathF` members and `IFloatingPointIeee754<T>` for `float`/`double`, bit for bit against .NET on the same libm ([12-corelib.md](12-corelib.md), samples 1226-1229; `ReciprocalEstimate` is the exact quotient) |
| Parsing/formatting numbers | ✅ | standard + custom format strings via CoreLib's `System.Number` IL (#426) |
| `System.Collections.Generic` (`List`, `Dictionary`, `HashSet`, ...), concurrent collections, `BlockingCollection`, `Partitioner` | ✅ | compiled from the framework's IL (`CsharpcUpstream.dll`, `System.Collections.dll`, `System.Collections.Concurrent.dll`; ADR 0023) |
| `System.Linq` | ✅ | the framework's IL (ADR 0023) |
| `System.Text.RegularExpressions` | ✅ | the framework's IL (all engines, `[GeneratedRegex]` by the SDK's generator), [12-corelib.md](12-corelib.md#regular-expressions) |
| `System.Text.Json` | ✅ | the framework's IL (`System.Text.Json.dll`, #286): writer, reader, DOM, nodes, `JsonSchemaExporter`; source-generated serializer by default (reflection-based off by default as under NativeAOT, #320); #89, #100 closed |
| `Task`, `TaskFactory`, `EventSource`/`EventListener` | ✅ | [10-async.md](10-async.md), [12-corelib.md](12-corelib.md) |
| File I/O, sockets, `HttpClient` | ✅ | System.IO, sockets (TCP/UDP, `TcpListener`/`TcpClient`, `Dns`, epoll/kqueue/IOCP), `HttpClient` over HTTP/1.1 with system proxies and gzip/deflate/brotli ([16-interop-io.md](16-interop-io.md)); #102 closed |
| TLS: `SslStream`, X.509, `https://` | 🟡 | .NET's `System.Net.Security` and `System.Security.Cryptography` from framework IL on Linux (over OpenSSL 3 contracts, #423/#449), macOS (Security.framework, #144), and Windows (SChannel/CNG, #143); #101 closed; not on WebAssembly ([ADR 0022](adr/0022-tls.md)) |

## Standing goal: better than .NET in every area, always

Not a milestone that ends: every milestone is held to it, and a regression in any of these areas is a
bug like a wrong output.

- **Drop-in, measured against NativeAOT:** csharpc is an ahead-of-time compiler, so the support target is
  **100 % parity with what .NET NativeAOT supports**: every program and library that works when published
  with `PublishAot` must work with csharpc, with the same behaviour (byte-identical output, exit codes,
  exception messages), the same inputs (`.cs`, `.csproj`, NuGet packages) and the same workflow
  (`dotnet build`/`run`/`publish`). What NativeAOT doesn't support — measured by running it, e.g. `Reflection.Emit`,
  `MakeGenericType` over unseen instantiations, loading assemblies at run time — is out of scope (❌)
  and must stay an explicit diagnostic; what it does run (expression trees via its interpreter,
  `dynamic`) is in scope. The JIT is
  the behavioural oracle for the tests and a benchmark baseline, not a support target
  ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)). The finish line is M9: the dotnet fork with csharpc in
  NativeAOT's place, beating NativeAOT on the TechEmpower benchmarks.
- **Safer (first priority):** hardening on by default ([17-security.md](17-security.md)); code that moves
  from a shadow to upstream IL keeps every guard the shadow had. A security measure may cost speed and
  size (numbers in the commit). The checks .NET semantics require (bounds, casts, array covariance) are
  correctness, outside this order: they are never dropped, only made cheaper.
- **Faster (second priority):** throughput ahead of NativeAOT and the JIT on every benchmark, on every
  platform; start-up and compile time measured too (compile time against `dotnet publish
  -p:PublishAot=true`). A speed regression is a bug unless a security measure requires it, with the
  numbers stated.
- **Smaller (third priority):** executables a fraction of NativeAOT's size, with nothing linked that the
  program doesn't use (pay-for-play library code). Size still counts — budgets fail CI, and an
  unexplained size increase is a bug — but a security measure or a measured speed gain may cost size (stated
  with numbers in the commit, budget raised with that reason); size never buys weaker security or a speed
  loss.

Evidence comes from CI ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md), the compatibility runs), not
claims. Known gaps: NativeAOT is ahead on `asyncfanout` (x86-64 and arm64) and on `fileio`,
`quicksort`, `shapes` and `spectralnorm` on arm64; macOS executables have a ~50 KiB floor (three
16 KiB-page segments: code, read-only-after-binding data, data); benchmarks run on Linux only so far;
compile time: in the 2026-12-06 Compatibility run the median is 8.9 s against NativeAOT's 6.5 s (csharpc faster in 32
of 247 programs; earlier runs measured it the other way, 5.7 s against 7.1 s, so part of the difference may be the
runner), and async- and generic-heavy programs are the slowest to compile;
culture-sensitive formatting (any number, even a negative `int` written with `Console.WriteLine`) links the culture
model and the ICU shim (~85 KiB; formatting dates ~210 KiB, all calendars included) and adds 3–4 s of compile time
(mostly Roslyn binding the corelib's culture code), and loading ICU costs ~3.5–5 ms at first use, ~1.7 ms of it
.NET's search for the newest `libicuuc.so.N` ([19-globalization.md](19-globalization.md)).

Libraries now come from the framework's IL ([ADR 0023](adr/0023-framework-il-first.md)). [ADR 0025](adr/0025-optimizer-before-flips.md)
ordered the optimizer work ahead of the remaining CoreLib flips; both phases are now complete on `main` —
canonical shared generics for reference types is on by default ([ADR 0026](adr/0026-shared-generics.md), #613/#664),
and culture, numbers, DateTime/TimeSpan formatting, `StringBuilder`, `Encoding`, `Convert`, `Guid`, `System.IO`,
sockets, crypto, TLS, `Process`, and `Pipes` are all served from framework IL.

## Milestones

### M0 — Spike
**Status:** ✅ done.

Roslyn front-end, CFG → LLVM lowering, csrt runtime, differential tests, docs.

### M1 — "Real programs"
**Status:** ✅ done.

Structs, generics, interfaces, exceptions, closures, async/iterators, GC, records, spans, unsafe,
drop-in MSBuild integration, conformance corpus, threads, debug info; benchmarks ahead of the .NET JIT
on every program and of NativeAOT on nearly all ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md)).

### M2 — Library in C#
**Status:** ✅ done (#679/#680, #681/#682 closed the last Windows-only shadows).

The BCL surface written in C# and compiled by csharpc together with the program; library symbols that
Roslyn binds against the real reference assemblies are redirected to it
([12-corelib.md](12-corelib.md)).

Implemented: collections (concurrent ones and `BlockingCollection` included), LINQ, tasks, `TaskFactory`
continuations, `System.Text.RegularExpressions`, `System.Text.Json` (compiled from framework IL, #286;
source-generated serializer on by default and reflection-based off by default as under NativeAOT, #320;
with `ProjectReference`s each project's source generators run on that project's own
compilation, with its options and additional files,
[16-interop-io.md](16-interop-io.md#libraryimport-and-other-source-generators)); formatting, parsing,
`decimal`, `BigInteger` and `DateTime`; P/Invoke and `System.IO`; sockets (epoll on Linux, kqueue on
macOS, IOCP on Windows); `HttpClient` (HTTP/1.1, system proxies,
decompression); TLS ([ADR 0022](adr/0022-tls.md)); library value types (`Guid`, `Vector2`/`Vector3`/`Vector4`,
`ArraySegment<T>`, `DateTimeOffset`, `Half`, `Int128`); `Unsafe`, `MemoryMarshal`, `BinaryPrimitives`;
`MemoryPool<T>`, `Convert`; `Uri`; finalizers and `ObjectiveCMarshal` ([ADR 0021](adr/0021-finalizers.md));
`EventSource`/`EventListener`; `ResourceManager` (`GetObject`, `GetResourceSet`, `GetStream`, TypeConverter
resources; `.resx` EmbeddedResources in project mode); `System.Type` reflection ([ADR 0018](adr/0018-reflection-metadata.md));
globalization (cultures via ICU, as .NET: [19-globalization.md](19-globalization.md)).

Windows catches up with the other platforms case by case: .NET's zlib-ng and brotli shims link from the
NativeAOT win-x64 pack (lld over the MSVC libraries plus `src/runtime/windows-shims`), so gzip/deflate/zlib/Brotli
streams, `HttpClient` decompression and `ZipArchive`/`ZipFile` (`Aes.Create()` over CNG) work there
([16-interop-io.md](16-interop-io.md#binding)); `Uri` is the framework's own there too, with .NET's Windows rules for file paths. On macOS
and Windows `HttpClient`'s system-proxy code is .NET's own, compiled from the shared framework's IL. Windows `System.IO.Pipes` (#679/#680) and `System.Diagnostics.Process` (#681/#682, with Win32 OS `SafeWaitHandle` bridging and `GCHandleExtensions`) are also compiled from the framework's IL.

Documented platform limits (explicit diagnostics):
- `FileSystemWatcher` only on Linux; `PosixSignalRegistration` on Windows; on WebAssembly no sockets, TLS,
  compression, OS ciphers or processes (`SymmetricCrypto.cs`, `Tls.cs`, and `ProcessStart.cs` are `#if CSHARPC_TARGET_WASI` only).
- Closed M2 issues: `#89`, `#95–#104`, `#143`, `#144`, `#146`, `#152`, `#157`, `#159`, `#162`, `#423`, `#449`, `#451`, `#654`, `#673`, `#679`, `#681`.

### M3 — Platforms and per-platform evidence
**Status:** ✅ done.

Each platform gets a CI job (GitHub Actions) running the full differential suite, conformance corpus
and real-world programs against real .NET on that machine, plus the benchmark comparison:

| platform | runner | work |
|---|---|---|
| Linux x86-64 | `ubuntu-24.04` | ✅ |
| Linux ARM64 | `ubuntu-24.04-arm` | ✅ AAPCS64 P/Invoke, `statx`, BTI/PAC hardening |
| macOS ARM64 | `macos-15` | ✅ Mach-O via Apple's ld, compact unwind + libunwind, per-OS corelib constants, Apple arm64 P/Invoke ABI, Mach-O GC roots/TLV, `.dylib` probing (no `--static`, no gdb debug-info suite) |
| Windows x64 | `windows-2025` | ✅ PE/COFF via LLVM-MinGW (lld, libunwind, UCRT; `x86_64-w64-windows-gnu`), Itanium EH on SEH unwind tables, Microsoft x64 P/Invoke ABI, `SuspendThread` stop-the-world, kernel32-based System.IO, `"\r\n"` line ends, .NET's Windows exit codes (no gdb debug-info suite; MSVC environment not supported) |
| wasm32 (WASI preview 1) | `ubuntu-24.04` + wasmtime 36 | ✅ `--target wasm32-wasip1` via the WASI SDK (wasm-ld, wasi-libc): exceptions as explicit propagation (no unwinder), GC roots spilled to linear-memory stack slots by the compiler, one thread (`Thread.Start` throws `PlatformNotSupportedException`; tasks and timers run while the main thread blocks), WASI System.IO; samples, both conformance corpora, real-world programs and a GC stress run under wasmtime ([ADR 0011](adr/0011-wasm32.md); no sockets, dynamic P/Invoke, time zones or exit codes above 125) |

Per-platform gaps that remain are listed with their reason in `tests/platform-skips.txt` (`known gap`) and are the
platform limits named under M2.

### M4 — Real-world validation
**Status:** 🟡 open (awaiting next scheduled `Compatibility` run to confirm `100 %` after `#657`, `#658`).

Compile unmodified open-source C# console applications and tools, publish a compatibility report
(what builds, what matches .NET, what is missing and why), and turn every gap into a regression test.
The corpus is 320 programs from dotnet/samples and dotnet/docs; the harness is `tools/compat/`, run on CI by the
`Compatibility` workflow, and the report is [18-compatibility.md](18-compatibility.md). The headline metric is
**parity with NativeAOT** (ADR 0016): the harness also publishes each program with `PublishAot` and runs it; programs
NativeAOT can't build or run identically are out of scope, and parity is the share of NativeAOT-working programs csharpc
matches (target: 100 %).

State: 249 of 249 (100 %) on 2026-10-30, 242 of 246 (98.4 %) on 2026-11-01 (regressed on old-`LangVersion` regex generator output and `ConsoleApp1`, both fixed in #163, closed), and **247 of 249 (99.2 %)** in the 2026-12-06 run, with `0` `COMPILE-ERROR`, `COMPILE-CRASH`, or `RUNTIME-CRASH` among the in-scope programs. Both remaining in-scope failures from 2026-12-06 are now fixed on `main`: `docs-standard-serialization-system-text-json-how-to-SystemTextJsonSamples` (#655, PR #658, verified `PASS NATIVEAOT-OK`) and `samples-parallel-PLINQ-PLINQ` (#656, PR #657, excluded as scheduling-dependent). csharpc also passes 12 of the 27 programs NativeAOT can't run. Against NativeAOT on the 247: executables under a quarter of the size (286 KiB vs 1,338 KiB median, smaller on 237 of 247); compile time is the open comparison (see the standing goal). M4 is done when the next scheduled `Compatibility` run confirms 100 %.

### M5 — Drop-in: binary packages and the program as IL
**Status:** ✅ done (#146 closed, #168 decided).

An IL front-end (IL → the same lowering) so NuGet packages that ship only assemblies can be linked
into the closed-world program, and so the program itself can come as IL — the input csharpc gets inside
the dotnet pipeline (ADR 0016). The source front-end stays for standalone use; every feature must work
through both. With M2 and M4 this is what makes csharpc a drop-in replacement for existing projects.

Design: [ADR 0010](adr/0010-il-frontend.md) — IL is a second method-body source for Roslyn's metadata
symbols, lowered through the same `FunctionCodeGen` (synthetic `IOperation`s for library-facing
instructions).

Implemented: `-r`, `<Reference>` and `PackageReference` input; all opcodes but `jmp`, TypedReference ones and
`ckfinite`; generics, virtual/interface dispatch across the source/IL boundary, EH incl. filters, static constructors
(`beforefieldinit`), RVA data, P/Invoke, events, compiled C# idioms (interpolation handlers, closures, iterators,
records, generic math); unreachable failures compile to stubs (`CSLLVM0007`); compiled `async` (method builders,
awaiters, async iterators, `IValueTaskSource`); embedded resource strings (`ResourceManager`, framework `SR`
messages) and the objects of a preserialized `.resx` (`GetObject` of `System.Drawing.Point`/`Size`/`Rectangle`/`Color`,
enums, dates, `[TypeConverter]` types: the converters are System.ComponentModel.TypeConverter's own IL, created for the
types the resources and `typeof` + `GetConverter` name); `AppContext` with runtimeconfig defaults;
`System.Collections.Immutable` compiled from the shared framework's IL. `tests/il.sh` checks library projects consumed as
DLLs, a nuget.org package (Ardalis.GuardClauses) and a framework assembly against `dotnet run`; `tools/il-survey` ranks
what the top pure-IL packages still need ([18-compatibility.md](18-compatibility.md#il-front-end-survey)).

**The program as IL** (what csc hands the fork, ADR 0016): `csharpc app.dll` compiles a program from its
main assembly — entry point from the CLI header, identity, module initializers and runtimeconfig.json
from the build ([ADR 0010](adr/0010-il-frontend.md#the-program-as-il-2026-10-30)). `tests/run.sh --via-il`
runs every sample through `dotnet build` → csharpc against the same recordings (CI: the informational
`il-main.yml`) and all of them pass at -O0 and -O2: stack traces (names from the assembly, lines from its PDB),
reflection-based JSON (private and protected nested types included: the binding compilation reads the program with those
types marked internal), `[GeneratedRegex]` and `dynamic` (csc's call sites decoded and bound like source sites, ADR 0019
"From IL"). Left as diagnostics from IL: JSON of anonymous, file-local and other compiler-generated types, as in source.

**Debug info from IL**: `csharpc -g app.dll` (or a library DLL it references) emits the DWARF line table, parameter and
local names from the assembly's portable PDB — beside the DLL or embedded — so gdb breaks on `Counter.cs:10` of a library
compiled from its IL, with inlined frames at -O2 (`tests/debuginfo.sh`,
[13-debugging.md](13-debugging.md#from-the-assemblys-pdb)). An assembly without a PDB, the precompiled corelib and
shared-framework assemblies get no debug info (Windows PDBs aren't read).

**Function pointers and `calli`**: `delegate*<...>` calls and IL `calli` share one lowering (managed signatures:
csharpc's own convention, `ref`/`out`/`in` and `ref` returns, structs, generics). `delegate* unmanaged` calls and
`&[UnmanagedCallersOnly]` entries follow the platform's C ABI as a P/Invoke of the same function does: structs
by value (System V eightbytes, byval/sret, AAPCS64, Win64), `bool` as a 4-byte BOOL, small integers extended by the
caller (samples 1150-1152, checked against libc/libm and across both ends); `&Math.Sqrt` and other library static
methods can be pointer targets (sample 1153). Diagnostics: `calli` with an instance signature or
`vararg`, and `char`/`string`/array/delegate in an unmanaged function pointer's signature (.NET marshals them).

**RID-specific and native package assets**: the packages' `runtimes/<rid>/lib` assemblies and
`runtimes/<rid>/native` libraries for the target's runtime identifier, as the host and `PublishAot` select them. A
project with packages is restored for the target's RID (`--target` -> linux-x64, linux-arm64, osx-arm64, win-x64;
the host's by default; a RID the project or `-p:RuntimeIdentifier` sets wins), so NuGet's own selection applies: the
RID-specific assembly replaces the portable `lib/` one. The program as IL reads deps.json's `runtimeTargets`
with the runtime graph's fallbacks (linux-x64 -> linux -> unix-x64 -> unix -> any). The native libraries are copied
next to the executable, where a P/Invoke probes first (`tests/il.sh`, RidApp, against a package built locally).
Static archives follow NativeAOT's items: `DirectPInvoke` / `DirectPInvokeList` make a library's imports direct calls the
linker resolves, `NativeLibrary` / `NativeSystemLibrary` / `LinkerArg` extend the link line (project items, or
`--directpinvoke`, `--directpinvokelist`, `--native-library`, `--native-system-library`, `--linker-arg`), and a package's
`runtimes/<rid>/native/lib<name>.a` is linked when a `DirectPInvoke` names it (#175; `tests/projects.sh`, "DirectPInvoke",
Linux and macOS; docs/16-interop-io.md).

**Decided (#168, 2026-11-07):** the opcodes `jmp`, `arglist`, `mkrefany`/`refanyval`/`refanytype` (TypedReference) and `ckfinite`,
and `calli` with an instance or `vararg` signature stay explicit diagnostics: none of the 52 packages of the sharded survey,
Roslyn, `csharpc.dll` or the framework IL needs one (no item of the survey names them), so they are built when a package does.
Satellite resource assemblies are not used, and that is NativeAOT's behaviour too: a PublishAot app that copies `fr/Lib.resources.dll`
next to itself still prints the neutral string for `CultureInfo("fr")` (run to check, `dotnet run` prints the French one); csharpc
answers the neutral string. `ref/` against `lib/`: PublishAot compiles the `lib/` (runtime) assets, as csharpc does, so nothing is
missing; a source compiled against a `ref/` surface that `lib/` lacks is csc's concern. Reflection-based JSON of anonymous,
file-local and other compiler-generated types stays a diagnostic: PublishAot disables reflection-based serialization by default
(`InvalidOperationException`), and with it enabled serializes such types as `{}` (their members are trimmed), which csharpc refuses
instead of printing. ([ADR 0010](adr/0010-il-frontend.md), "Out of scope".)

**Status (#146 closed):** all 52 survey packages and the ranked BCL surface (#152 `MathF`, #157/#159 reflection lookups, #162 generic local-function fix, #451/#654 `System.Numerics` vectors & `VectorMath`) are closed; the remaining excluded IL opcodes (`jmp`, TypedReference, `ckfinite`) were decided in #168.

### M6 — Bootstrapping
**Status:** ✅ done (#93, #422, #613, #665, #667, #675 closed).

csharpc compiles csharpc (and Roslyn) — the strongest possible proof of maturity.

**How it works.** Framework assemblies the program uses are compiled from the shared framework's IL whenever csharpc
implements none of their types ([ADR 0013](adr/0013-framework-il.md), `--framework-il`). System.Reflection.Metadata (with
System.Collections.Immutable) reads PE headers, metadata tables, signatures, custom attributes and IL bodies, and the
Microsoft.Extensions Primitives/Options/DependencyInjection/Logging abstractions work, all matching `dotnet run`
(`tests/il.sh`). A program hosting Roslyn from its package — parse, rewrite, bind, diagnostics, deterministic in-memory
emit read back with SRM — compiles and prints exactly what `dotnet run` prints
(`tests/projects/il/IlRoslynHostApp`, run by the `Bootstrap` workflow). The corelib surface these programs need is
implemented (`Unsafe` from IL, GC handles, `ArrayPool`, `BinaryPrimitives`, `BitConverter`, memory-mapped views, weak
references and `ConditionalWeakTable`, `CancellationTokenRegistration` with .NET's callback order, the concurrent
collections, `EventSource`, custom `TaskScheduler`s, `Partitioner` and the `Parallel` loops, `BlockingCollection`,
`TaskFactory.ContinueWhenAll/ContinueWhenAny/FromAsync`, `EventSource.Write<T>` payloads, struct layouts LLVM's types can't
express, unions of primitives, fixed-size buffers, `[InlineArray]`), each checked against .NET one type at a time
(samples 1020-1063, 1200-1211; [12-corelib.md](12-corelib.md), [10-async.md](10-async.md)). The Roslyn-from-IL survey
([18-compatibility.md](18-compatibility.md#roslyn-and-csharpc)) ranks what still fails to lower.

**Self-compile.** `tools/bootstrap/selfhost.sh` (the `Bootstrap` workflow) compiles csharpc with csharpc, at -O0 and -O2.
(Historical pre-IL-flips baseline: 192 s at -O0 and 610 s at -O2 with a peak of 8.7 GB, native compilers of 124 MB and 89 MB; current post-ADR-0023/0026 CI measurements are in the "Done" paragraph below.) The native compiler passes **every sample of the differential suite at -O0 and -O2**, built with the -O0 and
the -O2 native compiler (`CSHARPC_NATIVE` in `tests/run.sh`, the `native-suite` jobs of the `Bootstrap` workflow;
`tools/bootstrap/native-known-failures.txt` is empty). Getting there took: the SDK's JSON and `LibraryImport`
source generators linked into csharpc (a csharpc compiled by csharpc cannot load assemblies at run time, so loading one is
the explicit diagnostic CSLLVM0001); the framework's real assembly attributes for `typeof(object).Assembly`; delegates
over a struct's instance method (called with the struct, not the box); and open instance delegates
(`MethodInfo.CreateDelegate` without a target).

**Compile time** ([ADR 0014](adr/0014-compile-time.md)): csharpc and Roslyn are ReadyToRun-compiled in Release builds; a
compilation uses several threads (`-j`, `CSHARPC_THREADS`) to parse, bind, build Roslyn's CFGs ahead of lowering and
generate machine code per module partition after whole-program optimization; the output is the same at every `-j`. The
corelib is compiled to IL once (cached per corelib version and symbol set) and lowered through the IL front-end instead
of being parsed and bound into every program ([ADR 0015](adr/0015-corelib-il.md)). Code-generation memory is bounded
(ADR 0014, section 6): no local value names in the IR, the bitcode image kept in LLVM's buffer and the partition workers
limited by the memory available (the first one is free, each further one is estimated at ten times the image), so the
self-compile peaks at 8.0 GB at -O0 and 7.6 GB at -O2 with two workers and 5.3 and 5.5 GB with one (slower backend),
with byte-identical executables. What remains is the module itself, about 2.7 GB for 9 M instructions, and the managed
heap at the end of lowering (3.7 GB). The module-level lowering steps are cheaper (generic interface dispatchers look only at
the types that implement their interface, array interface maps compute their facts once per interface and element;
`tools/bootstrap/compare-compilers.sh` checks byte-identical output). Lowering on several threads is deferred by the owner:
the single-threaded lowering is 75 s of the 238 s -O0 self-compile and 69 s of 577 s at -O2, so two threads would save
about 35 s (15 % / 6 %) for a second set of types, declarations and constants in memory.

**Roslyn-from-IL survey, re-measured 2026-11-07 (#169):** 32 methods of Roslyn, `csharpc.dll` and the framework IL failed to
lower (the 38 of 2026-10-31 had shrunk with earlier work), 4 after the fixes of that issue, and every shard now compiles to
the end ([18-compatibility.md](18-compatibility.md#roslyn-and-csharpc)); the remaining ones were `Mutex` (#174, now implemented). **Threaded lowering is a
decision, not an open item** (owner, 2026-11-06; [ADR 0014](adr/0014-compile-time.md), "Next hot spots"): deferred, the
measured saving is about 35 s of a 238 s (-O0) and 577 s (-O2) self-compile.

**Done (#613, #665, #667, #675; ADR 0026):** `#93` and `#422` are closed; shared generics for reference-type instantiations (`--shared-generics`, #613) landed across Steps 4.1 (#630), 4.2 (#639), 4.3 (#646), 4.4a (#651), 4.4b (#659), 4.4c (#663), and Steps 5–6 default-on (#664, with `--no-shared-generics` opt-out and runtime-identity audit `1882_shared_generic_runtime_identity`). Combined with `-O0` partitioned coroutine lowering (#665 / PR #666: `59.1 s -> 874 ms`), pre-LLVM front-end/codegen/`LLVMContext` memory release (#667 / PR #670: pre-worker RSS `-3.15 GB` at `-O0` and `-3.98 GB` at `-O2`), and 4-thread Bootstrap (#675 / PR #676), the CI self-compile runs in **`4:25` (`264 s`) / `11.64 GB` peak RSS** at `-O0` (vs `6:59 / 14.1 GB` ADR 0026 baseline) and **`14:49` (`889 s`) / `11.80 GB` peak RSS** at `-O2` (optimize+codegen `747.2 s` vs `2,464 s` baseline, **`3.09x` faster** end-to-end).

### Runtime tiers — C# for library code, C where it is the right tool
[ADR 0017](adr/0017-runtime-tiers.md); a C-free runtime is not a goal (owner, 2026-10-30). **Tier 1 (alongside
M2/M4):** move the C runtime's ordinary
code to the C# corelib — task scheduler, thread pool and timers, type/interface/delegate helpers and the
remaining library helpers — with identical behaviour, sizes within budgets and benchmarks not slower.
**Tier 2 (optional, measured):** the GC, exception dispatch and thread management stay in C; a
restricted "systems C#" version checked by the compiler (`[RuntimeCritical]`: no allocation, no
safepoint, no throw) may be tried behind a flag next to the C one, and becomes the default only if it is
faster and as safe on the benchmarks, the GC stress run and dotnet's own AOT tests. C# where possible, not as a rule: a C# port that is measurably slower or bigger is optimized first
(the code and csharpc's codegen), and C stays wherever it is better for performance or safety. **Tier 3 (permanent):** a few hundred lines of native glue
(entry, signal/SEH stubs, unwinder ABI, register spilling), plus dotnet's own C shims for the OS
(`System.Native`, `System.Globalization.Native`), as NativeAOT does.

### M7 — TechEmpower: the csharpc CLI beats NativeAOT
**Status:** 🟡 open (un-held by owner after M1–M6 closed).

The ASP.NET Core entries of the
[TechEmpower Framework Benchmarks](https://github.com/TechEmpower/FrameworkBenchmarks) that .NET runs
with NativeAOT, built by the standalone `csharpc` CLI from the same sources (the fork is M8, and M9
repeats this through it), run in TechEmpower's benchmark environment and beat the NativeAOT-compiled
entries. Same sources, same test types, same harness; only the AOT compiler differs.

The owner's rule is that M7 starts once M2–M6 are done (un-held after M1–M6 closed). What is on `main`
is measured by CI.

**Done when** the csharpc build beats the NativeAOT build on every metric measured, held over repeated CI
runs; the set is open-ended, and anything TechEmpower's toolset or the harness reports joins it. Planned:
TechEmpower's own results for every test type (plaintext, JSON, single query, multiple queries, fortunes,
updates, cached queries) at every concurrency and query-count level they use (requests per second, the
latency distribution, zero errors); resources under load (peak and steady RSS, CPU time per request,
threads, GC pauses); and deployment (start-up to the first response, idle RSS, executable size, build time,
container image size). A tie or a loss on any of them means M7 isn't done.

**The harness** (`benchmarks/techempower/harness.py`, the `TechEmpower` workflow). The app is TechEmpower's ASP.NET Core
[Platform] entry itself, the one its `aspnetcore-aot` test publishes with NativeAOT
(`frameworks/CSharp/aspnetcore/src/Platform` at `57d92fb`, unchanged but for net11.0), on PostgreSQL in TechEmpower's own
database image. Builds: NativeAOT and the JIT as the entry's dockerfiles build them (`OptimizationPreference=Speed`,
`GarbageCollectionAdaptationMode=0`; the JIT with ReadyToRun and hill climbing off); csharpc from the same IL NativeAOT
compiles (`dotnet build` with the AOT properties, then `csharpc Platform.dll`), with `csharpc Platform.csproj` checked
alongside. Every build is verified with TechEmpower's own verification code from the pinned checkout (real-run rules:
exact query and row counts through `pg_stat_statements`), and csharpc's normalized answers must equal NativeAOT's and the
JIT's; a build that fails isn't loaded and fails the run. Load: TechEmpower's scripts (primer, warm-up at 512
connections, then each level for 15 s) at every level it uses: plaintext 256–16384 connections pipelined ×16, JSON,
single query and fortunes 16–512 connections, multiple queries and updates 1–20 queries and cached queries 1–100 at 512
connections, 37 levels. Metrics per level: requests/s; latency average, stdev, max, p50, p75, p90, p99; socket errors
and non-2xx answers; from `/proc`, the server's peak and steady RSS, threads and CPU time per request. Per run: peak RSS
and csharpc's GC pause total (NativeAOT reports its pause time only in-process). Deployment: start-up to the first
response (5 starts per round), idle RSS, executable size, build time and a minimal runtime image per build (chiseled
runtime-deps for the native builds, chiseled aspnet for the JIT, smoke-tested). Each measure job runs one test type for
all builds on one runner, 3 rounds for NativeAOT and csharpc in alternating order (the JIT once). The verdict per metric
compares medians: better or worse only when the difference exceeds both builds' run-to-run range (max − min; beyond 5
samples, as for the 15 start-ups, the 10th–90th percentile spread) and 1 % (exact metrics such as sizes: any difference;
single samples such as the build time: 5 %); errors are a requirement (zero), not a comparison. `results.json` holds
every sample; `results.md` opens with "M7 finish line: X of Y metrics beat NativeAOT". There are 456 compared metrics; a
full run takes about 50 minutes of wall time in 13 jobs. The plaintext/JSON app the harness measured first is kept as
`benchmarks/techempower/interim` and measured outside the verdict.

**State.**
- Latest verified measurement of `main` (CI run `49183981119`, 2026-12-14, csharpc `df76a1eb`, Intel Xeon 6975P-C, 4 vCPUs, 3 rounds):
  **203 better, 237 ties, 16 worse** out of 456 metrics (**96.5 %** beating or tying NativeAOT), csharpc error-free at all 37 load levels, all 8 test types verified with byte-identical normalized transcripts.
  - **Four of seven workloads have zero worse metrics:** `Plaintext` (`25 better, 24 ties, 0 worse`, `2.69M vs 2.59M req/s`), `JSON serialization` (`22 better, 51 ties, 0 worse`), `Multiple queries` (`35 better, 26 ties, 0 worse`, `+5–7 %` RPS), and `Data updates` (`14 better, 47 ties, 0 worse`). Peak RSS is `1.6×–11×` lower than NativeAOT at every load level (zero RSS regressions).
  - **Deployment (3 better, 1 tie, 1 worse):** beats NativeAOT on start-up (`343 vs 551 ms`, `1.61×` faster), executable size (`15.94 vs 16.18 MiB`), and container image size (`32.22 vs 32.47 MiB`); ties idle RSS (`38.1 vs 37.7 MiB`); worse on build time (`76 vs 25 s`, down from `98 s` via #827/#829/#835).
  - **Remaining 15 runtime worse metrics:** 10 narrow `p90`/`p99` cells on `Single query` (7, `+0.05–0.27 ms` while RPS beats NativeAOT `+6 %`) and `Fortunes` (3, `+0.05–0.23 ms` while `128`-conn RPS beats NativeAOT `+4 %` and `256`/`512` `p99` beats NativeAOT), 1 `Fortunes 512` RPS cell (`-1.9 %` while `p99` beats NativeAOT `12.62 vs 14.66 ms`), and 4 `Cached queries` `p99`/`stdev` cells (`1`/`50`/`100`).
- Tried and kept opt-in, because speed and size come first:
  - **Concurrent marking (`--gc-concurrent`, [ADR 0020](adr/0020-concurrent-marking.md)):** re-measured on runs `49101598670`–`49112583144` after #819 and #821; cuts `Platform` concurrent overhead `-470 KiB` to `16.49 MiB`, eliminates concurrent RSS regressions, and cuts `Single query`/`Multiple queries` pauses, but exceeds NativeAOT's `16.18 MiB` executable size and contends on 2-vCPU runners during `Fortunes`.
  - **Generational card-marking nursery (`--gc-nursery`, #825, #834, #837):** beats NativeAOT on all three phases of `benchmarks/gc/gclatency.cs` (`1.3×–4.4×` faster, `3.2×–11.5×` lower pauses) with sticky-mark partial reuse (#834), `csrt.root` ref-struct elision, and adaptive `16–32 MiB` nursery sizing (#837); on TechEmpower `Platform` (run `49181246852`, `149 better / 193 ties / 114 worse`), out-of-line `csrt_gc_write` calls still cost `-8–10 %` CPU on `JSON`/`Plaintext` and grow the binary to `16.22 MiB`, so the barrier-free collector stays the default.
- What it takes beyond M2–M6: ASP.NET Core and Kestrel compiled from IL (hosting, dependency injection, configuration,
  logging, `System.IO.Pipelines`, the HTTP/1.1 parser, `System.Text.Json` source generation), the entry's libraries
  (Npgsql, RazorSlices, `Microsoft.Extensions.Caching.Memory`) and, for the project input, the source generators its build
  runs (Razor, RazorSlices), the thread pool, sockets and async I/O at production throughput on Linux (epoll), and
  `ConcurrentExclusiveSchedulerPair`, `ArrayPool` (including large-block reuse / byte pooling in #640, PR #647), `Unsafe.SkipInit` / non-ref zeroing bypass, and async/IO work ([18-compatibility.md](18-compatibility.md#aspnet-core-and-the-techempower-app)).

**History.** 2026-10-24: csharpc builds the first TechEmpower app (plaintext and JSON on Kestrel) at half of NativeAOT's
throughput; profile-driven fixes (task completion wake-ups, `Monitor`/`Lock` entries, interface-call caches, thread-pool
wake-ups, lock-free `ConcurrentQueue`, vectorized span searches, allocation per request) bring it to NativeAOT's level
by 2026-10-25. 2026-10-31: the harness switches to TechEmpower's real Platform entry and the verdict per metric
(0 of 456 while csharpc could not build it; 242 once it did; 308 on the concurrent-marking branch). 2026-11-01..02: `ValueTask<T>` as .NET's struct, `ArrayPool<T>.Shared` pools, parallel per-partition
optimization, idle trimming, start-up polling fixed (288 better, 135 ties, 33 worse on `main`). 2026-12-12..14: `CSRT_MT_NO_REFERENCES` (#794), zero-alloc `ParallelOptimize` (#802) with `ImportInstructions = 40` (#810), 4K/8K small-object GC size classes (#804) and `2x` multi-threaded floor cap (#814), bounded `sched_yield` / separated `s_pausing` ThreadPool polling (#806, #808, #813), tiered Cold/Hot parallel optimization (#827, #835, #837), faster lowering (#829), and libc-bound `memmove`/`memset` QCalls (#797) bring `main` to **203 better, 237 ties, 16 worse** (96.5 % beating or tying NativeAOT; 0 worse on Plaintext, JSON, Multiple queries, and Data updates; start-up `343 vs 551 ms`, executable `15.94 vs 16.18 MiB`, build time `76 s`, `1.6×–11×` lower peak RSS); `--gc-concurrent` (#819, #821) and `--gc-nursery` (#825, #834, #837) improved and kept opt-in.

### M8 — csharpc as dotnet's AOT backend: the fork
**Status:** ⬜ not started.

A fork of dotnet in which `dotnet publish -p:PublishAot=true` runs csharpc where NativeAOT's ILCompiler
runs today: the same IL inputs from `csc`, the same MSBuild properties (`OptimizationPreference`,
`IlcInstructionSet`, `InvariantGlobalization`, `StackTraceSupport`, `StripSymbols`, `NativeLib`,
`DirectPInvoke`, trimming descriptors and feature switches, ...) and the same outputs, so existing
projects get csharpc by switching the AOT backend ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)).
Prerequisites: M7 (and with it M2–M6: IL as the primary input path, csharpc compiling Roslyn and itself,
NativeAOT parity on the compatibility corpus).
Acceptance gate: dotnet's own tests for the AOT path all pass with csharpc in NativeAOT's place —
dotnet/runtime's NativeAOT runtime tests, the libraries' tests in their NativeAOT configuration, and the
SDK's `PublishAot` tests (exclusions only for tests of ILCompiler internals, each listed). Tracked before
the fork by building those suites with csharpc on CI and reporting the pass rate. Until then `Csharpc.Sdk` is the integration point and adopts
NativeAOT's property names as it honours them.
How the fork is run: it is a fork of `dotnet/dotnet` (the virtual monolithic repository that builds the SDK, runtime and ASP.NET Core together), and it keeps only its `main` and the branches the work needs (upstream's other branches
are not carried). The csharpc integration lands through a pull request from our working branch into the
fork's own `main`; nothing is proposed upstream to dotnet at this stage.
Done when NativeAOT's code is removed from the fork, csharpc takes its place, the fork is built, and its
acceptance gate passes.

### M9 — The finish line: TechEmpower through the fork
**Status:** ⬜ not started.

The project's definition of done: the dotnet fork of M8 — NativeAOT's code removed, csharpc in its place
behind `PublishAot` — builds the ASP.NET Core TechEmpower entries .NET runs with NativeAOT, through the
ordinary `dotnet publish -p:PublishAot=true`, and they beat the NativeAOT-compiled entries in the
TechEmpower environment. M7 proved csharpc itself; M9 proves it as a drop-in replacement, with the same
project files and the same publish command.

### Credibility deliverables (cross-cutting)
- A technical report: what csharpc demonstrates (Roslyn's CFG as a mid-level IR, a C# corelib with
  whole-program LLVM optimization, the size/start-up/throughput/security results) and where it falls
  short.
- Benchmarks generated by CI in a pinned environment, apples-to-apples with NativeAOT and the JIT.
- Scope fixed to .NET 11 GA (`global.json` `11.0.100`, `allowPrerelease: false`) and C# 14: converge on completeness rather than track releases.
- **Distribution:** After every green CI on `main`, `.github/workflows/release.yml` ships a rolling
  GitHub prerelease (`latest-main`) and RID-specific NativeAOT tool packages
  (`0.1.0-alpha.<ci_run_number>`) to GitHub Packages. Tags `v*` on a commit with green main CI
  publish a named release and that version, also to nuget.org (Trusted Publishing via `NuGet/login`
  in `release.yml`; repo variable `NUGET_USER`; no GitHub environment). Archives and `dotnet tool install` carry the same
  binaries (libLLVM bundled; clang/lld remain a host prerequisite). Container:
  `ghcr.io/jonathanperis/csharpc`. See the README Install section.

## Follow-ups

The measured losses and open follow-ups of the original goal, moved here from the tracking issues #473–#477 (closed 2026-11-25) so
that the issue list holds only bugs and decisions. Each item links the issue (closed) that keeps its numbers and analysis; re-measure
before working on one (`tools/il-first/measure-aot.sh`), since earlier changes move them. A new loss or follow-up is added here.

### Run time against NativeAOT (was #473)
Accepted losses: the runtime boundary (ADR 0024) does not move for small speed gains. A loss whose only fix is a boundary move is marked
"accepted, boundary" while it is below 2.0x NativeAOT's time, and is not open work; at 2.0x or more it goes to the owner. A loss that can be
fixed inside the boundary stays open at any ratio.

Linux rows re-measured 2026-12-02 on #573 (linux-x64, shared 4-core host; medians and quartiles of 15 pairs, run concurrently and then one
after the other; instructions by callgrind), largest first:

- Linux sockets, connect/accept (`benchmarks/sockets/socket_loopback.cs`): 1.32x NativeAOT's time run concurrently [1.27-1.36] and 1.40x one
  after the other [1.22-1.53] (299 against 225 us, the phase alone at 6 000 connections; CI's runner 1.17x); 1.20x pinned to one CPU. Both make the same
  socket system calls; csharpc makes 9.8 futex calls per connection against 5.5 and 1.45x the context switches: thread-pool wake-ups.
- Database-style queries over loopback sockets (a client sending 64-byte queries and reading 256-byte replies on N connections at once,
  server process on 2 CPUs; 2026-12-04, linux-x64 shared host, 15 interleaved pairs): wall time 1.30x NativeAOT's [1.27-1.38] with 1 connection,
  1.15x [0.96-1.26] with 4, 1.20x [1.03-1.28] with 8, 0.88x [0.84-1.11] with 16; CPU time 0.62x, 0.94x, 1.06x and 0.97x. On the CI runners'
  Xeon 6975P main is 1.06x-1.15x with 4 connections, 1.45x-1.65x with 8 and 1.28x-1.32x with 16 (run 47129464220). Not code: with 8 connections
  csharpc executes 690 M instructions against NativeAOT's 1 023 M, and monitor enter/exit (64 M against 68 M), the socket calls and SafeHandle
  cost the same. The cause is wake-up latency in the thread pool: with one connection NativeAOT's worker spins and spends twice the CPU to
  answer sooner; with 4-16 its idle worker's poll and the epoll thread share the 2 CPUs. #581 (one wake-up at a time, last sleeper first,
  signalled after the queue's lock) took connect/accept to 0.82x-1.0x and `Dns` to 0.45x-0.72x of main's time on 5 CPU models, but 4
  connections on the Xeon 6975P to 1.4x-1.6x, and no fixed poll budget (`CSRT_POOL_SPIN_US`) avoided a regression elsewhere, so it was closed
  unmerged. Open, inside the boundary: a pool policy that passes the no-regression rule.
- ComponentModel (`componentmodel_throughput`): 1.16x concurrent [1.12-1.23], 1.21x sequential [1.12-1.23], with fewer instructions (1.03 G
  against 1.05 G) and equal user time: first-touch page faults (8 940 against 2 600; kernel time 35-40 against 17 ms) as the heap grows to the
  first collection at 32 MiB. A first budget of 16 MiB closes it (147 to 126 ms, NativeAOT 137; RSS 38 to 22 MiB; Convert 0.82x, memory 0.81x,
  exprtree 0.74x of today's CPU) but moves AES-CBC decryption at `crypto_hash_aes` scale 2 from 320 to 553 us and at scale 4 from 537 to 908
  (scale 1 1 496 to 1 076, scale 8 911 to 576), so it was not merged; populating chunks ahead (`MADV_POPULATE_WRITE`) saves only about 9 of
  the 28 ms that faulting in 32 MiB costs.
- Linux sockets, `Dns` for localhost: 1.10x concurrent [1.02-1.13], 1.19x sequential [1.12-1.24] (3 000 lookups alone, 162 against 144 us);
  two CI runs at 1.54x-1.55x (36 against 23 us, where `getaddrinfo` itself is cheaper). Both take it through `Task.Run` and call `getaddrinfo`
  once; csharpc makes 8.5 futex calls per lookup against 2.3: the same thread-pool wake-ups, so it is not bound to the boundary.
- `SocketAsyncEventArgs` round trips on Linux: 1.05x concurrent [1.02-1.13] and 1.05x sequential [0.96-1.17]: at the edge of the spread, no
  verdict. The 64 KiB stream is at parity (0.94x [0.88-1.00], 0.93x [0.87-1.15]; CI 1.02x), the 1.22x of CI run 46897216978 did not reproduce;
  async and synchronous round trips 1.04x and 0.88x concurrent, 0.84x and 1.01x sequential, no loss.
- Guid parsing on macOS (the parse phase of `guid_throughput`, all five formats, 11 interleaved runs): 1.27x NativeAOT's time (71.4 against
  56.0 ms), outside the "X" format (44.1 against 41.1 ms). The "X" loss was `IndexOfAnyWhiteSpace` asking `char.IsWhiteSpace` about every
  character; with its vector prefilter all five formats are faster than NativeAOT on Linux (arm64 37.5 against 38.3 ms, x64 40.0 against
  41.2), and "X" alone went from 1.28x/1.21x/1.52x to 1.07x/1.05x/1.07x (Linux arm64, x64, macOS). Formatting is faster than
  NativeAOT since the struct-to-vector `BitCast` went through an integer slot: macOS 12.1 to 7.0 ms against 8.1 (1.49x to 0.86x), Linux arm64
  13.2 to 9.0 ms against 10.0 (1.32x to 0.90x); the whole benchmark is 0.94x on macOS since #607.
- Synchronization primitives, `sync_throughput` (#428): the phase loss is gone since #461 (stack-allocated SpinUntil delegates). Run concurrently in pairs with NativeAOT
  (both under the same host load, median of 15), csharpc/NativeAOT is 1.00 on ManualResetEventSlim, 0.52-0.66 on ping-pong, 0.11 on
  CountdownEvent, 1.19-1.21 on Barrier and 0.78-1.00 on SpinUntil; the whole program 1.16-1.18, with quartiles 0.84-1.79. Both make the
  same system calls (sched_yield, futex) in the same numbers, and their threads are off the CPU most of the time, so the wall time
  measures the scheduler slices other processes take on a loaded 4-core host. Re-measure on a quiet machine before treating Barrier as
  a loss. Thread.SpinWait spins .NET's normalized yield (about 37 ns) since #564.
  Re-measured 2026-12-02: 1.11x [0.87-1.55], CPU time 0.87x [0.75-1.17]: still no verdict on this host.
- Task tracing: TplEventSource and AsyncProfilerEventSource exist at .NET's first-use points, but csharpc's own task scheduler raises
  none of their events, and `Parallel` has no `Parallel.EventSource` (#455, #527).
- Windows sockets from the framework's IL over the runtime's I/O completion port (#441, `benchmarks/sockets/socket_loopback.cs`, Windows CI
  runners; #568): the 64 KiB stream loss (1.4x-1.6x NativeAOT's time) is gone, 0.97x-1.00x on every CPU model the runners have. Left, as before
  #568: async round trips 1.01x-1.15x on EPYC 9V74 (27 against 24 us; 1.02x on 9V45; 0.81x-0.91x on Xeon 8573C and EPYC 7763), SocketAsyncEventArgs
  1.16x on EPYC 9V45 (0.90x-1.00x elsewhere), `Dns` for localhost 1.01x-1.13x: accepted, boundary (GetAddrInfoExW's routine runs on a
  Windows thread, where NativeAOT runs the managed callback at once and csharpc, whose collector does not know that thread, posts it to the
  pool; closing that means managed code on foreign threads). Executable 1 602 KiB against the former copy's 715 and NativeAOT's 1 997.
- AES-CBC decryption from the framework's IL 1.5x-1.9x NativeAOT's time on every OS (`benchmarks/tls/crypto_hash_aes.cs`: 1 MiB, Linux
  1.92x, macOS 1.51x, Windows 1.57x; `CryptoStream` 1.32x on Windows), while encryption, hashing, HMAC, PBKDF2 and RNG are at parity (#449).
  Update: `#640` (PR `#647`) merged large GC block reuse + weak large `byte[]` pooling + primitive array zeroing bypass. Earlier unmerged tries (#571) also tested pooling in `ArrayPool<T>.Shared`. `ArrayPool.Create`, found on the way, is fixed (#573).
- Linux sockets, what was tried for connect/accept and `Dns` (#581, not merged): one pool wake-up under way at a time, the last worker to sleep
  first, signalled after the queue's lock is released, the lock an adaptive mutex. connect/accept 0.82x-1.0x of main's time and `Dns` 0.45x-0.72x on
  5 CPU models (0.95x-1.0x and 0.92x-1.1x NativeAOT), the interim TechEmpower app unchanged or 1 % faster, but a database-style client with 4
  connections on 2 CPUs of a Xeon 6975P takes 1.4x-1.6x (0.8x-0.97x on the other four models): there the idle worker's 100 us poll competes with
  the epoll thread. Main has that state too and usually misses it because its slow wake-ups put the poller to sleep. A shorter poll
  (`CSRT_POOL_SPIN_US=25`) is 1.0x at 4 connections and 0.65x-0.8x at 8 and 16, but 1.2x-2.9x with one connection and on SocketAsyncEventArgs.
- Database-style queries over sockets on a Xeon 6975P with 2 CPUs: main takes 1.06x-1.15x NativeAOT's time with 4 connections, 1.45x-1.65x with 8
  and 1.28x-1.32x with 16 (run 47129464220), the same poll; 0.5x-0.6x with one.
- IL lowering: List.Add from the framework IL costs 33 % more instructions than the shadow (NoInlining AddWithResize blocks
  promotion of size/version) (#259).
- Gone: `Guid` on macOS arm64, 1.97x NativeAOT's time to 0.94x (#607): `Guid.NewGuid` took one `getentropy` system call per GUID (616
  against 285 ms per million, 9.5 of 12.4 s in the kernel for 20 million); the runtime now takes `arc4random_buf` on Apple platforms, as
  .NET's libSystem.Native does (300 against 352 ms).
- Gone when re-measured 2026-12-02 (concurrent / sequential medians of 15 pairs, instructions): BigInteger 0.82x / 0.79x, 314 M against 460 M
  (#448); Convert 0.91x / 0.90x, 551 M against 880 M (#435); string helpers 0.95x [0.89-0.99] / 1.00x [0.96-1.12], 930 M against 1 174 M (#446);
  Guid 1.00x / 1.02x [0.97-1.09], 2 141 M against 2 238 M (the 1.08x of #565); Linux crypto hashing 0.94x [0.92-0.97] / 0.96x [0.93-1.05]
  (25 pairs; #452); the file system is at parity with NativeAOT, 1.01x [0.98-1.04] / 0.99x [0.94-1.03], kernel time 0.99x (its 1.31x was
  against the deleted shadows, #438).
- Done since the tracker opened: tracing from IL, `tracing_throughput` 1.08x to 0.86x NativeAOT's time (307 against 355 ms, 2 506 M
  against 3 026 M instructions; #454, docs/il-first/System.Diagnostics.Tracing.md): EventPipe's `DefineEvent` placeholder handle, value-type
  type tests that stop at the exact table, and `PropertyInfo` keeping its accessors.

### Size and compile cost (was #474)
- Every program that prints a number carries CoreLib's culture start-up (~80 KB) (#431).
- Executables that grew since their docs/il-first rows were recorded, re-measured on #573: `componentmodel_throughput` 2 800 312 B (2026-11-11,
  19f86828) to 3 579 320 (NativeAOT 3 378 736), `convert_throughput` 681 944 (2026-11-15, afb28b46) to 1 073 296, `biginteger_throughput` 424 248 to
  440 536 and `string_throughput` 279 528 to 291 752 (2026-11-20). `crypto_hashing_throughput` (900 840 to 530 592) and
  `io_filesystem_throughput` (947 808 to 570 472) shrank. The commits are not bisected.
- Struct method tables lower ToString/Equals/GetHashCode and dispatched interface slots for typeof-only structs (#420).
- Fold EventSource.IsEnabled() when the program can have no EventListener: Barrier pulls in 190 KB (#429).
- TLS/X.509 from IL on Linux: executables 1.5x–3.3x the copies' size, compile CPU 3.4x NativeAOT's (#456).
- File system from the framework's IL: 2.67x larger than the deleted shadows (#438).
- Done (#373): `Hashtable` from the framework's IL (`docs/il-first/System.Collections.Hashtable.md`, via `UpstreamSupport.Format`).
- Release bundle: ship only the framework assemblies the IL route can reach (the bundle grew from 59.9 to 92.7 MB) (#379).
- Do not link the NonBacktracking regex engine when RegexOptions is a constant without NonBacktracking (#214).
- Done: `CustomAttributeData` as constant tables (#578): linux-x64 `tracing_throughput` 4 282 048 to 4 029 768 B, `tls_handshake` 7 493 176
  to 7 136 208 B, `componentmodel_throughput` 3 579 600 to 3 495 320 B, `exprtree` 3 173 352 to 3 105 952 B (NativeAOT 3 788 432, 6 229 200,
  3 378 736 and 2 992 432 B).
- Linq from IL instantiates its select iterators for every source × result pair that meets through `Iterator<T>.Select<TResult>` (#613: 4.4 M
  of 6.1 M lowered methods and a 92 GB peak on a large WinForms app). NativeAOT's generic-virtual-method analysis makes the same pairs (an
  override for every constructed class deriving from the method's class), but it compiles each canonical form once and builds the exact
  types at run time. So the pairs themselves are bounded only by sharing the iterator classes (ADR 0026).
  Done (#613 closed): class vtable slots are filled per dispatched instantiation (`VirtualMethodUse` of the instantiated slot: 3 328 to 2 057 lowered methods, 1 584 to 502 select-iterator methods, peak RSS 323 to 286 MB on sample 1862), and `--shared-generics` Steps 4.1 (#630), 4.2 (#639), 4.3 (#646), 4.4a (#651), 4.4b (#659), 4.4c (#663), and Steps 5–6 default-on (#664, `#422` audit) are merged, followed by `-O0` partitioned coroutine lowering (#666) and pre-LLVM memory release (#670).
- Done (#638, PR #644): packed `System.Type` metadata records, ULEB128 compositions, `CODES16`, and `typeinfo` trim (followed #627's monitor hash-chain move-to-front fix).
- Done: a monitor entry found behind others in its chain moves to the front, and a lookup checks only the chain's head before its
  out-of-line walk. With about 35 locked objects in 256 buckets, whether a hot lock took an extra step depended on heap addresses.
  Native counts for `componentmodel_throughput` over five runs: main took 579 473 / 579 451 / 4 / 2 / 2 extra steps per 1 048 576
  lookups; now 31 to 76 lookups leave the head. Callgrind, three runs each, main against this change: `componentmodel_throughput`
  1 026.93 / 1 029.57 / 1 026.93 M to 1 017.64 M three times; `semaphoreslim_throughput` 2 843 / 2 836 / 2 821 M to
  2 712 / 2 724 / 2 744 M; `sync_throughput` 705 / 681 / 678 M to 690 / 670 / 673 M; `tracing_throughput` 2 523.96 M to 2 522.56 M;
  `concurrent_throughput` 732 / 730 / 763 M to 733 / 716 / 718 M; `threading_throughput` 4 580 365 820 to 4 580 366 162 (+342).
- An `EventSourceSupport=true` hello world is 4 084 760 B against NativeAOT's 3 726 368 B (linux-x64): most of the difference is
  NativeRuntimeEventSource's manifest metadata, kept for reflection (#455, #529).

### Types still to serve from the framework's IL (was #475; ADR 0023/0024)
- Done since the tracker opened: the `VectorMath`-backed members of `Vector2`/`3`/`4`, `Quaternion`, and `Matrix4x4` (`Sin`, `Cos`, `SinCos`, `Exp`, `Log`, `Log2`, `Hypot`, `DegreesToRadians`, `RadiansToDegrees`, `Round(..., MidpointRounding)`, `CreateFromYawPitchRoll`; #654); `System.IO.Pipes` (#679/#680) and `System.Diagnostics.Process` (#102, #681/#682) from the framework's IL across Linux, macOS, and Windows (`docs/il-first/System.Diagnostics.Process.md`; only WASI keeps `corelib/ProcessStart.cs`); System.Net.Sockets, NameResolution and NetworkInformation from the Windows framework IL over the runtime's I/O completion port (#441, ADR 0024's addendum); System.Uri from System.Private.Uri's IL (#442); TimeSpan formatting through CoreLib's TimeSpanFormat (#447); Guid (#416); ManualResetEventSlim and SpinWait from CoreLib, Barrier from System.Threading (#414);
  ArrayList and BitArray (#372); BFloat16 and Decimal32/64/128 (#405, docs/il-first/System.Numerics.IeeeTypes.md); Vector2/3/4, Plane,
  Quaternion, Matrix3x2 and Matrix4x4 (#451, docs/il-first/System.Numerics.Vectors.md); System.Half (#410, docs/il-first/System.Half.md).

- Done (#655 / PR #658, #673 / PR #674): `DataTable.Clone()`, `DataTable.Copy()`, and `DataSet.Clone()` compile and match .NET 11 (`1883_builtin_interface_clone_datatable`), enabled by `Array.Copy` on `System.Array`, `AssemblyLoadContext.EnterContextualReflection`, `Type.GetDefaultMembers`, IL delegate `Invoke` bodies (#658), and `string`/`T[]` `ICloneable` dispatch (#674; #583 follow-up closed).

### Native hosting (after #294: #528, #532, #534)
- Exports (`[UnmanagedCallersOnly(EntryPoint)]`) and `--splitinit` on Windows (COFF/MinGW) and WebAssembly: "not supported by csharpc yet" today.
- `NativeLib=Shared|Static` on macOS (a dylib), Windows and WebAssembly.
- Linking into the .NET for macOS/iOS host (`libxamarin-dotnet-nativeaot.a`, the registrar object, the MonoBundle rpath), with a macOS project test.
- NativeAOT leaves out the module initializer of a module whose code it only inlined; csharpc runs it, as the JIT does (docs/04-runtime.md,
  "Module initializers").

### Stack allocation (was #476; after #457, #461)
- Small arrays that do not escape (#458).
- Signaling-NaN floats NativeAOT quiets through those optimizations (#551, #558, #561): a float read from a small heap array
  (`BitConverter.ToSingle(new byte[]{...})`, `BinaryPrimitives`/`MemoryMarshal.Read` over a new array, `Unsafe.As` into a new `int[]`),
  a `ReadOnlySpan<byte>` data property, or a `static readonly` int field keeps a signaling NaN's bits under csharpc (the same on every
  platform), where NativeAOT stack-allocates the array or preinitializes the static and quiets it. Matching follows from that work
  (and static preinitialization); `1690_float_signaling_nan_local_reinterpret` covers the forms that already match.
- Allocations inside try regions, as `invoke`s (#459).
- wasm32, and under `--gc-nursery` (#460; enabled under `--gc-concurrent` in #819).

### Hardware intrinsics (after #434)
- arm64 answers as NativeAOT's default does (AdvSimd, ArmBase and Vector64 at compile time; Aes, Sha1, Sha256, and Crc32, Dp, Rdm except on
  macOS, at run time) and every member of those classes is lowered; samples 1800 and 1801. `ascii_base64_throughput` on arm64 is
  0.91x NativeAOT's time on Linux (1.11x before AllSet/AnySet took RyuJIT's pairwise uminp/umaxp fold) and 0.89x on macOS
  (docs/il-first/System.Text.Ascii.md). Not done: `Vector64`/`Vector128` members that need
  boxing (`ToString`, a type test of a boxed vector), their `GetHashCode` by name and the integer `IsZero` family are explicit diagnostics.
- `--cpu` / `--features` above x86-64-v2 keep the x86-64-v2 answers: NativeAOT's `IlcInstructionSet` with AVX2 also reports Avx, Avx2, Fma,
  Bmi1/2, Lzcnt and Vector256 accelerated (and a 32-byte `Vector<T>`), which needs Vector256 lowered.
- The x86 members the framework never calls but a program may (the scalar `CompareScalar*` family, `DotProduct`,
  `MultipleSumAbsoluteDifferences`, `MaskMove`, the scalar rounding and reciprocal forms, `Sse41.Insert` of a float) are an explicit
  diagnostic.

### Struct layout (after #603)
- Ref structs keep their declared field order: where the runtime's automatic layout puts a byref (`ref T`) field relative to references
  and primitives is unmeasured, so csharpc doesn't reorder a ref struct (docs/03-lowering.md, "Structs").
- On wasm32 the automatic-layout rule (#603) is applied as measured on x64 and arm64 (nested structs and Int128 capped at 8 in a
  reference-holding struct), unmeasured against a 32-bit NativeAOT target.
- Boxing a struct with a `Vector<T>` field (its generated `Equals`) is still an explicit diagnostic ("type test against
  System.Numerics.Vector<T>").

### Shared generics (was #477; ADR 0026)
- Done (#613 closed, #422 closed): Steps 4.1 (#630), 4.2 (#639), 4.3 (#646), 4.4a (#651), 4.4b (#659), 4.4c (#663), and Steps 5–6 default-on (#664, `--no-shared-generics` opt-out) merged across all 5 targets + Bootstrap.

### Collector and threads (after #609)
- Done (#616, PR #650): fair `g.lock` hand-off against back-to-back `GC.Collect` starvation on macOS.
