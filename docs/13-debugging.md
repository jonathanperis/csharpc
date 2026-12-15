# 13 — Debugging native C# (DWARF debug info)

`csharpc -g` emits DWARF 4 debug info for C# line breakpoints, stack traces, and local inspection in `gdb` or `lldb`, alongside runtime throw/GC tracing and `--allow-unsupported` for porting large apps.

**At a Glance**

| | |
|---|---|
| **What it gives you** | C# source-level DWARF (`-g`), portable PDB lowering for `.dll` inputs, `gdb`/`lldb` pretty-printers, throw/GC profiling, and `--allow-unsupported` stubs |
| **Key files in `src/`** | [`CodeGen/DebugInfo.cs`](../src/Csharpc/CodeGen/DebugInfo.cs), [`CodeGen/DebugInfo.Il.cs`](../src/Csharpc/CodeGen/DebugInfo.Il.cs), [`Llvm/NativeDebugInfo.cs`](../src/Csharpc/Llvm/NativeDebugInfo.cs), [`tools/gdb/csharpc.py`](../tools/gdb/csharpc.py), [`tools/lldb/csharpc.py`](../tools/lldb/csharpc.py) |
| **Primary commands** | `csharpc -g -O0 app.cs -o app` and `gdb -ex "source tools/gdb/csharpc.py" ./app` |

## Quick Debug Workflow

```sh
csharpc -g -O0 app.cs -o app          # best stepping and local visibility
csharpc -g app.cs -o app              # -O2 with line tables (preserves inlined frames)
csharpc -O0 -g MyApp.csproj           # project builds work identically
dotnet build -p:UseCsharpc=true       # Csharpc.Sdk Debug configuration uses -O0 -g
```

Load `tools/gdb/csharpc.py` in `gdb` (or `command script import tools/lldb/csharpc.py` in `lldb`) for string and array formatting:

```text
(gdb) source tools/gdb/csharpc.py
(gdb) break app.cs:10
(gdb) run
Breakpoint 1, Program.<Main>$.Fib(int) (n=6) at app.cs:10
10	    if (n < 2) return n;
(gdb) bt
#0  Program.<Main>$.Fib(int) (n=6) at app.cs:10
#1  0x... in Program.<Main>$(string [] *) (args=string [], Length = 0) at app.cs:4
#2  0x... in main ()
(gdb) info locals
label = "fib total"
(gdb) print *shape
$1 = {__mt = 0x... <_CN6Circle2MTE>, Radius = 2.5}
```

## What Is Emitted

`-g` changes **only debug metadata**: `.text` across `benchmarks/programs` at `-O2` is byte-identical with and without `-g`, and binary size grows by `0–4 KiB`.

| DWARF Element | Behavior |
|---|---|
| **Compile unit** | One per program; `DW_LANG_C_plus_plus` (gives `a->b` and `*p` debugger syntax), DWARF v4 (`gdb` ignores LLVM's DWARF 5 `.debug_names`) |
| **Functions** | `DISubprogram` per lowered method (`Program.Fib`, `<lambda>`) without `DW_AT_linkage_name` (avoids bad Itanium demangling of `_CN...`); `main` gets an artificial subprogram so inlined frames keep line info |
| **Line table** | Updated per `IOperation` syntax start via `FunctionCodeGen.WithLocation`; `-O2` retains `inlinedAt` chains |
| **Variables** | `dbg.declare` on entry-block allocas (promoted to `dbg.value` at `-O2`), `dbg.value` for `this`; unnamed/`<...>` compiler temporaries omitted |
| **Types** | Primitives, `string` (`{ __mt, Length, chars[] }`), `T[]` (`{ __mt, Length, data[] }`), classes (fields at `ClassLayout` offsets), structs, enums, auto-property backing fields under property names |

### From the assembly's PDB

`csharpc -g app.dll` and referenced `.dll` libraries read debug metadata from embedded or adjacent portable PDBs (`src/Csharpc/CodeGen/DebugInfo.Il.cs`): `DISubprogram` names, sequence-point line tables (including `#line` lexical blocks), parameter/`this` descriptors, and PDB local names. Assemblies without a PDB, the precompiled corelib, framework assemblies, and Windows PDBs compile without debug info.

<details><summary>Testing, LLVM coroutine DWARF notes, and debugger limitations</summary>

- **Tests:** `tests/debuginfo.sh` runs `gdb` batch checks on `tests/debuginfo/app.cs` and PDB-backed IL apps (`tests/debuginfo/il`) at `-O0` and `-O2`; `CSHARPC_FLAGS=-g tests/run.sh --all-opts` runs the differential suite with `-g`.
- **Coroutines:** LLVM 18's `CoroSplit` (`buildFrameDebugInfo`) dereferences the coroutine promise alloca when debug info is present, so `-g` passes a 1-byte dummy promise to `llvm.coro.id` in async/iterator methods.
- **Current debugger limits:** No lexical-block scopes (all locals are function-scoped); no `DW_TAG_enumeration_type` (enums print as integers); `Nullable<T>`, tuples, `Span<T>`, `decimal`, delegate targets, closure environments, and static fields are omitted; partial-class field initializers report lines in the constructor's file; expression evaluation uses C++ syntax (`shape->Radius`).

</details>

## Profiling & Throw Tracing

- **`--no-strip`:** Retains symbol names (`_CN...` managed symbols and C runtime names) in optimized builds for `perf record` / `perf report`.
- **`CSRT_TRACE_THROWS=1`:** Prints every thrown exception (`ToString()` + stack return address offsets) to stderr, including swallowed exceptions, without changing stdout or exit code.
- **`CSRT_GC_STATS=1`:** Prints GC pause times, counts, total allocations, and peak heap on exit; add `CSHARPC_RUNTIME_CFLAGS=-DCSRT_ALLOC_PROFILE` to report top 40 freed types by bytes.
- **TechEmpower CI profiling:** `PROFILE=1` in `benchmarks/techempower/harness.py` captures `perf`, annotated hotspots, and allocation profiles alongside NativeAOT.

## Porting a large app: `--allow-unsupported`

Large apps often fail compilation on cold error paths before anything links. `--allow-unsupported` (MSBuild: `-p:CsharpcAllowUnsupported=true`) turns method-body lowering failures into warnings and links `NotSupportedException`-throwing stubs so you can run the app and see which gaps actually execute:

```text
$ csharpc App.csproj --allow-unsupported -o out/
Program.cs(11,9): warning CSLLVM0001: not supported by csharpc yet: RuntimeHelpers.RunClassConstructor with a handle that is not typeof(X).TypeHandle
csharpc: warning : 1 construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): the program may throw NotSupportedException at run time
```

- **Method-level stubs:** Failing methods, lambdas, or local functions compile to stubs throwing `NotSupportedException` with the diagnostic text when entered; partially lowered functions or filters are repaired and warned as `CSLLVM0010`.
- **Entry-point guard:** Refuses the link (`CSLLVM0010` error) if the entry point itself fails; move unsupported calls into helper methods.
- **Finding swallowed stubs:** Pair with `CSRT_TRACE_THROWS=1` when application error handlers catch `NotSupportedException`.
- **Limits (porting aid only):** Never on by default and never implied by `PublishAot`/`PublishCsharpc`; failure occurs at method/async-call entry rather than the unsupported statement; type-layout, method-table, and `dynamic` site errors remain hard errors; unreachable `CSLLVM0007` and `CSLLVM0008` stubs stay active.
