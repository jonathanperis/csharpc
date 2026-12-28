using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>ValueTuple members (Equals/CompareTo/GetHashCode/ToString) and boxed tuples.</summary>
public sealed partial class FunctionCodeGen
{
    private LLVMValueRef? TryEmitTupleMethod(IInvocationOperation inv, IMethodSymbol target)
    {
        if (target.ContainingType is not INamedTypeSymbol { IsTupleType: true } tuple || target.IsStatic) return null;
        tuple = (INamedTypeSymbol)S(tuple);
        var self = EmitValue(inv.Instance!);
        var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToArray();
        switch (target.Name, args.Length)
        {
            case ("Equals", 1) when args[0].Parameter!.Type.IsTupleType():
                return TupleEquals(self, Coerce(EmitValue(args[0].Value), TypeOf(args[0].Value), tuple), tuple);
            case ("Equals", 1):
            {
                var other = EmitValue(args[0].Value);
                var mt = _m.TupleMethodTable(tuple, this);
                return ShortCircuit(isAnd: true,
                [
                    () => _b.ICmp(LLVMIntPredicate.NE, CallRuntime("csrt_isinst_class", L.Ptr, [L.Ptr, L.Ptr], other, mt), LlvmContext.Null(L.Ptr)),
                    () => TupleEquals(self, LoadValue(BoxPayload(other), tuple), tuple),
                ]);
            }
            case ("CompareTo", 1) when args[0].Parameter!.Type.IsTupleType():
                return TupleCompare(self, Coerce(EmitValue(args[0].Value), TypeOf(args[0].Value), tuple), tuple, inv);
            case ("GetHashCode", 0):
                return TupleHash(self, tuple);
            case ("ToString", 0):
                return FormatValue(self, tuple, inv);
        }
        return null;
    }

    internal LLVMValueRef TupleEquals(LLVMValueRef a, LLVMValueRef b, INamedTypeSymbol tuple)
    {
        List<Func<LLVMValueRef>> conditions = [];
        var elements = tuple.TupleElements;
        for (var i = 0; i < elements.Length; i++)
        {
            var index = i;
            var type = S(elements[i].Type);
            conditions.Add(() => FieldEquals(TupleElement(a, tuple, index), TupleElement(b, tuple, index), type));
        }
        return conditions.Count == 0 ? L.True : ShortCircuit(isAnd: true, conditions);
    }

    internal LLVMValueRef TupleHash(LLVMValueRef value, INamedTypeSymbol tuple)
    {
        LLVMValueRef hash = L.ConstInt(L.I32, 17);
        var elements = tuple.TupleElements;
        for (var i = 0; i < elements.Length; i++)
            hash = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Mul, hash, L.ConstInt(L.I32, 31)), FieldHash(TupleElement(value, tuple, i), S(elements[i].Type)));
        return hash;
    }

    /// <summary>Lexicographic CompareTo with Comparer&lt;T&gt;.Default per element (numbers, chars, bools, strings).</summary>
    private LLVMValueRef TupleCompare(LLVMValueRef a, LLVMValueRef b, INamedTypeSymbol tuple, IOperation at)
    {
        var result = NewTemp(L.I32, "tuple.cmp");
        _b.Store(L.ConstInt(L.I32, 0), result);
        var done = NewBlock("tuple.cmp.done");
        var elements = tuple.TupleElements;
        for (var i = 0; i < elements.Length; i++)
        {
            var type = S(elements[i].Type);
            var c = CompareValues(TupleElement(a, tuple, i), TupleElement(b, tuple, i), type, at);
            _b.Store(c, result);
            var next = NewBlock("tuple.cmp.next");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, c, L.ConstInt(L.I32, 0)), done, next);
            _b.PositionAtEnd(next);
        }
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(L.I32, result);
    }

    private LLVMValueRef CompareValues(LLVMValueRef x, LLVMValueRef y, ITypeSymbol type, IOperation at)
    {
        if (type.SpecialType == SpecialType.System_String)
            return CallRuntime("csrt_string_compare_culture", L.I32, [L.Ptr, L.Ptr, L.I1], x, y, L.False);
        if (BclValueTypes.IsDecimal(type)) return CallRuntime("csrt_decimal_compare", L.I32, [L.Ptr, L.Ptr], Spill(x), Spill(y));
        // DateTime orders by ticks alone (its Kind bits never take part), TimeSpan by ticks.
        if (BclValueTypes.IsTicks(type)) (x, y) = (BclValueTypes.TicksOf(this, type, x), BclValueTypes.TicksOf(this, type, y));
        if (x.Type.IsInteger || x.Type.IsFloatingPoint)
        {
            LLVMValueRef lt, gt;
            if (x.Type.IsFloatingPoint)
            {
                // .NET ordering: NaN sorts before everything (and equals NaN).
                var xNaN = _b.FCmp(LLVMRealPredicate.UNO, x, x);
                var yNaN = _b.FCmp(LLVMRealPredicate.UNO, y, y);
                lt = _b.BinOp(LLVMOpcode.Or, _b.FCmp(LLVMRealPredicate.OLT, x, y), _b.BinOp(LLVMOpcode.And, xNaN, _b.Not(yNaN)));
                gt = _b.BinOp(LLVMOpcode.Or, _b.FCmp(LLVMRealPredicate.OGT, x, y), _b.BinOp(LLVMOpcode.And, yNaN, _b.Not(xNaN)));
            }
            else return BclValueTypes.IntegerCompareTo(this, x, y, TypeMapper.IsSigned(BclValueTypes.IsTicks(type) ? _m.Compilation.GetSpecialType(SpecialType.System_Int64) : type));
            return _b.BinOp(LLVMOpcode.Sub, _b.Cast(LLVMOpcode.ZExt, gt, L.I32), _b.Cast(LLVMOpcode.ZExt, lt, L.I32));
        }
        throw CompileError.Unsupported($"tuple CompareTo over '{type}'", at);
    }

    // ---- thunks for boxed tuples (vtable slots of the tuple's method table) ----

    internal void EmitTupleBoxToString(INamedTypeSymbol tuple)
    {
        var value = LoadValue(BoxPayload(_fn.Fn.Param(0)), tuple);
        _b.Ret(FormatValue(value, tuple, null!));
        Finish();
    }

    internal void EmitTupleBoxEquals(INamedTypeSymbol tuple, LLVMValueRef mt)
    {
        var (self, other) = (_fn.Fn.Param(0), _fn.Fn.Param(1));
        var value = LoadValue(BoxPayload(self), tuple);
        _b.Ret(ShortCircuit(isAnd: true,
        [
            () => _b.ICmp(LLVMIntPredicate.NE, other, LlvmContext.Null(L.Ptr)),
            () => _b.ICmp(LLVMIntPredicate.EQ, _b.Load(L.Ptr, other), mt),
            () => TupleEquals(value, LoadValue(BoxPayload(other), tuple), tuple),
        ]));
        Finish();
    }

    internal void EmitTupleBoxHash(INamedTypeSymbol tuple)
    {
        var value = LoadValue(BoxPayload(_fn.Fn.Param(0)), tuple);
        _b.Ret(TupleHash(value, tuple));
        Finish();
    }
}

public sealed partial class FunctionCodeGen
{
    // Not when StringBuilder itself comes from the framework's IL (UpstreamSlice): the handler is then the real struct.
    private static bool IsStringBuilderHandler(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "AppendInterpolatedStringHandler", ContainingType.Name: "StringBuilder" } && !Frontend.UpstreamSlice.Serves("System.Text.StringBuilder");

    /// <summary>
    /// Per-handler tracking for StringBuilder interpolation handlers created with a format provider
    /// (sb.Append(provider, $"...")), so mixing provider and plain sb.Append($"...") in one method
    /// never confuses StringBuilderProviderHandler* with StringBuilder*.
    /// </summary>
    private HashSet<object>? _sbProviderHandlerKeys;
    private HashSet<object>? _sbPlainHandlerKeys;
    private bool _sbUntrackedProviderHandler;

    private static object? HandlerStorageKey(IOperation? op)
    {
        while (op is not null)
        {
            switch (op)
            {
                case ILocalReferenceOperation l: return l.Local;
                case IFlowCaptureReferenceOperation fcr: return fcr.Id;
                case IFlowCaptureOperation fc: return fc.Id;
                case IVariableDeclaratorOperation vd: return vd.Symbol;
                case IAddressOfOperation addr: op = addr.Reference; continue;
                case IConversionOperation conv: op = conv.Operand; continue;
                default: return null;
            }
        }
        return null;
    }

    private void RecordStringBuilderHandlerKind(IObjectCreationOperation creation, bool hasProvider)
    {
        object? key = null;
        for (var p = creation.Parent; p is not null; p = p.Parent)
        {
            if (p is IConversionOperation) continue;
            if (p is ISimpleAssignmentOperation assign) key = HandlerStorageKey(assign.Target);
            else if (p is IFlowCaptureOperation fc) key = fc.Id;
            else if (p is IVariableInitializerOperation vi && vi.Parent is IVariableDeclaratorOperation vd) key = vd.Symbol;
            break;
        }
        if (key is not null)
        {
            if (hasProvider) (_sbProviderHandlerKeys ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(key);
            else (_sbPlainHandlerKeys ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(key);
        }
        else if (hasProvider)
        {
            _sbUntrackedProviderHandler = true;
        }
    }

    private bool IsProviderHandlerInstance(IOperation? instance)
    {
        var key = HandlerStorageKey(instance);
        if (key is not null)
        {
            if (_sbProviderHandlerKeys is not null && _sbProviderHandlerKeys.Contains(key)) return true;
            if (_sbPlainHandlerKeys is not null && _sbPlainHandlerKeys.Contains(key)) return false;
        }
        return _sbUntrackedProviderHandler;
    }

    private LLVMValueRef EmitProviderHandlerCall(IInvocationOperation inv, IMethodSymbol target)
    {
        var handler = EmitValue(inv.Instance!);
        var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToArray();
        if (target.Name == "AppendLiteral")
        {
            CallCoreLib("StringBuilderProviderHandler", "AppendLiteral", handler, EmitValue(args[0].Value));
            return default(LLVMValueRef);
        }
        if (target.Name != "AppendFormatted") throw CompileError.Unsupported($"AppendInterpolatedStringHandler.{target.Name}", inv);
        var valueType = S(target.Parameters[0].Type);
        var value = Coerce(EmitValue(args[0].Value), TypeOf(args[0].Value), valueType);
        var format = args.FirstOrDefault(a => a.Parameter!.Name == "format" && a.ArgumentKind != ArgumentKind.DefaultValue) is { } f
            ? EmitValue(f.Value) : LlvmContext.Null(L.Ptr);
        var int32 = _m.Compilation.GetSpecialType(SpecialType.System_Int32);
        var alignment = args.FirstOrDefault(a => a.Parameter!.Name == "alignment" && a.ArgumentKind != ArgumentKind.DefaultValue) is { } al
            ? Coerce(EmitValue(al.Value), TypeOf(al.Value), int32) : L.ConstInt(L.I32, 0);
        if (valueType is INamedTypeSymbol { Name: "ReadOnlySpan", ContainingNamespace.Name: "System" })
            CallCoreLib("StringBuilderProviderHandler", "AppendSpan", handler, value, alignment);
        else if (valueType.SpecialType == SpecialType.System_String)
            CallCoreLib("StringBuilderProviderHandler", "AppendString", handler, value, format, alignment);
        else
            CallCoreLibGenericMethod("StringBuilderProviderHandler", "AppendFormatted", [valueType], handler, value, format, alignment);
        return default(LLVMValueRef);
    }

    /// <summary>
    /// sb.Append($"..."): Roslyn's CFG expands the AppendInterpolatedStringHandler: create(…, sb),
    /// handler.AppendLiteral/AppendFormatted(…) per part, then sb.Append(ref handler). As in .NET the
    /// handler appends straight into the builder, so it is represented by the builder pointer itself.
    /// </summary>
    private LLVMValueRef? TryEmitStringBuilderInterpolation(IInvocationOperation inv, IMethodSymbol target)
    {
        // DefaultInterpolatedStringHandler (string.Create(provider, ...), FormattableString, interpolation in
        // IL) is the corelib shadow InterpolatedStringHandler.cs, which carries the format provider.
        if (IsStringBuilderHandler(target.ContainingType) && !target.IsStatic && IsProviderHandlerInstance(inv.Instance))
            return EmitProviderHandlerCall(inv, target);
        if (IsStringBuilderHandler(target.ContainingType) && !target.IsStatic)
        {
            var sb = EmitValue(inv.Instance!);
            var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToArray();
            LLVMValueRef piece;
            if (target.Name == "AppendLiteral") piece = EmitValue(args[0].Value);
            else if (target.Name == "AppendFormatted")
            {
                var format = args.FirstOrDefault(a => a.Parameter!.Name == "format" && a.ArgumentKind != ArgumentKind.DefaultValue);
                var alignment = args.FirstOrDefault(a => a.Parameter!.Name == "alignment" && a.ArgumentKind != ArgumentKind.DefaultValue);
                piece = format is not null ? FormatWith(args[0].Value, EmitValue(format.Value)) : InterpolationHole(args[0].Value);
                // Padding is a separate append, before or after the value as in .NET (it decides where chunks split).
                if (alignment is not null)
                {
                    CallRuntime("csrt_sb_append_aligned", L.Ptr, [L.Ptr, L.Ptr, L.I32], sb, piece,
                        Coerce(EmitValue(alignment.Value), TypeOf(alignment.Value), _m.Compilation.GetSpecialType(SpecialType.System_Int32)));
                    return default(LLVMValueRef);
                }
            }
            else throw CompileError.Unsupported($"AppendInterpolatedStringHandler.{target.Name}", inv);
            CallRuntime("csrt_sb_append_string", L.Ptr, [L.Ptr, L.Ptr], sb, piece);
            return default(LLVMValueRef); // handled (void); a bare `default` would be null = "not handled"
        }
        if (target.ContainingType is { Name: "StringBuilder", ContainingNamespace.Name: "Text" } && target.Name is "Append" or "AppendLine"
            && target.Parameters.LastOrDefault()?.Type is { } last && IsStringBuilderHandler(last))
        {
            foreach (var a in inv.Arguments) EmitValue(a.Value);   // the handler already appended everything
            var self = EmitValue(inv.Instance!);
            return target.Name == "AppendLine"
                ? CallRuntime("csrt_sb_append_string", L.Ptr, [L.Ptr, L.Ptr], self, _m.StringLiteral(_m.NewLine))
                : self;
        }
        return null;
    }
}

internal static class TupleTypeExtensions
{
    public static bool IsTupleType(this ITypeSymbol type) => type is INamedTypeSymbol { IsTupleType: true };
}
