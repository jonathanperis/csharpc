# Contributing to csharpc

Welcome! Every program compiled by `csharpc` must match real `.NET` (`dotnet run`) byte for byte on stdout and exit code, so please never edit `.expected` files by hand.

To keep the backlog focused, open issues are capped at **10** at a time (excluding standing infrastructure trackers such as `#633`). Every change follows the same flow: open an issue first, work on a branch from `main`, open a pull request with `Fixes #N`, wait for green CI, merge, and close the issue ([full workflow in AGENTS.md](../AGENTS.md#workflow-issue-branch-pr-report)).

## Set up your environment

Install the `.NET 11` SDK, `LLVM 20` (`libLLVM-20`), and `clang` (see [Quick Start](getting-started.md) and [README](../README.md#quick-install)), then build the compiler and run the core suites:

```bash
dotnet build src/Csharpc -c Release
tests/run.sh --all-opts          # differential suite (-O0 and -O2)
tests/conformance.sh -j 4        # 195-program conformance corpus
tests/conformance2.sh -j 4       # 258-program adversarial conformance corpus
```

## Add a regression sample

Every bug fix should include a minimal sample under `tests/samples/`:

1. Write a deterministic, warning-free program in `tests/samples/NNN_name.cs`.
2. Record real `.NET`'s output with `tests/run.sh --regen NNN_name` (creates `.expected`, plus `.exitcode` or `.stdin` when needed).
3. Verify it passes at both optimization levels with `tests/run.sh --all-opts NNN_name`.

## Filing bugs and passing CI

- **Great bug reports** include a minimal C# reproducer, the output from `dotnet run`, the output or diagnostic from `csharpc`, and whether the issue happens at `-O0`, `-O2`, or both.
- **Merge bar:** Pull requests must pass all six `test (<platform>)` jobs (`x86-64`, `arm64`, `macos-arm64`, `windows-x64`, `windows-arm64`, and `wasm32-wasi`). Any change touching `src/**` must also pass the `Bootstrap` checks (`Roslyn hosted from IL` and `csharpc compiles csharpc (-O2)`; `-O0` runs on pushes to `main` and nightly). Docs-only commits skip compiler suites when an ancestor is already green. See [Testing & CI](testing.md) for details.
- **Targeted CI:** When investigating a specific flake on a `ci/<topic>` branch, add a `ci/targets` file or a commit trailer `CI-Only: filter=... platforms=... repeat=...`. Targeted runs are diagnostic only and do not gate merges (`gh workflow run` returns HTTP 403 from standard checkouts).

## Where things live and coding style

| Area | Location |
|---|---|
| Front-end, driver, and MSBuild SDK | [`src/Csharpc/Frontend`](../src/Csharpc/Frontend), [`src/Csharpc/Driver`](../src/Csharpc/Driver), [`src/Csharpc.Sdk`](../src/Csharpc.Sdk) |
| CFG to LLVM IR, intrinsics, and LLVM bindings | [`src/Csharpc/CodeGen`](../src/Csharpc/CodeGen), [`Intrinsics.cs`](../src/Csharpc/CodeGen/Intrinsics.cs), [`src/Csharpc/Llvm`](../src/Csharpc/Llvm) |
| Corelib contracts, CoreLib slice, and C runtime (`csrt`) | [`src/Csharpc/corelib`](../src/Csharpc/corelib), [`src/Csharpc/upstream-types`](../src/Csharpc/upstream-types), [`src/runtime`](../src/runtime) |

For debugging internals, `--dump-cfg`, `--dump-il`, `--emit llvm-ir -O0`, `CSHARPC_TRACE=1`, and `gdb` are your best friends ([CLI Reference](cli-reference.md), [Debugging](debugging.md), [Architecture](architecture.md)).

Follow the surrounding style: C# 14 with file-scoped namespaces and nullable enabled, comments that explain *why* rather than *what*, imperative commit summaries, and zero AI or tool attribution in commits, PR descriptions, or repository files.
