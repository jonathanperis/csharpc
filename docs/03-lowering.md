# Lowering C# to LLVM IR

**At a Glance:** `src/Csharpc/CodeGen/` lowers Roslyn `ControlFlowGraph` and decoded IL bodies to LLVM 18 IR (`--emit llvm-ir`; `-O0` unless noted).

| Construct | Strategy | Key File(s) |
|---|---|---|
| [Primitives & types](#primitive-types) | Distinct SSA value vs. storage types (`i1`/`i8` `bool`) | `TypeMapper.cs` |
| [Locals & params](#locals-parameters-and-mem2reg) | Entry-block `alloca` slots -> `mem2reg`/`SROA` | `FunctionCodeGen.cs` |
| [Integer & float](#integer-and-floating-point-semantics) | Wrapping (no `nsw`/`nuw`), masked shifts, guarded div, IEEE cmp | `FunctionCodeGen.Expressions.cs` |
| [Conversions](#conversions) | `sext`/`zext`/`trunc`, `llvm.fptosi.sat.*`, `csrt_castclass`/unbox | `FunctionCodeGen.Expressions.cs` |
| [Strings & arrays](#strings-and-arrays) | `.rodata`/pool, inline `s[i]`, unsigned bounds check, TBAA | `StringPool.cs`, `MemoryFacts.cs` |
| [Classes & sealed tests](#classes-virtual-dispatch-and-sealed-type-tests) | 40-B MT + vtable, RTA pruning, guarded stubs, inline sealed check | `VTables.cs`, `VirtualStubs.cs`, `Calls.cs` |
| [Structs & boxing](#structs-and-boxing) | First-class aggregates, CoreCLR auto layout, `{ mt, payload }` | `Structs.cs`, `StructEquality.cs` |
| [Generics](#generics) | Monomorphized value types; `__Canon` ref types + dicts | `Generics.cs`, `SharedGenerics.cs` |
| [Interfaces](#interfaces) | Flattened maps, 1-word `.bss` site cache, guarded stubs | `Interfaces.cs`, `InterfaceStubs.cs` |
| [Checks, patterns, closures](#null-checks-patterns-and-closures) | Cold throw blocks, `IIsPattern` -> `i1`, env closures, `HeapToStack` | `Patterns.cs`, `Closures.cs`, `HeapToStack.cs` |
| [Exceptions](#exceptions) | Itanium `invoke`/`landingpad` (`csrt_personality`); wasm checks | `Exceptions.cs`, `Wasm/ExceptionLowering.cs` |
| [Static init](#static-initialization) | Eager constant/corelib init; lazy `csrt_ClassInit` acquire guard | `ModuleCodeGen.StaticInit.cs` |
| [Entry & mangling](#entry-point-and-symbol-mangling) | `main` -> `csrt_init`, init, args; `_CN<len><seg>...E<params>` | `ModuleCodeGen.cs`, `Mangler.cs` |
| [BCL calls](#library-calls-intrinsics) | `Intrinsics` -> corelib -> Framework IL (`CSLLVM0002` if missing) | `Intrinsics.cs`, `CoreLib.cs`, `BclValueTypes.cs` |

## Primitive types

`TypeMapper` (`TypeMapper.cs`) splits SSA **value** and memory **storage** types (`LoadValue`/`ToStorage` convert `bool` `i1`<->`i8`); signedness selects `sdiv`/`udiv`, `ashr`/`lshr`, `sext`/`zext`, `slt`/`ult`, `sitofp`/`uitofp`. Refs, pointers, `string`, arrays, delegates: `ptr`; primitives: `i8`/`i16`/`i32`/`i64`/`i128`/`float`/`double` (`nint`/`nuint` ptr-sized, enums = underlying int); `Nullable<T>`: `{ i8, T }`; `decimal`: `{ i32, i32, i64 }`; `TimeSpan`/`DateTime`: `i64`; `Index`/`Range`: `i32`/`{ i32, i32 }`; `Span<T>`: `{ ptr, i32 }`. Unmodeled structs emit `CSLLVM0001`.

## Locals, parameters and mem2reg

Parameters spill to entry-block `<name>.addr` `alloca` slots (`ref`/`out` use passed pointers), locals allocate on first use (`LocalSlot`), and flow captures allocate `CaptureSlot` entries (addresses for lvalue captures; [02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)); `mem2reg`/`SROA` builds SSA at `-O1+`:

```llvm
entry:
  %a.addr = alloca i32, align 4
  store i32 %a, ptr %a.addr, align 4
  br label %start
```

## Integer and floating-point semantics

- **Unchecked arithmetic & shifts (`Expressions.cs`):** Integer `+`/`-`/`*` omit `nsw`/`nuw` (no wraparound poison); sub-32-bit compound ops promote to `int`. Shifts mask counts (`31`/`63`; `>>` is `ashr`/`lshr`, `>>>` is `lshr`).
- **Guarded div & `checked`:** `CheckedDivide` traps divisor `0` (`csrt_throw_divide_by_zero`) and signed `MinValue / -1` (`csrt_throw_overflow`); constants fold at `-O1+`. `checked` ops emit `llvm.{s,u}{add,sub,mul}.with.overflow.*`.
- **Floating point:** No fast-math flags. `==`/`<`/`<=`/`>`/`>=` use ordered predicates (`oeq`, `olt`, ...); `!=` uses `une`.

## Conversions

`ConvertNumeric`: integer widen/narrow uses `sext`/`zext` (`char` unsigned) / `trunc`; int<->float uses `sitofp`/`uitofp`/`fpext`/`fptrunc`; **float->int uses saturating `llvm.fptosi.sat.*` / `llvm.fptoui.sat.*`** (`NaN -> 0`). Upcasts are no-ops; downcasts call `csrt_castclass` (or inline sealed checks); value<->interface/object boxes/unboxes; user-defined operators emit direct lifted calls.

## Strings and arrays

- **Strings (`{ ptr mt, i32 length, [length x i16] chars }`):** Deduplicated `.rodata` or DEFLATE pool (`StringPool.cs`). `s.Length` loads field 1 after null check; `s[i]` is inline for TBAA invariance; `==`/`!=` call null-safe ordinal `csrt_string_equals`.
- **Arrays (`{ ptr mt, i64 length, [0 x T] data }`):** Per-element `ArrayMethodTable` carries interface maps (`ArrayInterfaces.cs`). `new T[n]` calls `csrt_new_array` (`OverflowException` on `< 0`). `ElementAddress` (`Calls.cs`) checks null then runs one unsigned compare (`32`-bit for `int`/`uint` indices); `T[,]` stores `{ ptr mt, i64 total, [rank x i64] lengths, [0 x T] data }` (`MultiDim.cs`):

```llvm
  %3 = icmp eq ptr %0, null
  br i1 %3, label %throw_null_reference, label %ok
ok:
  %len = load i64, ptr %len_ptr, align 8
  %5 = icmp uge i64 %2, %len
  br i1 %5, label %throw_index_out_of_range, label %ok1
```

- **Covariance & memory facts (`ArrayCovariance.cs`, `MemoryFacts.cs`, `ArrayAccess.cs`):** Reference-array stores and writable refs (`ref T`, `Span<T>`, `AsSpan`) compare the array MT against its static MT inline (`!invariant.load`), calling `csrt_array_store_check`/`csrt_array_exact_check` on mismatch (`Array.Copy`: `csrt_array_copy_checked`). Length loads carry `!range` (`[0, Array.MaxLength]`) + `!noundef`; distinct TBAA tags isolate lengths, fields, elements, and chars.

## Classes, virtual dispatch, and sealed type tests

- **Layout & MT:** `{ ptr mt, inherited..., own... }`; `_CN<type>2MTE` mirrors 40-B `csrt_MethodTable` (`base`, `name`, `instance_size`, `flags`, `interfaces`, `interface_count`, `reserved`, `vtable[]` with `ToString`/`Equals`/`GetHashCode` at `0..2`). Failed field maps roll back via `BuildOrForget`.
- **Dispatch & RTA pruning (`VTables.cs`, `Devirtualization.cs`, `VirtualStubs.cs`, `ExactTypes.cs`):** Unconstructed classes keep `instance_size = 0`; pruned slots target `csrt_pruned_virtual`. Non-virtuals, `sealed` targets, `base.M()`, CHA-unique overrides, and exact-alloc locals call directly. Other virtual calls use guarded `mt == MT_k` stubs (`<= 8` classes / `<= 4` targets; `alwaysinline` if monomorphic) before loading `vtable[slot]` at `40 + slot * 8`:

```llvm
  %mt   = load ptr, ptr %0, align 8
  %slot = getelementptr inbounds i8, ptr %mt, i64 64   ; slot 3 = 40 + 3*8
  %vfn  = load ptr, ptr %slot, align 8
  %2    = call ptr %vfn(ptr %0)
```

- **Sealed type tests (`Calls.cs`):** Non-delegate, non-`WaitHandle` sealed classes lower `is`/`as` and casts (`EmitSealedIsInst`/`EmitSealedCastClass`) to inline MT equality (mismatches call cold `csrt_castclass`). Open classes walk `base` in `csrt_isinst_class`/`csrt_castclass`; value types check boxed MTs then unbox.
- **Ctors, records, anonymous types:** Field initializers run as prologues before `: base(...)`; `Records.cs` synthesizes record members and anonymous-type `GetHashCode`. Subclassing unshadowed library classes (except `Exception`) is `CSLLVM0001`.

## Structs and boxing

- **Aggregates (`Structs.cs`):** Structs, `Nullable<T>`, `ValueTuple`, and spans emit headerless LLVM structs (SROA-scalarized at `-O1+`). `readonly` fields/`in`/`ref readonly` make defensive copies; `new S()` without ctor is `zeroinitializer`; `ValueType.Equals`/`GetHashCode` compare fields (`StructEquality.cs`).
- **Auto layout (`ModuleCodeGen.AutomaticLayout`):** Sequential value-only structs preserve order. `[StructLayout(Auto)]`, `ValueTuple`, and reference-holding structs reorder as CoreCLR (refs in order -> primitives largest-first -> other structs; `Pack`/`Size` ignored; 16-B nested types cap at 8-B alignment via `AlignedAtMost`), rejecting P/Invoke and `Marshal.SizeOf`.
- **Boxing:** `{ ptr mt, payload @ +8 }`. Primitives use `csrt_Boxed_*_MT`; structs emit `StructMethodTable` unboxing thunks; `csrt_unbox` validates and returns payload address; statically known calls skip boxing.

## Generics

`Generics.cs`/`SharedGenerics.cs` monomorphize value types and share `__Canon` bodies for ref types ([ADR 0026](adr/0026-shared-generics.md); `--no-shared-generics` opts out). `TypeSubstitution.For` maps `T -> arg` over definition CFGs (`__Canon` passes static dicts for `typeof`/`is`/`new T()`/statics). Constrained value-type calls devirtualize; generic virtuals use `GenericVirtualCall` (`GenericInterfaces.cs`); variant interfaces register arg MTs at startup. Depth `> 16`: `CSLLVM0001` (`CheckGenericDepth`).

## Interfaces

Interfaces emit `CSRT_MT_INTERFACE`; class MTs store flattened `interfaces` maps (`{ ptr iface_MT, ptr slot_table }`). Static receivers devirtualize; otherwise calls outside corelib with `<= 8` implementers / `<= 4` targets use guarded stubs (`InterfaceStubs.cs`) before `csrt_interface_slots_cached(obj, @IFoo.IMT, @site)` (1-word `.bss` `(mt48, mapIndex16)` cache). Arrays, `string`, boxed structs, and primitives register real interface maps.

## Null checks, patterns, and closures

- **Checks:** Null checks precede member access (except `this`), indexing, and `string.Length`, jumping to shared cold `ThrowBlock` handlers calling `csrt_throw_*` / `csrt_castclass`.
- **Patterns (`Patterns.cs`):** Lower `IIsPatternOperation` to `i1`: constant (`Equals` semantics), relational, `and`/`or`/`not`, discard, type/declaration, property/positional, and list patterns.
- **Closures, delegates, `HeapToStack` (`Closures.cs`, `Events.cs`, `HeapToStack.cs`, `delegates.c`):** Capturing scopes allocate `{ header, parent, vars... }`; delegates are `{ mt, target, fn, invocationList }` (`Combine`/`Remove` build flat arrays). At `-O1+` (non-nursery, non-wasm), non-escaping objects/delegates `<= 128 B` (`<= 512 B`/fn, outside `try`) promote to `alloca` (`--no-stack-allocation` disables).

## Exceptions

Itanium EH (`Exceptions.cs`, `src/runtime/eh.c`, [ADR 0005](adr/0005-exceptions.md)): `throw e` calls `csrt_throw_object(e)` + `unreachable` (`csrt_rethrow` for `throw;`). Inside `try`, calls emit `invoke` to landing pads carrying catch/filter/cleanup clauses; uncaught exceptions run `finally`, print `Unhandled exception.`, and abort (`134`). On WebAssembly ([ADR 0011](adr/0011-wasm32.md)), `Wasm/ExceptionLowering.cs` tests `@csrt_pending_exception`:

```llvm
call void @Fail(i32 1)
%pending = load ptr, ptr @csrt_pending_exception
%threw = icmp ne ptr %pending, null
br i1 %threw, label %lpad, label %cont
```

## Static initialization

Zeroed internal globals (`StaticField`) follow CoreCLR timing (`ModuleCodeGen.StaticInit.cs`): explicit `.cctor` on first static call/accessor/ctor (structs: also instance methods); `beforefieldinit` on first static field access; constants/corelib eagerly in `__csharpc_static_init`. Lazy types guard `csrt_ClassInit` (`{ state, owner, exception }`) via acquire load -> `__csharpc_class_init_slow` (`begin`/`call_catching_void`/`end`). Escaping errors cache `TypeInitializationException`; generics init per instantiation; `const` folds via `ConstantValue`.

## Entry point and symbol mangling

`EmitNativeMain`: `csrt_init` (argv, 64 KiB stdout buffer) -> builtin/variant interface registration -> `__csharpc_static_init` -> `csrt_get_args()` -> `Main` (`csrt_task_wait` if async) -> `csrt_shutdown` -> exit code. `Mangler.cs`: `_CN<len><seg>...E<params>` (`v` empty, `ctor`/`cctor`, `I<types>E`, `R` ref/out/in; `v b w a h s t i j l m f d u o`, `A<elem>`, `N<path>E`).

## Library calls (intrinsics)

Resolves `Intrinsics.cs`/`BclValueTypes.cs` -> `src/Csharpc/corelib` ([12-corelib.md](12-corelib.md)) -> Framework IL ([ADR 0023](adr/0023-framework-il-first.md)), else `CSLLVM0002` (`--intrinsics` lists keys): `Console` (`csrt_console_*`), `Math` (`llvm.sqrt/floor/ceil/trunc/roundeven/fabs/maximum/minimum.*`, `libm`, integer `Abs` overflow), `BitOperations`/compares, `Array` header loads, and `Task`/`ValueTask`/`CancellationToken` ([10-async.md](10-async.md)).

## Specialized constructs

| Construct | Lowering & Files |
|---|---|
| **Ranges & Spans** | `Index` (`i32`), `Range` (`{ Index, Index }`); arrays copy (`GetSubArray`), strings slice, `Span<T>`/`ReadOnlySpan<T>` are `{ ptr, i32 }` (`Ranges.cs`, `Spans.cs`) |
| **LINQ** | `ITranslatedQueryOperation`; `System.Linq` from framework IL with 16-B SIMD `Vector<T>` (`Simd.cs`) |
| **Unsafe** | Raw `ptr`, dynamic zeroed `stackalloc`, `fixed` reads elem 0 (non-moving GC); `Unsafe.*`/`MemoryMarshal.Get*Reference` strip TBAA on casts (`Unsafe.cs`, `UnsafeClass.cs`, `IlUnsafe.cs`) |
| **String interpolation** | Chains `csrt_string_concat` via `ToStringValue` (compile-time invariant constants; `FormatWith` for formatted/culture holes) |
| **`dynamic`** | Per-site MT switch calling speculatively Roslyn-bound targets (`RuntimeBinderException` on failure; `ExpandoObject`/`DynamicObject` in corelib; `ModuleCodeGen.Dynamic*.cs`, `DynamicSite.cs`, [ADR 0019](adr/0019-dynamic.md)) |
| **`HeapToStack`** | Wraps `csrt_alloc` in `csharpc.alloc.h2s` pre-opt, runs greatest-fixpoint `nocapture` analysis ignoring null checks, promotes eligible allocations to entry-block `alloca`, and re-optimizes touched functions (`HeapToStack.cs`) |
