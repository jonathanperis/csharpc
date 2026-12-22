# Runtime (`csrt`)

**At a Glance:** Every binary links **csrt** (`src/runtime/`, ABI in `csrt.h`), cached as LLVM bitcode (`~/.cache/csharpc/csrt-<hash>.bc`; [02-architecture.md](02-architecture.md#5-link-srccsharpcdrivertoolchaincs)); library code lives in C# corelib and .NET Framework IL ([ADR 0017](adr/0017-runtime-tiers.md), [ADR 0023](adr/0023-framework-il-first.md)).

> After editing `src/runtime/*.c`, rebuild `src/Csharpc` (`PreserveNewest` copies sources into `bin/<Config>/net11.0/runtime/`).

## ABI contract

Compiler and `csrt` share exact layouts (`src/runtime/csrt.h`, `TypeMapper.cs`, `ModuleCodeGen.cs`):

```c
struct csrt_MethodTable {          // 40 B on 64-bit (ptr on wasm32)
    const csrt_MethodTable* base;  // null for System.Object & ifaces
    const char* name;              // CLR UTF-8 name / pool ref
    uint32_t instance_size;        // bytes including header
    uint32_t flags;                // abstract, iface, no-refs, array
    const csrt_InterfaceMapEntry* interfaces; // { iface MT, slots }[]
    uint32_t interface_count, reserved;       // rank or 1-D elem size
    // void* vtable[] at +40: ToString, Equals, GetHashCode
};
object: { mt; fields... }
string: { mt; i32 len; u16 ch[]; }
T[]:    { mt; i64 len; T data[]; }              // data @ +16
T[,]:   { mt; total; lengths[rank]; T data[]; } // row-major
```

`csrt_Object_MT`, `csrt_String_MT`, and `csrt_Array_MT` provide slots `0..2` for uniform `csrt_object_to_string`; array MTs append element MTs for covariance checks.

| `src/runtime/` File(s) | Role |
|---|---|
| `csrt.c`, `type.c`, `delegates.c`, `records.c`, `strings.c`, `span.c` | Init/shutdown, argv, allocation, casts/iface lookup, `System.Type` tables, delegates, record/span glue |
| `gc.c` | Conservative GC, size classes, weak refs/ephemerons, finalizers, ObjC tracking, nursery & concurrent marker ([GC](#gc)) |
| `eh.c` | Itanium personality, `when` filters, stack traces, `Parallel` worker trap |
| `threads.c`, `async.c`, `signals.c`, `iocp.c`, `events.c` | Threads, `Monitor`/`Lock`, `EventMultiWaiter`, `Parallel` ([14-threading.md](14-threading.md)); tasks/timers ([10-async.md](10-async.md)); signals; Windows IOCP; EventPipe (`-DCSRT_RUNTIME_EVENTS`) |
| `console.c`, `pinvoke.c`, `bclmisc.c`, `{decimal,datetime,int128}.c` | Console, `dlopen`/Win32 P/Invoke + last error, `Array` sort, boxed value-type MTs & clocks |
| `win32.c`, `wasi.c`, `windows-shims/`, `globalization/` | MinGW/WASI pthread shims, `msvc_compat.c`, headerless ICU shim ([19-globalization.md](19-globalization.md)) |

### Number formatting and parsing

Integer, `Int128`/`UInt128`, `float`/`double`/`Half`, and `decimal` formatting/parsing run from .NET's `System.Number` IL (`upstream-types/System.Globalization.txt`, bridged by `corelib/NumberUpstream.cs`) using `NumberFormatInfo` ([19-globalization.md](19-globalization.md)); `corelib/Number.Parsing.cs` retains `decimal`<->`double`/`Math.Round`/`Int128` glue.

### Exceptions and stack traces

Itanium unwinding uses `csrt_personality` ([ADR 0005](adr/0005-exceptions.md); `csrt_pending_exception` on wasm32 per [ADR 0011](adr/0011-wasm32.md)). Uncaught exceptions run `finally`, flush stdout, print `Unhandled exception. <ToString()>`, and abort (`134` Unix; `0xE0434352` Windows, `0xC0000005` on null deref). Two-pass `when` filters compile separately over a per-try frame record (`eh.c`, `FunctionCodeGen.Filters.cs`). Stack traces ([ADR 0012](adr/0012-stack-traces.md)) record `{ tag | flags | method[, file, line] }` descriptors when enabled/observed (`CoreIntrinsics.LibraryFrames`, `CSLLVM0006`; `[StackTraceHidden]`/`AggressiveInlining` elided).

## The C / C# boundary

```text
User code (C#)
  -> .NET Framework IL (CsharpcUpstream.dll + shared framework)
  -> C# corelib (src/Csharpc/corelib/: contracts, metadata, OS shims)
  -> csrt (C11, src/runtime/: GC, EH, threads, async core, IOCP, ABI)
```

- **Resolution:** `Intrinsics.cs` -> corelib shadow ([12-corelib.md](12-corelib.md)) -> Framework IL ([ADR 0023](adr/0023-framework-il-first.md)) -> `CSLLVM0002` (`CoreLibRuntime.cs` maps migrated `csrt_*`).
- **C <-> C#:** `[RuntimeExport("csrt_x", "trigger")]` exposes C# helpers to C (weak fallbacks if unreached); corelib calls C via `CoreIntrinsics`/mapped BCL calls.

## Platforms

Platform code isolates behind `__ANDROID__`, `__APPLE__`, `_WIN32`, and `__wasi__` (`win32.c`: pthreads over SRW/CV/`_beginthreadex`; `wasi.c`: single-thread stubs); corelib OS constants use `CSHARPC_TARGET_*` ([16-interop-io.md](16-interop-io.md#systemio)).

| Concern | Linux (glibc) / Android (Bionic) | macOS (arm64) | Windows (x64 MinGW) | WASI (wasm32) |
|---|---|---|---|---|
| **Static / TLS roots** | `PT_LOAD` minus `RELRO` / `PT_TLS` | `LC_SEGMENT_64` (`dladdr`) / TLV | Writable PE (`GetModuleHandleExW`) / TEB | `__global_base..__data_end` / globals |
| **Heap / Stack** | `mmap`+trim / `__libc_stack_end`, `pthread_getattr_np` | `mmap`+trim / `pthread_get_stackaddr_np` | `VirtualAlloc` / `GetCurrentThreadStackLimits` | `aligned_alloc` / linear stack + `RootSpilling` |
| **STW / Waits** | `SIGPWR`/`SIGXCPU` / `CLOCK_MONOTONIC` | `SIGUSR1`/`SIGXCPU` / relative `timedwait` | `SuspendThread`+`GetThreadContext` / SRW | Single thread / deadline or deadlock abort |
| **EH / Abort** | `libgcc_s` / `abort()` (`134`) | `libSystem` / `abort()` (`134`) | libunwind over SEH `.pdata` / `0xE0434352` | `csrt_pending_exception` / trap (`134`) |
| **P/Invoke & ICU** | `.so` probe / `libicuuc.so.NN` (`LC_ALL`) | `.dylib` / `libicucore.dylib` (`CFLocale`) | `LoadLibraryExW` / `icu.dll` (`GetLocaleInfoEx`) | Static wasi-libc / invariant mode |

- **Android (`aarch64-linux-android` / `x86_64-linux-android`):** Reuses Linux ELF/POSIX paths (NDK / Bionic libc); `__ANDROID__` selects `arc4random_buf` (`strings.c`) and `TARGET_ANDROID` (`globalization/config.h`). Linker/API flags: [02-architecture.md](02-architecture.md#5-link-srccsharpcdrivertoolchaincs).
- **Windows:** `_gnu_exception_handler` resumes SEH so `finally` runs; `eh.c` supplies `csrt_trap_save`/`restore` asm; `win32.c` supplies `roundeven`; `msvc_compat.c` links only with Windows shims ([16-interop-io.md](16-interop-io.md#binding)).

### WebAssembly (`wasm32-wasip1`)

See [ADR 0011](adr/0011-wasm32.md). `ExceptionLowering`/`RootSpilling` rewrite IR (`CSRT_GC_STRESS=N` checks roots). `Thread.Start` throws `PlatformNotSupportedException`, `ProcessorCount = 1`, waits drain `Task.Run`/timers (unresolvable infinite waits abort `134`), WASI supplies `$PWD`/clocks/`random_get` (`ProcessId = 42`, `MachineName = "localhost"`, exit `<= 125`), and `--framework-native-path` links static shims (`tests/framework-native.sh`). Run: `tests/wasm-run.sh` (`wasmtime run --dir=. program.wasm`).

## Native hosting

NativeAOT-compatible (`tests/hosting.sh`): `--nativelib` (`Shared`/`.a`/`.lib`), `--splitinit` (`__managed__Main`), `--generateunmanagedentrypoints:<asm>[,HIDDEN]`, `--exportsfile:<file>`, `--export-unmanaged-entrypoints`. Static non-generic `[UnmanagedCallersOnly(EntryPoint)]` exports (`ModuleCodeGen.NativeCalls.cs`, `CSLLVM0011`) call `csrt_init_once` and attach foreign threads (`csrt_gc_attach_native_thread`). WASI `NativeLib`/`--splitinit` and `libxamarin-dotnet-nativeaot.a` are unsupported.

### Module initializers

`<Module>..cctor` (`[ModuleInitializer]`) runs eagerly before `Main` (`ModuleCodeGen.ModuleInitializers.cs`) in BFS dependency order (IL first, source next; framework IL/corelib excluded), including inlined assemblies.

## GC

`src/runtime/gc.c` is a conservative, non-moving, stop-the-world mark-sweep collector:

- **30 size classes (`16 B`–`65,552 B`):** Small objects (`<= LARGE_LIMIT`) allocate lock-free from per-thread `tl_cache` bitmap words in 256 KiB chunks (16-B aligned above 4 KiB). Larger objects live in a sorted table (`calloc` >= 128 KiB; `mallopt` < 32 MiB on glibc, bounded zeroed cache elsewhere).
- **Roots & triggers:** Scans writable data, stacks (`setjmp`/`GetThreadContext`), and TLS (`tl_cache` excluded); `CSRT_MT_NO_REFERENCES` skips strings/primitive arrays. Major trigger floor `MIN_TRIGGER` is `32 MiB` (multithreaded floor capped at `2x` live heap); a `500 ms` idle trimmer returns pages (`madvise`/`MADV_FREE_REUSABLE`/decommit) + `malloc_trim` when allocation `< 1 MiB/period`.
- **Opt-in modes:** `--gc-nursery` (`CSHARPC_GC_NURSERY=1`, disable `CSRT_GC_NURSERY=0`; [ADR 0004](adr/0004-memory-management.md)) enables 512-B card barriers, `csrt.root` elision (`NurseryBarrierElision.cs`), sticky-mark young chunks, adaptive `16 MiB` (`8 MiB` wasm32, `CSRT_GC_NURSERY_MB`) minor trigger (major after `32` minors or `2x` old-gen growth), and `GC.Collect(0)` minor collections. `--gc-concurrent` enables mostly-concurrent marking ([ADR 0020](adr/0020-concurrent-marking.md)).

### Finalizers

`~T()` / `Finalize` types allocate via `csrt_alloc_finalizable`, registering a derived-first thunk (`ModuleCodeGen.Finalizers.cs`, [ADR 0021](adr/0021-finalizers.md)). Unreachable objects queue on a dedicated thread (or `GC.WaitForPendingFinalizers` on WASI; none run at exit; escaping exceptions abort). `SuppressFinalize`/`ReRegisterForFinalize` update the registry.

### Objective-C reference tracking

On macOS (`corelib/ObjectiveCMarshal.cs`), `[ObjectiveCTrackedType]` + finalizer types (`CSRT_MT_TRACKED_REFERENCE`) use tagged native memory and weak resurrection handles polled via `isReferenced` during STW GC (`trackedObjectEnteredFinalization` pre-finalization; `SetMessageSendCallback`/`SetMessageSendPendingException` wrap `objc_msgSend*`).

### Weak references and ephemerons

`WeakReference[<T>]`, weak `GCHandle`, and `ConditionalWeakTable` (`corelib/WeakReferences.cs`) use off-heap slots in `gc.c` (`WeakTrackResurrection` clears post-finalization; slots free when owners die).
