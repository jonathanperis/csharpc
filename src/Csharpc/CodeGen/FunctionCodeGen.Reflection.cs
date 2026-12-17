using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Bodies of the functions behind member reflection (ModuleCodeGen.Reflection.cs): the invoker of a
/// constructor or method, the factory of a custom attribute and of its CustomAttributeData, and a
/// parameter's default value. Each builds synthetic operations, so calls reach the same lowering
/// (intrinsics, corelib shadows, virtual dispatch) as compiled code.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>`typeof(T)` arguments of a source call site for the [DynamicallyAccessedMembers] dataflow.</summary>
    private void NoteDynamicallyAccessedArguments(IMethodSymbol target, ImmutableArray<IArgumentOperation> arguments)
    {
        // An argument is a typeof(X) or a local assigned one (`var t = typeof(X); Show(t)`, which can hold several types:
        // one round per position of the longest list, the shorter ones repeating their last).
        var known = new IReadOnlyList<ITypeSymbol>?[target.Parameters.Length];
        string?[]? constStrings = null;
        var rounds = 0;
        foreach (var a in arguments)
            if (a.Parameter is { } p && p.Ordinal < known.Length)
            {
                if (KnownTypeofValues(a.Value) is { Count: > 0 } values)
                {
                    known[p.Ordinal] = values;
                    rounds = Math.Max(rounds, values.Count);
                }
                else if (a.Value.ConstantValue is { HasValue: true, Value: string s })
                {
                    (constStrings ??= new string?[target.Parameters.Length])[p.Ordinal] = s;
                    rounds = Math.Max(rounds, 1);
                }
            }
        for (var round = 0; round < rounds; round++)
        {
            var current = round;
            _m.NoteDynamicallyAccessedArguments(target,
                i => known[i] is { } values ? S(values[Math.Min(current, values.Count - 1)]) : null,
                constStrings is null ? null : i => i < constStrings.Length ? constStrings[i] : null);
        }

        // ConfigurationBinder.Bind(object) has no [DynamicallyAccessedMembers] on the instance (it uses
        // RequiresUnreferencedCode + a source generator under NativeAOT). csharpc has no that generator
        // yet: keep public/non-public properties (and a public parameterless ctor) of the argument's
        // static type so Bind can see [ConfigurationIgnore] and set values like the generator would.
        // The argument is converted to object: walk through the conversion to the concrete operand type.
        NoteConfigurationBinderBind(target, arguments);
    }

    private void NoteConfigurationBinderBind(IMethodSymbol target, ImmutableArray<IArgumentOperation> arguments)
    {
        if (target.Name == "Bind"
            && target.ContainingType?.Name == "ConfigurationBinder"
            && target.ContainingType.ContainingNamespace?.ToDisplayString() == "Microsoft.Extensions.Configuration")
        {
            foreach (var a in arguments)
            {
                var value = a.Value;
                while (value is IConversionOperation { Operand: { } inner }) value = inner;
                if (TypeOf(value) is not { } valueType) continue;
                var staticType = S(valueType);
                if (staticType is not INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None, IsAbstract: false } concrete)
                    continue;
                _m.MarkDynamicallyAccessed(concrete,
                    ModuleCodeGen.DamProperties | ModuleCodeGen.DamPublicParameterlessConstructor | ModuleCodeGen.DamPublicConstructors);
            }
        }
    }

    /// <summary>Field <paramref name="index"/> (1 target, 2 function) of a delegate, or of the last delegate of its invocation list.</summary>
    private LLVMValueRef LastDelegateField(LLVMValueRef d, uint index)
    {
        NullCheck(d);
        var list = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 3));
        var last = NewTemp(L.Ptr, "delegate.last");
        _b.Store(d, last);
        var multi = NewBlock("delegate.multicast");
        var done = NewBlock("delegate.last.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, list, LlvmContext.Null(L.Ptr)), done, multi);
        _b.PositionAtEnd(multi);
        var length = _b.Load(L.I64, _b.StructGep(T.ArrayHeader(L.Ptr), list, 1));
        var element = _b.InBoundsGep(T.ArrayHeader(L.Ptr), list, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), _b.BinOp(LLVMOpcode.Sub, length, L.ConstInt(L.I64, 1))]);
        _b.Store(_b.Load(L.Ptr, element), last);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.Ptr, _b.StructGep(DelegateType, _b.Load(L.Ptr, last), index));
    }

    private ITypeSymbol ObjectType => _m.Compilation.GetSpecialType(SpecialType.System_Object);

    private LLVMValueRef ObjectElement(LLVMValueRef array, int index) =>
        _b.Load(L.Ptr, _b.InBoundsGep(T.ArrayHeader(L.Ptr), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, index)]));

    private void StoreObjectElement(LLVMValueRef array, int index, LLVMValueRef value) =>
        _b.Store(value, _b.InBoundsGep(T.ArrayHeader(L.Ptr), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, index)]));

    /// <summary>An argument as reflection passes it (object) converted to <paramref name="type"/>: null is the default value.</summary>
    private LLVMValueRef FromReflectionArgument(LLVMValueRef boxed, ITypeSymbol type)
    {
        var st = S(type);
        if (st.IsReferenceType) return boxed;
        if (st is IPointerTypeSymbol) return CallCoreLib("ReflectionRuntime", "UnboxPointer", boxed);
        if (TypeMapper.IsNullable(st))
        {
            var underlying = ((INamedTypeSymbol)st).TypeArguments[0];
            var result = NewTemp(T.Value(st), "reflect.nullable");
            _b.Store(LlvmContext.Null(T.Value(st)), result);
            var set = NewBlock("reflect.nullable.set");
            var done = NewBlock("reflect.nullable.done");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, boxed, LlvmContext.Null(L.Ptr)), done, set);
            _b.PositionAtEnd(set);
            _b.Store(Coerce(LoadPayload(_b.InBoundsGep(L.I8, boxed, [L.ConstInt(L.I64, 8)]), underlying), underlying, st), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(T.Value(st), result);
        }
        var value = NewTemp(T.Value(st), "reflect.value");
        _b.Store(LlvmContext.Null(T.Value(st)), value);
        var load = NewBlock("reflect.unbox");
        var end = NewBlock("reflect.unbox.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, boxed, LlvmContext.Null(L.Ptr)), end, load);
        _b.PositionAtEnd(load);
        _b.Store(LoadPayload(_b.InBoundsGep(L.I8, boxed, [L.ConstInt(L.I64, 8)]), st), value);
        _b.Br(end);
        _b.PositionAtEnd(end);
        return _b.Load(T.Value(st), value);
    }

    private LLVMValueRef ToReflectionResult(LLVMValueRef value, ITypeSymbol type, IOperation at)
    {
        var st = S(type);
        if (st.IsReferenceType) return value;
        if (st is IPointerTypeSymbol) return CallCoreLib("PointerImpl", "Box", value, TypeObject(st, at));
        return Box(value, st, at);
    }

    /// <summary>object Invoke(object target, object[] args).</summary>
    internal void EmitReflectionInvoker(IMethodSymbol method, SyntaxNode syntax)
    {
        var target = ParamOf(0);
        var args = ParamOf(1);
        var at = new IlValueOperation(syntax, ObjectType, () => target);
        var arguments = ImmutableArray.CreateBuilder<IArgumentOperation>(method.Parameters.Length);
        List<(int Ordinal, ITypeSymbol Type, LLVMValueRef Slot)>? byRefSlots = null;
        foreach (var p in method.Parameters)
        {
            var rawElement = ObjectElement(args, p.Ordinal);
            if (p.RefKind != RefKind.None)
            {
                var paramType = S(p.Type);
                var storageType = T.Storage(paramType);
                var slot = NewTemp(storageType, "reflect.byref");
                _allocas.Store(LlvmContext.Null(storageType), slot);
                var initial = FromReflectionArgument(rawElement, paramType);
                StoreValue(ToStorage(initial, paramType), slot);
                (byRefSlots ??= []).Add((p.Ordinal, paramType, slot));
                arguments.Add(new IlArgumentOperation(syntax, p,
                    new IlValueOperation(syntax, p.Type, () => LoadValue(slot, paramType), address: slot)));
            }
            else
            {
                var value = FromReflectionArgument(rawElement, p.Type);
                arguments.Add(new IlArgumentOperation(syntax, p, new IlValueOperation(syntax, p.Type, () => value)));
            }
        }
        LLVMValueRef result;
        if (method.MethodKind == MethodKind.Constructor)
        {
            result = EmitValue(new IlObjectCreationOperation(syntax, method, arguments.MoveToImmutable()));
            result = ToReflectionResult(result, method.ContainingType, at);
        }
        else
        {
            IOperation? instance = null;
            if (!method.IsStatic)
            {
                var owner = method.ContainingType;
                instance = owner.IsValueType
                    ? new IlValueOperation(syntax, owner, () => LoadValue(_b.InBoundsGep(L.I8, target, [L.ConstInt(L.I64, 8)]), S(owner)),
                        address: _b.InBoundsGep(L.I8, target, [L.ConstInt(L.I64, 8)]))
                    : new IlValueOperation(syntax, owner, () => target, nonNull: true);
            }
            var isVirtual = !method.IsStatic && (method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface);
            var callArguments = arguments.MoveToImmutable();
            // Library accessors and Nullable<T>'s conversions are properties and conversions to the source
            // path (string.Length, int?.Value), not methods it can call: lower them that way, as IL calls are.
            if (!_m.IsUserMethod(method) && method.AssociatedSymbol is IPropertySymbol property && method.ContainingType.TypeKind != TypeKind.Interface
                && method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet)
            {
                var indexArguments = method.MethodKind == MethodKind.PropertySet ? callArguments.RemoveAt(callArguments.Length - 1) : callArguments;
                var reference = new IlPropertyReferenceOperation(syntax, property, instance, [.. indexArguments.Select((a, i) =>
                    (IArgumentOperation)new IlArgumentOperation(syntax, property.Parameters[i], a.Value))], null);
                if (method.MethodKind == MethodKind.PropertyGet)
                {
                    if (property.RefKind != RefKind.None)
                    {
                        var address = RefPropertyAddress(reference);
                        NullCheck(address);
                        result = LoadValue(address, S(property.Type));
                    }
                    else result = EmitValue(reference);
                }
                else
                {
                    var value = callArguments[^1].Value;
                    EmitPropertySet(reference, () => EmitValue(value), S(property.Type));
                    result = default;
                }
            }
            else if (method is { MethodKind: MethodKind.Conversion, IsStatic: true } && TypeMapper.IsNullable(S(method.ContainingType)))
            {
                var nullable = S(method.ContainingType);
                var operand = EmitValue(callArguments[0].Value);
                result = TypeMapper.IsNullable(S(method.ReturnType))
                    ? Coerce(operand, S(method.Parameters[0].Type), nullable)
                    : EmitValue(new IlPropertyReferenceOperation(syntax, (IPropertySymbol)nullable.GetMembers("Value").First(),
                        new IlValueOperation(syntax, nullable, () => operand), [], null));
            }
            else
            {
                var invocation = new IlInvocationOperation(syntax, method, instance, isVirtual, callArguments, null);
                if (method.RefKind != RefKind.None)
                {
                    var address = EmitInvocation(invocation);
                    NullCheck(address);
                    result = LoadValue(address, S(method.ReturnType));
                }
                else result = EmitValue(invocation);
            }
            result = method.ReturnsVoid ? LlvmContext.Null(L.Ptr) : ToReflectionResult(result, method.ReturnType, at);
        }
        if (byRefSlots is not null)
        {
            foreach (var (ordinal, paramType, slot) in byRefSlots)
                StoreObjectElement(args, ordinal, ToReflectionResult(LoadValue(slot, paramType), paramType, at));
        }
        _b.Ret(result);
        Finish();
    }

    /// <summary>
    /// object Get(object target) / void Set(object target, object value) of a field, behind FieldInfo.GetValue
    /// and SetValue. The corelib has checked the target (an instance of the declaring type; a boxed struct for
    /// struct fields) and the value; a constant's getter returns the boxed constant.
    /// </summary>
    internal void EmitFieldAccessor(IFieldSymbol field, bool set, SyntaxNode syntax)
    {
        var target = ParamOf(0);
        var at = new IlValueOperation(syntax, ObjectType, () => target);
        // A field of a library type the corelib implements (StrongBox<T>.Value): the implementation's field.
        if (!field.IsConst && !_m.IsUserType(field.ContainingType) && _m.CoreLib.TryMap(field.ContainingType) is INamedTypeSymbol shadow
            && _m.IsUserType(shadow) && shadow.GetMembers(field.Name).OfType<IFieldSymbol>().FirstOrDefault(f => f.IsStatic == field.IsStatic) is { } implementation)
            field = implementation;
        var type = S(field.Type);
        if (field.IsConst)
        {
            if (set) throw CompileError.Unsupported($"setting the constant '{field}'", field);
            var value = field.ConstantValue;
            var source = value is null ? null : ConstantTypeOf(value);
            _b.Ret(value switch
            {
                null => LlvmContext.Null(L.Ptr),
                string text => _m.LoadStringLiteral(_b, text, cold: true),
                _ when type.IsReferenceType => Box(Constant(value, source!, at), source!, at),
                _ => Box(Coerce(Constant(value, source!, at), source!, type), type, at),
            });
            Finish();
            return;
        }
        LLVMValueRef address;
        if (field.IsStatic) address = StaticFieldAddress(field);
        else if (field.ContainingType.IsValueType) address = FieldAddressOn(_b.InBoundsGep(L.I8, target, [L.ConstInt(L.I64, 8)]), field);
        else if (_m.IsUserType(field.ContainingType)) address = FieldAddressOn(target, field);
        else throw CompileError.Unsupported($"field '{field}' of a library type", field);
        if (set)
        {
            StoreValue(ToStorage(FromReflectionArgument(ParamOf(1), type), type), address);
            _b.RetVoid();
        }
        else _b.Ret(ToReflectionResult(LoadValue(address, type), type, at));
        Finish();
    }

    /// <summary>
    /// Get/Set of the backing field of a field-like event (its delegate slot: a class's layout slot, a static event's
    /// global), behind FieldInfo.GetValue/SetValue of the field Roslyn hides. A struct's event isn't lowered yet.
    /// </summary>
    internal void EmitEventFieldAccessor(IEventSymbol e, bool set, SyntaxNode syntax)
    {
        var target = ParamOf(0);
        var at = new IlValueOperation(syntax, ObjectType, () => target);
        LLVMValueRef address;
        if (e.IsStatic) address = StaticEventSlot(e);
        else if (!e.ContainingType.IsValueType && _m.IsUserType(e.ContainingType))
        {
            var layout = _m.GetLayout((INamedTypeSymbol)S(e.ContainingType));
            if (!TryEventFieldIndex(layout, e, out var index)) throw CompileError.Unsupported($"event '{e.Name}' without a backing field", e);
            address = _b.StructGep(layout.InstanceType, target, index, e.Name);
        }
        else throw CompileError.Unsupported($"the backing field of event '{e}' of a value or library type", e);
        var type = S(e.Type);
        if (set)
        {
            StoreValue(ToStorage(FromReflectionArgument(ParamOf(1), type), type), address);
            _b.RetVoid();
        }
        else _b.Ret(ToReflectionResult(LoadValue(address, type), type, at));
        Finish();
    }

    /// <summary>A factory that throws NotSupportedException (ModuleCodeGen.AttributeFactory).</summary>
    internal void EmitThrowingFactory(string message, string exceptionTypeName = "System.NotSupportedException")
    {
        ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName(exceptionTypeName)!, message);
        Finish();
    }

    /// <summary>A parameter's default value, boxed as ParameterInfo.DefaultValue reports it.</summary>
    internal void EmitDefaultValueFactory(IParameterSymbol p, SyntaxNode syntax)
    {
        var at = new IlValueOperation(syntax, ObjectType, () => default);
        var value = p.ExplicitDefaultValue;
        var type = S(p.Type);
        if (TypeMapper.IsNullable(type)) type = ((INamedTypeSymbol)type).TypeArguments[0]; // a raw value, as .NET reports it
        LLVMValueRef result = value switch
        {
            null => LlvmContext.Null(L.Ptr),
            string s => _m.LoadStringLiteral(_b, s, cold: true),
            _ when type.IsReferenceType => Box(Constant(value, ConstantTypeOf(value), at), ConstantTypeOf(value), at),
            _ => Box(Coerce(Constant(value, ConstantTypeOf(value), at), ConstantTypeOf(value), type), type, at),
        };
        _b.Ret(result);
        Finish();
    }

    /// <summary>The primitive a constant value is (int for 5, double for 1.5).</summary>
    private ITypeSymbol ConstantTypeOf(object value) => ConstantTypeOf(_m.Compilation, value);

    internal static ITypeSymbol ConstantTypeOf(Compilation compilation, object value) => compilation.GetSpecialType(value switch
    {
        bool => SpecialType.System_Boolean, char => SpecialType.System_Char, sbyte => SpecialType.System_SByte,
        byte => SpecialType.System_Byte, short => SpecialType.System_Int16, ushort => SpecialType.System_UInt16,
        int => SpecialType.System_Int32, uint => SpecialType.System_UInt32, long => SpecialType.System_Int64,
        ulong => SpecialType.System_UInt64, float => SpecialType.System_Single, double => SpecialType.System_Double,
        decimal => SpecialType.System_Decimal, string => SpecialType.System_String,
        _ => throw CompileError.Unsupported($"constant of type {value.GetType().Name}", (ISymbol?)null!),
    });

    /// <summary>`new A(args) { Named = value }` from metadata, as GetCustomAttributes creates it.</summary>
    internal void EmitAttributeFactory(ModuleCodeGen.AttributeInstance instance, SyntaxNode syntax)
    {
        var at = new IlValueOperation(syntax, ObjectType, () => default);
        var ctor = instance.Constructor;
        var arguments = ctor.Parameters.Select((p, i) => (IArgumentOperation)new IlArgumentOperation(syntax, p,
            AttributeArgument(instance.Fixed[i], p.Type, syntax, at))).ToImmutableArray();
        var created = EmitValue(new IlObjectCreationOperation(syntax, ctor, arguments));
        foreach (var (name, isField, value) in instance.Named)
        {
            var self = new IlValueOperation(syntax, ctor.ContainingType, () => created, nonNull: true);
            ISymbol? member = null;
            for (INamedTypeSymbol? t = ctor.ContainingType; t is not null && member is null; t = t.BaseType)
                member = t.GetMembers(name).FirstOrDefault(m => isField ? m is IFieldSymbol : m is IPropertySymbol);
            switch (member)
            {
                case IPropertySymbol property:
                    EmitPropertySet(new IlPropertyReferenceOperation(syntax, property, self, [], null),
                        () => EmitValue(AttributeArgument(value, property.Type, syntax, at)), property.Type);
                    break;
                case IFieldSymbol field:
                    StoreValue(ToStorage(EmitValue(AttributeArgument(value, field.Type, syntax, at)), S(field.Type)), FieldAddressOn(created, S(field)));
                    break;
                default:
                    throw CompileError.Unsupported($"named attribute argument '{name}' of '{ctor.ContainingType}'", ctor);
            }
        }
        _b.Ret(created);
        Finish();
    }

    /// <summary>An attribute argument converted to the parameter/member type it is assigned to.</summary>
    private IOperation AttributeArgument(ModuleCodeGen.AttributeValue value, ITypeSymbol declared, SyntaxNode syntax, IOperation at) =>
        new IlValueOperation(syntax, declared, () => AttributeArgumentValue(value, S(declared), at));

    private LLVMValueRef AttributeArgumentValue(ModuleCodeGen.AttributeValue value, ITypeSymbol declared, IOperation at)
    {
        switch (value.Value)
        {
            case null:
                return LlvmContext.Null(T.Value(declared));
            case string s:
                return _m.LoadStringLiteral(_b, s, cold: true);
            case ITypeSymbol type:
                return MetadataTypeObject(S(type));
            case ImmutableArray<ModuleCodeGen.AttributeValue> elements:
            {
                var arrayType = (IArrayTypeSymbol)(declared is IArrayTypeSymbol ? declared : value.Type);
                var array = NewArray(arrayType.ElementType, L.ConstInt(L.I64, elements.Length));
                var storage = T.Storage(S(arrayType.ElementType));
                for (var i = 0; i < elements.Length; i++)
                {
                    var element = AttributeArgumentValue(elements[i], S(arrayType.ElementType), at);
                    _b.Store(ToStorage(element, S(arrayType.ElementType)), _b.InBoundsGep(T.ArrayHeader(storage), array,
                        [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, i)]));
                }
                return array;
            }
            default:
            {
                // A primitive or an enum (its underlying value): boxed when the target is object.
                var source = value.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } e ? e : ConstantTypeOf(value.Value);
                var raw = Constant(value.Value, source is INamedTypeSymbol { EnumUnderlyingType: { } u } ? u : source, at);
                if (declared.IsValueType) return Coerce(raw, source is INamedTypeSymbol { EnumUnderlyingType: { } u2 } ? u2 : source, declared);
                return Box(raw, source, at);
            }
        }
    }
}
