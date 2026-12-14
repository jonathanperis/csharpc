# 00 — Vision

## The dream

C, C++, Rust, Swift, Zig, Go (via gollvm), Fortran (flang), Julia and many others share one optimizer
and one set of code generators: LLVM. Each has a *front-end* that understands the language and lowers
it to LLVM IR. LLVM handles everything after that: SSA optimization, vectorization, instruction
selection for a dozen architectures, object files, debug info and link-time optimization.

C# has never had such a front-end. Its compilers target IL, and IL is executed by a JIT (CoreCLR,
Mono) or turned into native code by .NET's own AOT compilers, which reuse the RyuJIT backend. LLVM
shows up only at the edges of the .NET ecosystem: Mono's LLVM mode, the abandoned LLILC project, and the
experimental NativeAOT-LLVM branch for WebAssembly (see [01-prior-art.md](01-prior-art.md)).

**csharpc is a C# front-end for LLVM**: `csharpc hello.cs -o hello` should feel exactly like
`clang hello.c -o hello` or `rustc hello.rs`. The compiler is written in C#, uses Roslyn for parsing
and semantic analysis, and owns everything from Roslyn's lowered control-flow graph down to the
linked binary.

It has two ways in, sharing one compiler:

- **Standalone**, like rustc: `csharpc` on `.cs` files or a `.csproj`, no .NET SDK workflow required.
- **As .NET's AOT layer**, where NativeAOT sits today: `dotnet publish -p:PublishAot=true` hands the IL to
  csharpc instead of ILCompiler, with NativeAOT's MSBuild properties and outputs — a drop-in replacement
  ([ADR 0016](adr/0016-nativeaot-parity-and-end-state.md)).

The compiler is C#. The runtime is C where C is the right tool (garbage collector, unwinding, threads, OS
boundaries) and C# for the library surface ([ADR 0017](adr/0017-runtime-tiers.md)).

## Why

- **C# as a systems language.** Modern C# already has `Span<T>`, `ref struct`, function pointers,
  `stackalloc`, `unsafe` and source generators. A compiler without a mandatory JIT or VM lets that
  subset reach places .NET does not go today: tiny static binaries, kernels and bootloaders,
  microcontrollers, plugins loaded by C hosts.
- **Every LLVM target for free.** Once the IR is right, AArch64, RISC-V, wasm32, PowerPC and
  embedded ARM need only a runtime port, not a new code generator.
- **Cross-language optimization.** LLVM bitcode from csharpc, clang and rustc can be linked and
  optimized together with LTO. A C# function can be inlined into a C caller and vice versa, without
  P/Invoke marshalling layers.
- **The LLVM tool ecosystem.** Sanitizers, `llvm-mca`, PGO, `perf`/DWARF symbolization, `opt` pass
  experimentation and coverage instrumentation all work on any language with a front-end.
- **Learning and research.** csharpc is a readable, end-to-end compiler for a mainstream language,
  in that language. Roslyn's `ControlFlowGraph` turns out to be a remarkably good mid-level IR (see
  [ADR 0003](adr/0003-roslyn-cfg-as-mir.md)), and this project is an experiment in how far it goes.

## Goals

1. **Faithful C# semantics.** A program's observable behavior must match .NET. The differential test
   suite ([05-testing.md](05-testing.md)) enforces this. When csharpc can't compile something
   correctly, it must refuse with a diagnostic (`CSLLVM0001`), never silently miscompile.
2. **A drop-in toolchain.** Existing .NET projects build with csharpc unchanged:
   `dotnet build`/`dotnet publish` integration, the BCL surface (compiled primarily from .NET's own
   framework IL over a thin C# corelib contract layer, [ADR 0023](adr/0023-framework-il-first.md)),
   and NuGet packages / precompiled assemblies lowered through the IL front-end ([ADR 0010](adr/0010-il-frontend.md)).
3. **Better than the original where it counts.** Smaller binaries, faster start-up, lower memory,
   competitive or better throughput, and stronger exploit mitigations by default — measured
   reproducibly against NativeAOT and the JIT, including the cases where csharpc loses.
4. **As much C# as possible.** The compiler is C#; the library surface comes from .NET's framework IL
   and a C# corelib compiled with each program; only the GC, unwinding, threads and the OS
   boundary stay in C ([ADR 0017](adr/0017-runtime-tiers.md)).
5. **A complete, mature toolset for one target.** csharpc targets **.NET 11 GA and C# 14**:
   a fixed language version, library surface and Roslyn release, so the work can converge on
   completeness and polish instead of tracking moving targets.
6. **Multi-platform evidence.** Linux x86-64 and ARM64, macOS ARM64 and Windows x64, plus WebAssembly (WASI) as a cross
   target, each with its own CI job running the same differential suite against real .NET on that platform.

## Why it matters

csharpc is meant as a **demonstration for the .NET ecosystem**, not a competitor to it: a compiler
built from the official C# front-end plus LLVM, verified against .NET itself, that shows a different
point in the design space is viable — whole-program compilation, a library written in C#, LLVM's
optimizer and tooling. If the ideas are useful to the .NET team — to borrow, to build on, or to adopt
csharpc itself — the project has done its job. That is why rigor (differential testing, honest
benchmarks, documented trade-offs) matters more here than feature count.

## Non-goals

- **Tracking future .NET releases.** The scope is fixed to .NET 11 / C# 14 (see goal 5).
- **Unrestricted reflection, `Reflection.Emit` or dynamic loading of code.** These are incompatible
  with closed-world AOT, as they are under NativeAOT.
- **Reimplementing the C# language front-end.** Roslyn does parsing, binding, overload resolution,
  nullable analysis and lowering of language sugar. Duplicating that would be a multi-year detour
  ([ADR 0001](adr/0001-roslyn-as-frontend.md)).
- **A JIT or interpreter mode.** csharpc is an ahead-of-time compiler only.

## What success looks like

- **Language and library:** idiomatic C# — generics, interfaces, exceptions, closures, async, records, LINQ,
  collections, JSON, regular expressions, networking and TLS — compiles and matches .NET; DWARF debug info; real
  threads; binaries 8–120× smaller than NativeAOT's with faster start-up; benchmark throughput ahead of the JIT and mostly
  ahead of NativeAOT ([benchmarks/RESULTS.md](../benchmarks/RESULTS.md)).
- **Real-world evidence:** unmodified Microsoft sample programs, measured against NativeAOT
  ([18-compatibility.md](18-compatibility.md)); NuGet packages and the program itself consumed through the IL
  front-end — a true drop-in; csharpc compiles itself.
- **Current milestone & next steps:** M0–M6 are done, and M7 (TechEmpower via standalone `csharpc`) is at
  203 better / 237 ties / 16 worse of 456 metrics vs NativeAOT (96.5 % beating or tying, awaiting sign-off).
  Next: M8 (the dotnet fork behind `PublishAot`) and M9 (TechEmpower through the fork) — see
  [06-roadmap.md](06-roadmap.md) and [20-status.md](20-status.md).

## Further reading

- [Why LLVM is a Game Changer for Compilers](https://www.youtube.com/watch?v=3WojCM9r0Ls) (The Coding
  Gopher, video): the front-end / LLVM IR / back-end split that csharpc builds on.
- [docs/01-prior-art.md](01-prior-art.md): clang, rustc, gollvm and the .NET-specific predecessors.
