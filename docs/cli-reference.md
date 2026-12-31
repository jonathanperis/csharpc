# CLI Reference

This page lists every command-line flag and environment variable supported by `csharpc` and its C runtime (`csrt`). If you are just getting started, begin with the [Quick Start](getting-started.md).

You can pass source files (`.cs`), a project file (`.csproj`), or a compiled .NET assembly (`.dll`) as input:

```bash
csharpc [options] <inputs...>
```

## Common recipes

```bash
csharpc app.cs -O2 -o app                         # single-file release executable
csharpc App.csproj -c Release -o out/             # .csproj project -> out/<AssemblyName>
csharpc --nativelib Lib.cs -o libfoo.so           # shared native library (.a/.lib for static)
csharpc --target wasm32-wasip2 app.cs -o app.wasm # native WASI Preview 2 component (webassembly.md)
csharpc --target browser-wasm app.csproj -O2 -o app.wasm # browser module + JS host (webassembly.md)
csharpc -g -O0 app.cs -o app                      # DWARF 4 debug build for gdb/lldb
CSHARPC_OPT_UNITS=1 SOURCE_DATE_EPOCH=0 csharpc --cpu x86-64-v2 -c Release App.csproj -o out/App
```

## Output & Project

These flags control what `csharpc` writes, how MSBuild evaluates project files, and how verbose the compiler is.

| Flag | Default | Description |
|---|---|---|
| `-o`, `--output <path>` | `<name>` or `bin/csharpc/<AssemblyName>` | Output file path, or an output directory when the path ends with `/` or already exists. |
| `-c`, `--configuration <name>` | `Debug` | Sets `Debug` or `Release` for `#if` symbols (`DEBUG`/`RELEASE`) and MSBuild property evaluation only. |
| `-p:<Name>=<Value>` | — | Passes a global MSBuild property (also accepted as `/p:<Name>=<Value>`). |
| `--emit <kind>` | `exe` | Chooses the output format: `exe` (or `link`), `obj`, `asm`, `llvm-ir` (or `ll`), or `llvm-bc` (or `bc`). |
| `--strip` | on unless `-g` | Strips the symbol table from the final binary. |
| `--no-strip` | off (on with `-g`) | Keeps symbol names, useful for debugging and profiling with `perf`. |
| `--static` | off | Links a static executable (`-static-pie` on Linux glibc). Not supported on macOS. |
| `-g`, `--debug` | off | Emits DWARF 4 debug info for source files and portable PDBs. See [Debugging](debugging.md). |
| `-g0` | on | Omits DWARF debug info. |
| `-D <symbol>` | — | Defines a C# preprocessor symbol for source inputs. |
| `--no-implicit-usings` | off | Disables SDK implicit global `using` directives when compiling source files directly. |
| `-j`, `--jobs <n>` | `$CSHARPC_THREADS` or CPU count | Sets the number of worker threads per compile (also accepted as `-j<n>`). Parallel optimization and codegen also stay within `$CSHARPC_MEMORY_MB` or available RAM. |
| `-W` | off | Prints Roslyn compiler warnings. |
| `-v`, `--verbose` | off | Prints pipeline phases, partition counts, and per-phase timings. |
| `--version` | — | Prints the compiler version and exits. |
| `-h`, `--help` | — | Prints CLI usage and exits. |

## Targets, References & Hosting

Use these flags for cross-compilation, custom native linking, framework IL selection, and building shared or static native libraries.

| Flag | Default | Description |
|---|---|---|
| `--target <triple>` | Host triple | Selects the target triple: `x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`, `aarch64-linux-android`, `x86_64-linux-android`, `arm64-apple-macosx14.0`, `x86_64-w64-windows-gnu`, `aarch64-w64-windows-gnu`, `wasm32-wasip1`, `wasm32-wasip2`, or `browser-wasm`. |
| `--sysroot <dir>` | `$CSHARPC_SYSROOT` | Forwards a target sysroot directory to `clang` for runtime compilation and linking. |
| `--cpu <name>` | Best host CPU | Selects the target CPU (for example `native`, `x86-64-v3`, or `znver4`). Pin it for [reproducible builds](testing.md#reproducible-builds). |
| `--features <list>` | — | Passes extra LLVM target feature flags, such as `+avx512f`. |
| `--cc <path>` | `$CSHARPC_CC` or `clang` | Overrides the C compiler and linker driver. |
| `-r`, `--reference <dll>` | — | References a precompiled IL assembly (also accepted as `-r:<dll>` or `/r:<dll>`). |
| `--framework <name>` | — | References an additional shared framework, such as `Microsoft.AspNetCore.App`. |
| `--framework-il <names>` | Auto-detected gaps | Selects a comma-separated list of framework IL assemblies to pull in, or `none` to disable them. |
| `--il-first <names>` | `$CSHARPC_IL_FIRST` | Drops corelib shadow types for the named framework assemblies so upstream IL is used directly. |
| `--corelib <mode>` | `il` (or `$CSHARPC_CORELIB`) | Selects `il` to lower the corelib from cached IL, or `source` to bind `src/Csharpc/corelib/` directly. |
| `--directpinvoke <name>` | — | Links a `[DllImport]` target directly at link time (`name` or `name!entry`; also accepted with `:`). |
| `--directpinvokelist <file>` | — | Reads one `--directpinvoke` entry per line from `<file>` (also accepted with `:`). |
| `--native-library <file>` | — | Adds a static archive, object file, or native library to the link line. |
| `--native-system-library <name>` | — | Links a system library by name (`-l<name>`). |
| `--linker-arg <arg>` | — | Forwards an extra argument verbatim to the linker driver. |
| `--framework-native-path <dir>` | NativeAOT pack | Points to a directory of .NET native shim archives such as `libSystem.IO.Compression.Native.a`. |
| `--openssl-path <dir>` | `$CSHARPC_OPENSSL_PATH` | Uses bundled OpenSSL 3 static (`libssl.a`, `libcrypto.a`) or shared (`libssl.so.3`, `libcrypto.so.3`) libraries on Linux and Android targets (see `tools/android-openssl/build.sh`). |
| `--nativelib` | Executable | Builds a native shared library, a static archive when the output ends in `.a` or `.lib`, or a WASI reactor (`-mexec-model=reactor`) on `wasm32-wasip1`/`wasm32-wasip2` ([WebAssembly](webassembly.md)). |
| `--splitinit` | off | Expects the host to supply `main()`; exposes the managed entry point as `__managed__Main`. |
| `--exportsfile <file>` | — | Writes or links a linker exports list (also accepted as `--exportsfile:<file>`). On WebAssembly, writes a newline-separated symbol list supporting WIT export names. |
| `--export-unmanaged-entrypoints` | On for shared `--nativelib` | Includes `[UnmanagedCallersOnly]` exports in the generated exports file. |
| `--generateunmanagedentrypoints <asm>[,HIDDEN]` | — | Exports `[UnmanagedCallersOnly(EntryPoint)]` methods from `<asm>` (also accepted with `:`). |
| `--order <file>` | — | Orders functions in the linked output using a symbol-order file (`IlcOrderFile`). |
| `--descriptor <file>` | — | Keeps types and members matched by an ILLink XML descriptor (`TrimmerRootDescriptor`). |
| `--substitution <file>` | — | Applies an ILLink substitution XML file (stubs methods/fields or removes resources). |
| `--rdxml <file>` | — | Applies NativeAOT runtime directives from an `rd.xml` file (`RdXmlFile`). |

## Optimization, GC & Hardening

Most flags in this section also have an environment-variable override, which is handy when driving builds through MSBuild or CI scripts.

| Flag | Default | Env Override | Description |
|---|---|---|---|
| `-O0`, `-O1`, `-O2`, `-O3` | `-O2` | — | Sets the LLVM optimization level. `-O1` and higher enable runtime LTO and escape-analysis stack allocation. |
| `-Os` | off | — | Optimizes for smaller code size (runs `-O2` speed passes with size level 1). |
| `-Oz` | off | — | Optimizes aggressively for minimal code size (runs `-O2` speed passes with size level 2). |
| `--no-stack-allocation` | Enabled at `-O1`+ | `CSHARPC_NO_STACK_ALLOCATION=1` | Disables escape-analysis stack promotion for short-lived allocations. |
| `--no-runtime-lto` | Enabled at `-O1`+ | `CSHARPC_NO_RUNTIME_LTO=1` | Links compiled `csrt` object files instead of folding `csrt` in as LLVM bitcode for whole-program LTO. |
| `--gc-nursery` | off | `CSHARPC_GC_NURSERY=1` | Enables the 512-byte card-marking generational nursery to shorten GC pauses. |
| `--gc-concurrent` | off | `CSHARPC_GC_CONCURRENT=1` | Enables experimental concurrent GC marking. Cannot be combined with `--gc-nursery` or `wasm32` (`wasm32-wasip1`/`wasm32-wasip2`/`browser-wasm`). |
| `--shared-generics` | on | — | Shares canonical code across reference-type generic instantiations (`__Canon`). |
| `--no-shared-generics` | off | `CSHARPC_SHARED_GENERICS=0` | Monomorphizes every generic instantiation instead of sharing reference-type generics. |
| `--pgo-gen[=<path>]` | off | — | Instruments with LLVM IR PGO counters (`CsharpcPgoGenerate`). Writes `<path>` or `$LLVM_PROFILE_FILE` ([ADR 0027](adr/0027-pgo-and-layout.md)). |
| `--pgo-use <profdata>` | off | — | Optimizes using an indexed `.profdata` or text `:ir` LLVM IR profile (`PgoDataFile` / `CsharpcPgoUse`). |
| `--sample-profile <prof>` | off | — | Optimizes using an LLVM SamplePGO profile (`CsharpcSampleProfile`). |
| `--bolt <profile>` | off | — | Runs post-link `llvm-bolt` layout optimization on ELF executables/shared libraries (`CsharpcBoltProfile`). |
| `--cache-dir <dir>` | `obj/.../csharpc-cache` (`.csproj`) / off (`.cs`) | `CSHARPC_CACHE_DIR` | Content-addressed whole-build (`BuildCache`) and object (`ObjectCache`) cache for incremental builds (`CsharpcCacheDir`, [ADR 0028](adr/0028-object-cache-and-compile-scaling.md)). |
| `--no-cache` | off | `CSHARPC_NO_CACHE=1` | Disables both whole-build and object caching (`CsharpcUseCache=false`). Explicit `--cache-dir` overrides `CSHARPC_NO_CACHE=1`. |
| `--hardening <level>` | `default` | — | Sets exploit mitigations: `none` (or `off`), `default` (or `on`), or `max` (adds CET on x86-64, BTI+PAC on AArch64, and Spectre v1 SLH). Also accepted as `--hardening=<level>`. |
| `--sanitize <list>` | off | `CSHARPC_SANITIZE` | Compiles `csrt` with LLVM sanitizers, for example `--sanitize=address,undefined`. Also accepted as `--sanitize=<list>`. |

## Diagnostics & Introspection

Use these flags to inspect compiler intermediate representations, survey IL coverage, or temporarily stub unsupported code paths while porting a large app.

| Flag | Description |
|---|---|
| `--stack-traces` | Records stack-trace metadata unconditionally, even when a project would otherwise turn it off. |
| `--allow-unsupported` | Porting aid that compiles unsupported method bodies as stubs throwing `NotSupportedException` instead of failing the build. See [Porting a large app: `--allow-unsupported`](debugging.md#porting-a-large-app---allow-unsupported). |
| `--dump-cfg` | Prints Roslyn's control-flow graph for each lowered method. |
| `--dump-il` | Prints decoded IL basic blocks for each lowered method. |
| `--il-survey[=<names>]` | Attempts to lower all non-generic methods of referenced assemblies, or only the comma-separated assembly names you pass. |
| `--il-survey-shard <i>/<n>` | Runs shard `i` of `n` (`0 <= i < n`) during `--il-survey`, partitioned by type-name hash. |
| `--intrinsics` | Lists every BCL member handled directly by the compiler or C runtime. |

## Environment Variables

### Compiler

These variables adjust `csharpc` itself, override toolchain paths, or print detailed tracing output during compilation.

| Variable | Description |
|---|---|
| `CSHARPC_TRACE=1` | Prints each symbol as it is lowered, along with full stack traces for internal compiler errors. |
| `CSHARPC_WHY_LOWERED=<substr>` | Prints the reference chain explaining why each compiled function matching `<substr>` was retained in the binary. |
| `CSHARPC_WHY=1` | Prints reachability chains for IL-lowering failures. |
| `CSHARPC_THREADS=<n>` | Caps worker threads per compile (`-j` / `--jobs` takes precedence). |
| `CSHARPC_MEMORY_MB=<mb>` | Sets the total process memory budget in MiB for parallel optimization and codegen (default: 90 % of system/cgroup RAM, capped on Linux by current `MemAvailable`). |
| `CSHARPC_OPT_TIERED=0` | Disables Hot/Cold tiered parallel optimization. |
| `CSHARPC_OPT_UNITS=<n>` | Forces the number of parallel optimization partitions (`1` runs serially for [reproducible builds](testing.md#reproducible-builds)). |
| `CSHARPC_CODEGEN_UNITS=<n>` | Overrides the number of parallel codegen partitions. |
| `CSHARPC_GENERIC_REPORT=<file>` | Writes a report showing which generic instantiations were shared canonically. |
| `CSHARPC_DYNAMIC_TRACE=1` | Traces compile-time `dynamic` binding (`2` also logs generated dispatch cases). |
| `CSHARPC_TRACE_REFLECTION=1` | Traces `[DynamicallyAccessedMembers]` reflection rooting. |
| `CSHARPC_DUMP_GENERATED=<dir>` | Writes files emitted by Roslyn source generators into `<dir>`. |
| `CSHARPC_NO_GENERATORS=1` | Disables Roslyn source generators during source compilation. |
| `CSHARPC_KEEP_OBJ=<path>` | Saves intermediate `.o` object files to `<path>` instead of deleting them after linking. |
| `CSHARPC_KEEP_VALUE_NAMES=1` | Retains readable local value names in emitted LLVM IR. |
| `CSHARPC_LIBLLVM` | Overrides the path to the host `libLLVM` shared library. |
| `CSHARPC_CC` | Overrides the C compiler and linker driver path. |
| `CSHARPC_SYSROOT` | Default target sysroot directory used when `--sysroot` is not specified. |
| `CSHARPC_LD=lld` | Forces linking with `lld`. |
| `CSHARPC_IL_FIRST` | Default assembly list for `--il-first`. |
| `CSHARPC_CORELIB` | Default mode (`il` or `source`) for `--corelib`. |
| `CSHARPC_RUNTIME_CFLAGS` | Passes extra C compiler flags when building `csrt` (for example `-DCSRT_ALLOC_PROFILE`). |
| `CSHARPC_NO_STACK_ALLOCATION=1` | Same as `--no-stack-allocation`. |
| `CSHARPC_NO_RUNTIME_LTO=1` | Same as `--no-runtime-lto`. |
| `CSHARPC_GC_NURSERY=1` | Same as `--gc-nursery`. |
| `CSHARPC_GC_CONCURRENT=1` | Same as `--gc-concurrent`. |
| `CSHARPC_SHARED_GENERICS=0` | Same as `--no-shared-generics`. |
| `CSHARPC_SANITIZE` | Same as `--sanitize=<list>`. |
| `CSHARPC_WASM_EH=polling` | Forces explicit pending-exception polling on WebAssembly instead of finalized `exnref` Wasm EH on LLVM 20+. |
| `CSHARPC_ORDERED_REDUCTIONS=0` | Disables default LLVM `-force-ordered-reductions` vectorization for ordered floating-point reductions. |
| `CSHARPC_CACHE_DIR` | Default directory for `--cache-dir` (overrides the default project-local `obj/` cache). |
| `CSHARPC_NO_CACHE=1` | Same as `--no-cache`. |
| `CSHARPC_OPENSSL_PATH` | Same as `--openssl-path <dir>`. |
| `CSHARPC_LLVM_PROFDATA` | Overrides the `llvm-profdata` binary path used by `--pgo-use` when indexing text `:ir` profiles. |
| `CSHARPC_BOLT` | Overrides the `llvm-bolt` binary path used by `--bolt`. |

### Runtime

These variables configure garbage collection and exception diagnostics inside executables compiled by `csharpc`.

| Variable | Description |
|---|---|
| `CSRT_GC_STATS=1` | Prints GC collection counts, pause times, and peak heap usage when the process exits. |
| `CSRT_GC_STRESS=<N>` | Forces a garbage collection every `N` allocations to surface missing roots quickly. |
| `CSRT_GC_TRIGGER_MB=<MB>` | Sets the minimum heap size that triggers a collection (defaults to `32` MiB). |
| `CSRT_GC=0` | Disables garbage collection for the process. |
| `CSRT_GC_NURSERY=0` | Disables the generational nursery at run time for binaries compiled with `--gc-nursery`. |
| `CSRT_GC_NURSERY_MB=<MB>` | Pins the nursery size in MiB for binaries compiled with `--gc-nursery`. |
| `CSRT_GC_CONCURRENT=0` | Disables concurrent marking at run time for binaries compiled with `--gc-concurrent`. |
| `CSRT_GC_CONCURRENT_MIN_MB=<MB>` | Sets the minimum heap size before concurrent marking activates (defaults to `8` MiB). |
| `CSRT_TRACE_THROWS=1` | Logs every thrown exception along with return addresses. |
| `CSRT_TRAP_ON_THROW=1` | Traps immediately on throw when running under WebAssembly (`wasm32-wasip1`/`wasm32-wasip2`/`browser-wasm`). |

For deterministic builds across machines and working directories, also check [Reproducible builds](testing.md#reproducible-builds) (which covers `SOURCE_DATE_EPOCH`, `XDG_CACHE_HOME`, and `--cpu`).
