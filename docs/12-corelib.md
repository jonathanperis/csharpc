# 12 — Corelib and Framework IL

**At a Glance:** csharpc binds user code against real `.NET` reference assemblies (`Microsoft.NETCore.App.Ref`), then resolves every BCL member through a **3-tier pipeline** ([ADR 0023](adr/0023-framework-il-first.md)).

```text
User call (bound to Microsoft.NETCore.App.Ref metadata)
  |
  +--> 1. Intrinsics (CodeGen/Intrinsics.cs)      -> LLVM / libm / csrt_*
  +--> 2. Corelib C# (CsharpcCoreLib.dll)         -> contracts & shadows
  +--> 3. Framework IL (CsharpcUpstream.dll /     -> .NET CoreLib &
  |       shared/Microsoft.NETCore.App/)             framework IL
  +--> 4. Missing                                 -> CSLLVM0002 error
```

## Resolution, CoreLib slices, and shadows

- **Two CoreLib slices (`Frontend/UpstreamSlice.cs`):** `tools/il-first/slicer` cuts `src/Csharpc/upstream-types/*.txt` twice — 64-bit shared framework into `CsharpcUpstream.dll`, and 32-bit CoreCLR CoreLib (`Microsoft.NETCore.App.Runtime.linux-arm`, signed per `nuget-signers.txt`) into `upstream32/CsharpcUpstream.dll` (missing 32-bit slice errors on `wasm32`).
- **Contract layer (`src/Csharpc/corelib/`):** `UpstreamSupport.cs` (SR texts, comparers, throw helpers), `NumberUpstream.cs` (`[UnsafeAccessor]` bridges to `System.Number`), `UpstreamTracing.cs` (`EventPipe` `QCall!` hooks to `src/runtime/events.c` when `EventSourceSupport=true`), plus `Globalization/` ([19-globalization.md](19-globalization.md)) and `Dynamic/` ([ADR 0019](adr/0019-dynamic.md)).
- **Shadows & cache (`CoreLibAssembly.cs`, `CoreLib.cs`):** Corelib compiles once per define set into `~/.cache/csharpc/corelib-<key>.dll` (~6 s cold, ~45 ms stat warm; [ADR 0015](adr/0015-corelib-il.md); `--corelib source` parses inline). `[Shadows("Ns.Type`1")]`, `+Nested`, and `[ShadowMembers]` match on metadata name/arity/staticness/canonical parameters; `S()`/`TypeOf()` redirect while `Mangler.RealNameOf` keeps `System.*` names (`#nullable disable`; test `CSHARPC_TARGET_*` not `DEBUG`; `CsharpcCoreLib.ProgramHooks` bridges generated hooks; constant `StringComparison.Ordinal*` uses `OrdinalComparisons.cs`; `[OptimizeForSize]` emits `minsize`). `SZArrayHelper<T>`/`StringInterfaces` back covariant array/string interfaces (`ModuleCodeGen.CoreLib.cs`).

| `CoreIntrinsics` (`FunctionCodeGen.CoreLib.cs`) | Lowering |
|---|---|
| `AreEqual<T>(a, b)` / `HashOf<T>(v)` | Inline primitives (`NaN == NaN`), ordinal strings, `IEquatable<T>`, `Equals(object)`, tuples |
| `Compare<T>(a, b)` | Inline primitives (`NaN` first), ICU string collation ([19-globalization.md](19-globalization.md)), `IComparable[<T>]` |
| `IsValueType<T>()`, `Box<T>`, `Unbox<T>` | Generic type checks & boxing (unboxable types throw `NotSupportedException` at run time) |
| `IsInstanceOfType` | Runtime base-chain and interface-map walk (`src/runtime/type.c`) |

## Implemented surface, Regex, and System.Text.Json

| Area | Origin & Implementation Notes |
|---|---|
| **Collections & LINQ** | `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `Collection<T>`, `ReadOnly*`, `ConcurrentDictionary<K,V>`, `ConcurrentQueue<T>` from CoreLib IL (`upstream-types/`); `Stack<T>`, `LinkedList<T>`, sorted collections, `PriorityQueue`, `BlockingCollection<T>`, `ConcurrentBag/Stack`, `System.Linq` (16-B SIMD `Vector<T>`, `Simd.cs`) from framework IL (`FastMod`, `ArraySortHelper`, stable `OrderBy` match `.NET`). |
| **Threading & `Parallel`** | `WaitHandle.WaitAny`/`WaitAll` use `EventMultiWaiter` ([14-threading.md](14-threading.md)); `Parallel.*` lives in `corelib/Tasks/Parallel*.cs` (`ForEachAsync` over `IAsyncEnumerable<T>` is `CSLLVM0002`). |
| **Math, Buffers & Value Types** | `Guid`, `Convert`, `StringBuilder`, `System.Number`, most `string`/`Math`/`MathF` (`Intrinsics.cs` maps LLVM/`libm`/`Reciprocal*Estimate`) from CoreLib IL; `DecimalOps.cs`, `DateTimeOps.cs`, `ArraySegment<T>`, `DateOnly`/`TimeOnly`, `HashCode`, `ArrayPool<T>`, `MemoryExtensions` in corelib; `System.Memory` from framework IL. |
| **Reflection, Resources, OS & Net** | `RuntimeTypeHandle`, `RunClassConstructor`, `Type.GetMember(s)` (`MemberInfo[]`), `GetNestedType(s)` in `corelib/Reflection/`; `ResourceManager`/`ResourceSet` (`GetString`/`GetObject`/`GetStream`, `ResourceConverters.cs`) in `corelib/Resources*.cs`; `EventSource` (`System.Diagnostics.Tracing.txt`) + `UpstreamTracing.cs`; `ObjectiveCMarshal` ([04-runtime.md](04-runtime.md#objective-c-reference-tracking)); `System.Uri`, `System.IO`, `Encoding`, `Sockets`, `TypeConverter` from IL ([16-interop-io.md](16-interop-io.md)). |

### Regular expressions

`System.Text.RegularExpressions` compiles from framework IL ([ADR 0023](adr/0023-framework-il-first.md)): interpreter and `NonBacktracking` engines run natively (`Compiled` falls back to interpreter as in NativeAOT), and `[GeneratedRegex]` runs the SDK generator (`SourceGenerators.cs`, SYSLIB1040–1043). Unused apps pay zero bytes; `RegexOptions` adds NonBacktracking (~3.6x size vs old port, 1.4x faster throughput).

### System.Text.Json

`System.Text.Json` and `System.Text.Encodings.Web` compile from framework IL ([ADR 0023](adr/0023-framework-il-first.md)) alongside `[JsonSerializable]`. Reflection serialization defaults **off** matching NativeAOT (`IsReflectionEnabledByDefault=false` via `[FeatureSwitchDefinition]` folding: `48 s / 544 MB` vs `744 s / 3.3 GB`; opt in via `JsonSerializerIsReflectionEnabledByDefault=true`, `PublishAot=false`, or runtimeconfig). `[RequiresUnreferencedCode]` calls root type args/members (`ReflectionRoots.cs`); `NullabilityInfoContext`, `[Nullable]`/`[NullableContext]`, `ICustomAttributeProvider`, and `CreateDelegate<T>` match `.NET` (BCL non-public fields and unset `Exception.Source` remain partial).

## Type metadata (System.Type reflection)

`src/runtime/type.c` caches one canonical `System.Type` per MT (`typeof(X) == obj.GetType()` is pointer equality); compile-time metadata (`ModuleCodeGen.TypeInfo.cs`, [ADR 0018](adr/0018-reflection-metadata.md)) emits pay-for-play (`hello`/`typeof(X).Name` emit none):

- **`csrt_TypeInfo` & `csrt_TypeNameTable`:** Classes, boxed structs/enums, interfaces, arrays, delegates, primitives, name-only tables (`typeof(List<>)`), base/element/generic links, BCL flags, and `FullName != ToString()` entries.
- **Interfaces & assemblies:** Keeps used/variant interface lists; `Type.Assembly` resolves implementation assemblies via type forwards (`SharedFramework.cs`), and `corelib/Reflection/Assembly.cs` serves `GetTypes`/`ExportedTypes`/`EntryPoint`/`GetReferencedAssemblies`.
- **Capabilities & bounds:** Full CLR assignability, member reflection, `Invoke`, `GetValue`/`SetValue`, `CreateDelegate`, `Activator.CreateInstance`, `IsSerializable`, and closed-world `MakeGenericType` work across `[DynamicallyAccessedMembers]` and constant `typeof(X).Get*` roots (`tests/samples/400`–`403`; unmodeled shapes emit `CSLLVM0001` or `NotSupportedException`).

## Cost, gaps, and IL flips

Unused BCL adds zero bytes to `hello` (`CsharpcCoreLib.dll` compiles ~6 s once, stats ~45 ms). Non-generic `IEnumerator.Current`/`IComparer` on tuples throw `NotSupportedException`; `ForEachAsync` over `IAsyncEnumerable<T>` is `CSLLVM0002`.

<details>
<summary>Contributor notes: flipping a framework library to IL (ADR 0023 / ADR 0025)</summary>

Measure with `CSHARPC_IL_FIRST`, `tools/il-first/ab.sh`, and `measure-aot.sh` (`tools/il-first/bench/<lib>`); record one `docs/il-first/<lib>.md` row, list CoreLib types in `src/Csharpc/upstream-types/<lib>.txt`, update affected `tests/size/budgets/*.txt`, and delete the replaced C# shadow (`obj/.../slicer/pointer-size.md` checks 32-bit slices).

</details>
