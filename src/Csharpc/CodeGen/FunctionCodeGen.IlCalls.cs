using System.Collections.Immutable;
using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// IL call, callvirt and newobj. Calls are handed to the source path's lowering as synthetic
/// invocations / object creations / property references (IlOperations.cs), so an IL call site reaches
/// exactly the same intrinsics, corelib shadows, interface dispatch and devirtualization as C# source.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private void IlCall(IlInstruction instruction, Stack<IlEntry> stack, ITypeSymbol? constrained, bool isReadonly = false)
    {
        var op = instruction.OpCode;
        if (IlAssembly.TryArrayAccessor(instruction.Token, IlBody.Context, out var mdArray, out var accessor, out var parameterCount))
        {
            IlMdArrayAccessor(op, mdArray, accessor, parameterCount, stack, isReadonly);
            return;
        }
        var method = IlMethod(instruction.Token);
        if (method.IsVararg) throw new IlException($"vararg call to '{method}'");
        // csc's `dynamic` call sites (Binder.InvokeMember & co. + CallSite<T>): csharpc binds dynamic operations at
        // compile time from C# source (docs/adr/0019-dynamic.md); compiling Microsoft.CSharp's run-time binder from
        // IL instead would take minutes and still need Reflection.Emit. Fail here, before any of it is lowered.
        if (method.ContainingType is { Name: "Binder", ContainingNamespace: { Name: "RuntimeBinder", ContainingNamespace: { Name: "CSharp", ContainingNamespace.Name: "Microsoft" } } })
            throw new IlException($"'dynamic' in compiled code (the call site of Microsoft.CSharp.RuntimeBinder.Binder.{method.Name}): csharpc binds the call sites csc creates, and this one isn't one of them");
        var args = method.Parameters.IsEmpty ? [] : new IlEntry[method.Parameters.Length];
        for (var i = args.Length - 1; i >= 0; i--) args[i] = stack.Count > 0 ? stack.Pop() : throw new IlException("evaluation stack underflow");
        // A [ShadowInstance] static standing for an instance method of a value type takes the receiver by value, while the IL
        // pushed its address (`ldloca; call instance UInt128::get_Lower()`): load it, or an i128/primitive receiver would get the
        // address converted to an integer.
        if (method.IsStatic && args.Length > 0 && args[0].Kind == IlKind.ByRef && CoreLib.IsInstanceShadow(method)
            && method.Parameters[0] is { RefKind: RefKind.None } self && S(self.Type) is { IsValueType: true } selfType)
            args[0] = IlPush(LoadValue(IlAddress(args[0]), selfType), selfType);
        IlEntry? receiver = null;
        if (op != ILOpCode.Newobj && !method.IsStatic)
            receiver = stack.Count > 0 ? stack.Pop() : throw new IlException("evaluation stack underflow");
        if (receiver?.Dynamic is { } dynamicSite)
        {
            IlDynamicInvoke(method, dynamicSite, args, stack);
            return;
        }

        var hasTypeofArg = false;
        var hasStringArg = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is { Kind: IlKind.Ref, Symbol: ITypeSymbol } or { Kind: IlKind.Ref, FromLocal: not null } or { Kind: IlKind.Ref, CandidateTypes: not null })
                hasTypeofArg = true;
            else if (args[i].Constant is string)
                hasStringArg = true;
        }
        if (hasTypeofArg || hasStringArg)
        {
            // An argument is a typeof(X) or a local assigned one, or a constant string for a DAM-annotated string parameter.
            var known = hasTypeofArg ? args.Select(IlKnownTypeofValues).ToArray() : null;
            var rounds = Math.Max(hasStringArg ? 1 : 0, known is not null && known.Length > 0 ? known.Max(k => k.Count) : 0);
            for (var round = 0; round < rounds; round++)
            {
                var current = round;
                _m.NoteDynamicallyAccessedArguments(S(method),
                    i => known is not null && i < known.Length && known[i] is { Count: > 0 } values ? S(values[Math.Min(current, values.Count - 1)]) : null,
                    hasStringArg ? i => i < args.Length ? args[i].Constant as string : null : null);
            }
        }
        IlCheckExceptionText(method, receiver, args);
        NoteIlCallArgFlow(method, receiver, args);
        if (IlSpecialCall(method, receiver, args) is { } special)
        {
            if (special.Kind != IlKind.Token) stack.Push(AttachIlTypeFlowResult(method, receiver, args, special)); // Token = handled, nothing to push
            return;
        }
        if (op == ILOpCode.Newobj && method.MethodKind == MethodKind.Constructor)
        {
            stack.Push(IlNewObject(method, args));
            return;
        }
        if (method.MethodKind == MethodKind.Constructor)
        {
            IlConstructorCall(method, receiver!.Value, args);
            return;
        }
        // `box T; callvirt IFace::M` once T is known (the framework's AppendFormattedWithTempSpace<T>: ((ISpanFormattable)value).TryFormat): the
        // target is T's implementation, called as `constrained. T callvirt` would, not a look-up of the boxed value's interface table.
        // Pass the heap box's payload pointer (offset 8, matching Box and BOX_PAYLOAD) so mutations on boxed mutable structs update the box in place.
        if (op == ILOpCode.Callvirt && constrained is null && receiver is { Kind: IlKind.Ref, Value.IsNull: false, Unboxed: { Type: { } boxedType } }
            && method.ContainingType.TypeKind == TypeKind.Interface && !(method.IsGenericMethod && _m.IsCanonDependentMethod(S(method)))
            && S(boxedType) is { IsValueType: true } boxedValue && !TypeMapper.IsNullable(boxedValue) && !_m.IsCanonDependent(boxedValue)
            && ImplementsInterface(boxedValue, (INamedTypeSymbol)S(method.ContainingType))
            // Keep heap box identity when the interface call runs an interface default body, inherited Object/ValueType method, or variant slot rather than a struct method.
            && (!_m.IsUserType(boxedValue) || boxedValue.FindImplementationForInterfaceMember(S(method)) is IMethodSymbol { ContainingType.IsValueType: true }))
        {
            var payload = BoxPayload(receiver.Value.Value);
            if (IlInvoke(method, new IlEntry(IlKind.ByRef, payload, boxedValue), args, isVirtual: true, boxedValue) is { } direct) stack.Push(direct);
            return;
        }
        if (IlInvoke(method, receiver, args, isVirtual: op == ILOpCode.Callvirt, constrained) is { } result)
            stack.Push(AttachIlTypeFlowResult(method, receiver, args, result));
    }

    /// <summary>
    /// The runtime-provided methods of a rectangular array type (ECMA-335 II.14.2): `newobj T[,]::.ctor(int32, int32)`,
    /// `call T[,]::Get/Set/Address`. Lower bounds (the 2 x rank constructor) are not supported.
    /// </summary>
    private void IlMdArrayAccessor(ILOpCode op, IArrayTypeSymbol array, string name, int parameterCount, Stack<IlEntry> stack, bool isReadonly)
    {
        var arrayType = (IArrayTypeSymbol)S(array);
        if (arrayType.IsSZArray) throw new IlException($"array accessor '{array}::{name}' on a vector");
        var rank = arrayType.Rank;
        var element = arrayType.ElementType;
        IlEntry Pop() => stack.Count > 0 ? stack.Pop() : throw new IlException("evaluation stack underflow");
        LLVMValueRef[] PopIndices(int count)
        {
            var values = new LLVMValueRef[count];
            for (var i = count - 1; i >= 0; i--) values[i] = IlToI64(Pop(), signed: true);
            return values;
        }
        switch (name)
        {
            case ".ctor" when op == ILOpCode.Newobj && parameterCount == rank:
                stack.Push(new IlEntry(IlKind.Ref, NewMdArray(arrayType, PopIndices(rank)), array) { NonNull = true });
                return;
            case "Get" when parameterCount == rank:
            {
                var indices = PopIndices(rank);
                var target = IlRef(Pop());
                stack.Push(IlPush(LoadValue(MdElementAddress(target, arrayType, indices), element), array.ElementType));
                return;
            }
            case "Set" when parameterCount == rank + 1:
            {
                var value = Pop();
                var indices = PopIndices(rank);
                var target = IlRef(Pop());
                var address = MdElementAddress(target, arrayType, indices);
                var stored = IlTyped(value, array.ElementType);
                ArrayStoreCheck(target, arrayType, stored); // as stelem.ref: a string[,] may be an object[,]
                StoreValue(ToStorage(stored, element), address);
                return;
            }
            case "Address" when parameterCount == rank:
            {
                var indices = PopIndices(rank);
                var target = IlRef(Pop());
                var address = MdElementAddress(target, arrayType, indices);
                if (!isReadonly) ArrayExactTypeCheck(target, arrayType); // as ldelema
                stack.Push(new IlEntry(IlKind.ByRef, address, array.ElementType));
                return;
            }
        }
        throw new IlException($"multi-dimensional array accessor '{array}::{name}' with {parameterCount} arguments");
    }

    private ImmutableArray<IArgumentOperation> IlArguments(ImmutableArray<IParameterSymbol> parameters, IlEntry[] args, int offset = 0)
    {
        var builder = ImmutableArray.CreateBuilder<IArgumentOperation>(parameters.Length);
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var arg = args[offset + i];
            if (parameter.RefKind != RefKind.None && arg.Kind is not (IlKind.ByRef or IlKind.Pointer or IlKind.NativeInt))
                throw new IlException($"by-ref argument '{parameter.Name}' passed a {arg.Kind} value");
            var value = parameter.RefKind != RefKind.None
                ? IlOperand(arg, parameter.Type, lvalue: true)
                : IlOperand(arg, parameter.Type);
            builder.Add(new IlArgumentOperation(_il!.Syntax, parameter, value));
        }
        return builder.MoveToImmutable();
    }

    /// <summary>The receiver operand of an instance call, shaped like the source path expects.</summary>
    private IlValueOperation IlReceiver(IMethodSymbol method, IlEntry receiver, ITypeSymbol? constrained, bool baseCall)
    {
        var il = _il!;
        if (constrained is not null)
        {
            // `constrained. T callvirt M`: the receiver is a managed pointer to a T. After substitution a
            // reference-type T loads the object; a value type is called in place (or boxed) by the source path.
            if (receiver.Kind is not (IlKind.ByRef or IlKind.Pointer)) throw new IlException("constrained call without a managed pointer receiver");
            return IlOperand(receiver, constrained, lvalue: true);
        }
        if (method.ContainingType.IsValueType) return IlOperand(receiver, method.ContainingType, lvalue: true);
        var type = receiver.Type is { } t && S(t) is { IsReferenceType: true } && receiver.Kind == IlKind.Ref ? t : method.ContainingType;
        if (baseCall)
        {
            var value = receiver.Value;
            return new IlValueOperation(il.BaseSyntax, type, () => value, nonNull: true);
        }
        return IlOperand(receiver, type);
    }

    private IlEntry? IlInvoke(IMethodSymbol method, IlEntry? receiver, IlEntry[] args, bool isVirtual, ITypeSymbol? constrained)
    {
        var il = _il!;
        var mapped = S(method);
        if (IlDefaultComparerCall(method, receiver, args) is { } inlined) return inlined;
        // A non-virtual call to a virtual method on `this` is C#'s `base.M()`.
        var baseCall = !isVirtual && receiver is { IsThis: true } && (method.IsVirtual || method.IsOverride || method.IsAbstract);
        if (constrained is null && TryDirectIlUserCall(method, mapped, receiver, args, isVirtual && !baseCall, baseCall, out var directResult))
            return directResult;
        var instance = receiver is { } rec ? IlReceiver(method, rec, constrained, baseCall) : null;
        // An interface call on an array (IL converts T[] / Array to IList implicitly, without an instruction):
        // the arrays' interface maps must include it, as for a source conversion.
        if (receiver is { Type: { } receiverType } && !method.IsStatic && method.ContainingType.TypeKind == TypeKind.Interface
            // (An `object` receiver: a stack slot that merged an array with another type, IlMergeEntryTypes; a canonical marker may hold T[].)
            && (S(receiverType) is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array or SpecialType.System_Object }
                || _m.SharedGenericsInfo.IsMarker(S(receiverType))
                || (constrained is not null && _m.SharedGenericsInfo.IsMarker(S(constrained))))
            && S(method.ContainingType) is INamedTypeSymbol arrayInterface)
            _m.RequestArrayInterface(arrayInterface);
        if (args is [{ Constant: string typeName }, ..] && IsGetTypeByName(method)) _m.NoteTypeByName(typeName);
        NoteIlReflectedCall(method, receiver, args, out var reflectedResultSymbol, out var forwardFromLocal, out var reflectedMethodCandidates);

        // Library operators and conversions (decimal + decimal, (long)BigInteger ...): the source path's operator lowering.
        if (method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion && method.IsStatic && !_m.IsUserMethod(mapped)
            && BclValueTypes.TryGet(mapped, out _))
        {
            var operands = method.Parameters.Select((p, i) => (IOperation)IlOperand(args[i], p.Type)).ToArray();
            return IlPush(LibraryOperator(mapped, operands, IlAt()), method.ReturnType);
        }

        // Span conversions (string -> ReadOnlySpan<char>, T[] -> Span<T>, Span<T> -> ReadOnlySpan<T>) and
        // int -> Index: the source path implements them as conversions, not as methods.
        if (method.MethodKind == MethodKind.Conversion && method.IsStatic && method.Parameters.Length == 1
            && IlSpecialConversion(method, mapped, args[0]) is { } converted)
            return converted;

        // Operators of built-in types called as methods (decimal.op_Addition, and generic math through a
        // constrained call: INumber<T>.op_Multiply with T = int): the source path's operator lowering.
        if (method.IsStatic && method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion
            && IlBuiltinOperator(method, mapped, args, constrained) is { } builtin)
            return builtin;

        // Library property accessors (string.Length, Console.Out, List<T>.Count on an interface...): the
        // source path implements them as properties, not as accessor methods.
        // (and generic math identities, T.Zero with T = decimal: the source path's numeric constants)
        if (method.AssociatedSymbol is IPropertySymbol property && !_m.IsUserMethod(mapped) && (method.ContainingType.TypeKind != TypeKind.Interface || (method.IsStatic && constrained is not null && property.Name is "Zero" or "One" or "AdditiveIdentity" or "MultiplicativeIdentity")))
        {
            if (method.MethodKind == MethodKind.PropertyGet)
            {
                var reference = new IlPropertyReferenceOperation(il.Syntax, property, instance, IlArguments(property.Parameters, args), constrained, isNonVirtual: !isVirtual || baseCall);
                if (property.RefKind != RefKind.None) return new IlEntry(IlKind.ByRef, RefPropertyAddress(reference), property.Type);
                var read = EmitValue(reference);
                if (!IsDefaultComparerGetter(method)) return IlPush(read, property.Type);
                _eraseIfUnused.Add(read);
                return IlPush(read, property.Type) with { IsDefaultComparer = true };
            }
            if (method.MethodKind == MethodKind.PropertySet)
            {
                var reference = new IlPropertyReferenceOperation(il.Syntax, property, instance, IlArguments(property.Parameters, args), constrained, isNonVirtual: !isVirtual || baseCall);
                var value = IlOperand(args[^1], property.Type);
                EmitPropertySet(reference, () => EmitValue(value), TypeOf(value));
                return null;
            }
        }

        var invocation = new IlInvocationOperation(il.Syntax, method, instance, isVirtual && !baseCall, IlArguments(method.Parameters, args), constrained);
        if (method.RefKind != RefKind.None) return new IlEntry(IlKind.ByRef, EmitInvocation(invocation), method.ReturnType);
        _lastDirectUserCallTarget = null;
        var result = EmitValue(invocation);
        var directUserTarget = _lastDirectUserCallTarget;
        _lastDirectUserCallTarget = null;
        if (method.ReturnsVoid) return null;
        if (result.IsNull)
        {
            // A library member lowered for its effect only (an intrinsic that produces no value):
            // fine when the IL discards the result.
            if (IlNextOpCode() == ILOpCode.Pop) return new IlEntry(IlKind.Value, LlvmContext.Null(L.I8), method.ReturnType);
            throw new IlException($"using the result of '{method}' is not supported by csharpc yet");
        }
        var pushed = IlPush(result, method.ReturnType);
        if (IsDefaultComparerGetter(method)) { _eraseIfUnused.Add(result); return pushed with { IsDefaultComparer = true }; }
        // Only stamp ExactClass when EmitInvocation actually lowered a direct user/IL call to `mapped`
        // (never when intercepted by a property lowering, intrinsic, or helper rewrite).
        if (pushed.Kind == IlKind.Ref && pushed.ExactClass is null
            && directUserTarget is { IsStatic: true, Parameters.IsEmpty: true, IsGenericMethod: false }
            && SymbolEqualityComparer.Default.Equals(_m.CoreLib.Map(directUserTarget), mapped)
            && _m.ExactStaticGetterClass(mapped) is { } exactReturn)
            pushed = pushed with { ExactClass = exactReturn };
        // Remember Delegate.Combine/Remove results and reflection MakeGenericType/GetMethod/AsType metadata.
        if (reflectedResultSymbol is not null) pushed = pushed with { Symbol = reflectedResultSymbol };
        if (forwardFromLocal is not null) pushed = pushed with { FromLocal = forwardFromLocal };
        if (reflectedMethodCandidates is not null) pushed = pushed with { MethodCandidates = reflectedMethodCandidates };
        return method is { Name: "Combine" or "Remove", ContainingType.Name: "Delegate", IsStatic: true } ? pushed with { Symbol = method } : pushed;
    }

    /// <summary>
    /// Fast path for ordinary user/corelib/IL calls from IL: emits the call directly without allocating
    /// synthetic IlInvocationOperation / IlArgumentOperation / IlValueOperation wrappers or walking
    /// EmitInvocation's source/intrinsic pre-dispatch chain. Falls back whenever any special lowering
    /// (reflection, intrinsics, operators, Nullable/Tuple/Span, [UnsafeAccessor], [RequiresUnreferencedCode],
    /// [ShadowInstance], or ordinal comparison variants) could apply.
    /// </summary>
    private bool TryDirectIlUserCall(IMethodSymbol method, IMethodSymbol mapped, IlEntry? receiver, IlEntry[] args,
        bool isVirtual, bool baseCall, out IlEntry? result)
    {
        result = null;
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet) || method.RefKind != RefKind.None)
            return false;
        var origOwner = method.ContainingType;
        if (origOwner is not { TypeKind: TypeKind.Class or TypeKind.Struct, SpecialType: SpecialType.None, IsTupleType: false })
            return false;
        if (mapped.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, SpecialType: SpecialType.None, IsTupleType: false } owner)
            return false;
        if (origOwner.IsValueType != owner.IsValueType) return false;
        if (TypeMapper.IsNullable(owner) || ModuleCodeGen.IsExtensionMember(mapped)) return false;
        if (receiver is { Symbol: not null } or { FromLocal: not null }) return false;
        if (method.Parameters.Length != mapped.Parameters.Length) return false;
        var methodName = method.Name;
        if (methodName is "Dispose" or "GetType" or "CreateChecked" or "CreateSaturating" or "CreateTruncating"
            or "Equals" or "GetHashCode" or "ToString" or "Bind" or "Combine" or "Remove" or "GetTypeByName" or "MakeGenericType")
            return false;
        static bool IsSpecialOwnerName(string name) => name is "CoreIntrinsics" or "Vector" or "Vector64" or "Vector128" or "Vector256" or "Vector512"
            or "RuntimeHelpers" or "Type" or "TypeInfo" or "MemberInfo" or "ICustomAttributeProvider"
            or "MethodBase" or "MethodInfo" or "PropertyInfo" or "FieldInfo" or "EventInfo" or "ConstructorInfo" or "ParameterInfo"
            or "Assembly" or "Module" or "Array" or "CustomAttributeData" or "CustomAttributeExtensions" or "Attribute" or "Unsafe" or "MemoryMarshal" or "Marshal"
            or "Tuple" or "ValueTuple" or "StringBuilder" or "AppendInterpolatedStringHandler" or "Console" or "Exception" or "ConfigurationBinder"
            or "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate"
            or "EqualityComparer" or "Comparer" or "EqualityComparerImpl" or "ComparerImpl"
            or "DefaultEqualityComparer" or "DefaultComparer";
        static bool IsMemberInfoSubclass(INamedTypeSymbol t)
        {
            for (var b = t.BaseType; b is not null; b = b.BaseType)
                if (b.Name == "MemberInfo" && b.ContainingNamespace is { Name: "Reflection", ContainingNamespace.Name: "System" })
                    return true;
            return false;
        }
        if (IsSpecialOwnerName(origOwner.Name) || IsSpecialOwnerName(owner.Name)
            || IsMemberInfoSubclass(origOwner) || IsMemberInfoSubclass(owner)) return false;
        if (origOwner.ContainingNamespace?.Name is "X86" or "Arm" or "Wasm" or "Intrinsics"
            || owner.ContainingNamespace?.Name is "X86" or "Arm" or "Wasm" or "Intrinsics") return false;
        if (receiver is { Type: INamedTypeSymbol recNamed }
            && (IsSpecialOwnerName(recNamed.Name) || IsMemberInfoSubclass(recNamed) || _m.SharedGenericsInfo.IsMarker(S(recNamed)))) return false;
        if (args is [{ Constant: string }, ..] && IsGetTypeByName(method)) return false;
        if (mapped.Parameters.Length > 0 && mapped.Parameters[^1].Type.Name == "StringComparison" && CoreLib.IsCoreLib(mapped) && IsStringComparison(mapped.Parameters[^1].Type)) return false;
        if (IsDefaultComparerGetter(mapped)) return false;
        if (receiver is not null && CoreLib.IsInstanceShadow(mapped)) return false;
        if (receiver is { Kind: IlKind.Ref, Type: { } rt } && !SymbolEqualityComparer.Default.Equals(rt, origOwner))
        {
            var srt = S(rt);
            if (srt.IsReferenceType && _m.CoreLib.MapForReceiver(mapped, srt) is not null) return false;
        }
        if (!_m.IsUserMethod(mapped)) return false;
        if (UnsafeAccessorOf(mapped) is not null) return false;
        // Cross-assembly calls to [RequiresUnreferencedCode] framework methods must go through NoteReflectionRoots.
        if (mapped.MethodKind == MethodKind.Ordinary)
        {
            var def = mapped.OriginalDefinition;
            if (!(_method is not null && _m.Il.OwnerOf(_method.OriginalDefinition) is { } caller && caller.Name == def.ContainingAssembly?.Name))
            {
                var ilOwner = _m.Il.OwnerOf(def);
                if ((ilOwner is { IsFramework: true, IsCoreLib: false } || Frontend.IlFirst.Assemblies.Contains(def.ContainingAssembly?.Name ?? "", StringComparer.OrdinalIgnoreCase))
                    && RequiresUnreferencedCode(mapped))
                    return false;
            }
        }
        var hasThis = ModuleCodeGen.HasThis(mapped);
        if (hasThis != receiver.HasValue) return false;
        if (hasThis && owner.IsValueType && receiver!.Value.Kind is not (IlKind.ByRef or IlKind.Pointer or IlKind.NativeInt or IlKind.Value)) return false;
        if (hasThis && !owner.IsValueType && receiver!.Value.Kind != IlKind.Ref) return false;

        var offset = hasThis ? 1 : 0;
        var callArgs = new LLVMValueRef[offset + mapped.Parameters.Length];
        LLVMValueRef self = default;
        if (hasThis)
        {
            var recVal = receiver!.Value;
            if (owner.IsValueType)
                self = recVal.Kind == IlKind.Value ? Spill(IlTyped(recVal, method.ContainingType)) : IlAddress(recVal);
            else
            {
                self = IlRef(recVal);
                if (!(baseCall || recVal.NonNull)) NullCheck(self);
            }
            callArgs[0] = self;
        }
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            var param = method.Parameters[i];
            var arg = args[i];
            if (param.RefKind != RefKind.None)
            {
                if (arg.Kind is not (IlKind.ByRef or IlKind.Pointer or IlKind.NativeInt))
                    throw new IlException($"by-ref argument '{param.Name}' passed a {arg.Kind} value");
                callArgs[offset + i] = IlAddress(arg);
            }
            else
            {
                var emitted = IlTyped(arg, param.Type);
                var mappedParamType = mapped.Parameters[i].Type;
                callArgs[offset + i] = ReferenceEquals(param.Type, mappedParamType)
                    ? emitted
                    : Coerce(emitted, S(param.Type), S(mappedParamType));
            }
        }
        var exactReceiver = receiver?.Type is { } recType && S(recType) is INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true } sealedRec ? sealedRec
            : receiver?.ExactClass is { } exactClass && S(exactClass) is INamedTypeSymbol exactNamed ? exactNamed : null;
        var exactImpl = exactReceiver is not null ? ExactClassImplementation(mapped, exactReceiver) : null;
        var callValue = EmitDevirtualizedOrVirtualCall(
            mapped, owner, self, callArgs, receiver?.Type, exactReceiver, exactImpl,
            isVirtual, hasThis, allowGatedNonDispatch: !baseCall && !owner.IsValueType);

        result = method.ReturnsVoid ? null : IlPush(callValue, method.ReturnType);
        if (result is { Kind: IlKind.Ref, ExactClass: null } resVal
            && mapped is { IsStatic: true, Parameters.IsEmpty: true, IsGenericMethod: false }
            && _m.ExactStaticGetterClass(mapped) is { } exactReturn)
            result = resVal with { ExactClass = exactReturn };
        return true;
    }

    private IlEntry? IlSpecialConversion(IMethodSymbol method, IMethodSymbol mapped, IlEntry arg)
    {
        var to = S(mapped.ReturnType);
        var from = S(mapped.Parameters[0].Type);
        if (TypeMapper.IsSpan(to))
        {
            if (TypeMapper.IsSpan(from)) return IlPush(IlTyped(arg, method.Parameters[0].Type), method.ReturnType);
            if (from is IArrayTypeSymbol { Rank: 1 } array)
                return IlPush(ArraySpan(IlTyped(arg, method.Parameters[0].Type), array.ElementType, writable: IsWritableSpan(to)), method.ReturnType);
            if (from.SpecialType == SpecialType.System_String)
            {
                if (arg.Constant is string lit && lit.Length <= 512)
                    return IlPush(StaticStringSpan(arg, lit), method.ReturnType);
                return IlPush(StringSpan(IlTyped(arg, method.Parameters[0].Type)), method.ReturnType);
            }
            // Span<T>/ReadOnlySpan<T>.op_Implicit(ArraySegment<T>): MemoryExtensions.AsSpan(segment) (the corelib's).
            if (method.Parameters[0].Type is INamedTypeSymbol { Name: "ArraySegment", Arity: 1 } segment
                && _m.Compilation.GetTypeByMetadataName("System.MemoryExtensions") is { } extensions
                && extensions.GetMembers("AsSpan").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsGenericMethod && m.Parameters.Length == 1
                    && m.Parameters[0].Type.OriginalDefinition is INamedTypeSymbol { Name: "ArraySegment" }) is { } asSpan
                && IlInvoke(asSpan.Construct(segment.TypeArguments[0]), null, [arg], isVirtual: false, constrained: null) is { } span)
                return IlPush(span.Value, method.ReturnType); // ReadOnlySpan<T> has Span<T>'s layout
        }
        if (IsIndexType(to) && from.SpecialType == SpecialType.System_Int32)
        {
            var value = IlTyped(arg, method.Parameters[0].Type);
            CheckNonNegative(value);
            return IlPush(value, method.ReturnType);
        }
        return null;
    }

    private static readonly Dictionary<string, (BinaryOperatorKind Kind, bool Checked)> s_ilBinaryOperators = new()
    {
        ["op_Addition"] = (BinaryOperatorKind.Add, false), ["op_CheckedAddition"] = (BinaryOperatorKind.Add, true),
        ["op_Subtraction"] = (BinaryOperatorKind.Subtract, false), ["op_CheckedSubtraction"] = (BinaryOperatorKind.Subtract, true),
        ["op_Multiply"] = (BinaryOperatorKind.Multiply, false), ["op_CheckedMultiply"] = (BinaryOperatorKind.Multiply, true),
        ["op_Division"] = (BinaryOperatorKind.Divide, false), ["op_CheckedDivision"] = (BinaryOperatorKind.Divide, true),
        ["op_Modulus"] = (BinaryOperatorKind.Remainder, false),
        ["op_BitwiseAnd"] = (BinaryOperatorKind.And, false), ["op_BitwiseOr"] = (BinaryOperatorKind.Or, false),
        ["op_ExclusiveOr"] = (BinaryOperatorKind.ExclusiveOr, false), ["op_LeftShift"] = (BinaryOperatorKind.LeftShift, false),
        ["op_RightShift"] = (BinaryOperatorKind.RightShift, false), ["op_UnsignedRightShift"] = (BinaryOperatorKind.UnsignedRightShift, false),
        ["op_Equality"] = (BinaryOperatorKind.Equals, false), ["op_Inequality"] = (BinaryOperatorKind.NotEquals, false),
        ["op_LessThan"] = (BinaryOperatorKind.LessThan, false), ["op_LessThanOrEqual"] = (BinaryOperatorKind.LessThanOrEqual, false),
        ["op_GreaterThan"] = (BinaryOperatorKind.GreaterThan, false), ["op_GreaterThanOrEqual"] = (BinaryOperatorKind.GreaterThanOrEqual, false),
    };

    private static bool IsBuiltinOperand(ITypeSymbol type) =>
        type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    /// <summary>An operator method on built-in operand types (decimal, or a primitive T after substitution); null otherwise.</summary>
    private IlEntry? IlBuiltinOperator(IMethodSymbol method, IMethodSymbol mapped, IlEntry[] args, ITypeSymbol? constrained)
    {
        if (_m.IsUserMethod(mapped) || (constrained is not null && _m.IsUserType(S(constrained)))) return null;
        var types = mapped.Parameters.Select(p => S(p.Type)).ToArray();
        // IntPtr/UIntPtr's conversion operators (IL compiled before nint, or against netstandard): their
        // pointer overloads, and their integer ones are checked — (int)IntPtr throws OverflowException on
        // 64-bit, (IntPtr)long on 32-bit; the widening ones can't fail.
        var nativeIntOperator = mapped.ContainingType.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr
            && mapped.Name is "op_Explicit" or "op_Implicit" && types.Length == 1;
        if (nativeIntOperator && (IsBuiltinOperand(types[0]) || types[0] is IPointerTypeSymbol)
            && S(mapped.ReturnType) is var target && (IsBuiltinOperand(target) || target is IPointerTypeSymbol))
        {
            var operand = IlTyped(args[0], method.Parameters[0].Type);
            var bothIntegers = operand.Type.IsInteger && T.Value(target).IsInteger;
            return IlPush(ConvertNumeric(operand, types[0], target, IlAt(), isChecked: bothIntegers), method.ReturnType);
        }
        if (!types.All(IsBuiltinOperand)) return null;
        var values = method.Parameters.Select((p, i) => IlTyped(args[i], p.Type)).ToArray();
        var name = method.Name;
        if (s_ilBinaryOperators.TryGetValue(name, out var binary) && values.Length == 2)
        {
            // IntPtr/UIntPtr + int (IntPtr.op_Addition(IntPtr, int), what `ptr + offset` compiled against netstandard calls): the offset is
            // sign-extended to the native width, as IL's own add of an int32 and a native int does.
            if (binary.Kind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract && types[0].SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr
                && types[1].SpecialType != types[0].SpecialType && types[1].IsValueType && T.Value(types[1]).IsInteger)
            {
                values[1] = ConvertNumeric(values[1], types[1], types[0], IlAt(), isChecked: false);
                types[1] = types[0];
            }
            return IlPush(Arithmetic(binary.Kind, values[0], values[1], types[0], types[1], IlAt(), binary.Checked), method.ReturnType);
        }
        if (values.Length != 1) return null;
        var (v, t) = (values[0], types[0]);
        // 1 of the operand's type: 1.0 for float/double (`x++` on T = double through IL, #425), not an integer constant.
        LLVMValueRef One() => t.SpecialType == SpecialType.System_Decimal ? Constant(1m, t)
            : v.Type.IsFloatingPoint ? LlvmContext.ConstReal(v.Type, 1) : Constant(1, t);
        LLVMValueRef? result = name switch
        {
            "op_UnaryPlus" => v,
            "op_UnaryNegation" or "op_CheckedUnaryNegation" when t.SpecialType == SpecialType.System_Decimal => DecimalNegate(v),
            "op_UnaryNegation" or "op_CheckedUnaryNegation" when v.Type.IsFloatingPoint => _b.FNeg(v),
            "op_UnaryNegation" => _b.Neg(v),
            "op_CheckedUnaryNegation" when v.Type.IsInteger => CheckedArithmetic("sub", L.ConstInt(v.Type, 0), v, TypeMapper.IsSigned(t)),
            "op_OnesComplement" or "op_LogicalNot" when v.Type.IsInteger => _b.Not(v),
            "op_Increment" or "op_CheckedIncrement" => Arithmetic(BinaryOperatorKind.Add, v, One(), t, t, IlAt(), name.Contains("Checked")),
            "op_Decrement" or "op_CheckedDecrement" => Arithmetic(BinaryOperatorKind.Subtract, v, One(), t, t, IlAt(), name.Contains("Checked")),
            "op_Implicit" or "op_Explicit" or "op_CheckedExplicit" when IsBuiltinOperand(S(mapped.ReturnType)) =>
                ConvertNumeric(v, t, S(mapped.ReturnType), IlAt(), isChecked: name == "op_CheckedExplicit"),
            _ => null,
        };
        return result is { } r ? IlPush(r, method.ReturnType) : null;
    }

    /// <summary>
    /// Whether a value type implements an interface, deciding a framework slice's struct (Guid : IEquatable&lt;its own Guid&gt;) on the real
    /// types as well: the interface the IL names carries the real type (IEquatable&lt;System.Guid&gt;).
    /// </summary>
    private bool ImplementsInterface(ITypeSymbol valueType, INamedTypeSymbol itf)
    {
        if (valueType.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, itf))) return true;
        var real = _m.CoreLib.Unmap(itf);
        return valueType.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(_m.CoreLib.Unmap(i), real));
    }

    private IlEntry IlNewObject(IMethodSymbol constructor, IlEntry[] args)
    {
        var il = _il!;
        var type = constructor.ContainingType;
        if (type.TypeKind == TypeKind.Delegate) return IlNewDelegate(type, args);
        if (TryDirectIlNewObject(constructor, type, args) is { } direct) return direct;
        var creation = new IlObjectCreationOperation(il.Syntax, constructor, IlArguments(constructor.Parameters, args));
        var value = EmitValue(creation);
        var entry = IlPush(value, type);
        return entry.Kind == IlKind.Ref ? entry with { NonNull = true, ExactClass = type.TypeKind == TypeKind.Class ? type : null } : entry;
    }

    /// <summary>Fast path for `newobj` on ordinary user/corelib/IL classes, bypassing synthetic IlObjectCreationOperation wrappers.</summary>
    private IlEntry? TryDirectIlNewObject(IMethodSymbol constructor, INamedTypeSymbol type, IlEntry[] args)
    {
        if (type.IsValueType || type.TypeKind != TypeKind.Class || type.SpecialType != SpecialType.None) return null;
        if (type.Name is "EventArgs" or "Thread" or "Lock" or "ManualResetEvent" or "AutoResetEvent" or "Mutex" or "Semaphore" or "EventWaitHandle")
            return null;
        if (S(type) is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, SpecialType: SpecialType.None } mappedType) return null;
        if (!_m.IsUserType(mappedType) || _m.IsLibraryException(mappedType)) return null;
        var mappedCtor = S(constructor);
        if (!_m.IsUserMethod(mappedCtor) || constructor.Parameters.Length != mappedCtor.Parameters.Length) return null;
        if (type.IsGenericType && IsProgramMethod(_method)) _m.NoteProgramInstantiation(_subst.Apply(type));
        var layout = _m.GetLayout(mappedType);
        var obj = SharedHandleOf(SharedHandle.Alloc, mappedType) is { } sharedMt
            ? CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], sharedMt, L.ConstInt(L.I64, (long)layout.InstanceSize))
            : Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        var callArgs = new LLVMValueRef[1 + mappedCtor.Parameters.Length];
        callArgs[0] = obj;
        for (var i = 0; i < constructor.Parameters.Length; i++)
        {
            var param = constructor.Parameters[i];
            var arg = args[i];
            if (param.RefKind != RefKind.None)
            {
                if (arg.Kind is not (IlKind.ByRef or IlKind.Pointer or IlKind.NativeInt))
                    throw new IlException($"by-ref argument '{param.Name}' passed a {arg.Kind} value");
                callArgs[1 + i] = IlAddress(arg);
            }
            else
            {
                var emitted = IlTyped(arg, param.Type);
                var mappedParamType = mappedCtor.Parameters[i].Type;
                callArgs[1 + i] = ReferenceEquals(param.Type, mappedParamType)
                    ? emitted
                    : Coerce(emitted, S(param.Type), S(mappedParamType));
            }
        }
        DirectCall(mappedCtor, callArgs);
        return new IlEntry(IlKind.Ref, obj, type) { NonNull = true, ExactClass = type };
    }

    /// <summary>`ldftn M` / `ldvirtftn M` + `newobj D::.ctor(object, native int)`: a delegate bound to M.</summary>
    private IlEntry IlNewDelegate(INamedTypeSymbol delegateType, IlEntry[] args)
    {
        var il = _il!;
        if (args.Length != 2 || args[1] is not { Kind: IlKind.MethodPtr, Symbol: IMethodSymbol method } pointer)
            throw new IlException($"delegate '{delegateType}' constructed from a function pointer that is not an ldftn/ldvirtftn result");
        var target = args[0];
        IOperation? instance = null;
        if (method.IsStatic)
        {
            // A static method closed over its first argument (`Func<int> f = s.ExtensionMethod`): a reference
            // first parameter takes the target as it is (FunctionCodeGen.Closures.cs); others need a thunk.
            if (!(target.Kind == IlKind.Ref && target.Type is null))
            {
                if (method.Parameters is not [{ RefKind: RefKind.None } first, ..] || !S(first.Type).IsReferenceType)
                    throw new IlException($"delegate to static method '{method}' closed over its first argument");
                instance = IlOperand(target, first.Type);
            }
        }
        else instance = IlOperand(target, target.Type is { } t && S(t).IsReferenceType ? t : method.ContainingType);
        var reference = new IlMethodReferenceOperation(il.Syntax, method, instance, isVirtual: pointer.Target is not null, constrainedTo: pointer.ConstrainedTo);
        return new IlEntry(IlKind.Ref, EmitValue(new IlDelegateCreationOperation(il.Syntax, delegateType, reference)), delegateType) { NonNull = true };
    }

    /// <summary>`call .ctor` on an existing object/struct: base/this constructor chaining, or in-place struct construction.</summary>
    private void IlConstructorCall(IMethodSymbol constructor, IlEntry receiver, IlEntry[] args)
    {
        var il = _il!;
        var type = constructor.ContainingType;
        if (type.SpecialType == SpecialType.System_Object) return; // object's constructor does nothing
        var st = S(type);
        if (type.IsValueType && !_m.IsUserType(st))
        {
            // A library struct initialized in place (`ldloca s; ...; call instance void Span<T>::.ctor(...)`).
            var value = EmitValue(new IlObjectCreationOperation(il.Syntax, constructor, IlArguments(constructor.Parameters, args)));
            StoreValue(ToStorage(value, st), IlAddress(receiver));
            return;
        }
        var instance = IlReceiver(constructor, receiver, null, baseCall: false);
        EmitValue(new IlInvocationOperation(il.Syntax, constructor, instance, isVirtual: false, IlArguments(constructor.Parameters, args), null));
    }

    /// <summary>
    /// Type.GetTypeCode of a type known at compile time, as the run time's (corelib Reflection/Members.cs GetTypeCode) and .NET's: an enum's is its
    /// underlying type's, a primitive's its own, DateTime/Decimal/String theirs, any other value type Object. Null (the run-time call) for a type
    /// parameter and for reference types other than string: DBNull has a TypeCode of its own and is a corelib shadow here, so its symbol does not
    /// say System.DBNull.
    /// </summary>
    internal static TypeCode? IlKnownTypeCode(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol) return null;
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }) type = underlying;
        return type.SpecialType switch
        {
            SpecialType.System_Boolean => TypeCode.Boolean,
            SpecialType.System_Char => TypeCode.Char,
            SpecialType.System_SByte => TypeCode.SByte,
            SpecialType.System_Byte => TypeCode.Byte,
            SpecialType.System_Int16 => TypeCode.Int16,
            SpecialType.System_UInt16 => TypeCode.UInt16,
            SpecialType.System_Int32 => TypeCode.Int32,
            SpecialType.System_UInt32 => TypeCode.UInt32,
            SpecialType.System_Int64 => TypeCode.Int64,
            SpecialType.System_UInt64 => TypeCode.UInt64,
            SpecialType.System_Single => TypeCode.Single,
            SpecialType.System_Double => TypeCode.Double,
            SpecialType.System_Decimal => TypeCode.Decimal,
            SpecialType.System_DateTime => TypeCode.DateTime,
            SpecialType.System_String => TypeCode.String,
            _ => type.IsValueType ? TypeCode.Object : null,
        };
    }

    private static bool IsUpstreamSystem(INamespaceSymbol? ns) =>
        ns is { Name: "System", ContainingNamespace: { Name: "Upstream", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } } };

    private LLVMValueRef StaticStringFirstChar(IlEntry arg, string lit)
    {
        var staticStr = _m.StringLiteral(lit);
        var getter = _m.StringPoolGetterFn;
        if (!getter.IsNull && !arg.Value.IsNull
            && Native.LLVMIsAInstruction(arg.Value).Handle != 0
            && Native.LLVMGetInstructionOpcode(arg.Value) == LLVMOpcode.Call
            && Native.LLVMGetCalledValue(arg.Value) == getter
            && !_eraseIfUnused.Contains(arg.Value))
            _eraseIfUnused.Add(arg.Value);
        return StringFirstChar(staticStr);
    }

    private LLVMValueRef StaticStringSpan(IlEntry arg, string lit) =>
        MakeSpan(StaticStringFirstChar(arg, lit), L.ConstInt(L.I32, lit.Length));

    /// <summary>Calls whose meaning is an IL idiom rather than a library member (ldtoken consumers...); null if not one.</summary>
    private IlEntry? IlSpecialCall(IMethodSymbol method, IlEntry? receiver, IlEntry[] args)
    {
        var owner = method.ContainingType;
        var ownerShortName = owner.Name;
        if (method.Name == "AsSpan" && receiver is null && args.Length == 1
            && args[0].Constant is string asSpanLit && asSpanLit.Length <= 512
            && ((ownerShortName == "MemoryExtensions" && owner.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
                || (ownerShortName == "MemoryExtensionsInterfaceMembers" && IsUpstreamSystem(owner.ContainingNamespace)))
            && S(method.Parameters[0].Type).SpecialType == SpecialType.System_String
            && TypeMapper.IsSpan(S(method.ReturnType)))
            return IlPush(StaticStringSpan(args[0], asSpanLit), method.ReturnType);
        if (ownerShortName == "StringInterfaceMembers" && method.Name == "GetRawStringData" && receiver is null && args.Length == 1
            && args[0].Constant is string rawLit && rawLit.Length <= 512
            && IsUpstreamSystem(owner.ContainingNamespace)
            && S(method.Parameters[0].Type).SpecialType == SpecialType.System_String
            && (method.ReturnsByRef || method.ReturnsByRefReadonly)
            && S(method.ReturnType).SpecialType == SpecialType.System_Char)
            return new IlEntry(IlKind.ByRef, StaticStringFirstChar(args[0], rawLit), S(method.ReturnType));
        if (method.Name == "CreateInstanceForAnotherGenericParameter" && IlCreateInstanceForAnotherGenericParameter(method, args) is { } created) return created;
        if (ownerShortName == "Unsafe" && owner.ContainingNamespace is { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            && IlUnsafeCall(method, args) is { } unsafeResult) return unsafeResult;
        if (ownerShortName == "AsyncHelpers" && owner.ContainingNamespace is { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            && IlRuntimeAsyncCall(method, args) is { } awaited) return awaited;
        // EventSource.IsEnabled() with event sources turned off: false, without the call (preserving receiver null check).
        if (receiver is { } esReceiver && DisabledEventSourceIsEnabled(method) is { } disabled)
        {
            if (!esReceiver.NonNull) NullCheck(IlRef(esReceiver));
            return I4(disabled ? 1 : 0) with { Constant = disabled ? 1 : 0 };
        }
        if (args.Length == 0 && receiver is null && FeatureSwitchValue(method) is { } feature)
        {
            // A guard whose value is fixed but whose getter still checks something (QUIC: stops the program where
            // MsQuic is installed, corelib/Net/Quic.cs): it is called, and its constant result folds the branches.
            if (IsCheckedFeatureGuard(method)) EmitValue(new IlInvocationOperation(_il!.Syntax, method, null, isVirtual: false, [], null));
            else _m.NoteReflectionDataAllMethod(S(method));
            return I4(feature ? 1 : 0) with { Constant = feature ? 1 : 0 };
        }
        if (args.Length == 0 && receiver is null && (_m.SubstitutedIntStub(method) ?? TargetIntFeatureSwitch(method, _m.Types) ?? _m.ConstantIntFeatureSwitch(method)) is { } intFeature)
        {
            _m.NoteReflectionDataAllMethod(S(method));
            return I4Value(L.ConstInt(L.I32, intFeature), S(method.ReturnType)) with { Constant = intFeature };
        }
        if (args.Length == 0 && receiver is null && _m.TryGetSubstitutedMethodStub(method, out var substVal, out var hasSubstVal))
        {
            if (method.ReturnsVoid) return new IlEntry(IlKind.Token, default, null);
            var retType = S(method.ReturnType);
            return IlPush(hasSubstVal && substVal is not null ? Constant(substVal, retType) : LlvmContext.Null(T.Value(retType)), method.ReturnType);
        }
        if (receiver is null && IlTargetPlatformCallConstant(method, args) is { } platformConst)
            return I4(platformConst ? 1 : 0) with { Constant = platformConst ? 1 : 0 };
        // Vector<T>.Count: framework IL reads it next to its Vector.IsHardwareAccelerated test. Matches VectorWidthBits
        // (16 bytes default, 32 bytes on explicit AVX2/AVX-512 x86-64 targets, FunctionCodeGen.Simd.cs).
        if (method is { Name: "get_Count", Parameters.IsEmpty: true } && receiver is null
            && owner is { Name: "Vector", Arity: 1, ContainingNamespace: { Name: "Numerics", ContainingNamespace.Name: "System" } })
        {
            int count = (VectorWidthBits / 8) / Math.Max(1, (int)_m.Types.Target.SizeOf(T.Storage(S(owner.TypeArguments[0]))));
            return I4(count) with { Constant = count };
        }
        // Vector<T>.IsSupported: framework IL tests it in the same condition as Vector.IsHardwareAccelerated, and lowering the
        // method needs the getter to fold. True for the numeric primitives, as in .NET.
        if (method is { Name: "get_IsSupported", Parameters.IsEmpty: true } && receiver is null
            && owner is { Name: "Vector", Arity: 1, ContainingNamespace: { Name: "Numerics", ContainingNamespace.Name: "System" } })
        {
            bool supported = S(owner.TypeArguments[0]).SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16
                or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64
                or SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Single
                or SpecialType.System_Double;
            return I4(supported ? 1 : 0) with { Constant = supported ? 1 : 0 };
        }
        // Type.GetTypeCode(typeof(X)) for a known X: a constant, as ILCompiler folds it. ConcurrentDictionary's IsWriteAtomic switches on it
        // for TValue; as a call it reached the run-time reflection tables, and through them every boxed BCL value's formatting (+240 KB, #399).
        if (method is { Name: "GetTypeCode", Parameters.Length: 1 } && receiver is null
            && owner is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            && args[0] is { Kind: IlKind.Ref, Symbol: ITypeSymbol typeofArgument } && IlKnownTypeCode(S(typeofArgument)) is { } typeCode)
            return I4((int)typeCode) with { Constant = (int)typeCode };
        // `fixed (char* p = s)`: a reference to the first char (the terminator of an empty string), as in .NET;
        // the compiler tests for null before the call.
        // Span<T>/ReadOnlySpan<T>.GetPinnableReference (`fixed (T* p = span)`): the data pointer, or a null
        // reference for an empty span, as in .NET.
        if (method.Name == "GetPinnableReference" && args.Length == 0 && receiver is { } spanReceiver
            && S(owner) is INamedTypeSymbol pinnedSpan && TypeMapper.IsSpan(pinnedSpan) && !TypeMapper.IsMemory(pinnedSpan))
        {
            var span = spanReceiver.Kind is IlKind.ByRef or IlKind.Pointer ? LoadValue(IlAddress(spanReceiver), pinnedSpan) : IlTyped(spanReceiver, owner);
            var empty = _b.ICmp(LLVMIntPredicate.EQ, SpanLength(span), L.ConstInt(L.I32, 0));
            return new IlEntry(IlKind.ByRef, _b.Select(empty, LlvmContext.Null(L.Ptr), SpanPointer(span)), pinnedSpan.TypeArguments[0]);
        }
        if (owner.SpecialType == SpecialType.System_String && method.Name == "GetPinnableReference" && receiver is { } text && args.Length == 0)
        {
            var s = IlRef(text);
            NullCheck(s);
            return new IlEntry(IlKind.ByRef, _b.InBoundsGep(L.I8, s, [L.ConstInt(L.I64, (long)T.PointerSize + 4)]), _m.Compilation.GetSpecialType(SpecialType.System_Char));
        }
        if (ownerShortName is "Enum" or "Type" or "IntrospectionExtensions" or "Delegate" or "MethodBase"
            or "FieldInfo" or "RuntimeHelpers" or "<PrivateImplementationDetails>" or "MemoryMarshal" or "Nullable")
        {
            var handled = new IlEntry(IlKind.Token, default, null);
            var ownerNs = owner.ContainingType is null ? ownerShortName switch
            {
                "Enum" or "Type" or "Delegate" or "Nullable" when ModuleCodeGen.IsInNamespace(owner, "System") => "System",
                "IntrospectionExtensions" or "MethodBase" or "FieldInfo" when ModuleCodeGen.IsInNamespace(owner, "System.Reflection") => "System.Reflection",
                "RuntimeHelpers" when ModuleCodeGen.IsInNamespace(owner, "System.Runtime.CompilerServices") => "System.Runtime.CompilerServices",
                "MemoryMarshal" when ModuleCodeGen.IsInNamespace(owner, "System.Runtime.InteropServices") => "System.Runtime.InteropServices",
                "<PrivateImplementationDetails>" when owner.ContainingNamespace.IsGlobalNamespace => "",
                _ => null,
            } : null;
            if (ownerNs is not null)
            switch (ownerShortName, method.Name)
        {
            // `x.HasFlag(y)` compiles to two boxes: test the enum values (the JIT doesn't allocate either).
            case ("Enum", "HasFlag") when receiver is { Unboxed: { Type: INamedTypeSymbol { TypeKind: TypeKind.Enum } e } value }
                && args is [{ Unboxed: { Type: { } flagType } flag }] && SymbolEqualityComparer.Default.Equals(e, flagType):
            {
                var (v, f) = (IlTyped(value, e), IlTyped(flag, e));
                return IlPush(_b.ICmp(LLVMIntPredicate.EQ, _b.BinOp(LLVMOpcode.And, v, f), f), Special(SpecialType.System_Boolean));
            }
            // `typeof(A) == typeof(B)` guarding a branch folded at compile time (IlTypeEqualityConstant): neither Type object is
            // materialized, so a struct named only there does not get the method table (and the slots) its boxes would carry (#420).
            case ("Type", "GetTypeFromHandle") when args is [{ Kind: IlKind.Token, Symbol: ITypeSymbol }] && IlTypeofFoldedAt(_ilIndex):
                return new IlEntry(IlKind.Ref, LlvmContext.Null(L.Ptr), method.ReturnType);
            case ("Type", "op_Equality" or "op_Inequality") when _il?.CurrentBlock is { } current && IlTypeEqualityConstant(current, _ilIndex, method) is { } equal
                && IlTypeofFoldedAt(_ilIndex - 1):
                return I4(equal ? 1 : 0);
            case ("Type", "get_IsValueType" or "get_IsEnum") when _il?.CurrentBlock is { } current && IlTypeQueryConstant(current, _ilIndex, method) is { } queryResult
                && IlTypeofFoldedAt(_ilIndex - 1):
                return I4(queryResult ? 1 : 0);
            case ("Type", "GetTypeFromHandle") when args is [{ Kind: IlKind.Token, Symbol: ITypeSymbol type }]:
            {
                var st = S(type);
                var canon = _m.IsCanonDependent(st);
                // Exact reflection consumers and intrinsics guard against canonical markers themselves; keeping Symbol lets DAM tracking see typeof(T).
                // CanonClassInitType carries a canonical generic named type (not bare __Canon) through Type.TypeHandle to RuntimeHelpers.RunClassConstructor.
                return new IlEntry(IlKind.Ref, TypeObject(st, IlAt()), method.ReturnType)
                {
                    NonNull = true,
                    Symbol = st,
                    TypeSources = [MakeDirectTypeExpr(st)],
                    CanonClassInitType = canon && st is INamedTypeSymbol cn && !_m.SharedGenericsInfo.IsMarker(cn) ? cn : null,
                };
            }
            // typeof(X).GetTypeInfo() is the Type object itself: X stays known for the reflection that follows.
            case ("IntrospectionExtensions", "GetTypeInfo") when args is [{ Kind: IlKind.Ref, NonNull: true } typeObject]
                && (typeObject.Symbol is ITypeSymbol || typeObject.FromLocal is not null || typeObject.CandidateTypes is not null || typeObject.TypeSources is not null):
                return new IlEntry(IlKind.Ref, IlRef(typeObject), method.ReturnType)
                {
                    NonNull = true,
                    Symbol = typeObject.Symbol,
                    FromLocal = typeObject.FromLocal,
                    CandidateTypes = typeObject.CandidateTypes,
                    TypeSources = typeObject.TypeSources ?? (typeObject.Symbol is ITypeSymbol knownTypeInfo ? [MakeDirectTypeExpr(knownTypeInfo)] : null),
                    CanonClassInitType = typeObject.CanonClassInitType,
                };
            // `d.Target as SomeDelegate` (System.Linq.Expressions' CallInstruction.TryGetLightLambdaTarget): csharpc's
            // closure objects aren't .NET's display classes (Delegate.Target refuses them), but neither is a
            // delegate, so a test for a delegate type answers the same with the raw target.
            case ("Delegate", "get_Target") when receiver is { } delRec && _ilIndex + 1 < IlBody.Instructions.Length
                && IlBody.Instructions[_ilIndex + 1] is { OpCode: ILOpCode.Isinst } next
                && S(ResolveIlType(next.Token)) is INamedTypeSymbol { TypeKind: TypeKind.Delegate }:
                return new IlEntry(IlKind.Ref, LastDelegateField(IlRef(delRec), 1), method.ReturnType);
            // methodof / fieldof (expression trees compiled by csc): the member's standalone reflection record
            // (ModuleCodeGen.MemberRecords.cs). The RuntimeTypeHandle overloads name the declaring generic
            // instantiation, which substitution has already applied.
            case ("MethodBase", "GetMethodFromHandle") when args is [{ Kind: IlKind.Token, Symbol: IMethodSymbol tokenMethod }, ..]:
            {
                var subTokenMethod = Substitution.Apply(tokenMethod);
                if (subTokenMethod.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
                    && subTokenMethod.AssociatedSymbol is IPropertySymbol tokenProp && tokenProp.ContainingType is { } tokenPropOwner
                    && !TypeSubstitution.IsOpen(tokenPropOwner) && !_m.IsCanonDependent(tokenPropOwner))
                {
                    var propPublic = tokenProp.GetMethod?.DeclaredAccessibility == Accessibility.Public
                        || tokenProp.SetMethod?.DeclaredAccessibility == Accessibility.Public;
                    _m.MarkDynamicallyAccessed(tokenPropOwner, propPublic ? ModuleCodeGen.DamPublicProperties : ModuleCodeGen.DamNonPublicProperties, tokenProp.MetadataName);
                }
                return new IlEntry(IlKind.Ref, EmitMethodRecordBase(subTokenMethod), method.ReturnType) { NonNull = true };
            }
            case ("FieldInfo", "GetFieldFromHandle") when args is [{ Kind: IlKind.Token, Symbol: IFieldSymbol tokenField }, ..]:
            {
                var field = Substitution.Apply(tokenField);
                var record = _b.Cast(LLVMOpcode.PtrToInt, _m.FieldRecordGlobal(field), T.NativeInt);
                return new IlEntry(IlKind.Ref, CallCoreLib("MemberRecords", "Field", record), method.ReturnType) { NonNull = true };
            }
            // typeof(T).IsValueType after monomorphization (ImmutableExtensions.IsValueType<T>(), generic fast paths).
            // typeof(X).TypeHandle: the handle keeps X known, for RuntimeHelpers.RunClassConstructor next.
            case ("Type", "get_TypeHandle") when receiver is { Kind: IlKind.Ref, Symbol: ITypeSymbol handled0 } recH0 && handled0 is not ITypeParameterSymbol && !_m.IsCanonDependent(S(handled0)):
                return IlPush(CallCoreLib("TypeHandles", "HandleOf", IlRef(recH0)), method.ReturnType) with { Symbol = S(handled0) };
            case ("Type", "get_TypeHandle") when receiver is { Kind: IlKind.Ref, CanonClassInitType: INamedTypeSymbol canonHandled } recCanon:
                return IlPush(CallCoreLib("TypeHandles", "HandleOf", IlRef(recCanon)), method.ReturnType) with { CanonClassInitType = canonHandled };
            case ("RuntimeHelpers", "RunClassConstructor") when args is [{ Kind: IlKind.Value, Symbol: INamedTypeSymbol cctorOfHandle }] && !_m.IsCanonDependent(S(cctorOfHandle)):
                EnsureClassInitialized(cctorOfHandle);
                return handled;
            case ("RuntimeHelpers", "RunClassConstructor") when args is [{ Kind: IlKind.Value, CanonClassInitType: INamedTypeSymbol canonCctor }]:
                EnsureClassInitialized(canonCctor);
                return handled;
            case ("Type", "get_IsValueType") when receiver is { Symbol: ITypeSymbol known } && known is not ITypeParameterSymbol && !_m.IsCanonDependent(S(known)):
                return I4(known.IsValueType ? 1 : 0);
            // RuntimeHelpers.RunClassConstructor(typeof(X).TypeHandle): X's static initialization, now.
            case ("RuntimeHelpers", "RunClassConstructor") when args is [{ Kind: IlKind.Token, Symbol: ITypeSymbol cctorType }]
                && S(cctorType) is var cctorSub && !_m.SharedGenericsInfo.IsMarker(cctorSub):
                if (cctorSub is INamedTypeSymbol cctorNamed) EnsureClassInitialized(cctorNamed);
                return handled;
            case ("RuntimeHelpers", "RunClassConstructor") when args.Length == 1:
                EmitRunClassConstructorHandle(IlTyped(args[0], method.Parameters[0].Type));
                return handled;
            case ("RuntimeHelpers", "Box") when args is [_, { Symbol: ITypeSymbol boxedSymbol }]:
                if (S(boxedSymbol) is { } boxedSub && !_m.IsCanonDependent(boxedSub))
                    _m.NoteStructBoxed(boxedSub);
                break;
            case ("RuntimeHelpers", "InitializeArray") when args is [var array, { Kind: IlKind.Token, Symbol: IFieldSymbol field }]:
            {
                var data = IlRvaData(field) ?? throw new IlException($"InitializeArray from field '{field}' without RVA data");
                var target = IlRef(array);
                NullCheck(target);
                // Rectangular arrays (`double[,] m = { { ... } }`) keep their bounds between the length and the data.
                var elements = array.Type is { } arrayType && S(arrayType) is IArrayTypeSymbol known
                    ? ArrayDataStart(target, known)
                    : throw new IlException("InitializeArray on a value not known to be an array");
                var copy = _m.Intrinsic("llvm.memcpy.p0.p0.i64", L.Void, L.Ptr, L.Ptr, L.I64, L.I1);
                _b.Call(copy.Type, copy.Fn, [elements, data.Global, L.ConstInt(L.I64, data.Size), L.False]);
                return handled;
            }
            case ("RuntimeHelpers", "CreateSpan") when args is [{ Kind: IlKind.Token, Symbol: IFieldSymbol field }]:
            {
                var data = IlRvaData(field) ?? throw new IlException($"CreateSpan from field '{field}' without RVA data");
                var element = S(method.TypeArguments[0]);
                var length = data.Size / (int)T.Target.SizeOf(T.Storage(element));
                var spanType = method.ReturnType;
                var span = LlvmContext.Null(T.Value(S(spanType)));
                span = _b.InsertValue(span, data.Global, 0);
                span = _b.InsertValue(span, L.ConstInt(L.I32, length), 1);
                return IlPush(span, spanType);
            }
            // The compiler's inline-array helpers (Unsafe.As/Add over the buffer) for `params` spans.
            case ("<PrivateImplementationDetails>", var name) when name.StartsWith("InlineArray", StringComparison.Ordinal)
                                                                     && method.TypeArguments.Length == 2 && args.Length is 1 or 2:
            {
                var element = S(method.TypeArguments[1]);
                var buffer = IlAddress(args[0]);
                switch (name)
                {
                    case "InlineArrayElementRef" or "InlineArrayElementRefReadOnly" when args.Length == 2:
                        return new IlEntry(IlKind.ByRef, _b.InBoundsGep(T.Storage(element), buffer, [IlToI64(args[1], signed: true)]), method.TypeArguments[1]);
                    case "InlineArrayFirstElementRef" or "InlineArrayFirstElementRefReadOnly" when args.Length == 1:
                        return new IlEntry(IlKind.ByRef, buffer, method.TypeArguments[1]);
                    case "InlineArrayAsSpan" or "InlineArrayAsReadOnlySpan" when args.Length == 2:
                    {
                        var span = LlvmContext.Null(T.Value(S(method.ReturnType)));
                        span = _b.InsertValue(span, buffer, 0);
                        span = _b.InsertValue(span, _b.Cast(LLVMOpcode.Trunc, IlToI64(args[1], signed: true), L.I32), 1);
                        return IlPush(span, method.ReturnType);
                    }
                }
                break;
            }
            case ("RuntimeHelpers", "EnsureSufficientExecutionStack") when args.Length == 0:
                return handled;
            // `fixed (char* p = s)` as older compilers emit it: the string's address plus this offset
            // (csrt_String: { mt, int32 length, chars }, the same layout as .NET's string).
            case ("RuntimeHelpers", "get_OffsetToStringData") when args.Length == 0:
                return I4((int)T.PointerSize + 4);
            // A reference to a span's first element (or where it would be: the span's pointer, as in .NET).
            case ("MemoryMarshal", "GetReference") when args.Length == 1 && method.TypeArguments.Length == 1:
                return new IlEntry(IlKind.ByRef, SpanPointer(IlTyped(args[0], method.Parameters[0].Type)), method.TypeArguments[0]);
            case ("Nullable", "GetValueRefOrDefaultRef") when args.Length == 1 && method.TypeArguments.Length == 1:
            {
                var nullableType = S(method.Parameters[0].Type);
                return new IlEntry(IlKind.ByRef, _b.StructGep(T.Value(nullableType), IlRef(args[0]), 1), method.TypeArguments[0]);
            }
            case ("MemoryMarshal", "GetArrayDataReference")
                when args.Length == 1 && method.TypeArguments.Length == 1 && method.Parameters[0].Type is IArrayTypeSymbol:
            {
                var array = IlRef(args[0]);
                NullCheck(array);
                return new IlEntry(IlKind.ByRef, _b.InBoundsGep(L.I8, array, [L.ConstInt(L.I64, (long)T.Target.OffsetOf(T.ArrayHeader(L.I8), 2))]), method.TypeArguments[0]); // { mt, i64 length, data }
            }
            case ("MemoryMarshal", "GetArrayDataReference") when args.Length == 1 && method.TypeArguments.Length == 0: // Array of any rank
            {
                var array = IlRef(args[0]);
                NullCheck(array);
                return new IlEntry(IlKind.ByRef, CallRuntime("csrt_array_data", L.Ptr, [L.Ptr], array), Special(SpecialType.System_Byte));
            }
            case ("RuntimeHelpers", "IsReferenceOrContainsReferences") when method.TypeArguments.Length == 1:
                return I4(Optimizations.IsReferenceOrContainsReferences(S(method.TypeArguments[0])) ? 1 : 0);
            }
        }
        for (var i = 0; i < args.Length; i++)
            // A type token for a RuntimeTypeHandle parameter (RuntimeHelpers.RunClassConstructor(typeof(X).TypeHandle)) becomes the handle (IlTyped).
            if (args[i].Kind == IlKind.Token && !(args[i].Symbol is ITypeSymbol && method.Parameters[i].Type.Name == "RuntimeTypeHandle"))
                throw new IlException($"ldtoken result passed to '{method}'");
        return null;
    }
}
