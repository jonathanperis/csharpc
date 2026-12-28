using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

public sealed partial class ModuleCodeGen
{
    private bool _jsInteropEmitted;
    private bool _jsTaskPumpEmitted;
    private bool _jsSettleTaskEmitted;

    /// <summary>
    /// Emits Wasm JS-interop bridge exports only when the program actually uses [JSImport] or [JSExport]
    /// (zero extra exports or bytes on plain WASI command modules). Task pump/settle exports are likewise
    /// emitted only when Task/Task&lt;T&gt; marshaling is referenced.
    /// </summary>
    private bool EmitJsInteropRound()
    {
        if (!Types.Target.IsWasm) return false;
        var didWork = false;

        if (!_jsInteropEmitted)
        {
            var usesImport = !Module.GetFunction("csharpc_js_bind_import").IsNull
                || !Module.GetFunction("csharpc_js_invoke").IsNull
                || !Module.GetFunction("csharpc_js_bind_export").IsNull;
            var seenAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
            List<IAssemblySymbol> assemblies = [];
            void AddAssembly(IAssemblySymbol? asm)
            {
                if (asm is not null && seenAssemblies.Add(asm)) assemblies.Add(asm);
            }
            if (MainIl is null) AddAssembly(Compilation.Assembly);
            AddAssembly(MainIl?.Symbol);
            foreach (var il in Il.Assemblies)
                if (!il.IsCoreLib && !IsSharedFrameworkAssembly(il.Path))
                    AddAssembly(il.Symbol);

            List<IMethodSymbol> registerMethods = [];
            foreach (var asm in assemblies)
            {
                var initType = asm.GetTypeByMetadataName("System.Runtime.InteropServices.JavaScript.__GeneratedInitializer");
                var reg = initType?.GetMembers("__Register_").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsStatic && m.Parameters.IsEmpty);
                if (reg is not null) registerMethods.Add(reg);
            }
            if (usesImport || registerMethods.Count > 0)
            {
                _jsInteropEmitted = true;
                didWork = true;
                EmitJsAllocFree();

                if (registerMethods.Count > 0)
                {
                    var initTy = Llvm.FunctionType(Llvm.Void);
                    var initFn = Module.AddFunction("csharpc_js_init", initTy);
                    Native.LLVMSetLinkage(initFn, LLVMLinkage.External);
                    Llvm.AddFunctionAttribute(initFn, "uwtable", 2);

                    List<LoweredFunction> registerFns = [];
                    List<(string Fqn, int Hash, LoweredFunction Wrapper)> wrappers = [];
                    HashSet<(string Fqn, int Hash)> seenExports = [];
                    foreach (var registerMethod in registerMethods)
                    {
                        var registerFn = GetFunction(registerMethod);
                        registerFns.Add(registerFn);
                        var initAsm = registerMethod.ContainingType.ContainingAssembly;
                        foreach (var attr in registerMethod.GetAttributes())
                        {
                            if (attr.AttributeClass?.Name != "DynamicDependencyAttribute") continue;
                            if (attr.ConstructorArguments is not [{ Value: string memberName }, { Value: string typeName }, ..]) continue;
                            if (!memberName.StartsWith("__Wrapper_", StringComparison.Ordinal)) continue;
                            var sep = memberName.LastIndexOf('_');
                            if (sep <= "__Wrapper_".Length || !int.TryParse(memberName.AsSpan(sep + 1), out var hash)) continue;
                            var owner = ResolveJsExportType(initAsm, typeName)
                                ?? ResolveJsExportType(Compilation.Assembly, typeName);
                            var wrapper = owner?.GetMembers(memberName).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);
                            if (owner is null || wrapper is null) continue;
                            var asmName = attr.ConstructorArguments.Length > 2 && attr.ConstructorArguments[2].Value is string explicitAsm && explicitAsm.Length > 0
                                ? explicitAsm
                                : initAsm?.Name ?? owner.ContainingAssembly?.Name ?? "";
                            var methodName = memberName.Substring("__Wrapper_".Length, sep - "__Wrapper_".Length);
                            var fqn = FormatJsExportFqn(owner, asmName, methodName);
                            if (!seenExports.Add((fqn, hash))) continue;
                            var wrapperFn = GetFunction(wrapper);
                            wrappers.Add((fqn, hash, wrapperFn));
                        }
                    }

                    using (var b = new IrBuilder(Llvm))
                    {
                        var entry = b.AppendBlock(initFn, "entry");
                        b.PositionAtEnd(entry);
                        foreach (var registerFn in registerFns)
                            b.Call(registerFn.Type, registerFn.Fn, []);
                        b.RetVoid();
                    }

                    var findTy = Llvm.FunctionType(Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32);
                    var findFn = Module.AddFunction("csharpc_js_find_export", findTy);
                    Native.LLVMSetLinkage(findFn, LLVMLinkage.External);
                    var memcmpTy = Llvm.FunctionType(Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.I32);
                    var memcmpFn = Module.GetOrDeclare("memcmp", memcmpTy);
                    using (var b = new IrBuilder(Llvm))
                    {
                        var entry = b.AppendBlock(findFn, "entry");
                        b.PositionAtEnd(entry);
                        var namePtr = Native.LLVMGetParam(findFn, 0);
                        var nameLen = Native.LLVMGetParam(findFn, 1);
                        var hashParam = Native.LLVMGetParam(findFn, 2);
                        for (var id = 0; id < wrappers.Count; id++)
                        {
                            var (fqn, hash, _) = wrappers[id];
                            var chars = new LLVMValueRef[fqn.Length];
                            for (var i = 0; i < fqn.Length; i++) chars[i] = Llvm.ConstInt(Llvm.I16, fqn[i]);
                            var arrTy = Native.LLVMArrayType2(Llvm.I16, (ulong)fqn.Length);
                            var fqnGlobal = Module.AddGlobal($"__cs_jsexp_{id}", arrTy,
                                Native.LLVMConstArray2(Llvm.I16, chars, (ulong)chars.Length),
                                constant: true, linkage: LLVMLinkage.Private);
                            var cmpMeta = b.AppendBlock(findFn, $"meta.{id}");
                            var cmpStr = b.AppendBlock(findFn, $"str.{id}");
                            var hit = b.AppendBlock(findFn, $"hit.{id}");
                            var next = b.AppendBlock(findFn, $"next.{id}");
                            b.Br(cmpMeta);
                            b.PositionAtEnd(cmpMeta);
                            var lenEq = b.ICmp(LLVMIntPredicate.EQ, nameLen, Llvm.ConstInt(Llvm.I32, fqn.Length));
                            var hashEq = b.ICmp(LLVMIntPredicate.EQ, hashParam, Llvm.ConstInt(Llvm.I32, hash));
                            b.CondBr(b.BinOp(LLVMOpcode.And, lenEq, hashEq, "meta"), cmpStr, next);
                            b.PositionAtEnd(cmpStr);
                            var cmp = b.Call(memcmpTy, memcmpFn, [namePtr, fqnGlobal, Llvm.ConstInt(Llvm.I32, fqn.Length * 2)]);
                            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, cmp, Llvm.ConstInt(Llvm.I32, 0)), hit, next);
                            b.PositionAtEnd(hit);
                            b.Ret(Llvm.ConstInt(Llvm.I32, id));
                            b.PositionAtEnd(next);
                        }
                        b.Ret(Llvm.ConstInt(Llvm.I32, -1));
                    }

                    var callTy = Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.Ptr);
                    var callFn = Module.AddFunction("csharpc_js_call_export", callTy);
                    Native.LLVMSetLinkage(callFn, LLVMLinkage.External);
                    Llvm.AddFunctionAttribute(callFn, "uwtable", 2);
                    using (var b = new IrBuilder(Llvm))
                    {
                        var entry = b.AppendBlock(callFn, "entry");
                        var miss = b.AppendBlock(callFn, "miss");
                        b.PositionAtEnd(entry);
                        var idParam = Native.LLVMGetParam(callFn, 0);
                        var argsParam = Native.LLVMGetParam(callFn, 1);
                        var sw = Native.LLVMBuildSwitch(b.Ref, idParam, miss, (uint)wrappers.Count);
                        for (var id = 0; id < wrappers.Count; id++)
                        {
                            var (_, _, wrapper) = wrappers[id];
                            var bb = b.AppendBlock(callFn, $"exp.{id}");
                            Native.LLVMAddCase(sw, Llvm.ConstInt(Llvm.I32, id), bb);
                            b.PositionAtEnd(bb);
                            b.Call(wrapper.Type, wrapper.Fn, [argsParam]);
                            b.RetVoid();
                        }
                        b.PositionAtEnd(miss);
                        b.RetVoid();
                    }
                }
            }
        }

        var usesPromise = !Module.GetFunction("csharpc_js_create_promise").IsNull;
        var usesAttach = !Module.GetFunction("csharpc_js_attach_task").IsNull;
        if (!_jsTaskPumpEmitted && (usesPromise || usesAttach))
        {
            _jsTaskPumpEmitted = true;
            didWork = true;
            var pumpTy = Llvm.FunctionType(Llvm.I64);
            var runtimePumpFn = Module.GetOrDeclare("csrt_scheduler_pump", pumpTy);
            var pumpFn = Module.AddFunction("csharpc_js_pump", pumpTy);
            Native.LLVMSetLinkage(pumpFn, LLVMLinkage.External);
            Llvm.AddFunctionAttribute(pumpFn, "uwtable", 2);
            using var b = new IrBuilder(Llvm);
            var entry = b.AppendBlock(pumpFn, "entry");
            b.PositionAtEnd(entry);
            b.Ret(b.Call(pumpTy, runtimePumpFn, []));
        }

        if (!_jsSettleTaskEmitted && usesAttach)
        {
            var bindingType = CoreLib.TypeNamed("JSFunctionBindingImpl");
            var settleMethod = bindingType?.GetMembers("SettleTask").OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 3);
            if (settleMethod is not null)
            {
                _jsSettleTaskEmitted = true;
                didWork = true;
                var settleFn = GetFunction(settleMethod);
                var exportTy = Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.I32, Llvm.Ptr);
                var exportFn = Module.AddFunction("csharpc_js_settle_task", exportTy);
                Native.LLVMSetLinkage(exportFn, LLVMLinkage.External);
                Llvm.AddFunctionAttribute(exportFn, "uwtable", 2);
                using var b = new IrBuilder(Llvm);
                var entry = b.AppendBlock(exportFn, "entry");
                b.PositionAtEnd(entry);
                b.Call(settleFn.Type, settleFn.Fn,
                    [Native.LLVMGetParam(exportFn, 0), Native.LLVMGetParam(exportFn, 1), Native.LLVMGetParam(exportFn, 2)]);
                b.RetVoid();
            }
        }

        return didWork;
    }

    private static INamedTypeSymbol? ResolveJsExportType(IAssemblySymbol? asm, string dottedTypeName)
    {
        if (asm is null) return null;
        if (asm.GetTypeByMetadataName(dottedTypeName) is { } direct) return direct;
        // JSImportGenerator writes nested types with dots in DynamicDependencyAttribute (e.g. "Ns.Outer.Inner").
        var parts = dottedTypeName.Split('.');
        INamespaceSymbol ns = asm.GlobalNamespace;
        var i = 0;
        while (i < parts.Length)
        {
            var nextNs = ns.GetNamespaceMembers().FirstOrDefault(n => n.Name == parts[i]);
            if (nextNs is null) break;
            ns = nextNs;
            i++;
        }
        if (i >= parts.Length) return null;
        var type = ns.GetTypeMembers(parts[i]).FirstOrDefault();
        i++;
        while (type is not null && i < parts.Length)
        {
            type = type.GetTypeMembers(parts[i]).FirstOrDefault();
            i++;
        }
        return type;
    }

    private static string FormatJsExportFqn(INamedTypeSymbol owner, string asmName, string methodName)
    {
        // JSImportGenerator encodes nested types with '/' in BindManagedFunction (e.g. "[asm]Ns.Outer/Inner:Method").
        Stack<string> types = [];
        for (var t = owner; t is not null; t = t.ContainingType)
            types.Push(t.MetadataName);
        var ns = owner.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
        return $"[{asmName}]{ns}{string.Join("/", types)}:{methodName}";
    }

    private void EmitJsAllocFree()
    {
        var mallocTy = Llvm.FunctionType(Llvm.Ptr, Llvm.I32);
        var mallocFn = Module.GetOrDeclare("malloc", mallocTy);
        var allocFn = Module.AddFunction("csharpc_js_alloc", mallocTy);
        Native.LLVMSetLinkage(allocFn, LLVMLinkage.External);
        using (var b = new IrBuilder(Llvm))
        {
            var entry = b.AppendBlock(allocFn, "entry");
            b.PositionAtEnd(entry);
            b.Ret(b.Call(mallocTy, mallocFn, [Native.LLVMGetParam(allocFn, 0)]));
        }

        var freeTy = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
        var freeFn = Module.GetOrDeclare("free", freeTy);
        var jsFreeFn = Module.AddFunction("csharpc_js_free", freeTy);
        Native.LLVMSetLinkage(jsFreeFn, LLVMLinkage.External);
        using (var b = new IrBuilder(Llvm))
        {
            var entry = b.AppendBlock(jsFreeFn, "entry");
            b.PositionAtEnd(entry);
            b.Call(freeTy, freeFn, [Native.LLVMGetParam(jsFreeFn, 0)]);
            b.RetVoid();
        }
    }
}
