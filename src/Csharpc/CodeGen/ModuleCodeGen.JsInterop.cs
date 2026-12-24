using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

public sealed partial class ModuleCodeGen
{
    private bool _jsInteropEmitted;

    /// <summary>
    /// Emits Wasm JS-interop bridge exports only when the program actually uses [JSImport] or [JSExport]
    /// (zero extra exports or bytes on plain WASI command modules).
    /// </summary>
    private bool EmitJsInteropRound()
    {
        if (!Types.Target.IsWasm || _jsInteropEmitted) return false;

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
        if (!usesImport && registerMethods.Count == 0) return false;

        _jsInteropEmitted = true;
        EmitJsAllocFree();

        if (registerMethods.Count > 0)
        {
            var initTy = Llvm.FunctionType(Llvm.Void);
            var initFn = Module.AddFunction("csharpc_js_init", initTy);
            Native.LLVMSetLinkage(initFn, LLVMLinkage.External);
            Llvm.AddFunctionAttribute(initFn, "uwtable", 2);

            List<LoweredFunction> registerFns = [];
            List<(int Hash, LoweredFunction Wrapper)> wrappers = [];
            HashSet<int> seenHashes = [];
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
                    if (sep < 0 || !int.TryParse(memberName.AsSpan(sep + 1), out var hash) || !seenHashes.Add(hash)) continue;
                    var owner = initAsm?.GetTypeByMetadataName(typeName)
                        ?? Compilation.GetTypeByMetadataName(typeName);
                    var wrapper = owner?.GetMembers(memberName).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);
                    if (wrapper is null) continue;
                    var wrapperFn = GetFunction(wrapper);
                    wrappers.Add((hash, wrapperFn));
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

            var callTy = Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.Ptr);
            var callFn = Module.AddFunction("csharpc_js_call_export", callTy);
            Native.LLVMSetLinkage(callFn, LLVMLinkage.External);
            Llvm.AddFunctionAttribute(callFn, "uwtable", 2);
            using (var b = new IrBuilder(Llvm))
            {
                var entry = b.AppendBlock(callFn, "entry");
                var miss = b.AppendBlock(callFn, "miss");
                b.PositionAtEnd(entry);
                var hashParam = Native.LLVMGetParam(callFn, 0);
                var argsParam = Native.LLVMGetParam(callFn, 1);
                var sw = Native.LLVMBuildSwitch(b.Ref, hashParam, miss, (uint)wrappers.Count);
                foreach (var (hash, wrapper) in wrappers)
                {
                    var bb = b.AppendBlock(callFn, $"exp.{hash}");
                    Native.LLVMAddCase(sw, Llvm.ConstInt(Llvm.I32, hash), bb);
                    b.PositionAtEnd(bb);
                    b.Call(wrapper.Type, wrapper.Fn, [argsParam]);
                    b.RetVoid();
                }
                b.PositionAtEnd(miss);
                b.RetVoid();
            }
        }
        return true;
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
