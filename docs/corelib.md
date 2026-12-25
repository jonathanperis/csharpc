# Corelib & Framework IL

csharpc binds user code against `Microsoft.NETCore.App.Ref` metadata, then resolves each BCL member through a three-tier pipeline ([ADR 0023](adr/0023-framework-il-first.md)):

```text
User call (bound to Microsoft.NETCore.App.Ref metadata)
  +--> 1. Intrinsics (CodeGen/Intrinsics.cs)      -> LLVM / libm / csrt_*
  +--> 2. Corelib C# (CsharpcCoreLib.dll)         -> contracts & shadows
  +--> 3. Framework IL (CsharpcUpstream.dll /     -> .NET CoreLib &
  |       shared/Microsoft.NETCore.App/)             framework IL
  +--> 4. Missing                                 -> CSLLVM0002 error
```

## Resolution, CoreLib slices, and shadows

- **Dual slices (`UpstreamSlice.cs`):** `tools/il-first/slicer` cuts the type lists in `upstream-types/*.txt` out of .NET's CoreLib into two assemblies: 64-bit `CsharpcUpstream.dll` and 32-bit `upstream32/CsharpcUpstream.dll` (sliced from `linux-arm` CoreLib plus `nuget-signers.txt`, required for `wasm32`). Run `tests/slicer.sh` to verify both slices.
- **Corelib contracts (`src/Csharpc/corelib/`):**
  - `UpstreamSupport.cs` supplies `SR` message strings, string comparers, and throw helpers.
  - `NumberUpstream.cs` bridges into `System.Number` via `[UnsafeAccessor]`.
  - `UpstreamTracing.cs` connects EventPipe to `src/runtime/events.c`.
  - `Globalization/` supports ICU and culture helpers ([globalization.md](globalization.md)).
  - `Dynamic/` supports `ExpandoObject` and `DynamicObject` ([ADR 0019](adr/0019-dynamic.md)).
- **Shadows and caching (`CoreLibAssembly.cs`, `CoreLib.cs`):** The C# corelib compiles to `~/.cache/csharpc/corelib-<key>.dll` and is lowered from IL ([ADR 0015](adr/0015-corelib-il.md); pass `--corelib source` to bind it as source). Types marked ``[Shadows("Ns.Type`1")]``, `+Nested`, or `[ShadowMembers]` match metadata signatures. `S()` and `TypeOf()` redirect references during lowering, while `Mangler.RealNameOf` preserves the original `System.*` names.
- **Corelib compilation traits:** Corelib builds with `#nullable disable` and switches on `CSHARPC_TARGET_*`. `OrdinalComparisons.cs` handles ordinal folding, `[OptimizeForSize]` emits LLVM `minsize`, and `SZArrayHelper<T>` plus `StringInterfaces` back covariant interfaces (`ModuleCodeGen.CoreLib.cs`).

| `CoreIntrinsics` (`FunctionCodeGen.CoreLib.cs`) | Lowering |
|---|---|
| `AreEqual<T>(a, b)` / `HashOf<T>(v)` | Inline primitives (`NaN == NaN`), ordinal strings, `IEquatable<T>`, `Equals(object)`, tuples |
| `Compare<T>(a, b)` | Inline primitives (`NaN` first), ICU collation ([globalization.md](globalization.md)), `IComparable[<T>]` |
| `IsValueType<T>()`, `Box<T>`, `Unbox<T>` | Generic type checks and boxing (unboxable types throw `NotSupportedException`) |
| `IsInstanceOfType` | Base-chain and interface-map walk in `src/runtime/type.c` |

## Core BCL value types & ownership

Run `tools/il-first/ownership.sh [--summary|--contract]` to inspect live file counts and the CoreCLR FCall, QCall, and native-import boundary.

| Layer | Owns |
|---|---|
| **Runtime ABI (`src/runtime/`)** | GC, EH, threads, async, `iocp.c`, `events.c`, `type.c`, `bclmisc.c`, and boxed value-type method tables |
| **Corelib (`corelib/`)** | Layout-coupled types (`String`, `Array`, `Object`, `Type`, `Exception`, `Thread`, `RuntimeHelpers`, `Unsafe`, spans) and OS shims (`IO/SystemNative.cs`, `Net/SystemNative.Net.cs`, `Crypto/CryptoNative*.cs`, `IO/Posix.cs`, `IO/Win32.cs`; see [ADR 0024](adr/0024-runtime-boundary.md)) |
| **Framework IL** | `CsharpcUpstream.dll` (`upstream-types/*.txt`) plus the shared framework: collections, LINQ, `StringBuilder`, `Convert`, `Guid`, `BigInteger`, `System.Number`, ICU, `Regex`, `Json`, `IO`, and `Net` |

| Type / Helper | Representation & Origin | Key File(s) |
|---|---|---|
| **Dispatch** | Resolves `Intrinsics` -> `TryGetRaw` -> `TryGet` | `CodeGen/BclValueTypes.cs`, `FunctionCodeGen.Bcl.cs` |
| **`decimal`** | `{ i32 flags, i32 hi32, i64 lo64 }` with exact bignum rounding and normalized hash | `DecimalOps.cs`, `decimal.c` |
| **`DateTime` / `TimeSpan` / `Stopwatch`** | `i64` ticks; `_dateData` packs 62-bit ticks and 2-bit `Kind` (ignored in equality/hash); `CLOCK_MONOTONIC` | `DateTimeOps.cs`, `datetime.c` |
| **`BigInteger`** | `System.Runtime.Numerics` IL | Framework IL |
| **`System.Type`** | One canonical object per method table in GC-scanned `.bss` | `type.c` |
| **`Array.Sort`** | `IntrospectiveSort` (`NaN` first); `IComparer<T>` lives in corelib | `bclmisc.c`, `ArrayExtras.cs` |

## Implemented surface, Regex, and System.Text.Json

| Area | Origin & Notes |
|---|---|
| **Collections & LINQ** | `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `Collection<T>`, `ReadOnly*`, `ConcurrentDictionary`, and `ConcurrentQueue` come from CoreLib IL. `Stack<T>`, `LinkedList<T>`, sorted/priority/blocking collections, `ConcurrentBag`, `ConcurrentStack`, and `System.Linq` (with `Vector<T>`, `Vector128<T>`, and `Vector256<T>` SIMD in `Simd.cs`) come from framework IL. |
| **Threading & `Parallel`** | `WaitHandle.WaitAny` and `WaitAll` use `EventMultiWaiter` ([threading.md](threading.md)). `Parallel.*` lives in `corelib/Tasks/Parallel*.cs`. |
| **Math & Buffers** | `Guid`, `Convert`, `StringBuilder`, `System.Number`, `SearchValues<T>` (`upstream-types/System.Buffers.SearchValues.txt`), and most of `string`, `Math`, and `MathF` come from CoreLib IL. `ArraySegment<T>`, `DateOnly`, `TimeOnly`, `HashCode`, `ArrayPool<T>`, `MemoryExtensions`, and `MemoryMarshal.TryGetString` on constant strings (`UnsafeClass.cs`) live in corelib. `System.Memory` comes from framework IL. |
| **Reflection, Resources, OS & Net** | `RuntimeTypeHandle`, `Type.GetMember(s)`, and `GetNestedType(s)` live in `corelib/Reflection/`. `ResourceManager` and `ResourceSet` live in `corelib/Resources*.cs`. `EventSource` pairs with `UpstreamTracing.cs`. `ObjectiveCMarshal` handles macOS tracking ([runtime.md](runtime.md#objective-c-reference-tracking)), and `JavaMarshal` (`corelib/JavaMarshal.cs`) handles Android cross-reference tracking ([runtime.md](runtime.md#java-reference-tracking-android)). `Uri`, `IO`, `Encoding`, `Sockets`, and `TypeConverter` come from IL ([interop-io.md](interop-io.md)). |

### Regular expressions

`System.Text.RegularExpressions` runs from framework IL. Both the interpreter and `NonBacktracking` execute natively; `RegexOptions.Compiled` falls back to the interpreter, matching NativeAOT. `[GeneratedRegex]` runs via `SourceGenerators.cs` (supporting `SYSLIB1040`–`1043`). Programs that do not use regular expressions pay zero bytes.

### System.Text.Json

`System.Text.Json` and `System.Text.Encodings.Web` run from framework IL alongside `[JsonSerializable]` source generation. Matching NativeAOT, reflection-based serialization defaults to **off**: `IsReflectionEnabledByDefault=false` folds via `[FeatureSwitchDefinition]`. Opt back in with `JsonSerializerIsReflectionEnabledByDefault=true`, `PublishAot=false`, or a runtimeconfig switch.

Calls annotated with `[RequiresUnreferencedCode]` root their type arguments and members (`ReflectionRoots.cs`). `NullabilityInfoContext`, `ICustomAttributeProvider`, and `CreateDelegate<T>` match .NET behavior.

## Type metadata (System.Type reflection)

`src/runtime/type.c` caches one canonical `System.Type` instance per method table, so `typeof(X) == obj.GetType()` reduces to pointer equality. Compile-time metadata emitted by `ModuleCodeGen.TypeInfo.cs` is pay-for-play ([ADR 0018](adr/0018-reflection-metadata.md)):

- **`csrt_TypeInfo` and `csrt_TypeNameTable`:** Cover classes, boxed structs and enums, interfaces, arrays, delegates, primitives, and name-only entries (such as `typeof(List<>)`), along with base, element, and generic links, BCL flags, and `FullName != ToString()` overrides.
- **Interfaces and assemblies:** Retains used and variant interface lists. `Type.Assembly` resolves implementation assemblies through type forwards (`SharedFramework.cs`). `corelib/Reflection/Assembly.cs` implements `GetTypes`, `ExportedTypes`, `EntryPoint`, and `GetReferencedAssemblies`.
- **Supported surface:** Full CLR assignability, member reflection, `Invoke`, `GetValue`/`SetValue`, `CreateDelegate`, `Activator.CreateInstance`, and closed-world `MakeGenericType` work across `[DynamicallyAccessedMembers]` annotations and constant `typeof(X).Get*` roots. Unmodeled shapes emit `CSLLVM0001` or throw `NotSupportedException`.

## Limits

Unused BCL types link zero bytes. Remaining gaps:

- Non-generic `IEnumerator.Current` and `IComparer` on tuples throw `NotSupportedException`.
- `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` fails with `CSLLVM0002`.
- Historical DST gaps in the `DateTimeOps` fallback use the current base offset.
- `Array.Sort` requires an explicit `IComparer<T>` for non-comparable reference arrays.
- BCL non-public fields and unset `Exception.Source` values remain partial.
