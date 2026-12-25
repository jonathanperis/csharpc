# ADR 0024 — Runtime boundary (own csrt)

- **State:** Active (`src/runtime/`, `src/Csharpc/corelib/`)
- **Summary:** `csharpc` owns its compact C runtime (`csrt`) and CoreLib contract layer rather than acting as a codegen backend inside NativeAOT's `ILCompiler` and `libRuntime`.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0005](0005-exceptions.md), [ADR 0016](0016-nativeaot-parity-and-end-state.md), [ADR 0017](0017-runtime-tiers.md), [ADR 0023](0023-framework-il-first.md), [runtime.md](../runtime.md), [corelib.md](../corelib.md)

## Rationale

With [ADR 0023](0023-framework-il-first.md) delegating higher libraries to framework IL, the native runtime stays small: `~24.9k` lines of C/headers in `src/runtime/` plus `~6.3k` lines of ICU shim in `src/runtime/globalization/`. Owning `csrt` enables whole-program LLVM bitcode LTO, headerless objects, uniform compiler hardening, and full reach across all nine targets — including Android, `wasm32-wasip1`, `wasm32-wasip2`, and `browser-wasm`.

## Current Design

```text
Roslyn / IL  -->  csharpc CodeGen  -->  csrt (bitcode LTO)
```

| Dimension | `csrt` (current design) | `ILCompiler` + `libRuntime` (rejected) |
|---|---|---|
| **Compiler & front-end** | Owns Roslyn CFG + `src/Csharpc/Frontend/Il`; standalone `csharpc app.cs` CLI works directly | Replaces `csharpc` front-end/corelib with an `ILCompiler` backend |
| **Object & MT ABI** | Headerless `{mt, fields}`, 40 B `csrt_MethodTable` (`src/runtime/csrt.h`); conservative GC, no frame maps | 8 B lock/hash header, NativeAOT `EEType`, precise GC stackmaps |
| **EH & async lowering** | LLVM `invoke`/`landingpad` (`src/runtime/eh.c`) + LLVM coroutines (`src/runtime/async.c`) | Outlined funclets, P/Invoke transition frames, `AsyncHelpers` continuations |
| **Binary floor & LTO** | Bitcode LTO dead-strips unused subsystems into minimal executables | Prebuilt static runtime archive imposes a large binary floor |
| **Security & hardening** | Small C surface; PIE/RELRO/CET/BTI compiled uniformly across runtime and program | Prebuilt archives lack matching compiler hardening unless rebuilt |
| **Platform reach** | 9 targets: Linux x64/ARM64, macOS ARM64, Windows x64 (MinGW-w64), Android ARM64/x64, `wasm32-wasip1`, `wasm32-wasip2`, `browser-wasm` | No NativeAOT `wasm32` pack |

### Runtime events

- Compiled only when `EventSourceSupport=true` (`-DCSRT_RUNTIME_EVENTS` in `src/runtime/events.h` and `src/runtime/events.c`); excluded on `wasm32-wasip1`/`wasm32-wasip2`. Default builds fold `CSRT_EVENTS_ON` to `0` with zero runtime code or branch cost.
- `src/runtime/events.c` exports `csrt_ev_session_enable`, `csrt_ev_session_disable`, `csrt_ev_session_info`, `csrt_ev_next`, `csrt_ev_wait`, and `csrt_ev_signal` backing `src/Csharpc/corelib/UpstreamTracing.cs` (`Microsoft-Windows-DotNETRuntime` provider: GC, finalizer, contention, and ThreadPool Informational events).
- Events never allocate managed memory or write while the world is stopped (GC buffers pause events and flushes after resume). Payloads copy into bounded session memory (`MAX_SESSIONS = 8`); out-of-process file/IPC diagnostics sessions and GC-internal/JIT/loader events are omitted.

### Windows IOCP

- `src/runtime/iocp.c` (Windows-only) binds `src/Csharpc/corelib/UpstreamThreadPoolIo.cs` (`csrt_tpio_create`, `csrt_tpio_start`, `csrt_tpio_cancel`, `csrt_tpio_close`, `csrt_iocp_routine_*`, `csrt_iocp_context_*`) so CoreLib `System.IO`, `System.Net.Sockets`, `NameResolution`, and `NetworkInformation` run from framework IL on `csharpc`'s thread pool.
- One `.NET IOCP Poller` background thread dequeues batches of up to `64` packets (`GetQueuedCompletionStatusEx`), hands bulk transfers (`>= 16 KiB`, `BULK_BYTES`) directly to waiting pool workers, maps negative `NTSTATUS` via `RtlNtStatusToDosError`, and routes foreign OS completion callbacks (`GetAddrInfoExW`, `DnsQueryEx`, `NotifyStableUnicastIpAddressTable`) through the port so foreign threads never execute managed code.

## Trade-offs

- **Rejected — `ILCompiler` (`B-ILC`) / `--jitpath` (`B-JIT`):** Single-method JIT compilation forfeits whole-program LLVM optimization; embedding inside `ILCompiler` requires maintaining a deep fork plus funclet EH outlining and `.llvm_stackmaps` conversion while giving up small binaries, `wasm32-wasip1`/`wasm32-wasip2`, and LTO-inlined runtime calls.
- **Maintenance & scaling costs:** `csharpc` tracks CoreCLR's FCall/QCall contract surface across .NET updates and tunes conservative GC modes for large heaps instead of inheriting NativeAOT's generational compacting collector.
- **Bounded diagnostics surface:** Omitting out-of-process EventPipe IPC reduces attack surface and runtime complexity at the cost of no external diagnostics attach.
