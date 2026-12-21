# ADR 0019 — Compile-time dynamic binding

- **State:** Active (`src/Csharpc/CodeGen/ModuleCodeGen.Dynamic*.cs`, `FunctionCodeGen.Dynamic.cs`, `FunctionCodeGen.IlDynamic.cs`, `Frontend/DynamicBinding.Il.cs`)
- **Summary:** Replaces `Microsoft.CSharp` and DLR run-time interpretation with compile-time Roslyn speculative binding per dynamic site and operand method table.
- **Related:** [ADR 0006](0006-closed-world-compilation.md), [ADR 0010](0010-il-frontend.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0018](0018-reflection-metadata.md), [10-async.md](../10-async.md)

## Rationale

Compiling `Microsoft.CSharp` and `System.Linq.Expressions` from framework IL pulls in megabytes of run-time binder machinery, `Reflection.Emit` dependencies, and slow interpreted call sites. In a closed-world compilation every reachable run-time method table is known ahead of time, so dynamic sites can dispatch directly to statically bound targets.

## Current Design

```text
dynamic site (source IOperation or IL CallSite<T>)
  -> fixed-point dispatch per reachable operand MT tuple
  -> switch (operand.mt)
       |-- matching MT -> speculatively Roslyn-bound helper (direct call)
       +-- invalid     -> RuntimeBinderException (Microsoft.CSharp message)
```

- **Per-site dispatch (`DynamicSite.cs`, `ModuleCodeGen.Dynamic.cs`, `FunctionCodeGen.Dynamic.cs`):** Each `dynamic` operation lowers to a dispatch function switching on operand method tables, re-emitted across codegen's fixed point as new types appear. `DynamicErasure.cs` erases `dynamic` to `object` so generic types like `List<dynamic>` and `List<object>` share layout, statics, and method tables.
- **Case planning & binding (`ModuleCodeGen.DynamicBinding.cs`):** Groups operand types into dispatch cases per role (receiver, argument, operator, conversion) and binds each tuple via `SemanticModel.TryGetSpeculativeSemanticModel` at the site. Binder failures throw `RuntimeBinderException` with `Microsoft.CSharp` messages (`Strings.resx`); unbindable cases throw `NotSupportedException` only if executed.
- **Dynamic objects (`ModuleCodeGen.DynamicObjects.cs`, `src/Csharpc/corelib/Dynamic/DynamicObjects.cs`):** Implements `ExpandoObject` and `DynamicObject` `Try*` fallback chains directly; custom `IDynamicMetaObjectProvider` types throw `NotSupportedException`.
- **`Task<T>` identity:** Per-`T` task method tables (`ModuleCodeGen.TaskTypes.cs`) let dynamic sites distinguish `Task<T>` instantiations ([10-async.md](../10-async.md)).

### From IL

`FunctionCodeGen.IlDynamic.cs`, `ModuleCodeGen.DynamicIl.cs`, and `Frontend/DynamicBinding.Il.cs` lower `csc`-emitted `CallSite<T>` sites into the same `DynamicSite` dispatchers:

- Decodes `CallSite<TDelegate>.Create(Binder.*)` creation, `CSharpArgumentInfoFlags` (`UseCompileTimeType`, `IsStaticType`, constants, `ref`/`out`), and `CSharpBinderFlags` directly into site calls, omitting `CallSite<T>` and the run-time binder.
- Binds inside a synthesized stub method via `Compilation.GetSemanticModel(tree, ignoreAccessibility: true)` and verifies every chosen member against the call site's real context type with `Compilation.IsSymbolAccessibleWithin`.

## Trade-offs

| Option | Outcome | Reason |
|---|---|---|
| **Compile-time speculative Roslyn dispatch** | **Chosen** | Direct calls on known method tables, pay-for-play binary size, and no `Reflection.Emit` dependency |
| `Microsoft.CSharp` + DLR interpreter from IL | Rejected | Heavy compile time, multi-megabyte binder floor, `Reflection.Emit` gaps, and interpreted dispatch overhead |

- **Known bounds:** Compile time scales with sites × relevant types (`CSHARPC_DYNAMIC_TRACE=1`). Dynamically bound `GetAwaiter`, fallback calls into a run-time binder, and custom `IDynamicMetaObjectProvider` implementations report explicit diagnostics or `NotSupportedException`.
