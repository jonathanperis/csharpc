# 04 — Runtime (`csrt`)

**At a Glance:** Every binary links **csrt** (`src/runtime/`, ABI in `csrt.h`), compiled on demand and cached as LLVM bitcode (`~/.cache/csharpc/csrt-<hash>.bc`; [02-architecture.md](02-architecture.md#5-link-srccsharpcdrivertoolchaincs)), while library logic lives in C# corelib and .NET Framework IL ([ADR 0007](adr/0007-runtime-in-c-first.md), [ADR 0008](adr/0008-runtime-in-csharp.md)).

> **Note:** `src/runtime/` is copied into `src/Csharpc/bin/<Config>/net11.0/runtime/` at build time (`PreserveNewest`). After editing `src/runtime/*.c`, rebuild `src/Csharpc` (for example `dotnet build src/Csharpc -c Release`) before compiling test programs so the compiler picks up the updated runtime sources.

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

`csrt_Object_MT`, `csrt_String_MT`, and `csrt_Array_MT` provide slots `0..2` so `csrt_object_to_string` dispatches uniformly. Array MTs append element MTs for covariance checks.

| `src/runtime/` File(s) | Role |
|---|---|
| `csrt.c`, `type.c`, `delegates.c`, `records.c`, `strings.c`, `span.c` | Startup (`csrt_init`/`shutdown`), argv, allocation, casts/iface lookup, `System.Type` over compile-time tables, delegates, record/span glue |
| `gc.c` | Conservative GC, size classes, weak refs/ephemerons, finalizers, ObjC tracking, nursery & concurrent marker ([GC](#gc)) |
| `eh.c` | Itanium personality, `when` filters, stack-trace capture/formatting, `Parallel` worker trap |
| `threads.c`, `async.c`, `signals.c`, `iocp.c`, `events.c` | Threads, `Monitor`/`Lock`, `EventMultiWaiter`, `Parallel` pool ([14-threading.md](14-threading.md)); tasks/timers ([10-async.md](10-async.md)); signals; Windows IOCP; EventPipe (`-DCSRT_RUNTIME_EVENTS`) |
| `console.c`, `pinvoke.c`, `bclmisc.c`, `{decimal,datetime,int128}.c` | Console, `dlopen`/Win32 P/Invoke + last error, `Array` sort, boxed value-type MTs & clocks |
| `win32.c`, `wasi.c`, `windows-shims/`, `globalization/` | MinGW/WASI pthread shims, Windows MSVC shim compat (`msvc_compat.c`), headerless ICU shim ([19-globalization.md](19-globalization.md)) |

### Number formatting and parsing

Integer, `Int128`/`UInt128`, `float`/`double`/`Half`, and `decimal` formatting/parsing execute directly from .NET's `System.Number` IL (`upstream-types/System.Globalization.txt`, bridged by `corelib/NumberUpstream.cs` — Dragonbox/Grisu/Ryu + Eisel-Lemire) using `NumberFormatInfo` ([19-globalization.md](19-globalization.md)); `corelib/Number.Parsing.cs` retains only `decimal`<->`double`/`Math.Round`/`Int128` glue (`tests/samples/162_number_format`, `163_number_parse`).

### Exceptions and stack traces

Zero-cost Itanium unwinding via `csrt_personality` ([ADR 0005](adr/0005-exceptions.md); explicit `csrt_pending_exception` checks on wasm32 per [ADR 0011](adr/0011-wasm32.md)). Unhandled exceptions run `finally` blocks, flush stdout, print `Unhandled exception. <ToString()>`, and abort (`134` Unix; `0xE0434352` Windows, or `0xC0000005` on null deref). Two-pass `when` filters compile as separate functions reading a linked per-try frame record (`eh.c`, `FunctionCodeGen.Filters.cs`; zero cost when unused). Stack traces ([ADR 0012](adr/0012-stack-traces.md)) collect `{ tag | flags | method[, file, line] }` descriptors during search (`--stack-traces` or when observed), using Roslyn PDBs, IL metadata, and `CoreIntrinsics.LibraryFrames` (`CSLLVM0006` warning; `[StackTraceHidden]`/`AggressiveInlining` elided).

## The C / C# boundary

```text
+-------------------------------------------------------------------+
| User code (C#)                                                    |
+-------------------------------------------------------------------+
| .NET Framework IL (CsharpcUpstream.dll + shared framework)        |
| -> collections, LINQ, System.Number, ICU, Regex, JSON, IO, Net    |
+-------------------------------------------------------------------+
| C# corelib (src/Csharpc/corelib/: contracts, metadata, OS shims)  |
+-------------------------------------------------------------------+
| csrt (C11, src/runtime/: GC, EH, threads, async core, IOCP, ABI)  |
+-------------------------------------------------------------------+
```

- **Resolution priority:** `Intrinsics.cs` -> C# corelib shadow ([12-corelib.md](12-corelib.md)) -> Framework IL (`CsharpcUpstream.dll` / `FrameworkIl`; [ADR 0023](adr/0023-framework-il-first.md)) -> `CSLLVM0002` (`CoreLibRuntime.cs` redirects migrated `csrt_*` names).
- **C <-> C# calls:** `[RuntimeExport("csrt_x", "trigger")]` exposes C# helpers to C (with weak fallbacks in `csrt` when unreached); corelib calls C via `CoreIntrinsics` or mapped BCL calls.

## Platforms

Platform differences isolate behind `__APPLE__`, `_WIN32`, and `__wasi__` (`win32.c` implements pthreads over SRW/CV/`_beginthreadex`; `wasi.c` provides single-thread stubs), while corelib OS constants select via `CSHARPC_TARGET_*` ([16-interop-io.md](16-interop-io.md#systemio)).

| Concern | Linux (glibc) | macOS (arm64) | Windows (x64 MinGW) | WASI (wasm32) |
|---|---|---|---|---|
| **Static / TLS roots** | `PT_LOAD` minus `RELRO` / `PT_TLS` | `LC_SEGMENT_64` via `dladdr` / TLV block | Writable PE sections via `GetModuleHandleExW` / `TEB` TLS | `__global_base..__data_end` / globals |
| **Heap / Stack** | `mmap`+trim / `__libc_stack_end`, `pthread_getattr_np` | `mmap`+trim / `pthread_get_stackaddr_np` | `VirtualAlloc` / `GetCurrentThreadStackLimits` | `aligned_alloc` / linear stack + `RootSpilling` |
| **STW / Waits** | `SIGPWR`/`SIGXCPU` / `CLOCK_MONOTONIC` | `SIGUSR1`/`SIGXCPU` / relative `timedwait` | `SuspendThread`+`GetThreadContext` / SRW | Single thread / deadline or deadlock abort |
| **EH / Abort** | `libgcc_s` / `abort()` (`134`) | `libSystem` / `abort()` (`134`) | libunwind over SEH `.pdata` / `0xE0434352` | `csrt_pending_exception` / trap (`134`) |
| **P/Invoke & ICU** | `.so` probe / `libicuuc.so.NN` (`LC_ALL`) | `.dylib` / `libicucore.dylib` (`CFLocale`) | `LoadLibraryExW` / `icu.dll` (`GetLocaleInfoEx`) | Static wasi-libc / invariant mode |

On Windows, `_gnu_exception_handler` resumes uncaught SEH exceptions so forced `finally` runs before exit, `eh.c` supplies custom `csrt_trap_save`/`restore` asm for `Parallel` traps (MinGW `longjmp` unwinds SEH and `__builtin_longjmp` shifts RBP), `win32.c` supplies `roundeven`, and `msvc_compat.c` links only with Windows native shims ([16-interop-io.md](16-interop-io.md#binding)).

### WebAssembly (`wasm32-wasip1`)

See [ADR 0011](adr/0011-wasm32.md). `ExceptionLowering` and `RootSpilling` rewrite IR (`CSRT_GC_STRESS=N` checks root coverage). `Thread.Start` throws `PlatformNotSupportedException`, `ProcessorCount = 1`, blocking waits drain `Task.Run`/timers (infinite unresolvable waits abort with `134`), WASI provides preopened dirs (`$PWD`)/clocks/`random_get` (`ProcessId = 42`, `MachineName = "localhost"`, exit codes `<= 125`), and `--framework-native-path <dir>` links static WASI shims (`tests/framework-native.sh`). Run via `wasmtime run --dir=. program.wasm` (`tests/wasm-run.sh`; hello ~51 KiB at `-O2`, budget `52,224 B`; benchmarks `fib`/`binarytrees`/`fannkuchredux`/`nbody` run `132/437/487/1102 ms` vs `92/336/394/904 ms` native).

## Native hosting

Matches NativeAOT options (`tests/hosting.sh`): `--nativelib` (`NativeLib=Shared` -> `.so`/`.dylib`/`.dll`, or `Static` -> `.a`/`.lib`), `--splitinit` (`CustomNativeMain` -> `__managed__Main`), `--generateunmanagedentrypoints:<asm>[,HIDDEN]`, and `--exportsfile:<file>` / `--export-unmanaged-entrypoints`. Static, non-generic `[UnmanagedCallersOnly(EntryPoint)]` exports (`ModuleCodeGen.NativeCalls.cs`; errors are `CSLLVM0011`) call `csharpc.runtime.init` (`csrt_init_once`) and auto-attach foreign threads (`csrt_gc_attach_native_thread`). WASI `NativeLib`/`--splitinit` and `libxamarin-dotnet-nativeaot.a` are not supported yet.

### Module initializers

Every `<Module>..cctor` (`[ModuleInitializer]`) runs eagerly before `Main` (`ModuleCodeGen.ModuleInitializers.cs`) in breadth-first dependency order (IL assemblies first, source projects next; framework IL/corelib excluded). Unlike NativeAOT, inlined assemblies still run their module constructor.

## GC

`src/runtime/gc.c` is a conservative, non-moving, stop-the-world mark-sweep collector:

- **Allocator & 30 size classes (`16 B`–`65,552 B`):** Small objects (`<= 65,552 B`, `LARGE_LIMIT`) allocate lock-free from per-thread `tl_cache` bitmap words inside 256 KiB chunks (16-B aligned above 4 KiB so 4–64 KiB `byte[]` slabs hit exact classes). Objects `> 65,552 B` live in a sorted large table (`calloc` >= 128 KiB; `mallopt` < 32 MiB on glibc, bounded zeroed cache elsewhere).
- **Roots & triggers:** Scans writable data, stacks (`setjmp`/`GetThreadContext`), and TLS (`tl_cache` excluded); `CSRT_MT_NO_REFERENCES` skips strings/primitive arrays. Major trigger floor `MIN_TRIGGER` is `32 MiB` (multithreaded floor capped at `2x` live heap); a `500 ms` idle trimmer returns unused pages (`madvise`/`MADV_FREE_REUSABLE`/decommit) + `malloc_trim` when allocation `< 1 MiB/period`.
- **Opt-in modes:** `--gc-nursery` (`CSHARPC_GC_NURSERY=1`, disable `CSRT_GC_NURSERY=0`; [ADR 0004](adr/0004-memory-management.md)) enables 512-B card write barriers, `csrt.root` elision (`NurseryBarrierElision.cs`), sticky-mark young chunks, adaptive `16 MiB` (`8 MiB` wasm32, `CSRT_GC_NURSERY_MB`) minor trigger (`major` after `32` minors or `2x` old-gen growth), and `GC.Collect(0)` minor collections (`GC.Collect(gen > 0)` runs major; `CollectionCount(0)` counts both). `--gc-concurrent` enables mostly-concurrent marking ([ADR 0020](adr/0020-concurrent-marking.md)).

### Finalizers

`~T()` / `Finalize` classes allocate via `csrt_alloc_finalizable`, registering a derived-first thunk (`ModuleCodeGen.Finalizers.cs`, [ADR 0021](adr/0021-finalizers.md)). Unreachable objects move to a marked finalization queue run on a dedicated thread (or `GC.WaitForPendingFinalizers` on WASI; none run at exit; escaping exceptions abort). `SuppressFinalize`/`ReRegisterForFinalize` update the registry.

### Objective-C reference tracking

On macOS (`corelib/ObjectiveCMarshal.cs`), `[ObjectiveCTrackedType]` + finalizer types (`CSRT_MT_TRACKED_REFERENCE`) use tagged native memory and weak resurrection handles polled via `isReferenced` during STW GC (`trackedObjectEnteredFinalization` before finalization; `SetMessageSendCallback`/`SetMessageSendPendingException` wrap `objc_msgSend*`).

### Weak references and ephemerons

`WeakReference[<T>]`, weak `GCHandle`, and `ConditionalWeakTable` (`corelib/WeakReferences.cs`) use off-heap weak/ephemeron slots in `gc.c` (`WeakTrackResurrection` clears post-finalization; slots free when their owner dies).
