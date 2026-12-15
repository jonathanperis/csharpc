# Contributing to csharpc

Every compiled program must produce byte-identical stdout and the same exit code as real .NET (`dotnet run`). Never edit `.expected` files by hand to hide a compiler difference.

**At a Glance**

| | |
|---|---|
| **Workflow rule** | Open issues capped at **5**; every change goes issue -> branch -> PR (`Fixes #N`) -> green CI -> close ([AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)) |
| **Key test scripts** | [`tests/run.sh`](../tests/run.sh), [`tests/conformance.sh`](../tests/conformance.sh), [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) |
| **Primary commands** | `dotnet build src/Csharpc -c Release && tests/run.sh --all-opts` |

## Development Setup & Testing

Install the `.NET 11` SDK, `LLVM 18` (`libLLVM-18`), and `clang` (see [Quick Start & CLI](getting-started.md) and [README](../README.md#install) / [Build from source](../README.md#build-from-source)):

```bash
dotnet build src/Csharpc -c Release
tests/run.sh --all-opts          # differential suite at -O0 and -O2 (must stay 100% green)
tests/conformance.sh -j 4        # 195-program conformance corpus (must stay 100%)
```

### Adding a Differential Test

1. Add a deterministic C# program in `tests/samples/NNN_name.cs` (no wall-clock/culture/thread-scheduling nondeterminism or compiler warnings).
2. Record real .NET's oracle output: `tests/run.sh --regen NNN_name` (generates `.expected`, `.exitcode`, and consumes `.stdin`).
3. Verify both `-O0` and `-O2`: `tests/run.sh --all-opts NNN_name`.

## Bug Reports & CI Gates

- **Reporting bugs:** Open an issue with a minimal C# reproducer, `dotnet run` output vs `csharpc` output (or compiler diagnostic), and the `-O0`/`-O2` level.
- **CI merge bar:** All five `test (<platform>)` jobs (`linux-x64`, `linux-arm64`, `macos-arm64`, `windows-x64`, `wasm32-wasi`) plus three `Bootstrap` checks (`Roslyn hosted from IL`, `csharpc compiles csharpc` at `-O0` and `-O2`) when `src/**` changes ([05 — Testing](05-testing.md)). Docs-only commits skip the compiler suite if an ancestor is green.
- **Targeted CI runs:** On a `ci/<topic>` branch, add `ci/targets` or a commit trailer (does not satisfy the merge gate; `gh workflow run` is HTTP 403 from agent checkouts):

```text
CI-Only: filter=544_blocking_collection platforms=macos-arm64 repeat=20
```

## Repository Map & Style

| Area | Path |
|---|---|
| Roslyn front-end, project loading | [`src/Csharpc/Frontend`](../src/Csharpc/Frontend), [`src/Csharpc/Driver`](../src/Csharpc/Driver) |
| CFG -> LLVM IR lowering | [`src/Csharpc/CodeGen`](../src/Csharpc/CodeGen) (`FunctionCodeGen.*.cs`) |
| BCL intrinsics | [`src/Csharpc/CodeGen/Intrinsics.cs`](../src/Csharpc/CodeGen/Intrinsics.cs) |
| C# corelib contracts & shims | [`src/Csharpc/corelib`](../src/Csharpc/corelib) |
| Sliced CoreLib types (`CsharpcUpstream.dll`) | [`src/Csharpc/upstream-types`](../src/Csharpc/upstream-types) |
| C runtime (`csrt`) | [`src/runtime`](../src/runtime) |
| MSBuild SDK & LLVM C bindings | [`src/Csharpc.Sdk`](../src/Csharpc.Sdk), [`src/Csharpc/Llvm`](../src/Csharpc/Llvm) |

- **Debugging:** Use `--dump-cfg`, `--dump-il`, `--emit llvm-ir -O0`, `CSHARPC_TRACE=1`, and `gdb` (release `libLLVM` builds lack assertions; see [13 — Debugging](13-debugging.md) and [02 — Architecture](02-architecture.md)).
- **Code & commit style:** C# 14, file-scoped namespaces, comments explaining *why*; imperative commit summary, explanatory body, and zero AI/tool attribution or `Co-Authored-By` trailers.
