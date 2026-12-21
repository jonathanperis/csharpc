# Native Interop, System.IO & Sockets

**At a Glance:** `[DllImport]` and `[LibraryImport]` lower to native C-ABI stubs (`ModuleCodeGen.PInvoke.cs`, `ReverseThunks.cs`, `src/runtime/pinvoke.c`), while `System.IO`, `System.Text.Encoding`, `System.Security.Cryptography`, and `System.Net.Sockets` run from .NET CoreLib/framework IL ([ADR 0023](adr/0023-framework-il-first.md)) over target-selected C# OS contracts (`corelib/IO/`, `Net/`, `src/runtime/iocp.c`).

## P/Invoke

### `[DllImport]`

| Managed Parameter | Native ABI / Marshalling |
|---|---|
| Primitives, pointers, `nint`/`nuint`, enums, fn ptrs | Passed as-is (`delegate* unmanaged<...>` + `[UnmanagedCallersOnly]` supported) |
| `bool` / `char` | `bool`: 4-B `BOOL` (`I1`/`U1` -> 1 B, `VariantBool` -> 2 B); `char`: ANSI 1 B (Unicode 2 B) |
| `string`, `StringBuilder`, arrays, `ref`/`out`, `Delegate`/`SafeHandle` | UTF-8 (`LPStr`/`LPUTF8Str`) or UTF-16 copy freed on return; `StringBuilder` marshals ANSI/Unicode buffers with `[In]`/`[Out]` copy-back; arrays -> element 0 ptr (non-moving GC) with `[In]`/`[Out]` copy-back for ANSI `char[]`/`string[]`/sequential structs; `Delegate`/`SafeHandle` marshalled |
| Blittable structs | Matches `clang`: SysV x64 (`<=16 B` INTEGER/SSE, else `byval`/`sret`); AAPCS64 (HFA SIMD, `<=16 B` GPR, else ref/`sret` `x8`; Apple arm64 natural stack + narrow arg extend); Win64 (`1/2/4/8 B` int reg, else caller copy + hidden `sret`) |

Returns primitives, `bool`, structs, and `string` (freed with `free` / `CoTaskMemFree`); `SetLastError` captures `errno` / `GetLastError()`. `Marshal.GetFunctionPointerForDelegate<T>` / `GetDelegateForFunctionPointer<T>` support compile-time blittable non-generic delegates via 32-slot weak thunk pools (`ModuleCodeGen.ReverseThunks.cs`, `corelib/DelegateThunks.cs`).

### Binding

- **Direct link vs. lazy load:** `libc`/`c`/`libm`/`m`/`libdl`/`libpthread`, `__Internal`, and `csrt` link as weak symbols (missing entries throw `EntryPointNotFoundException` at call time). Other libraries probe lazily via `dlopen` (exe dir incl. `runtimes/<rid>/native`, then system search over `name`, `name.so`/`.dylib`, `libname.so`/`.dylib`) or `LoadLibraryExW` (`name.dll`, `name`; corelib UCRT/kernel32 imports bind strongly).
- **Framework native shims ([ADR 0022](adr/0022-tls.md)):** `libSystem.IO.Compression.Native` (zlib-ng/brotli/zstd; Windows links NativeAOT MSVC `.lib` archives via `windows-shims/msvc_compat.c` + `-nodefaultlib`) and `libSystem.Native` (tar/zip/crypto) link statically only when reached by IL (`--framework-native-path <dir>` supplies custom/WASI archives). OpenSSL loads via `dlopen` on Linux; Windows uses kernel32/ws2_32/CNG directly. `System.IO.Pipes` and `System.Diagnostics.Process` compile from framework IL across Linux, macOS, and Windows.
- **Static archives & `DirectPInvoke` (`tests/projects.sh`):** `DirectPInvoke` (`--directpinvoke <name|lib!entry>`, plus `DirectPInvokeList` / `--directpinvokelist`) turns `[DllImport]` into strong static references (auto-linking package `runtimes/<rid>/native/lib<name>.a`), paired with `NativeLibrary` (`--native-library <file>`), `NativeSystemLibrary` (`--native-system-library <name>`), and `LinkerArg` (`--linker-arg <arg>`). `NativeLibrary.*`, `Marshal.*` global/copy helpers, and `NativeMemory.*` live in `corelib/Interop.cs`.

### `Marshal.SizeOf` / `OffsetOf` / `PtrToStructure` / `StructureToPtr`

`FunctionCodeGen.MarshalLayout.cs` resolves sequential/explicit layouts at compile time (`typeof(X)` or static type) into block copies or field conversions (`DestroyStructure` clears converted fields); runtime-only `Type` values and marshalled reference fields report diagnostics, and invalid shapes throw `.NET`'s `ArgumentException`.

### `[LibraryImport]` and other source generators

`Frontend/SourceGenerators.cs` runs Roslyn generators identically to `csc` (failures are errors; `CSHARPC_DUMP_GENERATED=<dir>`, `CSHARPC_NO_GENERATORS=1`): project builds forward `/analyzer`, `/additionalfile`, `/analyzerconfig`, and `/features` (`InterceptorsNamespaces`) per project (`Driver/ProjectLoader.cs`); targeting-pack generators (`[JsonSerializable]`, `[LibraryImport]`, `[GeneratedRegex]`) are linked into `csharpc` so native `csharpc` runs them too (`Utf8StringMarshaller`/`SpanMarshaller` live in corelib).

## System.IO

`System.IO` and `System.Text.Encoding` run from CoreLib IL (`upstream-types/System.IO.txt`, `System.Text.Encoding.txt`). Unix file/dir/permission calls bind to `corelib/IO/SystemNative.cs` / `Posix.cs` (selecting `O_CREAT`, `ENOTEMPTY`, `stat`/`dirent`, `statx` at compile time from `CSHARPC_TARGET_LINUX` / `CSHARPC_TARGET_MACOS`); Windows (`CSHARPC_TARGET_WINDOWS`) calls `kernel32` directly (`corelib/IO/Win32.cs`, `ConsoleKeysWindows.cs`). `SetLastWriteTime[Utc]` uses `SetFileTime` / `utimensat`; `System.Security.Cryptography` compiles from framework IL (CNG/Apple/OpenSSL; managed fallback on WASI). Unix `errno` maps to exact `.NET` exceptions (`ENOENT`/`EACCES`/`EEXIST`); literal `Console.Out.WriteLine` / `Console.Error.Write` / `Console.In.ReadLine` lower directly to `csrt_console_*` (`Intrinsics.TryGetConsoleFastPath`).

## System.Net (sockets)

`System.Net.Sockets`, `NameResolution`, `NetworkInformation`, and `Primitives` run from framework IL ([il-first/System.Net.Sockets.md](il-first/System.Net.Sockets.md); used by `HttpClient`/`SslStream`): epoll/kqueue over `corelib/Net/SystemNative.Net.cs` on Linux/macOS (`Connect` tries `::1` before `127.0.0.1` for `localhost` and swaps descriptors via `SafeSocketHandle.LastConnectFailed` on refused Unix connects), Winsock + `src/runtime/iocp.c` (`WindowsCompletionRoutines.cs`) on Windows, and `PlatformNotSupportedException` on WASI. Disposing an owning `NetworkStream` or `TcpClient` calls `shutdown` before `close` so unread TLS data avoids `RST` (`Socket.Dispose` stays a bare close).

## Tests and limits

- **Tests:** `tests/samples/160`–`165`, `195`–`196`, `1207`, `tests/programs/csvreport`, `tests/framework-native.sh`, `benchmarks/programs/fileio.cs`.
- **Limits:** No variadic P/Invoke, non-blittable array elements beyond ANSI `char[]`/`string[]`/sequential structs, or Windows `.lib` `DirectPInvoke` / `StaticOpenSslLinking` / `StaticICULinking` switches yet.
