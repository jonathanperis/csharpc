# 12 — Corelib and Framework IL

**At a Glance:** csharpc binds user code against real `.NET` reference assemblies (`Microsoft.NETCore.App.Ref`), then resolves every BCL member through a **3-tier implementation pipeline** ([ADR 0023](adr/0023-framework-il-first.md)).

```text
User call (bound to Microsoft.NETCore.App.Ref metadata)
  |
  +--> 1. Intrinsics (CodeGen/Intrinsics.cs)      -> LLVM / libm / csrt_*
  |
  +--> 2. Corelib C# (CsharpcCoreLib.dll)         -> contracts & shadows
  |
  +--> 3. Framework IL (CsharpcUpstream.dll /     -> .NET CoreLib &
  |       shared/Microsoft.NETCore.App/)             framework IL
  |
  +--> 4. Missing                                 -> CSLLVM0002 error
```

For example: `new ArraySegment<int>(arr, 1, 3).Slice(1)` binds via Roslyn to `System.ArraySegment<int>.Slice(int)` and lowers as `CsharpcCoreLib.ArraySegmentImpl<int>.Slice(int)`, while `List<T>`, `Dictionary<K,V>`, and `System.Linq` lower directly from `.NET`'s own IL.

| Component | Purpose | Key Files |
|---|---|---|
| **Corelib C# sources** | Runtime contracts, OS interop, reflection, remaining shadows | `src/Csharpc/corelib/*.cs` (`CsharpcCoreLib.dll`) |
| **Corelib compiler & cache** | Builds/caches `~/.cache/csharpc/corelib-<key>.dll` | `Frontend/CoreLibAssembly.cs`, `CodeGen/CoreLib.cs` |
| **Corelib codegen** | `CoreIntrinsics`, property captures, array/string interfaces | `FunctionCodeGen.CoreLib.cs`, `ModuleCodeGen.CoreLib.cs` |
| **CoreLib IL slices** | 64-bit & 32-bit slices (`CsharpcUpstream.dll`) | `src/Csharpc/upstream-types/*.txt`, `Frontend/UpstreamSlice.cs` |
| **Runtime contracts** | `UpstreamSupport`, `NumberUpstream`, `UpstreamTracing` | `corelib/Upstream*.cs`, `NumberUpstream.cs` |

## 3-tier BCL resolution & CoreLib slices

- **Two pointer-width slices:** `tools/il-first/slicer` cuts the `upstream-types/*.txt` roots twice — from the 64-bit shared framework into `CsharpcUpstream.dll`, and from the 32-bit CoreCLR CoreLib (`Microsoft.NETCore.App.Runtime.linux-arm`, verified via `dotnet nuget verify` against `src/Csharpc/nuget-signers.txt`) into `upstream32/CsharpcUpstream.dll`. `Frontend/UpstreamSlice.cs` selects by target pointer width (missing 32-bit slice is a hard error for `wasm32`; `obj/.../slicer/pointer-size.md` lists width-sensitive members).
- **Contract layer (`corelib/`):**
  - `UpstreamSupport.cs`: SR strings, `UpstreamNonRandomizedStringEqualityComparer`, and throw helpers required by CoreLib IL.
  - `NumberUpstream.cs`: `[UnsafeAccessor(StaticMethod)]` + `[UnsafeAccessorType]` bridges from compiler-generated formatting/interpolation/console paths into CoreLib's `System.Number`.
  - `UpstreamTracing.cs`: `EventPipe` QCalls (`[RuntimeExport]` with `QCall!` trigger in `ModuleCodeGen.PInvoke`) backed by `src/runtime/events.c` when `EventSourceSupport=true` (delivering `Microsoft-Windows-DotNETRuntime` GC, Contention, and Threading events on native targets; disabled on WASI; unsupported QCalls emit aborting stubs).
  - `Globalization/` & `Dynamic/`: thin ICU/formatting helpers ([19-globalization.md](19-globalization.md)) and `ExpandoObject`/`DynamicObject` binders ([ADR 0019](adr/0019-dynamic.md)).

## Declaring & writing corelib shadows

```csharp
[Shadows("System.ArraySegment`1")]     // CLR metadata name & arity
public readonly struct ArraySegmentImpl<T> : IList<T> { ... }

[Shadows("System.ArraySegment`1+Enumerator")]      // '+' for nested types
public struct Enumerator { ... }

[ShadowMembers("System.Array")]        // Adds/replaces members only
internal static class ArrayExtras {
    public static void Sort<T>(T[] array) { ... }
}
```

- **Signature matching & redirection:** Members match on metadata name, arity, staticness, and canonical parameter types (return types are unchecked so `GetEnumerator()` returns the mapped struct). Type arguments are never rewritten (`ArraySegment<ArraySegment<int>>` -> `ArraySegmentImpl<ArraySegment<int>>`). Codegen applies redirects via `FunctionCodeGen.S()` / `TypeOf()`, `GetFunction`, `GetLayout`, `MethodTableFor`, and `Mangler.RealNameOf` (preserving real `System.*` runtime names).
- **Authoring rules (`#nullable disable`):** Refer to BCL types by real names; compile-time `#if` may test `CSHARPC_TARGET_*` (`LINUX`/`MACOS`/`WINDOWS`/`WASI`, `X64`/`ARM64`/`WASM32`), globalization modes, or user defines (never `DEBUG`). Keep code compatible with `--corelib source` (`CSHARPC_CHECK_CORELIB=1` checks all corelib warnings inline; avoid primary constructors and collection expressions). Prefer lazy properties (`s_x ??= ...`) over static field initializers, keep cold paths isolated (`CSHARPC_WHY_LOWERED=<substr>` traces references), and use `[OptimizeForSize]` for one-shot setup code.
- **Compiler hooks & ordinal fast paths:** Generated code hooks (`ResourceObjectHook`/`TypeConverterHook`) reach public corelib members via `CsharpcCoreLib.ProgramHooks`. Trailing constant `StringComparison.Ordinal`/`OrdinalIgnoreCase` binds directly to `<Name>Ordinal` / `<Name>OrdinalIgnoreCase` / `<Name>AsciiIgnoreCase` helpers (`FunctionCodeGen.OrdinalComparisons.cs`).
- **Arrays & strings as interfaces (`ModuleCodeGen.CoreLib.cs`):** 1-D arrays carry per-element-type method tables with CLR-covariant interface maps backed by `CsharpcCoreLib.SZArrayHelper<T>` (`StringInterfaces` for `string`).

### `CoreIntrinsics`

Synthesized per instantiation by `FunctionCodeGen.CoreLib.cs` to avoid boxing primitives:

| Intrinsic | Lowering |
|---|---|
| `AreEqual<T>(a, b)` | `EqualityComparer<T>.Default.Equals`: inline for primitives (`NaN == NaN`), ordinal for strings, `IEquatable<T>`, `Equals(object)`, or element-wise for tuples |
| `HashOf<T>(v)` | `EqualityComparer<T>.Default.GetHashCode` (inline for primitives; `0` for `null`) |
| `Compare<T>(a, b)` | `Comparer<T>.Default.Compare`: inline primitives (`NaN` first), ICU collation for strings ([19-globalization.md](19-globalization.md)), `IComparable[<T>]`, or throws `InvalidOperationException` |
| `IsValueType<T>()`, `Box<T>`, `Unbox<T>` | Generic helpers (unboxable types throw `NotSupportedException` at runtime) |
| `IsInstanceOfType` | Runtime base-chain and interface-map walk (`src/runtime/type.c`) |

## What's implemented

| Area | Origin & Implementation Notes |
|---|---|
| **Collections & LINQ** | `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `Collection<T>`, `ReadOnly*`, `ConcurrentDictionary<K,V>`, `ConcurrentQueue<T>` from CoreLib IL (`upstream-types/`); `Stack<T>`, `LinkedList<T>`, sorted collections, `PriorityQueue`, `BlockingCollection<T>`, `ConcurrentBag/Stack`, `System.Linq` (with 16-byte SIMD `Vector<T>` via `FunctionCodeGen.Simd.cs`) from framework IL (`List.Sort`, `FastMod`, 4-ary heap, stable `OrderBy` match .NET). |
| **Threading & `Parallel`** | `WaitHandle.WaitAny`/`WaitAll` use `EventMultiWaiter` (`src/runtime/threads.c`, [14-threading.md](14-threading.md)); `Parallel.For/ForEach/Invoke/ForEachAsync` live in `corelib/Tasks/Parallel*.cs` (`ForEachAsync` over `IAsyncEnumerable<T>` is `CSLLVM0002`). |
| **Value types & math** | `Guid`, `Convert`, `StringBuilder`, `System.Number`, most of `string`/`Math`/`MathF` (with `Intrinsics.cs` mapping `Sqrt`/`Floor`/`Round`/`FusedMultiplyAdd`/`CopySign`/IEEE-2019 `Max`/`Min`/`Reciprocal*Estimate` + `libm`) come from CoreLib IL; `DecimalOps.cs`, `DateTimeOps.cs`, `ArraySegment<T>`, `DateOnly`/`TimeOnly`, `HashCode` live in corelib. |
| **`Buffers` & `Memory`** | `ArrayPool<T>` (thread-local + 32/bucket shared up to 1M elements) & `MemoryExtensions` (`SpanEquality.cs`) in corelib; `System.Memory` (`ReadOnlySequence<T>`, `SequenceReader<T>`, `ArrayBufferWriter<T>`) from framework IL. |
| **Reflection & Resources** | `RuntimeTypeHandle`, `RunClassConstructor`, `Type.GetMember(s)` (returns `MemberInfo[]` for array covariance), `GetNestedType(s)` (`[DynamicallyAccessedMembers]`) in `corelib/Reflection/`; `ResourceManager` & `ResourceSet` (`GetString`/`GetObject`/`GetStream` via `UnmanagedMemoryStream`, `Frontend/ResourceConverters.cs`) in `corelib/Resources.cs`, `ResourceSets.cs` (`new ResourceSet(...)` rejected at compile time). |
| **Diagnostics & macOS** | `EventSource`/`EventListener`/counters from CoreLib IL (`System.Diagnostics.Tracing.txt`, `NoteAnnotatedHierarchy`) + `UpstreamTracing.cs`; `ObjectiveCMarshal` in `corelib/ObjectiveCMarshal.cs` ([04-runtime.md](04-runtime.md#objective-c-reference-tracking)). |
| **Networking & IO** | `System.Uri` (`Frontend/ImplementationTwin.cs`), `System.IO`, `System.Text.Encoding`, `System.Net.Sockets`, `TypeConverter`/`TypeDescriptor` from framework/CoreLib IL ([16-interop-io.md](16-interop-io.md)). |

### Regular expressions

`System.Text.RegularExpressions` compiles directly from framework IL ([ADR 0023](adr/0023-framework-il-first.md)): interpreter and `RegexOptions.NonBacktracking` engines run natively (`RegexOptions.Compiled` falls back to interpreter as in NativeAOT), and `[GeneratedRegex]` runs the SDK generator (`Frontend/SourceGenerators.cs`, SYSLIB1040–1043). Unused programs pay zero binary overhead; calling `RegexOptions` constructors reaches the NonBacktracking engine (~3.6x size vs. the old interpreter-only port, 1.4x faster throughput).

### System.Text.Json

`System.Text.Json` and `System.Text.Encodings.Web` compile from shared-framework IL ([ADR 0023](adr/0023-framework-il-first.md)), alongside the SDK's `[JsonSerializable]` source generator.

- **Reflection-based JSON disabled by default:** Matches NativeAOT (`System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=false` via `[FeatureSwitchDefinition]` folding, trimming the reflection resolver: 48 s CPU / 544 MB vs. 744 s / 3.3 GB). Enable via `<JsonSerializerIsReflectionEnabledByDefault>true</JsonSerializerIsReflectionEnabledByDefault>`, `#:property`, runtimeconfig, or `PublishAot=false` in projects.
- **Rooting & reflection fidelity:** Calls into `[RequiresUnreferencedCode]` methods root type arguments, values, and member shapes (`FunctionCodeGen.ReflectionRoots.cs`, `ModuleCodeGen.ReflectionRoots.cs`). `NullabilityInfoContext`, `[Nullable]`/`[NullableContext]`, `Type` as `ICustomAttributeProvider`, and `MethodInfo.CreateDelegate<T>` follow .NET; non-public fields of BCL types (absent from ref assemblies) and `Exception.Source` on unset exceptions remain partial.

## Type metadata (System.Type reflection)

`src/runtime/type.c` exposes one canonical `System.Type` object per method table (`typeof(X) == obj.GetType()` is pointer equality). Compile-time metadata ([ADR 0018](adr/0018-reflection-metadata.md)) is emitted pay-for-play by `ModuleCodeGen.TypeInfo.cs`:

- **`csrt_TypeInfo` & `csrt_TypeNameTable`:** Emitted only when reflection members are reached (`hello` and `typeof(X).Name` carry zero metadata). Covers classes, boxed structs/enums, interfaces, arrays, delegates, boxed primitives, name-only tables (`typeof(List<>)`), base/element/generic links, boolean flags from the real BCL symbol, and `csrt_TypeNameTable` entries where `FullName` differs from `ToString()`.
- **Interfaces & assemblies:** Interface lists keep instantiated interfaces plus variant instantiations reached in type checks (`int`'s generic-math interfaces are omitted unless named). BCL `Type.Assembly` resolves implementation assemblies by following type forwards in `shared/Microsoft.NETCore.App/11.*` (`Frontend/SharedFramework.cs`); program/IL assemblies carry metadata-ordered type lists (`GetTypes`, `ExportedTypes`, `EntryPoint`, `GetReferencedAssemblies`) in `corelib/Reflection/Assembly.cs`.
- **Capabilities & bounds:** Full CLR assignability (`IsAssignableFrom`/`IsInstanceOfType`, variance, array covariance, `Nullable<T>`), constructors, methods, properties, fields, events, attributes, `Invoke`, `GetValue`/`SetValue`, `CreateDelegate`, `Activator.CreateInstance`, `IsSerializable`, and closed-world `MakeGenericType` work across `[DynamicallyAccessedMembers]` and constant `typeof(X).Get*` roots (`tests/samples/400_type_assignability`–`403_type_assembly`). Unmodeled patterns report compile-time `CSLLVM0001` or throw `NotSupportedException` at run time (open generics' bases/interfaces, signed assembly queries, `Reflection.Emit`) rather than returning wrong answers.

## Cost and gaps

- **Compile & binary cost:** Unused corelib/framework code adds zero bytes to `hello`. `CsharpcCoreLib.dll` compiles once (~6 s) and stats in ~45 ms on later builds ([ADR 0015](adr/0015-corelib-il.md)).
- **Known gaps:** Non-generic `IEnumerator.Current`/`IComparer` on tuple elements throw `NotSupportedException`; `ForEachAsync` over `IAsyncEnumerable<T>` is `CSLLVM0002`.

<details>
<summary>Contributor notes: flipping a framework library to IL (ADR 0023 / ADR 0025)</summary>

1. Measure size/speed with `CSHARPC_IL_FIRST` and `tools/il-first/ab.sh`, plus NativeAOT baseline via `tools/il-first/measure-aot.sh` on `tools/il-first/bench/<lib>`.
2. Record one file per library so flips stay parallel-safe: add `docs/il-first/<library>.md` (copy existing header), list CoreLib types in `src/Csharpc/upstream-types/<library>.txt`, and update affected `tests/size/budgets/<program>.txt` with comments explaining the delta.
3. Delete the replaced C# shadow in the same change (`tools/il-first/ownership.tsv` is generated locally via `tools/il-first/ownership.sh` and not committed). Verify 32-bit slice compatibility in `obj/.../slicer/pointer-size.md`.

</details>
