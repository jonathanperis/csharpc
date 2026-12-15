# 03 — Lowering C# to LLVM IR

**At a Glance:** `src/Csharpc/CodeGen/` lowers Roslyn `ControlFlowGraph` IR and decoded IL bodies into LLVM 18 IR (`--emit llvm-ir` prints output; `-O0` unless noted).

| C# Construct | Lowering Strategy | Emitter / Key File |
|---|---|---|
| [Primitives & types](#primitive-types) | Separate SSA value vs. storage types (`i1`/`i8` `bool`) | `TypeMapper.cs` |
| [Locals & params](#locals-parameters-and-mem2reg) | Entry-block `alloca` slots -> LLVM `mem2reg`/`SROA` SSA | `FunctionCodeGen.cs` |
| [Integer & float](#integer-and-floating-point-semantics) | Wrapping (no `nsw`/`nuw`), masked shifts, guarded div, IEEE cmp | `FunctionCodeGen.Expressions.cs` |
| [Conversions](#conversions) | `sext`/`zext`/`trunc`, `llvm.fptosi.sat.*`, `csrt_castclass`/unbox | `FunctionCodeGen.Expressions.cs` |
| [Strings & arrays](#strings-and-arrays) | `.rodata`/pool, inline `s[i]`, unsigned bounds check, TBAA | `StringPool.cs`, `MemoryFacts.cs` |
| [Classes & sealed tests](#classes-virtual-dispatch-and-sealed-type-tests) | 40-B MT + vtable, RTA pruning, guarded stubs, inline sealed MT check | `VTables.cs`, `VirtualStubs.cs`, `Calls.cs` |
| [Structs & boxing](#structs-and-boxing) | First-class aggregates, CoreCLR auto layout, `{ mt, payload }` | `Structs.cs`, `StructEquality.cs` |
| [Generics](#generics) | Monomorphized value types; `__Canon` shared ref types + dicts | `Generics.cs`, `SharedGenerics.cs` |
| [Interfaces](#interfaces) | Flattened maps, 1-word `.bss` site cache, guarded stubs | `Interfaces.cs`, `InterfaceStubs.cs` |
| [Checks, patterns, closures](#null-checks-patterns-and-closures) | Shared cold throw blocks, `IIsPattern` -> `i1`, env closures, `HeapToStack` | `Patterns.cs`, `Closures.cs`, `HeapToStack.cs` |
| [Exceptions](#exceptions) | Itanium `invoke`/`landingpad` (`csrt_personality`); wasm explicit checks | `Exceptions.cs`, `Wasm/ExceptionLowering.cs` |
| [Static init](#static-initialization) | Eager constant/corelib init; lazy `csrt_ClassInit` acquire guard | `ModuleCodeGen.StaticInit.cs` |
| [Entry & mangling](#entry-point-and-symbol-mangling) | `main` -> `csrt_init`, init, args; `_CN<len><seg>...E<params>` | `ModuleCodeGen.cs`, `Mangler.cs` |
| [BCL calls](#library-calls-intrinsics) | `Intrinsics` -> C# corelib -> Framework IL (`CSLLVM0002` if missing) | `Intrinsics.cs`, `CoreLib.cs`, `BclValueTypes.cs` |

## Primitive types

`TypeMapper` (`CodeGen/TypeMapper.cs`) separates SSA **value** types from memory **storage** types (`LoadValue`/`ToStorage` extend/truncate `bool` between `i1` and `i8`); C# `ITypeSymbol` signedness selects `sdiv`/`udiv`, `ashr`/`lshr`, `sext`/`zext`, `slt`/`ult`, `sitofp`/`uitofp`. Reference types, pointers, `string`, arrays, and delegates are opaque `ptr`; primitives map to `i8`/`i16`/`i32`/`i64`/`i128`/`float`/`double` (`nint`/`nuint` pointer-sized, enums = underlying int); `Nullable<T>` is `{ i8, T }`; `ValueTuple` flattens with auto layout; `decimal` is `{ i32, i32, i64 }`; `TimeSpan`/`DateTime` are `i64`; `Index`/`Range` are `i32`/`{ i32, i32 }`; `Span<T>` is `{ ptr, i32 }`. Unmodeled library structs report `CSLLVM0001`.

## Locals, parameters and mem2reg

Parameters spill into entry-block `<name>.addr` `alloca` slots (`ref`/`out` use passed pointers directly), locals allocate on first use (`LocalSlot`), and Roslyn flow captures allocate `CaptureSlot` entries (addresses for lvalue captures; [02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)); `mem2reg`/`SROA` builds SSA at `-O1+`:

```llvm
entry:
  %a.addr = alloca i32, align 4
  store i32 %a, ptr %a.addr, align 4
  br label %start
```

## Integer and floating-point semantics

- **Unchecked arithmetic & shifts (`Expressions.cs`):** Integer `+`, `-`, `*` omit `nsw`/`nuw` so two's-complement wraparound is never poison; sub-32-bit compound ops promote to `int` (`OperationTypeFor`). Shift counts mask explicitly (`and i32 %r, 31` / `63` for `long`; `>>` is `ashr`/`lshr`, `>>>` is `lshr`).
- **Guarded division & `checked`:** `CheckedDivide` checks divisor `== 0` (`csrt_throw_divide_by_zero`) and signed `MinValue / -1` (`csrt_throw_overflow`); constant divisors fold at `-O1+`. `checked` ops emit `llvm.{s,u}{add,sub,mul}.with.overflow.*`.
- **Floating point:** `+ - * / %` lower to `fadd`/`fsub`/`fmul`/`fdiv`/`frem` with **no fast-math flags**; `==`/`<`/`<=`/`>`/`>=` emit ordered predicates (`oeq`, `olt`, ...) and `!=` emits unordered `une`.

## Conversions

`ConvertNumeric`: integer widening uses `sext`/`zext` (`char` unsigned), narrowing uses `trunc`, int<->float uses `sitofp`/`uitofp`/`fpext`/`fptrunc`, and **float->int uses saturating `llvm.fptosi.sat.*` / `llvm.fptoui.sat.*`** (`NaN -> 0`, matching .NET 9+). Upcasts are no-ops; downcasts call `csrt_castclass` (or sealed inline checks); value<->interface/object boxes/unboxes; user-defined operators compile to direct lifted calls.

## Strings and arrays

- **Strings (`{ ptr mt, i32 length, [length x i16] chars }`):** Deduplicated `.rodata` constants (or DEFLATE-compressed pool in `StringPool.cs`). `s.Length` loads field 1 after null check; `s[i]` lowers inline so TBAA keeps lengths invariant; `==`/`!=` call null-safe ordinal `csrt_string_equals`.
- **Arrays (`{ ptr mt, i64 length, [0 x T] data }`):** Per-element `ArrayMethodTable` (`System.Int32[]`) carries CLR interface maps (`ArrayInterfaces.cs`). `new T[n]` calls `csrt_new_array` (`OverflowException` on `< 0`). `ElementAddress` (`Calls.cs`) checks null then runs one unsigned compare (`32`-bit for `int`/`uint` indices so loop checks fold); `T[,]` stores `{ ptr mt, i64 total, [rank x i64] lengths, [0 x T] data }` (`MultiDim.cs`):

```llvm
  %3 = icmp eq ptr %0, null
  br i1 %3, label %throw_null_reference, label %ok
ok:
  %len = load i64, ptr %len_ptr, align 8
  %5 = icmp uge i64 %2, %len
  br i1 %5, label %throw_index_out_of_range, label %ok1
```

- **Array covariance & memory facts (`ArrayCovariance.cs`, `MemoryFacts.cs`, `ArrayAccess.cs`):** Reference-array stores and writable element refs (`ref T`, `Span<T>`, `AsSpan`) compare the array MT against its static MT inline (`!invariant.load`), calling `csrt_array_store_check`/`csrt_array_exact_check` only on mismatch (`Array.Copy` uses `csrt_array_copy_checked`). Length loads carry `!range` (`[0, Array.MaxLength]` / `[0, 0x3FFFFFDF]`) + `!noundef`, and distinct TBAA tags isolate array/string lengths, class fields, array elements, and string chars.

## Classes, virtual dispatch, and sealed type tests

- **Layout & MT:** `{ ptr mt, inherited fields..., own fields... }`; `_CN<type>2MTE` mirrors `40`-B `csrt_MethodTable` (`base`, `name`, `instance_size`, `flags`, `interfaces`, `interface_count`, `reserved`, `[N x ptr] vtable` with `ToString`/`Equals`/`GetHashCode` in slots `0..2`). Failed field maps abort cleanly via `BuildOrForget`.
- **Dispatch, devirtualization & RTA pruning (`VTables.cs`, `Devirtualization.cs`, `VirtualStubs.cs`, `ExactTypes.cs`):** Unconstructed classes keep `instance_size = 0` MTs and pruned slots point to `csrt_pruned_virtual`. Non-virtuals, `sealed` targets, `base.M()`, CHA-unique overrides (`Devirtualize`), and exact-alloc locals (`new Random().Next()`) emit direct calls. Remaining class virtual calls use guarded `mt == MT_k` stubs (`<= 8` classes / `<= 4` targets, or `alwaysinline` if monomorphic) before indexing `vtable[slot]` at `40 + slot * 8`:

```llvm
  %mt   = load ptr, ptr %0, align 8
  %slot = getelementptr inbounds i8, ptr %mt, i64 64   ; slot 3 = 40 + 3*8
  %vfn  = load ptr, ptr %slot, align 8
  %2    = call ptr %vfn(ptr %0)
```

- **Sealed type tests (`Calls.cs`):** Non-delegate, non-`WaitHandle` `sealed` classes (both source and corelib mapping sealed/non-abstract) lower `is`/`as` (`EmitSealedIsInst`) and casts (`EmitSealedCastClass`) to inline MT pointer equality (`null` passes/returns null; mismatches call cold `csrt_castclass` for `.NET`'s message). Open classes walk `base` in `csrt_isinst_class`/`csrt_castclass`; value types check boxed MTs then unbox.
- **Ctors, records, anonymous types:** Field initializers lower as CFG prologues before `: base(...)` (`EmitImplicitConstructor`). `Records.cs` synthesizes record members and Roslyn-identical anonymous-type `GetHashCode`. Subclassing unshadowed library classes (except `Exception`) is `CSLLVM0001`.

## Structs and boxing

- **First-class aggregates (`Structs.cs`):** User structs, `Nullable<T>`, `ValueTuple`, and spans emit as headerless LLVM structs scalarized by SROA at `-O1+`. Lvalues mutate in place; `readonly` fields/`in`/`ref readonly` make defensive copies; `new S()` without ctor is `zeroinitializer`; `ValueType.Equals`/`GetHashCode` emit field-by-field (`StructEquality.cs`).
- **CoreCLR auto layout (`ModuleCodeGen.AutomaticLayout`):** Sequential value-only structs keep declaration order; `[StructLayout(Auto)]`, `ValueTuple`, and reference-holding structs reorder fields as CoreCLR/NativeAOT (refs in declaration order -> primitives largest-first -> other structs; `Pack`/`Size` ignored; 16-B nested types cap at 8-B alignment via `AlignedAtMost`). Auto-layout rejects P/Invoke and `Marshal.SizeOf`.
- **Boxing:** `{ ptr mt, payload @ +8 }`. Primitives use `csrt` MTs (`csrt_Boxed_Int32_MT`); structs emit `StructMethodTable` unboxing thunks; `csrt_unbox` validates and returns payload address; statically known calls skip boxing.

## Generics

`Generics.cs` + `SharedGenerics.cs` monomorphize **value-type instantiations** and share **canonical `__Canon` bodies for reference-type instantiations** ([ADR 0026](adr/0026-shared-generics.md); `--no-shared-generics` opts out). `TypeSubstitution.For` maps `T -> arg` across Roslyn's definition CFG (`S()`/`TypeOf()` rewrite symbols/fields; `__Canon` uses static generic context dicts for `typeof`/`is`/`new T()`/statics) starting lazily from `Main`. Constrained value-type calls (`IComparable<T>`, `INumber<T>`) devirtualize directly; generic virtuals dispatch via `GenericVirtualCall` (`GenericInterfaces.cs`); variant interfaces register arg MTs at startup; recursive instantiations past depth `16` fail with `CSLLVM0001` (`CheckGenericDepth`).

## Interfaces

Interfaces emit `CSRT_MT_INTERFACE` globals; class MTs carry flattened `interfaces` maps (`{ ptr iface_MT, ptr slot_table }`). Static class/primitive receivers devirtualize at compile time; otherwise calls outside corelib with `<= 8` implementers / `<= 4` targets use guarded `mt == MT_k` stubs (`InterfaceStubs.cs`) before `csrt_interface_slots_cached(obj, @IFoo.IMT, @site)` (a 1-word `.bss` `(mt48, mapIndex16)` cache). `FindImplementationForInterfaceMember` resolves slots (pointing virtual impls at vtable slots); arrays, `string`, boxed structs, and primitives register real interface maps.

## Null checks, patterns, and closures

- **Null & runtime checks:** Null checks precede field/method access (except `this`), indexing, and `string.Length`, routing to shared cold `ThrowBlock` handlers calling `csrt_throw_{null_reference,index_out_of_range,divide_by_zero,overflow}` and `csrt_castclass`.
- **Patterns (`Patterns.cs`):** Lower `IIsPatternOperation` to `i1`: constant (`Equals` semantics so `is double.NaN` matches), relational, `and`/`or`/`not`, discard, type/declaration, property/positional (`Deconstruct`/tuples), and list patterns (arrays, strings, spans).
- **Closures, delegates & `HeapToStack` (`Closures.cs`, `Events.cs`, `HeapToStack.cs`, `delegates.c`):** Capturing scopes allocate `{ header, parent, vars... }` per region entry; delegates are `{ mt, target, fn, invocationList }` (`Delegate.Combine`/`Remove` build flat arrays). At `-O1+` (non-nursery, non-wasm), non-escaping objects/delegates `<= 128 B` (`<= 512 B`/fn, outside `try`) promote to stack `alloca` slots (`--no-stack-allocation` disables).

## Exceptions

Itanium EH (`Exceptions.cs`, `src/runtime/eh.c`, [ADR 0005](adr/0005-exceptions.md)): `throw e` calls `csrt_throw_object(e)` + `unreachable` (`csrt_rethrow` for `throw;`). Calls inside `try` emit `invoke` instructions to landing pads carrying catch/filter/cleanup clauses (`csrt_Exception` layout); uncaught exceptions run `finally`, print `Unhandled exception.`, and abort (`134`). On **WebAssembly** ([ADR 0011](adr/0011-wasm32.md)), `Wasm/ExceptionLowering.cs` rewrites `invoke`/throwing calls to test `@csrt_pending_exception`:

```llvm
call void @Fail(i32 1)
%pending = load ptr, ptr @csrt_pending_exception
%threw = icmp ne ptr %pending, null
br i1 %threw, label %lpad, label %cont
```

## Static initialization

Internal zeroed globals (`ModuleCodeGen.StaticField`) initialize with CoreCLR timing (`ModuleCodeGen.StaticInit.cs`): explicit `.cctor` runs on first static call/accessor/ctor (structs: also instance methods); `beforefieldinit` runs on first static field access; pure constants & corelib types run eagerly in `__csharpc_static_init`. Lazy types guard a `csrt_ClassInit` `{ state, owner, exception }` via acquire load -> `__csharpc_class_init_slow` (`csrt_class_init_begin` -> `csrt_call_catching_void` -> `csrt_class_init_end`). Escaping errors cache `TypeInitializationException` (naming generic definitions like ``Broken`1``); generic types init lazily per instantiation; `const` fields fold via `ConstantValue`.

## Entry point and symbol mangling

`EmitNativeMain` emits `main`: `csrt_init` (argv + 64 KiB stdout buffer) -> builtin/variant interface registration -> `__csharpc_static_init` -> `csrt_get_args()` (if `Main` takes `string[]`) -> `Main` (`csrt_task_wait` if async) -> `csrt_shutdown` -> exit code (`Environment.ExitCode` if `void`). `Mangler.cs` emits `_CN<len><seg>...E<params>` (`v` empty, `ctor`/`cctor`, `I<types>E` generic args, `R` ref/out/in; codes `v b w a h s t i j l m f d u o`, `A<elem>`, `N<path>E`).

## Library calls (intrinsics)

Resolves `Intrinsics.cs`/`BclValueTypes.cs` -> `src/Csharpc/corelib` ([12-corelib.md](12-corelib.md)) -> Framework IL ([ADR 0023](adr/0023-framework-il-first.md)), else `CSLLVM0002` (`--intrinsics` lists keys): `Console` (`csrt_console_*`), `Math` (`llvm.sqrt/floor/ceil/trunc/roundeven/fabs/maximum/minimum.*`, `libm`, integer `Abs` overflow), `BitOperations`/primitive compares, `Array` header loads, and `Task`/`ValueTask`/`CancellationToken` ([10-async.md](10-async.md)).

<details>
<summary>Specialized constructs: Ranges, Spans, LINQ, Unsafe, String interpolation, Dynamic, HeapToStack</summary>

- **Ranges & Spans (`Ranges.cs`, `Spans.cs`):** `Index` is `i32` (`n` / `~n`), `Range` is `{ Index, Index }` (`ArgumentOutOfRangeException` checked; arrays copy via `GetSubArray`, strings slice, spans view). `Span<T>`/`ReadOnlySpan<T>` are `{ ptr, i32 }` (no generic span code; `foreach` = index loop; collection expressions allocate GC arrays).
- **LINQ:** Query syntax uses `ITranslatedQueryOperation`; `System.Linq` compiles from framework IL with 16-B SIMD `Vector<T>` (`Simd.cs`).
- **Unsafe (`Unsafe.cs`, `UnsafeClass.cs`, `IlUnsafe.cs`):** Pointers are `ptr`, `stackalloc` is dynamic zeroed `alloca`, `fixed` reads element 0 directly (null on empty; non-moving GC). `Unsafe.*` and `MemoryMarshal.Get*Reference` emit direct GEP/load/store/`memmove`/`memset` (stripping TBAA tags on `As`/`AsRef`/`AsPointer`).
- **String concat/interpolation:** Chains `csrt_string_concat` via `ToStringValue` (strips static boxes, calls `csrt_string_from_*` or null-safe `csrt_object_to_string`; invariant constants format at compile time, formatted/culture holes call `FormatWith` at runtime).
- **`dynamic` (`ModuleCodeGen.Dynamic*.cs`, `DynamicSite.cs`):** Per-site switch over operand MTs calling speculatively Roslyn-bound targets (`RuntimeBinderException` on failure; `ExpandoObject`/`DynamicObject` in corelib; [ADR 0019](adr/0019-dynamic.md)).
- **`HeapToStack` internals (`HeapToStack.cs`):** Shields `csrt_alloc` via `linkonce_odr` `csharpc.alloc.h2s` before optimization, promotes constant-size non-escaping allocations (via custom greatest-fixpoint `nocapture` analysis ignoring null checks) to entry-block `alloca` slots, inlines remaining wrappers, and re-optimizes modified functions (`optnone` fencing others).

</details>
