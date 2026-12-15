# 16 — Native interop (P/Invoke), System.IO, and Sockets

**At a Glance:** csharpc lowers `[DllImport]` and `[LibraryImport]` P/Invokes directly to native C-ABI stubs, while `System.IO`, `System.Text.Encoding`, `System.Security.Cryptography`, and `System.Net.Sockets` run from .NET's own CoreLib/framework IL over thin C# OS-contract shims ([ADR 0023](adr/0023-framework-il-first.md)).

| Area | Mechanism | Key Files |
|---|---|---|
| **`[DllImport]` & callbacks** | Managed-to-native marshalling stubs, 32-slot delegate thunk pools | `CodeGen/ModuleCodeGen.PInvoke.cs`, `ReverseThunks.cs`, `src/runtime/pinvoke.c` |
| **Source generators** | SDK `[LibraryImport]`/`[GeneratedRegex]`/`[JsonSerializable]` + project analyzers | `Frontend/SourceGenerators.cs`, `Driver/ProjectLoader.cs` |
| **Native memory & structs** | Compile-time `Marshal.SizeOf`/layout copy, `NativeLibrary`, `NativeMemory` | `CodeGen/FunctionCodeGen.MarshalLayout.cs`, `corelib/Interop.cs` |
| **`System.IO` & `Encoding`** | CoreLib IL over target-triple C# `[DllImport]` OS contracts | `upstream-types/System.IO.txt`, `corelib/IO/{SystemNative,Posix,Win32}.cs` |
| **`System.Net` & `Process`** | Framework IL over epoll/kqueue (Unix) or Winsock + IOCP (Windows) | `corelib/Net/SystemNative.Net.cs`, `src/runtime/iocp.c`, `corelib/IO/SystemNative.Process.cs` |

## P/Invoke

### `[DllImport]`

`ModuleCodeGen.PInvoke.cs` lowers `[DllImport]` methods (and `[LibraryImport]`-generated local `static extern` functions) to C-ABI stubs:

| Managed Parameter | Native ABI / Marshalling |
|---|---|
| Primitives, pointers, `nint`/`nuint`, enums, function pointers | Passed as-is (`delegate* unmanaged<...>` + `[UnmanagedCallersOnly]` supported) |
| `bool` / `char` | `bool`: 4-byte `BOOL` (`[MarshalAs(I1/U1)]` -> 1 B, `VariantBool` -> 2 B); `char`: ANSI 1 B (Unicode 2 B) |
| `string` | NUL-terminated UTF-8 (`LPStr`/`LPUTF8Str`, Unix default) or UTF-16 (`LPWStr`), freed after call |
| Blittable arrays & `ref`/`out`/`in` | Pointer to element 0 (non-moving GC) / pointer to variable; `Delegate` & `SafeHandle` marshalled |
| Blittable structs | Target-ABI matching `clang`: SysV x64 (`<=16 B` split INTEGER/SSE, else `byval`/`sret`); AAPCS64 (HFA in SIMD, `<=16 B` GPR, else ref/`sret` `x8`; Apple arm64 packs stack naturally and extends narrow args); Win64 (`1/2/4/8 B` in int reg, else caller copy by ref / hidden `sret`) |

- **Returns & errors:** Returns primitives, `bool`, structs, and `string` (UTF-8/16 copy freed via `free` / `CoTaskMemFree` on Windows). `SetLastError = true` clears/captures `errno` or Win32 `GetLastError()` (`Marshal.GetLastPInvokeError`/`GetLastSystemError`/`GetLastWin32Error`).
- **Delegate pointers (`ModuleCodeGen.ReverseThunks.cs`, `corelib/DelegateThunks.cs`):** `Marshal.GetFunctionPointerForDelegate<T>` and `GetDelegateForFunctionPointer<T>` support compile-time known blittable non-generic delegate types using a 32-slot weak reverse-thunk pool per type (collects once before throwing `InvalidOperationException` if full; non-blittable signatures reject at compile time, non-generic `Delegate` overloads throw `NotSupportedException`).

### Binding

- **Direct link vs. lazy loading:** `libc`/`c`/`libm`/`m`/`libdl`/`libpthread`, `__Internal`, and `csrt` link directly as weak symbols (missing entry throws `EntryPointNotFoundException` at call time). All other libraries probe lazily via `dlopen` (exe dir including NuGet `runtimes/<rid>/native`, then system search across `name`, `name.so`/`.dylib`, `libname.so`/`.dylib`) or Windows `LoadLibraryExW` (`name.dll`, `name`; corelib's own UCRT/kernel32 imports bind strongly).
- **Framework native shims ([ADR 0022](adr/0022-tls.md)):** `libSystem.IO.Compression.Native` (zlib-ng, brotli, zstd; linked via `windows-shims/msvc_compat.c` + `-nodefaultlib` against NativeAOT's MSVC `.lib` archives on Windows) and `libSystem.Native` (tar/zip/crypto) link statically only when reached by IL (`hello` is untouched). `--framework-native-path <dir>` supplies custom/WASI archives (e.g. WASI SDK builds of `libSystem.IO.Compression.Native.a`). OpenSSL (`libSystem.Security.Cryptography.Native.OpenSsl`) loads via `dlopen` on Linux; Windows uses kernel32/ws2_32/CNG directly. `System.IO.Pipes` and `System.Diagnostics.Process` compile from framework IL across Linux, macOS, and Windows.
- **Static archives & `DirectPInvoke` (`tests/projects.sh`):**

| MSBuild Item | csharpc Option | Meaning |
|---|---|---|
| `DirectPInvoke` | `--directpinvoke <name>` | Force strong static link for library `<name>` or `<lib>!<entry>` (package `runtimes/<rid>/native/lib<name>.a` auto-linked if present) |
| `DirectPInvokeList` | `--directpinvokelist <file>` | Newline-delimited `DirectPInvoke` entries (`#` comments) |
| `NativeLibrary` | `--native-library <file>` | Static archive/object appended after program and runtime |
| `NativeSystemLibrary` / `LinkerArg` | `--native-system-library <name>` / `--linker-arg <arg>` | `-l<name>` / extra linker driver argument |

`NativeLibrary.*`, `Marshal.AllocHGlobal`/`StringToHGlobal*`/`PtrToString*`/`Read*`/`Write*`/`Copy`, and `NativeMemory.*` live in `corelib/Interop.cs`.

### `Marshal.SizeOf` / `OffsetOf` / `PtrToStructure` / `StructureToPtr`

`FunctionCodeGen.MarshalLayout.cs` computes sequential/explicit unmanaged layouts at compile time (when type is static or `typeof(X)`) and emits block copies or field-by-field conversions (`DestroyStructure` clears converted fields like `bool`). Runtime-only `Type` arguments and marshalled reference fields report compile-time diagnostics; invalid types (enums, strings, arrays, auto-layout, generics) throw `.NET`'s `ArgumentException`.

### `[LibraryImport]` and other source generators

`Frontend/SourceGenerators.cs` runs Roslyn generators identically to `csc` (generator failures are errors under csharpc so output never silently diverges; `CSHARPC_DUMP_GENERATED=<dir>` dumps generated code, `CSHARPC_NO_GENERATORS=1` disables):

- **Projects (`Driver/ProjectLoader.cs`):** Runs design-time `Compile` evaluation (`SkipCompilerExecution=true`, `ProvideCommandLineArgs=true`) and forwards `/analyzer`, `/additionalfile` (`.razor`/`.cshtml`), `/analyzerconfig`, and `/features` (`InterceptorsNamespaces`) per project (`RoslynFrontend.BuildProjects`), deduplicating shared post-init trees.
- **Single-file builds & AOT host:** Targeting-pack generators (`[JsonSerializable]`, `[LibraryImport]`, `[GeneratedRegex]`) are linked directly into `csharpc` so native `csharpc` builds run them too; third-party project analyzers load dynamically (diagnostic in native `csharpc`). Generated marshallers (`Utf8StringMarshaller`, `SpanMarshaller`, `ArrayMarshaller`, etc.) live in corelib.

## System.IO

`System.IO` and `System.Text.Encoding` run from CoreLib IL (`upstream-types/System.IO.txt`, `System.Text.Encoding.txt`). On Unix, file/directory/permission calls bind to csharpc's C# `libSystem.Native` contract (`corelib/IO/SystemNative.cs`, `Posix.cs`), selecting `O_CREAT`, `ENOTEMPTY`, `struct stat`/`dirent`, and `statx` vs. `stat` at compile time from `CSHARPC_TARGET_LINUX` / `CSHARPC_TARGET_MACOS` (target triple, never host). On Windows (`CSHARPC_TARGET_WINDOWS`), CoreLib IL calls `kernel32` directly (`corelib/IO/Win32.cs` adds `Environment`, `ConsoleKeysWindows.cs`, and Win32 time zones). `File.SetLastWriteTime[Utc]` uses `SetFileTime` on Windows and `utimensat` (`UTIME_OMIT`) on Unix; `FileShare`, byte-range locks, permissions, and `System.Security.Cryptography` (CNG/Apple crypto/OpenSSL; managed fallbacks on WASI) come from framework/CoreLib IL.

- **Surface:** `File`/`FileInfo`, `Directory`/`DirectoryInfo`, `Path` (per-OS rules), `Stream`/`FileStream` (4 KiB buffer; thread-pool async on Unix)/`MemoryStream`/`BinaryReader`/`Writer`, `StreamReader`/`Writer`, `Encoding.*`, `Environment.*`, `Console.Out`/`Error`/`In`.
- **Errors & Console fast path:** Unix `errno` maps to exact .NET exceptions (`ENOENT` -> `FileNotFoundException`/`DirectoryNotFoundException`, `EACCES`/`EPERM`/`EISDIR` -> `UnauthorizedAccessException`, `EEXIST` -> `IOException`). Literal `Console.Out.WriteLine` / `Console.Error.Write` / `Console.In.ReadLine` lower straight to `csrt_console_*` (`Intrinsics.TryGetConsoleFastPath`).

## System.Net (sockets)

`System.Net.Sockets`, `NameResolution`, `NetworkInformation`, and `Primitives` run from framework IL on all socket-capable targets ([il-first/System.Net.Sockets.md](il-first/System.Net.Sockets.md); built on by `HttpClient` and `SslStream`):

- **Linux & macOS:** `SocketAsyncEngine` over `corelib/Net/SystemNative.Net.cs` (epoll/kqueue); macOS `NetworkInterface`/`NetworkChange` stay in corelib. `Connect`/`ConnectAsync(host, port)` tries resolved addresses in order (`::1` before `127.0.0.1` for `localhost`), swapping in a fresh descriptor on refused Unix connects (`SafeSocketHandle.LastConnectFailed`) before trying the next address.
- **Windows & WASI:** Windows framework IL calls Winsock/`iphlpapi`/`dnsapi` with overlapped I/O routed through `src/runtime/iocp.c` (`corelib/Net/WindowsCompletionRoutines.cs` for `GetAddrInfoExW`/`DnsQueryEx`/`NotifyStableUnicastIpAddressTable`). WASI preview 1 throws `PlatformNotSupportedException`.
- **Graceful shutdown:** Disposing an owning `NetworkStream` or `TcpClient` sends a bidirectional `shutdown` before `close` so unread receive buffers (e.g. TLS 1.3 session tickets) do not trigger `RST` and drop peer `close_notify` (`Socket.Dispose` stays a bare close).

## Tests and limits

- **Tests:** `tests/samples/160_pinvoke_dllimport`–`165_environment`, `195_ip_addresses`, `196_sockets_loopback`, `1207_socket_close_unread_data`, `tests/programs/csvreport`, `tests/framework-native.sh`, and `benchmarks/programs/fileio.cs`.
- **Limits:** No `[In, Out]` non-blittable array copy-back, `StringBuilder` P/Invoke parameters, variadic P/Invoke, or Windows MSVC `.lib` `DirectPInvoke` / `StaticOpenSslLinking` / `StaticICULinking` switches yet.
