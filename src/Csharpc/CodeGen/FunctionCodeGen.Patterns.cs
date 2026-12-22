using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Recursive patterns — `{ Prop: p, Nested.Prop: q }`, positional `(p, q)` via Deconstruct or tuples —
/// and short-circuiting `and`/`or` patterns. Sub-patterns are tested in order and stop at the
/// first failure, so `x is not null and { Length: > 3 }` never touches a null.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>Value the current property sub-pattern reads members from (InstanceReferenceKind.PatternInput).</summary>
    private (LLVMValueRef Value, ITypeSymbol Type)? _patternInput;

    internal LLVMValueRef PatternInputValue(IOperation at) =>
        _patternInput?.Value ?? throw CompileError.Unsupported("pattern input outside a property pattern", at);

    /// <summary>Evaluates tests left to right, stopping at the first false (or first true for `or`).</summary>
    private LLVMValueRef ShortCircuit(bool isAnd, IEnumerable<Func<LLVMValueRef>> tests)
    {
        var result = NewTemp(L.I8, isAnd ? "pat.and" : "pat.or");
        _b.Store(L.ConstInt(L.I8, isAnd ? 0 : 1), result);
        var done = NewBlock("pat.done");
        foreach (var test in tests)
        {
            var value = test();
            var next = NewBlock("pat.next");
            if (isAnd) _b.CondBr(value, next, done); else _b.CondBr(value, done, next);
            _b.PositionAtEnd(next);
        }
        _b.Store(L.ConstInt(L.I8, isAnd ? 1 : 0), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Cast(LLVMOpcode.Trunc, _b.Load(L.I8, result), L.I1);
    }

    private LLVMValueRef BinaryPatternTest(LLVMValueRef value, ITypeSymbol? inputType, IBinaryPatternOperation binary)
    {
        if (binary.OperatorKind == BinaryOperatorKind.Or)
            return ShortCircuit(false, [() => PatternTest(value, inputType, binary.LeftPattern), () => PatternTest(value, inputType, binary.RightPattern)]);
        // `o is int n and > 40`: the right pattern's input is the left pattern's narrowed type.
        return ShortCircuit(true,
        [
            () => PatternTest(value, inputType, binary.LeftPattern),
            () =>
            {
                var narrowed = binary.LeftPattern.NarrowedType is { } n ? S(n) : inputType;
                var rightValue = value;
                // A union narrowed to a case type (`u is > 3 and < 10`): the right pattern gets the contents.
                if (ModuleCodeGen.IsUnionType(inputType) && narrowed is not null && !SymbolEqualityComparer.Default.Equals(narrowed, inputType))
                {
                    var contents = UnionValue(value, (INamedTypeSymbol)inputType!);
                    rightValue = narrowed.IsValueType && !TypeMapper.IsNullable(narrowed)
                        ? LoadValue(_b.InBoundsGep(L.I8, contents, [L.ConstInt(L.I64, 8)]), narrowed) // unbox (test passed)
                        : contents;
                    return PatternTest(rightValue, narrowed, binary.RightPattern);
                }
                if (narrowed is { IsValueType: true } && value.Type.IsPointer && !TypeMapper.IsNullable(narrowed))
                    rightValue = LoadValue(_b.InBoundsGep(L.I8, value, [L.ConstInt(L.I64, 8)]), narrowed); // unbox (test passed)
                else if (narrowed is not null && inputType is not null && !value.Type.IsPointer)
                    rightValue = Coerce(value, inputType, narrowed);
                return PatternTest(rightValue, narrowed ?? inputType, binary.RightPattern);
            },
        ]);
    }

    private LLVMValueRef RecursivePatternTest(LLVMValueRef value, ITypeSymbol? inputType, IRecursivePatternOperation pattern)
    {
        var matched = pattern.MatchedType is { } m ? S(m) : inputType!;
        var narrowed = value;
        List<Func<LLVMValueRef>> steps = [];

        // 1. Type / null test.
        var needsTypeTest = inputType is null || inputType.IsReferenceType || !SymbolEqualityComparer.Default.Equals(inputType, matched);
        if (needsTypeTest) steps.Add(() => IsInstance(value, inputType, matched, pattern));
        steps.Add(() =>
        {
            // Narrow (unbox when a value type is matched out of a reference), then bind `var` designation.
            narrowed = matched.IsValueType && value.Type.IsPointer
                ? LoadValue(_b.InBoundsGep(L.I8, value, [L.ConstInt(L.I64, 8)]), matched)
                : value;
            if (pattern.DeclaredSymbol is ILocalSymbol local)
                StoreValue(ToStorage(Coerce(narrowed, matched, S(local.Type)), S(local.Type)), LocalSlot(local));
            return L.True;
        });

        // 2. Positional sub-patterns: Deconstruct(out ...) or tuple elements.
        if (!pattern.DeconstructionSubpatterns.IsEmpty)
        {
            LLVMValueRef[]? elements = null;
            ITypeSymbol[] elementTypes = [];
            steps.Add(() =>
            {
                (elements, elementTypes) = Deconstruct(narrowed, matched, pattern);
                return L.True;
            });
            for (var i = 0; i < pattern.DeconstructionSubpatterns.Length; i++)
            {
                var index = i;
                steps.Add(() => PatternTest(elements![index], elementTypes[index], pattern.DeconstructionSubpatterns[index]));
            }
        }

        // 3. Property sub-patterns, read from the narrowed input.
        foreach (var sub in pattern.PropertySubpatterns)
        {
            steps.Add(() =>
            {
                var saved = _patternInput;
                _patternInput = (narrowed, matched);
                try
                {
                    var memberValue = EmitValue(sub.Member);
                    return PatternTest(memberValue, TypeOf(sub.Member), sub.Pattern);
                }
                finally { _patternInput = saved; }
            });
        }
        return ShortCircuit(isAnd: true, steps);
    }

    /// <summary>`var (a, b) = obj;` through a user Deconstruct(out ..., out ...) method.</summary>
    private LLVMValueRef? UserDeconstruct(ITupleOperation targets, IOperation value)
    {
        var syntax = value.Parent?.Syntax ?? value.Syntax;
        var model = _m.ModelFor(syntax.SyntaxTree);
        var info = syntax switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax a => model.GetDeconstructionInfo(a),
            Microsoft.CodeAnalysis.CSharp.Syntax.ForEachVariableStatementSyntax f => model.GetDeconstructionInfo(f),
            _ => default,
        };
        var method = info.Method;
        // `foreach (var (k, v) in dict)`: the operation's syntax is the declaration; look further up.
        for (var node = syntax.Parent; method is null && node is not null && node is not Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax; node = node.Parent)
            method = node switch
            {
                Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax a => model.GetDeconstructionInfo(a).Method,
                _ => null,
            };
        if (method is null && syntax.FirstAncestorOrSelf<Microsoft.CodeAnalysis.CSharp.Syntax.ForEachVariableStatementSyntax>() is { } loop)
            method = model.GetDeconstructionInfo(loop).Method;
        // Last resort: an instance Deconstruct(out ...) with the right arity on the (corelib-mapped) type.
        method ??= TypeOf(value)?.GetMembers("Deconstruct").OfType<IMethodSymbol>()
            .FirstOrDefault(m => !m.IsStatic && m.Parameters.Length == targets.Elements.Length && m.Parameters.All(p => p.RefKind == RefKind.Out));
        if (method is null || targets.Elements.Any(e => e is ITupleOperation)) return null;
        var plan = targets.Elements.Select(PlanTarget).ToArray();
        var (values, types) = CallDeconstruct(method, EmitValue(value), TypeOf(value)!, value);
        for (var i = 0; i < plan.Length; i++) StoreTarget(plan[i], values[i], types[i]);
        return default(LLVMValueRef);
    }

    /// <summary>List patterns `[p0, p1, .., pk]` over arrays, strings and spans.</summary>
    private LLVMValueRef ListPatternTest(LLVMValueRef value, ITypeSymbol? inputType, IListPatternOperation pattern)
    {
        var type = S(inputType!);
        Func<LLVMValueRef> length;
        Func<LLVMValueRef, LLVMValueRef> element; // index (i32) -> element value
        ITypeSymbol elementType;
        switch (type)
        {
            case IArrayTypeSymbol { Rank: 1 } array:
                elementType = array.ElementType;
                length = () => _b.Cast(LLVMOpcode.Trunc, LoadArrayLength(value), L.I32);
                element = i => LoadValue(_b.InBoundsGep(T.ArrayHeader(T.Storage(elementType)), value,
                    [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), _b.Cast(LLVMOpcode.SExt, i, L.I64)]), elementType);
                break;
            case { SpecialType: SpecialType.System_String }:
                elementType = _m.Compilation.GetSpecialType(SpecialType.System_Char);
                length = () => LoadStringLength(value);
                element = i => LoadStringChar(value, i);
                break;
            case var span when TypeMapper.IsSpan(span):
                elementType = SpanElement(span);
                length = () => _b.ExtractValue(value, 1);
                element = i => LoadValue(_b.InBoundsGep(T.Storage(elementType), _b.ExtractValue(value, 0), [_b.Cast(LLVMOpcode.SExt, i, L.I64)]), elementType);
                break;
            case INamedTypeSymbol { TypeKind: TypeKind.Class } named
                when ListPatternMembers(named, pattern) is ({ } countGetter, { } itemGetter, var itemType):
                // A countable, indexable class (List<T>, a user collection): its Count/Length and this[int].
                elementType = itemType;
                length = () => CallMethod(countGetter, [value]);
                element = i => CallMethod(itemGetter, [value, i]);
                break;
            default:
                throw CompileError.Unsupported($"list pattern on '{type}'", pattern);
        }

        var patterns = pattern.Patterns;
        var slice = -1;
        for (var i = 0; i < patterns.Length; i++)
            if (patterns[i] is ISlicePatternOperation) { slice = i; break; }
        var fixedCount = patterns.Length - (slice >= 0 ? 1 : 0);
        var slicePattern = slice >= 0 ? ((ISlicePatternOperation)patterns[slice]).Pattern : null;
        if (slicePattern is IDiscardPatternOperation) slicePattern = null;

        LLVMValueRef len = default;
        List<Func<LLVMValueRef>> steps = [];
        if (type.IsReferenceType) steps.Add(() => _b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)));
        steps.Add(() =>
        {
            len = length();
            return slice >= 0
                ? _b.ICmp(LLVMIntPredicate.SGE, len, L.ConstInt(L.I32, fixedCount))
                : _b.ICmp(LLVMIntPredicate.EQ, len, L.ConstInt(L.I32, fixedCount));
        });
        if (pattern.DeclaredSymbol is ILocalSymbol local)
            steps.Add(() => { StoreValue(ToStorage(value, S(local.Type)), LocalSlot(local)); return L.True; });
        if (slicePattern is not null)
        {
            // `.. var rest`: the middle part as a new array / substring / span slice (like .NET's indexer with a Range).
            steps.Add(() =>
            {
                var start = L.ConstInt(L.I32, slice);
                var count = _b.BinOp(LLVMOpcode.Sub, len, L.ConstInt(L.I32, fixedCount));
                LLVMValueRef sliced;
                if (type is IArrayTypeSymbol arrayType)
                {
                    var storage = T.Storage(arrayType.ElementType);
                    var size = (long)T.Target.SizeOf(storage);
                    sliced = NewArray(arrayType.ElementType, _b.Cast(LLVMOpcode.SExt, count, L.I64));
                    var header = T.ArrayHeader(storage);
                    var dst = _b.InBoundsGep(header, sliced, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, 0)]);
                    var src = _b.InBoundsGep(header, value, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, slice)]);
                    var bytes = _b.BinOp(LLVMOpcode.Mul, _b.Cast(LLVMOpcode.SExt, count, L.I64), L.ConstInt(L.I64, size));
                    var memcpy = _m.Intrinsic("llvm.memcpy.p0.p0.i64", L.Void, L.Ptr, L.Ptr, L.I64, L.I1);
                    _b.Call(memcpy.Type, memcpy.Fn, [dst, src, bytes, L.False]);
                }
                else if (type.SpecialType == SpecialType.System_String)
                    sliced = CallRuntime("csrt_string_substring", L.Ptr, [L.Ptr, L.I32, L.I32], value, start, count);
                else
                    sliced = _b.InsertValue(_b.InsertValue(value,
                        _b.InBoundsGep(T.Storage(elementType), _b.ExtractValue(value, 0), [L.ConstInt(L.I64, slice)]), 0), count, 1);
                return PatternTest(sliced, type, slicePattern);
            });
        }
        for (var i = 0; i < patterns.Length; i++)
        {
            // `_` reads nothing, as in the C# compiler's lowering (a user indexer isn't called for it).
            if (i == slice || patterns[i] is IDiscardPatternOperation) continue;
            var position = i;
            var fromEnd = slice >= 0 && i > slice ? patterns.Length - i : 0;
            steps.Add(() =>
            {
                var index = fromEnd > 0 ? _b.BinOp(LLVMOpcode.Sub, len, L.ConstInt(L.I32, fromEnd)) : L.ConstInt(L.I32, position);
                return PatternTest(element(index), elementType, patterns[position]);
            });
        }
        return ShortCircuit(isAnd: true, steps);
    }

    /// <summary>
    /// The Count/Length getter and int indexer getter a list pattern binds to, looked up by name on the
    /// (corelib-mapped) type; null unless both are compiled here and the pattern captures no slice (a type
    /// without Slice/range indexer only allows a discarded `..`, and only arrays/strings/spans are sliced).
    /// </summary>
    private (IMethodSymbol? Count, IMethodSymbol? Item, ITypeSymbol ItemType) ListPatternMembers(INamedTypeSymbol type, IListPatternOperation pattern)
    {
        if (pattern.LengthSymbol is not IPropertySymbol lengthSymbol
            || pattern.Patterns.Any(p => p is ISlicePatternOperation { Pattern: not (null or IDiscardPatternOperation) }))
            return (null, null, type);
        IMethodSymbol? Find(Func<IPropertySymbol, bool> match)
        {
            for (var t = type; t is not null; t = t.BaseType)
                if (t.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(match) is { GetMethod: { } getter } && _m.IsUserMethod(getter))
                    return getter;
            return null;
        }
        var count = Find(p => p.Name == lengthSymbol.Name && p.Parameters.IsEmpty && p.Type.SpecialType == SpecialType.System_Int32);
        var item = Find(p => p.IsIndexer && p.Parameters is [{ Type.SpecialType: SpecialType.System_Int32 }]);
        return (count, item, item is null ? type : S(item.ReturnType));
    }

    private (LLVMValueRef[] Values, ITypeSymbol[] Types) Deconstruct(LLVMValueRef value, ITypeSymbol type, IRecursivePatternOperation pattern) =>
        pattern.DeconstructSymbol is IMethodSymbol method ? CallDeconstruct(method, value, type, pattern) : DeconstructTuple(value, type, pattern);

    private (LLVMValueRef[] Values, ITypeSymbol[] Types) CallDeconstruct(IMethodSymbol method, LLVMValueRef value, ITypeSymbol type, IOperation pattern)
    {
        {
            method = S(method);
            var outs = method.Parameters.Skip(method.IsExtensionMethod ? 1 : 0).ToArray();
            var temps = outs.Select(p => NewTemp(T.Storage(S(p.Type)), "deconstruct")).ToArray();
            List<LLVMValueRef> args = [];
            if (method.IsExtensionMethod || method.IsStatic) args.Add(value);
            else if (type.IsValueType) args.Add(Spill(value)); // struct `this` is an address
            else { NullCheck(value); args.Add(value); }
            args.AddRange(temps);
            // A library Deconstruct the corelib supplies (TupleExtensions, #104) is called like any library method.
            // (CoreLib.Map returns the method itself when the corelib has no shadow for it.)
            if (!_m.IsUserMethod(method) && SymbolEqualityComparer.Default.Equals(_m.CoreLib.Map(method), method))
                throw CompileError.Unsupported($"library Deconstruct '{method}'", pattern);
            DirectCall(method, [.. args]);
            var types = outs.Select(p => S(p.Type)).ToArray();
            return (temps.Select((t, i) => LoadValue(t, types[i])).ToArray(), types);
        }
    }

    private (LLVMValueRef[] Values, ITypeSymbol[] Types) DeconstructTuple(LLVMValueRef value, ITypeSymbol type, IOperation pattern)
    {
        if (type is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            var types = tuple.TupleElements.Select(e => S(e.Type)).ToArray();
            return (types.Select((_, i) => TupleElement(value, tuple, i)).ToArray(), types);
        }
        throw CompileError.Unsupported($"positional pattern on '{type}' (ITuple)", pattern);
    }

    // ---- constant patterns ------------------------------------------------------------------

    /// <summary>`x is double.NaN` / `case float.NaN:`: C# constant patterns use double.Equals semantics.</summary>
    private static bool IsNaNConstant(IConstantPatternOperation constant) =>
        constant.Value.ConstantValue is { HasValue: true, Value: double.NaN or float.NaN };

    private LLVMValueRef IsNaN(LLVMValueRef value) => _b.FCmp(LLVMRealPredicate.UNO, value, value, "isnan");

    /// <summary>
    /// A non-null constant tested against a reference (`object o is 1.5`, `o is "x"`, `o is Color.Red`):
    /// a type test for the constant's type, then a comparison of the unboxed value.
    /// </summary>
    private bool IsBoxedConstantTest(LLVMValueRef value, ITypeSymbol? inputType, IConstantPatternOperation constant, out ITypeSymbol constantType)
    {
        constantType = TypeOf(constant.Value)!;
        return value.Type.IsPointer && constantType is not null
            && constant.Value.ConstantValue is { HasValue: true, Value: not null }
            && (constantType.IsValueType || constantType.SpecialType == SpecialType.System_String)
            && !SymbolEqualityComparer.Default.Equals(inputType, constantType);
    }

    private LLVMValueRef BoxedConstantPatternTest(LLVMValueRef value, ITypeSymbol? inputType, ITypeSymbol constantType, IConstantPatternOperation constant)
    {
        var result = NewTemp(L.I1, "const.match");
        _b.Store(L.False, result);
        var compare = NewBlock("const.compare");
        var done = NewBlock("const.done");
        _b.CondBr(IsInstance(value, inputType, constantType, constant), compare, done);
        _b.PositionAtEnd(compare);
        var unboxed = constantType.IsValueType ? LoadValue(_b.InBoundsGep(L.I8, value, [L.ConstInt(L.I64, 8)]), constantType) : value;
        var match = IsNaNConstant(constant)
            ? IsNaN(unboxed)
            : Arithmetic(BinaryOperatorKind.Equals, unboxed, EmitValue(constant.Value), constantType, constantType, constant);
        _b.Store(match, result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I1, result);
    }

    /// <summary>
    /// A relational pattern on a reference (`object o is > 3`, a union's contents): a type test for the
    /// constant's type, then the comparison of the unboxed value — false when the type doesn't match.
    /// </summary>
    private LLVMValueRef BoxedRelationalPatternTest(LLVMValueRef value, ITypeSymbol? inputType, ITypeSymbol relationalType, IRelationalPatternOperation relational)
    {
        var result = NewTemp(L.I1, "rel.match");
        _b.Store(L.False, result);
        var compare = NewBlock("rel.compare");
        var done = NewBlock("rel.done");
        _b.CondBr(IsInstance(value, inputType, relationalType, relational), compare, done);
        _b.PositionAtEnd(compare);
        var unboxed = LoadValue(_b.InBoundsGep(L.I8, value, [L.ConstInt(L.I64, 8)]), relationalType);
        _b.Store(Arithmetic(relational.OperatorKind, unboxed, EmitValue(relational.Value), relationalType, relationalType, relational), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I1, result);
    }
}
