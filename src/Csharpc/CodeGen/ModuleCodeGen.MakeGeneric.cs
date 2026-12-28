using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Targeted MakeGenericType / MakeGenericMethod closure and --reflectiondata:all support.
///
/// Tracks the flow of <see cref="System.Type"/> and <see cref="System.Reflection.MethodInfo"/> values
/// across locals, static fields, helper method parameters/returns, <c>newarr Type[]</c>,
/// <c>GetGenericArguments()</c>, and nested <c>MakeGenericType</c> calls so only the generic
/// instantiations a call site can actually receive are generated — avoiding the O(defs × programTypeOfs)
/// memory/time blowup while preserving NativeAOT value-type instantiation semantics.
/// </summary>
public sealed partial class ModuleCodeGen
{
    public bool ReflectionDataAll { get; init; }

    private readonly HashSet<INamedTypeSymbol> _nonSpeculativeTypeInstances = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _nonSpeculativeCanonicalTemplates = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<(int Pos, ITypeSymbol Arg)>> _nonSpeculativeValueTypeArgs = new(SymbolEqualityComparer.Default);
    private bool _inSpeculativeInstantiation;

    private readonly Dictionary<INamedTypeSymbol, List<ITypeSymbol>> _scopeTypeOfs = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, List<(IMethodSymbol Exact, List<ITypeSymbol> Args)>> _sharedMethodContexts = new(SymbolEqualityComparer.Default);

    internal abstract class TypeValueExpr : IEquatable<TypeValueExpr>
    {
        public abstract bool Equals(TypeValueExpr? other);
        public sealed override bool Equals(object? obj) => Equals(obj as TypeValueExpr);
        public abstract override int GetHashCode();
    }

    internal sealed class DirectTypeExpr(ITypeSymbol type, IMethodSymbol? canonicalContext = null) : TypeValueExpr
    {
        public ITypeSymbol Type { get; } = type;
        public IMethodSymbol? CanonicalContext { get; } = canonicalContext;
        public override bool Equals(TypeValueExpr? other) =>
            other is DirectTypeExpr o && SymbolEqualityComparer.Default.Equals(Type, o.Type)
            && SymbolEqualityComparer.Default.Equals(CanonicalContext, o.CanonicalContext);
        public override int GetHashCode() => HashCode.Combine(1, SymbolEqualityComparer.Default.GetHashCode(Type),
            CanonicalContext is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(CanonicalContext));
    }

    internal sealed class StaticFieldTypeExpr(IFieldSymbol field) : TypeValueExpr
    {
        public IFieldSymbol Field { get; } = field;
        public override bool Equals(TypeValueExpr? other) =>
            other is StaticFieldTypeExpr o && SymbolEqualityComparer.Default.Equals(Field, o.Field);
        public override int GetHashCode() => HashCode.Combine(2, SymbolEqualityComparer.Default.GetHashCode(Field));
    }

    internal sealed class MethodReturnTypeExpr(IMethodSymbol method) : TypeValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public override bool Equals(TypeValueExpr? other) =>
            other is MethodReturnTypeExpr o && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(3, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class MethodParamTypeExpr(IMethodSymbol method, int ordinal) : TypeValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public int Ordinal { get; } = ordinal;
        public override bool Equals(TypeValueExpr? other) =>
            other is MethodParamTypeExpr o && Ordinal == o.Ordinal && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(4, Ordinal, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class LocalTypeExpr(IMethodSymbol method, int localIndex) : TypeValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public int LocalIndex { get; } = localIndex;
        public override bool Equals(TypeValueExpr? other) =>
            other is LocalTypeExpr o && LocalIndex == o.LocalIndex && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(5, LocalIndex, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class GenericArgOfTypeExpr(TypeValueExpr inner, int? index) : TypeValueExpr
    {
        public TypeValueExpr Inner { get; } = inner;
        public int? Index { get; } = index;
        public override bool Equals(TypeValueExpr? other) =>
            other is GenericArgOfTypeExpr o && Index == o.Index && Inner.Equals(o.Inner);
        public override int GetHashCode() => HashCode.Combine(6, Index, Inner);
    }

    internal sealed class MakeGenericSiteTypeExpr(int siteId) : TypeValueExpr
    {
        public int SiteId { get; } = siteId;
        public override bool Equals(TypeValueExpr? other) =>
            other is MakeGenericSiteTypeExpr o && SiteId == o.SiteId;
        public override int GetHashCode() => HashCode.Combine(7, SiteId);
    }

    internal sealed class UnknownTypeExpr(INamedTypeSymbol? scopeOwner) : TypeValueExpr
    {
        public INamedTypeSymbol? ScopeOwner { get; } = scopeOwner;
        public override bool Equals(TypeValueExpr? other) =>
            other is UnknownTypeExpr o && SymbolEqualityComparer.Default.Equals(ScopeOwner, o.ScopeOwner);
        public override int GetHashCode() => HashCode.Combine(8, ScopeOwner is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(ScopeOwner));
    }

    internal sealed class ArrayElementTypeExpr(int arrayId, int? index) : TypeValueExpr
    {
        public int ArrayId { get; } = arrayId;
        public int? Index { get; } = index;
        public override bool Equals(TypeValueExpr? other) =>
            other is ArrayElementTypeExpr o && ArrayId == o.ArrayId && Index == o.Index;
        public override int GetHashCode() => HashCode.Combine(9, ArrayId, Index);
    }

    internal abstract class MethodValueExpr : IEquatable<MethodValueExpr>
    {
        public abstract bool Equals(MethodValueExpr? other);
        public sealed override bool Equals(object? obj) => Equals(obj as MethodValueExpr);
        public abstract override int GetHashCode();
    }

    internal sealed class DirectMethodExpr(IMethodSymbol method) : MethodValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public override bool Equals(MethodValueExpr? other) =>
            other is DirectMethodExpr o && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(1, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class NamedMethodLookupExpr(ImmutableArray<TypeValueExpr> owners, string? name) : MethodValueExpr
    {
        public ImmutableArray<TypeValueExpr> Owners { get; } = owners;
        public string? Name { get; } = name;
        public override bool Equals(MethodValueExpr? other) =>
            other is NamedMethodLookupExpr o && Name == o.Name && Owners.SequenceEqual(o.Owners);
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(2);
            hc.Add(Name);
            hc.Add(Owners.Length);
            foreach (var owner in Owners) hc.Add(owner);
            return hc.ToHashCode();
        }
    }

    internal sealed class SameMetadataMethodExpr(ImmutableArray<TypeValueExpr> owners, MethodValueExpr target) : MethodValueExpr
    {
        public ImmutableArray<TypeValueExpr> Owners { get; } = owners;
        public MethodValueExpr Target { get; } = target;
        public override bool Equals(MethodValueExpr? other) =>
            other is SameMetadataMethodExpr o && Target.Equals(o.Target) && Owners.SequenceEqual(o.Owners);
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(3);
            hc.Add(Target);
            hc.Add(Owners.Length);
            foreach (var owner in Owners) hc.Add(owner);
            return hc.ToHashCode();
        }
    }

    internal sealed class StaticFieldMethodExpr(IFieldSymbol field) : MethodValueExpr
    {
        public IFieldSymbol Field { get; } = field;
        public override bool Equals(MethodValueExpr? other) =>
            other is StaticFieldMethodExpr o && SymbolEqualityComparer.Default.Equals(Field, o.Field);
        public override int GetHashCode() => HashCode.Combine(4, SymbolEqualityComparer.Default.GetHashCode(Field));
    }

    internal sealed class LocalMethodExpr(IMethodSymbol method, int localIndex) : MethodValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public int LocalIndex { get; } = localIndex;
        public override bool Equals(MethodValueExpr? other) =>
            other is LocalMethodExpr o && LocalIndex == o.LocalIndex && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(5, LocalIndex, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class MethodParamMethodExpr(IMethodSymbol method, int ordinal) : MethodValueExpr
    {
        public IMethodSymbol Method { get; } = method;
        public int Ordinal { get; } = ordinal;
        public override bool Equals(MethodValueExpr? other) =>
            other is MethodParamMethodExpr o && Ordinal == o.Ordinal && SymbolEqualityComparer.Default.Equals(Method, o.Method);
        public override int GetHashCode() => HashCode.Combine(6, Ordinal, SymbolEqualityComparer.Default.GetHashCode(Method));
    }

    internal sealed class UnknownMethodExpr : MethodValueExpr
    {
        public static readonly UnknownMethodExpr Instance = new();
        public override bool Equals(MethodValueExpr? other) => other is UnknownMethodExpr;
        public override int GetHashCode() => 7;
    }

    private sealed class MakeGenericTypeSite(
        int siteId,
        IMethodSymbol? caller,
        INamedTypeSymbol? scopeOwner,
        IReadOnlyList<TypeValueExpr> receiverExprs,
        IReadOnlyList<TypeValueExpr>[]? argSlots,
        IReadOnlyList<TypeValueExpr>? unknownArrayArgs,
        int? trackedArrayId = null)
    {
        public int SiteId { get; } = siteId;
        public IMethodSymbol? Caller { get; } = caller;
        public INamedTypeSymbol? ScopeOwner { get; } = scopeOwner;
        public IReadOnlyList<TypeValueExpr> ReceiverExprs { get; } = receiverExprs;
        public IReadOnlyList<TypeValueExpr>[]? ArgSlots { get; } = argSlots;
        public IReadOnlyList<TypeValueExpr>? UnknownArrayArgs { get; } = unknownArrayArgs;
        public int? TrackedArrayId { get; } = trackedArrayId;
        public List<INamedTypeSymbol> Results { get; } = [];
        public HashSet<INamedTypeSymbol> ResultSet { get; } = new(SymbolEqualityComparer.Default);
        public List<(int Kinds, string? Name)> MemberQueries { get; } = [];
    }

    private sealed class MakeGenericMethodSite(
        IMethodSymbol? caller,
        INamedTypeSymbol? scopeOwner,
        IReadOnlyList<MethodValueExpr> targetExprs,
        IReadOnlyList<TypeValueExpr>[]? argSlots,
        IReadOnlyList<TypeValueExpr>? unknownArrayArgs,
        int? trackedArrayId = null)
    {
        public IMethodSymbol? Caller { get; } = caller;
        public INamedTypeSymbol? ScopeOwner { get; } = scopeOwner;
        public IReadOnlyList<MethodValueExpr> TargetExprs { get; } = targetExprs;
        public IReadOnlyList<TypeValueExpr>[]? ArgSlots { get; } = argSlots;
        public IReadOnlyList<TypeValueExpr>? UnknownArrayArgs { get; } = unknownArrayArgs;
        public int? TrackedArrayId { get; } = trackedArrayId;
    }

    private sealed class TrackedTypeArray
    {
        public readonly Dictionary<int, List<TypeValueExpr>> Slots = [];
        public readonly List<int> MergedFrom = [];
        public List<TypeValueExpr>? GenericArgOwners;
        public bool HasUnknownIndex;
        public int? FixedLength;
    }

    private readonly Dictionary<IFieldSymbol, List<TypeValueExpr>> _staticFieldTypeSources = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, List<TypeValueExpr>> _methodReturnTypeSources = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(IMethodSymbol Method, int Ordinal), List<TypeValueExpr>> _methodParamTypeSources = new(MethodIndexComparer.Instance);
    private readonly Dictionary<(IMethodSymbol Method, int Index), List<TypeValueExpr>> _localTypeSources = new(MethodIndexComparer.Instance);

    private readonly Dictionary<IFieldSymbol, List<MethodValueExpr>> _staticFieldMethodSources = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(IMethodSymbol Method, int Ordinal), List<MethodValueExpr>> _methodParamMethodSources = new(MethodIndexComparer.Instance);
    private readonly Dictionary<(IMethodSymbol Method, int Index), List<MethodValueExpr>> _localMethodSources = new(MethodIndexComparer.Instance);

    private readonly Dictionary<int, TrackedTypeArray> _trackedTypeArrays = [];
    private int _nextTrackedArrayId = 1;
    private readonly List<MakeGenericTypeSite> _makeGenericSites = [];
    private readonly List<(IReadOnlyList<TypeValueExpr> Owners, IMethodSymbol? Caller, int Kinds, string? Name)> _typeMemberQueries = [];
    private int _typeMemberQueriesApplied;
    private readonly List<MakeGenericMethodSite> _makeGenericMethodSites = [];
    private readonly HashSet<IMethodSymbol> _unknownArgGenericMethodDefs = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<ITypeSymbol>> _scopeTypeOfSets = new(SymbolEqualityComparer.Default);
    private bool _makeGenericFlowDirty;

    private sealed class MethodIndexComparer : IEqualityComparer<(IMethodSymbol Method, int Index)>
    {
        public static readonly MethodIndexComparer Instance = new();
        public bool Equals((IMethodSymbol Method, int Index) x, (IMethodSymbol Method, int Index) y) =>
            x.Index == y.Index && SymbolEqualityComparer.Default.Equals(x.Method, y.Method);
        public int GetHashCode((IMethodSymbol Method, int Index) obj) =>
            HashCode.Combine(obj.Index, SymbolEqualityComparer.Default.GetHashCode(obj.Method));
    }

    private sealed class TypeExprComparer : IEqualityComparer<TypeValueExpr>
    {
        public static readonly TypeExprComparer Instance = new();
        public bool Equals(TypeValueExpr? x, TypeValueExpr? y) => ReferenceEquals(x, y) || (x is not null && x.Equals(y));
        public int GetHashCode(TypeValueExpr obj) => obj.GetHashCode();
    }

    internal static INamedTypeSymbol? EnclosingTestScope(ISymbol? symbol)
    {
        var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
        if (type is null) return null;
        type = type.OriginalDefinition;
        while (type.ContainingType is { } parent)
        {
            parent = parent.OriginalDefinition;
            if (parent.ContainingType is null && parent.GetTypeMembers().Length > 3) break;
            type = parent;
        }
        return type;
    }

    private void NoteTypeOfByScope(ITypeSymbol real, IMethodSymbol? caller)
    {
        if (EnclosingTestScope(caller) is not { } scope) return;
        if (!_scopeTypeOfs.TryGetValue(scope, out var list))
        {
            _scopeTypeOfs[scope] = list = [];
            _scopeTypeOfSets[scope] = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        }
        if (_scopeTypeOfSets[scope].Add(real))
        {
            list.Add(real);
            _makeGenericFlowDirty = true;
        }
    }

    internal void NoteSharedMethodContext(IMethodSymbol canonical, IMethodSymbol exact, List<ITypeSymbol> args)
    {
        if (args.Count == 0) return;
        if (!_sharedMethodContexts.TryGetValue(canonical, out var list)) _sharedMethodContexts[canonical] = list = [];
        foreach (var existing in list)
            if (SymbolEqualityComparer.Default.Equals(existing.Exact, exact)) return;
        list.Add((exact, args));
        _makeGenericFlowDirty = true;
    }

    /// <summary>Exact marker-argument contexts for a method: method-dictionary contexts for static/generic/struct methods,
    /// and class-dictionary instances for instance methods/constructors of a canonical generic class.</summary>
    private List<List<ITypeSymbol>?> SharedContextsOf(IMethodSymbol? caller)
    {
        if (caller is null || !IsCanonDependentMethod(caller)) return [null];
        if (_sharedMethodContexts.TryGetValue(caller, out var list))
            return [.. list.Select(x => (List<ITypeSymbol>?)x.Args)];
        if (!NeedsInstantiatingArgument(caller) && caller.ContainingType is { TypeKind: TypeKind.Class } owner
            && SharedGenericsInfo.CanonicalizeArguments(GetLayout(owner).Type) is { } canonicalOwner
            && _sharedDictionaries.TryGetValue(canonicalOwner, out var dict))
            return [.. dict.Instances.Select(i => (List<ITypeSymbol>?)i.Arguments)];
        return [];
    }

    internal void NoteNonSpeculativeTypeInstance(ITypeSymbol? type)
    {
        if (_inSpeculativeInstantiation || type is null) return;
        var real = RealType(type);
        if (real is not INamedTypeSymbol { IsGenericType: true } named || named.IsDefinition || TypeSubstitution.IsOpen(named) || IsCanonDependent(named)
            || _speculativeInstances.Contains(named))
            return;
        if (!_nonSpeculativeTypeInstances.Add(named)) return;
        if (SharedGenerics && SharedGenericsInfo.Active && SharedGenericsInfo.CanonicalizeArguments(named) is { } canonical
            && !SymbolEqualityComparer.Default.Equals(canonical, named))
            _nonSpeculativeCanonicalTemplates.Add(canonical);
        var chainArgs = ChainTypeArguments(named);
        if (SharedGenerics && SharedGenericsInfo.Active)
            foreach (var arg in chainArgs)
                if (RealType(arg) is INamedTypeSymbol { IsValueType: true, IsGenericType: true } argNamed
                    && !TypeSubstitution.IsOpen(argNamed) && !IsCanonDependent(argNamed))
                    NoteNonSpeculativeTypeInstance(argNamed);
        var def = named.OriginalDefinition;
        for (var i = 0; i < chainArgs.Count; i++)
        {
            var arg = RealType(chainArgs[i]);
            if (!arg.IsValueType) continue;
            if (!_nonSpeculativeValueTypeArgs.TryGetValue(def, out var set))
                _nonSpeculativeValueTypeArgs[def] = set = [];
            set.Add((i, arg));
        }
        _makeGenericFlowDirty = true;
    }

    private bool IsAllowedMakeGenericValueTypeArgs(INamedTypeSymbol definition, ImmutableArray<ITypeSymbol> args, ref INamedTypeSymbol? closed, ref bool closedComputed)
    {
        var anyValue = false;
        foreach (var a in args) if (RealType(a).IsValueType) { anyValue = true; break; }
        if (!anyValue) return true;
        try
        {
            if (!closedComputed) { closed = ConstructNestedGeneric(definition, args); closedComputed = true; }
            if (closed is null) return false;
            if (_nonSpeculativeTypeInstances.Contains(closed) || HasRdXmlTemplate(closed)) return true;
            if (SharedGenerics && SharedGenericsInfo.Active
                && SharedGenericsInfo.CanonicalizeArguments(closed) is { } canonical
                && _nonSpeculativeCanonicalTemplates.Contains(canonical))
                return true;
        }
        catch { return false; }

        if (definition.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && args.Length == 1 && RealType(args[0]) is INamedTypeSymbol { IsValueType: true, IsGenericType: true } nullableArg
            && (_nonSpeculativeTypeInstances.Contains(nullableArg) || HasRdXmlTemplate(nullableArg)))
            return true;
        if (!_nonSpeculativeValueTypeArgs.TryGetValue(definition.OriginalDefinition, out var staticArgs))
            return false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = RealType(args[i]);
            if (!a.IsValueType) continue;
            var found = false;
            foreach (var (pos, existing) in staticArgs)
                if (pos == i && SymbolEqualityComparer.Default.Equals(existing, a)) { found = true; break; }
            if (!found) return false;
        }
        return true;
    }

    private static bool AddExprs<T>(List<T> target, IEnumerable<T> sources)
    {
        var added = false;
        foreach (var s in sources)
        {
            if (target.Contains(s)) continue;
            target.Add(s);
            added = true;
        }
        return added;
    }

    internal int NewTrackedTypeArray(int? fixedLength)
    {
        var id = _nextTrackedArrayId++;
        _trackedTypeArrays[id] = new TrackedTypeArray { FixedLength = fixedLength };
        return id;
    }

    internal void NoteTrackedTypeArrayElement(int arrayId, int index, IEnumerable<TypeValueExpr> exprs)
    {
        if (!_trackedTypeArrays.TryGetValue(arrayId, out var arr)) return;
        if (!arr.Slots.TryGetValue(index, out var list)) arr.Slots[index] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteTrackedTypeArrayUnknown(int arrayId)
    {
        if (_trackedTypeArrays.TryGetValue(arrayId, out var arr) && !arr.HasUnknownIndex)
        {
            arr.HasUnknownIndex = true;
            _makeGenericFlowDirty = true;
        }
    }

    internal void NoteTrackedTypeArrayGenericArgOwners(int arrayId, IEnumerable<TypeValueExpr> owners)
    {
        if (!_trackedTypeArrays.TryGetValue(arrayId, out var arr)) return;
        arr.GenericArgOwners ??= [];
        if (AddExprs(arr.GenericArgOwners, owners)) _makeGenericFlowDirty = true;
    }

    internal void MergeTrackedTypeArray(int targetId, int sourceId)
    {
        if (targetId == sourceId || !_trackedTypeArrays.TryGetValue(targetId, out var target)) return;
        if (!target.MergedFrom.Contains(sourceId))
        {
            target.MergedFrom.Add(sourceId);
            _makeGenericFlowDirty = true;
        }
    }

    private bool CanIndexTrackedArrayBySlot(int arrayId, int arity, HashSet<int>? active = null, HashSet<int>? verified = null)
    {
        if (verified is not null && verified.Contains(arrayId)) return true;
        if (!_trackedTypeArrays.TryGetValue(arrayId, out var arr) || arr.HasUnknownIndex) return false;
        if (arr.FixedLength is int fl && fl != arity) return false;
        if (arr.MergedFrom.Count == 0)
        {
            var ok = arr.FixedLength == arity || arr.GenericArgOwners is { Count: > 0 };
            if (ok) verified?.Add(arrayId);
            return ok;
        }
        active ??= [];
        verified ??= [];
        if (!active.Add(arrayId)) return false;
        try
        {
            foreach (var child in arr.MergedFrom)
                if (!CanIndexTrackedArrayBySlot(child, arity, active, verified)) return false;
            verified.Add(arrayId);
            return true;
        }
        finally
        {
            active.Remove(arrayId);
        }
    }

    internal void NoteStaticFieldTypeSources(IFieldSymbol field, IEnumerable<TypeValueExpr> exprs)
    {
        if (!_staticFieldTypeSources.TryGetValue(field, out var list)) _staticFieldTypeSources[field] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteMethodReturnTypeSources(IMethodSymbol method, IEnumerable<TypeValueExpr> exprs)
    {
        if (!_methodReturnTypeSources.TryGetValue(method, out var list)) _methodReturnTypeSources[method] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteMethodParamTypeSources(IMethodSymbol method, int ordinal, IEnumerable<TypeValueExpr> exprs)
    {
        var key = (method, ordinal);
        if (!_methodParamTypeSources.TryGetValue(key, out var list)) _methodParamTypeSources[key] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteLocalTypeSources(IMethodSymbol method, int localIndex, IEnumerable<TypeValueExpr> exprs)
    {
        var key = (method, localIndex);
        if (!_localTypeSources.TryGetValue(key, out var list)) _localTypeSources[key] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteStaticFieldMethodSources(IFieldSymbol field, IEnumerable<MethodValueExpr> exprs)
    {
        if (!_staticFieldMethodSources.TryGetValue(field, out var list)) _staticFieldMethodSources[field] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteMethodParamMethodSources(IMethodSymbol method, int ordinal, IEnumerable<MethodValueExpr> exprs)
    {
        var key = (method, ordinal);
        if (!_methodParamMethodSources.TryGetValue(key, out var list)) _methodParamMethodSources[key] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal void NoteLocalMethodSources(IMethodSymbol method, int localIndex, IEnumerable<MethodValueExpr> exprs)
    {
        var key = (method, localIndex);
        if (!_localMethodSources.TryGetValue(key, out var list)) _localMethodSources[key] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    internal int RecordMakeGenericTypeSite(
        IMethodSymbol? caller,
        IReadOnlyList<TypeValueExpr> receiverExprs,
        IReadOnlyList<TypeValueExpr>[]? argSlots,
        IReadOnlyList<TypeValueExpr>? unknownArrayArgs)
    {
        var id = _makeGenericSites.Count;
        _makeGenericSites.Add(new MakeGenericTypeSite(id, caller, EnclosingTestScope(caller), receiverExprs, argSlots, unknownArrayArgs));
        _makeGenericFlowDirty = true;
        return id;
    }

    internal int RecordMakeGenericTypeFromTrackedArray(IMethodSymbol? caller, IReadOnlyList<TypeValueExpr> receiverExprs, int arrayId)
    {
        var id = _makeGenericSites.Count;
        _makeGenericSites.Add(new MakeGenericTypeSite(id, caller, EnclosingTestScope(caller), receiverExprs, null, null, arrayId));
        _makeGenericFlowDirty = true;
        return id;
    }

    internal void NoteTypeMemberQuery(IReadOnlyList<TypeValueExpr> owners, IMethodSymbol? caller, int kinds, string? name)
    {
        if (kinds == 0 || owners.Count == 0) return;
        _typeMemberQueries.Add((owners, caller, kinds, name));
        _makeGenericFlowDirty = true;
    }

    internal void RecordMakeGenericMethodSite(
        IMethodSymbol? caller,
        IReadOnlyList<MethodValueExpr> targetExprs,
        IReadOnlyList<TypeValueExpr>[]? argSlots,
        IReadOnlyList<TypeValueExpr>? unknownArrayArgs)
    {
        _makeGenericMethodSites.Add(new MakeGenericMethodSite(caller, EnclosingTestScope(caller), targetExprs, argSlots, unknownArrayArgs));
        _makeGenericFlowDirty = true;
    }

    internal void RecordMakeGenericMethodFromTrackedArray(IMethodSymbol? caller, IReadOnlyList<MethodValueExpr> targetExprs, int arrayId)
    {
        _makeGenericMethodSites.Add(new MakeGenericMethodSite(caller, EnclosingTestScope(caller), targetExprs, null, null, arrayId));
        _makeGenericFlowDirty = true;
    }

    internal bool HasUnknownArgMakeGenericMethod(IMethodSymbol def) =>
        _unknownArgGenericMethodDefs.Contains(def);

    private bool IsEligibleFrameworkMakeGenericArg(ITypeSymbol real)
    {
        if (!IsEligibleMakeGenericArg(real) || IsCompilerInternalType(real) || !IsSpeculativeGenericCandidate(real)) return false;
        if (real is INamedTypeSymbol named)
        {
            for (INamedTypeSymbol? cur = named; cur is not null; cur = cur.ContainingType)
            {
                if (!cur.IsAnonymousType && !cur.IsFileLocal && cur.MetadataName.StartsWith("<", StringComparison.Ordinal)) return false;
                if (cur.IsValueType && cur.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices") return false;
            }
        }
        return true;
    }

    private List<INamedTypeSymbol> CollectProgramReflectedOwners(bool requireKeptProperties = false)
    {
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var list = new List<INamedTypeSymbol>();
        void Add(ITypeSymbol raw)
        {
            if (RealType(raw) is not INamedTypeSymbol named) return;
            if (!IsProgramType(named) || !IsEligibleFrameworkMakeGenericArg(named)) return;
            if (requireKeptProperties && ((_damMarks.GetValueOrDefault(named) & DamProperties) == 0 && !_damNames.ContainsKey(named)))
                return;
            if (seen.Add(named)) list.Add(named);
        }
        foreach (var t in _programTypeOfOrder) Add(t);
        foreach (var t in _reflectionRootOrder) Add(t);
        foreach (var t in _programInstantiated) Add(t);
        foreach (var t in _reflectionVisibleOrder) Add(t);
        return list;
    }

    private List<(ITypeSymbol Owner, ITypeSymbol MemberType)> CollectOwnerMemberTypePairs(bool requireKeptProperties = false)
    {
        var owners = CollectProgramReflectedOwners(requireKeptProperties);
        var seen = new HashSet<(ITypeSymbol, ITypeSymbol)>(new TypePairComparer());
        var pairs = new List<(ITypeSymbol, ITypeSymbol)>();
        foreach (var owner in owners)
        {
            for (INamedTypeSymbol? cur = owner; cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum); cur = cur.BaseType)
            {
                foreach (var member in cur.GetMembers())
                {
                    ITypeSymbol? memberType = member switch
                    {
                        IPropertySymbol { IsIndexer: false } p => p.Type,
                        IFieldSymbol { IsImplicitlyDeclared: false, DeclaredAccessibility: Accessibility.Public } f => f.Type,
                        _ => null,
                    };
                    if (memberType is null) continue;
                    var realMember = RealType(memberType);
                    if (!IsEligibleFrameworkMakeGenericArg(realMember)) continue;
                    if (seen.Add((owner, realMember))) pairs.Add((owner, realMember));
                }
            }
        }
        return pairs;
    }

    private List<ITypeSymbol> CollectProgramReflectedAndElementTypes(bool requireKeptProperties = false)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var list = new List<ITypeSymbol>();
        void Add(ITypeSymbol raw)
        {
            var real = RealType(raw);
            if (!IsEligibleFrameworkMakeGenericArg(real)) return;
            if (seen.Add(real)) list.Add(real);
        }
        foreach (var owner in CollectProgramReflectedOwners(requireKeptProperties))
        {
            Add(owner);
            for (INamedTypeSymbol? cur = owner; cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum); cur = cur.BaseType)
            {
                foreach (var member in cur.GetMembers())
                {
                    ITypeSymbol? memberType = member switch
                    {
                        IPropertySymbol { IsIndexer: false } p => p.Type,
                        IFieldSymbol { IsImplicitlyDeclared: false, DeclaredAccessibility: Accessibility.Public } f => f.Type,
                        _ => null,
                    };
                    if (memberType is null) continue;
                    var realMember = RealType(memberType);
                    Add(realMember);
                    if (realMember is IArrayTypeSymbol arr) Add(arr.ElementType);
                    else if (realMember is INamedTypeSymbol { IsGenericType: true } gen)
                        foreach (var arg in gen.TypeArguments) Add(arg);
                }
            }
        }
        return list;
    }

    private bool TryInstantiateFrameworkMakeGeneric(
        MakeGenericTypeSite site,
        INamedTypeSymbol def,
        ImmutableArray<ITypeParameterSymbol> typeParams,
        ITypeSymbol[] rawArgs)
    {
        var args = ImmutableArray.Create(rawArgs);
        if (args.Any(a => !IsEligibleFrameworkMakeGenericArg(RealType(a)) || IsCanonDependent(a))) return false;
        if (!SatisfiesConstraints(typeParams, args)) return false;
        try
        {
            var closed = ConstructNestedGeneric(def, args);
            if (closed is null) return false;
            if (site.ResultSet.Add(closed))
            {
                site.Results.Add(closed);
                _makeGenericFlowDirty = true;
            }
            return InstantiateMakeGenericTarget(closed, constructible: true);
        }
        catch (CompileError) { return false; }
    }

    private sealed class TypePairComparer : IEqualityComparer<(ITypeSymbol, ITypeSymbol)>
    {
        public bool Equals((ITypeSymbol, ITypeSymbol) x, (ITypeSymbol, ITypeSymbol) y) =>
            SymbolEqualityComparer.Default.Equals(x.Item1, y.Item1) && SymbolEqualityComparer.Default.Equals(x.Item2, y.Item2);
        public int GetHashCode((ITypeSymbol, ITypeSymbol) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Item1), SymbolEqualityComparer.Default.GetHashCode(obj.Item2));
    }

    /// <summary>
    /// Walks recorded Type-value sources for a method (return, parameter, or local), resolving across
    /// shared-generics canonicalization and exact instantiations.
    /// </summary>
    private bool WalkMethodFlow<TKey>(
        IMethodSymbol method,
        Func<IMethodSymbol, TKey> keyOf,
        Dictionary<TKey, List<TypeValueExpr>> table,
        List<ITypeSymbol>? currentArgs,
        int depth,
        Action<TypeValueExpr, List<ITypeSymbol>?, int> walk) where TKey : notnull
    {
        var effectiveMethod = method;
        var nextArgs = currentArgs;
        if (currentArgs is not null && IsCanonDependentMethod(method))
        {
            effectiveMethod = SharedGenericsInfo.Instantiate(method, currentArgs);
            nextArgs = null;
        }
        if (table.TryGetValue(keyOf(effectiveMethod), out var list))
        {
            if (nextArgs is null && IsCanonDependentMethod(effectiveMethod)
                && SharedContextsOf(effectiveMethod) is { Count: > 0 } instances)
            {
                foreach (var args in instances)
                    foreach (var sub in list) walk(sub, args, depth + 1);
            }
            else
            {
                foreach (var sub in list) walk(sub, nextArgs, depth + 1);
            }
            return true;
        }
        if (SharedGenerics && SharedGenericsInfo.Active)
        {
            if (!IsCanonDependentMethod(effectiveMethod) && !TypeSubstitution.IsOpen(effectiveMethod)
                && SharedGenericsInfo.TryCanonicalize(effectiveMethod) is { } canonical
                && !SymbolEqualityComparer.Default.Equals(canonical, effectiveMethod)
                && table.TryGetValue(keyOf(canonical), out var canonList))
            {
                var exactArgs = SharedGenericsInfo.MarkerArguments(effectiveMethod);
                foreach (var sub in canonList) walk(sub, exactArgs, depth + 1);
                return true;
            }
            if (!SymbolEqualityComparer.Default.Equals(effectiveMethod, method) && table.TryGetValue(keyOf(method), out var origList))
            {
                foreach (var sub in origList) walk(sub, currentArgs, depth + 1);
                return true;
            }
            if (IsCanonDependentMethod(effectiveMethod) && _sharedMethodContexts.TryGetValue(effectiveMethod, out var ctxs))
            {
                var found = false;
                foreach (var (exact, _) in ctxs)
                {
                    if (!table.TryGetValue(keyOf(exact), out var exList)) continue;
                    found = true;
                    foreach (var sub in exList) walk(sub, null, depth + 1);
                }
                if (found) return true;
            }
        }
        return false;
    }

    private (List<ITypeSymbol> Types, bool HasUnknown) ResolveTypeExprs(
        IEnumerable<TypeValueExpr> exprs,
        List<ITypeSymbol>? canonArgs,
        int depth = 0)
    {
        var (types, hasUnknown, _) = ResolveTypeExprsWithLocality(exprs, canonArgs, depth);
        return (types, hasUnknown);
    }

    private (List<ITypeSymbol> Types, bool HasUnknown, HashSet<ITypeSymbol> LocalTypes) ResolveTypeExprsWithLocality(
        IEnumerable<TypeValueExpr> exprs,
        List<ITypeSymbol>? canonArgs,
        int depth = 0) => ResolveTypeExprsCore(exprs, canonArgs, depth, out _);

    private (List<ITypeSymbol> Types, bool HasUnknown, bool ViaReturn) ResolveSingleTypeExpr(
        TypeValueExpr expr,
        List<ITypeSymbol>? canonArgs)
    {
        var (types, hasUnknown, _) = ResolveTypeExprsCore([expr], canonArgs, 0, out var viaReturn);
        return (types, hasUnknown, viaReturn);
    }

    private (List<ITypeSymbol> Types, bool HasUnknown, HashSet<ITypeSymbol> LocalTypes) ResolveTypeExprsCore(
        IEnumerable<TypeValueExpr> exprs,
        List<ITypeSymbol>? canonArgs,
        int depth,
        out bool viaReturnOnly)
    {
        var types = new List<ITypeSymbol>();
        var seenTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var localTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var hasUnknown = false;
        var viaReturn = false;
        if (depth > 8) { viaReturnOnly = false; return (types, true, localTypes); }
        void AddType(ITypeSymbol t, bool nonLocal)
        {
            if (!nonLocal) localTypes.Add(t);
            if (seenTypes.Add(t)) types.Add(t);
        }

        var visitingLocal = new HashSet<TypeValueExpr>(TypeExprComparer.Instance);
        var visitingNonLocal = new HashSet<TypeValueExpr>(TypeExprComparer.Instance);
        void Walk(TypeValueExpr expr, List<ITypeSymbol>? currentArgs, int d, bool nonLocal)
        {
            var visiting = nonLocal ? visitingNonLocal : visitingLocal;
            if (d > 8 || !visiting.Add(expr)) { if (d > 8) hasUnknown = true; return; }
            switch (expr)
            {
                case DirectTypeExpr direct:
                {
                    var t = direct.Type;
                    if (IsCanonDependent(t))
                    {
                        if (currentArgs is not null)
                        {
                            var concrete = RealType(SharedGenericsInfo.Instantiate(t, currentArgs));
                            if (!IsCanonDependent(concrete)) AddType(concrete, nonLocal);
                        }
                        else if (direct.CanonicalContext is { } ctx && SharedContextsOf(ctx) is { Count: > 0 } instances)
                        {
                            foreach (var args in instances)
                            {
                                if (args is null) continue;
                                var concrete = RealType(SharedGenericsInfo.Instantiate(t, args));
                                if (!IsCanonDependent(concrete)) AddType(concrete, nonLocal);
                            }
                        }
                        else hasUnknown = true;
                    }
                    else
                    {
                        AddType(RealType(t), nonLocal);
                    }
                    break;
                }
                case StaticFieldTypeExpr sf:
                {
                    var key = sf.Field;
                    if (currentArgs is not null && IsCanonDependent(key.ContainingType))
                    {
                        var owner = (INamedTypeSymbol)SharedGenericsInfo.Instantiate(key.ContainingType, currentArgs);
                        key = owner.GetMembers(key.Name).OfType<IFieldSymbol>().FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, key.OriginalDefinition)) ?? key;
                    }
                    if (_staticFieldTypeSources.TryGetValue(key, out var list))
                        foreach (var sub in list) Walk(sub, currentArgs, d + 1, nonLocal: true);
                    else if (_staticFieldTypeSources.TryGetValue(sf.Field, out var canonList))
                        foreach (var sub in canonList) Walk(sub, currentArgs, d + 1, nonLocal: true);
                    else hasUnknown = true;
                    break;
                }
                case MethodReturnTypeExpr mr:
                    if (!WalkMethodFlow(mr.Method, static m => m, _methodReturnTypeSources, currentArgs, d, (sub, a, nd) => Walk(sub, a, nd, nonLocal: true)))
                        hasUnknown = true;
                    else viaReturn = true;
                    break;
                case MethodParamTypeExpr mp:
                    if (!WalkMethodFlow(mp.Method, m => (m, mp.Ordinal), _methodParamTypeSources, currentArgs, d, (sub, a, nd) => Walk(sub, a, nd, nonLocal: true)))
                        hasUnknown = true;
                    break;
                case LocalTypeExpr loc:
                    if (!WalkMethodFlow(loc.Method, m => (m, loc.LocalIndex), _localTypeSources, currentArgs, d, (sub, a, nd) => Walk(sub, a, nd, nonLocal)))
                        hasUnknown = true;
                    break;
                case GenericArgOfTypeExpr ga:
                {
                    var (innerTypes, innerUnknown, innerLocal) = ResolveTypeExprsWithLocality([ga.Inner], currentArgs, d + 1);
                    if (innerUnknown) hasUnknown = true;
                    foreach (var t in innerTypes)
                    {
                        var elemNonLocal = nonLocal || !innerLocal.Contains(t);
                        if (t is INamedTypeSymbol { IsGenericType: true } n)
                        {
                            if (ga.Index is int idx)
                            {
                                if (idx >= 0 && idx < n.TypeArguments.Length)
                                    AddType(RealType(n.TypeArguments[idx]), elemNonLocal);
                            }
                            else
                            {
                                foreach (var arg in n.TypeArguments)
                                    AddType(RealType(arg), elemNonLocal);
                            }
                        }
                    }
                    break;
                }
                case MakeGenericSiteTypeExpr siteRef:
                {
                    var s = _makeGenericSites[siteRef.SiteId];
                    foreach (var r in s.Results) AddType(r, nonLocal);
                    break;
                }
                case ArrayElementTypeExpr ae:
                {
                    var visitedArrays = new HashSet<int>();
                    void WalkArray(int arrId)
                    {
                        if (!visitedArrays.Add(arrId) || !_trackedTypeArrays.TryGetValue(arrId, out var arr)) return;
                        if (arr.HasUnknownIndex) hasUnknown = true;
                        if (ae.Index is int idx)
                        {
                            if (arr.Slots.TryGetValue(idx, out var slotList))
                                foreach (var sub in slotList) Walk(sub, currentArgs, d + 1, nonLocal);
                            else if (arr.HasUnknownIndex)
                                foreach (var list in arr.Slots.Values)
                                    foreach (var sub in list) Walk(sub, currentArgs, d + 1, nonLocal);
                        }
                        else
                        {
                            foreach (var list in arr.Slots.Values)
                                foreach (var sub in list) Walk(sub, currentArgs, d + 1, nonLocal);
                        }
                        if (arr.GenericArgOwners is { Count: > 0 } gaOwners)
                            foreach (var owner in gaOwners)
                                Walk(new GenericArgOfTypeExpr(owner, ae.Index), currentArgs, d + 1, nonLocal);
                        foreach (var childId in arr.MergedFrom)
                            WalkArray(childId);
                    }
                    WalkArray(ae.ArrayId);
                    break;
                }
                case KeyedTypeExpr keyed:
                {
                    var stored = new List<TypeValueExpr>();
                    if (KeyedTypeSourcesOf(keyed, stored))
                        foreach (var sub in stored) Walk(sub, currentArgs, d + 1, nonLocal: true);
                    else hasUnknown = true;
                    break;
                }
                case UnknownTypeExpr:
                    hasUnknown = true;
                    break;
            }
            visiting.Remove(expr);
        }

        foreach (var e in exprs) Walk(e, canonArgs, depth, nonLocal: false);
        viaReturnOnly = viaReturn && localTypes.Count == 0;
        return (types, hasUnknown, localTypes);
    }

    private (List<IMethodSymbol> Methods, bool HasUnknown) ResolveMethodExprs(
        IEnumerable<MethodValueExpr> exprs,
        List<ITypeSymbol>? canonArgs,
        int depth = 0)
    {
        var methods = new List<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var hasUnknown = false;
        if (depth > 8) return (methods, true);
        var visiting = new HashSet<MethodValueExpr>();

        void Walk(MethodValueExpr expr, int d)
        {
            if (d > 8 || !visiting.Add(expr)) { if (d > 8) hasUnknown = true; return; }
            switch (expr)
            {
                case DirectMethodExpr dm:
                {
                    var m = dm.Method;
                    if (canonArgs is not null && IsCanonDependentMethod(m)) m = SharedGenericsInfo.Instantiate(m, canonArgs);
                    if (!IsCanonDependentMethod(m) && seen.Add(m)) methods.Add(m);
                    else if (IsCanonDependentMethod(m)) hasUnknown = true;
                    break;
                }
                case NamedMethodLookupExpr nl:
                {
                    var (owners, ownerUnknown) = ResolveTypeExprs(nl.Owners, canonArgs, d + 1);
                    if (ownerUnknown) hasUnknown = true;
                    foreach (var o in owners)
                    {
                        if (o is not INamedTypeSymbol nt) continue;
                        var candidateType = nt.IsUnboundGenericType || TypeSubstitution.IsOpen(nt) ? nt.OriginalDefinition : nt;
                        for (var cur = candidateType; cur is not null; cur = cur.BaseType)
                            foreach (var m in cur.GetMembers().OfType<IMethodSymbol>())
                                if (m.IsGenericMethod && (nl.Name is null || m.Name == nl.Name) && seen.Add(m))
                                    methods.Add(m);
                    }
                    break;
                }
                case SameMetadataMethodExpr sm:
                {
                    var (owners, ownerUnknown) = ResolveTypeExprs(sm.Owners, canonArgs, d + 1);
                    var (targets, targetUnknown) = ResolveMethodExprs([sm.Target], canonArgs, d + 1);
                    if (ownerUnknown || targetUnknown) hasUnknown = true;
                    foreach (var o in owners)
                    {
                        if (o is not INamedTypeSymbol nt) continue;
                        var candidateType = nt.IsUnboundGenericType || TypeSubstitution.IsOpen(nt) ? nt.OriginalDefinition : nt;
                        foreach (var target in targets)
                            foreach (var m in candidateType.GetMembers(target.Name).OfType<IMethodSymbol>())
                                if (m.IsGenericMethod && SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, target.OriginalDefinition) && seen.Add(m))
                                    methods.Add(m);
                        // GetMemberWithSameMetadataDefinitionAs(t.GetMethod("M")) with t unknown: the member of the known owner named M.
                        if (targets.Count == 0 && sm.Target is NamedMethodLookupExpr { Name: { } lookupName })
                            foreach (var m in candidateType.GetMembers(lookupName).OfType<IMethodSymbol>())
                                if (m.IsGenericMethod && seen.Add(m))
                                    methods.Add(m);
                    }
                    break;
                }
                case StaticFieldMethodExpr sf:
                    if (_staticFieldMethodSources.TryGetValue(sf.Field, out var sfList))
                        foreach (var sub in sfList) Walk(sub, d + 1);
                    else hasUnknown = true;
                    break;
                case LocalMethodExpr lm:
                    if (_localMethodSources.TryGetValue((lm.Method, lm.LocalIndex), out var lmList))
                        foreach (var sub in lmList) Walk(sub, d + 1);
                    else hasUnknown = true;
                    break;
                case MethodParamMethodExpr mp:
                    if (_methodParamMethodSources.TryGetValue((mp.Method, mp.Ordinal), out var mpList))
                        foreach (var sub in mpList) Walk(sub, d + 1);
                    else hasUnknown = true;
                    break;
                case UnknownMethodExpr:
                    hasUnknown = true;
                    break;
            }
            visiting.Remove(expr);
        }

        foreach (var e in exprs) Walk(e, depth);
        return (methods, hasUnknown);
    }

    private List<ITypeSymbol> ScopedFallbackCandidates(INamedTypeSymbol? scopeOwner, ITypeParameterSymbol param, bool allowValueTypes)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var list = new List<ITypeSymbol>();
        void TryCandidate(ITypeSymbol raw)
        {
            var real = RealType(raw);
            if (!IsEligibleMakeGenericArg(real) || (!allowValueTypes && real.IsValueType)) return;
            if (!SatisfiesParameterBasics(param, real)) return;
            foreach (var c in param.ConstraintTypes)
                if (!TypeSubstitution.IsOpen(c) && !SatisfiesConstraintType(real, c)) return;
            if (seen.Add(real)) list.Add(real);
        }

        if (scopeOwner is not null && _scopeTypeOfs.TryGetValue(scopeOwner, out var scoped))
            foreach (var t in scoped) TryCandidate(t);
        foreach (var r in _reflectionRootOrder) TryCandidate(r);
        if (list.Count == 0 && scopeOwner is null)
            foreach (var t in _programTypeOfOrder)
            {
                TryCandidate(t);
                if (list.Count >= 16) break;
            }
        return list.Count > 16 ? list.GetRange(0, 16) : list;
    }

    private static bool IsEligibleMakeGenericArg(ITypeSymbol real) =>
        real is not ITypeParameterSymbol
        && !TypeSubstitution.IsOpen(real)
        && !real.IsStatic
        && !real.IsRefLikeType
        && real.SpecialType != SpecialType.System_Void
        && real.TypeKind != TypeKind.Error
        && real is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol
        && real is not INamedTypeSymbol { IsUnboundGenericType: true }
        && !(real is INamedTypeSymbol { IsGenericType: true } rn && SymbolEqualityComparer.Default.Equals(rn, rn.OriginalDefinition))
        && ReflectionNestingDepth(real) <= 3;

    private int _makeGenericMethodDefsCountSeen;
    private bool _makeGenericMethodFlowDirty;

    private bool CloseMakeGenericSites()
    {
        var any = false;
        if (_makeGenericFlowDirty || _typeMemberQueries.Count > _typeMemberQueriesApplied)
        {
            _makeGenericFlowDirty = false;
            _makeGenericMethodFlowDirty = true;
            any |= CloseMakeGenericTypeSites();
        }
        any |= CloseMakeGenericMethodSites();
        return any;
    }

    private bool PropagateTypeMemberQueries()
    {
        var any = false;
        for (var q = 0; q < _typeMemberQueries.Count; q++)
        {
            var (owners, caller, kinds, name) = _typeMemberQueries[q];
            var contexts = SharedContextsOf(caller);
            foreach (var canonArgs in contexts)
            {
                var visitingLocal = new HashSet<TypeValueExpr>(TypeExprComparer.Instance);
                var visitingInterproc = new HashSet<TypeValueExpr>(TypeExprComparer.Instance);
                void Walk(TypeValueExpr expr, List<ITypeSymbol>? currentArgs, int depth, bool interprocedural)
                {
                    var visiting = interprocedural ? visitingInterproc : visitingLocal;
                    if (depth > 8 || !visiting.Add(expr)) return;
                    switch (expr)
                    {
                        case MakeGenericSiteTypeExpr siteRef:
                        {
                            var site = _makeGenericSites[siteRef.SiteId];
                            if (!site.MemberQueries.Contains((kinds, name)))
                            {
                                site.MemberQueries.Add((kinds, name));
                                any = true;
                            }
                            break;
                        }
                        case DirectTypeExpr direct when !interprocedural:
                        {
                            var t = direct.Type;
                            if (!IsCanonDependent(t) && t is INamedTypeSymbol { IsGenericType: true } n && (n.IsUnboundGenericType || n.IsDefinition))
                                MarkDynamicallyAccessed(n.OriginalDefinition, kinds, name, describeOpen: true);
                            break;
                        }
                        case StaticFieldTypeExpr sf when _staticFieldTypeSources.TryGetValue(sf.Field, out var sfList):
                            foreach (var sub in sfList) Walk(sub, currentArgs, depth + 1, interprocedural: true);
                            break;
                        case KeyedTypeExpr keyed:
                        {
                            var stored = new List<TypeValueExpr>();
                            if (KeyedTypeSourcesOf(keyed, stored))
                                foreach (var sub in stored) Walk(sub, currentArgs, depth + 1, interprocedural: true);
                            break;
                        }
                        case MethodReturnTypeExpr mr:
                            WalkMethodFlow(mr.Method, static m => m, _methodReturnTypeSources, currentArgs, depth, (sub, a, nd) => Walk(sub, a, nd, interprocedural: true));
                            break;
                        case MethodParamTypeExpr mp:
                            WalkMethodFlow(mp.Method, m => (m, mp.Ordinal), _methodParamTypeSources, currentArgs, depth, (sub, a, nd) => Walk(sub, a, nd, interprocedural: true));
                            break;
                        case LocalTypeExpr loc:
                            WalkMethodFlow(loc.Method, m => (m, loc.LocalIndex), _localTypeSources, currentArgs, depth, (sub, a, nd) => Walk(sub, a, nd, interprocedural));
                            break;
                    }
                    visiting.Remove(expr);
                }
                foreach (var o in owners) Walk(o, canonArgs, 0, interprocedural: false);
            }
        }
        _typeMemberQueriesApplied = _typeMemberQueries.Count;
        return any;
    }

    private bool CloseMakeGenericTypeSites()
    {
        var any = PropagateTypeMemberQueries();

        foreach (var site in _makeGenericSites)
        {
            var contexts = SharedContextsOf(site.Caller);

            foreach (var canonArgs in contexts)
            {
                // NativeAOT's dataflow is per method: track constructibility per receiver expression so a
                // MethodReturn receiver sharing a site with a direct/local receiver does not poison the other.
                var recUnknown = false;
                var defs = new List<INamedTypeSymbol>();
                var defConstructible = new Dictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
                foreach (var expr in site.ReceiverExprs)
                {
                    var (exprTypes, exprUnknown, exprViaReturn) = ResolveSingleTypeExpr(expr, canonArgs);
                    if (exprUnknown) recUnknown = true;
                    foreach (var r in exprTypes)
                    {
                        if (r is INamedTypeSymbol { IsGenericType: true } n && (n.IsUnboundGenericType || n.IsDefinition))
                        {
                            var def = n.OriginalDefinition;
                            var isConstructible = !exprViaReturn;
                            if (!defConstructible.TryGetValue(def, out var prev))
                            {
                                defs.Add(def);
                                defConstructible[def] = isConstructible;
                            }
                            else if (isConstructible && !prev)
                            {
                                defConstructible[def] = true;
                            }
                        }
                    }
                }

                if (recUnknown && defs.Count == 0 && site.ScopeOwner is not null)
                    foreach (var def in _makeGenericOrder)
                        if (SymbolEqualityComparer.Default.Equals(EnclosingTestScope(def), site.ScopeOwner) && defConstructible.TryAdd(def, true))
                            defs.Add(def);

                foreach (var def in defs)
                {
                    var constructible = defConstructible[def];
                    var isProgramOrRdXml = IsProgramType(def) || IsProgramOrPackageType(def) || IsRdXmlTemplateDefinition(def);
                    if (!isProgramOrRdXml)
                    {
                        // DiagnosticSource's PropertyFetch helper generics directly named at a lowered MakeGenericType site
                        // (RefTypedFetchProperty<TObject, TProperty>, ValueTypedFetchProperty<,>, EnumeratePropertyFetch<ElementType>):
                        // instantiate over bounded (owner, memberType) pairs for arity 2 or owner/member-element types for arity 1.
                        // Scoping to System.Diagnostics.DiagnosticSource avoids blindly instantiating unrelated framework generics
                        // (e.g. ASP.NET Core StartupLoader.ConfigureServicesDelegateBuilder<>, IEnumerable<>, Action<>, System.Text.Json).
                        if (recUnknown || def.ContainingAssembly?.Name != "System.Diagnostics.DiagnosticSource") continue;
                        var fwParams = ChainTypeParameters(def);
                        var fwArity = fwParams.Length;
                        if (fwArity == 1)
                        {
                            foreach (var cand in CollectProgramReflectedAndElementTypes(requireKeptProperties: true))
                                any |= TryInstantiateFrameworkMakeGeneric(site, def, fwParams, [cand]);
                        }
                        else if (fwArity == 2)
                        {
                            foreach (var (ownerType, memberType) in CollectOwnerMemberTypePairs(requireKeptProperties: true))
                                any |= TryInstantiateFrameworkMakeGeneric(site, def, fwParams, [ownerType, memberType]);
                        }
                        continue;
                    }
                    foreach (var (qKinds, qName) in site.MemberQueries)
                        MarkDynamicallyAccessed(def, qKinds, qName, describeOpen: true);

                    var typeParams = ChainTypeParameters(def);
                    var arity = typeParams.Length;
                    if (arity <= 0 || arity > 4) continue;
                    if (site.TrackedArrayId is null && site.ArgSlots is not null && site.ArgSlots.Length != arity) continue;

                    var perPos = new List<ITypeSymbol>[arity];
                    var posUnknown = new bool[arity];
                    var posNonLocal = new HashSet<ITypeSymbol>[arity];
                    for (var i = 0; i < arity; i++)
                    {
                        HashSet<ITypeSymbol> localTypes;
                        if (site.TrackedArrayId is int arrId)
                        {
                            IReadOnlyList<TypeValueExpr> arrExprs = CanIndexTrackedArrayBySlot(arrId, arity)
                                ? [new ArrayElementTypeExpr(arrId, i)]
                                : [new ArrayElementTypeExpr(arrId, null), new UnknownTypeExpr(site.ScopeOwner)];
                            (perPos[i], posUnknown[i], localTypes) = ResolveTypeExprsWithLocality(arrExprs, canonArgs);
                        }
                        else if (site.ArgSlots is not null && site.ArgSlots.Length == arity)
                            (perPos[i], posUnknown[i], localTypes) = ResolveTypeExprsWithLocality(site.ArgSlots[i], canonArgs);
                        else if (site.UnknownArrayArgs is not null)
                            (perPos[i], posUnknown[i], localTypes) = ResolveTypeExprsWithLocality(site.UnknownArrayArgs, canonArgs);
                        else
                        {
                            perPos[i] = [];
                            posUnknown[i] = true;
                            localTypes = [];
                        }
                        var nonLocal = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                        foreach (var t in perPos[i])
                            if (!localTypes.Contains(t)) nonLocal.Add(t);
                        posNonLocal[i] = nonLocal;
                        if (posUnknown[i] && perPos[i].Count == 0)
                        {
                            var callerIsProgram = site.Caller?.ContainingType is { } ct && IsProgramOrPackageType(ct);
                            if (callerIsProgram)
                                perPos[i] = ScopedFallbackCandidates(site.ScopeOwner, typeParams[i], allowValueTypes: true);
                        }
                    }

                    any |= InstantiateSiteCombinations(site, def, typeParams, perPos, 0, new ITypeSymbol[arity], constructible, posNonLocal);
                }
            }
        }

        return any;
    }

    private static ImmutableArray<ITypeParameterSymbol> ChainTypeParameters(INamedTypeSymbol def)
    {
        if (def.ContainingType is null) return def.TypeParameters;
        var chain = new List<INamedTypeSymbol>();
        for (var cur = def.OriginalDefinition; cur is not null; cur = cur.ContainingType) chain.Add(cur);
        chain.Reverse();
        var builder = ImmutableArray.CreateBuilder<ITypeParameterSymbol>();
        foreach (var part in chain) builder.AddRange(part.TypeParameters);
        return builder.ToImmutable();
    }

    private bool InstantiateSiteCombinations(
        MakeGenericTypeSite site,
        INamedTypeSymbol def,
        ImmutableArray<ITypeParameterSymbol> typeParams,
        List<ITypeSymbol>[] perPos,
        int depth,
        ITypeSymbol[] current,
        bool constructible = true,
        HashSet<ITypeSymbol>[]? posNonLocal = null)
    {
        if (depth == typeParams.Length)
        {
            var args = ImmutableArray.Create(current);
            if (args.Any(a => !IsEligibleMakeGenericArg(RealType(a)) || IsCanonDependent(a))) return false;
            if (!SatisfiesConstraints(typeParams, args)) { NoteInvalidGenericType(def, args); return false; }
            INamedTypeSymbol? closedCache = null;
            var closedComputed = false;
            if (!IsAllowedMakeGenericValueTypeArgs(def, args, ref closedCache, ref closedComputed)) return false;
            // A value-type argument NativeAOT's dataflow can't see makes an instantiation it can't build at run time unless the
            // program already has that exact instantiation or a shared canonical template for it (e.g. C<Foo<__Canon>>).
            if (posNonLocal is not null)
                for (var i = 0; i < args.Length; i++)
                    if (args[i].IsValueType && posNonLocal[i].Contains(args[i]))
                    {
                        if (!closedComputed) { closedCache = ConstructNestedGeneric(def, args); closedComputed = true; }
                        if (closedCache is null) return false;
                        if (!_nonSpeculativeTypeInstances.Contains(closedCache)
                            && !HasRdXmlTemplate(closedCache)
                            && !(SharedGenerics && SharedGenericsInfo.Active
                                && SharedGenericsInfo.CanonicalizeArguments(closedCache) is { } canonical
                                && _nonSpeculativeCanonicalTemplates.Contains(canonical)))
                            return false;
                    }
            var changed = false;
            try
            {
                if (!closedComputed) { closedCache = ConstructNestedGeneric(def, args); closedComputed = true; }
                if (closedCache is not { } closed) return false;
                if (site.ResultSet.Add(closed))
                {
                    site.Results.Add(closed);
                    _makeGenericFlowDirty = true;
                    changed = true;
                }
                changed |= InstantiateMakeGenericTarget(closed, constructible);
            }
            catch (CompileError) { }
            return changed;
        }

        var any = false;
        var list = perPos[depth];
        var limit = Math.Min(list.Count, 64);
        for (var i = 0; i < limit; i++)
        {
            current[depth] = RealType(list[i]);
            any |= InstantiateSiteCombinations(site, def, typeParams, perPos, depth + 1, current, constructible, posNonLocal);
        }
        return any;
    }

    private bool InstantiateMakeGenericTarget(INamedTypeSymbol closed, bool constructible = true)
    {
        // An instantiation of a runtime directive template's shape (ModuleCodeGen.RdXml.cs) is what NativeAOT builds from the template.
        var templateKinds = RdXmlTemplateKinds(closed);
        if (templateKinds != 0) constructible = true;
        if (!constructible)
        {
            if (_rootedInstantiations.ContainsKey(closed)) return false;
            _rootedInstantiations[closed] = false;
        }
        else
        {
            if (_rootedInstantiations.TryGetValue(closed, out var prev) && prev) return false;
            _rootedInstantiations[closed] = true;
        }
        if (s_traceDam) Console.Error.WriteLine($"[csharpc] makegeneric instantiate {closed}{(constructible ? "" : " (necessary)")}");
        _speculativeInstances.Add(closed);
        var outer = _inSpeculativeInstantiation;
        _inSpeculativeInstantiation = true;
        try
        {
            TypeMethodTable(closed, null!);
            if (templateKinds != 0) ApplyRdXmlTemplate(closed, templateKinds);
            else if (constructible) MarkDynamicallyAccessed(closed, DamConstructors);
            return true;
        }
        catch (CompileError) { return false; }
        finally { _inSpeculativeInstantiation = outer; }
    }

    private bool CloseMakeGenericMethodSites()
    {
        if (_makeGenericMethodSites.Count == 0) return false;
        if (!_makeGenericMethodFlowDirty && _genericMethodDefinitions.Count == _makeGenericMethodDefsCountSeen)
            return false;
        if (!_hasMakeGenericMethod) return false;
        _makeGenericMethodFlowDirty = false;
        _makeGenericMethodDefsCountSeen = _genericMethodDefinitions.Count;

        GenericMethodTable();
        var any = false;
        foreach (var site in _makeGenericMethodSites)
        {
            var contexts = SharedContextsOf(site.Caller);

            foreach (var canonArgs in contexts)
            {
                var (targets, targetUnknown) = ResolveMethodExprs(site.TargetExprs, canonArgs);
                if (targetUnknown && targets.Count == 0 && site.Caller?.ContainingType is { } ct && IsProgramOrPackageType(ct))
                {
                    string? nameFilter = null;
                    if (site.TargetExprs is [NamedMethodLookupExpr namedLookup]) nameFilter = namedLookup.Name;
                    for (var d = 0; d < _genericMethodDefinitions.Count; d++)
                    {
                        var cand = _genericMethodDefinitions[d];
                        if ((nameFilter is null || cand.Name == nameFilter)
                            && (site.ScopeOwner is null || SymbolEqualityComparer.Default.Equals(EnclosingTestScope(cand), site.ScopeOwner)))
                            targets.Add(cand);
                    }
                }

                foreach (var target in targets)
                {
                    if (!target.IsGenericMethod || TypeSubstitution.IsOpen(target.ContainingType)) continue;
                    var def = target.OriginalDefinition;
                    if (!SymbolEqualityComparer.Default.Equals(target.ContainingType, def.ContainingType))
                    {
                        var mapped = target.ContainingType.GetMembers(target.Name).OfType<IMethodSymbol>()
                            .FirstOrDefault(m => m.IsGenericMethod && SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, def));
                        if (mapped is not null) def = mapped;
                    }
                    if (_genericMethodDefSeen.Add(def)) _genericMethodDefinitions.Add(def);
                    var arity = def.TypeParameters.Length;
                    if (arity <= 0 || arity > 4) continue;
                    if (site.TrackedArrayId is null && site.ArgSlots is not null && site.ArgSlots.Length != arity) continue;

                    var perPos = new List<ITypeSymbol>[arity];
                    var posUnknown = new bool[arity];
                    for (var i = 0; i < arity; i++)
                    {
                        if (site.TrackedArrayId is int arrId)
                        {
                            IReadOnlyList<TypeValueExpr> arrExprs = CanIndexTrackedArrayBySlot(arrId, arity)
                                ? [new ArrayElementTypeExpr(arrId, i)]
                                : [new ArrayElementTypeExpr(arrId, null), new UnknownTypeExpr(site.ScopeOwner)];
                            (perPos[i], posUnknown[i]) = ResolveTypeExprs(arrExprs, canonArgs);
                        }
                        else if (site.ArgSlots is not null && site.ArgSlots.Length == arity)
                            (perPos[i], posUnknown[i]) = ResolveTypeExprs(site.ArgSlots[i], canonArgs);
                        else if (site.UnknownArrayArgs is not null)
                            (perPos[i], posUnknown[i]) = ResolveTypeExprs(site.UnknownArrayArgs, canonArgs);
                        else
                        {
                            perPos[i] = [];
                            posUnknown[i] = true;
                        }
                        if (posUnknown[i])
                        {
                            _unknownArgGenericMethodDefs.Add(def);
                            if (perPos[i].Count == 0)
                                perPos[i] = ScopedFallbackCandidates(site.ScopeOwner, def.TypeParameters[i], allowValueTypes: true);
                        }
                    }
                    any |= InstantiateMethodSiteCombinations(def, perPos, 0, new ITypeSymbol[arity]);
                }
            }
        }
        return any;
    }

    private bool InstantiateMethodSiteCombinations(
        IMethodSymbol def,
        List<ITypeSymbol>[] perPos,
        int depth,
        ITypeSymbol[] current)
    {
        if (depth == def.TypeParameters.Length)
        {
            var args = ImmutableArray.Create(current);
            if (args.Any(a => !IsEligibleMakeGenericArg(RealType(a)) || IsCanonDependent(a))) return false;
            return TryAddTargetedGenericMethod(def, args);
        }
        var any = false;
        var list = perPos[depth];
        var limit = Math.Min(list.Count, 16);
        for (var i = 0; i < limit; i++)
        {
            current[depth] = RealType(list[i]);
            any |= InstantiateMethodSiteCombinations(def, perPos, depth + 1, current);
        }
        return any;
    }

    private bool TryAddTargetedGenericMethod(IMethodSymbol def, ImmutableArray<ITypeSymbol> args)
    {
        if (IsLimitedMetadata(def)) return false;
        if (args.Any(a => ReflectionNestingDepth(a) > 4)) return false;
        if (!SatisfiesConstraints(def.TypeParameters, args)) { NoteInvalidGenericMethod(def, args); return false; }
        var closed = def.Construct([.. args]);
        if (!_genericMethodKeys.Add((def, closed))) return false;
        try
        {
            var argMts = args.Select(a => MetadataMethodTable(a)).ToList();
            var defGlobal = DeferredMethodRecordGlobal(def);
            var closedGlobal = DeferredMethodRecordGlobal(closed);
            _genericMethods.Add((MemberIdentity(def), defGlobal, argMts, MemberIdentity(closed), closedGlobal));
            PromoteNonSpeculative(closed);
            return true;
        }
        catch (CompileError) { return false; }
    }

    internal void NoteReflectionDataAllMethod(IMethodSymbol method)
    {
        if (!ReflectionDataAll || _inSpeculativeInstantiation || _slotReference) return;
        var realOwner = RealType(method.ContainingType) as INamedTypeSymbol;
        if (realOwner is null || !IsProgramOrPackageType(realOwner) || CoreLib.IsCoreLib(realOwner)
            || TypeSubstitution.IsOpen(realOwner) || IsCanonDependent(realOwner)
            || method.MethodKind == MethodKind.StaticConstructor)
            return;
        if (method.MethodKind == MethodKind.Constructor)
        {
            MarkDynamicallyAccessed(realOwner, DamConstructors);
        }
        else
        {
            MarkDynamicallyAccessed(realOwner, DamMethods, method.Name);
        }
        if (realOwner.ContainingType is not null && !realOwner.IsGenericType)
            MarkNestedTypeUsed(realOwner);
        try
        {
            NoteNonSpeculativeTypeInstance(realOwner);
            TypeMethodTable(realOwner, null!);
        }
        catch (CompileError) { }
    }

    internal void NoteReflectionDataAllField(IFieldSymbol field)
    {
        if (!ReflectionDataAll || _inSpeculativeInstantiation) return;
        var realOwner = RealType(field.ContainingType) as INamedTypeSymbol;
        if (realOwner is null || !IsProgramOrPackageType(realOwner) || CoreLib.IsCoreLib(realOwner)
            || TypeSubstitution.IsOpen(realOwner) || IsCanonDependent(realOwner))
            return;
        MarkDynamicallyAccessed(realOwner, DamFields, field.Name);
        if (realOwner.ContainingType is not null && !realOwner.IsGenericType)
            MarkNestedTypeUsed(realOwner);
        try
        {
            NoteNonSpeculativeTypeInstance(realOwner);
            TypeMethodTable(realOwner, null!);
        }
        catch (CompileError) { }
    }

    private void MarkNestedTypeUsed(INamedTypeSymbol nested)
    {
        var owner = nested.ContainingType;
        if (owner is null || owner.IsGenericType || owner.TypeKind == TypeKind.Error) return;
        try { MetadataMethodTable(owner); MetadataMethodTable(nested); }
        catch (CompileError) { return; }
        if (!_nestedTypes.TryGetValue(owner, out var kept))
            _nestedTypes[owner] = kept = [];
        if (!kept.Contains(nested, SymbolEqualityComparer.Default))
        {
            kept.Add(nested);
            MarkNestedTypeUsed(owner);
        }
    }
}
