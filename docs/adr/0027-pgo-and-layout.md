# ADR 0027 — Instrumentation PGO, sample profiles, and post-link layout

- **State:** Active (opt-in via `--pgo-gen`, `--pgo-use`, `--sample-profile`, `--bolt`, and MSBuild properties in `Csharpc.Sdk`)
- **Summary:** Adds end-to-end LLVM IR instrumentation PGO, SamplePGO, profile-ordered guarded devirtualization, hot/cold section placement, linker symbol ordering, and optional `llvm-bolt` optimization on ELF targets while leaving non-PGO default builds unchanged.
- **Related:** [ADR 0006](0006-closed-world-compilation.md), [ADR 0009](0009-hardening-by-default.md), [ADR 0014](0014-compile-time.md), [cli-reference.md](../cli-reference.md)

## Rationale

Static heuristics and declaration-order guarded stubs leave throughput and code locality on the table for polymorphic server workloads (such as Kestrel and Npgsql interface dispatch). LLVM 20 already provides mature IR instrumentation (`pgo-instr-gen`, `instrprof`, `pgo-instr-use`), SamplePGO (`sample-profile`), and `lld` symbol ordering; exposing them directly through `Driver/Pgo.cs` unlocks profile-driven branch weights, hot-first guarded dispatch, and hot/cold `.text` separation without weakening default hardening or bloating non-PGO builds.

## Current Design

- **CLI and MSBuild surface (`Driver/CompilerOptions.cs`, `Driver/IlcCompat.cs`, `Csharpc.Sdk/build/`):** `--pgo-gen[=<path>]`, `--pgo-use=<profdata>`, `--sample-profile=<prof>`, and `--bolt=<profile>` (ELF only, linked executables/shared libraries). Modes `--pgo-gen`, `--pgo-use`, and `--sample-profile` are mutually exclusive, require optimization (`-O1`+), and emit explicit diagnostics on unsupported targets (WebAssembly, non-ELF for `--bolt`).
- **Instrumentation output path (`Driver/Pgo.cs`):** `--pgo-gen=<path>` preserves explicit trailing directory separators across `Path.GetFullPath` (`NormalizeGenOutputPath`) for not-yet-created directories, defines `@__llvm_profile_filename` (matching `clang -fprofile-generate=<path>`), and lets `LLVM_PROFILE_FILE` override it at run time.
- **Text `:ir`/`:csir` auto-indexing (`Pgo.PrepareUseProfile`):** Because LLVM 20's `pgo-instr-use` (`IndexedInstrProfReader`) requires binary indexed `.profdata`, text `:ir`/`:csir` profiles are automatically converted via `llvm-profdata merge` into a scoped temporary `.profdata` deleted on exit, while `ParseTextInstrProfile` tracks `Num Counters` and skips non-counter sections without bleeding counts across function boundaries.
- **Multi-partition optimization (`Driver/ParallelOptimize.cs`):** `Pgo.BuildPipeline` wraps both Hot and Cold partitions so instrumentation and feedback cover cold code as well as hot paths.
- **Profile-ordered devirtualization (`ModuleCodeGen.InterfaceStubs.cs`, `ModuleCodeGen.VirtualStubs.cs`):** Guarded `mt == MT_k` chains sort targets by profile count and attach exact `branch_weights` metadata.
- **Layout and ordering (`Driver/Pgo.cs`, `Driver/Toolchain.cs`, `Driver/Compiler.cs`):** ELF builds split hot and zero-count cold functions into `.text.hot.<name>` and `.text.unlikely.<name>` when coverage is sufficient. Automatic PGO linker symbol ordering is gated on `Toolchain.SupportsSymbolOrdering` (Darwin, or non-Windows/non-Wasm with `lld`), so Linux builds without `lld` fall back cleanly instead of failing. Optional `--bolt=<profile>` invokes `llvm-bolt` on ELF binaries linked with `--emit-relocs`.

## Trade-offs

- **Rejected — automatic PGO on by default:** Adds a train/merge workflow step and can perturb tiny straight-line loops.
- **Rejected — relying on `llvm-profdata` unconditionally for text `:ir`:** `LoadProfile` parses text profiles directly for devirtualization/layout, while `PrepareUseProfile` only shells out to `llvm-profdata merge` when feeding LLVM 20's `pgo-instr-use`.
- **Accepted costs:** Slightly longer compile time when `--pgo-gen`/`--pgo-use` runs and an explicit dependency on `llvm-profdata` (for `.profdata`/text `:ir`) or `llvm-bolt` (for `--bolt`).

## Verification Summary

- `tests/pgo.sh` (`15/15` on PR `#1209`, `663baf2b`; `16/16` with `pgo-ilc-gen-embedded-path` fixing `IlcCompat --pgo-gen=<path>` in PR `#1229`, `684ff3f9`), including new-directory mode, text `:ir` auto-indexing, non-`lld` fallback via `CSHARPC_LD=bfd`, guard order/weights, and 4-partition `uri.cs`.
- Opt-in TechEmpower harness support (`benchmarks/techempower/harness.py --pgo` / `CSHARPC_PGO=1`, PR `#1229`, `684ff3f9`).
- CI TechEmpower `Platform` + `interim` PGO run [`51881652145`](https://github.com/jonathanperis/csharpc/actions/runs/51881652145) (`e67fc89`, `2026-12-26`, `14/14` `SUCCESS`, zero errors across `37/37` + `10/10` levels): `Platform` `174 better, 270 ties, 12 worse` of 456 metrics (`97.4%`), `Deployment 4/0/1` (`startup 428 vs 445 ms`, `idle RSS 30.8 vs 38.6 MiB`, executable `15.74 vs 16.17 MiB`, container `32.03 vs 32.45 MiB`, build `273 vs 34 s` = `gen 142 + train 16 + merge 0 + use 115`, `48,021 reqs / 16.0 s`, `21.1 MB` `.profdata`), clean sweeps on `Plaintext` (`19/30/0`, `1024c` p50 `0.42 vs 6.69 ms`), `JSON` (`22/51/0`), `Single query` (`23/50/0`), and `Data updates` (`20/41/0`). `interim`: `96 better, 15 ties, 16 worse` of 127 (`+26` wins vs default `51881647095` `70/38/19`, executable `9.16 vs 8.96 MiB` vs NativeAOT [`+0.20 MiB`], container `25.44 vs 25.24 MiB`, build `117 vs 12 s`; `9.39 MiB` was default non-PGO `csharpc`).
- Real-world 10-program `-O2` vs `--pgo-use` A/B (`benchmarks/programs/`, 7-round interleaved): 10/10 byte-identical and 10/10 smaller (`-1.2%` to `-11.2%`); `exprtree` `1.76×` med (`-213 KiB`), `wordfreq` `1.31×` med / `1.26×` min, `linqagg` `1.18×` med, `shapes` `1.12×` med, `matmul` `1.05×` min. Merged via PR `#1209` (`663baf2b`).
