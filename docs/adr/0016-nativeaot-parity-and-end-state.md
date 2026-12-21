# ADR 0016 — NativeAOT parity and dotnet integration

- **Status:** Accepted (2026-10-24; milestones updated 2026-10-30). Direction for roadmap M7–M9.
- **TL;DR:** Target 100% behavioral parity with `.NET` `PublishAot` (NativeAOT) as the drop-in bar, culminating in replacing ILCompiler behind `dotnet publish -p:PublishAot=true` (M8/M9).
- **Related:** [capabilities.md](../capabilities.md), [08-drop-in.md](../08-drop-in.md), [ADR 0006](0006-closed-world-compilation.md), [ADR 0010](0010-il-frontend.md), [ADR 0013](0013-framework-il.md).

## Why

"Drop-in replacement for .NET" needs an objective compatibility bar. An ahead-of-time closed-world compiler cannot perform runtime code generation (`Reflection.Emit`, unbounded `Assembly.Load*`), and `.NET`'s own production AOT target is `dotnet publish -p:PublishAot=true` (NativeAOT / ILCompiler).

## Decision

- **100% NativeAOT parity:** Every program and library that builds and runs under NativeAOT must compile with `csharpc` and match stdout, exit codes, and exception types/messages.
- **Empirical scope:** Scope is decided by running NativeAOT (not by static wishlists), bringing interpreted expression trees (`System.Linq.Expressions`) and `dynamic` into scope while keeping NativeAOT-unsupported APIs as explicit diagnostics.
- **JIT as oracle & baseline:** Differential tests continue recording expectations via `dotnet run` where JIT and NativeAOT agree; speed and compile-time benchmarks compare against both JIT and `PublishAot`.
- **MSBuild & output parity (`Csharpc.Sdk`):** Honors NativeAOT property names (`PublishAot`, `RuntimeIdentifier`, `OptimizationPreference`, `IlcInstructionSet`, `InvariantGlobalization`, `StackTraceSupport`, `StripSymbols`, `NativeLib`, `DirectPInvoke`/`NativeLibrary`, `TrimMode`, trimming attributes/warnings, `AutoreleasePoolSupport`, `EventSourceSupport`, `RuntimeHostConfigurationOption`). Unsupported properties warn explicitly (`UseSystemResourceKeys=true` errors until resource keys match, sample 880). Output parity covers `.dbg`/`.pdb`/`.map` and static/shared `NativeLib` outputs.
- **IL front-end parity:** Because `dotnet` feeds `csc`-compiled IL to the AOT backend, every feature must work identically through the IL front-end ([ADR 0010](0010-il-frontend.md), [ADR 0015](0015-corelib-il.md)).
- **End state (M7 -> M8 -> M9):**
  1. **M7:** Standalone `csharpc` CLI beats NativeAOT on TechEmpower.
  2. **M8:** `csharpc` replaces ILCompiler in a `dotnet` fork, accepted when `dotnet/runtime` NativeAOT/library suites and SDK `PublishAot` tests pass.
  3. **M9:** TechEmpower beats NativeAOT end-to-end through `dotnet publish -p:PublishAot=true`.

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **100% NativeAOT (`PublishAot`) parity** | **Chosen** | Objective compatibility bar and seamless `dotnet` SDK migration path |
| JIT parity | Rejected | Impossible without runtime code generation (`Reflection.Emit`) |
| Custom `csharpc`-only MSBuild flags | Rejected | Breaks drop-in adoption for existing `.csproj` / `PublishAot` builds |
