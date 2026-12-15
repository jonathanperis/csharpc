# ADR 0013 — Framework assemblies from IL

- **Status:** Accepted and implemented (`src/Csharpc/Frontend/FrameworkIl.cs`); **expanded and superseded for CoreLib and major BCL libraries by [ADR 0023](0023-framework-il-first.md)**.
- **TL;DR:** Automatically pulls eligible `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` implementation assemblies into the IL front-end whenever program identifiers reference them.
- **Related:** [ADR 0010](0010-il-frontend.md), [ADR 0023](0023-framework-il-first.md), [12-corelib.md](../12-corelib.md), [18-compatibility.md](../18-compatibility.md#aspnet-core-and-the-techempower-app).

## Why

Writing C# shadows for leaf and web framework libraries (`System.Collections.Immutable`, `System.Reflection.Metadata`, `Microsoft.Extensions.*`, ASP.NET Core) does not scale to hundreds of thousands of lines, and requiring users to spell out shared-framework `<Reference HintPath=...>` paths breaks drop-in builds.

## Decision

Today, under [ADR 0023](0023-framework-il-first.md), major BCL libraries and sliced CoreLib types (`CsharpcUpstream.dll`) compile directly from `.NET`'s IL, while `FrameworkIl` automates shared-framework discovery (`--framework-il` overrides):

- **Eligibility:** Indexes `Microsoft.NETCore.App` (plus `Microsoft.AspNetCore.App` via `--framework` or `Microsoft.NET.Sdk.Web`), skipping `System.Private.*` and raw native-shim assemblies. Partially shadowed assemblies compile via `FrameworkIl.MixedWithShadows`, and reference-pack forwards (`System.Collections`) map cleanly via `TwinReference` facade copies.
- **Identifier scan (`~30 ms`):** A token pass over sources and global usings selects eligible assemblies whose namespaces, public types, or extension methods appear in code (plus transitive IL dependencies); the framework index caches per build (`~160 KB`).
- **CoreLib facade & boundaries:** Calls into `System.Private.CoreLib` resolve through `Frontend/CoreLibFacade.cs` and `IlAssembly.ShadowedMember` onto corelib contracts/slices. Deliberately excluded subsystems (e.g., `System.Xml` HTTP downloads) emit `ModuleCodeGen.IlBoundary` `CSLLVM0008` warnings + aborting stubs.

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Auto-indexed framework IL (`FrameworkIl`)** | **Chosen** | Zero manual `<Reference>` config; unused assemblies add zero binary/compile cost |
| Rewriting framework libraries as C# shadows | Rejected | Unmaintainable hundreds of thousands of lines (`System.Reflection.Metadata`, `Extensions`) |
| Fixed static allowlist | Rejected | Drifts whenever corelib coverage or .NET framework packs change |
| Double Roslyn semantic binding | Rejected | Token scan over cached index (~30 ms) avoids binding every program twice |

<details>
<summary>Implementation details & early measurements</summary>

- **Mixed & twin assemblies:** `FrameworkIl.MixedWithShadows` lets shadowed and IL types coexist in one assembly while keeping missing shadow members as `CSLLVM0002` errors (`ModuleCodeGen.IsShadowedIlType`). `TwinReference` renames forwarding reference-pack copies so facade forwarding (`List<T>`) never loops.
- **2026-10-24 baseline (`tests/projects/il/IlMetadataApp`, 1,318 IL + 1,407 corelib methods):** `~9 s` (`-O0`) / `~20 s` (`-O2`), `771 KB` stripped binary; showed corelib binding and single-threaded LLVM `-O2` as the next bottlenecks solved by [ADR 0014](0014-compile-time.md) and [ADR 0015](0015-corelib-il.md).

</details>
