# Architecture

**At a Glance:** `Compiler.Run` (`src/Csharpc/Driver/Compiler.cs`) compiles C# source or .NET IL through a ReadyToRun pipeline parallelized via `-j N` (`CSHARPC_THREADS`, deterministic output; [ADR 0014](adr/0014-compile-time.md); `-v` prints timings/RSS).

```text
*.cs / *.dll + global usings
  |
  v  Roslyn 5.12 (Frontend/)
[ parse -> bind -> IOperation -> ControlFlowGraph / SRM IL ]
  |
  v  CodeGen (ModuleCodeGen -> FunctionCodeGen)
[ layouts, vtables, statics -> CFG/IL blocks -> LLVM IR (C API) ]
  |
  v  LLVM 18 (libLLVM via LibraryImport)
[ link csrt.bc (LTO) -> verify -> parallel opt/codegen -> prog.*.o ]
  |
  v  Toolchain (Driver/Toolchain.cs)
[ clang + platform libs + hardening flags -> native exe / .wasm ]
```

## Phases

### 1. Front-end: Roslyn (`src/Csharpc/Frontend/RoslynFrontend.cs`)

- **Parsing:** Parallel parse (`LanguageVersion.Preview`) defining `CSHARPC`, `-D`, and `net11.0` symbols (`AddImplicitDefineConstants` for `.csproj`); injects `<global-usings>.g.cs` (`--no-implicit-usings` opts out). Compiles as `OutputKind.ConsoleApplication`, nullable enabled, unsafe allowed (`-W` prints warnings).
- **Resolution:** Binds `Microsoft.NETCore.App.Ref` (`TRUSTED_PLATFORM_ASSEMBLIES` fallback): `Intrinsics.cs` -> corelib (`~/.cache/csharpc/corelib-<key>.dll`, [ADR 0015](adr/0015-corelib-il.md); `--corelib source`) -> Framework IL (`CsharpcUpstream.dll` + `FrameworkIl`, [ADR 0023](adr/0023-framework-il-first.md)). `-r` / `<Reference>` / `PackageReference` enter the IL front-end.

### 1b. IL front-end (`src/Csharpc/Frontend/Il/`, `CodeGen/FunctionCodeGen.Il*.cs`)

Imports DLLs with `MetadataImportOptions.All` (including private fields), giving source and IL one layout, MT, and ABI ([ADR 0010](adr/0010-il-frontend.md)):

```text
IL assembly
  |-- Roslyn metadata ref --> PE symbols --> ModuleCodeGen (vtables/ABI)
  +-- SRM IlMethodBody (tokens -> Roslyn) --> FunctionCodeGen.EmitIl
                                                |-- arith/EH -> LLVM IR
                                                +-- calls/new -> IOp
```

`IlAssemblySet`/`IlAssembly` decode PE/ReadyToRun tokens in the generic definition's context for `TypeSubstitution`. `FunctionCodeGen.EmitIl` splits blocks at branch/EH boundaries, spills `IlEntry` slots across edges, emits arithmetic/branches/EH directly, and routes calls/allocations/fields/arrays via synthetic `IOperation` nodes (`IlOperations.cs`). Unreachable uncompilable IL emits aborting stubs (`CSLLVM0007`; errors if CHA-reachable). `--dump-il` dumps IL.

### 2 & 3. Lowering (`src/Csharpc/CodeGen/`)

- `ModuleCodeGen.Generate()` (`ModuleCodeGen.cs`, `CSHARPC_TRACE=1`): resolves entry point (`CSLLVM0003`), lazily builds layouts/vtables/MTs (`TypeMapper.cs`, `VTables.cs`, `MtNames.cs`; `__Canon` ref generics per [ADR 0026](adr/0026-shared-generics.md), monomorphized value generics), lowers reachable methods and queued local functions (prefetch in `Cfgs.cs`), and emits `__csharpc_static_init` ([03-lowering.md](03-lowering.md#static-initialization)) plus `main` or hosting exports.
- `FunctionCodeGen` lowers bodies ([03-lowering.md](03-lowering.md)): `FunctionCodeGen.cs` (CFG, captures, EH, checks), `Expressions.cs` (ops, conversions, lvalues), `Calls.cs` (dispatch, arrays, strings, patterns), `Intrinsics.cs` (LLVM/`libm`/`csrt`).

### 4. LLVM (`src/Csharpc/Llvm/`, `Driver/`, `Wasm/`)

- **Verify & opt:** `LlvmModule.Verify` writes `<output>.invalid.ll` (exit `70`) on invalid IR. `RunPasses("default<O{n}>")` optimizes (`-O0` runs mandatory `CoroSplit` only). `TargetMachine` (`Llvm.cs`) emits PIC `.o`, asm, `--emit llvm-ir`, or `--emit llvm-bc`.
- **Parallel opt & codegen:** Large `-O1+` non-`-g`/non-wasm executables run devirtualization/`globaldce`/escape analysis, partition into up to 12 units (`ImportInstructions = 40`, `ImportDepth = 2`), and run tiered Hot/Cold optimization (`CSHARPC_OPT_TIERED=0` disables; `Driver/ParallelOptimize.cs`). Smaller/`-O0` coroutine modules use `ParallelCodegen.cs` (up to 8 units).
- **wasm32 (`src/Csharpc/Wasm`):** `ExceptionLowering` converts `invoke`/`landingpad` to `csrt_pending_exception` checks pre-opt; `RootSpilling` spills live managed refs post-opt ([ADR 0011](adr/0011-wasm32.md)).

### 5. Link (`src/Csharpc/Driver/Toolchain.cs`)

Runs `clang --target=<triple> prog.o <runtime> -lm -o out`; defines `CSHARPC_TARGET_{LINUX,ANDROID,MACOS,WINDOWS,WASI}` ([16-interop-io.md](16-interop-io.md)) and caches bitcode runtime `${XDG_CACHE_HOME:-~/.cache}/csharpc/csrt-<hash>.bc` keyed on sources, flags, and `CC --version` (`--no-runtime-lto` or clang LLVM major > `libLLVM` falls back to `.o`; `windows-shims/msvc_compat.c` builds on demand).

| Target | Triple | Linker & Platform Notes |
|---|---|---|
| **Linux** | host / `*-linux-gnu` | `lld`, `--gc-sections --icf=safe`, RELR, `-s`, RELRO/BIND_NOW/noexecstack/4 KiB separate-code ([17-security.md](17-security.md)); `--static` -> `-static-pie` |
| **Android** | `aarch64-linux-android<api>`, `x86_64-linux-android<api>` | Auto-detects NDK (`$ANDROID_NDK_HOME` / `$ANDROID_HOME/ndk` / `$CSHARPC_CC`, default API 28); bionic `arc4random_buf`, `TARGET_ANDROID` ICU shim, 16 KiB `max-page-size` (AArch64), `.o` fallback when NDK clang > `libLLVM` |
| **macOS** | `arm64-apple-macosx<ver>` | `-isysroot` (`$SDKROOT`/`xcrun`), Apple `ld` (`CSHARPC_LD=lld`), `-dead_strip -S -x`, `-U _name` weak P/Invokes, `dsymutil` on `-g`; `--static`/x64 rejected |
| **Windows** | `x86_64-w64-windows-gnu` | LLVM-MinGW (`lld`, `compiler-rt`, `libunwind`, SEH `.pdata`/`.xdata`), kernel32 + UCRT (`win32.c`, `__USE_MINGW_ANSI_STDIO=0`); `-msvc` rejected |
| **WASI** | `wasm32-wasip1` | `$WASI_SDK_PATH` + `wasm-ld` (`--gc-sections --stack-first` 8 MiB `--strip-all`), exports `__main_argc_argv`, always `csrt.bc`; `--framework-native-path` shims |

## Roslyn CFG, flow captures, and LLVM conventions

`ControlFlowGraph.Create` lowers loops, short-circuits, `?:`/`??`/`?.`, `switch`, `goto`, patterns, and initializers into `BasicBlock` nodes (`--dump-cfg`; [ADR 0003](adr/0003-roslyn-cfg-as-mir.md)). `FunctionCodeGen.LowerCfg` queues local functions, lowers initializers as prologues, maps EH regions, creates `bb<ordinal>` blocks, and emits terminators.

### Flow captures and lvalue captures

Cross-block intermediates spill to `IFlowCaptureOperation` entry-block `alloca` slots. Because Roslyn evaluates LHS before RHS (e.g., capturing `n` before a branch), value snapshots lose writes; `FindLvalueCaptures` stores an **address** (`AddressOf`) for captures targeted by assignments, compound ops, `++`/`--`, or `ref`/`out`.

- **Conventions & bindings (`src/Csharpc/Llvm/`):** Closed-world symbols use `internal` linkage ([ADR 0006](adr/0006-closed-world-compilation.md)); non-throwing runtime calls get `nounwind` (`csrt_throw*`: `noreturn cold`); declarations emit lazily (`ModuleCodeGen.Runtime`). `Native.cs` wraps LLVM C API (`[LibraryImport]`, `$CSHARPC_LIBLLVM` -> LLVM 18/19/20; [ADR 0002](adr/0002-llvm-c-api-via-libraryimport.md)), via `Llvm.cs`/`IrBuilder.cs`. Debug crashes with `gdb` + `CSHARPC_TRACE=1`.

## Diagnostics

| Id | Meaning |
|---|---|
| `CSxxxx` / `CSLLVM0001`–`0005` | Roslyn errors / unsupported construct (`0001`), missing BCL member (`0002`), missing entry (`0003`), internal error (`0004`), invalid P/Invoke (`0005`) |
| `CSLLVM0006`–`0008` (warn) | Missing corelib `StackTrace` frames / IL `tail.` (`0006`; [ADR 0012](adr/0012-stack-traces.md)), unreachable IL stub (`0007`), framework boundary stub (`0008`) |
| `CSLLVM0010` / `0011` | `--allow-unsupported` error/stub (`0010`; [13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)); invalid `[UnmanagedCallersOnly]` export (`0011`; [04-runtime.md](04-runtime.md#native-hosting)) |
| `CSLLVM9999` / exit `70` | Internal compiler error / LLVM IR verification failure (`<output>.invalid.ll`) |
