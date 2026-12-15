# 04 — Runtime (`csrt`)

**At a Glance:** Every compiled binary links **csrt**, the C11 runtime in `src/runtime/` (`csrt.h` defines the shared ABI), compiled on demand and cached as LLVM bitcode (`csrt-<hash>.bc`) under `~/.cache/csharpc/` ([02-architecture.md](02-architecture.md#5-link-srccsharpcdrivertoolchaincs)). High-level BCL logic lives in C# corelib and .NET Framework IL ([ADR 0007](adr/0007-runtime-in-c-first.md), [ADR 0008](adr/0008-runtime-in-csharp.md)).

| Layer | Where | Owns |
|---|---|---|
| **Framework IL** | `CsharpcUpstream.dll` + shared framework | Collections, LINQ, `System.Number`, globalization, Regex, JSON, IO, sockets, HTTP, crypto |
| **C# Corelib** | `src/Csharpc/corelib/` | `UpstreamSupport` contracts, reflection metadata, OS interop shims, `DecimalOps`, `DateTimeOps` |
| **Native Runtime (`csrt`)** | `src/runtime/*.c`, `csrt.h` | GC/allocator, EH unwinding, threads/sync, async scheduler core, IOCP, ICU shim, type ABI |

## ABI contract

The compiler and `csrt` share exact object and method-table layouts (`src/runtime/csrt.h`, `TypeMapper.cs`, `ModuleCodeGen.cs`):

```c
struct csrt_MethodTable {          // 40 B on 64-bit (ptr on wasm32)
    const csrt_MethodTable* base;  // null for System.Object & ifaces
    const char* name;              // CLR UTF-8 name / pool ref
    uint32_t instance_size;        // bytes including header
    uint32_t flags;                // abstract, iface, no-refs, array
    const csrt_InterfaceMapEntry* interfaces; // { iface MT, slots }[]
    uint32_t interface_count;
    uint32_t reserved;             // rank (rect) or elem size (1-D)
    // void* vtable[] follows at +40: ToString, Equals, GetHashCode
};

object : { const csrt_MethodTable* mt; fields... }
string : { const csrt_MethodTable* mt; int32_t len; uint16_t ch[]; }
T[]    : { const csrt_MethodTable* mt; int64_t len; T data[]; } // +16
T[,]   : { mt; int64_t total; int64_t lengths[rank]; T data[]; }
```

Built-in tables (`csrt_Object_MT`, `csrt_String_MT`, `csrt_Array_MT`) include three vtable slots so `csrt_object_to_string` dispatches slot 0 uniformly. Array method tables append the element type's MT for covariance checks; compiler-emitted classes emit `internal` constant tables chaining back to `csrt_Object_MT`.

## What `csrt` contains

| File(s) | Role |
|---|---|
| `csrt.c`, `type.c`, `delegates.c`, `records.c`, `strings.c`, `span.c` | `csrt_init`/`csrt_shutdown`, argv, allocation entry points, casts/interface lookup, `System.Type` over compile-time metadata, delegates, record/tuple helpers, span primitives |
| `gc.c` | Conservative mark-sweep GC, size-classed chunks, weak refs/ephemerons, finalizers, Objective-C tracking, opt-in nursery & concurrent marker ([GC](#gc)) |
| `eh.c` | Itanium personality routine, `when` filters, stack-trace capture/formatting, pool-worker exception trap |
| `threads.c`, `async.c`, `signals.c`, `iocp.c`, `events.c` | OS threads, `Monitor`/`Lock`, `EventMultiWaiter`, `Parallel` pool ([14-threading.md](14-threading.md)); tasks, thread-pool scheduler, timers, iterators ([10-async.md](10-async.md)); signals; Windows IOCP; EventPipe (`-DCSRT_RUNTIME_EVENTS`) |
| `console.c`, `pinvoke.c`, `bclmisc.c` | Console I/O & stderr, `dlopen`/Win32 P/Invoke resolution + last-error capture, `Array`/`Convert` helpers |
| `decimal.c`, `datetime.c`, `int128.c` | Boxed value-type method tables and OS clocks (arithmetic lives in C# / CoreLib IL) |
| `win32.c`, `wasi.c`, `windows-shims/` | MinGW pthread subset over SRW/CV, WASI single-thread shims, MSVC compat symbols for Windows native shims |
| `globalization/` | Headerless `System.Globalization.Native` ICU shim ([19-globalization.md](19-globalization.md)) |

### Number formatting and parsing

Formatting and parsing for integers, `Int128`/`UInt128`, `float`/`double`/`Half`, and `decimal` compile directly from .NET's `System.Number` IL (`upstream-types/System.Globalization.txt`, bridged via `corelib/NumberUpstream.cs` — Dragonbox/Grisu/Ryu shortest round-trip formatting and Eisel-Lemire exact parsing), using `NumberFormatInfo` for culture rules ([19-globalization.md](19-globalization.md)). `corelib/Number.Parsing.cs` retains only small runtime glue (`decimal` <-> `double`, `Math.Round`, `Int128`), verified against real .NET (`tests/samples/162_number_format`, `163_number_parse`).

### Exceptions and stack traces

Exceptions use zero-cost Itanium unwinding with `csrt_personality` ([ADR 0005](adr/0005-exceptions.md)), or explicit propagation on WebAssembly ([ADR 0011](adr/0011-wasm32.md)). Unhandled exceptions run `finally` blocks, flush stdout, print `Unhandled exception. <ToString()>` to stderr, and abort (exit `134` on Unix; `0xE0434352` on Windows, or `0xC0000005` for null-dereference re-raise). Runtime exceptions use exact .NET message texts.

- **Two-pass `when` filters (`eh.c`, `FunctionCodeGen.Filters.cs`):** All filters up to a matching handler run during the search pass before any `finally` executes. Each filter compiles as its own function reaching locals via a per-try frame record linked into a thread-local chain (two stores on try entry, one on exit; zero overhead on filter-free regions).
- **Stack traces ([ADR 0012](adr/0012-stack-traces.md)):** In programs reading `Exception.StackTrace` / formatting exceptions (or built with `--stack-traces`), throwing call sites in user code carry `{ tag | flags | method[, file, line] }` landing-pad descriptors appended during search (`csrt_personality`) and formatted lazily (`   at Ns.Type.Method(...) in file:line`). Roslyn PDBs supply source lines/lambda names; IL frames use metadata; corelib frames appear for common members (`CoreIntrinsics.LibraryFrames`, warning `CSLLVM0006`). `[StackTraceHidden]` and `AggressiveInlining` frames are filtered out, and `--- End of stack trace from previous location ---` prints only after non-async frames.

## The C / C# boundary

```text
+-------------------------------------------------------------------+
| User code (C#)                                                    |
+-------------------------------------------------------------------+
| .NET Framework IL (CsharpcUpstream.dll + shared framework)        |
| -> collections, LINQ, System.Number, ICU, Regex, JSON, IO, Net    |
+-------------------------------------------------------------------+
| C# corelib (src/Csharpc/corelib/)                                 |
| -> UpstreamSupport contracts, reflection metadata, OS shims       |
+-------------------------------------------------------------------+
| csrt (C11, src/runtime/)                                          |
| -> GC/allocator, EH unwinding, threads, async core, IOCP, ABI     |
+-------------------------------------------------------------------+
```

- **Stays in C (`src/runtime`):** GC/allocator (`gc.c`), unwinding (`eh.c`), threads/monitors/pool (`threads.c`, `async.c`, `iocp.c`, `events.c`), console/syscalls/signals (`console.c`, `csrt.c`, `signals.c`), startup (`csrt_init`), type casts/boxing MTs (`type.c`, `delegates.c`), and the headerless ICU shim (`globalization/`).
- **Compiler -> Framework IL / C# resolution order:** (1) `Intrinsics.cs` (LLVM/libm/`csrt`), (2) C# corelib shadow ([12-corelib.md](12-corelib.md)), (3) Framework IL (`CsharpcUpstream.dll` / `FrameworkIl`; [ADR 0023](adr/0023-framework-il-first.md)), (4) `CSLLVM0002`. `CodeGen/CoreLibRuntime.cs` redirects legacy `csrt_*` names whose implementations moved to C#.
- **C <-> C# calls:** `[RuntimeExport("csrt_x", "trigger")]` exports C# helpers to C (with weak stubs in `csrt` when unused, e.g. `csrt_string_from_f64` for `csrt_Boxed_Double_MT`). Corelib calls C via `CoreIntrinsics` or BCL operations mapped to `csrt_*`.

## Platforms

`csrt` targets C11 + pthreads behind `#ifdef __APPLE__`, `_WIN32`, and `__wasi__` (`win32.c` implements the pthread subset over SRW locks, CVs, and `_beginthreadex`; `wasi.c` provides single-thread stubs). Corelib OS constants and struct layouts select at compile time via `CSHARPC_TARGET_*` ([16-interop-io.md](16-interop-io.md#systemio)).

| Concern | Linux (glibc) | macOS (arm64) | Windows (x64 MinGW) | WASI (wasm32) |
|---|---|---|---|---|
| **Static roots** | Writable `PT_LOAD` minus `PT_GNU_RELRO` (`dl_iterate_phdr`) | Writable `LC_SEGMENT_64` of image 0 | Writable PE sections (`GetModuleHandle(NULL)`) | `__global_base`..`__data_end` |
| **TLS roots** | `PT_TLS` (`dlpi_tls_data`) | `__thread_vars` TLV block | `TEB.ThreadLocalStoragePointer[_tls_index]` | None (ordinary globals) |
| **Heap chunks** | `mmap` + trim | `mmap` + trim | `VirtualAlloc` reserve 2x, align | `aligned_alloc` |
| **Stack bounds** | `__libc_stack_end`, `pthread_getattr_np` | `pthread_get_stackaddr_np` | `GetCurrentThreadStackLimits` | Linear stack + `RootSpilling` |
| **Stop-the-world** | `SIGPWR`/`SIGXCPU` + POSIX sem | `SIGUSR1`/`SIGXCPU` + Mach sem | `SuspendThread` + `GetThreadContext` | N/A (single thread) |
| **Timed waits** | `CLOCK_MONOTONIC` CV + `timedlock` | `pthread_cond_timedwait_relative_np` | Relative `SleepConditionVariableSRW` | Sleep to deadline / deadlock abort |
| **Unwinding** | `libgcc_s` / `.eh_frame` | `libSystem` compact unwind + `__eh_frame` | LLVM-MinGW libunwind over SEH `.pdata`/`.xdata` | `csrt_pending_exception` IR pass |
| **Unhandled exc.** | `abort()` (SIGABRT, `134`) | `abort()` (`134`) | `TerminateProcess` (`0xE0434352` / `0xC0000005`) | Trap (`134`) |
| **P/Invoke probe** | `foo.so`, `libfoo.so`, `foo`, `libfoo` | `.dylib` variants | `LoadLibraryExW` (`foo.dll`, `foo`) | Static wasi-libc only |
| **ICU / culture** | `dlopen` `libicuuc.so.NN`; `LC_ALL`/`LANG` | `/usr/lib/libicucore.dylib`; `CFLocale` | `icu.dll`; `GetLocaleInfoEx` | Invariant mode only |

<details>
<summary>Windows SEH exception trap and MSVC shim compatibility notes</summary>

- On Windows, unhandled exceptions resume via MinGW's `_gnu_exception_handler` returning `_URC_END_OF_STACK`, allowing forced unwind `finally` execution before aborting.
- Because MinGW `longjmp` invokes `RtlUnwindEx` and escapes forced unwinds (while `__builtin_longjmp` shifts RBP by `.seh_setframe`), `eh.c` defines custom `csrt_trap_save`/`csrt_trap_restore` assembly in module IR for `csrt_trap_call` (`Parallel` worker traps, saving RDI/RSI/XMM6–15).
- `win32.c` supplies UCRT gaps such as `roundeven`; `windows-shims/msvc_compat.c` compiles on demand only when linking MSVC native shim archives (`zlib-ng`, `brotli`, `zstd`; [16-interop-io.md](16-interop-io.md#binding)).

</details>

### WebAssembly (`wasm32-wasip1`)

See [ADR 0011](adr/0011-wasm32.md). `ExceptionLowering` rewrites `invoke`/`landingpad` into `csrt_pending_exception` checks (preserving two-pass filters), and `RootSpilling` spills live managed references across collecting calls onto the linear-memory stack (`CSRT_GC_STRESS=N` tests root coverage).

- **Single-threaded runtime:** `Thread.Start` throws `PlatformNotSupportedException`, `ProcessorCount` is `1`, parallel loops run inline, and blocking waits (`Wait`, `Result`, `async Main`, `Sleep`, `Yield`) drain `Task.Run` queues and timers (infinite waits on unresolvable targets abort with status `134` instead of hanging).
- **WASI environment:** Uses preopened directories (`$PWD` for relative paths), `random_get`, WASI clocks (`ProcessId = 42`, `MachineName = "localhost"`); exit codes above `125` are rejected by `wasmtime`. `--framework-native-path <dir>` links static WASI native shims (e.g. `libSystem.IO.Compression.Native.a`, tested by `tests/framework-native.sh`).
- **Running & footprint:** `wasmtime run --dir=. program.wasm` (or `tests/wasm-run.sh` with an 8 MiB stack). Hello world is ~51 KiB at `-O2` (CI budget `52,224 B`), including statically linked `wasi-libc`.

<details>
<summary>WebAssembly vs. native benchmark sizes and wall times (wasmtime 36, -O2)</summary>

| Benchmark | Native -O2 (ms) | Wasm -O2 (ms) | Native KiB | Wasm KiB |
|---|---:|---:|---:|---:|
| `fib` | 92 | 132 | 11 | 35 |
| `binarytrees` | 336 | 437 | 28 | 49 |
| `fannkuchredux` | 394 | 487 | 28 | 51 |
| `nbody` | 904 | 1102 | 36 | 63 |

</details>

## Native hosting

csharpc supports NativeAOT's library and custom-main hosting model (`tests/hosting.sh`):

| NativeAOT (MSBuild) | csharpc Option | Output |
|---|---|---|
| `NativeLib=Shared` | `--nativelib` | `lib<name>.so` (exports only, version-scripted; ignores `Main`) |
| `NativeLib=Static` | `--nativelib -o lib<name>.a` | Static archive of program + runtime (host links `-lm -ldl -pthread`) |
| `CustomNativeMain=true` | `--splitinit` | Exports `int __managed__Main(int argc, char** argv)` for host `main` |
| `UnmanagedEntryPointsAssembly` | `--generateunmanagedentrypoints:<asm>[,HIDDEN]` | Includes that assembly's `[UnmanagedCallersOnly]` exports |
| `ExportsFile` / `IlcExportUnmanagedEntrypoints` | `--exportsfile:<file>` / `--export-unmanaged-entrypoints` | Uses ILC-style ELF version script |

- **Exports & initialization:** Static, non-generic `[UnmanagedCallersOnly(EntryPoint = "X")]` methods become global C-ABI exports (`ModuleCodeGen.NativeCalls.cs`; duplicates, reserved symbols, or instance/generic methods fail with `CSLLVM0011`). Every export calls `csharpc.runtime.init`, running `csrt_init_once` once (leaving host stdio untouched; `GetCommandLineArgs()` is empty on Linux unless `__managed__Main` runs, and Apple uses `_NSGetArgc`/`_NSGetArgv`).
- **Host threads:** Foreign threads attach lazily on first reverse P/Invoke (`csrt_gc_attach_native_thread`) and detach via pthread key destructors. Not supported yet: macOS `dylib` hosting, Windows/WASI `NativeLib`, and `libxamarin-dotnet-nativeaot.a`.

### Module initializers

Every assembly's `<Module>..cctor` (`[ModuleInitializer]` methods) runs eagerly before `Main` (`ModuleCodeGen.ModuleInitializers.cs`), ordered breadth-first by assembly references then dependency passes (IL assemblies first, source projects next; framework IL and corelib excluded). Unlike NativeAOT, csharpc does not elide a module constructor when all reached members of that assembly were inlined.

## GC

`src/runtime/gc.c` is a conservative, non-moving, stop-the-world mark-sweep collector:

- **Allocator & size classes:** Small objects (`<= 65,552 B`, `LARGE_LIMIT`) allocate from thread-local cached bitmap words (`tl_cache`, lock-free fast path) inside 256 KiB chunks across **30 size classes** (`16 B`–`65,552 B`; 16-byte-aligned above 4 KiB so 4 KiB–64 KiB `byte[]` slabs fit exact classes without hitting the large-object path). Objects `> 65,552 B` live in a sorted large-object table (`calloc` >= 128 KiB; glibc `mallopt` keeps < 32 MiB reusable, non-glibc uses a bounded zeroed cache).
- **Roots & scanning:** Scans writable static data, thread stacks (`setjmp` / `GetThreadContext`, starting at the collecting thread's entry frame rather than stale collector slots), and TLS (excluding `tl_cache`). Strings and primitive arrays carry `CSRT_MT_NO_REFERENCES` and are never scanned.
- **Triggers & shrinking:** Major collection floor `MIN_TRIGGER` is `32 MiB` (multi-threaded trigger floor capped at `2x` live heap). Empty chunks beyond the next budget release pages immediately; in multi-threaded programs, an idle trimmer checks every `500 ms` and returns unused slot pages (`madvise(MADV_DONTNEED)` / `MADV_FREE_REUSABLE` / decommit) + `malloc_trim` once allocation drops below `1 MiB` per period.
- **Opt-in generational nursery (`--gc-nursery` / `CSHARPC_GC_NURSERY=1`):** Compiles in 512 B card-marking write barriers, `csrt.root` ref-struct elision (`NurseryBarrierElision.cs`), sticky-mark young chunks, and large-object dirty tracking (disable at runtime with `CSRT_GC_NURSERY=0`; [ADR 0004](adr/0004-memory-management.md)). Adaptive minor trigger starts at `16 MiB` (`8 MiB` on wasm32, pinned via `CSRT_GC_NURSERY_MB`); a major collection runs after `32` minors or `2x` old-gen growth. `GC.Collect(0)` triggers a **minor** collection when nursery is active, while `GC.Collect(gen > 0)` triggers a major collection (`GC.CollectionCount(0)` counts minors + majors).
- **Opt-in concurrent marking (`--gc-concurrent`):** Mostly-concurrent marker for native non-nursery builds ([ADR 0020](adr/0020-concurrent-marking.md)).

### Finalizers

Classes declaring `~T()` (or overriding `Finalize`) allocate via `csrt_alloc_finalizable`, registering a derived-first finalizer thunk (`ModuleCodeGen.Finalizers.cs`, [ADR 0021](adr/0021-finalizers.md)). Unreachable registered objects move in registration order to a marked finalization queue run by a dedicated finalizer thread (or inline in `GC.WaitForPendingFinalizers` on WASI). Nothing runs on process exit; `SuppressFinalize` / `ReRegisterForFinalize` update the registry, and escaping exceptions abort the process.

### Objective-C reference tracking

On macOS (`corelib/ObjectiveCMarshal.cs`), `[ObjectiveCTrackedType]` classes with finalizers carry `CSRT_MT_TRACKED_REFERENCE`. `GetOrCreateReferenceTrackingMemory` / `CreateReferenceTrackingHandle` attach two-word native tagged memory and weak resurrection handles; during stop-the-world GC, `isReferenced(taggedMemory)` resurrects live native objects and `trackedObjectEnteredFinalization` notifies before finalization (callbacks must not invoke managed code). `SetMessageSendCallback` and `SetMessageSendPendingException` wrap `objc_msgSend*` P/Invoke stubs; unused programs omit all tracking code.

### Weak references and ephemerons

`WeakReference`, `WeakReference<T>`, `GCHandle` (short/long weak), and `ConditionalWeakTable<TKey, TValue>` (`corelib/WeakReferences.cs`) use an off-heap slot table in `gc.c`. Normal weak slots clear immediately when unmarked; `WeakTrackResurrection` clears only after finalization. `ConditionalWeakTable` entries act as fixed-point ephemerons, keeping values alive while keys remain reachable; slots free automatically when their owning `WeakReference`/table dies.
