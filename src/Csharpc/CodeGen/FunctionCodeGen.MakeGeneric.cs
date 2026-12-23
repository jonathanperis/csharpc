using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

public sealed partial class FunctionCodeGen
{
    private Dictionary<ILocalSymbol, int>? _sourceLocalSlots;
    private Dictionary<CaptureId, int>? _sourceCaptureSlots;
    private Dictionary<ILocalSymbol, int>? _sourceLocalTypeArraySlots;
    private Dictionary<CaptureId, int>? _sourceCaptureTypeArraySlots;
    private Dictionary<CaptureId, List<(string? Key, IReadOnlyList<ModuleCodeGen.TypeValueExpr> Exprs)>>? _sourceCaptureKeyedStores;
    private Dictionary<IOperation, int>? _sourceMakeGenericSiteIds;
    private Dictionary<int, int>? _ilLocalArraySlotIds;

    private int SourceLocalSlot(ILocalSymbol local)
    {
        var map = _sourceLocalSlots ??= new(SymbolEqualityComparer.Default);
        if (!map.TryGetValue(local, out var slot))
            map[local] = slot = map.Count;
        return slot;
    }

    private int SourceCaptureSlot(CaptureId id)
    {
        var map = _sourceCaptureSlots ??= [];
        if (!map.TryGetValue(id, out var slot))
            map[id] = slot = -(map.Count + 1);
        return slot;
    }

    private int SourceLocalTypeArraySlot(ILocalSymbol local)
    {
        var map = _sourceLocalTypeArraySlots ??= new(SymbolEqualityComparer.Default);
        if (!map.TryGetValue(local, out var id))
            map[local] = id = _m.NewTrackedTypeArray(null);
        return id;
    }

    private int SourceCaptureTypeArraySlot(CaptureId captureId)
    {
        var map = _sourceCaptureTypeArraySlots ??= [];
        if (!map.TryGetValue(captureId, out var id))
            map[captureId] = id = _m.NewTrackedTypeArray(null);
        return id;
    }

    private int LocalTypeArraySlot(int index)
    {
        var map = _ilLocalArraySlotIds ??= [];
        if (!map.TryGetValue(index, out var id))
            map[index] = id = _m.NewTrackedTypeArray(null);
        return id;
    }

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
        int siteId;
        if (ExtractSourceTypeArrayId(inv.Arguments[0].Value) is int arrId)
            siteId = _m.RecordMakeGenericTypeFromTrackedArray(_method, recExprs, arrId);
        else
        {
            var (slots, unknownArr) = ExtractSourceTypeArgs(inv.Arguments[0].Value);
            siteId = _m.RecordMakeGenericTypeSite(_method, recExprs, slots, unknownArr);
        }
        _sourceMakeGenericSiteIds[inv] = siteId;
        return siteId;
    }

    private ModuleCodeGen.TypeValueExpr MakeDirectTypeExpr(ITypeSymbol type)
    {
        var st = S(type);
        return new ModuleCodeGen.DirectTypeExpr(st, _m.IsCanonDependent(st) ? _method : null);
    }

    private static readonly ModuleCodeGen.MethodValueExpr[] s_unknownMethodExpr = [ModuleCodeGen.UnknownMethodExpr.Instance];
    private (INamedTypeSymbol? Scope, ModuleCodeGen.TypeValueExpr[] Exprs) _unknownTypeExprCache;
    private bool _hasUnknownTypeExprCache;

    private ModuleCodeGen.UnknownTypeExpr MakeUnknownTypeExpr() =>
        new(ModuleCodeGen.EnclosingTestScope(_method));

    private ModuleCodeGen.TypeValueExpr[] UnknownTypeExprArray()
    {
        var scope = ModuleCodeGen.EnclosingTestScope(_method);
        if (_hasUnknownTypeExprCache && ReferenceEquals(_unknownTypeExprCache.Scope, scope))
            return _unknownTypeExprCache.Exprs;
        var arr = new ModuleCodeGen.TypeValueExpr[] { new ModuleCodeGen.UnknownTypeExpr(scope) };
        _unknownTypeExprCache = (scope, arr);
        _hasUnknownTypeExprCache = true;
        return arr;
    }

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

    private int? ExtractSourceTypeArrayId(IOperation? raw)
    {
        if (raw is null) return null;
        var op = UnwrapFlowConversion(raw);
        switch (op)
        {
            case ILocalReferenceOperation l when IsTypeArray(S(l.Local.Type)):
                return SourceLocalTypeArraySlot(l.Local);
            case IFlowCaptureReferenceOperation cap when cap.Type is { } capType && IsTypeArray(S(capType)):
                return SourceCaptureTypeArraySlot(cap.Id);
            case IArrayCreationOperation arr when IsTypeArray(TypeOf(arr)):
            {
                if (arr.Initializer is { ElementValues: var elements })
                {
                    var id = _m.NewTrackedTypeArray(elements.Length);
                    for (var i = 0; i < elements.Length; i++)
                        _m.NoteTrackedTypeArrayElement(id, i, ExtractSourceTypeExprs(elements[i]));
                    return id;
                }
                if (arr.DimensionSizes is [var dim] && dim.ConstantValue is { HasValue: true, Value: int len } && len >= 0)
                    return _m.NewTrackedTypeArray(len);
                return null;
            }
            case ICollectionExpressionOperation col when IsTypeArray(TypeOf(col)):
            {
                if (col.Elements.Any(e => e is ISpreadOperation)) return null;
                var id = _m.NewTrackedTypeArray(col.Elements.Length);
                for (var i = 0; i < col.Elements.Length; i++)
                    _m.NoteTrackedTypeArrayElement(id, i, ExtractSourceTypeExprs(col.Elements[i]));
                return id;
            }
            case IInvocationOperation inv when S(inv.TargetMethod) is { Name: "GetGenericArguments" } && IsSystemType(inv.TargetMethod.ContainingType):
            {
                var id = _m.NewTrackedTypeArray(null);
                _m.NoteTrackedTypeArrayGenericArgOwners(id, ExtractSourceTypeExprs(inv.Instance));
                return id;
            }
            case IConditionalOperation cond when IsTypeArray(TypeOf(cond)):
            {
                var id = _m.NewTrackedTypeArray(null);
                if (ExtractSourceTypeArrayId(cond.WhenTrue) is int tId) _m.MergeTrackedTypeArray(id, tId);
                else _m.NoteTrackedTypeArrayUnknown(id);
                if (ExtractSourceTypeArrayId(cond.WhenFalse) is int fId) _m.MergeTrackedTypeArray(id, fId);
                else _m.NoteTrackedTypeArrayUnknown(id);
                return id;
            }
            default:
                return null;
        }
    }

    private IReadOnlyList<ModuleCodeGen.TypeValueExpr> ExtractSourceTypeExprs(IOperation? raw)
    {
        if (raw is null) return UnknownTypeExprArray();
        var op = UnwrapFlowConversion(raw);
        switch (op)
        {
            case ITypeOfOperation t:
                return [MakeDirectTypeExpr(t.TypeOperand)];
            case IFieldReferenceOperation f when IsSystemType(f.Field.Type):
                return [new ModuleCodeGen.StaticFieldTypeExpr(S(f.Field))];
            case IParameterReferenceOperation p when _method is not null && IsSystemType(p.Parameter.Type):
                return [new ModuleCodeGen.MethodParamTypeExpr(_method, p.Parameter.Ordinal)];
            case ILocalReferenceOperation l when _method is not null && IsSystemType(l.Local.Type):
                return [new ModuleCodeGen.LocalTypeExpr(_method, SourceLocalSlot(l.Local))];
            case ILocalReferenceOperation l:
                if (KnownTypeofValues(l) is { Count: > 0 } fallbackTypes)
                {
                    var arr = new ModuleCodeGen.TypeValueExpr[fallbackTypes.Count];
                    for (var i = 0; i < fallbackTypes.Count; i++) arr[i] = MakeDirectTypeExpr(fallbackTypes[i]);
                    return arr;
                }
                return UnknownTypeExprArray();
            case IFlowCaptureReferenceOperation cap when _method is not null && IsSystemType(cap.Type):
                return [new ModuleCodeGen.LocalTypeExpr(_method, SourceCaptureSlot(cap.Id))];
            case IArrayElementReferenceOperation elem when elem.Indices.Length == 1:
            {
                int? index = elem.Indices[0].ConstantValue is { HasValue: true, Value: int idx } ? idx : null;
                if (ExtractSourceTypeArrayId(elem.ArrayReference) is int arrId)
                    return [new ModuleCodeGen.ArrayElementTypeExpr(arrId, index)];
                return UnknownTypeExprArray();
            }
            case IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var keyArg] } indexer
                when SourceTypeCollectionField(indexer.Instance) is { } collection:
                return [new ModuleCodeGen.KeyedTypeExpr(collection, keyArg.Value.ConstantValue is { HasValue: true, Value: string key } ? key : null)];
            case IPropertyReferenceOperation { Property.IsIndexer: false, Property.GetMethod: { } getter }
                when S(getter) is var sGetter && (_m.IsUserMethod(sGetter) || sGetter.MethodKind == MethodKind.LocalFunction)
                    && !sGetter.IsVirtual && !sGetter.IsAbstract && IsSystemType(sGetter.ReturnType):
                return [new ModuleCodeGen.MethodReturnTypeExpr(sGetter)];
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
                return UnknownTypeExprArray();
            }
            default:
                return UnknownTypeExprArray();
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
            case ILocalReferenceOperation l when _method is not null && IsMethodInfoType(l.Local.Type):
                return [new ModuleCodeGen.LocalMethodExpr(_method, SourceLocalSlot(l.Local))];
            case IFlowCaptureReferenceOperation cap when _method is not null && IsMethodInfoType(cap.Type):
                return [new ModuleCodeGen.LocalMethodExpr(_method, SourceCaptureSlot(cap.Id))];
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
        if (IsSystemType(type) && _method is not null)
        {
            _m.NoteLocalTypeSources(_method, SourceCaptureSlot(capture.Id), ExtractSourceTypeExprs(capture.Value));
        }
        else if (IsMethodInfoType(type) && _method is not null)
        {
            _m.NoteLocalMethodSources(_method, SourceCaptureSlot(capture.Id), ExtractSourceMethodExprs(capture.Value));
        }
        else if (IsTypeArray(type))
        {
            var capArrId = SourceCaptureTypeArraySlot(capture.Id);
            if (ExtractSourceTypeArrayId(capture.Value) is int srcArrId) _m.MergeTrackedTypeArray(capArrId, srcArrId);
            else _m.NoteTrackedTypeArrayUnknown(capArrId);
        }
    }

    private void RecordSourceAssignmentFlow(ISimpleAssignmentOperation a)
    {
        var targetType = TypeOf(a.Target);
        if (IsSystemType(targetType))
        {
            var exprs = ExtractSourceTypeExprs(a.Value);
            if (a.Target is ILocalReferenceOperation l && _method is not null)
            {
                _m.NoteLocalTypeSources(_method, SourceLocalSlot(l.Local), exprs);
            }
            else if (a.Target is IFieldReferenceOperation f)
            {
                _m.NoteStaticFieldTypeSources(S(f.Field), exprs);
            }
            else if (a.Target is IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var keyArg] } indexer)
            {
                var key = keyArg.Value.ConstantValue is { HasValue: true, Value: string k } ? k : null;
                if (SourceTypeCollectionField(indexer.Instance) is { } collection)
                    _m.NoteKeyedTypeSources(collection, key, exprs);
                else if (UnwrapFlowConversion(indexer.Instance) is IFlowCaptureReferenceOperation cap && ModuleCodeGen.IsTypeKeyedCollection(S(cap.Type!)))
                    ((_sourceCaptureKeyedStores ??= []).TryGetValue(cap.Id, out var list) ? list : _sourceCaptureKeyedStores[cap.Id] = []).Add((key, exprs));
            }
            else if (a.Target is IArrayElementReferenceOperation elem && elem.Indices.Length == 1
                && ExtractSourceTypeArrayId(elem.ArrayReference) is int arrId)
            {
                if (elem.Indices[0].ConstantValue is { HasValue: true, Value: int idx } && idx >= 0)
                    _m.NoteTrackedTypeArrayElement(arrId, idx, exprs);
                else
                    _m.NoteTrackedTypeArrayUnknown(arrId);
            }
        }
        else if (IsMethodInfoType(targetType))
        {
            var mExprs = ExtractSourceMethodExprs(a.Value);
            if (a.Target is ILocalReferenceOperation l && _method is not null)
            {
                _m.NoteLocalMethodSources(_method, SourceLocalSlot(l.Local), mExprs);
            }
            else if (a.Target is IFieldReferenceOperation f)
            {
                _m.NoteStaticFieldMethodSources(S(f.Field), mExprs);
            }
        }
        else if (IsTypeArray(targetType) && a.Target is ILocalReferenceOperation arrLocal)
        {
            var locArrId = SourceLocalTypeArraySlot(arrLocal.Local);
            if (ExtractSourceTypeArrayId(a.Value) is int srcArrId) _m.MergeTrackedTypeArray(locArrId, srcArrId);
            else _m.NoteTrackedTypeArrayUnknown(locArrId);
        }
        else if (ModuleCodeGen.IsTypeKeyedCollection(targetType) && a.Target is IFieldReferenceOperation colField)
        {
            var sField = S(colField.Field);
            var rhs = UnwrapFlowConversion(a.Value);
            if (rhs is IFlowCaptureReferenceOperation colCap && _sourceCaptureKeyedStores is not null
                && _sourceCaptureKeyedStores.TryGetValue(colCap.Id, out var pendingStores))
            {
                foreach (var (key, exprs) in pendingStores)
                    _m.NoteKeyedTypeSources(sField, key, exprs);
            }
            else if (rhs is IObjectCreationOperation { Initializer: { Initializers: var inits } })
            {
                foreach (var init in inits)
                {
                    if (init is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var keyArg] } } initAssign)
                        _m.NoteKeyedTypeSources(sField, keyArg.Value.ConstantValue is { HasValue: true, Value: string k } ? k : null, ExtractSourceTypeExprs(initAssign.Value));
                    else if (init is IInvocationOperation { TargetMethod.Name: "Add", Arguments.Length: 2 } initAdd)
                    {
                        var key = initAdd.Arguments.FirstOrDefault(x => x.Parameter?.Ordinal == 0)?.Value.ConstantValue is { HasValue: true, Value: string k } ? k : null;
                        if (initAdd.Arguments.FirstOrDefault(x => x.Parameter?.Ordinal == 1) is { } valArg)
                            _m.NoteKeyedTypeSources(sField, key, ExtractSourceTypeExprs(valArg.Value));
                    }
                }
            }
        }
    }

    /// <summary>The field a keyed collection of System.Type values is read from (ModuleCodeGen.KeyedTypeFlow.cs), or null.</summary>
    private IFieldSymbol? SourceTypeCollectionField(IOperation? instance) =>
        instance is null ? null
        : UnwrapFlowConversion(instance) is IFieldReferenceOperation f && ModuleCodeGen.IsTypeKeyedCollection(S(f.Field.Type)) ? S(f.Field) : null;

    private void RecordSourceMakeGenericAndFlow(IMethodSymbol target, IInvocationOperation inv)
    {
        if (target.Name is "Add" or "TryAdd" && inv.Arguments.Length == 2
            && ModuleCodeGen.IsTypeKeyedCollection(_m.CoreLib.Unmap(target.ContainingType)))
        {
            var key = inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value.ConstantValue is { HasValue: true, Value: string k } ? k : null;
            if (inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 1) is { } value)
            {
                var exprs = ExtractSourceTypeExprs(value.Value);
                if (SourceTypeCollectionField(inv.Instance) is { } collection)
                    _m.NoteKeyedTypeSources(collection, key, exprs);
                else if (UnwrapFlowConversion(inv.Instance) is IFlowCaptureReferenceOperation cap && ModuleCodeGen.IsTypeKeyedCollection(S(cap.Type!)))
                    ((_sourceCaptureKeyedStores ??= []).TryGetValue(cap.Id, out var list) ? list : _sourceCaptureKeyedStores[cap.Id] = []).Add((key, exprs));
            }
        }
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
            if (ExtractSourceTypeArrayId(inv.Arguments[0].Value) is int arrId)
                _m.RecordMakeGenericMethodFromTrackedArray(_method, methodExprs, arrId);
            else
            {
                var (slots, unknownArr) = ExtractSourceTypeArgs(inv.Arguments[0].Value);
                _m.RecordMakeGenericMethodSite(_method, methodExprs, slots, unknownArr);
            }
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
        return UnknownTypeExprArray();
    }

    private ModuleCodeGen.MethodValueExpr[] IlMethodExprsOf(IlEntry entry)
    {
        if (entry.MethodSources is { Length: > 0 } ms) return ms;
        if (entry.MethodFromLocal is int loc && _method is not null)
            return [new ModuleCodeGen.LocalMethodExpr(_method, loc)];
        return s_unknownMethodExpr;
    }

    private static void AddUniqueExpr<T>(List<T> list, T item) where T : notnull
    {
        for (var i = 0; i < list.Count; i++)
            if (EqualityComparer<T>.Default.Equals(list[i], item)) return;
        list.Add(item);
    }

    private static void AddUniqueExprs<T>(List<T> list, T[] items) where T : notnull
    {
        if (list.Count + items.Length <= 16)
        {
            foreach (var item in items) AddUniqueExpr(list, item);
            return;
        }
        var seen = new HashSet<T>(list);
        foreach (var item in items)
            if (seen.Add(item)) list.Add(item);
    }

    private void RecordIlReturnFlow(IlEntry value)
    {
        if (_method is null || !IsSystemType(_method.ReturnType)) return;
        _m.NoteMethodReturnTypeSources(_method, IlTypeExprsOf(value));
    }

    private void RecordIlTransferFlow(IlBlock target, List<IlEntry> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (IsSystemType(v.Type) || v.TypeSources is not null || v.Symbol is ITypeSymbol || v.FromLocal is not null)
            {
                target.EntryTypeSources ??= new List<ModuleCodeGen.TypeValueExpr>?[values.Count];
                var list = target.EntryTypeSources[i] ??= [];
                if (v.TypeSources is { Length: > 0 } ts) AddUniqueExprs(list, ts);
                else if (v.Symbol is ITypeSymbol sym) AddUniqueExpr(list, MakeDirectTypeExpr(sym));
                else if (v.FromLocal is int loc && _method is not null) AddUniqueExpr(list, new ModuleCodeGen.LocalTypeExpr(_method, loc));
                else AddUniqueExpr(list, UnknownTypeExprArray()[0]);
            }
            if (IsMethodInfoType(v.Type) || v.MethodSources is not null || v.MethodFromLocal is not null)
            {
                target.EntryMethodSources ??= new List<ModuleCodeGen.MethodValueExpr>?[values.Count];
                var list = target.EntryMethodSources[i] ??= [];
                if (v.MethodSources is { Length: > 0 } ms) AddUniqueExprs(list, ms);
                else if (v.MethodFromLocal is int loc && _method is not null) AddUniqueExpr(list, new ModuleCodeGen.LocalMethodExpr(_method, loc));
                else AddUniqueExpr(list, ModuleCodeGen.UnknownMethodExpr.Instance);
            }
            if (IsTypeArray(v.Type is not null ? S(v.Type) : null) || v.ArraySlotId is not null || target.EntryArraySlotIds?[i] is not null)
            {
                target.EntryArraySlotIds ??= new int?[values.Count];
                var mergedId = target.EntryArraySlotIds[i] ??= _m.NewTrackedTypeArray(null);
                if (v.ArraySlotId is int arrId)
                    _m.MergeTrackedTypeArray(mergedId, arrId);
                else
                    _m.NoteTrackedTypeArrayUnknown(mergedId);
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

        // A read of a type registry in a field (ModuleCodeGen.KeyedTypeFlow.cs): dict[key].
        if (receiver is { TypeCollectionField: { } collection } && method.Name == "get_Item" && args.Length == 1
            && ModuleCodeGen.IsTypeKeyedCollection(owner))
            return result with { TypeSources = [new ModuleCodeGen.KeyedTypeExpr(collection, args[0].Constant as string)] };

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
            _m.NoteTrackedTypeArrayGenericArgOwners(arrId, ownerSources);
            return result with { ArraySlotId = arrId };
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

    /// <summary>Call-argument flow that must run even for void calls: keyed type-registry stores and user-method Type/MethodInfo arguments.</summary>
    private void NoteIlCallArgFlow(IMethodSymbol method, IlEntry? receiver, IlEntry[] args)
    {
        if (receiver is { TypeCollectionField: { } collection } && method.Name is "set_Item" or "Add" or "TryAdd" && args.Length == 2
            && ModuleCodeGen.IsTypeKeyedCollection(_m.CoreLib.Unmap(method.ContainingType)))
            _m.NoteKeyedTypeSources(collection, args[0].Constant as string, IlTypeExprsOf(args[1]));
        if (args.Length > 0 && (_m.IsUserMethod(method) || method.MethodKind == MethodKind.LocalFunction))
        {
            var flowMethod = S(method);
            var parameters = flowMethod.Parameters;
            for (var i = 0; i < parameters.Length && i < args.Length; i++)
            {
                if (IsSystemType(parameters[i].Type))
                    _m.NoteMethodParamTypeSources(flowMethod, parameters[i].Ordinal, IlTypeExprsOf(args[i]));
                else if (IsMethodInfoType(parameters[i].Type))
                    _m.NoteMethodParamMethodSources(flowMethod, parameters[i].Ordinal, IlMethodExprsOf(args[i]));
            }
        }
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
