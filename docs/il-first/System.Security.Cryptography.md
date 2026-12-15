# System.Security.Cryptography

Framework IL row per [ADR 0023](../adr/0023-framework-il-first.md#measurements).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| `System.Security.Cryptography`, part 1 (Linux hashes, HMAC, AES, RNG, KDFs) | `24` samples (`452`, `467`, `538`, `1490–1491`, etc.) byte-identical (`48` runs `-O0`/`-O2`, `7` IL) | `crypto_hashing_throughput`: `831,608 -> 900,784 B` (`+8.3 %`; later `530,592 B`) | `17.4 -> 21.7 s` user | `3,138 -> 1,461 ms` (**0.47x** via OpenSSL SHA-NI/AES-NI) | `68` deleted (`6,267` kept for non-Linux until `#449`); `+1,167` contract | **Flipped on Linux** (C# contracts over OpenSSL 3) | `crypto_hashing_throughput`: 900 840 / 1 965 504 B; compile cpu 26.5 / 23.4 s; run 1 740 / 1 662 ms (1.05x); re-measured 2026-12-02 on #573: 530 592 / 1 965 504 B; **0.94x / 0.96x** |
| `System.Security.Cryptography`, part 4 (macOS & Windows, `#449`) | Live OS parity (`1490`, `1491`, `1522`, `1604`, `1605` AEAD tamper checks) on `macos-arm64` & `windows-x64` | `crypto_hash_aes` (KiB): macOS `598 / 1,928`, Win `560 / 1,743` (`tests/size/crypto.cs` budgeted) | `11–12 s` wall on CI | SHA/HMAC/AES-ECB/PBKDF2/RNG `0.64x–1.00x` NativeAOT; AES-CBC 1 MiB decrypt `1.51x–1.57x` | Deleted CommonCrypto/BCrypt cipher glue & native TLS mode; WASI keeps stubs | **Flipped on macOS and Windows** (`CallConvSwift` thunks + CNG; WASI keeps copies) | `crypto_hash_aes`: macOS 598 / 1 928 KiB (`0.78x–1.00x`); Win 560 / 1 743 KiB (`0.64x–1.00x` except AES-CBC decrypt) |

## Security contracts & macOS `CallConvSwift`

- **OpenSSL contract (`corelib/Crypto/CryptoNative*.cs`):** Ports `System.Security.Cryptography.Native`
  with caller-length bounds checks, `ERR_clear_error` parity, `CRYPTO_clear_free` key wiping, and `-fips`
  MD5 handling; zero untrusted ASN.1/PEM parsing in C#.
- **macOS `CallConvSwift` (`ModuleCodeGen.SwiftCalls.cs`):** Lowers CryptoKit
  `[UnmanagedCallConv(CallConvs = [typeof(CallConvSwift)])]` calls to `swiftcc` thunks with `swifterror`
  slots so AES-GCM/ChaCha20-Poly1305 tag failures propagate cleanly (`1605`).
