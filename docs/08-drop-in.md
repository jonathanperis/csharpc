# 08 — Drop-in toolchain

Compile existing `.csproj` solutions directly with `csharpc` or integrate into `dotnet build`, `dotnet run`, and `dotnet publish` via `Csharpc.Sdk` with NativeAOT MSBuild property parity ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)).

**At a Glance**

| | |
|---|---|
| **What it gives you** | MSBuild evaluation of `.csproj` + `ProjectReference` + `PackageReference`, `UseCsharpc`/`PublishCsharpc` targets, and NativeAOT property parity |
| **Key files in `src/`** | [`src/Csharpc/Driver/ProjectLoader.cs`](../src/Csharpc/Driver/ProjectLoader.cs), [`src/Csharpc.Sdk/build/Csharpc.Sdk.targets`](../src/Csharpc.Sdk/build/Csharpc.Sdk.targets) |
| **Primary commands** | `csharpc App.csproj -c Release -o app` or `dotnet publish -p:PublishCsharpc=true -c Release` |

## Usage

### 1. CLI on a `.csproj`

```sh
csharpc path/to/App.csproj            # -> path/to/bin/csharpc/App
csharpc path/to/dir/                  # the single .csproj in that directory
csharpc                               # the single .csproj in the current directory
csharpc App.csproj -o out/            # -> out/App (trailing '/' or existing dir)
csharpc App.csproj -c Release -o app  # Release #if symbols/properties; -O/-g are separate
csharpc App.csproj -p:TargetFramework=net11.0 -p:Foo=Bar
```

### 2. `dotnet build` / `dotnet run` / `dotnet publish`

Add `Csharpc.Sdk` to the project (or import its targets directly without a package feed):

```xml
<PackageReference Include="Csharpc.Sdk" Version="0.1.0-alpha" PrivateAssets="all" />
```

```sh
dotnet build   -p:UseCsharpc=true      # native binary replaces the apphost in $(OutDir)
dotnet run     -p:UseCsharpc=true      # runs the native binary
dotnet publish -p:PublishCsharpc=true  # publish dir contains one native binary (like PublishAot)

# Without installing Csharpc.Sdk package (used by repo tests):
dotnet build -p:UseCsharpc=true \
  -p:CustomAfterMicrosoftCommonTargets=$REPO/src/Csharpc.Sdk/build/Csharpc.Sdk.targets \
  -p:CsharpcCompilerPath=$REPO/src/Csharpc/bin/Release/net11.0/csharpc.dll
```

### 3. MSBuild Properties & Items

**`Csharpc.Sdk` properties** (`Csharpc.Sdk.targets`):

| Property | Meaning |
|---|---|
| `UseCsharpc` / `PublishCsharpc` | Enable native replacement on `Build` / self-contained native publish on `Publish` |
| `CsharpcArgs` | Extra compiler flags, e.g. `-O3 -v` |
| `CsharpcCompilerPath` | Path to a locally built `csharpc.dll` overriding the packaged compiler |
| `CsharpcOutputPath` | Output path for `dotnet build` (default: apphost path) |
| `CsharpcConfiguration` | Override `-c` passed to `csharpc` (default `$(Configuration)`; `Debug` builds use `-O0 -g`, others `-O2`) |
| `CsharpcKeepManagedPublishOutput` | `true` preserves managed `*.dll`/`*.pdb`/`*.json` files in `PublishDir` |
| `CsharpcAllowUnsupported` | `true` passes `--allow-unsupported` porting aid ([13-debugging.md](13-debugging.md#porting-a-large-app---allow-unsupported)); never on by default |
| `CsharpcDotnetHost` | `dotnet` host path used to invoke `csharpc.dll` |
| `UseNativeLibPrefix` | Controls the `lib` prefix on shared/static `NativeLib` outputs |
| `RuntimeIdentifier` | Selects target triple (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`) and RID NuGet assets |

**NativeAOT properties & items honoured by `ProjectLoader.cs`** (unimplemented NativeAOT properties emit a warning):

| Property / Item | Meaning |
|---|---|
| `NativeLib` | `Shared` or `Static` (library projects default to `Shared` under `PublishCsharpc=true`, [04-runtime.md](04-runtime.md#native-hosting)) |
| `PublishAot` | `false` disables NativeAOT AOT defaults (leaving reflection JSON enabled); omitted/`true` applies AOT defaults |
| `InvariantGlobalization`, `PredefinedCulturesOnly` | Globalization-invariant mode and culture restriction |
| `JsonSerializerIsReflectionEnabledByDefault` | Enables or disables reflection-based `System.Text.Json` serialization |
| `EventSourceSupport`, `UseSizeOptimizedLinq` | Forwarded via `RuntimeHostConfigurationOption` |
| `CustomNativeMain`, `ExportsFile`, `IlcExportUnmanagedEntrypoints` | Host provides `main()` (`--splitinit`), linker exports file (`--exportsfile`), export unmanaged entry points |
| `DirectPInvoke`, `DirectPInvokeList` | Direct link-time `[DllImport]` resolution (`--directpinvoke` / `--directpinvokelist`) |
| `NativeLibrary`, `NativeSystemLibrary`, `LinkerArg` | Link archives/objects, `-l<name>` system libs, or raw linker flags |
| `UnmanagedEntryPointsAssembly` | Export `[UnmanagedCallersOnly(EntryPoint)]` methods from named assemblies |

Note: `--framework-native-path <dir>` (for `.NET` native shims such as `libSystem.IO.Compression.Native.a`, required on WebAssembly) is currently CLI-only; `IlcFrameworkNativePath` is not yet read by `ProjectLoader.cs`.

### 4. Packaging & Distribution

```sh
dotnet pack src/Csharpc.Sdk -o artifacts/packages   # Csharpc.Sdk: targets + compiler
dotnet pack src/Csharpc     -o artifacts/packages   # csharpc: .NET global tool
dotnet tool install -g csharpc --add-source artifacts/packages --prerelease
```

Published release workflows (`.github/workflows/release.yml`) publish RID-specific NativeAOT tool packages (`csharpc.<rid>` + pointer `csharpc`) to GitHub Packages on green `main` builds and to nuget.org on `v*` tags. Both carry `src/runtime/*.c` (built and cached in `~/.cache/csharpc`) and require host `clang`/`lld`.

## Diagnostics & Exit Codes

Messages follow MSBuild's format (`file(line,col): error ID: message`) with TTY colors unless `NO_COLOR` is set: `0` success, `1` compile errors, `2` bad CLI arguments, `70` internal compiler error.

## How It Works

- **Project evaluation (`ProjectLoader.cs`):** Queries `dotnet msbuild -getProperty:... -getItem:...` JSON evaluation so globs, `Directory.Build.props`, conditions, and `DefineConstants` match `dotnet build`.
- **Closed-world folding:** `ProjectReference` sources fold into one compilation and one LLVM module (unioned global usings). `PackageReference` and `<Reference>` DLLs come from `ResolvePackageAssets` (`RuntimeCopyLocalItems`) and compile from IL on demand ([ADR 0010](adr/0010-il-frontend.md)).
- **MSBuild targets (`Csharpc.Sdk.targets`):** `CsharpcCompile` (`AfterTargets="Build"`) builds incrementally into `obj/`; `CsharpcCopyToOutput` replaces the apphost so `dotnet run` runs native code; `CsharpcPublish` writes the self-contained binary and removes managed payload files (`*.dll`, `*.pdb`, `*.deps.json`, `*.runtimeconfig.json`) while preserving `NativeCopyLocalItems`.
- **Feature-switch defaults:** Single `.cs` files and `PublishAot=true` projects apply NativeAOT defaults (`IsSizeOptimized=true`, reflection JSON disabled); regular projects read `RuntimeHostConfigurationOption` from MSBuild evaluation.

<details><summary>Feature-switch sizing notes and drop-in test suite (tests/projects.sh)</summary>

- **`UseSizeOptimizedLinq`:** `System.Linq.Enumerable.IsSizeOptimized` changes observable behavior such as `TryGetNonEnumeratedCount`. On the LINQ throughput benchmark, speed-optimized takes `0.79 s` vs `1.80 s` user CPU (`1,369` vs `969` KiB stripped, [ADR 0023](adr/0023-framework-il-first.md)). `csharpc`'s own self-host build enables `UseSizeOptimizedLinq=true` to stay within runner memory limits.
- **`tests/projects.sh`:** Verifies `tests/projects/HelloProject` (multi-file, partial classes, `#if`, `<Using>` alias, `ProjectReference` to `MathLib`) across all 4 modes (`csharpc HelloProject.csproj`, `dotnet build -p:UseCsharpc=true` ELF verification, `dotnet run -p:UseCsharpc=true`, and packed `Csharpc.Sdk` `dotnet publish -p:PublishCsharpc=true`), plus `tests/projects/cli/`, `allow-unsupported/`, `CSRT_TRACE_THROWS=1`, `cli-errors/`, and `tests/projects/native/DirectPInvoke`.

</details>

## Known Limits

| Area | Current Status |
|---|---|
| **BCL coverage** | Compiled from framework IL (`CsharpcUpstream.dll` + `FrameworkIl`) over C# corelib contracts ([12-corelib.md](12-corelib.md)); missing members report `CSLLVM0002` ([06-roadmap.md](06-roadmap.md)) |
| **NuGet packages** | IL front-end compiles reachable IL and selects RID assets; only out-of-scope opcodes (`TypedReference`, `arglist`, `jmp`, `ckfinite`) stay diagnostics |
| **Dynamic loading / Emit** | `Assembly.Load` and `Reflection.Emit` are unsupported (same closed-world limits as NativeAOT; [ADR 0018](adr/0018-reflection-metadata.md), [ADR 0019](adr/0019-dynamic.md)) |
| **Source generators** | Analyzers stay in `CoreCompile`; project generators run via Roslyn `GeneratorDriver` per referenced project, with JSON, `LibraryImport`, and Regex generators built in ([16-interop-io.md](16-interop-io.md#libraryimport-and-other-source-generators)) |
| **Targets** | Linux x86-64/ARM64, macOS ARM64, Windows x64, and `wasm32-wasip1` tested in CI; requires host `clang`/LLVM-MinGW/WASI SDK |
| **Build time** | ReadyToRun compiler, parallelized; hello world builds in ~1 s at `-O0`, large apps are LLVM-bound ([ADR 0014](adr/0014-compile-time.md)) |
