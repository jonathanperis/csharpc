# ADR 0001 — Hybrid Roslyn and IL Front-End

- **State:** Active (`src/Csharpc/Frontend/RoslynFrontend.cs`, `tools/publish-native.sh`)
- **Summary:** csharpc uses Roslyn's public API for C# source compilation and pairs it with an IL front-end for DLLs, NuGet packages, and framework IL.
- **Related:** [01-prior-art.md](../01-prior-art.md#why-source-to-llvm-first-and-the-hybrid-with-il), [04-runtime.md](../04-runtime.md), [10-async.md](../10-async.md), [ADR 0003](0003-roslyn-cfg-as-mir.md), [ADR 0010](0010-il-frontend.md), [ADR 0014](0014-compile-time.md)

## Rationale

Reimplementing C# lexing, parsing, overload resolution, generic inference, nullable analysis, and diagnostics would drift from `csc` and require years of maintenance. Reusing Roslyn's public API guarantees language parity, while pairing it with an IL front-end covers binary-only dependencies and sliced framework assemblies without requiring source for every library.

## Current Design

- **C# source path (`src/Csharpc/Frontend/RoslynFrontend.cs`):** Uses `Microsoft.CodeAnalysis.CSharp` (`CSharpCompilation`, symbols, `IOperation`, `ControlFlowGraph`) strictly through its public API.
- **Reference parity & generators:** Binds user code against real `.NET` reference assemblies and runs source generators per project (or implicit SDK generators for single files).
- **Direct CFG lowering:** Lowers Roslyn's `ControlFlowGraph` to LLVM IR; features Roslyn lowers only internally (closures, iterators, `async`/`await`, interpolated string handlers) are lowered by csharpc ([ADR 0003](0003-roslyn-cfg-as-mir.md), [10-async.md](../10-async.md)).
- **IL path:** Consumes compiled DLLs, NuGet packages, and framework IL through the IL front-end ([ADR 0010](0010-il-frontend.md)).
- **Compiler start-up:** Eliminates Roslyn JIT warm-up via ReadyToRun images and prebuilt NativeAOT binaries (`tools/publish-native.sh`, [ADR 0014](0014-compile-time.md)).

## Trade-offs

| Option | Outcome | Reason |
|---|---|---|
| **Public Roslyn API** | Chosen (source) | Full C# language and diagnostic parity with `csc` without maintaining a fork |
| **IL front-end** | Chosen (binaries) | Consumes NuGet, DLL, and framework IL directly ([ADR 0010](0010-il-frontend.md)) |
| **Custom C# front-end** | Rejected | High maintenance cost with permanent compatibility drift |
| **Roslyn internal bound tree** | Rejected | Couples the compiler to unstable internals and forces a Roslyn fork |
