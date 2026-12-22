# Corelib & Framework IL

**At a Glance:** csharpc binds against `Microsoft.NETCore.App.Ref`, then resolves BCL members through a 3-tier pipeline ([ADR 0023](adr/0023-framework-il-first.md)).

```text
User call (bound to Microsoft.NETCore.App.Ref metadata)
  +--> 1. Intrinsics (CodeGen/Intrinsics.cs)      -> LLVM / libm / csrt_*
  +--> 2. Corelib C# (CsharpcCoreLib.dll)         -> contracts & shadows
  +--> 3. Framework IL (CsharpcUpstream.dll /     -> .NET CoreLib &
  |       shared/Microsoft.NETCore.App/)             framework IL
  +--> 4. Missing                                 -> CSLLVM0002 error
```

## Resolution, CoreLib slices, and shadows

- **Dual slices (`UpstreamSlice.cs`):** `tools/il-first/slicer` cuts `upstream-types/*.txt` into 64-bit `CsharpcUpstream.dll` and 32-bit `upstream32/CsharpcUpstream.dll` (`linux-arm` CoreLib, `nuget-signers.txt`; required on `wasm32`). Checks: `tests/slicer.sh`.
- **Contracts (`corelib/`):** `UpstreamSupport.cs` (SR, comparers, throw helpers), `NumberUpstream.cs` (`[UnsafeAccessor]` -> `System.Number`), `UpstreamTracing.cs` (EventPipe -> `events.c`), `Globalization/` ([19-globalization.md](19-globalization.md)), `Dynamic/` ([ADR 0019](adr/0019-dynamic.md)).
- **Shadows & cache (`CoreLibAssembly.cs`, `CoreLib.cs`):** Caches at `~/.cache/csharpc/corelib-<key>.dll` ([ADR 0015](adr/0015-corelib-il.md); `--corelib source`). `[Shadows("Ns.Type`1")]`/`+Nested`/`[ShadowMembers]` match metadata signatures; `S()`/`TypeOf()` redirect while `Mangler.RealNameOf` keeps `System.*` names (`#nullable disable`, `CSHARPC_TARGET_*`, `OrdinalComparisons.cs`, `[OptimizeForSize]` -> `minsize`). `SZArrayHelper<T>`/`StringInterfaces` back covariant interfaces (`ModuleCodeGen.CoreLib.cs`).

| `CoreIntrinsics` (`FunctionCodeGen.CoreLib.cs`) | Lowering |
|---|---|
| `AreEqual<T>(a, b)` / `HashOf<T>(v)` | Inline primitives (`NaN == NaN`), ordinal strings, `IEquatable<T>`, `Equals(object)`, tuples |
| `Compare<T>(a, b)` | Inline primitives (`NaN` first), ICU collation ([19-globalization.md](19-globalization.md)), `IComparable[<T>]` |
| `IsValueType<T>()`, `Box<T>`, `Unbox<T>` | Generic type checks & boxing (unboxable types throw `NotSupportedException`) |
| `IsInstanceOfType` | Base-chain and interface-map walk (`src/runtime/type.c`) |

## Core BCL value types & ownership

Run `tools/il-first/ownership.sh [--summary|--contract]` for live file counts and the CoreCLR FCall/QCall/native-import boundary.

| Layer | Owns |
|---|---|
| **Runtime ABI (`src/runtime/`)** | GC, EH, threads, async, `iocp.c`, `events.c`, `type.c`, `bclmisc.c`, boxed MTs |
| **Corelib (`corelib/`)** | Layout-coupled types (`String`, `Array`, `Object`, `Type`, `Exception`, `Thread`, `RuntimeHelpers`, `Unsafe`, spans) + OS shims (`IO/SystemNative.cs`, `Net/SystemNative.Net.cs`, `Crypto/CryptoNative*.cs`, `IO/Posix.cs`, `IO/Win32.cs`; [ADR 0024](adr/0024-runtime-boundary.md)) |
| **Framework IL** | `CsharpcUpstream.dll` (`upstream-types/*.txt`) + shared framework: collections, LINQ, `StringBuilder`, `Convert`, `Guid`, `BigInteger`, `System.Number`, ICU, `Regex`, `Json`, `IO`, `Net` |

| Type / Helper | Representation & Origin | Key File(s) |
|---|---|---|
| **Dispatch** | `Intrinsics` -> `TryGetRaw` -> `TryGet` | `CodeGen/BclValueTypes.cs`, `FunctionCodeGen.Bcl.cs` |
| **`decimal`** | `{ i32 flags, i32 hi32, i64 lo64 }` (exact bignum rounding, normalized hash) | `DecimalOps.cs`, `decimal.c` |
| **`DateTime`/`TimeSpan`/`Stopwatch`** | `i64` ticks / `_dateData` (62-bit ticks + 2-bit `Kind`, ignored in eq/hash); `CLOCK_MONOTONIC` | `DateTimeOps.cs`, `datetime.c` |
| **`BigInteger`** | `System.Runtime.Numerics` IL | framework IL |
| **`System.Type`** | Canonical object per MT in GC-scanned `.bss` | `type.c` |
| **`Array.Sort`** | `IntrospectiveSort` (`NaN` first); `IComparer<T>` in corelib | `bclmisc.c`, `ArrayExtras.cs` |

## Implemented surface, Regex, and System.Text.Json

| Area | Origin & Notes |
|---|---|
| **Collections & LINQ** | `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `Collection<T>`, `ReadOnly*`, `ConcurrentDictionary`/`ConcurrentQueue` from CoreLib IL; `Stack<T>`, `LinkedList<T>`, sorted/priority/blocking collections, `ConcurrentBag`/`Stack`, `System.Linq` (16-B SIMD `Vector<T>`, `Simd.cs`) from framework IL |
| **Threading & `Parallel`** | `WaitHandle.WaitAny`/`WaitAll` via `EventMultiWaiter` ([14-threading.md](14-threading.md)); `Parallel.*` in `corelib/Tasks/Parallel*.cs` |
| **Math & Buffers** | `Guid`, `Convert`, `StringBuilder`, `System.Number`, most `string`/`Math`/`MathF` from CoreLib IL; `ArraySegment<T>`, `DateOnly`/`TimeOnly`, `HashCode`, `ArrayPool<T>`, `MemoryExtensions` in corelib; `System.Memory` from framework IL |
| **Reflection, Resources, OS & Net** | `RuntimeTypeHandle`, `Type.GetMember(s)`, `GetNestedType(s)` in `corelib/Reflection/`; `ResourceManager`/`ResourceSet` in `corelib/Resources*.cs`; `EventSource` + `UpstreamTracing.cs`; `ObjectiveCMarshal` ([04-runtime.md](04-runtime.md#objective-c-reference-tracking)); `Uri`, `IO`, `Encoding`, `Sockets`, `TypeConverter` from IL ([16-interop-io.md](16-interop-io.md)) |

### Regular expressions

`System.Text.RegularExpressions` runs from framework IL: interpreter and `NonBacktracking` execute natively (`Compiled` falls back to interpreter as in NativeAOT), and `[GeneratedRegex]` runs via `SourceGenerators.cs` (SYSLIB1040–1043). Unused apps pay zero bytes.

### System.Text.Json

`System.Text.Json` and `System.Text.Encodings.Web` run from framework IL alongside `[JsonSerializable]`. Reflection serialization defaults **off** matching NativeAOT (`IsReflectionEnabledByDefault=false` via `[FeatureSwitchDefinition]` folding; opt in via `JsonSerializerIsReflectionEnabledByDefault=true`, `PublishAot=false`, or runtimeconfig). `[RequiresUnreferencedCode]` calls root type args/members (`ReflectionRoots.cs`); `NullabilityInfoContext`, `ICustomAttributeProvider`, and `CreateDelegate<T>` match `.NET`.

## Type metadata (System.Type reflection)

`src/runtime/type.c` caches one canonical `System.Type` per MT (`typeof(X) == obj.GetType()` is pointer equality); compile-time metadata (`ModuleCodeGen.TypeInfo.cs`, [ADR 0018](adr/0018-reflection-metadata.md)) emits pay-for-play:

- **`csrt_TypeInfo` & `csrt_TypeNameTable`:** Classes, boxed structs/enums, interfaces, arrays, delegates, primitives, name-only tables (`typeof(List<>)`), base/element/generic links, BCL flags, and `FullName != ToString()` entries.
- **Interfaces & assemblies:** Retains used/variant interface lists; `Type.Assembly` resolves implementation assemblies via type forwards (`SharedFramework.cs`); `corelib/Reflection/Assembly.cs` implements `GetTypes`/`ExportedTypes`/`EntryPoint`/`GetReferencedAssemblies`.
- **Bounds:** Full CLR assignability, member reflection, `Invoke`, `GetValue`/`SetValue`, `CreateDelegate`, `Activator.CreateInstance`, and closed-world `MakeGenericType` work across `[DynamicallyAccessedMembers]` and constant `typeof(X).Get*` roots (unmodeled shapes emit `CSLLVM0001` or `NotSupportedException`).

## Limits

Unused BCL links zero bytes. Gaps: non-generic `IEnumerator.Current`/`IComparer` on tuples throw `NotSupportedException`; `Parallel.ForEachAsync` over `IAsyncEnumerable<T>` is `CSLLVM0002`; historical DST gaps in `DateTimeOps` fallback use current base offset; `Array.Sort` requires `IComparer<T>` for non-comparable reference arrays; BCL non-public fields and unset `Exception.Source` remain partial.
