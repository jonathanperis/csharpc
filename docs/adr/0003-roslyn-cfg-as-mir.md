# ADR 0003 — Roslyn `ControlFlowGraph` as Mid-Level IR

- **State:** Active (`src/Csharpc/CodeGen/FunctionCodeGen.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.Cfgs.cs`, `src/Csharpc/CodeGen/ClosureAnalysis.cs`)
- **Summary:** csharpc lowers C# methods from Roslyn's `ControlFlowGraph` and flow captures rather than from structured `IOperation` trees.
- **Related:** [02-architecture.md](../02-architecture.md#flow-captures-and-lvalue-captures), [03-lowering.md](../03-lowering.md), [ADR 0001](0001-roslyn-as-frontend.md)

## Rationale

Lowering structured syntax or `IOperation` trees directly forces the code generator to reimplement short-circuit evaluation, pattern matching, evaluation-order spilling, `using`/`foreach`, and `goto` across nested regions. Roslyn's CFG already resolves those rules while preserving C# left-to-right evaluation order.

## Current Design

- **1:1 block mapping:** Creates a `ControlFlowGraph` via `ControlFlowGraph.Create(...)` (`Microsoft.CodeAnalysis.FlowAnalysis`) and maps each reachable CFG basic block directly to an LLVM basic block.
- **Flow captures as stack slots:** Materializes Roslyn flow captures as entry-block `alloca` slots (address-holding `alloca` slots for lvalue captures) and relies on LLVM `mem2reg`/SROA to promote them to SSA.
- **Nested & initializer CFGs:** Lowers separate CFGs for field/property initializers, local functions (`GetLocalFunctionControlFlowGraph`), and anonymous functions (`GetAnonymousFunctionControlFlowGraph`), while lowering `IOperation` expressions inside each block.

## Trade-offs

- **Small control-flow layer:** Roslyn handles loops, `&&`/`||`, `?:`, `??`, `?.`, `switch`, and pattern matching; `--dump-cfg` exposes the MIR directly for debugging.
- **Address-typed captures & structured exits:** Codegen must preserve lvalue capture indirection ([02-architecture.md](../02-architecture.md#flow-captures-and-lvalue-captures)), route `try`/`finally` region exits explicitly, and rely on SROA for enumerator structs produced by CFG lowering.
- **Alternatives rejected:** Lowering `IOperation` trees directly (duplicates CFG lowering and risks evaluation-order bugs); introducing a custom post-CFG MIR (unnecessary complexity while LLVM handles SROA and optimization).
