# ADR 0014 — Compile-time scalability

- **Status:** Accepted and implemented (`src/Csharpc/Csharpc.csproj`, `Driver/Parallel*.cs`, `Driver/MemoryBudget.cs`, `CodeGen/ModuleCodeGen.Cfgs.cs`).
- **TL;DR:** Release builds ship ReadyToRun-compiled (`crossgen2`), run parsing/binding/CFGs in parallel across `-j N`, drop front-end state before LLVM runs, and partition large modules for tiered parallel optimization and codegen.
- **Related:** [02-architecture.md](../02-architecture.md), [ADR 0015](0015-corelib-il.md), [06-roadmap.md](../06-roadmap.md#standing-goal-better-than-net-in-every-area-always).

## Why

Compiling Roslyn-sized closed worlds (~40 MB of IL) hit four bottlenecks:

- **JIT startup:** Every compile JIT-warmed Roslyn and `csharpc` (~1.5 s CPU on hello world).
- **CFG construction:** Building Roslyn `ControlFlowGraph` instances inside lowering consumed ~75% of per-method lowering time on one thread.
- **Single-threaded LLVM:** `-O2` optimization and codegen took ~60% of build time on one core.
- **Peak memory:** Partition workers parsed LLVM bitcode while front-end semantic models and CFGs still occupied the managed heap (>9 GB RSS on self-compile).

## Decision

```text
[ R2R csharpc + Roslyn ]
  |
  v  -j N threads (deterministic merge)
[ Parse + Diagnose + Background CFGs ] -> ModuleCodeGen (single thread)
  |
  v  serialize BitcodeImage (no SSA names), free Roslyn + LLVMContext
[ ParallelCodegen (<=8) / ParallelOptimize (<=12, Hot/Cold, 90% RAM) ]
```

- **ReadyToRun compiler (`Csharpc.csproj`):** Release builds run `crossgen2` over `csharpc.dll` and Roslyn with `TieredPGO` disabled (`-p:CsharpcReadyToRun=false` opts out), eliminating JIT startup while keeping portable framework-dependent deployment.
- **Parallel front-end (`-j N`, `CSHARPC_THREADS`):** Parsing, diagnostic binding, runtime `.c` compiles, and background CFG building (`ModuleCodeGen.Cfgs.cs`, cached once per syntax node and shared across generic instantiations) run in parallel and merge in fixed order so `-j` never changes binary output.
- **Pre-LLVM memory release & compact bitcode:**
  - `ModuleCodeGen.Generate` drops semantic models, CFGs, and the main `LLVMContext` right after bitcode serialization, cutting pre-worker self-compile RSS by `3.15–3.98 GB`.
  - `LLVMContextSetDiscardValueNames` drops local SSA names (unless `--emit llvm-ir|llvm-bc` or `CSHARPC_KEEP_VALUE_NAMES=1`), and `BitcodeImage` keeps bitcode inside LLVM's native buffer without managed copies.
- **Partitioned parallel codegen (`Driver/ParallelCodegen.cs`):** Splits small or `-O0` coroutine modules into up to 8 partitions (`~10k` instructions each, `__csp_` hidden symbols) for parallel object emission (skipped with `-g` and `--emit obj|asm`; `CSHARPC_CODEGEN_UNITS=N` overrides).
- **Tiered parallel optimization (`Driver/ParallelOptimize.cs`):** Splits `>400k`-instruction `-O1+` modules into up to 12 balanced partitions with small-callee imports (`ImportInstructions = 40`, `ImportDepth = 2`) and **tiered Hot/Cold pipelines** (`PartitionTier.Hot` full `-O2`, `ColdPipeline` for cold/EH slices; `CSHARPC_OPT_TIERED=0` disables), dynamically bounded to `90%` RAM (`MemoryBudget`, `CSHARPC_MEMORY_MB`).
- **Remaining hot spots (deferred):** Multi-threaded `ModuleCodeGen` lowering stays single-threaded (owner decision 2026-11-06: ~15% `-O0` / 6% `-O2` upside did not justify redesigning shared `ModuleCodeGen` state); small `-O2` builds stay single-partition.

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **R2R + `-j` front-end + ThinLTO-style partitions** | **Chosen** | Halves small compile times, keeps `-j` deterministic, bounds RSS on 8 GB hosts |
| Per-method IR cache in `~/.cache/csharpc` | Rejected | IR depends on whole-program layouts, RTA vtables, and CHA devirtualization |
| Splitting `-O2` without cross-partition imports | Rejected | Starves LLVM's CGSCC inliner (~85% of pipeline time) |
| LLVM `LLVMGetBitcodeModuleInContext2` lazy loading | Rejected | LLVM C API lacks `Module::materializeAll`, crashing codegen |

<details>
<summary>Implementation details & benchmark deltas</summary>

| Program (4-vCPU VPS, `-j 2`) | `-O0` Before -> After | `-O2` Before -> After |
|---|---|---|
| `hello world` | `3.1 s` -> **`1.4 s`** | `3.5 s` -> **`1.8 s`** |
| `numbers` | `5.0 s` -> **`2.8 s`** | `7.8 s` -> **`5.2 s`** |
| `IlMetadataApp` | `7.5 s` -> **`5.5 s`** | `18.1 s` -> **`15.3 s`** |

- **M6/M7 impact:** Self-compile `-O0` coroutine lowering dropped from `59.1 s` to `874 ms`; discarding local value names cut peak RSS `9.2 -> 8.0 GB` (`-O0`) and `8.6 -> 7.6 GB` (`-O2`), while `MemoryBudget` caps workers on 8 GB hosts (`5.3–5.5 GB` peak with 1 worker). Tiered Hot/Cold optimization cut TechEmpower `Platform` `-O2` builds from `98 s` to `76 s`.
- **Cost:** First Release build of `csharpc` adds `~25 s` for `crossgen2` (`~2 s` incremental); multi-object emission adds a few bytes of section alignment (`hello` unchanged).

</details>
