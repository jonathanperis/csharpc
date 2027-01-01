using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Value types: user structs, Nullable&lt;T&gt; and ValueTuple (docs/03-lowering.md#structs).
///
/// Representation: an SSA value of struct type is an LLVM first-class aggregate (so loads, stores,
/// arguments and returns copy, giving C#'s value semantics for free; SROA scalarizes them again).
/// Member access needs an address: lvalues (locals, parameters, fields, array elements, `this`)
/// use their storage directly so `s.X = 1` mutates in place, and rvalues are spilled to a temporary.
/// Struct instance methods and constructors receive `this` as a pointer to the storage.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>Struct-like value types lowered to LLVM aggregates.</summary>
    internal bool IsAggregate(ITypeSymbol? type) => type is INamedTypeSymbol named
        && (TypeMapper.IsNullable(named) || named.IsTupleType || (named.TypeKind == TypeKind.Struct && _m.IsUserType(named))
            || TypeMapper.IsSpan(named) || TypeMapper.IsSpanEnumerator(named));

    private bool InStructMember => _method is { ContainingType.IsValueType: true } m && ModuleCodeGen.HasThis(m);

    /// <summary>Address of a value-type operand: its storage if it is an lvalue, else a spilled copy.</summary>
    internal LLVMValueRef AddressOrSpill(IOperation op)
    {
        if (op is IlValueOperation il) return il.HasAddress ? il.Address : Spill(il.Emit());
        if (TryAddressOfNone(op, out var pointee)) return pointee; // `p->f`, `(*p).f`, `p[i].f`
        if (op is IPropertyReferenceOperation { Property.RefKind: not RefKind.None } refProperty) return RefPropertyAddress(refProperty);
        if (op is IInvocationOperation { TargetMethod.RefKind: not RefKind.None } refCall) return EmitInvocation(refCall);
        switch (op)
        {
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput }:
                return Spill(PatternInputValue(op));
            case IInstanceReferenceOperation when InStructMember:
                return _this;
            // Reading through the address (`in` arguments, struct receivers): no covariance check.
            case IArrayElementReferenceOperation element:
                return ElementAddress(element);
            case ILocalReferenceOperation or IParameterReferenceOperation or IDeclarationExpressionOperation:
                return AddressOf(op);
            case IFieldReferenceOperation { Field: { IsStatic: true, Name: "Zero", ContainingType.SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } }:
                return Spill(EmitValue(op));
            // A library static readonly field csharpc computes (BclValueTypes' field table, e.g.
            // DateTimeOffset.MaxValue) has no storage: a method call on it gets a copy.
            case IFieldReferenceOperation { Field.IsStatic: true } bf when !_m.IsUserType(S(bf.Field).ContainingType):
                return Spill(EmitValue(op));
            case IFieldReferenceOperation f when f.Field.IsStatic || f.Instance is not null:
                return AddressOf(op);
            case IFlowCaptureReferenceOperation c when _cfg!.LvalueCaptures.Contains(c.Id):
                return CaptureAddress(c);
            case IFlowCaptureReferenceOperation c when TryGetCapture(c.Id, out var capture) && capture.Type is not null:
                return capture.Slot;
            default:
                return Spill(EmitValue(op));
        }
    }

    internal LLVMValueRef Spill(LLVMValueRef value)
    {
        var temp = NewTemp(value.Type, "tmp");
        _b.Store(value, temp);
        return temp;
    }

    /// <summary>The `this` argument for an instance member: a pointer for structs, the reference for classes.</summary>
    internal LLVMValueRef Receiver(IOperation instance, IMethodSymbol member)
    {
        if (CoreLib.IsInstanceShadow(member)) // receiver passed by value as the shadow's first parameter
            return member.Parameters[0].RefKind != RefKind.None
                ? AddressOrSpill(instance)
                : Coerce(EmitValue(instance), TypeOf(instance), S(member.Parameters[0].Type));
        if (ModuleCodeGen.IsExtensionMember(member) && member.ContainingType.ExtensionParameter is { } receiver)
            return receiver.RefKind != RefKind.None
                ? AddressOf(instance)
                : Coerce(EmitValue(instance), TypeOf(instance), S(receiver.Type));
        if (!member.ContainingType.IsValueType) return EmitValue(instance);
        // `in` / `ref readonly` receivers are readonly too: a non-readonly member works on a copy.
        if (!member.IsReadOnly && instance is IParameterReferenceOperation { Parameter.RefKind: RefKind.In or RefKind.RefReadOnlyParameter }
            or ILocalReferenceOperation { Local.RefKind: RefKind.RefReadOnly }
            or IInvocationOperation { TargetMethod.RefKind: RefKind.RefReadOnly }
            or IPropertyReferenceOperation { Property.RefKind: RefKind.RefReadOnly })
            return Spill(EmitValue(instance));
        // C# makes a defensive copy when a non-readonly member is invoked on a readonly field.
        if (instance is IFieldReferenceOperation { Field.IsReadOnly: true } f && !member.IsReadOnly
            && !(_method is { MethodKind: MethodKind.Constructor } && SymbolEqualityComparer.Default.Equals(_method.ContainingType, f.Field.ContainingType)))
            return Spill(EmitValue(instance));
        return AddressOrSpill(instance);
    }

    internal static bool ReceiverIsNonNull(IOperation? instance, IMethodSymbol member) =>
        instance is IInstanceReferenceOperation or IlValueOperation { NonNull: true } || member.ContainingType.IsValueType;

    internal LLVMValueRef FromStorage(LLVMValueRef value, ITypeSymbol type) =>
        BoolFromStorageIfNeeded(value, type);

    // ======================================================================================
    // Creation
    // ======================================================================================

    private LLVMValueRef EmitValueTypeCreation(IObjectCreationOperation creation, INamedTypeSymbol type)
    {
        var llvmType = T.Value(type);
        var args = creation.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToArray();
        if (TypeMapper.IsNullable(type))
            return args.Length == 0 ? LlvmContext.Null(llvmType) : MakeNullable(type, L.True, EmitArgumentValue(args[0]));
        if (type.IsTupleType)
        {
            var tuple = LlvmContext.Null(llvmType);
            for (var i = 0; i < args.Length; i++)
            {
                var elementType = S(type.TypeArguments[args[i].Parameter!.Ordinal]);
                var value = ToStorage(EmitArgumentValue(args[i]), elementType);
                // `new ValueTuple<T1..T7, TRest>(.., rest)`: csharpc stores the elements flat, so the rest's elements follow the seventh.
                if (i == 7 && args.Length == 8 && elementType is INamedTypeSymbol { IsTupleType: true } rest)
                {
                    for (var j = 0; j < rest.TupleElements.Length; j++)
                        tuple = TupleSet(tuple, type, 7 + j, TupleGet(value, rest, j));
                    break;
                }
                tuple = TupleSet(tuple, type, i, value);
            }
            return tuple;
        }
        if (!_m.IsUserType(type))
        {
            if (creation.Constructor is null or { Parameters.IsEmpty: true }) return LlvmContext.Null(llvmType); // new TimeSpan() etc.
            if (TrySimdCreation(creation, type) is { } vector) return vector;
            if (BclValueTypes.TryGet(creation.Constructor, out var bcl)) return CallBcl(bcl, creation.Constructor, null, creation.Arguments, creation);
            if (Intrinsics.TryGetConstructor(creation.Constructor, out var intrinsic)) return intrinsic(this, creation); // new ValueTask<T>(...)
            throw CompileError.Unsupported($"creating instances of library struct '{type}'{CompileError.NotCompiledHint(type)}", creation);
        }

        // `new S()` without an explicit parameterless constructor is just default(S).
        if (creation.Constructor is null or { IsImplicitlyDeclared: true, Parameters.IsEmpty: true })
            return LlvmContext.Null(llvmType);
        // A shadowed library struct whose shadow lacks this constructor overload (DateOnly(y, m, d, calendar)): report it, as for
        // classes, instead of calling the library's bodiless constructor (invalid IR).
        var structConstructor = S(creation.Constructor);
        if (!_m.IsUserMethod(structConstructor)) throw CompileError.MissingIntrinsic(creation.Constructor, creation);
        var temp = NewTemp(llvmType, "new." + type.Name);
        _b.Store(LlvmContext.Null(llvmType), temp); // fields the constructor doesn't assign are zero
        EmitUserCall(structConstructor, temp, selfIsNonNull: true, creation.Arguments, isVirtual: false);
        return _b.Load(llvmType, temp);
    }

    private LLVMValueRef EmitArgumentValue(IArgumentOperation a) =>
        Coerce(EmitValue(a.Value), TypeOf(a.Value), S(a.Parameter!.Type));

    // ======================================================================================
    // Nullable<T>:  { i8 hasValue, T value } — value is zero whenever hasValue is false
    // ======================================================================================

    internal LLVMValueRef NullableHas(LLVMValueRef nullable) =>
        _b.ICmp(LLVMIntPredicate.NE, _b.ExtractValue(nullable, 0, "has"), L.ConstInt(L.I8, 0));

    internal LLVMValueRef NullablePayload(LLVMValueRef nullable, ITypeSymbol underlying) =>
        FromStorage(Reinterpret(_b.ExtractValue(nullable, 1, "value"), T.Storage(underlying)), underlying);

    internal LLVMValueRef MakeNullable(ITypeSymbol nullableType, LLVMValueRef has, LLVMValueRef value)
    {
        var underlying = TypeMapper.NullableUnderlying(nullableType);
        var llvmType = T.Value(nullableType);
        var payload = ToStorage(value, underlying);
        payload = _b.Select(has, payload, LlvmContext.Null(payload.Type)); // keep the "zero when empty" invariant
        var result = _b.InsertValue(LlvmContext.Null(llvmType), _b.Cast(LLVMOpcode.ZExt, has, L.I8), 0);
        return _b.InsertValue(result, Reinterpret(payload, Native.LLVMStructGetTypeAtIndex(llvmType, 1)), 1);
    }

    /// <summary>Splits a possibly-nullable operand into (hasValue, payload, payload type).</summary>
    private (LLVMValueRef Has, LLVMValueRef Value, ITypeSymbol Type) NullableParts(LLVMValueRef value, ITypeSymbol type) =>
        TypeMapper.IsNullable(type)
            ? (NullableHas(value), NullablePayload(value, TypeMapper.NullableUnderlying(type)), TypeMapper.NullableUnderlying(type))
            : (L.True, value, type);

    internal void ThrowLibraryExceptionIf(LLVMValueRef failed, string typeName, string message, string? paramName = null)
    {
        var fail = NewBlock("throw");
        var ok = NewBlock("ok");
        _b.CondBr(failed, fail, ok);
        _b.PositionAtEnd(fail);
        var type = _m.Compilation.GetTypeByMetadataName(typeName)!;
        if (paramName is null)
            ThrowNewLibraryException(type, message);
        else
        {
            var layout = _m.GetLayout(type);
            var exception = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
            var none = LlvmContext.Null(L.Ptr);
            CallRuntime("csrt_exception_init", L.Void, [L.Ptr, L.Ptr, L.Ptr, L.Ptr], exception,
                _m.LoadStringLiteral(_b, message, cold: true), none, _m.LoadStringLiteral(_b, paramName, cold: true));
            CallRuntime("csrt_throw_object", L.Void, [L.Ptr], exception);
            _b.Unreachable();
        }
        _b.PositionAtEnd(ok);
    }

    private LLVMValueRef NullableValueOrThrow(LLVMValueRef nullable, ITypeSymbol nullableType)
    {
        ThrowLibraryExceptionIf(_b.Not(NullableHas(nullable)), "System.InvalidOperationException", "Cannot read the Value property of a Nullable object that has no value. Check HasValue before reading Value.");
        return NullablePayload(nullable, TypeMapper.NullableUnderlying(nullableType));
    }

    /// <summary>Unboxes <paramref name="obj"/> to <paramref name="nullableType"/> (null -> empty; non-null -> exact underlying unbox).</summary>
    internal LLVMValueRef UnboxNullable(ITypeSymbol nullableType, LLVMValueRef obj, LLVMValueRef underlyingMt, bool isTryCast = false)
    {
        var underlying = TypeMapper.NullableUnderlying(nullableType);
        var result = NewTemp(T.Value(nullableType), "unbox.nullable");
        _b.Store(LlvmContext.Null(T.Value(nullableType)), result);
        var unbox = NewBlock("unbox");
        var done = NewBlock("unbox.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, obj, LlvmContext.Null(L.Ptr)), done, unbox);
        _b.PositionAtEnd(unbox);
        if (isTryCast)
        {
            // `o as int?`: a box of another type gives null instead of throwing (csrt_unbox's exact check).
            var matches = NewBlock("unbox.match");
            var mt = _b.Load(L.Ptr, obj, "mt");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, mt, underlyingMt), matches, done);
            _b.PositionAtEnd(matches);
        }
        var payload = isTryCast
            ? BoxPayload(obj) // BOX_PAYLOAD (src/runtime/csrt.c): mt already matched above
            : CallRuntime("csrt_unbox_exact", L.Ptr, [L.Ptr, L.Ptr], obj, underlyingMt);
        _b.Store(MakeNullable(nullableType, L.True, LoadPayload(payload, underlying)), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(T.Value(nullableType), result);
    }

    /// <summary>Conversions with a nullable side: wrapping, lifting, unwrapping, boxing, unboxing.</summary>
    private LLVMValueRef? TryNullableConversion(IConversionOperation c, ITypeSymbol from, ITypeSymbol to)
    {
        bool fromNullable = TypeMapper.IsNullable(from), toNullable = TypeMapper.IsNullable(to);
        if (!fromNullable && !toNullable) return null;
        if (fromNullable && to.IsReferenceType) return Box(EmitValue(c.Operand), from, c);
        if (fromNullable && !toNullable)
            return Coerce(NullableValueOrThrow(EmitValue(c.Operand), from), TypeMapper.NullableUnderlying(from), to); // (T)x
        if (from.IsReferenceType)
        {
            var underlying = TypeMapper.NullableUnderlying(to);
            var mt = SharedHandleOf(SharedHandle.Cast, underlying) ?? TypeTestMethodTable(underlying) ?? MethodTableFor(underlying, c);
            return UnboxNullable(to, EmitValue(c.Operand), mt, c.IsTryCast);
        }
        return Coerce(EmitValue(c.Operand), from, to);
    }

    private LLVMValueRef CoerceAggregate(LLVMValueRef value, ITypeSymbol from, ITypeSymbol to)
    {
        if (TypeMapper.IsNullable(to))
        {
            var target = TypeMapper.NullableUnderlying(to);
            if (!TypeMapper.IsNullable(from)) return MakeNullable(to, L.True, Coerce(value, from, target));
            var (has, payload, source) = NullableParts(value, from);
            return T.Value(from).Handle == T.Value(to).Handle ? value : MakeNullable(to, has, Coerce(payload, source, target));
        }
        if (TypeMapper.IsNullable(from))
            return Coerce(NullableValueOrThrow(value, from), TypeMapper.NullableUnderlying(from), to);
        if (to is INamedTypeSymbol { IsTupleType: true } toTuple && from is INamedTypeSymbol { IsTupleType: true } fromTuple)
            return ConvertTuple(value, fromTuple, toTuple);
        return value;
    }

    private LLVMValueRef EmitNullableMember(IPropertyReferenceOperation p)
    {
        var value = EmitValue(p.Instance!);
        return p.Property.Name switch
        {
            "HasValue" => NullableHas(value),
            "Value" => NullableValueOrThrow(value, S(p.Property.ContainingType)),
            _ => throw CompileError.Unsupported($"Nullable<T>.{p.Property.Name}", p),
        };
    }

    private LLVMValueRef EmitNullableMethod(IInvocationOperation inv)
    {
        var type = S(inv.TargetMethod.ContainingType);
        if (inv.Instance is null)
            throw CompileError.Unsupported($"Nullable<T>.{inv.TargetMethod.Name} without an instance", inv);
        var value = EmitValue(inv.Instance);
        var underlying = TypeMapper.NullableUnderlying(type);
        return (inv.TargetMethod.Name, inv.Arguments.Length) switch
        {
            ("get_HasValue", 0) => NullableHas(value),
            ("get_Value", 0) => NullableValueOrThrow(value, type),
            ("GetValueOrDefault", 0) => NullablePayload(value, underlying),
            ("GetValueOrDefault", 1) => _b.Select(NullableHas(value), NullablePayload(value, underlying), EmitArgumentValue(inv.Arguments[0])),
            ("ToString", 0) => FormatValue(value, type, inv),
            ("GetHashCode", 0) => HashOf(type, value, inv),
            // Nullable<T>.Equals(object): an empty T? equals only null, otherwise T's Equals(object).
            ("Equals", 1) when inv.TargetMethod.Parameters[0].Type.SpecialType == SpecialType.System_Object
                => NullableEqualsObject(value, underlying, EmitArgument(inv.Arguments[0]), inv),
            _ => throw CompileError.Unsupported($"Nullable<T>.{inv.TargetMethod.Name}", inv),
        };
    }

    private LLVMValueRef NullableEqualsObject(LLVMValueRef value, ITypeSymbol underlying, LLVMValueRef other, IOperation at)
    {
        var isNull = _b.ICmp(LLVMIntPredicate.EQ, other, LlvmContext.Null(L.Ptr));
        var result = NewTemp(L.I1, "nullable.eq");
        _b.Store(isNull, result);
        var set = NewBlock("nullable.eq.set");
        var done = NewBlock("nullable.eq.done");
        _b.CondBr(NullableHas(value), set, done);
        _b.PositionAtEnd(set);
        _b.Store(ShortCircuit(isAnd: true,
        [
            () => _b.Not(isNull),
            () => { var boxed = Box(NullablePayload(value, underlying), underlying, at); return VirtualCall(ObjectMethod("Equals", 1), boxed, [boxed, other]); },
        ]), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I1, result);
    }

    /// <summary>Lifted operators: null if either operand is null; lifted comparisons are false, except == on two nulls.</summary>
    internal LLVMValueRef LiftedArithmetic(BinaryOperatorKind kind, LLVMValueRef l, ITypeSymbol lt, LLVMValueRef r, ITypeSymbol rt,
        ITypeSymbol resultType, IOperation at)
    {
        var (lh, lv, lu) = NullableParts(l, lt);
        var (rh, rv, ru) = NullableParts(r, rt);
        var both = _b.BinOp(LLVMOpcode.And, lh, rh);
        switch (kind)
        {
            case BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals:
            {
                var equal = _b.BinOp(LLVMOpcode.Or,
                    _b.BinOp(LLVMOpcode.And, both, Arithmetic(BinaryOperatorKind.Equals, lv, rv, lu, ru, at)),
                    _b.BinOp(LLVMOpcode.And, _b.Not(lh), _b.Not(rh)));
                return kind == BinaryOperatorKind.Equals ? equal : _b.Not(equal);
            }
            case BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual
                or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual:
                return _b.BinOp(LLVMOpcode.And, both, Arithmetic(kind, lv, rv, lu, ru, at));
        }
        if (!TypeMapper.IsNullable(resultType)) throw CompileError.Unsupported($"lifted operator {kind}", at);
        if (lu.SpecialType == SpecialType.System_Boolean && kind is BinaryOperatorKind.And or BinaryOperatorKind.Or)
        {
            // C# three-valued logic: false & null == false, true | null == true, otherwise null wins.
            var isAnd = kind == BinaryOperatorKind.And;
            var lDecides = _b.BinOp(LLVMOpcode.And, lh, isAnd ? _b.Not(lv) : lv);
            var rDecides = _b.BinOp(LLVMOpcode.And, rh, isAnd ? _b.Not(rv) : rv);
            var decided = _b.BinOp(LLVMOpcode.Or, lDecides, rDecides);
            var has = _b.BinOp(LLVMOpcode.Or, decided, both);
            var value = isAnd ? _b.BinOp(LLVMOpcode.And, has, _b.Not(decided)) : decided;
            return MakeNullable(resultType, has, value);
        }

        if (kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder && lv.Type.IsInteger)
        {
            // Only divide when both are present: a null divisor must yield null, not DivideByZeroException.
            var result = NewTemp(T.Value(resultType), "lifted");
            _b.Store(LlvmContext.Null(T.Value(resultType)), result);
            var compute = NewBlock("lifted.compute");
            var done = NewBlock("lifted.done");
            _b.CondBr(both, compute, done);
            _b.PositionAtEnd(compute);
            _b.Store(MakeNullable(resultType, L.True, Arithmetic(kind, lv, rv, lu, ru, at)), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(T.Value(resultType), result);
        }
        return MakeNullable(resultType, both, Arithmetic(kind, lv, rv, lu, ru, at));
    }

    private LLVMValueRef EmitLiftedUnary(IUnaryOperation op)
    {
        var operandType = TypeOf(op.Operand)!;
        var resultType = TypeOf(op)!;
        var (has, payload, underlying) = NullableParts(EmitValue(op.Operand), operandType);
        if (op.IsChecked && op.OperatorKind == UnaryOperatorKind.Minus && !payload.Type.IsFloatingPoint)
        {
            var slot = NewTemp(T.Value(resultType), "lifted.neg");
            _b.Store(LlvmContext.Null(T.Value(resultType)), slot);
            var compute = NewBlock("lifted.neg.compute");
            var done = NewBlock("lifted.neg.done");
            _b.CondBr(has, compute, done);
            _b.PositionAtEnd(compute);
            _b.Store(MakeNullable(resultType, L.True, CheckedArithmetic("sub", L.ConstInt(payload.Type, 0), payload, TypeMapper.IsSigned(underlying))), slot);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(T.Value(resultType), slot);
        }
        var result = op.OperatorKind switch
        {
            UnaryOperatorKind.Plus => payload,
            UnaryOperatorKind.Minus => payload.Type.IsFloatingPoint ? _b.FNeg(payload) : _b.Neg(payload),
            UnaryOperatorKind.BitwiseNegation or UnaryOperatorKind.Not => _b.Not(payload),
            _ => throw CompileError.Unsupported($"lifted unary operator {op.OperatorKind}", op),
        };
        return MakeNullable(resultType, has, result);
    }

    private LLVMValueRef NullablePatternTest(LLVMValueRef value, ITypeSymbol inputType, IPatternOperation pattern)
    {
        var underlying = TypeMapper.NullableUnderlying(inputType);
        bool IsUnderlyingOrSelf(ITypeSymbol? matched) => matched is null || SymbolEqualityComparer.Default.Equals(S(matched), underlying) || SymbolEqualityComparer.Default.Equals(S(matched), inputType);
        var has = NullableHas(value);
        switch (pattern)
        {
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                return _b.Not(has);
            case IDiscardPatternOperation:
                return L.True;
            case IDeclarationPatternOperation { MatchesNull: true, DeclaredSymbol: ILocalSymbol whole }:
                StoreValue(ToStorage(Coerce(value, inputType, S(whole.Type)), S(whole.Type)), LocalSlot(whole));
                return L.True;
            // `x is int n` / `x is int` on an int?: the value is there. A pattern of another type (`v is IFormattable f` in generic code with T = int?)
            // tests and converts the payload like any value of the underlying type (default).
            case IDeclarationPatternOperation declaration when IsUnderlyingOrSelf(declaration.MatchedType):
                if (declaration.DeclaredSymbol is ILocalSymbol local)
                    StoreValue(ToStorage(Coerce(NullablePayload(value, underlying), underlying, S(local.Type)), S(local.Type)), LocalSlot(local));
                return has;
            case ITypePatternOperation typePattern when IsUnderlyingOrSelf(typePattern.MatchedType):
                return has;
            case INegatedPatternOperation negated:
                return _b.Not(NullablePatternTest(value, inputType, negated.Pattern));
            case IBinaryPatternOperation binary:
                return ShortCircuit(isAnd: binary.OperatorKind != BinaryOperatorKind.Or,
                [
                    () => NullablePatternTest(value, inputType, binary.LeftPattern),
                    () => NullablePatternTest(value, inputType, binary.RightPattern),
                ]);
            default:
                return ShortCircuit(isAnd: true, [() => has, () => PatternTest(NullablePayload(value, underlying), underlying, pattern)]);
        }
    }

    // ======================================================================================
    // ValueTuple: flattened { T1, T2, ... }
    // ======================================================================================

    private LLVMValueRef BuildTuple(ITupleOperation tuple, INamedTypeSymbol type)
    {
        type = (INamedTypeSymbol)S(type); // `(item1, item2)` typed (T1, T2) inside generic code
        var elements = type.TupleElements;
        if (elements.Length != tuple.Elements.Length) throw CompileError.Unsupported("tuple with more than 7 elements", tuple);
        var result = LlvmContext.Null(T.Value(type));
        for (var i = 0; i < elements.Length; i++)
        {
            var element = tuple.Elements[i];
            var elementType = elements[i].Type;
            var value = element switch
            {
                ITupleOperation nested when elementType is INamedTypeSymbol { IsTupleType: true } nestedType => BuildTuple(nested, nestedType),
                { Type: null } => Constant(null, elementType, element),
                _ => Coerce(EmitValue(element), TypeOf(element), elementType),
            };
            result = TupleSet(result, type, i, ToStorage(value, elementType));
        }
        return result;
    }

    private LLVMValueRef ConvertTuple(LLVMValueRef value, INamedTypeSymbol from, INamedTypeSymbol to)
    {
        if (T.Value(from).Handle == T.Value(to).Handle) return value; // only names differ
        var result = LlvmContext.Null(T.Value(to));
        for (var i = 0; i < to.TupleElements.Length; i++)
        {
            var (source, target) = (from.TupleElements[i].Type, to.TupleElements[i].Type);
            var element = Coerce(TupleElement(value, from, i), source, target);
            result = TupleSet(result, to, i, ToStorage(element, target));
        }
        return result;
    }

    private LLVMValueRef TupleElement(LLVMValueRef tuple, INamedTypeSymbol type, int index) =>
        FromStorage(TupleGet(tuple, type, index), type.TupleElements[index].Type);

    /// <summary>Element <paramref name="index"/> of a tuple value, in its storage type (TypeMapper.TupleLayout: the slot may store it differently).</summary>
    internal LLVMValueRef TupleGet(LLVMValueRef tuple, INamedTypeSymbol type, int index) =>
        Reinterpret(_b.ExtractValue(tuple, T.TupleLayout((INamedTypeSymbol)S(type)).Slots[index]), T.Storage(S(type.TupleElements[index].Type)));

    /// <summary>The tuple value with element <paramref name="index"/> replaced by <paramref name="storage"/> (the element's storage type).</summary>
    internal LLVMValueRef TupleSet(LLVMValueRef tuple, INamedTypeSymbol type, int index, LLVMValueRef storage)
    {
        var slot = T.TupleLayout((INamedTypeSymbol)S(type)).Slots[index];
        return _b.InsertValue(tuple, Reinterpret(storage, Native.LLVMStructGetTypeAtIndex(tuple.Type, slot)), slot);
    }

    /// <summary>
    /// A value as another LLVM type of the same size and bytes: an element and the slot that stores it at the runtime's offset (an Int128 as
    /// two i64, a 16-aligned struct as its 8-aligned twin). Through a stack temporary, which LLVM folds away.
    /// </summary>
    internal LLVMValueRef Reinterpret(LLVMValueRef value, LLVMTypeRef type)
    {
        if (value.Type.Handle == type.Handle) return value;
        // Same size or nothing: a wider load would read past the temporary.
        if (T.Target.SizeOf(value.Type) != T.Target.SizeOf(type))
            throw new InvalidOperationException($"csharpc internal error: reinterpreting {T.Target.SizeOf(value.Type)} bytes as {T.Target.SizeOf(type)}");
        var temp = NewTemp(T.Target.AlignOf(value.Type) >= T.Target.AlignOf(type) ? value.Type : type, "reinterpret");
        _b.Store(value, temp);
        return _b.Load(type, temp);
    }

    private LLVMValueRef EmitTupleBinary(ITupleBinaryOperation op)
    {
        if (TypeOf(op.LeftOperand) is not INamedTypeSymbol { IsTupleType: true } lt || TypeOf(op.RightOperand) is not INamedTypeSymbol { IsTupleType: true } rt)
            throw CompileError.Unsupported("tuple comparison with untyped elements", op);
        var l = EmitValue(op.LeftOperand);
        var r = EmitValue(op.RightOperand);
        var equal = L.True;
        for (var i = 0; i < lt.TupleElements.Length; i++)
        {
            var (ltype, rtype) = (S(lt.TupleElements[i].Type), S(rt.TupleElements[i].Type));
            if (IsAggregate(ltype) || IsAggregate(rtype)) throw CompileError.Unsupported("nested tuple comparison", op);
            var common = TupleComparisonType(ltype, rtype);
            var a = Coerce(TupleElement(l, lt, i), ltype, common);
            var b = Coerce(TupleElement(r, rt, i), rtype, common);
            equal = _b.BinOp(LLVMOpcode.And, equal, Arithmetic(BinaryOperatorKind.Equals, a, b, common, common, op));
        }
        return op.OperatorKind == BinaryOperatorKind.Equals ? equal : _b.Not(equal);
    }

    private ITypeSymbol TupleComparisonType(ITypeSymbol a, ITypeSymbol b)
    {
        if (SymbolEqualityComparer.Default.Equals(a, b)) return a;
        if (a.SpecialType == SpecialType.System_Double || b.SpecialType == SpecialType.System_Double)
            return _m.Compilation.GetSpecialType(SpecialType.System_Double);
        if (a.SpecialType == SpecialType.System_Single || b.SpecialType == SpecialType.System_Single)
            return _m.Compilation.GetSpecialType(SpecialType.System_Single);
        if (a.SpecialType == SpecialType.System_Decimal || b.SpecialType == SpecialType.System_Decimal)
            return _m.Compilation.GetSpecialType(SpecialType.System_Decimal);
        if (a.SpecialType == SpecialType.System_UInt64 || b.SpecialType == SpecialType.System_UInt64)
            return _m.Compilation.GetSpecialType(SpecialType.System_UInt64);
        if (a.SpecialType == SpecialType.System_Int64 || b.SpecialType == SpecialType.System_Int64)
            return _m.Compilation.GetSpecialType(SpecialType.System_Int64);
        if ((a.SpecialType == SpecialType.System_IntPtr && b.SpecialType == SpecialType.System_UInt32)
            || (b.SpecialType == SpecialType.System_IntPtr && a.SpecialType == SpecialType.System_UInt32))
            return _m.Compilation.GetSpecialType(SpecialType.System_Int64);
        if (a.SpecialType == SpecialType.System_UIntPtr || b.SpecialType == SpecialType.System_UIntPtr)
            return _m.Compilation.GetSpecialType(SpecialType.System_UIntPtr);
        if (a.SpecialType == SpecialType.System_IntPtr || b.SpecialType == SpecialType.System_IntPtr)
            return _m.Compilation.GetSpecialType(SpecialType.System_IntPtr);
        if ((a.SpecialType == SpecialType.System_UInt32 && TypeMapper.IsSigned(b))
            || (b.SpecialType == SpecialType.System_UInt32 && TypeMapper.IsSigned(a)))
            return _m.Compilation.GetSpecialType(SpecialType.System_Int64);
        if (a.SpecialType == SpecialType.System_UInt32 || b.SpecialType == SpecialType.System_UInt32)
            return _m.Compilation.GetSpecialType(SpecialType.System_UInt32);
        if (a.IsReferenceType && b.IsReferenceType)
            return _m.Compilation.GetSpecialType(SpecialType.System_Object);
        if (a.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer || b.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
            return _m.Compilation.CreatePointerTypeSymbol(_m.Compilation.GetSpecialType(SpecialType.System_Void));
        return _m.Compilation.GetSpecialType(SpecialType.System_Int32);
    }

    /// <summary>`var (a, b) = tupleValue;` — targets first, then the value, then element-wise stores.</summary>
    private LLVMValueRef EmitTupleValueDeconstruction(ITupleOperation targets, IOperation value)
    {
        if (TypeOf(value) is not INamedTypeSymbol { IsTupleType: true } && UserDeconstruct(targets, value) is { } viaMethod) return viaMethod;
        if (TypeOf(value) is not INamedTypeSymbol { IsTupleType: true } tupleType || tupleType.TupleElements.Length != targets.Elements.Length)
            throw CompileError.Unsupported("deconstruction of this value", value);
        // Target locations are evaluated first (left to right, nested included), then the value.
        var plan = PlanTupleTargets(targets);
        var tuple = EmitValue(value);
        StoreTupleTargets(plan, tuple, tupleType);
        return default;
    }

    private sealed record TupleTargetPlan(IOperation Target, LLVMValueRef Address, List<TupleTargetPlan>? Nested, PropertyTarget? Property = null,
        CovariantStore? Covariant = null, PropertyCapture? CapturedProperty = null);

    /// <summary>A property (or indexer) deconstruction target: receiver and indexer arguments, already evaluated.</summary>
    private sealed record PropertyTarget(IPropertyReferenceOperation Reference, IPropertySymbol Property, LLVMValueRef Self,
        Dictionary<IArgumentOperation, LLVMValueRef>? Arguments);

    private List<TupleTargetPlan> PlanTupleTargets(ITupleOperation targets) =>
        [.. targets.Elements.Select(e =>
        {
            var inner = e is IDeclarationExpressionOperation { Expression: ITupleOperation dt } ? dt : e as ITupleOperation;
            if (inner is not null) return new TupleTargetPlan(e, default, PlanTupleTargets(inner));
            return PlanTarget(e);
        })];

    /// <summary>
    /// Evaluates the location part of one deconstruction target, left to right before any value
    /// (C#: `(X, this[i]) = (a, b)` evaluates the receivers and `i` first, then a and b, then assigns).
    /// </summary>
    private TupleTargetPlan PlanTarget(IOperation e)
    {
        if (e is IDiscardOperation) return new TupleTargetPlan(e, default, null);
        // A property Roslyn captured before the right side's control flow (`(a[i].Prop, x) = (c ? 1 : 2, y)`): its receiver and
        // arguments were evaluated at the capture; the store goes through its setter (#386).
        if (e is IFlowCaptureReferenceOperation r && _cfg!.PropertyCaptures.TryGetValue(r.Id, out var captured))
            return new TupleTargetPlan(e, default, null, CapturedProperty: captured);
        if (e is IPropertyReferenceOperation { Property.RefKind: RefKind.None } p)
        {
            var property = S(p.Property);
            if (!_m.IsUserType(property.ContainingType) || property.ContainingType.TypeKind == TypeKind.Interface)
                throw CompileError.Unsupported($"deconstruction into '{property.ContainingType}.{property.Name}'", p);
            var self = property.IsStatic ? default
                : property.ContainingType.IsValueType ? AddressOrSpill(p.Instance!) : EmitValue(p.Instance!);
            if (property.SetMethod is not { } setter)
            {
                // Get-only auto-property assigned in a constructor: the backing field.
                var field = BackingField(property);
                return new TupleTargetPlan(e, field.IsStatic ? (_m.IsCanonDependent(field.ContainingType) ? StaticFieldAddress(field) : _m.StaticField(field)) : FieldAddressOn(self, field), null);
            }
            Dictionary<IArgumentOperation, LLVMValueRef>? arguments = null;
            if (!p.Arguments.IsEmpty)
            {
                arguments = new Dictionary<IArgumentOperation, LLVMValueRef>(ReferenceEqualityComparer.Instance);
                foreach (var argument in p.Arguments) arguments[argument] = EmitArgument(argument, setter);
            }
            return new TupleTargetPlan(e, default, null, new PropertyTarget(p, property, self, arguments));
        }
        var address = StoreAddress(e, out var covariant);
        return new TupleTargetPlan(e, address, null, Covariant: covariant);
    }

    /// <summary>Assigns <paramref name="value"/> (of <paramref name="valueType"/>) to a planned target.</summary>
    private void StoreTarget(TupleTargetPlan target, LLVMValueRef value, ITypeSymbol valueType)
    {
        if (target.Property is { } pt)
        {
            var saved = _argumentCache;
            if (pt.Arguments is not null) _argumentCache = pt.Arguments;
            CallAccessor(pt.Reference, pt.Property.SetMethod!, pt.Self, [Coerce(value, valueType, pt.Property.Type)]);
            _argumentCache = saved;
            return;
        }
        if (target.CapturedProperty is { } cp)
        {
            SetCapturedProperty(cp, Coerce(value, valueType, cp.Property.Type));
            return;
        }
        if (target.Address.Handle == 0) return;
        var targetType = TypeOf(target.Target)!;
        value = Coerce(value, valueType, targetType);
        if (target.Covariant is { } c) NullableArrayStoreCheck(c.Array, c.Type, value, c.MayBeNull);
        StoreValue(ToStorage(value, targetType), target.Address);
    }

    private void StoreTupleTargets(List<TupleTargetPlan> plan, LLVMValueRef tuple, INamedTypeSymbol tupleType)
    {
        for (var i = 0; i < plan.Count; i++)
        {
            var elementType = S(tupleType.TupleElements[i].Type);
            var element = TupleElement(tuple, tupleType, i);
            if (plan[i].Nested is { } nested)
            {
                if (elementType is not INamedTypeSymbol { IsTupleType: true } nestedType || nestedType.TupleElements.Length != nested.Count)
                    throw CompileError.Unsupported("nested deconstruction of a non-tuple element", plan[i].Target);
                StoreTupleTargets(nested, element, nestedType);
                continue;
            }
            StoreTarget(plan[i], element, elementType);
        }
    }

    // ======================================================================================
    // Formatting (interpolation, concatenation, Console.Write) of any value
    // ======================================================================================

    internal LLVMValueRef FormatValue(LLVMValueRef value, ITypeSymbol type, IOperation at)
    {
        if (type.SpecialType == SpecialType.System_String) return value;
        if (Int128Support.Is128(type)) return Int128Support.Format(this, value, TypeMapper.IsSigned(type));
        if (FormatPrimitive(value, type) is { } primitive) return primitive;
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            var formatter = _m.EnumFormatter(enumType);
            return _b.Call(formatter.Type, formatter.Fn, [value]);
        }
        if (type.IsReferenceType)
        {
            _m.WarnExceptionToString(type, at);
            return ObjectToString(value);
        }

        if (TypeMapper.IsNullable(type))
        {
            // null formats as the empty string.
            var (has, payload, underlying) = NullableParts(value, type);
            var result = NewTemp(L.Ptr, "fmt");
            _b.Store(_m.StringLiteral(""), result);
            var format = NewBlock("fmt.value");
            var done = NewBlock("fmt.done");
            _b.CondBr(has, format, done);
            _b.PositionAtEnd(format);
            _b.Store(FormatValue(payload, underlying, at), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(L.Ptr, result);
        }
        if (type is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            // ValueTuple.ToString(): "(a, b, c)"
            var text = _m.StringLiteral("(");
            for (var i = 0; i < tuple.TupleElements.Length; i++)
            {
                if (i > 0) text = ConcatStrings(text, _m.StringLiteral(", "));
                text = ConcatStrings(text, FormatValue(TupleElement(value, tuple, i), tuple.TupleElements[i].Type, at));
            }
            return ConcatStrings(text, _m.StringLiteral(")"));
        }
        // A library struct with a corelib shadow (RSAParameters in a tuple, from IL) formats as the shadow.
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct } library && _m.CoreLib.TryMap(library) is { TypeKind: TypeKind.Struct } shadow
            && _m.IsUserType(shadow) && !SymbolEqualityComparer.Default.Equals(shadow, type))
            return FormatValue(value, shadow, at);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct } user && _m.IsUserType(user))
        {
            var toString = user.GetMembers("ToString").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsOverride && m.Parameters.IsEmpty);
            if (toString is not null)
                return DirectCall(toString, [Spill(value)]);
            return ObjectToString(Box(value, type, at)); // ValueType.ToString(): the type name
        }
        if (IsIndexType(type)) return FormatIndex(value, at);
        if (IsRangeType(type)) // Range.ToString(): "start..end"
            return ConcatStrings(ConcatStrings(FormatIndex(_b.ExtractValue(value, 0), at), _m.StringLiteral("..")), FormatIndex(_b.ExtractValue(value, 1), at));
        if (IsSimdStruct(type)) return FormatSimd(value, ElementOfVector((INamedTypeSymbol)type, at), at);
        // Span<char>.ToString() (and ReadOnlySpan/Memory/ReadOnlyMemory) is the characters; other element
        // types give "System.Span<Int32>[5]".
        if (TypeMapper.IsSpan(type) && type is INamedTypeSymbol { TypeArguments: [var element] } span)
        {
            var length = _b.ExtractValue(value, 1);
            if (element.SpecialType == SpecialType.System_Char)
                return CallRuntime("csrt_string_from_chars", L.Ptr, [L.Ptr, L.I32], _b.ExtractValue(value, 0), length);
            if (element is INamedTypeSymbol { IsGenericType: false } named && !_m.IsCanonDependent(named))
            {
                var prefix = _m.LoadStringLiteral(_b, $"System.{span.MetadataName[..^2]}<{named.MetadataName}>[", cold: true);
                var count = FormatValue(length, _m.Compilation.GetSpecialType(SpecialType.System_Int32), at);
                return ConcatStrings(ConcatStrings(prefix, count), _m.StringLiteral("]"));
            }
        }
        // A library struct that does not override ToString formats as ValueType.ToString(): its full name, known here for a
        // non-generic one (System.IO.Pipes interpolates a CancellationToken into a message).
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsGenericType: false } plain
            && !_m.IsCanonDependent(plain)
            && !plain.GetMembers("ToString").OfType<IMethodSymbol>().Any(m => m.IsOverride && m.Parameters.IsEmpty))
            return _m.LoadStringLiteral(_b, Mangler.MetadataName(plain), cold: true); // (Outer+Inner, as Type.FullName)
        throw CompileError.Unsupported($"formatting '{type}'", at);
    }
}
