# System.Net.Security (and the rest of System.Security.Cryptography)

Framework IL row per [ADR 0023](../adr/0023-framework-il-first.md#measurements). Covers X.509, OCSP,
PKCS#7/#12, RSA, ECC, DSA, X25519, ML-KEM/ML-DSA, `SslStream`, and `NegotiateAuthentication` (Part 1 is
[System.Security.Cryptography.md](System.Security.Cryptography.md)).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| `System.Net.Security` & `System.Security.Cryptography` parts 2–3 (Linux; `#449` adds macOS/Win) | `36` X.509/RSA/TLS/Negotiate samples (`72` runs `-O0`/`-O2`, `9` IL, `1492`, `1520–1522`) byte-identical; `tests/slicer.sh` `10/10` | `tls_handshake_throughput`: `2,005,672 -> 4,515,016 B` (`2.25x`; `tests/size` unchanged) | `41.4 -> 96.0 s` user | `tls_handshake_throughput`: `14,551 -> 4,242 ms` (**0.29x** via span BIOs) | `5,101` shadow lines gated/deleted (`#449`); `+1,810` contract lines | **Flipped on Linux** (`#449` flipped macOS/Windows; WASI keeps stubs) | `tls_handshake_throughput`: 4 515 072 / 6 129 792 B; compile cpu 96.6 / 28.4 s; run **4 455 / 4 712 ms (0.95x)** |

## Linux OpenSSL 3 & GSS contracts (`CryptoNative.*.cs`, `NetSecurityNative.cs`)

- **Validation & defaults:** Registers the framework's `SSL_CTX_set_cert_verify_callback` and
  `X509_check_host` unchanged; mirrors `.NET` `DOTNET_DEFAULT_CIPHERSTRING`, `SSL_OP_NO_COMPRESSION`, OCSP
  stapling, ALPN, and TLS 1.3 post-handshake auth.
- **Safety & limits:** Every native buffer/BIO window is bounds-checked (`BioPeekTlsFrame` max
  `5 + 2^14 + 2048` B); OpenSSL error queue and `errno` parity match `pal_ssl.c`; `libgssapi_krb5.so.2`
  resolves lazily. ENGINE-backed keys and `DOTNET_OPENSSL_MEMORY_DEBUG` throw `PlatformNotSupportedException`.
