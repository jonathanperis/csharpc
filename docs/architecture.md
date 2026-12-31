# Architecture

`Compiler.Run` (`src/Csharpc/Driver/Compiler.cs`) compiles C# source files or .NET IL assemblies into native executables or WebAssembly modules. The compiler uses a ReadyToRun-style pipeline parallelized with `-j N` (or `CSHARPC_THREADS`) while keeping output deterministic ([ADR 0014](adr/0014-compile-time.md)). Pass `-v` to print per-phase timings and peak RSS.

```text
*.cs / *.dll + global usings
  |
  v  Roslyn 5.12 (Frontend/)
[ parse -> bind -> IOperation -> ControlFlowGraph / SRM IL ]
  |
  v  CodeGen (ModuleCodeGen -> FunctionCodeGen)
[ layouts, vtables, statics -> CFG/IL blocks -> LLVM IR (C API) ]
  |
  v  LLVM 20 (libLLVM via LibraryImport)
[ link csrt.bc (LTO) -> verify -> parallel opt/codegen -> prog.*.o ]
  |
  v  Toolchain (Driver/Toolchain.cs)
[ clang + platform libs + hardening flags -> native exe / .wasm ]
```

## Phases

### 1. Front-end: Roslyn (`src/Csharpc/Frontend/RoslynFrontend.cs`)

Roslyn handles parsing, binding, and symbol resolution before lowering begins.

- **Parsing:** Source files are parsed in parallel with `LanguageVersion.Preview`. The compiler defines `CSHARPC`, any user `-D` symbols, and `net11.0` symbols (using `AddImplicitDefineConstants` for `.csproj` inputs). It also injects `<global-usings>.g.cs` unless `--no-implicit-usings` is passed. Compilations use `OutputKind.ConsoleApplication` with nullable analysis enabled and unsafe code allowed; `-W` prints Roslyn warnings.
- **Resolution:** References bind against `Microsoft.NETCore.App.Ref`, falling back to `TRUSTED_PLATFORM_ASSEMBLIES`. Member implementations resolve in order:
  1. `Intrinsics.cs`
  2. The precompiled corelib at `~/.cache/csharpc/corelib-<key>.dll` ([ADR 0015](adr/0015-corelib-il.md)), or source with `--corelib source`
  3. Framework IL (`CsharpcUpstream.dll` and `FrameworkIl`; see [ADR 0023](adr/0023-framework-il-first.md))

  Assemblies passed via `-r`, `<Reference>`, or `PackageReference` enter through the IL front-end.

### 1b. IL front-end (`src/Csharpc/Frontend/Il/`, `CodeGen/FunctionCodeGen.Il*.cs`)

DLLs are imported with `MetadataImportOptions.All`, including private fields. Because source and IL share the same Roslyn symbol model, both paths produce identical object layouts, method tables, and ABIs ([ADR 0010](adr/0010-il-frontend.md)).

```text
IL assembly
  |-- Roslyn metadata ref --> PE symbols --> ModuleCodeGen (vtables/ABI)
  +-- SRM IlMethodBody (tokens -> Roslyn) --> FunctionCodeGen.EmitIl
                                                |-- arith/EH -> LLVM IR
                                                +-- calls/new -> IOp
```

`IlAssemblySet` and `IlAssembly` decode PE and ReadyToRun metadata tokens in the generic definition's context so `TypeSubstitution` works uniformly. `FunctionCodeGen.EmitIl` splits basic blocks at branch and exception-handling boundaries and spills `IlEntry` stack slots across block edges. It emits arithmetic, branches, and exception handling directly to LLVM IR, and routes calls, allocations, field accesses, and array operations through synthetic `IOperation` nodes (`IlOperations.cs`).

Uncompilable IL that is unreachable emits an aborting stub with warning `CSLLVM0007`. If class-hierarchy analysis (CHA) finds that stub reachable, compilation fails with an error. Pass `--dump-il` to inspect decoded IL blocks.

### 2 & 3. Lowering (`src/Csharpc/CodeGen/`)

Lowering splits cleanly between module-level layout and per-method IR generation:

- **`ModuleCodeGen.Generate()` (`ModuleCodeGen.cs`):** Resolves the entry point (`CSLLVM0003` if missing) and lazily constructs object layouts, vtables, and method tables (`TypeMapper.cs`, `VTables.cs`, `MtNames.cs`). Reference-type generics share `__Canon` bodies ([ADR 0026](adr/0026-shared-generics.md)), while value-type generics are monomorphized. It lowers reachable methods and queued local functions (prefetching CFGs in `Cfgs.cs`), then emits `__csharpc_static_init` ([lowering.md](lowering.md#static-initialization)) plus either `main` or native hosting exports. Set `CSHARPC_TRACE=1` to trace each lowered symbol.
- **`FunctionCodeGen` ([lowering.md](lowering.md)):** Split into focused partials:
  - `FunctionCodeGen.cs`: CFG lowering, flow captures, exception handling, and runtime checks.
  - `Expressions.cs`: operators, conversions, and lvalues.
  - `Calls.cs`: dispatch, arrays, strings, and patterns.
  - `Intrinsics.cs`: direct mappings to LLVM intrinsics, `libm`, and `csrt`.

### 4. LLVM (`src/Csharpc/Llvm/`, `Driver/`, `Wasm/`)

- **Verification and optimization:** `LlvmModule.Verify` validates the generated IR. On failure, it writes `<output>.invalid.ll` and exits with code `70`. Valid modules run `RunPasses("default<O{n}>")`; `-O0` skips optimization and runs only mandatory `CoroSplit`. `TargetMachine` (`Llvm.cs`) emits PIC object files, assembly, `--emit llvm-ir`, or `--emit llvm-bc`.
- **Parallel optimization and codegen:** Large `-O1+` builds that are neither `-g` nor WebAssembly run devirtualization, `globaldce`, and escape analysis first. `Driver/ParallelOptimize.cs` then partitions the module into up to 24 units (`ImportInstructions = 40`, `ImportDepth = 2`) and runs tiered Hot/Cold optimization (disable with `CSHARPC_OPT_TIERED=0`), capped by Linux `MemAvailable`-aware memory budgeting (`MemoryBudget.cs`, `BytesPerImageByte = 2.5`, dynamic `WorkerBytesPerImageFor(N)`). Smaller modules, `-O0` builds, and coroutine modules use `ParallelCodegen.cs` across up to 8 units.
- **WebAssembly (`src/Csharpc/Wasm`):** `ExnRefLowering` lowers `invoke`/`landingpad` onto finalized `exnref` Wasm EH (default on LLVM 20+); `ExceptionLowering` falls back to `csrt_pending_exception` polling on LLVM 18–19 or when `CSHARPC_WASM_EH=polling` is set. `RootSpilling` spills live managed references across `call` and `invoke` safepoints after optimization ([WebAssembly](webassembly.md), [ADR 0011](adr/0011-wasm32.md)).

### 5. Link (`src/Csharpc/Driver/Toolchain.cs`)

The driver invokes `clang --target=<triple> prog.o <runtime> -lm -o out` and defines one target macro for the corelib: `CSHARPC_TARGET_LINUX`, `CSHARPC_TARGET_ANDROID`, `CSHARPC_TARGET_MACOS`, `CSHARPC_TARGET_WINDOWS`, or `CSHARPC_TARGET_WASI` ([interop-io.md](interop-io.md)).

The C runtime is cached as LLVM bitcode at `${XDG_CACHE_HOME:-~/.cache}/csharpc/csrt-<hash>.bc`, keyed on runtime sources, compiler flags, and `CC --version`. If `--no-runtime-lto` is set, or if `clang`'s LLVM major version is newer than `libLLVM`, the driver falls back to linking precompiled `.o` files (and combines them with `ld -r` under `ilc --emit obj`). On Windows, `windows-shims/msvc_compat.c` is compiled on demand when native shims are linked.

| Target | Triple | Linker & Platform Notes |
|---|---|---|
| **Linux** | host or `*-linux-gnu` | Uses `lld` with `--gc-sections --icf=safe`, RELR, `-s`, RELRO, `BIND_NOW`, noexecstack, and 4 KiB separate-code ([security.md](security.md)). `--static` emits `-static-pie`. |
| **Android** | `aarch64-linux-android<api>`, `x86_64-linux-android<api>` | Auto-detects the NDK via `$ANDROID_NDK_HOME`, `$ANDROID_HOME/ndk`, or `$CSHARPC_CC` (default API 28). Uses Bionic `arc4random_buf`, the `TARGET_ANDROID` ICU shim, and 16 KiB `max-page-size` on AArch64. Falls back to `.o` runtime linking (combined with `ld -r` under `ilc --emit obj`) when NDK clang is newer than `libLLVM`. |
| **macOS** | `arm64-apple-macosx<ver>` | Sets `-isysroot` from `$SDKROOT` or `xcrun`. Links with Apple `ld` (`CSHARPC_LD=lld` overrides) using `-dead_strip -S -x` and `-U _name` for weak P/Invokes. Runs `dsymutil` under `-g`. Rejects `--static` and x64. |
| **Windows** | `x86_64-w64-windows-gnu`, `aarch64-w64-windows-gnu` | Uses LLVM-MinGW (`lld`, `compiler-rt`, `libunwind`, SEH `.pdata`/`.xdata`) with `kernel32` and UCRT (`win32.c`, `__USE_MINGW_ANSI_STDIO=0`). Rejects `-msvc` triples. |
| **WebAssembly** | `wasm32-wasip1`, `wasm32-wasip2`, `browser-wasm` | Uses `$WASI_SDK_PATH` (WASI SDK 27 primary, WASI SDK 29+ supported) and `wasm-ld` with `--gc-sections --stack-first` (8 MiB stack) and `--strip-all`. Exports `__main_argc_argv` (or `-mexec-model=reactor` with WIT exports / `--exportsfile` under `--nativelib`), emits `<output>.mjs` for `browser-wasm`, links `csrt.bc` (or `.o` fallback on WASI SDK 29+), and adds static native shims via `--framework-native-path`. |

## Roslyn CFG, flow captures, and LLVM conventions

`ControlFlowGraph.Create` lowers loops, short-circuit logic, `?:`, `??`, `?.`, `switch`, `goto`, patterns, and initializers into `BasicBlock` nodes ([ADR 0003](adr/0003-roslyn-cfg-as-mir.md)). Pass `--dump-cfg` to print the CFG for each method.

`FunctionCodeGen.LowerCfg` walks the CFG by queueing local functions, lowering initializers as prologues, mapping exception-handling regions, creating `bb<ordinal>` blocks, and emitting terminators.

### Flow captures and lvalue captures

Values that live across CFG blocks spill to `IFlowCaptureOperation` slots allocated in the entry block. Because Roslyn evaluates the left-hand side of an operation before the right-hand side (for example, capturing a variable `n` before a branch), a plain value snapshot would lose later writes.

`FindLvalueCaptures` solves this by storing an **address** (`AddressOf`) instead of a value whenever a capture is targeted by an assignment, a compound operator, `++`/`--`, or a `ref`/`out` argument.

### LLVM conventions and bindings

Closed-world symbols use `internal` linkage ([ADR 0006](adr/0006-closed-world-compilation.md)). Non-throwing runtime declarations carry `nounwind`, while `csrt_throw*` helpers are marked `noreturn cold`. Runtime declarations are emitted lazily through `ModuleCodeGen.Runtime`.

`src/Csharpc/Llvm/Native.cs` binds directly to the LLVM C API via `[LibraryImport]` ([ADR 0002](adr/0002-llvm-c-api-via-libraryimport.md)), honoring `$CSHARPC_LIBLLVM` for LLVM 18–20 (LLVM 20 primary). Higher-level wrappers live in `Llvm.cs` and `IrBuilder.cs`. Because system `libLLVM` builds ship without assertions, debug crashes inside LLVM with `gdb` and `CSHARPC_TRACE=1`.

## Diagnostics

| Id | Meaning |
|---|---|
| `CSxxxx` | Standard Roslyn compiler errors. |
| `CSLLVM0001` | Unsupported C# construct or shape. |
| `CSLLVM0002` | Missing BCL member implementation across intrinsics, corelib, and Framework IL. |
| `CSLLVM0003` | Missing entry point. |
| `CSLLVM0004` | Internal lowering error. |
| `CSLLVM0005` | Invalid P/Invoke declaration. |
| `CSLLVM0006` (warn) | Missing corelib `StackTrace` frames or unsupported IL `tail.` prefix ([ADR 0012](adr/0012-stack-traces.md)). |
| `CSLLVM0007` (warn) | Unreachable uncompilable IL replaced with an aborting stub. |
| `CSLLVM0008` (warn) | Framework boundary stub emitted. |
| `CSLLVM0010` | Error or stub reported under `--allow-unsupported` ([debugging.md](debugging.md#porting-a-large-app---allow-unsupported)). |
| `CSLLVM0011` | Invalid `[UnmanagedCallersOnly]` export ([runtime.md](runtime.md#native-hosting)). |
| `CSLLVM9999` | Internal compiler error. |
| Exit `70` | LLVM IR verification failure; invalid IR is saved to `<output>.invalid.ll`. |
