# ADR 0009 — Hardening Enabled by Default

- **State:** Active (`src/Csharpc/Driver/Hardening.cs`, `src/Csharpc/Driver/Toolchain.cs`)
- **Summary:** csharpc compiles hardened executables by default (`--hardening default`), reserving high-overhead control-flow protection, SLH, register zeroing, and managed stack canaries for `--hardening max`.
- **Related:** [security.md](../security.md), [`src/Csharpc/Driver/Hardening.cs`](../../src/Csharpc/Driver/Hardening.cs)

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

## IBT-Only Default Evaluation (2026-12-28)

Measured x86-64 Linux `-O2` binaries produced by `csharpc` (LLVM 20 + runtime LTO) across three modes: current `--hardening default`, a temporary IBT-only variant (`-fcf-protection=branch` on `csrt` and `cf-protection-branch = 1` on the managed module, verified via `readelf -nW` as `Properties: x86 feature: IBT` without `SHSTK`), and `--hardening max` (`IBT, SHSTK` + SLH + register zeroing + managed `sspstrong`). All variants produced byte-identical stdout.

| Program | `default` (B) | `IBT-only` (B) | `max` (B) | `default` median (ms) | `IBT-only` median (ms) | `max` median (ms) |
|---|---:|---:|---:|---:|---:|---:|
| `hello` | 32,656 | 32,816 (`+160`, `+0.49%`) | 49,200 (`+16,544`, `+50.66%`) | — | — | — |
| `fib` | 244,928 | 249,184 (`+4,256`, `+1.74%`) | 380,288 (`+135,360`, `+55.27%`) | 31.40 | 34.77 (`+10.73%`) | 85.81 (`+173.26%`) |
| `quicksort` | 249,088 | 249,248 (`+160`, `+0.06%`) | 384,448 (`+135,360`, `+54.34%`) | 368.00 | 378.92 (`+2.97%`) | 508.52 (`+38.19%`) |
| `spectralnorm` | 274,032 | 278,288 (`+4,256`, `+1.55%`) | 429,888 (`+155,856`, `+56.88%`) | 50.61 | 51.08 (`+0.94%`) | 51.54 (`+1.86%`) |
| `nbody` | 274,096 | 278,352 (`+4,256`, `+1.55%`) | 425,856 (`+151,760`, `+55.37%`) | 211.76 | 215.20 (`+1.63%`) | 275.43 (`+30.07%`) |

- **Sizes** are stripped (`strip`). `hello` grows past the `32,768 B` budget in `tests/size.sh` by `48 B` (`+160 B` note + `endbr64` padding); `fib`, `spectralnorm`, and `nbody` cross a `4 KiB` page boundary (`+4,256 B`).
- **Wall times** are 5-run medians after 1 warmup run (`fib` runs 2–5 were `33.29–35.54 ms` vs `default` runs 1–3 `30.56–31.40 ms`).
- **Decision:** Keep `--hardening default` free of `endbr64` landing pads where Linux does not enforce user-space IBT, avoiding a `+0.94%–10.73%` speed regression and `+160–4,256 B` size cost with zero enforced security benefit on Linux. Keep full CET/BTI+PAC, SLH, register zeroing, and managed `sspstrong` in `--hardening max` for hostile-input services.
