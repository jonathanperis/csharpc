using System.Runtime.CompilerServices;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Marshal.SizeOf, OffsetOf, PtrToStructure, StructureToPtr and DestroyStructure call sites, plus the
/// shared field-by-field native struct/class marshalling IR emitter used by both Marshal APIs and
/// runtime/PInvoke struct marshalling helpers (<see cref="ModuleCodeGen.NativeLayout"/>).
/// </summary>
public sealed partial class FunctionCodeGen
{
    private LLVMValueRef? TryMarshalLayoutMethod(IMethodSymbol target, IInvocationOperation inv)
    {
        if (target.ContainingType is not { Name: "Marshal", ContainingNamespace: { Name: "InteropServices", ContainingNamespace.Name: "Runtime" } }) return null;
        if (target.Name is not ("SizeOf" or "OffsetOf" or "PtrToStructure" or "StructureToPtr" or "DestroyStructure")) return null;
        var arguments = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToArray();
        var typeArgument = target.TypeArguments.Length == 1 ? S(target.TypeArguments[0]) : null;
        try
        {
            return target.Name switch
            {
                "SizeOf" => MarshalSizeOf(target, inv, arguments, typeArgument),
                "OffsetOf" => MarshalOffsetOf(inv, arguments, typeArgument),
                "PtrToStructure" => MarshalPtrToStructure(target, inv, arguments, typeArgument),
                "StructureToPtr" => MarshalStructureToPtr(inv, arguments, typeArgument),
                _ => MarshalDestroyStructure(inv, arguments, typeArgument),
            };
        }
        catch (ModuleCodeGen.NativeLayoutException e)
        {
            if (e.ParamName is not null) ThrowMarshal("MarshalArgument", _m.LoadStringLiteral(_b, e.Message, cold: true), _m.LoadStringLiteral(_b, e.ParamName, cold: true));
            else if (e.NotMarshalable && target.Name is "SizeOf" or "OffsetOf") ThrowMarshal("MarshalNotMarshalable", _m.LoadStringLiteral(_b, e.Message, cold: true));
            else throw CompileError.Unsupported($"'{target}': {(e.NotMarshalable ? "a type the marshaller refuses" : e.Message)}", inv);
            return target.ReturnsVoid ? default(LLVMValueRef) : LlvmContext.Null(T.Value(S(target.ReturnType)));
        }
    }

    /// <summary>The type an argument of type Type (typeof(X)) or object (the structure) stands for, when it is known statically.</summary>
    private ITypeSymbol? MarshalTypeOf(IOperation argument, bool structure)
    {
        if (!structure) return ExactTypeOf(argument) is { } typeOf && !_m.IsCanonDependent(S(typeOf)) ? S(typeOf) : null;
        var value = argument;
        while (value is IConversionOperation { Operand: var operand } conversion && !conversion.Conversion.IsUserDefined && !conversion.Conversion.IsNumeric && !conversion.Conversion.IsNullable)
            value = operand;
        var type = value is IlValueOperation { BoxedFrom: { } boxed } ? boxed.Type : value.Type;
        type = type is null ? null : S(type);
        if (type is not null && !_m.IsCanonDependent(type) && (type.TypeKind is TypeKind.Struct or TypeKind.Class))
            _m.NoteRuntimeMarshalType(type);
        return type is null || type.SpecialType == SpecialType.System_Object || type.TypeKind is TypeKind.Interface or TypeKind.TypeParameter
            || (!type.IsValueType && !type.IsSealed && type.TypeKind != TypeKind.Array) ? null : type;
    }

    private static bool IsNullConstant(IOperation operation) =>
        operation is IlValueOperation { IsNullLiteral: true } || operation.ConstantValue is { HasValue: true, Value: null };

    private LLVMValueRef LoadRuntimeMarshalHead() => _b.Load(L.Ptr, _m.RuntimeMarshalHead());

    private void NoteStaticMarshalType(ITypeSymbol? type)
    {
        if (type is not null && !_m.IsCanonDependent(type) && (type.TypeKind is TypeKind.Struct or TypeKind.Class))
            _m.NoteRuntimeMarshalType(type);
    }

    private LLVMValueRef MarshalSizeOf(IMethodSymbol target, IInvocationOperation inv, IArgumentOperation[] arguments, ITypeSymbol? typeArgument)
    {
        var parameter = arguments.Length == 1 ? target.OriginalDefinition.Parameters[0].Type : null;
        var takesType = parameter is { Name: "Type", ContainingNamespace.Name: "System" };
        ITypeSymbol? type;
        if (arguments.Length == 0)
        {
            type = typeArgument!;
            ThrowIfGeneric(type, "T");
            if (_m.IsCanonDependent(type))
                return CallCoreLib("MarshalImpl", "SizeOfTypeRuntime", TypeObject(type, inv), LoadRuntimeMarshalHead());
        }
        else if (takesType)
        {
            if (IsNullConstant(arguments[0].Value))
            {
                ThrowMarshalNull("t");
                return L.ConstInt(L.I32, 0);
            }
            type = MarshalTypeOf(arguments[0].Value, structure: false);
            if (type is null)
            {
                var typeVal = EmitArgument(arguments[0], target);
                return CallCoreLib("MarshalImpl", "SizeOfTypeRuntime", typeVal, LoadRuntimeMarshalHead());
            }
            ThrowIfGeneric(type, "t");
        }
        else
        {
            if (IsNullConstant(arguments[0].Value))
            {
                ThrowMarshalNull("structure");
                return L.ConstInt(L.I32, 0);
            }
            type = MarshalTypeOf(arguments[0].Value, structure: true);
            if (type is null && typeArgument is { } t && (t.IsValueType || t.IsSealed) && !_m.IsCanonDependent(t)) type = t;
            NoteStaticMarshalType(typeArgument);
            NoteStaticMarshalType(arguments[0].Value.Type is { } st ? S(st) : null);
            var instance = EmitArgument(arguments[0], target);
            if (type is null)
                return CallCoreLib("MarshalImpl", "SizeOfObjectRuntime", Coerce(instance, S(target.Parameters[0].Type), _m.Compilation.GetSpecialType(SpecialType.System_Object)), LoadRuntimeMarshalHead());
            if (!type.IsValueType) ThrowMarshalIfNull(instance, "structure");
        }
        var layout = _m.NativeLayoutOfType(type, sizeOf: true);
        RegisterMarshalOffsetLayout(layout, inv);
        return L.ConstInt(L.I32, layout.Size);
    }

    private void ThrowMarshalIfNull(LLVMValueRef reference, string paramName)
    {
        var fail = NewBlock("null.arg");
        var ok = NewBlock("arg.ok");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, reference, LlvmContext.Null(L.Ptr)), fail, ok);
        _b.PositionAtEnd(fail);
        CallCoreLib("ThrowHelper", "MarshalArgumentNull", _m.StringLiteral(paramName));
        _b.Unreachable();
        _b.PositionAtEnd(ok);
    }

    private sealed class MarshalOffsetRegistry
    {
        public required LLVMValueRef HeadGlobal { get; init; }
        public LLVMValueRef CurrentHead { get; set; }
        public Dictionary<ITypeSymbol, LLVMValueRef> Nodes { get; } = new(SymbolEqualityComparer.Default);
        public int NextId { get; set; }
    }

    private static readonly ConditionalWeakTable<ModuleCodeGen, MarshalOffsetRegistry> s_marshalOffsetRegistries = new();

    private MarshalOffsetRegistry GetOrCreateMarshalOffsetRegistry() =>
        s_marshalOffsetRegistries.GetValue(_m, m => new MarshalOffsetRegistry
        {
            HeadGlobal = m.Module.AddGlobal("csharpc.marshal_offsets.head", L.Ptr, LlvmContext.Null(L.Ptr), constant: true, linkage: LLVMLinkage.Internal),
            CurrentHead = LlvmContext.Null(L.Ptr),
        });

    private LLVMValueRef? RegisterMarshalOffsetLayout(ModuleCodeGen.NativeLayout layout, IOperation at)
    {
        if (layout.Type is not INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } named) return null;
        if (ModuleCodeGen.IsOpenMarshalGeneric(named) || _m.IsCanonDependent(named)) return null;
        var registry = GetOrCreateMarshalOffsetRegistry();
        if (registry.Nodes.TryGetValue(named, out var existing)) return existing;
        var mt = _m.TypeMethodTable(named, at);
        var id = registry.NextId++;
        LLVMValueRef namesPtr, offsetsPtr;
        if (layout.Fields.Count == 0)
        {
            namesPtr = LlvmContext.Null(L.Ptr);
            offsetsPtr = LlvmContext.Null(L.Ptr);
        }
        else
        {
            var namesInit = LlvmContext.ConstArray(L.Ptr, [.. layout.Fields.Select(f => _m.StringLiteral(f.Field.Name))]);
            namesPtr = _m.Module.AddGlobal($"csharpc.marshal_offsets.names.{id}", Native.LLVMTypeOf(namesInit), namesInit, constant: true, linkage: LLVMLinkage.Internal);
            var offsetsInit = LlvmContext.ConstArray(T.NativeInt, [.. layout.Fields.Select(f => L.ConstInt(T.NativeInt, f.Offset))]);
            offsetsPtr = _m.Module.AddGlobal($"csharpc.marshal_offsets.offsets.{id}", Native.LLVMTypeOf(offsetsInit), offsetsInit, constant: true, linkage: LLVMLinkage.Internal);
        }
        var nodeInit = L.ConstStruct(
            registry.CurrentHead,
            mt,
            _m.StringLiteral(Mangler.MetadataName(named)),
            L.ConstInt(T.NativeInt, layout.Fields.Count),
            namesPtr,
            offsetsPtr);
        var node = _m.Module.AddGlobal($"csharpc.marshal_offsets.node.{id}", Native.LLVMTypeOf(nodeInit), nodeInit, constant: true, linkage: LLVMLinkage.Internal);
        registry.CurrentHead = node;
        Native.LLVMSetInitializer(registry.HeadGlobal, node);
        registry.Nodes[named] = node;
        return node;
    }

    private LLVMValueRef MarshalOffsetOf(IInvocationOperation inv, IArgumentOperation[] arguments, ITypeSymbol? typeArgument)
    {
        var nameArgument = arguments[^1];
        if (arguments.Length == 2 && IsNullConstant(arguments[0].Value))
        {
            ThrowMarshalNull("t");
            return LlvmContext.Null(T.NativeInt);
        }
        var type = arguments.Length == 2 ? MarshalTypeOf(arguments[0].Value, structure: false) : typeArgument;
        var native = T.NativeInt;
        if (type is null)
        {
            var target = S(inv.TargetMethod);
            var typeValue = EmitArgument(arguments[0], target);
            var nameValue = EmitArgument(nameArgument, target);
            var table = _b.Load(L.Ptr, GetOrCreateMarshalOffsetRegistry().HeadGlobal);
            return CallCoreLib("MarshalImpl", "OffsetOfRuntime", typeValue, nameValue, table);
        }
        var hasConstName = nameArgument.Value.ConstantValue is { HasValue: true, Value: string };
        if (IsNullConstant(nameArgument.Value))
        {
            ThrowMarshalNull("name");
            return LlvmContext.Null(native);
        }
        var layout = _m.NativeLayoutOfType(type, sizeOf: true);
        var node = RegisterMarshalOffsetLayout(layout, inv);
        if (!hasConstName)
        {
            var nameValue = EmitArgument(nameArgument, S(inv.TargetMethod));
            if (node is { } registered) return CallCoreLib("MarshalImpl", "OffsetOfFromNode", registered, nameValue);
            var table = _b.Load(L.Ptr, GetOrCreateMarshalOffsetRegistry().HeadGlobal);
            return CallCoreLib("MarshalImpl", "OffsetOfRuntime", TypeObject(type, inv), nameValue, table);
        }
        var fieldName = (string)nameArgument.Value.ConstantValue.Value!;
        if (layout.Fields.FirstOrDefault(f => f.Field.Name == fieldName) is not { } field)
        {
            ThrowMarshal("MarshalNotMember", _m.LoadStringLiteral(_b, Mangler.MetadataName((INamedTypeSymbol)layout.Type), cold: true));
            return LlvmContext.Null(native);
        }
        return L.ConstInt(native, field.Offset);
    }

    private void ThrowMarshalNull(string paramName) => ThrowMarshal("MarshalArgumentNull", _m.StringLiteral(paramName));

    /// <summary>Calls a corelib helper that always throws; the code that follows (the call's value) lands in an unreachable block.</summary>
    private void ThrowMarshal(string helper, params LLVMValueRef[] arguments)
    {
        CallCoreLib("ThrowHelper", helper, arguments);
        _b.Unreachable();
        _b.PositionAtEnd(NewBlock("after.throw"));
    }

    // PtrToStructure<T>(IntPtr) / PtrToStructure(IntPtr, Type) / PtrToStructure(IntPtr, object) / PtrToStructure<T>(IntPtr, T)
    private LLVMValueRef MarshalPtrToStructure(IMethodSymbol target, IInvocationOperation inv, IArgumentOperation[] arguments, ITypeSymbol? typeArgument)
    {
        var fills = arguments.Length == 2 && (typeArgument is not null
            ? arguments[1].Parameter!.Type.TypeKind == TypeKind.TypeParameter || SymbolEqualityComparer.Default.Equals(S(arguments[1].Parameter!.Type), typeArgument)
            : arguments[1].Parameter!.Type.SpecialType == SpecialType.System_Object);
        ITypeSymbol? type;
        if (fills && IsNullConstant(arguments[1].Value)) { ThrowMarshalNull("structure"); return default; }
        if (arguments.Length == 1) type = typeArgument!;
        else if (fills)
        {
            type = MarshalTypeOf(arguments[1].Value, structure: true);
            NoteStaticMarshalType(typeArgument);
            NoteStaticMarshalType(arguments[1].Value.Type is { } st ? S(st) : null);
        }
        else
        {
            if (IsNullConstant(arguments[1].Value)) { ThrowMarshalNull("structureType"); return default; }
            type = MarshalTypeOf(arguments[1].Value, structure: false);
        }

        if (type is null || (arguments.Length == 1 && _m.IsCanonDependent(type)))
        {
            var nativePtr = EmitArgument(arguments[0], target);
            if (fills)
            {
                var objVal = Coerce(EmitArgument(arguments[1], target), S(target.Parameters[1].Type), _m.Compilation.GetSpecialType(SpecialType.System_Object));
                return CallCoreLib("MarshalImpl", "PtrToStructureObjectRuntime", nativePtr, objVal, LoadRuntimeMarshalHead());
            }
            var typeVal = arguments.Length == 2 ? EmitArgument(arguments[1], target) : TypeObject(typeArgument!, inv);
            var boxedResult = CallCoreLib("MarshalImpl", "PtrToStructureTypeRuntime", nativePtr, typeVal, LoadRuntimeMarshalHead());
            return arguments.Length == 1 ? UnboxOrCastRuntimeMarshal(boxedResult, typeArgument!, inv) : boxedResult;
        }

        if (arguments.Length == 1) ThrowIfGeneric(type, "T");
        else if (!fills) ThrowIfGeneric(type, "structureType");
        else if (type is INamedTypeSymbol { IsGenericType: true }) throw CompileError.Unsupported("Marshal.PtrToStructure into an instance of a generic class", inv);

        var native = EmitArgument(arguments[0], target);
        var layout = _m.NativeLayoutOfType(type, sizeOf: false);
        RegisterMarshalOffsetLayout(layout, inv);
        var nativeAddress = _b.Cast(LLVMOpcode.IntToPtr, native, L.Ptr);
        var storage = T.Storage(type);
        var isNull = _b.ICmp(LLVMIntPredicate.EQ, nativeAddress, LlvmContext.Null(L.Ptr));

        if (fills)
        {
            if (type.IsValueType) throw new ModuleCodeGen.NativeLayoutException(false, "The structure must not be a value class.", "structure");
            var instance = EmitArgument(arguments[1], target);
            ThrowMarshalIfNull(instance, "structure");
            var body = NewBlock("fill");
            var done = NewBlock("fill.done");
            _b.CondBr(isNull, done, body);
            _b.PositionAtEnd(body);
            CopyNativeStructure(layout, nativeAddress, instance, toNative: false);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return default;
        }
        if (type.IsValueType)
        {
            var result = NewTemp(storage, "marshal.value");
            var valueTypeReturn = arguments.Length == 1;
            if (valueTypeReturn) NullCheckPointer(nativeAddress);
            var read = NewBlock("read");
            var after = NewBlock("read.done");
            var boxed = NewTemp(L.Ptr, "marshal.box");
            _b.Store(LlvmContext.Null(L.Ptr), boxed);
            if (valueTypeReturn) _b.Br(read); else _b.CondBr(isNull, after, read);
            _b.PositionAtEnd(read);
            _b.Store(LlvmContext.Null(storage), result);
            CopyNativeStructure(layout, nativeAddress, result, toNative: false);
            if (valueTypeReturn) { _b.Br(after); _b.PositionAtEnd(after); return LoadValue(result, type); }
            _b.Store(Box(LoadValue(result, type), type, inv), boxed);
            _b.Br(after);
            _b.PositionAtEnd(after);
            return _b.Load(L.Ptr, boxed);
        }
        else
        {
            var result = NewTemp(L.Ptr, "marshal.object");
            _b.Store(LlvmContext.Null(L.Ptr), result);
            var read = NewBlock("read");
            var after = NewBlock("read.done");
            _b.CondBr(isNull, after, read);
            _b.PositionAtEnd(read);
            var classLayout = _m.GetLayout((INamedTypeSymbol)type);
            var instance = Allocate(classLayout.MethodTable, L.ConstInt(L.I64, (long)classLayout.InstanceSize));
            CopyNativeStructure(layout, nativeAddress, instance, toNative: false);
            _b.Store(instance, result);
            _b.Br(after);
            _b.PositionAtEnd(after);
            return _b.Load(L.Ptr, result);
        }
    }

    private LLVMValueRef UnboxOrCastRuntimeMarshal(LLVMValueRef boxed, ITypeSymbol type, IOperation at)
    {
        if (!type.IsValueType) return boxed;
        var payload = CallRuntime("csrt_unbox", L.Ptr, [L.Ptr, L.Ptr], boxed, TypeTestMethodTable(type) ?? MethodTableFor(type, at));
        return LoadValue(payload, type);
    }

    private void NullCheckPointer(LLVMValueRef pointer) =>
        FailIf(_b.ICmp(LLVMIntPredicate.EQ, pointer, LlvmContext.Null(L.Ptr)), "csrt_throw_null_reference");

    private const string GenericTypeMessage = "The specified Type must not be a generic type.";

    private static void ThrowIfGeneric(ITypeSymbol type, string paramName, string message = GenericTypeMessage)
    {
        if (type is INamedTypeSymbol { IsGenericType: true }) throw new ModuleCodeGen.NativeLayoutException(false, message, paramName);
    }

    // StructureToPtr<T>(T, IntPtr, bool) / StructureToPtr(object, IntPtr, bool)
    private LLVMValueRef MarshalStructureToPtr(IInvocationOperation inv, IArgumentOperation[] arguments, ITypeSymbol? typeArgument)
    {
        var structureArgument = arguments[0];
        if (IsNullConstant(structureArgument.Value))
        {
            ThrowMarshalNull("structure");
            return default;
        }
        var target = S(inv.TargetMethod);
        var type = MarshalTypeOf(structureArgument.Value, structure: true);
        if (type is null && typeArgument is { } t && (t.IsValueType || t.IsSealed) && !_m.IsCanonDependent(t)) type = t;
        NoteStaticMarshalType(typeArgument);
        NoteStaticMarshalType(structureArgument.Value.Type is { } st ? S(st) : null);

        if (type is null || _m.IsCanonDependent(type))
        {
            var objVal = Coerce(EmitArgument(structureArgument, target), S(target.Parameters[0].Type), _m.Compilation.GetSpecialType(SpecialType.System_Object));
            var ptrVal = EmitArgument(arguments[1], target);
            var fDel = EmitArgument(arguments[2], target);
            return CallCoreLib("MarshalImpl", "StructureToPtrRuntime", objVal, ptrVal, fDel, LoadRuntimeMarshalHead());
        }

        ThrowIfGeneric(type, "structure", "The specified object must not be an instance of a generic type.");
        var layout = _m.NativeLayoutOfType(type, sizeOf: false);
        RegisterMarshalOffsetLayout(layout, inv);
        var value = EmitArgument(structureArgument, target);
        var native = EmitArgument(arguments[1], target);
        var fDeleteOld = EmitArgument(arguments[2], target);
        var address = _b.Cast(LLVMOpcode.IntToPtr, native, L.Ptr);
        LLVMValueRef source;
        if (type.IsValueType)
        {
            var declared = TypeOf(structureArgument.Value);
            source = declared is { IsValueType: true } ? Spill(ToStorage(value, type)) : UnboxedAddress(value, type);
        }
        else
        {
            ThrowMarshalIfNull(value, "structure");
            source = value;
        }
        var failPtr = NewBlock("null.ptr");
        var ok = NewBlock("ptr.ok");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, address, LlvmContext.Null(L.Ptr)), failPtr, ok);
        _b.PositionAtEnd(failPtr);
        CallCoreLib("ThrowHelper", "MarshalArgumentNull", _m.StringLiteral("ptr"));
        _b.Unreachable();
        _b.PositionAtEnd(ok);

        if (ModuleCodeGen.NativeLayoutHasManagedResources(layout) || (layout.Kind == ModuleCodeGen.NativeKind.Struct && !ModuleCodeGen.NativeLayoutIsBlittable(layout)))
        {
            if (arguments[2].Value.ConstantValue is { HasValue: true, Value: bool constDel })
            {
                if (constDel) DestroyNativeStructure(layout, address, origStrings: default, clearConverted: true);
            }
            else
            {
                var delBlock = NewBlock("del.old");
                var copyBlock = NewBlock("copy.after.del");
                _b.CondBr(fDeleteOld, delBlock, copyBlock);
                _b.PositionAtEnd(delBlock);
                DestroyNativeStructure(layout, address, origStrings: default, clearConverted: true);
                _b.Br(copyBlock);
                _b.PositionAtEnd(copyBlock);
            }
        }

        CopyNativeStructure(layout, address, source, toNative: true);
        return default;
    }

    private LLVMValueRef UnboxedAddress(LLVMValueRef box, ITypeSymbol type)
    {
        ThrowMarshalIfNull(box, "structure");
        return CallRuntime("csrt_unbox", L.Ptr, [L.Ptr, L.Ptr], box, TypeTestMethodTable(type) ?? MethodTableFor(type, null!));
    }

    // DestroyStructure<T>(IntPtr) / DestroyStructure(IntPtr, Type)
    private LLVMValueRef MarshalDestroyStructure(IInvocationOperation inv, IArgumentOperation[] arguments, ITypeSymbol? typeArgument)
    {
        var target = S(inv.TargetMethod);
        if (arguments.Length == 2 && IsNullConstant(arguments[1].Value))
        {
            // .NET 11 checks ptr before structuretype even when structuretype is null.
            var nullPtr = EmitArgument(arguments[0], target);
            var nullFail = NewBlock("null.ptr");
            var nullTypeOk = NewBlock("ptr.ok");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, nullPtr, LlvmContext.Null(nullPtr.Type)), nullFail, nullTypeOk);
            _b.PositionAtEnd(nullFail);
            CallCoreLib("ThrowHelper", "MarshalArgumentNull", _m.StringLiteral("ptr"));
            _b.Unreachable();
            _b.PositionAtEnd(nullTypeOk);
            ThrowMarshalNull("structuretype");
            return default;
        }
        var type = arguments.Length == 2 ? MarshalTypeOf(arguments[1].Value, structure: false) : typeArgument;
        if (type is null || _m.IsCanonDependent(type))
        {
            var ptrVal = EmitArgument(arguments[0], target);
            var typeVal = arguments.Length == 2 ? EmitArgument(arguments[1], target) : TypeObject(typeArgument!, inv);
            return CallCoreLib("MarshalImpl", "DestroyStructureRuntime", ptrVal, typeVal, LoadRuntimeMarshalHead());
        }
        ThrowIfGeneric(type, "structuretype");
        var layout = _m.NativeLayoutOfType(type, sizeOf: false);
        RegisterMarshalOffsetLayout(layout, inv);
        var pointer = EmitArgument(arguments[0], target);
        for (var i = 1; i < arguments.Length; i++) EmitArgument(arguments[i], target);
        var fail = NewBlock("null.ptr");
        var ok = NewBlock("ptr.ok");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, pointer, LlvmContext.Null(pointer.Type)), fail, ok);
        _b.PositionAtEnd(fail);
        CallCoreLib("ThrowHelper", "MarshalArgumentNull", _m.StringLiteral("ptr"));
        _b.Unreachable();
        _b.PositionAtEnd(ok);
        DestroyNativeStructure(layout, _b.Cast(LLVMOpcode.IntToPtr, pointer, L.Ptr), origStrings: default, clearConverted: true);
        return default;
    }

    // ======================================================================================
    // Synthetic struct marshalling helpers (used by RuntimeMarshalRegistry & PInvoke classes)
    // ======================================================================================

    internal void EmitStructToNativeHelper(ModuleCodeGen.NativeLayout layout)
    {
        var managed = ParamOf(0);
        var native = ParamOf(1);
        var origStrings = ParamOf(2);
        _ = ParamOf(3); // useCoTaskMem (CoTaskMem matches malloc on Unix and CoTaskMemAlloc on Windows)
        CopyNativeStructure(layout, native, managed, toNative: true, origStrings, releaseStrings: L.False, managedUnaligned: true);
        _b.RetVoid();
        Finish();
    }

    internal void EmitStructFromNativeHelper(ModuleCodeGen.NativeLayout layout)
    {
        var native = ParamOf(0);
        var managed = ParamOf(1);
        var origStrings = ParamOf(2);
        var release = ParamOf(3);
        var releaseBool = _b.ICmp(LLVMIntPredicate.NE, release, L.ConstInt(L.I8, 0));
        CopyNativeStructure(layout, native, managed, toNative: false, origStrings, releaseBool, managedUnaligned: true);
        _b.RetVoid();
        Finish();
    }

    internal void EmitStructDestroyHelper(ModuleCodeGen.NativeLayout layout)
    {
        var native = ParamOf(0);
        var origStrings = ParamOf(1);
        DestroyNativeStructure(layout, native, origStrings, clearConverted: true);
        _b.RetVoid();
        Finish();
    }

    internal void EmitStructAllocHelper(ITypeSymbol type)
    {
        if (type.IsValueType)
        {
            var mt = MethodTableFor(type, null!);
            var size = L.ConstInt(L.I64, 8 + (long)T.Target.SizeOf(T.Storage(type)));
            _b.Ret(Allocate(mt, size));
        }
        else
        {
            var classLayout = _m.GetLayout((INamedTypeSymbol)type);
            _b.Ret(Allocate(classLayout.MethodTable, L.ConstInt(L.I64, (long)classLayout.InstanceSize)));
        }
        Finish();
    }

    // ======================================================================================
    // Copying / destroying unmanaged layouts
    // ======================================================================================

    private int? ManagedOffset(INamedTypeSymbol structType, IFieldSymbol field)
    {
        var layout = _m.GetStructLayout(structType);
        if (layout.ByteOffset is { } offsets && offsets.TryGetValue(field.OriginalDefinition, out var byteOffset)) return (int)byteOffset;
        if (!layout.FieldIndex.TryGetValue(field.OriginalDefinition, out var index)) return null;
        return (int)T.Target.OffsetOf(layout.LlvmType, index);
    }

    private bool NativeLayoutIsManaged(ModuleCodeGen.NativeLayout layout)
    {
        if (layout.IsClass || layout.Type is not INamedTypeSymbol { TypeKind: TypeKind.Struct } structType)
            return layout.Kind is ModuleCodeGen.NativeKind.Raw or ModuleCodeGen.NativeKind.Opaque;
        if ((int)T.Target.SizeOf(T.Storage(structType)) != layout.Size) return false;
        foreach (var field in layout.Fields)
        {
            if (field.Kind is not (ModuleCodeGen.NativeKind.Raw or ModuleCodeGen.NativeKind.Opaque or ModuleCodeGen.NativeKind.Struct)) return false;
            if (ManagedOffset(structType, field.Field) != field.Offset) return false;
            if (field.Nested is { } nested && !NativeLayoutIsManaged(nested)) return false;
        }
        return true;
    }

    private bool CopiesAsBlock(ModuleCodeGen.NativeLayout layout, bool toNative) =>
        layout.Kind == ModuleCodeGen.NativeKind.Struct && NativeLayoutIsManaged(layout) && (!toNative || ModuleCodeGen.NativeLayoutIsContiguous(layout));

    internal void CopyNativeStructure(
        ModuleCodeGen.NativeLayout layout,
        LLVMValueRef native,
        LLVMValueRef managed,
        bool toNative,
        LLVMValueRef origStrings = default,
        LLVMValueRef releaseStrings = default,
        bool managedUnaligned = false)
    {
        if (toNative && layout.Kind == ModuleCodeGen.NativeKind.Struct && !CopiesAsBlock(layout, toNative))
            MemSet(native, L.ConstInt(L.I64, layout.Size));
        CopyNativeFields(layout, native, managed, toNative, origStrings, releaseStrings, managedUnaligned);
    }

    private void CopyNativeFields(
        ModuleCodeGen.NativeLayout layout,
        LLVMValueRef native,
        LLVMValueRef managed,
        bool toNative,
        LLVMValueRef origStrings,
        LLVMValueRef releaseStrings,
        bool managedUnaligned)
    {
        if (layout.Kind != ModuleCodeGen.NativeKind.Struct)
        {
            CopyNativeScalar(layout.Kind, layout.Size, layout.BoolSize, layout.StringEncoding, layout.ArraySizeConst, layout.ElementLayout,
                layout.Type, S(layout.Type), native, managed, toNative, origStrings, 0, releaseStrings, managedUnaligned);
            return;
        }
        if (CopiesAsBlock(layout, toNative))
        {
            var bytes = L.ConstInt(L.I64, layout.Size);
            if (toNative) MemMove(native, managed, bytes, noReferences: true); else MemMove(managed, native, bytes, noReferences: true);
            return;
        }
        foreach (var field in layout.Fields)
        {
            var managedField = FieldAddressOn(managed, field.Field);
            var nativeField = field.Offset == 0 ? native : _b.Gep(L.I8, native, [L.ConstInt(L.I64, field.Offset)]);
            if (field.Nested is { } nested)
            {
                var childOrig = ChildOrigStrings(origStrings, nested.StringSlotCount, field.StringSlotBase);
                if (nested.IsClass)
                {
                    if (toNative)
                    {
                        var clsObj = LoadRawManaged(L.Ptr, managedField, managedUnaligned);
                        var nonNull = NewBlock("cls.nonnull");
                        var isNull = NewBlock("cls.null");
                        var done = NewBlock("cls.done");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, clsObj, LlvmContext.Null(L.Ptr)), nonNull, isNull);
                        _b.PositionAtEnd(nonNull);
                        CopyNativeFields(nested, nativeField, clsObj, true, childOrig, releaseStrings, managedUnaligned: false);
                        _b.Br(done);
                        _b.PositionAtEnd(isNull);
                        ZeroOrigStringSlots(childOrig, nested.StringSlotCount);
                        _b.Br(done);
                        _b.PositionAtEnd(done);
                    }
                    else
                    {
                        var existing = LoadRawManaged(L.Ptr, managedField, managedUnaligned);
                        var targetSlot = NewTemp(L.Ptr, "cls.target");
                        _b.Store(existing, targetSlot);
                        var allocBlock = NewBlock("cls.alloc");
                        var fillBlock = NewBlock("cls.fill");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, existing, LlvmContext.Null(L.Ptr)), allocBlock, fillBlock);
                        _b.PositionAtEnd(allocBlock);
                        var cl = _m.GetLayout((INamedTypeSymbol)nested.Type);
                        var created = Allocate(cl.MethodTable, L.ConstInt(L.I64, (long)cl.InstanceSize));
                        StoreRawManaged(created, managedField, managedUnaligned);
                        _b.Store(created, targetSlot);
                        _b.Br(fillBlock);
                        _b.PositionAtEnd(fillBlock);
                        CopyNativeFields(nested, nativeField, _b.Load(L.Ptr, targetSlot), false, childOrig, releaseStrings, managedUnaligned: false);
                    }
                }
                else
                {
                    CopyNativeFields(nested, nativeField, managedField, toNative, childOrig, releaseStrings, managedUnaligned);
                }
            }
            else
            {
                var fieldType = S(field.Field.Type);
                CopyNativeScalar(field.Kind, field.Size, field.BoolSize, field.StringEncoding, field.ArraySizeConst, field.ElementLayout,
                    fieldType, fieldType, nativeField, managedField, toNative, origStrings, field.StringSlotBase, releaseStrings, managedUnaligned);
            }
        }
    }

    private LLVMValueRef ChildOrigStrings(LLVMValueRef origStrings, int slotCount, int slotBase)
    {
        if (origStrings.Handle == 0 || slotCount == 0) return default;
        if (slotBase == 0) return origStrings;
        var ptr = _b.InBoundsGep(L.Ptr, origStrings, [L.ConstInt(L.I64, slotBase)]);
        return _b.Select(_b.ICmp(LLVMIntPredicate.EQ, origStrings, LlvmContext.Null(L.Ptr)), LlvmContext.Null(L.Ptr), ptr);
    }

    private void ZeroOrigStringSlots(LLVMValueRef origStrings, int count)
    {
        if (origStrings.Handle == 0 || count == 0) return;
        var nonNull = NewBlock("orig.zero");
        var done = NewBlock("orig.zero.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, origStrings, LlvmContext.Null(L.Ptr)), nonNull, done);
        _b.PositionAtEnd(nonNull);
        for (var i = 0; i < count; i++)
            _b.Store(LlvmContext.Null(L.Ptr), _b.InBoundsGep(L.Ptr, origStrings, [L.ConstInt(L.I64, i)]));
        _b.Br(done);
        _b.PositionAtEnd(done);
    }

    private void CopyNativeScalar(
        ModuleCodeGen.NativeKind kind,
        int size,
        int boolSize,
        int stringEncoding,
        int arraySizeConst,
        ModuleCodeGen.NativeLayout? elementLayout,
        ITypeSymbol managedFieldType,
        ITypeSymbol type,
        LLVMValueRef native,
        LLVMValueRef managed,
        bool toNative,
        LLVMValueRef origStrings,
        int stringSlotIndex,
        LLVMValueRef releaseStrings,
        bool managedUnaligned)
    {
        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol { EnumUnderlyingType: { } underlying }) type = underlying;
        switch (kind)
        {
            case ModuleCodeGen.NativeKind.Bool:
            {
                var nativeType = L.IntTypeOf(size * 8);
                if (toNative)
                {
                    var flag = _b.ICmp(LLVMIntPredicate.NE, LoadRawManaged(L.I8, managed, managedUnaligned), L.ConstInt(L.I8, 0));
                    Native.LLVMSetAlignment(_b.Store(_b.Cast(LLVMOpcode.ZExt, flag, nativeType), native), 1);
                }
                else
                {
                    var raw = _b.Load(nativeType, native);
                    Native.LLVMSetAlignment(raw, 1);
                    StoreRawManaged(_b.Cast(LLVMOpcode.ZExt, _b.ICmp(LLVMIntPredicate.NE, raw, L.ConstInt(nativeType, 0)), L.I8), managed, managedUnaligned);
                }
                return;
            }
            case ModuleCodeGen.NativeKind.Char:
            {
                if (toNative)
                {
                    var ch = LoadRawManaged(L.I16, managed, managedUnaligned);
                    Native.LLVMSetAlignment(_b.Store(_b.Cast(LLVMOpcode.Trunc, ch, L.I8), native), 1);
                }
                else
                {
                    var b = UnsafeLoadRaw(native, L.I8);
                    StoreRawManaged(_b.Cast(LLVMOpcode.ZExt, b, L.I16), managed, managedUnaligned);
                }
                return;
            }
            case ModuleCodeGen.NativeKind.String:
            {
                if (toNative)
                {
                    var s = LoadRawManaged(L.Ptr, managed, managedUnaligned);
                    var ns = CallRuntime("csrt_pinvoke_string_to_cotask", L.Ptr, [L.Ptr, L.I32], s, L.ConstInt(L.I32, stringEncoding));
                    UnsafeStore(native, _b.Cast(LLVMOpcode.PtrToInt, ns, T.NativeInt), _m.Compilation.GetSpecialType(SpecialType.System_IntPtr), unaligned: true);
                    if (origStrings.Handle != 0)
                    {
                        var rec = NewBlock("orig.rec");
                        var recDone = NewBlock("orig.rec.done");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, origStrings, LlvmContext.Null(L.Ptr)), rec, recDone);
                        _b.PositionAtEnd(rec);
                        _b.Store(ns, _b.InBoundsGep(L.Ptr, origStrings, [L.ConstInt(L.I64, stringSlotIndex)]));
                        _b.Br(recDone);
                        _b.PositionAtEnd(recDone);
                    }
                }
                else
                {
                    var cur = UnsafeLoadRaw(native, L.Ptr);
                    var rel = releaseStrings.Handle != 0 ? releaseStrings : L.False;
                    var s = CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1], cur, L.ConstInt(L.I32, stringEncoding), rel);
                    StoreRawManaged(s, managed, managedUnaligned);
                }
                return;
            }
            case ModuleCodeGen.NativeKind.ByValTStr:
            {
                if (toNative)
                {
                    var s = LoadRawManaged(L.Ptr, managed, managedUnaligned);
                    CallRuntime("csrt_pinvoke_byval_tstr_to_native", L.Void, [L.Ptr, L.Ptr, L.I32, L.I32],
                        s, native, L.ConstInt(L.I32, arraySizeConst), L.ConstInt(L.I32, stringEncoding));
                }
                else
                {
                    var s = CallRuntime("csrt_pinvoke_byval_tstr_from_native", L.Ptr, [L.Ptr, L.I32, L.I32],
                        native, L.ConstInt(L.I32, arraySizeConst), L.ConstInt(L.I32, stringEncoding));
                    StoreRawManaged(s, managed, managedUnaligned);
                }
                return;
            }
            case ModuleCodeGen.NativeKind.ByValArray:
            {
                var arrElemType = S(((IArrayTypeSymbol)managedFieldType).ElementType);
                var elem = elementLayout!;
                if (toNative)
                {
                    var arr = LoadRawManaged(L.Ptr, managed, managedUnaligned);
                    var nonNull = NewBlock("bva.nonnull");
                    var isNull = NewBlock("bva.null");
                    var done = NewBlock("bva.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, arr, LlvmContext.Null(L.Ptr)), nonNull, isNull);
                    _b.PositionAtEnd(nonNull);
                    var len = _b.Load(L.I64, _b.StructGep(T.ArrayHeader(L.I8), arr, 1));
                    var sc = L.ConstInt(L.I64, arraySizeConst);
                    var cnt = _b.Select(_b.ICmp(LLVMIntPredicate.SLT, len, sc), len, sc);
                    cnt = _b.Select(_b.ICmp(LLVMIntPredicate.SGT, cnt, L.ConstInt(L.I64, 0)), cnt, L.ConstInt(L.I64, 0));
                    if (!elem.IsClass && NativeLayoutIsManaged(elem))
                    {
                        var src0 = ArrayElementAddress(arr, arrElemType, L.ConstInt(L.I64, 0));
                        MemMove(native, src0, _b.BinOp(LLVMOpcode.Mul, cnt, L.ConstInt(L.I64, elem.Size)), noReferences: true);
                    }
                    else
                    {
                        EmitCountedLoop(cnt, i =>
                        {
                            var mElem = ArrayElementAddress(arr, arrElemType, i);
                            var nElem = _b.Gep(L.I8, native, [_b.BinOp(LLVMOpcode.Mul, i, L.ConstInt(L.I64, elem.Size))]);
                            var eOrig = elem.StringSlotCount == 0 || origStrings.Handle == 0 ? default
                                : _b.InBoundsGep(L.Ptr, origStrings, [_b.BinOp(LLVMOpcode.Add, L.ConstInt(L.I64, stringSlotIndex), _b.BinOp(LLVMOpcode.Mul, i, L.ConstInt(L.I64, elem.StringSlotCount)))]);
                            CopyNativeFields(elem, nElem, mElem, true, eOrig, releaseStrings, managedUnaligned: true);
                        });
                    }
                    _b.Br(done);
                    _b.PositionAtEnd(isNull);
                    ZeroOrigStringSlots(ChildOrigStrings(origStrings, arraySizeConst * elem.StringSlotCount, stringSlotIndex), arraySizeConst * elem.StringSlotCount);
                    _b.Br(done);
                    _b.PositionAtEnd(done);
                }
                else
                {
                    var sc = L.ConstInt(L.I64, arraySizeConst);
                    var arr = NewArray(arrElemType, sc);
                    StoreRawManaged(arr, managed, managedUnaligned);
                    if (arraySizeConst > 0)
                    {
                        if (!elem.IsClass && NativeLayoutIsManaged(elem))
                        {
                            var dst0 = ArrayElementAddress(arr, arrElemType, L.ConstInt(L.I64, 0));
                            MemMove(dst0, native, L.ConstInt(L.I64, (long)arraySizeConst * elem.Size), noReferences: true);
                        }
                        else
                        {
                            EmitCountedLoop(sc, i =>
                            {
                                var mElem = ArrayElementAddress(arr, arrElemType, i);
                                var nElem = _b.Gep(L.I8, native, [_b.BinOp(LLVMOpcode.Mul, i, L.ConstInt(L.I64, elem.Size))]);
                                CopyNativeFields(elem, nElem, mElem, false, default, releaseStrings, managedUnaligned: true);
                            });
                        }
                    }
                }
                return;
            }
            case ModuleCodeGen.NativeKind.Delegate:
            {
                var thunksClass = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".DelegateThunks")!;
                if (toNative)
                {
                    var del = LoadRawManaged(L.Ptr, managed, managedUnaligned);
                    LLVMValueRef ptrInt;
                    if (managedFieldType is INamedTypeSymbol dType && ModuleCodeGen.CanMarshalDelegate(dType))
                    {
                        var method = thunksClass.GetMembers("GetPointerOrNull").OfType<IMethodSymbol>().Single();
                        var table = _b.Cast(LLVMOpcode.PtrToInt, _m.ReverseThunkTable(dType, null!), T.NativeInt);
                        ptrInt = DirectCall(method, [del, table]);
                    }
                    else
                    {
                        var method = thunksClass.GetMembers("GetPointerOrNullUntyped").OfType<IMethodSymbol>().Single();
                        ptrInt = DirectCall(method, [del]);
                    }
                    UnsafeStore(native, ptrInt, _m.Compilation.GetSpecialType(SpecialType.System_IntPtr), unaligned: true);
                }
                else
                {
                    var fnPtr = _b.Cast(LLVMOpcode.PtrToInt, UnsafeLoadRaw(native, L.Ptr), T.NativeInt);
                    if (managedFieldType is INamedTypeSymbol dType && ModuleCodeGen.CanMarshalDelegate(dType))
                    {
                        var fromPtr = thunksClass.GetMembers("FromPointerOrNull").OfType<IMethodSymbol>().Single().Construct(dType);
                        var del = DirectCall(fromPtr, [fnPtr]);
                        StoreRawManaged(del, managed, managedUnaligned);
                    }
                    else
                    {
                        var nonNull = NewBlock("del.untyped");
                        var isNull = NewBlock("del.null");
                        var done = NewBlock("del.done");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, fnPtr, L.ConstInt(T.NativeInt, 0)), nonNull, isNull);
                        _b.PositionAtEnd(nonNull);
                        CallRuntime("csrt_unsupported_method", L.Void, [L.Ptr],
                            _m.CString("Marshal.PtrToStructure of an untyped System.Delegate field is not supported by csharpc yet."));
                        _b.Unreachable();
                        _b.PositionAtEnd(isNull);
                        StoreRawManaged(LlvmContext.Null(L.Ptr), managed, managedUnaligned);
                        _b.Br(done);
                        _b.PositionAtEnd(done);
                    }
                }
                return;
            }
            default:
            {
                var storage = T.Storage(type);
                if (toNative) UnsafeStore(native, LoadRawManaged(storage, managed, managedUnaligned), type, unaligned: true);
                else StoreRawManaged(UnsafeLoadRaw(native, storage), managed, managedUnaligned);
                return;
            }
        }
    }

    internal void DestroyNativeStructure(ModuleCodeGen.NativeLayout layout, LLVMValueRef native, LLVMValueRef origStrings = default, bool clearConverted = true)
    {
        if (layout.StringSlotCount > 0)
            DestroyNativeStrings(layout, native, origStrings);
        if (clearConverted && layout.Kind == ModuleCodeGen.NativeKind.Struct && !ModuleCodeGen.NativeLayoutIsBlittable(layout))
        {
            if (origStrings.Handle == 0)
            {
                MemSet(native, L.ConstInt(L.I64, layout.Size));
            }
            else
            {
                var clearBlock = NewBlock("destroy.clear");
                var doneBlock = NewBlock("destroy.done");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, origStrings, LlvmContext.Null(L.Ptr)), clearBlock, doneBlock);
                _b.PositionAtEnd(clearBlock);
                MemSet(native, L.ConstInt(L.I64, layout.Size));
                _b.Br(doneBlock);
                _b.PositionAtEnd(doneBlock);
            }
        }
    }

    private void DestroyNativeStrings(ModuleCodeGen.NativeLayout layout, LLVMValueRef native, LLVMValueRef origStrings)
    {
        foreach (var field in layout.Fields)
        {
            var nativeField = field.Offset == 0 ? native : _b.Gep(L.I8, native, [L.ConstInt(L.I64, field.Offset)]);
            if (field.Kind == ModuleCodeGen.NativeKind.String)
            {
                var cur = UnsafeLoadRaw(nativeField, L.Ptr);
                if (origStrings.Handle == 0)
                {
                    CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], cur);
                }
                else
                {
                    var nonNullOrig = NewBlock("dstr.orig");
                    var freeAll = NewBlock("dstr.all");
                    var afterFree = NewBlock("dstr.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, origStrings, LlvmContext.Null(L.Ptr)), nonNullOrig, freeAll);
                    _b.PositionAtEnd(freeAll);
                    CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], cur);
                    _b.Br(afterFree);
                    _b.PositionAtEnd(nonNullOrig);
                    var orig = _b.Load(L.Ptr, _b.InBoundsGep(L.Ptr, origStrings, [L.ConstInt(L.I64, field.StringSlotBase)]));
                    var freeMatch = NewBlock("dstr.match");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, cur, orig), freeMatch, afterFree);
                    _b.PositionAtEnd(freeMatch);
                    CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], cur);
                    _b.Br(afterFree);
                    _b.PositionAtEnd(afterFree);
                }
            }
            else if (field.Nested is { StringSlotCount: > 0 } nested)
            {
                DestroyNativeStrings(nested, nativeField, ChildOrigStrings(origStrings, nested.StringSlotCount, field.StringSlotBase));
            }
            else if (field.Kind == ModuleCodeGen.NativeKind.ByValArray && field.ElementLayout is { StringSlotCount: > 0 } elem)
            {
                EmitCountedLoop(L.ConstInt(L.I64, field.ArraySizeConst), i =>
                {
                    var nElem = _b.Gep(L.I8, nativeField, [_b.BinOp(LLVMOpcode.Mul, i, L.ConstInt(L.I64, elem.Size))]);
                    LLVMValueRef eOrig = default;
                    if (origStrings.Handle != 0)
                    {
                        var offset = _b.BinOp(LLVMOpcode.Add, L.ConstInt(L.I64, field.StringSlotBase), _b.BinOp(LLVMOpcode.Mul, i, L.ConstInt(L.I64, elem.StringSlotCount)));
                        eOrig = _b.Select(_b.ICmp(LLVMIntPredicate.EQ, origStrings, LlvmContext.Null(L.Ptr)),
                            LlvmContext.Null(L.Ptr), _b.InBoundsGep(L.Ptr, origStrings, [offset]));
                    }
                    DestroyNativeStrings(elem, nElem, eOrig);
                });
            }
        }
    }

    private LLVMValueRef LoadRawManaged(LLVMTypeRef storage, LLVMValueRef address, bool unaligned)
    {
        var load = _b.Load(storage, address);
        if (unaligned) Native.LLVMSetAlignment(load, 1);
        else TagDataAccess(load, address);
        return load;
    }

    private void StoreRawManaged(LLVMValueRef value, LLVMValueRef address, bool unaligned)
    {
        var store = _b.Store(value, address);
        if (unaligned) Native.LLVMSetAlignment(store, 1);
        else TagDataAccess(store, address);
    }

    private LLVMValueRef UnsafeLoadRaw(LLVMValueRef address, LLVMTypeRef storage)
    {
        var load = _b.Load(storage, address);
        Native.LLVMSetAlignment(load, 1);
        return load;
    }
}
