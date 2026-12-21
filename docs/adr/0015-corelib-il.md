# ADR 0015 — Precompiled corelib as IL

- **State:** Active (`src/Csharpc/Frontend/CoreLibAssembly.cs`, default `--corelib il`, fallback `--corelib source`)
- **Summary:** `src/Csharpc/corelib` compiles once per target and tested-define set into a cached `CsharpcCoreLib.dll` plus `.shadows` index and lowers lazily through the IL front-end instead of re-parsing 212 C# files on every compile.
- **Related:** [ADR 0010](0010-il-frontend.md), [ADR 0014](0014-compile-time.md), [ADR 0023](0023-framework-il-first.md), [12-corelib.md](../12-corelib.md)

## Rationale

Re-parsing `src/Csharpc/corelib` (`212` `.cs` files, `~61.4k` lines, `3.6 MB`) and binding reached corelib bodies as C# source on every invocation adds significant front-end latency and memory overhead compared to lazy IL lowering.

## Current Design

```text
corelib/**/*.cs -> stamp check (size + UTC mtime)
  |
  +--> cache miss: compile corelib-<key>.dll + .shadows index (atomic rename)
  |
  v  cache hit: reference as IL (IlAssembly.IsCoreLib = true)
[ Lower only reachable corelib methods via IL front-end ]
```

- **Keying and fast stamp (`src/Csharpc/Frontend/CoreLibAssembly.cs`, `Format = 2`):** The content key hashes `Format`, Roslyn's informational version, reference displays, `IlFirst.Key` (when active), source contents, and only `#if`/`#elif` symbols that corelib actually tests (excluding `DEBUG` so `[Conditional("DEBUG")]` asserts do not activate). Warm builds verify `corelib-stamp-<hash>.txt` over file sizes and UTC modification times before reading any source file.
- **Atomic compilation and eviction:** Misses compile deterministically with `LanguageVersion.Preview`, `allowUnsafe`, Release optimization, and nullable disabled. The compiler writes `corelib-<key>.shadows` (`[Shadows]`, `[ShadowMembers]`, and `[RuntimeExport]` entries) before atomically moving `corelib-<key>.dll` into place. Files in active use are touched at most daily; `RemoveStale` deletes `corelib-*` entries untouched for 30 days.
- **Corelib lowering policies:** Corelib lowering failures are fatal errors, corelib types remain outside class-hierarchy analysis, and `CoreIntrinsics` `InternalCall` methods emit directly. `--corelib source` and `CSHARPC_CHECK_CORELIB=1` remain available for direct source binding and full warning checks.

## Trade-offs

| Option | Decision | Reason |
|---|---|---|
| On-demand cached `CsharpcCoreLib.dll` | Chosen | Avoids re-parsing 212 files per compile and indexes shadows without scanning syntax trees |
| Prebuilding all variants during compiler MSBuild | Rejected | Combinatorial target, globalization, and define matrix slows every compiler rebuild |
| Caching lowered LLVM IR or objects | Rejected | Closed-world layouts, vtable pruning, and devirtualization vary per program |
| Source corelib for generic methods only | Rejected | Unnecessary when all suites pass directly under `--corelib il` |
