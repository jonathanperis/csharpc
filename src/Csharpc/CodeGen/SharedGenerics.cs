using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Csharpc.Frontend.Il;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Shared generic code (ADR 0026): canonical forms, which methods are compiled once per canonical form, and the generic dictionary each
/// canonical body needs. A canonical form names every reference-type type argument by a positional marker, CsharpcCoreLib.__Canon0,
/// __Canon1, ...: the marker of a type parameter is its position in the flattened parameter list of its class and the classes that contain
/// it (stable: it does not depend on which other arguments are reference types, so C&lt;string, int&gt; is C&lt;__Canon0, int&gt; and
/// C&lt;int, string&gt; is C&lt;int, __Canon1&gt;). A canonical body can therefore tell List&lt;TKey&gt; from List&lt;TValue&gt;, which a single
/// __Canon could not, and ask its dictionary for the right one. Markers are internal, never instantiated and never observable.
/// </summary>
/// <summary>
/// Why a definition stays exact. Formatted only when the report asks: the analysis runs for every generic definition the program reaches,
/// and display strings of symbols are most of what it would otherwise allocate.
/// </summary>
internal sealed class SharingReason(string text, ISymbol? subject = null, string? suffix = null, SharingReason? inner = null)
{
    public static implicit operator SharingReason(string text) => new(text);
    public override string ToString() => text + inner + subject?.ToDisplayString() + suffix;
}

internal sealed class SharedGenerics(Compilation compilation, IlAssemblySet? il, Func<IMethodSymbol, IMethodSymbol>? redirect = null,
    Func<IMethodSymbol, bool>? isUserMethod = null, Func<ITypeSymbol, bool>? isUserType = null, Func<IFieldSymbol, IFieldSymbol>? redirectField = null)
{
    /// <summary>The most type parameters (flattened) a shared class may have; classes with more stay exact.</summary>
    public const int MarkerCount = 8;

    private readonly INamedTypeSymbol?[] _markers = [.. Enumerable.Range(0, MarkerCount).Select(i => compilation.GetTypeByMetadataName(CoreLib.Namespace + ".__Canon" + i))];
    private readonly ConcurrentDictionary<INamedTypeSymbol, bool> _canonicalizableStructDefs = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, IMethodSymbol?> _tryCanonicalMethods = new(SymbolEqualityComparer.Default);

    private bool HasMarkers => _markers[0] is not null;

    private bool? _active;

    /// <summary>Does this compile share anything? Not when the corelib has no markers (then the flag costs nothing and changes nothing).</summary>
    public bool Active => _active ??= HasMarkers;

    /// <summary>Is this type one of the canonical markers?</summary>
    public bool IsMarker(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { Arity: 0, Name: ['_', '_', 'C', 'a', 'n', 'o', 'n', ..] } named) return false;
        foreach (var marker in _markers)
            if (SymbolEqualityComparer.Default.Equals(marker, named)) return true;
        return false;
    }

    private static INamedTypeSymbol NormalizeTuple(INamedTypeSymbol type) =>
        type.IsTupleType && type.TupleUnderlyingType is { } u && !ReferenceEquals(u, type) ? u : type;

    private static bool HasGenericArguments(INamedTypeSymbol type) =>
        type.IsGenericType || (type.ContainingType is { } outer && HasGenericArguments(outer));

    private bool IsCanonicalizableStruct(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Struct && HasGenericArguments(type)
        && HasCanonicalizableStructFields(NormalizeTuple(type).OriginalDefinition, visiting: null);

    private bool HasCanonicalizableStructFields(INamedTypeSymbol definition, HashSet<INamedTypeSymbol>? visiting)
    {
        if (_canonicalizableStructDefs.TryGetValue(definition, out var known)) return known;
        // Nullable<T>, Span<T>/Memory<T>, and span enumerators lower structurally/as intrinsics without
        // generic field reflection issues (Span<T> contains a ref field in runtime metadata).
        if (TypeMapper.IsSpan(definition) || TypeMapper.IsSpanEnumerator(definition) || TypeMapper.IsNullable(definition))
            return _canonicalizableStructDefs[definition] = true;
        visiting ??= new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        if (!visiting.Add(definition)) return true;
        var ok = true;
        foreach (var member in definition.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field) continue;
            if (field.IsFixedSizeBuffer) { ok = false; break; }
            var ft = field.Type;
            if (!MentionsTypeParameter(ft)) continue;
            if (ft is ITypeParameterSymbol || ft.IsReferenceType) continue;
            if (ft is not INamedTypeSymbol fs || fs.TypeKind != TypeKind.Struct || !HasGenericArguments(fs)
                || !HasCanonicalFormOverParameters(fs)
                || !HasCanonicalizableStructFields(NormalizeTuple(fs).OriginalDefinition, visiting))
            {
                ok = false;
                break;
            }
        }
        visiting.Remove(definition);
        if (visiting.Count == 0) _canonicalizableStructDefs[definition] = ok;
        return ok;
    }

    /// <summary>
    /// The canonical form of a type instantiation (replacing plain reference-type leaves in pre-order inside classes and generic structs
    /// with positional markers), or null when it has none (a nested enum over reference types, a delegate or multi-dimensional array
    /// argument, a struct with an uncanonicalizable generic field, or more reference-type leaves than there are markers).
    /// </summary>
    public INamedTypeSymbol? CanonicalizeArguments(INamedTypeSymbol type)
    {
        // (asked for every method and struct of every instantiation: Construct allocates, so the answer is kept per type)
        if (_canonicalTypes.TryGetValue(type, out var known)) return known;
        var index = 0;
        return _canonicalTypes[type] = CanonicalizeNamed(type, ref index, out _);
    }

    private readonly ConcurrentDictionary<INamedTypeSymbol, INamedTypeSymbol?> _canonicalTypes = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, IMethodSymbol> _canonicalMethods = new(SymbolEqualityComparer.Default);

    private INamedTypeSymbol? CanonicalizeNamed(INamedTypeSymbol type, ref int index, out bool changed)
    {
        var source = NormalizeTuple(type);
        INamedTypeSymbol? outer = null;
        var outerChanged = false;
        if (source.ContainingType is { } containing)
        {
            outer = CanonicalizeNamed(containing, ref index, out outerChanged);
            if (outer is null) { changed = false; return null; }
        }
        if (source.Arity == 0)
        {
            changed = outerChanged;
            return !outerChanged ? type : outer!.GetTypeMembers(source.Name, 0)
                .First(t => SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, source.OriginalDefinition));
        }
        var arguments = new ITypeSymbol[source.Arity];
        var argsChanged = false;
        for (var i = 0; i < arguments.Length; i++)
        {
            var arg = CanonicalizeTypeArgument(source.TypeArguments[i], ref index, out var argChanged);
            if (arg is null) { changed = false; return null; }
            arguments[i] = arg;
            argsChanged |= argChanged;
        }
        changed = outerChanged || argsChanged;
        if (!changed) return type;
        var definition = !outerChanged ? source.ConstructedFrom
            : outer!.GetTypeMembers(source.Name, source.Arity)
                .First(t => SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, source.OriginalDefinition));
        return definition.Construct(arguments);
    }

    private ITypeSymbol? CanonicalizeTypeArgument(ITypeSymbol argument, ref int index, out bool changed)
    {
        if (argument is ITypeParameterSymbol) { changed = false; return argument; }
        if (argument.IsReferenceType)
        {
            if (index >= MarkerCount || _markers[index] is not { } marker || !IsPlainReference(argument))
            {
                changed = false;
                return null;
            }
            changed = !SymbolEqualityComparer.Default.Equals(argument, marker);
            index++;
            return marker;
        }
        if (argument is INamedTypeSymbol named && IsCanonicalizableStruct(named))
            return CanonicalizeNamed(named, ref index, out changed);
        if (MentionsReferenceArgument(argument)) { changed = false; return null; }
        changed = false;
        return argument;
    }

    /// <summary>Pre-order reference-type leaf arguments matching <see cref="CanonicalizeArguments"/> and <see cref="TryCanonicalize(IMethodSymbol)"/>.</summary>
    public List<ITypeSymbol> MarkerArguments(INamedTypeSymbol type)
    {
        var arguments = new List<ITypeSymbol>();
        CollectMarkerArguments(type, arguments);
        return arguments;
    }

    /// <summary>Pre-order reference-type leaf arguments matching <see cref="TryCanonicalize(IMethodSymbol)"/> (owner leaves, then method leaves).</summary>
    public List<ITypeSymbol> MarkerArguments(IMethodSymbol method)
    {
        var arguments = new List<ITypeSymbol>();
        if (method.ContainingType is { } owner) CollectMarkerArguments(owner, arguments);
        foreach (var argument in method.TypeArguments) CollectMarkerArgument(argument, arguments);
        return arguments;
    }

    private void CollectMarkerArguments(INamedTypeSymbol type, List<ITypeSymbol> arguments)
    {
        var source = NormalizeTuple(type);
        if (source.ContainingType is { } outer) CollectMarkerArguments(outer, arguments);
        foreach (var argument in source.TypeArguments) CollectMarkerArgument(argument, arguments);
    }

    private void CollectMarkerArgument(ITypeSymbol argument, List<ITypeSymbol> arguments)
    {
        if (argument is ITypeParameterSymbol) return;
        if (argument.IsReferenceType) arguments.Add(argument);
        else if (argument is INamedTypeSymbol named && IsCanonicalizableStruct(named)) CollectMarkerArguments(named, arguments);
    }

    /// <summary>
    /// Reference types a shared body can test, cast to and allocate arrays of through one method table from its dictionary
    /// (csrt_isinst_class): classes, interfaces, single-dimension arrays, System.Delegate/MulticastDelegate, and delegates
    /// (variance up to 21 type parameters is registered with csrt_register_variant_interface). Multi-dimensional arrays keep
    /// their instantiations exact.
    /// </summary>
    private static bool IsWaitHandleBase(ITypeSymbol type) =>
        type is INamedTypeSymbol
        {
            Name: "WaitHandle" or "EventWaitHandle",
            ContainingType: null,
            ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
        };

    private static bool IsPlainReference(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => array.IsSZArray,
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } d => d.TypeArguments.Length <= 21,
        _ when IsWaitHandleBase(type) => false,
        _ => true,
    };

    /// <summary>The type arguments of a class and of the classes that contain it, outermost first: marker N stands for argument N.</summary>
    public static List<ITypeSymbol> FlatArguments(INamedTypeSymbol type)
    {
        var arguments = type.ContainingType is { } outer ? FlatArguments(outer) : [];
        arguments.AddRange(type.TypeArguments);
        return arguments;
    }

    /// <summary>The exact type a canonical type stands for in one instantiation: each marker replaced by that instantiation's argument.</summary>
    public ITypeSymbol Instantiate(ITypeSymbol canonical, List<ITypeSymbol> arguments) => canonical switch
    {
        _ when !MentionsMarker(canonical) => canonical,
        IArrayTypeSymbol array => compilation.CreateArrayTypeSymbol(Instantiate(array.ElementType, arguments), array.Rank),
        IPointerTypeSymbol pointer => compilation.CreatePointerTypeSymbol(Instantiate(pointer.PointedAtType, arguments)),
        IFunctionPointerTypeSymbol fp => TypeSubstitution.RewriteFunctionPointer(compilation, fp, t => Instantiate(t, arguments)),
        INamedTypeSymbol named when IsMarker(named) => arguments[Array.FindIndex(_markers, m => SymbolEqualityComparer.Default.Equals(m, named))],
        INamedTypeSymbol named => InstantiateNamed(named, arguments),
        _ => throw new InvalidOperationException($"shared generics: no exact form of '{canonical}'"),
    };

    private INamedTypeSymbol InstantiateNamed(INamedTypeSymbol named, List<ITypeSymbol> arguments)
    {
        var source = NormalizeTuple(named);
        var definition = source.OriginalDefinition;
        if (source.ContainingType is { } outer && (outer.IsGenericType || outer.ContainingType is not null))
            definition = InstantiateNamed(outer, arguments).GetTypeMembers(source.Name, source.Arity)
                .First(t => SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, source.OriginalDefinition));
        return source.Arity == 0 ? definition : definition.Construct([.. source.TypeArguments.Select(a => Instantiate(a, arguments))]);
    }

    /// <summary>A value type with a reference type somewhere in its type arguments (such instantiations stay exact).</summary>
    public static bool MentionsReferenceArgument(ITypeSymbol type) =>
        type is INamedTypeSymbol named && (AnyArgument(named.TypeArguments, static a => a.IsReferenceType || MentionsReferenceArgument(a))
            || (named.ContainingType is { } outer && MentionsReferenceArgument(outer)));

    // (LINQ over an ImmutableArray boxes it: these run for every type the analysis looks at)
    private static bool AnyArgument(System.Collections.Immutable.ImmutableArray<ITypeSymbol> arguments, Func<ITypeSymbol, bool> test)
    {
        foreach (var argument in arguments)
            if (test(argument)) return true;
        return false;
    }

    /// <summary>
    /// The canonical form of a method: its class's canonical form, and its own reference-type type arguments replaced by the markers that
    /// follow its class's flattened parameters (Enumerable.Select&lt;string, Customer&gt; is Select&lt;__Canon0, __Canon1&gt;,
    /// Box&lt;string&gt;.Map&lt;Customer&gt; is Box&lt;__Canon0&gt;.Map&lt;__Canon1&gt;). The method itself when it has no canonical form.
    /// </summary>
    /// <summary>The canonical form of a method, or null when its owner or type arguments cannot canonicalize.</summary>
    public IMethodSymbol? TryCanonicalize(IMethodSymbol method) =>
        _tryCanonicalMethods.GetOrAdd(method, ComputeCanonical);

    public IMethodSymbol Canonicalize(IMethodSymbol method)
    {
        if (_canonicalMethods.TryGetValue(method, out var known)) return known;
        return _canonicalMethods[method] = TryCanonicalize(method) ?? method;
    }

    private IMethodSymbol? ComputeCanonical(IMethodSymbol method)
    {
        if (!HasMarkers || method.ContainingType is not { } owner) return null;
        var index = 0;
        if (CanonicalizeNamed(owner, ref index, out var ownerChanged) is not { } canonicalOwner) return null;
        var arguments = method.TypeArguments;
        var argsChanged = false;
        if (method.IsGenericMethod)
        {
            var canonicalArguments = new ITypeSymbol[method.Arity];
            for (var i = 0; i < canonicalArguments.Length; i++)
            {
                if (CanonicalizeTypeArgument(method.TypeArguments[i], ref index, out var argChanged) is not { } arg)
                    return null;
                canonicalArguments[i] = arg;
                argsChanged |= argChanged;
            }
            arguments = [.. canonicalArguments];
        }
        if (!ownerChanged && !argsChanged) return method;
        var inOwner = !ownerChanged ? (method.IsGenericMethod ? method.ConstructedFrom : method)
            : canonicalOwner.GetMembers(method.Name).OfType<IMethodSymbol>().First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, method.OriginalDefinition));
        return method.IsGenericMethod ? inOwner.ConstructedFrom.Construct([.. arguments]) : inOwner;
    }

    /// <summary>
    /// Is this canonical method shared code that takes its generic dictionary as a hidden trailing argument (ADR 0026, step 4): a static
    /// method of a shared generic type, a generic method over reference-type arguments, or any shared method of a generic struct
    /// (since struct <c>this</c> has no method-table header)? Instance methods of shared classes find theirs through <c>this</c>.
    /// </summary>
    public bool NeedsInstantiatingArgument(IMethodSymbol canonical) =>
        HasMarkers && (canonical.IsStatic || canonical.IsGenericMethod || canonical.ContainingType?.TypeKind == TypeKind.Struct) && IsShared(canonical);

    /// <summary>The flattened type arguments of a method: its class's (outermost first), then its own. Marker N stands for argument N.</summary>
    public static List<ITypeSymbol> FlatArguments(IMethodSymbol method)
    {
        var arguments = method.ContainingType is { } owner ? FlatArguments(owner) : [];
        arguments.AddRange(method.TypeArguments);
        return arguments;
    }

    /// <summary>The exact method a canonical method (named in a shared body's terms) stands for in one instantiation.</summary>
    public IMethodSymbol Instantiate(IMethodSymbol canonical, List<ITypeSymbol> arguments)
    {
        var owner = (INamedTypeSymbol)Instantiate(canonical.ContainingType, arguments);
        var inOwner = SymbolEqualityComparer.Default.Equals(owner, canonical.ContainingType)
            ? (canonical.IsGenericMethod ? canonical.ConstructedFrom : canonical)
            : owner.GetMembers(canonical.Name).OfType<IMethodSymbol>().First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, canonical.OriginalDefinition));
        return canonical.IsGenericMethod ? inOwner.ConstructedFrom.Construct([.. canonical.TypeArguments.Select(a => Instantiate(a, arguments))]) : inOwner;
    }

    /// <summary>
    /// Why an instantiation is not shared code, for the report: the method's own kind, or which of the canonical form's limits its type
    /// arguments hit (null: it is a shared class).
    /// </summary>
    public string? NotSharedReason(IMethodSymbol method)
    {
        if (method.ContainingType is not { } owner) return "no class";
        if (owner.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return owner.TypeKind.ToString().ToLowerInvariant();
        if (method.IsStatic || method.IsGenericMethod)
        {
            if (TryCanonicalize(method) is { } canonical && IsShared(canonical)) return null;
            return CannotShareArgumentsReason(owner, method.TypeArguments);
        }
        if (IsSharedType(owner)) return null;
        return CannotShareArgumentsReason(owner, []);
    }

    private string CannotShareArgumentsReason(INamedTypeSymbol owner, System.Collections.Immutable.ImmutableArray<ITypeSymbol> methodArgs)
    {
        var leafCount = 0;
        var anyRef = false;
        string? Visit(ITypeSymbol argument)
        {
            if (argument is ITypeParameterSymbol) { leafCount++; return leafCount > MarkerCount ? "more than " + MarkerCount + " reference-type arguments" : null; }
            if (argument.IsReferenceType)
            {
                anyRef = true;
                if (!IsPlainReference(argument))
                    return argument is IArrayTypeSymbol ? "multi-dimensional array argument"
                        : IsWaitHandleBase(argument) ? "WaitHandle base argument"
                        : "delegate argument";
                leafCount++;
                return leafCount > MarkerCount ? "more than " + MarkerCount + " reference-type arguments" : null;
            }
            if (argument is INamedTypeSymbol named && named.TypeKind == TypeKind.Struct && HasGenericArguments(named))
            {
                if (!HasCanonicalizableStructFields(NormalizeTuple(named).OriginalDefinition, visiting: null))
                    return "struct with uncanonicalizable field";
                return VisitNamed(named);
            }
            if (MentionsReferenceArgument(argument))
                return argument.TypeKind == TypeKind.Enum ? "nested enum over a reference type" : "uncanonicalizable value type argument";
            return null;
        }
        string? VisitNamed(INamedTypeSymbol type)
        {
            var source = NormalizeTuple(type);
            if (source.ContainingType is { } containing && VisitNamed(containing) is { } r) return r;
            foreach (var arg in source.TypeArguments)
                if (Visit(arg) is { } ar) return ar;
            return null;
        }
        if (VisitNamed(owner) is { } ownerReason) return ownerReason;
        foreach (var arg in methodArgs)
            if (Visit(arg) is { } methodReason) return methodReason;
        return anyRef ? "not a shared type" : "value-type arguments only";
    }

    /// <summary>Is this class or struct (or a containing type) a generic instantiation whose canonical form is shared code?</summary>
    public bool IsSharedType(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct && Active && (type.IsGenericType || type.ContainingType is not null)
        && CanonicalizeArguments(type) is { } canonical && MentionsMarker(canonical);

    /// <summary>Is this method's canonical form shared code, i.e. does it stand for more than its own exact instantiation?</summary>
    public bool IsShared(IMethodSymbol canonical) =>
        HasMarkers && canonical.ContainingType is { } owner && (MentionsMarker(owner) || AnyArgument(canonical.TypeArguments, MentionsMarker));

    /// <summary>Does the type name a canonical marker (as itself, a type argument, a containing type's argument or an array element)?</summary>
    public bool MentionsMarker(ITypeSymbol type)
    {
        // (on the method-table paths of every compile with the flag on: no allocation)
        switch (type)
        {
            case INamedTypeSymbol rawNamed:
                if (IsMarker(rawNamed)) return true;
                var named = NormalizeTuple(rawNamed);
                foreach (var argument in named.TypeArguments)
                    if (MentionsMarker(argument)) return true;
                return named.ContainingType is { } outer && MentionsMarker(outer);
            case IArrayTypeSymbol array: return MentionsMarker(array.ElementType);
            case IPointerTypeSymbol pointer: return MentionsMarker(pointer.PointedAtType);
            case IFunctionPointerTypeSymbol fp:
                if (MentionsMarker(fp.Signature.ReturnType)) return true;
                foreach (var parameter in fp.Signature.Parameters)
                    if (MentionsMarker(parameter.Type)) return true;
                return false;
            default: return false;
        }
    }

    private readonly ConcurrentDictionary<IMethodSymbol, int> _slots = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The number of generic-dictionary slots the canonical body of this definition would need (ADR 0026, section 2): the distinct
    /// type-parameter-dependent types, methods and static fields its body names (for `new`, casts, `typeof`, boxing, arrays, statics,
    /// calls into other generic code). -1 when the body cannot be read (no IL, no source).
    /// </summary>
    public int DictionarySlots(IMethodSymbol method) => _slots.GetOrAdd(method.OriginalDefinition, CountSlots);

    private int CountSlots(IMethodSymbol definition) => SlotKeys(definition)?.Count ?? -1;

    /// <summary>An IL instruction of a definition's body with its operand resolved in the definition's generic context (null: no token).</summary>
    private readonly record struct IlStep(ILOpCode OpCode, ISymbol? Symbol);

    private sealed record IlCode(IlAssembly Owner, MethodBodyBlock Body, IlGenericContext Context, List<IlStep> Steps);

    // The analyses of one definition (ExactReason: calls, slots, unsupported needs, then the callees' own) read its body several times in a
    // row: the last few decoded bodies are kept, and nothing else, so the analysis decodes each body about once and holds no per-body data.
    private readonly (IMethodSymbol Definition, IlCode? Code)[] _recentIl = new (IMethodSymbol, IlCode?)[4];
    private int _recentIlNext;

    private IlCode? IlCodeOf(IMethodSymbol definition)
    {
        foreach (var (d, code) in _recentIl)
            if (d is not null && SymbolEqualityComparer.Default.Equals(d, definition)) return code;
        IlCode? result = null;
        if (il?.OwnerOf(definition) is { } owner && owner.Body(definition) is { } body)
        {
            // The body as lowering decodes it (IlMethodBody.For: once per definition), in the same generic context, so the tokens
            // resolved here are the ones lowering finds in the assembly's resolution cache, not a second set of symbols.
            var decoded = IlMethodBody.For(owner, definition, body);
            var context = decoded.Context;
            var steps = new List<IlStep>(decoded.Instructions.Length);
            foreach (var instruction in decoded.Instructions)
            {
                ISymbol? symbol = null;
                if (instruction.Token != 0 && instruction.OpCode is not ILOpCode.Ldstr)
                {
                    var handle = MetadataTokens.EntityHandle(instruction.Token);
                    try
                    {
                        symbol = handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                            ? owner.ResolveType(instruction.Token, context)
                            : owner.TryArrayAccessor(instruction.Token, context, out var mdArray, out _, out _)
                                ? mdArray
                                : owner.ResolveMember(instruction.Token, context);
                    }
                    catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
                }
                steps.Add(new IlStep(instruction.OpCode, symbol));
            }
            result = new IlCode(owner, body, context, steps);
        }
        _recentIl[_recentIlNext] = (definition, result);
        _recentIlNext = (_recentIlNext + 1) % _recentIl.Length;
        return result;
    }

    private readonly (IMethodSymbol Definition, IOperation[]? Operations)[] _recentSource = new (IMethodSymbol, IOperation[]?)[4];
    private int _recentSourceNext;

    /// <summary>
    /// The bound body of a source definition (the same few-entry reuse as <see cref="IlCodeOf"/>). An instance constructor also runs
    /// its class's instance field and property initializers, which are not part of its body's syntax: they are analysed with it.
    /// </summary>
    private IOperation[]? SourceOf(IMethodSymbol definition)
    {
        foreach (var (d, operations) in _recentSource)
            if (d is not null && SymbolEqualityComparer.Default.Equals(d, definition)) return operations;
        IOperation[]? result = null;
        if (definition.DeclaringSyntaxReferences.FirstOrDefault() is { } reference
            && compilation.GetSemanticModel(reference.SyntaxTree).GetOperation(reference.GetSyntax()) is { } body)
        {
            List<IOperation> operations = [body];
            if (definition.MethodKind == MethodKind.Constructor && !definition.IsStatic)
                foreach (var member in definition.ContainingType.GetMembers())
                {
                    if (member.IsStatic || member is not (IFieldSymbol or IPropertySymbol)) continue;
                    foreach (var declaration in member.DeclaringSyntaxReferences)
                    {
                        var syntax = declaration.GetSyntax();
                        var initializer = syntax switch
                        {
                            Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax v => (SyntaxNode?)v.Initializer,
                            Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax p => p.Initializer,
                            _ => null,
                        };
                        if (initializer is not null && compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(initializer) is { } init)
                            operations.Add(init);
                    }
                }
            result = [.. operations];
        }
        _recentSource[_recentSourceNext] = (definition, result);
        _recentSourceNext = (_recentSourceNext + 1) % _recentSource.Length;
        return result;
    }

    private bool HasReadableBody(IMethodSymbol definition) => IlCodeOf(definition) is not null || SourceOf(definition) is not null;

    /// <summary>The type-parameter-dependent symbols a definition's body names (null: body not readable).</summary>
    private HashSet<string>? SlotKeys(IMethodSymbol definition)
    {
        if (IlCodeOf(definition) is { } code) return IlSlotKeys(code);
        return SourceOf(definition) is { } operations ? SourceSlotKeys(operations) : null;
    }

    private static HashSet<string> IlSlotKeys(IlCode code)
    {
        var (owner, body, context, steps) = code;
        var needed = new HashSet<string>(StringComparer.Ordinal);
        // `catch (T)`: the handler's type test is against the exact exception type.
        foreach (var region in body.ExceptionRegions)
        {
            if (region.Kind != ExceptionRegionKind.Catch || region.CatchType.IsNil) continue;
            try
            {
                var catchType = owner.ResolveType(MetadataTokens.GetToken(region.CatchType), context);
                if (MentionsTypeParameter(catchType)) needed.Add("catch:" + catchType.ToDisplayString());
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { needed.Add("catch"); }
        }
        foreach (var (op, symbol) in steps)
            if (symbol is not null && Dependent(symbol, op)) needed.Add(op + ":" + symbol.ToDisplayString());
        return needed;
    }

    private HashSet<string> SourceSlotKeys(IOperation[] bodies)
    {
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in bodies.SelectMany(b => b.DescendantsAndSelf()))
        {
            // Lambdas, local functions (closures and expression trees built over the exact members) and dynamic operations
            // (bound per instantiation) keep a source method exact.
            if (op is IAnonymousFunctionOperation or ILocalFunctionOperation or IDelegateCreationOperation
                || op.Kind is OperationKind.DynamicInvocation or OperationKind.DynamicMemberReference or OperationKind.DynamicObjectCreation
                    or OperationKind.DynamicIndexerAccess)
            {
                needed.Add(op.Kind.ToString());
                continue;
            }
            ISymbol? symbol = op switch
            {
                ITypeOfOperation t => t.TypeOperand,
                IObjectCreationOperation c => c.Type,
                IArrayCreationOperation a => a.Type,
                IIsTypeOperation i => i.TypeOperand,
                IConversionOperation { Operand.Type: ITypeParameterSymbol } c => c.Type,
                IConversionOperation { Type: ITypeParameterSymbol } c => c.Type,
                IInvocationOperation inv => inv.TargetMethod,
                IFieldReferenceOperation { Field.IsStatic: true } f => f.Field,
                IDefaultValueOperation d => d.Type,
                // (an element of an array over T: a store or a writable reference checks the array's exact element type)
                IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol array } => array,
                ICatchClauseOperation c => c.ExceptionType,
                // (foreach over IEnumerable<T>: the shared body dispatches on IEnumerator<T>, an interface the dictionary supplies)
                IForEachLoopOperation loop when InterfaceEnumerableOf(loop) is { } enumerable => EnumeratorOf(enumerable).ReturnType,
                _ => null,
            };
            if (symbol is not null && Dependent(symbol, ILOpCode.Nop)) needed.Add(op.Kind + ":" + symbol.ToDisplayString());
        }
        return needed;
    }

    /// <summary>Does the symbol depend on a type parameter in a way only a dictionary can supply in shared code?</summary>
    private static bool Dependent(ISymbol symbol, ILOpCode opCode) => symbol switch
    {
        // In shared code every type parameter is a reference type: element loads, initobj, ldobj/stobj and sizeof of T (or of a generic
        // value type over it, whose canonical layout is the same) need no type handle, and boxing a reference type is the identity.
        // An element store does: a T[] can be a covariant array (a string[] behind an object[] when T is object), and stelem checks the
        // value against the array's exact element type, so does ldelema.
        ITypeSymbol type when opCode is ILOpCode.Ldelem or ILOpCode.Initobj or ILOpCode.Ldobj or ILOpCode.Stobj
            or ILOpCode.Cpobj or ILOpCode.Sizeof => false,
        ITypeSymbol type when opCode is ILOpCode.Box => MentionsTypeParameter(type) && type is not ITypeParameterSymbol && type.IsValueType,
        ITypeSymbol type => MentionsTypeParameter(type),
        // Array.Copy, CopyTo and SetValue check (or cast) each element against the arrays' exact element types.
        IMethodSymbol method when IsCheckedArrayCopy(method) => true,
        IMethodSymbol method => method.TypeArguments.Any(MentionsTypeParameter)
            // an instance method of a generic class is reached through `this`; a static one, a generic method, a generic struct/interface's method, or another type's needs the dictionary
            || (method.ContainingType is { } owner && MentionsTypeParameter(owner)
                && (method.IsStatic || method.IsGenericMethod || owner.TypeKind is TypeKind.Struct or TypeKind.Interface || opCode is ILOpCode.Newobj or ILOpCode.Ldftn)),
        IFieldSymbol field => field.IsStatic && MentionsTypeParameter(field.ContainingType),
        IEventSymbol ev => ev.IsStatic && MentionsTypeParameter(ev.ContainingType),
        _ => false,
    };

    private IMethodSymbol Redirected(IMethodSymbol method)
    {
        if (redirect is null) return method;
        try { return redirect(method) is { ContainingType: not null } mapped ? mapped : method; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return method; }
    }

    private IFieldSymbol Redirected(IFieldSymbol field)
    {
        if (redirectField is null) return field;
        try { return redirectField(field) is { ContainingType: not null } mapped ? mapped : field; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return field; }
    }

    private static bool IsCheckedArrayCopy(IMethodSymbol method) =>
        method is { Name: "Copy" or "ConstrainedCopy" or "CopyTo" or "SetValue", ContainingType.SpecialType: SpecialType.System_Array };

    private static bool MentionsTypeParameter(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        INamedTypeSymbol named => AnyArgument(named.TypeArguments, MentionsTypeParameter) || (named.ContainingType is { } outer && MentionsTypeParameter(outer)),
        IArrayTypeSymbol array => MentionsTypeParameter(array.ElementType),
        IPointerTypeSymbol pointer => MentionsTypeParameter(pointer.PointedAtType),
        IFunctionPointerTypeSymbol fp => MentionsTypeParameter(fp.Signature.ReturnType) || AnyArgument([.. fp.Signature.Parameters.Select(p => p.Type)], MentionsTypeParameter),
        _ => false,
    };

    // ======================================================================================
    // Step 3a: which instance methods of shared generic classes are compiled once, as their canonical form
    // ======================================================================================

    /// <summary>
    /// Definitions that stay exact whatever the arguments in step 3a: hot paths whose exact code is worth more than the copies (ADR 0026,
    /// section 7: the comparer family and the hash collections keep their per-instantiation devirtualization).
    /// </summary>
    private static readonly HashSet<string> s_exactDefinitions = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.EqualityComparer`1", "System.Collections.Generic.Comparer`1",
        "CsharpcCoreLib.EqualityComparerImpl`1", "CsharpcCoreLib.DefaultEqualityComparer`1", "CsharpcCoreLib.ComparerImpl`1", "CsharpcCoreLib.DefaultComparer`1",
    };

    private readonly ConcurrentDictionary<IMethodSymbol, SharingReason?> _exactReasons = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The canonical form this exact method is compiled as, or null when it is compiled exact (its own instantiation). Shared: a
    /// method of a generic class or a generic method whose canonical form is shared, whose definition needs nothing a dictionary would
    /// have to supply and whose calls into other generic code reach only methods that are shared too.
    /// </summary>
    private static bool IsCsharpcOwnAsyncAwait(IMethodSymbol method) =>
        method.OriginalDefinition is { ContainingType.Name: "AsyncBuilderCore", Name: "AwaitOnCompleted" or "AwaitUnsafeOnCompleted" } def
        && CoreLib.IsCoreLib(def)
        && method.TypeArguments is [_, var sm] && FunctionCodeGen.IsCsharpcOwn(sm);

    public IMethodSymbol? ShareAs(IMethodSymbol method)
    {
        if (!Active || method.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct } owner) return null;
        if (IsCsharpcOwnAsyncAwait(method)) return null;
        // Step 4: static, generic, and generic-struct methods pass their dictionary as a hidden trailing argument.
        if (TryCanonicalize(method) is not { } canonical || !IsShared(canonical)) return null;
        if (ExactReasonOf(method.OriginalDefinition) is not null || !SameSignature(canonical)) return null;
        if (HasCanonicalValueTypeArgument(canonical) && CanonicalInstantiationReasonOf(canonical) is not null) return null;
        return canonical;
    }

    /// <summary>
    /// Do the exact method and its canonical form pass and return the same LLVM types? Reference types and markers are pointers, and
    /// canonicalizable generic structs share identical LLVM layouts/ABI with their exact forms; nested enums and > MarkerCount structs stay exact.
    /// </summary>
    private bool SameSignature(IMethodSymbol canonical)
    {
        bool Same(ITypeSymbol t) =>
            !MentionsMarker(t)
            || t.IsReferenceType
            || (t is INamedTypeSymbol named && IsCanonicalizableStruct(named) && CanonicalizeArguments(named) is not null);
        if (!Same(canonical.ReturnType)) return false;
        foreach (var parameter in canonical.Parameters)
            if (!Same(parameter.Type)) return false;
        return true;
    }

    /// <summary>Why a definition's or canonical value-type instantiation's callers stay exact (null: they are shared). For the report (CSHARPC_GENERIC_REPORT).</summary>
    public string? ExactReason(IMethodSymbol method)
    {
        if (IsCsharpcOwnAsyncAwait(method)) return "csharpc corelib async state machine";
        if (ExactReasonOf(method.OriginalDefinition) is { } reason) return reason.ToString();
        if (!SymbolEqualityComparer.Default.Equals(method, method.OriginalDefinition)
            && TryCanonicalize(method) is { } canonical
            && HasCanonicalValueTypeArgument(canonical))
            return CanonicalInstantiationReasonOf(canonical)?.ToString();
        return null;
    }

    private readonly Dictionary<IMethodSymbol, SharingReason?> _canonicalReasons = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, int> _canonicalInProgress = new(SymbolEqualityComparer.Default);
    private int _canonicalLowestCycle = int.MaxValue;

    private readonly Dictionary<IMethodSymbol, int> _inProgress = new(SymbolEqualityComparer.Default);
    private int _lowestCycle = int.MaxValue;

    /// <summary>
    /// Calls form cycles (mutual recursion, an iterator's MoveNext and its finally blocks): a definition reached again while its own reason
    /// is being computed is taken as shared for now. A result that leaned on such an assumption about a caller further up is kept only once
    /// that caller has its answer: if the caller turns out exact, whatever assumed otherwise is computed again, and sees it. A whole cycle
    /// with no exact member is shared (the greatest consistent answer).
    /// </summary>
    private SharingReason? ExactReasonOf(IMethodSymbol definition)
    {
        definition = definition.OriginalDefinition;
        if (_exactReasons.TryGetValue(definition, out var known)) return known;
        if (_inProgress.TryGetValue(definition, out var depth))
        {
            _lowestCycle = Math.Min(_lowestCycle, depth);
            return null;
        }
        var myDepth = _inProgress.Count;
        _inProgress[definition] = myDepth;
        var outer = _lowestCycle;
        _lowestCycle = int.MaxValue;
        SharingReason? reason;
        try { reason = ComputeExactReason(definition); }
        finally { _inProgress.Remove(definition); }
        var leanedOn = _lowestCycle; // the shallowest caller still in progress that this answer assumed shared
        if (reason is not null || leanedOn >= myDepth) _exactReasons[definition] = reason;
        _lowestCycle = Math.Min(outer, leanedOn >= myDepth ? int.MaxValue : leanedOn);
        return reason;
    }

    /// <summary>
    /// CSHARPC_SHARED_GENERICS_EXCLUDE=&lt;a,b,...&gt;: definitions whose display name contains one of these substrings stay exact. A bisection
    /// tool for shared-code bugs (which definitions, when compiled exact again, make a program right); it changes nothing when unset.
    /// </summary>
    private static readonly string[] s_excluded = (Environment.GetEnvironmentVariable("CSHARPC_SHARED_GENERICS_EXCLUDE") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private SharingReason? ComputeExactReason(IMethodSymbol definition)
    {
        if (s_excluded.Length > 0 && s_excluded.Any(definition.ToDisplayString().Contains)) return "excluded (CSHARPC_SHARED_GENERICS_EXCLUDE)";
        // Static, generic, and generic-struct methods take their dictionary as a hidden argument (step 4); interface members stay exact.
        if (definition.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return "member of " + definition.ContainingType.TypeKind.ToString().ToLowerInvariant();
        if (definition.IsAbstract || definition.IsExtern) return "no body";
        if (definition.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.PropertyGet or MethodKind.PropertySet
                or MethodKind.ExplicitInterfaceImplementation or MethodKind.EventAdd or MethodKind.EventRemove))
            return "method kind " + definition.MethodKind;
        if (Coroutines.KindOf(definition) != CoroutineKind.None) return "coroutine";
        for (var t = definition.ContainingType; t is not null; t = t.ContainingType)
            if (s_exactDefinitions.Contains(MetadataNameOf(t.OriginalDefinition))) return "hot path " + MetadataNameOf(t.OriginalDefinition);
        // The signature must lower identically for every instantiation: T itself and reference types are pointers, and canonicalizable
        // generic structs share canonical LLVM struct types. By-ref parameters (ref/out/in) over T or canonicalizable structs lower to ptr.
        foreach (var type in definition.Parameters.Select(p => p.Type).Append(definition.ReturnType))
            if (MentionsTypeParameter(type) && type is not ITypeParameterSymbol && !type.IsReferenceType
                && !(type is INamedTypeSymbol named && IsCanonicalizableStruct(named) && HasCanonicalFormOverParameters(named)))
                return new SharingReason("signature ", type);
        if (Calls(definition, dependentOnly: false).FirstOrDefault(IsMethodObserver) is { } observer)
            return "observes its own method: " + observer.ContainingType.Name + "." + observer.Name;
        if (!HasReadableBody(definition)) return "body not readable";
        if (IlCodeOf(definition) is { Owner: var ilOwner } && FunctionCodeGen.IsRuntimeAsync(ilOwner, definition)) return "runtime async";
        if (UnsupportedNeed(definition) is { } unsupported) return new SharingReason("needs ", inner: unsupported);
        foreach (var (named, isVirtual, isDelegateRef) in CallSites(definition, dependentOnly: true))
        {
            // What lowering calls: a library member served by the corelib (List<T> from the framework's IL, a shadow) is that code.
            var callee = Redirected(named);
            if (IsShareableIntrinsic(callee))
            {
                if (!TryCountMethodLeaves(callee, out _)) return new SharingReason("calls ", callee);
                continue;
            }
            // Step 3b-2 / 4.4c: interface calls (including generic interface methods, via GenericVirtualDispatcher)
            // when the interface and any method type arguments canonicalize cleanly.
            if (callee.ContainingType.TypeKind == TypeKind.Interface)
            {
                if (callee.IsStatic) return new SharingReason("calls ", callee);
                if (!HasCanonicalFormOverParameters(callee.ContainingType)) return new SharingReason("interface over T with no canonical form: ", callee.ContainingType);
                if (callee.IsGenericMethod && (isDelegateRef || !TryCountMethodLeaves(callee, out _) || !UniformCallSignature(callee)))
                    return new SharingReason("calls ", callee);
                continue;
            }
            // Step 4.4c: dispatched generic virtual methods and ldvirtftn on non-sealed virtual class methods.
            var isDispatchedVirtual = isVirtual && (callee.IsVirtual || callee.IsAbstract || callee.IsOverride)
                && !callee.IsSealed && !callee.ContainingType.IsSealed;
            if (isDispatchedVirtual && !isDelegateRef && callee.IsGenericMethod && !callee.IsStatic)
            {
                if (callee.ContainingType.TypeKind != TypeKind.Class
                    || !HasCanonicalFormOverParameters(callee.ContainingType)
                    || !TryCountMethodLeaves(callee, out _)
                    || !UniformCallSignature(callee))
                    return new SharingReason("generic virtual call ", callee);
                continue;
            }
            if (isDispatchedVirtual && !isDelegateRef && !callee.IsGenericMethod && !callee.IsStatic
                && callee.ContainingType.TypeKind == TypeKind.Class
                && (isUserMethod is null || isUserMethod(callee))
                && HasCanonicalFormOverParameters(callee.ContainingType)
                && callee.RefKind == RefKind.None
                && UniformCallSignature(callee))
                continue;
            if (isDispatchedVirtual && isDelegateRef && !callee.IsGenericMethod && !callee.IsStatic
                && callee.ContainingType.TypeKind == TypeKind.Class && HasCanonicalFormOverParameters(callee.ContainingType))
                continue;
            // Step 4: a static, generic, or generic-struct method whose exact instantiations are all one canonical form is called with the
            // dictionary of the instantiation this body runs for (a slot of its own dictionary).
            if (callee.IsGenericMethod || callee.IsStatic || callee.ContainingType.TypeKind == TypeKind.Struct)
            {
                if (callee.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct)
                    || !TryCountMethodLeaves(callee, out _))
                    return new SharingReason("calls ", callee);
            }
            // The callee's own type must have a canonical form whatever T is: List<KeyValuePair<Action, T>> or Outer<T>.MyEnum would be
            // compiled over the markers themselves, with no dictionary behind them.
            if (callee.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct && !HasCanonicalFormOverParameters(callee.ContainingType))
                return new SharingReason("calls into ", callee.ContainingType, " (no canonical form)");
            if (callee.ContainingType.TypeKind == TypeKind.Delegate)
            {
                // Step 4: invoking a delegate over T loads its target and function and calls them; nothing depends on the exact T
                // when every parameter and the result lower identically for every instantiation sharing this canonical form.
                if (callee.MethodKind == MethodKind.DelegateInvoke && UniformSignature(callee)) continue;
                if (callee.MethodKind == MethodKind.Constructor && CanShareDelegateCreation(callee.ContainingType)) continue;
                return new SharingReason("delegate over T: ", callee.ContainingType);
            }
            // (the callee's own reason is on its own line of the report: nesting it here would grow with the call chain)
            if (ExactReasonOf(callee.OriginalDefinition) is not null) return new SharingReason("calls exact ", callee.OriginalDefinition);
            if (HasValueTypeOverParameterArgument(callee)
                && (ProbeCanonical(callee) is not { } probed
                    || (HasCanonicalValueTypeArgument(probed) && CanonicalInstantiationReasonOf(probed) is not null)))
                return new SharingReason("calls exact ", callee.OriginalDefinition);
        }
        return null;
    }

    private bool CanShareValueTypeBox(ITypeSymbol type)
    {
        if (TypeMapper.IsNullable(type))
        {
            var underlying = TypeMapper.NullableUnderlying(type);
            if (underlying is ITypeParameterSymbol) return true;
            type = underlying;
        }
        return type is INamedTypeSymbol named && !named.IsRefLikeType && !TypeMapper.IsSpan(named) && !TypeMapper.IsSpanEnumerator(named)
            && IsCanonicalizableStruct(named) && HasCanonicalFormOverParameters(named);
    }

    private bool IsShareableIntrinsic(IMethodSymbol callee)
    {
        if (callee.ContainingType is not { } owner) return false;
        if (FunctionCodeGen.IsDefaultComparerGetter(callee))
            return owner.TypeArguments is [var cmpArg]
                && (cmpArg is ITypeParameterSymbol || IsPlainReference(cmpArg) || CanShareValueTypeBox(cmpArg));
        if (TypeMapper.IsSpan(owner))
        {
            if (callee.MethodKind == MethodKind.Constructor) return true;
            return callee.Name switch
            {
                "get_Length" or "get_IsEmpty" or "get_Empty" or "get_Span" or "get_Item"
                    or "Slice" or "GetPinnableReference" or "GetEnumerator" or "CopyTo" or "TryCopyTo"
                    or "Clear" or "Fill" or "ToArray" or "op_Implicit" or "op_Equality" or "op_Inequality" => true,
                "Pin" or "GetHashCode" => TypeMapper.IsMemory(owner),
                "Equals" => TypeMapper.IsMemory(owner) && callee.Parameters.Length == 1
                    && SymbolEqualityComparer.Default.Equals(callee.Parameters[0].Type, owner),
                _ => false,
            };
        }
        if (TypeMapper.IsSpanEnumerator(owner))
            return callee.Name is "MoveNext" or "get_Current";
        if (TypeMapper.IsNullable(owner))
            return callee.MethodKind == MethodKind.Constructor
                || callee.Name is "get_HasValue" or "get_Value" or "GetValueOrDefault" or "op_Implicit" or "op_Explicit";
        var ns = owner.ContainingNamespace is { IsGlobalNamespace: false } n
            ? Frontend.UpstreamSlice.RealNamespace(n.ToDisplayString())
            : "";
        if (ns == "System" && owner.Name == "ValueTuple")
            return callee.MethodKind == MethodKind.Constructor;
        if (ns == "System.Runtime.CompilerServices" && owner.Name == "ConfiguredTaskAwaiter"
            && owner.ContainingType is { Name: "ConfiguredTaskAwaitable", Arity: 1 })
            return callee.Name is "GetResult" or "get_IsCompleted" or "OnCompleted" or "UnsafeOnCompleted";
        var fullName = owner.ContainingType is null ? (ns.Length > 0 ? ns + "." : "") + owner.Name : "";
        return fullName switch
        {
            "System.Runtime.CompilerServices.RuntimeHelpers" => callee.Name == "IsReferenceOrContainsReferences",
            "System.Runtime.InteropServices.MemoryMarshal" => callee.Name is "GetReference" or "GetArrayDataReference" or "CreateSpan" or "CreateReadOnlySpan",
            "System.Runtime.CompilerServices.Unsafe" => callee.Name is "Add" or "AddByteOffset" or "Subtract" or "SubtractByteOffset"
                or "IsNullRef" or "NullRef" or "AreSame" or "AsRef" or "As" or "SizeOf" or "SkipInit"
                or "ReadUnaligned" or "WriteUnaligned" or "CopyBlock" or "CopyBlockUnaligned"
                or "InitBlock" or "InitBlockUnaligned" or "ByteOffset" or "AsPointer",
            "CsharpcCoreLib.CoreIntrinsics" => callee.Name switch
            {
                "IsValueType" or "IsBitwiseEquatable" or "ReinterpretAs" or "SizeOf"
                    or "SpanOf" or "ReadOnlySpanOf" or "MemoryOf" or "SpanAddress" or "RefAddress"
                    or "EventSourcesOnFor" => true,
                "AreEqual" => callee.TypeArguments is [var eqT] && (eqT is ITypeParameterSymbol || eqT.IsReferenceType || CanShareValueTypeBox(eqT)),
                "Box" or "Unbox" => callee.TypeArguments is [var bt] && (!bt.IsValueType || CanShareValueTypeBox(bt)),
                "CastOrThrow" or "IsExactClass" or "ArrayAcceptsValueType" => callee.TypeArguments is [var ct]
                    && (!ct.IsValueType ? (ct is ITypeParameterSymbol || IsPlainReference(ct)) : CanShareValueTypeBox(ct)),
                "NewPrimitiveArrayNoClear" => callee.TypeArguments is [var nt] && CanCanonicalizeArrayElement(nt),
                "NewTypedTask" => callee.TypeArguments is [var tt] && (tt is ITypeParameterSymbol || IsPlainReference(tt) || CanShareValueTypeBox(tt)),
                "EmptyArray" => callee.TypeArguments is [var et] && CanCanonicalizeArrayElement(et),
                _ => false,
            },
            "System.Threading.Tasks.Task" => owner.Arity switch
            {
                0 => callee.Name is "FromResult" or "FromException" && callee.TypeArguments.Length == 1,
                1 => callee.Name is "GetAwaiter" or "ConfigureAwait" or "get_Result"
                    || (callee.Name == "Wait" && callee.Parameters.IsEmpty),
                _ => false,
            },
            "System.Threading.Tasks.TaskCompletionSource" when owner.Arity == 1 =>
                callee.MethodKind == MethodKind.Constructor
                || callee.Name is "get_Task" or "SetResult" or "TrySetResult"
                    or "SetException" or "TrySetException" or "SetCanceled" or "TrySetCanceled",
            "System.Runtime.CompilerServices.TaskAwaiter" when owner.Arity == 1 =>
                callee.Name is "GetResult" or "get_IsCompleted" or "OnCompleted" or "UnsafeOnCompleted",
            "System.Runtime.CompilerServices.ConfiguredTaskAwaitable" when owner.Arity == 1 =>
                callee.Name == "GetAwaiter",
            "System.Threading.Interlocked" => callee.Name is "Exchange" or "CompareExchange"
                && callee.TypeArguments is [var it] && (it is ITypeParameterSymbol || it.IsReferenceType),
            "System.Threading.Volatile" => callee.Name is "Read" or "Write"
                && callee.TypeArguments is [var vt] && (vt is ITypeParameterSymbol || vt.IsReferenceType),
            _ => false,
        };
    }

    private bool HasCanonicalValueTypeArgument(IMethodSymbol canonical) =>
        (canonical.ContainingType is { } owner && AnyCanonicalValueTypeArg(owner))
        || AnyArgument(canonical.TypeArguments, a => a.IsValueType && MentionsMarker(a));

    private bool AnyCanonicalValueTypeArg(INamedTypeSymbol type)
    {
        var source = NormalizeTuple(type);
        if (source.ContainingType is { } outer && AnyCanonicalValueTypeArg(outer)) return true;
        return AnyArgument(source.TypeArguments, a => a.IsValueType && MentionsMarker(a));
    }

    private static bool HasValueTypeOverParameterArgument(IMethodSymbol callee) =>
        (callee.ContainingType is { } owner && AnyValueTypeOverParameterArg(owner))
        || AnyArgument(callee.TypeArguments, static a => a.IsValueType && (MentionsTypeParameter(a) || MentionsReferenceArgument(a)));

    private static bool AnyValueTypeOverParameterArg(INamedTypeSymbol type)
    {
        var source = NormalizeTuple(type);
        if (source.ContainingType is { } outer && AnyValueTypeOverParameterArg(outer)) return true;
        return AnyArgument(source.TypeArguments, static a => a.IsValueType && (MentionsTypeParameter(a) || MentionsReferenceArgument(a)));
    }

    private IMethodSymbol? ProbeCanonical(IMethodSymbol callee)
    {
        var map = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
        ITypeSymbol? Replace(ITypeSymbol t) => t switch
        {
            ITypeParameterSymbol tp => map.TryGetValue(tp, out var existing) ? existing
                : map.Count < MarkerCount && _markers[map.Count] is { } m ? (map[tp] = m) : null,
            IArrayTypeSymbol array => Replace(array.ElementType) is { } el ? compilation.CreateArrayTypeSymbol(el, array.Rank) : null,
            IPointerTypeSymbol pointer => Replace(pointer.PointedAtType) is { } pt ? compilation.CreatePointerTypeSymbol(pt) : null,
            IFunctionPointerTypeSymbol fp => ReplaceFunctionPointer(fp),
            INamedTypeSymbol rawNamed => ReplaceNamed(rawNamed),
            _ => t,
        };
        IFunctionPointerTypeSymbol? ReplaceFunctionPointer(IFunctionPointerTypeSymbol fp)
        {
            var sig = fp.Signature;
            if (Replace(sig.ReturnType) is not { } ret) return null;
            var ps = sig.Parameters;
            var paramTypes = new ITypeSymbol[ps.Length];
            var changed = !SymbolEqualityComparer.Default.Equals(ret, sig.ReturnType);
            for (var i = 0; i < ps.Length; i++)
            {
                if (Replace(ps[i].Type) is not { } pt) return null;
                paramTypes[i] = pt;
                changed |= !SymbolEqualityComparer.Default.Equals(pt, ps[i].Type);
            }
            return !changed ? fp : compilation.CreateFunctionPointerTypeSymbol(
                ret, sig.RefKind, [.. paramTypes], [.. ps.Select(p => p.RefKind)],
                sig.CallingConvention, sig.UnmanagedCallingConventionTypes);
        }
        INamedTypeSymbol? ReplaceNamed(INamedTypeSymbol rawNamed)
        {
            var source = NormalizeTuple(rawNamed);
            INamedTypeSymbol? outer = null;
            var outerChanged = false;
            if (source.ContainingType is { } c)
            {
                outer = ReplaceNamed(c);
                if (outer is null) return null;
                outerChanged = !SymbolEqualityComparer.Default.Equals(outer, c);
            }
            if (source.Arity == 0)
                return !outerChanged ? rawNamed : outer!.GetTypeMembers(source.Name, 0)
                    .First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, source.OriginalDefinition));
            var args = new ITypeSymbol[source.Arity];
            var argsChanged = false;
            for (var i = 0; i < args.Length; i++)
            {
                if (Replace(source.TypeArguments[i]) is not { } r) return null;
                args[i] = r;
                argsChanged |= !SymbolEqualityComparer.Default.Equals(r, source.TypeArguments[i]);
            }
            if (!outerChanged && !argsChanged) return rawNamed;
            var def = !outerChanged ? source.ConstructedFrom
                : outer!.GetTypeMembers(source.Name, source.Arity)
                    .First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, source.OriginalDefinition));
            return def.Construct(args);
        }
        if (callee.ContainingType is null || ReplaceNamed(callee.ContainingType) is not { } owner) return null;
        var inOwner = SymbolEqualityComparer.Default.Equals(owner, callee.ContainingType)
            ? (callee.IsGenericMethod ? callee.ConstructedFrom : callee)
            : owner.GetMembers(callee.Name).OfType<IMethodSymbol>().First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, callee.OriginalDefinition));
        IMethodSymbol replaced = inOwner;
        if (callee.IsGenericMethod)
        {
            var margs = new ITypeSymbol[callee.Arity];
            for (var i = 0; i < margs.Length; i++)
                if (Replace(callee.TypeArguments[i]) is not { } r) return null;
                else margs[i] = r;
            replaced = inOwner.ConstructedFrom.Construct(margs);
        }
        return TryCanonicalize(replaced);
    }

    private SharingReason? CanonicalInstantiationReasonOf(IMethodSymbol canonical)
    {
        if (_canonicalReasons.TryGetValue(canonical, out var known)) return known;
        if (_canonicalInProgress.TryGetValue(canonical, out var depth))
        {
            _canonicalLowestCycle = Math.Min(_canonicalLowestCycle, depth);
            return null;
        }
        if (_canonicalInProgress.Count > 32) return "generic recursion depth";
        var myDepth = _canonicalInProgress.Count;
        _canonicalInProgress[canonical] = myDepth;
        var outer = _canonicalLowestCycle;
        _canonicalLowestCycle = int.MaxValue;
        SharingReason? reason;
        try { reason = ComputeCanonicalInstantiationReason(canonical); }
        finally { _canonicalInProgress.Remove(canonical); }
        var leanedOn = _canonicalLowestCycle;
        if (reason is not null || leanedOn >= myDepth) _canonicalReasons[canonical] = reason;
        _canonicalLowestCycle = Math.Min(outer, leanedOn >= myDepth ? int.MaxValue : leanedOn);
        return reason;
    }

    private SharingReason? ComputeCanonicalInstantiationReason(IMethodSymbol canonical)
    {
        var definition = canonical.OriginalDefinition;
        var subst = TypeSubstitution.For(canonical, compilation);
        ITypeSymbol? WithoutCanonicalSubst(ISymbol symbol)
        {
            ITypeSymbol? Check(ITypeSymbol? t) => t switch
            {
                IArrayTypeSymbol { Rank: > 1 } md when MentionsMarker(md) => md,
                IArrayTypeSymbol array => Check(array.ElementType),
                INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Struct or TypeKind.Enum } named
                    when MentionsMarker(named) && !HasCanonicalFormOverParameters(named) => named,
                _ => null,
            };
            return symbol switch
            {
                ITypeSymbol t => Check(subst.Apply(t)),
                IFieldSymbol f => Check(subst.Apply(f.Type)) ?? Check(subst.Apply(f.ContainingType)),
                IMethodSymbol m => Check(subst.Apply(m.ContainingType)) ?? Check(subst.Apply(m.ReturnType))
                    ?? m.Parameters.Select(p => Check(subst.Apply(p.Type))).FirstOrDefault(x => x is not null),
                _ => null,
            };
        }

        if (IlCodeOf(definition) is { } code)
        {
            var hasCheckedArrayCopy = false;
            var hasSystemArray = false;
            var arrayElements = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            ITypeSymbol? canonicalValueElement = null;
            void RecordArrayOperandType(ITypeSymbol? t)
            {
                if (t is null) return;
                if (t.SpecialType == SpecialType.System_Array) hasSystemArray = true;
                else if (t is IArrayTypeSymbol a)
                {
                    arrayElements.Add(a.ElementType);
                    if (a.ElementType.IsValueType && MentionsMarker(a.ElementType)) canonicalValueElement ??= a.ElementType;
                    RecordArrayOperandType(a.ElementType);
                }
            }
            foreach (var region in code.Body.ExceptionRegions)
            {
                if (region.Kind != ExceptionRegionKind.Catch || region.CatchType.IsNil) continue;
                try
                {
                    var ct = code.Owner.ResolveType(MetadataTokens.GetToken(region.CatchType), code.Context);
                    if (WithoutCanonicalSubst(ct) is { } unCatch) return new SharingReason("uses ", unCatch, " (no canonical form)");
                    var sct = subst.Apply(ct);
                    if (sct.IsValueType && MentionsMarker(sct)) return new SharingReason("catch of ", sct);
                }
                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return "catch type not readable"; }
            }
            foreach (var parameter in definition.Parameters) RecordArrayOperandType(subst.Apply(parameter.Type));
            foreach (var local in IlMethodBody.For(code.Owner, definition, code.Body).Locals) RecordArrayOperandType(subst.Apply(local.Type));
            foreach (var (op, symbol) in code.Steps)
            {
                if (symbol is null) continue;
                var dynamicOwner = symbol as ITypeSymbol ?? symbol.ContainingType;
                if (dynamicOwner is INamedTypeSymbol { Name: "Binder", ContainingNamespace: { Name: "RuntimeBinder", ContainingNamespace: { Name: "CSharp", ContainingNamespace.Name: "Microsoft" } } }
                    or INamedTypeSymbol { Name: "CallSite", ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace.Name: "System" } } })
                    return "dynamic operation";
                if (op == ILOpCode.Newarr && symbol is ITypeSymbol newarrElement)
                {
                    var el = subst.Apply(newarrElement);
                    arrayElements.Add(el);
                    if (el.IsValueType && MentionsMarker(el)) canonicalValueElement ??= el;
                }
                if (symbol is ITypeSymbol ts) RecordArrayOperandType(subst.Apply(ts));
                else if (symbol is IFieldSymbol fs) RecordArrayOperandType(subst.Apply(fs.Type));
                else if (symbol is IMethodSymbol ms)
                {
                    if (op is ILOpCode.Call or ILOpCode.Callvirt && IsCheckedArrayCopy(ms) && ms.Name != "SetValue")
                        hasCheckedArrayCopy = true;
                    else
                    {
                        RecordArrayOperandType(subst.Apply(ms.ReturnType));
                        foreach (var mp in ms.Parameters) RecordArrayOperandType(subst.Apply(mp.Type));
                    }
                }
                if (op is ILOpCode.Constrained && symbol is ITypeSymbol ct)
                {
                    var sct = subst.Apply(ct);
                    if (sct.IsValueType && MentionsMarker(sct)) return new SharingReason("constrained call on ", sct);
                }
                if (WithoutCanonicalSubst(symbol) is { } un) return new SharingReason("uses ", un, " (no canonical form)");
                if (op is ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any or ILOpCode.Castclass or ILOpCode.Isinst && symbol is ITypeSymbol bt)
                {
                    var sbt = subst.Apply(bt);
                    if (sbt.IsValueType && MentionsMarker(sbt) && !CanShareValueTypeBox(sbt)) return new SharingReason("boxing of ", sbt);
                    if (op is ILOpCode.Castclass or ILOpCode.Isinst && sbt.IsReferenceType && MentionsMarker(sbt) && !IsPlainReference(sbt))
                        return new SharingReason("type test against ", sbt);
                }
            }
            if (hasCheckedArrayCopy && canonicalValueElement is not null && (hasSystemArray || arrayElements.Count > 1)
                && HasUnsafeCanonicalValueTypeArrayCopy(definition, code, subst))
                return new SharingReason("array copy of ", canonicalValueElement);
        }
        else if (SourceOf(definition) is { } operations)
        {
            foreach (var op in operations.SelectMany(o => o.DescendantsAndSelf()))
            {
                if (op.Type is { } ot && WithoutCanonicalSubst(ot) is { } un) return new SharingReason("uses ", un, " (no canonical form)");
                switch (op)
                {
                    case IInvocationOperation copy when IsCheckedArrayCopy(copy.TargetMethod) && copy.TargetMethod.Name != "SetValue":
                    {
                        var (srcOp, dstOp) = ArrayCopyOperands(copy);
                        var srcType = srcOp?.Type is { } st ? subst.Apply(st) : null;
                        var dstType = dstOp?.Type is { } dt ? subst.Apply(dt) : null;
                        ITypeSymbol? cv = srcType is IArrayTypeSymbol { Rank: 1 } sa && sa.ElementType.IsValueType && MentionsMarker(sa.ElementType) ? sa.ElementType
                            : dstType is IArrayTypeSymbol { Rank: 1 } da && da.ElementType.IsValueType && MentionsMarker(da.ElementType) ? da.ElementType
                            : null;
                        if (cv is not null && (srcType is not IArrayTypeSymbol { Rank: 1 } sArr || dstType is not IArrayTypeSymbol { Rank: 1 } dArr
                            || !SymbolEqualityComparer.Default.Equals(sArr.ElementType, dArr.ElementType)))
                            return new SharingReason("array copy of ", cv);
                        goto default;
                    }
                    case IForEachLoopOperation loop when IsNonGenericInterfaceLoop(loop):
                    {
                        if (subst.Apply(Receiver(loop.Collection).Type!) is IArrayTypeSymbol arr
                            && arr.ElementType.IsValueType && MentionsMarker(arr.ElementType) && !CanShareValueTypeBox(arr.ElementType))
                            return new SharingReason("boxing of ", arr.ElementType);
                        break;
                    }
                    default:
                        if (op is IInvocationOperation inv && inv.Instance is { } inst && Receiver(inst).Type is { } rt)
                        {
                            var srt = subst.Apply(rt);
                            if (srt.IsValueType && MentionsMarker(srt)
                                && (inv.TargetMethod.ContainingType.TypeKind == TypeKind.Interface
                                    || inv.TargetMethod.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType))
                                return new SharingReason("constrained call on ", srt);
                        }
                        break;
                    case IPropertyReferenceOperation prop when prop.Instance is { } pinst && Receiver(pinst).Type is { } prt:
                    {
                        var sprt = subst.Apply(prt);
                        if (sprt.IsValueType && MentionsMarker(sprt) && prop.Property.ContainingType.TypeKind == TypeKind.Interface)
                            return new SharingReason("constrained call on ", sprt);
                        break;
                    }
                    case IConversionOperation c when c.Type is { } to && c.Operand.Type is { } from:
                    {
                        var sto = subst.Apply(to);
                        var sfrom = subst.Apply(from);
                        if (sto.IsValueType != sfrom.IsValueType
                            && ((sto.IsValueType && MentionsMarker(sto) && !CanShareValueTypeBox(sto))
                                || (sfrom.IsValueType && MentionsMarker(sfrom) && !CanShareValueTypeBox(sfrom))))
                            return "boxing of a value type over T";
                        break;
                    }
                    case IIsTypeOperation i:
                    {
                        var si = subst.Apply(i.TypeOperand);
                        if (si.IsValueType && MentionsMarker(si) && !CanShareValueTypeBox(si)) return new SharingReason("type test against ", si);
                        if (i.ValueOperand.Type is { } ivt && subst.Apply(ivt) is { IsValueType: true } svt && MentionsMarker(svt)
                            && !SymbolEqualityComparer.Default.Equals(svt, si) && !CanShareValueTypeBox(svt))
                            return new SharingReason("boxing of ", svt);
                        break;
                    }
                    case IPatternOperation p:
                    {
                        var sin = p.InputType is { } pit ? subst.Apply(pit) : null;
                        var spn = p.NarrowedType is { } pn ? subst.Apply(pn) : null;
                        if (spn is { IsValueType: true } && MentionsMarker(spn) && !SymbolEqualityComparer.Default.Equals(spn, sin) && !CanShareValueTypeBox(spn))
                            return new SharingReason("pattern over ", spn);
                        if (sin is { IsValueType: true } && MentionsMarker(sin) && spn is not null && !SymbolEqualityComparer.Default.Equals(sin, spn) && !CanShareValueTypeBox(sin))
                            return new SharingReason("boxing of ", sin);
                        break;
                    }
                    case IFieldReferenceOperation { Field.IsStatic: true } f when WithoutCanonicalSubst(f.Field) is { } sfUn:
                        return new SharingReason("uses ", sfUn, " (no canonical form)");
                    case ICatchClauseOperation catchOp when catchOp.ExceptionType is { } cet:
                    {
                        if (WithoutCanonicalSubst(cet) is { } unCatch) return new SharingReason("uses ", unCatch, " (no canonical form)");
                        var scet = subst.Apply(cet);
                        if (scet.IsValueType && MentionsMarker(scet)) return new SharingReason("catch of ", scet);
                        break;
                    }
                }
            }
        }

        foreach (var (named, isVirtual, isDelegateRef) in CallSites(definition, dependentOnly: true))
        {
            var substituted = subst.Apply(named);
            var callee = Redirected(substituted);
            if (!MentionsMarker(callee.ContainingType) && !AnyArgument(callee.TypeArguments, MentionsMarker)) continue;
            if (IsShareableIntrinsic(callee))
            {
                if (!TryCountMethodLeaves(callee, out _)) return new SharingReason("calls ", callee);
                continue;
            }
            if (callee.ContainingType.TypeKind == TypeKind.Interface)
            {
                if (callee.IsStatic) return new SharingReason("calls ", callee);
                if (!HasCanonicalFormOverParameters(callee.ContainingType)) return new SharingReason("interface with no canonical form: ", callee.ContainingType);
                if (callee.IsGenericMethod && (isDelegateRef || !TryCountMethodLeaves(callee, out _) || !SameCallSignature(callee)))
                    return new SharingReason("calls ", callee);
                continue;
            }
            var isDispatchedVirtual = isVirtual && (callee.IsVirtual || callee.IsAbstract || callee.IsOverride)
                && !callee.IsSealed && !callee.ContainingType.IsSealed;
            if (isDispatchedVirtual && !isDelegateRef && callee.IsGenericMethod && !callee.IsStatic)
            {
                if (callee.ContainingType.TypeKind != TypeKind.Class || !HasCanonicalFormOverParameters(callee.ContainingType)
                    || !TryCountMethodLeaves(callee, out _) || !SameCallSignature(callee))
                    return new SharingReason("generic virtual call ", callee);
                continue;
            }
            if (isDispatchedVirtual && !isDelegateRef && !callee.IsGenericMethod && !callee.IsStatic
                && callee.ContainingType.TypeKind == TypeKind.Class
                && (isUserMethod is null || isUserMethod(callee))
                && HasCanonicalFormOverParameters(callee.ContainingType)
                && callee.RefKind == RefKind.None
                && SameCallSignature(callee))
                continue;
            if (isDispatchedVirtual && isDelegateRef && !callee.IsGenericMethod && !callee.IsStatic
                && callee.ContainingType.TypeKind == TypeKind.Class && HasCanonicalFormOverParameters(callee.ContainingType))
                continue;
            if (callee.ContainingType.TypeKind == TypeKind.Delegate)
            {
                if (callee.MethodKind == MethodKind.DelegateInvoke && callee.RefKind == RefKind.None && SameSignature(callee)) continue;
                if (callee.MethodKind == MethodKind.Constructor && callee.ContainingType.ContainingType is null
                    && HasCanonicalFormOverParameters(callee.ContainingType)
                    && callee.ContainingType.DelegateInvokeMethod is { } di && di.RefKind == RefKind.None && SameSignature(di)) continue;
                return new SharingReason("delegate: ", callee.ContainingType);
            }
            if (TryCanonicalize(callee) is not { } canonicalCallee) return new SharingReason("calls ", callee);
            if (!SameSignature(canonicalCallee)) return new SharingReason("signature ", canonicalCallee);
            if (ExactReasonOf(callee.OriginalDefinition) is not null) return new SharingReason("calls exact ", callee.OriginalDefinition);
            if (HasCanonicalValueTypeArgument(canonicalCallee) && CanonicalInstantiationReasonOf(canonicalCallee) is { } inner) return inner;
        }
        return null;
    }

    /// <summary>Does every parameter and the result of the delegate's Invoke lower to the same LLVM type for every instantiation sharing this canonical form?</summary>
    private bool UniformSignature(IMethodSymbol method)
    {
        if (method.RefKind != RefKind.None) return false;
        return UniformCallSignature(method);
    }

    private bool UniformCallSignature(IMethodSymbol method)
    {
        bool Uniform(ITypeSymbol t) => !MentionsTypeParameter(t) || t is ITypeParameterSymbol || t.IsReferenceType
            || (t is INamedTypeSymbol named && IsCanonicalizableStruct(named) && HasCanonicalFormOverParameters(named));
        if (method.RefKind == RefKind.None && !Uniform(method.ReturnType)) return false;
        foreach (var parameter in method.Parameters)
            if (parameter.RefKind == RefKind.None && !Uniform(parameter.Type)) return false;
        return true;
    }

    private bool SameCallSignature(IMethodSymbol canonical)
    {
        bool Same(ITypeSymbol t) =>
            !MentionsMarker(t)
            || t.IsReferenceType
            || (t is INamedTypeSymbol named && IsCanonicalizableStruct(named) && CanonicalizeArguments(named) is not null);
        if (canonical.RefKind == RefKind.None && !Same(canonical.ReturnType)) return false;
        foreach (var parameter in canonical.Parameters)
            if (parameter.RefKind == RefKind.None && !Same(parameter.Type)) return false;
        return true;
    }

    private readonly ConcurrentDictionary<IMethodSymbol, HashSet<ITypeSymbol>> _named = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The types a canonical method's body names, in canonical terms: the operands of its instructions, the types of the members, locals
    /// and parameters it uses, and what those are made of (element types, type arguments). A canonical body may ask its dictionary only for
    /// the handle of one of these: what the eligibility analysis read and what lowering asks for come from the same body.
    /// </summary>
    public HashSet<ITypeSymbol> NamedTypes(IMethodSymbol canonicalMethod) => _named.GetOrAdd(canonicalMethod, method =>
    {
        var named = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var substitution = TypeSubstitution.For(method, compilation);
        void Add(ITypeSymbol? type)
        {
            if (type is null || !named.Add(type)) return;
            switch (type)
            {
                case IArrayTypeSymbol array: Add(array.ElementType); break;
                case IPointerTypeSymbol pointer: Add(pointer.PointedAtType); break;
                case INamedTypeSymbol n:
                    foreach (var argument in n.TypeArguments) Add(argument);
                    Add(n.ContainingType);
                    break;
            }
        }
        void AddSymbol(ISymbol? symbol)
        {
            switch (symbol)
            {
                case ITypeSymbol type: Add(substitution.Apply(type)); break;
                case IFieldSymbol field: AddSymbol(field.Type); AddSymbol(field.ContainingType); break;
                case IPropertySymbol property: AddSymbol(property.Type); AddSymbol(property.ContainingType); break;
                case ILocalSymbol local: AddSymbol(local.Type); break;
                case IParameterSymbol parameter: AddSymbol(parameter.Type); break;
                case IMethodSymbol m:
                    AddSymbol(m.ContainingType);
                    AddSymbol(m.ReturnType);
                    foreach (var parameter in m.Parameters) AddSymbol(parameter.Type);
                    foreach (var argument in m.TypeArguments) AddSymbol(argument);
                    break;
            }
        }
        var definition = method.OriginalDefinition;
        AddSymbol(definition);
        for (var t = definition.ContainingType; t is not null; t = t.BaseType)
            foreach (var field in t.GetMembers().OfType<IFieldSymbol>()) AddSymbol(field.Type);
        if (IlCodeOf(definition) is { } code)
        {
            foreach (var region in code.Body.ExceptionRegions)
            {
                if (region.Kind != ExceptionRegionKind.Catch || region.CatchType.IsNil) continue;
                try { AddSymbol(code.Owner.ResolveType(MetadataTokens.GetToken(region.CatchType), code.Context)); }
                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
            }
            foreach (var step in code.Steps) AddSymbol(step.Symbol);
        }
        else if (SourceOf(definition) is { } operations)
            foreach (var op in operations.SelectMany(o => o.DescendantsAndSelf()))
            {
                AddSymbol(op.Type);
                AddSymbol(op switch
                {
                    IInvocationOperation invocation => invocation.TargetMethod,
                    IObjectCreationOperation { Constructor: { } constructor } => constructor,
                    IMemberReferenceOperation member => member.Member,
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    ITypeOfOperation typeOf => typeOf.TypeOperand,
                    IIsTypeOperation isType => isType.TypeOperand,
                    IPatternOperation pattern => pattern.NarrowedType,
                    IVariableDeclaratorOperation declarator => declarator.Symbol,
                    ICatchClauseOperation catchClause => catchClause.ExceptionType,
                    IForEachLoopOperation loop when InterfaceEnumerableOf(loop) is { } enumerable => EnumeratorOf(enumerable),
                    _ => null,
                });
            }
        return named;
    });

    private bool CanShareDelegateCreation(INamedTypeSymbol delegateType) =>
        delegateType.TypeKind == TypeKind.Delegate && delegateType.ContainingType is null
        && AllCanonical(delegateType.TypeArguments)
        && delegateType.DelegateInvokeMethod is { } invoke && UniformSignature(invoke);

    /// <summary>
    /// Can shared code bind a delegate to this method (`ldftn` feeding `newobj D`)? A user/IL static or non-virtually bound
    /// class method (or static method of a generic struct) whose owner and type arguments canonicalize: the exact entry of each instantiation
    /// comes from the dictionary. Non-user/library methods use LibraryDelegateThunk, which is not dictionary-backed, so they stay exact.
    /// </summary>
    private bool DelegateTargetShares(IMethodSymbol method)
    {
        var mapped = Redirected(method);
        if (isUserMethod is null || !isUserMethod(mapped) || (!method.IsStatic && !isUserMethod(method))) return false;
        return mapped.ContainingType is { } owner
            && (owner.TypeKind == TypeKind.Class || (owner.TypeKind == TypeKind.Struct && mapped.IsStatic))
            && TryCountMethodLeaves(mapped, out _)
            && mapped.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation
            && !ModuleCodeGen.IsUnmanagedCallersOnly(mapped);
    }

    private bool TryCountLeaves(ITypeSymbol a, ref int count)
    {
        if (a is ITypeParameterSymbol)
        {
            count++;
            return count <= MarkerCount;
        }
        if (a.IsReferenceType)
        {
            if (!IsPlainReference(a)) return false;
            count++;
            return count <= MarkerCount;
        }
        if (a is INamedTypeSymbol named && IsCanonicalizableStruct(named))
            return TryCountNamedLeaves(named, ref count);
        return !MentionsTypeParameter(a) && !MentionsReferenceArgument(a);
    }

    private bool TryCountNamedLeaves(INamedTypeSymbol type, ref int count)
    {
        if (type.TypeKind == TypeKind.Enum) return !MentionsTypeParameter(type) && !MentionsReferenceArgument(type);
        var source = NormalizeTuple(type);
        if (source.ContainingType is { } outer && !TryCountNamedLeaves(outer, ref count)) return false;
        foreach (var arg in source.TypeArguments)
            if (!TryCountLeaves(arg, ref count)) return false;
        return true;
    }

    private bool TryCountMethodLeaves(IMethodSymbol method, out int count)
    {
        count = 0;
        if (method.ContainingType is { } owner && !TryCountNamedLeaves(owner, ref count)) return false;
        foreach (var arg in method.TypeArguments)
            if (!TryCountLeaves(arg, ref count)) return false;
        return true;
    }

    /// <summary>Do these type arguments, named in terms of type parameters, canonicalize for every (shareable) choice of them?</summary>
    private bool AllCanonical(System.Collections.Immutable.ImmutableArray<ITypeSymbol> arguments)
    {
        var count = 0;
        foreach (var a in arguments)
            if (!TryCountLeaves(a, ref count)) return false;
        return true;
    }

    /// <summary>Does the canonical method's body call (or create through) a method of this definition? The check behind a method slot.</summary>
    public bool BodyCalls(IMethodSymbol canonicalMethod, IMethodSymbol callee)
    {
        foreach (var called in Calls(canonicalMethod.OriginalDefinition, dependentOnly: true))
            if (SymbolEqualityComparer.Default.Equals(Redirected(called).OriginalDefinition, callee.OriginalDefinition)
                || SymbolEqualityComparer.Default.Equals(called.OriginalDefinition, callee.OriginalDefinition)) return true;
        if (callee.ContainingType is { Name: "ArrayChecks" } owner && CoreLib.IsCoreLib(owner))
        {
            var allCalls = Calls(canonicalMethod.OriginalDefinition, dependentOnly: false);
            if (callee.Name == "CloneArray" && allCalls.Any(m => m is { Name: "Clone", ContainingType.SpecialType: SpecialType.System_Array }))
                return true;
            if (callee.Name is "CopyToUntyped" or "ConstrainedCopyUntyped" && allCalls.Any(IsCheckedArrayCopy))
                return true;
        }
        if (callee is { Name: "Cached", ContainingType.Name: "TaskCache" } && CoreLib.IsCoreLib(callee.ContainingType))
            return Calls(canonicalMethod.OriginalDefinition, dependentOnly: true)
                .Any(m => m is { Name: "FromResult", ContainingType: { Name: "Task", Arity: 0, ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } } });
        return false;
    }

    /// <summary>Does a type named in terms of type parameters canonicalize for every (shareable) choice of them?</summary>
    private bool HasCanonicalFormOverParameters(INamedTypeSymbol type)
    {
        var count = 0;
        return TryCountNamedLeaves(type, ref count);
    }

    /// <summary>
    /// A type over T, named by a body (as an operand, a member's owner, a field's or a call's type), that has no canonical form
    /// (TreeSet&lt;KeyValuePair&lt;Action, T&gt;&gt;, Outer&lt;T&gt;.MyEnum): lowering would devirtualize or allocate through it over the markers
    /// themselves, with no dictionary behind them. Null when there is none.
    /// </summary>
    private ITypeSymbol? WithoutCanonicalForm(ISymbol symbol)
    {
        ITypeSymbol? Check(ITypeSymbol? type) => type switch
        {
            IArrayTypeSymbol { Rank: > 1 } md when MentionsTypeParameter(md) => md,
            IArrayTypeSymbol array => Check(array.ElementType),
            IPointerTypeSymbol pointer => Check(pointer.PointedAtType),
            IFunctionPointerTypeSymbol fp => Check(fp.Signature.ReturnType) ?? CheckParameters(fp.Signature.Parameters),
            INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Struct or TypeKind.Enum } named
                when MentionsTypeParameter(named) && !HasCanonicalFormOverParameters(named) => named,
            _ => null,
        };
        ITypeSymbol? CheckParameters(System.Collections.Immutable.ImmutableArray<IParameterSymbol> parameters)
        {
            foreach (var p in parameters)
                if (Check(p.Type) is { } found) return found;
            return null;
        }
        switch (symbol)
        {
            case ITypeSymbol type: return Check(type);
            case IFieldSymbol field: return Check(field.Type) ?? Check(field.ContainingType);
            case IMethodSymbol method:
                if ((Check(method.ContainingType) ?? Check(method.ReturnType)) is { } found) return found;
                foreach (var parameter in method.Parameters)
                    if (Check(parameter.Type) is { } p) return p;
                return null;
            default: return null;
        }
    }

    /// <summary>
    /// `constrained. P; callvirt I&lt;Q&gt;.M` with Q another type parameter: when P is a struct in a canonical form that shares Q (Roslyn's
    /// OverloadResolution.&lt;&gt;c__102&lt;TMemberResolution, TMember&gt;), the call must reach the struct's own implementation of the exact
    /// I&lt;X&gt;, which a body over the marker cannot name. An interface over P alone is exact whenever P is a struct, and shared code
    /// dispatches it when P is a reference type; a reference-type constraint on P makes every receiver an object.
    /// </summary>
    private static bool ConstrainedThroughOtherParameter(ITypeParameterSymbol constrainedOn, ITypeSymbol type)
    {
        if (constrainedOn.IsReferenceType) return false; // (a class or base-class constraint)
        static bool Other(ITypeSymbol t, ITypeParameterSymbol p) => t switch
        {
            ITypeParameterSymbol tp => !SymbolEqualityComparer.Default.Equals(tp, p),
            INamedTypeSymbol named => named.TypeArguments.Any(a => Other(a, p)) || (named.ContainingType is { } outer && Other(outer, p)),
            IArrayTypeSymbol array => Other(array.ElementType, p),
            IPointerTypeSymbol pointer => Other(pointer.PointedAtType, p),
            _ => false,
        };
        return Other(type, constrainedOn);
    }

    private static bool ConstrainedThroughOtherParameter(ITypeParameterSymbol constrainedOn, IMethodSymbol calledMethod) =>
        ConstrainedThroughOtherParameter(constrainedOn, calledMethod.ContainingType)
        || calledMethod.TypeArguments.Any(a => ConstrainedThroughOtherParameter(constrainedOn, a));

    private static IOperation Receiver(IOperation operation)
    {
        while (operation is IConversionOperation { IsImplicit: true } conversion) operation = conversion.Operand;
        return operation;
    }

    private static bool HasFinalizer(INamedTypeSymbol type)
    {
        for (var t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            if (t.GetMembers("Finalize").OfType<IMethodSymbol>().Any(m => m.Parameters.IsEmpty)) return true;
        return false;
    }

    private static bool IsThreadStatic(IFieldSymbol field) =>
        field.OriginalDefinition.GetAttributes().Any(a => a.AttributeClass is { Name: "ThreadStaticAttribute", ContainingNamespace.Name: "System" });

    private bool UniformFieldStorage(ITypeSymbol type) =>
        !MentionsTypeParameter(type)
        || type is ITypeParameterSymbol
        || type.IsReferenceType
        || (type is INamedTypeSymbol named && IsCanonicalizableStruct(named) && HasCanonicalFormOverParameters(named));

    private SharingReason? StaticFieldExactReason(IFieldSymbol field)
    {
        if (field.IsConst) return null;
        if (FunctionCodeGen.IsCallSiteField(field)) return "dynamic call site";
        var mapped = Redirected(field);
        if (IsThreadStatic(field) || IsThreadStatic(mapped))
            return new SharingReason("thread-static field ", field);
        if (isUserType is not null && !isUserType(mapped.ContainingType))
            return new SharingReason("library static field ", field);
        if (!HasCanonicalFormOverParameters(mapped.ContainingType))
            return new SharingReason("static field ", field);
        if (!UniformFieldStorage(mapped.Type))
            return new SharingReason("static field ", field);
        return null;
    }

    /// <summary>Does the canonical method's body reference a static field of this definition? The check behind a static-field slot.</summary>
    public bool BodyUsesStaticField(IMethodSymbol canonicalMethod, IFieldSymbol field)
    {
        var targetDef = field.OriginalDefinition;
        var mappedTargetDef = Redirected(field).OriginalDefinition;
        bool Matches(IFieldSymbol f) =>
            SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, targetDef)
            || SymbolEqualityComparer.Default.Equals(Redirected(f).OriginalDefinition, targetDef)
            || SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, mappedTargetDef)
            || SymbolEqualityComparer.Default.Equals(Redirected(f).OriginalDefinition, mappedTargetDef);
        var definition = canonicalMethod.OriginalDefinition;
        if (IlCodeOf(definition) is { } code)
        {
            foreach (var (_, symbol) in code.Steps)
                if (symbol is IFieldSymbol f && f.IsStatic && Matches(f)) return true;
            return false;
        }
        if (SourceOf(definition) is { } operations)
        {
            foreach (var op in operations.SelectMany(o => o.DescendantsAndSelf()))
            {
                if (op is IFieldReferenceOperation { Field.IsStatic: true } f && Matches(f.Field)) return true;
                if (op is IPropertyReferenceOperation { Property.IsStatic: true } p
                    && p.Property.ContainingType.GetMembers().OfType<IFieldSymbol>()
                        .FirstOrDefault(bf => SymbolEqualityComparer.Default.Equals(bf.AssociatedSymbol, p.Property)) is { } bf
                    && Matches(bf))
                    return true;
            }
        }
        if (definition.AssociatedSymbol is IPropertySymbol { IsStatic: true } prop
            && prop.ContainingType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(bf => SymbolEqualityComparer.Default.Equals(bf.AssociatedSymbol, prop)) is { } propField
            && Matches(propField))
            return true;
        return false;
    }

    private bool VirtualDelegateTargetShares(IMethodSymbol method)
    {
        if (method.IsStatic || method.IsGenericMethod || method.ContainingType is not { } owner) return false;
        if (owner.TypeKind == TypeKind.Interface)
            return isUserMethod is not null && isUserMethod(Redirected(method)) && isUserMethod(method)
                && HasCanonicalFormOverParameters(owner);
        var mapped = Redirected(method);
        if (mapped.ContainingType?.TypeKind != TypeKind.Class || !HasCanonicalFormOverParameters(mapped.ContainingType)) return false;
        if (isUserMethod is null || !isUserMethod(mapped) || !isUserMethod(method)) return false;
        if (!(mapped.IsVirtual || mapped.IsAbstract || mapped.IsOverride)) return false;
        if (mapped.IsSealed || mapped.ContainingType.IsSealed) return DelegateTargetShares(method);
        return true;
    }

    private static bool IsNonCanonicalRunClassConstructor(List<IlStep> steps, int callIndex, Func<INamedTypeSymbol, bool> hasCanonical)
    {
        for (var j = callIndex - 1; j >= 0; j--)
        {
            var (op, sym) = steps[j];
            if (op == ILOpCode.Nop) continue;
            if (op is ILOpCode.Call or ILOpCode.Callvirt && sym is IMethodSymbol { ContainingType.Name: "Type", Name: "get_TypeHandle" or "GetTypeFromHandle" })
                continue;
            if (op == ILOpCode.Ldtoken && sym is ITypeSymbol tok)
                return tok is ITypeParameterSymbol || (MentionsTypeParameter(tok) && (tok is not INamedTypeSymbol nt || !hasCanonical(nt)));
            break;
        }
        return false;
    }

    /// <summary>
    /// What a definition's body needs that step 3b-1's dictionaries do not supply yet (null: nothing). Supplied: the method tables for casts
    /// and type tests against reference types over T, typeof (IL bodies), arrays of types over T and `new` of classes over T. Not yet:
    /// boxing and unboxing generic value types over T, delegates over T, statics of generic types and method addresses (step 3c), classes
    /// with finalizers, catch clauses over T, and in source bodies closures, dynamic operations and typeof (lowered against the static type).
    /// </summary>
    private static bool MentionsPointer(ITypeSymbol type) => type switch
    {
        IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
        IArrayTypeSymbol array => MentionsPointer(array.ElementType),
        INamedTypeSymbol named => AnyArgument(named.TypeArguments, MentionsPointer) || (named.ContainingType is { } outer && MentionsPointer(outer)),
        _ => false,
    };

    private bool CanCanonicalizeArrayElement(ITypeSymbol element)
    {
        if (!MentionsTypeParameter(element)) return true;
        var count = 0;
        return TryCountLeaves(element, ref count);
    }

    private bool HasCanonicalValueTypeUntypedArrayCopy(IMethodSymbol definition, IlCode code)
    {
        var hasSystemArray = false;
        var hasValueTypeElement = false;
        var arrayElements = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        void Record(ITypeSymbol? t)
        {
            if (t is null) return;
            if (t.SpecialType == SpecialType.System_Array) hasSystemArray = true;
            else if (t is IArrayTypeSymbol a)
            {
                arrayElements.Add(a.ElementType);
                if (a.ElementType.IsValueType && MentionsTypeParameter(a.ElementType)) hasValueTypeElement = true;
                Record(a.ElementType);
            }
        }
        foreach (var p in definition.Parameters) Record(p.Type);
        foreach (var local in IlMethodBody.For(code.Owner, definition, code.Body).Locals) Record(local.Type);
        foreach (var (op, symbol) in code.Steps)
        {
            if (symbol is null) continue;
            if (op == ILOpCode.Newarr && symbol is ITypeSymbol newarrEl)
            {
                arrayElements.Add(newarrEl);
                if (newarrEl.IsValueType && MentionsTypeParameter(newarrEl)) hasValueTypeElement = true;
                Record(newarrEl);
            }
            if (symbol is ITypeSymbol ts) Record(ts);
            else if (symbol is IFieldSymbol fs) Record(fs.Type);
            else if (symbol is IMethodSymbol ms && !(op is ILOpCode.Call or ILOpCode.Callvirt && IsCheckedArrayCopy(ms) && ms.Name != "SetValue"))
            {
                Record(ms.ReturnType);
                foreach (var mp in ms.Parameters) Record(mp.Type);
            }
        }
        if (!(hasValueTypeElement && (hasSystemArray || arrayElements.Count > 1))) return false;
        return HasUnsafeCanonicalValueTypeArrayCopy(definition, code, subst: null);
    }

    /// <summary>
    /// Forward IL type-stack check for methods that call <c>Array.Copy</c>/<c>ConstrainedCopy</c>/<c>CopyTo</c>
    /// and mention both a canonical value-type array (e.g. <c>Dictionary.Entry[]</c>) and another array type
    /// (e.g. <c>int[]</c> buckets). Returns false only when every reachable copy call is proven to copy either
    /// between identical 1-D array element types or between arrays neither of which has a canonical value-type
    /// element; any unknown/untyped/mismatched operand returns true conservatively.
    /// </summary>
    private bool HasUnsafeCanonicalValueTypeArrayCopy(IMethodSymbol definition, IlCode code, TypeSubstitution? subst)
    {
        var body = IlMethodBody.For(code.Owner, definition, code.Body);
        var instructions = body.Instructions;
        if (instructions.Length == 0 || instructions.Length != code.Steps.Count) return true;

        var offsetToIndex = new Dictionary<int, int>(instructions.Length);
        for (var i = 0; i < instructions.Length; i++) offsetToIndex[instructions[i].Offset] = i;

        var blockStarts = new HashSet<int> { 0 };
        foreach (var r in body.Regions)
        {
            if (offsetToIndex.TryGetValue(r.TryOffset, out var ti)) blockStarts.Add(ti);
            if (offsetToIndex.TryGetValue(r.HandlerOffset, out var hi)) blockStarts.Add(hi);
            if (r.Kind == ExceptionRegionKind.Filter && offsetToIndex.TryGetValue(r.FilterOffset, out var fi)) blockStarts.Add(fi);
        }
        for (var i = 0; i < instructions.Length; i++)
        {
            var ins = instructions[i];
            if (ins.Targets is { } targets)
            {
                foreach (var t in targets)
                    if (offsetToIndex.TryGetValue(t, out var idx)) blockStarts.Add(idx);
                if (i + 1 < instructions.Length) blockStarts.Add(i + 1);
            }
            else if (ins.OpCode is ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally or ILOpCode.Endfilter)
            {
                if (i + 1 < instructions.Length) blockStarts.Add(i + 1);
            }
        }
        var sortedStarts = blockStarts.OrderBy(x => x).ToArray();
        var startToBlock = new Dictionary<int, int>(sortedStarts.Length);
        for (var b = 0; b < sortedStarts.Length; b++) startToBlock[sortedStarts[b]] = b;

        // null entry in blockState means "stack unknown (conservative)"; non-null is the entry stack types.
        var visited = new bool[sortedStarts.Length];
        var blockStacks = new ITypeSymbol?[]?[sortedStarts.Length];
        var work = new Queue<int>();

        void Enqueue(int instrIndex, ITypeSymbol?[]? incoming)
        {
            if (!startToBlock.TryGetValue(instrIndex, out var b)) return;
            if (!visited[b])
            {
                visited[b] = true;
                blockStacks[b] = incoming is null ? null : [.. incoming];
                work.Enqueue(b);
                return;
            }
            var cur = blockStacks[b];
            if (cur is null) return;
            if (incoming is null || cur.Length != incoming.Length)
            {
                blockStacks[b] = null;
                work.Enqueue(b);
                return;
            }
            var changed = false;
            for (var k = 0; k < cur.Length; k++)
            {
                if (cur[k] is not null && (incoming[k] is null || !SymbolEqualityComparer.Default.Equals(cur[k], incoming[k])))
                {
                    cur[k] = null;
                    changed = true;
                }
            }
            if (changed) work.Enqueue(b);
        }

        Enqueue(0, []);
        foreach (var r in body.Regions)
        {
            if (offsetToIndex.TryGetValue(r.HandlerOffset, out var hi))
                Enqueue(hi, r.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter ? [null] : []);
            if (r.Kind == ExceptionRegionKind.Filter && offsetToIndex.TryGetValue(r.FilterOffset, out var fi))
                Enqueue(fi, [null]);
        }

        ITypeSymbol? ArgType(int index)
        {
            if (!definition.IsStatic)
            {
                if (index == 0) return definition.ContainingType.IsValueType ? null : definition.ContainingType;
                index--;
            }
            if ((uint)index >= (uint)definition.Parameters.Length) return null;
            var p = definition.Parameters[index];
            return p.RefKind == RefKind.None ? p.Type : null;
        }

        ITypeSymbol? LocalType(int index)
        {
            if ((uint)index >= (uint)body.Locals.Length) return null;
            var l = body.Locals[index];
            return l.IsByRef ? null : l.Type;
        }

        bool IsCanonValueType(ITypeSymbol t) => subst is null
            ? t.IsValueType && MentionsTypeParameter(t)
            : t.IsValueType && MentionsMarker(t);

        bool IsUnsafeCopy(ITypeSymbol? src, ITypeSymbol? dst)
        {
            if (src is null || dst is null) return true;
            var s = subst is null ? src : subst.Apply(src);
            var d = subst is null ? dst : subst.Apply(dst);
            if (s is not IArrayTypeSymbol { Rank: 1 } sa || d is not IArrayTypeSymbol { Rank: 1 } da) return true;
            if (SymbolEqualityComparer.Default.Equals(sa.ElementType, da.ElementType)) return false;
            return IsCanonValueType(sa.ElementType) || IsCanonValueType(da.ElementType);
        }

        while (work.TryDequeue(out var b))
        {
            var first = sortedStarts[b];
            var last = (b + 1 < sortedStarts.Length ? sortedStarts[b + 1] : instructions.Length) - 1;
            var stackExact = blockStacks[b] is not null;
            var stack = stackExact ? new List<ITypeSymbol?>(blockStacks[b]!) : new List<ITypeSymbol?>();

            void Invalidate() { stackExact = false; stack.Clear(); }
            ITypeSymbol? Pop1()
            {
                if (!stackExact) return null;
                if (stack.Count == 0) { Invalidate(); return null; }
                var top = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return top;
            }
            void PopN(int n)
            {
                if (!stackExact) return;
                if (stack.Count < n) { Invalidate(); return; }
                stack.RemoveRange(stack.Count - n, n);
            }

            for (var i = first; i <= last; i++)
            {
                var ins = instructions[i];
                var (op, symbol) = code.Steps[i];
                switch (op)
                {
                    case ILOpCode.Nop or ILOpCode.Break or ILOpCode.Tail or ILOpCode.Readonly or ILOpCode.Volatile or ILOpCode.Unaligned
                        or ILOpCode.Constrained or ILOpCode.Br or ILOpCode.Br_s:
                        break;
                    case ILOpCode.Leave or ILOpCode.Leave_s:
                        stackExact = true;
                        stack.Clear();
                        break;
                    case ILOpCode.Ldarg_0: if (stackExact) stack.Add(ArgType(0)); break;
                    case ILOpCode.Ldarg_1: if (stackExact) stack.Add(ArgType(1)); break;
                    case ILOpCode.Ldarg_2: if (stackExact) stack.Add(ArgType(2)); break;
                    case ILOpCode.Ldarg_3: if (stackExact) stack.Add(ArgType(3)); break;
                    case ILOpCode.Ldarg_s or ILOpCode.Ldarg: if (stackExact) stack.Add(ArgType((int)ins.Int)); break;
                    case ILOpCode.Ldloc_0: if (stackExact) stack.Add(LocalType(0)); break;
                    case ILOpCode.Ldloc_1: if (stackExact) stack.Add(LocalType(1)); break;
                    case ILOpCode.Ldloc_2: if (stackExact) stack.Add(LocalType(2)); break;
                    case ILOpCode.Ldloc_3: if (stackExact) stack.Add(LocalType(3)); break;
                    case ILOpCode.Ldloc_s or ILOpCode.Ldloc: if (stackExact) stack.Add(LocalType((int)ins.Int)); break;
                    case ILOpCode.Ldnull or ILOpCode.Ldc_i4_m1 or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2
                        or ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6 or ILOpCode.Ldc_i4_7
                        or ILOpCode.Ldc_i4_8 or ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4 or ILOpCode.Ldc_i8 or ILOpCode.Ldc_r4
                        or ILOpCode.Ldc_r8 or ILOpCode.Ldstr or ILOpCode.Ldtoken or ILOpCode.Sizeof or ILOpCode.Ldftn
                        or ILOpCode.Ldarga or ILOpCode.Ldarga_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s or ILOpCode.Ldsflda:
                        if (stackExact) stack.Add(null);
                        break;
                    case ILOpCode.Ldsfld:
                        if (stackExact) stack.Add((symbol as IFieldSymbol)?.Type);
                        break;
                    case ILOpCode.Ldfld:
                        Pop1();
                        if (stackExact) stack.Add((symbol as IFieldSymbol)?.Type);
                        break;
                    case ILOpCode.Newarr:
                        Pop1();
                        if (stackExact) stack.Add(symbol is ITypeSymbol el ? compilation.CreateArrayTypeSymbol(el, 1) : null);
                        break;
                    case ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Unbox_any:
                        Pop1();
                        if (stackExact) stack.Add(symbol as ITypeSymbol);
                        break;
                    case ILOpCode.Dup:
                        if (stackExact)
                        {
                            if (stack.Count == 0) Invalidate();
                            else stack.Add(stack[^1]);
                        }
                        break;
                    case ILOpCode.Pop or ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3
                        or ILOpCode.Stloc_s or ILOpCode.Stloc or ILOpCode.Starg or ILOpCode.Starg_s or ILOpCode.Stsfld
                        or ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s
                        or ILOpCode.Switch or ILOpCode.Throw or ILOpCode.Endfilter or ILOpCode.Initobj:
                        Pop1();
                        break;
                    case ILOpCode.Ret:
                        if (!definition.ReturnsVoid) Pop1();
                        break;
                    case ILOpCode.Endfinally or ILOpCode.Rethrow:
                        break;
                    case ILOpCode.Ldlen or ILOpCode.Ldflda or ILOpCode.Ldvirtftn or ILOpCode.Box or ILOpCode.Unbox
                        or ILOpCode.Ldobj or ILOpCode.Ldind_i1 or ILOpCode.Ldind_u1 or ILOpCode.Ldind_i2 or ILOpCode.Ldind_u2
                        or ILOpCode.Ldind_i4 or ILOpCode.Ldind_u4 or ILOpCode.Ldind_i8 or ILOpCode.Ldind_i or ILOpCode.Ldind_r4
                        or ILOpCode.Ldind_r8 or ILOpCode.Ldind_ref or ILOpCode.Conv_i1 or ILOpCode.Conv_i2 or ILOpCode.Conv_i4
                        or ILOpCode.Conv_i8 or ILOpCode.Conv_u1 or ILOpCode.Conv_u2 or ILOpCode.Conv_u4 or ILOpCode.Conv_u8
                        or ILOpCode.Conv_i or ILOpCode.Conv_u or ILOpCode.Conv_r4 or ILOpCode.Conv_r8 or ILOpCode.Conv_r_un
                        or ILOpCode.Conv_ovf_i1 or ILOpCode.Conv_ovf_u1 or ILOpCode.Conv_ovf_i2 or ILOpCode.Conv_ovf_u2
                        or ILOpCode.Conv_ovf_i4 or ILOpCode.Conv_ovf_u4 or ILOpCode.Conv_ovf_i8 or ILOpCode.Conv_ovf_u8
                        or ILOpCode.Conv_ovf_i or ILOpCode.Conv_ovf_u or ILOpCode.Conv_ovf_i1_un or ILOpCode.Conv_ovf_u1_un
                        or ILOpCode.Conv_ovf_i2_un or ILOpCode.Conv_ovf_u2_un or ILOpCode.Conv_ovf_i4_un or ILOpCode.Conv_ovf_u4_un
                        or ILOpCode.Conv_ovf_i8_un or ILOpCode.Conv_ovf_u8_un or ILOpCode.Conv_ovf_i_un or ILOpCode.Conv_ovf_u_un
                        or ILOpCode.Neg or ILOpCode.Not or ILOpCode.Ckfinite or ILOpCode.Localloc or ILOpCode.Refanytype
                        or ILOpCode.Refanyval or ILOpCode.Mkrefany:
                        Pop1();
                        if (stackExact) stack.Add(null);
                        break;
                    case ILOpCode.Stfld or ILOpCode.Stobj or ILOpCode.Cpobj
                        or ILOpCode.Stind_ref or ILOpCode.Stind_i1 or ILOpCode.Stind_i2 or ILOpCode.Stind_i4
                        or ILOpCode.Stind_i8 or ILOpCode.Stind_r4 or ILOpCode.Stind_r8 or ILOpCode.Stind_i
                        or ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s
                        or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s
                        or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
                        or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
                        or ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s:
                        PopN(2);
                        break;
                    case ILOpCode.Ldelem_ref:
                    {
                        Pop1();
                        var arr = Pop1();
                        if (stackExact) stack.Add((arr as IArrayTypeSymbol)?.ElementType);
                        break;
                    }
                    case ILOpCode.Ldelem or ILOpCode.Ldelema or ILOpCode.Ldelem_i1 or ILOpCode.Ldelem_u1 or ILOpCode.Ldelem_i2
                        or ILOpCode.Ldelem_u2 or ILOpCode.Ldelem_i4 or ILOpCode.Ldelem_u4 or ILOpCode.Ldelem_i8
                        or ILOpCode.Ldelem_i or ILOpCode.Ldelem_r4 or ILOpCode.Ldelem_r8
                        or ILOpCode.Add or ILOpCode.Add_ovf or ILOpCode.Add_ovf_un or ILOpCode.Sub or ILOpCode.Sub_ovf
                        or ILOpCode.Sub_ovf_un or ILOpCode.Mul or ILOpCode.Mul_ovf or ILOpCode.Mul_ovf_un
                        or ILOpCode.Div or ILOpCode.Div_un or ILOpCode.Rem or ILOpCode.Rem_un
                        or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un
                        or ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un:
                        PopN(2);
                        if (stackExact) stack.Add(null);
                        break;
                    case ILOpCode.Stelem or ILOpCode.Stelem_i or ILOpCode.Stelem_i1 or ILOpCode.Stelem_i2 or ILOpCode.Stelem_i4
                        or ILOpCode.Stelem_i8 or ILOpCode.Stelem_r4 or ILOpCode.Stelem_r8 or ILOpCode.Stelem_ref
                        or ILOpCode.Cpblk or ILOpCode.Initblk:
                        PopN(3);
                        break;
                    case ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj:
                        if (symbol is not IMethodSymbol callee) { Invalidate(); break; }
                        var popCount = callee.Parameters.Length + (op != ILOpCode.Newobj && !callee.IsStatic ? 1 : 0);
                        if (op is ILOpCode.Call or ILOpCode.Callvirt && IsCheckedArrayCopy(callee) && callee.Name != "SetValue")
                        {
                            if (!stackExact || stack.Count < popCount) return true;
                            ITypeSymbol? srcType, dstType;
                            if (!callee.IsStatic && callee.Name == "CopyTo" && callee.Parameters.Length == 2)
                            {
                                srcType = stack[stack.Count - 3];
                                dstType = stack[stack.Count - 2];
                            }
                            else if (callee.IsStatic && callee.Parameters.Length == 3)
                            {
                                srcType = stack[stack.Count - 3];
                                dstType = stack[stack.Count - 2];
                            }
                            else if (callee.IsStatic && callee.Parameters.Length == 5)
                            {
                                srcType = stack[stack.Count - 5];
                                dstType = stack[stack.Count - 3];
                            }
                            else
                            {
                                return true;
                            }
                            if (IsUnsafeCopy(srcType, dstType)) return true;
                        }
                        PopN(popCount);
                        if (stackExact && (op == ILOpCode.Newobj || !callee.ReturnsVoid))
                            stack.Add(op == ILOpCode.Newobj
                                ? callee.ContainingType
                                : (callee.ReturnsByRef || callee.ReturnsByRefReadonly ? null : callee.ReturnType));
                        break;
                    default:
                        Invalidate();
                        break;
                }
            }

            var lastIns = instructions[last];
            var outStack = stackExact ? stack.ToArray() : null;
            if (lastIns.Targets is { } nextTargets)
            {
                foreach (var t in nextTargets)
                    if (offsetToIndex.TryGetValue(t, out var ti)) Enqueue(ti, outStack);
                if (lastIns.OpCode is not (ILOpCode.Br or ILOpCode.Br_s or ILOpCode.Leave or ILOpCode.Leave_s) && last + 1 < instructions.Length)
                    Enqueue(last + 1, outStack);
            }
            else if (lastIns.OpCode is not (ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally or ILOpCode.Endfilter)
                && last + 1 < instructions.Length)
            {
                Enqueue(last + 1, outStack);
            }
        }
        return false;
    }

    private bool HasUncanonicalizableArrayElement(IMethodSymbol definition, IlCode code)
    {
        bool Bad(ITypeSymbol? t) => t is IArrayTypeSymbol a && (a.Rank != 1 || (MentionsTypeParameter(a.ElementType) && !CanCanonicalizeArrayElement(a.ElementType)));
        if (definition.Parameters.Any(p => Bad(p.Type))) return true;
        foreach (var (_, symbol) in code.Steps)
            switch (symbol)
            {
                case ITypeSymbol t when Bad(t): return true;
                case IFieldSymbol f when Bad(f.Type): return true;
                case IMethodSymbol m when Bad(m.ReturnType) || m.Parameters.Any(p => Bad(p.Type)): return true;
            }
        return false;
    }

    private static bool RequiresExactTypeOf(IMethodSymbol method)
    {
        var def = method.OriginalDefinition;
        if (def.ContainingType is not { } owner) return false;
        var ns = owner.ContainingNamespace is { IsGlobalNamespace: false } n
            ? Frontend.UpstreamSlice.RealNamespace(n.ToDisplayString())
            : "";
        var fullName = (ns.Length > 0 ? ns + "." : "") + owner.Name;
        static bool IsSystemType(ITypeSymbol t) => t is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };
        return fullName switch
        {
            "System.RuntimeTypeHandle" or "CsharpcCoreLib.RuntimeTypeHandleMembers" => def.Name == "CreateInstanceForAnotherGenericParameter",
            "System.Reflection.Assembly" => def.Name == "GetCustomAttributes"
                && def.Parameters.Length == 2 && IsSystemType(def.Parameters[0].Type),
            "System.Enum" => def.Name is "GetName" or "GetNames" or "GetValues"
                && def.Parameters.Length >= 1 && IsSystemType(def.Parameters[0].Type),
            "System.Runtime.InteropServices.Marshal" => def.Name is "SizeOf" or "OffsetOf" or "PtrToStructure" or "StructureToPtr" or "DestroyStructure"
                && def.Parameters.Any(p => IsSystemType(p.Type)),
            _ => false,
        };
    }

    private static (IOperation? Src, IOperation? Dst) ArrayCopyOperands(IInvocationOperation copy)
    {
        static IOperation? Unwrap(IOperation? op)
        {
            while (op is IConversionOperation c) op = c.Operand;
            return op;
        }
        var m = copy.TargetMethod;
        if (m.Name == "CopyTo")
            return (Unwrap(copy.Instance), Unwrap(copy.Arguments.FirstOrDefault(a => a.Parameter!.Ordinal == 0)?.Value));
        var dstOrdinal = m.Parameters.Length == 3 ? 1 : 2;
        return (Unwrap(copy.Arguments.FirstOrDefault(a => a.Parameter!.Ordinal == 0)?.Value),
            Unwrap(copy.Arguments.FirstOrDefault(a => a.Parameter!.Ordinal == dstOrdinal)?.Value));
    }

    private bool CanShareCatchType(ITypeSymbol? type) =>
        type is null || !MentionsTypeParameter(type)
        || type is ITypeParameterSymbol
        || (type is INamedTypeSymbol named && !named.IsValueType && IsPlainReference(named) && HasCanonicalFormOverParameters(named));

    private SharingReason? UnsupportedNeed(IMethodSymbol definition)
    {
        if (IlCodeOf(definition) is { } code)
        {
            var (owner, body, context, steps) = code;
            foreach (var region in body.ExceptionRegions)
                if (region.Kind == ExceptionRegionKind.Filter) return "an exception filter"; // (a filter is a function of its own, without `this`)
                else if (region.Kind == ExceptionRegionKind.Catch && !region.CatchType.IsNil)
                {
                    try
                    {
                        var catchType = owner.ResolveType(MetadataTokens.GetToken(region.CatchType), context);
                        if (!CanShareCatchType(catchType)) return "catch over T";
                    }
                    catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return "catch type not readable"; }
                }
            var hasTypeofOverT = steps.Any(st => st.OpCode == ILOpCode.Ldtoken && st.Symbol is ITypeSymbol t && MentionsTypeParameter(t));
            for (var i = 0; i + 1 < steps.Count; i++)
            {
                if (steps[i] is { OpCode: ILOpCode.Constrained, Symbol: ITypeSymbol staticConstrained }
                    && MentionsTypeParameter(staticConstrained)
                    && steps[i + 1].Symbol is IMethodSymbol { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticInterfaceMethod)
                    return new SharingReason("static abstract interface call ", staticInterfaceMethod);
                if (steps[i] is { OpCode: ILOpCode.Constrained, Symbol: ITypeParameterSymbol constrainedOn }
                    && steps[i + 1].Symbol is IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } calledMethod
                    && ConstrainedThroughOtherParameter(constrainedOn, calledMethod))
                    return new SharingReason("constrained call on a type parameter through ", calledMethod.ContainingType);
            }
            for (var i = 0; i < steps.Count; i++)
            {
                var (op, symbol) = steps[i];
                if (op is ILOpCode.Mkrefany or ILOpCode.Refanyval or ILOpCode.Refanytype) return "typed references";
                if (symbol is null) continue;
                var dynamicOwner = symbol as ITypeSymbol ?? symbol.ContainingType;
                if (dynamicOwner is INamedTypeSymbol { Name: "Binder", ContainingNamespace: { Name: "RuntimeBinder", ContainingNamespace: { Name: "CSharp", ContainingNamespace.Name: "Microsoft" } } }
                    or INamedTypeSymbol { Name: "CallSite", ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace.Name: "System" } } })
                    return "dynamic operation";
                // `constrained. S<T>; callvirt I.M`: lowering calls S<T>'s own method, which the token does not name (the call names I.M).
                if (op is ILOpCode.Constrained && symbol is ITypeSymbol { IsValueType: true } constrainedType
                    && (MentionsTypeParameter(constrainedType)
                        || (i + 1 < steps.Count && steps[i + 1].Symbol is IMethodSymbol { IsGenericMethod: true, ContainingType.TypeKind: TypeKind.Interface } gic && CallsDependent(gic))))
                    return new SharingReason("constrained call on ", constrainedType);
                if (WithoutCanonicalForm(symbol) is { } uncanonical) return new SharingReason("uses ", uncanonical, " (no canonical form)");
                if (hasTypeofOverT && op is ILOpCode.Call or ILOpCode.Callvirt && symbol is IMethodSymbol exactConsumer
                    && (RequiresExactTypeOf(exactConsumer) || RequiresExactTypeOf(Redirected(exactConsumer))))
                    return new SharingReason("exact typeof consumer ", exactConsumer);
                switch (symbol)
                {
                    case ITypeSymbol type when MentionsTypeParameter(type):
                        if (op is ILOpCode.Ldtoken or ILOpCode.Newarr && MentionsPointer(type)) return new SharingReason("pointer type ", type);
                        if (op is ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any or ILOpCode.Castclass or ILOpCode.Isinst)
                        {
                            if (type.IsValueType && !CanShareValueTypeBox(type)) return new SharingReason("boxing of ", type);
                            if (type is not ITypeParameterSymbol && !type.IsValueType && !IsPlainReference(type)) return new SharingReason("cast to ", type);
                        }
                        break;
                    case IFieldSymbol field when field.IsStatic && MentionsTypeParameter(field.ContainingType):
                        if (StaticFieldExactReason(field) is { } sfReason) return sfReason;
                        break;
                    case IEventSymbol ev when ev.IsStatic && MentionsTypeParameter(ev.ContainingType):
                        return new SharingReason("static event ", ev);
                    case IMethodSymbol rcc when op is ILOpCode.Call
                        && rcc is { Name: "RunClassConstructor", IsStatic: true, ContainingType: { Name: "RuntimeHelpers", ContainingNamespace.Name: "CompilerServices" } }:
                        if (IsNonCanonicalRunClassConstructor(steps, i, HasCanonicalFormOverParameters))
                            return "RunClassConstructor over T";
                        break;
                    case IMethodSymbol copy when IsCheckedArrayCopy(copy):
                        if (copy.Name != "SetValue" && (HasUncanonicalizableArrayElement(definition, code) || HasCanonicalValueTypeUntypedArrayCopy(definition, code))) return "array copy";
                        break;
                    case IMethodSymbol clone when op is ILOpCode.Call or ILOpCode.Callvirt
                        && clone is { Name: "Clone", ContainingType.SpecialType: SpecialType.System_Array }:
                        if (HasUncanonicalizableArrayElement(definition, code)) return "array clone";
                        break;
                    case IFieldSymbol field when op is ILOpCode.Ldtoken && MentionsTypeParameter(field.ContainingType): return "field handle";
                    case IMethodSymbol method when op == ILOpCode.Call && definition.ContainingType.IsValueType
                        && method.ContainingType.SpecialType is SpecialType.System_ValueType or SpecialType.System_Object:
                        return "base ValueType/Object call";
                    case IMethodSymbol method when CallsDependent(method):
                        // Step 4: `ldftn M; newobj D` over T binds the exact instantiation's M (a function per instantiation, from the
                        // dictionary) into the exact D (its method table, from the dictionary). Other `ldftn` uses (e.g. `delegate*`),
                        // `ldvirtftn` and method handles stay exact.
                        if (op is ILOpCode.Ldftn && FeedsDelegateCreation(steps, i) && DelegateTargetShares(method)) break;
                        if (op is ILOpCode.Ldvirtftn && FeedsDelegateCreation(steps, i) && VirtualDelegateTargetShares(method)) break;
                        if (op is ILOpCode.Ldftn or ILOpCode.Ldvirtftn or ILOpCode.Ldtoken) return new SharingReason("address of ", method);
                        if (op is ILOpCode.Newobj && method.ContainingType.TypeKind == TypeKind.Delegate)
                        {
                            if (CanShareDelegateCreation(method.ContainingType)) break;
                            return new SharingReason("delegate ", method.ContainingType);
                        }
                        if (op is ILOpCode.Newobj && method.ContainingType.TypeKind == TypeKind.Class && HasFinalizer(method.ContainingType))
                            return new SharingReason("finalizable ", method.ContainingType);
                        break;
                }
            }
            return null;
        }
        if (SourceOf(definition) is { } operations)
        {
            var allOps = operations.SelectMany(o => o.DescendantsAndSelf()).ToArray();
            var hasTypeofOverT = allOps.Any(o => o is ITypeOfOperation t && MentionsTypeParameter(t.TypeOperand));
            foreach (var op in allOps)
            {
                if (op is IAnonymousFunctionOperation or ILocalFunctionOperation or IDelegateCreationOperation) return "closure or delegate";
                if (op.Type is { } opType && WithoutCanonicalForm(opType) is { } uncanonical) return new SharingReason("uses ", uncanonical, " (no canonical form)");
                if (op is IInvocationOperation { ConstrainedToType: { } staticInvConstrained, TargetMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticInv }
                    && MentionsTypeParameter(staticInvConstrained))
                    return new SharingReason("static abstract interface call ", staticInv);
                if (op is IPropertyReferenceOperation { ConstrainedToType: { } staticPropConstrained, Property: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticProp }
                    && MentionsTypeParameter(staticPropConstrained))
                    return new SharingReason("static abstract interface call ", staticProp);
                if (op is IMethodReferenceOperation { ConstrainedToType: { } staticRefConstrained, Method: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticRef }
                    && MentionsTypeParameter(staticRefConstrained))
                    return new SharingReason("static abstract interface method reference ", staticRef);
                if (op is IBinaryOperation { ConstrainedToType: { } staticBinConstrained, OperatorMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticBin }
                    && MentionsTypeParameter(staticBinConstrained))
                    return new SharingReason("static abstract interface call ", staticBin);
                if (op is IUnaryOperation { ConstrainedToType: { } staticUnConstrained, OperatorMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticUn }
                    && MentionsTypeParameter(staticUnConstrained))
                    return new SharingReason("static abstract interface call ", staticUn);
                if (op is IConversionOperation { ConstrainedToType: { } staticConvConstrained, OperatorMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticConv }
                    && MentionsTypeParameter(staticConvConstrained))
                    return new SharingReason("static abstract interface call ", staticConv);
                if (op is IIncrementOrDecrementOperation { ConstrainedToType: { } staticIncConstrained, OperatorMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticInc }
                    && MentionsTypeParameter(staticIncConstrained))
                    return new SharingReason("static abstract interface call ", staticInc);
                if (op is ICompoundAssignmentOperation { ConstrainedToType: { } staticCompConstrained, OperatorMethod: { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface } staticComp }
                    && MentionsTypeParameter(staticCompConstrained))
                    return new SharingReason("static abstract interface call ", staticComp);
                if (op is IInvocationOperation { TargetMethod: { ContainingType.TypeKind: TypeKind.Interface } invokedMethod, Instance: { } typed }
                    && Receiver(typed).Type is ITypeParameterSymbol constrainedOn && ConstrainedThroughOtherParameter(constrainedOn, invokedMethod))
                    return new SharingReason("constrained call on a type parameter through ", invokedMethod.ContainingType);
                if (op is IPropertyReferenceOperation { Property.ContainingType: { TypeKind: TypeKind.Interface } propertyInterface, Instance: { } typedProperty }
                    && Receiver(typedProperty).Type is ITypeParameterSymbol propertyOn && ConstrainedThroughOtherParameter(propertyOn, (ITypeSymbol)propertyInterface))
                    return new SharingReason("constrained call on a type parameter through ", propertyInterface);
                if (hasTypeofOverT && op is IInvocationOperation exactConsumer
                    && (RequiresExactTypeOf(exactConsumer.TargetMethod) || RequiresExactTypeOf(Redirected(exactConsumer.TargetMethod))))
                    return new SharingReason("exact typeof consumer ", exactConsumer.TargetMethod);
                if (op.Type?.TypeKind == TypeKind.Dynamic
                    || op.Kind is OperationKind.DynamicInvocation or OperationKind.DynamicMemberReference or OperationKind.DynamicObjectCreation
                        or OperationKind.DynamicIndexerAccess) return "dynamic operation";
                switch (op)
                {
                    case ITypeOfOperation t when MentionsTypeParameter(t.TypeOperand):
                        if (MentionsPointer(t.TypeOperand)) return new SharingReason("pointer type ", t.TypeOperand);
                        if (WithoutCanonicalForm(t.TypeOperand) is { } badTypeof) return new SharingReason("uses ", badTypeof, " (no canonical form)");
                        break;
                    case IArrayCreationOperation arrCreate when arrCreate.Type is { } arrType && MentionsTypeParameter(arrType) && MentionsPointer(arrType):
                        return new SharingReason("pointer array ", arrType);
                    case ITypeParameterObjectCreationOperation: return "new T()";
                    case IAddressOfOperation { Reference: IMethodReferenceOperation addrMethod } when CallsDependent(addrMethod.Method):
                        return new SharingReason("address of ", addrMethod.Method);
                    case IFunctionPointerInvocationOperation fp when fp.Target.Type is { } fpType && MentionsTypeParameter(fpType):
                        return "function pointer over T";
                    case IEventReferenceOperation { Event.IsStatic: true } ev when MentionsTypeParameter(ev.Event.ContainingType):
                        return new SharingReason("static event ", ev.Event);
                    case ITupleBinaryOperation tb when (tb.LeftOperand.Type is { } lt && MentionsTypeParameter(lt))
                        || (tb.RightOperand.Type is { } rt && MentionsTypeParameter(rt)):
                        return "tuple comparison over T";
                    case IInvocationOperation copy when IsCheckedArrayCopy(copy.TargetMethod):
                        if (copy.TargetMethod.Name != "SetValue")
                        {
                            var (srcOp, dstOp) = ArrayCopyOperands(copy);
                            if ((srcOp?.Type is IArrayTypeSymbol sa && MentionsTypeParameter(sa) && (sa.Rank != 1 || !CanCanonicalizeArrayElement(sa.ElementType)))
                                || (dstOp?.Type is IArrayTypeSymbol da && MentionsTypeParameter(da) && (da.Rank != 1 || !CanCanonicalizeArrayElement(da.ElementType))))
                                return "array copy";
                            var srcVt = srcOp?.Type is IArrayTypeSymbol { Rank: 1 } sva && sva.ElementType.IsValueType && MentionsTypeParameter(sva.ElementType);
                            var dstVt = dstOp?.Type is IArrayTypeSymbol { Rank: 1 } dva && dva.ElementType.IsValueType && MentionsTypeParameter(dva.ElementType);
                            if ((srcVt || dstVt) && (srcOp?.Type is not IArrayTypeSymbol { Rank: 1 } sArr || dstOp?.Type is not IArrayTypeSymbol { Rank: 1 } dArr
                                || !SymbolEqualityComparer.Default.Equals(sArr.ElementType, dArr.ElementType)))
                                return "array copy";
                        }
                        break;
                    case IInvocationOperation clone when clone.TargetMethod is { Name: "Clone", ContainingType.SpecialType: SpecialType.System_Array }
                        && clone.Instance?.Type is IArrayTypeSymbol arrClone && MentionsTypeParameter(arrClone):
                        if (arrClone.Rank != 1 || !CanCanonicalizeArrayElement(arrClone.ElementType)) return "array clone";
                        break;
                    case IFieldReferenceOperation { Field.IsStatic: true } f when MentionsTypeParameter(f.Field.ContainingType):
                        if (StaticFieldExactReason(f.Field) is { } sfReason) return sfReason;
                        break;
                    case IInvocationOperation rcc when rcc.TargetMethod is { Name: "RunClassConstructor", IsStatic: true, ContainingType: { Name: "RuntimeHelpers", ContainingNamespace.Name: "CompilerServices" } }
                        && rcc.Arguments.Length == 1:
                        if (rcc.Arguments[0].Value is IPropertyReferenceOperation { Property.Name: "TypeHandle", Instance: ITypeOfOperation rccType }
                            && MentionsTypeParameter(rccType.TypeOperand)
                            && (rccType.TypeOperand is not INamedTypeSymbol rccNamed || !HasCanonicalFormOverParameters(rccNamed)))
                            return "RunClassConstructor over T";
                        break;
                    case IObjectCreationOperation { Type: INamedTypeSymbol created } when MentionsTypeParameter(created) && created.TypeKind == TypeKind.Class && HasFinalizer(created):
                        return new SharingReason("finalizable ", created);
                    case IAnonymousObjectCreationOperation when op.Type is { } t && MentionsTypeParameter(t): return "anonymous type over T";
                    case ITupleOperation when op.Type is { } t && MentionsTypeParameter(t)
                        && !(t is INamedTypeSymbol tn && IsCanonicalizableStruct(tn) && HasCanonicalFormOverParameters(tn)): return "tuple over T";
                    case IInvocationOperation inv when inv.Instance is { } inst && Receiver(inst).Type is { IsValueType: true } recvType
                        && recvType is not ITypeParameterSymbol
                        && ((MentionsTypeParameter(recvType)
                            && (inv.TargetMethod.ContainingType.TypeKind == TypeKind.Interface
                                || inv.TargetMethod.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType))
                            || (inv.TargetMethod.ContainingType.TypeKind == TypeKind.Interface && inv.TargetMethod.IsGenericMethod && CallsDependent(inv.TargetMethod))):
                        return new SharingReason("constrained call on ", recvType);
                    case IPropertyReferenceOperation prop when prop.Instance is { } pinst && Receiver(pinst).Type is { IsValueType: true } precv
                        && precv is not ITypeParameterSymbol && MentionsTypeParameter(precv)
                        && prop.Property.ContainingType.TypeKind == TypeKind.Interface:
                        return new SharingReason("constrained call on ", precv);
                    case ICatchClauseOperation c when c.Filter is not null: return "an exception filter";
                    case ICatchClauseOperation c when !CanShareCatchType(c.ExceptionType): return "catch over T";
                    case IConversionOperation c when c.Type is { } to && c.Operand.Type is { } from && (MentionsTypeParameter(to) || MentionsTypeParameter(from)):
                        if (c.OperatorMethod is not null && !IsShareableIntrinsic(c.OperatorMethod)) return "user-defined conversion over T";
                        if ((to.IsValueType && to is not ITypeParameterSymbol) != (from.IsValueType && from is not ITypeParameterSymbol))
                        {
                            var vt = to.IsValueType && to is not ITypeParameterSymbol ? to : from;
                            if (MentionsTypeParameter(vt) && !CanShareValueTypeBox(vt)) return "boxing of a value type over T";
                        }
                        if (to is not ITypeParameterSymbol && to.IsReferenceType && !IsPlainReference(to)) return new SharingReason("cast to ", to);
                        break;
                    case IIsTypeOperation i when MentionsTypeParameter(i.TypeOperand) && i.TypeOperand is not ITypeParameterSymbol
                        && (i.TypeOperand.IsValueType ? !CanShareValueTypeBox(i.TypeOperand) : !IsPlainReference(i.TypeOperand)):
                        return new SharingReason("type test against ", i.TypeOperand);
                    case IPatternOperation p when p.NarrowedType is { } narrowed && MentionsTypeParameter(narrowed) && narrowed is not ITypeParameterSymbol
                        && (narrowed.IsValueType ? !CanShareValueTypeBox(narrowed) : !IsPlainReference(narrowed)) && !SymbolEqualityComparer.Default.Equals(narrowed, p.InputType):
                        return new SharingReason("pattern over ", narrowed);
                    // Step 3b-2: foreach over IEnumerable<T> (or sub-interfaces / arrays / IEnumerable) dispatches through interfaces or array loop lowering.
                    case IForEachLoopOperation f when InterfaceEnumerableOf(f) is not null || IsArrayLoop(f) || IsNonGenericInterfaceLoop(f):
                        break;
                    case IForEachLoopOperation or IUsingOperation or IUsingDeclarationOperation or IAwaitOperation or IInterpolatedStringOperation or IRangeOperation
                        or IDeconstructionAssignmentOperation or IWithOperation or ICollectionExpressionOperation or ISpreadOperation or IEventAssignmentOperation
                        when op.DescendantsAndSelf().Any(o => o.Type is { } t && MentionsTypeParameter(t)):
                        return op.Kind + " over T in a source body";
                }
            }
        }
        return null;
    }

    /// <summary>IEnumerable&lt;X&gt;.GetEnumerator of an interface enumeration: its return type is IEnumerator&lt;X&gt;.</summary>
    private static IMethodSymbol EnumeratorOf(INamedTypeSymbol enumerable) =>
        enumerable.GetMembers("GetEnumerator").OfType<IMethodSymbol>().First(m => m.Parameters.IsEmpty);

    private INamedTypeSymbol? InterfaceEnumerableOf(IForEachLoopOperation loop)
    {
        if (loop is not { IsAsynchronous: false, LoopControlVariable: IVariableDeclaratorOperation { Symbol: { RefKind: RefKind.None } variable } })
            return null;
        if (loop.Collection.Type is not INamedTypeSymbol { TypeKind: TypeKind.Interface } itf)
            return null;
        var enumerable = itf is { IsGenericType: true, OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T }
            ? itf
            : itf.AllInterfaces.FirstOrDefault(i => i is { IsGenericType: true, OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T });
        if (enumerable is null) return null;
        return SymbolEqualityComparer.Default.Equals(enumerable.TypeArguments[0], variable.Type)
            && HasCanonicalFormOverParameters(enumerable)
            ? enumerable
            : null;
    }

    private bool IsArrayLoop(IForEachLoopOperation loop) =>
        loop is { IsAsynchronous: false, LoopControlVariable: IVariableDeclaratorOperation { Symbol: { RefKind: RefKind.None } variable } }
        && Receiver(loop.Collection).Type is IArrayTypeSymbol { Rank: 1 } array
        && SymbolEqualityComparer.Default.Equals(array.ElementType, variable.Type)
        && CanCanonicalizeArrayElement(array.ElementType);

    private bool IsNonGenericInterfaceLoop(IForEachLoopOperation loop) =>
        loop is { IsAsynchronous: false, LoopControlVariable: IVariableDeclaratorOperation { Symbol: { RefKind: RefKind.None } variable } }
        && variable.Type.SpecialType == SpecialType.System_Object
        && loop.Collection.Type is INamedTypeSymbol { TypeKind: TypeKind.Interface, IsGenericType: false } itf
        && (itf.SpecialType == SpecialType.System_Collections_IEnumerable
            || itf.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable))
        && !(Receiver(loop.Collection).Type is IArrayTypeSymbol { ElementType: { IsValueType: true } el } && el is not ITypeParameterSymbol && MentionsTypeParameter(el) && !CanShareValueTypeBox(el));

    // (types served from the framework's IL are named as their real types: the slice's namespaces carry a prefix, Frontend.UpstreamSlice)
    private static string MetadataNameOf(INamedTypeSymbol type) =>
        (type.ContainingNamespace is { IsGlobalNamespace: false } ns ? Frontend.UpstreamSlice.RealNamespace(ns.ToDisplayString()) + "." : "") + type.MetadataName;

    private static bool FeedsDelegateCreation(List<IlStep> steps, int ldftnIndex)
    {
        for (var j = ldftnIndex + 1; j < steps.Count; j++)
        {
            if (steps[j].OpCode == ILOpCode.Nop) continue;
            return steps[j].OpCode == ILOpCode.Newobj && steps[j].Symbol is IMethodSymbol { ContainingType.TypeKind: TypeKind.Delegate };
        }
        return false;
    }

    /// <summary>
    /// MethodBase.GetCurrentMethod() reports the method it is called from, exactly (`Holder`1[System.String].Get`); a shared body would report
    /// its canonical form, so a method that calls it stays exact (ADR 0026: __Canon is never observable).
    /// </summary>
    private static bool IsMethodObserver(IMethodSymbol method) =>
        method is { Name: "GetCurrentMethod", ContainingType: { Name: "MethodBase", ContainingNamespace: { Name: "Reflection", ContainingNamespace.Name: "System" } } };

    // Frames: StackFrame and StackTrace objects are not supported by csharpc (their constructors throw NotSupportedException), so no
    // program can read a frame's method; whoever implements them must report a shared frame's exact instantiation (or, as .NET does, the
    // definition's). Delegates: Delegate.Method answers from the function a delegate holds, and a delegate to a shared method holds an
    // exact entry of its own (ModuleCodeGen.DelegateEntry).
    /// <summary>The methods a definition's body calls (dependentOnly: only those of type-parameter-dependent types or with dependent type arguments).</summary>
    private readonly record struct CallSite(IMethodSymbol Method, bool IsVirtual, bool IsDelegateRef);

    private List<IMethodSymbol> Calls(IMethodSymbol definition, bool dependentOnly) =>
        CallSites(definition, dependentOnly).ConvertAll(c => c.Method);

    private List<CallSite> CallSites(IMethodSymbol definition, bool dependentOnly)
    {
        var callees = new List<CallSite>();
        void Add(IMethodSymbol? m, bool isVirtual, bool isDelegateRef)
        {
            if (m is not null && (!dependentOnly || CallsDependent(m))) callees.Add(new CallSite(m, isVirtual, isDelegateRef));
        }
        if (IlCodeOf(definition) is { } code)
        {
            foreach (var (op, symbol) in code.Steps)
                if (symbol is IMethodSymbol m)
                    switch (op)
                    {
                        case ILOpCode.Call: Add(m, isVirtual: false, isDelegateRef: false); break;
                        case ILOpCode.Callvirt: Add(m, isVirtual: true, isDelegateRef: false); break;
                        case ILOpCode.Newobj: Add(m, isVirtual: false, isDelegateRef: false); break;
                        case ILOpCode.Ldftn: Add(m, isVirtual: false, isDelegateRef: true); break;
                        case ILOpCode.Ldvirtftn: Add(m, isVirtual: true, isDelegateRef: true); break;
                    }
        }
        else if (SourceOf(definition) is { } operations)
        {
            foreach (var op in operations.SelectMany(o => o.DescendantsAndSelf()))
            {
                switch (op)
                {
                    case IInvocationOperation inv:
                        Add(inv.TargetMethod, inv.IsVirtual && inv.Instance?.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax, isDelegateRef: false);
                        break;
                    case IObjectCreationOperation { Constructor: { } ctor }:
                        Add(ctor, isVirtual: false, isDelegateRef: false);
                        break;
                    case IPropertyReferenceOperation propRef:
                        var propVirtual = !propRef.Property.IsStatic && propRef.Instance?.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax;
                        Add(propRef.Property.GetMethod, propVirtual, isDelegateRef: false);
                        Add(propRef.Property.SetMethod, propVirtual, isDelegateRef: false);
                        break;
                    case IMethodReferenceOperation r:
                        Add(r.Method, r.IsVirtual, isDelegateRef: true);
                        break;
                    case IBinaryOperation { OperatorMethod: { } opMethod }: Add(opMethod, isVirtual: false, isDelegateRef: false); break;
                    case IUnaryOperation { OperatorMethod: { } opMethod }: Add(opMethod, isVirtual: false, isDelegateRef: false); break;
                    case ICompoundAssignmentOperation { OperatorMethod: { } opMethod }: Add(opMethod, isVirtual: false, isDelegateRef: false); break;
                    case IIncrementOrDecrementOperation { OperatorMethod: { } opMethod }: Add(opMethod, isVirtual: false, isDelegateRef: false); break;
                }
            }
        }
        return callees;
    }

    private static bool CallsDependent(IMethodSymbol method) =>
        method.TypeArguments.Any(MentionsTypeParameter) || (method.ContainingType is { } owner && MentionsTypeParameter(owner));
}
