# ADR 0015 — Precompiled corelib as IL

- **Status:** Accepted and implemented (`src/Csharpc/Frontend/CoreLibAssembly.cs`; default `--corelib il`, `--corelib source` fallback).
- **TL;DR:** `src/Csharpc/corelib` compiles once per target and tested-define set into `~/.cache/csharpc/corelib-<key>.dll` and lowers lazily through the IL front-end instead of re-parsing 200+ C# files on every compile.
- **Related:** [ADR 0010](0010-il-frontend.md), [ADR 0014](0014-compile-time.md), [12-corelib.md](../12-corelib.md).

## Why

Even after [ADR 0014](0014-compile-time.md), parsing `src/Csharpc/corelib` (`~4.3 MB` of C#, now 215 files of contracts, interop shims, and remaining shadows) and binding reached corelib bodies with Roslyn cost `~0.5–1.5 s` on hello world and doubled per-method lowering time compared to precompiled IL.

## Decision

```text
corelib/*.cs (validated via mtime stamp in ~45 ms)
  |
  +--> cache miss (~6 s once): compile CsharpcCoreLib.dll + .shadows index
  |
  v  cache hit: reference like IL (IlAssembly.IsCoreLib = true)
[ Lower only reachable corelib methods via IL front-end ]
```

- **On-demand build & cache (`CoreLibAssembly.Ensure`):** Compiles corelib once (`~6 s`, `1.3 MB` IL, `LanguageVersion.Preview`, unsafe, nullable off) into `~/.cache/csharpc/corelib-<key>.dll` via atomic temp-file rename (30-day LRU eviction). Keys hash source contents, Roslyn/ref versions, and only `#if` symbols corelib actually *tests* (`CSHARPC_TARGET_*`, globalization mode, tested user defines — ignoring `DEBUG`/`NET11_0`). Warm builds verify file stats via `corelib-stamp-<hash>.txt` in `~45 ms`.
- **Shadow metadata index (`corelib-<key>.shadows`):** Stores `[Shadows]`, `[ShadowMembers]`, and `[RuntimeExport]` entries next to the DLL so builds avoid scanning corelib syntax trees or reading every attribute.
- **Corelib policies (`IlAssembly.IsCoreLib`):** Unlike package IL, corelib lowering failures are fatal errors, corelib types stay outside class-hierarchy analysis, `CoreIntrinsics` `InternalCall` methods emit directly, and compiler hooks (`ProgramHooks` for resources/JSON) bridge via public corelib entry points (`CSHARPC_CHECK_CORELIB=1` keeps full source warning checks in `tests/programs.sh`).

| Source-Path Behaviour | IL Corelib Equivalent |
|---|---|
| `CoreIntrinsics` constant args / ordinal compare | IL `ldc`/`ldstr` operands carry `ConstantValue` directly |
| Value-type `t == null` & `newarr` initializer checks | Box-before-null-test elided; constant array stores skip bounds checks |
| `fixed` over span (`element 0`) | Lowers `GetPinnableReference()` (null for empty spans, matching `.NET`) |
| `static` field initializers & DWARF `<corelib>` paths | Lazy `.cctor` / beforefieldinit; corelib frames omit fake source paths |

## Trade-offs & alternatives

| Option | Outcome | Reason |
|---|---|---|
| **Cached `CsharpcCoreLib.dll` on first use** | **Chosen** | Cuts `-O0` hello `1.47 -> 0.92 s` (`-O2` `1.62 -> 1.08 s`), `-30 to -40 MB` RSS, sizes within `80 B` |
| Prebuilding all variants during `csharpc` MSBuild | Rejected | Combinatorial `(target x globalization x user defines)` matrix slows every compiler rebuild |
| Caching lowered LLVM IR/objects | Rejected | Closed-world layouts, vtable pruning, and devirtualization vary per program |
| Source corelib for generic methods only | Rejected | Unnecessary; all differential and conformance suites pass under `--corelib il` |

<details>
<summary>Implementation details & measurements (2026-10-24)</summary>

| Program (`-j 2`, `--corelib source` vs `--corelib il`) | `-O0` Before -> After | `-O2` Before -> After |
|---|---|---|
| `hello world` | `1.47 s` -> **`0.92 s`** (`165 MB`) | `1.62 s` -> **`1.08 s`** (`176 MB`) |
| `double + DateTime` | `2.85 s` -> **`1.76 s`** (`196 MB`) | `5.93 s` -> **`5.03 s`** (`223 MB`) |
| `IlMetadataApp` | `4.58 s` -> **`3.74 s`** (`261 MB`) | `13.37 s` -> **`12.31 s`** (`305 MB`) |

- **Survey result (`CSHARPC_CORELIB_SURVEY=1 --il-survey`):** Verified all corelib IL patterns (`calli`, `ldftn`, `GetPinnableReference`, `new Range`, wasm32 `nint` widths); remaining 5 uncompiled methods match unimplemented BCL surface (`Type.Module`, `Rune`, `StreamingContext`).

</details>
