using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// System.Index / System.Range (`^1`, `1..^1`). Index uses .NET's own encoding — a single int,
/// `n` from the start or `~n` from the end — and Range is { Index start, Index end }. Indexing
/// arrays, spans and strings with them resolves against the length (docs/03-lowering.md#ranges).
/// </summary>
public sealed partial class FunctionCodeGen
{
    private LLVMTypeRef RangeType => L.Struct(L.I32, L.I32);

    private static bool IsIndexType(ITypeSymbol? type) => TypeMapper.IsSystemStruct(type, "Index");
    private static bool IsRangeType(ITypeSymbol? type) => TypeMapper.IsSystemStruct(type, "Range");

    private void CheckNonNegative(LLVMValueRef value) =>
        ThrowLibraryExceptionIf(_b.ICmp(LLVMIntPredicate.SLT, value, L.ConstInt(value.Type, 0)),
            "System.ArgumentOutOfRangeException", "Non-negative number required. (Parameter 'value')");

    /// <summary>`int → Index` (Index.FromStart).</summary>
    private LLVMValueRef? TryIndexConversion(IConversionOperation c)
    {
        if (!IsIndexType(c.Type) || c.Operand.Type is not { SpecialType: SpecialType.System_Int32 }) return null;
        var value = EmitValue(c.Operand);
        CheckNonNegative(value);
        return value;
    }

    /// <summary>new Index(value, fromEnd): .NET's non-negative check, then n or ~n.</summary>
    internal LLVMValueRef MakeIndex(LLVMValueRef value, LLVMValueRef fromEnd)
    {
        CheckNonNegative(value);
        return _b.Select(fromEnd, _b.Not(value), value);
    }

    /// <summary>Index.ToString(): the value, "^value" from the end (n is stored as ~n).</summary>
    internal LLVMValueRef FormatIndex(LLVMValueRef index, IOperation at)
    {
        var fromEnd = _b.ICmp(LLVMIntPredicate.SLT, index, L.ConstInt(L.I32, 0));
        var value = _b.Select(fromEnd, _b.Not(index), index);
        var digits = FormatValue(value, _m.Compilation.GetSpecialType(SpecialType.System_Int32), at);
        return ConcatStrings(_b.Select(fromEnd, _m.StringLiteral("^"), _m.StringLiteral("")), digits);
    }

    /// <summary>`^n` (Index.FromEnd) = ~n.</summary>
    private LLVMValueRef EmitHat(IUnaryOperation op)
    {
        var value = Coerce(EmitValue(op.Operand), op.Operand.Type, _m.Compilation.GetSpecialType(SpecialType.System_Int32));
        CheckNonNegative(value);
        return _b.Not(value);
    }

    private LLVMValueRef EmitRange(IRangeOperation op)
    {
        var start = op.LeftOperand is { } l ? EmitValue(l) : L.ConstInt(L.I32, 0);
        var end = op.RightOperand is { } r ? EmitValue(r) : L.ConstInt(L.I32, -1); // ^0
        return MakeRange(start, end);
    }

    internal LLVMValueRef MakeRange(LLVMValueRef start, LLVMValueRef end) =>
        _b.InsertValue(_b.InsertValue(LlvmContext.Null(RangeType), start, 0), end, 1);

    /// <summary>Index → offset for a sequence of <paramref name="length"/> (i32): from-end n is length - n.</summary>
    private LLVMValueRef ResolveIndex(LLVMValueRef index, LLVMValueRef length)
    {
        var fromEnd = _b.ICmp(LLVMIntPredicate.SLT, index, L.ConstInt(L.I32, 0));
        var offset = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Add, length, index), L.ConstInt(L.I32, 1)); // length - ~index
        return _b.Select(fromEnd, offset, index);
    }

    /// <summary>Range → (start, count), with .NET's ArgumentOutOfRange check.</summary>
    /// <param name="parameterName">Range.GetOffsetAndLength reports "(Parameter 'length')" (arrays, GetSubArray);
    /// Span.Slice reports no parameter.</param>
    internal (LLVMValueRef Start, LLVMValueRef Count) ResolveRange(LLVMValueRef range, LLVMValueRef length, string? parameterName = null)
    {
        var (start, count) = UncheckedRange(range, length);
        var end = _b.BinOp(LLVMOpcode.Add, start, count);
        var bad = _b.BinOp(LLVMOpcode.Or, _b.ICmp(LLVMIntPredicate.UGT, end, length), _b.ICmp(LLVMIntPredicate.UGT, start, end));
        ThrowLibraryExceptionIf(bad, "System.ArgumentOutOfRangeException",
            "Specified argument was out of the range of valid values." + (parameterName is null ? "" : $" (Parameter '{parameterName}')"));
        return (start, count);
    }

    /// <summary>Range → (start, end - start) with no validation: the consumer checks (string.Substring).</summary>
    private (LLVMValueRef Start, LLVMValueRef Count) UncheckedRange(LLVMValueRef range, LLVMValueRef length)
    {
        var start = ResolveIndex(_b.ExtractValue(range, 0), length);
        var end = ResolveIndex(_b.ExtractValue(range, 1), length);
        return (start, _b.BinOp(LLVMOpcode.Sub, end, start));
    }

    private LLVMValueRef StringLength(LLVMValueRef str)
    {
        NullCheck(str);
        return LoadStringLength(str);
    }

    /// <summary>`s[^1]`, `s[1..^1]` on spans and strings (Roslyn's "implicit Index/Range indexer").</summary>
    private LLVMValueRef EmitImplicitIndexer(IImplicitIndexerReferenceOperation op)
    {
        var instanceType = TypeOf(op.Instance);
        var argType = TypeOf(op.Argument);
        if (TypeMapper.IsSpan(instanceType) && IsIndexType(argType))
            return LoadValue(ImplicitIndexerAddress(op), TypeOf(op)!);
        if (TypeMapper.IsSpan(instanceType) && IsRangeType(argType))
        {
            var span = EmitValue(op.Instance);
            var (start, count) = ResolveRange(EmitValue(op.Argument), SpanLength(span));
            var element = SpanElement(instanceType!);
            return MakeSpan(_b.InBoundsGep(T.Storage(element), SpanPointer(span), [_b.Cast(LLVMOpcode.ZExt, start, L.I64)]), count);
        }
        if (instanceType?.SpecialType == SpecialType.System_String)
        {
            var str = EmitValue(op.Instance);
            var length = StringLength(str);
            if (IsIndexType(argType))
                return StringCharAt(str, ResolveIndex(EmitValue(op.Argument), length));
            // Roslyn lowers s[a..b] to s.Substring(a, b - a): Substring's own checks and messages apply.
            var (start, count) = UncheckedRange(EmitValue(op.Argument), length);
            return CallRuntime("csrt_string_substring", L.Ptr, [L.Ptr, L.I32, L.I32], str, start, count);
        }
        // Pattern-based: any compiled type (user types, corelib shadows like List<T>, interfaces like IList<T>)
        // with Count/Length plus this[int] (for Index) or Slice(int, int) (for Range).
        if (TypeOf(op.Instance) is INamedTypeSymbol owner && (owner.TypeKind == TypeKind.Interface || _m.IsUserType(owner))
            && op.LengthSymbol is IPropertySymbol lengthProperty)
        {
            var lengthGetter = S(lengthProperty).GetMethod!;
            var self = Receiver(op.Instance, lengthGetter);
            var argument = EmitValue(op.Argument);
            if (owner.IsReferenceType) NullCheck(self);
            var length = CallImplicitMember(lengthGetter, owner, self);
            switch (op.IndexerSymbol)
            {
                case IPropertySymbol indexer when IsIndexType(argType):
                {
                    var getter = GetterOf(S(indexer)) ?? throw CompileError.Unsupported($"reading set-only indexer on '{owner}'", op);
                    var element = CallImplicitMember(getter, owner, self, ResolveIndex(argument, length));
                    // `ref T this[int]` (ValueListBuilder, user buffers) returns the element's address.
                    return indexer.RefKind != RefKind.None ? LoadValue(element, TypeOf(op)!) : element;
                }
                case IMethodSymbol slice when IsRangeType(argType):
                    var (start, count) = ResolveRange(argument, length);
                    return CallImplicitMember(S(slice), owner, self, start, count);
            }
        }
        throw CompileError.Unsupported($"Index/Range indexer on '{instanceType}'", op);
    }

    private LLVMValueRef CallImplicitMember(IMethodSymbol method, INamedTypeSymbol owner, LLVMValueRef self, params LLVMValueRef[] extra)
    {
        var args = new LLVMValueRef[1 + extra.Length];
        args[0] = self;
        extra.CopyTo(args, 1);
        if (method.ContainingType.TypeKind == TypeKind.Interface)
            return InterfaceDispatch(method, self, args);
        var isVirtual = owner.IsReferenceType && (method.IsVirtual || method.IsAbstract || method.IsOverride) && !owner.IsSealed;
        return isVirtual ? VirtualCall(method, self, args) : DirectCall(method, args);
    }

    private static IMethodSymbol IndexerReceiverMember(IMethodSymbol lengthGetter, params IMethodSymbol[] accessors)
    {
        if (ModuleCodeGen.IsExtensionMember(lengthGetter) || CoreLib.IsInstanceShadow(lengthGetter)) return lengthGetter;
        foreach (var accessor in accessors)
            if (!ModuleCodeGen.IsExtensionMember(accessor) && !CoreLib.IsInstanceShadow(accessor) && !accessor.IsReadOnly)
                return accessor;
        return lengthGetter;
    }

    private LLVMValueRef EmitImplicitIndexerSet(IImplicitIndexerReferenceOperation ii, INamedTypeSymbol owner,
        IPropertySymbol lengthProperty, IPropertySymbol indexer, IOperation valueOp)
    {
        var lengthGetter = S(lengthProperty).GetMethod!;
        var mappedIndexer = S(indexer);
        var setter = mappedIndexer.SetMethod ?? (mappedIndexer.IsOverride ? SetterOf(mappedIndexer) : null)
            ?? throw CompileError.Unsupported($"assignment to a get-only indexer on '{owner}'", ii);
        var self = Receiver(ii.Instance, IndexerReceiverMember(lengthGetter, setter));
        var indexArg = EmitValue(ii.Argument);
        if (owner.IsReferenceType) NullCheck(self);
        var length = CallImplicitMember(lengthGetter, owner, self);
        var offset = ResolveIndex(indexArg, length);
        if (KnownTypeofValues(valueOp) is { Count: > 0 } assignedTypes)
            foreach (var known in assignedTypes)
                _m.NoteDynamicallyAccessedArguments(setter, i => i == setter.Parameters.Length - 1 ? S(known) : null);
        var assigned = Coerce(EmitValue(valueOp), TypeOf(valueOp), mappedIndexer.Type);
        CallImplicitMember(setter, owner, self, offset, assigned);
        return assigned;
    }

    private LLVMValueRef ReadModifyWriteImplicitIndexer(IImplicitIndexerReferenceOperation ii, INamedTypeSymbol owner,
        IPropertySymbol lengthProperty, IPropertySymbol indexer, Func<LLVMValueRef, (LLVMValueRef New, LLVMValueRef Result)> modify)
    {
        var lengthGetter = S(lengthProperty).GetMethod!;
        var mappedIndexer = S(indexer);
        var getter = GetterOf(mappedIndexer) ?? throw CompileError.Unsupported($"reading set-only indexer on '{owner}'", ii);
        var setter = mappedIndexer.SetMethod ?? (mappedIndexer.IsOverride ? SetterOf(mappedIndexer) : null)
            ?? throw CompileError.Unsupported($"compound assignment to a get-only indexer on '{owner}'", ii);
        var self = Receiver(ii.Instance, IndexerReceiverMember(lengthGetter, setter, getter));
        var indexArg = EmitValue(ii.Argument);
        if (owner.IsReferenceType) NullCheck(self);
        var length = CallImplicitMember(lengthGetter, owner, self);
        var offset = ResolveIndex(indexArg, length);
        var old = CallImplicitMember(getter, owner, self, offset);
        var (newValue, result) = modify(old);
        CallImplicitMember(setter, owner, self, offset, newValue);
        return result;
    }

    private LLVMValueRef ImplicitIndexerAddress(IImplicitIndexerReferenceOperation op)
    {
        // `buffer[^1] = x` through a compiled type's `ref T this[int]`.
        if (IsIndexType(op.Argument.Type) && op.IndexerSymbol is IPropertySymbol { RefKind: not RefKind.None } refIndexer
            && TypeOf(op.Instance) is INamedTypeSymbol owner && (owner.TypeKind == TypeKind.Interface || _m.IsUserType(owner))
            && op.LengthSymbol is IPropertySymbol lengthProperty)
        {
            var lengthGetter = S(lengthProperty).GetMethod!;
            var getter = GetterOf(S(refIndexer)) ?? throw CompileError.Unsupported($"reading set-only ref indexer on '{owner}'", op);
            var self = Receiver(op.Instance, IndexerReceiverMember(lengthGetter, getter));
            var indexArg = EmitValue(op.Argument);
            if (owner.IsReferenceType) NullCheck(self);
            var length = CallImplicitMember(lengthGetter, owner, self);
            return CallImplicitMember(getter, owner, self, ResolveIndex(indexArg, length));
        }
        var instType = TypeOf(op.Instance);
        var idxType = TypeOf(op.Argument);
        if (!TypeMapper.IsSpan(instType) || !IsIndexType(idxType))
            throw CompileError.Unsupported($"assignment through an Index/Range indexer on '{instType}'", op);
        var span = EmitValue(op.Instance);
        var index = ResolveIndex(EmitValue(op.Argument), SpanLength(span));
        return SpanElementAddress(span, SpanElement(instType!), index);
    }

    /// <summary>`array[^n]`: resolve against the array length.</summary>
    private LLVMValueRef ArrayIndexFromIndex(LLVMValueRef array, LLVMValueRef index)
    {
        NullCheck(array);
        var length = _b.Cast(LLVMOpcode.Trunc, LoadArrayLength(array), L.I32);
        return ResolveIndex(index, length);
    }

    /// <summary>`array[a..b]` = RuntimeHelpers.GetSubArray: a new array with a copy of the window.</summary>
    private LLVMValueRef EmitArrayRange(IArrayElementReferenceOperation op)
    {
        var element = ((IArrayTypeSymbol)TypeOf(op.ArrayReference)!).ElementType;
        var array = EmitValue(op.ArrayReference);
        NullCheck(array);
        var header = T.ArrayHeader(T.Storage(element));
        var length = _b.Cast(LLVMOpcode.Trunc, LoadArrayLength(array), L.I32);
        var (start, count) = ResolveRange(EmitValue(op.Indices[0]), length, parameterName: "length");
        var data = _b.InBoundsGep(header, array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), _b.Cast(LLVMOpcode.ZExt, start, L.I64)]);
        return CallRuntime("csrt_span_to_array", L.Ptr, [L.Ptr, L.I32, L.I64], data, count, ElementSize(element));
    }

    /// <summary>Index.Value / IsFromEnd / GetOffset, Range.Start / End.</summary>
    private bool TryIndexRangeMember(IOperation op, out LLVMValueRef result)
    {
        result = default;
        switch (op)
        {
            case IPropertyReferenceOperation { Property.ContainingType: var owner, Property.Name: var name, Instance: { } instance } when IsIndexType(owner):
            {
                var index = EmitValue(instance);
                var fromEnd = _b.ICmp(LLVMIntPredicate.SLT, index, L.ConstInt(L.I32, 0));
                result = name switch
                {
                    "IsFromEnd" => fromEnd,
                    "Value" => _b.Select(fromEnd, _b.Not(index), index),
                    _ => throw CompileError.Unsupported($"Index.{name}", op),
                };
                return true;
            }
            case IPropertyReferenceOperation { Property.ContainingType: var owner, Property.Name: var name, Instance: { } instance }
                when IsRangeType(owner) && name is "Start" or "End":
                result = _b.ExtractValue(EmitValue(instance), name == "Start" ? 0u : 1u);
                return true;
            // The static members C# itself never names but compiled code calls (`[..]` is Range.All in IL).
            case IPropertyReferenceOperation { Property: { IsStatic: true, ContainingType: var owner, Name: var name } }
                when (IsIndexType(owner) && name is "Start" or "End") || (IsRangeType(owner) && name == "All"):
                result = name switch
                {
                    "Start" => L.ConstInt(L.I32, 0),
                    "End" => L.ConstInt(L.I32, -1), // ^0
                    _ => MakeRange(L.ConstInt(L.I32, 0), L.ConstInt(L.I32, -1)),
                };
                return true;
            case IInvocationOperation { TargetMethod: { IsStatic: true, ContainingType: var owner, Name: var name, Parameters.Length: 1 } } inv
                when (IsIndexType(owner) && name is "FromStart" or "FromEnd") || (IsRangeType(owner) && name is "StartAt" or "EndAt"):
            {
                var argument = ArgValue(inv, 0);
                result = name switch
                {
                    "FromStart" => MakeIndex(argument, L.False),
                    "FromEnd" => MakeIndex(argument, L.True),
                    "StartAt" => MakeRange(argument, L.ConstInt(L.I32, -1)),
                    _ => MakeRange(L.ConstInt(L.I32, 0), argument),
                };
                return true;
            }
            case IInvocationOperation { TargetMethod.ContainingType: var owner, TargetMethod.Name: "GetOffset", Instance: { } instance } inv when IsIndexType(owner):
                result = ResolveIndex(EmitValue(instance), ArgValue(inv, 0));
                return true;
            case IInvocationOperation { TargetMethod: { Name: "GetHashCode" or "ToString", ContainingType: var owner, Parameters: [] } method, Instance: { } instance } inv
                when IsIndexType(owner) || IsRangeType(owner):
                result = method.Name == "ToString" ? FormatValue(EmitValue(instance), owner, inv) : HashOf(owner, EmitValue(instance), inv);
                return true;
            // Index.Equals(Index) / Range.Equals(Range): the encoded values are equal.
            case IInvocationOperation { TargetMethod: { Name: "Equals", ContainingType: var owner, Parameters: [var other] }, Instance: { } instance } inv
                when (IsIndexType(owner) || IsRangeType(owner)) && SymbolEqualityComparer.Default.Equals(other.Type, owner):
            {
                var (a, b) = (EmitValue(instance), ArgValue(inv, 0));
                result = IsIndexType(owner) ? _b.ICmp(LLVMIntPredicate.EQ, a, b)
                    : _b.BinOp(LLVMOpcode.And, _b.ICmp(LLVMIntPredicate.EQ, _b.ExtractValue(a, 0), _b.ExtractValue(b, 0)),
                        _b.ICmp(LLVMIntPredicate.EQ, _b.ExtractValue(a, 1), _b.ExtractValue(b, 1)));
                return true;
            }
        }
        return false;
    }
}
