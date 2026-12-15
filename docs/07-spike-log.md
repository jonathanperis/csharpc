# 07 — Spike log

> **At a Glance** · Dated engineering notes from day 1 (`2026-10-22`) and `dynamic` (`2026-10-30`) recording
> why key compiler invariants exist.
> - **Current architecture & test workflow:** See [02-architecture.md](02-architecture.md) and
>   [05-testing.md](05-testing.md).
> - **Key lessons preserved below:** Debugging assertion-less release `libLLVM`, lvalue vs value flow
>   captures, `.NET` oracle surprises (`Infinity`, warnings), runtime LTO `-fexceptions`, and compile-time
>   `dynamic` binding.

## 2026-10-22 — Day one: from nothing to native C#

- **Bindings smoke test (`exit 42`):** Hand-written `[LibraryImport]` LLVM C API bindings built
  `define i32 @main() { ret i32 add(40, 2) }`, emitted an object, linked with `clang`, and returned `42`.
  Pitfall caught early: missing `SExt = 32` in `LLVMOpcode` shifted every later cast opcode by one.
- **Debugging release `libLLVM` crashes:** Release `libLLVM-18.so` has no assertions, so C API misuse
  segfaults (e.g., spilling parameters before positioning the entry builder in
  `llvm::BasicBlock::getModule()`). Workflow: `gdb -batch -ex run -ex bt`, `--dump-cfg`, and
  `CSHARPC_TRACE=1`.
- **Hello World & `Fib` IR:** First 23 KB PIE executable produced valid `-O2` tail-recursion accumulator
  elimination and wrapping C# arithmetic (LLVM inferred `nsw` only from `n >= 2`). Cold parse+bind (~1.4 s)
  dominated lowering (~200 ms) and LLVM codegen (~20 ms).
- **Test oracle surprises:** Recording `dotnet run sample.cs` ([05-testing.md](05-testing.md)) caught three
  things immediately:
  1. **Checked constant rules:** C# rejects `(short)40000` (`CS0221`) and overloaded local functions
     (`CS0128`) -> route test inputs through variables/args.
  2. **`Infinity`, not `∞`:** Under the C/invariant culture, `.NET 11` formats `1.0/0.0` as `Infinity`
     (`PositiveInfinitySymbol`), proving why real `.NET` must be the oracle.
  3. **Build warnings on stdout:** `dotnet run` writes warnings (like `CS1718`) to stdout -> keep samples
     warning-free.
- **Collatz lvalue flow captures:** `n = n % 2 == 0 ? n / 2 : 3 * n + 1;` hung because Roslyn's CFG spills the
  assignment target `n` into a flow capture *before* the branching RHS. `FindLvalueCaptures` marks captures
  used as assignment/`ref`/`out`/`++`/`--` targets to hold an **address** while value captures keep
  snapshotting values ([02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)).
- **`foreach` over arrays:** `--dump-cfg` showed Roslyn's CFG uses the general
  `GetEnumerator`/`MoveNext`/`Current` + `try/finally` (`Dispose`) pattern even for `int[]`, making
  `try/finally` a prerequisite and letting SROA optimize stack-allocated array enumerators back to index
  loops.

<details>
<summary>Day-one environment and parallel M1 branch log (2026-10-22)</summary>

**Initial environment:** Side-by-side `.NET 11 RC2` in `~/.dotnet11`, LLVM 18.1.3 (`libLLVM-18.so` -> 19 -> 20
probe), Roslyn `5.9.0` (`LanguageVersion.Preview`). First full run passed 6/12 samples; implicit static
constructor crash (`ModuleCodeGen.EmitMethod` dereferencing null syntax on field-initializer-only classes)
was fixed by skipping implicit `.cctor` methods and emitting `__csharpc_static_init`.

**Parallel M1 workstreams merged into `main` (138/138 diff runs `-O0`/`-O2`, conformance 70.3 %, ahead of NativeAOT):**

| Branch | Added | Lesson |
|---|---|---|
| `gc` | Conservative mark-sweep GC (`csrt`) | 2 GB allocated in 112 MiB RSS; no `libgc` needed |
| `docs` | Documentation set | Building examples exposed the implicit-`.cctor` crash |
| `bench` | 8 benchmarks + harness | Already beat JIT on compute-bound code |
| `lambdas` | Closure conversion, delegates | `noalias` on `csrt_alloc` lets LLVM fold whole closures |
| `structs` | Structs, `Nullable<T>`, tuples | Narrow integer runtime params need `zeroext` (`-O0` ABI bug) |
| `msbuild` | `.csproj`, `Csharpc.Sdk`, tool | Evaluate projects via MSBuild `-getItem` |
| `generics` | Monomorphization + interfaces | MT header grew 24 -> 40 B; shared header layout required |
| `conformance` | 195-program corpus | 41 % -> data-driven backlog |
| `exceptions` | Itanium EH (`invoke`/`landingpad`) | Runtime errors become catchable .NET exceptions |
| `async` | Async/await, iterators | LLVM coroutines (`CoroSplit` must run even at `-O0`) |
| `perf` | Runtime LTO, allocator, devirt | Default to `x86-64-vN` (`znver4` tuning cost up to 30 %) |
| `lowlevel` | Pointers, spans, refs, events | Roslyn models some unsafe ops as `OperationKind.None` |

**Integration bugs remembered:**
- **Runtime LTO vs exceptions:** Bitcode LTO let clang's default `nounwind` turn `invoke` into `call` and drop
  landing pads -> build runtime with `-fexceptions` and include flags in the cache key.
- **Boxed struct MTs:** Hand-built struct MTs stayed 24 B after the 40 B header expansion until unified on the
  shared header layout.
- **`with` on record structs:** Must copy rather than alias captured structs on mutation.
- **C# 14 extension members:** Synthesized implementation methods share the member's syntax; lowering them as
  ordinary methods misbinds the parameter.

</details>

## 2026-10-30 — `dynamic`, bound at compile time

Compiling `Microsoft.CSharp` and `System.Linq.Expressions` from IL took >10 minutes at `-O0` with 159
unsupported constructs. In a closed world every runtime type is known, so csharpc binds each `dynamic` site
**speculatively with Roslyn at compile time** per reachable runtime type and switches on method tables at run
time ([ADR 0019](adr/0019-dynamic.md); ~65 ms vs ~330 ms JIT on the 5M-iteration benchmark):

- **Speculative model traps:** Unresolvable operators look like `IBinaryOperation` with null symbol;
  `decimal += object` names `decimal.op_Addition`; declaration narrowing lives only in `GetConversion`;
  mismatches share `OverloadResolutionFailure`; `checked(...)` has no operation; Roslyn formats `2.0` as `"2"`
  so constants keep explicit type suffixes.
- **Unsupported reachability & runtime behavior:** Unlowerable dynamic cases become per-case
  `NotSupportedException` stubs (failing only if reached); `CoreLib.Map` erases `dynamic` to `object`
  (`List<dynamic>` is `List<object>`).
