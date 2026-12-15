# 21 — Who owns what: the ownership map of the corelib

> **At a Glance** · Issue [#191](https://github.com/jonathanperis/csharpc/issues/191) (under `#187`):
> **csharpc owns the compiler, C runtime (`csrt`), and a thin CoreLib runtime contract; upstream framework
> IL supplies everything above.**
> - **Post-M2 outcome on `main`:** Under [ADR 0023](adr/0023-framework-il-first.md) and
>   [ADR 0024](adr/0024-runtime-boundary.md) (option **(b)**), `src/Csharpc/corelib/` shrank from **354 files
>   (169,705 lines, 8.1 MB)** to **215 files (~58.3k lines)**.
> - **Inspect live counts:** `tools/il-first/ownership.sh [--summary|--contract]` · **Per-flip data:**
>   [`docs/il-first/`](il-first/).

## Ownership principle & runtime contract surface

csharpc keeps internal runtime contracts for layout-coupled types (`String`, `Array`, `Object`, `Type`,
`Exception`, `Thread`, `RuntimeHelpers`, `Unsafe`, span helpers) plus thin OS P/Invoke contracts
(`corelib/IO/SystemNative.cs`, `corelib/Net/SystemNative.Net.cs`, `corelib/Crypto/CryptoNative*.cs`,
`IO/Posix.cs`, `IO/Win32.cs`) and NativeAOT prebuilt shims (zlib-ng, brotli, Apple crypto). Deleted pre-flip
shadows include `Regex/`, `Json/`, `Enumerable.cs`, `LinqIterators.cs`, `List.cs`, `HashSet.cs`, `Queue.cs`,
`Concurrent/`, `StringBuilder.cs`, `StringOps.cs`, `Globalization/IcuLocaleData.cs`, `Net/IPAddress.cs`,
`Net/IPNetwork.cs`, `Net/NetNative.cs`, `Net/SocketEngine.cs`, and desktop TLS/crypto shadows.

**Upstream runtime boundary (`tools/il-first/ownership.sh --contract`):** CoreCLR's `System.Private.CoreLib`
uses `200` InternalCalls (FCalls), `328` QCalls, and `160` `libSystem.Native` (`123`) /
`libSystem.Globalization.Native` (`37`) imports across **80 types** (`Interop+Sys`, `RuntimeTypeHandle`,
`Interop+Globalization`, `GC`, `RuntimeMethodHandle`, `RuntimeAssembly`, `Math`/`MathF`, `MetadataImport`,
`Thread`, `RuntimeHelpers`, `String`, `Marshal`, `Delegate`, `Exception`, `Array`, `Interlocked`,
`ValueType`, `SpanHelpers`). Collections, `StringBuilder`, `Convert`, number formatting, `Guid`, and culture
logic sit above that contract.

- **Boundary decision (option b, [ADR 0024](adr/0024-runtime-boundary.md)):** Rather than importing upstream
  `libSystem.Native` / OpenSSL C shims wholesale, M2 adopted thin C# contracts over libc/Win32/OpenSSL (with
  approved C addenda for EventPipe and Windows IOCP).
- **File-system measurement (`#315`, [il-first/System.IO.md](il-first/System.IO.md)):**
  `File`/`Directory`/`FileStream`/`Path`/`RandomAccess` from framework IL over `SystemNative.cs` ran
  `io_filesystem_throughput.cs` in `1,419 vs 1,399 ms` NativeAOT (`1.01x`), `570,472 B` (after shrinking
  from `947,808 B`) vs NativeAOT `1,593,336 B`.

## How the baseline map was built

`tools/il-first/ownership.sh` parses `[Shadows]`/`[ShadowMembers]` attributes (`743` targets across `243`
files in the pre-flip baseline; `111` support files classified by directory/override) against the pinned SDK
framework, classifying files into `CORE-CONTRACT`, `CORELIB-PURE`, `FRAMEWORK-ABOVE`, `GLUE`, and `DATA`
with file-level verdicts (`keep`, `shrink`, `delete-when-IL-wins`). Confidence on the baseline: exact for
`FRAMEWORK-ABOVE` vs `CoreLib` metadata and totals, ~85% for `CONTRACT`/`PURE` splits (verified by reading 46
files + 22 headers).

<details>
<summary>Pre-flip baseline tables (354 files, 169,705 lines — issue #191, SDK 11.0.0-rc.2)</summary>

| Class | Lines | % | Files | Ported |
|---|---:|---:|---:|---:|
| `CORE-CONTRACT` | 14,640 | 8.6 | 65 | 11 |
| `CORELIB-PURE` | 79,020 | 46.6 | 154 | 104 |
| `FRAMEWORK-ABOVE` | 65,597 | 38.7 | 110 | 84 |
| `GLUE` | 5,074 | 3.0 | 16 | 6 |
| `DATA` | 5,374 | 3.2 | 9 | 5 |

**File-level ceilings:** `delete-when-IL-wins`: `271` files (`149,354` lines) · `keep`: `67` files (`13,505`
lines) · `shrink`: `16` files (`6,846` lines). Only `3,400` lines of the `38,376`-line Globalization directory
were data tables; `85 %` of the pre-flip corelib belonged to upstream IL (`210/354` files ported from
`dotnet/runtime`).

| Area | Lines | CONTRACT | PURE | ABOVE | GLUE | DATA |
|---|---:|---:|---:|---:|---:|---:|
| (root) | 39,004 | 7,307 | 24,065 | 6,716 | 884 | 32 |
| Globalization | 38,376 | 172 | 33,729 | 0 | 1,085 | 3,390 |
| Regex / Json | 16,830 / 16,672 | 0 / 0 | 0 / 0 | 15,797 / 16,324 | 0 / 0 | 1,033 / 348 |
| Crypto / IO / Net | 8,581 / 8,352 / 7,450 | 0 / 472 / 0 | 0 / 5,256 / 85 | 7,859 / 1,876 / 5,949 | 722 / 748 / 1,416 | 0 |
| Concurrent / Tasks / Text | 7,631 / 5,264 / 4,904 | 0 / 2,827 / 0 | 3,571 / 591 / 4,294 | 4,060 / 1,802 / 39 | 0 / 44 / 0 | 0 / 0 / 571 |
| Reflection / Buffers / Threading | 4,624 / 2,989 / 2,568 | 3,242 / 0 / 620 | 1,382 / 58 / 1,948 | 0 / 2,931 / 0 | 0 | 0 |
| ComponentModel / Random / Tracing / Other | 2,244 / 1,614 / 1,452 / 1,150 | 0 | 0 / 1,551 / 1,452 / 1,038 | 2,244 / 0 / 0 / 0 | 0 / 63 / 0 / 112 | 0 |

**Readiness tiers (pre-flip):** Tier 1 (`40` files, `16,284` lines: SIMD/comparers/generic-math only), Tier 2
(`60` files, `36,725` lines: A/B or layout), Tier 3 (`120` files, `68,879` lines: contract members + ICU),
Tier 4 (`51` files, `27,466` lines: native shims). Largest deletable tier-1 files included
`ConcurrentDictionary.cs` (`2,649`), `Collections.cs` (`1,436`), `Enumerable.cs` (`1,164`), `Dictionary.cs`
(`1,105`), `ConcurrentQueue.cs` (`922`), `BigIntegerOps.cs` (`775`), `LinqIterators.cs` (`711`), `List.cs`
(`595`).

**Top blockers (`tools/il-first/ownership.cs`):** `ICU` (`41,325` lines), `AB187` (`33,414`), `SIMD`
(`32,388`), `SRCGEN` (`31,224`), `LAYOUT` (`23,906`), `REFLECT` (`20,495`), `EQCMP` (`19,050`), `SYSNATIVE`
(`17,919`), `NEWTYPES` (`15,427`), `GENMATH` (`13,771`), `THREAD` (`12,953`), `OPENSSL` (`10,655`), `TASK`
(`4,082`), `APPCTX` (`3,434`), `MEMORY` (`3,106`), `GC` (`2,432`), `EVENTPIPE` (`1,452`), `CONSOLE` (`315`);
`EXC` and `RES` apply globally.

</details>

<details>
<summary>Part B: mixed-mode CoreLib spike, slicer benchmarks, and flip outcomes (#191, #221–#399)</summary>

**Mechanism:** `tools/il-first/slicer` (Mono.Cecil) cuts reachable types/methods from
`System.Private.CoreLib.dll` under `CsharpcCoreLib.Upstream.*`, leaving public reference-pack types as stop
types whose internal calls form the static contract (`CSHARPC_UPSTREAM_MAP` / `Frontend/UpstreamSlice.cs`,
`tests/slicer.sh`).

**Initial spike measurements (Linux x86-64, `-O2` stripped):**

| Type | Slice (types/methods/IL) | Contract | Binary (shadow -> slice) | Run CPU | Deletable lines | Initial verdict |
|---|---|---:|---|---|---:|---|
| `List<T>` | 9 / 209 / 7.6 KB | 1 | 136.6 -> 148.9 KB (+9 %) | 203 -> 200 ms (=) | 556 + Linq path | **go** |
| `HashSet<T>` | 15 / 205 / 10.5 KB | 3 | 136.0 -> 156.0 KB (+15 %) | 483 -> 504 ms (+4 %) | 450 | **partial** (needs `#223`) |
| `Dictionary<K,V>` | 21 / 283 / 13.2 KB | 3 | 125.5 -> 179.6 KB (+43 %) | 306 -> 462 ms (+50 %) | 915 | **no-go** until `#223` |
| `StringBuilder` | 10 / 289 / 14.4 KB | 16 | 134.7 -> 135.5 KB (+0.6 %) | 470 -> 402 ms (=) | ~1,600 | **partial** (needs `#221`) |
| `Guid` / `System.Number` | 14 / 134 / 12.6 KB & 58 / 672 / 89.6 KB | 7 / 33 | blocked on `#221` | n/a | ~1,068 / ~3,500 | **blocked** by `#221` |

**What the spike resolved (`#221`–`#252`):**
1. **Builtin static-abstract interfaces & boxed dispatch (`#221`):** Slicer hosts `<Type>InterfaceMembers`
   (`IUtfChar<T>`, `IBinaryIntegerParseAndFormatInfo<T>`, `IBinaryFloatParseAndFormatInfo<T>`) for
   `FunctionCodeGen.BuiltinInterfaceMembers.cs`, plus `BoxedSpanFormattable` — unblocking `Guid`,
   `StringBuilder`, and `System.Number`.
2. **Inline default comparers (`#223`):** `FunctionCodeGen.DefaultComparers.cs` lowers
   `EqualityComparer<T>.Default`/`Comparer<T>.Default` inline like `CoreIntrinsics.AreEqual/HashOf/Compare`,
   erases dead `csrt_type_from_mt` calls, and avoids boxing value-type `GetHashCode()`, bringing
   `Dictionary<int,int>` and `HashSet<int>` within ~2–5 % of shadow instruction counts (`146.4M -> 151.3M`
   insert, `97.4M -> 93.3M` lookup).
3. **`SR` literals & generic instantiation (`#224`):** Slicer inlines reached `SR` strings (`List` overhead
   `+132 KB -> +12 KB`); `FunctionCodeGen.IlGenericInstantiation.cs` handles constant-`typeof`
   `CreateInstanceForAnotherGenericParameter`, while `IsDynamicCodeCompiled = false` avoids `ArraySortHelper`
   reflection.
4. **Compiler-hook cleanup & SIMD (`#252`):** Removed conflicting `StringBuilder`/`ListImpl` compiler hooks;
   lowered `Vector128<T>` (`<16 x i8>`), `Vector64<T>` on arm64, x86 SSE-v2 + runtime AES/PCLMUL/GFNI
   (`FunctionCodeGen.X86Isa.cs`), and arm64 AdvSimd + runtime crypto (`FunctionCodeGen.Arm64Isa.cs`), while
   keeping runtime C `IndexOf`/`SequenceEqual` where libc AVX2 wins.

**Completed flips (`#259`–`#399`, M2 complete):** `List<T>` (`CsharpcUpstream.dll` + `[UnsafeAccessor]`),
`Dictionary<K,V>`/`HashSet<T>`/`CollectionsMarshal` (`#274`, Marvin-seeded
`UpstreamRandomizedStringEqualityComparer` `#285`, literal-arg throw helpers),
`Queue<T>`/`Collection<T>`/`ReadOnly*` (`#367`), `Hashtable`/`ArrayList`/`BitArray` (`#372`, `#373`),
`ConcurrentDictionary`/`ConcurrentQueue` (`#399`), `StringBuilder`, `Guid`, `Convert`, `System.Number`, and
`System.Globalization` all flipped to CoreLib/framework IL under [ADR 0023](adr/0023-framework-il-first.md)
and [ADR 0024](adr/0024-runtime-boundary.md). See [`docs/il-first/`](il-first/).

</details>
