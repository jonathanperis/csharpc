# Security & Hardening

csharpc preserves .NET memory-safety checks in generated LLVM IR, enables exploit mitigations by default, and validates runtime safety with sanitizers and differential fuzzing.

**At a Glance:** Default RELRO/NX/stack-probe/fortified hardening ([`Hardening.cs`](../src/Csharpc/Driver/Hardening.cs)), `checksec` verification ([`tools/checksec.sh`](../tools/checksec.sh)), and fuzzers ([`tools/fuzz/`](../tools/fuzz)) — run `tools/checksec.sh --check ./hello`.

## Exploit mitigations (`--hardening`)

| Level | Mitigations Enabled |
|---|---|
| `none` | Platform defaults (PIE, NX stack) |
| **`default`** | Full RELRO + `BIND_NOW`, NX, separate code segment, `probe-stack` on generated code; `csrt` built with `-fstack-protector-strong`, `_FORTIFY_SOURCE=3`, `-fstack-clash-protection`, zeroed locals (`tests/size.sh` checks `tools/checksec.sh --check`) |
| `max` | `default` + CET (`IBT` + `SHSTK` on x86-64) or BTI+PAC (AArch64), stack protector & register zeroing on generated code, Spectre v1 SLH |

`tools/checksec.sh` on the same hello world:

| binary | PIE | RELRO | NX | stack canary | FORTIFY | CET |
|---|---|---|---|---|---|---|
| csharpc `--hardening none` | yes | partial | yes | no | no | no |
| **csharpc (default)** | yes | **full** | yes | **yes** | **yes** | no |
| csharpc `--hardening max` | yes | full | yes | yes | yes | IBT + SHSTK |
| NativeAOT (.NET 11) | yes | full | yes | yes | no | no |
| .NET JIT apphost (.NET 11) | yes | full | yes | yes | no | no |

### Cost

`default` is within noise on `tools/hardening-bench.py` (`shapes` -4%, `sieve` -4%, `binarytrees` +2%); CET (`max`) adds **+8–16 %** on call-heavy benchmarks while Linux lacks user-space IBT enforcement ([ADR 0009](adr/0009-hardening-by-default.md)). On Linux AArch64, `default` separates code at `4 KiB` via `lld` `--symbol-ordering-file` (`<= 8 KiB` padding instead of `64 KiB` `-z separate-code`); macOS relies on Mach-O PIE/`__DATA_CONST`/guard pages; Windows MinGW links `--dynamicbase --high-entropy-va --nxcompat -lssp`.

## Memory safety of generated code

| Check | Guarantee (`tests/samples/170_*`–`174_*`) |
|---|---|
| **Bounds & Null** | Unsigned bounds checks on arrays, strings, `Span<T>`, `Index`/`Range`; explicit null tests (`NullReferenceException`, never relying on hardware faults) |
| **Allocation & Math** | 64-bit string/array size checks (`OverflowException` / `OutOfMemoryException`); divide-by-zero & `MinValue / -1` checks before `sdiv`; saturating float-to-int |

## Sanitizers, Fuzzing & Supply Chain

- **ASan / UBSan (`--sanitize=address,undefined` / `CSHARPC_SANITIZE`):** Compiles `csrt` with sanitizers and disables ASan fake stacks so conservative GC scanning sees all stack slots.
- **LibFuzzer (`tools/fuzz/run.sh`):** Exercises C UTF-8/UTF-16 decoding, ordinal strings, and `Enum.Parse` under ASan + UBSan (`tools/fuzz/fuzz_runtime.cpp`).
- **Differential managed fuzzer (`tools/fuzz/corelib.sh`):** Diffs `CorelibFuzz.cs` formatting/parsing against `dotnet run` (caught UTF-8 OOB read `174_utf8_input`, `"R<n>"` `175_integer_r_format`, and edge cases `180`–`186`).
- **Reproducibility & supply chain:** Identical inputs and options yield bit-identical binaries across working dirs (without `-g`; see [reproducible builds](05-testing.md#reproducible-builds)); Roslyn is the only compiler package dependency (`csrt` builds locally); CI actions are SHA-pinned with read-only tokens.
