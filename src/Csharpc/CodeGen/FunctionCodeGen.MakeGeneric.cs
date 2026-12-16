using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

public sealed partial class FunctionCodeGen
{
    private Dictionary<ILocalSymbol, List<ModuleCodeGen.TypeValueExpr>>? _sourceLocalTypeExprs;
    private Dictionary<CaptureId, List<ModuleCodeGen.TypeValueExpr>>? _sourceCaptureTypeExprs;
    private Dictionary<ILocalSymbol, List<ModuleCodeGen.MethodValueExpr>>? _sourceLocalMethodExprs;
    private Dictionary<CaptureId, List<ModuleCodeGen.MethodValueExpr>>? _sourceCaptureMethodExprs;
    private Dictionary<IOperation, int>? _sourceMakeGenericSiteIds;
    private Dictionary<int, int>? _ilLocalArraySlotIds;
    private Dictionary<int, ModuleCodeGen.TypeValueExpr[]>? _ilLocalGenericArgOwners;

    private bool IsMethodInfoType(ITypeSymbol? type) =>
        type is not null
        && _m.CoreLib.Unmap(type) is { Name: "MethodInfo" or "MethodBase", ContainingNamespace: { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };

    private static bool IsTypeArray(ITypeSymbol? type) =>
        type is IArrayTypeSymbol { Rank: 1, ElementType: var el } && IsSystemType(el);

    private int EnsureSourceMakeGenericTypeSite(IInvocationOperation inv)
    {
        _sourceMakeGenericSiteIds ??= new(ReferenceEqualityComparer.Instance);
        if (_sourceMakeGenericSiteIds.TryGetValue(inv, out var existing)) return existing;
        var recExprs = ExtractSourceTypeExprs(inv.Instance);
        var (slots, unknownArr) = ExtractSourceTypeArgs(inv.Arguments[0].Value);
        var siteId = _m.RecordMakeGenericTypeSite(_method, recExprs, slots, unknownArr);
        _sourceMakeGenericSiteIds[inv] = siteId;
        return siteId;
    }

    private ModuleCodeGen.TypeValueExpr MakeDirectTypeExpr(ITypeSymbol type)
    {
        var st = S(type);
        return new ModuleCodeGen.DirectTypeExpr(st, _m.IsCanonDependent(st) ? _method : null);
    }

    private ModuleCodeGen.UnknownTypeExpr MakeUnknownTypeExpr() =>
        new(ModuleCodeGen.EnclosingTestScope(_method));

    private static IOperation UnwrapFlowConversion(IOperation? op)
    {
        while (op is IConversionOperation conv) op = conv.Operand;
        return op!;
    }

    private static string? ConstantStringArg(ImmutableArray<IArgumentOperation> args, int ordinal)
    {
        foreach (var a in args)
            if (a.Parameter?.Ordinal == ordinal && a.Value.ConstantValue is { HasValue: true, Value: string s })
                return s;
        return null;
    }

    private List<ModuleCodeGen.TypeValueExpr> ExtractSourceTypeExprs(IOperation? raw)
    {
        if (raw is null) return [MakeUnknownTypeExpr()];
        var op = UnwrapFlowConversion(raw);
        switch (op)
        {
            case ITypeOfOperation t:
                return [MakeDirectTypeExpr(t.TypeOperand)];
            case IFieldReferenceOperation f when IsSystemType(f.Field.Type):
                return [new ModuleCodeGen.StaticFieldTypeExpr(S(f.Field))];
            case IParameterReferenceOperation p when _method is not null && IsSystemType(p.Parameter.Type):
                return [new ModuleCodeGen.MethodParamTypeExpr(_method, p.Parameter.Ordinal)];
            case ILocalReferenceOperation l:
                if (_sourceLocalTypeExprs is not null && _sourceLocalTypeExprs.TryGetValue(l.Local, out var known) && known.Count > 0)
                    return [.. known];
                if (KnownTypeofValues(l) is { Count: > 0 } fallbackTypes)
                    return [.. fallbackTypes.Select(MakeDirectTypeExpr)];
                return [MakeUnknownTypeExpr()];
            case IFlowCaptureReferenceOperation cap:
                if (_sourceCaptureTypeExprs is not null && _sourceCaptureTypeExprs.TryGetValue(cap.Id, out var capList) && capList.Count > 0)
                    return [.. capList];
                return [MakeUnknownTypeExpr()];
            case IArrayElementReferenceOperation elem when elem.Indices.Length == 1:
            {
                int? index = elem.Indices[0].ConstantValue is { HasValue: true, Value: int idx } ? idx : null;
                var arrOp = UnwrapFlowConversion(elem.ArrayReference);
                if (arrOp is IInvocationOperation getArgsInv && S(getArgsInv.TargetMethod) is { Name: "GetGenericArguments" } && IsSystemType(getArgsInv.TargetMethod.ContainingType))
                {
                    var ownerExprs = ExtractSourceTypeExprs(getArgsInv.Instance);
                    return [.. ownerExprs.Select(e => (ModuleCodeGen.TypeValueExpr)new ModuleCodeGen.GenericArgOfTypeExpr(e, index))];
                }
                return [MakeUnknownTypeExpr()];
            }
            case IInvocationOperation inv:
            {
                var target = S(inv.TargetMethod);
                if (target.Name == "GetTypeInfo" && target.ContainingType is { Name: "IntrospectionExtensions" } && inv.Arguments.Length == 1)
                    return ExtractSourceTypeExprs(inv.Arguments[0].Value);
                if (target.Name == "MakeGenericType" && IsSystemType(target.ContainingType) && inv.Arguments.Length == 1)
                    return [new ModuleCodeGen.MakeGenericSiteTypeExpr(EnsureSourceMakeGenericTypeSite(inv))];
                if (IsGetTypeByName(target) && ConstantStringArg(inv.Arguments, 0) is { } typeName
                    && ResolveConstantGetTypeName(typeName) is { } byName)
                    return [MakeDirectTypeExpr(byName)];
                if ((_m.IsUserMethod(target) || target.MethodKind == MethodKind.LocalFunction) && !target.IsVirtual && !target.IsAbstract && IsSystemType(target.ReturnType))
                    return [new ModuleCodeGen.MethodReturnTypeExpr(target)];
                return [MakeUnknownTypeExpr()];
            }
            default:
                return [MakeUnknownTypeExpr()];
        }
    }

    private List<ModuleCodeGen.MethodValueExpr> ExtractSourceMethodExprs(IOperation? raw)
    {
        if (raw is null) return [ModuleCodeGen.UnknownMethodExpr.Instance];
        var op = UnwrapFlowConversion(raw);
        switch (op)
        {
            case IFieldReferenceOperation f when IsMethodInfoType(f.Field.Type):
                return [new ModuleCodeGen.StaticFieldMethodExpr(S(f.Field))];
            case IParameterReferenceOperation p when _method is not null && IsMethodInfoType(p.Parameter.Type):
                return [new ModuleCodeGen.MethodParamMethodExpr(_method, p.Parameter.Ordinal)];
            case ILocalReferenceOperation l:
                if (_sourceLocalMethodExprs is not null && _sourceLocalMethodExprs.TryGetValue(l.Local, out var known) && known.Count > 0)
                    return [.. known];
                return [ModuleCodeGen.UnknownMethodExpr.Instance];
            case IFlowCaptureReferenceOperation cap:
                if (_sourceCaptureMethodExprs is not null && _sourceCaptureMethodExprs.TryGetValue(cap.Id, out var capList) && capList.Count > 0)
                    return [.. capList];
                return [ModuleCodeGen.UnknownMethodExpr.Instance];
            case IInvocationOperation inv:
            {
                var target = S(inv.TargetMethod);
                if (IsSystemType(target.ContainingType) && target.Name == "GetMethod")
                {
                    var name = ConstantStringArg(inv.Arguments, 0);
                    return [new ModuleCodeGen.NamedMethodLookupExpr([.. ExtractSourceTypeExprs(inv.Instance)], name)];
                }
                if (target.ContainingType is { Name: "TypeInfo", ContainingNamespace.Name: "Reflection" } && target.Name == "GetDeclaredMethod")
                {
                    var name = ConstantStringArg(inv.Arguments, 0);
                    return [new ModuleCodeGen.NamedMethodLookupExpr([.. ExtractSourceTypeExprs(inv.Instance)], name)];
                }
                if (IsSystemType(target.ContainingType) && target.Name == "GetMemberWithSameMetadataDefinitionAs" && inv.Arguments.Length == 1)
                {
                    var rec = ExtractSourceTypeExprs(inv.Instance);
                    var memberExprs = ExtractSourceMethodExprs(inv.Arguments[0].Value);
                    return [.. memberExprs.Select(m => (ModuleCodeGen.MethodValueExpr)new ModuleCodeGen.SameMetadataMethodExpr([.. rec], m))];
                }
                return [ModuleCodeGen.UnknownMethodExpr.Instance];
            }
            default:
                return [ModuleCodeGen.UnknownMethodExpr.Instance];
        }
    }

    private (IReadOnlyList<ModuleCodeGen.TypeValueExpr>[]? Slots, IReadOnlyList<ModuleCodeGen.TypeValueExpr>? UnknownArray) ExtractSourceTypeArgs(IOperation? raw)
    {
        if (raw is null) return (null, [MakeUnknownTypeExpr()]);
        var op = UnwrapFlowConversion(raw);
        if (op is IArrayCreationOperation arr)
        {
            if (arr.Initializer is { ElementValues: var elements })
            {
                var slots = new IReadOnlyList<ModuleCodeGen.TypeValueExpr>[elements.Length];
                for (var i = 0; i < elements.Length; i++)
                    slots[i] = ExtractSourceTypeExprs(elements[i]);
                return (slots, null);
            }
            return (null, [MakeUnknownTypeExpr()]);
        }
        return (null, ExtractSourceTypeExprs(op));
    }

    private void RecordSourceReturnFlow(IOperation? value)
    {
        if (_method is null || value is null || !IsSystemType(_method.ReturnType)) return;
        _m.NoteMethodReturnTypeSources(_method, ExtractSourceTypeExprs(value));
    }

    private void RecordSourceCaptureFlow(IFlowCaptureOperation capture)
    {
        var type = TypeOf(capture.Value);
        if (IsSystemType(type))
        {
            _sourceCaptureTypeExprs ??= new();
            _sourceCaptureTypeExprs[capture.Id] = ExtractSourceTypeExprs(capture.Value);
        }
        else if (IsMethodInfoType(type))
        {
            _sourceCaptureMethodExprs ??= new();
            _sourceCaptureMethodExprs[capture.Id] = ExtractSourceMethodExprs(capture.Value);
        }
    }

    private void RecordSourceAssignmentFlow(ISimpleAssignmentOperation a)
    {
        var targetType = TypeOf(a.Target);
        if (IsSystemType(targetType))
        {
            var exprs = ExtractSourceTypeExprs(a.Value);
            if (a.Target is ILocalReferenceOperation l)
            {
                (_sourceLocalTypeExprs ??= new(SymbolEqualityComparer.Default)).TryGetValue(l.Local, out var list);
                if (list is null) _sourceLocalTypeExprs[l.Local] = list = [];
                foreach (var e in exprs) if (!list.Contains(e)) list.Add(e);
            }
            else if (a.Target is IFieldReferenceOperation f)
            {
                _m.NoteStaticFieldTypeSources(S(f.Field), exprs);
            }
        }
        else if (IsMethodInfoType(targetType))
        {
            var mExprs = ExtractSourceMethodExprs(a.Value);
            if (a.Target is ILocalReferenceOperation l)
            {
                (_sourceLocalMethodExprs ??= new(SymbolEqualityComparer.Default)).TryGetValue(l.Local, out var list);
                if (list is null) _sourceLocalMethodExprs[l.Local] = list = [];
                foreach (var e in mExprs) if (!list.Contains(e)) list.Add(e);
            }
            else if (a.Target is IFieldReferenceOperation f)
            {
                _m.NoteStaticFieldMethodSources(S(f.Field), mExprs);
            }
        }
    }

    private void RecordSourceMakeGenericAndFlow(IMethodSymbol target, IInvocationOperation inv)
    {
        if (inv.Arguments.Length > 0 && (_m.IsUserMethod(target) || target.MethodKind == MethodKind.LocalFunction))
        {
            foreach (var arg in inv.Arguments)
            {
                if (arg.Parameter is not { } param) continue;
                if (IsSystemType(param.Type))
                    _m.NoteMethodParamTypeSources(target, param.Ordinal, ExtractSourceTypeExprs(arg.Value));
                else if (IsMethodInfoType(param.Type))
                    _m.NoteMethodParamMethodSources(target, param.Ordinal, ExtractSourceMethodExprs(arg.Value));
            }
        }

        if (target.Name == "MakeGenericType" && IsSystemType(target.ContainingType) && inv.Arguments.Length == 1)
        {
            EnsureSourceMakeGenericTypeSite(inv);
            return;
        }

        if (target.Name == "MakeGenericMethod" && IsMethodInfoType(target.ContainingType) && inv.Arguments.Length == 1)
        {
            var methodExprs = ExtractSourceMethodExprs(inv.Instance);
            var (slots, unknownArr) = ExtractSourceTypeArgs(inv.Arguments[0].Value);
            _m.RecordMakeGenericMethodSite(_method, methodExprs, slots, unknownArr);
            return;
        }

        if (inv.Instance is not null && target.ContainingType is { Name: "Type" or "TypeInfo" })
        {
            var kinds = MemberQueryDamKinds(target.Name);
            if (kinds != 0)
            {
                var qName = target.Name is "GetProperty" or "GetMethod" or "GetField" or "GetEvent" or "InvokeMember" or "GetDeclaredMethod" or "GetDeclaredProperty" or "GetDeclaredField" or "GetDeclaredEvent"
                    ? ConstantStringArg(inv.Arguments, 0) : null;
                _m.NoteTypeMemberQuery(ExtractSourceTypeExprs(inv.Instance), _method, kinds, qName);
            }
        }
    }

    private static int MemberQueryDamKinds(string methodName) => methodName switch
    {
        "GetProperty" or "GetProperties" or "GetDeclaredProperty" or "get_DeclaredProperties" => ModuleCodeGen.DamProperties,
        "GetMethod" or "GetMethods" or "GetDeclaredMethod" or "get_DeclaredMethods" => ModuleCodeGen.DamMethods,
        "GetConstructor" or "GetConstructors" or "get_DeclaredConstructors" => ModuleCodeGen.DamConstructors,
        "GetField" or "GetFields" or "GetDeclaredField" or "get_DeclaredFields" => ModuleCodeGen.DamFields,
        "GetEvent" or "GetEvents" or "GetDeclaredEvent" or "get_DeclaredEvents" => ModuleCodeGen.DamEvents,
        "GetMember" or "GetMembers" or "GetDefaultMembers" or "GetMemberWithSameMetadataDefinitionAs" or "get_DeclaredMembers" =>
            ModuleCodeGen.DamMethods | ModuleCodeGen.DamConstructors | ModuleCodeGen.DamProperties | ModuleCodeGen.DamFields | ModuleCodeGen.DamEvents,
        "InvokeMember" => ModuleCodeGen.DamMethods | ModuleCodeGen.DamConstructors | ModuleCodeGen.DamProperties | ModuleCodeGen.DamFields,
        _ => 0,
    };

    // ---- IL front-end tracking ----

    private ModuleCodeGen.TypeValueExpr[] IlTypeExprsOf(IlEntry entry)
    {
        if (entry.TypeSources is { Length: > 0 } ts) return ts;
        if (entry.Symbol is ITypeSymbol sym) return [MakeDirectTypeExpr(sym)];
        if (entry.FromLocal is int loc && _method is not null)
            return [new ModuleCodeGen.LocalTypeExpr(_method, loc)];
        return [MakeUnknownTypeExpr()];
    }

    private ModuleCodeGen.MethodValueExpr[] IlMethodExprsOf(IlEntry entry)
    {
        if (entry.MethodSources is { Length: > 0 } ms) return ms;
        if (entry.MethodFromLocal is int loc && _method is not null)
            return [new ModuleCodeGen.LocalMethodExpr(_method, loc)];
        return [ModuleCodeGen.UnknownMethodExpr.Instance];
    }

    private void RecordIlReturnFlow(IlEntry value)
    {
        if (_method is null || !IsSystemType(_method.ReturnType)) return;
        _m.NoteMethodReturnTypeSources(_method, IlTypeExprsOf(value));
    }

    private void RecordIlTransferFlow(IlBlock target, List<IlEntry> values, bool first)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (IsSystemType(v.Type) || v.TypeSources is not null || v.Symbol is ITypeSymbol || v.FromLocal is not null)
            {
                target.EntryTypeSources ??= new List<ModuleCodeGen.TypeValueExpr>?[values.Count];
                var list = target.EntryTypeSources[i] ??= [];
                foreach (var e in IlTypeExprsOf(v))
                    if (!list.Contains(e)) list.Add(e);
            }
            if (IsMethodInfoType(v.Type) || v.MethodSources is not null || v.MethodFromLocal is not null)
            {
                target.EntryMethodSources ??= new List<ModuleCodeGen.MethodValueExpr>?[values.Count];
                var list = target.EntryMethodSources[i] ??= [];
                foreach (var e in IlMethodExprsOf(v))
                    if (!list.Contains(e)) list.Add(e);
            }
            if (v.ArraySlotId is int arrId)
            {
                target.EntryArraySlotIds ??= new int?[values.Count];
                if (first) target.EntryArraySlotIds[i] = arrId;
                else if (target.EntryArraySlotIds[i] != arrId) target.EntryArraySlotIds[i] = null;
            }
            else if (!first && target.EntryArraySlotIds is not null)
            {
                target.EntryArraySlotIds[i] = null;
            }
            if (v.GenericArgOwnerSources is { Length: > 0 } gaOwners)
            {
                target.EntryGenericArgOwnerSources ??= new List<ModuleCodeGen.TypeValueExpr>?[values.Count];
                var list = target.EntryGenericArgOwnerSources[i] ??= [];
                foreach (var e in gaOwners)
                    if (!list.Contains(e)) list.Add(e);
            }
            else if (!first && target.EntryGenericArgOwnerSources?[i] is { } existingGa)
            {
                var unk = MakeUnknownTypeExpr();
                if (!existingGa.Contains(unk))
                    existingGa.Add(unk);
            }
        }
    }

    private void RecordIlArrayStoreFlow(IlEntry array, IlEntry index, IlEntry value)
    {
        var arrId = array.ArraySlotId;
        if (arrId is null && array.FromLocal is int loc && _ilLocalArraySlotIds is not null && _ilLocalArraySlotIds.TryGetValue(loc, out var locArr))
            arrId = locArr;
        if (arrId is not int id) return;
        if (index.Constant is int idx && idx >= 0)
            _m.NoteTrackedTypeArrayElement(id, idx, IlTypeExprsOf(value));
        else
            _m.NoteTrackedTypeArrayUnknown(id);
    }

    private IlEntry AttachIlTypeFlowResult(IMethodSymbol method, IlEntry? receiver, IlEntry[] args, IlEntry result)
    {
        var owner = _m.CoreLib.Unmap(method.ContainingType);
        // Flow through the program's own methods is keyed on the method as this body calls it (Register<!!0> in Wrap<Atom> is
        // Register<Atom>), the same symbol the callee's own body records its returns and parameter uses under.
        var userMethod = _m.IsUserMethod(method) || method.MethodKind == MethodKind.LocalFunction;
        var flowMethod = userMethod ? S(method) : method;

        if (args.Length > 0 && userMethod)
        {
            var parameters = flowMethod.Parameters;
            for (var i = 0; i < parameters.Length && i < args.Length; i++)
            {
                if (IsSystemType(parameters[i].Type))
                    _m.NoteMethodParamTypeSources(flowMethod, parameters[i].Ordinal, IlTypeExprsOf(args[i]));
                else if (IsMethodInfoType(parameters[i].Type))
                    _m.NoteMethodParamMethodSources(flowMethod, parameters[i].Ordinal, IlMethodExprsOf(args[i]));
            }
        }

        if (method.Name == "MakeGenericType" && IsSystemType(owner) && receiver is { } mgRec && args.Length == 1)
        {
            var recExprs = IlTypeExprsOf(mgRec);
            var arg = args[0];
            int siteId;
            if (arg.ArraySlotId is int arrId)
                siteId = _m.RecordMakeGenericTypeFromTrackedArray(_method, recExprs, arrId);
            else if (arg.FromLocal is int locId && _ilLocalArraySlotIds is not null && _ilLocalArraySlotIds.TryGetValue(locId, out var locArrId))
                siteId = _m.RecordMakeGenericTypeFromTrackedArray(_method, recExprs, locArrId);
            else
                siteId = _m.RecordMakeGenericTypeSite(_method, recExprs, null, IlTypeExprsOf(arg));
            return result with { TypeSources = [new ModuleCodeGen.MakeGenericSiteTypeExpr(siteId)] };
        }

        if (method.Name == "MakeGenericMethod" && IsMethodInfoType(owner) && receiver is { } mmRec && args.Length == 1)
        {
            var targetExprs = IlMethodExprsOf(mmRec);
            var arg = args[0];
            if (arg.ArraySlotId is int arrId)
                _m.RecordMakeGenericMethodFromTrackedArray(_method, targetExprs, arrId);
            else if (arg.FromLocal is int locId && _ilLocalArraySlotIds is not null && _ilLocalArraySlotIds.TryGetValue(locId, out var locArrId))
                _m.RecordMakeGenericMethodFromTrackedArray(_method, targetExprs, locArrId);
            else
                _m.RecordMakeGenericMethodSite(_method, targetExprs, null, IlTypeExprsOf(arg));
            return result;
        }

        if (receiver is { } queryRec && (IsSystemType(owner) || owner is { Name: "TypeInfo", ContainingNamespace.Name: "Reflection" }))
        {
            var kinds = MemberQueryDamKinds(method.Name);
            if (kinds != 0)
            {
                var qName = method.Name is "GetProperty" or "GetMethod" or "GetField" or "GetEvent" or "InvokeMember" or "GetDeclaredMethod" or "GetDeclaredProperty" or "GetDeclaredField" or "GetDeclaredEvent"
                    && args.Length > 0 && args[0].Constant is string s ? s : null;
                _m.NoteTypeMemberQuery(IlTypeExprsOf(queryRec), _method, kinds, qName);
            }
        }

        if (method.Name == "GetGenericArguments" && IsSystemType(owner) && receiver is { } gaRec)
        {
            var ownerSources = IlTypeExprsOf(gaRec);
            var arrId = _m.NewTrackedTypeArray(null);
            for (var i = 0; i < 4; i++)
                _m.NoteTrackedTypeArrayElement(arrId, i, ownerSources.Select(s => new ModuleCodeGen.GenericArgOfTypeExpr(s, i)));
            _m.NoteTrackedTypeArrayUnknown(arrId);
            return result with { GenericArgOwnerSources = ownerSources, ArraySlotId = arrId };
        }

        if (method.Name == "GetMethod" && IsSystemType(owner) && receiver is { } gmRec)
        {
            var qName = args.Length > 0 && args[0].Constant is string s ? s : null;
            return result with { MethodSources = [new ModuleCodeGen.NamedMethodLookupExpr([.. IlTypeExprsOf(gmRec)], qName)] };
        }

        if (method.Name == "GetDeclaredMethod" && owner is { Name: "TypeInfo", ContainingNamespace.Name: "Reflection" } && receiver is { } dmRec)
        {
            var qName = args.Length > 0 && args[0].Constant is string s ? s : null;
            return result with { MethodSources = [new ModuleCodeGen.NamedMethodLookupExpr([.. IlTypeExprsOf(dmRec)], qName)] };
        }

        if (method.Name == "GetMemberWithSameMetadataDefinitionAs" && IsSystemType(owner) && receiver is { } smRec && args.Length == 1)
        {
            var owners = ImmutableArray.Create(IlTypeExprsOf(smRec));
            return result with { MethodSources = [.. IlMethodExprsOf(args[0]).Select(m => (ModuleCodeGen.MethodValueExpr)new ModuleCodeGen.SameMetadataMethodExpr(owners, m))] };
        }

        if (method.Name == "GetTypeInfo" && owner is { Name: "IntrospectionExtensions" } && args.Length == 1)
            return result with { TypeSources = IlTypeExprsOf(args[0]) };

        if (IsGetTypeByName(method) && args.Length > 0 && args[0].Constant is string typeName
            && ResolveConstantGetTypeName(typeName) is { } byName)
            return result with { TypeSources = [MakeDirectTypeExpr(byName)], Symbol = byName };

        if (userMethod && !method.IsVirtual && !method.IsAbstract && IsSystemType(method.ReturnType) && result.TypeSources is null && result.Symbol is null)
            return result with { TypeSources = [new ModuleCodeGen.MethodReturnTypeExpr(flowMethod)] };

        return result;
    }

    private INamedTypeSymbol? ResolveConstantGetTypeName(string name)
    {
        var comma = name.IndexOf(',');
        if (comma >= 0 && name.IndexOf('[') < 0)
        {
            var assemblyPart = name[(comma + 1)..];
            var assemblyComma = assemblyPart.IndexOf(',');
            _m.NoteAssemblyNamedInTypeName((assemblyComma < 0 ? assemblyPart : assemblyPart[..assemblyComma]).Trim());
            name = name[..comma];
        }
        if (name.IndexOfAny(['[', '*', '&']) >= 0) return null;
        return _m.Compilation.GetTypeByMetadataName(name.Trim()) is { TypeKind: not TypeKind.Error } resolved
            ? (resolved.IsGenericType ? resolved.OriginalDefinition : resolved) : null;
    }
}
