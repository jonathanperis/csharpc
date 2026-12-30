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
- **Continuous fuzzing & sanitizer stress (`.github/workflows/fuzz.yml`):** Runs weekly (Sundays `06:00 UTC`, plus `workflow_dispatch` and `ci/fuzz*`) with least-privilege `contents: read` permissions and SHA-pinned actions across three jobs: `libfuzzer-runtime` (`tools/fuzz/run.sh 180 2`), `corelib-diff-fuzz` (`tools/fuzz/corelib.sh 5 5000 1`), and `sanitizer-gc-stress` (targeted runtime/GC/async/threading/reflection/crypto/interop samples with `CSHARPC_SANITIZE=address,undefined` and `CSRT_GC_STRESS=25`).
- **LibFuzzer (`tools/fuzz/run.sh`):** Fuzzes `csrt` under ASan and UBSan (`tools/fuzz/fuzz_runtime.cpp`) across UTF-8 decoding, UTF-16/UTF-8 P/Invoke string marshalling (`release=false` and `release=true`), ordinal string primitives and `span.c` search/count/trim kernels, `base64.c`/`hex.c` SIMD and scalar paths, GC allocation/weak handles/`csrt_object_memberwise_clone`, and `csrt_type_find`/exception HRESULT/`Stopwatch`/`DateTime` helpers.
- **Differential corelib fuzzing (`tools/fuzz/corelib.sh`):** Diffs `CorelibFuzz.cs` formatting, parsing, JSON, Base64, Hex, UTF-8, and `Uri.TryCreate` (with per-assertion exception isolation) directly against `dotnet run`. It has caught UTF-8 out-of-bounds reads, integer `"R<n>"` formatting bugs, and edge cases that now live in `tests/samples/`.
- **Release integrity, attestations & reproducible builds:** Without `-g`, identical inputs and options produce bit-identical binaries across working directories — see [Reproducible builds](testing.md#reproducible-builds). `tools/pack-release.sh` cleans stale publish output, strips `.dbg`/`.pdb` files recursively, produces deterministic Unix `.tar.gz` archives when GNU `tar` is available, and emits per-artifact `.sha256` files plus a sorted `SHA256SUMS` matching `.github/workflows/release.yml`. Release assets receive GitHub build provenance attestations (`actions/attest-build-provenance`); `install.sh` and `install.ps1` always verify `SHA256SUMS` and run `gh attestation verify` when `gh` is authenticated. Pass `install.sh --verify-attestation` / `install.ps1 -VerifyAttestation` (or set `CSHARPC_REQUIRE_ATTESTATION=1`) to fail closed when `gh` is missing or unauthenticated.
- **Minimal dependencies & CI permissions:** Roslyn is the only external NuGet dependency of the compiler itself (`csrt` builds locally from C source), and GitHub Actions workflows use SHA-pinned actions with least-privilege tokens (read-only by default, scoped write only on Pages, CodeQL, scheduled-health, and release workflows).
