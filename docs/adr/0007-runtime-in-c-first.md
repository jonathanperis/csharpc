# ADR 0007 — Bootstrap runtime in C first

- **Status:** Completed (M0–M1); superseded for library code by [ADR 0008](0008-runtime-in-csharp.md) and [ADR 0023](0023-framework-il-first.md), and clarified in [ADR 0017](0017-runtime-tiers.md).
- **TL;DR:** csharpc bootstrapped with a small C11 runtime (`csrt`) and intrinsic table so early programs worked before the compiler supported enough C# to compile its own corelib.
- **Related:** [04-runtime.md](../04-runtime.md), [01-prior-art.md](../01-prior-art.md), [ADR 0008](0008-runtime-in-csharp.md), [ADR 0017](0017-runtime-tiers.md)

## Why

Writing a C# corelib compiled by csharpc requires generics, structs, interfaces, and exceptions. Waiting for full language support before having a working runtime would have blocked end-to-end differential tests for weeks.

## Decision

- Implement a small C11 runtime (`src/runtime/csrt.c`, `csrt.h`) compiled and cached on demand by `clang`, defining a stable object/vtable/exception ABI ([04-runtime.md](../04-runtime.md)).
- Map supported BCL methods (`Intrinsics.cs`) directly to LLVM intrinsics, `libm`, or `csrt` C helpers while Roslyn binds against real `.NET` reference assemblies.
- Once language coverage matured (M1/M2), move library code to C# corelib ([ADR 0008](0008-runtime-in-csharp.md)) and then framework IL ([ADR 0023](0023-framework-il-first.md)), keeping only GC, unwinding, threads, and OS calls in C ([ADR 0017](0017-runtime-tiers.md)).

## Trade-offs & alternatives

- **Fast bootstrap & cross-compilation:** Shipping `csrt` as C source made early targets a `clang --target=...` flag and let differential tests verify semantics immediately.
- **Temporary C duplication & optimizer opacity:** C formatting helpers could not inline across call sites until replaced by C# corelib and framework IL.
- **Alternatives rejected:** Bootstrapping in C# from day one (blocked on missing compiler features); targeting NativeAOT's CoreCLR runtime ABI (tightly coupled to RyuJIT's stack-map and EH contracts, what sank LLILC); writing `csrt` in Rust/C++ (extra toolchain for minimal gain).
