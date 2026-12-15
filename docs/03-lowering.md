# 03 — Lowering C# to LLVM IR

**At a Glance:** `src/Csharpc/CodeGen/` lowers Roslyn `ControlFlowGraph` IR and decoded IL bodies into LLVM 18 IR (`--emit llvm-ir` prints generated IR; `-O0` unless noted).

## Construct-to-IR Map

| C# Construct | Lowering Strategy | Emitter / Key File | Section |
|---|---|---|---|
| **Primitives & types** | Separate SSA value vs. memory storage types (`i1`/`i8` for `bool`) | `TypeMapper.cs` | [Primitive types](#primitive-types) |
| **Locals & params** | Entry-block `alloca` slots promoted to SSA by LLVM `mem2reg`/`SROA` | `FunctionCodeGen.cs` | [Locals, parameters & mem2reg](#locals-parameters-and-mem2reg) |
| **Arithmetic & float** | Unchecked wrap (no `nsw`/`nuw`), masked shifts, guarded div, IEEE cmp | `FunctionCodeGen.Expressions.cs` | [Integer & float semantics](#integer-and-floating-point-semantics) |
| **Conversions** | `sext`/`zext`/`trunc`, `llvm.fptosi.sat.*`, `csrt_castclass`/unbox | `FunctionCodeGen.Expressions.cs` | [Conversions](#conversions) |
| **Strings & arrays** | `.rodata`/compressed pool, inline `s[i]`, unsigned bounds check, TBAA | `ModuleCodeGen.StringPool.cs`, `MemoryFacts.cs` | [Strings & arrays](#strings-and-arrays) |
| **Classes & dispatch** | 40-B MT + vtable, RTA pruning, guarded stubs, inline sealed MT checks | `ModuleCodeGen.VTables.cs`, `VirtualStubs.cs`, `Calls.cs` | [Classes & dispatch](#classes-virtual-dispatch-and-sealed-type-tests) |
| **Structs & boxing** | First-class aggregates, CoreCLR auto layout, `{ mt, payload }` boxes | `FunctionCodeGen.Structs.cs`, `StructEquality.cs` | [Structs & boxing](#structs-and-boxing) |
| **Generics** | Monomorphized value types; `__Canon` shared ref types + runtime dicts | `Generics.cs`, `SharedGenerics.cs` | [Generics](#generics) |
| **Interfaces** | Flattened MT interface maps, 1-word `.bss` site cache, guarded stubs | `Interfaces.cs`, `ModuleCodeGen.InterfaceStubs.cs` | [Interfaces](#interfaces) |
| **Checks, patterns, closures** | Shared cold throw blocks, `IIsPatternOperation` -> `i1`, env closures, `HeapToStack` | `Patterns.cs`, `Closures.cs`, `HeapToStack.cs` | [Checks, patterns & closures](#null-checks-patterns-and-closures) |
| **Exceptions** | Itanium `invoke`/`landingpad` (`csrt_personality`); wasm explicit checks | `FunctionCodeGen.Exceptions.cs`, `Wasm/ExceptionLowering.cs` | [Exceptions](#exceptions) |
| **Static init** | Eager constant/corelib init; lazy `csrt_ClassInit` acquire guard | `ModuleCodeGen.StaticInit.cs` | [Static initialization](#static-initialization) |
| **Entry & mangling** | `main` -> `csrt_init`, static init, args; Itanium-style `_CN...E` names | `ModuleCodeGen.cs`, `Mangler.cs` | [Entry point & mangling](#entry-point-and-symbol-mangling) |
| **BCL calls** | 3-tier lookup: `Intrinsics` -> C# corelib -> Framework IL | `Intrinsics.cs`, `CoreLib.cs`, `BclValueTypes.cs` | [Library calls](#library-calls-intrinsics) |
| **Specialized lowering** | `Range`/`Span`, `LINQ`, `unsafe`, string interp, `dynamic`, `HeapToStack` | `Ranges.cs`, `Spans.cs`, `Unsafe*.cs`, `Dynamic*.cs` | [Specialized & secondary IR](#specialized-constructs-and-secondary-ir) |

## Primitive types

`TypeMapper` (`src/Csharpc/CodeGen/TypeMapper.cs`) maps each C# type to an SSA **value type** and a memory **storage type** (`LoadValue`/`ToStorage` in `FunctionCodeGen.cs` convert `bool` between `i1` and `i8`). Signedness comes from the C# `ITypeSymbol` and selects instructions (`sdiv`/`udiv`, `ashr`/`lshr`, `sext`/`zext`, `slt`/`ult`, `sitofp`/`uitofp`).

| C# Type | Value Type | Storage Type | Notes |
|---|---|---|---|
| `bool` | `i1` | `i8` | `trunc` on load / `zext` on store |
| `sbyte` / `byte` | `i8` | `i8` | signed / unsigned |
| `short` / `ushort` / `char` | `i16` | `i16` | signed / unsigned / unsigned (`char`) |
| `int` / `uint`, `long` / `ulong`, `nint` / `nuint` | `i32`, `i64`, `i32`/`i64` | same | pointer-width for `nint`/`nuint` |
| `float` / `double`, `Int128` / `UInt128` | `float` / `double`, `i128` | same | enums use underlying integer type |
| Reference types, pointers, `string`, arrays, delegates | `ptr` | `ptr` | LLVM opaque pointers |
| User structs, `Nullable<T>`, `ValueTuple` | `%struct.S`, `{ i8, T }`, flattened | same | explicit byte padding in auto layouts |
| `decimal`, `TimeSpan`/`DateTime`, `Index`/`Range`, `Span<T>` | `{ i32, i32, i64 }`, `i64`, `i32`/`{i32,i32}`, `{ ptr, i32 }` | same | `void` maps to `void` |

Generic type parameters never reach `TypeMapper` directly (value-type instantiations monomorphize; reference-type instantiations share `__Canon` `ptr` bodies). Unmodeled library structs report `CSLLVM0001`.

## Locals, parameters and mem2reg

Like `clang`, csharpc never constructs phi nodes directly: parameters spill to entry-block `<name>.addr` `alloca` slots (`ref`/`out` use the passed pointer directly), locals allocate on first use (`LocalSlot`), and Roslyn flow captures allocate `CaptureSlot` entries (storing addresses for lvalue captures; [02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)). At `-O1+`, LLVM `mem2reg`/`SROA` promotes these into SSA registers:

```llvm
define internal i32 @"_CN7Program7<Main>$3DivEii"(i32 %a, i32 %b) #0 {
entry:
  %a.addr = alloca i32, align 4
  store i32 %a, ptr %a.addr, align 4
  %b.addr = alloca i32, align 4
  store i32 %b, ptr %b.addr, align 4
  br label %start
```

## Integer and floating-point semantics

- **Unchecked wraparound (`FunctionCodeGen.Expressions.cs`):** Integer `+`, `-`, `*` emit plain wrapping ops without `nsw`/`nuw` (preventing poison on overflow). Compound assignments on `byte`/`sbyte`/`short`/`ushort`/`char` promote to `int` (`OperationTypeFor`) before narrowing back.
- **Masked shifts:** Shift counts mask explicitly to operand width (`%count = and i32 %r, 31` for `int`, `63` for `long`; `>>` emits `ashr`/`lshr`, `>>>` emits `lshr`) so shifting by `>=` width never yields LLVM poison.
- **Guarded division & `checked`:** `CheckedDivide` guards divisor `== 0` (`csrt_throw_divide_by_zero`) and signed `MinValue / -1` (`csrt_throw_overflow`); constant divisors fold at `-O1+`. `checked` arithmetic uses `llvm.{s,u}{add,sub,mul}.with.overflow.*`, and checked narrowing compares against target bounds.
- **Floating point:** `+ - * / %` map to `fadd fsub fmul fdiv frem` with **no fast-math flags**. Ordered predicates (`oeq`, `olt`, `ole`, `ogt`, `oge`) handle `==`/`<`/`<=`/`>`/`>=` and `une` handles `!=`, preserving IEEE NaN rules.

## Conversions

| Conversion | Lowering (`ConvertNumeric`) |
|---|---|
| `int` -> wider / narrower `int` | `sext` (signed) or `zext` (unsigned/`char`) / `trunc` |
| `int` <-> `float`/`double` | `sitofp` / `uitofp`; `float` <-> `double` via `fpext` / `fptrunc` |
| `float`/`double` -> `int` | **`llvm.fptosi.sat.*` / `llvm.fptoui.sat.*`** (saturating, `NaN -> 0`, matching .NET 9+) |
| Reference / boxing / user ops | Upcast = no-op; downcast -> `csrt_castclass` (or sealed inline check); box/unbox; lifted direct calls |

## Strings and arrays

- **Strings (`{ ptr mt, i32 length, [length x i16] chars }`):** Deduplicated UTF-16 literals emit as static `.rodata` constants (or DEFLATE-compressed pool entries materialized lazily in `ModuleCodeGen.StringPool.cs`). `s.Length` loads field 1 after a null check; `s[i]` lowers inline (null + bounds check + load) so TBAA keeps length loads loop-invariant. `==`/`!=` call null-safe ordinal `csrt_string_equals`.
- **Arrays (`{ ptr mt, i64 length, [0 x T] data }`):** Every element type gets an `ArrayMethodTable` (`System.Int32[]`) with CLR interface maps (`ArrayInterfaces.cs`). `new T[n]` and collection expressions call `csrt_new_array` (`OverflowException` on `< 0`). Indexing (`ElementAddress` in `FunctionCodeGen.Calls.cs`) checks null then performs one unsigned compare (`i < len` compares in 32 bits for `int`/`uint` indices so loop checks fold); `T[,]` lays out `{ ptr mt, i64 total, [rank x i64] lengths, [0 x T] data }` (`FunctionCodeGen.MultiDim.cs`):

```llvm
  %3 = icmp eq ptr %0, null
  br i1 %3, label %throw_null_reference, label %ok
ok:
  %4 = getelementptr inbounds { ptr, i64, [0 x i32] }, ptr %0, i32 0, i32 1
  %len = load i64, ptr %4, align 8
  %5 = icmp uge i64 %2, %len
  br i1 %5, label %throw_index_out_of_range, label %ok1
```

- **Array covariance (`FunctionCodeGen.ArrayCovariance.cs`):** Reference-array stores (`stelem.ref`) and writable element refs (`ref T`, `Span<T>`, `AsSpan`) check the array MT against its static MT inline via `!invariant.load`, falling back to `csrt_array_store_check` / `csrt_array_exact_check` only on mismatch (`Array.Copy` uses `csrt_array_copy_checked`).
- **Memory facts (`MemoryFacts.cs`, `FunctionCodeGen.ArrayAccess.cs`):** Length loads carry `!range` (`[0, Array.MaxLength]` / `[0, 0x3FFFFFDF]`) and `!noundef`. Distinct TBAA tags separate array/string lengths, per-field class data, array elements, and string chars from generic struct/span/pointer accesses.

## Classes, virtual dispatch, and sealed type tests

- **Layout & method table (`ModuleCodeGen.GetLayout`):** Classes lay out `{ ptr mt, inherited fields..., own fields... }`. Each class emits `_CN<type>2MTE` matching `csrt_MethodTable` (`40 B` header: `base`, `name`, `instance_size`, `flags`, `interfaces`, `interface_count`, `reserved`, plus `[N x ptr] vtable` where slots `0..2` are `ToString`/`Equals`/`GetHashCode`). Failed field mappings abort via `BuildOrForget` rather than leaking an incomplete struct.
- **Virtual dispatch, devirtualization & RTA pruning (`VTables.cs`, `Devirtualization.cs`, `VirtualStubs.cs`, `ExactTypes.cs`):**
  - Unconstructed classes keep `instance_size = 0` MTs (for `typeof`/`is`), while unreachable slots point to `csrt_pruned_virtual`.
  - Calls are direct (bypassing vtable load) for non-virtuals, `sealed` methods/types, `base.M()`, CHA-unique overrides (`Devirtualize`), and exact-allocation locals (`var r = new Random(); r.Next()`).
  - Remaining closed-world class calls dispatch through guarded stubs (`ModuleCodeGen.VirtualStubs.cs`: `alwaysinline` direct call if monomorphic, or inline `mt == MT_k` chains for `<= 8` subclasses / `<= 4` callees) or index `vtable[slot]` at `40 + slot * 8`:

```llvm
  %mt   = load ptr, ptr %0, align 8
  %slot = getelementptr inbounds i8, ptr %mt, i64 64   ; slot 3 = 40 + 3*8
  %vfn  = load ptr, ptr %slot, align 8
  %2    = call ptr %vfn(ptr %0)
```

- **Sealed type tests & casts (`FunctionCodeGen.Calls.cs`):** When both target and its corelib mapping are non-abstract `sealed` classes (excluding delegates/`WaitHandle`), `is`/`as` (`EmitSealedIsInst`) and casts (`EmitSealedCastClass`) compare the object's MT word inline (`null` passes/returns null; mismatches branch to cold `csrt_castclass` for `.NET`'s exact `InvalidCastException` message). Open classes walk `base` in `csrt_isinst_class`/`csrt_castclass`, and value types test against boxed MTs before unboxing.
- **Constructors, records, anonymous types:** Field initializers lower as CFG prologues before `: base(...)` (`EmitImplicitConstructor` emits defaults). `FunctionCodeGen.Records.cs` synthesizes record members and Roslyn-identical anonymous-type `GetHashCode`. Deriving from unshadowed library classes (except `Exception`) is `CSLLVM0001`.

## Structs and boxing

- **First-class aggregates (`FunctionCodeGen.Structs.cs`):** User structs, `Nullable<T>`, `ValueTuple`, spans, and corelib structs emit as headerless named LLVM structs copied by value (scalarized by SROA at `-O1+`). Lvalues mutate in place; `readonly` fields, `in` params, and `ref readonly` locals get defensive copies before non-readonly calls. `new S()` without a ctor is `zeroinitializer`; `ValueType.Equals`/`GetHashCode` generate field-by-field (`ModuleCodeGen.StructEquality.cs`).
- **CoreCLR/NativeAOT automatic layout (`ModuleCodeGen.AutomaticLayout`):** Sequential value-only structs preserve declaration order. `[StructLayout(LayoutKind.Auto)]`, `ValueTuple`, and any struct holding references use CoreCLR/NativeAOT layout: references first in declaration order, then primitives largest-first, then remaining value types (`Pack`/`Size` ignored; nested 16-B types cap at 8-B alignment via `TypeMapper.AlignedAtMost` when paired with references). Auto-layout structs reject P/Invoke and `Marshal.SizeOf`.
- **Boxing:** `{ ptr mt, payload @ +8 }`. Primitives use `csrt` MTs (`csrt_Boxed_Int32_MT`); structs emit `StructMethodTable` unboxing thunks on first use (including interface slots); `csrt_unbox` validates and returns the payload pointer; statically resolved calls skip boxing.

## Generics

`Generics.cs` and `SharedGenerics.cs` pair **monomorphization for value-type instantiations** with **canonical `__Canon` sharing for reference-type instantiations** ([ADR 0026](adr/0026-shared-generics.md); `--no-shared-generics` forces full monomorphization).

- **Substitution & worklist:** `TypeSubstitution.For(method)` maps `T -> arg` across Roslyn's generic definition CFG (`S()`/`TypeOf()` rewrite every symbol, field, and local; `T` is concrete in monomorphized bodies, or `__Canon` + static generic context dictionary carrying `typeof(T)`/`is T`/`new T()`/statics in shared bodies). Constructed symbols queue lazily in `_pendingInstantiations` starting from `Main`. Generic lambdas/local functions emit once per enclosing substitution.
- **Constrained calls, generic virtuals & variance:** Constrained value-type calls (`IComparable<T>`, `ToString`, `INumber<T>` generic math) devirtualize directly to primitives or user methods. Generic virtuals dispatch via per-instantiation `GenericVirtualCall` switches (`ModuleCodeGen.GenericInterfaces.cs`) over constructed overrides. Variant interfaces register argument MTs at startup; recursive instantiations (`C<C<T>>`) fail with `CSLLVM0001` past depth `16` (`CheckGenericDepth`).

## Interfaces

Each interface emits a `CSRT_MT_INTERFACE` identity global, and class MTs carry a flattened `interfaces` map (`{ ptr iface_MT, ptr slot_table }`).

- **Inline site cache & guarded stubs (`Interfaces.cs`, `ModuleCodeGen.InterfaceStubs.cs`):** Static class/primitive receivers devirtualize at compile time. Otherwise, calls outside corelib with `<= 8` constructed implementers / `<= 4` distinct targets emit guarded `mt == MT_k` stubs before calling `csrt_interface_slots_cached(obj, @IFoo.IMT, @site)` — a 1-word `.bss` cache packing `(mt48, mapIndex16)` with relaxed atomics (hit = 2 loads, compare, 2 loads).
- **Implementations & built-ins:** `FindImplementationForInterfaceMember` resolves slots (pointing virtual implementations at the class vtable slot so derived overrides win), supporting explicit implementations, default interface methods, and user `foreach` (`IEnumerable<T>`/`IDisposable`). Boxed structs, arrays, `string`, and boxed primitives carry/register real interface maps.

## Null checks, patterns, and closures

- **Explicit null & runtime checks:** Because LLVM treats null loads as UB, csharpc emits null checks before field/method access (except `this`), indexing, and `string.Length`, branching to a shared cold `ThrowBlock`: `csrt_throw_null_reference`, `csrt_throw_index_out_of_range`, `csrt_throw_divide_by_zero`, `csrt_throw_overflow`, `csrt_castclass`.
- **Patterns (`FunctionCodeGen.Patterns.cs`):** Lower `IIsPatternOperation` to `i1`: constant (`icmp eq`/`fcmp oeq`/`csrt_string_equals`, using `Equals` so `x is double.NaN` matches), relational, `and`/`or`/`not`, discard, type/declaration, property/positional (`Deconstruct` or tuple fields), and list patterns (arrays, strings, spans).
- **Closures & delegates (`Closures.cs`, `Events.cs`, `delegates.c`):** Capturing scopes allocate `{ ptr header, ptr parent, vars... }` per region entry (preserving loop-variable captures); non-capturing lambdas take no env pointer. Delegates are `{ ptr mt, ptr target, ptr fn, ptr invocationList }`; `Delegate.Combine`/`Remove` build flat multicast invocation lists; field-like events mutate backing delegate fields.
- **Stack allocation (`CodeGen/HeapToStack.cs`):** At `-O1+` (non-nursery, non-wasm), non-escaping objects/delegates `<= 128 B` (`<= 512 B` per function, outside `try` blocks) promote to entry-block stack `alloca` slots (`--no-stack-allocation` / `CSHARPC_NO_STACK_ALLOCATION=1` disables).

## Exceptions

Zero-cost Itanium EH (`FunctionCodeGen.Exceptions.cs`, `src/runtime/eh.c`, [ADR 0005](adr/0005-exceptions.md)): `throw e` calls `csrt_throw_object(e)` + `unreachable` (`csrt_rethrow` for `throw;`). Calls inside `try` emit `invoke` instructions to landing pads carrying catch/filter/cleanup clauses (`csrt_Exception` layout in `csrt.h`); uncaught exceptions run `finally` blocks, print `Unhandled exception. <ToString()>`, and abort (`134`).

On **WebAssembly** ([ADR 0011](adr/0011-wasm32.md)), `Wasm/ExceptionLowering.cs` rewrites `invoke` and throwing `call` instructions across the merged module into explicit checks against `csrt_pending_exception`:

```llvm
; invoke void @Fail(i32 1) to label %cont unwind label %lpad  -->
call void @Fail(i32 1)
%pending = load ptr, ptr @csrt_pending_exception
%threw = icmp ne ptr %pending, null
br i1 %threw, label %lpad, label %cont
```

## Static initialization

Static fields emit as internal zero-initialized globals (`ModuleCodeGen.StaticField`), initialized with CoreCLR timing (`ModuleCodeGen.StaticInit.cs`):

| Type Shape | Initialization Timing |
|---|---|
| Explicit `.cctor` | Exactly once on first static method, accessor, or instance ctor (structs: also instance methods) |
| Field initializers only (`beforefieldinit`) | First static field access (read, write, or `ref`) |
| Side-effect-free constants / corelib types | Eagerly at startup in `__csharpc_static_init` (no runtime guard) |
| Unused | Never emitted |

Lazy types carry a `csrt_ClassInit` `{ state, owner, exception }` global checked via acquire load -> cold `__csharpc_class_init_slow` (`csrt_class_init_begin` -> `csrt_call_catching_void` -> `csrt_class_init_end`). Initializing-thread re-entry sees default values; escaping exceptions cache and rethrow `TypeInitializationException` (naming the generic definition, e.g. ``Broken`1``). Generic types initialize lazily per instantiation; cross-thread init cycles are not deadlock-resolved. `const` fields fold at compile time via Roslyn `ConstantValue`.

## Entry point and symbol mangling

`EmitNativeMain` emits `main`: calls `csrt_init` (argv + 64 KiB stdout buffer), registers built-in/variant interfaces, runs `__csharpc_static_init`, passes `csrt_get_args()` only if `Main` takes `string[]`, invokes `Main` (driving `csrt_task_wait` for `async Main`), calls `csrt_shutdown`, and returns exit code (`Environment.ExitCode` for `void Main`).

`Mangler.cs` uses length-prefixed Itanium/Rust-style symbols (`_CN <len><seg>... E <params>`, `v` for empty params, `ctor`/`cctor`, `I<types>E` for generic args, `R` prefix for `ref`/`out`/`in`): e.g. `Animal.Sound()` -> `_CN6Animal5SoundEv`, `Geo.Circle..ctor(double)` -> `_CN3Geo6Circle4ctorEd`, `Animal` MT -> `_CN6Animal2MTE` (type codes: `v b w a h s t i j l m f d u o`, `A<elem>`, `N<path>E`).

## Library calls (intrinsics)

Calls resolve through `Intrinsics.cs` / `BclValueTypes.cs` -> `src/Csharpc/corelib` ([12-corelib.md](12-corelib.md)) -> Framework IL ([ADR 0023](adr/0023-framework-il-first.md)), else `CSLLVM0002` (`csharpc --intrinsics` lists all intrinsic keys):

| Area | Representative Members | Lowering |
|---|---|---|
| **Console** | `Write`/`WriteLine`/`ReadLine` | Typed `csrt_console_*` calls (unboxes static boxes; virtual `ToString` otherwise) |
| **Math** | `Sqrt`/`Floor`/`Ceiling`/`Truncate`/`Round`/`Abs`/`Max`/`Min`, `Pow`/`Sin`/`Cos`/int `Abs`/`Clamp` | `llvm.sqrt/floor/ceil/trunc/roundeven/fabs/maximum/minimum.*` (IEEE-2019), `libm`, `select`+`icmp` (`Abs(MinValue)` -> `OverflowException`) |
| **Primitives / Array / Tasks** | `CompareTo`, `Equals`, `BitOperations`, `Array.Length`/`Rank`, `Task`/`ValueTask`/`CancellationToken` | Inline compares, LLVM bit intrinsics, array header loads, `csrt` task scheduler ([10-async.md](10-async.md)) |

## Specialized constructs and secondary IR

<details>
<summary>Ranges, Spans, and LINQ queries (FunctionCodeGen.Ranges.cs, Spans.cs)</summary>

- **Ranges:** `Index` encodes as `i32` (`n` from start, `~n` from end); `Range` is `{ Index start, Index end }`. Slicing bounds-checks with `ArgumentOutOfRangeException`: arrays copy via `RuntimeHelpers.GetSubArray`, strings slice to substrings, spans slice to views.
- **Spans:** `Span<T>` / `ReadOnlySpan<T>` lower as `{ ptr reference, i32 length }` without compiling generic span code (`span[i]` returns `ref T`; `foreach` lowers to an index loop; span collection expressions allocate backing GC arrays).
- **LINQ:** Query syntax lowers via Roslyn's `ITranslatedQueryOperation`; `System.Linq` compiles from framework IL with `Vector<T>` mapped to 16-byte LLVM vectors (`FunctionCodeGen.Simd.cs`).

</details>

<details>
<summary>Unsafe code, fixed, stackalloc, and System.Runtime.CompilerServices.Unsafe</summary>

- **Unsafe (`FunctionCodeGen.Unsafe.cs`):** Pointers are `ptr`, pointer math scales by element size, `stackalloc` emits dynamic zeroed `alloca` (or `{ ptr, n }` span), and `fixed` reads element 0 address directly (null for null/empty array or string; GC is non-moving).
- **`Unsafe` & `MemoryMarshal` (`FunctionCodeGen.UnsafeClass.cs`, `IlUnsafe.cs`):** `As`/`AsRef`/`AsPointer`/`Add`/`Subtract`/`ByteOffset`/`AreSame`/`IsAddress*`/`NullRef`/`SizeOf`/`SkipInit`/`Read`/`Write` (`Unaligned`)/`CopyBlock`/`InitBlock`/`BitCast`/`Unbox` and `GetReference`/`GetArrayDataReference` emit direct address math, loads/stores, and `memmove`/`memset`. Reinterpreting casts (`As`, `AsRef`, `AsPointer`) strip field/element TBAA tags so aliased reinterprets stay valid.

</details>

<details>
<summary>String concatenation, interpolation, and compile-time formatting</summary>

- `a + b`, `string.Concat(...)`, and `$"..."` lower to left-to-right `csrt_string_concat` chains via `ToStringValue`: statically known boxing to `object` unboxes directly without allocation; primitives call `csrt_string_from_{i32,i64,u32,u64,f64,f32,bool,char}`; references call null-safe `csrt_object_to_string` (virtual slot 0).
- Culture-invariant constants format at compile time (`"n = " + 42`), while culture-sensitive values (negative numbers, floats with decimal separators, `{x:F2}` format specifiers, alignment padding) format at runtime (`FormatWith`).

</details>

<details>
<summary>Dynamic dispatch (IDynamicInvocationOperation)</summary>

- Dynamic operations evaluate operands per C# order and call a per-site dispatch function generated in the codegen fixed point (`ModuleCodeGen.Dynamic*.cs`, `DynamicSite.cs`; [ADR 0019](adr/0019-dynamic.md)), switching on operand method tables to invoke speculatively Roslyn-bound targets (or throwing `RuntimeBinderException`). `ExpandoObject` and `DynamicObject` route through corelib meta-objects.

</details>

<details>
<summary>Escape analysis / HeapToStack internals (CodeGen/HeapToStack.cs)</summary>

- Before LLVM's optimizer, managed `csrt_alloc` calls route through a `linkonce_odr` wrapper (`csharpc.alloc.h2s`) that shields allocation sites from early fast-path inlining and IPSCCP signature rewrites.
- After optimization, constant-size allocations whose pointers never escape (no stores, returns, `phi`/`select`, `ptrtoint`, or capturing calls, verified via a custom memoized greatest-fixpoint check because LLVM `nocapture` treats null checks on non-dereferenceable pointers as captures) promote to entry-block stack slots (non-escaping `tail` markers cleared).
- Remaining wrappers inline under LLVM's normal cost model, and modified functions re-run SROA/EarlyCSE/InstCombine/SimplifyCFG/LICM/GVN/DSE with unmodified functions fenced by `optnone`.

</details>

<details>
<summary>Secondary IR excerpts: CheckedDivide, string literal, and Animal/Dog vtable globals</summary>

```llvm
; Guarded integer division (CheckedDivide)
  %2 = icmp eq i32 %1, 0
  br i1 %2, label %throw_divide_by_zero, label %ok
ok:
  %3 = icmp eq i32 %0, -2147483648
  %4 = icmp eq i32 %1, -1
  %5 = and i1 %3, %4
  br i1 %5, label %throw_overflow, label %ok1
ok1:
  %6 = sdiv i32 %0, %1
  ret i32 %6

; Deduplicated static string literal ("...")
@.str = private unnamed_addr constant { ptr, i32, [3 x i16] }
  { ptr @csrt_String_MT, i32 3, [3 x i16] [i16 46, i16 46, i16 46] }, align 8

; Method table globals for Animal / Dog (override in slot 3)
@_CN6Animal2MTE = internal constant { ptr, ptr, i32, i32, ptr, i32, i32, [4 x ptr] } {
  ptr @csrt_Object_MT, ptr @.str.c.1, i32 8, i32 0, ptr null, i32 0, i32 0,
  [4 x ptr] [ptr @csrt_object_to_string_default, ptr @csrt_object_equals_default,
             ptr @csrt_object_get_hash_code_default, ptr @_CN6Animal5SoundEv] }
```

</details>
