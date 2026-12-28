<div align="center">

# csharpc

**Compile C# straight to native.**
Turn C# source files, `.csproj` projects, and .NET IL assemblies into small, fast, hardened executables with Roslyn and LLVM 20 — standalone like `rustc`, or behind `PublishAot`.

[![CI](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml/badge.svg)](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml)
[![Docs](https://img.shields.io/badge/docs-jonathanperis.dev%2Fcsharpc-0f766e)](https://jonathanperis.dev/csharpc/)
![.NET 11 / C# 14 (C# 15 preview)](https://img.shields.io/badge/.NET%2011%20%E2%80%A2%20C%23%2014%20(15%20preview)-512BD4)
![license MIT OR Apache-2.0](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)

**[Website & Docs](https://jonathanperis.dev/csharpc/) · [Quick Start](docs/getting-started.md) · [CLI Reference](docs/cli-reference.md) · [Capabilities](docs/capabilities.md) · [Benchmarks](docs/benchmarks.md) · [Codebase Map](https://jonathanperis.dev/csharpc/codebase/)**

</div>

```console
$ csharpc Hello.cs -O2 -o hello && ./hello
Hello from native C# (LLVM 20 + csrt)!
$ ls -lh hello
-rwxr-xr-x 1 dev dev 28K hello
```

Every test program must match `dotnet run` byte for byte on stdout and exit code. Priorities, in order: **security, speed, size**.

| Metric | csharpc | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---|---|---|
| **Hello World binary** *(stripped ELF)* | **28 KiB** | 1,302 KiB *(47×)* | SDK + runtime |
| **Cold start** *(Hello World)* | **2.8 ms** | 10.5 ms *(3.8×)* | 145 ms *(52×)* |
| **Peak RSS memory** *(Hello World)* | **1.6 MiB** | 3.6 MiB *(2.3×)* | 23.2 MiB *(14.5×)* |
| **24 CI microbenchmarks** *(x86-64 CPU, `51881642354`)* | **Beats JIT 24/24** · Beats/ties NativeAOT **24/24** *(23 faster, 1 tie, 0 losses)* | Loses 23/24 (1 tie) | Loses 24/24 vs csharpc |
| **TechEmpower ASP.NET Core** *(CLI, 456 metrics)* | **95.6 %** *(212 better, 224 ties, 20 worse)* | Baseline *(1.0×)* | — |
| **TechEmpower startup / binary / RAM** *(CLI)* | **631 ms** *(tie)* · **15.90 MiB · 1.1–5.9× less RAM** | 669 ms · 16.18 MiB | — |
| **TechEmpower via `PublishAot=true`** *(`51881647095`, 456 metrics)* | **97.6 %** *(219 better, 226 ties, 11 worse)* · **PGO: 97.4 %** *(174/270/12)* | Baseline *(1.0×)* | — |
| **TechEmpower startup / idle RSS / image** *(`PublishAot` / PGO)* | **457 ms** *(PGO: **428 ms**)* · **31.2 MiB** *(**30.8 MiB**)* · `32.52` *(**32.03 MiB**)* | 445 ms · 38.6 MiB · 32.45 MiB | — |
| **Microsoft compatibility corpus** | **247 / 249 (99.2 %)** · 0 wrong outputs | 249 / 249 | Oracle |
| **Upstream `.NET 11` parity suites** *(zero-ILCompiler SDK)* | **34/34** `dotnet/sdk` · **32/32** `nativeaot` · **59/59** `TrimmingTests` | Baseline | Oracle |
| **Default ELF hardening** *(`checksec`)* | **Full RELRO · NX · Canary · FORTIFY** | Full RELRO · NX · Canary · No FORTIFY | Full RELRO · NX · Canary · No FORTIFY |

Numbers from [docs/benchmarks.md](docs/benchmarks.md), [benchmarks/RESULTS.md](benchmarks/RESULTS.md), [docs/security.md](docs/security.md), and [docs/compatibility.md](docs/compatibility.md).

## See what it compiles to (`-O2`)

C# 14 (C# 15 preview supported via Roslyn `Preview`) pattern matching over sealed records lowers directly to inline method-table pointer comparisons with tail-call accumulation — zero runtime type-check helper calls (`239 KiB` stripped ELF):

```csharp
abstract record Expr;
sealed record Num(int Value) : Expr;
sealed record Add(Expr Left, Expr Right) : Expr;
sealed record Mul(Expr Left, Expr Right) : Expr;

static int Eval(Expr? expr) => expr switch
{
    Num n => n.Value,
    Add a => Eval(a.Left) + Eval(a.Right),
    Mul m => Eval(m.Left) * Eval(m.Right),
    _ => 0,
};
```

```asm
   17032:      leaq    0x21887(%rip), %r15     # 0x388c0 <__csp__CN3Num2MTE>
   17039:      leaq    0x218e0(%rip), %r12     # 0x38920 <__csp__CN3Add2MTE>
   17040:      movq    (%r14), %rcx
   17043:      cmpq    %r15, %rcx
   17046:      je      0x17069 <__csp__CN7Program4EvalEN4ExprE+0x49>
   17048:      cmpq    %r12, %rcx
   1704b:      jne     0x1706f <__csp__CN7Program4EvalEN4ExprE+0x4f>
   1704d:      movq    0x8(%r14), %rdi
   17051:      callq   0x17020 <__csp__CN7Program4EvalEN4ExprE>
   17056:      movq    0x10(%r14), %r14
   1705a:      addl    %eax, %ebx
   1705c:      testq   %r14, %r14
   1705f:      jne     0x17040 <__csp__CN7Program4EvalEN4ExprE+0x20>
```

<details><summary>Another real output: SearchValues&lt;char&gt; -> 128-bit SIMD x86-64 loop</summary>

`SearchValues<char>` compiles straight from .NET's framework IL into an unboxed `x86-64-v3` vector loop scanning 8 UTF-16 characters per iteration with zero heap allocations (`234 KiB` stripped ELF):

```csharp
var delimiters = SearchValues.Create(['|', ';', '=']);
int idx = line.IndexOfAny(delimiters);
```

```asm
   162e6:      vmovdqu (%r14,%r8,2), %xmm2
   162ec:      vpminuw %xmm4, %xmm2, %xmm1
   162f1:      vpcmpeqw %xmm1, %xmm2, %xmm1
   162f5:      vpsrlw  $0x4, %xmm2, %xmm3
   162fa:      vpand   %xmm5, %xmm3, %xmm3
   162fe:      vpshufb %xmm3, %xmm6, %xmm3
   16303:      vpand   %xmm5, %xmm2, %xmm2
   16307:      vpshufb %xmm2, %xmm0, %xmm2
   1630c:      vpand   %xmm3, %xmm2, %xmm2
   16310:      vpand   %xmm7, %xmm2, %xmm2
   16314:      vpand   %xmm1, %xmm2, %xmm2
```

</details>

Explore full LLVM IR, x86-64 disassembly, `checksec` outputs, and interactive benchmark charts at **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)**.

## Quick install

Prebuilt releases bundle `csharpc`, runtime bitcode, `.NET 11` framework IL, and `libLLVM` 20 — no .NET SDK is required to compile single `.cs` files, only a host `clang` toolchain to link:

```bash
# Linux (sudo apt install clang-20 lld-20) / macOS (brew install llvm@20)
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash

# Container (includes clang + libLLVM) or global dotnet tool (uses host clang)
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app
dotnet tool install -g csharpc --prerelease

# Compile a file, a .csproj, Android NDK, or WebAssembly (WASI SDK 27 + wasmtime v48+)
csharpc hello.cs -o hello
csharpc App.csproj -c Release -o app
csharpc --target aarch64-linux-android hello.cs -o hello-android
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
csharpc --target wasm32-wasip2 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
```

```powershell
# Windows PowerShell (needs LLVM-MinGW clang + lld on PATH)
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
```

If you use the **`Csharpc.Sdk` NuGet package** (`UseCsharpc=true`, `PublishCsharpc=true`, or `PublishAot=true` with `UseCsharpcPublishAot=true`), note that it is pure IL and does **not** bundle `libLLVM`. You need the **`.NET 11` GA SDK (`11.0.100+`)**, a host **`libLLVM` 18–20**, and **`clang`** (`apt: libllvm20 clang-20 lld-20`, `brew: llvm@20`, or LLVM-MinGW on Windows), or overrides via `CSHARPC_LIBLLVM` and `CSHARPC_CC`.

Start with the [Quick Start](docs/getting-started.md), browse every flag in the [CLI Reference](docs/cli-reference.md), target [WebAssembly (WASI & Browser)](docs/webassembly.md), or read [Drop-in .NET & PublishAot](docs/drop-in.md) for MSBuild setup.

## How it works

```mermaid
flowchart LR
    src["C# / .csproj / .dll"] --> fe["Roslyn + IL Front-End"]
    fe --> mid["LLVM IR Lowering"]
    il[".NET Framework IL + Corelib"] --> mid
    mid --> opt["LLVM 20 Whole-Program LTO"]
    rt["csrt (GC · threads · unwind)"] --> opt
    opt --> exe(["Native / WASI binary"])
```

- **Official C# semantics:** Roslyn handles parsing, binding, and diagnostics against `.NET 11`. Precompiled `.dll` and NuGet inputs lower directly from IL ([ADR 0010](docs/adr/0010-il-frontend.md)).
- **Direct LLVM lowering:** Control-flow graphs and IL lower to LLVM IR with canonical shared generics for reference types ([ADR 0026](docs/adr/0026-shared-generics.md)), monomorphized structs, escape-analysis stack allocation, and LLVM coroutine `async`.
- **Real .NET libraries on a compact runtime:** BCL libraries (collections, LINQ, JSON, Regex, I/O, sockets, HTTP, and TLS) compile directly from `.NET`'s own framework IL over C# contracts ([ADR 0023](docs/adr/0023-framework-il-first.md)) and a compact C runtime for GC, exceptions, threads, and OS boundaries ([docs/runtime.md](docs/runtime.md)).
- **Hardened whole-program link:** Everything internalizes except `main` or explicit native exports. The runtime links in as LLVM bitcode, optimizes whole-program, and strips unused code ([docs/security.md](docs/security.md)).

## Platforms, Workflows & Boundaries

| Workflow | Entry point | Scope & verified parity |
|---|---|---|
| **Standalone CLI** | `csharpc app.cs -o app`, `App.csproj`, or `app.dll` | Single-file, `.csproj` (built-in JSON, `LibraryImport`, and Regex generators), and precompiled IL/NuGet compilation. **95.6 %** (212 better, 224 ties, 20 worse) on TechEmpower ASP.NET Core. |
| **`Csharpc.Sdk` MSBuild** | `UseCsharpc=true`, `PublishCsharpc=true`, or `PublishAot=true` + `UseCsharpcPublishAot=true` | Standard `.NET 11` SDK integration using NativeAOT MSBuild property names (`OptimizationPreference`, `IlcInstructionSet`, `NativeLib`, `StripSymbols`, and trimming switches). |
| **Zero-ILCompiler `PublishAot` SDK** | `tools/dotnet-fork/build-sdk.sh` then `dotnet publish -p:PublishAot=true` | Standalone `.NET 11` SDK with `ILCompiler` removed (**58/58** checks). Passes `dotnet/sdk` `PublishAot` (**34/34**), `dotnet/runtime` `src/tests/nativeaot/` (**32/32**), `TrimmingTests` (**59/59**), and **97.6 %** (219 better, 226 ties, 11 worse) on TechEmpower. |

- **Third-party source generators:** Standalone NativeAOT `csharpc` runs built-in SDK generators and emits `CS8034` on third-party NuGet generators; use `Csharpc.Sdk` or compile `csc`'s output IL (`dotnet build && csharpc App.dll`).
- **Supported targets:** Nine target triples across five CI-tested platforms (`x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`, `arm64-apple-macosx14.0`, `x86_64-w64-windows-gnu`, `wasm32-wasip1`, native WASI Preview 2 components via `wasm32-wasip2`, and `browser-wasm` with `[JSImport]`/`[JSExport]`, plus `--nativelib` WASI reactors), plus Android (`x86_64-linux-android` KVM emulator in CI and `aarch64-linux-android` NDK cross-compilation, including `JavaMarshal`).
- **FOSS debugging:** `-g` emits DWARF 4 (for both source files and portable PDBs) with bundled pretty-printers for `gdb`, `lldb`, Neovim (`nvim-dap`), Zed, and VS Code CodeLLDB ([docs/debugging.md](docs/debugging.md)).
- **Reproducible builds:** Pinning inputs, `--cpu`, `CSHARPC_OPT_UNITS=1`, and `SOURCE_DATE_EPOCH` yields bit-identical stripped binaries across working directories ([docs/testing.md#reproducible-builds](docs/testing.md#reproducible-builds)).
- **Correctness guarantee:** Programs match `.NET` byte for byte at `-O0` and `-O2` (1,166 differential samples, 453 conformance tests, 15 larger apps, and [.NET Framework IL](docs/corelib.md)). Unsupported constructs fail explicitly at compile time (`CSLLVM0001`).
- **Closed-world boundaries:** Matches NativeAOT — no run-time code generation or dynamic assembly loading, `[DynamicallyAccessedMembers]`-scoped reflection ([ADR 0018](docs/adr/0018-reflection-metadata.md)), and compile-time `dynamic` ([ADR 0019](docs/adr/0019-dynamic.md)). See [docs/capabilities.md](docs/capabilities.md) and [docs/benchmarks.md](docs/benchmarks.md).

## Documentation & contributing

Browse **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)** or open [docs/README.md](docs/README.md):

| Section | Docs |
|---|---|
| **Guide** | [Quick Start](docs/getting-started.md) · [CLI Reference](docs/cli-reference.md) · [Drop-in .NET & PublishAot](docs/drop-in.md) · [WebAssembly (WASI & Browser)](docs/webassembly.md) · [Capabilities & Platforms](docs/capabilities.md) · [Debugging](docs/debugging.md) · [Security](docs/security.md) · [Benchmarks](docs/benchmarks.md) |
| **Compatibility & Testing** | [Compatibility](docs/compatibility.md) · [Testing & CI](docs/testing.md) · [Contributing](docs/CONTRIBUTING.md) · [Raw Results](benchmarks/RESULTS.md) |
| **Internals** | [Architecture](docs/architecture.md) · [Lowering](docs/lowering.md) · [Runtime (`csrt`)](docs/runtime.md) · [Async](docs/async.md) · [Threading](docs/threading.md) · [Corelib & Framework IL](docs/corelib.md) · [Interop & I/O](docs/interop-io.md) · [Globalization](docs/globalization.md) |
| **Architecture Decisions** | [ADRs (`docs/adr/`)](docs/adr/) |

The most helpful bug reports include a minimal C# program and what `dotnet run` prints. Before sending a compiler patch, run `tests/run.sh --all-opts` and `tests/conformance.sh -j 4`; see [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) and [AGENTS.md](AGENTS.md).

Dual-licensed under either of [Apache License, Version 2.0](LICENSE-APACHE) or [MIT License](LICENSE-MIT), at your option (see [LICENSE](LICENSE)).

Unless you explicitly state otherwise, any contribution intentionally submitted for inclusion in this repository, as defined in the Apache-2.0 license, shall be dual licensed as above, without any additional terms or conditions.
