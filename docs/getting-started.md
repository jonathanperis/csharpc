# Quick Start & CLI

Compile C# directly to native executables or WebAssembly with `csharpc`, or integrate with existing `.csproj` builds through MSBuild.

**At a Glance**

| | |
|---|---|
| **What it gives you** | Standalone C#-to-LLVM compiler (`csharpc`), drop-in `.csproj` / `Csharpc.Sdk` MSBuild integration, IL assembly lowering, and `wasm32-wasip1` cross-compilation |
| **Key files in `src/`** | [`Driver/CompilerOptions.cs`](../src/Csharpc/Driver/CompilerOptions.cs), [`Driver/Compiler.cs`](../src/Csharpc/Driver/Compiler.cs), [`Driver/ProjectLoader.cs`](../src/Csharpc/Driver/ProjectLoader.cs), [`Driver/Hardening.cs`](../src/Csharpc/Driver/Hardening.cs) |
| **Primary command** | `csharpc hello.cs -o hello && ./hello` |

## 30-Second Install

Prebuilt release archives bundle `csharpc`, `corelib/`, `runtime/`, `CsharpcUpstream.dll`, `ref/net11.0/`, `shared/Microsoft.NETCore.App/`, and `libLLVM` 18 (no .NET SDK required). You still need host `clang` (and `lld` when available) to compile `csrt` and link.

### Linux (x86-64 / ARM64)

```bash
sudo apt install clang-18 lld-18
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
csharpc hello.cs -o hello && ./hello
```

### macOS (Apple Silicon / ARM64)

Requires Xcode Command Line Tools for the Apple SDK and linker.

```bash
brew install llvm@18 && export PATH="$(brew --prefix llvm@18)/bin:$PATH"
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
csharpc hello.cs -o hello && ./hello
```

### Windows (x64 PowerShell)

Extracts to `%LOCALAPPDATA%\csharpc`, verifies `SHA256SUMS`, and updates user `PATH`. Put [LLVM-MinGW](https://github.com/mstorsjo/llvm-mingw) `bin\` (`clang` + `lld`) on `PATH`; `libLLVM-18.dll` is bundled.

```powershell
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
csharpc hello.cs -o hello.exe && .\hello.exe
```

### WebAssembly (`wasm32-wasip1`)

Requires [WASI SDK 24](https://github.com/WebAssembly/wasi-sdk) (LLVM 18) and `wasmtime`.

```bash
export WASI_SDK_PATH=/opt/wasi-sdk
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
```

### `dotnet tool` and Container

```bash
# nuget.org (tagged v* releases; RID-specific NativeAOT tool, still requires host clang/lld)
dotnet tool install -g csharpc --prerelease

# GitHub Packages (every green main build)
dotnet tool install -g csharpc --prerelease --add-source https://nuget.pkg.github.com/jonathanperis/index.json

# Container image (linux/amd64; clang and libLLVM included)
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app
```

### Build from Source

Requires the .NET 11 SDK, LLVM 18 (`libLLVM-18`), and `clang`.

```bash
git clone https://github.com/jonathanperis/csharpc && cd csharpc
dotnet build src/Csharpc -c Release
alias csharpc="dotnet $PWD/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# Optional: build csharpc itself as a NativeAOT executable for ~5x faster start-up
tools/publish-native.sh   # outputs artifacts/csharpc-native/csharpc
```

## Compile in 4 Modes

| Mode | Command | Notes |
|---|---|---|
| **1. Single or multiple `.cs` files** | `csharpc hello.cs -o hello && ./hello` | Add `-r Lib.dll` to compile referenced IL libraries; applies file-based AOT defaults |
| **2. `.csproj` / MSBuild project** | `csharpc App.csproj -c Release -o app` | Evaluates `ProjectReference` and `PackageReference` via MSBuild; or run `dotnet build -p:UseCsharpc=true` / `dotnet publish -p:PublishCsharpc=true` with `Csharpc.Sdk` ([08-drop-in.md](08-drop-in.md)) |
| **3. Precompiled IL assembly (`.dll`)** | `dotnet build App.csproj -c Release && csharpc bin/Release/net11.0/App.dll -o app` | Lowers `Main` and every reachable dependency from IL; exercised across samples by `tests/run.sh --via-il` |
| **4. WebAssembly (`wasm32-wasip1`)** | `csharpc --target wasm32-wasip1 app.cs -o app.wasm && wasmtime run --dir=. app.wasm` | Requires `WASI_SDK_PATH`; single-threaded (`Thread.Start` throws `PlatformNotSupportedException`, no sockets/dynamic libraries) |

## Compiler Flags

Every option below is parsed in [`src/Csharpc/Driver/CompilerOptions.cs`](../src/Csharpc/Driver/CompilerOptions.cs).

### General, Output & Project Flags

| Flag | Default / Values | Description |
|---|---|---|
| `-o`, `--output <path>` | `<name>` or `bin/csharpc/<AssemblyName>` | Output file, or directory (trailing `/` or existing dir) |
| `-c`, `--configuration <c>` | `Debug` (`Debug` \| `Release`) | Selects `#if` symbols (`DEBUG`/`RELEASE`) and MSBuild properties only; separate from `-O` and `-g` |
| `-p:<Name>=<Value>` | — | MSBuild global property (also `/p:<Name>=<Value>`) when evaluating `.csproj` inputs |
| `--emit <kind>` | `exe` (`exe` \| `link`, `obj`, `asm`, `llvm-ir` \| `ll`, `llvm-bc` \| `bc`) | Output artifact format |
| `--strip`, `--no-strip` | strip unless `-g` | Strip or retain symbol table in linked executables |
| `--static` | off | Link a fully static executable (`-static-pie`; unsupported on macOS) |
| `-g`, `--debug` / `-g0` | `-g0` | Emit DWARF debug info (`-g`) or omit it (`-g0`) |
| `-D <symbol>` | — | Define a C# preprocessor symbol |
| `--no-implicit-usings` | implicit usings on | Disable SDK implicit global usings |
| `-j`, `--jobs <n>` | `$CSHARPC_THREADS` or CPU count | Worker threads for one compilation (also `-j<n>`) |
| `-W` | off | Display Roslyn compiler warnings |
| `-v`, `--verbose` | off | Print pipeline phases, partition counts, and timings |
| `--version` / `-h`, `--help` | — | Print version or CLI usage help |

### Targets, References & Native Hosting

| Flag | Default / Values | Description |
|---|---|---|
| `--target <triple>` | host triple | Target triple (`x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`, `arm64-apple-macosx14.0`, `x86_64-w64-windows-gnu`, `wasm32-wasip1`) |
| `--cpu <name>` | host best `x86-64-vN` / host AArch64 CPU | Target CPU (`native`, `x86-64-v3`, `znver4`, ...) |
| `--features <list>` | — | Extra LLVM target features (e.g. `+avx512f`) |
| `--cc <path>` | `$CSHARPC_CC` or `clang` | C compiler and linker driver |
| `-r`, `--reference <dll>` | — | Reference an IL assembly (also `-r:<dll>`, `/r:<dll>`); reachable code lowers from IL |
| `--framework <name>` | — | Reference an extra shared framework (e.g. `Microsoft.AspNetCore.App`) |
| `--framework-il <names>` | auto-detected gaps | Comma-separated framework assemblies forced from IL, or `none` to disable auto selection |
| `--il-first <names>` | `$CSHARPC_IL_FIRST` | Drop corelib shadows for named assemblies so they compile from framework IL |
| `--corelib <il\|source>` | `il` (or `$CSHARPC_CORELIB`) | Lower corelib from cached IL or compile `src/Csharpc/corelib/` sources |
| `--directpinvoke <name>` | — | Link `[DllImport("name")]` or `name!entry` directly (also `--directpinvoke:<name>`) |
| `--directpinvokelist <file>` | — | File with one `--directpinvoke` entry per line (also `--directpinvokelist:<file>`) |
| `--native-library <file>` | — | Add a static archive, object file, or native library to link |
| `--native-system-library <name>` | — | Link a system library by name (`-l<name>`) |
| `--linker-arg <arg>` | — | Forward an extra argument to the linker driver |
| `--framework-native-path <dir>` | NativeAOT pack | Directory of `.NET` native shim archives (`libSystem.IO.Compression.Native.a`, ...) |
| `--nativelib` | executable | Build a native shared library (or static archive if `-o` ends in `.a`/`.lib`) |
| `--splitinit` | off | Host provides `main()`; export managed entry as `__managed__Main` |
| `--exportsfile <file>` | — | Write/link linker exports list (also `--exportsfile:<file>`) |
| `--export-unmanaged-entrypoints` | on for shared `--nativelib` | Include `[UnmanagedCallersOnly]` exports in the exports file |
| `--generateunmanagedentrypoints <asm>[,HIDDEN]` | — | Also export `[UnmanagedCallersOnly(EntryPoint)]` methods from `<asm>` (also `:...`) |

### Diagnostics & Introspection

| Flag | Description |
|---|---|
| `--stack-traces` | Record stack traces unconditionally (default: only when exceptions/traces are observed) |
| `--allow-unsupported` | Porting aid: stub unsupported methods to throw `NotSupportedException` ([13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)) |
| `--dump-cfg` | Print Roslyn's `ControlFlowGraph` per method |
| `--dump-il` | Print decoded IL blocks for methods compiled from IL |
| `--il-survey[=<names>]` | Lower every non-generic method of referenced (or named) IL assemblies |
| `--il-survey-shard <i>/<n>` | Survey shard `i` of `n` (`0 <= i < n`) by type-name hash |
| `--intrinsics` | Print library members implemented directly by the compiler/runtime |

## Build Modes & Optimizations

| Flag | Env Override | Default | Effect |
|---|---|---|---|
| `-O0`, `-O1`, `-O2`, `-O3` | — | `-O2` | LLVM optimization pipeline level (`-O1`+ enables runtime LTO and escape analysis) |
| `-Os`, `-Oz` | — | off | Optimize for size (`-O2` pipeline with size level 1 or 2; `-Oz` smallest) |
| `--no-stack-allocation` | `CSHARPC_NO_STACK_ALLOCATION=1` | stack alloc on at `-O1`+ | Heap-allocate every object and delegate instead of escape-analysis stack promotion |
| `--no-runtime-lto` | `CSHARPC_NO_RUNTIME_LTO=1` | runtime LTO on at `-O1`+ | Link `csrt` as object files instead of whole-program bitcode LTO |
| `--gc-nursery` | `CSHARPC_GC_NURSERY=1` | off | Emit card-marking write barriers and enable the non-moving generational nursery |
| `--gc-concurrent` | `CSHARPC_GC_CONCURRENT=1` | off | Experimental mostly-concurrent GC marking write barrier (ignored with `--gc-nursery` or wasm32) |
| `--shared-generics` / `--no-shared-generics` | `CSHARPC_SHARED_GENERICS=0` | shared on | Share canonical generic code for reference types, or monomorphize every instantiation |
| `--hardening <level>` | — | `default` | `none`\|`off`, `default`\|`on` (RELRO+BIND_NOW, NX, stack probes, hardened `csrt`), `max` (+ CET/BTI+PAC, SLH; also `--hardening=<level>`) |
| `--sanitize <list>` | `CSHARPC_SANITIZE` | off | Build `csrt` with clang sanitizers, e.g. `address,undefined` (unsupported on wasm32; also `--sanitize=<list>`) |

## Diagnostic Environment Variables

### Compiler (`csharpc`)

| Variable | Effect |
|---|---|
| `CSHARPC_TRACE=1` | Print each symbol being lowered and stack traces for internal compiler errors |
| `CSHARPC_WHY_LOWERED=<substr>` | Print the call/reference chain keeping any lowered function matching `<substr>` in the binary |
| `CSHARPC_WHY=1` | Print reachability chains for failing methods compiled from IL |
| `CSHARPC_THREADS=<n>` | Cap parallel compiler worker threads (`-j` overrides) |
| `CSHARPC_OPT_TIERED=0` | Disable Hot/Cold tiered parallel optimization |
| `CSHARPC_OPT_UNITS=<n>` | Override optimizer partition count (`1` disables parallel optimization) |
| `CSHARPC_CODEGEN_UNITS=<n>` | Override parallel codegen partition count |
| `CSHARPC_MEMORY_MB=<mb>` | Override memory budget (MiB) used to throttle parallel optimizer/codegen workers |
| `CSHARPC_GENERIC_REPORT=<file>` | Write the shared-generics canonicalization report |
| `CSHARPC_DYNAMIC_TRACE=1\|2` | Trace compile-time `dynamic` binding (`2` also logs dispatch cases) |
| `CSHARPC_TRACE_REFLECTION=1` | Trace `[DynamicallyAccessedMembers]` reflection rooting |
| `CSHARPC_DUMP_GENERATED=<dir>` | Dump Roslyn source-generator outputs to `<dir>` |
| `CSHARPC_KEEP_OBJ=<path>` | Preserve intermediate object files at `<path>` (`.0`, `.1`, ... for partitioned builds) |
| `CSHARPC_KEEP_VALUE_NAMES=1` | Retain LLVM local value names outside `--emit llvm-ir`/`llvm-bc` |
| `CSHARPC_LIBLLVM`, `CSHARPC_CC`, `CSHARPC_LD=lld` | Override `libLLVM` shared library path, C linker driver, or force `lld` |
| `CSHARPC_RUNTIME_CFLAGS` | Extra clang C flags for `csrt` (e.g. `-DCSRT_ALLOC_PROFILE`) |

### Runtime (`csrt`)

| Variable | Effect |
|---|---|
| `CSRT_GC_STATS=1` | Print GC counts, pause times, allocated bytes, and peak heap to stderr on exit |
| `CSRT_GC_STRESS=<N>` | Force a GC cycle every `N` allocations |
| `CSRT_GC_TRIGGER_MB=<MB>` | Set initial/minimum GC heap trigger in MiB (default `32` MiB) |
| `CSRT_GC=0` | Disable garbage collection |
| `CSRT_GC_NURSERY=0`, `CSRT_GC_NURSERY_MB=<MB>` | Disable nursery or pin nursery budget (when built with `--gc-nursery`) |
| `CSRT_GC_CONCURRENT=0`, `CSRT_GC_CONCURRENT_MIN_MB=<MB>` | Disable concurrent marking or set minimum live heap threshold (default `8` MiB) |
| `CSRT_TRACE_THROWS=1` | Print every thrown exception (`ToString()` + stack return addresses) to stderr |
| `CSRT_TRAP_ON_THROW=1` | Trap on throw under WebAssembly to capture an engine backtrace |

## Next Steps

- **MSBuild & existing projects:** [08 — Drop-in toolchain](08-drop-in.md)
- **Debuggers & `--allow-unsupported`:** [13 — Debugging](13-debugging.md)
- **Hardening & fuzzing:** [17 — Security](17-security.md)
- **Differential test suite:** [05 — Testing](05-testing.md)
