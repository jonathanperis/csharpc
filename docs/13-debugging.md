# 13 — Debugging native C# (DWARF debug info)

`csharpc -g` emits DWARF debug info, so the native executables can be debugged at the C# source
level with gdb or lldb: breakpoints by `file.cs:line`, stepping through C# statements, C# names in
backtraces, and locals/parameters/fields in the debugger.

```sh
csharpc -g -O0 app.cs -o app          # best debugging experience
csharpc -g app.cs -o app              # -O2 with debug info (line tables survive inlining)
csharpc -O0 -g MyApp.csproj          # project builds work the same way
dotnet build -p:UseCsharpc=true       # the SDK integration builds Debug as -O0 -g
```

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
(gdb) up
(gdb) info locals
shape = 0x7c4a61381010
total = 0
i = 1
label = "fib total"
(gdb) print *shape
$1 = {__mt = 0x... <_CN6Circle2MTE>, Radius = 2.5}
```

For lldb: `command script import tools/lldb/csharpc.py` (string summaries).

## What is emitted

Implementation: `src/Csharpc/CodeGen/DebugInfo.cs` (a wrapper over LLVM's `DIBuilder` C API,
bindings in `src/Csharpc/Llvm/NativeDebugInfo.cs`), plus small hooks in `FunctionCodeGen`.

| | |
|---|---|
| Compile unit | one per program; producer `csharpc`; language `DW_LANG_C_plus_plus` — DWARF has no code for C#, and C++ gives debuggers the right expression syntax for `a->b`, `*p`, member access. DWARF version 4 (gdb ignores the `.debug_names` index LLVM generates for DWARF 5). |
| Functions | every function lowered from C# gets a `DISubprogram` named like the C# member: `Program.Fib`, `Circle.Area`, `Program.<Main>$.Square` for local functions, `<lambda>` for lambdas. No `DW_AT_linkage_name`: debuggers would try to demangle our `_CN…` symbols (they aren't Itanium) into garbage. The native `main` shim gets an artificial subprogram so code inlined into it (at -O2, usually `Main` itself) keeps its line info. Other synthesized code (method tables, thunks, static-init) has no debug info. |
| Line table | as each Roslyn `IOperation` is lowered (`FunctionCodeGen.WithLocation`), the builder's current debug location is set to the operation's syntax start (line + column). Every instruction in a described function therefore has a location — the LLVM verifier requires that for inlinable calls. At -O2 LLVM keeps `inlinedAt` chains, so `bt` shows inlined C# frames. |
| Variables | locals and parameters: `dbg.declare` on their entry-block allocas (mem2reg/SROA turn them into `dbg.value`s at -O2). `this`: `dbg.value` on the incoming argument (artificial, object pointer). Compiler temporaries (unnamed or `<…>` names) are skipped. |
| Types | primitives as DWARF base types (`char` is UTF-16, `bool` 8 bits); `string` → pointer to `System.String { __mt, Length, chars[] }`; `T[]` → pointer to `T[] { __mt, Length, data[] }`; classes → pointer to a struct with `__mt` and all instance fields at their real offsets (from `ClassLayout`; self-referential classes go through a replaceable placeholder); structs → by-value struct; enums → their underlying type; other reference types → pointer to `System.Object { __mt }`. Auto-property backing fields are shown under the property's name. Not described yet: `Nullable<T>`, tuples, spans, decimal (such variables are omitted). |

`-g` changes **only** metadata: the `.text` of every `benchmarks/programs` binary is byte-identical with
and without `-g` at -O2 (checked with `objcopy --only-section=.text` + `cmp`). Binary size grows by
0–4 KiB for those programs.

### From the assembly's PDB

`csharpc -g app.dll` (the program as IL) and libraries consumed as DLLs take their debug info from the
assembly's portable PDB — the one embedded in the DLL or the `.pdb` beside it (`src/Csharpc/CodeGen/DebugInfo.Il.cs`).
For each method with sequence points: a `DISubprogram` named like the source path's (`DebugLib.Counter.Add`), the
document and line of its first sequence point, a location for every IL instruction (the sequence point in
effect at its offset; hidden points give line 0; `#line` files get a lexical block file), parameters and `this`
from the metadata and locals under the PDB's names. Types are described as for source. Assemblies without
a PDB, the precompiled corelib, framework assemblies and Windows PDBs get none (the code still compiles).
`tests/debuginfo.sh` drives gdb on `tests/debuginfo/il` (an app with a portable PDB referencing a library with an
embedded one) at -O0 and -O2.

### Coroutines

LLVM 18's coroutine frame builder (`CoroSplit` → `buildFrameDebugInfo`) dereferences the coroutine's
promise alloca when the function has debug info, so with `-g` async methods and iterators pass a
1-byte dummy promise to `llvm.coro.id` (clang always has a real promise). This only changes the
frame layout of `-g` builds.

## Testing

- `tests/debuginfo.sh` — compiles `tests/debuginfo/app.cs` with `-g` at -O0 and -O2 and drives gdb in
  batch mode: breakpoint by line, arguments, locals, string pretty-printing, fields through `this`,
  C# names in backtraces, inlined frames at -O2; then the same for a program and library compiled from
  their DLLs, with lines from the PDBs (`tests/debuginfo/il`).
- `CSHARPC_FLAGS=-g tests/run.sh --all-opts` — the whole differential suite with debug info (every
  sample must still pass the LLVM verifier and produce identical output).

## Profiling

- `--no-strip` keeps the symbols in a release build, for `perf record` / `perf report`. The program's
  functions appear under their mangled names (`_CN…`); the runtime's under their C names.
- `CSRT_TRACE_THROWS=1` prints every exception to stderr as it is thrown, caught ones included: its `ToString()` and the
  native return addresses on the stack, as offsets from the executable's load address (`nm` of an unstripped build, or a linker
  map with `-Wl,-Map`, names them). It finds the exception a program swallows (a callback's `IAsyncResult` nobody ends, an error
  reporter that fails itself) without a debugger; stdout and the exit status are unchanged (#295).
- `CSRT_GC_STATS=1` prints the collector's totals at exit (collections, pause time, bytes allocated,
  peak heap). A runtime built with `CSHARPC_RUNTIME_CFLAGS=-DCSRT_ALLOC_PROFILE` (extra C flags for the
  runtime, part of its cache key) also prints the objects collections freed, by type, top 40 by bytes:
  what the program allocates and drops, without touching the allocation fast path.
- The TechEmpower workflow's `profile` input does all of this on CI (benchmarks/techempower/harness.py,
  `PROFILE=1`, the levels in `PROFILE_SCENARIOS`): perf profiles, annotated hot functions and the
  allocation profile of the server under load (`<build>.<test>-<level>.perf.txt` / `.annotate.txt` in
  the measure job's artifact), next to NativeAOT's profiles.

## Porting a large app: `--allow-unsupported`

A large application's first compile can end in hundreds of "not supported by csharpc yet" errors, most of them on paths the
app never takes at startup, and nothing links until all are fixed. `--allow-unsupported` (MSBuild:
`-p:CsharpcAllowUnsupported=true` with the SDK integration) links anyway, so the app shows which gaps it actually hits, and
in what order (#295, after Filip Navara's prototype):

```text
$ csharpc App.csproj --allow-unsupported -o out/
Program.cs(11,9): warning CSLLVM0001: not supported by csharpc yet: RuntimeHelpers.RunClassConstructor with a handle that is not typeof(X).TypeHandle
csharpc: warning : 1 construct(s) not supported by csharpc yet were compiled as stubs (--allow-unsupported): the program may throw NotSupportedException at run time
```

- Every diagnostic it converts is still printed, as a warning with the same code and text, and the build ends with their count.
- A method whose lowering fails is compiled as a stub that throws `NotSupportedException` with the diagnostic's exact text
  when it is called: an ordinary exception, catchable, with the rest of the program unaffected. A lambda or local function
  fails on its own, without its enclosing method. What a failed lowering left elsewhere (an exception filter's function
  declared but never given a body, a body cut short) is repaired into the same kind of stub and named in a `CSLLVM0010`
  warning, so the module always passes the LLVM verifier.
- The link is refused (`CSLLVM0010` error) when the entry point itself would be a stub: put the unsupported code in a method
  Main calls.
- `CSRT_TRACE_THROWS=1` (above) finds a stub's exception when the app catches and drops it.

It is a porting aid, never a shipping mode, and never on by default: `PublishAot`/`PublishCsharpc` don't imply it.
Its limits:

- The failure surfaces where the *method* is called, not at the unsupported statement: the method's statements before it do
  not run. An `async` method or iterator throws when it is called, not when its task is awaited or its sequence enumerated.
- Only failures of one method's body are converted. A type csharpc can't lay out, a method table, a `dynamic` call site and
  the other diagnostics that are not about one method stay errors.
- Methods the program cannot reach stay `CSLLVM0007` warnings, and their stubs throw too. The other stubs (`CSLLVM0008`
  boundaries, method-table slots for signatures csharpc can't represent) still print their reason and end the program.
- With the flag off nothing changes: same diagnostics, same binaries.

## Limitations / future work

- No lexical-block scopes (all locals are function-scoped in the debugger).
- No `DW_TAG_enumeration_type` (enum values print as numbers), no DWARF for `Nullable<T>`, tuples,
  spans, decimal, delegates' targets, closure environments (captured variables aren't visible from
  lambdas), or static fields as global variables.
- Field initializers from another file of a partial class report lines in the constructor's file.
- Expression evaluation uses C++ syntax (`print shape->Radius`, `print *this`); calling C# methods
  from the debugger works only for non-inlined functions and needs the mangled name.
