# `tools/dotnet-fork` — M8 `PublishAot` SDK integration

Produces a standalone `.NET 11` SDK directory whose `dotnet publish -p:PublishAot=true` pipeline runs `csharpc` (`Csharpc.NativeAot.targets`) directly with zero `Microsoft.DotNet.ILCompiler`, `ILCompiler.Build.Tasks.dll`, or `Microsoft.NETCore.App.Runtime.NativeAOT.*` dependency.

## Usage

```bash
export PATH="$HOME/.dotnet11:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
tools/dotnet-fork/build-sdk.sh --out /tmp/dotnet-csharpc-sdk

/tmp/dotnet-csharpc-sdk/dotnet publish App.csproj -c Release -r linux-x64 -p:PublishAot=true
```

Verify end-to-end with an isolated `NUGET_PACKAGES` (confirming zero `*ilcompiler*` downloads):

```bash
tests/dotnet-fork.sh
tests/dotnet-fork.sh platform   # TechEmpower Platform.csproj under the fork SDK
```

Run the 25 `dotnet/runtime` NativeAOT `SmokeTests` through plain `dotnet publish -p:PublishAot=true`:

```bash
tools/m8-aot-suite/run.sh --fork-dotnet /tmp/dotnet-csharpc-sdk/dotnet -j 2
```

## Minimal `dotnet/sdk` Patch (`patch-sdk.py`)

Only two files in `Sdks/Microsoft.NET.Sdk/targets/` are modified (plus adding `Csharpc.NativeAot.targets` and `sdk/<ver>/Csharpc/`):

1. `Microsoft.NET.Sdk.targets`: imports `$(MSBuildThisFileDirectory)Csharpc.NativeAot.targets` instead of `$(ILCompilerTargetsPath)` when `$(PublishAot) == 'true'`.
2. `Microsoft.NET.Sdk.FrameworkReferenceResolution.targets`: sets `<PublishAotUsingRuntimePack>false</PublishAotUsingRuntimePack>` and clears `NativeAOT` `RuntimePackLabels` before `<ProcessFrameworkReferences>` when `$(PublishAot) == 'true'`, and removes `ILCompiler` / `Runtime.NativeAOT` items from `_PackageToDownload`, `_ImplicitPackageReference`, `HostILCompilerPack`, and `TargetILCompilerPack`.
