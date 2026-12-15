<div align="center">

# csharpc

**A C# front-end for LLVM.**
Compile C# source and .NET IL straight to hardened native executables — what `clang` is to C, `rustc` to Rust.

[![CI](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml/badge.svg)](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml)
[![Website & Documentation](https://img.shields.io/badge/docs-jonathanperis.dev%2Fcsharpc-0f766e)](https://jonathanperis.dev/csharpc/)
![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)
![LLVM 18](https://img.shields.io/badge/LLVM-18-262D3A)
![C# 14](https://img.shields.io/badge/C%23-14-239120)
![license MIT](https://img.shields.io/badge/license-MIT-blue)

**[Website & Documentation](https://jonathanperis.dev/csharpc/)** · **[Quick Start](docs/getting-started.md)** · **[Roadmap & North Star](docs/06-roadmap.md)** · **[Benchmarks](benchmarks/RESULTS.md)** · **[Codebase Map](https://jonathanperis.dev/csharpc/codebase/)**

</div>

Use **csharpc** standalone (`csharpc app.cs -o app`, or on a `.csproj` / `.dll`), or as `.NET`'s AOT backend behind `PublishAot` ([ADR 0016](docs/adr/0016-nativeaot-parity-and-end-state.md)). Priority order: **security, speed, size**.

```console
$ csharpc hello.cs -o hello && ./hello
Hello from C# compiled by LLVM!
$ ls -lh hello
-rwxr-xr-x 1 dev dev 28K hello
```

## Verified proof scorecard

| Area | Measured result | Source |
|---|---|---|
| **Correctness** | **100 %** conformance corpus (195 programs), 997 differential samples (`-O0`/`-O2` byte-identical to `dotnet run`), 0 silent miscompilations (`CSLLVM0001` explicit diagnostic) | [Testing](docs/05-testing.md) |
| **Security** *(1st priority)* | Hardened by default (Full RELRO + `BIND_NOW`, NX, 4 KiB separate-code, stack probes, `_FORTIFY_SOURCE=3`), checked by `tools/checksec.sh`; `--hardening=max` adds CET/BTI/PAC | [Security](docs/17-security.md) |
| **Speed** *(2nd priority)* | Beats .NET JIT on **20/20** CI microbenchmarks, beats/ties NativeAOT on **16/20** (x86-64); TechEmpower M7 (`main` 2026-12-14): **203 better, 237 ties, 16 worse** of 456 metrics (**96.5 %**), plus post-snapshot Tier-1 SIMD `Span`/`SearchValues`, inline sealed casts, `EventMultiWaiter`, and nursery/64 KiB GC speedups landed on `main` | [Benchmarks](benchmarks/RESULTS.md) |
| **Size & memory** *(3rd priority)* | **28 KiB** hello world (budget `32 KiB`), `11–161 KiB` microbenchmarks (`8–120×` smaller than NativeAOT), TechEmpower `15.94 vs 16.18 MiB` (`343 vs 551 ms` start-up, `1.6×–11×` lower peak RSS) | [Benchmarks](benchmarks/RESULTS.md) |
| **NativeAOT parity & self-hosting** | **247/249 (99.2 %)** Microsoft compatibility corpus (remaining 2 fixed on `main`); compiles Roslyn from IL (`IlRoslynHostApp`) and self-compiles `csharpc` at `-O0` (`4:25`) and `-O2` (`14:49`) | [Compatibility](docs/18-compatibility.md) |

## Progression & North Star (M0–M9)

| Milestone | Status | Scope & current gate |
|---|---|---|
| **M0–M6** Core, BCL IL, 5 targets, parity, self-host | Done | 5 CI targets (`linux-x64/arm64`, `macos-arm64`, `windows-x64`, `wasm32-wasi`), [39 Framework IL flips](docs/il-first/), self-hosting at `-O0` and `-O2` |
| **M7** TechEmpower (`csharpc` CLI) | Awaiting sign-off | `main` (`df76a1eb` + Tier-1 runtime follow-ups) beats or ties NativeAOT on **96.5 %** of 456 ASP.NET Core `Platform` metrics |
| **M8** `dotnet` fork (`PublishAot`) | Next | Wire `csharpc` as the AOT layer behind `dotnet publish -p:PublishAot=true` and pass dotnet's AOT/libraries suites |
| **M9** TechEmpower via `PublishAot` | Finish line | Beat NativeAOT on TechEmpower through the fork's `PublishAot` pipeline |

See [docs/06-roadmap.md](docs/06-roadmap.md) and [docs/20-status.md](docs/20-status.md) for the full feature matrix and current status.

## Quick install

Prebuilt archives bundle `csharpc`, `corelib/`, `runtime/`, `CsharpcUpstream.dll`, `.NET 11` ref/framework IL, and `libLLVM` 18 (no .NET SDK needed; host `clang` required).

```bash
# Linux (Ubuntu: sudo apt install clang-18 lld-18) / macOS (brew install llvm@18)
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash

# Container (includes clang + libLLVM, linux/amd64) | or dotnet tool (requires host clang)
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app
dotnet tool install -g csharpc --prerelease

# Cross-compile to WebAssembly (WASI SDK 24 + wasmtime) or build a .csproj
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
csharpc App.csproj -c Release -o app
```

```powershell
# Windows PowerShell (requires LLVM-MinGW clang + lld on PATH)
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
```

**Build from source** (requires .NET 11 SDK, LLVM 18, `clang`):

```bash
git clone https://github.com/jonathanperis/csharpc && cd csharpc
dotnet build src/Csharpc -c Release
dotnet src/Csharpc/bin/Release/net11.0/csharpc.dll hello.cs -o hello && ./hello
```

See [docs/getting-started.md](docs/getting-started.md) for all **47 CLI flags**, build/GC modes (`--gc-concurrent`, `--gc-nursery`, `--hardening`, `--corelib`), **36 diagnostic env vars**, and manual install steps, and [docs/08-drop-in.md](docs/08-drop-in.md) for `Csharpc.Sdk` MSBuild integration (`UseCsharpc` / `PublishCsharpc`).

## How it works

```mermaid
flowchart LR
    src["C# / .csproj / .dll"] --> fe["Roslyn + IL Front-End<br/>CFG and decoded IL"]
    fe --> mid["Lowering and Specialization<br/>generics · async · EH"]
    il["Framework IL + C# Corelib"] --> mid
    mid --> opt["LLVM 18 IR + LTO"]
    rt["csrt (C runtime)<br/>GC · threads · unwind"] --> opt
    opt --> link["clang link"] --> exe(["Native / WASI binary"])
```

- **Roslyn front-end:** Official C# 14 parser, binder, and diagnostics against `.NET 11` reference assemblies; precompiled `.dll` inputs lower through the IL front-end ([ADR 0010](docs/adr/0010-il-frontend.md)).
- **ControlFlowGraph & IR lowering:** `ControlFlowGraph` (MIR) and IL blocks lower to LLVM IR with `mem2reg`, canonical shared generics for reference types ([ADR 0026](docs/adr/0026-shared-generics.md)), monomorphized value types, stack allocation, and LLVM coroutine `async`.
- **Framework IL + corelib + `csrt`:** BCL libraries compile directly from `.NET`'s own framework IL over `src/Csharpc/corelib` runtime contracts ([ADR 0023](docs/adr/0023-framework-il-first.md)), paired with a small C runtime (`src/runtime`) for GC, unwinding, threads, and OS boundaries.
- **Whole-program LLVM 18 LTO + `clang`:** Internal linkage, class-hierarchy devirtualization, LTO-linked `csrt`, and hardened native linking (`ELF`, `Mach-O`, `PE`, `wasm32-wasip1`).

## Language, library & honest limits

| Area | Coverage & semantics |
|---|---|
| **Types & statements** | Classes, structs, records, interfaces (default & static abstract), generic math, tuples, `Span<T>`/`Memory<T>`, `unsafe`/pointers/`calli`, patterns, `try`/`catch`/`finally`/filters, `async`/`await`, iterators, LINQ, C# 14 extensions, `dynamic` ([ADR 0019](docs/adr/0019-dynamic.md)) |
| **Runtime & GC** | Thread-safe conservative STW mark-sweep GC (opt-in `--gc-concurrent` and `--gc-nursery`), real OS threads, `Monitor`/`Lock`/`EventMultiWaiter`/`Parallel`, finalizers, Itanium EH, DWARF `-g` & portable PDBs |
| **BCL & networking** | `System.Collections.*`, LINQ, `Regex`, `System.Text.Json`, `System.Number`/ICU formatting, `System.IO`, pipes, processes, sockets (`epoll`/`kqueue`/`IOCP`), `HttpClient`, TLS (`SslStream`, X.509 on OpenSSL/Security.framework/CNG), expression trees |
| **Unsupported by design** | NativeAOT closed-world limits (no runtime codegen or dynamic assembly loading; reflection scoped to `[DynamicallyAccessedMembers]`, [ADR 0018](docs/adr/0018-reflection-metadata.md)); `TypedReference`/`arglist`/`jmp`/`ckfinite` opcodes; remaining unimplemented BCL APIs fail explicitly with `CSLLVM0001` or `NotSupportedException` |

## Documentation & repository

Browse the full documentation site at **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)** or start from [docs/README.md](docs/README.md):

| Section | Key docs |
|---|---|
| **Start** | [Quick Start & CLI](docs/getting-started.md) · [Drop-in .NET & MSBuild](docs/08-drop-in.md) · [Security & Hardening](docs/17-security.md) · [Debugging](docs/13-debugging.md) |
| **Compiler & Runtime** | [Architecture](docs/02-architecture.md) · [LLVM IR Lowering](docs/03-lowering.md) · [Runtime (`csrt`)](docs/04-runtime.md) · [Async](docs/10-async.md) · [Threading](docs/14-threading.md) · [Corelib & Framework IL](docs/12-corelib.md) · [Interop & I/O](docs/16-interop-io.md) · [Globalization](docs/19-globalization.md) |
| **Status & Quality** | [Status](docs/20-status.md) · [Roadmap](docs/06-roadmap.md) · [Compatibility & Parity](docs/18-compatibility.md) · [Testing & CI](docs/05-testing.md) · [Benchmarks](benchmarks/RESULTS.md) |
| **Decisions & Matrix** | [ADRs 0001–0026](docs/adr/) · [Framework IL notes](docs/il-first/) · [Vision](docs/00-vision.md) · [Prior Art](docs/01-prior-art.md) · [Corelib Ownership](docs/21-ownership.md) |

**Tree:** `src/Csharpc/` (Frontend, CodeGen, Wasm, Llvm, Driver, `corelib/`, `upstream-types/`), `src/Csharpc.Sdk/`, `src/runtime/` (`csrt`), `tests/` (`run.sh`, `conformance.sh`, `conformance2.sh`, `programs.sh`, `projects.sh`, `il.sh`, `hosting.sh`, `size.sh`), `benchmarks/`, `docs/`, `tools/`.

## Contributing & license

Bug reports work best with a minimal C# repro and what `dotnet run` prints. Verify compiler changes with `tests/run.sh --all-opts` and `tests/conformance.sh -j 4` before opening a PR; see [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) and [AGENTS.md](AGENTS.md).

Licensed under [MIT](LICENSE).
