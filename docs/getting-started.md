# Quick Start

`csharpc` compiles C# source files, `.csproj` projects, and precompiled .NET assemblies straight to native executables or WebAssembly using Roslyn and LLVM 20. You can use it as a standalone CLI compiler like `rustc`, or wire it into `dotnet build` and `dotnet publish -p:PublishAot=true`.

## Install

Prebuilt releases include `csharpc`, the runtime bitcode, `.NET 11` framework IL, the bundled corelib, and `libLLVM` 20, so you do not need the .NET SDK installed to compile single `.cs` files. You only need a local `clang` and `lld` toolchain to compile the runtime shim and link the final binary.

### Linux (x86-64 and ARM64)

```bash
sudo apt install clang-20 lld-20
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
```

On Ubuntu 26.04 (where `libxml2-16` replaced `libxml2.so.2`), also install the distro `libllvm20` package so `csharpc` falls back automatically (or set `CSHARPC_LIBLLVM=/usr/lib/$(uname -m)-linux-gnu/libLLVM.so.20.1`).

### macOS (ARM64)

Make sure the Xcode Command Line Tools are installed, then install LLVM 20 via Homebrew:

```bash
brew install llvm@20
export PATH="$(brew --prefix llvm@20)/bin:$PATH"
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash
```

### Windows (x64)

Run the installer from PowerShell. It extracts `csharpc` into `%LOCALAPPDATA%\csharpc`. Make sure LLVM-MinGW's `bin\` directory (`clang` and `lld`) is on your `PATH`.

```powershell
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
```

### Container or `dotnet tool`

If you want `clang` and `libLLVM` preinstalled, run the container image directly. You can also install `csharpc` as a global .NET tool (which still uses your host `clang` and `lld` for linking).

```bash
# Container image (includes clang and libLLVM)
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app

# Global .NET tool (nuget.org or GitHub Packages)
dotnet tool install -g csharpc --prerelease
dotnet tool install -g csharpc --prerelease --add-source https://nuget.pkg.github.com/jonathanperis/index.json
```

### Building from source

To build `csharpc` yourself, install the `.NET 11` SDK, `LLVM 20` (`libLLVM-20`), and `clang`:

```bash
git clone https://github.com/jonathanperis/csharpc
cd csharpc
dotnet build src/Csharpc -c Release
alias csharpc="dotnet $PWD/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# Optional: compile csharpc itself with NativeAOT -> artifacts/csharpc-native/csharpc
tools/publish-native.sh
```

```bash
csharpc --version
```

## Compile your first program

Create a file named `Hello.cs`:

```csharp
Console.WriteLine("Hello from native C#!");
```

Compile it with `-O2` (the default) and run the resulting binary:

```bash
csharpc Hello.cs -O2 -o hello && ./hello
```

On Windows, write to `hello.exe` and run `.\hello.exe`. On Linux x86-64, that produces a stripped, hardened native executable of about **28 KiB** with no .NET runtime required at run time.

## Compilation Workflows

| Workflow | Command | When to use it |
|---|---|---|
| **Single `.cs` file** | `csharpc hello.cs -o hello` | Quick tools, scripts, and standalone apps. Pass `-r Lib.dll` to reference precompiled libraries. Uses file-based AOT defaults. |
| **`.csproj` project** | `csharpc App.csproj -c Release -o app` | Full MSBuild projects with `PackageReference`, `ProjectReference`, and built-in SDK source generators (`[JsonSerializable]`, `[LibraryImport]`, `[GeneratedRegex]`). |
| **Precompiled `.dll`** | `dotnet build App.csproj -c Release && csharpc bin/Release/net11.0/App.dll -o app` | When you already have compiled IL assemblies. `csharpc` lowers `Main` and its reachable dependencies straight from IL. |
| **WebAssembly (`wasm32-wasip1`, `wasm32-wasip2`, `browser-wasm`)** | `csharpc --target wasm32-wasip2 app.cs -o app.wasm` | Requires WASI SDK 27 (`WASI_SDK_PATH`) and `wasmtime` (`v48+`) or Node/browser. See [WebAssembly (WASI & Browser)](webassembly.md) for command modules, `--nativelib` reactors, WIT exports, and `browser-wasm` `[JSImport]`/`[JSExport]`. |
| **Android (`aarch64-linux-android`, `x86_64-linux-android`)** | `csharpc --target aarch64-linux-android app.cs -o app` | Auto-detects the NDK via `ANDROID_NDK_HOME` or `ANDROID_HOME/ndk`, or uses `CSHARPC_CC`. Defaults to API 28 (`android24` and `android30` also supported), includes the `JavaMarshal` GC bridge, and runs `x86_64-linux-android` on an API 34 KVM emulator in CI. Add `--nativelib` to emit a shared `.so`. |
| **Drop-in `PublishAot=true`** | `dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:UseCsharpcPublishAot=true` | Replaces NativeAOT's `ilc` step with `csharpc` via `Csharpc.Sdk`. On the zero-ILCompiler fork SDK, plain `dotnet publish -p:PublishAot=true` works without extra flags. |

> [!NOTE]
> **Third-party source generators:** The standalone NativeAOT `csharpc` binary runs only built-in SDK generators and reports `CS8034` on third-party NuGet source generators. Use `Csharpc.Sdk` (`dotnet build -p:UseCsharpc=true`, `dotnet publish -p:PublishCsharpc=true`, or `-p:PublishAot=true -p:UseCsharpcPublishAot=true`) or compile `csc`'s output IL (`dotnet build && csharpc bin/Release/net11.0/App.dll -o app`).

## Next steps

- [CLI Reference](cli-reference.md) — every compiler flag, recipes, optimization option, GC mode, hardening level, and environment variable.
- [Drop-in .NET & PublishAot](drop-in.md) — MSBuild integration with `Csharpc.Sdk`, supported NativeAOT properties, and the zero-ILCompiler fork SDK.
- [WebAssembly (WASI & Browser)](webassembly.md) — Preview 1 command modules, WASI reactors with WIT exports, native `wasm32-wasip2` components, and `browser-wasm` with `[JSImport]`/`[JSExport]`.
- [Debugging with GDB, LLDB & Editors](debugging.md) — emit DWARF debug info, load pretty-printers, and configure Neovim, Zed, or VS Code.
- [Capabilities & Platform Support](capabilities.md) — target triples, supported C#/.NET features, and closed-world boundaries.
- [Security & Hardening](security.md) — default exploit mitigations, memory-safety checks, sanitizers, and fuzzing.
