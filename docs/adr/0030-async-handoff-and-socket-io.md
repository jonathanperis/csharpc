# ADR 0030 — Lock-free async handoff slot and Linux socket I/O evaluation

- **State:** Active (default-on on native targets; Linux keeps edge-triggered `epoll`)
- **Summary:** Adds a single-slot lock-free producer-to-worker handoff (`s_handoff`) in `src/runtime/async.c` and trims redundant Linux `fcntl`/`epoll_event` overhead in `SystemNative.Net.cs`. Documents why `io_uring` was not added after syscall profiling and container seccomp testing.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0017](0017-runtime-tiers.md), [ADR 0020](0020-concurrent-marking.md), [async.md](../async.md), [interop-io.md](../interop-io.md#systemnet-sockets)

## Rationale

Under low-latency socket roundtrips and external-producer thread-pool bursts, every work item previously acquired `s_qlock` on both enqueue and dequeue and woke idle workers via condition variables. `strace -f -c` on a 200-roundtrip async socket probe confirmed that `futex` accounted for `~71%` of total syscall time (`0.1956 s` of `0.2752 s`), not `epoll_ctl` or `epoll_wait`.

## Current Design

- **Single-slot lock-free handoff (`src/runtime/async.c`):** `s_handoff` transitions atomically through `HO_IDLE -> HO_ARMED -> HO_CLAIMED -> HO_READY -> HO_IDLE`. One idle worker arms the slot and spins briefly (`s_pool_spin_budget_ns`); any producer thread (external or pool worker without local-queue preference) claims it via CAS and publishes `(kind, a, b, flow)` without acquiring `s_qlock`. Claim, disarm, and release transitions use `__ATOMIC_SEQ_CST` for Dekker correctness with producers checking `s_handoff.state`, and after returning to `HO_IDLE` the worker re-checks `s_qcount > 0 || s_local_total > 0` and invokes `maybe_wake_for_local_seq()` so queued work is never stranded.
- **GC and accounting safety:** `s_handoff` lives in `.bss` so STW and nursery GC scan `a`, `b`, and `flow` as roots. Concurrent marking calls `csrt_gc_log` on non-null references before publishing `HO_READY`. The worker copies fields to locals and clears `s_handoff.a/b/flow` before returning the slot to `HO_IDLE`. `HO_ARMED` counts toward active spinners in `needs_worker_locked()` and `maybe_wake_for_local_seq()`, `handoff_busy` prevents secondary idle workers from burning `sched_yield()`, and `csrt_pool_pending_count()` / `total_completed_locked()` include handoff items accurately.
- **Global queue ring & atomics (`src/runtime/async.c`):** Power-of-2 bitmasking (`& (cap - 1)`) replaces modulo indexing in global queue operations, and `s_workers`, `s_blocked`, and `s_pool_spin_budget_ns` use explicit atomic loads/stores.
- **Linux `SystemNative.Net.cs` trim:** `FcntlSetIsNonBlocking` skips `fcntl(F_SETFL)` when `O_NONBLOCK` already matches, and `TryChangeSocketEventRegistration` zeroes the 16-byte `epoll_event` directly via two `*(ulong*)` stores rather than `Span<byte>.Clear()`.

## `io_uring` Evaluation

Raw `SYS_io_uring_setup` (syscall `425`) returned `EPERM` (`errno=1`) under container seccomp on Linux `6.8.0-147-generic`. Combined with `strace` showing `futex` dominating syscall cost (`66–75%`) while edge-triggered `epoll` (`EPOLLET`) already matches NativeAOT (`async-roundtrip` `51.59–56.40 us` vs `56.22 us`, `saea-roundtrip` `57.59–66.82 us` vs `79.22 us`, `stream-64k` `23.54 us` vs `24.91 us`), shipping an unexercised `IORING_OP_POLL_ADD` path would add dead complexity with no measurable benefit here. Linux therefore retains `epoll` and revisits `io_uring` only when profiling on an `io_uring`-permitted host demonstrates an `epoll_ctl`/`epoll_wait` bottleneck.

## Trade-offs

- **Rejected — spinning multiple idle workers on `s_handoff`:** Regressed `async-roundtrip` (`+32.4%`) and `sched_yield` (`9 -> 38`) in v1 A/B testing; the `HO_ARMED` spinner count and `handoff_busy` guard eliminated the contention.
- **Rejected — unexercised `io_uring` backend:** Blocked by `EPERM` under container seccomp and not justified by syscall profiles.
- **Accepted costs:** One cache-line-aligned static struct (`s_handoff`) in `.bss` and a short adaptive spin (`s_pool_spin_budget_ns`) on a single idle worker.

## Verification Summary

- 7-round interleaved A/B on x86-64 `-O2` vs `0ea7971d` (`checksum 10463209`): `async-roundtrip` `72.04 -> 56.40 us` med (`-21.7%`, `1.28×`), `connect-accept` `156.44 -> 138.11 us` min (`-11.7%`, `1.13×`) / `172.44 -> 163.45 us` med (`-5.2%`), `saea-roundtrip` `61.76 -> 57.59 us` min (`-6.8%`) / `71.66 -> 66.82 us` med (`-6.8%`), `sync-roundtrip` `23.63 -> 23.12 us` med (`-2.2%`), `asyncpool` `388.16 -> 373.04 ms` wall med (`-3.9%`, `+0 B`).
- PR `#1213` CI `sockets-bench` (`919c21ae`, run `51812190850`, `ratio = csharpc/NativeAOT`):
  - Linux x86-64 (`1,170 vs 2,161 KiB`): `async-roundtrip` `23.02 vs 26.34 us` (`0.87×`), `sync-roundtrip` `12.45 vs 15.03 us` (`0.83×`), `saea-roundtrip` `22.51 vs 24.52 us` (`0.92×`), `dns-localhost` `38.99 vs 39.71 us` (`0.98×`), `stream-64k` `14.13` (base `14.92`) vs `13.63 us` (`1.04×`), `connect-accept` `54.80 vs 53.02 us` (`1.03×`); beats `.NET 11 JIT` `6/6`.
  - Windows x64 (`1,082 vs 1,997 KiB`): `async-roundtrip` `31.56` (base `35.84`, `-12.0%`) vs `43.46 us` (`0.73×`), `connect-accept` `188.81` (base `253.68`, `-25.6%`) vs `418.63 us` (`0.45×`, `2.22×` faster), `saea-roundtrip` `39.47` (base `40.62`) vs `42.75 us` (`0.92×`), `sync-roundtrip` `6.13 vs 6.21 us` (`0.99×`).
- `strace -f -c` (`async(200)`): `futex` `1,184 (0.1956 s) -> 1,140 (0.1404 s, -28.2%)`, `epoll_wait` `404 (0.0348 s) -> 403 (0.0291 s)`, total `0.2752 -> 0.2127 s` (`-22.7%`).
- `tests/samples/2055_async_handoff_stress.cs` (including 16-round `handoffNoStrand` regression; skipped on `wasi` in `tests/platform-skips.txt` because it requires threads and loopback sockets) across `--all-opts`, `--via-il`, `--gc-nursery -O2`, `--gc-concurrent -O2`; `tests/size.sh` (`16/16` + full checksec). Merged via PR #1213 (`3eab7afc`).
