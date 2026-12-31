# Capabilities & Platform Support

`csharpc` compiles .NET 11 / C# 15 (via Roslyn `5.13.0` GA) source files, `.csproj` projects, and IL assemblies into native executables, shared or static libraries, or WebAssembly (`wasm32-wasip1`/`wasm32-wasip2`/`browser-wasm`) using Roslyn and LLVM 20. This page summarizes what works today, which targets are supported, and where the closed-world boundaries sit.

## Quality Bar

Priorities, in order, are **Security, Speed, and Size**. Every test program must produce byte-identical stdout and the same exit code as real `.NET 11`. That guarantee is checked at both `-O0` and `-O2` across **1,175** differential samples, **195** conformance 1 programs, and **258** conformance 2 programs on five CI platforms.

Whenever a language or library construct is outside what `csharpc` supports, the compiler emits an explicit diagnostic (`CSLLVM0001`) instead of guessing or silently miscompiling.

## Supported Targets

Five CI platforms cover seven targets (`x86-64`, `arm64`, `macos-arm64`, `windows-x64`, and `wasm32-wasi` covering `wasm32-wasip1`, `wasm32-wasip2`, and `browser-wasm`), plus two Android NDK targets (9 targets total, with `x86_64-linux-android` executed on an API 34 KVM emulator in CI).

| Target | Output & Linking | Notes |
|---|---|---|
| `x86_64-unknown-linux-gnu` | Executables, shared/static `--nativelib`, and `--static` (`-static-pie`, ~740 KiB with glibc) | Tested by CI job `test (x86-64)`. Uses pthreads, `SIGPWR`/`SIGXCPU` stop-the-world GC, `libgcc_s` unwinding, OpenSSL 3 for TLS, and `gdb` with DWARF 4. |
| `aarch64-unknown-linux-gnu` | Executables, shared/static `--nativelib`, and `--static` (`-static-pie`, glibc) | Tested by CI job `test (arm64)`. Uses 4 KiB separate-code with 64 KiB-congruent segments via `lld`, OpenSSL 3 for TLS, and `gdb` with DWARF 4. |
| `arm64-apple-macosx14.0` | Executables and shared/static `--nativelib` (`--static` is not supported) | Tested by CI job `test (macos-arm64)`. Uses pthreads, `SIGUSR1`/`SIGXCPU` stop-the-world GC, `libSystem` unwinding, Apple TLS shim, and `lldb` with DWARF 4. |
| `x86_64-w64-windows-gnu` | Executables, shared/static `--nativelib`, and `CustomNativeMain` via LLVM-MinGW | Tested by CI job `test (windows-x64)`. Links with `-lssp`, `--dynamicbase`, `--high-entropy-va`, and `--nxcompat`. Uses SRW/CV locks, `SuspendThread` stop-the-world GC, libunwind over SEH `.pdata`, and SChannel/CNG for TLS. |
| `wasm32-wasip1` | Static `wasi-libc` `.wasm` command modules and `--nativelib` WASI reactors (WIT exports / `--exportsfile`) | Tested by CI job `test (wasm32-wasi)` and `tests/wasm-reactor.sh` under `wasmtime v48+`. Uses WASI SDK 27 primary (WASI SDK 29+ supported via `getentropy` and automatic object-file fallback on `libLLVM-20`). Single-threaded with invariant culture; no `Thread.Start`, sockets, TLS, OS crypto, or child processes. Uses finalized `exnref` Wasm EH (LLVM 20+; polling fallback on LLVM 18–19) and post-opt `RootSpilling`. |
| `wasm32-wasip2` | Native WASI Preview 2 component modules and reactors | Tested by `tests/wasm-wasip2.sh` in CI `suites (wasm32-wasi)` under `wasmtime v48+`. Shares WASI SDK 27 primary (WASI SDK 29+ supported via `getentropy` and automatic object-file fallback on `libLLVM-20`), finalized `exnref` Wasm EH, `RootSpilling`, and single-threaded WASI boundaries (`wasm64` and `wasi-threads` remain explicit diagnostics). |
| `browser-wasm` | `wasm32-wasip1` core module plus zero-dependency ES module host (`<output>.mjs`) with `.NET 11` `[JSImport]`/`[JSExport]` bridge | Tested by `tests/browser-wasm.sh` in CI `suites (wasm32-wasi)` in Node.js and headless Chromium (`WebAssembly.instantiateStreaming`, `< 100 KiB` hello payload). Zero JS bridge overhead on plain WASI modules; `Task`, arrays, `Span<T>`, and dynamic `JSHost.ImportAsync` throw `PlatformNotSupportedException`. |
| `aarch64-linux-android` | Executables and shared `.so` libraries (`global-dynamic` TLS), linked with NDK defaults | Checked by `tests/android.sh` (NDK ELF/link checks, including `JavaMarshal` IR lowering; no arm64 emulator CI yet). Defaults to API 28 (API 24 and 30 supported). Uses bionic `libc.so` with 16 KiB `p_align`, multi-threaded GC, `JavaMarshal` cross-reference GC bridge, `Task.Run`, exceptions, and `OperatingSystem.IsAndroid()`. |
| `x86_64-linux-android` | Executables, shared `.so` libraries (`global-dynamic` TLS), and `net11.0-android` `PublishAot=true` APKs | Checked by `tests/android.sh` (NDK ELF/link checks) and executed on API 34 KVM emulator in `.github/workflows/android-emulator.yml` via `tests/android-emulator.sh` (hello world, multi-threaded GC/`Task.Run`/exceptions, `--nativelib` `dlopen`/`dlsym`, `JavaMarshal` bridge topologies) and `tests/android-workload-apk.sh` (end-to-end `net11.0-android` `PublishAot=true` APK boot verifying `JavaInteropRuntime.init`, trimmable typemap, `MainActivity.OnCreate`, and `GC.Collect`). Defaults to API 28. Uses bionic `libc.so`. |

For per-OS runtime ABI details, see [Runtime (`csrt`)](runtime.md#platforms). For I/O and P/Invoke behavior, see [Interop & I/O](interop-io.md). For WebAssembly usage and Component Model packaging, see [WebAssembly (WASI & Browser)](webassembly.md). For cross-compilation commands, see [Compilation Workflows](getting-started.md#compilation-workflows).

## Distribution & Integration

All releases target pinned **`.NET 11 GA` (`11.0.100+`)** and **C# 15** (Roslyn **`5.13.0` GA**), licensed under the **MIT License** ([`LICENSE`](../LICENSE)).

| Mode | Where to get it | What is included |
|---|---|---|
| **Release archives** | GitHub Releases (`latest-main`, `0.2.0-alpha.<run>`, `v*` tags) | Bundles `csharpc`, corelib, `runtime/`, `CsharpcUpstream.dll`, `libLLVM` 20, and GDB/LLDB pretty-printers. Requires host `clang` and `lld`. |
| **`dotnet tool`** | `nuget.org` (`v*` tags) and GitHub Packages | Global CLI (`dotnet tool install -g csharpc --prerelease`) with bundled `libLLVM` 20 and pretty-printers. Requires host `clang` and `lld`. |
| **Container image** | `ghcr.io/jonathanperis/csharpc:latest-main` | Preinstalled compiler, LLVM, and linker toolchain for CI and headless builds. |
| **`Csharpc.Sdk` (MSBuild)** | NuGet (`UseCsharpc`, `PublishCsharpc`, `UseCsharpcPublishAot`) | Pure-IL package (requires host `libLLVM` 18–20 and `clang`). Integrates with `dotnet build`, `dotnet publish`, and `PublishAot=true` ([drop-in.md](drop-in.md)). |
| **Zero-ILCompiler fork SDK** | [`tools/dotnet-fork/build-sdk.sh`](../tools/dotnet-fork/README.md) | Patched `.NET 11` SDK that imports `Csharpc.NativeAot.targets`, letting plain `dotnet publish -p:PublishAot=true` run with zero `ILCompiler` or NativeAOT downloads. |

## Language & Library Support

Features marked **Supported** are differential-tested against `.NET 11`. Features marked **Partial** follow closed-world or OS boundaries.

| Area | Status | What works today |
|---|---|---|
| Program entry & builds | Supported | Top-level statements, `Main`, `async Task Main`, multi-file builds, `.csproj` projects, transitive `ProjectReference` (with cycle guard and `DisableTransitiveProjectReferences`), source generators, `#:property`, `Csharpc.Sdk`, and reproducible builds. |
| Binary & IL input | Supported | `-r X.dll`, `PackageReference`, RID assets, and direct `csharpc app.dll` compilation. IL `TypedReference` opcodes (`mkrefany`, `refanytype`, `refanyval`) are supported; `arglist`, `jmp`, `ckfinite`, and undocumented source `__makeref`/`__reftype`/`__refvalue` stay diagnostics. |
| Primitives, structs & tuples | Supported | All numeric primitives, `decimal`, `BigInteger`, `Int128`, `Half`, `DateTime`, `TimeSpan`, `readonly` and `ref struct`, records, flat tuples, and C# 14/15 `extension` blocks (instance/static properties, generic methods, and operators including `+=`). |
| C# 15 language features | Supported | `union` declarations & `[Union]` attribute reflection (`IsDefined`/`GetCustomAttributes` in source and IL), `closed class` / `closed record` hierarchies with exhaustive `switch` expressions, extension blocks/operators, and `.NET 11` `Runtime Async` (`runtime-async=on` source and IL parity). |
| Strings & globalization | Supported | Framework `StringBuilder` IL, `MemoryMarshal.TryGetString` on constant strings, and ICU culture behavior ([globalization.md](globalization.md)). Win32 NLS is not used. |
| Generics & `dynamic` | Supported | Reference-type generics share canonical code by default ([ADR 0026](adr/0026-shared-generics.md)); value-type generics are monomorphized. `dynamic` binds at compile time ([ADR 0019](adr/0019-dynamic.md)). |
| Delegates, unsafe & `calli` | Supported | Lambdas, closures, events, raw pointers, `fixed`, `stackalloc`, `Span<T>`, `Memory<T>`, and managed or unmanaged `delegate*` function pointers (`calli`). |
| Control flow & exceptions | Partial | Loops, pattern matching (including slice patterns on arrays, strings, and spans), Itanium unwinding, and exception filters. User and IL stack traces are exact; frames inside corelib internals emit `CSLLVM0006`. |
| Async, iterators & LINQ | Supported | `yield`, `async`/`await`, custom awaitables (instance, static extension, and `extension` block `GetAwaiter`, `INotifyCompletion`/`ICriticalNotifyCompletion`, struct/class awaiters), `.NET 11` `Runtime Async`, and `await foreach` lower as LLVM coroutines. `TaskCompletionSource`, framework `System.Linq`, and interpreted `System.Linq.Expressions` are supported. |
| GC & finalizers | Supported | Conservative non-moving stop-the-world mark-sweep GC with default-on atomic-bitmap parallel marking on native pthread targets, warm/released chunk splitting, large-heap taper, `GC.GetAllocatedBytesForCurrentThread()`, finalizers, `GC.TryStartNoGCRegion`/`EndNoGCRegion` (`RegisterNoGCRegionCallback` stays `CSLLVM0002`), `ObjectiveCMarshal` (macOS), and `JavaMarshal` (Android) ([ADR 0021](adr/0021-finalizers.md)). Generational nursery (`--gc-nursery`) and concurrent marking (`--gc-concurrent`) are opt-in. |
| Threading & sync | Supported | `Thread` (including `Join(TimeSpan)`), `Monitor` (including `Wait(TimeSpan)`), `Interlocked`, `Parallel` (including `ForEachAsync` over `IAsyncEnumerable<T>`), `TimeProvider` overloads, the thread pool, and `WaitHandle` (`EventMultiWaiter`, plus Windows named `Mutex` kernel namespaces and multi-handle waits). Cross-process named `Mutex` remains a diagnostic on Unix. |
| Reflection | Partial | `Type` predicates, `Type.GetType()`, generic inspection, `Assembly` metadata, member lookup, `Invoke`, `CreateDelegate`, closed-world `MakeGenericType`, `Marshal.QueryInterface`/`ComInterfaceMarshaller<T>`, and `[Nullable]` metadata on annotated or constant `typeof(C)` flows. Unreached types (`obj.GetType()`), non-public ref-assembly fields, fixed/ref fields, `FieldHandle`, `MakeByRefType`, and `Reflection.Emit` throw `NotSupportedException`. |
| Debug info | Supported | `-g` emits DWARF 4 for source files and portable PDBs, covering enums, `Span<T>`, `Nullable<T>`, named `ValueTuple`, `decimal`, `List<T>`, closures, and static fields. Ships with GDB/LLDB pretty-printers and DAP configs ([debugging.md](debugging.md)). |
| Collections, Regex & JSON | Supported | Compiles from framework IL: `System.Collections*`, `MemoryExtensions.SplitAny`/`Count`, `Array.FindIndex`, `BitConverter` `Half`, `Math.BigMul` `Int128`/`UInt128`, `INumberBase<decimal>` predicates, `Console` window/cursor/`CancelKeyPress`, `Regex` (including `[GeneratedRegex]`), `System.Text.Json`, and SIMD `Vector<T>` / `Vector128<T>` / `Vector256<T>` / `Vector512<T>` (including `NarrowWithSaturation` and AVX2/AVX-512 `PermuteVar*`, plus runtime-dispatched AVX-512BW/AVX2/SSSE3/NEON/Wasm `PackedSimd` `+simd128` kernels for `span.c`, ASCII/UTF-8, `OrdinalCasing`, `HexConverter`, and ARM64 `Sha3`/`Sm4`). Source-gen JSON is the AOT default, and reflection JSON is opt-in like NativeAOT. |
| File I/O, sockets & HTTP | Supported | Framework `System.IO`, epoll/kqueue/IOCP sockets, HTTP/1.1, system proxies, and gzip/deflate/brotli compression ([interop-io.md](interop-io.md)). |
| TLS & X.509 (`https://`) | Partial | Framework IL over OpenSSL 3 on Linux, Apple's TLS shim on macOS, and SChannel/CNG on Windows ([ADR 0022](adr/0022-tls.md)). WASI throws `PlatformNotSupportedException`. |

The bundled corelib stays compact at **204 files (~60.4k lines)** in [`src/Csharpc/corelib`](../src/Csharpc/corelib), while **41** upstream CoreLib slice lists compile directly from upstream .NET IL ([corelib.md](corelib.md), [ADR 0023](adr/0023-framework-il-first.md)).

## Closed-World Boundaries & Diagnostics

Like NativeAOT, `csharpc` uses a closed-world compilation model ([ADR 0006](adr/0006-closed-world-compilation.md)). Run-time code generation (`Reflection.Emit`) and dynamic assembly loading (`Assembly.LoadFrom`) are out of scope.

| Diagnostic or Exception | Meaning |
|---|---|
| `CSLLVM0001` | Construct not yet supported — for example `arglist`, `jmp`, `ckfinite`, undocumented source `__makeref`/`__reftype`/`__refvalue`, or unsupported expression-tree shapes. |
| `CSLLVM0002` | Missing library member across intrinsics, corelib contracts, and framework IL. |
| `CSLLVM0006` | A stack-trace frame inside corelib internals was omitted. |
| `CSLLVM0011` | Invalid `[UnmanagedCallersOnly(EntryPoint)]` declaration (must be `static` and non-generic). |
| `NotSupportedException` | Unreached reflection targets (`obj.GetType()`), `MakeByRefType`, `Reflection.Emit`, HTTP/3/QUIC, NTLM/Negotiate, or cross-process named `Mutex` on Unix. |
| `PlatformNotSupportedException` | OS-unavailable APIs such as `JavaMarshal` off Android, and threads, sockets, TLS, OS crypto, `FileSystemWatcher`, signals, or processes on WASI (`tests/platform-skips.txt`). |

## How csharpc Compares

| Toolchain | Targets | Pipeline | Runtime & GC | Wasm Approach | Key Strengths & Trade-Offs |
|---|---|---|---|---|---|
| **`csharpc`** | Native (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, `android-arm64`, `android-x64`) + `wasm32-wasip1` / `wasm32-wasip2` / `browser-wasm` | Roslyn CFG + direct IL front-end → LLVM 20 IR + runtime bitcode LTO (no RyuJIT/ILCompiler) | Compact C runtime (`csrt`) + sliced `.NET 11` IL; conservative non-moving mark-sweep default (`--gc-nursery` / `--gc-concurrent` opt-in) | Finalized `exnref` Wasm EH (`ExnRefLowering`, LLVM 20+; polling fallback on LLVM 18–19) + post-opt `RootSpilling`; WASI Preview 1/2 + reactors + zero-Emscripten `browser-wasm` + `[JSImport]`/`[JSExport]` | Standalone CLI and drop-in `PublishAot=true`; smallest binaries (`28 KiB` Hello World), lower TechEmpower peak and idle RSS, faster start-up, Full RELRO + FORTIFY; slower whole-program LLVM compile times on large apps |
| **`.NET 11 NativeAOT`** | Native desktop/server/mobile OS targets | ILCompiler + RyuJIT → native machine code | Full CoreCLR/NativeAOT C++ runtime with precise moving GC | Not supported directly (experimental fork below) | Fastest large-app AOT compile times and broadest Microsoft-supported `PublishAot` surface; larger baseline binaries (`~1.3 MiB` Hello World) and higher TechEmpower peak RSS |
| **`NativeAOT-LLVM`** (`dotnet/runtimelab`, `feature/NativeAOT-LLVM`) | WebAssembly only (`browser-wasm`, `wasi-wasm`); experimental NuGet packages outside `PublishAot=true` | ILCompiler + RyuJIT C++ LLVM IR backend (`src/coreclr/jit/llvm*.cpp`) | Full NativeAOT C++ runtime; conservative GC on Wasm with pre-LLVM `LSSA` shadow stack | `VirtualUnwindFrame` shadow-stack chain + native Wasm/JS unwinding; Emscripten / WASI SDK 29 | Ahead on full upstream NativeAOT runtime coverage on Wasm, full `dotnet.js` async/Task/array JS interop, and `componentize-dotnet`; `csharpc` ships zero-Emscripten `browser-wasm` + `[JSImport]`/`[JSExport]`, WASI SDK 29 compatibility, and smaller/faster WASI components; no native x64/ARM64 targets or `PublishAot=true` integration |
| **`Mono AOT`** | Mobile (iOS/Android via .NET MAUI) and Blazor `browser-wasm` | Mono AOT (optional LLVM backend + interpreter fallback) | Full Mono runtime (`libmono`) | Emscripten / `dotnet.js` with optional interpreter | Mature mobile/Blazor ecosystem and dynamic fallback options; carries full Mono runtime footprint rather than minimal closed-world executables |

`csharpc` benchmarks compare against official `.NET 11` NativeAOT (RyuJIT) and `.NET 11` JIT on native x86-64/ARM64 ([benchmarks.md](benchmarks.md)), and head-to-head on `wasm32-wasip2` against `NativeAOT-LLVM` `10.0.0-rc.1.26357.1` (`.NET 10.0.402`, default Release: `10.6×–31.9×` smaller and `1.30×–3.27×` faster across 5 workloads; [benchmarks/wasm/RESULTS.md](../benchmarks/wasm/RESULTS.md), [webassembly.md](webassembly.md)).

## Current Trade-Offs

- **Compile speed:** Whole-program LLVM optimization over framework IL takes longer than NativeAOT on cold large-app builds (`8.9 vs 6.5 s` compatibility median; `91 vs 26 s` on default TechEmpower `PublishAot`, `273 vs 34 s` with 2-pass PGO). Project and MSBuild builds default to a project-local `obj/` two-tier cache (`--no-cache` / `CsharpcUseCache=false` opts out), bringing warm unchanged `Platform` rebuilds down to `1.1–1.7 s` standalone and `0.85 s` under `--ilc` ([ADR 0028](adr/0028-object-cache-and-compile-scaling.md)).
- **Explicit safety checks and floating-point ordering:** `csharpc` keeps explicit null checks (`NullReferenceException`, never relying on hardware fault traps) and uses strict IEEE-754 `-force-ordered-reductions` (`CSHARPC_ORDERED_REDUCTIONS=0` to disable) to vectorize ordered floating-point reductions without reassociating them.
- **Closed-world reflection and `dynamic`:** `Reflection.Emit` and dynamic `Assembly.LoadFrom` are unsupported. Reflection targets outside `[DynamicallyAccessedMembers]` or unreachable types throw `NotSupportedException`, and `dynamic` binds at compile time ([ADR 0018](adr/0018-reflection-metadata.md), [ADR 0019](adr/0019-dynamic.md)).
- **Opt-in GC and PGO modes:** The default conservative non-moving stop-the-world mark-sweep GC uses `CSRT_MT_REF_BITMAP` precise field scanning and Linux 2 MiB `MADV_HUGEPAGE` ([ADR 0029](adr/0029-precise-methodtable-bitmaps.md)) to keep binary size and idle RSS low. `--gc-nursery`, `--gc-concurrent`, `--pgo-gen`/`--pgo-use`, `--sample-profile`, and `--bolt` ([ADR 0027](adr/0027-pgo-and-layout.md)) are opt-in.
- **Runtime and baseline-size gaps:** On CI microbenchmarks (`52791154207`), x86-64 sweeps **24/24** vs both `.NET 11 JIT` and NativeAOT (`23` faster, `1` tie, `0` losses); ARM64 beats JIT `23/24` (`exprtree` `49 vs 45 ms` CPU) and sweeps **24/24** ahead/tied vs NativeAOT (`20` faster, `4` ties, `0` losses; `24/24` raw wall wins). On TechEmpower default (`51881647095`), worse metrics fell from `36` to **`11`** of `456` (`97.6%`, `Single query` and `Cached queries` swept `0` worse; PGO `51881652145` swept `Plaintext` `19/30/0` and hit `Deployment 4/0/1`). Culture and TLS startup still add baseline size to small networking or formatted-output apps ([benchmarks.md](benchmarks.md)).

See also: [Benchmarks](benchmarks.md), [Compatibility](compatibility.md), [Drop-in .NET & PublishAot](drop-in.md), [WebAssembly (WASI & Browser)](webassembly.md), [Security & Hardening](security.md), and [Testing & Reproducible Builds](testing.md).
