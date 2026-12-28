using System.Collections.Immutable;
using Csharpc.Llvm;
using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Lowering support for BCL value types and reflection-lite (see BclValueTypes.cs):
/// System.Decimal ({ i32 flags, i32 hi, i64 lo }, arithmetic in src/runtime/decimal.c),
/// TimeSpan (an i64 tick count), DateTime (an i64 _dateData: ticks and Kind), System.Type objects (one per method table).
/// </summary>
public sealed partial class FunctionCodeGen
{
    internal LlvmContext Llvm => L;

    /// <summary>Parameter i of the function being generated (for synthesized helpers).</summary>
    internal LLVMValueRef ParamOf(uint index) => _fn.Fn.Param(index);

    /// <summary>Emits the body of a compiler-synthesized function (no Roslyn method behind it).</summary>
    internal void EmitSynthetic(Action body)
    {
        body();
        Finish();
    }
    internal TypeMapper Types => T;

    // ======================================================================================
    // Calls into library members implemented by BclValueTypes
    // ======================================================================================

    /// <summary>Evaluates receiver + arguments (by parameter ordinal; by-ref as addresses) and runs the handler.</summary>
    internal LLVMValueRef CallBcl(BclHandler handler, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, IOperation at)
    {
        var self = !method.IsStatic && instance is not null ? EmitValue(instance) : default;
        var args = new LLVMValueRef[method.Parameters.Length];
        foreach (var argument in arguments) args[argument.Parameter!.Ordinal] = EmitArgument(argument);
        return handler(this, method, self, args, at);
    }

    /// <summary>A library operator / conversion method (op_Addition etc.) applied to operand expressions.</summary>
    internal LLVMValueRef LibraryOperator(IMethodSymbol method, IOperation[] operands, IOperation at)
    {
        // Generic math (`a + b` with T = decimal) binds to INumber<T>'s static abstract operator: use the
        // concrete type's own operator after substitution.
        if (method.IsStatic && method.ContainingType.TypeKind == TypeKind.Interface && operands.Length > 0
            && TypeOf(operands[0]) is INamedTypeSymbol concrete && concrete.TypeKind != TypeKind.Interface)
        {
            var parameterTypes = method.Parameters.Select(p => S(p.Type)).ToArray();
            method = concrete.GetMembers(method.Name).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsStatic
                && m.Parameters.Select(p => p.Type).SequenceEqual(parameterTypes, SymbolEqualityComparer.Default)) ?? method;
            // The concrete type's operator is compiled code (a type served from the framework's IL, BFloat16's unary minus): call it.
            if (_m.IsUserMethod(method)) return EmitDirectCall(method, operands);
        }
        if (IsSimdStruct(method.ContainingType))
        {
            var vectorArguments = operands.Select((o, i) => Coerce(EmitValue(o), TypeOf(o), S(method.Parameters[i].Type))).ToArray();
            return EmitSimd(method, method.ContainingType, default, vectorArguments, at);
        }
        if (!BclValueTypes.TryGet(method, out var handler))
            throw CompileError.Unsupported($"operator '{method}'", at);
        if (at is IBinaryOperation { IsLifted: true } lifted) return LiftedLibraryOperator(handler, method, lifted);
        var args = operands.Select((o, i) => Coerce(EmitValue(o), TypeOf(o), S(method.Parameters[i].Type))).ToArray();
        return handler(this, method, default, args, at);
    }

    /// <summary>
    /// A library operator lifted to nullable operands (`DateTime? == DateTime`, `TimeSpan? + TimeSpan`):
    /// the operator only runs when both operands have a value, as it may throw; otherwise == is true
    /// for two nulls, != for exactly one, relational operators are false and the rest yield null.
    /// </summary>
    private LLVMValueRef LiftedLibraryOperator(BclHandler handler, IMethodSymbol method, IBinaryOperation op)
    {
        var (lh, lv, lu) = NullableParts(EmitValue(op.LeftOperand), TypeOf(op.LeftOperand)!);
        var (rh, rv, ru) = NullableParts(EmitValue(op.RightOperand), TypeOf(op.RightOperand)!);
        var resultType = TypeOf(op)!;
        var nullableResult = TypeMapper.IsNullable(resultType);
        var result = NewTemp(T.Value(resultType), "lifted");
        _b.Store(op.OperatorKind switch
        {
            _ when nullableResult => LlvmContext.Null(T.Value(resultType)),
            BinaryOperatorKind.Equals => _b.BinOp(LLVMOpcode.And, _b.Not(lh), _b.Not(rh)),
            BinaryOperatorKind.NotEquals => _b.BinOp(LLVMOpcode.Xor, lh, rh),
            _ => L.False,
        }, result);
        var compute = NewBlock("lifted.compute");
        var done = NewBlock("lifted.done");
        _b.CondBr(_b.BinOp(LLVMOpcode.And, lh, rh), compute, done);
        _b.PositionAtEnd(compute);
        var value = handler(this, method, default,
            [Coerce(lv, lu, S(method.Parameters[0].Type)), Coerce(rv, ru, S(method.Parameters[1].Type))], op);
        _b.Store(nullableResult ? MakeNullable(resultType, L.True, value) : value, result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(T.Value(resultType), result);
    }

    internal LLVMValueRef Spill(LLVMValueRef value, string name = "spill")
    {
        var temp = NewTemp(value.Type, name);
        _b.Store(value, temp);
        return temp;
    }

    // ======================================================================================
    // System.Decimal
    // ======================================================================================

    internal LLVMTypeRef DecimalType => L.Struct(L.I32, L.I32, L.I64);

    internal LLVMValueRef DecimalConstant(decimal value)
    {
        var bits = decimal.GetBits(value); // lo, mid, hi, flags
        var lo64 = (ulong)(uint)bits[0] | ((ulong)(uint)bits[1] << 32);
        return L.ConstStruct(L.ConstInt(L.I32, bits[3]), L.ConstInt(L.I32, bits[2]), L.ConstUInt(L.I64, lo64));
    }

    /// <summary>
    /// A decimal operation returning a decimal value, by its former runtime name; decimals are C#
    /// (corelib DecimalOps.cs, ADR 0008) and take and return the { flags, hi, lo } struct by value.
    /// </summary>
    internal LLVMValueRef DecimalCall(string fn, LLVMTypeRef[] extraTypes, params LLVMValueRef[] operands)
    {
        _ = extraTypes;
        var method = fn switch
        {
            "csrt_decimal_add" => "Add",
            "csrt_decimal_sub" => "Subtract",
            "csrt_decimal_mul" => "Multiply",
            "csrt_decimal_div" => "Divide",
            "csrt_decimal_rem" => "Remainder",
            "csrt_decimal_negate" => "Negate",
            "csrt_decimal_round" => "Round",
            "csrt_decimal_from_i64" => "FromInt64",
            "csrt_decimal_from_u64" => "FromUInt64",
            "csrt_decimal_from_f64" => "FromDouble",
            "csrt_decimal_from_f32" => "FromSingle",
            _ => throw new InvalidOperationException($"unknown decimal operation {fn}"),
        };
        return CallCoreLib("DecimalOps", method, operands);
    }

    internal LLVMValueRef DecimalCompare(LLVMValueRef a, LLVMValueRef b) =>
        CallRuntime("csrt_decimal_compare", L.I32, [L.Ptr, L.Ptr], Spill(a, "dec.a"), Spill(b, "dec.b"));

    internal LLVMValueRef DecimalArithmetic(BinaryOperatorKind kind, LLVMValueRef l, LLVMValueRef r, IOperation at)
    {
        string? fn = kind switch
        {
            BinaryOperatorKind.Add => "csrt_decimal_add",
            BinaryOperatorKind.Subtract => "csrt_decimal_sub",
            BinaryOperatorKind.Multiply => "csrt_decimal_mul",
            BinaryOperatorKind.Divide => "csrt_decimal_div",
            BinaryOperatorKind.Remainder => "csrt_decimal_rem",
            _ => null,
        };
        if (fn is not null) return DecimalCall(fn, [], l, r);
        var c = DecimalCompare(l, r);
        var zero = L.ConstInt(L.I32, 0);
        return kind switch
        {
            BinaryOperatorKind.Equals => _b.ICmp(LLVMIntPredicate.EQ, c, zero),
            BinaryOperatorKind.NotEquals => _b.ICmp(LLVMIntPredicate.NE, c, zero),
            BinaryOperatorKind.LessThan => _b.ICmp(LLVMIntPredicate.SLT, c, zero),
            BinaryOperatorKind.LessThanOrEqual => _b.ICmp(LLVMIntPredicate.SLE, c, zero),
            BinaryOperatorKind.GreaterThan => _b.ICmp(LLVMIntPredicate.SGT, c, zero),
            BinaryOperatorKind.GreaterThanOrEqual => _b.ICmp(LLVMIntPredicate.SGE, c, zero),
            _ => throw CompileError.Unsupported($"decimal operator {kind}", at),
        };
    }

    internal LLVMValueRef DecimalNegate(LLVMValueRef v) => DecimalCall("csrt_decimal_negate", [], v);

    internal LLVMValueRef DecimalOne => DecimalConstant(1m);

    /// <summary>Conversions to/from decimal (C#: int-&gt;decimal implicit; decimal-&gt;int always checked).</summary>
    internal LLVMValueRef DecimalConvert(LLVMValueRef value, ITypeSymbol from, ITypeSymbol to, IOperation? at)
    {
        if (BclValueTypes.IsDecimal(from) && BclValueTypes.IsDecimal(to)) return value;
        if (BclValueTypes.IsDecimal(to))
        {
            if (value.Type.IsFloatingPoint)
                return value.Type.Kind == LLVMTypeKind.Double
                    ? DecimalCall("csrt_decimal_from_f64", [L.F64], value)
                    : DecimalCall("csrt_decimal_from_f32", [L.F32], value);
            // Int128/UInt128 are 128 bits wide: widening them to 64 would be a trunc, and wrong; exact up to 96 bits.
            if (value.Type.IntWidth == 128)
                return CallCoreLib("DecimalOps", TypeMapper.IsSigned(from) ? "FromInt128" : "FromUInt128", value);
            var wide = value.Type.IntWidth == 64 ? value
                : _b.Cast(TypeMapper.IsSigned(from) ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, L.I64);
            return TypeMapper.IsSigned(from)
                ? DecimalCall("csrt_decimal_from_i64", [L.I64], wide)
                : DecimalCall("csrt_decimal_from_u64", [L.I64], wide);
        }
        var p = Spill(value, "dec");
        var dst = T.Value(to);
        if (dst.Kind == LLVMTypeKind.Double) return CallRuntime("csrt_decimal_to_f64", L.F64, [L.Ptr], p);
        if (dst.Kind == LLVMTypeKind.Float) return CallRuntime("csrt_decimal_to_f32", L.F32, [L.Ptr], p);
        // decimal -> Int128 / UInt128 (#182): 128 bits wide, past csrt_decimal_to_integer's 64.
        if (dst.IntWidth == 128 && to.TypeKind != TypeKind.Enum)
            return CallCoreLib("DecimalOps", TypeMapper.IsSigned(to) ? "ToInt128At" : "ToUInt128At", p);
        var kind = to.SpecialType switch
        {
            SpecialType.System_SByte => 1, SpecialType.System_Byte => 2, SpecialType.System_Int16 => 3,
            SpecialType.System_UInt16 => 4, SpecialType.System_Int32 => 5, SpecialType.System_UInt32 => 6,
            SpecialType.System_Int64 => 7, SpecialType.System_UInt64 => 8, SpecialType.System_Char => 9,
            _ when to.TypeKind == TypeKind.Enum => (int?)null,
            _ => throw CompileError.Unsupported($"conversion from '{from}' to '{to}'", at),
        };
        if (kind is null) // decimal -> enum: via the underlying type
            return DecimalConvert(value, from, ((INamedTypeSymbol)to).EnumUnderlyingType!, at);
        var raw = CallRuntime("csrt_decimal_to_integer", L.I64, [L.Ptr, L.I32], p, L.ConstInt(L.I32, kind.Value));
        return dst.IntWidth == 64 ? raw : _b.Cast(LLVMOpcode.Trunc, raw, dst);
    }

    // ======================================================================================
    // System.Type
    // ======================================================================================

    private Dictionary<nint, ITypeSymbol>? _typeObjectSymbols;

    /// <summary>
    /// The canonical Type object for a statically known type. What reflection over the type needs (its metadata, its
    /// nested-type entry, a value type's box) is noted only for a lookup that is still used when the function is done
    /// (NoteSurvivingTypeObjects): `t == typeof(X)`, `o.GetType() == typeof(X)` and `typeof(T).IsValueType` compare or fold
    /// method tables and erase the lookup, and then X is no more reflection-visible than under NativeAOT, which compares
    /// type handles there.
    /// </summary>
    internal LLVMValueRef TypeObject(ITypeSymbol type, IOperation at)
    {
        var shared = SharedHandleOf(SharedHandle.TypeTest, type);
        var typeObject = CallRuntime("csrt_type_from_mt", L.Ptr, [L.Ptr], shared ?? _m.TypeMethodTableForLookup(type, at));
        (_typeObjectSymbols ??= [])[typeObject.Handle] = type;
        _eraseIfUnused.Add(typeObject);
        (_pendingTypeObjects ??= [])[typeObject.Handle] = (type, at, shared is not null);
        return typeObject;
    }

    private Dictionary<nint, (ITypeSymbol Type, IOperation At, bool IsShared)>? _pendingTypeObjects;

    private void NoteTypeObjectUse(ITypeSymbol type, IOperation at, bool isShared)
    {
        if (isShared)
        {
            NoteSharedTypeOf(type);
            return;
        }
        NoteTypeObject(_m, type);
        if (CurrentMethod is { ContainingType: { } owner } caller && _m.IsProgramType(owner))
            _m.NoteProgramTypeOf(type, caller);
        _m.TypeMethodTable(type, at);
        // typeof of a value type can make a box of it (RuntimeHelpers.GetUninitializedObject, Box, Activator): its table is
        // constructed, as under NativeAOT.
        _m.NoteStructBoxed(type);
    }

    /// <summary>A Type lookup erased by a fold: nothing about its type needs noting.</summary>
    private void EraseTypeObjectLookup(LLVMValueRef lookup)
    {
        _eraseIfUnused.Remove(lookup);
        _pendingTypeObjects?.Remove(lookup.Handle);
        _typeObjectSymbols?.Remove(lookup.Handle);
        Native.LLVMInstructionEraseFromParent(lookup);
    }

    /// <summary>The typeof lookups still used once the function is lowered: what reflection over their types needs.</summary>
    private void NoteSurvivingTypeObjects()
    {
        if (_pendingTypeObjects is not { Count: > 0 } pending) return;
        var surviving = pending.Values.ToList();
        pending.Clear();
        foreach (var (type, at, isShared) in surviving) NoteTypeObjectUse(type, at, isShared);
    }

    /// <summary>A Type object referenced only inside custom attribute metadata (no runtime EEType required).</summary>
    internal LLVMValueRef MetadataTypeObject(ITypeSymbol type)
    {
        NoteTypeObject(_m, type);
        _m.NoteReflectionVisibleType(type);
        var typeObject = CallRuntime("csrt_type_from_mt", L.Ptr, [L.Ptr], _m.MetadataMethodTable(type));
        (_typeObjectSymbols ??= [])[typeObject.Handle] = type;
        _eraseIfUnused.Add(typeObject);
        return typeObject;
    }

    /// <summary>The program can get the Type object of <paramref name="type"/>: what reflection over it needs besides its method table.</summary>
    internal static void NoteTypeObject(ModuleCodeGen module, ITypeSymbol type)
    {
        if (module.IsCanonDependent(type)) return;
        module.NoteMetadataUsed(type);
        // typeof(SomeAttribute) may reach GetCustomAttributes(typeof(A)), which returns an A[]: keep that array type.
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } named && DerivesFromAttribute(named)) module.ArrayMethodTable(named);
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } delegateType) module.NoteDelegateType(delegateType);
    }

    /// <summary>
    /// Type == Type / Type != Type. Type objects are canonical per method table (csrt_type_from_mt), so when
    /// both sides were just made from method tables — typeof(T) == typeof(char) in generic code after
    /// monomorphization, the guard of nearly every generic fast path in CoreLib and ASP.NET Core — the
    /// method tables are compared instead, which folds to a constant, and the lookups go away.
    /// </summary>
    internal LLVMValueRef TypeEquals(LLVMValueRef a, LLVMValueRef b, bool equal)
    {
        var predicate = equal ? LLVMIntPredicate.EQ : LLVMIntPredicate.NE;
        if (TypeObjectSource(a) is { IsNull: false } ma && TypeObjectSource(b) is { IsNull: false } mb)
        {
            var result = _b.ICmp(predicate, ma, mb);
            if (Native.LLVMGetFirstUse(a) == 0) EraseTypeObjectLookup(a);
            if (b.Handle != a.Handle && Native.LLVMGetFirstUse(b) == 0) EraseTypeObjectLookup(b);
            return result;
        }
        // One side made from a method table (`formatType == typeof(NumberFormatInfo)`, CultureInfo.GetFormat and
        // NumberFormatInfo.GetInstance on every number parse): test the other side against that method table instead of looking
        // the Type object up (3.2 M lookups in componentmodel_throughput, #349).
        foreach (var (known, other) in new[] { (a, b), (b, a) })
        {
            if (TypeObjectSource(known) is not { IsNull: false } mt) continue;
            var same = CallRuntime("csrt_type_is_mt", L.I1, [L.Ptr, L.Ptr], other, mt);
            if (Native.LLVMGetFirstUse(known) == 0) EraseTypeObjectLookup(known);
            return equal ? same : _b.Not(same);
        }
        return _b.ICmp(predicate, a, b);
    }

    /// <summary>
    /// A Type flag property (IsEnum, IsValueType, ...) of a Type made from a known method table — `typeof(T).IsEnum` in
    /// generic code after monomorphization (DefaultInterpolatedStringHandler.AppendFormatted&lt;T&gt;): a constant, and neither the
    /// lookup nor the type-info table is emitted. Null when the type is only known at run time.
    /// </summary>
    internal LLVMValueRef? KnownTypeFlag(LLVMValueRef type, ulong mask)
    {
        if (TypeObjectSource(type) is not { IsNull: false } mt) return null;
        bool? known = _m.KnownTypeFlags(mt) is { } flags ? (flags & mask) != 0
            : _typeObjectSymbols is not null && _typeObjectSymbols.TryGetValue(type.Handle, out var sym) ? _m.KnownCanonicalTypeFlag(sym, mask)
            : null;
        if (known is null) return null;
        if (Native.LLVMGetFirstUse(type) == 0) EraseTypeObjectLookup(type);
        return known.Value ? L.True : L.False;
    }

    /// <summary>The method table a Type value was looked up from (a direct csrt_type_from_mt call), or null.</summary>
    private LLVMValueRef TypeObjectSource(LLVMValueRef value)
    {
        if (Native.LLVMIsAInstruction(value).IsNull || Native.LLVMGetInstructionOpcode(value) != LLVMOpcode.Call) return default;
        if (Native.LLVMGetCalledValue(value) != _m.Runtime("csrt_type_from_mt", L.Ptr, L.Ptr).Fn) return default;
        return Native.LLVMGetOperand(value, 0);
    }

    private static bool DerivesFromAttribute(INamedTypeSymbol type)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
            if (t is { Name: "Attribute", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }) return true;
        return false;
    }

    /// <summary>obj.GetType(): static for value types and sealed-by-construction cases, else from the object's MT.</summary>
    internal LLVMValueRef EmitGetType(IInvocationOperation inv)
    {
        var instance = inv.Instance!;
        while (instance is IConversionOperation { Conversion.IsImplicit: true } boxing && TypeOf(boxing.Operand) is { IsValueType: true })
            instance = boxing.Operand;
        if (TypeOf(instance) is { IsValueType: true } valueType)
        {
            // Nullable<T>.GetType() boxes first (#104): a null value is a NullReferenceException, any other is a T.
            if (TypeMapper.IsNullable(valueType))
            {
                NullCheck(Box(EmitValue(instance), valueType, inv));
                return TypeObject(((INamedTypeSymbol)valueType).TypeArguments[0], inv);
            }
            EmitValue(instance); // keep side effects
            return TypeObject(valueType, inv);
        }
        if (!OnlyComparedType(inv))
        {
            _m.NoteAnnotatedGetType(TypeOf(instance));
            if (instance is IlValueOperation { EntryType: { } entryType }) _m.NoteAnnotatedGetType(S(entryType));
        }
        // The object may be a task: GetType() must name its Task<T> (ModuleCodeGen.TaskTypes.cs).
        if (MayBeTask(TypeOf(instance)) || (_m.IsCanonDependent(TypeOf(instance)) && _m.SharedGenericsInfo.IsMarker(TypeOf(instance))))
            _m.ObserveTaskTypes();
        return CallRuntime("csrt_type_of_object", L.Ptr, [L.Ptr], EmitValue(inv.Instance!));
    }

    /// <summary>
    /// Whether the Type a GetType() call answers is an operand of `==`/`!=` and nothing else (`GetType() == typeof(DataTable)`): no member of it is
    /// reachable that way.
    /// </summary>
    private bool OnlyComparedType(IInvocationOperation inv)
    {
        if (_il is null || inv is not IlOperation)
        {
            IOperation? user = inv.Parent;
            while (user is IConversionOperation { Conversion.IsImplicit: true }) user = user.Parent;
            return user is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals };
        }
        var instructions = IlBody.Instructions;
        var at = _ilIndex + 1;
        // (the other operand: `typeof(X)`, or it was pushed before)
        if (at + 1 < instructions.Length && instructions[at].OpCode == ILOpCode.Ldtoken && instructions[at + 1].OpCode == ILOpCode.Call) at += 2;
        if (at >= instructions.Length || instructions[at].OpCode != ILOpCode.Call) return false;
        try { return IlAssembly.ResolveMember(instructions[at].Token, IlBody.Context) is IMethodSymbol { Name: "op_Equality" or "op_Inequality", ContainingType: { Name: "Type", ContainingNamespace.Name: "System" } }; }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return false; }
    }

    /// <summary>Whether a value of this static type can be a task: object, an interface (IAsyncResult, IDisposable...), Task and its sources.</summary>
    private static bool MayBeTask(ITypeSymbol? type) => type is null || type.SpecialType == SpecialType.System_Object || type.TypeKind is TypeKind.Interface or TypeKind.TypeParameter or TypeKind.Dynamic
        || type is INamedTypeSymbol { Name: "Task" or "TaskCompletionSource", ContainingNamespace: { Name: "Tasks", ContainingNamespace.Name: "Threading" } };

    /// <summary>Gives a freshly allocated array its element-specific method table ("System.Int32[]").</summary>
    internal void TagArray(LLVMValueRef array, ITypeSymbol elementType) =>
        _b.Store(SharedHandleOf(SharedHandle.Array, elementType) ?? _m.ArrayMethodTable(elementType), array);

    // ======================================================================================
    // Small IR building blocks for library helpers
    // ======================================================================================

    /// <summary>for (i = 0; i &lt; count; i++) body(i) — count is i64.</summary>
    internal void EmitCountedLoop(LLVMValueRef count, Action<LLVMValueRef> body)
    {
        var index = NewTemp(L.I64, "i");
        _b.Store(L.ConstInt(L.I64, 0), index);
        var cond = NewBlock("loop.cond");
        var loop = NewBlock("loop.body");
        var done = NewBlock("loop.done");
        _b.Br(cond);
        _b.PositionAtEnd(cond);
        var i = _b.Load(L.I64, index);
        _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, i, count), loop, done);
        _b.PositionAtEnd(loop);
        body(i);
        _b.Store(_b.BinOp(LLVMOpcode.Add, _b.Load(L.I64, index), L.ConstInt(L.I64, 1)), index);
        _b.Br(cond);
        _b.PositionAtEnd(done);
    }

    internal LLVMValueRef ArrayElementAddress(LLVMValueRef array, ITypeSymbol elementType, LLVMValueRef index) =>
        _b.InBoundsGep(T.ArrayHeader(T.Storage(elementType)), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), index]);

    /// <summary>Calls a delegate value: fn(target, args...).</summary>
    internal LLVMValueRef InvokeDelegate(LLVMValueRef d, INamedTypeSymbol delegateType, params LLVMValueRef[] args)
    {
        var invoke = delegateType.DelegateInvokeMethod!;
        NullCheck(d);
        var target = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 1), "target");
        var fn = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 2), "fn");
        List<LLVMTypeRef> parameters = [L.Ptr];
        foreach (var p in invoke.Parameters) parameters.Add(p.RefKind == RefKind.None ? T.Value(p.Type) : L.Ptr);
        var fnType = L.FunctionType(T.Value(invoke.ReturnType), [.. parameters]);
        return _b.Call(fnType, fn, [target, .. args]);
    }
}
