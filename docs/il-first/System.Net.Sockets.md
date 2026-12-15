# System.Net.Sockets, System.Net.NameResolution, System.Net.NetworkInformation

Framework IL row per [ADR 0023](../adr/0023-framework-il-first.md#measurements).

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| `System.Net.Sockets`, `NameResolution`, `NetworkInformation` (`#441`) | `47` networking samples (`148` runs `-O0`/`-O2`, `13` IL, `1460` non-sealed interface re-impl) byte-identical; WASI throws `PlatformNotSupportedException` | `tests/size/net.cs` `+1,464 B`; `net_sockets_throughput` `933,328 -> 1,533,936 B` (`1.64x`) | `17.7 -> 28.1 s` user (NativeAOT `18.6 s`) | `net_sockets_throughput`: `21,195 -> 17,353 ms` (**0.82x** vs shadow) | `737` deleted on Unix (`2,915` kept for Win until `#441`); `+2,014` contract lines | **Flipped (`#441`).** Epoll (Linux), kqueue (macOS), IOCP (Windows); non-sealed interface devirt fixed (`1460`) | `net_sockets_throughput`: 1 533 784 / 2 184 312 B; compile cpu 32.7 / 18.6 s; run **17 786 / 29 498 ms (0.60x)** |

## Unix C# contracts (`corelib/Net/SystemNative.Net.cs`, `SystemNative.NetworkInformation.cs`)

- **PAL parity & hardening:** Implements `pal_networking.c` / `pal_interfaceaddresses.c` over libc
  (`epoll_create1(EPOLL_CLOEXEC)`, `accept4(SOCK_CLOEXEC)`, `FD_CLOEXEC`, `EINTR` retries, clamped `sockaddr`
  lengths, bounded `CMSG_NXTHDR`, `getmntent`/`getifaddrs` bounds, ignored `SIGPIPE`).
- **Closed-world guard:** Missing `libSystem.Native` entry points fail at compile time (`CSLLVM0008`).

### Windows (#441)

- Flipped `System.Net.Sockets`, `NameResolution`, `NetworkInformation`, and `Primitives` to Windows IL over
  `ws2_32`/`mswsock`/`iphlpapi`/`dnsapi` + `runtime/iocp.c` ([ADR 0024](../adr/0024-runtime-boundary.md)),
  deleting `~2,900` lines of Winsock shadows.
- `corelib/Net/WindowsCompletionRoutines.cs` proxies `GetAddrInfoExW`, `DnsQueryEx`, and
  `NotifyStableUnicastIpAddressTable` through IOCP packets so foreign OS threads never run managed code; bulk
  transfers (`>= 16 KiB`) hand off directly to waiting workers (`13.5–14.2 vs 13.9–14.3 us` on EPYC 9V74).
