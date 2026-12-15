# System.Diagnostics.Process

Framework IL row per [ADR 0023](../adr/0023-framework-il-first.md#measurements).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7) |
|---|---|---|---|---|---|---|---|
| `System.Diagnostics.Process` (`#102`, `#681`/`#682`) | `12` process samples (`731`, `860`, `1650–1652`, `1655`, `1884`) byte-identical on Linux, macOS, Windows | `tests/size/process.cs`: `441,288 -> 1,143,816 B` (`2.6x`) | `25.8 s` cpu (NativeAOT `13.2 s`) | `process_start_throughput`: `1,290 -> 1,632 ms` (`1.27x`) | `440` deleted on Unix; `+624` contract/SIGCHLD lines | **Flipped (`#102`, `#681`/`#682`):** Linux, macOS, and Windows compile framework Process IL; WASI keeps `#if CSHARPC_TARGET_WASI` stubs | `size_process`: 1 143 688 / 2 196 784 B; compile cpu 25.8 / 13.2 s; run 11 / 23 ms (0.48x); `process_start_throughput`: 1 143 944 / 2 196 688 B; run 1 546 / 2 173 ms (0.71x) |

## Unix & Windows notes (`corelib/IO/SystemNative.Process.cs`)

- **Spawn, signals & security:** Linux (`clone`/`vfork` + `execve`) and macOS (`posix_spawn`) reset GC/custom
  signal handlers to `SIG_DFL`, preserve `FD_CLOEXEC` across `InheritedHandles` (`close_range`), split
  `Arguments` via `.NET` `ParseArgumentsIntoList` (no shell), route `SIGCHLD` via `runtime/signals.c` +
  `RuntimeSignals.cs`, and reject `Kill` on non-positive PIDs (`EPERM` / `Win32Exception`).
- **Windows & boundaries:** Windows runs framework IL over `kernel32`/`advapi32` + Win32 `SafeWaitHandle`
  bridging (`#681`/`#682`). Explicit `PlatformNotSupportedException` stays on Unix for `UserName`,
  `KillOnParentExit` (Linux), `StartSuspended` (Linux `ENOTSUP`), and `InheritedHandles` on glibc `< 2.34`.
