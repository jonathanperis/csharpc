using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Delegates handed to native code (Marshal.GetFunctionPointerForDelegate) and native function pointers
/// wrapped as delegates (Marshal.GetDelegateForFunctionPointer). A native callback is a plain code
/// address, and csharpc generates no code at run time (as NativeAOT does not either), so each delegate
/// type used this way gets a fixed pool of reverse P/Invoke thunks: thunk i of the pool loads the delegate
/// from slot i (a weak GC handle: the delegate must stay reachable while native code can call it, as in
/// .NET) and invokes it with the native arguments. corelib/IO/DelegateThunks.cs hands the slots out. A
/// delegate wrapping a native pointer is `csrt_delegate_create(mt, boxed pointer, native-invoke thunk)`.
///
/// The pool of a type is one global, { native count, [count x thunk address], [count x weak handle] }, whose
/// address the corelib reads through CoreIntrinsics.ReverseThunkTable&lt;TDelegate&gt;.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>Distinct delegates of one type that can be live native callbacks at once.</summary>
    internal const int ReverseThunkSlots = 32;

    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _reverseThunkTables = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _nativeInvokeThunks = new(SymbolEqualityComparer.Default);

    /// <summary>A delegate type of the program the reverse thunks can be made for (a concrete, non-generic type).</summary>
    internal static bool CanMarshalDelegate(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Delegate, IsGenericType: false, DelegateInvokeMethod: not null };

    /// <summary>Address of the type's pool; see the class comment for the layout.</summary>
    internal LLVMValueRef ReverseThunkTable(INamedTypeSymbol type, IOperation at)
    {
        if (_reverseThunkTables.TryGetValue(type, out var existing)) return existing;
        var invoke = type.DelegateInvokeMethod!;
        var shape = MarshalledSignature(invoke, type, at);
        // A struct by value needs the C ABI's classification: each slot's thunk takes the managed struct, and an adapter with
        // the native signature ([UnmanagedCallersOnly]'s, ModuleCodeGen.NativeCalls.cs) rebuilds it and is what native code calls.
        var abi = HasStructByValue(invoke) ? NativeShapeOf(invoke) : null;
        var entry = Llvm.Ptr;
        var tableType = Llvm.Struct(Types.NativeInt, LlvmContext.Array(entry, ReverseThunkSlots), LlvmContext.Array(entry, ReverseThunkSlots));
        var name = "csharpc.reversethunks." + Mangler.MetadataName(type);
        var table = Module.AddGlobal(name, tableType, linkage: LLVMLinkage.Internal);
        _reverseThunkTables[type] = table;
        try
        {
            // One shared dispatch body per delegate type + ReverseThunkSlots tiny slot stubs passing their slot index last
            // (so incoming register arguments stay in place for tail calls), avoiding 32x-64x code duplication.
            var dispatchType = Llvm.FunctionType(shape.NativeReturn, [.. shape.NativeParameters, Llvm.I32]);
            var dispatch = SyntheticFunction($"{name}.dispatch", dispatchType, (g, syntax) => g.EmitReverseThunkDispatch(type, shape, table, syntax));
            var thunks = new List<LLVMValueRef>(ReverseThunkSlots);
            if (abi is null)
            {
                Llvm.AddFunctionAttribute(dispatch, "noinline");
                var fnType = Llvm.FunctionType(shape.NativeReturn, [.. shape.NativeParameters]);
                for (var i = 0; i < ReverseThunkSlots; i++)
                {
                    var stub = Module.AddFunction($"{name}.thunk{i}", fnType);
                    Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
                    MarkAddressSignificant(stub);
                    AddNativeAbiAttributes(stub, shape);
                    using var b = new IrBuilder(Llvm);
                    b.PositionAtEnd(b.AppendBlock(stub, "entry"));
                    var callArgs = new LLVMValueRef[shape.NativeParameters.Length + 1];
                    for (var k = 0; k < shape.NativeParameters.Length; k++) callArgs[k] = stub.Param((uint)k);
                    callArgs[^1] = Llvm.ConstInt(Llvm.I32, i);
                    var call = b.Call(dispatchType, dispatch, callArgs);
                    Native.LLVMSetTailCall(call, 1);
                    if (shape.Invoke.ReturnsVoid) b.RetVoid();
                    else b.Ret(call);
                    thunks.Add(stub);
                }
            }
            else
            {
                var (cabi, cabiType) = SharedCAbiAdapter(abi, invoke, dispatch, dispatchType, $"{name}.cabi");
                var nativeFnType = NativeFunctionType(abi);
                var abiParamCount = (abi.Sret ? 1 : 0) + abi.Parameters.Sum(p => p.NativeTypes.Length);
                // LLVM's `tail` call marker forbids the callee from accessing caller byval stack arguments.
                var canTailCall = !abi.Parameters.Any(p => p.Kind == ParamKind.StructByVal);
                for (var i = 0; i < ReverseThunkSlots; i++)
                {
                    var stub = Module.AddFunction($"{name}.cabi{i}", nativeFnType);
                    Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
                    MarkAddressSignificant(stub);
                    foreach (var (index, attribute) in NativeAttributes(abi, invoke)) Native.LLVMAddAttributeAtIndex(stub, index, attribute);
                    using var b = new IrBuilder(Llvm);
                    b.PositionAtEnd(b.AppendBlock(stub, "entry"));
                    var callArgs = new LLVMValueRef[abiParamCount + 1];
                    for (var k = 0; k < abiParamCount; k++) callArgs[k] = stub.Param((uint)k);
                    callArgs[^1] = Llvm.ConstInt(Llvm.I32, i);
                    var call = b.Call(cabiType, cabi, callArgs);
                    if (canTailCall) Native.LLVMSetTailCall(call, 1);
                    if (abi.NativeReturn.Kind == LLVMTypeKind.Void) b.RetVoid();
                    else b.Ret(call);
                    thunks.Add(stub);
                }
            }
            var zeros = Enumerable.Repeat(LlvmContext.Null(entry), ReverseThunkSlots).ToArray();
            Native.LLVMSetInitializer(table, Llvm.ConstStruct(Llvm.ConstInt(Types.NativeInt, ReverseThunkSlots),
                LlvmContext.ConstArray(entry, [.. thunks]), LlvmContext.ConstArray(entry, zeros)));
        }
        catch
        {
            _reverseThunkTables.Remove(type);
            Native.LLVMDeleteGlobal(table);
            throw;
        }
        return table;
    }

    /// <summary>`R thunk(ptr target, args...)`: calls the native function pointer boxed in the delegate's target.</summary>
    internal LLVMValueRef NativeInvokeThunk(INamedTypeSymbol type, IOperation at)
    {
        if (_nativeInvokeThunks.TryGetValue(type, out var existing)) return existing;
        var invoke = type.DelegateInvokeMethod!;
        var shape = MarshalledSignature(invoke, type, at);
        if (HasStructByValue(invoke)) return _nativeInvokeThunks[type] = StructNativeInvokeThunk(type, invoke);
        // The managed side calls delegates as fn(target, managed args...): the managed parameter types, not the C ones.
        List<LLVMTypeRef> managed = [Llvm.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var managedReturn = invoke.ReturnsVoid ? Llvm.Void : Types.Value(invoke.ReturnType);
        var fnType = Llvm.FunctionType(managedReturn, [.. managed]);
        var thunk = SyntheticFunction("csharpc.nativeinvoke." + Mangler.MetadataName(type), fnType, (g, syntax) => g.EmitNativeInvokeThunk(type, shape, syntax));
        MarkAddressSignificant(thunk);
        _nativeInvokeThunks[type] = thunk;
        return thunk;
    }

    /// <summary>What a delegate's Invoke looks like to C: the native parameter and return types, and the marshalled byte width of any bool (0 if not bool; 1 = I1/U1, 2 = VariantBool, 4 = BOOL).</summary>
    internal sealed record MarshalledShape(LLVMTypeRef[] NativeParameters, LLVMTypeRef NativeReturn, int[] BoolParameterSizes, int BoolReturnSize,
        IMethodSymbol Invoke);

    private MarshalledShape MarshalledSignature(IMethodSymbol invoke, INamedTypeSymbol type, IOperation at)
    {
        List<LLVMTypeRef> native = [];
        List<int> boolSizes = [];
        foreach (var p in invoke.Parameters)
        {
            if (p.RefKind != RefKind.None)
            {
                if (!IsBlittable(p.Type)) throw CompileError.Unsupported($"delegate '{type}' marshalled to native code: by-reference parameter '{p.Name}' of non-blittable type '{p.Type}'", at);
                native.Add(Llvm.Ptr);
                boolSizes.Add(0);
            }
            else if (p.Type.SpecialType == SpecialType.System_Boolean)
            {
                var size = BoolMarshalSize(p.GetAttributes());
                native.Add(Llvm.IntType(size * 8));
                boolSizes.Add(size);
            }
            else
            {
                if (!IsBlittable(p.Type))
                    throw CompileError.Unsupported($"delegate '{type}' marshalled to native code: parameter '{p.Name}' of type '{p.Type}'", at);
                native.Add(Types.Value(p.Type));
                boolSizes.Add(0);
            }
        }
        LLVMTypeRef ret;
        var boolReturnSize = 0;
        if (invoke.ReturnsVoid) ret = Llvm.Void;
        else if (invoke.RefKind != RefKind.None) throw CompileError.Unsupported($"delegate '{type}' marshalled to native code: by-reference return", at);
        else if (invoke.ReturnType.SpecialType == SpecialType.System_Boolean)
        {
            boolReturnSize = BoolMarshalSize(invoke.GetReturnTypeAttributes());
            ret = Llvm.IntType(boolReturnSize * 8);
        }
        else
        {
            if (!IsBlittable(invoke.ReturnType))
                throw CompileError.Unsupported($"delegate '{type}' marshalled to native code: return type '{invoke.ReturnType}'", at);
            ret = Types.Value(invoke.ReturnType);
        }
        return new MarshalledShape([.. native], ret, [.. boolSizes], boolReturnSize, invoke);
    }

    private static bool HasStructByValue(IMethodSymbol invoke) =>
        IsStructByValue(invoke.ReturnType) || invoke.Parameters.Any(p => p.RefKind == RefKind.None && IsStructByValue(p.Type));

    /// <summary>
    /// Shared native-ABI adapter for a reverse-thunk pool whose signature has a struct by value: rebuilds the structs from
    /// their registers (or caller byval copies), passes them plus the slot index to the shared dispatch function, and returns
    /// the result the C way (registers or sret).
    /// </summary>
    private (LLVMValueRef Fn, LLVMTypeRef Type) SharedCAbiAdapter(NativeShape abi, IMethodSymbol invoke, LLVMValueRef dispatch, LLVMTypeRef dispatchType, string name)
    {
        List<LLVMTypeRef> adapterParams = [];
        if (abi.Sret) adapterParams.Add(Llvm.Ptr);
        foreach (var p in abi.Parameters) adapterParams.AddRange(p.NativeTypes);
        var slotParamIndex = (uint)adapterParams.Count;
        adapterParams.Add(Llvm.I32);
        var adapterType = Llvm.FunctionType(abi.NativeReturn, [.. adapterParams]);
        var adapter = Module.AddFunction(name, adapterType);
        Native.LLVMSetLinkage(adapter, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(adapter, "noinline");
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(adapter, "entry"));
        var next = abi.Sret ? 1u : 0u;
        List<LLVMValueRef> args = [];
        foreach (var p in abi.Parameters)
        {
            switch (p.Kind)
            {
                case ParamKind.Direct or ParamKind.ByRef or ParamKind.Bool:
                    args.Add(adapter.Param(next));
                    break;
                case ParamKind.Struct:
                {
                    var coerced = CoercedStruct(p.NativeTypes);
                    var slot = b.Alloca(LargerOf(p.StructType, coerced), "abi");
                    for (var k = 0; k < p.NativeTypes.Length; k++) b.Store(adapter.Param(next + (uint)k), b.StructGep(coerced, slot, (uint)k));
                    args.Add(b.Load(p.StructType, slot));
                    break;
                }
                case ParamKind.StructByVal:
                    args.Add(b.Load(p.StructType, adapter.Param(next)));
                    break;
                default:
                    throw CompileError.Unsupported($"'{p.Type}' in the signature of a delegate marshalled to native code", invoke);
            }
            next += (uint)p.NativeTypes.Length;
        }
        args.Add(adapter.Param(slotParamIndex));
        var result = b.Call(dispatchType, dispatch, [.. args]);
        switch (abi.ReturnKind)
        {
            case ParamKind.Direct when invoke.ReturnsVoid:
                b.RetVoid();
                break;
            case ParamKind.Direct or ParamKind.Bool:
                b.Ret(result);
                break;
            case ParamKind.Struct:
            {
                var slotType = LargerOf(abi.ReturnStruct, abi.NativeReturn);
                var slot = b.Alloca(slotType, "ret");
                if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(abi.ReturnStruct))
                    b.Store(LlvmContext.Null(slotType), slot);
                b.Store(result, slot);
                b.Ret(b.Load(abi.NativeReturn, slot));
                break;
            }
            case ParamKind.StructByVal:
                b.Store(result, adapter.Param(0));
                b.RetVoid();
                break;
            default:
                throw CompileError.Unsupported($"'{invoke.ReturnType}' returned by a delegate marshalled to native code", invoke);
        }
        return (adapter, adapterType);
    }

    /// <summary>
    /// `R thunk(ptr box, managed args...)` of a delegate wrapping a native function pointer whose signature has a struct by
    /// value: the unmanaged function pointer call stub (NativeCallStub) does the C ABI.
    /// </summary>
    private LLVMValueRef StructNativeInvokeThunk(INamedTypeSymbol type, IMethodSymbol invoke)
    {
        var stub = NativeCallStub(invoke) ?? throw new InvalidOperationException("a struct signature always has a call stub");
        List<LLVMTypeRef> managed = [Llvm.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var fnType = Llvm.FunctionType(invoke.ReturnsVoid ? Llvm.Void : Types.Value(invoke.ReturnType), [.. managed]);
        var thunk = Module.AddFunction("csharpc.nativeinvoke." + Mangler.MetadataName(type), fnType);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        MarkAddressSignificant(thunk);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(thunk, "entry"));
        // The box holds the native pointer after its method-table word (see EmitNativeInvokeThunk).
        var native = b.Load(Llvm.Ptr, b.InBoundsGep(Llvm.I8, thunk.Param(0), [Llvm.ConstInt(Llvm.I64, 8)]), "native");
        List<LLVMValueRef> args = [native];
        for (var i = 0; i < invoke.Parameters.Length; i++) args.Add(thunk.Param((uint)i + 1));
        var result = b.Call(stub.Type, stub.Fn, [.. args]);
        if (invoke.ReturnsVoid) b.RetVoid();
        else b.Ret(result);
        return thunk;
    }

    /// <summary>Sub-int arguments and results are extended by the caller (zeroext/signext), as clang declares them.</summary>
    private void AddNativeAbiAttributes(LLVMValueRef fn, MarshalledShape shape)
    {
        LLVMAttributeRef Enum(string name) =>
            Native.LLVMCreateEnumAttribute(Llvm.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), 0);
        for (var i = 0; i < shape.NativeParameters.Length; i++)
            if (shape.NativeParameters[i] is { IsInteger: true, IntWidth: < 32 })
            {
                var signed = shape.BoolParameterSizes[i] > 0 ? shape.BoolParameterSizes[i] == 2 : TypeMapper.IsSigned(shape.Invoke.Parameters[i].Type);
                Native.LLVMAddAttributeAtIndex(fn, (uint)i + 1, Enum(signed ? "signext" : "zeroext"));
            }
        if (!shape.Invoke.ReturnsVoid && shape.NativeReturn is { IsInteger: true, IntWidth: < 32 })
        {
            var signed = shape.BoolReturnSize > 0 ? shape.BoolReturnSize == 2 : TypeMapper.IsSigned(shape.Invoke.ReturnType);
            Native.LLVMAddAttributeAtIndex(fn, 0, Enum(signed ? "signext" : "zeroext"));
        }
    }
}

public sealed partial class FunctionCodeGen
{
    /// <summary>CoreIntrinsics.ReverseThunkTable / NativeInvokeThunk / DelegateTypeTable of one delegate type.</summary>
    private LLVMValueRef DelegateThunkIntrinsic(string name, ITypeSymbol type, IOperation at)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Delegate } delegateType) return L.ConstInt(T.NativeInt, -1);
        if (!ModuleCodeGen.CanMarshalDelegate(delegateType)) return L.ConstInt(T.NativeInt, 0);
        var address = name switch
        {
            "ReverseThunkTable" => _m.ReverseThunkTable(delegateType, at),
            "NativeInvokeThunk" => _m.NativeInvokeThunk(delegateType, at),
            _ => _m.DelegateMethodTable(delegateType),
        };
        return _b.Cast(LLVMOpcode.PtrToInt, address, T.NativeInt);
    }

    /// <summary>Shared reverse-thunk dispatch for a pool: looks up the delegate for <c>slot</c> (passed as the last parameter) and invokes it.</summary>
    internal void EmitReverseThunkDispatch(INamedTypeSymbol type, ModuleCodeGen.MarshalledShape shape, LLVMValueRef table, SyntaxNode syntax)
    {
        var invoke = shape.Invoke;
        var slot = ParamOf((uint)invoke.Parameters.Length);
        _m.EmitNativeThreadAttach(_b);
        var tableType = L.Struct(T.NativeInt, LlvmContext.Array(L.Ptr, ModuleCodeGen.ReverseThunkSlots), LlvmContext.Array(L.Ptr, ModuleCodeGen.ReverseThunkSlots));
        var handleSlot = _b.InBoundsGep(tableType, table, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), slot]);
        var handle = _b.Cast(LLVMOpcode.PtrToInt, _b.Load(L.Ptr, handleSlot, "handle"), T.NativeInt);
        var lookup = NewBlock("thunk.lookup");
        var dead = NewBlock("thunk.dead");
        var call = NewBlock("thunk.call");
        MarkBranchUnlikely(_b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, handle, L.ConstInt(T.NativeInt, 0)), dead, lookup));
        _b.PositionAtEnd(lookup);
        var del = CallRuntime("csrt_weak_target", L.Ptr, [T.NativeInt], handle);
        MarkBranchUnlikely(_b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, del, LlvmContext.Null(L.Ptr)), dead, call));
        _b.PositionAtEnd(dead);
        // .NET fails the same way (a callback on a collected delegate): there is no managed caller to throw to.
        CallRuntime("csrt_unsupported_method", L.Void, [L.Ptr],
            _m.CString("a native callback was made on a delegate that has been garbage collected: keep the delegate passed to Marshal.GetFunctionPointerForDelegate reachable while native code can call it"));
        _b.Unreachable();
        _b.PositionAtEnd(call);

        var args = new List<LLVMValueRef>();
        for (var i = 0; i < invoke.Parameters.Length; i++)
        {
            var value = ParamOf((uint)i);
            args.Add(shape.BoolParameterSizes[i] > 0 ? _b.ICmp(LLVMIntPredicate.NE, value, L.ConstInt(shape.NativeParameters[i], 0)) : value);
        }
        List<LLVMTypeRef> managed = [L.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? T.Value(p.Type) : L.Ptr);
        var returnType = invoke.ReturnsVoid ? L.Void : T.Value(invoke.ReturnType);
        var fnType = L.FunctionType(returnType, [.. managed]);
        var (fencePad, wasmBarrier) = _m.BeginNativeExceptionFence(_b, _fn.Fn);
        var result = InvokeDelegate(del, returnType, (target, fn) => _b.Call(fnType, fn, [target, .. args]));
        _m.EndNativeExceptionFenceNormal(_b, wasmBarrier);
        if (invoke.ReturnsVoid) _b.RetVoid();
        else _b.Ret(shape.BoolReturnSize > 0 ? _b.Cast(shape.BoolReturnSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, result, shape.NativeReturn) : result);
        _m.EmitNativeExceptionFencePad(_b, fencePad, wasmBarrier);
        Finish();
    }

    /// <summary>R thunk(boxed native pointer, args...): the delegate wrapping a native function pointer calls it with the C ABI.</summary>
    internal void EmitNativeInvokeThunk(INamedTypeSymbol type, ModuleCodeGen.MarshalledShape shape, SyntaxNode syntax)
    {
        var invoke = shape.Invoke;
        var box = ParamOf(0);
        var native = _b.Load(L.Ptr, _b.InBoundsGep(L.I8, box, [L.ConstInt(L.I64, 8)]), "native");
        var args = new List<LLVMValueRef>();
        for (var i = 0; i < invoke.Parameters.Length; i++)
        {
            var value = ParamOf((uint)i + 1);
            args.Add(shape.BoolParameterSizes[i] > 0
                ? _b.Cast(shape.BoolParameterSizes[i] == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, shape.NativeParameters[i])
                : value);
        }
        var nativeType = L.FunctionType(shape.NativeReturn, [.. shape.NativeParameters]);
        var call = _b.Call(nativeType, native, [.. args]);
        // Sub-int arguments are extended by the caller (zeroext/signext), as clang declares them.
        LLVMAttributeRef Enum(string name) =>
            Native.LLVMCreateEnumAttribute(L.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), 0);
        for (var i = 0; i < shape.NativeParameters.Length; i++)
            if (shape.NativeParameters[i] is { IsInteger: true, IntWidth: < 32 })
            {
                var signed = shape.BoolParameterSizes[i] > 0 ? shape.BoolParameterSizes[i] == 2 : TypeMapper.IsSigned(invoke.Parameters[i].Type);
                Native.LLVMAddCallSiteAttribute(call, (uint)i + 1, Enum(signed ? "signext" : "zeroext"));
            }
        if (!invoke.ReturnsVoid && shape.NativeReturn is { IsInteger: true, IntWidth: < 32 })
        {
            var signed = shape.BoolReturnSize > 0 ? shape.BoolReturnSize == 2 : TypeMapper.IsSigned(invoke.ReturnType);
            Native.LLVMAddCallSiteAttribute(call, 0, Enum(signed ? "signext" : "zeroext"));
        }
        if (invoke.ReturnsVoid) _b.RetVoid();
        else _b.Ret(shape.BoolReturnSize > 0 ? _b.ICmp(LLVMIntPredicate.NE, call, L.ConstInt(shape.NativeReturn, 0)) : call);
        Finish();
    }
}
