using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

public sealed partial class FunctionCodeGen
{
    // ======================================================================================
    // Calls
    // ======================================================================================

    private IMethodSymbol? _lastDirectUserCallTarget;

    private LLVMValueRef EmitInvocation(IInvocationOperation inv)
    {
        var isIl = inv is IlOperation;
        // [Conditional] methods are void, so an omitted call has no value (FunctionCodeGen.Conditional.cs).
        if (!isIl && IsConditionallyOmitted(inv)) return default;
        if (!isIl && InterceptorOf(inv) is { } interceptor) return EmitInterceptedCall(inv, interceptor); // FunctionCodeGen.Interceptors.cs
        var target = S(inv.TargetMethod);
        if (!isIl) NoteDynamicallyAccessedArguments(target, inv.Arguments);
        else if (target.Name == "Bind") NoteConfigurationBinderBind(target, inv.Arguments);
        if (Intrinsics.TryGetConsoleFastPath(inv, out var consoleFastPath)) return consoleFastPath(this, inv);
        if (!isIl)
        {
            if (inv.Arguments is [{ Value.ConstantValue: { HasValue: true, Value: string typeName } }, ..] && IsGetTypeByName(target)) _m.NoteTypeByName(typeName);
            NoteSourceReflectedCall(inv, target);
            if (TryDefaultComparerCall(inv, target) is { } defaultComparerResult) return defaultComparerResult;
        }
        if (inv.Instance is { } shadowReceiver && _m.CoreLib.MapForReceiver(target, TypeOf(shadowReceiver)) is { } shadowMember) target = shadowMember;
        if (IsCoreIntrinsic(target)) return EmitCoreIntrinsic(target, inv);
        if (!isIl && inv.Instance is null && inv.Arguments.IsEmpty && _m.HasSubstitutions)
        {
            if (!IsCheckedFeatureGuard(target) && FeatureSwitchValue(target) is { } fs)
                return Constant(fs, S(target.ReturnType), inv);
            if ((_m.SubstitutedIntStub(target) ?? TargetIntFeatureSwitch(target, _m.Types) ?? _m.ConstantIntFeatureSwitch(target)) is { } intStub)
                return Constant(intStub, S(target.ReturnType), inv);
            if (_m.TryGetSubstitutedMethodStub(target, out var substVal, out var hasSubstVal))
            {
                if (target.ReturnsVoid) return default;
                var retType = S(target.ReturnType);
                return hasSubstVal && substVal is not null ? Constant(substVal, retType, inv) : LlvmContext.Null(T.Value(retType));
            }
        }
        if (TrySimdCall(inv, target) is { } simd) return simd;
        if (TryIsaCall(inv, target) is { } isa) return isa; // Sse2.X, Ssse3.Shuffle... (FunctionCodeGen.X86Isa.cs)
        if (target is { Name: "RunClassConstructor", IsStatic: true, ContainingType: { Name: "RuntimeHelpers", ContainingNamespace.Name: "CompilerServices" } } && inv.Arguments.Length == 1)
        {
            if (inv.Arguments[0].Value is IPropertyReferenceOperation { Property.Name: "TypeHandle", Instance: ITypeOfOperation known }
                && S(known.TypeOperand) is var knownType && !_m.SharedGenericsInfo.IsMarker(knownType))
            {
                if (knownType is INamedTypeSymbol named) EnsureClassInitialized(named);
                return default;
            }
            EmitRunClassConstructorHandle(EmitArgumentValue(inv.Arguments[0]));
            return default;
        }
        NoteReflectionRoots(target, inv);
        if (!isIl) RecordSourceMakeGenericAndFlow(target, inv);
        if (inv is IlOperation && InFrameworkIl && inv.Instance is { } fieldsReceiver && target is { Name: "GetFields", Parameters: [{ Type.Name: "BindingFlags" }], ContainingType: { Name: "Type", ContainingNamespace.Name: "System" } })
            return CallCoreLib("FieldReflection", "FrameworkGetFields", [EmitValue(fieldsReceiver), EmitArgumentValue(inv.Arguments[0])]);
        if (TypeObjectMember(inv.TargetMethod, inv.Instance) is { } typeMember) return CallBcl(typeMember, inv.TargetMethod, inv.Instance, inv.Arguments, inv);
        if (inv is IlOperation && InFrameworkIl && inv.Instance is { } attributeReceiver && FrameworkAttributeQuery(inv.TargetMethod) is { } attributeQuery)
            return CallCoreLib("ReflectionRuntime", attributeQuery, [EmitValue(attributeReceiver), .. inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(EmitArgumentValue)]);
        if (inv is IlOperation && InFrameworkIl && FrameworkStaticAttributeQuery(inv) is { } staticAttributes) return staticAttributes;
        if (!_memberInfoDispatch && (inv is IlOperation || IsSimpleMemberInfoReceiver(inv.Instance, inv.TargetMethod)) && inv.Instance is { } memberInfoReceiver && inv.TargetMethod is { IsStatic: false, IsVirtual: true } or { IsStatic: false, IsAbstract: true }
            && IsMemberInfoReference(memberInfoReceiver, inv.TargetMethod) && BclValueTypes.TryGetForType(inv.TargetMethod, out var typeOrMemberInfo))
            return EmitTypeOrMemberInfo(inv.TargetMethod, memberInfoReceiver, inv.Arguments, typeOrMemberInfo, inv,
                cached => EmitInvocation(inv is IlOperation ? new IlInvocationOperation(inv.Syntax, inv.TargetMethod, cached, inv.IsVirtual, inv.Arguments, inv.ConstrainedToType) : inv));
        if (UnsafeAccessorOf(target) is { } unsafeAccessor) return EmitUnsafeAccessor(target, unsafeAccessor, inv);
        if (target.IsStatic && (TryUnsafeMethod(target, inv) ?? TryMemoryMarshalReference(target, inv) ?? TryMarshalLayoutMethod(target, inv)) is { } unsafeResult) return unsafeResult;
        // `T.Create()` on a static abstract/virtual interface member: after substitution T is concrete.
        if (ResolveStaticInterfaceMember(target, inv.ConstrainedToType) is { } staticImpl)
            return EmitUserCall(staticImpl, default, true, inv.Arguments, isVirtual: false);
        if (TryGenericMathStatic(inv, target) is { } genericMath) return genericMath;
        if (target.ContainingType.SpecialType == SpecialType.System_Enum && target.IsStatic && TryEnumStatic(inv, target) is { } enumResult) return enumResult;
        if (TryNumericCreate(inv, target) is { } created) return created;
        if (target is { Name: "GetType", Parameters.IsEmpty: true } && (target.ContainingType.SpecialType == SpecialType.System_Object
            || target.ContainingType is { Name: "Exception" or "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }))
            return EmitGetType(inv);
        if (TryEmitTupleMethod(inv, target) is { } tupleMethodResult) return tupleMethodResult;
        if (TryEmitStringBuilderInterpolation(inv, target) is { } sbResult) return sbResult;
        if (target.MethodKind == MethodKind.DelegateInvoke) return EmitDelegateInvoke(inv);
        if (target.MethodKind == MethodKind.LocalFunction) return CallLocalFunction(inv);
        // Nullable<T> instance members only. A null Instance here used to NRE the compiler while building
        // reflection invokers (ExpressionTreeExample); turn that into an explicit unsupported diagnostic.
        if (TypeMapper.IsNullable(target.ContainingType) && !target.IsStatic)
            return inv.Instance is null
                ? throw CompileError.Unsupported($"Nullable<T>.{target.Name} without an instance", inv)
                : EmitNullableMethod(inv);
        if (target.ContainingType is { IsTupleType: true } && !target.IsStatic && TryTupleMethod(inv, target) is { } tupleResult) return tupleResult;
        if (TryValueEqualityCall(inv, target) is { } equalityResult) return equalityResult;
        // Span enumerators are ref structs with no state to dispose (the foreach finally calls IDisposable.Dispose).
        if (target.Name == "Dispose" && TypeMapper.IsSpanEnumerator(TypeOf(inv.Instance))) return default;
        // foreach over an array cast in its header (`(IEnumerable<T>)array`): its enumerator is the stack index of
        // ArrayGetEnumerator, and the finally's `((IDisposable)e).Dispose()` reaches it through a conversion. An array's enumerator
        // disposes nothing, as SZGenericArrayEnumerator's Dispose in .NET; an interface call on the stack slot read garbage (#516).
        if (IsArrayEnumeratorDispose(inv)) return default;
        if (!target.IsStatic && inv.Instance is { } receiver)
        {
            var receiverType = TypeOf(receiver);
            // Interface members (user or library, e.g. IComparable<T>.CompareTo): devirtualize or dispatch.
            // Enumerating an array (GetEnumerator on it, members of its enumerator) has a lowering of its own;
            // every other interface member on an array receiver (IL: `((ICollection<T>)_items).Contains(x)`)
            // binds to the corelib's array helpers like any interface call.
            if (target.ContainingType.TypeKind == TypeKind.Interface
                && (!IsArrayEnumeration(receiver) || target.ContainingType.Name is "IStructuralComparable" or "IStructuralEquatable"
                    || IsEscapingArrayGetEnumerator(inv) || (target.Name != "GetEnumerator" && !TryArrayEnumerator(receiver, out _))))
            {
                if (_m.ReflectionDataAll) _m.NoteReflectionDataAllMethod(target);
                return EmitInterfaceCall(target, receiver, inv.Arguments, [], inv);
            }
            // object.ToString/Equals/GetHashCode on a value-type receiver (a substituted T): box, then dispatch.
            if (receiverType is { IsValueType: true } && target.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType)
            {
                if (target.Name == "ToString" && target.Parameters.IsEmpty) return FormatValue(EmitValue(receiver), receiverType, inv);
                // IL's `constrained. T? callvirt object::Equals/GetHashCode`: Nullable<T>'s overrides, which an
                // empty T? answers without a box (boxing it gives null).
                // object.GetHashCode() of a value type is what EqualityComparer<T>.Default.GetHashCode is for it (HashOf), without the box and
                // the virtual call: the framework's collections hash a `T item` this way (HashSet<T>).
                if (target.Name == "GetHashCode" && target.Parameters.IsEmpty)
                    return HashOf(receiverType, EmitValue(receiver), inv);
                if (TypeMapper.IsNullable(receiverType) && target.Name == "Equals" && target.Parameters is [{ Type.SpecialType: SpecialType.System_Object }])
                    return NullableEqualsObject(EmitValue(receiver), TypeMapper.NullableUnderlying(receiverType), EmitArgument(inv.Arguments[0]), inv);
                var boxed = Box(EmitValue(receiver), receiverType, inv);
                var extra = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(EmitArgument);
                return VirtualCall(target, boxed, [boxed, .. extra]);
            }
        }
        // `: base()` / `: base(delay)` of a class deriving from CancellationTokenSource (ModuleCodeGen.Cancellation.cs).
        if (target.MethodKind == MethodKind.Constructor && inv.Instance is not null && ModuleCodeGen.IsRuntimeCancellationSource(target.ContainingType))
            return EmitCancellationSourceBaseConstructor(target, inv);
        if (target.MethodKind == MethodKind.Constructor && inv.Instance is not null && ModuleCodeGen.IsRuntimeTaskSource(target.ContainingType))
            return EmitTaskSourceBaseConstructor(target, inv);
        // `: base()` of a class deriving from WaitHandle (ModuleCodeGen.WaitHandles.cs).
        if (target.MethodKind == MethodKind.Constructor && inv.Instance is not null && ModuleCodeGen.IsRuntimeWaitHandleBase(target.ContainingType))
            return EmitWaitHandleBaseConstructor(inv);
        if (_m.IsUserMethod(target))
        {
            var arguments = inv.Arguments;
            if (OrdinalComparisonVariant(target, inv) is { } ordinal) (target, arguments) = ordinal;
            var self = ModuleCodeGen.HasThis(target) || ModuleCodeGen.HasExtensionReceiver(target) || (CoreLib.IsInstanceShadow(target) && inv.Instance is not null)
                ? Receiver(inv.Instance!, target) : default;
            var isBaseCall = inv.Instance?.Syntax is BaseExpressionSyntax;
            var callResult = EmitUserCall(target, self, ReceiverIsNonNull(inv.Instance, target), arguments, inv.IsVirtual && !isBaseCall, receiver: inv.Instance);
            _lastDirectUserCallTarget = target;
            return callResult;
        }
        if (TrySpanMethod(inv, out var spanResult)) return spanResult;
        if (Intrinsics.TryGet(target, out var handler)) return handler(this, inv);
        if (TryEmitLibraryExceptionCall(inv, out var result)) return result;
        if (BclValueTypes.TryGetRaw(target, out var raw)) return raw(this, inv);
        if (BclValueTypes.TryGet(target, out var bcl)) return CallBcl(bcl, target, inv.Instance, inv.Arguments, inv);
        // Last: a built-in type's member from its own CoreLib IL (every lowering above keeps priority).
        if (HostedBuiltinMember(target, inv.ConstrainedToType) is { } hosted)
            return target.IsStatic || inv.Instance is null ? EmitUserCall(hosted, default, true, inv.Arguments, isVirtual: false) : EmitHostedInstanceCall(hosted, target, inv.Instance, inv.Arguments);
        // A generic-math member a built-in type takes from the interface's default body (`T.CreateSaturating(x)` with T = char or decimal and
        // x a Half or BFloat16: neither primitive overrides INumberBase's Create*, which call its TryConvertFrom* and then x's TryConvertTo*).
        if (inv.ConstrainedToType is not null && HostedDefaultInterfaceMember(target) is { } hostedDefault)
            return EmitUserCall(hostedDefault, default, true, inv.Arguments, isVirtual: false);
        throw CompileError.MissingIntrinsic(target, inv);
    }

    /// <summary>
    /// Generic-math statics on a library numeric T (`T.Abs(x)`, `T.Max(a, b)`, `T.IsZero(x)`...): after
    /// substitution, call the concrete type's own static (double.Abs), or its System.Math equivalent.
    /// </summary>
    private LLVMValueRef? TryGenericMathStatic(IInvocationOperation inv, IMethodSymbol target)
    {
        if (!target.IsStatic || target.ContainingType.TypeKind != TypeKind.Interface || inv.ConstrainedToType is null) return null;
        var concrete = S(inv.ConstrainedToType);
        if (concrete is ITypeParameterSymbol || _m.IsUserType(concrete)) return null;
        var parameters = target.Parameters.Select(p => S(p.Type)).ToArray();
        bool Matches(IMethodSymbol m) => m.IsStatic && m.Parameters.Length == parameters.Length
            && m.Parameters.Select(p => p.Type).SequenceEqual(parameters, SymbolEqualityComparer.Default);

        // decimal predicates: compare with 0m (all-zero bits); the sign bit of `flags` means negative (-0m too).
        if (concrete.SpecialType == SpecialType.System_Decimal && parameters.Length == 1)
        {
            if (target.Name is "IsFinite" or "IsRealNumber")
            {
                EmitValue(inv.Arguments[0].Value);
                return L.True;
            }
            if (target.Name is "IsNaN" or "IsInfinity" or "IsPositiveInfinity" or "IsNegativeInfinity"
                or "IsSubnormal" or "IsImaginaryNumber" or "IsComplexNumber")
            {
                EmitValue(inv.Arguments[0].Value);
                return L.False;
            }
            if (target.Name is "IsZero" or "IsNormal" or "IsNegative" or "IsPositive")
            {
                var x = Coerce(EmitValue(inv.Arguments[0].Value), TypeOf(inv.Arguments[0].Value), concrete);
                if (target.Name == "IsZero")
                    return _b.ICmp(LLVMIntPredicate.EQ, CallRuntime("csrt_decimal_compare", L.I32, [L.Ptr, L.Ptr], Spill(x), Spill(LlvmContext.Null(x.Type))), L.ConstInt(L.I32, 0));
                if (target.Name == "IsNormal")
                    return _b.ICmp(LLVMIntPredicate.NE, CallRuntime("csrt_decimal_compare", L.I32, [L.Ptr, L.Ptr], Spill(x), Spill(LlvmContext.Null(x.Type))), L.ConstInt(L.I32, 0));
                var negative = _b.ICmp(LLVMIntPredicate.SLT, _b.ExtractValue(x, 0), L.ConstInt(L.I32, 0));
                return target.Name == "IsNegative" ? negative : _b.Not(negative);
            }
        }
        // Simple predicates, inline (no BCL method needed).
        if (parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(parameters[0], concrete)
            && target.Name is "IsZero" or "IsNegative" or "IsPositive" && concrete.SpecialType != SpecialType.None && concrete.SpecialType != SpecialType.System_Decimal)
        {
            var x = Coerce(EmitValue(inv.Arguments[0].Value), TypeOf(inv.Arguments[0].Value), concrete);
            var zero = x.Type.IsFloatingPoint ? LlvmContext.ConstReal(x.Type, 0) : L.ConstInt(x.Type, 0);
            var signed = TypeMapper.IsSigned(concrete);
            return (target.Name, x.Type.IsFloatingPoint) switch
            {
                ("IsZero", true) => _b.FCmp(LLVMRealPredicate.OEQ, x, zero),
                ("IsZero", false) => _b.ICmp(LLVMIntPredicate.EQ, x, zero),
                ("IsNegative", true) => _b.ICmp(LLVMIntPredicate.SLT, _b.Cast(LLVMOpcode.BitCast, x, x.Type.Kind == LLVMTypeKind.Double ? L.I64 : L.I32),
                    L.ConstInt(x.Type.Kind == LLVMTypeKind.Double ? L.I64 : L.I32, 0)),
                ("IsNegative", false) => signed ? _b.ICmp(LLVMIntPredicate.SLT, x, zero) : L.False,
                ("IsPositive", true) => _b.ICmp(LLVMIntPredicate.SGE, _b.Cast(LLVMOpcode.BitCast, x, x.Type.Kind == LLVMTypeKind.Double ? L.I64 : L.I32),
                    L.ConstInt(x.Type.Kind == LLVMTypeKind.Double ? L.I64 : L.I32, 0)),
                _ => signed ? _b.ICmp(LLVMIntPredicate.SGE, x, zero) : L.True,
            };
        }

        // INumberBase<T>.Zero / One (and IAdditiveIdentity / IMultiplicativeIdentity) on a primitive number: constants.
        if (target.Name is "get_Zero" or "get_One" or "get_AdditiveIdentity" or "get_MultiplicativeIdentity" && parameters.Length == 0
            && concrete.SpecialType is >= SpecialType.System_Char and <= SpecialType.System_Double)
        {
            var type = T.Value(concrete);
            long one = target.Name is "get_One" or "get_MultiplicativeIdentity" ? 1 : 0;
            return type.IsFloatingPoint ? LlvmContext.ConstReal(type, one) : L.ConstInt(type, one);
        }

        // IMinMaxValue<T>.MinValue / MaxValue on a primitive number: the type's own constant field (int.MinValue ...).
        if (target.Name is "get_MinValue" or "get_MaxValue" && parameters.Length == 0 && target.ContainingType.Name == "IMinMaxValue"
            && concrete.GetMembers(target.Name[4..]).OfType<IFieldSymbol>().FirstOrDefault(f => f is { IsStatic: true, IsConst: true, HasConstantValue: true }) is { } minMax)
            return Constant(minMax.ConstantValue, concrete, inv);

        // IBinaryInteger<T>.ReadBigEndian/ReadLittleEndian(source, isUnsigned) on a primitive integer (explicit
        // interface implementations there): the corelib reads the bytes and checks that the value fits.
        if (target.Name is "ReadBigEndian" or "ReadLittleEndian" && parameters.Length == 2 && parameters[1].SpecialType == SpecialType.System_Boolean
            && concrete.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_UInt64 && TypeMapper.IsSpan(parameters[0] as INamedTypeSymbol))
        {
            var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, target)).ToArray();
            var size = (long)T.Target.SizeOf(T.Value(concrete));
            var bits = CallCoreLib("BinaryIntegerSupport", target.Name, args[0], args[1], L.ConstInt(L.I32, size), TypeMapper.IsSigned(concrete) ? L.True : L.False);
            var type = T.Value(concrete);
            return size == 8 ? bits : _b.Cast(LLVMOpcode.Trunc, bits, type);
        }

        IEnumerable<IMethodSymbol> candidates = concrete.GetMembers(target.Name).OfType<IMethodSymbol>().Where(Matches);
        var math = _m.Compilation.GetTypeByMetadataName("System.Math");
        if (math is not null) candidates = candidates.Concat(math.GetMembers(target.Name).OfType<IMethodSymbol>().Where(Matches));
        foreach (var method in candidates)
        {
            if (Intrinsics.TryGet(method, out var handler)) return handler(this, inv);
            if (BclValueTypes.TryGet(method, out var bcl)) return CallBcl(bcl, method, null, inv.Arguments, inv);
            // float.Sin, double.Hypot ...: the corelib's C# (FloatingPointMath.cs), as for a direct call.
            if (_m.CoreLib.Map(method) is { } shadow && !SymbolEqualityComparer.Default.Equals(shadow, method) && _m.IsUserMethod(shadow))
                return EmitUserCall(shadow, default, true, inv.Arguments, isVirtual: false);
        }
        return null;
    }

    /// <summary>
    /// `double.CreateChecked(x)` / CreateSaturating / CreateTruncating (generic math conversions) between
    /// primitives — directly or via T.CreateChecked in generic code: a numeric conversion.
    /// </summary>
    private LLVMValueRef? TryNumericCreate(IInvocationOperation inv, IMethodSymbol target)
    {
        if (!target.IsStatic || target.Name is not ("CreateChecked" or "CreateSaturating" or "CreateTruncating") || target.Parameters.Length != 1) return null;
        var to = target.ContainingType.TypeKind == TypeKind.Interface && inv.ConstrainedToType is { } ct ? S(ct) : S(target.ContainingType);
        var argument = inv.Arguments[0].Value;
        var from = TypeOf(argument);
        if (from is null || to.SpecialType == SpecialType.None || from.SpecialType == SpecialType.None) return null;
        if (to.SpecialType == SpecialType.System_Decimal || from.SpecialType == SpecialType.System_Decimal)
        {
            // decimal.CreateChecked(decimal) (Npgsql's DecimalNumericConverter<decimal>): the value itself. Integer → decimal
            // is exact whichever Create it is; decimal → integer is the explicit (checked) conversion only for
            // CreateChecked (CreateSaturating/CreateTruncating clamp instead), and floating point → decimal throws
            // on overflow for CreateChecked alone.
            if (SymbolEqualityComparer.Default.Equals(from, to)) return EmitValue(argument);
            bool exact = to.SpecialType == SpecialType.System_Decimal && T.Value(from).IsInteger && from.SpecialType != SpecialType.System_Char;
            if (!exact && target.Name != "CreateChecked") return null;
            if (from.SpecialType == SpecialType.System_Char || to.SpecialType == SpecialType.System_Char
                || from.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr || to.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr) return null;
            return DecimalConvert(EmitValue(argument), from, to, inv);
        }
        var value = EmitValue(argument);
        if (target.Name == "CreateSaturating" && value.Type.IsInteger && T.Value(to).IsInteger && !to.IsReferenceType)
            return SaturateInteger(value, from, to);
        // Float sources already saturate in ConvertNumeric (.NET 9+ conversion semantics).
        return ConvertNumeric(value, from, to, inv, isChecked: target.Name == "CreateChecked");
    }

    /// <summary>Integer → integer CreateSaturating: clamp to the target's range (in 128 bits, so every pair fits).</summary>
    private LLVMValueRef SaturateInteger(LLVMValueRef value, ITypeSymbol from, ITypeSymbol to)
    {
        var dst = T.Value(to);
        var i128 = L.IntType(128);
        var wide = _b.Cast(TypeMapper.IsSigned(from) ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, i128);
        var bits = (int)dst.IntWidth;
        var signed = TypeMapper.IsSigned(to);
        var min = signed ? L.ConstInt(i128, bits == 64 ? long.MinValue : -(1L << (bits - 1))) : L.ConstInt(i128, 0);
        var max = signed ? L.ConstInt(i128, bits == 64 ? long.MaxValue : (1L << (bits - 1)) - 1)
            : L.ConstUInt(i128, bits == 64 ? ulong.MaxValue : (1UL << bits) - 1);
        var low = _b.Select(_b.ICmp(LLVMIntPredicate.SLT, wide, min), min, wide);
        var clamped = _b.Select(_b.ICmp(LLVMIntPredicate.SGT, low, max), max, low);
        return _b.Cast(LLVMOpcode.Trunc, clamped, dst);
    }

    /// <summary>ValueTuple instance methods: element-wise comparison/equality/hashing like .NET's ValueTuple.</summary>
    private LLVMValueRef? TryTupleMethod(IInvocationOperation inv, IMethodSymbol target)
    {
        var tupleType = (INamedTypeSymbol)TypeOf(inv.Instance!)!;
        LLVMValueRef Other() => Coerce(EmitValue(inv.Arguments[0].Value), TypeOf(inv.Arguments[0].Value), tupleType);
        return (target.Name, target.Parameters.Length) switch
        {
            ("CompareTo", 1) when target.Parameters[0].Type.IsTupleType => CompareOf(tupleType, EmitValue(inv.Instance!), Other(), inv),
            ("Equals", 1) when target.Parameters[0].Type.IsTupleType => EqualsOf(tupleType, EmitValue(inv.Instance!), Other(), inv),
            ("GetHashCode", 0) => HashOf(tupleType, EmitValue(inv.Instance!), inv),
            _ => null,
        };
    }

    /// <summary>
    /// A corelib shadow of a BCL struct implements the interface members generic code constrains on as
    /// plain public statics of the BCL type, without naming the interfaces (it can't declare the operators INumberBase asks of
    /// the type it shadows): the static member of the same name and signature. A member the shadow lacks stays unimplemented.
    /// </summary>
    private IMethodSymbol? ShadowStaticMember(ITypeSymbol concrete, IMethodSymbol target)
    {
        if (concrete is not INamedTypeSymbol type || !CoreLib.IsCoreLib(type)) return null;
        if (target.AssociatedSymbol is IPropertySymbol property)
        {
            var found = type.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic && p.Parameters.Length == property.Parameters.Length);
            return target.MethodKind == MethodKind.PropertyGet ? found?.GetMethod : found?.SetMethod;
        }
        foreach (var candidate in type.GetMembers(target.Name).OfType<IMethodSymbol>())
        {
            if (!candidate.IsStatic || candidate.Parameters.Length != target.Parameters.Length || candidate.TypeParameters.Length != target.TypeParameters.Length) continue;
            var same = true;
            for (var i = 0; i < candidate.Parameters.Length && same; i++)
                same = candidate.Parameters[i].RefKind == target.Parameters[i].RefKind
                    && SymbolEqualityComparer.Default.Equals(S(candidate.Parameters[i].Type), S(target.Parameters[i].Type));
            if (same) return candidate;
        }
        return null;
    }

    /// <summary>
    /// A member of an interface constructed over a CoreLib type that the program sees as its replacement (the slice's Decimal128 served from
    /// the framework's IL for System.Numerics.Decimal128): the same member of the interface over the replacement, which is what the
    /// replacement implements (`INumberBase&lt;System.Numerics.Decimal128&gt;.CreateTruncating` -> `INumberBase&lt;slice Decimal128&gt;.CreateTruncating`).
    /// Without it, Roslyn finds no implementation, and a default interface member from the reference pack (no body) or a same-named
    /// overload (CompareTo(object) for IComparable&lt;T&gt;.CompareTo(T)) would be called.
    /// </summary>
    internal IMethodSymbol InterfaceMemberOverShadow(ITypeSymbol concrete, IMethodSymbol target)
    {
        if (concrete is not INamedTypeSymbol named || _m.CoreLib.RealNameOf(named) is null || target.ContainingType.TypeArguments.IsEmpty) return target;
        var arguments = target.ContainingType.TypeArguments.Select(a => _m.CoreLib.Map(a)).ToArray();
        if (target.ContainingType.ContainingType is not null || arguments.Select((a, i) => ReferenceEquals(a, target.ContainingType.TypeArguments[i])).All(same => same)) return target;
        var mapped = target.ContainingType.OriginalDefinition.Construct(arguments);
        var definition = (target.IsGenericMethod ? target.ConstructedFrom : target).OriginalDefinition;
        foreach (var member in mapped.GetMembers(target.Name).OfType<IMethodSymbol>())
            if (SymbolEqualityComparer.Default.Equals(member.OriginalDefinition, definition))
                return target.IsGenericMethod ? member.Construct([.. target.TypeArguments]) : member;
        return target;
    }

    /// <summary>Static abstract/virtual interface member + constrained type → the concrete implementation.</summary>
    internal IMethodSymbol? ResolveStaticInterfaceMember(IMethodSymbol target, ITypeSymbol? constrainedTo) =>
        ResolveStaticInterfaceMemberCore(target, constrainedTo);

    /// <summary>
    /// Calls a method compiled by csharpc. Arguments are evaluated in source (evaluation) order and
    /// then placed by parameter ordinal, which handles named/out-of-order arguments.
    /// </summary>
    /// <summary>Pre-evaluated argument values (compound assignment through an indexer).</summary>
    private Dictionary<IArgumentOperation, LLVMValueRef>? _argumentCache;

    internal LLVMValueRef EmitUserCall(IMethodSymbol target, LLVMValueRef self, bool selfIsNonNull,
        ImmutableArray<IArgumentOperation> arguments, bool isVirtual, LLVMValueRef[]? extraArgs = null, IOperation? receiver = null)
    {
        if (IsDefaultComparerGetter(target) && _m.IsCanonDependent(target.ContainingType)
            && SharedHandleOf(SharedHandle.DefaultComparer, target.ContainingType) is { } comparerGetter)
            return _b.Call(L.FunctionType(L.Ptr), comparerGetter, []);
        var hasThis = ModuleCodeGen.HasThis(target);
        // A corelib [ShadowInstance] static implementing a library instance method: the receiver is its
        // first parameter, and the call site's arguments (ordinals of the library method) shift by one.
        var instanceShadow = self.Handle != 0 && CoreLib.IsInstanceShadow(target);
        var offset = hasThis || ModuleCodeGen.HasExtensionReceiver(target) || instanceShadow ? 1 : 0;
        var args = new LLVMValueRef[(instanceShadow ? 0 : offset) + target.Parameters.Length];
        if (offset == 1)
        {
            // Extension receivers may legitimately be null; instance methods (incl. shadows) throw NRE.
            if ((hasThis || (instanceShadow && !target.Parameters[0].Type.IsValueType)) && !selfIsNonNull) NullCheck(self);
            args[0] = self;
        }
        foreach (var argument in arguments)
            args[offset + argument.Parameter!.Ordinal] = _argumentCache is not null && _argumentCache.TryGetValue(argument, out var cached)
                ? (instanceShadow && argument.Parameter.RefKind == RefKind.None
                    ? Coerce(cached, S(argument.Parameter.Type), S(target.Parameters[argument.Parameter.Ordinal + 1].Type))
                    : cached)
                : instanceShadow
                ? EmitShadowArgument(argument, target.Parameters[argument.Parameter.Ordinal + 1])
                : EmitArgument(argument, target);
        if (extraArgs is not null)
            for (var i = 0; i < extraArgs.Length; i++) args[args.Length - extraArgs.Length + i] = extraArgs[i];

        var dispatch = isVirtual && hasThis && (target.IsVirtual || target.IsAbstract || target.IsOverride)
            && !target.IsSealed && !target.ContainingType.IsSealed;
        var exactGate = isVirtual && hasThis && receiver is not null ? ExactClassOf(receiver, []) : null;
        var exactImpl = dispatch && !target.IsGenericMethod ? ExactReceiverImplementation(target, receiver) : null;
        return EmitDevirtualizedOrVirtualCall(
            target, target.ContainingType, self, args, receiver?.Type,
            exactGate, exactImpl,
            isVirtual, hasThis, allowGatedNonDispatch: !instanceShadow && receiver is not null);
    }

    private LLVMValueRef EmitDevirtualizedOrVirtualCall(
        IMethodSymbol target, INamedTypeSymbol owner, LLVMValueRef self, LLVMValueRef[] args,
        ITypeSymbol? receiverType, INamedTypeSymbol? exactGate, IMethodSymbol? exactImpl,
        bool isVirtual, bool hasThis, bool allowGatedNonDispatch)
    {
        var dispatch = isVirtual && hasThis && (target.IsVirtual || target.IsAbstract || target.IsOverride)
            && !target.IsSealed && !owner.IsSealed;
        if (dispatch && target.IsGenericMethod) return GenericVirtualCall(target, self, args);
        // The receiver's exact class is known from its allocation (FunctionCodeGen.ExactTypes.cs, #370).
        if (dispatch && exactImpl is not null)
        {
            var dispatchGate = exactGate ?? (receiverType is { } rt && S(rt) is INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true } sr ? sr : null);
            return dispatchGate is not null ? DirectCallGated(exactImpl, args, dispatchGate, exactOnly: true) : DirectCall(exactImpl, args);
        }
        if (dispatch && _m.Devirtualize(target) is { } only)
        {
            var gate = receiverType is { } rt && S(rt) is INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } rc
                && ModuleCodeGen.DerivesFromOrEquals(rc, owner) ? rc : owner;
            return gate is { TypeKind: TypeKind.Class } ? DirectCallGated(only, args, gate, exactOnly: gate.IsSealed) : DirectCall(only, args);
        }
        if (dispatch) return VirtualCall(target, self, args);
        if (isVirtual && hasThis && allowGatedNonDispatch && owner is { TypeKind: TypeKind.Class })
        {
            var gate = exactGate ?? (receiverType is { } rt && S(rt) is INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } rc
                && ModuleCodeGen.DerivesFromOrEquals(rc, owner) ? rc : owner);
            return DirectCallGated(target, args, gate, exactOnly: exactGate is not null || gate.IsSealed);
        }
        return DirectCall(target, args);
    }

    /// <summary>
    /// Generic virtual methods have no vtable slot (one per instantiation would be needed). The program
    /// is closed, so a call goes through a dispatcher per instantiation (ModuleCodeGen.GenericInterfaces.cs)
    /// that compares the receiver's method table with every class deriving from the method's class that
    /// the program constructs, each case calling its most-derived override instantiated with the same type
    /// arguments. Only constructed classes: an inline switch over every derived class compiled the
    /// overrides of visitors nothing creates (System.Linq.Expressions' ~30 ExpressionVisitors each got a
    /// VisitLambda&lt;T&gt; per delegate type, the LambdaCompiler's VariableBinder among them).
    /// </summary>
    private LLVMValueRef GenericVirtualCall(IMethodSymbol target, LLVMValueRef self, LLVMValueRef[] args)
    {
        _m.NoteVirtualCall(target);
        if (_m.IsCanonDependentMethod(target))
        {
            var dispatcherFn = LoadSharedHandle(SharedHandle.GenericVirtualDispatcher, target);
            var sharedCall = _b.Call(_m.FunctionTypeOf(target, includeInstantiating: false), dispatcherFn, args);
            return target.ReturnsVoid ? default : sharedCall;
        }
        var dispatcher = _m.GenericInterfaceDispatcherFor(target);
        var call = _b.Call(dispatcher.Type, dispatcher.Fn, args);
        return target.ReturnsVoid ? default : call;
    }

    internal LLVMValueRef DirectCall(IMethodSymbol target, LLVMValueRef[] args)
    {
        var f = _m.GetFunction(target);
        return _b.Call(f.Type, f.Fn, WithInstantiatingArgument(target, args));
    }

    internal LLVMValueRef DirectCallGated(IMethodSymbol target, LLVMValueRef[] args, INamedTypeSymbol gateType, bool exactOnly)
    {
        var f = _m.GetFunctionGated(target, gateType, exactOnly);
        return _b.Call(f.Type, f.Fn, WithInstantiatingArgument(target, args));
    }

    /// <summary>Static call to a user-defined operator/conversion with operand expressions as arguments.</summary>
    private LLVMValueRef EmitDirectCall(IMethodSymbol target, IOperation[] operands)
    {
        var args = operands.Select((o, i) => Coerce(EmitValue(o), TypeOf(o), target.Parameters[i].Type)).ToArray();
        return DirectCall(target, args);
    }

    private LLVMValueRef EmitArgument(IArgumentOperation argument) => EmitArgument(argument, null);

    private LLVMValueRef EmitShadowArgument(IArgumentOperation argument, IParameterSymbol shadowParameter)
    {
        var parameter = argument.Parameter!;
        if (parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter) return AddressOrSpill(argument.Value);
        if (parameter.RefKind != RefKind.None) return AddressOf(argument.Value);
        return Coerce(EmitValue(argument.Value), TypeOf(argument.Value), S(shadowParameter.Type));
    }

    /// <summary>Evaluates an argument and converts it to the (substituted) parameter type of <paramref name="target"/>.</summary>
    private LLVMValueRef EmitArgument(IArgumentOperation argument, IMethodSymbol? target)
    {
        var parameter = argument.Parameter!;
        if (parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter) return AddressOrSpill(argument.Value);
        if (parameter.RefKind != RefKind.None) return AddressOf(argument.Value);
        // S() on the target's parameter too: a local function of a generic local function takes the outer method's T (#425), which
        // S(method) does not substitute (it is neither the local function's own type parameter nor its containing type's).
        var parameterType = target is not null && parameter.Ordinal < target.Parameters.Length
            ? S(target.Parameters[parameter.Ordinal].Type)
            : S(parameter.Type);
        return Coerce(EmitValue(argument.Value), TypeOf(argument.Value), parameterType);
    }

    /// <summary>
    /// mt = obj->mt; fn = mt->vtable[slot]; call fn(obj, ...). The vtable sits right after the
    /// 24-byte method-table header (docs/03-lowering.md#virtual-dispatch).
    /// </summary>
    internal LLVMValueRef VirtualCall(IMethodSymbol target, LLVMValueRef self, LLVMValueRef[] args)
    {
        var root = _m.RootOf(target);
        int slot;
        LLVMTypeRef fnType;
        if (_m.IsUserType(target.ContainingType) || _m.IsLibraryException(target.ContainingType))
        {
            var layout = _m.GetLayout(target.ContainingType);
            slot = layout.SlotOf.TryGetValue(root, out var s) ? s : throw CompileError.Unsupported($"virtual call to '{target}'", target);
            _m.NoteVirtualDispatch(root, layout);
            fnType = _m.FunctionTypeOf(target);
            if (_m.CanUseVirtualStub(layout, _method))
            {
                _m.NoteVirtualCall(target);
                var stub = _m.VirtualCallStubFor(layout, slot, fnType);
                return _b.Call(stub.Type, stub.Fn, args);
            }
        }
        else
        {
            slot = root.Name switch
            {
                "ToString" => ClassLayout.ToStringSlot,
                "Equals" => ClassLayout.EqualsSlot,
                "GetHashCode" => ClassLayout.GetHashCodeSlot,
                _ => throw CompileError.Unsupported($"virtual call to library method '{target}'", target),
            };
            fnType = slot switch
            {
                ClassLayout.EqualsSlot => L.FunctionType(L.I1, L.Ptr, L.Ptr),
                ClassLayout.GetHashCodeSlot => L.FunctionType(L.I32, L.Ptr),
                _ => L.FunctionType(L.Ptr, L.Ptr),
            };
        }
        _m.NoteVirtualCall(target);
        var mt = _b.Load(L.Ptr, self, "mt");
        var offset = T.Target.SizeOf(T.MethodTableHeader) + (ulong)slot * T.PointerSize;
        var slotAddress = _b.InBoundsGep(L.I8, mt, [L.ConstUInt(L.I64, offset)], "slot");
        var fn = _b.Load(L.Ptr, slotAddress, "vfn");
        return _b.Call(fnType, fn, args);
    }

    // ======================================================================================
    // Objects
    // ======================================================================================

    private LLVMValueRef EmitObjectCreation(IObjectCreationOperation creation)
    {
        if (creation.Type is INamedTypeSymbol { IsGenericType: true } createdGeneric && IsProgramMethod(_method)) _m.NoteProgramInstantiation(_subst.Apply(createdGeneric));
        if (creation.Initializer is not null) throw CompileError.Unsupported("object initializer", creation);
        if (creation.Constructor is { } created) NoteDynamicallyAccessedArguments(S(created), creation.Arguments);
        var type = (INamedTypeSymbol)TypeOf(creation)!;
        if (TrySpanConstruction(creation, out var span) || TryStatelessLibraryCreation(creation, out span) || TryThreadingCreation(creation, out span)) return span;
        if (IsStringBuilderHandler(type))  // new AppendInterpolatedStringHandler(literalLength, formattedCount, sb[, provider])
        {
            // The handler is its builder, whose holes format with the current culture; with a provider it is a corelib
            // object carrying the provider (StringBuilderProviderHandler), and this function's handler calls go there.
            var builder = EmitValue(creation.Arguments.First(a => a.Parameter!.Ordinal == 2).Value);
            if (creation.Arguments.FirstOrDefault(a => a.Parameter!.Ordinal == 3) is { Value.ConstantValue: not { HasValue: true, Value: null } } provider)
            {
                RecordStringBuilderHandlerKind(creation, hasProvider: true);
                return CallCoreLib("StringBuilderProviderHandler", "Create", builder, EmitValue(provider.Value));
            }
            RecordStringBuilderHandlerKind(creation, hasProvider: false);
            return builder;
        }
        if (type.IsValueType) return EmitValueTypeCreation(creation, type);
        if (type.SpecialType == SpecialType.System_Object)
            return Allocate(_m.ExternalGlobal("csrt_Object_MT"), L.ConstInt(L.I64, (long)T.PointerSize));
        if (_m.IsLibraryException(type)) return EmitLibraryExceptionCreation(creation);
        if (!_m.IsUserType(type) && creation.Constructor is { } libraryCtor && Intrinsics.TryGetConstructor(libraryCtor, out var ctorHandler))
            return ctorHandler(this, creation);
        if (!_m.IsUserType(type) && creation.Constructor is { } bclCtor && BclValueTypes.TryGet(bclCtor, out var bclHandler))
            return CallBcl(bclHandler, bclCtor, null, creation.Arguments, creation);
        if (!_m.IsUserType(type) || type.TypeKind != TypeKind.Class)
            throw CompileError.Unsupported($"creating instances of '{type}'" + CompileError.NotCompiledHint(type), creation);
        if (type.IsAbstract) throw CompileError.Unsupported("instantiating an abstract class", creation);

        var constructor = S(creation.Constructor!);
        // A shadowed library class whose shadow lacks this constructor overload: report it, never call
        // the library's (bodiless) constructor.
        if (!_m.IsUserMethod(constructor)) throw CompileError.MissingIntrinsic(creation.Constructor!, creation);
        var layout = _m.GetLayout(type);
        // (shared generic code: the exact class's table from the dictionary; its finalizer, if any, kept the method exact)
        var obj = SharedHandleOf(SharedHandle.Alloc, type) is { } sharedMt
            ? CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], sharedMt, L.ConstInt(L.I64, (long)layout.InstanceSize))
            : Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        EmitUserCall(constructor, obj, selfIsNonNull: true, creation.Arguments, isVirtual: false);
        return obj;
    }

    /// <summary>`new T()` — after substitution T is a concrete class with a parameterless constructor.</summary>
    private LLVMValueRef EmitNewT(ITypeParameterObjectCreationOperation creation)
    {
        var type = TypeOf(creation)!;
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class } named || !_m.IsUserType(named))
            throw CompileError.Unsupported($"new T() with T = '{type}'", creation);
        var layout = _m.GetLayout(named);
        var obj = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        var ctor = named.InstanceConstructors.First(c => c.Parameters.IsEmpty);
        DirectCall(ctor, [obj]);
        return obj;
    }

    /// <summary>
    /// Activator.CreateInstance&lt;T&gt;() (also ConditionalWeakTable.GetOrCreateValue): T is known after
    /// monomorphization. object is a new object, a class with a public parameterless constructor is constructed, a struct without
    /// one is its zero value; .NET's MissingMethodException cases (abstract classes, no public
    /// parameterless constructor) are compile-time errors rather than guessed run-time behaviour.
    /// </summary>
    internal LLVMValueRef ActivatorCreateInstance(ITypeSymbol type, IOperation at)
    {
        // `new object()`: LazyInitializer.EnsureInitialized(ref object) and its lock-object overloads.
        if (type.SpecialType == SpecialType.System_Object)
            return Allocate(_m.ExternalGlobal("csrt_Object_MT"), L.ConstInt(L.I64, (long)T.PointerSize));
        // LazyInitializer.EnsureInitialized(ref Lock) (System.Net.Security and System.Security.Cryptography on Windows keep their locks so).
        if (type is INamedTypeSymbol { Name: "Lock", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
            return CallRuntime("csrt_lock_new", L.Ptr, []);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } named && _m.IsUserType(named)
            && named.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty && c.DeclaredAccessibility == Accessibility.Public) is { } ctor)
        {
            var layout = _m.GetLayout(named);
            var obj = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
            DirectCall(ctor, [obj]);
            return obj;
        }
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct } structType && _m.IsUserType(structType)
            && structType.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty && c.DeclaredAccessibility == Accessibility.Public && !c.IsImplicitlyDeclared) is { } structCtor
            && _m.IsUserMethod(structCtor))
        {
            var llvmType = T.Value(structType);
            var temp = NewTemp(llvmType, "activator." + structType.Name);
            _b.Store(LlvmContext.Null(llvmType), temp);
            DirectCall(structCtor, [temp]);
            return _b.Load(llvmType, temp);
        }
        if (type.IsValueType && type.TypeKind != TypeKind.TypeParameter
            && (type is not INamedTypeSymbol s || s.InstanceConstructors.All(c => !c.Parameters.IsEmpty || c.IsImplicitlyDeclared)))
            return LlvmContext.Null(T.Value(type));
        if (type.TypeKind != TypeKind.TypeParameter && !_m.IsCanonDependent(type) && !TypeSubstitution.IsOpen(type))
        {
            var reason = type is INamedTypeSymbol { IsAbstract: true }
                ? "Cannot create an abstract class."
                : "No parameterless constructor defined.";
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.MissingMethodException")!,
                $"Cannot dynamically create an instance of type '{ModuleCodeGen.ClrName(type)}'. Reason: {reason}");
            _b.PositionAtEnd(NewBlock("activator.missing.unreachable"));
            return LlvmContext.Null(T.Value(type));
        }
        throw CompileError.Unsupported($"Activator.CreateInstance<T>() with T = '{type}'", at);
    }

    internal LLVMValueRef CurrentMethodBase(IOperation at)
    {
        if (_method is null) throw CompileError.Unsupported("MethodBase.GetCurrentMethod() outside a method", at);
        return EmitMethodRecordBase(_method.OriginalDefinition);
    }

    internal LLVMValueRef EmitMethodRecordBase(IMethodSymbol target)
    {
        var record = _b.Cast(LLVMOpcode.PtrToInt, _m.MethodRecordGlobal(target), T.NativeInt);
        var isConstructor = target.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor;
        return CallCoreLib("MemberRecords", "MethodBase", record, isConstructor ? L.True : L.False);
    }

    /// <summary>The runtime creates instances of this class (RuntimeHelpers.GetUninitializedObject(typeof(C))).</summary>
    internal void NoteConstructedType(ITypeSymbol type)
    {
        var substituted = S(type);
        if (_m.IsCanonDependent(substituted))
        {
            if (!_m.TryNoteSharedConstructedType(substituted)) _m.CheckNotCanonical(substituted, "a constructed type");
            return;
        }
        if (substituted is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } named && _m.IsUserType(named)
            && !TypeSubstitution.IsOpen(named))
            _m.NoteConstructed(_m.GetLayout(named).MethodTable);
        else
            _m.NoteStructBoxed(substituted);
    }

    private LLVMValueRef Allocate(LLVMValueRef methodTable, LLVMValueRef size)
    {
        _m.NoteConstructed(methodTable); // its vtable slots can be dispatched now (ModuleCodeGen.VTables.cs)
        // A class with a finalizer registers each instance with the collector (ModuleCodeGen.Finalizers.cs).
        if (_m.FinalizerThunk(methodTable) is { } finalizer)
            return CallRuntime("csrt_alloc_finalizable", L.Ptr, [L.Ptr, L.I64, L.Ptr], methodTable, size, finalizer);
        return CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], methodTable, size);
    }

    internal void EmitRunClassConstructorHandle(LLVMValueRef handle)
    {
        var typeObj = CallCoreLib("TypeHandles", "TypeOf", handle);
        CallRuntime("csrt_run_class_constructor", L.Void, [L.Ptr, L.Ptr], typeObj, _m.ClassInitTable());
    }

    /// <summary>
    /// Module constructors (&lt;Module&gt;..cctor) run eagerly before Main (ModuleCodeGen.ModuleInitializers.cs),
    /// matching NativeAOT; only an uninitialized handle needs to throw, matching .NET 11.
    /// </summary>
    internal void EmitRunModuleConstructor(LLVMValueRef handle)
    {
        var ptr = handle.Type.Kind == LLVMTypeKind.Struct ? _b.ExtractValue(handle, 0) : handle;
        var empty = NewBlock("modcctor.empty");
        var ok = NewBlock("modcctor.ok");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, ptr, LlvmContext.Null(L.Ptr)), empty, ok);
        _b.PositionAtEnd(empty);
        ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.ArgumentException")!,
            _m.LoadStringLiteral(_b, "Handle is not initialized.", cold: true),
            _m.LoadStringLiteral(_b, "module", cold: true));
        _b.PositionAtEnd(ok);
    }

    internal LLVMValueRef ObjectToString(LLVMValueRef obj) =>
        CallRuntime("csrt_object_to_string", L.Ptr, [L.Ptr], obj);

    /// <summary>`obj is T` for classes: walk the method-table base chain in the runtime.</summary>
    /// <summary>
    /// Can a value of this static type be a T[] at run time (object, System.Array, an interface, or a canonical
    /// type marker)? Then a test or cast to a collection interface must make the arrays' interface maps include it.
    /// </summary>
    private bool MayHoldArray(ITypeSymbol? from) =>
        from is null or IArrayTypeSymbol { Rank: 1 } || from.SpecialType is SpecialType.System_Object or SpecialType.System_Array
        || from.TypeKind == TypeKind.Interface || _m.SharedGenericsInfo.IsMarker(from);

    private LLVMValueRef IsInstance(LLVMValueRef value, ITypeSymbol? from, ITypeSymbol target, IOperation at)
    {
        // `x is ICollection` / `x is IList<int>` where x may be an array: make sure the array tables exist.
        if (target is INamedTypeSymbol { TypeKind: TypeKind.Interface } itf && MayHoldArray(from))
            _m.RequestArrayInterface(itf);
        if (from is not null)
        {
            // A T? tested against its own type (an unconstrained type parameter's `is { }` with T = int?): non-null.
            if (TypeMapper.IsNullable(from) && SymbolEqualityComparer.Default.Equals(S(from), S(target))) return NullableHas(value);
            var conversion = _m.Compilation.ClassifyCommonConversion(from, target);
            if (conversion.IsIdentity && from.IsValueType) return L.True;
            // A value of a (substituted) struct type: `state is IReadOnlyList<...>` with TState = a struct is
            // decided by the type alone when the static conversion holds (boxing never fails; `is` ignores user-defined conversions).
            // For canonical value types (`(int, __Canon0)`, `S<__Canon0>`), a positive match on the canonical form still holds for
            // every exact instantiation (e.g. `S<T> is S<T>?`, `(int, T) is IComparable`), while a negative match falls through to
            // a runtime test against the exact method table.
            if (from is { IsValueType: true, TypeKind: not TypeKind.TypeParameter })
            {
                // The pattern's matched type comes corelib-mapped (SequencePosition -> its shadow) while T? may
                // still name the library struct: compare them mapped, or `pos is { } p` on a
                // SequencePosition? / Guid? / KeyValuePair<,>? would always be false.
                bool Boxes(ITypeSymbol type) =>
                    SymbolEqualityComparer.Default.Equals(type, target)
                    || SymbolEqualityComparer.Default.Equals(S(type), S(target))
                    // A T value tested against T? (a T? input's payload, the pattern typed by a type parameter = T?).
                    || (TypeMapper.IsNullable(S(target)) && SymbolEqualityComparer.Default.Equals(S(type), S(TypeMapper.NullableUnderlying(S(target)))))
                    || ((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)_m.Compilation).ClassifyConversion(type, target) is { IsImplicit: true, IsBoxing: true }
                    // A framework slice's struct (Guid) implements its interfaces over its own copy of itself (IComparable<its Guid>) while
                    // the tested interface names the real one (IComparable<System.Guid> for T = Guid): decide it on the real types.
                    || ((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)_m.Compilation).ClassifyConversion(_m.CoreLib.Unmap(type), _m.CoreLib.Unmap(target)) is { IsImplicit: true, IsBoxing: true };
                var canon = _m.IsCanonDependent(from) || _m.IsCanonDependent(target);
                if (!TypeMapper.IsNullable(from))
                {
                    if (Boxes(from)) return L.True;
                    if (!canon) return L.False;
                }
                else
                {
                    var (has, _, underlying) = NullableParts(value, from); // a null T? boxes to null
                    if (Boxes(underlying)) return has;
                    if (!canon) return L.False;
                }
                var fromBase = TypeMapper.IsNullable(from) ? TypeMapper.NullableUnderlying(from) : from;
                if (target.IsValueType && target is not ITypeParameterSymbol)
                {
                    var targetBase = TypeMapper.IsNullable(target) ? TypeMapper.NullableUnderlying(target) : target;
                    if (!SymbolEqualityComparer.Default.Equals(_m.CoreLib.Unmap(fromBase).OriginalDefinition, _m.CoreLib.Unmap(targetBase).OriginalDefinition))
                        return L.False;
                }
                value = Box(value, from, at);
            }
            if (from.IsReferenceType && conversion is { IsImplicit: true, IsReference: true } or { IsIdentity: true })
                return _b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr));
        }
        var result = IsInst(value, target, at);
        return _b.ICmp(LLVMIntPredicate.NE, result, LlvmContext.Null(L.Ptr));
    }

    /// <summary>isinst: the object if it is a <paramref name="target"/>, else null.</summary>
    internal LLVMValueRef IsInst(LLVMValueRef value, ITypeSymbol target, IOperation at)
    {
        if (TypeMapper.IsNullable(target)) target = TypeMapper.NullableUnderlying(target);
        _m.NoteTypeTestedClass(target);
        if (SharedHandleOf(SharedHandle.Cast, target) is { } shared) return CallRuntime("csrt_isinst_class", L.Ptr, [L.Ptr, L.Ptr], value, shared);
        if (IsDelegateBase(target)) return _b.Select(IsDelegateObject(value), value, LlvmContext.Null(L.Ptr));
        if (IsVariantDelegate(target, out var d))
        {
            var test = _m.VariantDelegateTestFor(d);
            return _b.Call(test.Type, test.Fn, [value]);
        }
        if (WaitHandleBase(target) is { } eventsOnly)
            return CallRuntime("csrt_isinst_wait_handle", L.Ptr, [L.Ptr, L.I1], value, eventsOnly ? L.True : L.False);
        if (IsExactSealedClass(target))
            return EmitSealedIsInst(value, MethodTableFor(target, at));
        return CallRuntime("csrt_isinst_class", L.Ptr, [L.Ptr, L.Ptr], value, TypeTestMethodTable(target) ?? MethodTableFor(target, at));
    }

    /// <summary>
    /// WaitHandle / EventWaitHandle (#97): bases of the runtime's event, mutex and semaphore objects, whose tables have no base chain
    /// (runtime/threads.c, csrt_isinst_wait_handle). True for EventWaitHandle (only the events), false for WaitHandle, null otherwise.
    /// </summary>
    private bool? WaitHandleBase(ITypeSymbol target) =>
        target is INamedTypeSymbol { Name: "WaitHandle" or "EventWaitHandle", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } named
        && !_m.IsUserType(named) ? named.Name == "EventWaitHandle" : null;

    /// <summary>
    /// The runtime method table of a primitive's, decimal's, DateTime's or TimeSpan's box for a type test: a test matches only a box,
    /// and every box is made through a real reference to the table, so the test alone must not count as one: it would compile that
    /// type's interface slots and the corelib code the runtime calls for it (DateTime's formatter and the calendars behind it,
    /// ModuleCodeGen.RuntimeExports.cs) into programs that never box the type. Null for other types.
    /// </summary>
    private LLVMValueRef? TypeTestMethodTable(ITypeSymbol target)
    {
        if (SharedHandleOf(SharedHandle.Cast, target) is { } shared) return shared;
        var name = IsBoxablePrimitive(target) ? $"csrt_Boxed_{target.MetadataName}_MT"
            : BclValueTypes.IsDecimal(target) ? "csrt_Boxed_Decimal_MT"
            : BclValueTypes.IsDateTime(target) ? "csrt_Boxed_DateTime_MT"
            : BclValueTypes.IsTimeSpan(target) ? "csrt_Boxed_TimeSpan_MT" : null;
        return name is null ? null : _m.TypeTestGlobal(name);
    }

    private LLVMValueRef CastClass(LLVMValueRef value, ITypeSymbol target, IOperation at)
    {
        _m.NoteTypeTestedClass(target);
        if (WaitHandleBase(target) is { } eventsOnly)
        {
            var matches = _b.ICmp(LLVMIntPredicate.NE, IsInst(value, target, at), LlvmContext.Null(L.Ptr));
            var passes = _b.BinOp(LLVMOpcode.Or, matches, _b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)));
            var mismatch = NewBlock("cast.fail");
            var castOk = NewBlock("cast.done");
            _b.CondBr(passes, castOk, mismatch);
            _b.PositionAtEnd(mismatch);
            CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, _m.ExternalGlobal(eventsOnly ? "csrt_EventWaitHandle_MT" : "csrt_WaitHandle_MT"));
            _b.Br(castOk);
            _b.PositionAtEnd(castOk);
            return value;
        }
        if (SharedHandleOf(SharedHandle.Cast, target) is { } shared) return CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, shared);
        if (IsDelegateBase(target))
        {
            // null or a delegate passes; anything else fails with .NET's message (csrt_castclass, which
            // doesn't know the flag, rejects it).
            var isDelegate = _b.BinOp(LLVMOpcode.Or, IsDelegateObject(value), _b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)));
            var notDelegate = NewBlock("cast.fail");
            var castDone = NewBlock("cast.done");
            _b.CondBr(isDelegate, castDone, notDelegate);
            _b.PositionAtEnd(notDelegate);
            CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, MethodTableFor(target, at));
            _b.Br(castDone);
            _b.PositionAtEnd(castDone);
            return value;
        }
        if (IsExactSealedClass(target))
            return EmitSealedCastClass(value, MethodTableFor(target, at));
        if (!IsVariantDelegate(target, out var d))
            return CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, MethodTableFor(target, at));
        // null or a convertible delegate passes; anything else fails like an exact cast (same exception and message).
        var ok = _b.ICmp(LLVMIntPredicate.NE, IsInst(value, d, at), LlvmContext.Null(L.Ptr));
        var pass = _b.BinOp(LLVMOpcode.Or, ok, _b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)));
        var fail = NewBlock("cast.fail");
        var done = NewBlock("cast.done");
        _b.CondBr(pass, done, fail);
        _b.PositionAtEnd(fail);
        CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, _m.DelegateMethodTable(d));
        _b.Br(done);
        _b.PositionAtEnd(done);
        return value;
    }

    /// <summary>
    /// Whether both <paramref name="target"/> and its corelib mapping are non-abstract sealed classes,
    /// guaranteeing every instance carries the single method table returned by <see cref="MethodTableFor(ModuleCodeGen, ITypeSymbol, IOperation)"/>.
    /// </summary>
    private bool IsExactSealedClass(ITypeSymbol target) =>
        target is INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true, IsAbstract: false }
        && _m.CoreLib.Map(target) is INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true, IsAbstract: false };

    /// <summary>
    /// Exact type test for non-delegate, non-WaitHandle sealed classes whose method table identifies
    /// every instance 1-to-1: null yields null, otherwise compares the object's method-table word directly.
    /// </summary>
    private LLVMValueRef EmitSealedIsInst(LLVMValueRef value, LLVMValueRef mt)
    {
        var entry = _b.InsertBlock;
        var test = NewBlock("isinst.check");
        var done = NewBlock("isinst.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), test, done);
        _b.PositionAtEnd(test);
        var objMt = _b.Load(L.Ptr, value, "mt");
        _m.Facts.MethodTableLoad(objMt);
        var match = _b.ICmp(LLVMIntPredicate.EQ, objMt, mt);
        var matched = _b.Select(match, value, LlvmContext.Null(L.Ptr));
        var testEnd = _b.InsertBlock;
        _b.Br(done);
        _b.PositionAtEnd(done);
        var phi = _b.Phi(L.Ptr, "isinst");
        IrBuilder.AddIncoming(phi, LlvmContext.Null(L.Ptr), entry);
        IrBuilder.AddIncoming(phi, matched, testEnd);
        return phi;
    }

    /// <summary>
    /// Exact cast fast path for sealed classes: null or an exact method-table match passes without a call;
    /// mismatches branch to cold csrt_castclass so .NET's exact InvalidCastException message is preserved.
    /// </summary>
    private LLVMValueRef EmitSealedCastClass(LLVMValueRef value, LLVMValueRef mt)
    {
        var check = NewBlock("cast.check");
        var fail = NewBlock("cast.fail");
        var done = NewBlock("cast.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)), done, check);
        _b.PositionAtEnd(check);
        var objMt = _b.Load(L.Ptr, value, "mt");
        _m.Facts.MethodTableLoad(objMt);
        MarkBranchUnlikely(_b.CondBr(_b.ICmp(LLVMIntPredicate.NE, objMt, mt), fail, done));
        _b.PositionAtEnd(fail);
        CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], value, mt);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return value;
    }

    private static bool IsDelegateBase(ITypeSymbol target) =>
        target.SpecialType is SpecialType.System_Delegate or SpecialType.System_MulticastDelegate;

    /// <summary>`value is Delegate`: every delegate type's table is flagged CSRT_MT_DELEGATE.</summary>
    private LLVMValueRef IsDelegateObject(LLVMValueRef value)
    {
        var result = NewTemp(L.I1, "isdelegate");
        _b.Store(L.False, result);
        var test = NewBlock("isdelegate.test");
        var done = NewBlock("isdelegate.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)), done, test);
        _b.PositionAtEnd(test);
        var mt = _b.Load(L.Ptr, value, "mt");
        var flags = _b.Load(L.I32, _b.StructGep(T.MethodTableHeader, mt, 3), "mt.flags");
        _b.Store(_b.ICmp(LLVMIntPredicate.NE, _b.BinOp(LLVMOpcode.And, flags, L.ConstInt(L.I32, 1024 /* CSRT_MT_DELEGATE */)), L.ConstInt(L.I32, 0)), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I1, result);
    }

    private static bool IsVariantDelegate(ITypeSymbol target, out INamedTypeSymbol d)
    {
        d = target as INamedTypeSymbol ?? null!;
        return target is INamedTypeSymbol { TypeKind: TypeKind.Delegate } named && MayBeVariant(named);
    }

    /// <summary>Boxes a primitive: { mt = csrt_Boxed_&lt;T&gt;_MT, payload @ offset 8 }.</summary>
    internal LLVMValueRef Box(LLVMValueRef value, ITypeSymbol type, IOperation at) => BoxCore(value, type, explicitMt: null, at);

    private LLVMValueRef BoxCore(LLVMValueRef value, ITypeSymbol type, LLVMValueRef? explicitMt, IOperation? at)
    {
        if (TypeMapper.IsNullable(type))
        {
            // Boxing T?: null becomes a null reference, otherwise a boxed T.
            var (has, payload, underlying) = NullableParts(value, type);
            var result = NewTemp(L.Ptr, "box.nullable");
            _b.Store(LlvmContext.Null(L.Ptr), result);
            var boxBlock = NewBlock("box");
            var done = NewBlock("box.done");
            _b.CondBr(has, boxBlock, done);
            _b.PositionAtEnd(boxBlock);
            _b.Store(BoxCore(payload, underlying, explicitMt, at), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(L.Ptr, result);
        }
        var mt = explicitMt ?? SharedHandleOf(SharedHandle.Cast, type) ?? MethodTableFor(type, at!);
        var storage = T.Storage(type);
        var box = Allocate(mt, L.ConstInt(L.I64, BoxPayloadOffset + (long)T.Target.SizeOf(storage)));
        if (explicitMt is null) StorePayload(value, BoxPayload(box), type);
        else StoreValue(ToStorage(value, type), BoxPayload(box));
        return box;
    }

    private static bool IsBoxablePrimitive(ITypeSymbol type) => type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64
        or SpecialType.System_UInt32 or SpecialType.System_UInt64 or SpecialType.System_Int16 or SpecialType.System_UInt16
        or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Double or SpecialType.System_Single
        or SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    private static LLVMValueRef DelegateMethodTableForCast(ModuleCodeGen _m, INamedTypeSymbol d)
    {
        _m.NoteVariantDelegateTested(d);
        return _m.DelegateMethodTable(d);
    }

    private LLVMValueRef MethodTableFor(ITypeSymbol type, IOperation at) => MethodTableFor(_m, type, at);

    /// <summary>The method table a type test, cast, box or unbox of <paramref name="type"/> uses (also what a generic dictionary holds for it).</summary>
    internal static LLVMValueRef MethodTableFor(ModuleCodeGen _m, ITypeSymbol type, IOperation at) => _m.CoreLib.Map(type) switch
    {
        { SpecialType: SpecialType.System_String } => _m.ExternalGlobal("csrt_String_MT"),
        { SpecialType: SpecialType.System_Object } => _m.ExternalGlobal("csrt_Object_MT"),
        { SpecialType: SpecialType.System_Array } => _m.ExternalGlobal("csrt_Array_MT"), // any array (csrt_isinst_class)
        // Boxed value types and enums are flagged in their method tables (csrt_isinst_class).
        { SpecialType: SpecialType.System_ValueType } => _m.ExternalGlobal("csrt_ValueType_MT"),
        { SpecialType: SpecialType.System_Enum } => _m.ExternalGlobal("csrt_Enum_MT"),
        { SpecialType: SpecialType.System_Delegate } => _m.ExternalGlobal("csrt_Delegate_MT"),
        { SpecialType: SpecialType.System_MulticastDelegate } => _m.ExternalGlobal("csrt_MulticastDelegate_MT"),
        // Tasks are runtime objects (docs/10-async.md): `is Task` holds for every task. A TaskCompletionSource is
        // its task, so a test against TaskCompletionSource<T> is the test against the Task<T> it is (the cast
        // .NET would reject, of a Task<T> that isn't a source, is the one csharpc can't tell apart).
        INamedTypeSymbol { Name: "Task", TypeArguments.Length: 0, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } }
            or INamedTypeSymbol { Name: "TaskCompletionSource", TypeArguments.Length: 0, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } =>
            _m.ExternalGlobal("csrt_Task_MT"),
        INamedTypeSymbol { Name: "TaskCompletionSource", TypeArguments.Length: 1, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } source
            when _m.TaskTypeOf(source) is { } sourceTask => _m.TaskMethodTable(sourceTask, observed: true),
        INamedTypeSymbol { Name: "TaskCompletionSource", ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } =>
            _m.ExternalGlobal("csrt_Task_MT"),
        // Task<T> is told from Task<U> by the table the task carries (ModuleCodeGen.TaskTypes.cs); the non-generic
        // Task and Task<VoidTaskResult> (what a TaskCompletionSource without a result, an async Task method or
        // Task.Delay make in .NET) are one type here: the plain task table.
        INamedTypeSymbol { Name: "Task", TypeArguments.Length: 1, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } voidTask
            when voidTask.TypeArguments[0].Name == "VoidTaskResult" => _m.ExternalGlobal("csrt_Task_MT"),
        INamedTypeSymbol { Name: "Task", TypeArguments.Length: 1, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } typed
            when _m.TaskTypeOf(typed) is { } taskType => _m.TaskMethodTable(taskType, observed: true),
        // Type objects are runtime objects (src/runtime/type.c), all with one method table.
        // They are csharpc's TypeInfo objects too (GetTypeInfo is the identity), as every RuntimeType is a TypeInfo.
        INamedTypeSymbol { Name: "Type", ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            or INamedTypeSymbol { Name: "TypeInfo", ContainingType: null, ContainingNamespace: { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } =>
            _m.ExternalGlobal("csrt_Type_MT"),
        INamedTypeSymbol { Name: "CancellationTokenSource", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } =>
            _m.ExternalGlobal("csrt_CancellationTokenSource_MT"), // a runtime object (runtime/async.c)
        // ManualResetEvent and AutoResetEvent are runtime objects with a table each (runtime/threads.c; `new` makes
        // them there): System.Transactions casts its lock's handle to ManualResetEvent. Tests against their bases
        // (WaitHandle, EventWaitHandle) are IsInst's WaitHandleBase.
        INamedTypeSymbol { Name: "ManualResetEvent" or "AutoResetEvent", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } named =>
            _m.ExternalGlobal(named.Name == "ManualResetEvent" ? "csrt_ManualResetEvent_MT" : "csrt_AutoResetEvent_MT"),
        // Threads and locks are runtime objects of sealed types with one method table each (runtime/threads.c):
        // `x is Thread`, List<Thread>'s IList.Add(object) ...
        INamedTypeSymbol { Name: "Thread" or "Lock", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } named =>
            _m.ExternalGlobal(named.Name == "Thread" ? "csrt_Thread_MT" : "csrt_Lock_MT"),
        // Mutex and Semaphore are sealed runtime objects too (an event of its own kind, runtime/threads.c).
        INamedTypeSymbol { Name: "Mutex" or "Semaphore", ContainingType: null, ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } named =>
            _m.ExternalGlobal(named.Name == "Mutex" ? "csrt_Mutex_MT" : "csrt_Semaphore_MT"),
        _ when IsBoxablePrimitive(type) => _m.ExternalGlobal($"csrt_Boxed_{type.MetadataName}_MT"),
        _ when BclValueTypes.IsDecimal(type) || BclValueTypes.IsTicks(type) || Int128Support.Is128(type) => _m.TypeMethodTable(type, at),
        _ when IsIndexType(type) => _m.IndexRangeMethodTable(isRange: false),
        _ when IsRangeType(type) => _m.IndexRangeMethodTable(isRange: true),
        INamedTypeSymbol { TypeKind: TypeKind.Enum } e => _m.EnumMethodTable(e),
        INamedTypeSymbol { IsAnonymousType: true } anon => _m.MarkRuntimeHandle(_m.GetAnonymousLayout(anon).MethodTable),
        INamedTypeSymbol { TypeKind: TypeKind.Class } named when _m.IsUserType(named) || _m.IsLibraryException(named) =>
            _m.MarkRuntimeHandle(_m.GetLayout(named).MethodTable),
        INamedTypeSymbol { TypeKind: TypeKind.Struct } named when _m.IsUserType(named) => _m.StructMethodTable(named),
        // ValueTask and CancellationToken are library structs with no shadow of their own (their members are mapped one by one): their
        // boxes get a struct table like any struct's, with their Equals/GetHashCode overrides (#96).
        INamedTypeSymbol named when ModuleCodeGen.IsPointerLibraryStruct(named) => _m.StructMethodTable(named),
        INamedTypeSymbol { TypeKind: TypeKind.Interface } itf => _m.InterfaceMethodTable(itf),
        INamedTypeSymbol { IsTupleType: true } tuple => _m.TupleMethodTable(tuple, null!),
        INamedTypeSymbol memory when TypeMapper.IsMemory(memory) => _m.MemoryMethodTable(memory),
        INamedTypeSymbol simd when IsSimdStruct(simd, _m.Types.Target) && IsSupportedVectorElement(simd.TypeArguments[0]) => _m.SimdMethodTable(simd),
        // Every delegate of a type shares that type's method table (DelegateMethodTable). Non-variant delegates
        // match by table identity at any arity; variant delegates up to 21 type arguments register variance
        // descriptors with csrt_isinst_class (ModuleCodeGen.cs).
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } d when !MayBeVariant(d) || d.TypeArguments.Length <= 21 => DelegateMethodTableForCast(_m, d),
        IArrayTypeSymbol { IsSZArray: true } array => _m.ArrayMethodTable(array.ElementType),
        IArrayTypeSymbol array => _m.MdArrayMethodTable(array),
        // Reflection.Emit objects never exist (no code generation at run time, as under NativeAOT): the
        // type's name-only table, which no object carries, fails every test.
        INamedTypeSymbol { TypeKind: TypeKind.Class, ContainingNamespace: { Name: "Emit", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } } } emit =>
            _m.TypeMethodTable(emit, at),
        _ => throw CompileError.Unsupported($"type test against '{type}'", at),
    };

    /// <summary>A generic delegate/interface instantiation that variance could make compatible with other ones.</summary>
    internal static bool MayBeVariant(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        for (var i = 0; i < definition.TypeParameters.Length; i++)
            if (definition.TypeParameters[i].Variance != VarianceKind.None && type.TypeArguments[i].IsReferenceType) return true;
        return false;
    }

    private LLVMValueRef EmitIsType(IIsTypeOperation op)
    {
        var test = IsInstance(EmitValue(op.ValueOperand), TypeOf(op.ValueOperand), S(op.TypeOperand), op);
        return op.IsNegated ? _b.Not(test) : test;
    }

    // ======================================================================================
    // Properties
    // ======================================================================================

    /// <summary>
    /// A MemberInfo member called on a System.Type: C# binds `type.Name` to MemberInfo.Name, but csharpc's
    /// Type objects are runtime objects (src/runtime/type.c), not MemberInfo instances: Type's intrinsic.
    /// </summary>
    /// <summary>
    /// typeof(X).GetProperty/GetMethod/GetConstructor(...) on a known type keeps X's members of that kind, as
    /// ILLink's intrinsic handling of these calls does for NativeAOT.
    /// </summary>
    /// <summary>
    /// typeof(X).GetMethod("Name")... on a statically known X keeps X's members of that kind, as ILLink does:
    /// with a constant name only the members called that, otherwise all of them.
    /// </summary>
    private void NoteReflectedType(IMethodSymbol target, ITypeSymbol type, string? name, bool hasBindingFlags = false, int? constantFlags = null)
    {
        if (type is ITypeParameterSymbol) return;
        // TypeInfo's Declared* members (typeof(X).GetTypeInfo().GetDeclaredMethods("M")): X's members of that kind.
        if (target.ContainingType is { Name: "TypeInfo", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } })
        {
            var declared = target.Name switch
            {
                "GetDeclaredMethods" or "GetDeclaredMethod" or "get_DeclaredMethods" => ModuleCodeGen.DamMethods,
                "get_DeclaredConstructors" => ModuleCodeGen.DamConstructors,
                "GetDeclaredProperty" or "get_DeclaredProperties" => ModuleCodeGen.DamProperties,
                "GetDeclaredField" or "get_DeclaredFields" => ModuleCodeGen.DamFields,
                "GetDeclaredEvent" or "get_DeclaredEvents" => ModuleCodeGen.DamEvents,
                "get_DeclaredMembers" => ModuleCodeGen.DamMethods | ModuleCodeGen.DamConstructors | ModuleCodeGen.DamProperties | ModuleCodeGen.DamFields | ModuleCodeGen.DamEvents,
                _ => 0,
            };
            if (declared != 0) _m.MarkDynamicallyAccessed(type, declared, target.Name is "GetDeclaredMethods" or "GetDeclaredMethod" or "GetDeclaredProperty" or "GetDeclaredField" or "GetDeclaredEvent" ? name : null, describeOpen: true);
            return;
        }
        if (target.ContainingType is not { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            return;
        var kinds = ModuleCodeGen.ReflectedDamKinds(target, hasBindingFlags, constantFlags);
        if (kinds != 0) _m.MarkDynamicallyAccessed(type, kinds, ModuleCodeGen.ShouldUseNameFilter(target) ? name : null, describeOpen: true);
        // typeof(G<,>).MakeGenericType(...): G is instantiated over the types the program rooted for reflection.
        if (target.Name == "MakeGenericType" && type is INamedTypeSymbol { IsGenericType: true } open && (open.IsUnboundGenericType || open.IsDefinition))
            _m.NoteMakeGenericDefinition(open);
    }

    /// <summary>Type.GetType(string, ...) or Assembly.GetType(string, ...): a lookup by name.</summary>
    private bool IsGetTypeByName(IMethodSymbol target)
    {
        if (target is not { Name: "GetType", Parameters: [{ Type.SpecialType: SpecialType.System_String }, ..] }) return false;
        var owner = _m.RealType(target.ContainingType);
        return (target.IsStatic && owner is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            || (!target.IsStatic && owner is { Name: "Assembly", ContainingNamespace: { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } });
    }

    private bool _memberInfoDispatch;

    /// <summary>
    /// Source code calling an ICustomAttributeProvider member on a parameter or local: it may hold a Type (which converts to the
    /// interface), whose members the Type handlers answer. Other receivers would be evaluated twice by that dispatch, so they are
    /// left to the interface call.
    /// </summary>
    private bool IsSimpleMemberInfoReceiver(IOperation? instance, IMethodSymbol target)
    {
        while (instance is IConversionOperation { IsImplicit: true } conversion) instance = conversion.Operand;
        if (instance is not (IParameterReferenceOperation or ILocalReferenceOperation)) return false;
        if (TypeOf(instance) is not INamedTypeSymbol named) return false;
        return (named.Name == "ICustomAttributeProvider" && IsMemberInfoReference(instance, target))
            || (_m.SharedGenericsInfo.IsMarker(named) && IsMemberInfoMember(target));
    }

    /// <summary>
    /// MemberInfo / ParameterInfo / ICustomAttributeProvider attribute queries called from the framework's own IL: the corelib's
    /// Framework* entry points (which also take a Type, and answer with what csharpc models where it cannot complete a list).
    /// </summary>
    private static string? FrameworkAttributeQuery(IMethodSymbol method)
    {
        if (method.IsStatic || method.ContainingType is not { ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } } owner
            || owner.Name is not ("MemberInfo" or "ParameterInfo" or "ICustomAttributeProvider")) return null;
        var parameters = method.Parameters;
        return method.Name switch
        {
            "GetCustomAttributes" when parameters is [{ Type.SpecialType: SpecialType.System_Boolean }] => "FrameworkAttributes",
            "GetCustomAttributes" when parameters is [{ Type.Name: "Type" }, { Type.SpecialType: SpecialType.System_Boolean }] => "FrameworkAttributesOf",
            "IsDefined" when parameters is [{ Type.Name: "Type" }, { Type.SpecialType: SpecialType.System_Boolean }] => "FrameworkIsDefined",
            _ => null,
        };
    }

    /// <summary>
    /// Attribute.GetCustomAttributes / GetCustomAttribute / IsDefined(MemberInfo, ...) called from the framework's own IL (System.ComponentModel's
    /// TypeDescriptor reads every type's attributes this way): the same partial answers as the instance queries above.
    /// </summary>
    private LLVMValueRef? FrameworkStaticAttributeQuery(IInvocationOperation inv)
    {
        var method = inv.TargetMethod;
        // CustomAttributeData.GetCustomAttributes(MemberInfo) (Microsoft.Extensions.Logging's ProviderAliasUtilities on a program's logger
        // provider type): the partial answer too (#199); the program's own call keeps the shadow's exact-or-unknown answer.
        if (method is { IsStatic: true, Name: "GetCustomAttributes", Parameters: [{ Type.Name: "MemberInfo" }] }
            && method.ContainingType is { Name: "CustomAttributeData", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } })
        {
            _m.NoteTypeAttributesQueried();
            return CallCoreLib("ReflectionRuntime", "MemberAttributeDataFramework", EmitArgumentValue(inv.Arguments[0]));
        }
        if (!method.IsStatic || method.ContainingType is not { Name: "Attribute", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            || method.Parameters is not [{ Type.Name: "MemberInfo" }, ..] parameters) return null;
        var helper = method.Name switch
        {
            "GetCustomAttributes" when parameters.Length == 1 || parameters is [_, { Type.SpecialType: SpecialType.System_Boolean }] => "StaticAttributesAll",
            "GetCustomAttributes" when parameters is [_, { Type.Name: "Type" }] or [_, { Type.Name: "Type" }, { Type.SpecialType: SpecialType.System_Boolean }] => "StaticAttributes",
            "GetCustomAttribute" when parameters is [_, { Type.Name: "Type" }] or [_, { Type.Name: "Type" }, { Type.SpecialType: SpecialType.System_Boolean }] => "StaticAttribute",
            "IsDefined" when parameters is [_, { Type.Name: "Type" }] or [_, { Type.Name: "Type" }, { Type.SpecialType: SpecialType.System_Boolean }] => "StaticIsDefined",
            _ => null,
        };
        if (helper is null) return null;
        var arguments = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(EmitArgumentValue).ToList();
        if (parameters.Length == 1 || parameters is [_, { Type.Name: "Type" }]) arguments.Add(L.True); // inherit defaults to true
        return CallCoreLib("ReflectionRuntime", helper, [.. arguments]);
    }

    private bool IsMemberInfoMember(IMethodSymbol method) =>
        _m.CoreLib.Unmap(method.ContainingType) is INamedTypeSymbol { Name: "MemberInfo" or "ICustomAttributeProvider", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } };

    /// <summary>A receiver typed MemberInfo (not Type), or a canonical generic marker calling a MemberInfo/ICustomAttributeProvider member:
    /// at run time it may be one of csharpc's Type objects, which have no MemberInfo vtable.</summary>
    private bool IsMemberInfoReference(IOperation instance, IMethodSymbol? target = null) =>
        TypeOf(instance) is INamedTypeSymbol named
        && (_m.CoreLib.Unmap(named) is INamedTypeSymbol { Name: "MemberInfo" or "ICustomAttributeProvider", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } }
            || (_m.SharedGenericsInfo.IsMarker(named) && target is not null && IsMemberInfoMember(target)));

    /// <summary>
    /// A MemberInfo member called through a MemberInfo-typed reference (System.Text.Json reads attributes of a Type or a PropertyInfo
    /// through one): a Type object takes the Type handler of the member, anything else the virtual call.
    /// </summary>
    private LLVMValueRef EmitTypeOrMemberInfo(IMethodSymbol method, IOperation instance, ImmutableArray<IArgumentOperation> arguments, BclHandler typeHandler, IOperation at, Func<IlValueOperation, LLVMValueRef> other)
    {
        var self = EmitValue(instance);
        NullCheck(self);
        var cached = new IlValueOperation(instance.Syntax, TypeOf(instance) ?? instance.Type!, () => self, nonNull: true);
        var isType = _b.ICmp(LLVMIntPredicate.EQ, _b.Load(L.Ptr, self), _m.ExternalGlobal("csrt_Type_MT"));
        var hasResult = method.ReturnType.SpecialType != SpecialType.System_Void;
        var storage = hasResult ? NewTemp(T.Value(S(method.ReturnType)), "memberinfo") : default;
        var typeBlock = NewBlock("memberinfo.type");
        var otherBlock = NewBlock("memberinfo.other");
        var done = NewBlock("memberinfo.done");
        _b.CondBr(isType, typeBlock, otherBlock);
        _b.PositionAtEnd(typeBlock);
        var typeResult = CallBcl(typeHandler, method, cached, arguments, at);
        if (hasResult) _b.Store(typeResult, storage);
        _b.Br(done);
        _b.PositionAtEnd(otherBlock);
        _memberInfoDispatch = true;
        LLVMValueRef otherResult;
        try { otherResult = other(cached); }
        finally { _memberInfoDispatch = false; }
        if (hasResult) _b.Store(otherResult, storage);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return hasResult ? _b.Load(T.Value(S(method.ReturnType)), storage) : default;
    }

    private BclHandler? TypeObjectMember(IMethodSymbol target, IOperation? instance)
    {
        if (instance is null || target.IsStatic) return null;
        var owner = (INamedTypeSymbol)_m.CoreLib.Unmap(target.ContainingType);
        if (owner is not { Name: "MemberInfo", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } }) return null;
        if (!SymbolEqualityComparer.Default.Equals(owner, target.ContainingType))
            target = owner.GetMembers(target.Name).OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == target.Parameters.Length) ?? target;
        for (var t = TypeOf(instance) as INamedTypeSymbol; t is not null; t = t.BaseType)
            if (t is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
                return BclValueTypes.TryGetForType(target, out var handler) ? handler : throw new CompileError("CSLLVM0002",
                    $"'System.Type.{target.Name}' has no implementation in the csharpc runtime yet", instance.Syntax?.GetLocation());
        return null;
    }

    private LLVMValueRef EmitPropertyGet(IPropertyReferenceOperation p)
    {
        // An indexer's [DynamicallyAccessedMembers] parameters (AttributeCollection[typeof(A)]) keep members as a call's do.
        if (!p.Arguments.IsEmpty && p.Property.GetMethod is { } indexerGetter) NoteDynamicallyAccessedArguments(S(indexerGetter), p.Arguments);
        // typeInfo.DeclaredProperties and friends: the call-site hook of EmitInvocation doesn't see a property, so keep the members here.
        if (p.Property.GetMethod is { ContainingType: { Name: "TypeInfo", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } } } infoGetter && p.Instance is { } infoInstance)
            foreach (var known in KnownTypeofValues(infoInstance)) NoteReflectedType(S(infoGetter), S(known), null);
        if (p.Property.GetMethod is { } typeGetter && TypeObjectMember(typeGetter, p.Instance) is { } typeMember)
            return CallBcl(typeMember, typeGetter, p.Instance, p.Arguments, p);
        if (!_memberInfoDispatch && p.Instance is { } memberInfoReceiver && p.Property.GetMethod is ({ IsStatic: false, IsVirtual: true } or { IsStatic: false, IsAbstract: true }) and var memberInfoGetter
            && (p is IlOperation || IsSimpleMemberInfoReceiver(memberInfoReceiver, memberInfoGetter))
            && IsMemberInfoReference(memberInfoReceiver, memberInfoGetter) && BclValueTypes.TryGetForType(memberInfoGetter, out var typeOrMemberInfo))
            return EmitTypeOrMemberInfo(memberInfoGetter, memberInfoReceiver, p.Arguments, typeOrMemberInfo, p,
                cached => EmitPropertyGet(p is IlOperation ? new IlPropertyReferenceOperation(p.Syntax, p.Property, cached, p.Arguments, p.ConstrainedToType) : p));
        var property = S(p.Property);
        if (TypeMapper.IsNullable(property.ContainingType)) return EmitNullableMember(p);
        if (property.ContainingType.IsAnonymousType) return AnonymousPropertyGet(p);
        if (TrySimdProperty(p, property) is { } simdProperty) return simdProperty;
        // `T.Zero` on a static abstract interface property implemented by a user type.
        if (property is { IsStatic: true, GetMethod: { } staticAbstractGetter } && ResolveStaticInterfaceMember(staticAbstractGetter, p.ConstrainedToType) is { } staticGetter)
            return EmitUserCall(staticGetter, default, true, p.Arguments, isVirtual: false);
        // Generic math constants (T.Zero, T.One...) on a substituted primitive T.
        if (property is { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } && TypeOf(p) is { SpecialType: not SpecialType.None } numeric
            && property.Name is "Zero" or "One" or "AdditiveIdentity" or "MultiplicativeIdentity")
            return Constant(property.Name is "Zero" or "AdditiveIdentity" ? 0 : 1, _m.Compilation.GetSpecialType(SpecialType.System_Int32)) is var c
                ? ConvertNumeric(c, _m.Compilation.GetSpecialType(SpecialType.System_Int32), numeric, p) : default;
        // Other static abstract properties (T.Zero on BigInteger, user types implementing INumber-like
        // interfaces...): the concrete type's own static property after substitution.
        if (property is { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface, GetMethod: { } abstractGetter }
            && p.ConstrainedToType is { } constrained && S(constrained) is INamedTypeSymbol concrete && concrete.TypeKind != TypeKind.TypeParameter)
        {
            if (concrete.FindImplementationForInterfaceMember(abstractGetter) is IMethodSymbol implGetter && _m.IsUserMethod(implGetter))
                return DirectCall(implGetter, []);
            if (concrete.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault(cp => cp.IsStatic) is { GetMethod: { } concreteGetter } concreteProperty)
            {
                if (Intrinsics.TryGetProperty(concreteProperty, out var concreteHandler)) return concreteHandler(this, p);
                if (BclValueTypes.TryGet(concreteGetter, out var concreteBcl)) return CallBcl(concreteBcl, concreteGetter, null, [], p);
            }
        }
        if (property.ContainingType.TypeKind == TypeKind.Interface && !property.IsStatic && !TryArrayEnumerator(p.Instance!, out _))
            return EmitInterfaceCall(property.GetMethod!, p.Instance!, p.Arguments, [], null);
        if (_m.IsUserType(property.ContainingType))
        {
            var getter = GetterOf(property) ?? throw CompileError.Unsupported($"reading set-only property '{property.Name}'", p);
            var self = property.IsStatic ? default : Receiver(p.Instance!, getter);
            return CallAccessor(p, getter, self, []);
        }
        if (TrySpanProperty(p, out var spanResult)) return spanResult;
        if (Intrinsics.TryGetProperty(property, out var handler)) return handler(this, p);
        if (TryEmitLibraryExceptionProperty(p, out var exceptionMember)) return exceptionMember;
        if (property.GetMethod is { } getter2 && BclValueTypes.TryGet(getter2, out var bcl))
            return CallBcl(bcl, getter2, p.Instance, p.Arguments, p);
        throw CompileError.Unsupported($"'{property.ContainingType}.{property.Name}' has no implementation in the csharpc runtime yet", p);
    }

    private LLVMValueRef EmitPropertySet(IPropertyReferenceOperation p, Func<LLVMValueRef> value, ITypeSymbol? valueType)
    {
        var property = S(p.Property);
        if (property.ContainingType.TypeKind == TypeKind.Interface && !property.IsStatic)
        {
            var assigned = Coerce(value(), valueType, property.Type);
            EmitInterfaceCall(property.SetMethod!, p.Instance!, p.Arguments, [assigned], null);
            return assigned;
        }
        if (!_m.IsUserType(property.ContainingType) && TryThreadingPropertySet(p, value, valueType, out var threadingSet)) return threadingSet;
        if (!_m.IsUserType(property.ContainingType) && property.SetMethod is { } librarySetter && BclValueTypes.TryGet(librarySetter, out var bclSetter))
        {
            var setterSelf = property.IsStatic ? default : EmitValue(p.Instance!);
            var assignedValue = Coerce(value(), valueType, property.Type);
            bclSetter(this, librarySetter, setterSelf, [assignedValue], p);
            return assignedValue;
        }
        if (!_m.IsUserType(property.ContainingType))
            throw CompileError.Unsupported($"setting '{property.ContainingType}.{property.Name}'", p);
        var self = property.IsStatic ? default
            : property.ContainingType.IsValueType ? AddressOrSpill(p.Instance!) : EmitValue(p.Instance!);
        var v = Coerce(value(), valueType, property.Type);

        // An override with only a getter: the write calls the nearest overridden property's setter, virtually, as C# binds it.
        if (property.SetMethod is null && property.IsOverride && SetterOf(property) is { } inherited)
        {
            CallAccessor(p, inherited, self, [v]);
            return v;
        }
        if (property.SetMethod is null)
        {
            // Get-only auto-property assigned in a constructor: write the backing field directly.
            var field = BackingField(property);
            var address = field.IsStatic ? StaticFieldAddress(field) : FieldAddressOn(self, field);
            StoreValue(ToStorage(v, property.Type), address);
            return v;
        }
        CallAccessor(p, property.SetMethod, self, [v]);
        return v;
    }

    private LLVMValueRef CallAccessor(IPropertyReferenceOperation p, IMethodSymbol accessor, LLVMValueRef self, LLVMValueRef[] extra)
    {
        var isBase = p.Instance?.Syntax is BaseExpressionSyntax;
        // Interface property through an interface-typed receiver (`ic.N += 1`, `N++` inside a default
        // interface method): interface dispatch — interface members have no class vtable slot.
        if (accessor.ContainingType.TypeKind == TypeKind.Interface && !accessor.IsStatic && !isBase
            && TypeOf(p.Instance) is { TypeKind: TypeKind.Interface })
        {
            if (!ReceiverIsNonNull(p.Instance, accessor)) NullCheck(self);
            var args = new LLVMValueRef[1 + accessor.Parameters.Length];
            args[0] = self;
            foreach (var argument in p.Arguments)
                args[1 + argument.Parameter!.Ordinal] = _argumentCache is not null && _argumentCache.TryGetValue(argument, out var cached)
                    ? cached : EmitArgument(argument, accessor);
            for (var i = 0; i < extra.Length; i++) args[args.Length - extra.Length + i] = extra[i];
            return InterfaceDispatch(accessor, self, args);
        }
        return EmitUserCall(accessor, self, ReceiverIsNonNull(p.Instance, accessor), p.Arguments, isVirtual: !isBase, extra, receiver: p.Instance);
    }

    // ======================================================================================
    // Arrays:  { mt, i64 length, [0 x T] }
    // ======================================================================================

    private LLVMValueRef EmitArrayCreation(IArrayCreationOperation creation)
    {
        if (creation.Type is IArrayTypeSymbol createdArray && IsProgramMethod(_method)) _m.NoteProgramInstantiation(_subst.Apply(createdArray));
        var arrayType = (IArrayTypeSymbol)TypeOf(creation)!;
        if (arrayType.Rank != 1) return EmitMdArrayCreation(creation, arrayType);
        var length = ToIndex(EmitValue(creation.DimensionSizes[0]), TypeOf(creation.DimensionSizes[0])!);
        var array = NewArray(arrayType.ElementType, length);
        if (creation.Initializer is { } init)
            StoreElements(array, arrayType.ElementType, init.ElementValues);
        return array;
    }

    private LLVMValueRef EmitCollectionExpression(ICollectionExpressionOperation collection)
    {
        if (TypeMapper.IsSpan(TypeOf(collection))) return SpanFromCollection(collection, SpanElement(TypeOf(collection)!));
        var target = TypeOf(collection);
        if (target is INamedTypeSymbol { TypeKind: TypeKind.Interface, TypeArguments.Length: 1 } itf)
        {
            // C# rules: read-only interfaces get an array; IList<T>/ICollection<T> get a List<T>.
            var element = itf.TypeArguments[0];
            target = itf.Name is "IList" or "ICollection"
                ? _m.CoreLib.Map(_m.Compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")!.Construct(element))
                : _m.Compilation.CreateArrayTypeSymbol(element);
            if (target is IArrayTypeSymbol) _m.RequestArrayInterface(itf); // the array is used through the interface
        }
        if (target is INamedTypeSymbol { TypeKind: TypeKind.Class } collectionClass) return CollectionViaAdd(collection, collectionClass);
        if (target is not IArrayTypeSymbol { Rank: 1 } arrayType)
            throw CompileError.Unsupported($"collection expression of type '{collection.Type}'", collection);
        if (collection.Elements.Any(e => e is ISpreadOperation))
        {
            // Spreads: build a List<T>, then ToArray().
            var listType = (INamedTypeSymbol)_m.CoreLib.Map(_m.Compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")!.Construct(arrayType.ElementType));
            var list = CollectionViaAdd(collection, listType);
            var toArray = listType.GetMembers("ToArray").OfType<IMethodSymbol>().First(m => m.Parameters.IsEmpty);
            return DirectCall(toArray, [list]);
        }
        var array = NewArray(arrayType.ElementType, L.ConstInt(L.I64, collection.Elements.Length));
        StoreElements(array, arrayType.ElementType, collection.Elements);
        return array;
    }

    /// <summary>`List&lt;T&gt; l = [a, ..xs, b]`: new T() then Add / AddRange-style loops for spreads.</summary>
    private LLVMValueRef CollectionViaAdd(ICollectionExpressionOperation collection, INamedTypeSymbol type)
    {
        var ctor = type.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty)
            ?? throw CompileError.Unsupported($"collection expression of type '{type}' (no parameterless constructor)", collection);
        var add = type.GetMembers("Add").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1 && !m.IsStatic);
        var layout = _m.GetLayout(type);
        var obj = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        DirectCall(ctor, [obj]);
        if (collection.Elements.IsEmpty) return obj; // `Dictionary<K, V> d = [];` needs no Add(T)
        if (add is null) throw CompileError.Unsupported($"collection expression of type '{type}' (no Add method)", collection);
        var elementType = S(add.Parameters[0].Type);
        foreach (var element in collection.Elements)
        {
            if (element is ISpreadOperation spread)
            {
                if (TypeOf(spread.Operand) is not IArrayTypeSymbol { Rank: 1 } spreadArray)
                {
                    // Any other enumerable reference type: AddRange(IEnumerable<T>) on the target.
                    var addRange = type.GetMembers("AddRange").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1 && !m.IsStatic);
                    if (addRange is null || TypeOf(spread.Operand) is not { IsReferenceType: true })
                        throw CompileError.Unsupported($"spreading '{TypeOf(spread.Operand)}' into '{type}'", spread);
                    var enumerable = EmitValue(spread.Operand);
                    DirectCall(addRange, [obj, enumerable]);
                    continue;
                }
                var source = EmitValue(spread.Operand);
                NullCheck(source);
                var length = LoadArrayLength(source);
                var index = NewTemp(L.I64, "spread.i");
                _b.Store(L.ConstInt(L.I64, 0), index);
                var head = NewBlock("spread.head");
                var body = NewBlock("spread.body");
                var done = NewBlock("spread.done");
                _b.Br(head);
                _b.PositionAtEnd(head);
                var i = _b.Load(L.I64, index);
                _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, i, length), body, done);
                _b.PositionAtEnd(body);
                var item = LoadValue(_b.InBoundsGep(T.ArrayHeader(T.Storage(spreadArray.ElementType)), source,
                    [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), i]), spreadArray.ElementType);
                DirectCall(add, [obj, Coerce(item, spreadArray.ElementType, elementType)]);
                _b.Store(_b.BinOp(LLVMOpcode.Add, i, L.ConstInt(L.I64, 1)), index);
                _b.Br(head);
                _b.PositionAtEnd(done);
                continue;
            }
            DirectCall(add, [obj, Coerce(EmitValue(element), TypeOf(element), elementType)]);
        }
        return obj;
    }

    internal LLVMValueRef NewArray(ITypeSymbol elementType, LLVMValueRef length, bool clear = true)
    {
        var elementSize = T.Target.SizeOf(T.Storage(elementType));
        if (elementType.IsValueType && elementSize > ushort.MaxValue)
        {
            // CLR array MethodTables store a 16-bit component size; oversized value-type elements fail with TypeLoadException.
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.TypeLoadException")!,
                $"Array of type '{ModuleCodeGen.ClrName(elementType)}' cannot be created because base value type is too large.");
            _b.PositionAtEnd(NewBlock("array.too_large.unreachable"));
            return LlvmContext.Null(L.Ptr);
        }
        if (!_m.IsCanonDependent(elementType)) _m.NoteConstructedSZArray(elementType);
        // Arrays of pointer-free value types hold no references: a distinct method table lets the GC skip them.
        var helper = _m.TypeHasNoReferences(elementType)
            ? (clear ? "csrt_new_array_primitive" : "csrt_new_array_primitive_noclear")
            : "csrt_new_array";
        var array = CallRuntime(helper, L.Ptr, [L.I64, L.I64], L.ConstInt(L.I64, (long)elementSize), length);
        TagArray(array, elementType); // "System.Int32[]" for GetType()/ToString(); keeps the no-references flag
        var lenLoad = LoadArrayLength(array);
        var assume = _m.Intrinsic("llvm.assume", L.Void, L.I1);
        _b.Call(assume.Type, assume.Fn, [_b.ICmp(LLVMIntPredicate.EQ, lenLoad, length)]);
        return array;
    }

    private void StoreElements(LLVMValueRef array, ITypeSymbol elementType, ImmutableArray<IOperation> values)
    {
        var storage = T.Storage(elementType);
        // A table of numeric constants (`new byte[] { ... }`, the corelib's culture data): one constant global
        // and a memcpy. Element-by-element stores would make a function of tens of thousands of instructions,
        // which costs seconds to lower and optimize.
        if (values.Length >= 16 && elementType.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_Int32
                or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double
            && values.All(v => v.ConstantValue.HasValue && v.ConstantValue.Value is not null))
        {
            var constants = values.Select(v => Constant(v.ConstantValue.Value, elementType, v)).ToArray();
            var init = LlvmContext.ConstArray(storage, constants);
            var table = _m.Module.AddGlobal(".array.init", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(table, 2);
            var first = _b.InBoundsGep(T.ArrayHeader(storage), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, 0)]);
            var memcpy = _m.Intrinsic("llvm.memcpy.p0.p0.i64", L.Void, L.Ptr, L.Ptr, L.I64, L.I1);
            _b.Call(memcpy.Type, memcpy.Fn, [first, table, L.ConstInt(L.I64, (long)T.Target.SizeOf(storage) * values.Length), L.False]);
            return;
        }
        for (var i = 0; i < values.Length; i++)
        {
            var address = _b.InBoundsGep(T.ArrayHeader(storage), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, i)]);
            StoreValue(ToStorage(Coerce(EmitValue(values[i]), TypeOf(values[i]), elementType), elementType), address);
        }
    }

    private LLVMValueRef ToIndex(LLVMValueRef value, ITypeSymbol type)
    {
        // A ulong index or size goes through conv.ovf.i.un in IL: above long.MaxValue it is an
        // OverflowException, not an IndexOutOfRangeException.
        if (type.SpecialType == SpecialType.System_UInt64)
            FailIf(_b.ICmp(LLVMIntPredicate.SLT, value, L.ConstInt(L.I64, 0)), "csrt_throw_overflow");
        return value.Type.IntWidth == 64 ? value : _b.Cast(TypeMapper.IsSigned(type) ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, L.I64);
    }

    /// <summary>The (null- and bounds-checked) address of an element, for reading it (no covariance check).</summary>
    private LLVMValueRef ElementAddress(IArrayElementReferenceOperation element) => ElementAddress(element, out _);

    /// <summary>The address of an element, and the array, for the caller's covariance check (FunctionCodeGen.ArrayCovariance.cs).</summary>
    private LLVMValueRef ElementAddress(IArrayElementReferenceOperation element, out LLVMValueRef array)
    {
        if (element.Indices.Length != 1) return MdElementAddress(element, (IArrayTypeSymbol)TypeOf(element.ArrayReference)!, out array);
        var index = element.Indices[0];
        var indexType = TypeOf(index);
        var isIndex = IsIndexType(indexType); // array[^n]
        if (!isIndex && indexType?.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt32 or SpecialType.System_UInt64))
            throw CompileError.Unsupported($"array index of type '{indexType}'", element);
        array = EmitValue(element.ArrayReference);
        var raw = isIndex ? ArrayIndexFromIndex(array, EmitValue(index)) : EmitValue(index);
        if (raw.Type.IntWidth == 64) raw = ToIndex(raw, indexType!); // the ulong overflow check precedes the null check, as in IL
        NullCheck(array);
        var elementType = TypeOf(element)!;
        var storage = T.Storage(elementType);
        var header = T.ArrayHeader(storage);
        var length = LoadArrayLength(array);
        // One unsigned compare also catches negative (or, for uint/ulong, too large) indices. int/uint
        // indices are compared in 32 bits (lossless: the length is below 2^31), so the check bounds
        // the int itself, in the same width as `i < a.Length`: LLVM can then fold the check into the
        // loop condition and prove `i + 1` doesn't wrap, instead of sign-extending i for every access.
        var i = raw;
        if (raw.Type.IntWidth == 32)
        {
            FailIf(_b.ICmp(LLVMIntPredicate.UGE, raw, _b.Cast(LLVMOpcode.Trunc, length, L.I32)), "csrt_throw_index_out_of_range");
            i = _b.Cast(LLVMOpcode.ZExt, raw, L.I64); // in [0, length) now
        }
        else FailIf(_b.ICmp(LLVMIntPredicate.UGE, i, length), "csrt_throw_index_out_of_range");
        // AArch64 lacks [base + index*scale + disp], so hoisting the data base once outside user
        // loops turns `add + ldr` per access into `ldr w, [xData, xIdx, uxtw #2]`; x86-64 folds the
        // displacement directly and BCL/framework code avoids the extra code size.
        if (T.Target.IsAArch64 && _m.IsUserCodeMethod(_method))
        {
            var data = _b.StructGep(header, array, 2);
            return DataAddress(_b.InBoundsGep(storage, data, [i]), DataKind.ArrayElement, elementType: elementType);
        }
        return DataAddress(_b.InBoundsGep(header, array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), i]), DataKind.ArrayElement, elementType: elementType);
    }

    /// <summary>
    /// `((IEnumerable&lt;T&gt;)array).GetEnumerator()` whose result is not a foreach's enumerator: a real
    /// enumerator object (the array's interface table), not the stack-allocated foreach one below.
    /// </summary>
    private bool IsEscapingArrayGetEnumerator(IInvocationOperation inv) =>
        inv.TargetMethod.Name == "GetEnumerator"
        && !(inv.Parent is IFlowCaptureOperation capture && _cfg!.ArrayEnumerators.ContainsKey(capture.Id));

    // foreach over T[]: Roslyn's CFG lowers it to the IEnumerable<T> pattern. We substitute a
    // stack-allocated { T[] array, i64 index } "enumerator"; after SROA this is a plain index loop.
    private LLVMTypeRef ArrayEnumeratorType => L.Struct(L.Ptr, L.I64, L.I64); // { data, index, length }

    internal LLVMValueRef ArrayGetEnumerator(IOperation instance, IOperation at)
    {
        var source = instance;
        while (source is IConversionOperation { Conversion.IsImplicit: true } c) source = c.Operand;
        if (TypeOf(source) is not IArrayTypeSymbol arrayType)
            throw CompileError.Unsupported($"foreach over '{TypeOf(source)}' (only arrays so far)", at);
        var array = EmitValue(source);
        NullCheck(array);
        var enumerator = NewTemp(ArrayEnumeratorType, "array.enumerator");
        _b.Store(ArrayDataStart(array, arrayType), _b.StructGep(ArrayEnumeratorType, enumerator, 0));
        _b.Store(L.ConstInt(L.I64, -1), _b.StructGep(ArrayEnumeratorType, enumerator, 1));
        _b.Store(LoadArrayLength(array), _b.StructGep(ArrayEnumeratorType, enumerator, 2));
        return enumerator;
    }

    internal LLVMValueRef ArrayEnumeratorMoveNext(LLVMValueRef enumerator)
    {
        var indexAddress = _b.StructGep(ArrayEnumeratorType, enumerator, 1);
        var index = _b.BinOp(LLVMOpcode.Add, _b.Load(L.I64, indexAddress), L.ConstInt(L.I64, 1));
        _b.Store(index, indexAddress);
        var length = _b.Load(L.I64, _b.StructGep(ArrayEnumeratorType, enumerator, 2), "len");
        return _b.ICmp(LLVMIntPredicate.SLT, index, length);
    }

    internal LLVMValueRef ArrayEnumeratorCurrent(LLVMValueRef enumerator, ITypeSymbol elementType)
    {
        var data = _b.Load(L.Ptr, _b.StructGep(ArrayEnumeratorType, enumerator, 0));
        var index = _b.Load(L.I64, _b.StructGep(ArrayEnumeratorType, enumerator, 1));
        var address = DataAddress(_b.InBoundsGep(T.Storage(elementType), data, [index]), DataKind.ArrayElement, elementType: elementType);
        return LoadValue(address, elementType);
    }

    // foreach over string: string.GetEnumerator() -> CharEnumerator (pattern-based). Same trick:
    // a stack { string, i32 index } that SROA turns into an index loop.
    private LLVMTypeRef StringEnumeratorType => L.Struct(L.Ptr, L.I32);

    /// <summary>The address of a string's first char (its terminating NUL for an empty string, as in .NET).</summary>
    internal LLVMValueRef StringFirstChar(LLVMValueRef str) => _b.StructGep(T.StringHeader, str, 2);

    internal LLVMValueRef StringGetEnumerator(LLVMValueRef str)
    {
        NullCheck(str);
        var e = NewTemp(StringEnumeratorType, "string.enumerator");
        _b.Store(str, _b.StructGep(StringEnumeratorType, e, 0));
        _b.Store(L.ConstInt(L.I32, -1), _b.StructGep(StringEnumeratorType, e, 1));
        return e;
    }

    internal LLVMValueRef StringEnumeratorMoveNext(LLVMValueRef e)
    {
        var indexAddress = _b.StructGep(StringEnumeratorType, e, 1);
        var index = _b.BinOp(LLVMOpcode.Add, _b.Load(L.I32, indexAddress), L.ConstInt(L.I32, 1));
        _b.Store(index, indexAddress);
        var str = _b.Load(L.Ptr, _b.StructGep(StringEnumeratorType, e, 0));
        var length = LoadStringLength(str);
        return _b.ICmp(LLVMIntPredicate.SLT, index, length);
    }

    internal LLVMValueRef StringEnumeratorCurrent(LLVMValueRef e)
    {
        var str = _b.Load(L.Ptr, _b.StructGep(StringEnumeratorType, e, 0));
        var index = _b.Load(L.I32, _b.StructGep(StringEnumeratorType, e, 1));
        return LoadStringChar(str, index);
    }

    internal LLVMValueRef ArrayLength(LLVMValueRef array)
    {
        NullCheck(array);
        return LoadArrayLength(array);
    }

    // ======================================================================================
    // Strings
    // ======================================================================================

    // string.Concat / `+` as .NET's: an empty operand gives the other one itself, both empty give string.Empty (#492).
    internal LLVMValueRef ConcatStrings(LLVMValueRef a, LLVMValueRef b) =>
        CallRuntime("csrt_string_concat_net", L.Ptr, [L.Ptr, L.Ptr], a, b);

    /// <summary>Strips conversions to object (boxing) so the value can be formatted by its real type.</summary>
    internal static IOperation Unbox(IOperation op)
    {
        while (op is IConversionOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_Object or SpecialType.System_String } c
               && c.Operand.Type is { } from && (from.IsValueType || c.Conversion.IsReference || c.Conversion.IsIdentity))
            op = c.Operand;
        return op;
    }

    /// <summary>The string a value formats to in string concatenation / interpolation / Console.Write.</summary>
    internal LLVMValueRef ToStringValue(IOperation op)
    {
        op = Unbox(op);
        // Numbers format with the current culture at run time (decimal separator, negative sign, NaN
        // and infinity symbols); only plain digit strings are the same in every culture.
        if (op.ConstantValue is { HasValue: true, Value: var constant } && TypeOf(op)?.TypeKind != TypeKind.Enum
            && (constant is not IFormattable number || IsCultureInvariantText(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture))))
        {
            // Fold constants at compile time, using .NET's own formatting.
            return _m.StringLiteral(constant switch
            {
                null => "",
                bool b => b ? "True" : "False",
                IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => constant.ToString() ?? "",
            });
        }
        var type = TypeOf(op);
        if (type is null) return _m.StringLiteral("");
        if (type.SpecialType == SpecialType.System_String) return EmitValue(op);
        var value = EmitValue(op);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            var formatter = _m.EnumFormatter(enumType);
            return _b.Call(formatter.Type, formatter.Fn, [value]);
        }
        return FormatValue(value, type, op);
    }

    private static bool IsCultureInvariantText(string? text) => text is { Length: > 0 } && text.All(char.IsAsciiDigit);

    internal LLVMValueRef? FormatPrimitive(LLVMValueRef value, ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Decimal => CallCoreLib("Number", "DecimalToString", value),
        SpecialType.System_DateTime => CallRuntime("csrt_datetime_to_string", L.Ptr, [L.I64], value),
        _ when BclValueTypes.IsTimeSpan(type) => CallRuntime("csrt_timespan_to_string", L.Ptr, [L.I64], value),
        SpecialType.System_Int32 => CallRuntime("csrt_string_from_i32", L.Ptr, [L.I32], value),
        SpecialType.System_Int64 => CallRuntime("csrt_string_from_i64", L.Ptr, [L.I64], value),
        SpecialType.System_IntPtr when value.Type.IntWidth == 64 => CallRuntime("csrt_string_from_i64", L.Ptr, [L.I64], value),
        SpecialType.System_UIntPtr when value.Type.IntWidth == 64 => CallRuntime("csrt_string_from_u64", L.Ptr, [L.I64], value),
        // wasm32: nint and nuint are 32-bit.
        SpecialType.System_IntPtr when value.Type.IntWidth == 32 => CallRuntime("csrt_string_from_i32", L.Ptr, [L.I32], value),
        SpecialType.System_UIntPtr when value.Type.IntWidth == 32 => CallRuntime("csrt_string_from_u32", L.Ptr, [L.I32], value),
        SpecialType.System_UInt32 => CallRuntime("csrt_string_from_u32", L.Ptr, [L.I32], value),
        SpecialType.System_UInt64 => CallRuntime("csrt_string_from_u64", L.Ptr, [L.I64], value),
        SpecialType.System_SByte or SpecialType.System_Int16 =>
            CallRuntime("csrt_string_from_i32", L.Ptr, [L.I32], _b.Cast(LLVMOpcode.SExt, value, L.I32)),
        SpecialType.System_Byte or SpecialType.System_UInt16 =>
            CallRuntime("csrt_string_from_i32", L.Ptr, [L.I32], _b.Cast(LLVMOpcode.ZExt, value, L.I32)),
        SpecialType.System_Double => CallRuntime("csrt_string_from_f64", L.Ptr, [L.F64], value),
        SpecialType.System_Single => CallRuntime("csrt_string_from_f32", L.Ptr, [L.F32], value),
        SpecialType.System_Boolean => CallRuntime("csrt_string_from_bool", L.Ptr, [L.I1], value),
        SpecialType.System_Char => CallRuntime("csrt_string_from_char", L.Ptr, [L.I16], value),
        _ => null,
    };

    /// <summary>
    /// `{value}` in an interpolated string, as the interpolation handlers append it (DefaultInterpolatedStringHandler.AppendFormatted&lt;T&gt;): a
    /// value that is IFormattable at run time formats through ISpanFormattable.TryFormat, then IFormattable.ToString(null, provider), and only
    /// anything else through ToString(), which may answer differently. A reference type is tested at run time (a subclass may implement the
    /// interfaces); a struct by its type. Strings, numbers, enums and the other built-in values give the same text either way.
    /// </summary>
    internal LLVMValueRef InterpolationHole(IOperation valueOp)
    {
        var type = TypeOf(Unbox(valueOp));
        if (type is null || type.SpecialType == SpecialType.System_String || type.TypeKind == TypeKind.Enum || TypeMapper.IsNullable(type)
            || BclValueTypes.IsDecimal(type) || BclValueTypes.IsTicks(type) || Int128Support.Is128(type)
            || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UIntPtr)
            return ToStringValue(valueOp);
        if (type.IsReferenceType || (type.IsValueType && type.AllInterfaces.Any(i => i is { Name: "IFormattable", ContainingNamespace.Name: "System" })))
        {
            // A lean entry point, not FormatWith's: a program that interpolates objects does not link composite formatting's special cases.
            var op = Unbox(valueOp);
            var value = EmitValue(op);
            return CallCoreLib("Number", "FormatInterpolationHole", type.IsValueType ? Box(value, type, op) : value);
        }
        return ToStringValue(valueOp);
    }

    /// <summary>`{value,alignment:format}` in an interpolated string.</summary>
    private LLVMValueRef AlignAndFormat(IInterpolationOperation hole)
    {
        var piece = hole.FormatString is { } format ? FormatWith(hole.Expression, EmitValue(format)) : InterpolationHole(hole.Expression);
        if (hole.Alignment is { } alignment)
            piece = CallRuntime("csrt_string_align", L.Ptr, [L.Ptr, L.I32], piece, Coerce(EmitValue(alignment), TypeOf(alignment), _m.Compilation.GetSpecialType(SpecialType.System_Int32)));
        return piece;
    }

    /// <summary>value.ToString(format) with .NET standard/custom numeric format strings (corelib/Number.Formatting.cs).</summary>
    internal LLVMValueRef FormatWith(IOperation valueOp, LLVMValueRef format)
    {
        valueOp = Unbox(valueOp);
        var type = TypeOf(valueOp)!;
        var value = EmitValue(valueOp);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            var formatter = _m.EnumFormatWith(enumType);
            return _b.Call(formatter.Type, formatter.Fn, [value, format]);
        }
        if (BclValueTypes.IsDecimal(type)) return CallCoreLib("Number", "FormatDecimal", value, format);
        if (BclValueTypes.IsDateTime(type)) return CallRuntime("csrt_datetime_format", L.Ptr, [L.I64, L.Ptr], value, format);
        if (BclValueTypes.IsTimeSpan(type)) return CallRuntime("csrt_timespan_format", L.Ptr, [L.I64, L.Ptr], value, format);
        switch (type.SpecialType)
        {
            case SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64:
                return CallRuntime("csrt_format_i64", L.Ptr, [L.I64, L.Ptr, L.I32],
                    value.Type.IntWidth == 64 ? value : _b.Cast(LLVMOpcode.SExt, value, L.I64), format, L.ConstInt(L.I32, value.Type.IntWidth));
            case SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64:
                return CallRuntime("csrt_format_u64", L.Ptr, [L.I64, L.Ptr, L.I32],
                    value.Type.IntWidth == 64 ? value : _b.Cast(LLVMOpcode.ZExt, value, L.I64), format, L.ConstInt(L.I32, value.Type.IntWidth));
            case SpecialType.System_Double:
                return CallRuntime("csrt_format_f64", L.Ptr, [L.F64, L.Ptr, L.I1], value, format, L.False);
            case SpecialType.System_Single:
                return CallRuntime("csrt_format_f64", L.Ptr, [L.F64, L.Ptr, L.I1], _b.Cast(LLVMOpcode.FPExt, value, L.F64), format, L.True);
        }
        var obj = type.IsValueType ? Box(value, type, valueOp) : value;
        return CallRuntime("csrt_format_object", L.Ptr, [L.Ptr, L.Ptr], obj, format);
    }

    /// <summary>Builds an object[] from argument expressions (each already converted/boxed to object).</summary>
    internal LLVMValueRef ObjectArray(IReadOnlyList<IOperation> values)
    {
        var objectType = _m.Compilation.GetSpecialType(SpecialType.System_Object);
        var array = NewArray(objectType, L.ConstInt(L.I64, values.Count));
        StoreElements(array, objectType, [.. values]);
        return array;
    }

    /// <summary>
    /// An interpolated string converted to FormattableString: the composite format ("{0,5:N2}", literal
    /// braces doubled) and the boxed hole values, through FormattableStringFactory.Create (corelib).
    /// </summary>
    private LLVMValueRef EmitFormattableString(IInterpolatedStringOperation s)
    {
        var format = new System.Text.StringBuilder();
        var holes = new List<IOperation>();
        foreach (var part in s.Parts)
        {
            switch (part)
            {
                case IInterpolatedStringTextOperation { Text.ConstantValue.Value: string text }:
                    format.Append(text.Replace("{", "{{").Replace("}", "}}"));
                    break;
                case IInterpolationOperation hole:
                    format.Append('{').Append(holes.Count);
                    if (hole.Alignment is { ConstantValue: { HasValue: true, Value: var alignment } }) format.Append(',').Append(Convert.ToInt32(alignment));
                    else if (hole.Alignment is not null) throw CompileError.Unsupported("a non-constant alignment in an interpolated FormattableString", hole);
                    if (hole.FormatString is { ConstantValue.Value: string spec }) format.Append(':').Append(spec);
                    format.Append('}');
                    holes.Add(hole.Expression);
                    break;
                default:
                    throw CompileError.Unsupported($"interpolated string part {part.Kind}", part);
            }
        }
        var objectType = _m.Compilation.GetSpecialType(SpecialType.System_Object);
        var array = NewArray(objectType, L.ConstInt(L.I64, holes.Count));
        for (var i = 0; i < holes.Count; i++)
        {
            var hole = holes[i];
            var value = EmitValue(hole);
            var type = TypeOf(hole);
            var boxed = type is { IsValueType: true } ? Box(value, type, hole) : value;
            _b.Store(boxed, ArrayElementAddress(array, objectType, L.ConstInt(L.I64, i)));
        }
        return CallCoreLib("FormattableStringFactoryImpl", "Create", _m.LoadStringLiteral(_b, format.ToString()), array);
    }

    private LLVMValueRef EmitInterpolatedString(IInterpolatedStringOperation s)
    {
        LLVMValueRef? result = null;
        foreach (var part in s.Parts)
        {
            var piece = part switch
            {
                IInterpolatedStringTextOperation text => ToStringValue(text.Text),
                IInterpolationOperation hole => AlignAndFormat(hole),
                _ => throw CompileError.Unsupported($"interpolated string part {part.Kind}", part),
            };
            result = result is { } r ? ConcatStrings(r, piece) : piece;
        }
        return result ?? _m.StringLiteral("");
    }

    // ======================================================================================
    // Patterns (`is`, switch arms after CFG lowering)
    // ======================================================================================

    private LLVMValueRef PatternTest(LLVMValueRef value, ITypeSymbol? inputType, IPatternOperation pattern)
    {
        if (TryUnionPatternTest(value, inputType, pattern) is { } unionTest) return unionTest;
        if (TypeMapper.IsNullable(inputType)) return NullablePatternTest(value, inputType!, pattern);
        switch (pattern)
        {
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } when inputType is { IsValueType: true } && !TypeMapper.IsNullable(inputType):
                return L.False; // `x is null` with a non-nullable value type T (generic code)
            case IConstantPatternOperation constant when IsBoxedConstantTest(value, inputType, constant, out var boxedType):
                return BoxedConstantPatternTest(value, inputType, boxedType, constant);
            // span is "text" (C# 11): an ordinal comparison of the chars.
            case IConstantPatternOperation { Value.ConstantValue.Value: string } spanConstant when TypeMapper.IsSpan(inputType):
                return CallCoreLib("ArrayChecks", "SpanEqualsString", value, EmitValue(spanConstant.Value));
            case IConstantPatternOperation constant:
            {
                var constantType = TypeOf(constant.Value);
                if (IsNaNConstant(constant)) return IsNaN(value); // patterns compare with Equals semantics: NaN matches NaN
                var c = EmitValue(constant.Value);
                if (inputType is not null && !value.Type.IsPointer) c = Coerce(c, constantType, inputType);
                return Arithmetic(BinaryOperatorKind.Equals, value, c, inputType ?? constantType!, constantType ?? inputType!, pattern);
            }
            case IRelationalPatternOperation relational
                when value.Type.IsPointer && TypeOf(relational.Value) is { IsValueType: true } relationalType
                     && !SymbolEqualityComparer.Default.Equals(inputType, relationalType):
                return BoxedRelationalPatternTest(value, inputType, relationalType, relational);
            case IRelationalPatternOperation relational:
            {
                var c = Coerce(EmitValue(relational.Value), TypeOf(relational.Value), inputType!);
                return Arithmetic(relational.OperatorKind, value, c, inputType!, inputType!, pattern);
            }
            case IDiscardPatternOperation:
                return L.True;
            case INegatedPatternOperation negated:
                return _b.Not(PatternTest(value, inputType, negated.Pattern));
            case IBinaryPatternOperation binary:
                return BinaryPatternTest(value, inputType, binary);
            case IRecursivePatternOperation recursive:
                return RecursivePatternTest(value, inputType, recursive);
            case IListPatternOperation list:
                return ListPatternTest(value, inputType, list);
            case ITypePatternOperation typePattern:
                return IsInstance(value, inputType, S(typePattern.MatchedType), pattern);
            case IDeclarationPatternOperation declaration:
            {
                var test = declaration.MatchesNull ? L.True : IsInstance(value, inputType, declaration.MatchedType is { } mt ? S(mt) : inputType!, pattern);
                if (declaration.DeclaredSymbol is ILocalSymbol local)
                {
                    var localType = S(local.Type);
                    if (localType.IsValueType && value.Type.IsPointer)
                    {
                        // `obj is int n`: unbox only when the type test succeeded.
                        var unbox = NewBlock("pattern.unbox");
                        var done = NewBlock("pattern.done");
                        _b.CondBr(test, unbox, done);
                        _b.PositionAtEnd(unbox);
                        StoreValue(ToStorage(LoadValue(BoxPayload(value), localType), localType), LocalSlot(local));
                        _b.Br(done);
                        _b.PositionAtEnd(done);
                    }
                    else if (inputType is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } && !localType.IsValueType)
                        StoreValue(Box(value, inputType, pattern), LocalSlot(local)); // `state is IList<T> list` with a struct TState
                    else if (inputType is { IsValueType: true } && localType.IsValueType
                        && T.Value(S(inputType)).Handle != T.Value(localType).Handle
                        && !(TypeMapper.IsNullable(inputType) && T.Value(S(TypeMapper.NullableUnderlying(inputType))).Handle == T.Value(localType).Handle)
                        && !(TypeMapper.IsNullable(localType) && T.Value(S(TypeMapper.NullableUnderlying(localType))).Handle == T.Value(S(inputType)).Handle))
                    {
                        // Distinct value types (e.g. canonical tuple vs int): test is false, keep local zeroed.
                        StoreValue(LlvmContext.Null(T.Storage(localType)), LocalSlot(local));
                    }
                    else StoreValue(ToStorage(Coerce(value, inputType, localType), localType), LocalSlot(local));
                }
                return test;
            }
            default:
                throw CompileError.Unsupported($"pattern {pattern.Kind}", pattern);
        }
    }

    /// <summary>When the type's assembly was skipped by the framework-IL policy, why (so the error is not a bare "not supported").</summary>
    private static string NotCompiledHint(ITypeSymbol? type) => CompileError.NotCompiledHint(type);

    /// <summary>
    /// The getter a read of <paramref name="property"/> calls: its own, or, for an override that only overrides the setter
    /// (AnonymousPipeClientStream.ReadMode), the nearest overridden property's, called virtually as C# binds it.
    /// </summary>
    internal static IMethodSymbol? GetterOf(IPropertySymbol property)
    {
        for (var p = property; p is not null; p = p.OverriddenProperty)
            if (p.GetMethod is { } getter) return getter;
        return null;
    }

    /// <summary>The setter a write of <paramref name="property"/> calls: its own, or the nearest overridden property's.</summary>
    internal static IMethodSymbol? SetterOf(IPropertySymbol property)
    {
        for (var p = property; p is not null; p = p.OverriddenProperty)
            if (p.SetMethod is { } setter) return setter;
        return null;
    }

    /// <summary>
    /// `Dispose()` on the stack enumerator of a foreach over an array, also through implicit conversions (the finally's
    /// `((IDisposable)e).Dispose()` when the array is cast in the foreach header, #516): it does nothing. Shared with the finally
    /// elision (IsNoOpFinally), which must agree with what is emitted.
    /// </summary>
    internal bool IsArrayEnumeratorDispose(IInvocationOperation inv)
    {
        if (inv is not { TargetMethod.Name: "Dispose", Arguments.IsEmpty: true, Instance: { } enumerator }) return false;
        while (enumerator is IConversionOperation { Conversion.IsImplicit: true } c) enumerator = c.Operand;
        return TryArrayEnumerator(enumerator, out _);
    }
}
