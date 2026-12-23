# Lowering C# to LLVM IR

`src/Csharpc/CodeGen/` translates Roslyn's `ControlFlowGraph` and decoded IL method bodies into LLVM 20 IR. Pass `--emit llvm-ir` to inspect the generated IR. All examples below show `-O0` output unless noted otherwise.

| Construct | Strategy | Key File(s) |
|---|---|---|
| [Primitives & types](#primitive-types) | Distinct SSA value and storage types (`i1`/`i8` `bool`) | `TypeMapper.cs` |
| [Locals & params](#locals-parameters-and-mem2reg) | Entry-block `alloca` slots promoted by `mem2reg`/`SROA` | `FunctionCodeGen.cs` |
| [Integer & float](#integer-and-floating-point-semantics) | Wrapping math (no `nsw`/`nuw`), masked shifts, guarded div, IEEE cmp | `FunctionCodeGen.Expressions.cs` |
| [Conversions](#conversions) | `sext`/`zext`/`trunc`, `llvm.fptosi.sat.*`, `csrt_castclass`/unbox | `FunctionCodeGen.Expressions.cs` |
| [Strings & arrays](#strings-and-arrays) | `.rodata`/pool, inline `s[i]`, unsigned bounds check, TBAA | `StringPool.cs`, `MemoryFacts.cs` |
| [Classes & sealed tests](#classes-virtual-dispatch-and-sealed-type-tests) | 40-byte MT + vtable, RTA pruning, guarded stubs, inline sealed check | `VTables.cs`, `VirtualStubs.cs`, `Calls.cs` |
| [Structs & boxing](#structs-and-boxing) | First-class aggregates, CoreCLR auto layout, `{ mt, payload }` | `Structs.cs`, `StructEquality.cs` |
| [Generics](#generics) | Monomorphized value types; `__Canon` ref types + dicts | `Generics.cs`, `SharedGenerics.cs` |
| [Interfaces](#interfaces) | Flattened maps, 1-word `.bss` site cache, guarded stubs | `Interfaces.cs`, `InterfaceStubs.cs` |
| [Checks, patterns, closures](#null-checks-patterns-and-closures) | Cold throw blocks, `IIsPattern` -> `i1`, env closures, `HeapToStack` | `Patterns.cs`, `Closures.cs`, `HeapToStack.cs` |
| [Exceptions](#exceptions) | Itanium `invoke`/`landingpad` (`csrt_personality`); Wasm `exnref` / polling | `Exceptions.cs`, `Wasm/ExnRefLowering.cs`, `Wasm/ExceptionLowering.cs` |
| [Static init](#static-initialization) | Eager constant/corelib init; lazy `csrt_ClassInit` acquire guard | `ModuleCodeGen.StaticInit.cs` |
| [Entry & mangling](#entry-point-and-symbol-mangling) | `main` -> `csrt_init`, init, args; `_CN<len><seg>...E<params>` | `ModuleCodeGen.cs`, `Mangler.cs` |
| [BCL calls](#library-calls-intrinsics) | `Intrinsics` -> corelib -> Framework IL (`CSLLVM0002` if missing) | `Intrinsics.cs`, `CoreLib.cs`, `BclValueTypes.cs` |

## Primitive types

`TypeMapper` (`TypeMapper.cs`) distinguishes SSA **value types** from memory **storage types**. In particular, `bool` uses `i1` in SSA and `i8` in memory; `LoadValue` and `ToStorage` convert between them. Signedness drives opcode selection: `sdiv` vs. `udiv`, `ashr` vs. `lshr`, `sext` vs. `zext`, `slt` vs. `ult`, and `sitofp` vs. `uitofp`.

- References, pointers, `string`, arrays, and delegates all lower to opaque `ptr`.
- Numeric primitives lower to `i8`, `i16`, `i32`, `i64`, `i128`, `float`, and `double`. `nint` and `nuint` are pointer-sized, and enums use their underlying integer type.
- Built-in structs map directly: `Nullable<T>` to `{ i8, T }`, `decimal` to `{ i32, i32, i64 }`, `TimeSpan` and `DateTime` to `i64`, `Index` to `i32`, `Range` to `{ i32, i32 }`, and `Span<T>` to `{ ptr, i32 }`.
- Unmodeled structs emit `CSLLVM0001`.

## Locals, parameters and mem2reg

Parameters spill into entry-block `<name>.addr` `alloca` slots, except `ref`/`out` parameters, which use the passed pointer directly. Locals allocate on first use (`LocalSlot`). Flow captures allocate `CaptureSlot` entries, storing addresses for lvalue captures ([02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)). At `-O1+`, LLVM's `mem2reg` and `SROA` passes promote these slots into SSA registers:

```llvm
entry:
  %a.addr = alloca i32, align 4
  store i32 %a, ptr %a.addr, align 4
  br label %start
```

## Integer and floating-point semantics

- **Unchecked arithmetic and shifts (`Expressions.cs`):** Integer `+`, `-`, and `*` omit `nsw` and `nuw` so wraparound never produces LLVM poison. Sub-32-bit compound operations promote to `int`. Shift counts are masked (`31` for 32-bit, `63` for 64-bit); `>>` uses `ashr` or `lshr` by signedness, and `>>>` always uses `lshr`.
- **Guarded division and `checked`:** `CheckedDivide` traps divisor `0` (`csrt_throw_divide_by_zero`) and signed `MinValue / -1` (`csrt_throw_overflow`). Constant divisors fold away at `-O1+`. `checked` arithmetic emits `llvm.{s,u}{add,sub,mul}.with.overflow.*`.
- **Floating point:** No fast-math flags are emitted. `==`, `<`, `<=`, `>`, and `>=` use ordered predicates (`oeq`, `olt`, and so on). `!=` uses the unordered predicate `une`.

## Conversions

`ConvertNumeric` handles primitive conversions directly:

- Integer widening and narrowing use `sext` or `zext` (`char` is unsigned) and `trunc`.
- Integer-to-float and float-to-float conversions use `sitofp`, `uitofp`, `fpext`, and `fptrunc`.
- **Float-to-integer conversions** emit saturating `llvm.fptosi.sat.*` and `llvm.fptoui.sat.*`, so `NaN` converts to `0`.

Upcasts are no-ops. Downcasts call `csrt_castclass` (or run inline sealed checks). Conversions between value types and `object` or interfaces box and unbox. User-defined conversion operators emit direct lifted calls.

## Strings and arrays

- **Strings:** Layout is `{ ptr mt, i32 length, [length x i16] chars }`. Literals are deduplicated into `.rodata` or a DEFLATE pool (`StringPool.cs`). `s.Length` loads field 1 after a null check. `s[i]` is emitted inline so TBAA marks the read invariant. `==` and `!=` call the null-safe ordinal helper `csrt_string_equals`.
- **Arrays:** Layout is `{ ptr mt, i64 length, [0 x T] data }`. Each element type gets its own `ArrayMethodTable` carrying interface maps (`ArrayInterfaces.cs`). `new T[n]` calls `csrt_new_array` (throwing `OverflowException` if `n < 0`). Multi-dimensional `T[,]` arrays store `{ ptr mt, i64 total, [rank x i64] lengths, [0 x T] data }` (`MultiDim.cs`).

`ElementAddress` (`Calls.cs`) checks for null and then performs a single unsigned bounds comparison (using 32-bit math for `int` and `uint` indices):

```llvm
  %3 = icmp eq ptr %0, null
  br i1 %3, label %throw_null_reference, label %ok
ok:
  %len = load i64, ptr %len_ptr, align 8
  %5 = icmp uge i64 %2, %len
  br i1 %5, label %throw_index_out_of_range, label %ok1
```

- **Covariance and memory facts (`ArrayCovariance.cs`, `MemoryFacts.cs`, `ArrayAccess.cs`):** Reference-array stores and writable references (`ref T`, `Span<T>`, `AsSpan`) compare the array's runtime method table against its static method table inline with `!invariant.load`. On a mismatch, they call `csrt_array_store_check` or `csrt_array_exact_check`. `Array.Copy` uses `csrt_array_copy_checked`. Array length loads carry `!range` (`[0, Array.MaxLength]`) and `!noundef`. Distinct TBAA tags keep lengths, fields, array elements, and string characters from aliasing each other.

## Classes, virtual dispatch, and sealed type tests

- **Layout and method tables:** Instances are laid out as `{ ptr mt, inherited..., own... }`. `_CN<type>2MTE` mirrors the 40-byte `csrt_MethodTable` header (`base`, `name`, `instance_size`, `flags`, `interfaces`, `interface_count`, `reserved`), followed by `vtable[]` with `ToString`, `Equals`, and `GetHashCode` at slots `0..2`. Failed field mappings roll back via `BuildOrForget`.
- **Dispatch and RTA pruning (`VTables.cs`, `Devirtualization.cs`, `VirtualStubs.cs`, `ExactTypes.cs`):** Classes that are never constructed keep `instance_size = 0`, and pruned slots point to `csrt_pruned_virtual`. Non-virtual calls, `sealed` targets, `base.M()`, CHA-unique overrides, and locals known to hold an exact allocation call directly. Other virtual calls emit guarded `mt == MT_k` stubs when there are at most 8 classes and 4 targets (`alwaysinline` if monomorphic). Otherwise, dispatch loads `vtable[slot]` at offset `40 + slot * 8`:

```llvm
  %mt   = load ptr, ptr %0, align 8
  %slot = getelementptr inbounds i8, ptr %mt, i64 64   ; slot 3 = 40 + 3*8
  %vfn  = load ptr, ptr %slot, align 8
  %2    = call ptr %vfn(ptr %0)
```

- **Sealed type tests (`Calls.cs`):** For sealed classes that are neither delegates nor `WaitHandle` subclasses, `is`, `as`, and casts (`EmitSealedIsInst` and `EmitSealedCastClass`) compare the object's method table for equality inline. Mismatched casts jump to a cold `csrt_castclass` call. Open classes walk the `base` pointer chain in `csrt_isinst_class` or `csrt_castclass`. Value types check the boxed method table and then unbox.
- **Constructors, records, and anonymous types:** Field initializers run as prologues before `: base(...)`. `Records.cs` synthesizes record members and anonymous-type `GetHashCode`. Subclassing an unshadowed library class other than `Exception` emits `CSLLVM0001`.

## Structs and boxing

- **Aggregates (`Structs.cs`):** Structs, `Nullable<T>`, `ValueTuple`, and spans emit as headerless LLVM structs and are scalarized by SROA at `-O1+`. `readonly` fields, `in` parameters, and `ref readonly` locals emit defensive copies. `new S()` without a constructor emits `zeroinitializer`. `ValueType.Equals` and `GetHashCode` compare fields using `StructEquality.cs`.
- **Auto layout (`ModuleCodeGen.AutomaticLayout`):** Sequential value-only structs keep their declaration order. `[StructLayout(Auto)]`, `ValueTuple`, and structs containing references reorder fields like CoreCLR: references first in declaration order, then primitives largest-first, then other structs. `Pack` and `Size` are ignored. Nested 16-byte types cap at 8-byte alignment via `AlignedAtMost`. Types with automatic layout are rejected in P/Invoke and `Marshal.SizeOf`.
- **Boxing:** Boxed values use `{ ptr mt, payload @ +8 }`. Primitives share `csrt_Boxed_*_MT`, while structs emit a `StructMethodTable` with unboxing thunks. `csrt_unbox` validates the method table and returns the payload address. Statically known calls avoid boxing entirely.

## Generics

`Generics.cs` and `SharedGenerics.cs` monomorphize value-type instantiations and share `__Canon` bodies across reference-type instantiations ([ADR 0026](adr/0026-shared-generics.md); opt out with `--no-shared-generics`).

`TypeSubstitution.For` maps `T -> arg` over generic definition CFGs. `__Canon` code passes static dictionaries for `typeof`, `is`, `new T()`, and static field access. Constrained value-type calls devirtualize. Generic virtual calls go through `GenericVirtualCall` (`GenericInterfaces.cs`), and variant interfaces register their argument method tables at startup. Instantiation nesting deeper than `16` fails with `CSLLVM0001` (`CheckGenericDepth`).

## Interfaces

Interface method tables carry `CSRT_MT_INTERFACE`. Class method tables store flattened `interfaces` maps of `{ ptr iface_MT, ptr slot_table }` entries.

When the receiver's concrete type is known statically, the call devirtualizes. Otherwise, call sites outside corelib with at most 8 implementers and 4 targets use guarded stubs (`InterfaceStubs.cs`). Remaining calls go through `csrt_interface_slots_cached(obj, @IFoo.IMT, @site)`, which uses a 1-word `.bss` cache holding `(mt48, mapIndex16)`. Arrays, `string`, boxed structs, and primitives all register real interface maps.

## Null checks, patterns, and closures

- **Null checks:** Member access (except on `this`), indexing, and `string.Length` check for null first. Failures jump to shared cold `ThrowBlock` handlers that call `csrt_throw_*` or `csrt_castclass`.
- **Patterns (`Patterns.cs`):** `IIsPatternOperation` lowers to `i1`, covering constant (`Equals` semantics), relational, `and`/`or`/`not`, discard, type/declaration, property/positional, and list patterns.
- **Closures, delegates, and `HeapToStack` (`Closures.cs`, `Events.cs`, `HeapToStack.cs`, `delegates.c`):** Capturing scopes allocate `{ header, parent, vars... }`. Delegates use `{ mt, target, fn, invocationList }`, with `Combine` and `Remove` building flat invocation arrays. At `-O1+` (when neither nursery GC nor WebAssembly is active), non-escaping objects and delegates up to 128 bytes (`<= 512` bytes per function, outside `try`) are promoted to stack `alloca` slots. Disable this with `--no-stack-allocation`.

## Exceptions

On native targets, exceptions use Itanium unwinding (`Exceptions.cs`, `src/runtime/eh.c`, [ADR 0005](adr/0005-exceptions.md)). `throw e` calls `csrt_throw_object(e)` followed by `unreachable`; `throw;` calls `csrt_rethrow`. Calls inside `try` emit `invoke` instructions targeting landing pads with catch, filter, and cleanup clauses. Uncaught exceptions run `finally` blocks, print `Unhandled exception.`, and abort with code `134`.

On WebAssembly ([ADR 0011](adr/0011-wasm32.md)), LLVM 20+ defaults to finalized `exnref` Wasm EH (`Wasm/ExnRefLowering.cs`): codegen keeps Itanium `invoke`/`landingpad`/`resume` IR through full optimization (`default<O2>`, `CoroSplit`, `SimplifyCFG`, `IPSCCP`), then lowers each landing pad into a per-`invoke` funclet stub (`catchswitch -> catchpad [ptr null] -> llvm.wasm.get.exception -> catchret -> L`) right before `RootSpilling` so handler code stays outside funclet scope. On LLVM 18–19 or when `CSHARPC_WASM_EH=polling` is set, `Wasm/ExceptionLowering.cs` falls back to explicit `@csrt_pending_exception` checks:

```llvm
call void @Fail(i32 1)
%pending = load ptr, ptr @csrt_pending_exception
%threw = icmp ne ptr %pending, null
br i1 %threw, label %lpad, label %cont
```

## Static initialization

Static fields are zeroed internal globals (`StaticField`) that follow CoreCLR initialization timing (`ModuleCodeGen.StaticInit.cs`):

- Types with explicit `.cctor` constructors initialize on the first static call, accessor, or constructor. Structs also initialize on instance method calls.
- `beforefieldinit` types initialize on the first static field access.
- Constants and corelib types initialize eagerly in `__csharpc_static_init`.

Lazy types guard a `csrt_ClassInit` record (`{ state, owner, exception }`) with an acquire load, falling back to `__csharpc_class_init_slow` (`begin`, `call_catching_void`, `end`). Exceptions escaping a static constructor are cached in a `TypeInitializationException`. Generic types initialize per instantiation, while `const` values fold through `ConstantValue`.

## Entry point and symbol mangling

`EmitNativeMain` runs startup in a fixed sequence:

1. `csrt_init` (stores `argv`, sets up the 64 KiB stdout buffer)
2. Built-in and variant interface registration
3. `__csharpc_static_init`
4. `csrt_get_args()`
5. `Main` (calling `csrt_task_wait` if `async`)
6. `csrt_shutdown`, returning the exit code

`Mangler.cs` encodes symbols as `_CN<len><seg>...E<params>`: `v` marks an empty parameter list, `ctor`/`cctor` identify constructors, `I<types>E` wraps generic arguments, and `R` prefixes `ref`/`out`/`in`. Primitive codes are `v b w a h s t i j l m f d u o`; arrays use `A<elem>` and nested types use `N<path>E`.

## Library calls (intrinsics)

BCL calls resolve through `Intrinsics.cs`/`BclValueTypes.cs`, then `src/Csharpc/corelib` ([12-corelib.md](12-corelib.md)), then Framework IL ([ADR 0023](adr/0023-framework-il-first.md)), failing with `CSLLVM0002` otherwise. Pass `--intrinsics` to list recognized intrinsic keys. Intrinsics cover:

- `Console` (`csrt_console_*`)
- `Math` (`llvm.sqrt`, `floor`, `ceil`, `trunc`, `roundeven`, `fabs`, `maximum`, `minimum`, `libm` fallbacks, and integer `Abs` overflow checks)
- `BitOperations` and comparisons
- `Array` header loads
- `Task`, `ValueTask`, and `CancellationToken` ([10-async.md](10-async.md))

## Specialized constructs

| Construct | Lowering & Files |
|---|---|
| **Ranges & Spans** | `Index` is `i32` and `Range` is `{ Index, Index }`. Array slices copy via `GetSubArray`, string slices share storage, and `Span<T>`/`ReadOnlySpan<T>` are `{ ptr, i32 }` (`Ranges.cs`, `Spans.cs`). |
| **LINQ** | Lowers through `ITranslatedQueryOperation`. `System.Linq` comes from framework IL with 128-bit and 256-bit SIMD (`Vector<T>`, `Vector128<T>`, `Vector256<T>` in `Simd.cs`). |
| **Unsafe** | Raw pointers, dynamic zeroed `stackalloc`, and `fixed` reading element 0 (safe under the non-moving GC). `Unsafe.*` and `MemoryMarshal.Get*Reference` strip TBAA metadata on casts (`Unsafe.cs`, `UnsafeClass.cs`, `IlUnsafe.cs`). |
| **String interpolation** | Chains `csrt_string_concat` via `ToStringValue`. Constant invariant holes fold at compile time; formatted or culture-sensitive holes call `FormatWith`. |
| **`dynamic`** | Emits a per-site method-table switch calling speculatively Roslyn-bound targets (`RuntimeBinderException` on failure). `ExpandoObject` and `DynamicObject` live in corelib (`ModuleCodeGen.Dynamic*.cs`, `DynamicSite.cs`, [ADR 0019](adr/0019-dynamic.md)). |
| **`HeapToStack`** | Wraps `csrt_alloc` in `csharpc.alloc.h2s` before optimization, runs a greatest-fixpoint `nocapture` analysis that ignores null checks, promotes eligible allocations to entry-block `alloca` slots, and re-optimizes touched functions (`HeapToStack.cs`). |
