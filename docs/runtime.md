# Runtime (`csrt`)

Every compiled binary links **csrt** (`src/runtime/`), the C11 runtime whose ABI is defined in `csrt.h`. The toolchain caches it as LLVM bitcode at `~/.cache/csharpc/csrt-<hash>.bc` ([architecture.md](architecture.md#5-link-srccsharpcdrivertoolchaincs)). Higher-level library code lives in the C# corelib and in .NET Framework IL ([ADR 0017](adr/0017-runtime-tiers.md), [ADR 0023](adr/0023-framework-il-first.md)).

> After editing files under `src/runtime/`, rebuild `src/Csharpc`. `PreserveNewest` copies the C sources into `bin/<Config>/net11.0/runtime/`.

## ABI contract

The compiler and `csrt` share exact memory layouts across `src/runtime/csrt.h`, `TypeMapper.cs`, and `ModuleCodeGen.cs`:

```c
struct csrt_MethodTable {          // 40 B on 64-bit (ptr-sized on wasm32)
    const csrt_MethodTable* base;  // null for System.Object & interfaces
    const char* name;              // CLR UTF-8 name / pool ref
    uint32_t instance_size;        // bytes including header
    uint32_t flags;                // abstract, iface, no-refs, array
    const csrt_InterfaceMapEntry* interfaces; // { iface MT, slots }[]
    uint32_t interface_count, reserved;       // rank, 1-D elem size, or CSRT_MT_REF_BITMAP
    // void* vtable[] at +40: ToString, Equals, GetHashCode
};
object: { mt; fields... }
string: { mt; i32 len; u16 ch[]; }
T[]:    { mt; i64 len; T data[]; }              // data @ +16
T[,]:   { mt; total; lengths[rank]; T data[]; } // row-major
```

`csrt_Object_MT`, `csrt_String_MT`, and `csrt_Array_MT` populate vtable slots `0..2` so `csrt_object_to_string` works uniformly on every object. Array method tables append their element method table for covariance checks.

| `src/runtime/` File(s) | Role |
|---|---|
| `csrt.c`, `type.c`, `delegates.c`, `records.c`, `strings.c`, `span.c` | Init/shutdown, `argv`, allocation, casts and interface lookup, `System.Type` tables, delegates, record and span glue |
| `gc.c` | Conservative GC, size classes, weak references and ephemerons, finalizers, `NoGCRegion`, ObjC tracking, Android `JavaMarshal` cross-reference tracking, nursery, and concurrent marker ([GC](#gc)) |
| `eh.c` | Itanium personality routine, `when` filters, stack traces, and the `Parallel` worker trap |
| `threads.c`, `async.c`, `signals.c`, `iocp.c`, `events.c` | Threads, `Monitor`/`Lock`, `EventMultiWaiter`, and `Parallel` ([threading.md](threading.md)); tasks and timers ([async.md](async.md)); signals; Windows IOCP; EventPipe (`-DCSRT_RUNTIME_EVENTS`) |
| `console.c`, `pinvoke.c`, `bclmisc.c` | Console I/O, `dlopen`/Win32 P/Invoke and last-error tracking, `Array` sort helpers |
| `decimal.c`, `datetime.c`, `int128.c` | Boxed value-type method tables and platform clocks |
| `win32.c`, `wasi.c`, `windows-shims/`, `globalization/` | MinGW and WASI pthread shims, `msvc_compat.c`, and the headerless ICU shim ([globalization.md](globalization.md)) |

### Number formatting and parsing

Formatting and parsing for integers, `Int128`/`UInt128`, `float`, `double`, `Half`, and `decimal` run from .NET's `System.Number` IL (`upstream-types/System.Globalization.txt`), bridged by `corelib/NumberUpstream.cs` using `NumberFormatInfo` ([globalization.md](globalization.md)). `corelib/Number.Parsing.cs` retains glue for `decimal`/`double` conversions, `Math.Round`, and `Int128`.

### Exceptions and stack traces

Native targets unwind with Itanium exception handling through `csrt_personality` ([ADR 0005](adr/0005-exceptions.md)). On WebAssembly, `ExnRefLowering` (default on LLVM 20+, `CSRT_WASM_EXNREF`) lowers exceptions onto finalized `exnref` Wasm EH, falling back to `csrt_pending_exception` polling on LLVM 18–19 or when `CSHARPC_WASM_EH=polling` is set ([ADR 0011](adr/0011-wasm32.md)).

When an exception goes uncaught, the runtime runs active `finally` blocks, flushes stdout, prints `Unhandled exception. <ToString()>`, and aborts: exit code `134` on Unix, `0xE0434352` on Windows (and `0xC0000005` on a null dereference).

Two-pass `when` filters compile into separate functions over a per-`try` frame record (`eh.c`, `FunctionCodeGen.Filters.cs`). Stack traces ([ADR 0012](adr/0012-stack-traces.md)) emit `{ tag | flags | method[, file, line] }` descriptors when enabled or observed (`CoreIntrinsics.LibraryFrames`, warning `CSLLVM0006`). Methods marked `[StackTraceHidden]` or `AggressiveInlining` are elided.

## The C / C# boundary

```text
User code (C#)
  -> .NET Framework IL (CsharpcUpstream.dll + shared framework)
  -> C# corelib (src/Csharpc/corelib/: contracts, metadata, OS shims)
  -> csrt (C11, src/runtime/: GC, EH, threads, async core, IOCP, ABI)
```

- **Resolution order:** Calls check `Intrinsics.cs`, then corelib shadows ([corelib.md](corelib.md)), then Framework IL ([ADR 0023](adr/0023-framework-il-first.md)). Missing members fail with `CSLLVM0002`. `CoreLibRuntime.cs` maps `csrt_*` helpers that have migrated to C#.
- **Calling across the boundary:** `[RuntimeExport("csrt_x", "trigger")]` exposes a C# helper to C (with weak fallback stubs if unreachable). The corelib calls back into C via `CoreIntrinsics` or mapped BCL calls.

## Platforms

Platform-specific C code is isolated behind `__ANDROID__`, `__APPLE__`, `_WIN32`, and `__wasi__`. On Windows, `win32.c` implements pthreads over SRW locks, condition variables, and `_beginthreadex`. On WebAssembly, `wasi.c` provides single-threaded stubs. Corelib OS constants switch on `CSHARPC_TARGET_*` macros ([interop-io.md](interop-io.md#systemio)).

| Concern | Linux (glibc) / Android (Bionic) | macOS (arm64) | Windows (x64 MinGW) | WASI (wasm32) |
|---|---|---|---|---|
| **Static / TLS roots** | `PT_LOAD` minus `RELRO` / `PT_TLS` | `LC_SEGMENT_64` (`dladdr`) / TLV | Writable PE (`GetModuleHandleExW`) / TEB | `__global_base..__data_end` / globals |
| **Heap / Stack** | `mmap` + trim / `__libc_stack_end`, `pthread_getattr_np` | `mmap` + trim / `pthread_get_stackaddr_np` | `VirtualAlloc` / `GetCurrentThreadStackLimits` | `aligned_alloc` / linear stack + `RootSpilling` |
| **STW / Waits** | `SIGPWR`/`SIGXCPU` / `CLOCK_MONOTONIC` | `SIGUSR1`/`SIGXCPU` / relative `timedwait` | `SuspendThread` + `GetThreadContext` / SRW | Single thread / deadline or deadlock abort |
| **EH / Abort** | `libgcc_s` / `abort()` (`134`) | `libSystem` / `abort()` (`134`) | libunwind over SEH `.pdata` / `0xE0434352` | `exnref` Wasm EH (polling fallback) / trap (`134`) |
| **P/Invoke & ICU** | `.so` probe / `libicuuc.so.NN` (`LC_ALL`) | `.dylib` / `libicucore.dylib` (`CFLocale`) | `LoadLibraryExW` / `icu.dll` (`GetLocaleInfoEx`) | Static wasi-libc / invariant mode |

- **Android (`aarch64-linux-android`, `x86_64-linux-android`):** Reuses the Linux ELF and POSIX runtime paths on top of the NDK and Bionic libc. `__ANDROID__` selects `arc4random_buf` in `strings.c` (declared in `<stdlib.h>` on every API level), defines `TARGET_ANDROID` in `globalization/config.h`, and enables the `JavaMarshal` cross-reference GC bridge (`tests/android-emulator.sh` exercises both runtime tests and bridge topologies on an API 34 KVM emulator). See [architecture.md](architecture.md#5-link-srccsharpcdrivertoolchaincs) for linker flags and NDK API settings.
- **Windows:** `_gnu_exception_handler` resumes SEH so `finally` blocks run. `eh.c` provides `csrt_trap_save` and `csrt_trap_restore` assembly helpers, `win32.c` supplies `roundeven`, and `msvc_compat.c` links only when Windows native shims are used ([interop-io.md](interop-io.md#binding)).

### WebAssembly (`wasm32-wasip1`, `wasm32-wasip2`)

See [WebAssembly (WASI & Browser)](webassembly.md) for usage and [ADR 0011](adr/0011-wasm32.md) for the full design. `ExnRefLowering` (default on LLVM 20+, with `ExceptionLowering` polling fallback on LLVM 18–19 or `CSHARPC_WASM_EH=polling`) and `RootSpilling` handle exceptions and GC roots without native unwinding or stack scanning (`CSRT_GC_STRESS=N` exercises root tracking).

- `Thread.Start` throws `PlatformNotSupportedException`, and `Environment.ProcessorCount` is `1`.
- Blocking waits drain queued `Task.Run` work and timers; unresolvable infinite waits abort with `134`.
- WASI supplies `$PWD`, clocks, and `random_get`. `ProcessId` reports `42`, `MachineName` reports `"localhost"`, and exit codes must be `<= 125`.
- `--framework-native-path` links static native shims (`tests/framework-native.sh`). Run compiled modules with `tests/wasm-run.sh` (`wasmtime run --dir=. program.wasm`).

## Native hosting

csharpc supports NativeAOT-compatible hosting flags (`tests/hosting.sh`):

- `--nativelib` (`Shared`, `.a`, or `.lib`)
- `--splitinit` (`__managed__Main`)
- `--generateunmanagedentrypoints:<asm>[,HIDDEN]`
- `--exportsfile:<file>`
- `--export-unmanaged-entrypoints`

Static, non-generic `[UnmanagedCallersOnly(EntryPoint)]` methods (`ModuleCodeGen.NativeCalls.cs`, diagnostic `CSLLVM0011`) emit entry wrappers that call `csrt_init_once` and attach foreign threads via `csrt_gc_attach_native_thread`. On WebAssembly, `--nativelib` reactors with `[UnmanagedCallersOnly]` / WIT exports and `--exportsfile` are supported (`tests/wasm-reactor.sh`); WASI `--splitinit` and `libxamarin-dotnet-nativeaot.a` are not supported.

### Module initializers

`<Module>..cctor` methods (including `[ModuleInitializer]`) run eagerly before `Main` (`ModuleCodeGen.ModuleInitializers.cs`). They execute in BFS dependency order (IL assemblies first, then source), including inlined assemblies. Framework IL and corelib initializers are excluded.

## GC

`src/runtime/gc.c` is a conservative, non-moving, stop-the-world mark-sweep collector.

- **Size classes and large objects:** Small objects up to `LARGE_LIMIT` fall into 30 size classes (`16 B` to `65,552 B`). Threads allocate lock-free from per-thread `tl_cache` bitmap words carved out of 256 KiB chunks (16-byte aligned above 4 KiB). Larger objects are tracked in a sorted table, allocated with `calloc` at `>= 128 KiB` (`mallopt` below 32 MiB on glibc, or a bounded zeroed cache elsewhere).
- **Roots and triggers:** Marking scans writable data segments, thread stacks (`setjmp` or `GetThreadContext`), and TLS (excluding `tl_cache`). Native pthread targets enable the atomic-bitmap work-stealing parallel marker by default (auto-engaging on larger marks). Types marked `CSRT_MT_NO_REFERENCES`, such as strings and primitive arrays, are never scanned; non-array reference+scalar types set `CSRT_MT_REF_BITMAP` in `reserved` to skip scalar words, and 1D reference arrays bound scanning to live elements ([ADR 0029](adr/0029-precise-methodtable-bitmaps.md)). Reflection metadata packs `TypeInfo` `names`/`lazy_names` with DEFLATE and places metadata `MethodTable`s in `.rodata` with zero relocations ([ADR 0018](adr/0018-reflection-metadata.md)). 64-bit native targets reserve a `64 GiB` virtual arena (halving down to `1 GiB` if unavailable); on Linux, 2 MiB-aligned arena chunks advise `MADV_HUGEPAGE` when supported. The major collection floor `MIN_TRIGGER` is `32 MiB` (capped at `2×` live heap in multithreaded runs), with warm/released chunk splitting and a multi-GiB growth taper (`200%` below `128 MiB`, `150%` at `128–255 MiB`, `100%` at `256 MiB–2 GiB`, `75%` at `2–4 GiB`, and `50%` at `4+ GiB`). `GC.GetAllocatedBytesForCurrentThread()` reports per-thread allocations. A `500 ms` idle trimmer returns unused pages (`madvise`, `MADV_FREE_REUSABLE`, or decommit) and calls `malloc_trim` when allocation drops below `1 MiB` per period.
- **Opt-in modes:**
  - `--gc-nursery` (or `CSHARPC_GC_NURSERY=1`; override at runtime with `CSRT_GC_NURSERY=0`) enables the generational nursery ([ADR 0004](adr/0004-memory-management.md)). It adds 512-byte card barriers with `csrt.root` elision (`NurseryBarrierElision.cs`), sticky-mark young chunks, an adaptive minor trigger (`16 MiB` native, `8 MiB` wasm32, configurable via `CSRT_GC_NURSERY_MB`), major collection after `32` minors or `2×` old-gen growth (tapered above `1 GiB`), and minor `GC.Collect(0)`.
  - `--gc-concurrent` enables mostly-concurrent marking on both single-threaded and multithreaded multi-core native programs ([ADR 0020](adr/0020-concurrent-marking.md)).
  - `GC.TryStartNoGCRegion` / `GC.EndNoGCRegion` suppress automatic collections while active (`GC.RegisterNoGCRegionCallback` remains an explicit `CSLLVM0002` diagnostic).

### Finalizers

Types defining `~T()` or overriding `Finalize` allocate through `csrt_alloc_finalizable`, registering a derived-first finalizer thunk (`ModuleCodeGen.Finalizers.cs`, [ADR 0021](adr/0021-finalizers.md)). Unreachable finalizable objects queue onto a dedicated finalizer thread (on WASI, they run during `GC.WaitForPendingFinalizers`). Finalizers do not run at process exit, and an exception escaping a finalizer aborts the process. `SuppressFinalize` and `ReRegisterForFinalize` update the registry directly.

### Objective-C reference tracking

On macOS (`corelib/ObjectiveCMarshal.cs`), types marked `[ObjectiveCTrackedType]` with finalizers carry `CSRT_MT_TRACKED_REFERENCE`. They allocate in tagged native memory and register weak resurrection handles polled via `isReferenced` during stop-the-world GC. `trackedObjectEnteredFinalization` fires before finalization. `SetMessageSendCallback` and `SetMessageSendPendingException` wrap `objc_msgSend*` calls.

### Java reference tracking (Android)

On Android (`CSHARPC_TARGET_ANDROID` / `__ANDROID__`), `corelib/JavaMarshal.cs` and upstream-sliced `ComponentCrossReference`, `StronglyConnectedComponent`, and `MarkCrossReferencesArgs` (`upstream-types/System.Runtime.InteropServices.Java.txt`) implement `.NET 11`'s `JavaMarshal` protocol. Cross-reference `GCHandle` entries (`RuntimeServices.cs`) never wait on the GC bridge when reading `GCHandle.Target` (matching `.NET 11` so `Mono.Android` cannot deadlock under `BridgeLock`); `WeakReference` and `WeakReference<T>` wait through `csrt_weak_target_bridge_wait`. In `gc.c` (compiled only under `__ANDROID__`, zero bytes on non-Android), Tarjan SCC decomposition with heavy-bridgeless-SCC contraction emits a single-block `mmap`-packed `MarkCrossReferencesArgs` payload during `.NET 11`'s post-drain mark phase (`fin_mark_queued -> objc_process -> weak_mark_ephemerons -> java_process -> weak_process -> finalize_process -> weak_mark_ephemerons -> weak_process_long`). Off Android, `JavaMarshal` throws `PlatformNotSupportedException`.

### Weak references and ephemerons

`WeakReference`, `WeakReference<T>`, weak `GCHandle`, and `ConditionalWeakTable` (`corelib/WeakReferences.cs`) are backed by off-heap slots in `gc.c`. `WeakTrackResurrection` clears only after finalization completes. Slots are reclaimed automatically when their owning objects die.
