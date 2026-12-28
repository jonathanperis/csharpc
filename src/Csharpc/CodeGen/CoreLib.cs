using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Csharpc.CodeGen;

/// <summary>
/// The shadow corelib (docs/12-corelib.md): BCL types re-implemented in C# under
/// <c>src/Csharpc/corelib/</c>, compiled together with the user's program.
///
/// User code (and corelib code itself) binds against the *real* .NET reference assemblies, so
/// Roslyn's overload resolution, nullability and diagnostics are exact. A corelib type declares the
/// library type it implements with <c>[Shadows("System.Collections.Generic.List`1")]</c>; codegen
/// then redirects every library symbol to its shadow:
///
///   System.Collections.Generic.List&lt;int&gt;        -> CsharpcCoreLib.ListImpl&lt;int&gt;
///   List&lt;int&gt;.Add(int)                         -> ListImpl&lt;int&gt;.Add(int)
///   Enumerable.Where&lt;string&gt;(IEnumerable, Func) -> CsharpcCoreLib.EnumerableImpl.Where&lt;string&gt;(...)
///
/// Members are matched by name, generic arity and a canonical signature in which shadow types are
/// spelled with their real names, so a shadow member may mention either the real or the shadow
/// type. Type arguments are never rewritten: only the generic definition is swapped, which keeps
/// one canonical instantiation per real type (List&lt;List&lt;int&gt;&gt; -> ListImpl&lt;List&lt;int&gt;&gt;).
/// </summary>
public sealed class CoreLib
{
    public const string Namespace = "CsharpcCoreLib";
    public const string TreePrefix = "<corelib>/";

    private readonly Compilation _compilation;
    // Shadow declarations are discovered from syntax (no binding: hello world must not pay for the
    // corelib) and resolved to symbols lazily, by metadata name.
    private readonly Dictionary<string, string> _shadowNameByReal = [];      // real -> shadow metadata name
    private readonly Dictionary<string, string> _realByShadowName = [];      // shadow metadata name -> real
    private readonly Dictionary<string, List<string>> _memberShadowNames = []; // real -> [ShadowMembers] classes
    private readonly Dictionary<string, INamedTypeSymbol?> _resolved = [];
    private readonly Dictionary<ISymbol, ISymbol> _cache = new(SymbolEqualityComparer.Default);
    /// <summary>Library types without a shadow (most of them, and every type of an IL assembly): asked on every S()/TypeOf().</summary>
    private readonly HashSet<INamedTypeSymbol> _unmapped = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, INamedTypeSymbol?> _defShadow = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, INamedTypeSymbol?> _unmapDef = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, string?> _realNameCache = new(SymbolEqualityComparer.Default);
    // Reference-identity fast paths: Roslyn reuses symbol instances across operations and IL metadata, so a pointer lookup
    // bypasses DynamicErasure, IsLibrary, and recursive SymbolEqualityComparer hashing without conflating tuple-named symbols.
    private readonly Dictionary<ITypeSymbol, ITypeSymbol> _mapTypeRef = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IMethodSymbol, IMethodSymbol> _mapMethodRef = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IPropertySymbol, IPropertySymbol> _mapPropertyRef = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IFieldSymbol, IFieldSymbol> _mapFieldRef = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ITypeSymbol, ITypeSymbol> _unmapRef = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(ISymbol Real, ISymbol Shadow), ISymbol?> _definitionMatch = [];
    private INamedTypeSymbol? _intrinsics;
    private bool _intrinsicsResolved;

    /// <summary>CsharpcCoreLib.CoreIntrinsics: extern helpers whose bodies codegen synthesizes per instantiation.</summary>
    public INamedTypeSymbol? IntrinsicsType
    {
        get
        {
            if (!_intrinsicsResolved) { _intrinsics = Resolve(Namespace + ".CoreIntrinsics"); _intrinsicsResolved = true; }
            return _intrinsics;
        }
    }

    public CoreLib(Compilation compilation)
    {
        _compilation = compilation;
        List<Frontend.CoreLibAssembly.ShadowDeclaration> shadows = [];
        foreach (var tree in compilation.SyntaxTrees)
            if (tree.FilePath.StartsWith(TreePrefix, StringComparison.Ordinal))
                Frontend.CoreLibAssembly.ScanShadows(tree.GetRoot(), "", shadows);
        // A precompiled corelib (ADR 0015): the same declarations, indexed when it was built.
        if (shadows.Count == 0 && Frontend.CoreLibAssembly.Current is { } built
            && compilation.ReferencedAssemblyNames.Any(a => a.Name == Frontend.CoreLibAssembly.Name))
        {
            shadows.AddRange(built.Shadows);
            PrecompiledExports = built.Exports;
            _assembly = compilation.References.Select(compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
                .FirstOrDefault(a => a.Name == Frontend.CoreLibAssembly.Name);
        }
        // Upstream IL slice (ADR 0023): types served by a slice of the framework's IL drop their shadow (and their nested types').
        var upstream = Frontend.UpstreamSlice.Entries;
        if (upstream.Count > 0)
        {
            shadows.RemoveAll(s => upstream.Any(u => !u.Real.Contains('+') && (s.Real == u.Real || s.Real.StartsWith(u.Real + "+", StringComparison.Ordinal))));
            foreach (var (real, slice) in upstream)
            {
                _shadowNameByReal[real] = slice;
                _realByShadowName[slice] = real;
            }
        }
        // Reference-pack types served by an implementation assembly compiled from IL (System.Uri by System.Private.Uri, Frontend/ImplementationTwin.cs):
        // the same metadata name, resolved in that assembly. A shadow of such a type must not exist.
        foreach (var (real, assembly) in Frontend.ImplementationTwin.Entries)
        {
            shadows.RemoveAll(s => s.Real == real || s.Real.StartsWith(real + "+", StringComparison.Ordinal));
            _shadowNameByReal[real] = real;
            _twinAssembly[real] = assembly;
        }
        foreach (var (membersOnly, real, metadataName) in shadows)
        {
            if (!membersOnly)
            {
                _shadowNameByReal[real] = metadataName;
                _realByShadowName[metadataName] = real;
            }
            else
            {
                if (!_memberShadowNames.TryGetValue(real, out var list)) _memberShadowNames[real] = list = [];
                list.Add(metadataName);
            }
        }
    }

    /// <summary>[RuntimeExport] methods indexed with a precompiled corelib (null: scan the source corelib's symbols).</summary>
    public IReadOnlyList<Frontend.CoreLibAssembly.RuntimeExport>? PrecompiledExports { get; }

    /// <summary>The precompiled corelib assembly, when the corelib isn't part of the compilation's sources.</summary>
    private readonly IAssemblySymbol? _assembly;

    /// <summary>Metadata name -> the implementation assembly that serves the reference-pack type of that name (ImplementationTwin).</summary>
    private readonly Dictionary<string, string> _twinAssembly = [];

    private INamedTypeSymbol? Resolve(string metadataName)
    {
        if (_resolved.TryGetValue(metadataName, out var symbol)) return symbol;
        if (_twinAssembly.TryGetValue(metadataName, out var twin))
            return _resolved[metadataName] = _compilation.References.Select(_compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
                .FirstOrDefault(a => a.Name == twin)?.GetTypeByMetadataName(metadataName);
        return _resolved[metadataName] = _assembly?.GetTypeByMetadataName(metadataName) ?? _compilation.GetTypeByMetadataName(metadataName);
    }

    /// <summary>A corelib type by metadata name within the CsharpcCoreLib namespace ("SZArrayHelper`1"), source or precompiled.</summary>
    public INamedTypeSymbol? TypeNamed(string metadataName) => Resolve(Namespace + "." + metadataName);

    public bool HasShadows => _shadowNameByReal.Count > 0 || _memberShadowNames.Count > 0;

    /// <summary>True for any symbol declared in the corelib sources.</summary>
    public static bool IsCoreLib(ISymbol symbol)
    {
        var ns = symbol as INamespaceSymbol ?? symbol.ContainingNamespace;
        while (ns is { ContainingNamespace.IsGlobalNamespace: false }) ns = ns.ContainingNamespace;
        return ns is { Name: Namespace, ContainingNamespace.IsGlobalNamespace: true };
    }

    /// <summary>
    /// The [ShadowMembers] classes that add members to a library type (given as the library type or its corelib shadow), e.g. the
    /// corelib's SerializationGuardMembers for SerializationInfo's CoreLib-internal ThrowIfDeserializationInProgress.
    /// </summary>
    public IEnumerable<INamedTypeSymbol> MemberShadowsOf(INamedTypeSymbol type)
    {
        var real = RealNameOf(type) ?? Mangler.MetadataName(type.OriginalDefinition);
        if (!_memberShadowNames.TryGetValue(real, out var names)) yield break;
        foreach (var name in names)
            if (Resolve(name) is { } shadow) yield return shadow;
    }

    /// <summary>"System.Collections.Generic.List`1" for a shadow definition, else null.</summary>
    public string? RealNameOf(INamedTypeSymbol type)
    {
        if (_realByShadowName.Count == 0 || !IsCoreLib(type)) return null;
        var def = type.OriginalDefinition;
        if (_realNameCache.TryGetValue(def, out var cached)) return cached;
        return _realNameCache[def] = _realByShadowName.GetValueOrDefault(PlainMetadataName(def));
    }

    private static string PlainMetadataName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer
            ? PlainMetadataName(outer) + "+" + type.MetadataName
            : type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + type.MetadataName : type.MetadataName;

    private static bool IsEffectivelyPublic(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null; t = t.ContainingType)
            if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)) return false;
        return true;
    }

    private bool IsLibrary(ISymbol symbol)
    {
        var asm = symbol.ContainingAssembly;
        if (ReferenceEquals(asm, _compilation.Assembly) || (_assembly is not null && ReferenceEquals(asm, _assembly))) return false;
        return !SymbolEqualityComparer.Default.Equals(asm, _compilation.Assembly)
            && (_assembly is null || !SymbolEqualityComparer.Default.Equals(asm, _assembly));
    }

    // ======================================================================================
    // Types
    // ======================================================================================

    public ITypeSymbol Map(ITypeSymbol type)
    {
        if (_mapTypeRef.TryGetValue(type, out var cached)) return cached;
        var erased = DynamicErasure.Erase(type, _compilation); // dynamic is object at run time (DynamicErasure.cs)
        var result = erased is INamedTypeSymbol named && TryMap(named) is { } mapped ? mapped : erased;
        return _mapTypeRef[type] = result;
    }

    /// <summary>
    /// The inverse of <see cref="TryMap"/>, recursively: shadow types (anywhere in the type, e.g. as a type
    /// argument) become their real BCL types. Used to give types one canonical identity — e.g. an
    /// iterator implementing IAsyncEnumerable&lt;ListImpl&lt;int&gt;&gt; must match IAsyncEnumerable&lt;List&lt;int&gt;&gt;.
    /// </summary>
    public ITypeSymbol Unmap(ITypeSymbol type)
    {
        if (!HasShadows) return type;
        if (_unmapRef.TryGetValue(type, out var cached)) return cached;
        ITypeSymbol result;
        switch (type)
        {
            case IArrayTypeSymbol array:
            {
                var element = Unmap(array.ElementType);
                result = ReferenceEquals(element, array.ElementType) ? array : _compilation.CreateArrayTypeSymbol(element, array.Rank);
                break;
            }
            case IPointerTypeSymbol pointer:
            {
                var pointed = Unmap(pointer.PointedAtType);
                result = ReferenceEquals(pointed, pointer.PointedAtType) ? pointer : _compilation.CreatePointerTypeSymbol(pointed);
                break;
            }
            case IFunctionPointerTypeSymbol fp:
                result = TypeSubstitution.RewriteFunctionPointer(_compilation, fp, Unmap);
                break;
            case INamedTypeSymbol named:
            {
                if (named.ContainingType is not null)
                {
                    result = UnmapNested(named);
                    break;
                }
                var definition = named.OriginalDefinition;
                if (!_unmapDef.TryGetValue(definition, out var real))
                {
                    real = null;
                    if (IsCoreLib(definition))
                    {
                        var rawName = definition.ContainingNamespace is { IsGlobalNamespace: false } ns
                            ? ns.ToDisplayString() + "." + definition.MetadataName : definition.MetadataName;
                        if (_realByShadowName.TryGetValue(rawName, out var realName)
                            && _compilation.GetTypeByMetadataName(realName) is { } r && r.Arity == definition.Arity
                            && (IsEffectivelyPublic(r) || r.ContainingAssembly?.Name == "System.Private.CoreLib"))
                            real = r;
                    }
                    _unmapDef[definition] = real;
                }
                if (named.IsUnboundGenericType)
                {
                    result = (real ?? definition).ConstructUnboundGenericType();
                    break;
                }
                if (named.IsDefinition)
                {
                    result = real ?? named;
                    break;
                }
                var typeArgs = named.TypeArguments;
                if (typeArgs.Length == 0)
                {
                    result = real ?? named;
                    break;
                }
                ITypeSymbol[]? newArgs = null;
                for (var i = 0; i < typeArgs.Length; i++)
                {
                    var orig = typeArgs[i];
                    var unmapped = Unmap(orig);
                    if (newArgs is not null) newArgs[i] = unmapped;
                    else if (!ReferenceEquals(unmapped, orig))
                    {
                        newArgs = new ITypeSymbol[typeArgs.Length];
                        for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                        newArgs[i] = unmapped;
                    }
                }
                if (real is not null)
                    result = real.Construct(newArgs ?? [.. typeArgs]);
                else if (newArgs is not null)
                    result = definition.Construct(newArgs);
                else
                    result = named;
                break;
            }
            default:
                result = type;
                break;
        }
        return _unmapRef[type] = result;
    }

    private INamedTypeSymbol UnmapNested(INamedTypeSymbol named)
    {
        if (named.IsUnboundGenericType)
        {
            var rawName = PlainMetadataName(named.OriginalDefinition);
            return _realByShadowName.TryGetValue(rawName, out var realName)
                && _compilation.GetTypeByMetadataName(realName) is { } real && real.Arity == named.Arity
                && (IsEffectivelyPublic(real) || real.ContainingAssembly?.Name == "System.Private.CoreLib")
                ? real.ConstructUnboundGenericType()
                : named;
        }
        var outer = named.ContainingType!;
        var unmappedOuter = (INamedTypeSymbol)Unmap(outer);
        INamedTypeSymbol? target = null;
        if (!ReferenceEquals(unmappedOuter, outer))
            target = unmappedOuter.GetTypeMembers().FirstOrDefault(t => t.MetadataName == named.MetadataName && t.Arity == named.Arity);
        if (target is null)
        {
            var sameDefOuter = UnmapTypeArgumentsOnly(outer);
            if (!ReferenceEquals(sameDefOuter, outer))
                target = sameDefOuter.GetTypeMembers().FirstOrDefault(t => t.MetadataName == named.MetadataName && t.Arity == named.Arity);
        }
        var outerChanged = target is not null;
        var isUnconstructed = named.IsDefinition || named.Arity == 0 || SymbolEqualityComparer.Default.Equals(named, named.ConstructedFrom);
        target ??= named.Arity > 0 && !isUnconstructed ? named.ConstructedFrom : named;
        if (isUnconstructed)
            return outerChanged ? target : named;
        var typeArgs = named.TypeArguments;
        ITypeSymbol[]? newArgs = null;
        for (var i = 0; i < typeArgs.Length; i++)
        {
            var orig = typeArgs[i];
            var unmapped = Unmap(orig);
            if (newArgs is not null) newArgs[i] = unmapped;
            else if (!ReferenceEquals(unmapped, orig))
            {
                newArgs = new ITypeSymbol[typeArgs.Length];
                for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                newArgs[i] = unmapped;
            }
        }
        if (!outerChanged && newArgs is null) return named;
        return target.Construct(newArgs ?? [.. typeArgs]);
    }

    private INamedTypeSymbol UnmapTypeArgumentsOnly(INamedTypeSymbol named)
    {
        var outer = named.ContainingType;
        var newOuter = outer is not null ? UnmapTypeArgumentsOnly(outer) : null;
        var outerChanged = outer is not null && !ReferenceEquals(newOuter, outer);
        INamedTypeSymbol? target = outerChanged
            ? newOuter!.GetTypeMembers().FirstOrDefault(t => t.MetadataName == named.MetadataName && t.Arity == named.Arity)
            : null;
        outerChanged = target is not null;
        var isUnconstructed = named.IsDefinition || named.Arity == 0 || SymbolEqualityComparer.Default.Equals(named, named.ConstructedFrom);
        target ??= named.Arity > 0 && !isUnconstructed ? named.ConstructedFrom : named;
        if (isUnconstructed)
            return outerChanged ? target : named;
        var typeArgs = named.TypeArguments;
        ITypeSymbol[]? newArgs = null;
        for (var i = 0; i < typeArgs.Length; i++)
        {
            var orig = typeArgs[i];
            var unmapped = Unmap(orig);
            if (newArgs is not null) newArgs[i] = unmapped;
            else if (!ReferenceEquals(unmapped, orig))
            {
                newArgs = new ITypeSymbol[typeArgs.Length];
                for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                newArgs[i] = unmapped;
            }
        }
        if (!outerChanged && newArgs is null) return named;
        return target.Construct(newArgs ?? [.. typeArgs]);
    }

    public INamedTypeSymbol? TryMap(INamedTypeSymbol type)
    {
        if (!HasShadows || !IsLibrary(type)) return null;
        if (_cache.TryGetValue(type, out var cached)) return (INamedTypeSymbol)cached;
        if (_unmapped.Contains(type)) return null;
        var definition = type.OriginalDefinition;
        if (!_defShadow.TryGetValue(definition, out var shadow))
        {
            shadow = null;
            if (_shadowNameByReal.TryGetValue(Mangler.MetadataName(definition), out var shadowName)
                && Resolve(shadowName) is { } resolved
                // The implementation's own type of a twin pair is itself.
                && !SymbolEqualityComparer.Default.Equals(resolved, definition)
                // A framework library compiled from its IL keeps internal copies of CoreLib-internal types under the same names (System.Runtime.
                // Numerics' System.IUtfChar<TSelf>, implemented by its own Utf16Char): those are its own types, not the CoreLib slice's.
                && !(shadowName.StartsWith(Namespace + ".Upstream.", StringComparison.Ordinal) && !IsEffectivelyPublic(definition)
                    && definition.ContainingAssembly?.Name != "System.Private.CoreLib"))
                shadow = resolved;
            _defShadow[definition] = shadow;
        }
        if (shadow is null)
        {
            _unmapped.Add(type);
            return null;
        }

        INamedTypeSymbol result;
        if (type.ContainingType is { } outer && TryMap(outer) is { } mappedOuter)
        {
            var nested = mappedOuter.GetTypeMembers(shadow.Name, shadow.Arity).FirstOrDefault()
                ?? throw CompileError.Unsupported($"corelib: nested shadow '{shadow.Name}' not found in '{mappedOuter}'", shadow);
            result = type.IsUnboundGenericType ? nested.ConstructUnboundGenericType()
                : type.TypeArguments.Length > 0 && !type.IsDefinition ? nested.Construct([.. type.TypeArguments]) : nested;
        }
        else
        {
            result = type.IsUnboundGenericType ? shadow.ConstructUnboundGenericType()
                : shadow.Arity > 0 && !type.IsDefinition ? shadow.Construct([.. type.TypeArguments]) : shadow;
        }
        _cache[type] = result;
        return result;
    }

    // ======================================================================================
    // Members
    // ======================================================================================

    public IMethodSymbol Map(IMethodSymbol method)
    {
        if (_mapMethodRef.TryGetValue(method, out var fast)) return fast;
        var original = method;
        method = DynamicErasure.Erase(method, _compilation);
        if (!HasShadows || !IsLibrary(method)) return _mapMethodRef[original] = method;
        if (_cache.TryGetValue(method, out var cached)) return _mapMethodRef[original] = (IMethodSymbol)cached;
        var result = method;
        // Hand-written intrinsics (src/runtime/*.c, LLVM intrinsics) take priority over C# shadows,
        // except Finalize() where a shadowed CoreLib type (e.g. SafeHandleImpl) may define a real finalizer.
        var isFinalize = method is { Name: "Finalize", IsStatic: false, ReturnsVoid: true, Parameters.IsEmpty: true };
        if ((!isFinalize && Intrinsics.TryGet(method, out _)) || (method.MethodKind == MethodKind.Constructor && Intrinsics.TryGetConstructor(method, out _)))
        { _cache[method] = method; return _mapMethodRef[original] = method; }
        if (method.ContainingType is { } type && TryMap(type) is { } shadowType
            && MatchDefinition(method.OriginalDefinition, shadowType.OriginalDefinition) is IMethodSymbol match)
        {
            result = InConstructed(match, shadowType);
            if (method.IsGenericMethod && !method.IsDefinition) result = result.Construct([.. method.TypeArguments]);
        }
        // An override the shadow doesn't redeclare (UTF8Encoding.GetPreamble): bind to the base member; the
        // call still dispatches virtually to whatever the shadow hierarchy overrides.
        else if (method.OverriddenMethod is { } overridden && method.ContainingType is { } derived && TryMap(derived) is not null)
            result = Map(overridden);
        else if (method.ContainingType is { } owner
                 && _memberShadowNames.TryGetValue(Mangler.MetadataName(owner.OriginalDefinition), out var extensions))
        {
            foreach (var extensionName in extensions)
            {
                if (Resolve(extensionName) is not { } extension) continue;
                // Static members match static members; instance members match [ShadowInstance] statics
                // that take the receiver as their first parameter.
                var extra = method.IsStatic
                    ? MatchDefinition(method.OriginalDefinition, extension) as IMethodSymbol
                    : MatchInstanceShadow(method.OriginalDefinition, extension);
                if (extra is null) continue;
                result = method.IsGenericMethod && !method.IsDefinition ? extra.Construct([.. method.TypeArguments]) : extra;
                break;
            }
        }
        _cache[method] = result;
        return _mapMethodRef[original] = result;
    }

    /// <summary>
    /// A member a library type inherits from a library base class its shadow doesn't derive from
    /// (FileSystemWatcher's Component.Dispose(): the shadow is no Component): the shadow's own member of
    /// that signature, or null when the call binds normally.
    /// </summary>
    public IMethodSymbol? MapForReceiver(IMethodSymbol method, ITypeSymbol? receiver)
    {
        if (!HasShadows || method.IsStatic || receiver is not INamedTypeSymbol { TypeKind: TypeKind.Class } r || !IsLibrary(method)
            || method.ContainingType is not { TypeKind: TypeKind.Class } owner || SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, r.OriginalDefinition)
            || (IsCoreLib(r) ? r : TryMap(r)) is not { } shadow)
            return null;
        var mappedOwner = TryMap(owner) ?? owner;
        // A corelib class may derive from the library class itself rather than from its mapping: ConsoleOutWriter : System.IO.TextWriter, which
        // is served from the framework's IL (upstream-types). Its `base(...)` and `base.ReadLine()` then bind normally; matching them against the
        // receiver's own members would make each call itself.
        // (The call's target has been through the redirection already, so `owner` may be the framework's type while the corelib class names the
        // reference assembly's: compare each base class mapped too.)
        for (INamedTypeSymbol? t = shadow; t is not null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, mappedOwner.OriginalDefinition)
                || SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, owner.OriginalDefinition)
                || (TryMap(t) is { } mappedBase && SymbolEqualityComparer.Default.Equals(mappedBase.OriginalDefinition, owner.OriginalDefinition))) return null;
        for (INamedTypeSymbol? t = shadow; t is not null && IsCoreLib(t); t = t.BaseType)
            if (MatchDefinition(method.OriginalDefinition, t.OriginalDefinition) is IMethodSymbol { IsStatic: false } match)
                return InConstructed(match, t);
        return null;
    }

    public IPropertySymbol Map(IPropertySymbol property)
    {
        if (_mapPropertyRef.TryGetValue(property, out var fast)) return fast;
        var original = property;
        property = DynamicErasure.EraseMember(property, _compilation);
        if (!HasShadows || !IsLibrary(property)) return _mapPropertyRef[original] = property;
        if (_cache.TryGetValue(property, out var cached)) return _mapPropertyRef[original] = (IPropertySymbol)cached;
        var result = property;
        if (Intrinsics.TryGetProperty(property, out _)) { _cache[property] = property; return _mapPropertyRef[original] = property; }
        if (property.ContainingType is { } type && TryMap(type) is { } shadowType
            && MatchDefinition(property.OriginalDefinition, shadowType.OriginalDefinition) is IPropertySymbol match)
            result = InConstructed(match, shadowType);
        // An override the mapped type doesn't declare, as for methods above: the reference pack's SafeFileHandle overrides IsInvalid
        // (the Unix implementation does), the Windows one inherits SafeHandleZeroOrMinusOneIsInvalid's. Bind to the base property; the
        // call still dispatches virtually to whatever the mapped hierarchy overrides.
        else if (property.OverriddenProperty is { } overridden && property.ContainingType is { } derived && TryMap(derived) is not null)
            result = Map(overridden);
        else if (property.IsStatic && property.ContainingType is { } owner
                 && _memberShadowNames.TryGetValue(Mangler.MetadataName(owner.OriginalDefinition), out var extensions))
        {
            // [ShadowMembers] classes can supply static properties too (Console.Out, Environment.CurrentDirectory).
            foreach (var extensionName in extensions)
                if (Resolve(extensionName) is { } extension && MatchDefinition(property.OriginalDefinition, extension) is IPropertySymbol extra)
                {
                    result = extra;
                    break;
                }
        }
        _cache[property] = result;
        return _mapPropertyRef[original] = result;
    }

    public IFieldSymbol Map(IFieldSymbol field)
    {
        if (_mapFieldRef.TryGetValue(field, out var fast)) return fast;
        var original = field;
        field = DynamicErasure.EraseMember(field, _compilation);
        if (!HasShadows || !IsLibrary(field)) return _mapFieldRef[original] = field;
        if (_cache.TryGetValue(field, out var cached)) return _mapFieldRef[original] = (IFieldSymbol)cached;
        var result = field;
        if (field.ContainingType is { } type && TryMap(type) is { } shadowType
            && shadowType.GetMembers(field.Name).OfType<IFieldSymbol>().FirstOrDefault() is { } match)
            result = match;
        _cache[field] = result;
        return _mapFieldRef[original] = result;
    }

    /// <summary>
    /// <c>[ShadowInstance] static R Name(T @this, P1 p1, ...)</c> in a [ShadowMembers("T")] class implements the
    /// library instance method <c>T.Name(P1, ...)</c> (e.g. string.Substring) in C#.
    /// </summary>
    public static bool IsInstanceShadow(IMethodSymbol method) =>
        method.IsStatic && method.Parameters.Length > 0 && IsCoreLib(method)
        && s_instanceShadow.GetValue(method.OriginalDefinition, m =>
            new StrongBox<bool>(m.GetAttributes().Any(a => a.AttributeClass?.Name == "ShadowInstanceAttribute"))).Value;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMethodSymbol, StrongBox<bool>> s_instanceShadow = new();

    private IMethodSymbol? MatchInstanceShadow(IMethodSymbol real, INamedTypeSymbol shadow)
    {
        if (_definitionMatch.TryGetValue((real, shadow), out var known)) return known as IMethodSymbol;
        // An explicit interface implementation (char's ISpanFormattable.TryFormat) is shadowed under the interface
        // member's name: a C# method can't be called "System.ISpanFormattable.TryFormat".
        var name = real.MethodKind == MethodKind.ExplicitInterfaceImplementation && real.ExplicitInterfaceImplementations.Length == 1
            ? real.ExplicitInterfaceImplementations[0].MetadataName : real.MetadataName;
        var key = $"{name}`{real.Arity}({string.Join(",", real.Parameters.Select(Param))})";
        var match = shadow.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m =>
            m.IsStatic && m.Arity == real.Arity && m.Parameters.Length == real.Parameters.Length + 1 && IsInstanceShadow(m)
            && $"{m.MetadataName}`{m.Arity}({string.Join(",", m.Parameters.Skip(1).Select(Param))})" == key);
        _definitionMatch[(real, shadow)] = match;
        return match;
    }

    private static T InConstructed<T>(T definitionMember, INamedTypeSymbol constructedType) where T : class, ISymbol =>
        constructedType.IsDefinition
            ? definitionMember
            : constructedType.GetMembers(definitionMember.Name).OfType<T>()
                .First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definitionMember));

    private ISymbol? MatchDefinition(ISymbol real, INamedTypeSymbol shadow)
    {
        if (_definitionMatch.TryGetValue((real, shadow), out var known)) return known;
        var key = Signature(real);
        var name = real.MetadataName;
        var match = shadow.GetMembers(real.Name).FirstOrDefault(m => m.Kind == real.Kind && m.MetadataName == name
            && m.DeclaredAccessibility != Accessibility.Private && Signature(m) == key);
        if (match is null && real.Name != name)
            match = shadow.GetMembers().FirstOrDefault(m => m.Kind == real.Kind && m.MetadataName == name
                && m.DeclaredAccessibility != Accessibility.Private && Signature(m) == key);
        return _definitionMatch[(real, shadow)] = match;
    }

    // ======================================================================================
    // Canonical signatures (shadow types spelled with their real names)
    // ======================================================================================

    private string Signature(ISymbol member) => member switch
    {
        // Conversion operators differ only by return type (op_Explicit(JsonNode) -> int / -> bool ...).
        IMethodSymbol m => $"{(m.IsStatic ? "static " : "")}{m.MetadataName}`{m.Arity}({string.Join(",", m.Parameters.Select(Param))})"
            + (m.MethodKind == MethodKind.Conversion ? "->" + Canon(m.ReturnType) : ""),
        IPropertySymbol p => $"{(p.IsStatic ? "static " : "")}{p.MetadataName}[{string.Join(",", p.Parameters.Select(Param))}]",
        _ => member.MetadataName,
    };

    private string Param(IParameterSymbol p) => (p.RefKind == RefKind.None ? "" : p.RefKind + " ") + Canon(p.Type);

    private string Canon(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } tp => "!!" + tp.Ordinal,
        ITypeParameterSymbol tp => "!" + (tp.ContainingType is { } owner ? FullName(owner) : "") + ":" + tp.Ordinal,
        IArrayTypeSymbol a => Canon(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]",
        IPointerTypeSymbol p => Canon(p.PointedAtType) + "*",
        INamedTypeSymbol n => FullName(n) + (AllTypeArguments(n) is { Count: > 0 } args ? "<" + string.Join(",", args.Select(Canon)) + ">" : ""),
        _ => type.ToDisplayString(),
    };

    private string FullName(INamedTypeSymbol type) => RealNameOf(type) ?? Mangler.MetadataName(type.OriginalDefinition);

    private static List<ITypeSymbol> AllTypeArguments(INamedTypeSymbol type)
    {
        List<ITypeSymbol> args = [];
        for (var t = type; t is not null; t = t.ContainingType) args.InsertRange(0, t.TypeArguments);
        return args;
    }
}
