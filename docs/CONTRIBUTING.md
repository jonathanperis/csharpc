# Contributing to csharpc

Every compiled program must produce byte-identical stdout and exit code to real .NET (`dotnet run`). Never edit `.expected` files by hand.

**At a Glance:** Open issues capped at **5**; every change follows issue -> branch -> PR (`Fixes #N`) -> green CI -> close ([AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)) — verify with `dotnet build src/Csharpc -c Release && tests/run.sh --all-opts`.

## Development Setup & Adding a Test

Install `.NET 11` SDK, `LLVM 18` (`libLLVM-18`), and `clang` ([Quick Start & CLI](getting-started.md), [README](../README.md#quick-install)):

```bash
dotnet build src/Csharpc -c Release
tests/run.sh --all-opts          # differential suite (-O0 and -O2)
tests/conformance.sh -j 4        # 195-program conformance corpus
tests/conformance2.sh -j 4       # 258-program adversarial conformance corpus
```

1. Add a deterministic program (no timing/culture/thread flakiness or warnings) in `tests/samples/NNN_name.cs`.
2. Record real .NET's output: `tests/run.sh --regen NNN_name` (`.expected`, `.exitcode`, optional `.stdin`).
3. Verify: `tests/run.sh --all-opts NNN_name`.

## Bug Reports & CI Gates

- **Bug reports:** Open an issue with a minimal C# reproducer, `dotnet run` vs `csharpc` output (or diagnostic), and `-O0`/`-O2`.
- **Merge bar:** Five `test (<platform>)` jobs (`linux-x64`, `linux-arm64`, `macos-arm64`, `windows-x64`, `wasm32-wasi`) plus three `Bootstrap` checks (`Roslyn hosted from IL`, `csharpc compiles csharpc` `-O0`/`-O2`) when `src/**` changes ([05-testing.md](05-testing.md)); docs-only commits skip compiler suites when an ancestor is green.
- **Targeted CI:** On `ci/<topic>`, add `ci/targets` or a commit trailer `CI-Only: filter=... platforms=... repeat=...` (not a merge gate; `gh workflow run` is HTTP 403).

## Repository Map & Style

| Area | Path |
|---|---|
| Front-end, driver & MSBuild SDK | [`src/Csharpc/Frontend`](../src/Csharpc/Frontend), [`src/Csharpc/Driver`](../src/Csharpc/Driver), [`src/Csharpc.Sdk`](../src/Csharpc.Sdk) |
| CFG -> LLVM IR, Intrinsics & bindings | [`src/Csharpc/CodeGen`](../src/Csharpc/CodeGen), [`Intrinsics.cs`](../src/Csharpc/CodeGen/Intrinsics.cs), [`src/Csharpc/Llvm`](../src/Csharpc/Llvm) |
| Corelib contracts, CoreLib slice & `csrt` | [`src/Csharpc/corelib`](../src/Csharpc/corelib), [`src/Csharpc/upstream-types`](../src/Csharpc/upstream-types), [`src/runtime`](../src/runtime) |

Debug with `--dump-cfg`, `--dump-il`, `--emit llvm-ir -O0`, `CSHARPC_TRACE=1`, and `gdb` ([13-debugging.md](13-debugging.md), [02-architecture.md](02-architecture.md)). Style: C# 14, file-scoped namespaces, *why* comments, imperative commits, and zero AI/tool attribution.
