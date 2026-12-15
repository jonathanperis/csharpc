# ADR 0001 — Roslyn as the C# front-end

- **Status:** Accepted (2026-10-22)
- **TL;DR:** csharpc delegates all C# lexing, parsing, binding, diagnostics, and initial CFG lowering to Roslyn's public API and owns LLVM IR codegen from `ControlFlowGraph` onward.
- **Related:** [04-runtime.md](../04-runtime.md), [10-async.md](../10-async.md), [01-prior-art.md](../01-prior-art.md#why-source-to-llvm-first-and-the-hybrid-with-il), [ADR 0003](0003-roslyn-cfg-as-mir.md), [ADR 0010](0010-il-frontend.md), [ADR 0014](0014-compile-time.md)

## Why

Reimplementing a C# 14 front-end (overload resolution, generic type inference, nullable analysis, definite assignment, and diagnostics) would take years and still drift from `csc`. Like `gollvm` reusing `gofrontend`, csharpc reuses the official C# compiler through its public semantic API.

## Decision

- Use `Microsoft.CodeAnalysis.CSharp` (`CSharpCompilation`, symbols, `IOperation`, `ControlFlowGraph`) strictly through its public API (`src/Csharpc/Frontend/RoslynFrontend.cs`).
- Bind user code against the real `.NET` reference assemblies so API shapes, diagnostics, and overload resolution match `csc` verbatim.
- Lower Roslyn's `ControlFlowGraph` directly to LLVM IR; features Roslyn lowers only internally (closures, iterators, `async`/`await`, string-interpolation handlers) are lowered by csharpc ([ADR 0003](0003-roslyn-cfg-as-mir.md), [10-async.md](../10-async.md)).
- Eliminate Roslyn JIT warm-up (~1.4 s on small compiles) via ReadyToRun images and prebuilt NativeAOT binaries (`tools/publish-native.sh`, [ADR 0014](0014-compile-time.md)).

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Public Roslyn API** | Chosen | Full C# 14 parity from day one; identical compiler errors to `csc` |
| **Custom C# front-end** | Rejected | Multi-year detour with permanent compatibility drift |
| **Roslyn internal bound tree** | Rejected | Couples compiler to unstable internals and requires a Roslyn fork |
| **IL-only consumption** | Deferred -> Added later | Rejected as primary source path ([01-prior-art.md](../01-prior-art.md#why-source-to-llvm-first-and-the-hybrid-with-il)); later layered on for NuGet/framework IL and `csharpc app.dll` ([ADR 0010](0010-il-frontend.md)) |
