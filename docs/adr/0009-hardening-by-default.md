# ADR 0009 — Hardening on by default

- **Status:** Accepted & implemented (`src/Csharpc/Driver/Hardening.cs`).
- **TL;DR:** csharpc ships hardened executables (`--hardening default`: full RELRO, NX, stack probes, `_FORTIFY_SOURCE=3`, stack protector on `csrt`) at no measurable speed loss, keeping expensive CET/SLH mitigations behind `--hardening max`.
- **Related:** [17-security.md](../17-security.md), [`src/Csharpc/Driver/Hardening.cs`](../../src/Csharpc/Driver/Hardening.cs)

## Why

Security is csharpc's top priority, ahead of speed and size. NativeAOT and `.NET` apphosts ship with PIE, full RELRO, NX, and stack canaries, but lack `_FORTIFY_SOURCE` and stack-clash probes; csharpc owns the compiler and link step and can enable stronger mitigations without sacrificing benchmark speed.

## Decision

| Level | Mitigations Enabled | Measured Cost |
|---|---|---|
| `--hardening default` (default) | Full RELRO + `BIND_NOW`, NX stack, separate code segment, `probe-stack` on generated code; `csrt` built with `-fstack-protector-strong`, `_FORTIFY_SOURCE=3`, `-fstack-clash-protection`, zeroed locals | Within benchmark noise (`shapes` -4%, `sieve` -4%, `binarytrees` +2%) |
| `--hardening max` | `default` + CET (`IBT` + `SHSTK` on x86-64) or BTI+PAC (AArch64), stack protector & call-used-register zeroing on generated code, Spectre v1 SLH | CET `+8% to +16%` (`shapes`, `sieve`); SLH + register zeroing `+25% to +200%` |
| `--hardening none` | Platform defaults only (PIE, NX) | Baseline for diagnostics and comparison |

## Trade-offs & alternatives

- **Stronger default than NativeAOT at zero cost:** Adds `_FORTIFY_SOURCE=3` and stack-clash probing while keeping `csrt` stack canaries confined to cold runtime paths after LTO.
- **CET & per-function canaries opt-in:** Rejected CET in `default` because Linux does not enforce user-space IBT while CET costs `8–16 %` on call-heavy workloads; safe C# has bounds/null checks, so per-function stack canaries stay in `max` for `unsafe`/`stackalloc`-heavy services.
