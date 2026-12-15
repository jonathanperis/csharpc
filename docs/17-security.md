# 17 — Security

csharpc compiles safe C# with .NET's runtime safety checks, enables exploit mitigations by default, and validates memory safety and output parity with ASan/UBSan and differential fuzzing.

**At a Glance**

| | |
|---|---|
| **What it gives you** | Bounds/null/overflow checks in generated IR, default RELRO/NX/stack-probe/fortified `csrt` hardening, ASan/UBSan + fuzzing, reproducible builds |
| **Key files in `src/`** | [`src/Csharpc/Driver/Hardening.cs`](../src/Csharpc/Driver/Hardening.cs), [`tools/checksec.sh`](../tools/checksec.sh), [`tools/fuzz/run.sh`](../tools/fuzz/run.sh), [`tools/fuzz/corelib.sh`](../tools/fuzz/corelib.sh) |
| **Primary command** | `tools/checksec.sh --check ./hello` |

## Exploit mitigations (`--hardening`)

| Level | What You Get |
|---|---|
| `none` | Platform defaults (PIE, NX stack) |
| **`default`** | Full RELRO + BIND_NOW, non-executable stack, separate code segment, stack-clash probes on generated code; `csrt` built with `-fstack-protector-strong`, `_FORTIFY_SOURCE=3`, `-fstack-clash-protection`, and zero-initialized locals |
| `max` | `default` + control-flow protection (x86-64: Intel CET IBT + shadow-stack marking; AArch64: BTI + PAC), stack protector and call-used-register zeroing on generated code, Spectre v1 speculative load hardening |

`tools/checksec.sh` on the same hello world:

| binary | PIE | RELRO | NX | stack canary | FORTIFY | CET |
|---|---|---|---|---|---|---|
| csharpc `--hardening none` | yes | partial | yes | no | no | no |
| **csharpc (default)** | yes | **full** | yes | **yes** | **yes** | no |
| csharpc `--hardening max` | yes | full | yes | yes | yes | IBT + SHSTK |
| NativeAOT (.NET 11) | yes | full | yes | yes | no | no |
| .NET JIT apphost (.NET 11) | yes | full | yes | yes | no | no |

### Cost

`default` is within measurement noise on `tools/hardening-bench.py` (e.g., `shapes` -4 %, `sieve` -4 %, `binarytrees` +2 % CPU time across best-of-13 interleaved runs). CET (`max`) measured **+8 % to +16 %** on call-heavy benchmarks while Linux does not enforce user-space IBT (only shadow stack), so `max` is opt-in for hostile-input services ([ADR 0009](adr/0009-hardening-by-default.md)).

<details><summary>Per-platform hardening mechanics (Linux AArch64, macOS, Windows)</summary>

- **Linux AArch64 (`4 KiB` separate code):** AArch64 `-z separate-code` pads both sides of code to `64 KiB` (~100 KiB overhead). At `default`, `csrt` places two page-aligned marker sections ordered via `lld` `--symbol-ordering-file` so code sits on separate `4 KiB` file pages (`<= 8 KiB` padding) while keeping `64 KiB` `p_align` and congruent offsets for `64 KiB`-page kernels; `max` uses full `64 KiB` separation. `tests/size.sh` enforces `tools/checksec.sh --check` on every Linux CI run.
- **macOS (Mach-O):** Always PIE with NX stack and dyld-protected `__DATA_CONST`. `default` hardens `csrt` (`-fstack-protector-strong`, `_FORTIFY_SOURCE`, zeroed locals) plus `probe-stack` on generated code; `max` adds BTI + PAC.
- **Windows (MinGW-w64):** `default` links with `--dynamicbase`, `--high-entropy-va`, `--nxcompat`, and MinGW `libssp` (`_FORTIFY_SOURCE` + stack protector + zeroed locals; `__chkstk` handles page probing); `max` adds CET landing pads. Control Flow Guard (`--guard-cf`) is not enabled yet.

</details>

## Memory safety of generated code

Safe C# compiled by `csharpc` preserves .NET's memory-safety invariants (verified by `tests/samples/170_*`–`174_*`):

| Check | Behavior |
|---|---|
| **Bounds checks** | Unsigned compare against length on arrays, strings, `Span<T>`, multi-dimensional arrays, and `Index`/`Range` (`IndexOutOfRangeException` / `ArgumentOutOfRangeException`) |
| **Null checks** | Explicit null tests before dereference (`NullReferenceException`); never relies on hardware faults or LLVM UB |
| **Allocation overflow** | String lengths and array sizes computed in 64 bits and checked against CLR limits (`OverflowException` > `int.MaxValue`, `OutOfMemoryException` > `Array.MaxLength` or OOM) |
| **Arithmetic traps** | Explicit divide-by-zero and `MinValue / -1` checks before LLVM `sdiv`; saturating float-to-int conversions matching .NET 9+ |

## Sanitizers, Fuzzing & Supply Chain

- **ASan / UBSan (`--sanitize=address,undefined` or `CSHARPC_SANITIZE`):** Compiles `csrt` with sanitizers and disables ASan fake stacks so conservative GC root scanning sees all stack slots.
- **C runtime fuzzer (`tools/fuzz/run.sh`):** LibFuzzer harness (`tools/fuzz/fuzz_runtime.cpp`) testing UTF-8/UTF-16 decoding, ordinal string primitives, and `Enum.Parse` under ASan + UBSan.
- **Differential managed fuzzer (`tools/fuzz/corelib.sh`):** Runs `CorelibFuzz.cs` against both `dotnet run` and ASan/UBSan-instrumented `csharpc` binaries across formatting, parsing, `decimal`, `BigInteger`, `DateTime`/`TimeSpan`, and strings.
- **Reproducible builds:** Identical sources and flags yield bit-identical executables across working directories (`-g` embeds source paths).
- **Supply chain:** Only Roslyn (`Microsoft.CodeAnalysis.CSharp`) is an external compiler dependency (`csrt` builds locally with host `clang`); CI actions are SHA-pinned with read-only tokens.

<details><summary>Real bugs caught and fixed by fuzzing</summary>

1. **Out-of-bounds UTF-8 read (`Console.ReadLine`):** Truncated multi-byte sequences triggered an OOB read; replaced both decoders with a single validating decoder substituting `U+FFFD` (`174_utf8_input`).
2. **Uninitialized rounding flag:** Integer `N`/`F`/`E` formatting could read an uninitialized rounding mode flag.
3. **Integer `"R<n>"` formatting:** Threw `FormatException` instead of matching .NET's `"G<n>"` behavior (`175_integer_r_format`).
4. **Edge-case formatting/parsing parity (`180`–`186`):** `decimal.Parse` trailing signs/messages, `string.Format` error offsets, `DateTime`/`TimeSpan` custom format validation, decimal `"R"`, negative `BigInteger` `"X"`, double `"r"`, and `-0` signs.

</details>
