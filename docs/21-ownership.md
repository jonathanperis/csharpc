# 21 — Who owns what: the ownership map of the corelib

> **At a Glance** · Issue [#191](https://github.com/jonathanperis/csharpc/issues/191) under `#187`:
> **csharpc owns the compiler, C runtime (`csrt`), and a thin CoreLib runtime contract; upstream framework
> IL supplies everything above** ([ADR 0023](adr/0023-framework-il-first.md),
> [ADR 0024](adr/0024-runtime-boundary.md)).
> - **Post-M2 shrinkage on `main`:** `src/Csharpc/corelib/` dropped from **354 files (169,705 lines)** to
>   **215 files (~58.3k lines)**; run `tools/il-first/ownership.sh [--summary|--contract]` for live counts.

## Boundary & runtime contract surface

- **What stays in `src/Csharpc/corelib/`:** Layout-coupled types (`String`, `Array`, `Object`, `Type`,
  `Exception`, `Thread`, `RuntimeHelpers`, `Unsafe`, span helpers) and thin OS P/Invoke contracts under option
  **(b)** of [ADR 0024](adr/0024-runtime-boundary.md): `corelib/IO/SystemNative.cs`,
  `corelib/Net/SystemNative.Net.cs`, `corelib/Crypto/CryptoNative*.cs`, `IO/Posix.cs`, and `IO/Win32.cs`.
- **Native shims & C addenda:** Prebuilt NativeAOT shims supply zlib-ng, brotli, and Apple crypto; approved C
  addenda cover EventPipe (`runtime/events.c`) and Windows IOCP (`runtime/iocp.c`).
- **Upstream runtime surface (`tools/il-first/ownership.sh --contract`):** CoreCLR's `System.Private.CoreLib`
  exposes `200` FCalls, `328` QCalls, and `160` `libSystem.Native` (`123`) / `libSystem.Globalization.Native`
  (`37`) imports across **80 types** (`Interop+Sys`, `RuntimeTypeHandle`, `GC`, `RuntimeMethodHandle`,
  `RuntimeAssembly`, `Math`/`MathF`, `Thread`, `RuntimeHelpers`, `String`, `Marshal`, `Delegate`, `Exception`,
  `Array`, `Interlocked`, `ValueType`, `SpanHelpers`). Collections, `StringBuilder`, `Convert`, formatting,
  `Guid`, and globalization sit above that boundary.

## Part B: mixed-mode CoreLib slicing

- **Build-time slicer (`tools/il-first/slicer`, Mono.Cecil):** Cuts CoreLib types listed under
  `src/Csharpc/upstream-types/` (`List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `Concurrent*`,
  `StringBuilder`, `Guid`, `Convert`, `System.Number`, `System.Globalization`, `System.IO`) into
  `CsharpcUpstream.dll` + `CsharpcUpstream.map` (`Frontend/UpstreamSlice.cs`).
- **Contracts & `SR` literals:** Public reference-pack types stay stop types whose non-public internal calls
  bind via `[UnsafeAccessor]` and corelib contracts; `SR` exception strings inline as literals.
- **Measurement:** Exercise individual slices via `tests/slicer.sh`; per-library flip records and NativeAOT
  comparisons live in [`docs/il-first/`](il-first/).
