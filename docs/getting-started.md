# Quick Start & CLI

Compile C# directly to native executables or WebAssembly with `csharpc`, or build `.csproj` projects through MSBuild.

**At a Glance:** Standalone/drop-in C#-to-LLVM compiler ([`CompilerOptions.cs`](../src/Csharpc/Driver/CompilerOptions.cs), [`Compiler.cs`](../src/Csharpc/Driver/Compiler.cs), [`ProjectLoader.cs`](../src/Csharpc/Driver/ProjectLoader.cs), [`Hardening.cs`](../src/Csharpc/Driver/Hardening.cs)) — run `csharpc hello.cs -o hello && ./hello`.

## 30-Second Install

Release archives bundle `csharpc`, `corelib/`, `runtime/`, `CsharpcUpstream.dll`, `ref/net11.0/`, `shared/Microsoft.NETCore.App/`, and `libLLVM` 18. Host `clang` (and `lld` when available) compiles `csrt` and links.

```bash
# Linux (x86-64 / ARM64)
sudo apt install clang-18 lld-18
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
csharpc hello.cs -o hello && ./hello

# macOS (ARM64; requires Xcode Command Line Tools)
brew install llvm@18 && export PATH="$(brew --prefix llvm@18)/bin:$PATH"
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash

# WebAssembly (WASI SDK 24 + wasmtime)
export WASI_SDK_PATH=/opt/wasi-sdk
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm

# dotnet tool (nuget.org or GitHub Packages; still requires host clang/lld) & container
dotnet tool install -g csharpc --prerelease
dotnet tool install -g csharpc --prerelease --add-source https://nuget.pkg.github.com/jonathanperis/index.json
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app

# From source (.NET 11 SDK + LLVM 18 + clang)
git clone https://github.com/jonathanperis/csharpc && cd csharpc && dotnet build src/Csharpc -c Release
alias csharpc="dotnet $PWD/src/Csharpc/bin/Release/net11.0/csharpc.dll"
tools/publish-native.sh   # optional NativeAOT compiler -> artifacts/csharpc-native/csharpc
```

```powershell
# Windows x64 (PowerShell): extracts to %LOCALAPPDATA%\csharpc; put LLVM-MinGW bin\ (clang + lld) on PATH
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
csharpc hello.cs -o hello.exe && .\hello.exe
```

## Compilation Workflows

| Workflow | Command | Notes |
|---|---|---|
| **1. `.cs` source files** | `csharpc hello.cs -o hello && ./hello` | Add `-r Lib.dll` for IL libraries; uses file-based AOT defaults |
| **2. `.csproj` / MSBuild** | `csharpc App.csproj -c Release -o app` | Or `dotnet build -p:UseCsharpc=true` / `dotnet publish -p:PublishCsharpc=true` ([08-drop-in.md](08-drop-in.md)) |
| **3. IL assembly (`.dll`)** | `dotnet build App.csproj -c Release && csharpc bin/Release/net11.0/App.dll -o app` | Lowers `Main` and dependencies from IL; tested via `tests/run.sh --via-il` |
| **4. WebAssembly (`wasm32-wasip1`)** | `csharpc --target wasm32-wasip1 app.cs -o app.wasm && wasmtime run --dir=. app.wasm` | Needs `WASI_SDK_PATH`; single-threaded (no sockets/dylibs) |
| **5. Android (`aarch64-linux-android`)** | `csharpc --target aarch64-linux-android app.cs -o app` | Auto-detects NDK (`ANDROID_NDK_HOME` / `ANDROID_HOME/ndk`) or `CSHARPC_CC`; defaults to API 28 (explicit e.g. `android24`/`android30` supported); supports `--nativelib` `.so` |
| **6. Drop-in `PublishAot=true`** | `dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:UseCsharpcPublishAot=true` | Replaces ILCompiler with `csharpc`; plain `dotnet publish -p:PublishAot=true` on the zero-ILCompiler fork SDK ([08-drop-in.md](08-drop-in.md)) |

## Compiler Flags

Parsed in [`src/Csharpc/Driver/CompilerOptions.cs`](../src/Csharpc/Driver/CompilerOptions.cs).

### General, Output & Project

| Flag | Default / Values | Description |
|---|---|---|
| `-o`, `--output <path>` | `<name>` or `bin/csharpc/<AssemblyName>` | Output file, or dir (trailing `/` or existing dir) |
| `-c`, `--configuration <c>` | `Debug` (`Debug` \| `Release`) | `#if` symbols (`DEBUG`/`RELEASE`) & MSBuild properties only |
| `-p:<Name>=<Value>` | — | MSBuild global property (also `/p:...`) |
| `--emit <kind>` | `exe` (`exe`\|`link`, `obj`, `asm`, `llvm-ir`\|`ll`, `llvm-bc`\|`bc`) | Output artifact format |
| `--strip`, `--no-strip` | strip unless `-g` | Strip or keep symbol table |
| `--static` | off | Static executable (`-static-pie`; unsupported on macOS) |
| `-g`, `--debug` / `-g0` | `-g0` | Emit (`-g`) or omit (`-g0`) DWARF debug info |
| `-D <symbol>` | — | Define preprocessor symbol |
| `--no-implicit-usings` | on | Disable SDK implicit global usings |
| `-j`, `--jobs <n>` | `$CSHARPC_THREADS` or CPU count | Worker threads per compile (also `-j<n>`) |
| `-W` | off | Show Roslyn compiler warnings |
| `-v`, `--verbose` | off | Print pipeline phases, partitions, and timings |
| `--version` / `-h`, `--help` | — | Print version / CLI usage |

### Targets, References & Hosting

| Flag | Default / Values | Description |
|---|---|---|
| `--target <triple>` | host triple | Target triple (`x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`, `aarch64-linux-android`, `x86_64-linux-android`, `arm64-apple-macosx14.0`, `x86_64-w64-windows-gnu`, `wasm32-wasip1`) |
| `--sysroot <dir>` | `$CSHARPC_SYSROOT` | Target sysroot directory forwarded to `clang` for runtime compilation and linking |
| `--cpu <name>` | host best `x86-64-vN` / AArch64 CPU | Target CPU (`native`, `x86-64-v3`, `znver4`, ...) |
| `--features <list>` | — | Extra LLVM target features (`+avx512f`) |
| `--cc <path>` | `$CSHARPC_CC` or `clang` | C compiler and linker driver |
| `-r`, `--reference <dll>` | — | Reference IL assembly (also `-r:<dll>`, `/r:<dll>`) |
| `--framework <name>` | — | Reference extra shared framework (`Microsoft.AspNetCore.App`) |
| `--framework-il <names>` | auto-detected gaps | Comma-separated framework IL assemblies, or `none` |
| `--il-first <names>` | `$CSHARPC_IL_FIRST` | Drop corelib shadows for named framework assemblies |
| `--corelib <il\|source>` | `il` (or `$CSHARPC_CORELIB`) | Lower corelib from cached IL or compile `src/Csharpc/corelib/` |
| `--directpinvoke <name>` | — | Link `[DllImport]` directly (`name` or `name!entry`; also `:...`) |
| `--directpinvokelist <file>` | — | File with one `--directpinvoke` entry per line (also `:...`) |
| `--native-library <file>` | — | Add static archive, object, or library to link |
| `--native-system-library <name>` | — | Link system library by name (`-l<name>`) |
| `--linker-arg <arg>` | — | Forward extra argument to linker driver |
| `--framework-native-path <dir>` | NativeAOT pack | `.NET` native shim directory (`libSystem.IO.Compression.Native.a`, ...) |
| `--nativelib` | executable | Build native shared lib (or static archive for `.a`/`.lib`) |
| `--splitinit` | off | Host provides `main()`; entry is `__managed__Main` |
| `--exportsfile <file>` | — | Write/link linker exports list (`--exportsfile:<file>`) |
| `--export-unmanaged-entrypoints` | on for shared `--nativelib` | Include `[UnmanagedCallersOnly]` exports in exports file |
| `--generateunmanagedentrypoints <asm>[,HIDDEN]` | — | Export `[UnmanagedCallersOnly(EntryPoint)]` methods from `<asm>` (also `:...`) |

### Diagnostics & Introspection

| Flag | Description |
|---|---|
| `--stack-traces` | Record stack traces unconditionally |
| `--allow-unsupported` | Porting aid: stub unsupported methods to throw `NotSupportedException` ([13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)) |
| `--dump-cfg` / `--dump-il` | Print Roslyn CFGs or decoded IL blocks |
| `--il-survey[=<names>]` | Lower all non-generic methods of referenced (or named) IL assemblies |
| `--il-survey-shard <i>/<n>` | Survey shard `i` of `n` (`0 <= i < n`) by type-name hash |
| `--intrinsics` | List library members implemented by the compiler/runtime |

## Build Modes & Optimizations

| Flag | Env Override | Default | Effect |
|---|---|---|---|
| `-O0`, `-O1`, `-O2`, `-O3` | — | `-O2` | LLVM opt level (`-O1`+ enables runtime LTO & stack allocation) |
| `-Os`, `-Oz` | — | off | Size optimization (`-O2` speed + size level 1 or 2) |
| `--no-stack-allocation` | `CSHARPC_NO_STACK_ALLOCATION=1` | on at `-O1`+ | Disable escape-analysis stack promotion |
| `--no-runtime-lto` | `CSHARPC_NO_RUNTIME_LTO=1` | on at `-O1`+ | Link `csrt` objects instead of bitcode LTO |
| `--gc-nursery` | `CSHARPC_GC_NURSERY=1` | off | Enable 512 B card-marking generational nursery |
| `--gc-concurrent` | `CSHARPC_GC_CONCURRENT=1` | off | Experimental concurrent GC marking (not with nursery/wasm32) |
| `--shared-generics` / `--no-shared-generics` | `CSHARPC_SHARED_GENERICS=0` | shared on | Share canonical ref generics (`__Canon`), or monomorphize all |
| `--hardening <level>` | — | `default` | `none`\|`off`, `default`\|`on`, `max` (+ CET/BTI+PAC, SLH; `--hardening=...`) |
| `--sanitize <list>` | `CSHARPC_SANITIZE` | off | Build `csrt` with sanitizers, e.g. `address,undefined` (`--sanitize=...`) |

## Diagnostic Environment Variables

### Compiler (`csharpc`)

| Variable | Effect |
|---|---|
| `CSHARPC_TRACE=1` | Print lowered symbols and internal error stack traces |
| `CSHARPC_WHY_LOWERED=<substr>` / `CSHARPC_WHY=1` | Print binary retention chain / IL failure reachability chain |
| `CSHARPC_THREADS=<n>` / `CSHARPC_MEMORY_MB=<mb>` | Cap worker threads (`-j` overrides) / worker memory budget (MiB) |
| `CSHARPC_OPT_TIERED=0` / `CSHARPC_OPT_UNITS=<n>` | Disable Hot/Cold opt tiers / force opt partitions (`1` = serial) |
| `CSHARPC_CODEGEN_UNITS=<n>` | Override parallel codegen partition count |
| `CSHARPC_GENERIC_REPORT=<file>` | Write shared-generics canonicalization report |
| `CSHARPC_DYNAMIC_TRACE=1\|2` | Trace compile-time `dynamic` binding (`2` logs dispatch cases) |
| `CSHARPC_TRACE_REFLECTION=1` | Trace `[DynamicallyAccessedMembers]` reflection rooting |
| `CSHARPC_DUMP_GENERATED=<dir>` | Dump Roslyn source-generator outputs |
| `CSHARPC_KEEP_OBJ=<path>` / `CSHARPC_KEEP_VALUE_NAMES=1` | Save intermediate `.o` files / retain LLVM local value names |
| `CSHARPC_LIBLLVM` / `CSHARPC_CC` / `CSHARPC_LD=lld` | Override `libLLVM` path, C linker driver, or force `lld` |
| `CSHARPC_RUNTIME_CFLAGS` | Extra clang C flags for `csrt` (e.g. `-DCSRT_ALLOC_PROFILE`) |

### Runtime (`csrt`)

| Variable | Effect |
|---|---|
| `CSRT_GC_STATS=1` / `CSRT_GC_STRESS=<N>` | Print GC counts, pauses, and peak heap on exit / collect every `N` allocations |
| `CSRT_GC_TRIGGER_MB=<MB>` / `CSRT_GC=0` | Set min GC heap trigger (default `32` MiB) / disable GC |
| `CSRT_GC_NURSERY=0` / `CSRT_GC_NURSERY_MB=<MB>` | Disable nursery or pin nursery size (with `--gc-nursery`) |
| `CSRT_GC_CONCURRENT=0` / `CSRT_GC_CONCURRENT_MIN_MB=<MB>` | Disable concurrent marking or set min heap threshold (default `8` MiB) |
| `CSRT_TRACE_THROWS=1` / `CSRT_TRAP_ON_THROW=1` | Log every thrown exception + return addresses / trap on throw in wasm32 |

See also: [capabilities.md](capabilities.md) | [benchmarks.md](benchmarks.md) | [08-drop-in.md](08-drop-in.md) | [13-debugging.md](13-debugging.md) | [17-security.md](17-security.md) | [reproducible builds](05-testing.md#reproducible-builds).
