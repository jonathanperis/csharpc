# Drop-in .NET & PublishAot

You can build real `.csproj` solutions with `csharpc` in three ways: pass the project directly on the command line, opt into the `Csharpc.Sdk` MSBuild package, or use the zero-ILCompiler `.NET 11` fork SDK where plain `dotnet publish -p:PublishAot=true` runs `csharpc` automatically. All three honour NativeAOT's MSBuild property names so existing projects migrate cleanly ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)).

> [!NOTE]
> **`Csharpc.Sdk` prerequisites:** The `Csharpc.Sdk` NuGet package is pure IL. You need the **`.NET 11` GA SDK (`11.0.100+`)** (override with `-p:CsharpcSkipSdkVersionCheck=true`) and **`clang`** (`clang-20` / `lld-20` on Debian/Ubuntu, `llvm@20` on macOS, or LLVM-MinGW on Windows). For `libLLVM`, `Csharpc.Sdk` supports host-specific **`runtime.<rid>.Csharpc.LibLLVM`** packages (auto-provisioned from your configured NuGet feeds when no system `libLLVM` is present, or referenced explicitly to override the system copy); set `CsharpcAutoProvisionLibLLVM=false` in offline environments or point directly with `CSHARPC_LIBLLVM` / `CsharpcLibLLVM` and `CSHARPC_CC`.

## Choosing an integration path

| Path | Best when | Requires editing `.csproj`? | Downloads NativeAOT pack? |
|---|---|---|---|
| **Direct `csharpc App.csproj`** | Quick evaluation or CI scripts compiling outside MSBuild | No | No |
| **`Csharpc.Sdk` NuGet package** | Using stock `.NET 11` SDK with `dotnet build`/`publish` | Yes (`PackageReference`) | Only if `PublishAot=true` |
| **Zero-ILCompiler fork SDK** | Plain `dotnet publish -p:PublishAot=true` with zero `ILCompiler` | No | No |

## Three ways to integrate

### 1. Run `csharpc` directly on a `.csproj`

If you do not want to edit your project file, point `csharpc` at a `.csproj` (or a directory containing one):

```bash
csharpc path/to/App.csproj -c Release -o out/   # writes out/App
csharpc App.csproj -p:TargetFramework=net11.0 --emit llvm-ir
```

### 2. Use `Csharpc.Sdk` inside `dotnet build` and `dotnet publish`

Add a package reference to your project:

```xml
<ItemGroup>
  <PackageReference Include="Csharpc.Sdk" Version="0.2.0-alpha.*" PrivateAssets="all" />
</ItemGroup>
```

Then choose whether you want the standalone `csharpc` targets or full `PublishAot=true` replacement:

```bash
# Replace the apphost in $(OutDir) so `dotnet run` executes native code
dotnet build -p:UseCsharpc=true

# Emit a self-contained native binary in $(PublishDir)
dotnet publish -p:PublishCsharpc=true

# Intercept Microsoft's genuine PublishAot=true pipeline
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:UseCsharpcPublishAot=true
```

When working inside this repository without installing a NuGet package, you can inject the `.targets` file directly:

```bash
dotnet build -p:UseCsharpc=true \
  -p:CustomAfterMicrosoftCommonTargets="$REPO/src/Csharpc.Sdk/build/Csharpc.Sdk.targets" \
  -p:CsharpcCompilerPath="$REPO/src/Csharpc/bin/Release/net11.0/csharpc.dll"

dotnet publish -c Release -r linux-x64 -p:PublishAot=true \
  -p:CustomAfterMicrosoftCommonTargets="$REPO/src/Csharpc.Sdk/build/Csharpc.PublishAot.targets" \
  -p:CsharpcCompilerPath="$REPO/src/Csharpc/bin/Release/net11.0/csharpc.dll"
```

### 3. Build with the zero-ILCompiler `.NET 11` fork SDK

For environments where no `ILCompiler` or NativeAOT pack should even be downloaded, build the patched `.NET 11` SDK from [`tools/dotnet-fork/`](../tools/dotnet-fork/README.md):

```bash
tools/dotnet-fork/build-sdk.sh --out /tmp/dotnet-csharpc-sdk
/tmp/dotnet-csharpc-sdk/dotnet publish -c Release -r linux-x64 -p:PublishAot=true
```

No `csharpc`-specific flags are needed on the command line.

### Building the NuGet packages locally

Release builds publish the native CLI tool and `Csharpc.Sdk` to nuget.org via `.github/workflows/release.yml`. To pack and test them locally:

```bash
dotnet pack src/Csharpc.Sdk -o artifacts/packages
dotnet pack src/Csharpc -o artifacts/packages
dotnet tool install -g csharpc --add-source artifacts/packages --prerelease
```

## MSBuild properties

### `Csharpc.Sdk` properties

| Property | Purpose |
|---|---|
| `UseCsharpc` | When `true`, compiles natively during `dotnet build` and replaces the apphost in `$(OutDir)`. |
| `PublishCsharpc` | When `true`, produces a self-contained native binary during `dotnet publish`. |
| `UseCsharpcPublishAot` | When `true`, activates `Csharpc.PublishAot.targets` under `PublishAot=true`, replacing `IlcCompile` and `LinkNative` with `csharpc --ilc`. |
| `CsharpcArgs` | Extra CLI flags forwarded to `csharpc`, for example `-O3 -v`. |
| `CsharpcCompilerPath` | Overrides the path to `csharpc.dll` or the native `csharpc` binary. |
| `CsharpcLibLLVM` | Explicit path to the host `libLLVM` shared library (forwarded as `CSHARPC_LIBLLVM`; overrides bundled/cached/system resolution). |
| `CsharpcBundledLibLLVM` | Set automatically by `runtime.<host-rid>.Csharpc.LibLLVM`'s `buildTransitive/*.props` strictly for matching host OS and architecture (safe for cross-compilation). |
| `CsharpcAutoProvisionLibLLVM` | When `true` (default), restores `runtime.<host-rid>.Csharpc.LibLLVM` using your configured `NuGet.config` feeds if no explicit, bundled, cached, or system `libLLVM` is found. Set `false` to disable. |
| `CsharpcOutputPath` | Overrides the destination path for the compiled artifact. |
| `CsharpcConfiguration` | Overrides `-c`. `Debug` passes `-O0 -g`; other configurations pass `-O2`, or `-Os` when `OptimizationPreference=Size`. |
| `CsharpcKeepManagedPublishOutput` | Keeps managed `*.dll`, `*.pdb`, and `*.json` files inside `$(PublishDir)`. |
| `CsharpcDotnetHost` | Overrides the `dotnet` host executable invoked by MSBuild targets. |
| `CsharpcAllowUnsupported` | When `true`, passes `--allow-unsupported` as a porting aid ([debugging.md](debugging.md#porting-a-large-app---allow-unsupported)). Never enabled by default. |
| `UseNativeLibPrefix` | Controls whether native shared/static library outputs get a `lib` prefix. |
| `RuntimeIdentifier` | Selects the target triple and corresponding RID-specific NuGet assets. |

### NativeAOT properties and items

`csharpc` recognises the standard NativeAOT MSBuild properties and items below. Unimplemented NativeAOT properties emit a warning rather than failing silently.

| Property or Item | Behaviour |
|---|---|
| `NativeLib` | `Shared` (`.so`, `.dylib`, `.dll`) or `Static` (`.a`, `.lib`). Libraries default to `Shared` under `PublishCsharpc=true` ([runtime.md](runtime.md#native-hosting)). |
| `PublishAot` | Setting `false` disables AOT defaults (leaving reflection-based JSON enabled). When omitted or `true`, AOT defaults apply. |
| `InvariantGlobalization` | Turns globalization-invariant mode on or off. |
| `PredefinedCulturesOnly` | Restricts available cultures to predefined system cultures. |
| `JsonSerializerIsReflectionEnabledByDefault` | Controls whether `System.Text.Json` enables reflection-based serialization by default. |
| `OptimizationPreference` | `Size` selects `-Os`; `Speed` selects `-O2`. Explicit `-O*` CLI flags take precedence. |
| `IlcInstructionSet` | Comma-separated instruction sets or CPU groups such as `avx2`, `x86-64-v3`, or `-avx2`. Explicit `--cpu` and `--features` flags take precedence. |
| `StackTraceSupport` | `false` suppresses stack-trace recording unless `--stack-traces` is passed explicitly. `true` or omitted uses automatic recording. |
| `StripSymbols` | `true` enables `--strip`; `false` enables `--no-strip`. Explicit CLI flags take precedence. |
| `IlcFrameworkNativePath` | Points to a directory of .NET native shim archives (equivalent to `--framework-native-path`). |
| `CsharpcOpenSslPath` | Points to a directory of bundled OpenSSL 3 static or shared libraries on Linux and Android targets (equivalent to `--openssl-path`). |
| `EventSourceSupport` | Forwarded as a `RuntimeHostConfigurationOption` feature switch. |
| `UseSizeOptimizedLinq` | Forwarded as a `RuntimeHostConfigurationOption` feature switch (enabled by default in AOT mode). |
| `AutoreleasePoolSupport` | Forwarded as `EnableAutoreleasePool` when set. |
| `CustomNativeMain` | Expects a custom native `main()` and exposes `__managed__Main` (`--splitinit`). |
| `ExportsFile` | Specifies the linker exports file. |
| `IlcExportUnmanagedEntrypoints` | Exports `[UnmanagedCallersOnly]` entry points in the exports file. |
| `UnmanagedEntryPointsAssembly` | Exports `[UnmanagedCallersOnly(EntryPoint)]` methods from the named assemblies. |
| `DirectPInvoke` | Resolves specific `[DllImport]` targets directly at link time (`--directpinvoke`). |
| `DirectPInvokeList` | Path to a file listing direct P/Invoke entries (`--directpinvokelist`). |
| `NativeLibrary` | Adds static archives or object files to the link step. |
| `NativeSystemLibrary` | Links a system library by name (`-l<name>`). |
| `LinkerArg` | Passes an extra argument directly to the linker driver. |
| `TrimmerRootAssembly` | Roots all types of the named assembly for reflection (`--root` in `ilc` mode). |
| `TypeMapEntryAssembly` | Supplies root `[TypeMap]` attributes (`--typemap-entry-assembly` in `ilc` mode). |

## How MSBuild integration works

- **Project evaluation:** `csharpc` asks MSBuild for evaluated JSON via `-getProperty` and `-getItem`, so globs, conditions, and `Directory.Build.props` behave the same way they do under `dotnet build`. Source files from `ProjectReference` dependencies fold into one LLVM module, while `PackageReference` assemblies from `RuntimeCopyLocalItems` lower from IL ([ADR 0010](adr/0010-il-frontend.md)).
- **`Csharpc.Sdk` targets:** `CsharpcCompile` builds incrementally into `obj/`, `CsharpcCopyToOutput` replaces the apphost in `$(OutDir)`, and `CsharpcPublish` strips managed payloads while keeping `NativeCopyLocalItems`.
- **`PublishAot` interception:** `Csharpc.PublishAot.Overrides.targets` defers until `AfterMicrosoftNETSdkTargets`, preserves `WriteIlcRspFileForCompilation` and `ResolvedFileToPublish`, and routes `LinkNative` to `csharpc --ilc @...ilc.rsp` (an internal driver flag handled by `IlcCompat`). Under `ilc --emit obj`, runtime object files are combined via `ld -r` when `clang`'s LLVM major exceeds `libLLVM` (for example Android NDK toolchains).
- **Zero-ILCompiler fork SDK:** `Microsoft.NET.Sdk.targets` imports `Csharpc.NativeAot.targets` directly and removes ILCompiler and NativeAOT pack downloads, so an ordinary `dotnet publish -p:PublishAot=true` builds exclusively with `csharpc`.

All three integration paths are tested continuously by `tests/projects.sh`, `tests/publish-aot.sh`, and `tests/dotnet-fork.sh`.

## Troubleshooting

- **`libLLVM` or `clang` not found:** Set `CSHARPC_LIBLLVM=/path/to/libLLVM-20.so` (or `.dylib`/`.dll`) and `CSHARPC_CC=/path/to/clang-20`.
- **SDK version check mismatch:** Pass `-p:CsharpcSkipSdkVersionCheck=true` if testing on a custom `.NET 11` SDK layout.
- **Inspecting forwarded flags & timings:** Pass `-p:CsharpcArgs="-v"` to print every compiler phase, partition count, and peak RSS.

## Feature switches, exit codes, and known limits

Single `.cs` files and `PublishAot=true` builds apply NativeAOT's default feature switches: `UseSizeOptimizedLinq` is on and reflection-based JSON is off. For context, on the LINQ benchmark size-optimized mode runs in `1.80 s` at `969 KiB`, compared with `0.79 s` at `1,369 KiB` in speed mode.

Compiler exit codes are consistent across all workflows:

| Exit code | Meaning |
|---|---|
| `0` | Compilation succeeded. |
| `1` | Compilation failed (user error or explicit diagnostic). |
| `2` | Invalid command-line arguments. |
| `70` | Internal compiler error (for example, failed LLVM module verification). |

Current limits to keep in mind:

- **BCL and NuGet packages:** Libraries compile from framework IL over the corelib contracts ([corelib.md](corelib.md)). Missing members report `CSLLVM0002`. In the IL front-end, `TypedReference` opcodes (`mkrefany`, `refanytype`, `refanyval`) are supported; `arglist`, `jmp`, `ckfinite`, and undocumented C# source keywords (`__makeref`, `__reftype`, `__refvalue`) stay explicit diagnostics ([capabilities.md](capabilities.md)).
- **Dynamic code and reflection:** Like NativeAOT, `Assembly.Load` and `Reflection.Emit` are outside the closed-world model ([ADR 0018](adr/0018-reflection-metadata.md), [ADR 0019](adr/0019-dynamic.md)).
- **Source generators and targets:** Project generators run via Roslyn's `GeneratorDriver`, with JSON, `LibraryImport`, and Regex generators built in ([interop-io.md](interop-io.md#libraryimport-and-other-source-generators)). The standalone NativeAOT `csharpc` binary runs only those built-in/linked generators and reports `CS8034` on third-party NuGet source generators; use `Csharpc.Sdk` (`dotnet publish -p:PublishCsharpc=true` / `UseCsharpcPublishAot=true`) or compile `csc`'s output IL (`dotnet build && csharpc bin/Release/net11.0/App.dll -o app`). Linux x64/ARM64, macOS ARM64, Windows x64, and WebAssembly (`wasm32-wasip1`/`wasm32-wasip2`/`browser-wasm`) are tested on every CI run, with Linux, macOS, and Windows supporting bit-identical [reproducible builds](testing.md#reproducible-builds).
