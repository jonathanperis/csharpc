# ADR 0009 — Hardening Enabled by Default

- **State:** Active (`src/Csharpc/Driver/Hardening.cs`, `src/Csharpc/Driver/Toolchain.cs`)
- **Summary:** csharpc compiles hardened executables by default (`--hardening default`), reserving high-overhead control-flow protection, SLH, register zeroing, and managed stack canaries for `--hardening max`.
- **Related:** [17-security.md](../17-security.md), [`src/Csharpc/Driver/Hardening.cs`](../../src/Csharpc/Driver/Hardening.cs)

## Rationale

Security is csharpc's top priority, ahead of speed and size. Because csharpc owns both codegen and linking, it enables exploit mitigations beyond standard apphost defaults (such as `_FORTIFY_SOURCE=3`, stack-clash probing, and zero-initialized runtime locals) while keeping high-cost mitigations opt-in.

## Current Design

| Level | `csrt` C Flags (`Hardening.RuntimeCFlags`) | Managed IR (`ApplyModuleFlags` / `ApplyFunctionAttributes`) | Link Flags (`Hardening.LinkFlags` / `WindowsLinkFlags`) |
|---|---|---|---|
| **`default` / `on`** (default) | `-fstack-protector-strong`, `-D_FORTIFY_SOURCE=3`, `-ftrivial-auto-var-init=zero`, `-fstack-clash-protection` (Linux/Android only); Linux AArch64 `lld` adds `-DCSRT_PAGE_ALIGNED_SEGMENTS`; wasm32 uses `-ftrivial-auto-var-init=zero` only | `PIC Level = 2` (non-wasm); `probe-stack=inline-asm` (non-Windows, non-wasm) | Linux/Android: `-pie` (dynamic), `-Wl,-z,relro`, `-Wl,-z,now`, `-Wl,-z,noexecstack`, `-Wl,-z,separate-code` (4 KiB `--symbol-ordering-file` on Linux AArch64 `lld`). Windows MinGW: `--dynamicbase`, `--high-entropy-va`, `--nxcompat`, `-lssp`. macOS: platform defaults |
| **`max`** | `default` + `-mspeculative-load-hardening`, `-fzero-call-used-regs=used-gpr`, plus `-fcf-protection=full` (x86-64) or `-mbranch-protection=standard` (AArch64) | `default` + `sspstrong`, `speculative_load_hardening`, `zero-call-used-regs=used-gpr`; x86-64: `cf-protection-branch`/`return`; AArch64: `branch-target-enforcement`, `guarded-control-stack`, `sign-return-address` (+ per-function attributes) | Linux/Android: `default` with `-Wl,-z,separate-code` (64 KiB granularity on AArch64). Windows MinGW: `default` + `-Wl,--Xlink=-cetcompat`. macOS: platform defaults |
| **`none` / `off`** | None | `PIC Level = 2` (non-wasm) only | None (platform defaults) |

- **Target constraints:** macOS omits `-fstack-clash-protection` (relies on guard pages); Windows omits `-fstack-clash-protection` and `probe-stack` (relies on `__chkstk`). `PIC Level = 2` is emitted on non-wasm managed modules so `LLVMLinkModules2` preserves PIC under `Min` flag merging.
- **4 KiB code separation on Linux AArch64:** With `lld` at `default`, `csrt_code_start` and `csrt_data_start` marker sections separate code and data at `4 KiB` instead of `64 KiB` padding; `max` retains full `64 KiB` `-z separate-code`.

## Trade-offs

- **Strong default baseline:** Hardens `csrt` with stack canaries, `_FORTIFY_SOURCE=3`, stack-clash protection, and zeroed locals without taxing safe managed code with per-function canaries.
- **Opt-in `max` mitigations:** CET/BTI+PAC, Spectre v1 SLH, register zeroing, and managed `sspstrong` remain in `max` because CET carries call-heavy overhead without user-space IBT enforcement on Linux, while SLH and register zeroing carry substantial runtime cost.
