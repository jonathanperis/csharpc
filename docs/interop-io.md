# Native Interop, System.IO & Sockets

`[DllImport]` and `[LibraryImport]` compile to native C-ABI stubs via `ModuleCodeGen.PInvoke.cs`, `ModuleCodeGen.ReverseThunks.cs`, and `src/runtime/pinvoke.c`. `System.IO`, `Encoding`, `Cryptography`, and `Sockets` run from CoreLib and framework IL ([ADR 0023](adr/0023-framework-il-first.md)) layered over target-selected C# OS contracts in `corelib/IO/`, `corelib/Net/`, and `src/runtime/iocp.c`.

## P/Invoke

### `[DllImport]`

| Managed Parameter | Native ABI / Marshalling |
|---|---|
| Primitives, pointers, `nint`/`nuint`, enums, function pointers | Passed directly, including `delegate* unmanaged<...>` and `[UnmanagedCallersOnly]` |
| `bool` | 4-byte `BOOL` by default; `I1`/`U1` uses 1 byte, and `VariantBool` uses 2 bytes |
| `char` | 1 byte for ANSI, 2 bytes for Unicode |
| `string` | UTF-8 (`LPStr`/`LPUTF8Str`) or UTF-16 copy, freed on return |
| `StringBuilder` and arrays | Support `[In]`/`[Out]` copy-back. Arrays pass a pointer to element 0; ANSI `char[]`, `string[]`, and sequential structs are copied |
| `Delegate` and `SafeHandle` | Marshalled across the boundary |
| Blittable structs | Matches `clang`: SysV x64 passes `<= 16 B` in INTEGER/SSE regs (else `byval`/`sret`); AAPCS64 uses HFA SIMD, GPR for `<= 16 B`, or ref/`sret` via `x8`; Win64 passes `1`/`2`/`4`/`8 B` in integer regs (else copy + `sret`) |

Return marshalling supports primitives, `bool`, structs, and `string` (freed with `free` or `CoTaskMemFree`). `SetLastError = true` captures `errno` on Unix or `GetLastError()` on Windows.

`Marshal.GetFunctionPointerForDelegate<T>` and `GetDelegateForFunctionPointer<T>` use 32-slot weak thunk pools (`ModuleCodeGen.ReverseThunks.cs`, `corelib/DelegateThunks.cs`) for compile-time-known, blittable, non-generic delegates.

### Binding

- **Direct vs. lazy loading:** References to `libc`, `c`, `libm`, `m`, `libdl`, `libpthread`, `__Internal`, and `csrt` bind weakly; missing entry points throw `EntryPointNotFoundException`. Other shared libraries load lazily via `dlopen` (probing the executable directory and `runtimes/<rid>/native`, then the system search path) or `LoadLibraryExW` on Windows. UCRT and `kernel32` bind strongly.
- **Framework native shims ([ADR 0022](adr/0022-tls.md)):** `libSystem.IO.Compression.Native` (zlib-ng, brotli, zstd) and `libSystem.Native` link statically only when reached. Use `--framework-native-path <dir>` to override their location. On Windows, MSVC `.lib` shims link via `windows-shims/msvc_compat.c` with `-nodefaultlib`. For TLS and crypto, Linux loads OpenSSL via `dlopen` and Windows uses `kernel32`, `ws2_32`, and CNG. `System.IO.Pipes` and `System.Diagnostics.Process` run from framework IL on Linux, macOS, and Windows.
- **Static archives and `DirectPInvoke` (`tests/projects.sh`):** `DirectPInvoke` (`--directpinvoke`, `DirectPInvokeList`, `--directpinvokelist`) emits strong static references and auto-links `runtimes/<rid>/native/lib<name>.a`. It pairs with `NativeLibrary`, `NativeSystemLibrary`, and `LinkerArg`. `NativeLibrary.*`, `Marshal.*`, and `NativeMemory.*` live in `corelib/Interop.cs`.

### `Marshal.SizeOf`, `OffsetOf`, `PtrToStructure`, and `StructureToPtr`

`FunctionCodeGen.MarshalLayout.cs` resolves sequential and explicit struct layouts at compile time, generating block copies or field-by-field conversions. `DestroyStructure` clears converted fields. Dynamic `Type` arguments and marshalled reference fields emit diagnostics, and invalid shapes throw `ArgumentException`.

### `[LibraryImport]` and other source generators

`Frontend/SourceGenerators.cs` executes Roslyn source generators identically to `csc`. Set `CSHARPC_DUMP_GENERATED=<dir>` to inspect generated files, or `CSHARPC_NO_GENERATORS=1` to disable them.

Project builds forward `/analyzer`, `/additionalfile`, `/analyzerconfig`, and `/features` (`Driver/ProjectLoader.cs`). Standalone `csharpc` invocations also run the built-in `[JsonSerializable]`, `[LibraryImport]`, and `[GeneratedRegex]` generators (`Utf8StringMarshaller` and `SpanMarshaller` live in corelib). The standalone NativeAOT `csharpc` binary cannot dynamically load third-party NuGet source generator assemblies and emits `CS8034` when one is present; build through `Csharpc.Sdk` (`dotnet publish -p:PublishCsharpc=true` / `UseCsharpcPublishAot=true`) or compile `csc`'s output IL instead (`dotnet build App.csproj -c Release && csharpc bin/Release/net11.0/App.dll -o app`).

## System.IO

`System.IO` and `System.Text.Encoding` run from CoreLib IL (`upstream-types/System.IO.txt`, `upstream-types/System.Text.Encoding.txt`).

- On Unix (`CSHARPC_TARGET_LINUX`, `CSHARPC_TARGET_MACOS`), calls bind to `corelib/IO/SystemNative.cs` and `Posix.cs`.
- On Windows (`CSHARPC_TARGET_WINDOWS`), calls bind to `kernel32` via `corelib/IO/Win32.cs` and `ConsoleKeysWindows.cs`.
- `SetLastWriteTime` and `SetLastWriteTimeUtc` call `SetFileTime` on Windows and `utimensat` on Unix.
- `System.Security.Cryptography` runs from framework IL over CNG, Apple crypto, or OpenSSL, with a managed fallback on WASI.
- Unix `errno` values map to exact .NET exception types.
- Literal calls to `Console.Out`, `Console.Error`, and `Console.In` lower straight to `csrt_console_*` via `Intrinsics.TryGetConsoleFastPath`.

## System.Net (sockets)

`System.Net.Sockets`, `NameResolution`, `NetworkInformation`, and `Primitives` run from framework IL and back `HttpClient` and `SslStream` ([corelib.md](corelib.md)):

- **Linux and macOS:** Built on edge-triggered `epoll` or `kqueue` over `corelib/Net/SystemNative.Net.cs`. On Linux, `FcntlSetIsNonBlocking` skips redundant `fcntl(F_SETFL)` calls and `TryChangeSocketEventRegistration` zeroes `epoll_event` directly; `io_uring` was evaluated and deferred because `SYS_io_uring_setup` returns `EPERM` under container seccomp while `epoll` matches NativeAOT ([ADR 0030](adr/0030-async-handoff-and-socket-io.md)). Connecting to `localhost` tries `::1` before `127.0.0.1`, swapping descriptors via `SafeSocketHandle.LastConnectFailed` if the first attempt is refused.
- **Windows:** Built on Winsock and `src/runtime/iocp.c` (`WindowsCompletionRoutines.cs`).
- **WASI:** Throws `PlatformNotSupportedException`.

Disposing an owning `NetworkStream` or `TcpClient` calls `shutdown` before `close`; calling `Socket.Dispose` directly closes the descriptor bare.

## Tests and limits

- **Test suites:** `tests/framework-native.sh`, `tests/projects.sh`, `tests/programs/csvreport`, and `benchmarks/programs/fileio.cs`.
- **Not supported yet:** Variadic P/Invoke, non-blittable array elements beyond ANSI `char[]`/`string[]`/sequential structs, and Windows `.lib` `DirectPInvoke`, `StaticOpenSslLinking`, or `StaticICULinking` switches.
