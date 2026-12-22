# Native Interop, System.IO & Sockets

**At a Glance:** `[DllImport]`/`[LibraryImport]` lower to native C-ABI stubs (`ModuleCodeGen.PInvoke.cs`, `ReverseThunks.cs`, `src/runtime/pinvoke.c`); `System.IO`, `Encoding`, `Cryptography`, and `Sockets` run from CoreLib/framework IL ([ADR 0023](adr/0023-framework-il-first.md)) over target-selected C# OS contracts (`corelib/IO/`, `Net/`, `src/runtime/iocp.c`).

## P/Invoke

### `[DllImport]`

| Managed Parameter | Native ABI / Marshalling |
|---|---|
| Primitives, ptrs, `nint`/`nuint`, enums, fn ptrs | Direct (`delegate* unmanaged<...>` + `[UnmanagedCallersOnly]`) |
| `bool` / `char` | `bool`: 4-B `BOOL` (`I1`/`U1` 1 B, `VariantBool` 2 B); `char`: ANSI 1 B / Unicode 2 B |
| `string`, `StringBuilder`, arrays, `ref`/`out`, `Delegate`/`SafeHandle` | UTF-8 (`LPStr`/`LPUTF8Str`) or UTF-16 copy freed on return; `StringBuilder` + arrays support `[In]`/`[Out]` copy-back (arrays pass elem 0 ptr, ANSI `char[]`/`string[]`/sequential structs copied); `Delegate`/`SafeHandle` marshalled |
| Blittable structs | Matches `clang`: SysV x64 (`<=16 B` INTEGER/SSE, else `byval`/`sret`); AAPCS64 (HFA SIMD, `<=16 B` GPR, else ref/`sret` `x8`); Win64 (`1/2/4/8 B` int reg, else copy + `sret`) |

Returns primitives, `bool`, structs, and `string` (`free`/`CoTaskMemFree`); `SetLastError` captures `errno`/`GetLastError()`. `Marshal.GetFunctionPointerForDelegate<T>` / `GetDelegateForFunctionPointer<T>` use 32-slot weak thunk pools (`ModuleCodeGen.ReverseThunks.cs`, `corelib/DelegateThunks.cs`) for compile-time blittable non-generic delegates.

### Binding

- **Direct vs. lazy load:** `libc`/`c`/`libm`/`m`/`libdl`/`libpthread`, `__Internal`, and `csrt` bind weak (missing entries throw `EntryPointNotFoundException`). Other libs probe via `dlopen` (exe dir + `runtimes/<rid>/native`, then system search) or `LoadLibraryExW` (UCRT/kernel32 bind strongly).
- **Framework native shims ([ADR 0022](adr/0022-tls.md)):** `libSystem.IO.Compression.Native` (zlib-ng/brotli/zstd; Windows links MSVC `.lib` via `windows-shims/msvc_compat.c` + `-nodefaultlib`) and `libSystem.Native` link statically only when reached (`--framework-native-path <dir>` overrides). Linux loads OpenSSL via `dlopen`; Windows uses kernel32/ws2_32/CNG. `System.IO.Pipes` and `System.Diagnostics.Process` run from framework IL on Linux, macOS, and Windows.
- **Static archives & `DirectPInvoke` (`tests/projects.sh`):** `DirectPInvoke` (`--directpinvoke`, `DirectPInvokeList`/`--directpinvokelist`) creates strong static refs (auto-linking `runtimes/<rid>/native/lib<name>.a`), paired with `NativeLibrary`, `NativeSystemLibrary`, and `LinkerArg`. `NativeLibrary.*`, `Marshal.*`, and `NativeMemory.*` live in `corelib/Interop.cs`.

### `Marshal.SizeOf` / `OffsetOf` / `PtrToStructure` / `StructureToPtr`

`FunctionCodeGen.MarshalLayout.cs` resolves sequential/explicit layouts at compile time into block copies or field conversions (`DestroyStructure` clears converted fields); dynamic `Type` values or marshalled ref fields emit diagnostics, and invalid shapes throw `ArgumentException`.

### `[LibraryImport]` and other source generators

`Frontend/SourceGenerators.cs` runs Roslyn generators identically to `csc` (`CSHARPC_DUMP_GENERATED=<dir>`, `CSHARPC_NO_GENERATORS=1`): project builds forward `/analyzer`, `/additionalfile`, `/analyzerconfig`, and `/features` (`Driver/ProjectLoader.cs`); built-in `[JsonSerializable]`, `[LibraryImport]`, and `[GeneratedRegex]` run in standalone `csharpc` too (`Utf8StringMarshaller`/`SpanMarshaller` in corelib).

## System.IO

`System.IO` and `System.Text.Encoding` run from CoreLib IL (`upstream-types/System.IO.txt`, `System.Text.Encoding.txt`). Unix binds to `corelib/IO/SystemNative.cs` / `Posix.cs` (`CSHARPC_TARGET_LINUX` / `CSHARPC_TARGET_MACOS`); Windows (`CSHARPC_TARGET_WINDOWS`) calls `kernel32` (`corelib/IO/Win32.cs`, `ConsoleKeysWindows.cs`). `SetLastWriteTime[Utc]` uses `SetFileTime`/`utimensat`. `System.Security.Cryptography` runs from framework IL (CNG/Apple/OpenSSL; managed fallback on WASI). Unix `errno` maps to exact `.NET` exceptions; literal `Console.Out`/`Error`/`In` calls lower straight to `csrt_console_*` (`Intrinsics.TryGetConsoleFastPath`).

## System.Net (sockets)

`System.Net.Sockets`, `NameResolution`, `NetworkInformation`, and `Primitives` run from framework IL (used by `HttpClient`/`SslStream`; see [12-corelib.md](12-corelib.md)): epoll/kqueue over `corelib/Net/SystemNative.Net.cs` on Linux/macOS (`localhost` tries `::1` before `127.0.0.1`, swapping descriptors via `SafeSocketHandle.LastConnectFailed` on refusal), Winsock + `src/runtime/iocp.c` (`WindowsCompletionRoutines.cs`) on Windows, and `PlatformNotSupportedException` on WASI. Disposing an owning `NetworkStream`/`TcpClient` calls `shutdown` before `close` (`Socket.Dispose` closes bare).

## Tests and limits

- **Tests:** `tests/framework-native.sh`, `tests/projects.sh`, `tests/programs/csvreport`, `benchmarks/programs/fileio.cs`.
- **Limits:** No variadic P/Invoke, non-blittable array elements beyond ANSI `char[]`/`string[]`/sequential structs, or Windows `.lib` `DirectPInvoke` / `StaticOpenSslLinking` / `StaticICULinking` switches.
