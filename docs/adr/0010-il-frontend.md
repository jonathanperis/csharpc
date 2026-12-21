# ADR 0010 — IL front-end

- **State:** Active (`src/Csharpc/Frontend/Il/`, `src/Csharpc/CodeGen/FunctionCodeGen.Il*.cs`, `src/Csharpc/CodeGen/ModuleCodeGen.Il.cs`)
- **Summary:** csharpc decodes ECMA-335 IL on demand as a second method-body provider behind Roslyn PE symbols, sharing `ModuleCodeGen`, `Intrinsics`, corelib redirection, and one closed-world ABI with C# source.
- **Related:** [10-async.md](../10-async.md), [12-corelib.md](../12-corelib.md), [18-compatibility.md](../18-compatibility.md), [ADR 0005](0005-exceptions.md), [ADR 0015](0015-corelib-il.md), [ADR 0019](0019-dynamic.md#from-il), [ADR 0023](0023-framework-il-first.md), [ADR 0026](0026-shared-generics.md)

## Rationale

NuGet packages, `-r` DLL references, framework assemblies, the precompiled corelib ([ADR 0015](0015-corelib-il.md)), and `csc`-compiled programs (`csharpc app.dll`, `csharpc --ilc`) ship only IL. Reimplementing libraries in C# does not scale, and a separate object layout or runtime ABI would duplicate the compiler.

## Current Design

```text
  .dll/.exe -> Roslyn MetadataReference (MetadataImportOptions.All)
                    |
       +------------+------------+
       v                         v
  IlAssemblySet.cs        FunctionCodeGen.Il*.cs
  (token -> ISymbol)      (blocks, spilled stack slots)
                                 |
                    +------------+------------+
                    v                         v
             Direct LLVM IR          IlOperations.cs (synthetic
          (locals, branches, EH,     IOperation) -> EmitValue
           localloc, TypedRef)       (Intrinsics, corelib, dispatch)
```

- **Shared symbols and layouts (`src/Csharpc/Frontend/Il/IlAssemblySet.cs`):** Resolves `TypeDef`/`MethodDef`/`FieldDef`/`MemberRef`/`TypeSpec` tokens onto Roslyn PE symbols in definition context so IL and C# source share layouts, vtables, and canonical shared generics ([ADR 0026](0026-shared-generics.md)). Struct pack/size/explicit layout and event backing fields come straight from metadata.
- **Stack-machine lowering (`src/Csharpc/CodeGen/FunctionCodeGen.Il*.cs`, `src/Csharpc/CodeGen/IlOperations.cs`):** Only reachable `MethodBodyBlock`s decode (`src/Csharpc/Frontend/Il/IlMethodBody.cs`); stack values live across block joins spill into entry-block `alloca` slots. Locals, checked arithmetic, branches, `initobj`, `localloc`, `ldtoken`/`InitializeArray`, and `mkrefany`/`refanytype`/`refanyval` (`TypedReference`) emit LLVM IR directly, while calls, `newobj`, field/array ops, and `constrained.` calls build synthetic `IOperation` nodes routed through `EmitValue` and `src/Csharpc/CodeGen/Intrinsics.cs`.
- **Entry modes and assets:** `csharpc app.dll` loads `EntryPoint`, `runtimeconfig.json`, and `deps.json` native assets (`src/Csharpc/Frontend/Il/IlProgram.cs`); `csharpc --ilc` translates NativeAOT `.ilc.rsp` invocations (`src/Csharpc/Driver/IlcCompat.cs`); framework and facade assemblies resolve through `src/Csharpc/Frontend/FrameworkIl.cs` and `src/Csharpc/Frontend/CoreLibFacade.cs`; `dynamic` call sites bind via `src/Csharpc/CodeGen/FunctionCodeGen.IlDynamic.cs` and `src/Csharpc/CodeGen/ModuleCodeGen.DynamicIl.cs` ([ADR 0019](0019-dynamic.md#from-il)).
- **Diagnostics and scope boundaries:** Lowering failures emit aborting stubs; post-lowering reachability promotes reachable failures to hard errors while leaving unreachable ones as `CSLLVM0007` warnings (`CSHARPC_WHY=1` prints chains). Excluded framework boundaries emit `CSLLVM0008` stubs. Unsupported constructs stay explicit diagnostics: `jmp`, `arglist`, `ckfinite`, instance or `vararg` `calli`, `vararg` calls/methods, `Reflection.Emit`, and mixed-mode assemblies (`tail.` compiles as an ordinary call with `CSLLVM0006`).

## Trade-offs

| Approach | Assessment | Decision |
|---|---|---|
| Direct IR + synthetic `IOperation` in `FunctionCodeGen` | Preserves IL order and reuses `Intrinsics`, corelib redirection, and dispatch | Chosen |
| Separate IL-to-LLVM backend | Duplicates intrinsic, delegate, and dispatch paths and drifts from source lowering | Rejected |
| Decompile IL to C# for Roslyn | Breaks non-C# IL and overload rules; re-parses large dependencies | Rejected |
