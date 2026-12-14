# ADR 0014 — Compile-time scale: a precompiled compiler, parallel front-end work, partitioned code generation

- **Status:** Accepted (2026-10-24), implemented (`src/Csharpc/Csharpc.csproj`, `Driver/Parallelism.cs`,
  `CodeGen/ModuleCodeGen.Cfgs.cs`, `Driver/ParallelCodegen.cs`).

## Context

M6 (csharpc compiles csharpc and Roslyn) means a closed world of ~40 MB of IL, and the standing goal
([06-roadmap.md](../06-roadmap.md#standing-goal-better-than-net-in-every-area-always)) counts compile
time as part of "faster". Measured before this change on the shared 4-vCPU VPS, a program reading
metadata with System.Reflection.Metadata from IL (`tests/projects/il/IlMetadataApp`) took ~9 s at
`-O0` and ~20 s at `-O2`; a program that formats a double ~10 s at `-O2` since the globalization port.
`csharpc -v` attributed the time to:

1. **JIT warm-up.** Roslyn's NuGet assemblies are IL only: every compile JIT-compiled Roslyn's parser
   and binder and csharpc's code generator before doing any work (~1.5 s of CPU for hello world).
2. **Roslyn binding inside lowering.** Corelib and generic code is lowered on demand; building
   Roslyn's control-flow graph of such a body (binding it, then `ControlFlowGraph.Create`) was ~75 % of
   its lowering time, done once per generic *instantiation*, on one thread.
3. **Roslyn's fixed cost.** The corelib (173 files, ~4.5 MB of C#) is parsed for every program; the
   program's trees are bound one after another.
4. **The LLVM backend.** At `-O2` optimization plus code generation were ~60 % of a compile, all on one
   thread (`-O0`: code generation alone, 1.2 s for the metadata program).

## Decision

### 1. The compiler ships precompiled (ReadyToRun) and without dynamic PGO

Release builds of csharpc (`dotnet build -c Release`, which is what the tests, the README and the
Csharpc.Sdk package use) run crossgen2 over `csharpc.dll` and the Roslyn assemblies: the SDK's own
`Microsoft.NETCore.App.Crossgen2.<host RID>` package, fetched with `PackageDownload`, one assembly at a
time with per-item incremental inputs (Roslyn once, ~2 s for `csharpc.dll` after a change). The images
replace the IL ones in the output and the publish directory. ReadyToRun code is version-resilient: on
a newer runtime, code that doesn't match is re-JIT-ed rather than run. Dynamic PGO (`TieredPGO`) is off:
its instrumented tier costs a process that lives a few seconds more than it returns. `-p:CsharpcReadyToRun=false`
opts out; Debug, `PublishAot` (`tools/publish-native.sh`) and explicit `PublishReadyToRun` builds are
unaffected.

### 2. A compilation uses several threads (`-j N`, `CSHARPC_THREADS`, default: the processor count)

Every parallel phase merges its results in a fixed order, so the thread count never changes the output.

- **Parsing:** the program's and the corelib's files are parsed in parallel, keeping tree order.
- **User diagnostics:** each of the program's trees is bound on its own thread; diagnostics are reported
  in tree order.
- **CFGs ahead of lowering** (`CodeGen/ModuleCodeGen.Cfgs.cs`): a CFG is immutable and independent of
  the substitution it is lowered under, so it is built once per syntax node (every instantiation of a
  generic method reuses it). When `GetFunction` queues a corelib or generic method for lowering, its body
  is queued for N−1 background threads, which build CFGs in queue order ahead of the lowering thread
  (one `Lazy` per syntax node: the lowering thread takes a finished graph, waits for one in progress, or
  builds it itself). Roslyn's semantic models are thread-safe; lowering itself (LLVM IR construction)
  stays on one thread. Not used with `--dump-cfg`, `-j 1` or `CSHARPC_SERIAL_CFG=1`. This replaces
  the thread-pool prefetch main gained meanwhile (one graph per instantiation, not limited by `-j`);
  the program's own methods are still queued up front.
- **The C runtime**, on a cache miss: one clang per file and thread.

### 3. Machine code is generated per partition, in parallel (`Driver/ParallelCodegen.cs`)

The program is still optimized as **one** module — whole-program optimization (inlining across the
program, the runtime and the corelib; devirtualization; dead-code elimination) is unchanged. Only the
backend, which works function by function, is split:

1. After optimization the defined functions are cut, in module order, into contiguous partitions of
   ~10,000 instructions (at most 8; a smaller module stays one object, as before — hello world).
2. Internal symbols become hidden externals with a reserved `__csp_` prefix (so they cannot clash with
   a global of another object of the link, the runtime's or a static libc's), except what `llvm.used`
   names, which keeps its name (lld's symbol ordering file places `csrt_code_start`/`csrt_data_start`).
   Hidden symbols bind within the executable only and are stripped from it like before.
3. The module is written once as bitcode and freed. Each partition parses that image into an LLVM
   context of its own, turns the other partitions' functions into declarations in place (linkage
   `available_externally`, then LLVM's `elim-avail-extern`: name, type, calling convention and
   attributes stay, so call sites are compiled exactly as before), and is emitted by a target machine
   of its own. Partition 0 keeps every global variable, module-level asm and the `llvm.*` lists (and
   the functions they name); the other partitions declare them.
4. The objects are linked in partition order. The calling thread is one of the workers, so `-j 1`
   needs no more memory than one object did.

The partitioning depends on the module only, never on the thread count: a program compiles to the same
executable at every `-j`. Not used with `-g` (one DWARF compile unit per program, as the debugger tests
expect), or for `--emit obj|asm`. On wasm32 it runs after exception lowering and root spilling, which need the whole module;
its code generator holds some 14 bytes per bitcode-image byte per worker (3.5 elsewhere), so fewer workers fit the memory budget:
one object for 325_json_types took the backend past 5.5 GB at -O0, eight partitions on one worker peak at 3.8 GB (#590).
`CSHARPC_CODEGEN_UNITS=N` forces a partition count (for testing).

### 4. Front-end and lowering memory is released before LLVM runs (#667)

Lowering leaves most of the managed heap in semantic models, operation trees, Roslyn CFGs, and codegen
tables nothing reads afterwards, while the LLVM phases reach the process's peak RSS on top of it.
`ModuleCodeGen.Generate` drops its model and CFG caches; for large modules the driver releases the
front-end/codegen structures and main `LLVMContext` after serializing bitcode before spawning
partition workers (#667 / PR #670: pre-worker RSS `-3.15 GB` at `-O0` and `-3.98 GB` at `-O2` on
self-compile), running a full compacting collection when needed.

### 5. Large executables are optimized per partition, in parallel (`Driver/ParallelOptimize.cs`)

Above about 400,000 instructions before optimization (up to `MaxPartitions = 12` balanced partitions,
increased from the initial 8), the module is cut into partitions before optimization using zero-allocation
planning (#802), and each partition is optimized and code-generated on its own LLVM context and thread.
A partition gets `available_externally` copies of the small functions (up to `ImportInstructions = 40`, or
`alwaysinline`, `ImportDepth = 2` levels down — tightened from the initial 80 instructions / 3 levels in
#810) its code calls, and of the constant globals its code reads, so the inliner and constant folding see
what they would in the whole program; larger callees are declarations.

**Tiered Hot/Cold parallel optimization (#827, #835, #837):** partitions are classified into
`PartitionTier.Hot` (full `-O2` pipeline) and `PartitionTier.Cold` (`ColdPipeline`, a lighter optimization
pass pipeline for startup/exception/cold library slices), cutting TechEmpower `Platform` build time from
`98 s` to `76 s` without runtime regressions (`CSHARPC_OPT_TIERED=0` disables tiering).

**`-O0` partitioned coroutine lowering (#665 / PR #666):** at `-O0` (without `-g` or wasm32), modules
containing coroutines also partition `coro-split` and codegen across threads (cutting self-compile `-O0`
coroutine lowering from `59.1 s` to `874 ms`).

A symbol stays internal when only its partition refers to it; shared ones become hidden externals, and on
ELF every function gets its own section so `--gc-sections` drops shared functions nothing calls once
inlined (what GlobalDCE did for internal ones). Partition 0 owns the `llvm.*` lists and reattaches the
type data (`TypeDataDetach`). `CSHARPC_OPT_UNITS=N` forces N partitions (`1`: the single-module path).

### 6. Memory of the partitioned backend (`Driver/BitcodeImage.cs`, `Driver/MemoryBudget.cs`)

Measured on csharpc compiling itself (`tools/bootstrap/selfhost.sh`: 9 M instructions, a CI runner with
2 threads), the peak was in the partitions: the process held 4.9 GB when the program's module had been
written out and freed (glibc keeps the freed memory, so the first partition parses into it), and every
further worker parsed the whole image into 2.0 to 2.7 GB more. Three changes, none touching the output
(the executables are byte-identical):

- **No local value names.** `LLVMContextSetDiscardValueNames`: arguments, blocks and instructions
  (`%add`, `%call3`, `entry`) are created without names, globals keep theirs. The names were a string-map
  entry per value in the program's module and in every partition's copy. Kept for `--emit llvm-ir|llvm-bc`
  and with `CSHARPC_KEEP_VALUE_NAMES=1`. Self-compile peak at -O0 9.2 → 8.0 GB, bitcode image 319 → 274 MB,
  at -O2 8.6 → 7.6 GB.
- **The bitcode image stays in LLVM's buffer** (`BitcodeImage`), not in a managed array copied from it: one
  copy less, and no 2 GB array limit for a larger program.
- **Workers follow the memory** (`MemoryBudget`): the first partition worker is free, each further one is
  estimated at 10 times the image and has to fit in 90 % of the memory the process may use (the machine's
  or its container's; `CSHARPC_MEMORY_MB` overrides) less what it already holds. The self-compile with one
  worker: 5.3 GB at -O0 (backend 219 s instead of 122 s) and 5.5 GB at -O2 (1076 s instead of 462 s), so an
  8 GB machine compiles csharpc where two workers needed more than 9 GB. A 16 GB runner keeps both.
  `-v` prints the decision, and the resident set size after every phase and partition.

What was tried and does not work: lazy bitcode loading (`LLVMGetBitcodeModuleInContext2`), so a worker would
read only its own functions. The C API has no way to materialize the bodies that are left, and the code
generator crashes on them; `Module::materializeAll` is not exported by LLVM's C interface.

### Rejected or deferred

- **Caching lowered code across compilations** (per-method bitcode in `~/.cache/csharpc`): a corelib
  method's IR depends on the whole program — which generic instantiations exist, class layouts and
  vtable slots (only dispatched slots are kept), devirtualization by class-hierarchy analysis, which
  static initializers run eagerly, whether stack traces are recorded. A key covering all of that is the
  program itself. The C runtime stays the only cross-compilation cache.
- **Persisting Roslyn's CFGs or bound trees:** not serializable, and tied to one compilation's symbols.
- **Splitting the optimizer without imports:** in `default<O2>` the CGSCC inliner and the function
  simplification it drives (~85 % of the pipeline: 97 of 112 s for TechEmpower's interim app) need
  the callees' bodies; only the final per-function pipeline is partitionable as is. Section 5 is the
  ThinLTO-style route.
- **NativeAOT-compiled csharpc by default:** faster still to start (`tools/publish-native.sh`), but
  a platform-specific single binary instead of the framework-dependent tool the SDK package and
  `dotnet tool install` use; ReadyToRun gets most of the gain with the same deployment.

## Consequences

Measured 2026-10-24 on the shared 4-vCPU VPS (load average ~5 from other jobs), before (main with its
thread-pool CFG prefetch, csharpc on the JIT) and after interleaved, best of 2, `-j 2`: wall / CPU /
peak RSS.

| program | `-O0` before | `-O0` after | `-O2` before | `-O2` after |
|---|---:|---:|---:|---:|
| hello world | 3.1 s / 3.1 s / 205 MB | **1.4 s / 1.6 s** / 202 MB | 3.5 s / 3.5 s / 217 MB | **1.8 s / 2.0 s** / 219 MB |
| double + DateTime formatting | 5.3 s / 6.7 s / 261 MB | **3.2 s / 4.2 s** / 235 MB | 8.6 s / 9.9 s / 273 MB | **6.4 s / 7.7 s** / 257 MB |
| tests/programs/numbers | 5.0 s / 5.9 s / 245 MB | **2.8 s / 3.7 s** / 238 MB | 7.8 s / 8.8 s / 258 MB | **5.2 s / 6.4 s** / 265 MB |
| tests/programs/interpreter | 5.1 s / 6.4 s / 251 MB | **3.3 s / 4.2 s** / 232 MB | 9.3 s / 9.9 s / 260 MB | **7.7 s / 7.6 s** / 257 MB |
| IlMetadataApp (System.Reflection.Metadata from IL) | 7.5 s / 9.2 s / 310 MB | **5.5 s / 7.5 s** / 293 MB | 18.1 s / 19.5 s / 332 MB | **15.3 s / 17.3 s** / 338 MB |

Against the branch point (before main's globalization trimming and CFG prefetch) at load ~10 the
gains were larger: hello 3.4 → 1.9 s (`-O0`), the metadata program 11.2 → 7.8 s (`-O0`) and 22.2 →
18.5 s (`-O2`). The metadata program's backend alone went from 4.2–4.7 s to 2.4 s (`-j 2`) and
2.1 s (`-j 4`). On CI the differential suite (`tests/run.sh --all-opts`, ~280 samples twice) went from
4101 s to 2554 s on x86-64 and from 2297 s to 1666 s on wasm32 with the ReadyToRun compiler and the CFG
threads alone (against the branch point).

- Release builds of csharpc take ~25 s longer the first time (crossgen2 over Roslyn) and ~2 s longer
  after a change to csharpc.
- Executables differ from single-object ones by a few bytes (double/DateTime program: 373,448 →
  373,456; the metadata program 783,272 → 783,288): the same code, plus per-object alignment.
- Peak memory grows with the thread count during code generation (each busy thread holds a parsed
  partition): metadata program at `-O2`, 366 MB with one object, 368 MB at `-j 1`, 393 MB at `-j 2`,
  445 MB at `-j 4` — before releasing Roslyn's memory ahead of LLVM, which brings `-j 2` back to
  371 MB (`-O0`: 340 → 315 MB; the double/DateTime program at `-O2`: 335 → 300 MB).

## Next hot spots for a Roslyn-sized closed world

1. ~~**The corelib through Roslyn on every compile.**~~ Done: the corelib is compiled to IL once and
   lowered through the IL front-end ([ADR 0015](0015-corelib-il.md)).
2. **Lowering is single-threaded** after the CFGs: emitting LLVM IR for independent functions needs a
   context per thread and a merge (or lowering straight into partitions), since an LLVM context is
   not thread-safe. Measured on csharpc compiling itself (CI runner, 2 threads, run 42244078369): lowering
   is 75 s of the 238 s at -O0 (backend 120 s, coroutine lowering 24 s) and 69 s of the 577 s at -O2
   (optimization and backend 490 s), so two perfectly parallel lowering threads would save about 35 s at either
   level (15 % and 6 %) and cost a second set of types, declarations and constants in memory. 130 000 IL
   methods lower in 46 s (decoding 0.8 s) and the module-level steps (builtin interface tables 8.6 s, generic
   interface dispatchers 13.5 s, IL failure reachability 4.4 s) are 26 s of the single thread: those are
   the cheaper first target. Lowering reaches functions through a worklist that `GetFunction` fills from
   inside the function being lowered (37 000 lines of `CodeGen` share one `ModuleCodeGen`), so threading
   it is a redesign (discover first, emit after).
   **Decision (owner, 2026-11-06): deferred, not implemented.** What the measurement above says is recorded here so the
   question stays closed until something changes: the whole prize is about 35 s of a self-compile that takes four to ten
   minutes, for a redesign of the code generator's core. The module-level steps (26 s on the one thread) are the cheaper
   first target, and the backend (120 s at -O0, 490 s at -O2) is already split across threads. Reopen it when a
   measurement shows lowering as the largest remaining single-threaded phase of a build that matters.
3. **`-O2` optimization** of small programs stays one thread over the whole program; large ones are
   partitioned (section 5), and partitioning by the call graph instead of module order would import less.
4. **Memory:** each code-generation thread still parses the whole bitcode image before pruning it
   (section 6 caps the workers by memory, lazy loading is not available through the C API); per-partition
   images written from the lowering side would bound it by the partition. The managed heap peaks at 3.7 GB
   at the end of lowering of the self-compile, with the program's module (about 2.7 GB) in LLVM's.
5. **Tiered compilation's background JIT** rejits hot Roslyn and csharpc methods while LLVM runs
   (~3 s of CPU at `-O2` for the double-formatting program, on another core); `TieredCompilation=false`
   removes it but slows the managed phases on ReadyToRun code.
