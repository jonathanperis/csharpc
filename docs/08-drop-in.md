# Drop-in .NET & PublishAot

Compile `.csproj` solutions directly with `csharpc`, or integrate into `dotnet build`, `dotnet run`, and `dotnet publish` via `Csharpc.Sdk` with NativeAOT MSBuild parity ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)).

**At a Glance:** MSBuild JSON evaluation + `UseCsharpc`/`PublishCsharpc` targets ([`ProjectLoader.cs`](../src/Csharpc/Driver/ProjectLoader.cs), [`Csharpc.Sdk.targets`](../src/Csharpc.Sdk/build/Csharpc.Sdk.targets)), `PublishAot=true` ILCompiler replacement ([`Csharpc.PublishAot.targets`](../src/Csharpc.Sdk/build/Csharpc.PublishAot.targets), [`IlcCompat.cs`](../src/Csharpc/Driver/IlcCompat.cs)), and the standalone zero-ILCompiler fork SDK ([`tools/dotnet-fork/`](../tools/dotnet-fork/README.md), [`Csharpc.NativeAot.targets`](../src/Csharpc.Sdk/build/Csharpc.NativeAot.targets)) — run `csharpc App.csproj -c Release -o app`, `dotnet publish -p:PublishCsharpc=true -c Release`, `dotnet publish -p:PublishAot=true -p:UseCsharpcPublishAot=true -c Release -r <rid>`, or plain `dotnet publish -p:PublishAot=true -c Release -r <rid>` on a patched fork SDK.

> **Prerequisites for `Csharpc.Sdk`:** The NuGet package is pure IL and does **not** bundle `libLLVM`. It requires the **`.NET 11` GA SDK (`11.0.100+`)** (override with `-p:CsharpcSkipSdkVersionCheck=true`), plus host **`libLLVM` 18–20** and **`clang`** (`apt: libllvm18 clang-18 lld-18`, `brew: llvm@18`, Windows: LLVM-MinGW), or `CSHARPC_LIBLLVM` / `CSHARPC_CC`.

## Usage

```sh
# 1. Direct CLI on a .csproj (or single .csproj in dir / cwd)
csharpc path/to/App.csproj -c Release -o out/   # -> out/App (trailing '/' or existing dir)
csharpc App.csproj -p:TargetFramework=net11.0 --emit llvm-ir

# 2. dotnet build / run / publish (after adding <PackageReference Include="Csharpc.Sdk" ... PrivateAssets="all" />)
dotnet build   -p:UseCsharpc=true      # replaces apphost in $(OutDir) so `dotnet run` runs native code
dotnet publish -p:PublishCsharpc=true  # self-contained native binary in $(PublishDir)

# Without package install (used by repo tests):
dotnet build -p:UseCsharpc=true \
  -p:CustomAfterMicrosoftCommonTargets=$REPO/src/Csharpc.Sdk/build/Csharpc.Sdk.targets \
  -p:CsharpcCompilerPath=$REPO/src/Csharpc/bin/Release/net11.0/csharpc.dll

# 3. Genuine PublishAot=true pipeline (replaces NativeAOT ilc via Csharpc.PublishAot.targets)
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:UseCsharpcPublishAot=true   # with Csharpc.Sdk package

# Or without package install:
dotnet publish -c Release -r linux-x64 -p:PublishAot=true \
  -p:CustomAfterMicrosoftCommonTargets=$REPO/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets \
  -p:CsharpcCompilerPath=$REPO/src/Csharpc/bin/Release/net11.0/csharpc.dll

# 4. Patched zero-ILCompiler fork SDK (plain PublishAot=true, no csharpc flags)
tools/dotnet-fork/build-sdk.sh --out /tmp/dotnet-csharpc-sdk
/tmp/dotnet-csharpc-sdk/dotnet publish -c Release -r linux-x64 -p:PublishAot=true

# 5. NuGet packaging (CLI RID NativeAOT tools + Csharpc.Sdk publish to nuget.org via .github/workflows/release.yml)
dotnet pack src/Csharpc.Sdk -o artifacts/packages && dotnet pack src/Csharpc -o artifacts/packages
dotnet tool install -g csharpc --add-source artifacts/packages --prerelease
```

## MSBuild Properties & Items

| `Csharpc.Sdk` Property | Meaning |
|---|---|
| `UseCsharpc` / `PublishCsharpc` | Replace apphost on `Build` / produce self-contained native binary on `Publish` |
| `UseCsharpcPublishAot` | `true` activates `Csharpc.PublishAot.targets` under `PublishAot=true` (replaces `IlcCompile`/`LinkNative` with `csharpc --ilc`) |
| `CsharpcArgs` / `CsharpcCompilerPath` | Extra CLI flags (`-O3 -v`) / override `csharpc.dll` path |
| `CsharpcOutputPath` / `CsharpcConfiguration` | Override output path / override `-c` (`Debug` passes `-O0 -g`, others `-O2` or `-Os` with `OptimizationPreference=Size`) |
| `CsharpcKeepManagedPublishOutput` / `CsharpcDotnetHost` | Keep managed `*.dll`/`*.pdb`/`*.json` in `PublishDir` / override `dotnet` host |
| `CsharpcAllowUnsupported` | `true` passes `--allow-unsupported` porting aid ([13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)); never default |
| `UseNativeLibPrefix` / `RuntimeIdentifier` | Control `lib` prefix on native libs / select target triple & RID NuGet assets |

**Honoured NativeAOT properties & items** (`ProjectLoader.cs`; unimplemented ones emit a warning):

| NativeAOT Property / Item | Meaning |
|---|---|
| `NativeLib` | `Shared` (`.so`/`.dylib`/`.dll`) \| `Static` (`.a`/`.lib`); libraries default to `Shared` under `PublishCsharpc=true` ([04-runtime.md](04-runtime.md#native-hosting)) |
| `PublishAot` | `false` disables AOT defaults (leaves reflection JSON on); omitted/`true` applies AOT defaults |
| `InvariantGlobalization`, `PredefinedCulturesOnly` | Globalization-invariant mode and culture restriction |
| `JsonSerializerIsReflectionEnabledByDefault` | Enable or disable reflection-based `System.Text.Json` serialization |
| `OptimizationPreference` | `Size` (`-Os`) \| `Speed` (`-O2`); explicit `-O*` CLI flags win |
| `IlcInstructionSet` | Comma-separated instruction sets/CPU groups (`avx2`, `x86-64-v3`, `-avx2`, ...); `--cpu`/`--features` win |
| `StackTraceSupport` | `false` suppresses stack-trace recording (explicit `--stack-traces` wins); `true`/omitted is automatic |
| `StripSymbols` | `true` (`--strip`) \| `false` (`--no-strip`); explicit `--strip`/`--no-strip` flags win |
| `IlcFrameworkNativePath` | Directory of `.NET` native shim archives (`--framework-native-path`) |
| `EventSourceSupport`, `UseSizeOptimizedLinq`, `AutoreleasePoolSupport` | Forwarded as `RuntimeHostConfigurationOption` switches (`EnableAutoreleasePool` when set) |
| `CustomNativeMain`, `ExportsFile`, `IlcExportUnmanagedEntrypoints` | `__managed__Main` (`--splitinit`), linker exports file, export unmanaged entry points |
| `UnmanagedEntryPointsAssembly` | Export `[UnmanagedCallersOnly(EntryPoint)]` methods from named assemblies |
| `DirectPInvoke`, `DirectPInvokeList` | Direct link-time `[DllImport]` resolution (`--directpinvoke` / `--directpinvokelist`) |
| `NativeLibrary`, `NativeSystemLibrary`, `LinkerArg` | Link static archives/objects, `-l<name>`, or raw linker flags |

## How It Works, Diagnostics & Limits

- **Evaluation & folding (`ProjectLoader.cs`):** Evaluates MSBuild JSON (`-getProperty`/`-getItem`) so globs, conditions, and `Directory.Build.props` match `dotnet build`; `ProjectReference` sources fold into one LLVM module, and `PackageReference` `RuntimeCopyLocalItems` compile from IL ([ADR 0010](adr/0010-il-frontend.md)).
- **Targets (`Csharpc.Sdk.targets` / `Csharpc.PublishAot.targets` / `Csharpc.NativeAot.targets`):** `CsharpcCompile` builds incrementally into `obj/`; `CsharpcCopyToOutput` swaps the apphost; `CsharpcPublish` strips managed payload files while keeping `NativeCopyLocalItems`. Under `PublishAot=true` (`UseCsharpcPublishAot=true` or `CustomAfterMicrosoftCommonTargets=Csharpc.PublishAot.targets`), `Csharpc.PublishAot.Overrides.targets` defers to `AfterMicrosoftNETSdkTargets`, preserves `WriteIlcRspFileForCompilation` and `ResolvedFileToPublish`, and routes `LinkNative` to `csharpc --ilc @...ilc.rsp` (`IlcCompat.cs`). In a patched `.NET 11` fork SDK ([`tools/dotnet-fork/`](../tools/dotnet-fork/README.md)), `Microsoft.NET.Sdk.targets` imports standalone `Csharpc.NativeAot.targets` directly and `Microsoft.NET.Sdk.FrameworkReferenceResolution.targets` strips ILCompiler/NativeAOT pack downloads, so plain `dotnet publish -p:PublishAot=true` compiles end-to-end with zero ILCompiler packages. `tests/projects.sh`, `tests/publish-aot.sh`, and `tests/dotnet-fork.sh` verify all three paths.
- **Feature switches & exit codes:** Single `.cs` files and `PublishAot=true` apply NativeAOT defaults (`UseSizeOptimizedLinq=true`, reflection JSON off; LINQ throughput size-optimized `1.80 s / 969 KiB` vs speed `0.79 s / 1,369 KiB`). MSBuild-formatted diagnostics return `0` ok, `1` compile error, `2` bad CLI, `70` ICE.

| Known Limit | Current Status |
|---|---|
| **BCL & NuGet** | Compiled from framework IL over corelib contracts ([12-corelib.md](12-corelib.md)); missing members report `CSLLVM0002`, out-of-scope opcodes (`TypedReference`, `arglist`, `jmp`, `ckfinite`) stay diagnostics ([capabilities.md](capabilities.md)) |
| **Dynamic / Reflection** | No `Assembly.Load` / `Reflection.Emit` (NativeAOT closed world, [ADR 0018](adr/0018-reflection-metadata.md), [ADR 0019](adr/0019-dynamic.md)) |
| **Generators & Targets** | Project generators run via Roslyn `GeneratorDriver` (JSON, `LibraryImport`, Regex built in, [16-interop-io.md](16-interop-io.md#libraryimport-and-other-source-generators)); Linux x64/ARM64, macOS ARM64, Windows x64, and `wasm32-wasip1` tested in CI ([reproducible builds](05-testing.md#reproducible-builds)) |
