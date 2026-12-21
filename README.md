<div align="center">

# csharpc

**Compile C# straight to native.**
Turn C# source, `.csproj` projects, and .NET IL assemblies into small, fast, hardened executables with Roslyn and LLVM 18 — standalone like `rustc`, or behind `PublishAot`.

[![CI](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml/badge.svg)](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml)
[![Docs](https://img.shields.io/badge/docs-jonathanperis.dev%2Fcsharpc-0f766e)](https://jonathanperis.dev/csharpc/)
![.NET 11 / C# 14](https://img.shields.io/badge/.NET%2011%20%E2%80%A2%20C%23%2014-512BD4)
![license MIT OR Apache-2.0](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)

**[Website & Docs](https://jonathanperis.dev/csharpc/) · [Quick Start](docs/getting-started.md) · [Capabilities](docs/capabilities.md) · [Benchmarks](docs/benchmarks.md) · [Codebase Map](https://jonathanperis.dev/csharpc/codebase/)**

</div>

```console
$ csharpc Hello.cs -O2 -o hello && ./hello
Hello from native C# (LLVM 18 + csrt)!
$ ls -lh hello
-rwxr-xr-x 1 dev dev 28K hello
```

Every test program must match `dotnet run` byte for byte on stdout and exit code. Priorities, in order: **security, speed, size**.

| Metric | csharpc | NativeAOT (.NET 11) | .NET 11 JIT |
|---|---|---|---|
| **Hello World binary** *(stripped ELF)* | **28 KiB** | 1,302 KiB *(47×)* | SDK + runtime |
| **Cold start** *(Hello World)* | **2.8 ms** | 10.5 ms *(3.8×)* | 145 ms *(52×)* |
| **Peak RSS memory** *(Hello World)* | **1.6 MiB** | 3.6 MiB *(2.3×)* | 23.2 MiB *(14.5×)* |
| **20 CI microbenchmarks** *(x86-64 CPU)* | **Beats JIT 20/20** · Beats/ties NativeAOT **16/20** | Beats csharpc 4/20 | Loses 20/20 vs csharpc |
| **TechEmpower ASP.NET Core** *(CLI, 456 metrics)* | **95.6 %** *(212 better, 224 ties, 20 worse)* | Baseline *(1.0×)* | — |
| **TechEmpower startup / binary / RAM** *(CLI)* | **631 ms** *(tie)* · **15.90 MiB · 1.1–5.9× less RAM** | 669 ms · 16.18 MiB | — |
| **TechEmpower via `PublishAot=true`** *(456 metrics)* | **92.5 %** *(188 better, 234 ties, 34 worse)* | Baseline *(1.0×)* | — |
| **TechEmpower binary / image / RAM** *(`PublishAot`)* | **16,968,232 B · 32.46 MiB · 1.2–5.7× less RAM** | 16,969,400 B · 32.47 MiB | — |
| **Microsoft compatibility corpus** | **247 / 249 (99.2 %)** · 0 wrong outputs | 249 / 249 | Oracle |
| **Upstream `.NET 11` parity suites** *(zero-ILCompiler SDK)* | **34/34** `dotnet/sdk` · **32/32** `nativeaot` · **59/59** `TrimmingTests` | Baseline | Oracle |
| **Default ELF hardening** *(`checksec`)* | **Full RELRO · NX · Canary · FORTIFY** | Full RELRO · NX · Canary · No FORTIFY | Full RELRO · NX · Canary · No FORTIFY |

Numbers from [docs/benchmarks.md](docs/benchmarks.md), [benchmarks/RESULTS.md](benchmarks/RESULTS.md), [docs/17-security.md](docs/17-security.md), and [docs/18-compatibility.md](docs/18-compatibility.md).

## See what it compiles to (`-O2`)

C# 14 pattern matching over sealed records lowers directly to inline method-table pointer comparisons with tail-call accumulation — zero runtime type-check helper calls (`239 KiB` stripped ELF):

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

Prebuilt releases bundle `csharpc`, runtime bitcode, `.NET 11` framework IL, and `libLLVM` 18 (no .NET SDK required; host `clang` needed to link):

```bash
# Linux (sudo apt install clang-18 lld-18) / macOS (brew install llvm@18)
curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash

# Container (includes clang + libLLVM) | or dotnet tool (needs host clang)
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app
dotnet tool install -g csharpc --prerelease

# Compile a file, a .csproj, Android NDK, or WebAssembly (WASI SDK 24 + wasmtime)
csharpc hello.cs -o hello
csharpc App.csproj -c Release -o app
csharpc --target aarch64-linux-android hello.cs -o hello-android
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
```

```powershell
# Windows PowerShell (needs LLVM-MinGW clang + lld on PATH)
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
```

**`Csharpc.Sdk` NuGet package** (`UseCsharpc=true`, `PublishCsharpc=true`, or `PublishAot=true` + `UseCsharpcPublishAot=true`) is a pure-IL cross-platform package: unlike the prebuilt release archives above, it does **not** bundle `libLLVM`. Install the **`.NET 11` GA SDK (`11.0.100+`)** plus host **`libLLVM` 18–20** and **`clang`** (`apt: libllvm18 clang-18 lld-18`, `brew: llvm@18`, Windows: LLVM-MinGW), or set `CSHARPC_LIBLLVM` / `CSHARPC_CC`.

Prebuilt release archives and `dotnet tool` installs bundle GDB/LLDB pretty-printers (`tools/gdb/csharpc.py`, `tools/lldb/csharpc.py`) for DWARF 4 debugging in `gdb`, `lldb`, Neovim, Zed, and VS Code ([docs/13-debugging.md](docs/13-debugging.md)), and builds are bit-for-bit reproducible with `CSHARPC_OPT_UNITS=1` and `SOURCE_DATE_EPOCH` ([docs/05-testing.md#reproducible-builds](docs/05-testing.md#reproducible-builds)).

See [docs/getting-started.md](docs/getting-started.md) for building from source, all CLI flags, optimization modes, and diagnostic environment variables, and [docs/08-drop-in.md](docs/08-drop-in.md) for `dotnet build -p:UseCsharpc=true`, `dotnet publish -p:PublishCsharpc=true`, and drop-in `PublishAot=true`.

## How it works

```mermaid
flowchart LR
    src["C# / .csproj / .dll"] --> fe["Roslyn + IL Front-End"]
    fe --> mid["LLVM IR Lowering"]
    il[".NET Framework IL + Corelib"] --> mid
    mid --> opt["LLVM 18 Whole-Program LTO"]
    rt["csrt (GC · threads · unwind)"] --> opt
    opt --> exe(["Native / WASI binary"])
```

- **Official C# semantics:** Roslyn handles parsing, binding, and diagnostics against `.NET 11`; precompiled `.dll` and NuGet inputs lower from IL ([ADR 0010](docs/adr/0010-il-frontend.md)).
- **Direct LLVM lowering:** Control-flow graphs and IL lower to LLVM IR with canonical shared generics for reference types ([ADR 0026](docs/adr/0026-shared-generics.md)), monomorphized structs, stack allocation, and LLVM coroutine `async`.
- **Real .NET libraries on a compact runtime:** BCL libraries (collections, LINQ, JSON, Regex, I/O, sockets, HTTP, TLS) compile directly from `.NET`'s own framework IL over C# contracts ([ADR 0023](docs/adr/0023-framework-il-first.md)) and a C runtime for GC, exceptions, threads, and OS boundaries ([docs/04-runtime.md](docs/04-runtime.md)).
- **Hardened whole-program link:** Everything internalizes except `main` or explicit native exports, links the runtime as LLVM bitcode, optimizes whole-program, and strips unused code ([docs/17-security.md](docs/17-security.md)).

## Platforms, Workflows & Boundaries

| Workflow | Entry point | Scope & verified parity |
|---|---|---|
| **Standalone CLI** | `csharpc app.cs -o app` · `App.csproj` · `app.dll` | Single-file, `.csproj`, and precompiled IL/NuGet compilation; **95.6 %** (212 better, 224 ties, 20 worse) on TechEmpower ASP.NET Core |
| **`Csharpc.Sdk` MSBuild** | `UseCsharpc=true` · `PublishCsharpc=true` · `PublishAot=true` + `UseCsharpcPublishAot=true` | Standard `.NET 11` SDK integration with NativeAOT MSBuild property names (`OptimizationPreference`, `IlcInstructionSet`, `NativeLib`, `StripSymbols`, trimming switches) |
| **Zero-ILCompiler `PublishAot` SDK** | `tools/dotnet-fork/build-sdk.sh` → `dotnet publish -p:PublishAot=true` | Standalone `.NET 11` SDK with `ILCompiler` removed (**58/58** checks); passes `dotnet/sdk` `PublishAot` (**34/34**), `dotnet/runtime` `src/tests/nativeaot/` (**32/32**), `TrimmingTests` (**59/59**), and **92.5 %** (188/234/34) on TechEmpower |

- **Supported targets:** Five CI runtime-tested targets (`x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`, `arm64-apple-macosx14.0`, `x86_64-w64-windows-gnu`, `wasm32-wasip1`) plus Android NDK cross-compilation (`aarch64-linux-android`, `x86_64-linux-android`).
- **FOSS debugging:** `-g` emits DWARF 4 for source and portable PDBs with bundled GDB/LLDB pretty-printers covering `string`, `T[]`, `Span<T>`, `List<T>`, `Nullable<T>`, `decimal`, enums, and named `ValueTuple`, ready for `gdb`, `lldb`, Neovim (`nvim-dap`), Zed, and VS Code CodeLLDB ([docs/13-debugging.md](docs/13-debugging.md)).
- **Reproducible builds:** Matching inputs, `--cpu`, `CSHARPC_OPT_UNITS=1`, and `SOURCE_DATE_EPOCH` produce bit-for-bit identical stripped binaries across working directories ([docs/05-testing.md#reproducible-builds](docs/05-testing.md#reproducible-builds)).
- **Correctness guarantee:** Programs match `.NET` byte-for-byte across `-O0` and `-O2` (1,097 differential samples, 453 conformance tests, 15 larger apps, [39 Framework IL libraries](docs/il-first/)); unsupported constructs stop cleanly at compile time (`CSLLVM0001`) instead of guessing.
- **Closed-world boundaries:** Matches NativeAOT — no runtime codegen or dynamic assembly loading, reflection scoped to `[DynamicallyAccessedMembers]` ([ADR 0018](docs/adr/0018-reflection-metadata.md)), and compile-time `dynamic` binding ([ADR 0019](docs/adr/0019-dynamic.md)). See [docs/capabilities.md](docs/capabilities.md) and [docs/benchmarks.md](docs/benchmarks.md).

## Documentation & contributing

Browse **[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)** or open [docs/README.md](docs/README.md):

| Section | Docs |
|---|---|
| **Using csharpc** | [Quick Start & CLI](docs/getting-started.md) · [Drop-in .NET & PublishAot](docs/08-drop-in.md) · [Capabilities & Platforms](docs/capabilities.md) · [Security](docs/17-security.md) · [Debugging](docs/13-debugging.md) |
| **Compiler & Runtime** | [Architecture](docs/02-architecture.md) · [LLVM IR Lowering](docs/03-lowering.md) · [Runtime (`csrt`)](docs/04-runtime.md) · [Async](docs/10-async.md) · [Corelib & Framework IL](docs/12-corelib.md) · [Interop & I/O](docs/16-interop-io.md) · [Globalization](docs/19-globalization.md) |
| **Benchmarks & Verification** | [Benchmarks & Proof](docs/benchmarks.md) · [Compatibility](docs/18-compatibility.md) · [Testing & CI](docs/05-testing.md) · [Raw Results](benchmarks/RESULTS.md) |
| **Decisions & Matrix** | [Architecture Decisions (ADRs)](docs/adr/) · [Framework IL notes](docs/il-first/) · [Design Principles](docs/00-vision.md) · [Prior Art](docs/01-prior-art.md) |

Repro bug reports work best with a minimal C# program and what `dotnet run` prints. Verify compiler changes with `tests/run.sh --all-opts` and `tests/conformance.sh -j 4`; see [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) and [AGENTS.md](AGENTS.md).

Dual-licensed under either of [Apache License, Version 2.0](LICENSE-APACHE) or [MIT License](LICENSE-MIT), at your option (see [LICENSE](LICENSE)).

Unless you explicitly state otherwise, any contribution intentionally submitted for inclusion in this repository, as defined in the Apache-2.0 license, shall be dual licensed as above, without any additional terms or conditions.
