# ADR 0003 — Roslyn CFG as the mid-level IR

- **Status:** Accepted (2026-10-22)
- **TL;DR:** csharpc lowers from Roslyn's `ControlFlowGraph` and flow captures (its MIR) rather than structured `IOperation` trees.
- **Related:** [02-architecture.md](../02-architecture.md#flow-captures-and-lvalue-captures), [03-lowering.md](../03-lowering.md), [ADR 0001](0001-roslyn-as-frontend.md)

## Why

Lowering structured syntax/`IOperation` trees directly forces the code generator to reimplement short-circuit evaluation, pattern matching, evaluation-order spilling, `using`/`foreach`, and `goto` across complex control flow.

## Decision

- Lower each method from `ControlFlowGraph.Create(...)` (`Microsoft.CodeAnalysis.FlowAnalysis`), mapping every reachable CFG basic block 1:1 to an LLVM basic block.
- Materialize Roslyn **flow captures** as entry-block `alloca` slots (address-holding `alloca` slots for lvalue captures) and let LLVM `mem2reg` promote them to SSA.
- Emit separate CFGs for field/property initializers (chained into constructors) and local functions (`GetLocalFunctionControlFlowGraph`), while lowering explicit `IOperation` expressions inside each block.

## Trade-offs & alternatives

- **Small control-flow layer (~150 lines):** Roslyn guarantees C# left-to-right evaluation order and lowers loops, `&&`/`||`, `?:`, `??`, `?.`, `switch`, and patterns; `--dump-cfg` gives a free MIR dump.
- **Lvalue subtlety & pattern overhead:** Codegen must respect address-typed captures ([02-architecture.md](../02-architecture.md#flow-captures-and-lvalue-captures)), route `try`/`finally` region exits explicitly, and rely on SROA or pattern checks where CFG `foreach` uses enumerator structs.
- **Alternatives rejected:** Lowering `IOperation` trees directly (duplicates CFG lowering and risks evaluation-order bugs); building a custom post-CFG MIR (unneeded complexity while LLVM handles SROA and optimization).
