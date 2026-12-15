# ADR 0019 — Compile-time dynamic binding

- **Status:** Accepted and implemented (2026-10-30; IL support 2026-10-31).
- **TL;DR:** Replaces `Microsoft.CSharp` and DLR runtime interpretation with compile-time Roslyn speculative binding per dynamic site and runtime method table, yielding ~5x faster dynamic calls and pay-for-play binary size.
- **Related:** [ADR 0006](0006-closed-world-compilation.md), [ADR 0010](0010-il-frontend.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0018](0018-reflection-metadata.md).

## Why

Compiling `Microsoft.CSharp` + `System.Linq.Expressions` from framework IL pulls in ~3.7 MB of runtime binder code, Reflection.Emit dependencies, and slow interpreted call sites (while NativeAOT fails on `value.GetType()` or trimmed dynamic targets). Because csharpc compiles a closed world, every runtime method table is known ahead of time.

## Decision

```text
dynamic call site (source IOperation or IL CallSite<T>)
  |
  v  fixed-point dispatch per reachable operand MT combination
[ switch (operand.mt) ]
  |-- known MT -> speculatively Roslyn-bound helper (direct call)
  +-- invalid  -> RuntimeBinderException (Microsoft.CSharp message)
```

- **Per-site dispatch (`ModuleCodeGen.Dynamic*.cs`, `DynamicSite.cs`):** Each `dynamic` operation emits a dispatch function switching on operand method tables, re-emitted across the codegen fixed point as new types appear (`DynamicErasure.cs` erases `dynamic` to `object` so `List<dynamic>` matches `List<object>`).
- **Case planning (`ModuleCodeGen.DynamicBinding.cs`):** Emits cases per operand role: receivers carrying the member name, arguments implicitly convertible to candidate parameters (plus depth-2 generic inference), operator operands, and conversions, pruning combinations that bind to the default error.
- **Speculative Roslyn binding:** Each `(site, operand MT tuple)` binds speculatively (`SemanticModel.TryGetSpeculativeSemanticModel`) at the site using `CSharpArgumentInfo` rules (best accessible runtime type, static type, constant, struct mutation, `AddAssign` -> `Add` + convert). Unreachable/uncompilable library cases throw `NotSupportedException` at runtime only; binder errors throw `RuntimeBinderException` with `Microsoft.CSharp` messages (`Strings.resx`).
- **`ExpandoObject` & `DynamicObject`:** Route through `corelib/Dynamic/DynamicObjects.cs` (`TryGetMember`/`TryInvokeMember` fallback chains); custom `IDynamicMetaObjectProvider` types throw `NotSupportedException`.

### From IL (2026-10-31)

`FunctionCodeGen.IlDynamic.cs`, `ModuleCodeGen.DynamicIl.cs`, and `Frontend/DynamicBinding.Il.cs` lower `csc`-emitted `CallSite<T>` / `<>o__N` patterns into the same `DynamicSite` dispatchers:

- Pre-pass folds `CallSite<TDelegate>.Create(Binder.*)` guards away (omitting `CallSite` and the runtime binder entirely), decodes `CSharpArgumentInfoFlags` (`UseCompileTimeType`, `IsStaticType`, constants, `ref`/`out`) and `CSharpBinderFlags` (`InvokeSimpleName`, `BinaryOperationLogical`, `ValueFromCompoundAssignment`), and calls the site function at `Target.Invoke`.
- Speculative binding runs via `GetSemanticModel(tree, ignoreAccessibility: true)` filtered through `IsSymbolAccessibleWithin`, matching `csc` across private/internal IL members (`tests/run.sh --via-il`, `tests/projects/il/IlDynamicApp`).

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Compile-time speculative Roslyn dispatch** | **Chosen** | 5M-iter loop runs in `62–70 ms` (vs `308–403 ms` JIT); `using-dynamic` is `28 KB` (vs NativeAOT `3.7 MB`) |
| `Microsoft.CSharp` + DLR interpreter from IL | Rejected | >10 min `-O0` compile, Reflection.Emit gaps, 3.7 MB size floor, slower interpreted calls |

- **Known bounds:** Compile time scales with `sites x relevant types` (`CSHARPC_DYNAMIC_TRACE=1`); `await` on `dynamic`, `dynamic` by `ref`/`out`, generic inference deeper than 2 levels, and custom meta-objects report explicit diagnostics / `NotSupportedException`. (`Task<T>` now emits per-`T` method tables via `ModuleCodeGen.TaskTypes.cs`, [10-async.md](../10-async.md).)
