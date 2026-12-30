# ADR 0014 — Compile-time scalability

- **State:** Active (`src/Csharpc/Csharpc.csproj`, `src/Csharpc/Driver/ParallelOptimize.cs`, `src/Csharpc/Driver/ParallelCodegen.cs`, `src/Csharpc/Driver/MemoryBudget.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.Cfgs.cs`)
- **Summary:** Release builds ship ReadyToRun-compiled, parallelize front-end work across `-j N`, free Roslyn and LLVM contexts immediately after bitcode serialization, and split large modules into memory-bounded parallel optimization and codegen partitions.
- **Related:** [architecture.md](../architecture.md), [ADR 0015](0015-corelib-il.md), [ADR 0028](0028-object-cache-and-compile-scaling.md), [capabilities.md](../capabilities.md#quality-bar)

## Rationale

Closed-world compilations (including self-hosting) concentrate cost in four places: JIT startup of `csharpc` and Roslyn, single-threaded CFG construction, single-threaded LLVM `-O2` optimization and codegen, and peak RSS when worker contexts parse full bitcode while front-end state remains live.

## Current Design

```text
[ ReadyToRun csharpc + Roslyn ]
  |
  v  -j N threads (deterministic merge)
[ Parse + Diagnose + Background CFGs ] -> ModuleCodeGen (single thread)
  |
  v  serialize BitcodeImage (no SSA names), free Roslyn + LLVMContext + malloc_trim
[ ParallelCodegen (<=8) / ParallelOptimize (<=12, Hot/Cold, 90% RAM budget) ]
```

- **ReadyToRun compiler (`src/Csharpc/Csharpc.csproj`):** Release builds run `crossgen2` over `csharpc.dll` and Roslyn with `TieredPGO` disabled (`-p:CsharpcReadyToRun=false` opts out), eliminating JIT warmup while staying framework-dependent.
- **Parallel front-end (`-j N`, `CSHARPC_THREADS`, `src/Csharpc/CodeGen/ModuleCodeGen.Cfgs.cs`):** Parsing, diagnostics, runtime `.c` compiles, and background CFG building (cached per syntax node across generic instantiations) run concurrently and merge in fixed order so `-j` never changes output bytes. `ModuleCodeGen` lowering stays single-threaded.
- **Pre-worker memory release and compact bitcode:** After writing `BitcodeImage`, `ParallelOptimize` and `ParallelCodegen` dispose the module and `LLVMContext`, collect the managed heap, and call `malloc_trim(0)` on Linux (`MemoryBudget.ReturnFreedMemory`). Local SSA names are dropped via `LLVMContextSetDiscardValueNames` unless emitting IR/bitcode or `CSHARPC_KEEP_VALUE_NAMES=1`.
- **Parallel codegen (`src/Csharpc/Driver/ParallelCodegen.cs`):** Splits modules into up to `MaxPartitions = 8` contiguous partitions (`UnitInstructions = 10_000`; `CSHARPC_CODEGEN_UNITS` overrides) with `__csp_` hidden externals. At `-O0`, coroutines are isolated into dedicated partitions so `coro-split` avoids building a whole-module call graph.
- **Tiered parallel optimization (`src/Csharpc/Driver/ParallelOptimize.cs`):** Splits `-O1+` modules above `UnitInstructions = 200_000` (at least 2 partitions, `MaxPartitions = 12`; `CSHARPC_OPT_UNITS=1` disables), importing hot callees up to `ImportInstructions = 40` and `ImportDepth = 2` as `available_externally` plus copyable non-metadata constants. When `count >= 3` and cold weight is at least `60_000`, cold slices run `ColdPipeline` with `optsize`/`minsize` (`CSHARPC_OPT_TIERED=0` disables).
- **Memory budget (`src/Csharpc/Driver/MemoryBudget.cs`):** Caps worker count against `90%` of system/cgroup memory (further capped on Linux to `WorkingSet + 85% of /proc/meminfo MemAvailable` when lower, or overridden by `CSHARPC_MEMORY_MB`) using `BytesPerImageByte = 8.0` and `WorkerBytesPerImageByte = 3.5` (`WasmWorkerBytesPerImageByte = 14.0` on wasm32), and bounds concurrent bitcode parses via `ParseSlots` within a `75%` budget share.

## Trade-offs

| Option | Decision | Reason |
|---|---|---|
| ReadyToRun + `-j` front-end + partitioned bitcode | Chosen | Cuts small-build startup, keeps `-j` deterministic, and bounds RSS on memory-constrained hosts |
| Per-method IR cache on disk | Rejected | IR depends on whole-program layouts, RTA vtables, and devirtualization |
| Splitting `-O2` without callee imports | Rejected | Starves LLVM's CGSCC inliner across partition boundaries |
| Multi-threaded `ModuleCodeGen` lowering | Rejected | Shared module state makes synchronization cost outweigh modest gains |

## Addendum (2026-12-28)

Live constants have moved beyond the initial design above: `ParallelOptimize.MaxPartitions` is now **`24`** (`src/Csharpc/Driver/ParallelOptimize.cs`), `MemoryBudget.BytesPerImageByte` is **`2.5`**, and `WorkerBytesPerImageFor(N)` scales dynamically as `min(3.5, 1.5 + 16.0 / N)` (`src/Csharpc/Driver/MemoryBudget.cs`), cutting self-host `-O2` compile time to `11:09.19` (`-40.4%` vs `18:42.74`). Incremental object caching lives in [ADR 0028](0028-object-cache-and-compile-scaling.md).

## Addendum (2026-12-30 — Waves 9A & 9B)

- **Wave 9A (`#1353`, PR `#1354`, `631a963c`):** Function-scoped `LLVMRunPassesOnFunction` (`RangeCheckCloning` and `ClassInitElision`), expanded Cold tier (`coldCost = 3/4`, 4 balanced Cold partitions) with Hot-first scheduling, reverse use-list `BuildPlans`, parallel per-partition `LLVMVerifyModule`, and `Lower()` allocation cuts (`-188.5 MB` on `Platform.csproj`) dropped self-host `-O2` from `11:09.19` to **`6:12.73`** (`1.79×` faster, `5,617 MB` peak RSS) and cold `Platform.csproj` PublishAot wall time from `87.19 s` to **`80.64 s`** (`-70.3 KiB`, cross-partition imports `-20.9%`).
- **Wave 9B (`#1355`):** `.csproj` / MSBuild / `PublishAot` builds now default to a project-local `obj/` cache (`--no-cache`, `CSHARPC_NO_CACHE=1`, or `CsharpcUseCache=false` opts out; loose `.cs` stays opt-in) backed by Tier-1 whole-build `BuildCache` (`Driver/BuildCache.cs`) and Tier-2 `ObjectCache`, plus `ProjectLoader` restore stamp `csharpc-restore-v2` tracking sorted global properties (`eval ~3.5 s -> 0.44–0.71 s`). Warm unchanged `Platform.csproj` rebuilds drop to **`1.06–1.69 s`** standalone (`853 ms` `--ilc`); details and trade-offs live in [ADR 0028](0028-object-cache-and-compile-scaling.md).
