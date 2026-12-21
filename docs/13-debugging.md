# 13 — Debugging native C# (DWARF debug info)

`csharpc -g` emits DWARF 4 debug info for C# line breakpoints, stack traces, and local inspection in `gdb` or `lldb`, paired with throw/GC tracing and `--allow-unsupported` porting stubs.

**At a Glance:** DWARF for source & PDB-backed IL ([`DebugInfo.cs`](../src/Csharpc/CodeGen/DebugInfo.cs), [`DebugInfo.Il.cs`](../src/Csharpc/CodeGen/DebugInfo.Il.cs), [`tools/gdb/csharpc.py`](../tools/gdb/csharpc.py), [`tools/lldb/csharpc.py`](../tools/lldb/csharpc.py)) — run `csharpc -g -O0 app.cs -o app && gdb -ex "source tools/gdb/csharpc.py" ./app`.

## Quick Debug Workflow

```sh
csharpc -g -O0 app.cs -o app          # best stepping and local inspection (-g at -O2 keeps inlined frames)
csharpc -O0 -g MyApp.csproj           # project builds (Csharpc.Sdk Debug uses -O0 -g)
```

Load the pretty-printers for `string`, `T[]`, `Span<T>` / `ReadOnlySpan<T>`, `List<T>`, `Nullable<T>`, and `decimal` (`break app.cs:10`, `bt`, `info locals`, `print *shape`):

```sh
gdb -ex "source /path/to/csharpc/tools/gdb/csharpc.py" ./app
lldb -o "command script import /path/to/csharpc/tools/lldb/csharpc.py" ./app
```

### Using Bundled Pretty-Printers (No Repo Clone Required)

Every release archive, build output, and RID tool package ships both scripts next to the `csharpc` executable:

- Release archive: `<extract-dir>/tools/gdb/csharpc.py` and `<extract-dir>/tools/lldb/csharpc.py`
- `dotnet tool install -g csharpc`: inside the installed RID tool directory (locate via `dirname "$(readlink -f "$(command -v csharpc)")"`, under `tools/gdb/csharpc.py` and `tools/lldb/csharpc.py`)

Load them automatically in every debugger session:

```sh
# ~/.gdbinit
source /path/to/csharpc/tools/gdb/csharpc.py
```

```sh
# ~/.lldbinit
command script import /path/to/csharpc/tools/lldb/csharpc.py
```

### Editor / DAP Setup (FOSS Debuggers)

#### Neovim (`nvim-dap`)

```lua
local dap = require("dap")
local csharpc_dir = "/path/to/csharpc" -- archive dir or `dirname $(readlink -f $(command -v csharpc))`

-- Option A: native GDB DAP (GDB 14+)
dap.adapters.gdb = {
  type = "executable",
  command = "gdb",
  args = { "--interpreter=dap", "--eval-command", "source " .. csharpc_dir .. "/tools/gdb/csharpc.py" },
}

-- Option B: codelldb
dap.adapters.codelldb = {
  type = "server",
  port = "${port}",
  executable = { command = "codelldb", args = { "--port", "${port}" } },
}

dap.configurations.cs = {
  {
    name = "Launch csharpc (gdb)",
    type = "gdb",
    request = "launch",
    program = function() return vim.fn.input("Executable: ", vim.fn.getcwd() .. "/", "file") end,
    cwd = "${workspaceFolder}",
    stopAtBeginningOfMainSubprogram = false,
  },
  {
    name = "Launch csharpc (codelldb)",
    type = "codelldb",
    request = "launch",
    program = function() return vim.fn.input("Executable: ", vim.fn.getcwd() .. "/", "file") end,
    cwd = "${workspaceFolder}",
    initCommands = { "command script import " .. csharpc_dir .. "/tools/lldb/csharpc.py" },
  },
}
```

#### Zed (`.zed/debug.json`)

```json
[
  {
    "label": "Debug csharpc binary (CodeLLDB)",
    "adapter": "CodeLLDB",
    "request": "launch",
    "program": "$ZED_WORKTREE_ROOT/bin/app",
    "cwd": "$ZED_WORKTREE_ROOT",
    "initCommands": [
      "command script import /path/to/csharpc/tools/lldb/csharpc.py"
    ]
  }
]
```

#### VS Code (`CodeLLDB`, `.vscode/launch.json`)

```json
{
  "version": "0.2.0",
  "configurations": [
    {
      "type": "lldb",
      "request": "launch",
      "name": "Debug csharpc binary",
      "program": "${workspaceFolder}/bin/app",
      "cwd": "${workspaceFolder}",
      "initCommands": [
        "command script import /path/to/csharpc/tools/lldb/csharpc.py"
      ]
    }
  ]
}
```

## What Is Emitted

`-g` changes **only debug metadata**: `.text` at `-O2` stays byte-identical (`0–4 KiB` binary growth).

| DWARF Element | Behavior |
|---|---|
| **Compile unit & Functions** | DWARF v4 with `DW_LANG_C_plus_plus` (`a->b` / `*p` syntax); `DISubprogram` per method (`Program.Fib`, `<lambda>`) without `DW_AT_linkage_name`; artificial subprogram on `main` preserves inlined lines |
| **Line table & Variables** | Per-`IOperation` syntax start (`WithLocation`, keeps `inlinedAt` at `-O2`); `dbg.declare` on entry-block `alloca` slots + `dbg.value` on `this` (unnamed/`<...>` temps omitted) |
| **Types** | Primitives, enums (`DW_TAG_enumeration_type` with named enumerators), `string`, `T[]`, `Span<T>` / `ReadOnlySpan<T>`, `Nullable<T>`, named `ValueTuple` (including `ValueTuple<T1>`), `decimal`, classes (`ClassLayout` field offsets, including mapped BCL classes such as `List<T>`), structs, auto-property backing fields (`tests/debuginfo.sh` runs `gdb` on Linux, `lldb` on macOS, and Python formatter tests everywhere) |
| **Closures & Statics** | Outer `__env` and captured locals via `dbg.declare`; incoming lambda `%env` and 1/2/4/8-byte captures via `DW_OP_plus_uconst` + `DW_OP_deref_size` + `DW_OP_stack_value`; non-`[ThreadStatic]` source static fields via `DIGlobalVariableExpression` |

### From the assembly's PDB

`csharpc -g app.dll` and referenced `.dll` libraries read `DISubprogram` names, sequence points (`#line` included), parameter/`this` metadata, and local names from embedded or adjacent portable PDBs (`DebugInfo.Il.cs`). Assemblies without a PDB, precompiled corelib, framework assemblies, and Windows PDBs compile without debug info.

<details><summary>LLVM coroutine DWARF notes & current debugger limits</summary>

- **Coroutines:** `-g` passes a 1-byte dummy promise to `llvm.coro.id` so LLVM 18 `CoroSplit` does not dereference missing promise allocas.
- **Limits:** Function-scoped locals only; inside-lambda capture expressions currently cover 1/2/4/8-byte scalar/reference/enum/pointer captures (larger value-type captures remain visible through `*__env`); `[ThreadStatic]` fields and delegate targets are omitted; partial-class field initializers report constructor file lines; expression syntax is C++ (`shape->Radius`).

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
