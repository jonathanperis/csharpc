# ADR 0002 — Bind LLVM with `[LibraryImport]`

- **Status:** Accepted (2026-10-22)
- **TL;DR:** csharpc calls the LLVM C API directly via source-generated `[LibraryImport]` bindings over the system `libLLVM` shared library.
- **Related:** [`src/Csharpc/Llvm/Native.cs`](../../src/Csharpc/Llvm/Native.cs), [07-spike-log.md](../07-spike-log.md)

## Why

The compiler needs fast in-memory IR construction, verification, pass-manager optimization, and object emission without dragging in C++ wrapper builds or version-locked NuGet native packages.

## Decision

- Bind only the required `llvm-c/*.h` functions in `src/Csharpc/Llvm/Native.cs` using `[LibraryImport]` with `StringMarshalling.Utf8`.
- Represent LLVM handles as blittable `readonly record struct` wrappers (`LLVMValueRef(nint)`) so handle arrays marshal by pinning without copies.
- Probe `$CSHARPC_LIBLLVM`, then `libLLVM-18`, `19`, and `20` via a `DllImportResolver`, freeing returned LLVM strings with `LLVMDisposeMessage`.
- Expose ergonomic C# 14 extension helpers (`Llvm.cs`, `IrBuilder.cs`) and invoke LLVM's new pass manager via `LLVMRunPasses("default<On>")`.

## Trade-offs & alternatives

- **Zero native shim or C++ build:** Any system LLVM 18–20 shared library works (opaque pointers and `*2` APIs), and `[LibraryImport]` keeps marshalling AOT-ready for self-hosting.
- **C API limits & no release assertions:** Some features (such as statepoints) live only in C++, and system `libLLVM` builds abort on invalid API calls instead of asserting (`gdb` + `--emit llvm-ir` diagnose builder bugs; enum values must stay synced with LLVM headers).
- **Alternatives rejected:** `LLVMSharp` (ties builds to specific NuGet native packages); piping textual `.ll` to `opt`/`llc` (string escaping overhead and extra process spawns; `--emit llvm-ir` already provides `.ll` output); `[DllImport]` (runtime-generated marshalling stubs).
