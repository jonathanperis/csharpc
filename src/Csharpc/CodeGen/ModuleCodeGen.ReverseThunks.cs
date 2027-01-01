using System.Runtime.InteropServices;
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
/// address the corelib reads through CoreIntrinsics.ReverseThunkTable&lt;TDelegate&gt; (or ReverseThunkTableOf for
/// untyped Delegate parameters / fields via <see cref="ReverseThunkLookupFn"/>).
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>Distinct delegates of one type that can be live native callbacks at once.</summary>
    internal const int ReverseThunkSlots = 32;

    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _reverseThunkTables = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _nativeInvokeThunks = new(SymbolEqualityComparer.Default);
    private LLVMValueRef _reverseThunkMapHead;
    private LoweredFunction? _reverseThunkLookupFn;
    private bool _usesDelegateThunkMap;
    private int _delegateThunkMapScanned;
    private readonly List<(LLVMValueRef Mt, LLVMValueRef Table)> _reverseThunkEntries = [];

    /// <summary>A delegate type of the program the reverse thunks can be made for (a concrete, non-generic type).</summary>
    internal static bool CanMarshalDelegate(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Delegate, IsGenericType: false, DelegateInvokeMethod: not null };

    internal sealed record DelegateParam(
        ParamKind Kind,
        ITypeSymbol Type,
        LLVMTypeRef NativeType,
        RefKind RefKind = RefKind.None,
        bool HasIn = false,
        bool HasOut = false,
        int BoolSize = 4,
        bool Unicode = false,
        int StringEncoding = 0,
        MarshalSpec? ArraySpec = null);

    /// <summary>What a delegate's Invoke looks like to C.</summary>
    internal sealed record MarshalledShape(
        DelegateParam[] Params,
        LLVMTypeRef[] NativeParameters,
        LLVMTypeRef NativeReturn,
        ParamKind ReturnKind,
        int BoolReturnSize,
        bool ReturnUnicode,
        int ReturnStringEncoding,
        bool SetLastError,
        IMethodSymbol Invoke);

    internal LoweredFunction ReverseThunkLookupFn()
    {
        _usesDelegateThunkMap = true;
        if (_reverseThunkLookupFn is { } existing) return existing;
        _reverseThunkMapHead = Module.AddGlobal("csharpc.reversethunk_map.head", Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
        var fnType = Llvm.FunctionType(Types.NativeInt, Llvm.Ptr);
        var fn = SyntheticFunction("csharpc.reversethunk.lookup", fnType, (g, _) => g.EmitReverseThunkLookup(_reverseThunkMapHead));
        return (_reverseThunkLookupFn = new LoweredFunction(fn, fnType)).Value;
    }

    internal bool EmitDelegateThunkMapRound()
    {
        if (!_usesDelegateThunkMap) return false;
        var added = false;
        while (_delegateThunkMapScanned < _delegateTypes.Count)
        {
            var type = _delegateTypes[_delegateThunkMapScanned++];
            if (!CanMarshalDelegate(type)) continue;
            var invoke = type.DelegateInvokeMethod!;
            if (!TryMarshalledSignature(invoke, type, out _, out _)) continue;
            if (HasStructByValue(invoke) && !CanBuildNativeShape(invoke)) continue;
            var table = ReverseThunkTable(type, null!);
            var mt = DelegateMethodTable(type);
            _reverseThunkEntries.Add((mt, table));
            added = true;
        }
        return added;
    }

    internal void FinishDelegateThunkMap()
    {
        if (!_usesDelegateThunkMap || _reverseThunkMapHead.IsNull) return;
        var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr);
        var entries = new LLVMValueRef[_reverseThunkEntries.Count + 1];
        for (var i = 0; i < _reverseThunkEntries.Count; i++)
            entries[i] = Llvm.ConstStruct(_reverseThunkEntries[i].Mt, _reverseThunkEntries[i].Table);
        entries[^1] = Llvm.ConstStruct(LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr));
        var tableInit = LlvmContext.ConstArray(entryType, entries);
        var tableGlobal = Module.AddGlobal("csharpc.reversethunk_map.table", Native.LLVMTypeOf(tableInit), tableInit, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetInitializer(_reverseThunkMapHead, tableGlobal);
    }

    private bool CanBuildNativeShape(IMethodSymbol invoke)
    {
        try { _ = NativeShapeOf(invoke); return true; }
        catch (CompileError) { return false; }
    }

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
        var name = "csharpc.reversethunks." + Mangler.Type(type);
        var table = Module.AddGlobal(name, tableType, linkage: LLVMLinkage.Internal);
        _reverseThunkTables[type] = table;
        try
        {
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
        if (HasStructByValue(invoke)) return _nativeInvokeThunks[type] = StructNativeInvokeThunk(type, invoke, shape.SetLastError);
        List<LLVMTypeRef> managed = [Llvm.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var managedReturn = invoke.ReturnsVoid ? Llvm.Void : Types.Value(invoke.ReturnType);
        var fnType = Llvm.FunctionType(managedReturn, [.. managed]);
        var thunk = SyntheticFunction("csharpc.nativeinvoke." + Mangler.Type(type), fnType, (g, syntax) => g.EmitNativeInvokeThunk(type, shape, syntax));
        MarkAddressSignificant(thunk);
        _nativeInvokeThunks[type] = thunk;
        return thunk;
    }

    private MarshalledShape MarshalledSignature(IMethodSymbol invoke, INamedTypeSymbol type, IOperation at) =>
        TryMarshalledSignature(invoke, type, out var shape, out var error) ? shape!
        : throw CompileError.Unsupported(error!, at);

    private bool TryMarshalledSignature(IMethodSymbol invoke, INamedTypeSymbol type, out MarshalledShape? shape, out string? error)
    {
        var (charSet, setLastError) = UnmanagedFunctionPointerInfo(type);
        var defaultCharSetInt = charSet switch { CharSet.Unicode => 3, CharSet.Auto => 4, _ => 2 };
        var unicodeDefault = defaultCharSetInt == 3 || (defaultCharSetInt == 4 && Types.Target.IsWindows);
        // Matches .NET: DisableRuntimeMarshalling on the delegate type's declaring assembly makes bool (i8) and
        // char (i16) blittable, keeping TryMarshalledSignature in lockstep with NativeShapeOf / NativeCallStub.
        var disableMarshalling = HasDisableRuntimeMarshalling(invoke);

        List<DelegateParam> paramSpecs = [];
        List<LLVMTypeRef> native = [];

        try
        {
        for (var i = 0; i < invoke.Parameters.Length; i++)
        {
            var p = invoke.Parameters[i];
            var (hasIn, hasOut, marshalAs) = ParameterMarshalInfo(invoke, i);
            var pType = CoreLib.Map(p.Type);
            if (p.RefKind != RefKind.None)
            {
                var effIn = hasIn || p.RefKind != RefKind.Out;
                var effOut = hasOut || p.RefKind is RefKind.Out or RefKind.Ref;
                if (hasIn && !hasOut && p.RefKind == RefKind.Ref) effOut = false;
                if (pType.SpecialType == SpecialType.System_String)
                {
                    var enc = StringEncodingFor(marshalAs, defaultCharSetInt);
                    paramSpecs.Add(new DelegateParam(ParamKind.String, pType, Llvm.Ptr, p.RefKind, effIn, effOut, StringEncoding: enc));
                    native.Add(Llvm.Ptr);
                }
                else if (pType.SpecialType == SpecialType.System_Boolean)
                {
                    if (disableMarshalling)
                    {
                        paramSpecs.Add(new DelegateParam(ParamKind.ByRef, pType, Llvm.Ptr, p.RefKind, effIn, effOut));
                    }
                    else
                    {
                        var bs = BoolMarshalSize(marshalAs, i);
                        paramSpecs.Add(new DelegateParam(ParamKind.Bool, pType, Llvm.Ptr, p.RefKind, effIn, effOut, BoolSize: bs));
                    }
                    native.Add(Llvm.Ptr);
                }
                else if (pType.SpecialType == SpecialType.System_Char)
                {
                    if (disableMarshalling)
                    {
                        paramSpecs.Add(new DelegateParam(ParamKind.ByRef, pType, Llvm.Ptr, p.RefKind, effIn, effOut));
                    }
                    else
                    {
                        var uni = CharUnicodeFor(marshalAs, unicodeDefault);
                        paramSpecs.Add(new DelegateParam(ParamKind.Char, pType, Llvm.Ptr, p.RefKind, effIn, effOut, Unicode: uni));
                    }
                    native.Add(Llvm.Ptr);
                }
                else if (IsBlittable(pType))
                {
                    paramSpecs.Add(new DelegateParam(ParamKind.ByRef, pType, Llvm.Ptr, p.RefKind, effIn, effOut));
                    native.Add(Llvm.Ptr);
                }
                else
                {
                    shape = null;
                    error = $"delegate '{type}' marshalled to native code: by-reference parameter '{p.Name}' of non-blittable type '{p.Type}'";
                    return false;
                }
                continue;
            }

            switch (pType)
            {
                case { SpecialType: SpecialType.System_Boolean }:
                {
                    var size = disableMarshalling ? 1 : BoolMarshalSize(marshalAs, i);
                    var nt = Llvm.IntType(size * 8);
                    paramSpecs.Add(new DelegateParam(ParamKind.Bool, pType, nt, BoolSize: size));
                    native.Add(nt);
                    break;
                }
                case { SpecialType: SpecialType.System_Char }:
                {
                    var uni = disableMarshalling || CharUnicodeFor(marshalAs, unicodeDefault);
                    var nt = uni ? Llvm.I16 : Llvm.I8;
                    paramSpecs.Add(new DelegateParam(ParamKind.Char, pType, nt, Unicode: uni));
                    native.Add(nt);
                    break;
                }
                case { SpecialType: SpecialType.System_String }:
                {
                    var enc = StringEncodingFor(marshalAs, defaultCharSetInt);
                    paramSpecs.Add(new DelegateParam(ParamKind.String, pType, Llvm.Ptr, StringEncoding: enc));
                    native.Add(Llvm.Ptr);
                    break;
                }
                case IArrayTypeSymbol { Rank: 1, ElementType: var element } when IsBlittable(CoreLib.Map(element)):
                {
                    var effIn = hasIn || !hasOut;
                    var effOut = hasOut;
                    paramSpecs.Add(new DelegateParam(ParamKind.Array, pType, Llvm.Ptr, HasIn: effIn, HasOut: effOut, ArraySpec: marshalAs));
                    native.Add(Llvm.Ptr);
                    break;
                }
                case INamedTypeSymbol { TypeKind: TypeKind.Delegate } delType when CanMarshalDelegate(delType):
                {
                    paramSpecs.Add(new DelegateParam(ParamKind.Delegate, pType, Llvm.Ptr));
                    native.Add(Llvm.Ptr);
                    break;
                }
                default:
                {
                    if (!IsBlittable(pType))
                    {
                        shape = null;
                        error = $"delegate '{type}' marshalled to native code: parameter '{p.Name}' of type '{p.Type}'";
                        return false;
                    }
                    var nt = Types.Value(pType);
                    paramSpecs.Add(new DelegateParam(ParamKind.Direct, pType, nt));
                    native.Add(nt);
                    break;
                }
            }
        }

        LLVMTypeRef ret;
        var retKind = ParamKind.Direct;
        var boolReturnSize = 0;
        var returnUnicode = false;
        var returnEncoding = 0;
        var retMarshal = ParameterMarshalInfo(invoke, -1).MarshalAs;
        var retType = CoreLib.Map(invoke.ReturnType);
        if (invoke.ReturnsVoid)
        {
            ret = Llvm.Void;
        }
        else if (invoke.RefKind != RefKind.None)
        {
            shape = null;
            error = $"delegate '{type}' marshalled to native code: by-reference return";
            return false;
        }
        else if (retType.SpecialType == SpecialType.System_Boolean)
        {
            retKind = ParamKind.Bool;
            boolReturnSize = disableMarshalling ? 1 : BoolMarshalSize(retMarshal, -1);
            ret = Llvm.IntType(boolReturnSize * 8);
        }
        else if (retType.SpecialType == SpecialType.System_Char)
        {
            retKind = ParamKind.Char;
            returnUnicode = disableMarshalling || CharUnicodeFor(retMarshal, unicodeDefault);
            ret = returnUnicode ? Llvm.I16 : Llvm.I8;
        }
        else if (retType.SpecialType == SpecialType.System_String)
        {
            retKind = ParamKind.String;
            returnEncoding = StringEncodingFor(retMarshal, defaultCharSetInt);
            ret = Llvm.Ptr;
        }
        else if (retType is INamedTypeSymbol { TypeKind: TypeKind.Delegate } retDel && CanMarshalDelegate(retDel))
        {
            retKind = ParamKind.Delegate;
            ret = Llvm.Ptr;
        }
        else if (IsBlittable(retType))
        {
            ret = Types.Value(retType);
        }
        else
        {
            shape = null;
            error = $"delegate '{type}' marshalled to native code: return type '{invoke.ReturnType}'";
            return false;
        }

        shape = new MarshalledShape([.. paramSpecs], [.. native], ret, retKind, boolReturnSize, returnUnicode, returnEncoding, setLastError, invoke);
        error = null;
        return true;
        }
        catch (MarshalDirectivePInvokeException md)
        {
            shape = null;
            error = md.Message;
            return false;
        }
    }

    private static bool HasStructByValue(IMethodSymbol invoke) =>
        IsStructByValue(invoke.ReturnType) || invoke.Parameters.Any(p => p.RefKind == RefKind.None && IsStructByValue(p.Type));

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
                case ParamKind.Direct or ParamKind.ByRef or ParamKind.Bool or ParamKind.Char:
                    args.Add(adapter.Param(next));
                    break;
                case ParamKind.Struct:
                {
                    var coerced = CoercedStruct(p.NativeTypes);
                    var slotType = LargerOf(p.StructType, coerced);
                    var slot = b.Alloca(slotType, "abi");
                    if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(coerced))
                        b.Store(LlvmContext.Null(slotType), slot);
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
            case ParamKind.Direct or ParamKind.Bool or ParamKind.Char:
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

    private LLVMValueRef StructNativeInvokeThunk(INamedTypeSymbol type, IMethodSymbol invoke, bool setLastError)
    {
        var stub = NativeCallStub(invoke) ?? throw new InvalidOperationException("a struct signature always has a call stub");
        List<LLVMTypeRef> managed = [Llvm.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var fnType = Llvm.FunctionType(invoke.ReturnsVoid ? Llvm.Void : Types.Value(invoke.ReturnType), [.. managed]);
        var thunk = Module.AddFunction("csharpc.nativeinvoke." + Mangler.Type(type), fnType);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        MarkAddressSignificant(thunk);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(thunk, "entry"));
        var native = b.Load(Llvm.Ptr, b.InBoundsGep(Llvm.I8, thunk.Param(0), [Llvm.ConstInt(Llvm.I64, 8)]), "native");
        List<LLVMValueRef> args = [native];
        for (var i = 0; i < invoke.Parameters.Length; i++) args.Add(thunk.Param((uint)i + 1));
        if (setLastError)
        {
            var clear = Runtime("csrt_pinvoke_clear_errno", Llvm.Void);
            b.Call(clear.Type, clear.Fn, []);
        }
        var result = b.Call(stub.Type, stub.Fn, [.. args]);
        if (setLastError)
        {
            var save = Runtime("csrt_pinvoke_save_errno", Llvm.Void);
            b.Call(save.Type, save.Fn, []);
        }
        if (invoke.ReturnsVoid) b.RetVoid();
        else b.Ret(result);
        return thunk;
    }

    /// <summary>Sub-int arguments and results are extended by the caller (zeroext/signext), as clang declares them.</summary>
    private void AddNativeAbiAttributes(LLVMValueRef fn, MarshalledShape shape)
    {
        for (var i = 0; i < shape.Params.Length; i++)
        {
            var p = shape.Params[i];
            if (p.RefKind == RefKind.None && shape.NativeParameters[i] is { IsInteger: true, IntWidth: < 32 })
            {
                var signed = p.Kind == ParamKind.Bool ? p.BoolSize == 2
                    : p.Kind == ParamKind.Char ? false
                    : TypeMapper.IsSigned(shape.Invoke.Parameters[i].Type);
                Native.LLVMAddAttributeAtIndex(fn, (uint)i + 1, ExtensionAttr(signed));
            }
        }
        if (!shape.Invoke.ReturnsVoid && shape.NativeReturn is { IsInteger: true, IntWidth: < 32 })
        {
            var signed = shape.ReturnKind == ParamKind.Bool ? shape.BoolReturnSize == 2
                : shape.ReturnKind == ParamKind.Char ? false
                : TypeMapper.IsSigned(shape.Invoke.ReturnType);
            Native.LLVMAddAttributeAtIndex(fn, 0, ExtensionAttr(signed));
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

    /// <summary>Lookup pool address by delegate instance's runtime method table (returns 0 for null, -2 if unknown).</summary>
    internal void EmitReverseThunkLookup(LLVMValueRef headGlobal)
    {
        var del = ParamOf(0);
        var checkNull = NewBlock("rt.check");
        var isNull = NewBlock("rt.null");
        var loopCond = NewBlock("rt.loop");
        var loopBody = NewBlock("rt.body");
        var found = NewBlock("rt.found");
        var miss = NewBlock("rt.miss");

        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, del, LlvmContext.Null(L.Ptr)), isNull, checkNull);
        _b.PositionAtEnd(isNull);
        _b.Ret(L.ConstInt(T.NativeInt, 0));

        _b.PositionAtEnd(checkNull);
        var mt = _b.Load(L.Ptr, del, "del.mt");
        var curSlot = NewTemp(L.Ptr, "rt.cur");
        _b.Store(_b.Load(L.Ptr, headGlobal), curSlot);
        _b.Br(loopCond);

        _b.PositionAtEnd(loopCond);
        var cur = _b.Load(L.Ptr, curSlot);
        var nodeMt = _b.Load(L.Ptr, cur);
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, nodeMt, LlvmContext.Null(L.Ptr)), miss, loopBody);

        _b.PositionAtEnd(loopBody);
        var next = _b.InBoundsGep(L.Ptr, cur, [L.ConstInt(L.I64, 2)]);
        _b.Store(next, curSlot);
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, nodeMt, mt), found, loopCond);

        _b.PositionAtEnd(found);
        var table = _b.Load(L.Ptr, _b.InBoundsGep(L.Ptr, cur, [L.ConstInt(L.I64, 1)]));
        _b.Ret(_b.Cast(LLVMOpcode.PtrToInt, table, T.NativeInt));

        _b.PositionAtEnd(miss);
        _b.Ret(L.ConstInt(T.NativeInt, -2));
        Finish();
    }

    private LLVMValueRef ReadReverseArrayCount(ModuleCodeGen.MarshalledShape shape, int spi)
    {
        var sp = shape.Params[spi];
        var raw = ParamOf((uint)spi);
        if (sp.RefKind == RefKind.None)
        {
            if (sp.Kind == ModuleCodeGen.ParamKind.Bool)
                return _b.Cast(LLVMOpcode.ZExt, _b.ICmp(LLVMIntPredicate.NE, raw, L.ConstInt(raw.Type, 0)), L.I64);
            return ConvertIntegralToI64(raw, sp.Type);
        }

        // By-ref SizeParamIndex passes a pointer to native scalar storage; null pointer yields length 0.
        var elemType = sp.Kind == ModuleCodeGen.ParamKind.Bool ? L.IntTypeOf(sp.BoolSize * 8) : T.Storage(sp.Type);
        if (elemType.Kind != LLVMTypeKind.Integer && elemType.Kind != LLVMTypeKind.Pointer)
            return L.ConstInt(L.I64, 0);

        var slot = _allocas.Alloca(L.I64, "revarr.cnt");
        _b.Store(L.ConstInt(L.I64, 0), slot);
        var nn = NewBlock("revarr.cnt.nn");
        var done = NewBlock("revarr.cnt.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, raw, LlvmContext.Null(L.Ptr)), nn, done);
        _b.PositionAtEnd(nn);
        var loaded = _b.Load(elemType, raw);
        var converted = sp.Kind == ModuleCodeGen.ParamKind.Bool
            ? _b.Cast(LLVMOpcode.ZExt, _b.ICmp(LLVMIntPredicate.NE, loaded, L.ConstInt(elemType, 0)), L.I64)
            : ConvertIntegralToI64(loaded, sp.Type);
        _b.Store(converted, slot);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I64, slot);
    }

    private LLVMValueRef ConvertIntegralToI64(LLVMValueRef value, ITypeSymbol type)
    {
        if (value.Type == L.I64) return value;
        if (value.Type.Kind == LLVMTypeKind.Pointer) return _b.Cast(LLVMOpcode.PtrToInt, value, L.I64);
        var signed = TypeMapper.IsSigned(type);
        return value.Type.IntWidth < 64
            ? _b.Cast(signed ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, L.I64)
            : _b.Cast(LLVMOpcode.Trunc, value, L.I64);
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
        CallRuntime("csrt_unsupported_method", L.Void, [L.Ptr],
            _m.CString("a native callback was made on a delegate that has been garbage collected: keep the delegate passed to Marshal.GetFunctionPointerForDelegate reachable while native code can call it"));
        _b.Unreachable();
        _b.PositionAtEnd(call);
        var (fencePad, wasmBarrier) = _m.BeginNativeExceptionFence(_b, _fn.Fn);

        var args = new List<LLVMValueRef>();
        List<(LLVMValueRef Slot, LLVMValueRef NativePtr, ModuleCodeGen.DelegateParam Param)> byRefWritebacks = [];
        List<(LLVMValueRef ManagedArr, LLVMValueRef NativePtr, LLVMValueRef Bytes, ITypeSymbol ElemType)> arrayWritebacks = [];

        for (var i = 0; i < shape.Params.Length; i++)
        {
            var p = shape.Params[i];
            var value = ParamOf((uint)i);
            if (p.RefKind != RefKind.None)
            {
                if (p.Kind == ModuleCodeGen.ParamKind.ByRef)
                {
                    args.Add(value);
                }
                else
                {
                    var mType = p.Kind == ModuleCodeGen.ParamKind.Bool ? L.I8
                        : p.Kind == ModuleCodeGen.ParamKind.Char ? L.I16
                        : L.Ptr;
                    var managedSlot = _allocas.Alloca(mType, "rev.ref");
                    if (p.HasIn)
                    {
                        var nonNullIn = NewBlock("revin.nn");
                        var zeroIn = NewBlock("revin.zero");
                        var doneIn = NewBlock("revin.done");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), nonNullIn, zeroIn);
                        _b.PositionAtEnd(nonNullIn);
                        LLVMValueRef inVal = p.Kind switch
                        {
                            ModuleCodeGen.ParamKind.Bool => _b.Cast(LLVMOpcode.ZExt,
                                _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.IntTypeOf(p.BoolSize * 8), value), L.ConstInt(L.IntTypeOf(p.BoolSize * 8), 0)), L.I8),
                            ModuleCodeGen.ParamKind.Char => p.Unicode ? _b.Load(L.I16, value) : _b.Cast(LLVMOpcode.ZExt, _b.Load(L.I8, value), L.I16),
                            _ => CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1],
                                _b.Load(L.Ptr, value), L.ConstInt(L.I32, p.StringEncoding), L.False),
                        };
                        _b.Store(inVal, managedSlot);
                        _b.Br(doneIn);
                        _b.PositionAtEnd(zeroIn);
                        _b.Store(LlvmContext.Null(mType), managedSlot);
                        _b.Br(doneIn);
                        _b.PositionAtEnd(doneIn);
                    }
                    else
                    {
                        _b.Store(LlvmContext.Null(mType), managedSlot);
                    }
                    args.Add(managedSlot);
                    if (p.HasOut) byRefWritebacks.Add((managedSlot, value, p));
                }
                continue;
            }

            switch (p.Kind)
            {
                case ModuleCodeGen.ParamKind.Direct:
                    args.Add(value);
                    break;
                case ModuleCodeGen.ParamKind.Bool:
                    args.Add(_b.ICmp(LLVMIntPredicate.NE, value, L.ConstInt(p.NativeType, 0)));
                    break;
                case ModuleCodeGen.ParamKind.Char:
                    args.Add(p.Unicode ? value : _b.Cast(LLVMOpcode.ZExt, value, L.I16));
                    break;
                case ModuleCodeGen.ParamKind.String:
                    args.Add(CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1],
                        value, L.ConstInt(L.I32, p.StringEncoding), L.False));
                    break;
                case ModuleCodeGen.ParamKind.Delegate:
                {
                    var thunks = _m.DelegateThunksMethod("FromPointerOrNull", (INamedTypeSymbol)p.Type);
                    args.Add(DirectCall(thunks, [_b.Cast(LLVMOpcode.PtrToInt, value, T.NativeInt)]));
                    break;
                }
                case ModuleCodeGen.ParamKind.Array:
                {
                    var elemType = S(((IArrayTypeSymbol)p.Type).ElementType);
                    LLVMValueRef count;
                    if (p.ArraySpec?.SizeParamIndex is { } spi && spi >= 0 && spi < shape.Params.Length)
                        count = ReadReverseArrayCount(shape, spi);
                    else
                        count = L.ConstInt(L.I64, p.ArraySpec?.SizeConst ?? 1);
                    count = _b.Select(_b.ICmp(LLVMIntPredicate.SGT, count, L.ConstInt(L.I64, 0)), count, L.ConstInt(L.I64, 0));
                    var arrSlot = _allocas.Alloca(L.Ptr, "rev.arr");
                    _b.Store(LlvmContext.Null(L.Ptr), arrSlot);
                    var bytes = _b.BinOp(LLVMOpcode.Mul, count, L.ConstInt(L.I64, (long)T.Target.SizeOf(T.Storage(elemType))));
                    var nn = NewBlock("revarr.nn");
                    var doneArr = NewBlock("revarr.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), nn, doneArr);
                    _b.PositionAtEnd(nn);
                    var arr = NewArray(elemType, count);
                    if (p.HasIn)
                    {
                        var data0 = ArrayElementAddress(arr, elemType, L.ConstInt(L.I64, 0));
                        MemMove(data0, value, bytes, noReferences: true);
                    }
                    _b.Store(arr, arrSlot);
                    _b.Br(doneArr);
                    _b.PositionAtEnd(doneArr);
                    var finalArr = _b.Load(L.Ptr, arrSlot);
                    args.Add(finalArr);
                    if (p.HasOut) arrayWritebacks.Add((finalArr, value, bytes, elemType));
                    break;
                }
            }
        }

        List<LLVMTypeRef> managed = [L.Ptr];
        foreach (var p in invoke.Parameters) managed.Add(p.RefKind == RefKind.None ? T.Value(p.Type) : L.Ptr);
        var returnType = invoke.ReturnsVoid ? L.Void : T.Value(invoke.ReturnType);
        var fnType = L.FunctionType(returnType, [.. managed]);
        var result = InvokeDelegate(del, returnType, (target, fn) => _b.Call(fnType, fn, [target, .. args]));

        foreach (var (mSlot, nativePtr, p) in byRefWritebacks)
        {
            var nn = NewBlock("revout.nn");
            var doneOut = NewBlock("revout.done");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, nativePtr, LlvmContext.Null(L.Ptr)), nn, doneOut);
            _b.PositionAtEnd(nn);
            switch (p.Kind)
            {
                case ModuleCodeGen.ParamKind.Bool:
                {
                    var nt = L.IntTypeOf(p.BoolSize * 8);
                    var b = _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.I8, mSlot), L.ConstInt(L.I8, 0));
                    _b.Store(_b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, b, nt), nativePtr);
                    break;
                }
                case ModuleCodeGen.ParamKind.Char:
                {
                    var ch = _b.Load(L.I16, mSlot);
                    _b.Store(p.Unicode ? ch : _b.Cast(LLVMOpcode.Trunc, ch, L.I8), nativePtr);
                    break;
                }
                case ModuleCodeGen.ParamKind.String:
                {
                    var mStr = _b.Load(L.Ptr, mSlot);
                    var nStr = CallRuntime("csrt_pinvoke_string_to_cotask", L.Ptr, [L.Ptr, L.I32], mStr, L.ConstInt(L.I32, p.StringEncoding));
                    _b.Store(nStr, nativePtr);
                    break;
                }
            }
            _b.Br(doneOut);
            _b.PositionAtEnd(doneOut);
        }

        foreach (var (mArr, nativePtr, bytes, elemType) in arrayWritebacks)
        {
            var nn = NewBlock("revarrout.nn");
            var doneOut = NewBlock("revarrout.done");
            _b.CondBr(_b.BinOp(LLVMOpcode.And,
                _b.ICmp(LLVMIntPredicate.NE, mArr, LlvmContext.Null(L.Ptr)),
                _b.ICmp(LLVMIntPredicate.NE, nativePtr, LlvmContext.Null(L.Ptr))), nn, doneOut);
            _b.PositionAtEnd(nn);
            var data0 = ArrayElementAddress(mArr, elemType, L.ConstInt(L.I64, 0));
            MemMove(nativePtr, data0, bytes, noReferences: true);
            _b.Br(doneOut);
            _b.PositionAtEnd(doneOut);
        }

        if (invoke.ReturnsVoid)
        {
            _m.EndNativeExceptionFenceNormal(_b, wasmBarrier);
            _b.RetVoid();
        }
        else
        {
            LLVMValueRef retVal = shape.ReturnKind switch
            {
                ModuleCodeGen.ParamKind.Bool => _b.Cast(shape.BoolReturnSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, result, shape.NativeReturn),
                ModuleCodeGen.ParamKind.Char => shape.ReturnUnicode ? result : _b.Cast(LLVMOpcode.Trunc, result, L.I8),
                ModuleCodeGen.ParamKind.String => CallRuntime("csrt_pinvoke_string_to_cotask", L.Ptr, [L.Ptr, L.I32],
                    result, L.ConstInt(L.I32, shape.ReturnStringEncoding)),
                ModuleCodeGen.ParamKind.Delegate => _b.Cast(LLVMOpcode.IntToPtr,
                    DirectCall(_m.DelegateThunksMethod("GetPointerOrNull"),
                        [result, _b.Cast(LLVMOpcode.PtrToInt, _m.ReverseThunkTable((INamedTypeSymbol)S(invoke.ReturnType), null!), T.NativeInt)]),
                    L.Ptr),
                _ => result,
            };
            _m.EndNativeExceptionFenceNormal(_b, wasmBarrier);
            _b.Ret(retVal);
        }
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
        List<LLVMValueRef> temps = [];
        List<(LLVMValueRef NativeSlot, LLVMValueRef OrigPtr, LLVMValueRef ManagedPtr, ModuleCodeGen.DelegateParam Param)> byRefOut = [];

        for (var i = 0; i < shape.Params.Length; i++)
        {
            var p = shape.Params[i];
            var value = ParamOf((uint)i + 1);
            if (p.RefKind != RefKind.None)
            {
                if (p.Kind == ModuleCodeGen.ParamKind.ByRef)
                {
                    args.Add(value);
                }
                else if (p.Kind == ModuleCodeGen.ParamKind.Bool)
                {
                    var nt = L.IntTypeOf(p.BoolSize * 8);
                    var nSlot = _allocas.Alloca(nt, "fwd.rbool");
                    if (p.HasIn)
                    {
                        var b = _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.I8, value), L.ConstInt(L.I8, 0));
                        _b.Store(_b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, b, nt), nSlot);
                    }
                    else
                    {
                        _b.Store(LlvmContext.Null(nt), nSlot);
                    }
                    args.Add(nSlot);
                    if (p.HasOut) byRefOut.Add((nSlot, default, value, p));
                }
                else if (p.Kind == ModuleCodeGen.ParamKind.Char)
                {
                    var nt = p.Unicode ? L.I16 : L.I8;
                    var nSlot = _allocas.Alloca(nt, "fwd.rchar");
                    if (p.HasIn)
                    {
                        var ch = _b.Load(L.I16, value);
                        _b.Store(p.Unicode ? ch : _b.Cast(LLVMOpcode.Trunc, ch, L.I8), nSlot);
                    }
                    else
                    {
                        _b.Store(LlvmContext.Null(nt), nSlot);
                    }
                    args.Add(nSlot);
                    if (p.HasOut) byRefOut.Add((nSlot, default, value, p));
                }
                else
                {
                    var nSlot = _allocas.Alloca(L.Ptr, "fwd.rstr");
                    LLVMValueRef orig = default;
                    if (p.HasIn)
                    {
                        orig = CallRuntime("csrt_pinvoke_string_to_cotask", L.Ptr, [L.Ptr, L.I32],
                            _b.Load(L.Ptr, value), L.ConstInt(L.I32, p.StringEncoding));
                        _b.Store(orig, nSlot);
                    }
                    else
                    {
                        _b.Store(LlvmContext.Null(L.Ptr), nSlot);
                    }
                    args.Add(nSlot);
                    byRefOut.Add((nSlot, orig, value, p));
                }
                continue;
            }

            switch (p.Kind)
            {
                case ModuleCodeGen.ParamKind.Direct:
                    args.Add(value);
                    break;
                case ModuleCodeGen.ParamKind.Bool:
                    args.Add(_b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, p.NativeType));
                    break;
                case ModuleCodeGen.ParamKind.Char:
                    args.Add(p.Unicode ? value : _b.Cast(LLVMOpcode.Trunc, value, L.I8));
                    break;
                case ModuleCodeGen.ParamKind.String:
                {
                    var ns = CallRuntime("csrt_pinvoke_string_to_native", L.Ptr, [L.Ptr, L.I32], value, L.ConstInt(L.I32, p.StringEncoding));
                    temps.Add(ns);
                    args.Add(ns);
                    break;
                }
                case ModuleCodeGen.ParamKind.Array:
                {
                    var element = ((IArrayTypeSymbol)p.Type).ElementType;
                    var data0 = _b.InBoundsGep(T.ArrayHeader(T.Storage(element)), value,
                        [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, 0)]);
                    args.Add(_b.Select(_b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)), LlvmContext.Null(L.Ptr), data0));
                    break;
                }
                case ModuleCodeGen.ParamKind.Delegate:
                {
                    var thunks = _m.DelegateThunksMethod("GetPointerOrNull");
                    var table = _b.Cast(LLVMOpcode.PtrToInt, _m.ReverseThunkTable((INamedTypeSymbol)p.Type, null!), T.NativeInt);
                    args.Add(_b.Cast(LLVMOpcode.IntToPtr, DirectCall(thunks, [value, table]), L.Ptr));
                    break;
                }
            }
        }

        if (shape.SetLastError) CallRuntime("csrt_pinvoke_clear_errno", L.Void, []);
        var nativeType = L.FunctionType(shape.NativeReturn, [.. shape.NativeParameters]);
        var call = _b.Call(nativeType, native, [.. args]);
        if (shape.SetLastError) CallRuntime("csrt_pinvoke_save_errno", L.Void, []);

        LLVMAttributeRef Enum(string name) =>
            Native.LLVMCreateEnumAttribute(L.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), 0);
        for (var i = 0; i < shape.Params.Length; i++)
        {
            var p = shape.Params[i];
            if (p.RefKind == RefKind.None && shape.NativeParameters[i] is { IsInteger: true, IntWidth: < 32 })
            {
                var signed = p.Kind == ModuleCodeGen.ParamKind.Bool ? p.BoolSize == 2
                    : p.Kind == ModuleCodeGen.ParamKind.Char ? false
                    : TypeMapper.IsSigned(invoke.Parameters[i].Type);
                Native.LLVMAddCallSiteAttribute(call, (uint)i + 1, Enum(signed ? "signext" : "zeroext"));
            }
        }
        if (!invoke.ReturnsVoid && shape.NativeReturn is { IsInteger: true, IntWidth: < 32 })
        {
            var signed = shape.ReturnKind == ModuleCodeGen.ParamKind.Bool ? shape.BoolReturnSize == 2
                : shape.ReturnKind == ModuleCodeGen.ParamKind.Char ? false
                : TypeMapper.IsSigned(invoke.ReturnType);
            Native.LLVMAddCallSiteAttribute(call, 0, Enum(signed ? "signext" : "zeroext"));
        }

        foreach (var temp in temps) CallRuntime("csrt_pinvoke_free", L.Void, [L.Ptr], temp);

        foreach (var (nSlot, origPtr, mPtr, p) in byRefOut)
        {
            if (p.Kind == ModuleCodeGen.ParamKind.Bool && p.HasOut)
            {
                var nt = L.IntTypeOf(p.BoolSize * 8);
                var b = _b.ICmp(LLVMIntPredicate.NE, _b.Load(nt, nSlot), L.ConstInt(nt, 0));
                _b.Store(_b.Cast(LLVMOpcode.ZExt, b, L.I8), mPtr);
            }
            else if (p.Kind == ModuleCodeGen.ParamKind.Char && p.HasOut)
            {
                _b.Store(p.Unicode ? _b.Load(L.I16, nSlot) : _b.Cast(LLVMOpcode.ZExt, _b.Load(L.I8, nSlot), L.I16), mPtr);
            }
            else if (p.Kind == ModuleCodeGen.ParamKind.String)
            {
                // Matches .NET ref/out string CoTaskMem ownership: when native code replaces *slot,
                // it must free the incoming buffer itself before overwriting, so origPtr is only freed if unchanged.
                var cur = _b.Load(L.Ptr, nSlot);
                if (p.HasOut)
                {
                    var s = CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1],
                        cur, L.ConstInt(L.I32, p.StringEncoding), L.True);
                    _b.Store(s, mPtr);
                }
                else if (origPtr.Handle != 0)
                {
                    var freeOrig = NewBlock("rstr.free");
                    var freeDone = NewBlock("rstr.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, cur, origPtr), freeOrig, freeDone);
                    _b.PositionAtEnd(freeOrig);
                    CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], origPtr);
                    _b.Br(freeDone);
                    _b.PositionAtEnd(freeDone);
                }
            }
        }

        if (invoke.ReturnsVoid)
        {
            _b.RetVoid();
        }
        else
        {
            LLVMValueRef retVal = shape.ReturnKind switch
            {
                ModuleCodeGen.ParamKind.Bool => _b.ICmp(LLVMIntPredicate.NE, call, L.ConstInt(shape.NativeReturn, 0)),
                ModuleCodeGen.ParamKind.Char => shape.ReturnUnicode ? call : _b.Cast(LLVMOpcode.ZExt, call, L.I16),
                ModuleCodeGen.ParamKind.String => CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1],
                    call, L.ConstInt(L.I32, shape.ReturnStringEncoding), L.True),
                ModuleCodeGen.ParamKind.Delegate => DirectCall(_m.DelegateThunksMethod("FromPointerOrNull", (INamedTypeSymbol)S(invoke.ReturnType)),
                    [_b.Cast(LLVMOpcode.PtrToInt, call, T.NativeInt)]),
                _ => call,
            };
            _b.Ret(retVal);
        }
        Finish();
    }
}
