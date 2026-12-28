# Security & Hardening

Security is the first priority in `csharpc`. Generated code preserves .NET's memory-safety checks in LLVM IR, binaries ship with exploit mitigations turned on by default, and the C runtime and managed corelib are tested continuously with sanitizers and fuzzers.

## Exploit mitigations (`--hardening`)

Use `--hardening` to control binary-level exploit mitigations. The default level (`default`) is enforced in CI by `tests/size.sh`, which runs `tools/checksec.sh --check` on every build.

| Level | What is enabled |
|---|---|
| `none` | Platform defaults only (PIE and an NX stack). |
| **`default`** | Full RELRO with `BIND_NOW`, NX, a separate code segment, and `probe-stack` on generated code. The C runtime (`csrt`) builds with `-fstack-protector-strong`, `_FORTIFY_SOURCE=3`, `-fstack-clash-protection`, and zero-initialized locals. |
| `max` | Everything in `default`, plus CET (`IBT` + `SHSTK` on x86-64) or BTI+PAC on AArch64, stack protectors and register zeroing on generated code, and Spectre v1 speculative load hardening (SLH). |

`tools/checksec.sh` on the same hello world:

| binary | PIE | RELRO | NX | stack canary | FORTIFY | CET |
|---|---|---|---|---|---|---|
| csharpc `--hardening none` | yes | partial | yes | no | no | no |
| **csharpc (default)** | yes | **full** | yes | **yes** | **yes** | no |
| csharpc `--hardening max` | yes | full | yes | yes | yes | IBT + SHSTK |
| NativeAOT (.NET 11) | yes | full | yes | yes | no | no |
| .NET JIT apphost (.NET 11) | yes | full | yes | yes | no | no |

*(Note: `_FORTIFY_SOURCE=3` applies to `csrt`'s C runtime code, not LLVM-lowered managed codegen; `.NET JIT apphost` is the native launcher stub rather than the managed application. On Windows, NativeAOT enables CET shadow stacks by default on supported hardware.)*

### Cost

The `default` profile sits within measurement noise on `tools/hardening-bench.py` (`shapes` -4%, `sieve` -4%, `binarytrees` +2%). Turning on `--hardening max` adds roughly **8–16 %** on call-heavy benchmarks due to CET, even while Linux user-space IBT enforcement is not yet universally active ([ADR 0009](adr/0009-hardening-by-default.md)).

Platform details:

- **Linux AArch64:** `default` separates code at `4 KiB` using `lld`'s `--symbol-ordering-file`, keeping padding at or below `8 KiB` instead of the `64 KiB` gap produced by `-z separate-code`.
- **macOS:** Relies on Mach-O PIE, `__DATA_CONST`, and guard pages.
- **Windows (MinGW):** Links with `--dynamicbase`, `--high-entropy-va`, `--nxcompat`, and `-lssp`.
- **WebAssembly (`wasm32`):** Compiles `csrt` with `-ftrivial-auto-var-init=zero` inside linear-memory isolation. `--hardening max` and `--sanitize` are rejected on Wasm.

## Memory safety in generated code

Every managed safety check is lowered explicitly into LLVM IR and verified by differential samples (`tests/samples/170_*` through `174_*`):

| Check | Guarantee |
|---|---|
| **Bounds checks** | Unsigned bounds checks protect arrays, strings, `Span<T>`, `Index`, and `Range` accesses, throwing `IndexOutOfRangeException` on out-of-range reads or writes. |
| **Null checks** | Dereferences emit explicit null tests that throw `NullReferenceException` rather than relying on hardware fault handlers. |
| **Allocation sizes** | String and array allocations check sizes in 64-bit arithmetic and throw `OverflowException` or `OutOfMemoryException` before allocating. |
| **Integer & float math** | Division and remainder check for divide-by-zero and `MinValue / -1` before emitting `sdiv`. Floating-point-to-integer conversions saturate cleanly. |

## Sanitizers, fuzzing, and supply chain

- **AddressSanitizer & UndefinedBehaviorSanitizer (`--sanitize=address,undefined`):** Also available via `CSHARPC_SANITIZE`, this compiles `csrt` with LLVM sanitizers and disables ASan fake stacks so the conservative GC continues to see every real stack slot.
- **LibFuzzer (`tools/fuzz/run.sh`):** Manually runnable harness fuzzing `csrt`'s UTF-8/UTF-16 decoding, ordinal string routines, and `Enum.Parse` under ASan and UBSan using `tools/fuzz/fuzz_runtime.cpp` (targeted parser surface, not continuous whole-runtime CI fuzzing).
- **Differential corelib fuzzing (`tools/fuzz/corelib.sh`):** Diffs `CorelibFuzz.cs` formatting and parsing directly against `dotnet run`. It has caught UTF-8 out-of-bounds reads, integer `"R<n>"` formatting bugs, and edge cases that now live in `tests/samples/`.
- **Reproducible builds & minimal dependencies:** Without `-g`, identical inputs and options produce bit-identical binaries across working directories — see [Reproducible builds](testing.md#reproducible-builds). Roslyn is the only external NuGet dependency of the compiler itself (`csrt` builds locally from C source), and GitHub Actions workflows use SHA-pinned actions with least-privilege tokens (read-only by default, scoped write only on Pages, CodeQL, scheduled-health, and release workflows).
