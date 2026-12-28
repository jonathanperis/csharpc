# ADR 0018 — Compile-time reflection metadata

- **State:** Active (pay-for-play; `src/Csharpc/CodeGen/ModuleCodeGen.Reflection*.cs`, `src/Csharpc/corelib/Reflection/`)
- **Summary:** Emits packed constant metadata tables, invoke stubs, and assembly type lists only for types and members rooted by trimming dataflow, directives, or known reflection queries.
- **Related:** [corelib.md](../corelib.md#type-metadata-systemtype-reflection), [ADR 0006](0006-closed-world-compilation.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [compatibility.md](../compatibility.md#expression-trees)

## Rationale

Frameworks such as ASP.NET Core DI, routing, and `System.Text.Json` inspect constructors, methods, properties, events, nullability, and attributes at run time. Shipping full IL metadata defeats dead-code stripping and inflates closed-world binaries, while returning empty lists causes silent divergence from .NET.

## Current Design

- **Dataflow rooting (`ModuleCodeGen.Dataflow.cs`, `FunctionCodeGen.Dataflow.cs`, `FunctionCodeGen.TypeofLocals.cs`):** Propagates `[DynamicallyAccessedMembers]` across parameters, returns, attributes, open DI pairs, `BindingFlags`-scoped `typeof(X).Get*` lookups, live-instance `GetType()` hierarchies, and `ldtoken` / expression-tree member records (`ModuleCodeGen.MemberRecords.cs`).
- **Closed-world generics & directives:**
  - `ModuleCodeGen.MakeGeneric.cs`, `ModuleCodeGen.KeyedTypeFlow.cs`, and `ModuleCodeGen.ReflectionRoots.cs` track `Type` and `MethodInfo` flow (including keyed `Dictionary<string, Type>` registries) so `MakeGenericType` / `MakeGenericMethod` compile only reachable instantiations (plus `--reflectiondata:all` support).
  - `ModuleCodeGen.DynamicDependency.cs` applies `[DynamicDependency]` roots from lowered methods and their types' fields; `ModuleCodeGen.RdXml.cs` honours `--rdxml` / `RdXmlFile` directives and canonical generic templates; `ModuleCodeGen.TypeMapping.cs` builds `System.Runtime.InteropServices.TypeMapping` external and proxy tables under NativeAOT trimming rules.
- **Packed, compressed tables & lazy invokers (`src/runtime/csrt.h`, `src/runtime/type.c`, `src/Csharpc/corelib/Reflection/`):**
  - `ModuleCodeGen.Reflection.cs` emits `csrt_ReflectionInfo` with `csrt_MethodRecord`, `csrt_PropertyRecord`, `csrt_FieldRecord`, `csrt_EventRecord`, and `csrt_AttributeData`, read by `Members.cs`, `Properties.cs`, `Fields.cs`, `Events.cs`, `Invokers.cs`, `AttributeLookup.cs`, and `CompilerAttributes.cs`.
  - `ModuleCodeGen.ReflectionCompress.cs` packs large `csrt_ReflectionTable`, `csrt_DelegateMethodTable`, and `csrt_VirtualDelegateMethodTable` payloads above `8,192` bytes into a shared deduplicated pointer pool plus DEFLATE blobs inflated lazily once in `src/runtime/type.c`.
  - `ModuleCodeGen.LazyInvokers.cs` emits method `Invoke` / `CreateDelegate` stubs only when `RuntimeMethodInfo.Invoke` or `CreateDelegate` is lowered (constructors and property accessors keep eager invokers).
- **Nullability & assembly lists:** `ModuleCodeGen.NullableAttributes.cs` and `ModuleCodeGen.FrameworkNullable.cs` emit `[NullableContext]` and `[Nullable]` metadata for source and framework members (`NullabilityInfoContext.cs`). `ModuleCodeGen.AssemblyTypes.cs` emits `Assembly.GetTypes()`, `ExportedTypes`, and `Module.GetTypes` in `TypeDef` order for IL assemblies and `csc` order for source assemblies (`Assembly.cs`).
- **Explicit boundaries:** Programs without reflection carry zero tables or stubs; unkept member kinds, uncompiled `MakeGenericType` shapes, `Reflection.Emit`, and unmodeled metadata throw `NotSupportedException`.

## Trade-offs

| Option | Outcome | Reason |
|---|---|---|
| **Dataflow-rooted packed/compressed tables + lazy invokers** | **Chosen** | Zero cost when unused; matches NativeAOT trimming and runs ASP.NET Core / `System.Text.Json` |
| Full IL metadata tables | Rejected | Multi-megabyte binary bloat that defeats closed-world dead-code stripping |
| Empty/null answers for unkept members | Rejected | Silent behavioral divergence from .NET instead of explicit `NotSupportedException` |

## Addendum (2026-12-28)

Commit `39f21fce` further packs `TypeInfo` `names`/`lazy_names` with DEFLATE and moves metadata `MethodTable`s into `.rodata` with zero relocations, reducing RELRO pressure, startup fixups, and binary size on reflection-heavy programs.
