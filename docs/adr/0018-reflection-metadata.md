# ADR 0018 — Compile-time reflection metadata

- **Status:** Accepted and implemented (2026-10-25; extended 2026-11-06/07 for events, backing fields, `[Nullable]`, `Assembly.GetTypes`).
- **TL;DR:** Emits packed constant metadata tables and invoke stubs only for members reached via `[DynamicallyAccessedMembers]`, constant `typeof(X).Get*` calls, and expression trees, matching NativeAOT's closed-world boundary.
- **Related:** [12-corelib.md](../12-corelib.md#type-metadata-systemtype-reflection), [ADR 0006](0006-closed-world-compilation.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [18-compatibility.md](../18-compatibility.md#expression-trees).

## Why

ASP.NET Core DI, routing, and Kestrel inspect constructors, default parameters, attributes, and properties at startup (`OptionsManager<>`, `PropertyHelper`). Shipping full IL metadata bloats closed-world binaries and defeats dead-code stripping, while silently returning empty lists breaks framework code.

## Decision

`ModuleCodeGen.Reflection.cs` generates compile-time tables pay-for-play, read by `src/Csharpc/corelib/Reflection/`:

- **Dataflow rooting:** Keeps member metadata (`PublicConstructors`, `NonPublicMethods`, `PublicEvents`, etc.) when:
  - `typeof(X)` flows into a `[DynamicallyAccessedMembers]` parameter or generic argument (`NoteDynamicallyAccessed*`), including open DI pairs (`ServiceDescriptor(typeof(IOptions<>), typeof(OptionsManager<>))`) instantiated over closed types;
  - `typeof(X).GetMethod/GetProperty/GetField/GetEvent/GetConstructor(...)` targets a statically known `X` (`NoteReflectedType`, plus simple `var t = typeof(C)` locals via `FunctionCodeGen.TypeofLocals.cs`);
  - expression trees or `ldtoken` instructions reference members (`ModuleCodeGen.MemberRecords.cs`), while dynamic-code feature switches fold `false` so libraries choose reflection fallbacks.
- **Packed constant tables (`src/runtime/csrt.h`, `corelib/Reflection/`):**
  - `csrt_ReflectionInfo` & `csrt_MethodRecord`: constructors, methods, parameter defaults, `object Invoke(object, object[])` stubs, and `CreateDelegate` targets (`TargetInvocationException` wrapping matches `.NET`).
  - `csrt_PropertyRecord`, `csrt_FieldRecord`, `csrt_EventRecord`: fields follow CoreCLR order (instance, static, constant, non-private base fields) and include compiler-generated field-like event backing fields (`EventBackingFieldRecord`).
  - `csrt_AttributeData` (`AttributeData.cs`, `SourceAttributes.cs`, `NullableAttributes.cs`): reproduces `[CompilerGenerated]`, `[DebuggerBrowsable]`, `[ParamArray]`, `[Extension]`, pseudo-custom attributes (in CoreCLR's `GetCustomAttributes` vs `GetCustomAttributesData` order), and `[NullableContext]`/`[Nullable]` annotations matching `csc`.
  - `Assembly` lists (`ModuleCodeGen.AssemblyTypes.cs`): answers `GetTypes()`, `ExportedTypes`, `EntryPoint`, and `GetReferencedAssemblies()` from compiled-in lists.
- **Pay-for-play & explicit failures:** Programs with no reflection carry zero tables or stubs. Unkept member kinds, uncompiled `MakeGenericType` shapes, `Reflection.Emit`, and unmodeled synthesized attributes throw `NotSupportedException` instead of answering wrong. `Type.GetInterfaces()` keeps all implemented interfaces per JIT order (`#589`), while `CallingConvention` / `[DllImport]` / array-generic queries match NativeAOT (`#588`).

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Dataflow-rooted packed tables + invoke stubs** | **Chosen** | Zero bloat when unused; runs ASP.NET Core DI/Kestrel/TechEmpower identically to NativeAOT |
| Shipping full IL metadata tables | Rejected | Multi-megabyte binary bloat and defeats closed-world dead-code stripping |
| Returning `null`/empty on unkept members | Rejected | Silent divergence from `.NET` instead of explicit `NotSupportedException` |

<details>
<summary>Implementation details & coverage boundaries</summary>

- **`[Nullable]` / `[NullableContext]` (`ModuleCodeGen.NullableAttributes.cs`):** Reads declaration syntax annotations with codegen's nullable context disabled, encodes preorder type bytes (`0` oblivious, `1` not null, `2` nullable), and votes per member/type (`samples/1222` + random fuzzing). Records, delegates, indexers, primary constructors, constrained type params, and `ReturnParameter` remain marked unknown (untyped queries throw `NotSupportedException`).
- **Assembly type lists (`Assembly.GetTypes`, `ExportedTypes`, `EntryPoint`):** IL assemblies read `TypeDef` directly; source assemblies emit once with Roslyn (`csc` order including `<>c`, closures, state machines). Framework assembly type lists, source `ModuleVersionId`, and `Type.MetadataToken` throw `NotSupportedException`.
- **Tests:** `tests/samples/604`, `617`, `623`, `667`, `990`–`994`, `1070`–`1073`, `1222`, and `tests/projects/il/IlTypesApp`.

</details>
