# System.Net.Sockets, System.Net.NameResolution, System.Net.NetworkInformation

A library served from the framework's IL: its row of the per-library table of [ADR 0023](../adr/0023-framework-il-first.md)
(columns explained there, under "Measurements").

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7; instructions) |
|---|---|---|---|---|---|---|---|
| System.Net.Sockets, System.Net.NameResolution (Linux, macOS), System.Net.NetworkInformation (Linux): `Socket`, `NetworkStream`, `TcpClient`, `TcpListener`, `UdpClient`, `SocketAsyncEventArgs`, `SafeSocketHandle`, `UnixDomainSocketEndPoint`, `Dns`, `SocketException`, `NetworkInterface`, `NetworkChange` and the framework's `SocketAsyncEngine` (whole assemblies from the shared framework, ADR 0013; no CoreLib slice) | the 47 networking samples (sockets, async sockets and cancellation, NetworkStream timeouts, Dns, HttpClient over loopback, SslStream, IP addresses and endpoints, network interfaces, SocketException codes and texts, socket stack traces) and the interface samples byte-identical to real .NET at -O0 and -O2 (148 runs), 13 via IL, the address and 1460 samples on wasm32 (the socket ones stay skipped there: WASI preview 1 has no sockets, the contract throws .NET's PlatformNotSupportedException); `tests/slicer.sh` 10 of 10. New sample 1460 (interface re-implementation through `((I)this).M()`), failing at -O0 and -O2 without the general fix below; 881 failed on the flip until the PAL's non-errno errors were fixed in the contract | `tests/size/net.cs` (no sockets) 330 784 to 332 248 B (+1 464, budget 331 776 to 339 968); the throughput program 933 328 to 1 533 936 B (1.64x: the framework's socket engine, SocketAsyncEventArgs machinery and the IL's error and option paths; **NativeAOT 2 184 312**) | the throughput program 17.7 to 28.1 s user (NativeAOT publish 18.6 s cpu) | `tools/il-first/bench/net_sockets_throughput.cs` (100 000 async 64-byte round trips, 512 MiB through NetworkStream, 50 000 sync round trips, 2 000 `Dns.GetHostAddresses`), median of 9 interleaved runs on a loaded shared host: shadow 21 195 ms, IL **17 353 ms (0.82x)**; checksum equals real .NET | on Linux and macOS the socket shadows (about 3 650 lines with their Linux/macOS/WASI branches) are no longer compiled; their non-Windows branches are deleted (737 lines) and the files kept for Windows only (2 915 lines, #441); 2 014 lines added for the contract (`Net/SystemNative.Net.cs`, `Net/SystemNative.NetworkInformation.cs`) | **Flipped on Linux and macOS (macOS: CI confirms; NetworkInformation stays the corelib's there); Windows keeps the shadows (#441); `System.Uri` stays the corelib's (#442).** General fixes on the way: interface calls on a non-sealed class receiver are not devirtualized when a subclass re-implements the interface (sample 1460; the framework's SocketAsyncContext relies on it); `Thread.UnsafeStart`, `Environment.HasShutdownStarted`; `ConvertErrorPalToPlatform`/`StrErrorR` for `EHOSTNOTFOUND`/`ESOCKETERROR` and `Marshal.GetPInvokeErrorMessage` as `Interop.Sys.StrError` (thread-safe `strerror_r`); FrameworkIl takes an assembly calling libSystem.Native when the contract exports all it imports. Security: below | `net_sockets_throughput`: 1 533 784 / 2 184 312 B; compile cpu 32.7 / 18.6 s; run **17 786 / 29 498 ms (0.60x)**; `socket_loopback` phases on Linux, 2026-12-02 (15 pairs, concurrent / sequential): connect/accept **1.32x / 1.40x**, `Dns` localhost **1.10x / 1.19x**, SocketAsyncEventArgs 1.05x / 1.05x (no verdict), 64 KiB stream 0.94x / 0.93x; with the pool's wake-ups rationed (concurrent): connect/accept 1.10x, `Dns` 0.95x (docs/06-roadmap.md) |

## The socket engine below the framework's IL (security review)

On Linux and macOS, `Socket`, `NetworkStream`, `TcpClient`, `TcpListener`, `UdpClient`, `SocketAsyncEventArgs`, `SafeSocketHandle`,
`UnixDomainSocketEndPoint`, `Dns`, `IPHostEntry` and `SocketException` are the framework's IL, and so is the framework's own asynchronous
engine (`SocketAsyncEngine`, `SocketAsyncContext`: one event thread, completions on the thread pool, as in .NET). On Linux
`NetworkInterface`, `NetworkChange` and the rest of System.Net.NetworkInformation are too. Their `Interop.Sys` P/Invokes into
`libSystem.Native` bind to csharpc's C# contract, `corelib/Net/SystemNative.Net.cs` and (Linux) `corelib/Net/SystemNative.NetworkInformation.cs`
(option (b) of [21-ownership.md](../21-ownership.md): csharpc's own libc layer, not the pack's shim; the same mechanism as the file system's
`corelib/IO/SystemNative.cs`). That contract is csharpc's socket engine now: epoll on Linux, kqueue on macOS, behind the PAL's
`CreateSocketEventPort`/`TryChangeSocketEventRegistration`/`WaitForSocketEvents`. It is `pal_networking.c`, `pal_networking_common.h`,
`pal_io_common.h`, `pal_interfaceaddresses.c`, `pal_networkchange.c`, `pal_maphardwaretype.c` and `pal_tcpstate.c` (dotnet/runtime
release/11.0), function by function. A framework assembly is compiled from IL only when the contract exports every libSystem.Native entry
point it imports (`FrameworkIl.ServedByNativeContract`): a new one in a later .NET is an explicit "can't be compiled from IL" diagnostic,
never a silent fallback. What was checked:

- **Descriptors are close-on-exec.** `socket` gets `SOCK_CLOEXEC` (Linux) or `FD_CLOEXEC` right after (macOS, as there); `accept` is
  `accept4(SOCK_CLOEXEC)` on Linux, and on macOS `accept` followed by `FD_CLOEXEC` and blocking mode, closing the new descriptor if either
  fails, as there; the epoll instance is `epoll_create1(EPOLL_CLOEXEC)`. Stronger than `pal_*.c` and not observable: the interface list's
  helper datagram socket and the netlink change listener get `SOCK_CLOEXEC` too (upstream creates them without), and the kqueue gets
  `FD_CLOEXEC`.
- **Bounds on every native write.** Socket-address accessors check the length the caller passed against the field they touch (family,
  port, IPv4 and IPv6 address, scope) and return `EFAULT` otherwise, as there; `accept`, `getsockname`, `getpeername` and the option getters
  pass the caller's length to the kernel and report at most that much back (the kernel reports the untruncated length; the contract clamps
  it, where `pal_networking.c` only asserts); `ReceiveMessage`/`SendMessage` reject negative lengths and counts and give a stream socket at
  most `IOV_MAX` vectors; `ReceiveSocketError` copies the offender's address bounded by both the caller's length and `sockaddr_storage`
  (upstream bounds it by the caller's only); the control-message walk is glibc's/Darwin's `CMSG_NXTHDR`, which stops before a header or its
  data would leave the buffer, and `TryGetIPPacketInformation` checks each message's length before reading `in_pktinfo`/`in6_pktinfo`;
  `WaitForSocketEvents` writes at most `*count` events into the buffer `CreateSocketEventBuffer` sized for `count` of the larger of the
  kernel's and the PAL's event (converting backwards on x86-64, where `epoll_event` is the smaller); `Poll` fills a `pollfd` array of exactly
  `eventCount`; the host entry is sized by a counting pass and the copy pass writes at most that many addresses (upstream decrements the count
  instead); `GetNetworkInterfaces` allocates one slot per `getifaddrs` entry plus one per address, as there, copies interface names up to
  their NUL within the 16-byte field (upstream copies 16 bytes whatever the name's length), reads netmasks from a copy (upstream's
  `mask2prefix` shifts them in place) and treats a missing netmask as a full prefix (upstream dereferences it); `ReadEvents` reads at most
  4 KiB and walks netlink messages within the length `recvmsg` returned, checking each message is long enough for the field it reads.
- **EINTR** is retried exactly where `pal_networking.c` retries it: `accept`, `connect`, `connectx`, `recv`, `send`, `recvmsg`,
  `sendmsg`, `sendfile`, `poll`, `epoll_wait`, `kevent`, the `FIONREAD`/`SIOCATMARK` ioctls; not around `bind`, `listen`, `shutdown`,
  `getsockopt`, `setsockopt` or `close` (an interrupted `close` of the event port is success, as there). macOS also retries `send`/`sendmsg`
  a few times on `EPROTOTYPE`, as there.
- **No new attack surface.** Names reach `getaddrinfo`/`getnameinfo` as the framework's NUL-terminated UTF-8; nothing parses untrusted
  text in the contract (the framework's IL parses endpoints, URIs and HTTP); the only callbacks are the framework's own
  `UnmanagedCallersOnly` functions; SIGPIPE stays ignored by the runtime (`csrt.c`), as .NET does, so a write to a reset connection is
  `EPIPE`, not a signal. The Windows corelib keeps its Winsock shadows (below), so nothing changes there.

What `libSystem.Native` does that the contract does differently, by design: the clamps and NUL-bounded copies above; `ReceiveSocketError`
hands `recvmsg` the platform's `MSG_DONTWAIT | MSG_ERRQUEUE` where `pal_networking.c` passes the PAL values unconverted (0x3000; on Linux
the error queue never blocks either way); `GetSocketType` on macOS reads `proc_pidfdinfo` into a 1 KiB buffer and requires only the
fields it reads, instead of comparing with the full `socket_fdinfo` size.

### Windows (#441)

On Windows the same assemblies are the framework's Windows IL: System.Net.Sockets, System.Net.NameResolution, System.Net.NetworkInformation
and System.Net.Primitives call Winsock (`ws2_32`, `mswsock`), `iphlpapi`, `dnsapi` and kernel32 directly, as under NativeAOT. Their
asynchronous operations are overlapped I/O: `SafeSocketHandle` binds the socket with `ThreadPoolBoundHandle` (CoreLib's IL, on the Windows
thread pool's path), `SocketAsyncEventArgs` reuses a `PreAllocatedOverlapped`, `AcceptEx`/`ConnectEx` come from `WSAIoctl`, cancellation is
`CancelIoEx`, and every completion goes through the runtime's I/O completion port (`runtime/iocp.c`) to a csharpc pool thread. The contract
is ADR 0024's addendum "I/O completion ports on Windows". The corelib's Winsock shadows (`Net/Sockets.cs`, `SocketEngine.cs`,
`NetNative.cs`, `SocketAsyncEventArgs.cs`, `SocketAddressPal.cs`, `UnixDomainSocketEndPoint.cs`: about 2 900 lines) and the Windows branches of
`NetworkInterfaces.cs` and `NetworkChange.cs` (macOS keeps those two) are deleted, with their known gaps: a pending asynchronous operation
is now cancelable (samples 613 and 1002 run on Windows).

Three calls of that IL hand Windows an `[UnmanagedCallersOnly]` method that Windows runs on a thread of its own, which csharpc's collector
does not know: `GetAddrInfoExW` (`Dns.GetHostAddressesAsync`), `DnsQueryEx` (`DnsResolver`) and `NotifyStableUnicastIpAddressTable`
(`IPGlobalProperties`' Teredo wait, until `CancelMibChangeNotify2`). Those P/Invokes of those two assemblies bind to
`corelib/Net/WindowsCompletionRoutines.cs`, which passes Windows the runtime's routine instead; that routine only posts a packet, and the
framework's method runs on a pool thread with the arguments Windows gave. Security review:

- **No managed code on a foreign thread.** The routines record their arguments in native memory of `iocp.c` and post; nothing else runs
  there. The framework's three methods were checked to be the only `[UnmanagedCallersOnly]` methods of the Windows System.Net assemblies.
- **Lifetimes.** Each forwarding record is freed exactly once: after its packet ran (one-shot), when the call did not pend, or after
  `CancelMibChangeNotify2` returned (repeating), which guarantees no routine call is running or will start. `DnsQueryEx`'s request is copied
  into the record (version 1, the one the framework passes; any other version with a callback is refused with `ERROR_NOT_SUPPORTED`, never
  copied blind) and lives as long as it. The thread's last error after the call is Windows', not the bookkeeping's.
- **No self-binding.** The contract resolves Windows' functions with `LoadLibraryExW(LOAD_LIBRARY_SEARCH_SYSTEM32)` and `GetProcAddress`: a
  direct import of `GetAddrInfoExW` would bind by name to the contract itself.
- **Completion keys** are the runtime's own records and the port's handle never leaves `iocp.c`, so nothing else can post a packet csharpc
  would run.

**Run time on Windows** (`benchmarks/sockets/socket_loopback.cs`'s stream and round trips, 8 Windows CI jobs, 15 interleaved runs each, medians
in us; a range is over the jobs; before / now / NativeAOT):

| CPU (jobs) | 64 KiB stream | async round trip | SocketAsyncEventArgs round trip |
|---|---|---|---|
| EPYC 9V74 (5) | 20.3-21.1 / 13.5-14.2 / 13.9-14.3 | 26.7-28.3 / 26.8-28.0 / 23.4-27.6 | 25.0-26.4 / 25.1-26.4 / 25.2-27.8 |
| EPYC 7763 (1) | 31.7 / 20.2 / 20.3 | 44.0 / 42.8 / 47.0 | 39.5 / 39.6 / 44.2 |
| Xeon 8573C (1) | 16.6 / 13.9 / 14.3 | 35.6 / 35.8 / 44.3 | 41.1 / 41.9 / 43.1 |
| EPYC 9V45 (1) | 13.8 / 10.3 / 10.6 | 17.2 / 17.2 / 16.8 | 19.9 / 20.0 / 17.3 |

The stream's loss was two things. An idle worker polls csharpc's queue before it sleeps, which on the runners' two physical cores takes CPU
time from the threads that copy the bytes; and each completion woke the poller thread, which woke a worker: two thread switches where the
Windows thread pool has one. Both help round trips (the polling worker takes the next packet sooner than a sleeping one), so only the
completion of a bulk transfer (16 KiB or more) changes: the worker that ran it waits in the port, without polling (ADR 0024's addendum). Measured
and not taken: every idle worker in the port (the stream the same; async round trips 20 % slower on Xeon 8573C, SocketAsyncEventArgs 3-9 % on EPYC
7763; and completions lost to workers blocked out of the pool's sight, sample 1761), no polling after any completion (SocketAsyncEventArgs 1.5x-1.7x
slower), and no polling after bulk ones with every packet still through the poller (the stream 1.13x-1.38x NativeAOT's time on EPYC 7763).
