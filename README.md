<div align="center">

# csharpc

**A C# front-end for LLVM.**
csharpc compiles C# source code straight to LLVM IR and then to small, fast native executables —
what `clang` is to C, `rustc` to Rust and `gollvm` to Go.

[![CI](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml/badge.svg)](https://github.com/jonathanperis/csharpc/actions/workflows/ci.yml)
[![Website & Docs](https://img.shields.io/badge/docs-jonathanperis.dev%2Fcsharpc-0f766e)](https://jonathanperis.dev/csharpc/)
![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)
![LLVM 18](https://img.shields.io/badge/LLVM-18-262D3A)
![C# 14](https://img.shields.io/badge/C%23-14-239120)
![license MIT](https://img.shields.io/badge/license-MIT-blue)

**[Website & Documentation](https://jonathanperis.dev/csharpc/)** · **[Codebase Map](https://jonathanperis.dev/csharpc/codebase/)** · **[Roadmap](docs/06-roadmap.md)** · **[Status](docs/20-status.md)**

</div>

```mermaid
flowchart LR
    src["C# source<br/>.cs / .csproj"] --> roslyn["Roslyn<br/>parse · bind · diagnose"]
    roslyn --> cfg["ControlFlowGraph<br/>csharpc's MIR"]
    cfg --> lower["csharpc lowering<br/>generics · closures · async · EH"]
    corelib["Framework IL + C# corelib<br/>BCL · runtime contracts"] --> lower
    lower --> ir["LLVM IR"]
    ir --> opt["LLVM optimizer<br/>whole-program LTO"]
    rt["csrt runtime<br/>GC · threads · unwinding"] --> opt
    opt --> link["codegen + clang link"] --> exe(["native executable"])
```

csharpc is written in C# (.NET 11). It uses **Roslyn** as its parser and type checker — so every
diagnostic, overload resolution and language rule is exactly the official compiler's — and the
**LLVM C API** as its backend. Everything in between is csharpc: lowering Roslyn's control-flow graph
to LLVM IR, the object model, a garbage-collected runtime, a C# corelib, and the driver. No IL, no JIT
and no CoreCLR at run time: the output is an ordinary native executable.

Use it **standalone**, the way rustc is used (`csharpc app.cs -o app`, or on a `.csproj`), or as **.NET's
AOT layer** in NativeAOT's place, behind `dotnet publish -p:PublishAot=true` (the end state,
[ADR 0016](docs/adr/0016-nativeaot-parity-and-end-state.md)). Priorities, in order: **security, speed,
size** — each measured in CI against NativeAOT.

```console
$ csharpc hello.cs -o hello && ./hello
Hello from C# compiled by LLVM!
$ ls -lh hello
-rwxr-xr-x 1 dev dev 28K hello
```

## Highlights

- **Real C#, verified against real .NET.** Every test program runs under `dotnet run` (the oracle)
  and under csharpc, and the outputs must be byte-identical. **100 %** of the
  [195-program conformance corpus](docs/09-conformance.md) passes, with zero silent miscompilations.
- **Fast.** On [20 CI-measured benchmark programs](benchmarks/RESULTS.md) (24 in `benchmarks/programs/`),
  measured by CI on clean x86-64 and arm64 runners, csharpc beats the .NET JIT on every one and beats or ties
  NativeAOT on 16 of 20 on x86-64 (CPU time), with binaries **8–120× smaller** (11–161 KiB vs 1.3–1.6 MiB on
  x86-64; hello world is 28 KiB with default hardening, CI budget 32 KiB), faster start-up and a fraction of the
  memory ([size, start-up and memory](benchmarks/RESULTS.md#size-start-up-memory-and-compile-time)). On the
  full ASP.NET Core **TechEmpower Platform** benchmark suite (M7, 2026-12-14 `main`), csharpc achieves
  **203 better, 237 ties, and 16 worse** of 456 metrics vs NativeAOT (96.5 % beating or tying), with faster
  start-up (`343 vs 551 ms`), smaller executable (`15.94 vs 16.18 MiB`), and 1.6×–11× lower peak RSS across
  every load level (`76 s` build time).
- **Secure by default.** Hardened executables by default (full RELRO + BIND_NOW, non-executable stack,
  separate code segment, stack-clash probes; the C runtime with stack protector and `_FORTIFY_SOURCE=3`),
  checked by `tools/checksec.sh` on every Linux CI run; `--hardening=max` adds CET/BTI/PAC control-flow
  protection. Bounds, cast and array-covariance checks behave as .NET's ([docs/17-security.md](docs/17-security.md)).
- **Drop-in.** Compile a `.csproj` directly, or keep using `dotnet build` / `dotnet publish` with
  `-p:UseCsharpc=true` / `-p:PublishCsharpc=true` ([docs/08-drop-in.md](docs/08-drop-in.md)). The
  target is **100 % parity with .NET NativeAOT**: of the programs of the [compatibility corpus](docs/18-compatibility.md) that
  NativeAOT runs like the JIT, csharpc matches 247 of 249 (99.2 %) in the latest scheduled run (with the last 2 in-scope failures fixed on `main`), with no wrong outputs. The end state is csharpc as the AOT backend of
  `dotnet publish -p:PublishAot=true` itself, with NativeAOT's parameters
  ([ADR 0016](docs/adr/0016-nativeaot-parity-and-end-state.md)), and the finish line is that dotnet build
  beating NativeAOT on the ASP.NET Core TechEmpower benchmarks ([roadmap](docs/06-roadmap.md): M7 with the `csharpc` CLI,
  M9 through the fork of M8).
- **Debuggable.** `-g` emits DWARF: breakpoints on C# lines, C# names in backtraces, locals in gdb/lldb.
- **Whole-program optimization.** Closed-world compilation: internal linkage everywhere, class-hierarchy
  devirtualization, canonical shared generics for reference types ([ADR 0026](docs/adr/0026-shared-generics.md)) with monomorphized value types, stack allocation for non-escaping objects, and the runtime itself LTO-linked into your program.

## Language and library support

| | |
|---|---|
| **Types** | classes, structs, records (class & struct), enums, interfaces (default & static abstract members), generics (canonical shared code for reference types, monomorphized for value types, constraints, variance, generic math), tuples, `Nullable<T>`, anonymous types, delegates & events, arrays (incl. multi-dimensional), `Span<T>`/`Memory<T>`, pointers & `unsafe`, `decimal`, `BigInteger` |
| **Code** | lambdas & closures, local functions, all statements, `switch` expressions, every pattern kind (type, property, positional, list, relational, logical), `try`/`catch`/`finally`/filters, `checked`, `using`, `lock`, iterators, `async`/`await`, `await foreach`, LINQ (method and query syntax), C# 14 extension members, primary constructors, `required`/`init`/`field` |
| **Runtime** | conservative garbage collector (thread-safe, stop-the-world by default; opt-in `--gc-concurrent` and `--gc-nursery`), real threads (`Thread`, `Monitor`, `Interlocked`, `Parallel`), Itanium-ABI exceptions with .NET's exact messages, async scheduler on LLVM coroutines |
| **Library** | `Console`, `Math`, strings & `StringBuilder`, number formatting/parsing (all standard and custom format strings), cultures (ICU), `DateTime`/`TimeSpan`/`Stopwatch`/`TimeZoneInfo`, `System.Collections.Generic`, concurrent collections and `System.Linq`, tasks, cancellation, `System.Text.RegularExpressions`, `System.Text.Json`, `System.IO`, pipes, processes, sockets, `HttpClient`, TLS (`SslStream`, X.509, `https://`), finalizers, `dynamic`, expression trees, member reflection over compile-time metadata (compiled primarily from .NET's own framework IL over csharpc's C# corelib contracts, [ADR 0023](docs/adr/0023-framework-il-first.md)) |

Not supported, by design (the same limits NativeAOT has): run-time code generation and loading code
outside the closed world. Reflection works on the members `[DynamicallyAccessedMembers]` keeps, as in
NativeAOT ([ADR 0018](docs/adr/0018-reflection-metadata.md)). `dynamic` is bound at compile time
([ADR 0019](docs/adr/0019-dynamic.md)) and expression trees are interpreted, as under NativeAOT. TLS and
X.509 compile .NET's `System.Net.Security` and `System.Security.Cryptography` from framework IL on all
native targets (over OpenSSL 3 on Linux, Security.framework on macOS, and SChannel/CNG on Windows). Not
supported yet: parts of the BCL not yet covered by the framework IL + corelib surface (the open lists
are in the [roadmap](docs/06-roadmap.md)).
Libraries that ship only IL
(`-r X.dll`, `<Reference>`, NuGet packages) are compiled from their IL by the IL front-end
([ADR 0010](docs/adr/0010-il-frontend.md)), as far as the BCL surface they use is implemented; so is a
whole program given as its assembly (`csharpc app.dll`, what the dotnet pipeline hands csharpc). The full matrix is in [docs/06-roadmap.md](docs/06-roadmap.md).

## Install

Prebuilt NativeAOT bundles (no .NET SDK required) ship on
[GitHub Releases](https://github.com/jonathanperis/csharpc/releases). Each archive includes the
`csharpc` binary, `corelib/`, `runtime/`, `CsharpcUpstream.dll` (and `upstream32/CsharpcUpstream.dll`
for 32-bit targets), a bundled `libLLVM` 18 under `lib/` (Apache-2.0 with LLVM
exceptions), `ref/net11.0/` (the Microsoft.NETCore.App reference assemblies used to bind), and
`shared/Microsoft.NETCore.App/` (the framework IL assemblies lowered on demand). You
still need **clang** on the host (and **lld** when available) to compile the C runtime and link
programs; on Windows that means
[LLVM-MinGW](https://github.com/mstorsjo/llvm-mingw). WebAssembly (`--target wasm32-wasip1`) still
needs the WASI SDK 24 and wasmtime separately.

```bash
# Linux / macOS: pick the right archive, verify, extract
curl -fsSL -o install.sh https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh
bash install.sh                  # newest v* release, including prereleases
# or manually:
# curl -fsSL -O https://github.com/jonathanperis/csharpc/releases/download/v0.1.0-alpha/csharpc-0.1.0-alpha-linux-x64.tar.gz
# curl -fsSL -O https://github.com/jonathanperis/csharpc/releases/download/v0.1.0-alpha/SHA256SUMS
# sha256sum -c --ignore-missing SHA256SUMS
# tar xzf csharpc-0.1.0-alpha-linux-x64.tar.gz && export PATH="$PWD/csharpc-0.1.0-alpha-linux-x64:$PATH"

# clang (Ubuntu 24.04); lld optional but used when present
sudo apt install clang-18 lld-18
# macOS: brew install llvm@18 && export PATH="$(brew --prefix llvm@18)/bin:$PATH"
```

```powershell
# Windows (PowerShell): install.ps1 extracts to %LOCALAPPDATA%\csharpc and updates the user PATH
irm https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.ps1 | iex
# Then put LLVM-MinGW's bin\ on PATH (clang + lld). libLLVM-18.dll is already in the archive.
```

**dotnet tool** (RID-specific NativeAOT packages — same binaries as the release archives, including
bundled libLLVM; still needs host **clang**/lld). nuget.org has the tagged releases; GitHub
Packages also has every green `main` build:

```bash
# nuget.org (v* tags only)
dotnet tool install -g csharpc --prerelease

# or GitHub Packages
dotnet nuget add source https://nuget.pkg.github.com/jonathanperis/index.json \
  --name github-jonathanperis --username USERNAME --password GITHUB_TOKEN --store-password-in-clear-text
dotnet tool install -g csharpc --prerelease --add-source https://nuget.pkg.github.com/jonathanperis/index.json
```

Every green `main` CI publishes a rolling GitHub prerelease (`latest-main`), a container image and a
versioned tool package `0.1.0-alpha.<ci_run_number>` on GitHub Packages. A `v*` tag on a commit
whose main CI is green publishes a named release and that version to GitHub Packages and nuget.org,
whose packages can't be deleted (`.github/workflows/release.yml`).

**Versions.** csharpc is pre-release: `0.MINOR.PATCH-alpha`, starting at `0.1.0-alpha` (the version in
`src/Csharpc/Csharpc.csproj`). A tag publishes it (`v0.1.0-alpha`); the next tag bumps PATCH for fixes
and MINOR for a milestone or a breaking change in options or output. `main` builds are
`<that version>.<ci_run_number>` on GitHub Packages only.

**Container** (clang and libLLVM included; linux/amd64):

```bash
docker run --rm -v "$PWD":/work -w /work ghcr.io/jonathanperis/csharpc:latest-main app.cs -o app
# or a release tag / version: ghcr.io/jonathanperis/csharpc:v0.1.0-alpha
```

## Build from source

Requirements: Linux (x86-64 or ARM64), macOS on Apple silicon or Windows x64 (WebAssembly is a
cross target, see below), the .NET 11 SDK,
LLVM 18 (`libLLVM-18.so`, Homebrew's `llvm@18` on macOS, or [LLVM-MinGW](https://github.com/mstorsjo/llvm-mingw)
on Windows; 19/20 are also probed) and `clang` (linker driver and runtime compiler).

```bash
# .NET 11 GA (side by side in ~/.dotnet11)
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0.1xx --install-dir ~/.dotnet11
export PATH=$HOME/.dotnet11:$PATH

# LLVM 18 + clang (Ubuntu 24.04)
sudo apt install llvm-18 clang-18
# ...or on macOS (Apple silicon; Xcode Command Line Tools provide the SDK and the linker)
brew install llvm@18 && export PATH="$(brew --prefix llvm@18)/bin:$PATH"
# ...or on Windows (Git Bash): LLVM-MinGW 20240619 (LLVM 18, UCRT), unzipped, with its bin/ on PATH
export PATH="/c/llvm-mingw-20240619-ucrt-x86_64/bin:$PATH"

# Build csharpc
git clone https://github.com/jonathanperis/csharpc && cd csharpc
dotnet build src/Csharpc -c Release
alias csharpc="dotnet $PWD/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# Compile and run
cat > hello.cs <<'EOF'
var primes = Enumerable.Range(2, 50).Where(n => Enumerable.Range(2, (int)Math.Sqrt(n) - 1).All(d => n % d != 0));
Console.WriteLine($"Hello from C# compiled by LLVM! Primes: {string.Join(", ", primes)}");
EOF
csharpc hello.cs -o hello && ./hello
```

Release builds of csharpc are precompiled (ReadyToRun) and a compilation uses all cores (`-j N` or
`CSHARPC_THREADS` to limit it; the output is the same either way), see
[ADR 0014](docs/adr/0014-compile-time.md). For the fastest start-up, build csharpc itself as a native
executable: `tools/publish-native.sh`, then use `artifacts/csharpc-native/csharpc`. Platform release
archives are produced the same way by `tools/pack-release.sh` (used by the Release workflow).

If libLLVM isn't on the default library path set `CSHARPC_LIBLLVM=/path/to/libLLVM.so`; to use another
C compiler or linker driver pass `--cc` or set `CSHARPC_CC`.

### WebAssembly (WASI)

```bash
# the WASI SDK 24 (LLVM 18, like csharpc) and wasmtime
export WASI_SDK_PATH=/opt/wasi-sdk
csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm
```

The same programs run as WebAssembly modules, and the CI checks them against .NET under wasmtime.
WebAssembly has no threads (`Thread.Start` throws `PlatformNotSupportedException`, as in .NET's
single-threaded WebAssembly builds), no sockets and no dynamic libraries
([ADR 0011](docs/adr/0011-wasm32.md), [docs/04-runtime.md](docs/04-runtime.md#webassembly-wasm32-wasip1)).

### Building real projects

```bash
csharpc path/to/App.csproj                 # evaluates the project with MSBuild; ProjectReferences included
csharpc bin/Debug/net11.0/App.dll          # the program as csc built it: everything lowered from IL
dotnet build   -p:UseCsharpc=true          # with the Csharpc.Sdk package: native exe replaces the apphost
dotnet publish -p:PublishCsharpc=true      # one native executable, like PublishAot
dotnet pack src/Csharpc && dotnet tool install -g csharpc --add-source src/Csharpc/bin/Release   # as a dotnet tool
```

## Command line

```
csharpc [options] <file.cs>...
csharpc [options] <app.dll | app.exe>      # a program built by csc, compiled from its IL
csharpc [options] [<project.csproj> | <directory>]

  -o, --output <path>       Output file, or directory for <AssemblyName>
  -c, --configuration <c>   Debug (default) | Release, like dotnet: #if symbols and project properties
  -p:<Name>=<Value>         MSBuild global property used when evaluating a project
  --emit <kind>             exe (default) | obj | asm | llvm-ir | llvm-bc
  -O0 | -O1 | -O2 | -O3     Optimization level (default -O2)
  -Os | -Oz                 Optimize for size (-Oz: smallest)
  --strip | --no-strip      Strip symbols (default: strip unless -g)
  --static                  Fully static executable (static-pie, no shared libraries)
  -g, --debug / -g0         Emit DWARF debug info (C# source-level debugging) / disable (default)
  --target <triple>         Target triple (default: host)
  --cpu <name>              native, x86-64-v3, znver4, ... (default: best x86-64-vN of the host; host CPU on AArch64)
  --features <list>         Extra LLVM target features, e.g. +avx512f
  -D <symbol>               Define a preprocessor symbol
  -r, --reference <dll>     Reference an IL-only assembly; reachable code is compiled from IL
  --directpinvoke <name>    Resolve [DllImport] directly at link time (NativeAOT's DirectPInvoke)
  --directpinvokelist <file>  File with one --directpinvoke entry per line (DirectPInvokeList)
  --native-library <file>   Add a static archive, object or library to the link (NativeLibrary)
  --native-system-library <name>  Link a system library by name, -l<name> (NativeSystemLibrary)
  --linker-arg <arg>        Pass an extra argument to the linker driver (LinkerArg)
  --framework-native-path <dir>   Link .NET's native shims (libSystem.IO.Compression.Native.a, ...) from <dir>
  --nativelib               Build a native shared library or static archive (NativeAOT's NativeLib)
  --generateunmanagedentrypoints:<asm>[,HIDDEN]  Export [UnmanagedCallersOnly] methods of <asm> too
  --splitinit               Host provides main(); entry point is __managed__Main (CustomNativeMain)
  --exportsfile:<file>      Write exported symbols list / version script and link with it
  --export-unmanaged-entrypoints  List exports in the exports file (default for a shared library)
  --framework-il <names>    Force shared-framework assemblies from IL ('none' disables automatic choice)
  --il-first <names>        Drop corelib shadows of these shared-framework assemblies ($CSHARPC_IL_FIRST)
  --framework <name>        Also reference this shared framework, e.g. Microsoft.AspNetCore.App
  --corelib <il|source>     Lower corelib from cached IL (default) or compile its C# sources
  --no-implicit-usings      Don't add the SDK's implicit global usings
  --no-runtime-lto          Link the runtime as objects instead of LTO-ing its bitcode
  --no-stack-allocation     Heap-allocate every object (disable escape-analysis stack allocation)
  --gc-concurrent           Opt-in mostly-concurrent GC marking (ADR 0020)
  --gc-nursery              Opt-in card-marking non-moving generational nursery (ADR 0004)
  --shared-generics         Shared generic code for reference types (ADR 0026; default; --no-shared-generics disables)
  --stack-traces            Record stack traces unconditionally (default: automatic)
  --allow-unsupported       Porting aid: stub unsupported methods to throw NotSupportedException
  --hardening <level>       none | default (full RELRO, NX, stack probes, hardened runtime) | max (+ CET/BTI+PAC, SLH)
  --sanitize <list>         Build the runtime with sanitizers, e.g. address,undefined ($CSHARPC_SANITIZE)
  --cc <path>               C compiler used as linker driver (default: $CSHARPC_CC or clang)
  --dump-cfg / --dump-il    Print Roslyn CFGs or decoded IL blocks
  --il-survey[=<names>]     Lower every non-generic method of referenced (or named) IL assemblies
  --il-survey-shard <i>/<n> Survey only shard i of n by stable type-name hash
  --intrinsics              List the library members implemented by the runtime
  -j, --jobs <n>            Threads one compilation may use (default: $CSHARPC_THREADS or CPU count)
  -W                        Show Roslyn warnings
  -v, --verbose             Pipeline phases and timings
  --version / -h, --help    Print version or full option list
```

## Why LLVM?

LLVM separates a language from its machine code: a front-end only has to translate the language to
LLVM IR, and gets a world-class optimizer, every CPU target and the surrounding tooling (linkers,
debuggers, sanitizers) for free. That is how clang, rustc, Swift and Zig work — and the idea behind
csharpc: Roslyn already knows C# perfectly, LLVM already knows machines perfectly, and csharpc is the
bridge between them. For an introduction to why that design is so effective:

<a href="https://www.youtube.com/watch?v=3WojCM9r0Ls"><img src="https://i.ytimg.com/vi/3WojCM9r0Ls/hqdefault.jpg" alt="Why LLVM is a Game Changer for Compilers (The Coding Gopher)" width="360"></a>

*[Why LLVM is a Game Changer for Compilers](https://www.youtube.com/watch?v=3WojCM9r0Ls) — The Coding Gopher*

## How it works

```mermaid
flowchart TB
    subgraph frontend["Front-end — the official C# compiler"]
        direction LR
        parse["Roslyn parser"] --> bind["binding · overload resolution<br/>against real .NET reference assemblies"] --> diag["diagnostics"]
    end
    subgraph middle["csharpc"]
        direction LR
        cfg["ControlFlowGraph / IL<br/>per method"] --> mono["shared ref generics ·<br/>value monomorphization · closures"] --> lowerops["lower operations to LLVM IR<br/>objects · vtables · interfaces<br/>exceptions · coroutines"]
    end
    subgraph library["Library compiled with your program"]
        direction LR
        corelib["Framework IL + corelib in C#<br/>CsharpcUpstream · src/Csharpc/corelib"]
        csrt["csrt in C<br/>src/runtime"]
    end
    subgraph backend["Back-end — LLVM"]
        direction LR
        opt["default#lt;O2#gt; pipeline<br/>inlining · devirtualization · vectorization"] --> code["native codegen<br/>x86-64 · arm64 · wasm32"] --> link["clang link<br/>ELF · Mach-O · PE · WASI"]
    end
    frontend --> middle --> backend
    corelib --> middle
    csrt -- "bitcode, LTO-linked" --> backend
```

1. **Front-end — Roslyn.** Parsing, binding, overload resolution and diagnostics come from the official
   C# compiler, bound against the real .NET reference assemblies, so language semantics are exactly
   the official compiler's.
2. **Middle — Roslyn's `ControlFlowGraph` and IL front-end.** Loops, `&&`/`||`, `?:`, `??`, `?.`, `switch` and
   patterns in C# sources arrive already lowered to basic blocks, much like rustc's MIR; referenced
   assemblies and framework libraries are lowered directly from IL ([ADR 0010](docs/adr/0010-il-frontend.md)).
   csharpc maps blocks to LLVM blocks and lowers each operation, with entry-block `alloca`s that `mem2reg`
   promotes (the clang strategy). Generic code over reference types is shared canonically ([ADR 0026](docs/adr/0026-shared-generics.md))
   while value-type instantiations are monomorphized; closures, iterators, `async` (LLVM coroutines),
   exceptions (`invoke`/`landingpad`), records and the rest are lowered by csharpc itself.
3. **Library — Framework IL + corelib + csrt.** Most of the .NET BCL (collections, LINQ, JSON, Regex,
   number/date formatting, globalization, IO, sockets, HTTP, TLS, crypto, processes, pipes) is compiled
   directly from .NET's own framework IL (`CsharpcUpstream.dll` and `shared/Microsoft.NETCore.App/`,
   [ADR 0023](docs/adr/0023-framework-il-first.md)). `src/Csharpc/corelib` provides the C# runtime contract
   layer and remaining CoreLib pieces; a small C runtime (`src/runtime`) provides the GC, stack unwinding,
   threads and the OS boundary.
4. **Back-end — LLVM.** The module, with the runtime's bitcode linked in, goes through LLVM's
   parallel optimization and codegen pipeline; `clang` links a hardened native executable (or WASI module).

### Framework IL and C# corelib: your code binds to .NET, runs on csharpc

```mermaid
flowchart LR
    code["your code<br/>new List#lt;int#gt;()<br/>xs.Where(...).ToList()"] -- "Roslyn binds to" --> ref["System.Collections.Generic.List#lt;T#gt;<br/>System.Linq.Enumerable<br/>(real .NET reference assemblies)"]
    ref -- "csharpc lowers" --> shadow["Framework IL + CsharpcUpstream.dll<br/>over src/Csharpc/corelib contracts"]
    shadow -- "shared ref generics, monomorphized value types,<br/>inlined & optimized with your code" --> ir["one LLVM module"]
```

Overload resolution, IDE experience and diagnostics stay exactly .NET's; only the implementation
behind the symbols is csharpc's — closed-world, specialized for your program, and dead-stripped.

Read [docs/02-architecture.md](docs/02-architecture.md), [docs/03-lowering.md](docs/03-lowering.md) and
[docs/12-corelib.md](docs/12-corelib.md) for the details, and [docs/01-prior-art.md](docs/01-prior-art.md)
for how this compares to Mono's LLVM backend, LLILC, NativeAOT(-LLVM), IL2CPP and bflat.

## Repository layout

```
src/
  Csharpc/                the compiler: Frontend (Roslyn), CodeGen (CFG/IL → LLVM IR), Wasm, Llvm (C API), Driver
  Csharpc/corelib/        C# runtime contracts, reflection metadata, OS interop shims, and remaining CoreLib pieces;
                          compiled to IL once and lowered alongside framework IL
  Csharpc/upstream-types/ type lists sliced from .NET's CoreLib into CsharpcUpstream.dll (ADR 0023)
  Csharpc.Sdk/            MSBuild integration (UseCsharpc / PublishCsharpc)
  runtime/                csrt — the C runtime: GC, exceptions, threads, async scheduler, events, IOCP, OS boundary
tests/
  samples/                differential tests (each .cs has .expected output recorded from real .NET)
  conformance/            the 195-program C# conformance corpus
  conformance2/           adversarial edge-case conformance corpus
  programs/               larger real-world differential programs
  projects/               multi-project solutions for the drop-in / MSBuild tests (incl. projects/il/ for IL-only libraries & NuGet packages)
  framework-native/       --framework-native-path shim-linking tests (Linux, macOS, WASI)
  run.sh, conformance.sh, conformance2.sh, programs.sh, projects.sh, il.sh, hosting.sh, framework-native.sh, debuginfo.sh, size.sh
benchmarks/         benchmark programs, harness (run.sh), RESULTS.md and the TechEmpower harness
docs/               architecture, lowering, runtime, roadmap, status, ADRs
tools/              gdb and lldb pretty-printers, compatibility and IL-survey harnesses, bootstrap scripts, fuzzers
```

## Testing

Real .NET is the oracle: every test program runs under `dotnet run` once to record its output, and
csharpc's binaries must reproduce it byte for byte, at every optimization level, on every commit.

```mermaid
flowchart LR
    prog["test program<br/>tests/**/*.cs"] --> net["dotnet run<br/>real .NET"] --> exp[".expected<br/>+ exit code"]
    prog --> cs["csharpc -O0 / -O2"] --> bin["native binary"] --> out["stdout<br/>+ exit code"]
    exp --> cmp{"byte-identical?"}
    out --> cmp
    cmp -- yes --> pass(["pass"])
    cmp -- no --> fix(["fix csharpc —<br/>never the expectation"])
```

```bash
tests/run.sh --all-opts     # differential suite at -O0 and -O2 (compares against recorded .NET output)
tests/run.sh --regen 42     # re-record expectations for samples matching "42" with real .NET
tests/conformance.sh -j 4   # conformance corpus 1 (195 programs), per-area coverage report
tests/conformance2.sh -j 4  # adversarial edge-case conformance corpus 2 (258 programs)
tests/programs.sh           # larger real-world programs (interpreter, JSON, ray tracer, ...)
tests/projects.sh           # csproj input, dotnet build/run/publish integration
tests/il.sh                 # IL-only libraries and NuGet packages
tests/hosting.sh            # NativeLib, CustomNativeMain, and unmanaged entry points
tests/framework-native.sh   # --framework-native-path native-shim linking (Linux, macOS, WASI)
tests/debuginfo.sh          # gdb-driven debug-info checks
tests/size.sh               # binary-size budgets
benchmarks/run.sh           # csharpc vs .NET JIT vs NativeAOT
```

See [docs/05-testing.md](docs/05-testing.md). CI shards that differential suite and keeps the five
`test (<platform>)` jobs — plus, for PRs touching `src/**`, the Bootstrap checks (`Roslyn hosted from IL`,
`csharpc compiles csharpc` at `-O0` and `-O2`) — as the merge bar; a docs-only change can skip the suite
when those checks are already green on an ancestor, and a targeted run (`CI-Only:` on a `ci/**` branch,
or Actions → CI (targeted)) does not count as the bar.

## Documentation

The documentation is also published as a site, with a map of the codebase by responsibility:
**[jonathanperis.dev/csharpc](https://jonathanperis.dev/csharpc/)**.

| | |
|---|---|
| [00 Vision](docs/00-vision.md) · [01 Prior art](docs/01-prior-art.md) · [02 Architecture](docs/02-architecture.md) · [03 Lowering](docs/03-lowering.md) | how csharpc is built and why |
| [04 Runtime](docs/04-runtime.md) · [10 Async](docs/10-async.md) · [11 BCL value types](docs/11-bcl-value-types.md) · [12 Corelib](docs/12-corelib.md) · [14 Threading](docs/14-threading.md) | the runtime and library |
| [05 Testing](docs/05-testing.md) · [09 Conformance](docs/09-conformance.md) · [13 Debugging](docs/13-debugging.md) · [08 Drop-in](docs/08-drop-in.md) | using and verifying it |
| [15 Conformance 2](docs/15-conformance2.md) · [16 Interop and I/O](docs/16-interop-io.md) · [17 Security](docs/17-security.md) · [18 Compatibility](docs/18-compatibility.md) · [19 Globalization](docs/19-globalization.md) | more of the surface, measured against real programs |
| [06 Roadmap](docs/06-roadmap.md) · [20 Status](docs/20-status.md) · [21 Ownership](docs/21-ownership.md) · [07 Spike log](docs/07-spike-log.md) · [ADRs](docs/adr/) · [IL-first notes](docs/il-first/) · [Contributing](docs/CONTRIBUTING.md) | where it is, where it's going and how it got here |

## Project status

csharpc is **pre-1.0** and under active development. What that means in practice:

| | |
|---|---|
| **Guarantee** | A compiled program behaves exactly like it does on .NET — same output, same exceptions and messages, same exit code. Anything csharpc can't compile faithfully is rejected at compile time with a `CSLLVM0001: not supported by csharpc yet` diagnostic (in libraries compiled from IL, a method the program cannot reach compiles to a stub that stops the program with that diagnostic, warning `CSLLVM0007`); a silent behavioral difference is treated as the highest-priority bug. |
| **Verified surface** | The language and library features in the table above, checked on every commit by CI: the differential samples at `-O0` and `-O2`, the conformance corpus, and a set of larger real-world programs. |
| **Platforms** | Linux x86-64, Linux ARM64, macOS ARM64 (Apple silicon) and Windows x64 (MinGW-w64 toolchain, `x86_64-w64-windows-gnu`), each tested in CI against real .NET on that machine; WebAssembly (WASI) is a cross target checked under wasmtime. |
| **Not supported** | run-time code generation and loading code outside the closed world (NativeAOT's limits); reflection outside what the compile-time metadata reaches; the `TypedReference`, `arglist`, `jmp` and `ckfinite` IL opcodes; parts of the BCL not yet covered (open lists: [roadmap](docs/06-roadmap.md)). All of it is a compile-time diagnostic or a documented exception, not a silent difference. |
| **Stability** | Whole-program compilation with no stable ABI between csharpc versions: rebuild everything when you upgrade. Command-line options may still change. |

Found a gap? Open an issue with a **minimal program** and what `dotnet run` prints — the differential
test format turns every report directly into a regression test. Contributions are welcome; see
[docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) (and [AGENTS.md](AGENTS.md) for automated coding agents).

## License

[MIT](LICENSE)
