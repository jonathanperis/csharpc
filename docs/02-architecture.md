# 02 — Architecture

**At a Glance:** `Compiler.Run` (`src/Csharpc/Driver/Compiler.cs`) compiles C# source or .NET IL through a ReadyToRun-compiled pipeline parallelized across `-j N` (`CSHARPC_THREADS`, deterministic output; [ADR 0014](adr/0014-compile-time.md); `-v` prints timings/RSS).

```text
*.cs / *.dll + global usings
  |
  v  Roslyn 5.12 (Frontend/)
[ parse -> bind -> IOperation -> ControlFlowGraph / SRM IL ]
  |
  v  csharpc CodeGen (ModuleCodeGen -> FunctionCodeGen)
[ layouts, vtables, statics -> CFG/IL blocks -> LLVM IR (C API) ]
  |
  v  LLVM 18 (libLLVM via LibraryImport)
[ link csrt.bc (LTO) -> verify -> parallel opt/codegen -> prog.*.o ]
  |
  v  System toolchain (Driver/Toolchain.cs)
[ clang + platform libs + hardening flags -> native exe / .wasm ]
```

## Phases

### 1. Front-end: Roslyn (`src/Csharpc/Frontend/RoslynFrontend.cs`)

- **Parsing & defines:** Parallel parse with `LanguageVersion.Preview`, defining `CSHARPC`, `-D` symbols, and `net11.0` defines (`AddImplicitDefineConstants` for `.csproj`); injects SDK `<global-usings>.g.cs` (`--no-implicit-usings` opts out). Compilation uses `OutputKind.ConsoleApplication`, nullable enabled, unsafe allowed (`-W` prints warnings).
- **Resolution & corelib:** Binds against `Microsoft.NETCore.App.Ref` (`TRUSTED_PLATFORM_ASSEMBLIES` fallback) and resolves implementations in order: `Intrinsics.cs` -> C# corelib (`~/.cache/csharpc/corelib-<key>.dll`, precompiled per define set per [ADR 0015](adr/0015-corelib-il.md); `--corelib source` parses inline) -> .NET Framework IL (`CsharpcUpstream.dll` + `FrameworkIl`; [ADR 0013](adr/0013-framework-il.md), [ADR 0023](adr/0023-framework-il-first.md)). `-r` / `<Reference>` / `PackageReference` DLLs enter the IL front-end.

### 1b. IL front-end (`src/Csharpc/Frontend/Il/`, `CodeGen/FunctionCodeGen.Il*.cs`)

Imports referenced DLLs via `MetadataImportOptions.All` (including private fields), giving source and IL one layout, method table, and ABI ([ADR 0010](adr/0010-il-frontend.md)):

```text
IL assembly
  |-- Roslyn metadata ref --> PE symbols --> ModuleCodeGen (vtables/ABI)
  |                                            | GetFunction queues body
  +-- SRM IlMethodBody (tokens -> Roslyn) --> FunctionCodeGen.EmitIl
                                                |-- arith/EH -> LLVM IR
                                                +-- calls/new -> IOp
```

- `IlAssemblySet` / `IlAssembly` load PE/ReadyToRun images and decode tokens into Roslyn symbols in the generic definition's context for `TypeSubstitution`.
- `FunctionCodeGen.EmitIl` splits blocks at branches/EH boundaries, spills an `IlEntry` stack to allocas across edges, emits arithmetic/branches/EH directly, and routes calls/allocations/fields/arrays through synthetic `IOperation` nodes (`CodeGen/IlOperations.cs`) into `EmitValue`. Unreachable uncompilable IL methods emit aborting stubs (`CSLLVM0007` warning; errors if reachable by CHA). `--dump-il` dumps decoded IL.

### 2 & 3. Lowering: `ModuleCodeGen` & `FunctionCodeGen` (`src/Csharpc/CodeGen/`)

- `ModuleCodeGen.Generate()` (`ModuleCodeGen.cs`, `Guard` per-symbol errors, `CSHARPC_TRACE=1` logs): resolves entry point (`CSLLVM0003` if missing), collects types, lazily builds layouts/vtables/method tables (`TypeMapper.cs`, `VTables.cs`, `MtNames.cs`; `__Canon` shared ref generics per [ADR 0026](adr/0026-shared-generics.md), monomorphized value generics), lowers reachable methods + queued local functions (with background CFG prefetch in `Cfgs.cs`), emits `__csharpc_static_init` ([03-lowering.md](03-lowering.md#static-initialization)), and emits `main` (or hosting exports).
- `FunctionCodeGen` lowers each body ([03-lowering.md](03-lowering.md)): `FunctionCodeGen.cs` (CFG walk, captures, EH, runtime checks), `Expressions.cs` (ops, conversions, lvalues), `Calls.cs` (calls, dispatch, arrays, strings, patterns), and `Intrinsics.cs` (LLVM/`libm`/`csrt`).

### 4. LLVM (`src/Csharpc/Llvm/`, `Driver/`, `Wasm/`)

- **Verify & opt:** `LlvmModule.Verify` writes `<output>.invalid.ll` + exit `70` on invalid IR. `RunPasses("default<O{n}>")` optimizes (`-O0` skips except mandatory `CoroSplit`). `TargetMachine` (`Llvm.cs`) emits PIC `.o`, asm, `--emit llvm-ir`, or `--emit llvm-bc`.
- **Parallel opt & codegen:** Large `-O1+` executables (no `-g`/wasm32) run devirtualization/`globaldce`/escape analysis, slice into up to 12 partitions (`ImportInstructions = 40`, `ImportDepth = 2`), and run **tiered Hot/Cold optimization** (`ColdPipeline` for cold/EH slices; `CSHARPC_OPT_TIERED=0` disables) across threads (`Driver/ParallelOptimize.cs`); smaller/`-O0` coroutine modules use `ParallelCodegen.cs` (up to 8 partitions).
- **wasm32 passes (`src/Csharpc/Wasm`):** `ExceptionLowering` converts `invoke`/`landingpad` to `csrt_pending_exception` checks pre-opt; `RootSpilling` spills live managed refs across collecting calls onto linear-memory stack post-opt ([ADR 0011](adr/0011-wasm32.md)).

### 5. Link (`src/Csharpc/Driver/Toolchain.cs`)

Invokes `clang --target=<triple> prog.o <runtime> -lm -o out`; compiles corelib with `CSHARPC_TARGET_{LINUX,ANDROID,MACOS,WINDOWS,WASI}` ([16-interop-io.md](16-interop-io.md)) and caches bitcode LTO runtime `${XDG_CACHE_HOME:-~/.cache}/csharpc/csrt-<hash>.bc` keyed on runtime sources, flags, and `CC --version` (`--no-runtime-lto` or a clang LLVM major newer than `libLLVM` uses `.o` files; `windows-shims/msvc_compat.c` builds on demand).

| Target | Triple | Linker & Platform Notes |
|---|---|---|
| **Linux** | host / `*-linux-gnu` | `lld`, `--gc-sections --icf=safe`, packed RELR, `-s`, RELRO/BIND_NOW/noexecstack/4 KiB separate-code ([17-security.md](17-security.md)); `--static` -> `-static-pie` |
| **Android** | `aarch64-linux-android<api>`, `x86_64-linux-android<api>` | Auto-detects NDK (`$ANDROID_NDK_HOME` / `$ANDROID_HOME/ndk` / `$CSHARPC_CC`, default API 28), bionic `arc4random_buf` + `TARGET_ANDROID` ICU shim, 16 KiB `max-page-size` on AArch64, automatic runtime-object fallback when NDK clang > `libLLVM` |
| **macOS** | `arm64-apple-macosx<ver>` | `-isysroot` (`$SDKROOT`/`xcrun`), Apple `ld` (`CSHARPC_LD=lld` for `ld64.lld`), `-dead_strip -S -x`, `-U _name` weak P/Invokes, `dsymutil` on `-g`; `--static`/x64 rejected |
| **Windows** | `x86_64-w64-windows-gnu` | LLVM-MinGW (`lld`, `compiler-rt`, `libunwind`, SEH `.pdata`/`.xdata`), kernel32 + UCRT (`win32.c` pthreads, `__USE_MINGW_ANSI_STDIO=0`); `-msvc` rejected |
| **WASI** | `wasm32-wasip1` | `$WASI_SDK_PATH` + `wasm-ld` (`--gc-sections --stack-first` 8 MiB `--strip-all`), exports `__main_argc_argv`, always links `csrt.bc`; `--framework-native-path` shims |

## Roslyn CFG, flow captures, and LLVM conventions

`ControlFlowGraph.Create` lowers loops, short-circuits, `?:`/`??`/`?.`, `switch`, `goto`, branch patterns, and initializers into `BasicBlock` nodes (`--dump-cfg` prints them; [ADR 0003](adr/0003-roslyn-cfg-as-mir.md)). `FunctionCodeGen.LowerCfg` queues local functions, lowers field/static initializers as continuation-branching prologues, maps EH regions, creates `bb<ordinal>` blocks, and emits terminators.

### Flow captures and lvalue captures

Cross-block intermediates spill into `IFlowCaptureOperation` entry-block `alloca` slots so `mem2reg` builds phi nodes. Because Roslyn evaluates assignment LHS before RHS (e.g., capturing `n` itself before a conditional branch in `Collatz`), snapshotting `n` by value loses writes. `FunctionCodeGen.FindLvalueCaptures` pre-scans the CFG for captures targeted by assignments, compound ops, `++`/`--`, or `ref`/`out` arguments and stores an **address** (`AddressOf`) for those while snapshotting rvalues.

- **Conventions & LLVM bindings (`src/Csharpc/Llvm/`):** Closed-world globals/functions use `internal` linkage ([ADR 0006](adr/0006-closed-world-compilation.md)); non-throwing runtime calls get `nounwind` (`csrt_throw*` are `noreturn cold`); runtime/intrinsic declarations emit lazily (`ModuleCodeGen.Runtime`). `Native.cs` wraps LLVM C API handles via `[LibraryImport]` (`$CSHARPC_LIBLLVM` -> LLVM 18/19/20; [ADR 0002](adr/0002-llvm-c-api-via-libraryimport.md)), `Llvm.cs` and `IrBuilder.cs` add C# wrappers. Debug release-libLLVM crashes via `gdb` + `CSHARPC_TRACE=1`.

## Diagnostics

| Id | Meaning |
|---|---|
| `CSxxxx` / `CSLLVM0001`–`0005` | Roslyn errors / unsupported construct (`0001`), missing BCL member (`0002`), missing entry (`0003`), internal lowering error (`0004`), invalid P/Invoke (`0005`) |
| `CSLLVM0006`–`0008` (warn) | Missing corelib `StackTrace` frames / IL `tail.` (`0006`; [ADR 0012](adr/0012-stack-traces.md)), unreachable IL stub (`0007`), framework boundary stub (`0008`) |
| `CSLLVM0010` / `0011` | `--allow-unsupported` entry error or `NotSupportedException` stub (`0010`; [13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)); invalid `[UnmanagedCallersOnly]` export (`0011`; [04-runtime.md](04-runtime.md#native-hosting)) |
| `CSLLVM9999` / exit `70` | Internal compiler error / LLVM IR verification failure (`<output>.invalid.ll`) |
