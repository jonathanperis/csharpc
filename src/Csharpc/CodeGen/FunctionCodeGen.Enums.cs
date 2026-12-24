using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>Generic System.Enum statics over a concrete enum: Parse/TryParse/GetValues/GetNames/IsDefined/GetName.</summary>
public sealed partial class FunctionCodeGen
{
    private static readonly ConditionalWeakTable<ModuleCodeGen, ConcurrentDictionary<INamedTypeSymbol, List<(ulong Raw, string Name)>>> s_enumDistinctCache = new();

    private List<(ulong Raw, string Name)> DistinctEnumMembers(INamedTypeSymbol enumType)
    {
        var cache = s_enumDistinctCache.GetValue(_m, static _ => new ConcurrentDictionary<INamedTypeSymbol, List<(ulong Raw, string Name)>>(SymbolEqualityComparer.Default));
        return cache.GetOrAdd(enumType.OriginalDefinition, type =>
        {
            var sorted = _m.EnumMembers(type);
            var distinct = new List<(ulong Raw, string Name)>();
            for (var i = 0; i < sorted.Count; i++)
            {
                var raw = sorted[i].Raw;
                if (i > 0 && raw == sorted[i - 1].Raw) continue;
                distinct.Add((raw, ModuleCodeGen.EnumNameOf(sorted, raw, flags: false)));
            }
            return distinct;
        });
    }

    private LLVMValueRef EmitEnumIsDefined(LLVMValueRef v, LLVMTypeRef valueType, List<(ulong Raw, string Name)> members)
    {
        if (members.Count <= 8)
        {
            LLVMValueRef any = L.False;
            foreach (var (raw, _) in members) any = _b.BinOp(LLVMOpcode.Or, any, _b.ICmp(LLVMIntPredicate.EQ, v, L.ConstUInt(valueType, raw)));
            return any;
        }
        var origin = _b.InsertBlock;
        var hit = NewBlock("enum.defined");
        var done = NewBlock("enum.done");
        var sw = Native.LLVMBuildSwitch(_b.Ref, v, done, (uint)members.Count);
        foreach (var (raw, _) in members)
            Native.LLVMAddCase(sw, L.ConstUInt(valueType, raw), hit);
        _b.PositionAtEnd(hit);
        _b.Br(done);
        _b.PositionAtEnd(done);
        var phi = _b.Phi(L.I1, "enum.isdefined");
        IrBuilder.AddIncoming(phi, L.False, origin);
        IrBuilder.AddIncoming(phi, L.True, hit);
        return phi;
    }

    private LLVMValueRef EmitEnumGetName(LLVMValueRef v, LLVMTypeRef valueType, List<(ulong Raw, string Name)> members)
    {
        if (members.Count <= 8)
        {
            LLVMValueRef name = LlvmContext.Null(L.Ptr);
            for (var i = members.Count - 1; i >= 0; i--)
                name = _b.Select(_b.ICmp(LLVMIntPredicate.EQ, v, L.ConstUInt(valueType, members[i].Raw)), _m.StringLiteral(members[i].Name), name);
            return name;
        }
        var origin = _b.InsertBlock;
        var done = NewBlock("enum.name.done");
        var sw = Native.LLVMBuildSwitch(_b.Ref, v, done, (uint)members.Count);
        var phiValues = new (LLVMValueRef Value, LLVMBasicBlockRef Block)[members.Count];
        for (var i = 0; i < members.Count; i++)
        {
            var hit = NewBlock("enum.name");
            _b.PositionAtEnd(hit);
            _b.Br(done);
            Native.LLVMAddCase(sw, L.ConstUInt(valueType, members[i].Raw), hit);
            phiValues[i] = (_m.StringLiteral(members[i].Name), hit);
        }
        _b.PositionAtEnd(done);
        var phi = _b.Phi(L.Ptr, "enum.name");
        IrBuilder.AddIncoming(phi, LlvmContext.Null(L.Ptr), origin);
        foreach (var (value, block) in phiValues)
            IrBuilder.AddIncoming(phi, value, block);
        return phi;
    }

    private LLVMValueRef? TryEnumStatic(IInvocationOperation inv, IMethodSymbol target)
    {
        var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToList();
        INamedTypeSymbol enumType;
        if (target.IsGenericMethod)
        {
            if (S(target.TypeArguments[0]) is not INamedTypeSymbol { TypeKind: TypeKind.Enum } generic) return null;
            enumType = generic;
        }
        else
        {
            // The Type overloads (Enum.GetValues(typeof(Color))): with a typeof operand they are the
            // generic ones in disguise; the leading Type argument is dropped.
            if (target.Parameters.FirstOrDefault()?.Type is not { Name: "Type", ContainingNamespace.Name: "System" }) return null;
            if (ExactTypeOf(args[0].Value) is not { } typeOperand || S(typeOperand) is not INamedTypeSymbol { TypeKind: TypeKind.Enum } named || _m.IsCanonDependent(named))
            {
                // Configuration.Binder and similar pass a run-time Type into Enum.Parse/IsDefined:
                // lower to a corelib helper (NotSupportedException until a full run-time enum table exists)
                // so those libraries compile; programs that only bind non-enum properties never call it.
                if (target.Name is "Parse" && args.Count is 2 or 3)
                {
                    var typeArg = EmitValue(args[0].Value);
                    var text = Coerce(EmitValue(args[1].Value), TypeOf(args[1].Value), S(args[1].Parameter!.Type));
                    // The ReadOnlySpan<char> overload (EnumConverter parses the pieces of a flag list): the string with those chars.
                    if (S(args[1].Parameter!.Type) is INamedTypeSymbol { Name: "ReadOnlySpan", ContainingNamespace.Name: "System" })
                        text = CallCoreLib("EnumRuntime", "SpanText", text);
                    var ignore = args.Count == 3
                        ? Coerce(EmitValue(args[2].Value), TypeOf(args[2].Value), S(args[2].Parameter!.Type))
                        : L.False;
                    return CallCoreLib("EnumRuntime", "Parse", typeArg, text, ignore);
                }
                if (target.Name is "IsDefined" && args.Count == 2)
                    return CallCoreLib("EnumRuntime", "IsDefined", EmitValue(args[0].Value), EmitValue(args[1].Value));
                if (target.Name is "GetUnderlyingType" && args.Count == 1)
                    return CallCoreLib("TypeExtras", "EnumUnderlyingType", EmitValue(args[0].Value));
                if (target.Name is "GetValuesAsUnderlyingType" && args.Count == 1)
                    return CallCoreLib("EnumRuntime", "GetValuesAsUnderlyingType", EmitValue(args[0].Value));
                if (target.Name is "GetValues" or "GetNames" or "IsDefined" or "Parse" or "GetUnderlyingType")
                    throw CompileError.Unsupported($"Enum.{target.Name} with a Type that is not typeof(an enum)", inv);
                return null;
            }
            enumType = named;
            args.RemoveAt(0);
            if (TryEnumTypeOverload(inv, target, enumType, args) is { } handled) return handled;
            if (target.Name is not ("GetValues" or "GetValuesAsUnderlyingType" or "GetNames" or "Parse")) return null;  // GetName(Type, object): Intrinsics
        }
        var underlying = enumType.EnumUnderlyingType!;
        var valueType = T.Value(underlying);
        var bits = (int)valueType.IntWidth;
        var signed = TypeMapper.IsSigned(underlying);
        LLVMValueRef Arg(int i) => Coerce(EmitValue(args[i].Value), TypeOf(args[i].Value), S(args[i].Parameter!.Type));
        // The text to parse: a ReadOnlySpan<char> overload's span as the string with its chars (the runtime parses strings).
        LLVMValueRef Text(int i) => S(args[i].Parameter!.Type) is INamedTypeSymbol { Name: "ReadOnlySpan", ContainingNamespace.Name: "System" }
            ? CallCoreLib("EnumRuntime", "SpanText", Arg(i)) : Arg(i);
        LLVMValueRef Narrow(LLVMValueRef v64) => bits == 64 ? v64 : _b.Cast(LLVMOpcode.Trunc, v64, valueType);
        LLVMValueRef[] Table()
        {
            var (values, names, count) = _m.EnumTable(enumType);
            return [values, names, L.ConstInt(L.I32, count), L.ConstInt(L.I32, bits), signed ? L.True : L.False];
        }

        switch (target.Name, args.Count)
        {
            case ("TryParse", 2 or 3) when target.IsGenericMethod:
            {
                var s = Text(0);
                var ignoreCase = args.Count == 3 ? Arg(1) : L.False;
                var temp = NewTemp(L.I64, "enum.parsed");
                var ok = CallCoreLib("EnumRuntime", "TryParseTable", [s, ignoreCase, .. Table(), temp]);
                _b.Store(Narrow(_b.Load(L.I64, temp)), AddressOf(args[^1].Value));
                return ok;
            }
            case ("Parse", 1 or 2):
            {
                var s = Text(0);
                var ignoreCase = args.Count == 2 ? Arg(1) : L.False;
                if (!target.IsGenericMethod)  // Enum.Parse(Type, string): the parsed value, boxed
                    return Box(Narrow(CallCoreLib("EnumRuntime", "ParseTable", [s, ignoreCase, .. Table()])), enumType, inv);
                return Narrow(CallCoreLib("EnumRuntime", "ParseTable", [s, ignoreCase, .. Table()]));
            }
            case ("GetValues" or "GetValuesAsUnderlyingType", 0):
            {
                var members = _m.EnumMembers(enumType);
                var array = NewArray(target.Name == "GetValuesAsUnderlyingType" ? underlying : enumType, L.ConstInt(L.I64, members.Count));
                for (var i = 0; i < members.Count; i++)
                    StoreValue(L.ConstUInt(valueType, members[i].Raw),
                        _b.InBoundsGep(T.ArrayHeader(valueType), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, i)]));
                return array;
            }
            case ("GetNames", 0):
            {
                var members = _m.EnumMembers(enumType);
                var array = NewArray(_m.Compilation.GetSpecialType(SpecialType.System_String), L.ConstInt(L.I64, members.Count));
                for (var i = 0; i < members.Count; i++)
                    _b.Store(_m.StringLiteral(members[i].Name),
                        _b.InBoundsGep(T.ArrayHeader(L.Ptr), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, i)]));
                return array;
            }
            case ("IsDefined", 1) or ("GetName", 1):
            {
                var v = Arg(0);
                var members = DistinctEnumMembers(enumType);
                return target.Name == "IsDefined"
                    ? EmitEnumIsDefined(v, valueType, members)
                    : EmitEnumGetName(v, valueType, members);
            }
        }
        return null;
    }
    /// <summary>Type overloads without a generic counterpart: GetUnderlyingType, IsDefined(Type, object).</summary>
    private LLVMValueRef? TryEnumTypeOverload(IInvocationOperation inv, IMethodSymbol target, INamedTypeSymbol enumType, List<IArgumentOperation> args)
    {
        var underlying = enumType.EnumUnderlyingType!;
        switch (target.Name)
        {
            case "GetUnderlyingType":
                return TypeObject(underlying, inv);
            case "IsDefined":
            {
                // The value is a boxed enum of this type, a boxed integer of its underlying type, or a name.
                var raw = args[0].Value;
                while (true)
                {
                    if (raw is IConversionOperation { Operand.Type: not null } c && (c.Operand.Type.IsValueType || c.Operand.Type.SpecialType == SpecialType.System_String)) raw = c.Operand;
                    else if (raw is IlValueOperation { BoxedFrom: { } boxed }) raw = boxed; // IL's `box E`
                    else break;
                }
                // IL passes a string to the object parameter as is.
                if (raw is IlValueOperation { EntryType.SpecialType: SpecialType.System_String, Type.SpecialType: SpecialType.System_Object } passed)
                    raw = new IlValueOperation(passed.Syntax, passed.EntryType!, passed.Emit);
                var type = TypeOf(raw);
                if (type?.SpecialType == SpecialType.System_String)
                {
                    var name = EmitValue(raw);
                    NullCheck(name);
                    LLVMValueRef any = L.False;
                    foreach (var (_, n) in _m.EnumMembers(enumType))
                        any = _b.BinOp(LLVMOpcode.Or, any, CallRuntime("csrt_string_equals", L.I1, [L.Ptr, L.Ptr], name, _m.StringLiteral(n)));
                    return any;
                }
                if (!SymbolEqualityComparer.Default.Equals(type, enumType) && !SymbolEqualityComparer.Default.Equals(type, underlying))
                    throw CompileError.Unsupported($"Enum.IsDefined with a value of type '{type}' (only '{enumType}', '{underlying}' or string)", inv);
                var v = EmitValue(raw);
                var valueType = T.Value(underlying);
                return EmitEnumIsDefined(v, valueType, DistinctEnumMembers(enumType));
            }
        }
        return null;
    }
}
