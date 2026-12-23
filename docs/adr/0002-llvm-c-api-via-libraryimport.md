# ADR 0002 — LLVM C API Bindings via `[LibraryImport]`

- **State:** Active (`src/Csharpc/Llvm/Native.cs`, `src/Csharpc/Llvm/Llvm.cs`, `src/Csharpc/Llvm/IrBuilder.cs`)
- **Summary:** csharpc invokes LLVM's C API directly through source-generated `[LibraryImport]` bindings over a dynamically probed `libLLVM` 18–20 shared library.
- **Related:** [`src/Csharpc/Llvm/Native.cs`](../../src/Csharpc/Llvm/Native.cs), [02-architecture.md](../02-architecture.md)

## Rationale

The compiler requires fast in-memory IR construction, verification, pass-manager optimization, and object emission without maintaining a C++ shim build or pinning builds to version-locked native NuGet packages.

## Current Design

- **Minimal bindings (`src/Csharpc/Llvm/Native.cs`):** Binds only the required `llvm-c/*.h` entry points using source-generated `[LibraryImport]` with `StringMarshalling.Utf8`.
- **Blittable handles:** Wraps opaque pointers as `readonly record struct` values (`LLVMValueRef(nint)`, `LLVMTypeRef(nint)`, etc.) so handle arrays marshal by pinning without copies; `TakeMessage` frees returned LLVM strings with `LLVMDisposeMessage`.
- **Probe order (`Native.Resolve`):**
  1. `$CSHARPC_LIBLLVM`
  2. Bundled `lib/` next to the executable (`libLLVM-20.so`, `libLLVM.so.20.1`, `libLLVM-18.so`, `libLLVM.so.18.1`, `libLLVM.dylib`, `libLLVM-20.dll`, `libLLVM-18.dll`), then the executable directory itself
  3. System sonames/paths (`libLLVM-20.so`, `libLLVM.so.20.1`, `/usr/lib/llvm-20/lib/libLLVM.so`, `libLLVM-19.so`, `libLLVM.so.19.1`, `libLLVM-18.so`, `libLLVM.so.18.1`, `/usr/lib/llvm-18/lib/libLLVM.so`, `libLLVM.so`)
  4. macOS Homebrew `llvm@20`, then `llvm@18` (`/opt/homebrew/opt/llvm@20/lib/libLLVM.dylib`, `/usr/local/opt/llvm@20/lib/libLLVM.dylib`, then `llvm@18`), then `libLLVM.dylib`
  5. Windows LLVM-MinGW / official LLVM (`libLLVM-20.dll`, `libLLVM-18.dll`, `LLVM-C.dll`)
- **Version check & sibling tools:** `EnsureSupportedVersion` accepts LLVM 18–20; `TryResolveLoadedPath` resolves the loaded file path for sibling `clang` discovery.
- **Ergonomic API & passes:** Wraps handles with C# helpers (`Llvm.cs`, `IrBuilder.cs`) and executes LLVM's new pass manager via `LLVMRunPasses` (`default<On>`, `default<Os>`, `default<Oz>`).

## Trade-offs

- **Zero native shim & AOT compatibility:** Works against system or bundled LLVM 18–20 shared libraries, and `[LibraryImport]` stays NativeAOT-ready for self-hosting.
- **C API limits & release builds:** C++-only APIs are inaccessible, enums must stay aligned with LLVM headers, and release `libLLVM` builds abort rather than assert on malformed IR (`gdb` + `--emit llvm-ir` diagnose builder bugs).
- **Alternatives rejected:** `LLVMSharp` (pins builds to specific NuGet native packages); piping textual `.ll` to `opt`/`llc` (serialization overhead and extra process spawns); `[DllImport]` (runtime-generated marshalling stubs).
