# Debugging with GDB, LLDB & Editors

Passing `-g` to `csharpc` emits DWARF 4 debug info so you can set breakpoints on C# lines, walk managed stack traces, and inspect locals in `gdb`, `lldb`, or any DAP-compatible editor.

## Compile for debugging

For the cleanest stepping and variable inspection, compile with `-g -O0`. You can also pass `-g` with `-O2`, which keeps inlined frames in the line table without altering generated machine code (`.text` stays byte-identical, with only `0–4 KiB` of metadata added).

```bash
csharpc -g -O0 app.cs -o app
csharpc -g -O0 MyApp.csproj
```

`Csharpc.Sdk` automatically passes `-O0 -g` for `Debug` builds.

## Load the pretty-printers

`csharpc` ships Python pretty-printers for `string`, `T[]`, `Span<T>`, `ReadOnlySpan<T>`, `List<T>`, `Nullable<T>`, and `decimal`. Once loaded, standard commands like `break app.cs:10`, `bt`, `info locals`, and `print *shape` display readable C# values.

Load them for a single session:

```bash
gdb -ex "source /path/to/csharpc/tools/gdb/csharpc.py" ./app
lldb -o "command script import /path/to/csharpc/tools/lldb/csharpc.py" ./app
```

Release archives and `dotnet tool install -g csharpc` place both scripts right beside the compiler under `tools/gdb/csharpc.py` and `tools/lldb/csharpc.py`. You can locate them with `dirname "$(readlink -f "$(command -v csharpc)")"`, then auto-load them in your debugger config:

```sh
# ~/.gdbinit
source /path/to/csharpc/tools/gdb/csharpc.py
```

```sh
# ~/.lldbinit
command script import /path/to/csharpc/tools/lldb/csharpc.py
```

## Editor and DAP setup

### Neovim (`nvim-dap`)

You can use either GDB 14+'s native DAP interpreter or `codelldb`:

```lua
local dap = require("dap")
local csharpc_dir = "/path/to/csharpc" -- extract dir or `dirname $(readlink -f $(command -v csharpc))`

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

### Zed (`.zed/debug.json`)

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

### VS Code (`CodeLLDB`, `.vscode/launch.json`)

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

## What DWARF 4 emits

| Debug element | Behaviour |
|---|---|
| **Compile unit & functions** | Emits DWARF v4 with `DW_LANG_C_plus_plus` (so expressions use C++ pointer syntax like `shape->Radius` or `*p`). Each method gets a `DISubprogram` (`Program.Fib`, `<lambda>`) without `DW_AT_linkage_name`, and `main` gets an artificial subprogram so inlined source lines are preserved. |
| **Line table & locals** | Maps each `IOperation` to its syntax start location and keeps `inlinedAt` chains at `-O2`. Uses `dbg.declare` on entry-block `alloca` slots and `dbg.value` on `this`, omitting unnamed or `<...>` compiler temporaries. |
| **Types** | Covers primitives, enums (with named enumerators), `string`, `T[]`, `Span<T>`, `ReadOnlySpan<T>`, `Nullable<T>`, named `ValueTuple` (including single-element `ValueTuple<T1>`), `decimal`, classes (including `List<T>`), structs, and auto-property backing fields. |
| **Closures & statics** | Emits the outer `__env` and captured locals via `dbg.declare`. Incoming lambda `%env` pointers and 1/2/4/8-byte captures use `DW_OP_plus_uconst`, `DW_OP_deref_size`, and `DW_OP_stack_value`. Non-`[ThreadStatic]` source static fields emit `DIGlobalVariableExpression`. |

### Debugging precompiled `.dll` assemblies (portable PDBs)

When you run `csharpc -g app.dll`, `csharpc` reads `DISubprogram` names, sequence points (including `#line`), parameter and `this` metadata, and local variable names from embedded or adjacent **portable PDBs** for both `app.dll` and referenced `.dll` libraries. Assemblies without a PDB, the precompiled corelib, framework assemblies, and legacy Windows PDBs compile cleanly without debug info.

### Known debug-info limits

- Local variables are function-scoped rather than block-scoped.
- Direct lambda capture expressions cover 1-, 2-, 4-, and 8-byte captures; larger structs can still be inspected through `*__env`.
- `[ThreadStatic]` fields and delegate targets are omitted.
- Field initializers on partial classes may report constructor lines.
- Async and iterator coroutines pass a 1-byte dummy promise to `llvm.coro.id` when `-g` is enabled so LLVM's `CoroSplit` never dereferences a missing promise slot.
- Watch and print expressions use C++ syntax (for example `shape->Radius`).

## Quick troubleshooting

| Symptom | First command |
|---|---|
| `CSLLVM0001` / `CSLLVM0002` | Check [Capabilities](capabilities.md); pass `--allow-unsupported` temporarily to discover the full list while porting. |
| Exit code `70` (invalid LLVM IR) | Inspect `<output>.invalid.ll` and re-run with `CSHARPC_TRACE=1` to pinpoint the lowered symbol. |
| Crash inside `libLLVM` | System `libLLVM` ships without assertions — run under `gdb` with `CSHARPC_TRACE=1` and `--emit llvm-ir`. |
| Unexpected binary size growth | Run with `CSHARPC_WHY_LOWERED=<substring>` to print the reference chain pulling that symbol in. |
| GC pause spike or suspected leak | Set `CSRT_GC_STATS=1` on exit, or `CSRT_GC_STRESS=1` to surface missing roots immediately. |

## Profiling and throw tracing

- **Keep release symbols (`--no-strip`):** Preserves managed `_CN...` and C runtime symbol names in `-O2` binaries so `perf record` and `perf report` produce readable flame graphs.
- **Trace thrown exceptions (`CSRT_TRACE_THROWS=1`):** Prints every thrown exception's `ToString()` output and return addresses as it happens.
- **Inspect GC and allocations (`CSRT_GC_STATS=1`):** Prints collection counts, pause times, and peak heap usage on exit. Building the runtime with `CSHARPC_RUNTIME_CFLAGS=-DCSRT_ALLOC_PROFILE` adds a summary of the top 40 allocated/freed types. In the TechEmpower harness, `PROFILE=1` captures both `perf` data and allocation profiles.

## Porting a large app: `--allow-unsupported`

When bringing a large existing codebase onto `csharpc`, one cold unimplemented code path should not stop you from running the rest of the app. Passing `--allow-unsupported` (or `-p:CsharpcAllowUnsupported=true` under MSBuild) turns method-body lowering failures into warnings and links stub methods that throw `NotSupportedException` if called:

```text
$ csharpc App.csproj --allow-unsupported -o out/
Program.cs(11,9): warning CSLLVM0001: not supported by csharpc yet: ...
csharpc: warning : 1 construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): the program may throw NotSupportedException at run time
```

A few things to keep in mind when using it:

- Failing methods and lambdas throw `NotSupportedException` immediately on entry. Partially lowered functions are repaired and reported with `CSLLVM0010` warnings, while entry-point failures remain hard `CSLLVM0010` link errors.
- Pair `--allow-unsupported` with `CSRT_TRACE_THROWS=1` at run time so swallowed exceptions do not hide which stub executed.
- `PublishAot` and `PublishCsharpc` never turn `--allow-unsupported` on automatically — treat it purely as a porting aid.
- Type-layout, method-table, and `dynamic` errors remain hard compile errors alongside unreachable `CSLLVM0007`/`CSLLVM0008` stubs.
