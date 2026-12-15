# 13 — Debugging native C# (DWARF debug info)

`csharpc -g` emits DWARF 4 debug info for C# line breakpoints, stack traces, and local inspection in `gdb` or `lldb`, paired with throw/GC tracing and `--allow-unsupported` porting stubs.

**At a Glance:** DWARF for source & PDB-backed IL ([`DebugInfo.cs`](../src/Csharpc/CodeGen/DebugInfo.cs), [`DebugInfo.Il.cs`](../src/Csharpc/CodeGen/DebugInfo.Il.cs), [`tools/gdb/csharpc.py`](../tools/gdb/csharpc.py), [`tools/lldb/csharpc.py`](../tools/lldb/csharpc.py)) — run `csharpc -g -O0 app.cs -o app && gdb -ex "source tools/gdb/csharpc.py" ./app`.

## Quick Debug Workflow

```sh
csharpc -g -O0 app.cs -o app          # best stepping and local inspection (-g at -O2 keeps inlined frames)
csharpc -O0 -g MyApp.csproj           # project builds (Csharpc.Sdk Debug uses -O0 -g)
```

Load `tools/gdb/csharpc.py` in `gdb` (or `command script import tools/lldb/csharpc.py` in `lldb`) for string/array pretty-printing (`break app.cs:10`, `bt`, `info locals`, `print *shape`).

## What Is Emitted

`-g` changes **only debug metadata**: `.text` at `-O2` stays byte-identical (`0–4 KiB` binary growth).

| DWARF Element | Behavior |
|---|---|
| **Compile unit & Functions** | DWARF v4 with `DW_LANG_C_plus_plus` (`a->b` / `*p` syntax); `DISubprogram` per method (`Program.Fib`, `<lambda>`) without `DW_AT_linkage_name`; artificial subprogram on `main` preserves inlined lines |
| **Line table & Variables** | Per-`IOperation` syntax start (`WithLocation`, keeps `inlinedAt` at `-O2`); `dbg.declare` on entry-block `alloca` slots + `dbg.value` on `this` (unnamed/`<...>` temps omitted) |
| **Types** | Primitives, `string`, `T[]`, classes (`ClassLayout` field offsets), structs, enums, auto-property backing fields (`tests/debuginfo.sh` & `CSHARPC_FLAGS=-g tests/run.sh --all-opts` verify `-O0`/`-O2`) |

### From the assembly's PDB

`csharpc -g app.dll` and referenced `.dll` libraries read `DISubprogram` names, sequence points (`#line` included), parameter/`this` metadata, and local names from embedded or adjacent portable PDBs (`DebugInfo.Il.cs`). Assemblies without a PDB, precompiled corelib, framework assemblies, and Windows PDBs compile without debug info.

<details><summary>LLVM coroutine DWARF notes & current debugger limits</summary>

- **Coroutines:** `-g` passes a 1-byte dummy promise to `llvm.coro.id` so LLVM 18 `CoroSplit` does not dereference missing promise allocas.
- **Limits:** Function-scoped locals only; enums print as integers; `Nullable<T>`, tuples, `Span<T>`, `decimal`, delegate targets, closure environments, and static fields are omitted; partial-class field initializers report constructor file lines; expression syntax is C++ (`shape->Radius`).

</details>

## Profiling & Throw Tracing

- **`--no-strip`:** Keeps `_CN...` and C symbol names in release builds for `perf record` / `perf report`.
- **`CSRT_TRACE_THROWS=1` / `CSRT_GC_STATS=1`:** Prints every thrown exception (`ToString()` + stack offsets) or exit GC totals (`CSHARPC_RUNTIME_CFLAGS=-DCSRT_ALLOC_PROFILE` adds top 40 freed types; `PROFILE=1` in TechEmpower harness captures `perf` + alloc profiles).

## Porting a large app: `--allow-unsupported`

`--allow-unsupported` (MSBuild: `-p:CsharpcAllowUnsupported=true`) turns method-body lowering failures into warnings and links `NotSupportedException`-throwing stubs so cold unimplemented paths do not block startup:

```text
$ csharpc App.csproj --allow-unsupported -o out/
Program.cs(11,9): warning CSLLVM0001: not supported by csharpc yet: ...
csharpc: warning : 1 construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): the program may throw NotSupportedException at run time
```

- Failing methods/lambdas throw `NotSupportedException` at entry (partially lowered functions repair to `CSLLVM0010` warnings); entry-point failures remain `CSLLVM0010` link errors.
- Pair with `CSRT_TRACE_THROWS=1` to catch swallowed stubs; never implied by `PublishAot`/`PublishCsharpc`; type-layout, method-table, and `dynamic` errors remain hard errors alongside unreachable `CSLLVM0007`/`CSLLVM0008` stubs.
