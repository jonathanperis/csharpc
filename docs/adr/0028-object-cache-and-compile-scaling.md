# ADR 0028 — Cold partition rebalancing and content-addressed object cache

- **State:** Active (rebalancing and deterministic partitioning default-on; object cache opt-in via `--cache-dir`, `$CSHARPC_CACHE_DIR`, or `CsharpcCacheDir`)
- **Summary:** Cuts `ParallelOptimize` straggler latency by rebalancing Cold `llc` partitions with type-level `StableHashKey` clustering and adds a deterministic, opt-in content-addressed object cache across both single-module and multi-partition builds.
- **Related:** [ADR 0014](0014-compile-time.md), [ADR 0026](0026-shared-generics.md), [ADR 0027](0027-pgo-and-layout.md), [testing.md](../testing.md#reproducible-builds)

## Rationale

Profiling `Platform.csproj -O2 -v` (`wall=198.95 s`, `peak_rss=1,987.8 MB`) showed `ParallelOptimize` consuming `126.98 s` (`63.8%`), dominated by Cold `llc` stragglers (`55.2 s` across Cold partitions 9/10/11, max `24.3 s`). Rewriting the monolithic `ModuleCodeGen` (`2,230` lines plus partials) to emit into parallel `LLVMContext`s risks cross-context metadata drift and synchronization overhead (as noted in [ADR 0014](0014-compile-time.md)), while `libLLVM-20.so` does not expose C-API `thinlto_*` wrappers. Rebalancing Cold partitions and adding a sound content-addressed object cache delivers immediate cold and incremental wins with minimal risk and preserved bit-identity.

## Current Design

- **Type-level stable partitioning (`Driver/ParallelOptimize.cs`):** `StableHashKey` hashes by declaring type (dropping the final method segment and skipping `CsharpcCoreLib.Upstream` wrappers) so methods and generic instantiations of a type co-locate without dumping all of `System.*` into one bucket, paired with deterministic owner-scoped symbols across partitions.
- **Cold `llc` rebalancing (`Driver/ParallelOptimize.cs`):** Balances Cold partition code-generation work so no single Cold partition stalls `llc` behind the others (`24.3 s -> 11.17 s` max Cold `llc` on `Platform.csproj`).
- **Content-addressed `ObjectCache` (`Driver/ObjectCache.cs`, `Driver/BitcodeImage.cs`):** Hashes `FormatTag`, compiler fingerprint (`Assembly.Location` with `Environment.ProcessPath` fallback and LLVM version), target triple/CPU/features/opt/reloc flags, pass pipeline, runtime/GC/lowering flags, `NanFolding`, sanitizer mode, optional PGO profile content hash (`extraFingerprint`), detached symbol/global metadata, and the exact partition bitcode image. `TryLoad` tolerates transient `IOException` races cleanly, and `StoreFile`/`Store`/`StoreSet` are best-effort so read-only or full cache directories never abort compilation.
- **Reproducibility:** Off by default; clean and warm `--cache-dir` runs produce byte-identical output SHA-256 hashes, verified by `tests/cache.sh` and `tests/reproducible.sh`.

## Trade-offs

- **Rejected — parallel sharded `ModuleCodeGen` emission:** High complexity and metadata-drift risk relative to the measured `52.79 s` lowering share and the remaining `100.79 s` optimization/codegen share.
- **Rejected — bumping `CSHARPC_THREADS=4 CSHARPC_OPT_UNITS=16` unconditionally:** Measured `234.10 s` (vs `198.95 s`) due to extra parse/prune work, duplicate imports (`12,805` vs `11,363`), and host contention.
- **Accepted costs:** Opt-in disk usage under `--cache-dir` and a SHA-256 fingerprint pass over partition bitcode when caching is enabled.

## Verification Summary

- `Platform.csproj -O2 -v` vs `0e561d93` (`198.95 s` wall / `126.98 s` opt+llc / `24.3 s` Cold `llc` max):
  - Clean uncached: `182.76 s` (`-8.1%`), `opt+llc 100.79 s` (`-20.6%`), Cold `llc` max `11.17 s` (`2.18×` faster straggler).
  - Cold `--cache-dir`: `166.23 s` (`-16.4%`), `opt+llc 99.09 s` (`-22.0%`), `peak_rss 2,018.8 MB`.
  - Warm `--cache-dir`: `12/12` hits, `80.50 s` (`2.47×` wall), `opt+llc 19.80 s` (`6.41×`), identical SHA-256.
  - Single-line `Program.cs` edit: `8/12` hits (`4/4` Cold, `4/8` Hot), `opt+llc` CPU `245.4 -> 117.8 s` (`2.08×`).
- `tests/cache.sh` (`5/5`, including `multipartition-incremental` and read-only cache dir resilience), `tests/reproducible.sh` (`5/5`), `tests/size.sh` (`16/16` + full checksec). Merged via PR #1211 (`793a6fae`).
