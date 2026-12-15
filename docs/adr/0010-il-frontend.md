# ADR 0010 — IL front-end

- **Status:** Accepted & implemented (M5 complete; updated 2026-10-30 for program-as-IL `csharpc app.dll`).
- **TL;DR:** csharpc decodes ECMA-335 IL on demand as a second method-body source behind Roslyn PE symbols (`FunctionCodeGen.Il*.cs`), sharing `ModuleCodeGen`, `Intrinsics`, corelib redirection, and one closed-world ABI with C# source.
- **Related:** [10-async.md](../10-async.md#async-state-machines-compiled-from-il), [12-corelib.md](../12-corelib.md), [18-compatibility.md](../18-compatibility.md#il-front-end-survey), [ADR 0019](0019-dynamic.md#from-il-2026-10-31), [ADR 0023](0023-framework-il-first.md), [ADR 0026](0026-shared-generics.md)

## Why

NuGet packages, `-r` DLL references, .NET framework assemblies, and `csc`-compiled programs (`csharpc app.dll` in the `dotnet` pipeline) ship only IL. Reimplementing every library in C# does not scale, and using a separate object layout or runtime ABI would duplicate the compiler.

## Decision

IL acts as a second method-body provider inside the existing Roslyn-keyed `ModuleCodeGen` / `FunctionCodeGen` pipeline:

```text
  .dll/.exe --> Roslyn MetadataReference (MetadataImportOptions.All)
                     |
        +------------+------------+
        v                         v
  IlAssemblySet.cs         FunctionCodeGen.Il*.cs
  (token -> ISymbol)       (split blocks, spill stack)
                                  |
                     +------------+------------+
                     v                         v
               Direct LLVM IR         IlOperations.cs (synthetic
               (locals, branches,     IOperation) -> EmitValue
                EH, constrained.)     (Intrinsics, corelib, dispatch)
```

### Core lowering mechanics

- **Shared symbols & layouts (`Frontend/Il/IlAssemblySet.cs`):** Assemblies load as Roslyn metadata references (`MetadataImportOptions.All`). `TypeDef`/`MethodDef`/`FieldDef`/`MemberRef`/`TypeSpec` tokens resolve onto Roslyn PE symbols in the generic definition's context, giving IL and source identical layouts, vtables, and canonical shared generics ([ADR 0026](0026-shared-generics.md)).
- **Stack-machine IL -> CFG/IR (`CodeGen/FunctionCodeGen.Il*.cs`):** Only reachable methods decode (`MethodBodyBlock`). Basic blocks split at branch and EH boundaries; stack slots live across block joins spill into entry-block `alloca` slots (`mem2reg` constructs phis).
- **Direct IR + synthetic `IOperation` (`CodeGen/IlOperations.cs`):** Locals, stack arithmetic with `.NET` overflow checks, branches, `initobj`, `localloc`, and `ldtoken`/`InitializeArray` emit LLVM IR directly. Calls, `newobj`, field/array accesses, and `constrained.` calls build synthetic `IOperation` nodes over stack values and call `EmitValue`, reusing `Intrinsics.cs` and corelib redirection.
- **Unreachable-IL stubs (`CSLLVM0007`):** Library vtables pull in unexecuted helpers. Lowering failures emit aborting stubs; post-lowering class-hierarchy reachability promotes reachable failures to hard errors while keeping unreachable ones as `CSLLVM0007` warnings (`CSHARPC_WHY=1` prints reachability chains).

### How ECMA-335 constructs map

| Construct | Mapping in csharpc |
|---|---|
| **Generics** | Definition-context signature decoding (`!0`/`!!0`) + `TypeSubstitution` / `__Canon` ([ADR 0026](0026-shared-generics.md)) |
| **Virtual / interface dispatch** | PE override & `ExplicitInterfaceImplementations` symbols; C# and IL types derive interchangeably |
| **Exception regions** | Shared `landingpad` + two-phase `when` filter dispatch + `finally`/`fault` selectors ([ADR 0005](0005-exceptions.md)) |
| **`constrained.` / `localloc`** | `ConstrainedToType` synthetic `IOperation` (value vs boxed dispatch); stack `alloca` with size check |
| **`ldtoken` / `.cctor`** | `InitializeArray` & RVA `ReadOnlySpan<byte>` globals; `beforefieldinit` + lazy `ClassInit` |
| **Struct & event metadata** | Reads `.pack`/`.size`/explicit layout and event backing fields directly from ECMA-335 metadata |

## Trade-offs & alternatives

| Approach | Correctness | Coverage / Maintenance | Decision |
|---|---|---|---|
| **(a) IL -> synthetic `IOperation` in `FunctionCodeGen`** | Explicit IL order; shares BCL mappings with source | Small importer (~220 opcodes); zero duplicated `Intrinsics` | **Chosen** |
| **(b) Separate IL -> LLVM lowering** | High drift risk between source and IL call sites | Duplicates every BCL intrinsic, delegate, and dispatch path | Rejected |
| **(c) Decompile IL to C# and feed Roslyn** | Pattern decompilers break non-C# IL and overload rules | Re-parses/re-binds Roslyn-scale dependencies | Rejected |

<details><summary>Implementation details & history</summary>

### Program as IL (`csharpc app.dll`)

Passing a `.dll`/`.exe` compiles `Main` (`EntryPoint` CLI token in `Frontend/Il/IlProgram.cs`), `<Module>..cctor` initializers ([04-runtime.md](../04-runtime.md#module-initializers)), `app.runtimeconfig.json` switches, `async` `ExecutionContext` flow, portable-PDB stack traces, `System.Text.Json`, `[GeneratedRegex]`, and `dynamic` ([ADR 0019](0019-dynamic.md#from-il-2026-10-31)) from IL; `tests/run.sh --via-il` verifies full differential parity against `dotnet build`.

### NuGet assets & ECMA-335 scope

- **Package assets:** `PackageReference` dependencies resolve via `dotnet msbuild -restore -t:ResolvePackageAssets` (`RuntimeCopyLocalItems` plus RID-specific `runtimes/<rid>/native` libraries); `DirectPInvoke` and static archives link directly.
- **Out-of-scope constructs:** `jmp`, `arglist`, `mkrefany`/`refanyval`/`refanytype` (`TypedReference`), `ckfinite`, instance/`vararg` `calli`, `Reflection.Emit`, mixed-mode assemblies, and satellite resource DLLs remain explicit diagnostics (`tail.` emits a normal call with `CSLLVM0006`).
- **M5 milestone progress:** Initial 2026-10-30 rollout passed `459/476` samples (`--via-il`); subsequent work on `dynamic`, `[GeneratedRegex]`, JSON, and PDB `-g` brought `tests/il-main-known-failures.txt` to empty (`100 %` sample parity).

</details>
