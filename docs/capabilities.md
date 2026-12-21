# Capabilities & Platform Support

**csharpc** compiles C# 14 / .NET 11 source files, `.csproj` projects, and IL assemblies directly to hardened native executables, shared/static libraries, or WebAssembly (`wasm32-wasip1`) via Roslyn and LLVM 18.

<a id="quality-bar"></a>

> **Quality bar:** **Security > Speed > Size.** Behaviour is verified byte-identical to real `.NET 11` (stdout and exit code) across **1,097** differential samples (`tests/samples/*.cs`), **195** conformance 1 programs, and **258** conformance 2 programs at `-O0`/`-O2` on 5 CI platforms. Unsupported constructs emit explicit `CSLLVM0001` diagnostics instead of guessing.

## Supported Targets & Toolchains

| Target triple | CI gate | `--nativelib` | Static link | Runtime, threading, TLS & debug notes |
|---|---|---|---|---|
| `x86_64-unknown-linux-gnu` | `test (x86-64)` | Shared / Static | `--static` (`-static-pie`, ~740 KiB glibc) | pthreads, `SIGPWR`/`SIGXCPU` STW GC, `libgcc_s` EH, OpenSSL 3 TLS, `gdb` DWARF 4 |
| `aarch64-unknown-linux-gnu` | `test (arm64)` | Shared / Static | `--static` (`-static-pie`, glibc) | 4 KiB separate-code / 64 KiB-congruent segments via `lld`, OpenSSL 3 TLS, `gdb` DWARF 4 |
| `arm64-apple-macosx14.0` | `test (macos-arm64)` | Shared / Static | Unsupported | pthreads, `SIGUSR1`/`SIGXCPU` STW GC, `libSystem` EH, Apple TLS shim, `lldb` DWARF 4 |
| `x86_64-w64-windows-gnu` | `test (windows-x64)` | Shared / Static + `CustomNativeMain` | MinGW toolchain | LLVM-MinGW (`-lssp`, `--dynamicbase`, `--high-entropy-va`, `--nxcompat`), SRW/CV + `SuspendThread` STW, libunwind over SEH `.pdata`, SChannel/CNG TLS |
| `wasm32-wasip1` | `test (wasm32-wasi)` (`wasmtime`) | Unsupported | Static `wasi-libc` | WASI SDK 24 required; single-threaded (no `Thread.Start`, sockets, TLS, OS crypto, or processes), linear stack + `RootSpilling` & `ExceptionLowering`, invariant culture |
| `aarch64-linux-android` | `tests/android.sh` (NDK ELF; no emulator CI) | Shared `.so` (`global-dynamic` TLS) | NDK default | Default API 28 (API 24/30 supported), bionic `libc.so` (`/system/bin/linker64`), 16 KiB `p_align`, multi-threaded GC / `Task.Run` / exceptions, `OperatingSystem.IsAndroid()` |
| `x86_64-linux-android` | `tests/android.sh` (NDK ELF; no emulator CI) | Shared `.so` (`global-dynamic` TLS) | NDK default | Default API 28, bionic `libc.so`, multi-threaded GC / `Task.Run` / exceptions, `OperatingSystem.IsAndroid()` |

See [04-runtime.md](04-runtime.md#platforms) for runtime ABI details per OS, [16-interop-io.md](16-interop-io.md) for I/O and P/Invoke, and [getting-started.md](getting-started.md#compilation-workflows) for cross-compilation flags.

## Distribution & Integration Modes

All releases target pinned **`.NET 11 GA` (`11.0.100+`)** and **C# 14**, dual-licensed under **`MIT OR Apache-2.0`** ([`LICENSE-MIT`](../LICENSE-MIT), [`LICENSE-APACHE`](../LICENSE-APACHE)).

| Mode | Channel / Entry | Notes |
|---|---|---|
| **Release archives** | GitHub Releases (`latest-main`, `0.1.0-alpha.<run>`, `v*` tags) | Bundles `csharpc`, corelib, `runtime/`, `CsharpcUpstream.dll`, `libLLVM` 18, and `tools/{gdb,lldb}/csharpc.py`; requires host `clang`/`lld` |
| **`dotnet tool`** | `nuget.org` (`v*` tags) & GitHub Packages | Global CLI (`dotnet tool install -g csharpc --prerelease`); bundles `libLLVM` 18 and pretty-printers; requires host `clang`/`lld` |
| **Container image** | `ghcr.io/jonathanperis/csharpc:latest-main` | Preinstalled compiler, LLVM, and linker toolchain for headless CI and builds |
| **`Csharpc.Sdk` (MSBuild)** | `UseCsharpc`, `PublishCsharpc`, `UseCsharpcPublishAot` | Pure-IL NuGet package (requires host `libLLVM` 18–20 and `clang`); replaces `IlcCompile`/`LinkNative` under `PublishAot=true` ([08-drop-in.md](08-drop-in.md)) |
| **Zero-ILCompiler fork SDK** | [`tools/dotnet-fork/build-sdk.sh`](../tools/dotnet-fork/README.md) | Patched `.NET 11` SDK importing `Csharpc.NativeAot.targets`; plain `dotnet publish -p:PublishAot=true` with zero `*ilcompiler*`/`*nativeaot*` downloads |

## C# 14 & .NET 11 Feature Support Matrix

Legend: `Supported` (differential-tested against `.NET 11`) · `Partial` (closed-world / OS boundary)

| Area | Status | Support & explicit diagnostic boundaries |
|---|---|---|
| Program entry & builds | Supported | Top-level/`Main`/`async Task Main`, multi-file, `.csproj`, transitive `ProjectReference` (with cycle guard and `DisableTransitiveProjectReferences`), source generators, `#:property`, `Csharpc.Sdk`, reproducible builds (`tests/reproducible.sh`) |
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
| Debug info | Supported | `-g` DWARF 4 for source & portable PDBs: enums, `Span<T>`, `Nullable<T>`, named `ValueTuple`, `decimal`, `List<T>`, closures, statics; bundled GDB/LLDB pretty-printers & Neovim/Zed/CodeLLDB DAP ([13-debugging.md](13-debugging.md)) |
| Collections, Regex & JSON | Supported | Framework IL (`System.Collections*`, `Regex` incl. `[GeneratedRegex]`, `System.Text.Json` source-gen default; reflection JSON opt-in like NativeAOT) |
| File I/O, sockets & `HttpClient` | Supported | Framework `System.IO`, epoll/kqueue/IOCP sockets, HTTP/1.1, system proxies, gzip/deflate/brotli ([16-interop-io.md](16-interop-io.md)) |
| TLS & X.509 (`https://`) | Partial | Framework IL over OpenSSL 3 (Linux), Apple shim (macOS), SChannel/CNG (Windows); WASI throws `PlatformNotSupportedException` ([ADR 0022](adr/0022-tls.md)) |

Corelib surface stays lean (**212 files, ~61.4k lines** in [`src/Csharpc/corelib`](../src/Csharpc/corelib)); **39** framework libraries come from upstream IL ([`docs/il-first/`](il-first/), [ADR 0023](adr/0023-framework-il-first.md)).

## Closed-World Boundaries & Explicit Diagnostics

csharpc matches NativeAOT's closed-world model ([ADR 0006](adr/0006-closed-world-compilation.md)): run-time code generation (`Reflection.Emit`, dynamic `Assembly.LoadFrom`) is out of scope.

| Code / Exception | Meaning |
|---|---|
| `CSLLVM0001` | Construct not yet supported (e.g., `TypedReference`, `arglist`, `jmp`, `ckfinite`, unsupported expression-tree shapes) |
| `CSLLVM0002` | Missing library member across intrinsics, corelib contracts, and framework IL |
| `CSLLVM0006` | Stack-trace frame inside corelib internals omitted |
| `CSLLVM0011` | Invalid `[UnmanagedCallersOnly(EntryPoint)]` declaration (must be static and non-generic) |
| `NotSupportedException` | Unreached reflection targets (`obj.GetType()`), `MakeByRefType`, `Reflection.Emit`, HTTP/3/QUIC, NTLM/Negotiate, cross-process named `Mutex` |
| `PlatformNotSupportedException` | OS-unavailable features: `FileSystemWatcher` (macOS/Windows), `PosixSignalRegistration` (Windows), and threads/sockets/TLS/OS-crypto/processes on WASI (`tests/platform-skips.txt`) |

## Current Trade-offs & Active Engineering Focus

- **Runtime vs NativeAOT ([ADR 0024](adr/0024-runtime-boundary.md)):** Linux thread-pool wake-up latency on connect/accept (`1.32x–1.40x`), `Dns` localhost (`1.10x–1.19x`), and 4–16 conn loopback queries; `ComponentModel` first-touch page faults at 32 MiB GC trigger (`1.16x–1.21x`); AES-CBC 1 MiB decryption (`1.51x–1.92x`); `List.Add` (`+33 %`, `#259`); `TplEventSource`/`Parallel.EventSource` events (`#455`, `#527`).
- **Benchmarks & compile time:** `asyncfanout` (x86-64/arm64), `fileio`/`quicksort`/`shapes`/`spectralnorm` (arm64); compile time on async/generic/culture-heavy apps (`8.9 vs 6.5 s` Compatibility median; `84 vs 27 s` TechEmpower CLI; `119 vs 33 s` `PublishAot`).
- **Size & trimming:** Culture start-up in number-printing programs (`~80 KB`, `#431`); `typeof`-only struct interface slots (`#420`); `EventSource.IsEnabled()` folding (`#429`); Linux TLS/X.509 (`#456`) and framework `System.IO` (`#438`) sizes; trimmed release bundle (`#379`); unused `NonBacktracking` regex pruning (`#214`); `EventSourceSupport` manifest metadata (`#529`).
- **Hosting, stack alloc, intrinsics & layout:** WASI `NativeLib`/`--splitinit` and macOS/iOS host archive (`libxamarin-dotnet-nativeaot.a`) linking (`#528`, `#532`, `#534`); non-escaping small arrays / `try`-region stack alloc (`#458`–`#460`) and sNaN quieting parity (`#551`); AVX2/`Vector256` under `--cpu`/`--features` (`#434`); ref-struct field reordering & wasm32 struct layout measurement (`#603`).

See also: [benchmarks.md](benchmarks.md) | [18-compatibility.md](18-compatibility.md) | [08-drop-in.md](08-drop-in.md) | [17-security.md](17-security.md) | [05-testing.md](05-testing.md).
