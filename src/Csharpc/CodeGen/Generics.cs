using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Generics are compiled by monomorphization (like Rust and C++ templates): every distinct
/// instantiation (Box&lt;int&gt;, Box&lt;string&gt;, Max&lt;double&gt;) becomes its own LLVM function / layout /
/// method table. Roslyn only gives us the CFG of the generic *definition*, whose types mention
/// type parameters, so lowering an instantiation applies a <see cref="TypeSubstitution"/> to every
/// type and symbol it reads (docs/03-lowering.md#generics-monomorphization).
/// </summary>
public sealed class TypeSubstitution
{
    private readonly Dictionary<ITypeParameterSymbol, ITypeSymbol> _map = new(SymbolEqualityComparer.Default);
    private readonly Compilation _compilation;
    private Dictionary<ITypeSymbol, ITypeSymbol>? _typeCache;
    private Dictionary<IMethodSymbol, IMethodSymbol>? _methodCache;
    private Dictionary<IFieldSymbol, IFieldSymbol>? _fieldCache;
    private Dictionary<IPropertySymbol, IPropertySymbol>? _propertyCache;

    private TypeSubstitution(Compilation compilation) => _compilation = compilation;

    public static readonly TypeSubstitution Identity = new(null!);

    public bool IsIdentity => _map.Count == 0;

    /// <summary>Type parameter -> argument map for a constructed method (its own and all containing types' arguments).</summary>
    public static TypeSubstitution For(IMethodSymbol? method, Compilation compilation)
    {
        if (method is null || !IsGenericContext(method)) return Identity;
        var s = new TypeSubstitution(compilation);
        if (method.IsGenericMethod)
            Add(s, method.OriginalDefinition.TypeParameters, method.TypeArguments);
        for (var t = method.ContainingType; t is not null; t = t.ContainingType)
            if (t.IsGenericType)
                Add(s, t.OriginalDefinition.TypeParameters, t.TypeArguments);
        return s._map.Count == 0 ? Identity : s;
    }

    /// <summary>Type parameter -> argument map for a constructed type (its own and its containing types' arguments).</summary>
    public static TypeSubstitution ForType(INamedTypeSymbol? type, Compilation compilation)
    {
        if (type is null || !IsGenericContext(type)) return Identity;
        var s = new TypeSubstitution(compilation);
        for (var t = type; t is not null; t = t.ContainingType)
            if (t.IsGenericType)
                Add(s, t.OriginalDefinition.TypeParameters, t.TypeArguments);
        return s._map.Count == 0 ? Identity : s;
    }

    private static void Add(TypeSubstitution s, IReadOnlyList<ITypeParameterSymbol> parameters, IReadOnlyList<ITypeSymbol> arguments)
    {
        for (var i = 0; i < parameters.Count; i++)
            if (!SymbolEqualityComparer.Default.Equals(parameters[i], arguments[i]))
                s._map[parameters[i]] = arguments[i];
    }

    /// <summary>
    /// The bindings a lambda or local function can see: those of the type parameters of the methods and types around its
    /// declaration. A static local function declared in Main and called from a lambda inside a generic local function does
    /// not vary with that function's T, and its body is lowered only once, by Main (#257).
    /// </summary>
    public TypeSubstitution ForNested(IMethodSymbol nested)
    {
        if (IsIdentity) return this;
        var scopes = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var scope = nested.OriginalDefinition.ContainingSymbol; scope is not null; scope = scope.ContainingSymbol)
            scopes.Add(scope.OriginalDefinition);
        var s = new TypeSubstitution(_compilation);
        foreach (var (k, v) in _map)
            if (k.ContainingSymbol is { } owner && scopes.Contains(owner.OriginalDefinition)) s._map[k] = v;
        return s._map.Count == _map.Count ? this : s._map.Count == 0 ? Identity : s;
    }

    /// <summary>This substitution extended with more bindings (e.g. a generic local function's own type parameters).</summary>
    public TypeSubstitution With(IReadOnlyList<ITypeParameterSymbol> parameters, IReadOnlyList<ITypeSymbol> arguments, Compilation compilation)
    {
        var s = new TypeSubstitution(compilation);
        foreach (var (k, v) in _map) s._map[k] = v;
        Add(s, parameters, arguments);
        return s._map.Count == 0 ? Identity : s;
    }

    public string Key => string.Join(",", _map.Select(kv => kv.Key.Name + "=" + kv.Value.ToDisplayString()));

    public ITypeSymbol Apply(ITypeSymbol type)
    {
        if (IsIdentity) return type;
        if (_typeCache is not null && _typeCache.TryGetValue(type, out var cached)) return cached;
        ITypeSymbol result;
        switch (type)
        {
            case ITypeParameterSymbol tp:
                result = _map.TryGetValue(tp, out var arg) ? arg : _map.TryGetValue((ITypeParameterSymbol)tp.OriginalDefinition, out arg) ? arg : tp;
                break;
            case IArrayTypeSymbol array:
            {
                var element = Apply(array.ElementType);
                result = SymbolEqualityComparer.Default.Equals(element, array.ElementType)
                    ? array
                    : _compilation.CreateArrayTypeSymbol(element, array.Rank);
                break;
            }
            case IPointerTypeSymbol pointer:
            {
                var pointed = Apply(pointer.PointedAtType);
                result = SymbolEqualityComparer.Default.Equals(pointed, pointer.PointedAtType)
                    ? pointer
                    : _compilation.CreatePointerTypeSymbol(pointed);
                break;
            }
            case IFunctionPointerTypeSymbol fp:
                result = RewriteFunctionPointer(_compilation, fp, Apply);
                break;
            case INamedTypeSymbol named when named.IsGenericType || named.ContainingType is not null:
            {
                var container = named.ContainingType is { } ct ? (INamedTypeSymbol)Apply(ct) : null;
                var containerChanged = container is not null && !SymbolEqualityComparer.Default.Equals(container, named.ContainingType);
                var typeArgs = named.TypeArguments;
                ITypeSymbol[]? newArgs = null;
                for (var i = 0; i < typeArgs.Length; i++)
                {
                    var orig = typeArgs[i];
                    var applied = Apply(orig);
                    if (newArgs is not null) newArgs[i] = applied;
                    else if (!SymbolEqualityComparer.Default.Equals(applied, orig))
                    {
                        newArgs = new ITypeSymbol[typeArgs.Length];
                        for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                        newArgs[i] = applied;
                    }
                }
                if (!containerChanged && newArgs is null) { result = named; break; }
                var definition = containerChanged
                    ? container!.GetTypeMembers(named.Name, named.Arity).First()
                    : named.ConstructedFrom;
                result = typeArgs.Length > 0 ? definition.Construct(newArgs ?? [.. typeArgs]) : definition;
                break;
            }
            default:
                result = type;
                break;
        }
        (_typeCache ??= new(ReferenceEqualityComparer.Instance))[type] = result;
        return result;
    }

    public IMethodSymbol Apply(IMethodSymbol method)
    {
        if (IsIdentity) return method;
        if (_methodCache is not null && _methodCache.TryGetValue(method, out var cached)) return cached;
        var result = method;
        if (method.ContainingType is { } ct && Apply(ct) is INamedTypeSymbol newType && !SymbolEqualityComparer.Default.Equals(newType, ct))
        {
            var definition = method.OriginalDefinition;
            foreach (var member in newType.GetMembers(method.Name))
                if (member is IMethodSymbol m && SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definition))
                {
                    result = m;
                    break;
                }
        }
        if (method.IsGenericMethod)
        {
            var typeArgs = method.TypeArguments;
            ITypeSymbol[]? newArgs = null;
            for (var i = 0; i < typeArgs.Length; i++)
            {
                var orig = typeArgs[i];
                var applied = Apply(orig);
                if (newArgs is not null) newArgs[i] = applied;
                else if (!SymbolEqualityComparer.Default.Equals(applied, orig))
                {
                    newArgs = new ITypeSymbol[typeArgs.Length];
                    for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                    newArgs[i] = applied;
                }
            }
            if (!ReferenceEquals(result, method) || newArgs is not null)
                result = result.ConstructedFrom.Construct(newArgs ?? [.. typeArgs]);
        }
        (_methodCache ??= new(ReferenceEqualityComparer.Instance))[method] = result;
        return result;
    }

    public IFieldSymbol Apply(IFieldSymbol field)
    {
        if (IsIdentity) return field;
        if (_fieldCache is not null && _fieldCache.TryGetValue(field, out var cached)) return cached;
        IFieldSymbol result = field;
        if (field.ContainingType is { } ct && Apply(ct) is INamedTypeSymbol newType
            && !SymbolEqualityComparer.Default.Equals(newType, ct))
        {
            if (ct.IsTupleType)
            {
                // Named tuple elements (`t.Value`) alias ValueTuple's ItemN fields; substitution may drop the names.
                var item = (field.CorrespondingTupleField ?? field).Name;
                result = newType.GetMembers(item).OfType<IFieldSymbol>().FirstOrDefault()
                    ?? newType.GetMembers(field.Name).OfType<IFieldSymbol>().First();
            }
            else
            {
                var definition = field.OriginalDefinition;
                foreach (var member in newType.GetMembers(field.Name))
                    if (member is IFieldSymbol f && SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, definition))
                    {
                        result = f;
                        break;
                    }
            }
        }
        (_fieldCache ??= new(ReferenceEqualityComparer.Instance))[field] = result;
        return result;
    }

    public IPropertySymbol Apply(IPropertySymbol property)
    {
        if (IsIdentity) return property;
        if (_propertyCache is not null && _propertyCache.TryGetValue(property, out var cached)) return cached;
        IPropertySymbol result = property;
        if (property.ContainingType is { } ct && Apply(ct) is INamedTypeSymbol newType
            && !SymbolEqualityComparer.Default.Equals(newType, ct))
        {
            var definition = property.OriginalDefinition;
            foreach (var member in newType.GetMembers(property.Name))
                if (member is IPropertySymbol p && SymbolEqualityComparer.Default.Equals(p.OriginalDefinition, definition))
                {
                    result = p;
                    break;
                }
        }
        (_propertyCache ??= new(ReferenceEqualityComparer.Instance))[property] = result;
        return result;
    }

    /// <summary>
    /// Tuple element names are not part of a type's runtime identity (`List<(int a, int b)>` and
    /// `List<(int, int)>` are the same type), but Roslyn's symbol equality distinguishes them. Caches
    /// keyed by type identity (layouts, method tables) canonicalize through this first.
    /// </summary>
    public static ITypeSymbol EraseTupleNames(ITypeSymbol type, Compilation compilation)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
            {
                var element = EraseTupleNames(array.ElementType, compilation);
                return ReferenceEquals(element, array.ElementType) ? array : compilation.CreateArrayTypeSymbol(element, array.Rank);
            }
            case IPointerTypeSymbol pointer:
            {
                var pointed = EraseTupleNames(pointer.PointedAtType, compilation);
                return ReferenceEquals(pointed, pointer.PointedAtType) ? pointer : compilation.CreatePointerTypeSymbol(pointed);
            }
            case IFunctionPointerTypeSymbol fp:
                return RewriteFunctionPointer(compilation, fp, t => EraseTupleNames(t, compilation));
            case INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } underlying } when !ReferenceEquals(underlying, type):
                return EraseTupleNames(underlying, compilation);
            case INamedTypeSymbol { IsGenericType: true } named when named.ContainingType is null || !named.ContainingType.IsGenericType:
            {
                var typeArgs = named.TypeArguments;
                ITypeSymbol[]? newArgs = null;
                for (var i = 0; i < typeArgs.Length; i++)
                {
                    var orig = typeArgs[i];
                    var erased = EraseTupleNames(orig, compilation);
                    if (newArgs is not null) newArgs[i] = erased;
                    else if (!ReferenceEquals(erased, orig))
                    {
                        newArgs = new ITypeSymbol[typeArgs.Length];
                        for (var j = 0; j < i; j++) newArgs[j] = typeArgs[j];
                        newArgs[i] = erased;
                    }
                }
                return newArgs is not null ? named.ConstructedFrom.Construct(newArgs) : named;
            }
            // A type nested in a generic one (ImmutableArray<(int a, int b)>.Enumerator): the names live in the
            // container's arguments, so erase the container and take the same member of the erased one —
            // otherwise the two spellings get distinct struct layouts and values of one can't flow into the other.
            case INamedTypeSymbol { ContainingType.IsGenericType: true } nested:
            {
                var container = EraseTupleNames(nested.ContainingType, compilation);
                var typeArgs = nested.TypeArguments;
                ITypeSymbol[]? newOwn = null;
                for (var i = 0; i < typeArgs.Length; i++)
                {
                    var orig = typeArgs[i];
                    var erased = EraseTupleNames(orig, compilation);
                    if (newOwn is not null) newOwn[i] = erased;
                    else if (!ReferenceEquals(erased, orig))
                    {
                        newOwn = new ITypeSymbol[typeArgs.Length];
                        for (var j = 0; j < i; j++) newOwn[j] = typeArgs[j];
                        newOwn[i] = erased;
                    }
                }
                if (ReferenceEquals(container, nested.ContainingType) && newOwn is null) return nested;
                var member = container.GetTypeMembers(nested.Name, nested.Arity).FirstOrDefault();
                if (member is null) return nested;
                return nested.Arity == 0 ? member : member.Construct(newOwn ?? [.. typeArgs]);
            }
            default:
                return type;
        }
    }

    public static INamedTypeSymbol EraseTupleNames(INamedTypeSymbol type, Compilation compilation) =>
        EraseTupleNames((ITypeSymbol)type, compilation) as INamedTypeSymbol ?? type;

    /// <summary>Rewrites a function pointer's return and parameter types while preserving ref kinds and calling conventions.</summary>
    internal static ITypeSymbol RewriteFunctionPointer(Compilation compilation, IFunctionPointerTypeSymbol fp, Func<ITypeSymbol, ITypeSymbol> map)
    {
        var sig = fp.Signature;
        var ret = map(sig.ReturnType);
        var changed = !SymbolEqualityComparer.Default.Equals(ret, sig.ReturnType);
        var ps = sig.Parameters;
        var paramTypes = new ITypeSymbol[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            var orig = ps[i].Type;
            var mapped = map(orig);
            paramTypes[i] = mapped;
            if (!SymbolEqualityComparer.Default.Equals(mapped, orig)) changed = true;
        }
        return !changed ? fp : compilation.CreateFunctionPointerTypeSymbol(
            ret, sig.RefKind, [.. paramTypes], [.. ps.Select(p => p.RefKind)],
            sig.CallingConvention, sig.UnmanagedCallingConventionTypes);
    }

    /// <summary>True if any type parameter remains (an open instantiation we can't compile).</summary>
    public static bool IsOpen(ITypeSymbol type)
    {
        switch (type)
        {
            case ITypeParameterSymbol:
                return true;
            case IArrayTypeSymbol a:
                return IsOpen(a.ElementType);
            case IPointerTypeSymbol p:
                return IsOpen(p.PointedAtType);
            case IFunctionPointerTypeSymbol fp:
                if (IsOpen(fp.Signature.ReturnType)) return true;
                foreach (var p in fp.Signature.Parameters) if (IsOpen(p.Type)) return true;
                return false;
            case INamedTypeSymbol n:
                foreach (var a in n.TypeArguments) if (IsOpen(a)) return true;
                return n.ContainingType is { } c && IsOpen(c);
            default:
                return false;
        }
    }

    public static bool IsOpen(IMethodSymbol method)
    {
        foreach (var a in method.TypeArguments) if (IsOpen(a)) return true;
        return method.ContainingType is { } c && IsOpen(c);
    }

    /// <summary>Methods whose code depends on type arguments (generic method, or member of a generic type).</summary>
    public static bool IsGenericContext(IMethodSymbol method) =>
        method.IsGenericMethod || (method.ContainingType is { } t && IsGenericContext(t));

    public static bool IsGenericContext(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.ContainingType)
            if (t.IsGenericType) return true;
        return false;
    }
}

public sealed partial class FunctionCodeGen
{
    private readonly TypeSubstitution _subst = TypeSubstitution.Identity;

    internal TypeSubstitution Substitution => _subst;

    // Every symbol codegen reads goes through substitution (generics) and then the corelib redirect
    // (library type/member -> its C# shadow implementation, CoreLib.cs).
    internal ITypeSymbol S(ITypeSymbol type) => _m.CoreLib.Map(_subst.Apply(type));
    internal IMethodSymbol S(IMethodSymbol method) => _m.CoreLib.Map(_subst.Apply(method));
    internal IFieldSymbol S(IFieldSymbol field) => _m.CoreLib.Map(_subst.Apply(field));
    internal IPropertySymbol S(IPropertySymbol property) => _m.CoreLib.Map(_subst.Apply(property));

    /// <summary>The (substituted, corelib-redirected) static type of an operation.</summary>
    internal ITypeSymbol? TypeOf(IOperation? op) => op?.Type is { } t ? _m.CoreLib.Map(_subst.Apply(t)) : null;
}
