# ADR 0023 — Framework IL first

- **Status:** Accepted and implemented (policy 2026-11-08; M2 framework-IL flips complete across Linux,
  macOS, and Windows; issues `#187`, `#189`)
- **TL;DR:** csharpc hand-implements only runtime-coupled CoreLib internals and OS contracts, compiling every
  higher framework library directly from pinned .NET IL.
- **Related:** [ADR 0010](0010-il-frontend.md), [ADR 0013](0013-framework-il.md),
  [ADR 0024](0024-runtime-boundary.md), [ADR 0025](0025-optimizer-before-flips.md),
  [21-ownership.md](../21-ownership.md), [docs/il-first/](../il-first/)

## Why

- Hand-written C# shadows (`~169k` lines across Regex, JSON, LINQ, collections, networking, crypto)
  duplicated .NET and became the main source of silent semantic bugs (`#89` JSON culture, `Half`, `BigInteger`,
  `MathF`, vectors).
- Compiling .NET's own framework IL via `Frontend/Il` guarantees byte-identical library semantics by
  construction and shrank `src/Csharpc/corelib/` from 354 files to 215 (`~58.3k` lines).

## Decision

1. **Runtime core in C#, libraries from IL:** Keep only runtime-coupled `System.Private.CoreLib` contracts
   (object/string/array/type layout, GC/EH/thread interfaces, OS boundaries) in `src/Csharpc/corelib/`;
   compile higher assemblies from the shared framework's IL.
2. **Flip-and-delete rule:** Each library flips in its own PR once correctness, security guards, speed, and
   size pass measurement, deleting `corelib/<Area>` and shadow-only samples in the same PR (partial flips
   explicitly list remaining shadows). Missing capabilities are fixed generally in `Frontend/Il` or CoreLib
   contracts — never library-specific compiler hacks.
3. **CoreLib slicing (`src/Csharpc/upstream-types/`, `tools/il-first/slicer`):** CoreLib types (`List<T>`,
   `Dictionary<K,V>`, `StringBuilder`, `System.Number`, etc.) are listed per-library to prevent PR conflicts.
   At build time (`CsharpcUpstreamSlice`), Mono.Cecil (build-only via `Microsoft.NET.ILLink.Tasks`) cuts
   reachable IL from `System.Private.CoreLib.dll` into `CsharpcUpstream.dll` + `CsharpcUpstream.map`
   (`Frontend/UpstreamSlice.cs`), isolating internal helpers under `CsharpcCoreLib.Upstream.*`, resolving
   contract members (`[UnsafeAccessor]` / corelib shadows), and folding `SR` exception strings into literals
   (`ModuleCodeGen.ResourceLiterals.cs`).
4. **Metadata twins:** `Frontend/TwinReference.cs` (`System.Collections*` forwarding to CoreLib) and
   `Frontend/ImplementationTwin.cs` (`System.Private.Uri` behind `System.Runtime`, `#442`) hide duplicate
   public types during Roslyn binding without modifying upstream IL.

## Measurements

Each library flip runs `tools/il-first/ab.sh` (shadow vs IL against `.NET` recordings) and
`tools/il-first/measure-aot.sh` (stripped size, compile CPU, median runtime, callgrind instructions vs
NativeAOT), recording one row per library in `docs/il-first/<library>.md` (aggregated via
`tools/il-first/table.sh` -> [`docs/il-first/`](../il-first/)).

- **`SR` resource literals (`#272`):** Compiling `SR.GetResourceString` getters as direct string literals
  cut `CollectionBase` from `707 -> 269 KB`, `TypeConverter` from `3,700 -> 2,546 KB`, and CoreLib slice
  `List<T>` overhead from `+120 -> +12 KB`.
- **Switch policy:** `CSHARPC_IL_FIRST` / `--il-first` and `CSHARPC_UPSTREAM_MAP` exist only for A/B
  measurement; once a library flips, IL becomes the unconditional default.

## Trade-offs & alternatives

- **Compile cost & binary size:** Upstream IL pulls generic/reflection machinery when used (e.g., reflection
  `System.Text.Json` round 2 initially hit `3.33x` shadow size and `2.62x` compile CPU), mitigated by
  [ADR 0025](0025-optimizer-before-flips.md) / [ADR 0026](0026-shared-generics.md) shared generics and
  matching NativeAOT's `IsReflectionEnabledByDefault = false` default.
- **Alternative rejected — keeping shadows:** Zero upstream compile overhead, but unmaintainable `.NET` parity
  drift across ~100k lines of BCL code.

<details>
<summary>Implementation details & history (2026-11-08/09 JSON A/B & resolved blockers)</summary>

- **First flip (`#206`):** `System.Text.RegularExpressions` moved to framework IL alongside linking the SDK's
  `[GeneratedRegex]` source generator and deleting csharpc's regex shadow/generator.
- **`System.Text.Json` A/B rounds 0–2 (`#194`, `#201`, `#216`–`#243`):** Fixed general gaps (`Utf8Formatter` /
  `Utf8Parser`, `Base64` UTF-8 APIs, `Marvin.ComputeHash32` `starg` on by-ref, `ArrayBufferWriter` growth
  bug, `Decimal32`/`64`/`128` & `BFloat16`, `Activator.CreateInstance`, `Assembly.GetCustomAttributesData`,
  and `NullabilityInfoContext`). On 8 JSON samples (round 2), IL beat shadow throughput `1.5x` (`216 vs 324 ms`)
  while exposing the reflection-serializer bloat that drove [ADR 0025](0025-optimizer-before-flips.md) (`#320`).

</details>
