# System.Diagnostics.Process

A library served from the framework's IL: its row of the per-library table of
[ADR 0023](../adr/0023-framework-il-first.md) (columns explained there, under "Measurements").

| Library (switch) | Correctness (samples from IL) | Binary size, IL / shadow | Compile cpu, IL / shadow | Speed, IL / shadow (time) | Lines removed on a flip | Decision | NativeAOT on the same host, csharpc / NativeAOT (`tools/il-first/measure-aot.sh`: stripped size; compile cpu; run, median of 7) |
|---|---|---|---|---|---|---|---|
| System.Diagnostics.Process (`Process`, `ProcessStartInfo`, `ProcessModule`/`ProcessModuleCollection`, `ProcessThread`, `ProcessExitStatus`, `ProcessTextOutput`, `DataReceivedEventArgs`, `SafeProcessHandle`; Linux, macOS, and Windows) | the 12 samples that start or look up processes (731, 860, 1261, 1560, 1570, 625, 727, 1240, 1266 and the new 1650-1652) at -O0, -O2 and via IL, and for wasm32 where they run (WASI has no processes: those stay skipped, as before); three new samples recorded from .NET: 1650 (redirected standard input, output and error with OutputDataReceived/ErrorDataReceived and Exited, exit codes and 128 + the signal, Kill, the environment, an `Arguments` command line split as .NET splits it on Unix, the working directory, a program or directory that does not exist, output larger than a pipe), 1651 (the current process's properties from /proc and libproc, lookups by id and by name) and 1652 (.NET 11's `Process.Run`, `RunAndCaptureText` and their async forms, a timeout); 1655 pins `MemoryExtensions.EnumerateLines`, which the framework's /proc parser needs (now from CoreLib's IL). csharpc's own Process refused, with an explicit `NotSupportedException`, `Arguments` command lines, a redirected standard input with another program reading it asynchronously, the asynchronous output events, `UseShellExecute`, `Process.Run`/`RunAndCaptureText` (whose signature it also had wrong: no `silent` parameter), and waiting for or reading the exit code of a looked-up process; `StartTime`, `Threads`, `BasePriority`, `PriorityClass`, `ProcessorAffinity` and the other per-process properties were missing | `tests/size/process.cs` 441 288 to 1 143 816 B (2.6x; **NativeAOT 2 196 784**): the framework's SIGCHLD wait states, asynchronous stream readers and /proc parsing; the other `tests/size` programs are unchanged | 25.8 s cpu (21.1 s wall) for `process.cs` with the IL; NativeAOT's publish 13.2 s | `tools/il-first/bench/process_start_throughput.cs` (400 shells waited for, 400 children whose redirected output is read to the end): 1 290 ms with the shadow, **1 632 ms from IL (1.27x)**, 1 546 ms in the NativeAOT run; one start of a child that exits at once: 7 ms shadow, 15 ms IL. The difference is .NET's own machinery around each child (the SIGCHLD callback through the signal thread, the wait state's event, PATH resolution) | 440 (`ProcessStart.cs`: posix_spawnp, the /proc and libproc lookups, the pipe streams; it stays for Windows and WASI), with 504 added for the libSystem.Native process contract (`corelib/IO/SystemNative.Process.cs`) and 120 for SIGCHLD in `RuntimeSignals.cs` | **Flipped (#102)** on Linux and macOS: correctness first, with the start-up and size cost recorded as a follow-up; Windows keeps the copy (explicit `NotSupportedException`s) until the framework's Windows Process IL is compiled; WASI keeps the copy (no processes, as .NET there). Security: see below. | `size_process`: 1 143 688 / 2 196 784 B; compile cpu 25.8 / 13.2 s; run 11 / 23 ms (0.48x); `process_start_throughput`: 1 143 944 / 2 196 688 B; compile cpu 24.8 / 13.4 s; run 1 546 / 2 173 ms (0.71x) |

## The contract (corelib/IO/SystemNative.Process.cs)

The framework's Process (Linux and macOS builds) P/Invokes 21 libSystem.Native entry points csharpc's C# contract did not export:
`ForkAndExecProcess`, `WaitPidExitedNoHang`, `WaitIdAnyExitedNoHangNoWait`, `Kill`, `GetSid`, `GetPlatformSignalNumber`,
`GetPlatformSIGSTOP`, `RegisterForSigChld`, `SetDelayedSigChildConsoleConfigurationHandler`, `InitializeTerminalAndSignalHandling`,
`ConfigureTerminalForChildProcess`, `GetPriority`/`SetPriority`, `Access`, `IsATty`, `IsAtomicNonInheritablePipeCreationSupported`,
`SysConf`, `GetGroupList`, `GetPwNamR`, and per OS `SchedGetAffinity`/`SchedSetAffinity`/`GetBootTimeTicks` (Linux) or
`GetRLimit`/`SetRLimit` (macOS). Each is ported from .NET 11's pal_process.c, pal_signal.c, pal_console.c, pal_uid.c, pal_io.c or
pal_time.c, in C#: no new native code and no move of the OS boundary (ADR 0024). macOS's own libraries (`libSystem.dylib`,
`libproc.dylib`) are no longer taken for .NET runtime modules by FrameworkIl.

**Starting a process** is `posix_spawn`, which is .NET's own macOS path. On Linux it is glibc's `clone(CLONE_VM | CLONE_VFORK)` and `execve`,
the same as .NET's vfork path, with the same child set-up:
- every signal with a handler of its own (csharpc's GC signals and PosixSignalRegistration's among them) goes back to `SIG_DFL`;
- the child gets the parent's signal mask;
- the standard handles are dup2'd into place;
- the working directory is set, and a new session is made for `StartDetached`;
- the exec error is reported back, and the failed child is reaped.

What `posix_spawn` cannot do is an explicit `PlatformNotSupportedException` ("ProcessStartInfo.X is not supported by csharpc yet on
Linux/macOS"):
- `UserName` on Unix (setgroups/setgid/setuid between fork and exec);
- `KillOnParentExit` on Linux (`PR_SET_PDEATHSIG`);
- `InheritedHandles` on a glibc older than 2.34.

`StartSuspended` on Linux is ENOTSUP, as .NET's own fork path answers it.

**SIGCHLD** goes through the runtime's signal pipe (src/runtime/signals.c) and its reading thread (corelib/RuntimeSignals.cs), which
calls the framework's callback as pal_signal.c's SignalHandlerLoop does:
- every child is reaped when SIGCHLD was ignored or the process is pid 1;
- otherwise only the framework's children are reaped, so other code's children are left alone.

A SIGCHLD no handler canceled is ignored, as its default disposition says. Before this, PosixSignalRegistration's default action
briefly reset the handler, which could lose a SIGCHLD. No runtime change was needed: the GC already stops threads with signals, so
every blocking call in the runtime retries EINTR.

The terminal entry points do nothing. csharpc's Console changes the terminal's settings only inside ReadKey and restores them before it
returns, and pal_console.c only reconfigures a terminal the process configured.

## Security review

- **Descriptors.** Every descriptor the framework opens carries `FD_CLOEXEC` (it asks for `O_CLOEXEC`; `pipe2` on Linux, `fcntl` on macOS), and only the dup2'd standard handles reach the child.
  - `InheritedHandles` closes every other descriptor ≥ 3 in the child, as .NET's `close_range(CLOEXEC)` does: `posix_spawn_file_actions_addclosefrom_np` on Linux, `POSIX_SPAWN_CLOEXEC_DEFAULT` on macOS.
  - csharpc's copy also used CLOEXEC pipes; nothing more reaches a child now.
- **Arguments.** They are .NET's: `ArgumentList` passes argv as given, and an `Arguments` command line is split by .NET's `ParseArgumentsIntoList`. No shell is involved unless the program is a shell. csharpc's copy refused `Arguments`.
- **Environment.** The child gets exactly `ProcessStartInfo.Environment`, as before.
- **Signals.** The child starts with default dispositions for every signal the parent handles. This matters because csharpc's GC signal handlers must not run in a child, and it is what glibc's `posix_spawn` and .NET's fork path do.
- **Kill of a non-positive id.** `kill(2)` with a non-positive id would signal a process group (`-1`: every process the user may signal). csharpc keeps refusing it, as decided in #102: `SystemNative_Kill` answers EPERM for a non-zero signal to such an id, and `Process.Kill` reports it as .NET reports EPERM, a `Win32Exception` ("Operation not permitted"). Probing with signal 0, `GetProcessById`'s existence check, is passed through. The exception type changed from csharpc's earlier `InvalidOperationException`.

## What stays different
- Windows: flipped to the framework's Windows Process IL over `kernel32.dll`/`advapi32.dll` (#681/#682), with Win32 OS `SafeWaitHandle` bridging (`WaitRegistrations.cs`, `threads.c`), `GCHandleExtensions` (`PinnedGCHandle.cs`), and cross-platform self-spawning regression `1884_process_start_cross_platform` (plus `1651_process_current_properties` unskipped on Windows).
- WASI: no processes, as in .NET there (`ProcessStart.cs` is `#if CSHARPC_TARGET_WASI` only).
- The `PlatformNotSupportedException`s above (`UserName`, `KillOnParentExit`, `InheritedHandles` without glibc 2.34) and the refused
  `Kill` of a non-positive id.
