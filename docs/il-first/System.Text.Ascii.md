# System.Text.Ascii, Base64, CompositeFormat, StandardFormat

CoreLib slice row per [ADR 0023](../adr/0023-framework-il-first.md#measurements).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| `System.Text.Ascii`, `Base64`, `CompositeFormat`, `StandardFormat` (`upstream-types/System.Text.Ascii.txt`, `#423`) | `146` Ascii/Base64/JSON/crypto samples (`296` runs `-O0`/`-O2`, `48` IL, `19` wasm32) + `1400–1404` byte-identical | `ascii_base64_throughput`: `230,560 -> 235,344 B` (`+4.8 KB`) | `5.9 -> 6.3 s` user | `462 -> 90 ms` (**5.1x** faster; `832M` vs `3,758M` instrs) | `542` (`AsciiMembers.cs`, `Base64Members.cs`, `CompositeFormat.cs`, `StandardFormat.cs`) | **Flipped (#423):** Vector128 SIMD decoding/casing, exact `InvalidData` bounds, and fixed `CompositeFormat.Parse` errors | `ascii_base64_throughput` (after #434): 295 816 / 1 361 704 B; compile cpu 12.7 / 11.3 s; run 31 / 41 ms (**0.77x**); 327 M / 385 M instructions |

**General compiler wins (`#420`, `#432`, `#433`, `#434`, samples `1401–1404`):** `Vector128`/`Vector64`
widen/narrow/saturating ops, `constrained.` struct GVM resolution, folded `typeof(A) == typeof(B)` dead
branches, `ldind.i1`/`i2` signedness fix, boxed `BigInteger` interfaces, and ARM64 pairwise `uminp`/`umaxp`
folds (`0.91x` Linux arm64, `0.89x` macOS vs NativeAOT).
