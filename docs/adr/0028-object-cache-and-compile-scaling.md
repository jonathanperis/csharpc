# ADR 0028 — Cold partition rebalancing and two-tier content-addressed cache

- **State:** Active (rebalancing, deterministic partitioning, and project-local `obj/` caching default-on for `.csproj` / MSBuild builds; opt-out via `--no-cache`, `$CSHARPC_NO_CACHE=1`, or `CsharpcUseCache=false`; loose `.cs` opt-in via `--cache-dir` or `$CSHARPC_CACHE_DIR`)
- **Summary:** Cuts `ParallelOptimize` straggler latency by rebalancing Cold `llc` partitions with type-level `StableHashKey` clustering and adds a deterministic two-tier content-addressed cache (`BuildCache` + `ObjectCache`) sharing a single cache directory.
- **Related:** [ADR 0014](0014-compile-time.md), [ADR 0026](0026-shared-generics.md), [ADR 0027](0027-pgo-and-layout.md), [testing.md](../testing.md#reproducible-builds)

## Rationale

Profiling `Platform.csproj -O2 -v` (`wall=198.95 s`, `peak_rss=1,987.8 MB`) originally showed `ParallelOptimize` consuming `126.98 s` (`63.8%`), dominated by Cold `llc` stragglers (`55.2 s` across Cold partitions 9/10/11, max `24.3 s`). Rewriting the monolithic `ModuleCodeGen` to emit into parallel `LLVMContext`s risks cross-context metadata drift and synchronization overhead ([ADR 0014](0014-compile-time.md)), while `libLLVM-20.so` does not expose C-API `thinlto_*` wrappers.

Even after Wave 9A (`#1353`) lowered cold `Platform.csproj` to `80.64 s`, an opt-in object-only cache still left unchanged warm rebuilds paying IL loading, Roslyn binding, `ModuleCodeGen.Generate`, and linking (~`36.65 s` warm), while `ProjectLoader.CanTrackRestore` disabled restore skipping whenever any `-p:` global property was supplied. Defaulting `.csproj` / MSBuild / `PublishAot` builds to a project-local `obj/` cache backed by a sound whole-build Tier-1 cache (`BuildCache`) brings unchanged rebuilds down to `~1 s` without polluting repo roots.

## Current Design

- **Type-level stable partitioning (`Driver/ParallelOptimize.cs`):** `StableHashKey` hashes by declaring type (dropping the final method segment and skipping `CsharpcCoreLib.Upstream` wrappers) so methods and generic instantiations of a type co-locate without dumping all of `System.*` into one bucket, paired with deterministic owner-scoped symbols across partitions.
- **Cold `llc` rebalancing (`Driver/ParallelOptimize.cs`):** Balances Cold partition code-generation work so no single Cold partition stalls `llc` behind the others (`24.3 s -> 11.17 s` max Cold `llc` on `Platform.csproj`; Wave 9A further expanded Cold balancing with `coldCost = 3/4` and Hot-first scheduling).
- **Default project-local `obj/` cache (`Driver/Compiler.cs`, `src/Csharpc.Sdk/build/Csharpc.{Common,Sdk,NativeAot,PublishAot.Implementation}.targets`):**
  - Standalone `csharpc <project.csproj>` defaults to `<IntermediateOutputPath>/csharpc-cache`.
  - `Csharpc.Sdk.targets` defaults to `$(IntermediateOutputPath)csharpc/cache`; `Csharpc.NativeAot.targets` and `Csharpc.PublishAot.Implementation.targets` default to `$(NativeIntermediateOutputPath)csharpc-cache` (falling back to `$(IntermediateOutputPath)csharpc-cache`).
  - Explicit `CsharpcCacheDir`, `$CSHARPC_CACHE_DIR`, or `--cache-dir` is preserved (MSBuild targets do not clobber `$CSHARPC_CACHE_DIR`); `--no-cache`, `$CSHARPC_NO_CACHE=1`, or `CsharpcUseCache=false` disables both tiers (explicit `--cache-dir` overrides `$CSHARPC_NO_CACHE=1`).
  - Loose `.cs` files stay uncached unless `--cache-dir` or `$CSHARPC_CACHE_DIR` is supplied.
- **Tier 1 — `BuildCache` (`Driver/BuildCache.cs`, `<cacheDir>/build/<xx>/<key>.*`):** Content-addressed whole-build input cache checked before `IlAssemblySet.Load`, `RoslynFrontend.Analyze`, and `ModuleCodeGen.Generate`. Hashes compiler binary fingerprint and LLVM version, Roslyn version/MVID, host OS family, resolved `TargetMachine` settings (including `FusedMultiplyAddEstimate`, `HasExplicitCpuOrFeatures`, `OptimisticIsa`, and explicit `--cpu`/`--features`), `Toolchain.ComputeBuildFingerprint` (resolved CC/lld/flags + runtime `.c`/`.h` bytes), shim archives, all output-affecting `CompilerOptions` and `FrontendSettings` fields, source files, embedded resources, generator inputs, multi-project units, `IlProgram` metadata, IL assemblies + sibling PDBs + corelib `.shadows`, upstream maps, reference pack, linker/descriptor/rd.xml/substitution/order/PGO files, and output-affecting `CSHARPC_*` env vars. Stores primary output (with Unix mode bits), optional Windows `.lib`, `--exportsfile`, DGML XML, and captured diagnostics/warnings atomically (`.meta.json` written last); replays native assets and `browser-wasm` `.mjs` sidecars on hit. Ineligible for `asm`/`llvm-ir`/`llvm-bc`, `--pgo-gen`, `--bolt`, `--dump-*`, `--il-survey`, macOS `-g` (`.dSYM`), and diagnostic/trace env vars. Failed builds are never cached.
- **Tier 2 — `ObjectCache` (`Driver/ObjectCache.cs`, `Driver/BitcodeImage.cs`, `<cacheDir>/<xx>/<key>.o`):** Content-addressed partition/single-module object cache used when Tier 1 misses (such as a 1-line source edit). Hashes `FormatTag`, compiler fingerprint, target/pipeline/runtime/GC/lowering flags, `NanFolding`, sanitizer mode, optional PGO profile hash (`extraFingerprint`), detached symbol/global metadata, and the exact partition bitcode image.
- **Restore stamp v2 (`Driver/ProjectLoader.cs`):** `RestoreInputFingerprint` (`csharpc-restore-v2`) includes sorted MSBuild global properties so `-p:` invocations (such as `-p:PublishAot=true`) skip redundant NuGet restores soundly when inputs are unchanged (`projectReferences.Count == 0` guard retained).
- **Reproducibility & partition mode:** `ParallelOptimize.cs` enables `stablePartition` when `cacheDir is not null` so edits reuse unchanged partitions; `--no-cache` keeps greedy partitioning (slightly fewer cross-partition imports and smaller cold output on multi-partition builds). Single-module and `CSHARPC_OPT_UNITS=1` builds are byte-identical across `--no-cache`, cold cached, and warm cached (`tests/cache.sh`, `tests/reproducible.sh`). Multi-partition cached builds are byte-identical across cold cached, warm hit, and fresh-cache incremental edits.

## Trade-offs

- **Rejected — parallel sharded `ModuleCodeGen` emission:** High complexity and metadata-drift risk relative to lowering and optimization shares.
- **Rejected — bumping `CSHARPC_THREADS=4 CSHARPC_OPT_UNITS=16` unconditionally:** Measured `234.10 s` (vs `198.95 s`) due to extra parse/prune work, duplicate imports (`12,805` vs `11,363`), and host contention.
- **Kept — `stablePartition = cacheDir is not null`:** Preserves smaller/faster greedy partitioning for cold `--no-cache` builds (~`65 KiB` smaller, ~`6–8 s` faster cold on `Platform.csproj`) while default project builds reuse `8/12` partitions on 1-line edits.
- **Accepted costs:** Disk usage under `obj/.../csharpc-cache` (automatically removed by `dotnet clean` or deleting `obj/`), parallel SHA-256 hashing of inputs on Tier-1 lookup (~`80–190 ms` on `Platform.csproj`), and per-partition bitcode hashing on Tier-1 miss.

## Verification Summary

- **Initial ADR 0028 baseline (`#1211`, `793a6fae`, vs `0e561d93` `198.95 s` wall):**
  - Clean uncached: `182.76 s` (`-8.1%`), Cold `--cache-dir`: `166.23 s`, Warm `--cache-dir`: `80.50 s` (`2.47×` wall, `12/12` Tier-2 hits).
- **Wave 9B (`#1355`, `Platform.csproj`, `-c Release -O2 -p:DatabaseProvider=Npgsql -p:PublishAot=true -p:OptimizationPreference=Speed -p:GarbageCollectionAdaptationMode=0`, 3-core `t3-dev`):**
  - Standalone cold `--no-cache`: `96.05 s` (`17,159,416 B`, greedy partitioning).
  - Standalone cold default `obj/` cache: `102.67 s` (`17,224,256 B`, `stablePartition = true`).
  - Standalone warm unchanged: **`1.06–1.69 s`** (`evaluate project 437–709 ms`, `build cache hit 107–193 ms`, `141 MB` peak RSS, **`57×–90×` faster** than cold; byte-identical SHA-256 to cold cached).
  - Standalone 1-line `Program.cs` edit: **`80.09 s`** cached (`8/12` Tier-2 hits: `27.7 s` lower + `45.3 s` opt/llc + `0.6 s` link) vs `114.91 s` fresh `--cache-dir` (**`1.43×` faster**; byte-identical SHA-256 `b322b4c8...`).
  - `--ilc Platform.dll -O`: cold `89.57 s` (`17,044,840 B`), warm unchanged **`853 ms`** (`build cache hit 132.4 ms`, `128 MB` peak RSS, **`105×` faster**; byte-identical SHA-256 `aa7ed93f...`).
- **Suites:** `tests/cache.sh` (`16/16`, `--ilc` warm hit `219 ms` on small app), `tests/reproducible.sh` (`7/7`), `tests/ilc-compat.sh` (`48/48`), `tests/projects.sh` (`103/103`), `tests/publish-aot.sh` (`56/56`), `tests/dotnet-fork.sh` (`58/58`), `tests/size.sh` (`16/16` + `16/16` checksec, `0 B` delta).
