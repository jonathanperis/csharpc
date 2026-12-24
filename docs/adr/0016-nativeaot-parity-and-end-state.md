# ADR 0016 — NativeAOT parity and dotnet integration

- **State:** Active (`src/Csharpc/Driver/IlcCompat.cs`, `src/Csharpc.Sdk/build/`, `tools/dotnet-fork/`)
- **Summary:** csharpc targets 100% behavioral parity with `.NET` `PublishAot` (NativeAOT) and ships three integration paths: standalone CLI, `Csharpc.Sdk`, and a zero-ILCompiler `.NET 11` SDK fork.
- **Related:** [capabilities.md](../capabilities.md), [drop-in.md](../drop-in.md), [ADR 0006](0006-closed-world-compilation.md), [ADR 0010](0010-il-frontend.md), [ADR 0015](0015-corelib-il.md), [ADR 0023](0023-framework-il-first.md)

## Rationale

An ahead-of-time closed-world compiler cannot perform runtime code generation (`Reflection.Emit`, unbounded `Assembly.Load*`). `.NET`'s production AOT target (`PublishAot` / NativeAOT) provides an objective compatibility bar, standard MSBuild contract, and drop-in migration path.

## Current Design

- **Parity bar and oracle:** Programs and libraries supported by NativeAOT must compile with csharpc and match stdout, exit codes, and exception types/messages; APIs NativeAOT rejects stay explicit diagnostics. Differential tests record expectations via `dotnet run` where JIT and NativeAOT agree (`NAME.aot` marks cases matching NativeAOT). Every feature works identically through the IL front-end ([ADR 0010](0010-il-frontend.md), [ADR 0015](0015-corelib-il.md)).

| Integration mode | Entry point | Key files |
|---|---|---|
| Standalone CLI | `csharpc app.cs` / `App.csproj` / `app.dll` / `csharpc --ilc @app.ilc.rsp` | `src/Csharpc/Driver/IlcCompat.cs`, `src/Csharpc/Frontend/Il/IlProgram.cs` |
| `Csharpc.Sdk` | `UseCsharpc=true`, `PublishCsharpc=true`, or `UseCsharpcPublishAot=true` | `src/Csharpc.Sdk/build/Csharpc.Sdk.targets`, `src/Csharpc.Sdk/build/Csharpc.PublishAot.targets`, `src/Csharpc.Sdk/build/Csharpc.PublishAot.Implementation.targets` |
| Zero-ILCompiler `.NET 11` SDK | Ordinary `dotnet publish -p:PublishAot=true` | `tools/dotnet-fork/build-sdk.sh`, `tools/dotnet-fork/patch-sdk.py`, `src/Csharpc.Sdk/build/Csharpc.NativeAot.targets` |

- **MSBuild property and item contract (`src/Csharpc/Driver/ProjectLoader.cs`, `src/Csharpc.Sdk/build/`):** Honors NativeAOT properties and items directly: `UseSizeOptimizedLinq`, `JsonSerializerIsReflectionEnabledByDefault`, `UseSystemResourceKeys`, `EventSourceSupport`, `AutoreleasePoolSupport`, `InvariantGlobalization`, `StackTraceSupport`, `StripSymbols`, `OptimizationPreference`, `IlcInstructionSet`, `NativeLib`, `CustomNativeMain`, `DirectPInvoke`, `DirectPInvokeList`, `NativeLibrary`, `NativeSystemLibrary`, `LinkerArg`, `TrimmerRootAssembly`, and `TypeMapEntryAssembly`.
- **Resource-key switch (`UseSystemResourceKeys`):** `src/Csharpc/CodeGen/ModuleCodeGen.Resources.cs` reads `System.Resources.UseSystemResourceKeys`; `src/Csharpc/CodeGen/FunctionCodeGen.IlFeatureSwitches.cs` and `src/Csharpc/CodeGen/FunctionCodeGen.CoreLib.cs` fold `CoreIntrinsics.UseSystemResourceKeys()` to a compile-time constant consumed by `src/Csharpc/corelib/UpstreamSupport.cs` and `src/Csharpc/corelib/Resources.cs` (enabling it dynamically when built `false` throws `PlatformNotSupportedException`).
- **Trimming and directive fidelity:** Applies embedded and standalone ILLink substitutions (`src/Csharpc/CodeGen/ModuleCodeGen.IlSubstitutions.cs`), `rd.xml` runtime directives (`src/Csharpc/CodeGen/ModuleCodeGen.RdXml.cs`), and compile-time feature-switch folding (`src/Csharpc/CodeGen/FunctionCodeGen.IlFeatureSwitches.cs`).
- **Verification suites:** `tests/dotnet-fork.sh`, `tests/sdk-publish-aot.sh`, `tools/m8-aot-suite/run.sh`, and `tools/m8-libs-aot-suite/run.sh` validate end-to-end `PublishAot` parity.

## Trade-offs

| Option | Decision | Reason |
|---|---|---|
| 100% NativeAOT (`PublishAot`) parity | Chosen | Objective compatibility bar and seamless `.NET` SDK drop-in path |
| Full JIT parity | Rejected | Incompatible with closed-world AOT without runtime code generation |
| Custom `csharpc`-only MSBuild flags | Rejected | Breaks adoption by existing `.csproj` / `PublishAot` builds |
