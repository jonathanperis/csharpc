# ADR 0026 — Shared generics for reference types

- **State:** Active (`src/Csharpc/CodeGen/SharedGenerics.cs`, default-on; `--no-shared-generics` or `CSHARPC_SHARED_GENERICS=0` opt-out)
- **Summary:** Generic types and methods over reference-type arguments (and canonicalizable generic structs containing them) compile once per positional `__Canon0`..`__Canon7` shape with constant closed-world dictionaries.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0012](0012-stack-traces.md), [ADR 0018](0018-reflection-metadata.md), [03-lowering.md](../03-lowering.md#generics)

## Rationale

Full monomorphization multiplies IR lowering, LLVM optimization time, and peak memory by `(generic methods) × (distinct reference types)`. Compiling pointer-uniform reference instantiations once per canonical shape cuts duplicate work before optimization while keeping value-type layouts exact and unboxed.

## Current Design

- **Positional canonical markers (`src/Csharpc/CodeGen/SharedGenerics.cs`):** Up to `MarkerCount = 8` positional markers (`__Canon0`..`__Canon7`) replace reference-type leaves in pre-order across flattened class and method arguments, keeping distinct slots separate (e.g., `Pair<__Canon0, __Canon1>`). Value types stay monomorphized except canonicalizable generic structs (`IsCanonicalizableStruct`: `Nullable<T>`, `Span<T>`, `Memory<T>`, span enumerators, and generic structs whose type-parameter-dependent fields are type parameters, references, or recursively canonicalizable structs without fixed-size buffers). `IsPlainReference` covers classes, interfaces, 1D SZ arrays, and delegates with up to `21` type parameters; multi-dimensional arrays, larger delegates, nested enums over reference types, and instantiations exceeding 8 leaves stay exact.
- **Constant closed-world dictionaries (`src/Csharpc/CodeGen/ModuleCodeGen.SharedDictionaries.cs`, `src/Csharpc/CodeGen/FunctionCodeGen.SharedGenerics.cs`):** Because the closed world reaches every exact instantiation at compile time, dictionaries are flat constant pointer arrays covering `SharedHandle` entries (casts, `typeof`/type tests with `TypeTest` to `TypeOf` promotion, arrays, allocations, interfaces, nested method dictionaries, delegate types/targets/thunks, static fields, class-init descriptors, generic virtual dispatchers, `Task<T>` tables, equality functions, and default comparers) — zero runtime locks or lazy helpers.

```text
Instance method (class):       this --> MT --> vtable[slot] --> dict[entry]
Static / generic / struct:     hidden trailing dict* arg    --> dict[entry]
```

- **GC, EH, dispatch, reflection & front-ends:** Exact method tables remain 1-per-instantiation (`GetType()`, `is List<string>`). Conservative GC scans pointer slots without frame maps; `catch (T)` tests a dictionary slot inside a catch-all clause; array stores run `SharedArrayStoreCheck` (fast exact-MT equality with fallback to `csrt_array_store_check`); shared interface dispatch calls `csrt_interface_slots_cached_shared` (`src/runtime/csrt.c`, validating interface identity alongside MT); delegates get per-instantiation `$exact` forwarders so `Delegate.Method` and equality stay exact; stack traces emit open definition names matching .NET. Both Roslyn and `src/Csharpc/Frontend/Il` lower through the same canonicalization and dictionary helpers.
- **Opt-outs & diagnostics (`src/Csharpc/CodeGen/ModuleCodeGen.GenericReport.cs`):** `s_exactDefinitions` keeps `EqualityComparer<T>`, `Comparer<T>`, `EqualityComparerImpl<T>`, `DefaultEqualityComparer<T>`, `ComparerImpl<T>`, and `DefaultComparer<T>` exact for per-instantiation devirtualization; coroutines, runtime async, `AsyncBuilderCore.Await*` over csharpc state machines, signatures failing `SameSignature`, and definitions matching `CSHARPC_SHARED_GENERICS_EXCLUDE` also stay exact. `CSHARPC_GENERIC_REPORT=<file>` appends one tab-separated line per lowered generic instantiation (canonical form, dictionary slot count, LLVM symbol, and exact reason); `--no-shared-generics` or `CSHARPC_SHARED_GENERICS=0` disables sharing globally.

## Trade-offs

- **Rejected — monomorphize + LLVM `mergefunc` / ICF:** Still pays full lowering, optimization, and peak memory before functions can be merged.
- **Rejected — size-generic value-type sharing:** Varying struct sizes and layouts force boxing or dynamic field offsets on every access.
- **Rejected — lazy runtime dictionaries:** Unnecessary in a closed world; eager constant arrays avoid locks and helper stubs.
- **Accepted costs:** One extra pointer slot per shared generic class method table (populated only when canonical code reads its dictionary), indirect dictionary loads for canonical type handles, and `$exact` delegate forwarders.
