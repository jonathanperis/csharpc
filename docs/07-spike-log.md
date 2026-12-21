# Early Engineering Notes

> **At a Glance** · Five foundational compiler invariants learned during early bring-up (`2026-10-22` to
> `2026-10-30`) that still govern how csharpc lowers and debugs code ([02-architecture.md](02-architecture.md),
> [05-testing.md](05-testing.md)).

## Five timeless compiler invariants

1. **Assertion-less release `libLLVM` debugging:** System `libLLVM-18.so` has assertions disabled, so C API
   misuse segfaults instead of printing diagnostics (e.g., spilling parameters before positioning the entry
   builder). Isolate crashes with `gdb -batch -ex run -ex bt`, `--dump-cfg`, and `CSHARPC_TRACE=1`, and keep
   `LLVMOpcode` enum values matched verbatim to `llvm-c/Core.h`.
2. **Lvalue vs value flow captures:** Roslyn's CFG evaluates assignment targets *before* branching RHS values
   (`n = n % 2 == 0 ? n / 2 : 3 * n + 1;`). `FindLvalueCaptures` marks captures used as assignment, `ref`/`out`,
   or `++`/`--` targets to hold an **address** while read-only captures snapshot values
   ([02-architecture.md](02-architecture.md#flow-captures-and-lvalue-captures)).
3. **Real `.NET` as the non-negotiable oracle:** Under invariant/C culture, `.NET 11` formats `1.0/0.0` as
   `Infinity` (not `∞`), `dotnet run` writes build warnings to stdout, and C# rejects unchecked constant
   overflow (`(short)40000`, `CS0221`). Never hand-write `.expected` files; keep samples warning-free and
   route runtime inputs through variables or `args.Length`.
4. **Runtime bitcode LTO vs `-fexceptions` & cache keys:** Linking `csrt` as bitcode exposed clang's default
   `nounwind` on C helpers, turning `invoke` into `call` and dropping landing pads. Runtime bitcode must
   compile with `-fexceptions`, and `~/.cache/csharpc` keys must include compiler flags.
5. **Compile-time speculative `dynamic` binding:** Compiling `Microsoft.CSharp` from IL took >10 minutes at
   `-O0`. Because a closed world knows every runtime type, csharpc binds `dynamic` sites speculatively with
   Roslyn per reachable type and switches on method tables at run time ([ADR 0019](adr/0019-dynamic.md); `~65 ms`
   vs `~330 ms` JIT on 5M iterations), turning unlowerable arms into per-case `NotSupportedException` stubs.

## Lessons from early bring-up

- **Zeroing & `out` parameters:** Always keep `ModuleCodeGen` method-table headers (`csrt.h`) synchronized
  across hand-built boxed struct tables; stale header sizes jump straight into wrong vtable/interface slots.
- **Record `with` & C# 14 extension members:** Struct-capture aliasing does not apply to `with` operands
  (must copy), and synthesized C# 14 extension implementation methods require lowering against their target
  parameter rather than their shared syntax.
