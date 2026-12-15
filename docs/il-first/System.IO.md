# System.IO (CoreLib part)

CoreLib slice row per [ADR 0023](../adr/0023-framework-il-first.md#measurements).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| Streams & readers/writers (`upstream-types/System.IO.txt`, `#315` part 1) | `74` stream/HTTP/TLS samples byte-identical (`148` runs `-O0`/`-O2`, `74` IL, `35` wasm32) | `io_streams_throughput`: `271,432 -> 310,792 B` (`1.15x`; `tests/size` unchanged) | `8.7 -> 8.9 s` user | `io_streams_throughput`: `852 -> 771 ms` (**0.90x**) | `3,644` deleted (`+228` contract) | **Flipped (part 1):** `Stream` async tasks, `StreamReader`/`Writer`, `BinaryReader`/`Writer` from CoreLib IL | `io_streams_throughput`: 310 552 / 1 427 608 B; compile cpu 28.8 / 12.8 s; run 829 / 811 ms (1.02x) |
| File system (`File`, `Directory`, `FileStream`, `Path`, `RandomAccess`, `SafeFileHandle`; `#315` part 2) | `81` file/dir/path samples + `1391`, `1393` byte-identical (`23` on wasm32) | `tests/size` budgets hold; `io_filesystem_throughput` `948,064 B` (later `570,472 B` on `#573`) | `19.0 s` user | `1,075 -> 1,409 ms` (`1.31x` due to `.NET` `flock`/`fstatfs` syscalls, `#438`) | `2,260` deleted (`+1,190` contract in `IO/SystemNative.cs`) | **Flipped on Linux, macOS & Windows** (`#441` IOCP on Windows) | `io_filesystem_throughput`: 947 808 / 1 593 336 B; compile cpu 20.5 / 13.0 s; run 1 419 / 1 399 ms (1.01x); re-measured 2026-12-02 on #573: 570 472 / 1 741 504 B; **1.01x / 0.99x** |

## File-system contract security (`corelib/IO/SystemNative.cs`)

- **PAL parity (`21`–`57` entry points):** `O_CLOEXEC` / `O_NOCTTY` on all opens, `mkostemps(O_CLOEXEC)` temp
  files, `File.Copy` stripping setuid/setgid/sticky (`st_mode & 0777`), exact `stat`/`lstat` symlink
  behavior, `EINTR` retries (never on `close`), and `SerializationInfo` deserialization guards.
- **Buffer bounds & syscalls:** Bounded `readlink`/`getmntent_r`/`statx` buffers (uniform `statx` layout
  across Linux architectures), thread-safe `strerror_r`, and `poll` on non-blocking pipe `EAGAIN`.
