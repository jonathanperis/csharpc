# ADR 0023 — Framework IL first

- **State:** Active (`src/Csharpc/Frontend/FrameworkIl.cs`, `src/Csharpc/Frontend/UpstreamSlice.cs`, `tools/il-first/slicer`, `src/Csharpc/upstream-types/`)
- **Summary:** `csharpc` hand-implements only runtime-coupled CoreLib internals and OS contracts, compiling higher BCL and ASP.NET Core libraries directly from .NET framework IL.
- **Related:** [ADR 0010](0010-il-frontend.md), [ADR 0024](0024-runtime-boundary.md), [ADR 0026](0026-shared-generics.md), [12-corelib.md](../12-corelib.md), [18-compatibility.md](../18-compatibility.md#aspnet-core-and-the-techempower-app), [21-ownership.md](../21-ownership.md), [docs/il-first/](../il-first/)

## Rationale

Reimplementing BCL libraries as C# shadows duplicates .NET and creates silent semantic drift (formatting, culture, numeric edge cases, and exception messages). Lowering .NET's own IL directly through `src/Csharpc/Frontend/Il` guarantees library parity by construction while keeping `src/Csharpc/corelib/` restricted to runtime layout, GC/EH/thread contracts, and OS boundaries.

## Current Design

- **Auto-indexed framework IL (`src/Csharpc/Frontend/FrameworkIl.cs`):** Indexes `Microsoft.NETCore.App` (plus `Microsoft.AspNetCore.App` when referenced), excluding `System.Private.CoreLib` and assemblies calling unserved runtime shims. A lexical identifier scan over source files and global usings selects eligible assemblies whose namespaces, public types, or extension methods appear (plus transitive IL dependencies and facade targets); the index caches per compiler build and framework directory under `~/.cache/csharpc`. `--framework-il A,B` forces eligible assemblies; `--framework-il none` disables automatic selection. Partially shadowed assemblies coexist through `MixedWithShadows` (`System.Net.Primitives`, `System.Net.NetworkInformation`, and `NativeTls.Family` when `NativeTls.On` is set).
- **CoreLib facade & boundaries (`src/Csharpc/Frontend/CoreLibFacade.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.Il.cs`):** Generates forwarding facades for `System.Private.*` references not compiled from IL so Roslyn unifies types onto the reference pack or corelib without `CS0012`. Deliberately excluded boundaries emit `CSLLVM0008` warnings and aborting stubs.
- **CoreLib slicing (`src/Csharpc/upstream-types/`, `tools/il-first/slicer`, `src/Csharpc/Frontend/UpstreamSlice.cs`):** Per-library `.txt` lists declare CoreLib types cut from `System.Private.CoreLib.dll` at build time (`CsharpcUpstreamSlice` in `src/Csharpc/Csharpc.csproj`, build-only `Mono.Cecil` from `Microsoft.NET.ILLink.Tasks`) into `CsharpcUpstream.dll` + `CsharpcUpstream.map` (plus a 32-bit slice under `upstream32/` for `wasm32-wasip1`, never falling back to 64-bit). Internal helpers live under `CsharpcCoreLib.Upstream.*`; contract hooks live in `src/Csharpc/corelib/UpstreamSupport.cs`.
- **Metadata twins (`src/Csharpc/Frontend/TwinReference.cs`, `src/Csharpc/Frontend/ImplementationTwin.cs`):** `TwinReference` produces cached, renamed reference-pack copies (`System.Collections`, `System.Collections.Concurrent`, `System.Memory`, `System.Threading`) so forwards into CoreLib do not cycle during Roslyn binding. `ImplementationTwin` hides duplicate public types inside `System.Private.*` implementation assemblies (such as `System.Private.Uri`) whose public surface stays in `System.Runtime`, preventing `CS0433` while codegen maps them to the implementation.
- **`SR` resource literal folding (`src/Csharpc/CodeGen/ModuleCodeGen.ResourceLiterals.cs`):** Replaces `SR` getters matching `ldstr key; (ldnull | ldstr default); call SR.GetResourceString; ret` with direct string literals. `FxResources.*.SR` tables ship only when lowered code performs a dynamic `SR.GetResourceString` or `SR.get_ResourceManager` lookup.
- **AOT feature-switch defaults (`src/Csharpc/Driver/Compiler.cs`, `src/Csharpc/Driver/ProjectLoader.cs`):** Defaults `System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault` to `false` to match NativeAOT unless overridden, and maps MSBuild properties such as `UseSizeOptimizedLinq` (`System.Linq.Enumerable.IsSizeOptimized`) and `EventSourceSupport` (`System.Diagnostics.Tracing.EventSource.IsSupported`).

## Measurements

Each framework-IL library is evaluated with `tools/il-first/ab.sh` (shadow vs IL against real `.NET` recordings) and `tools/il-first/measure-aot.sh` (stripped size, compile CPU, median runtime, and callgrind instructions vs NativeAOT), then aggregated by `tools/il-first/table.sh` across the `39` library reports in [docs/il-first/](../il-first/). `CSHARPC_IL_FIRST` / `--il-first` (`src/Csharpc/Frontend/IlFirst.cs`) and `CSHARPC_UPSTREAM_MAP` exist only for A/B measurement against remaining shadows before moving a library unconditionally to IL.

## Trade-offs

- **Compile cost & binary size:** Upstream IL pulls generic and reflection machinery when referenced, mitigated by shared generics ([ADR 0026](0026-shared-generics.md)), `SR` literal folding, and NativeAOT feature-switch defaults.
- **Token-scan superset vs double binding:** Lexical scanning can occasionally select an unused assembly whose namespace and type names appear in comments or strings, avoiding the latency of binding every program twice in Roslyn.
- **Hand-written CoreLib core:** `System.Private.CoreLib`'s runtime-coupled internals cannot come from unmodified framework IL and remain in `src/Csharpc/corelib/` behind explicit contracts.
