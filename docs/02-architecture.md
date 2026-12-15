# 02 — Architecture

**At a Glance:** `Compiler.Run` (`src/Csharpc/Driver/Compiler.cs`) compiles C# sources or .NET IL assemblies into native executables, libraries, or `.wasm` modules. Release builds of `csharpc` are ReadyToRun-compiled, and compilation parallelizes parsing, binding, CFG construction, and LLVM code generation across `-j N` (`CSHARPC_THREADS`, default: CPU count) with thread-count-independent output ([ADR 0014](adr/0014-compile-time.md)). Pass `-v` to print per-phase wall/CPU times, allocations, and peak RSS.

| Stage | Role | Key Files | Output |
|---|---|---|---|
| **1. Front-end** | Roslyn parse/bind, source generators, IL decoding | `src/Csharpc/Frontend/` | Roslyn `ControlFlowGraph` IR + decoded IL |
| **2. Lowering** | Type layouts, vtables, statics, CFG/IL to IR | `src/Csharpc/CodeGen/` | In-memory LLVM 18 module |
| **3. LLVM** | Runtime LTO, IR verify, wasm passes, opt/codegen | `src/Csharpc/Llvm/`, `Wasm/`, `Driver/` | Partitioned `.o` / `.ll` / `.bc` |
| **4. Link** | Platform linker driver (`clang`), hardening, dSYM | `src/Csharpc/Driver/Toolchain.cs` | Native executable / library / `.wasm` |

## Pipeline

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

- **Parsing & defines:** Parses sources in parallel with `LanguageVersion.Preview`, defining `CSHARPC`, `-D` symbols, and standard `net11.0` defines (`TRACE`, `DEBUG`/`RELEASE`, `NET`, `NET11_0`, `NETCOREAPP`, `NET*_OR_GREATER`). For `.csproj` inputs, MSBuild's `AddImplicitDefineConstants` supplies exact `DefineConstants`.
- **Compilation setup:** Injects SDK-equivalent `<global-usings>.g.cs` (disable with `--no-implicit-usings`) and builds a `CSharpCompilation` (`OutputKind.ConsoleApplication`, nullable enabled, unsafe allowed). Roslyn errors halt compilation; `-W` prints warnings.
- **Reference vs. implementation resolution:** Overload resolution and binding run against `Microsoft.NETCore.App.Ref` (`ref/net11.0/` or bundled refs, falling back to `TRUSTED_PLATFORM_ASSEMBLIES`). Implementations resolve in priority order:
  1. `Intrinsics.cs` (LLVM intrinsics / `libm` / `csrt`),
  2. C# corelib (`CsharpcCoreLib.dll`),
  3. .NET Framework IL (`CsharpcUpstream.dll` sliced from `System.Private.CoreLib` + shared-framework assemblies loaded via `FrameworkIl`; [ADR 0013](adr/0013-framework-il.md), [ADR 0023](adr/0023-framework-il-first.md)).
- **Corelib caching:** `src/Csharpc/corelib` precompiles once per preprocessor-symbol set into `~/.cache/csharpc/corelib-<key>.dll` and lowers lazily from IL ([ADR 0015](adr/0015-corelib-il.md); `--corelib source` parses sources inline).
- **External IL inputs:** `-r X.dll`, `<Reference>`, and `PackageReference` assemblies are added as metadata references and lowered through the IL front-end.

### 1b. IL front-end (`src/Csharpc/Frontend/Il/`, `CodeGen/FunctionCodeGen.Il*.cs`)

Roslyn imports referenced DLLs with `MetadataImportOptions.All` (including private fields), giving source and IL types one layout, method table, and ABI ([ADR 0010](adr/0010-il-frontend.md)): source classes can subclass IL classes and call them directly.

```text
IL assembly
  |-- Roslyn metadata ref --> PE symbols --> ModuleCodeGen (vtables/ABI)
  |                                            | GetFunction queues body
  +-- SRM IlMethodBody (tokens -> Roslyn) --> FunctionCodeGen.EmitIl
                                                |-- arith/EH -> LLVM IR
                                                +-- calls/new -> IOp
```

- **Token resolution:** `IlAssemblySet` / `IlAssembly` load PE images (including ReadyToRun framework images), map `ISymbol.MetadataToken` to method bodies, and decode `TypeRef`/`MemberRef`/`TypeSpec`/`MethodSpec` into Roslyn symbols in the generic *definition's* context so `TypeSubstitution` monomorphizes IL identically to source.
- **Stack simulation & lowering:** `FunctionCodeGen.EmitIl` splits basic blocks at branch/region boundaries, tracks an evaluation stack of `IlEntry` values (`int32`/`int64`/`nint`/`F`/`object`/managed ptr/value), and spills across block edges into allocas. Arithmetic, branches, locals, and EH emit LLVM directly; calls, allocations, fields/properties, delegates, and array elements become synthetic `IOperation` nodes (`CodeGen/IlOperations.cs`) routed through `EmitValue`.
- **Exception regions & reachability:** Protected ranges lower to the same landing-pad + selector-routed `finally` model as source. Only reachable methods are lowered; uncompilable methods become aborting stubs (`CSLLVM0007` warning if unreachable via class-hierarchy analysis, error if reachable). `--dump-il` prints decoded IL bodies.

### 2. Lowering: ModuleCodeGen (`src/Csharpc/CodeGen/ModuleCodeGen.cs`)

`ModuleCodeGen.Generate()` runs whole-program emission, accumulating per-symbol errors via `Guard` so all diagnostics report together (`CSHARPC_TRACE=1` logs each lowered symbol):

1. Resolves the entry point (`Compilation.GetEntryPoint`; `CSLLVM0003` if missing) and collects all source types recursively through namespaces and nested types.
2. Lazily computes layouts, field offsets, instance sizes, vtable/interface slots, and method tables (`TypeMapper.cs`, `ModuleCodeGen.VTables.cs`, `ModuleCodeGen.MtNames.cs`); reference-type generics share canonical `__Canon` bodies by default ([ADR 0026](adr/0026-shared-generics.md)), while value-type generics monomorphize.
3. Lowers reachable method bodies, constructors, static constructors, accessors, and operators, then drains discovered local functions. Roslyn CFGs (`ModuleCodeGen.Cfgs.cs`) for queued instantiations build ahead on background threads ([ADR 0014](adr/0014-compile-time.md)).
4. Emits `__csharpc_static_init` for constant/corelib initializers whose timing is unobservable; other types receive lazy `.NET` guards ([03-lowering.md](03-lowering.md#static-initialization)).
5. Emits the native `main` shim (or `__managed__Main` / hosting exports).

### 3. Lowering: FunctionCodeGen (`src/Csharpc/CodeGen/FunctionCodeGen*.cs`)

One `FunctionCodeGen` instance lowers each CFG or IL body to LLVM basic blocks (details in [03-lowering.md](03-lowering.md)):

| File | Responsibility |
|---|---|
| `FunctionCodeGen.cs` | CFG walk, blocks, terminators, returns, captures, EH regions, storage helpers, runtime checks |
| `FunctionCodeGen.Expressions.cs` | Constants, lvalues, assignments, arithmetic/bitwise/logical operators, conversions |
| `FunctionCodeGen.Calls.cs` | Calls, virtual/interface dispatch, allocations, properties, arrays, strings, `throw`, patterns |
| `Intrinsics.cs` | Direct BCL mappings to LLVM intrinsics, `libm`, and `csrt_*` runtime calls |

### 4. LLVM

- **Verification & optimization:** `LlvmModule.Verify` validates emitted IR (invalid IR writes `<output>.invalid.ll` and exits with code `70`). `LlvmModule.RunPasses("default<O{n}>")` runs LLVM 18's new pass manager (`-O0` skips optimization except mandatory `CoroSplit`).
- **Targets:** `TargetMachine` (`src/Csharpc/Llvm/Llvm.cs`) targets the host or `--target` triple with PIC relocation (PIE executables; static on wasm) and emits `.o`, assembly, LLVM IR (`--emit llvm-ir`), or bitcode (`--emit llvm-bc`).
- **Parallel opt & codegen (`Driver/ParallelOptimize.cs`, `ParallelCodegen.cs`):** Large `-O1`–`-O3`/`-Os`/`-Oz` executables (excluding `-g` and wasm32) run whole-module pre-passes (devirtualization, `globaldce`, escape analysis), slice into up to 12 balanced partitions with small-function import (`ImportInstructions = 40`, `ImportDepth = 2`), and apply **tiered Hot/Cold optimization** (`PartitionTier.Hot` full pipeline; cold/startup/EH partitions run `ColdPipeline`; disable with `CSHARPC_OPT_TIERED=0`) across threads before linking ([ADR 0014](adr/0014-compile-time.md)). Smaller modules and `-O0` coroutine modules use `ParallelCodegen` (up to 8 partitions).
- **WebAssembly IR passes (`src/Csharpc/Wasm`):** `ExceptionLowering` rewrites `invoke`/`landingpad` into explicit `csrt_pending_exception` checks before optimization; `RootSpilling` spills live managed references across collecting calls onto the linear-memory stack after optimization ([ADR 0011](adr/0011-wasm32.md)).

### 5. Link (`src/Csharpc/Driver/Toolchain.cs`)

csharpc drives `clang --target=<triple> prog.o <runtime objects> -lm -o out` instead of invoking `ld` directly, letting `clang` supply platform CRT objects, libc, and target flags. Corelib builds define `CSHARPC_TARGET_LINUX`, `CSHARPC_TARGET_MACOS`, `CSHARPC_TARGET_WINDOWS`, or `CSHARPC_TARGET_WASI` from the target triple ([16-interop-io.md](16-interop-io.md)).

| Target | Triple / Driver | Linker Flags & Platform Notes |
|---|---|---|
| **Linux (glibc)** | host / `*-linux-gnu` | `lld` when available, `--gc-sections`, `--icf=safe`, packed RELR, `-s`, RELRO/BIND_NOW/noexecstack/separate-code (`4 KiB` on AArch64; [17-security.md](17-security.md)); `--static` adds `-static-pie` |
| **macOS (arm64)** | `arm64-apple-macosx<ver>` | `-isysroot` (`$SDKROOT`/`xcrun`), Apple `ld` (`CSHARPC_LD=lld` selects `ld64.lld`), `-dead_strip`, `-S -x`, `-U _name` for weak P/Invokes, `dsymutil` on `-g`; `--static` and x86-64 rejected |
| **Windows (x64)** | `x86_64-w64-windows-gnu` | LLVM-MinGW (`-fuse-ld=lld -rtlib=compiler-rt -unwindlib=libunwind -static --gc-sections --icf=safe -s`) using SEH unwind tables (`.pdata`/`.xdata`); links kernel32 + UCRT only (`win32.c` pthreads, `__USE_MINGW_ANSI_STDIO=0`), `-msvc` rejected |
| **WASI (wasm32)** | `wasm32-wasip1` | `$WASI_SDK_PATH` clang + `wasm-ld` (`--gc-sections --stack-first` 8 MiB stack `--strip-all`), exports `__main_argc_argv`, always links runtime bitcode; native shims via `--framework-native-path <dir>` ([ADR 0011](adr/0011-wasm32.md)) |

**Runtime LTO (`csrt`):** `src/runtime/*.c` ships as source next to the compiler. By default (`RuntimeLto`, disable with `--no-runtime-lto`), each C file compiles to bitcode (`clang -emit-llvm -c -O2 -std=c11`), merges into `${XDG_CACHE_HOME:-~/.cache}/csharpc/csrt-<hash>.bc` (keyed on sources, triple, clang path, hardening, sanitizers, GC, and EventPipe flags), and links into the program module before optimization so hot allocators/helpers inline across C/C#. `windows-shims/msvc_compat.c` compiles on demand only when linking Windows native shim archives.

## Roslyn's ControlFlowGraph is our MIR

Roslyn's `ControlFlowGraph.Create(syntax, semanticModel)` already lowers loops, `&&`/`||`, `?:`, `??`, `?.`, `switch`, `goto`, branch patterns, and initializers into `BasicBlock` entries with `Operations`, `BranchValue` + `ConditionKind`, `FallThroughSuccessor` semantics, and `ControlFlowRegion` scopes ([ADR 0003](adr/0003-roslyn-cfg-as-mir.md)).

<details>
<summary>Example: --dump-cfg output for Collatz(long)</summary>

```text
=== CFG Collatz(long)  [_CN7Program7<Main>$7CollatzEl]
  B0 (Entry) -> B1 (Regular)
  B1: SimpleAssignment (steps = 0) -> B2
  B2: branch-value: n != 1 [WhenFalse -> B8, else -> B3]
  B3: FlowCapture n; branch: n % 2 == 0 [WhenFalse -> B5, else -> B4]
  B4: FlowCapture n / 2 -> B6
  B5: FlowCapture 3 * n + 1 -> B6
  B6: ExpressionStatement (n = n % 2 == 0 ? n / 2 : 3 * n + 1) -> B7
  B7: ExpressionStatement (steps++) -> B2
  B8: branch-value: LocalReference steps [Return -> B9]
  B9 (Exit)
```

</details>

**Lowering (`FunctionCodeGen.LowerCfg`):** (1) queues `cfg.LocalFunctions`, (2) registers region locals (locals outside the graph read closure environments) and EH regions, (3) pre-scans lvalue captures, (4) creates `bb<ordinal>` blocks, and (5) emits operations and terminators (`br`, `ret`, `csrt_throw` + `unreachable`). Field initializers and static initializers lower as prologue CFGs branching to a continuation block.

### Flow captures and lvalue captures

Roslyn spills cross-block intermediates into flow captures (`IFlowCaptureOperation` / `IFlowCaptureReferenceOperation`), which csharpc backs with entry-block `alloca` slots so LLVM `mem2reg` builds phi nodes. Because Roslyn evaluates assignment LHS before RHS (capturing `n` itself in B3 before the ternary branch in `Collatz`), snapshotting `n`'s *value* in a temporary loses writes. `FunctionCodeGen.FindLvalueCaptures` pre-scans the CFG for capture IDs used as assignment/compound/`++`/`--` targets or `ref`/`out` arguments and stores an **address** (`AddressOf`) for lvalue captures while snapshotting rvalue captures by value.

## Module conventions & LLVM bindings

- **Closed-world internal linkage:** Every function, method table, and static except `main` (and explicit hosting exports) is `internal` ([ADR 0006](adr/0006-closed-world-compilation.md)), allowing `fastcc`, cross-module inlining, and dead-code stripping.
- **`nounwind` & runtime declarations:** Only non-throwing runtime helpers (`ModuleCodeGen.RuntimeMayThrow`) carry `nounwind`; `csrt_throw*` are `noreturn cold`. Runtime calls (`src/runtime/csrt.h`), LLVM intrinsics, and `libm` functions declare lazily via `ModuleCodeGen.Runtime`.
- **Bindings (`src/Csharpc/Llvm/`):** `Native.cs` wraps the LLVM C API via hand-written `[LibraryImport]` and blittable `readonly record struct` handles, probing `$CSHARPC_LIBLLVM` then LLVM 18/19/20 sonames ([ADR 0002](adr/0002-llvm-c-api-via-libraryimport.md)). `Llvm.cs` (`LlvmContext`, `LlvmModule`, `TargetMachine`, C# 14 extensions) and `IrBuilder.cs` wrap raw refs. Because release `libLLVM` omits assertions, debug API misuse with `gdb -batch -ex run -ex bt --args dotnet csharpc.dll ...` and `CSHARPC_TRACE=1` ([07-spike-log.md](07-spike-log.md)).

## Diagnostics

| Id | Meaning |
|---|---|
| Roslyn `CSxxxx` | Standard C# compiler errors and warnings |
| `CSLLVM0001` | Valid C# construct not yet supported by csharpc |
| `CSLLVM0002` | Unimplemented BCL member (`has no implementation in the csharpc runtime yet`) |
| `CSLLVM0003` | Missing entry point |
| `CSLLVM0004` | Internal lowering exception caught per symbol by `Guard` |
| `CSLLVM0005` | Invalid or unsupported P/Invoke or native-interop declaration |
| `CSLLVM0006` (warn) | Known runtime semantic delta (missing corelib frames in `StackTrace`; IL `tail.` lowered as normal call; [ADR 0012](adr/0012-stack-traces.md)) |
| `CSLLVM0007` (warn) | Uncompilable IL method unreachable by CHA, replaced with aborting stub ([ADR 0010](adr/0010-il-frontend.md)) |
| `CSLLVM0008` (warn) | Reachable framework boundary method explicitly stubbed in `ModuleCodeGen.Il.cs` |
| `CSLLVM0010` | `--allow-unsupported`: error if entry point fails, warning + `NotSupportedException` stub otherwise ([13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)) |
| `CSLLVM0011` | Invalid `[UnmanagedCallersOnly(EntryPoint)]` export (duplicate, reserved symbol, instance/generic; [04-runtime.md](04-runtime.md#native-hosting)) |
| `CSLLVM9999` / exit `70` | Internal compiler error (driver failure or invalid LLVM IR written to `<output>.invalid.ll`) |
