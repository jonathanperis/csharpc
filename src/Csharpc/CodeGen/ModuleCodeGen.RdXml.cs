using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// NativeAOT runtime directives (--rdxml, MSBuild RdXmlFile): `&lt;Directives&gt;&lt;Application&gt;&lt;Assembly Name="A"&gt;&lt;Type Name="N"
/// Dynamic="Required All"&gt;&lt;Method Name="M"&gt;&lt;GenericArgument Name="T, A"/&gt;...` roots the named types (with the requested member
/// visibility, as ILCompiler's RdXmlRootProvider does), generic instantiations and generic method instantiations.
///
/// A rooted generic instantiation is also a template, as in NativeAOT, where its canonical code serves every instantiation of the
/// same shape that the program makes at run time (`List&lt;object&gt;` serves `typeof(List&lt;&gt;).MakeGenericType(typeof(My))`). csharpc
/// compiles closed-world (ADR 0006): the MakeGenericType closure (ModuleCodeGen.MakeGeneric.cs) compiles the instantiations a call
/// site can receive, and one with a template's shape gets the template's directives — its members are kept for reflection and it
/// can be constructed — even over a framework definition the closure otherwise leaves to the framework's own code.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int DamPublicDescriptorMembers = DamPublicConstructors | DamPublicMethods | DamPublicProperties
        | DamPublicFields | DamPublicEvents | DamPublicNestedTypes;

    /// <summary>Runtime directive files (--rdxml / MSBuild RdXmlFile).</summary>
    public IReadOnlyList<string> RdXmlFiles { get; init; } = [];

    /// <summary>The shapes (definition and canonical arguments: <see cref="RdXmlShape"/>) of rooted generic instantiations and their DAM masks.</summary>
    private readonly Dictionary<string, int> _rdXmlTemplates = new(StringComparer.Ordinal);
    private readonly HashSet<INamedTypeSymbol> _rdXmlTemplateDefinitions = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, int> _rdXmlTemplateKindsCache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, int> _rdXmlTemplateInstances = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, int> _rdXmlRootedTypes = new(SymbolEqualityComparer.Default);

    private void ApplyRdXml()
    {
        foreach (var path in RdXmlFiles)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (XmlException ex) { throw new CompileError("CSLLVM0011", $"--rdxml '{path}': invalid XML: {ex.Message}", null); }
            if (doc.Root is not { Name.LocalName: "Directives" } root)
                throw new CompileError("CSLLVM0011", $"--rdxml '{path}': the root element must be <Directives>", null);
            foreach (var group in root.Elements())
                if (group.Name.LocalName is "Application" or "Library")
                    foreach (var element in group.Elements())
                        ApplyRdXmlElement(element, assembly: null, ns: null, path);
        }
    }

    private void ApplyRdXmlElement(XElement element, string? assembly, string? ns, string path)
    {
        switch (element.Name.LocalName)
        {
            case "Assembly":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                if (string.IsNullOrEmpty(name)) throw new CompileError("CSLLVM0011", $"--rdxml '{path}': <Assembly> without a Name", null);
                if (RdXmlDynamic(element, path) is { } kinds)
                    foreach (var asm in ResolveDescriptorAssemblies(name))
                        foreach (var type in AllNamespaceTypes(asm.GlobalNamespace))
                            if (!type.MetadataName.StartsWith('<') && TypeBelongsToDescriptorAssembly(type, asm, name))
                                RootRdXmlType(MapDescriptorType(type), kinds);
                foreach (var child in element.Elements()) ApplyRdXmlElement(child, name, ns: null, path);
                break;
            }
            case "Namespace":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                var fullNs = string.IsNullOrEmpty(ns) ? name : string.IsNullOrEmpty(name) ? ns : ns + "." + name;
                if (!string.IsNullOrEmpty(fullNs) && RdXmlDynamic(element, path) is { } kinds)
                    foreach (var asm in ResolveDescriptorAssemblies(assembly))
                        foreach (var type in AllNamespaceTypes(asm.GlobalNamespace))
                            if (type.ContainingNamespace.ToDisplayString() == fullNs && !type.MetadataName.StartsWith('<'))
                                RootRdXmlType(MapDescriptorType(type), kinds);
                foreach (var child in element.Elements()) ApplyRdXmlElement(child, assembly, fullNs, path);
                break;
            }
            case "Type":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                if (string.IsNullOrEmpty(name)) throw new CompileError("CSLLVM0011", $"--rdxml '{path}': <Type> without a Name", null);
                // Inside <Namespace Name="N">, a <Type Name="T"> may name N.T or an already-qualified type.
                var resolved = (!string.IsNullOrEmpty(ns) ? ResolveRdXmlTypeName(ns + "." + name, assembly) : null)
                    ?? ResolveRdXmlTypeName(name, assembly);
                // A type the program doesn't have is skipped, as ILCompiler skips a directive it can't resolve (with a warning).
                if (resolved is not INamedTypeSymbol type) break;
                if (RdXmlDynamic(element, path) is { } kinds) RootRdXmlType(type, kinds);
                foreach (var child in element.Elements())
                    if (child.Name.LocalName == "Method") ApplyRdXmlMethod(type, child, assembly, path);
                break;
            }
        }
    }

    /// <summary>The DAM member mask requested by Dynamic="..." (null when absent).</summary>
    private static int? RdXmlDynamic(XElement element, string path)
    {
        var dynamic = ((string?)element.Attribute("Dynamic"))?.Trim();
        if (dynamic is null) return null;
        return dynamic switch
        {
            "Required Public" => DamPublicDescriptorMembers,
            "Required All" or "Required PublicAndInternal" or "Required" => DamAllDescriptorMembers,
            _ => throw new CompileError("CSLLVM0011", $"--rdxml '{path}': Dynamic=\"{dynamic}\" is not supported by csharpc yet (supported: \"Required All\", \"Required Public\")", null),
        };
    }

    /// <summary>A rooted type: constructed, with the requested member visibility kept; a generic instantiation is a template too.</summary>
    private void RootRdXmlType(INamedTypeSymbol type, int kinds)
    {
        if (type.TypeKind == TypeKind.Error || kinds == 0) return;
        var real = RealType(type) as INamedTypeSymbol ?? type;
        _rdXmlRootedTypes.TryGetValue(real, out var seenKinds);
        var addedKinds = kinds & ~seenKinds;
        if (addedKinds == 0) return;
        _rdXmlRootedTypes[real] = seenKinds | addedKinds;

        if (type.IsGenericType && (type.IsUnboundGenericType || TypeSubstitution.IsOpen(type)))
        {
            // A generic definition: NativeAOT roots its canonical (__Canon) form, a template for every reference-type instantiation.
            var definition = real.OriginalDefinition;
            var chainCount = ChainTypeArguments(definition).Count;
            if (chainCount > 0)
            {
                var shape = RdXmlShape(definition, [.. Enumerable.Repeat<ITypeSymbol?>(null, chainCount)]);
                _rdXmlTemplates[shape] = _rdXmlTemplates.TryGetValue(shape, out var prev) ? prev | addedKinds : addedKinds;
                _rdXmlTemplateKindsCache.Clear();
                _rdXmlTemplateDefinitions.Add(definition);
            }
            MarkDynamicallyAccessed(definition, addedKinds, describeOpen: true);
            return;
        }
        if (type.IsGenericType)
        {
            var shape = RdXmlShapeOf(real);
            _rdXmlTemplates[shape] = _rdXmlTemplates.TryGetValue(shape, out var prev) ? prev | addedKinds : addedKinds;
            _rdXmlTemplateKindsCache.Clear();
            _rdXmlTemplateDefinitions.Add(real.OriginalDefinition);
            _rdXmlTemplateInstances[real] = _rdXmlTemplateInstances.TryGetValue(real, out var prevInst) ? prevInst | addedKinds : addedKinds;
            NoteNonSpeculativeTypeInstance(real);
        }

        NoteMetadataUsed(type);
        try { MetadataMethodTable(type); NoteStructBoxed(type); }
        catch (CompileError) { }
        if (type.ContainingType is { } owner)
        {
            NoteMetadataUsed(owner);
            try { MetadataMethodTable(owner); }
            catch (CompileError) { }
            if (_descriptorNestedTypeSet.Add((owner, type)))
                _descriptorNestedTypes.Add((owner, type));
        }
        MarkDynamicallyAccessed(type, addedKinds);
        try { TypeMethodTable(type, null!); }
        catch (CompileError) { }

        for (var b = type.BaseType; b is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate) }; b = b.BaseType)
        {
            var realBase = RealType(b) as INamedTypeSymbol ?? b;
            if (!realBase.IsGenericType && !IsProgramOrPackageType(realBase)) continue;
            RootRdXmlType(b, addedKinds);
        }
    }

    /// <summary>`&lt;Method Name="M"&gt;&lt;Parameter Name="T, A"/&gt;...&lt;GenericArgument Name="T, A"/&gt;...&lt;/Method&gt;`: M (of that signature), instantiated.</summary>
    private void ApplyRdXmlMethod(INamedTypeSymbol type, XElement element, string? assembly, string path)
    {
        var name = ((string?)element.Attribute("Name"))?.Trim();
        if (string.IsNullOrEmpty(name)) throw new CompileError("CSLLVM0011", $"--rdxml '{path}': <Method> without a Name", null);
        var genericArguments = new List<ITypeSymbol>();
        var parameters = new List<ITypeSymbol>();
        foreach (var child in element.Elements())
        {
            var argName = ((string?)child.Attribute("Name"))?.Trim();
            if (string.IsNullOrEmpty(argName)) continue;
            var resolved = ResolveRdXmlTypeName(argName, assembly);
            if (resolved is null) return; // unresolvable: skipped, as ILCompiler does
            if (child.Name.LocalName == "GenericArgument") genericArguments.Add(RealType(resolved));
            else if (child.Name.LocalName == "Parameter") parameters.Add(resolved);
        }
        var candidates = type.GetMembers(name).OfType<IMethodSymbol>()
            .Where(m => m.TypeParameters.Length == genericArguments.Count
                && (parameters.Count == 0 || (m.Parameters.Length == parameters.Count
                    && m.Parameters.Select(p => p.Type).Zip(parameters).All(pair => SymbolEqualityComparer.Default.Equals(pair.First, pair.Second)))))
            .ToList();
        if (candidates.Count == 0) return;
        MarkDynamicallyAccessed(type, candidates[0].MethodKind == MethodKind.Constructor ? DamConstructors : DamMethods, name);
        foreach (var method in candidates)
        {
            if (genericArguments.Count == 0 || TypeSubstitution.IsOpen(type)) continue;
            if (_genericMethodDefSeen.Add(method)) _genericMethodDefinitions.Add(method);
            TryAddTargetedGenericMethod(method, [.. genericArguments]);
            if (method.IsAbstract || !SatisfiesConstraints(method.TypeParameters, [.. genericArguments])) continue;
            try { GetFunction(method.Construct([.. genericArguments])); }
            catch (CompileError) { }
        }
    }

    /// <summary>
    /// The DAM member mask of a rooted template matching <paramref name="closed"/>'s canonical shape (0 when none).
    /// </summary>
    internal int RdXmlTemplateKinds(INamedTypeSymbol closed)
    {
        if (_rdXmlTemplates.Count == 0 || !closed.IsGenericType) return 0;
        var real = RealType(closed) as INamedTypeSymbol ?? closed;
        if (_rdXmlTemplateKindsCache.TryGetValue(real, out var cached)) return cached;
        var kinds = _rdXmlTemplateDefinitions.Contains(real.OriginalDefinition)
            && _rdXmlTemplates.TryGetValue(RdXmlShapeOf(real), out var found)
            ? found : 0;
        _rdXmlTemplateKindsCache[real] = kinds;
        return kinds;
    }

    internal bool HasRdXmlTemplate(INamedTypeSymbol closed) => RdXmlTemplateKinds(closed) != 0;

    internal bool IsRdXmlTemplateDefinition(INamedTypeSymbol definition) =>
        _rdXmlTemplateDefinitions.Count > 0
        && _rdXmlTemplateDefinitions.Contains((RealType(definition) as INamedTypeSymbol ?? definition).OriginalDefinition);

    /// <summary>Applies a template's directives to an instantiation of its shape (see <see cref="RdXmlTemplateKinds"/>).</summary>
    private void ApplyRdXmlTemplate(INamedTypeSymbol closed, int kinds)
    {
        var real = RealType(closed) as INamedTypeSymbol ?? closed;
        _rdXmlTemplateInstances.TryGetValue(real, out var seen);
        var added = kinds & ~seen;
        if (added == 0) return;
        _rdXmlTemplateInstances[real] = seen | added;
        NoteNonSpeculativeTypeInstance(real);
        MarkDynamicallyAccessed(real, added);
    }

    private static bool IsRdXmlCanonical(ITypeSymbol type) =>
        type is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol && !type.IsValueType && type is not ITypeParameterSymbol;

    /// <summary>All type arguments along the enclosing-type chain, outermost first (CLR order for nested generic types).</summary>
    private static List<ITypeSymbol> ChainTypeArguments(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var cur = type; cur is not null; cur = cur.ContainingType) chain.Add(cur);
        chain.Reverse();
        var args = new List<ITypeSymbol>();
        foreach (var part in chain)
            foreach (var arg in part.TypeArguments)
                args.Add(arg);
        return args;
    }

    /// <summary>NativeAOT's canonical form as a key: reference-type arguments (at any depth) are __Canon, value types stay exact.</summary>
    private static string RdXmlShapeOf(INamedTypeSymbol closed) =>
        RdXmlShape(closed.OriginalDefinition, [.. ChainTypeArguments(closed).Select(a => (ITypeSymbol?)a)]);

    private static string RdXmlShape(INamedTypeSymbol definition, ImmutableArray<ITypeSymbol?> arguments)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(Mangler.MetadataName(definition.OriginalDefinition)).Append('<');
        for (var i = 0; i < arguments.Length; i++)
        {
            if (i > 0) sb.Append(',');
            AppendCanonical(sb, arguments[i]);
        }
        return sb.Append('>').ToString();

        static void AppendCanonical(System.Text.StringBuilder sb, ITypeSymbol? type)
        {
            if (type is null || IsRdXmlCanonical(type)) { sb.Append("__Canon"); return; }
            if (type is INamedTypeSymbol { IsGenericType: true } named)
            {
                sb.Append(Mangler.MetadataName(named.OriginalDefinition)).Append('<');
                var nestedArgs = ChainTypeArguments(named);
                for (var i = 0; i < nestedArgs.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendCanonical(sb, nestedArgs[i]);
                }
                sb.Append('>');
                return;
            }
            sb.Append(type is INamedTypeSymbol nt ? Mangler.MetadataName(nt) : type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
    }

    // ---- Type names in custom-attribute syntax: N.T`1[[A, Asm],[B, Asm]], N.Outer`1+Inner`1[[A],[B]], N.T`1[A], T[], T[,], T*, T&, with ", Asm" ----

    private ITypeSymbol? ResolveRdXmlTypeName(string text, string? defaultAssembly)
    {
        var position = 0;
        var type = ParseRdXmlAssemblyQualified(text, ref position, defaultAssembly, bracketed: false);
        return position == text.Length ? type : null;
    }

    private ITypeSymbol? ParseRdXmlAssemblyQualified(string text, ref int position, string? defaultAssembly, bool bracketed)
    {
        // The assembly name follows the whole type name (its generic arguments and suffixes): find it first, so the type resolves in it.
        // Generic arguments inside [...] that omit their own assembly suffix still default to the enclosing <Assembly> (defaultAssembly).
        var end = RdXmlTypeNameEnd(text, position);
        string? assembly = defaultAssembly;
        var afterType = end;
        if (end < text.Length && text[end] == ',')
        {
            var stop = bracketed ? text.IndexOf(']', end) : text.Length;
            if (stop < 0) return null;
            var assemblyName = text[(end + 1)..stop];
            var comma = assemblyName.IndexOf(',');
            assembly = (comma < 0 ? assemblyName : assemblyName[..comma]).Trim();
            afterType = stop;
        }
        var type = ParseRdXmlTypeName(text, ref position, end, assembly, defaultAssembly);
        position = afterType;
        return type;
    }

    /// <summary>Where the type name starting at <paramref name="position"/> ends (before ", Assembly", a closing bracket or the end).</summary>
    private static int RdXmlTypeNameEnd(string text, int position)
    {
        var depth = 0;
        for (var i = position; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\\': i++; break;
                case '[': depth++; break;
                case ']':
                    if (depth == 0) return i;
                    depth--;
                    break;
                case ',' when depth == 0: return i;
            }
        }
        return text.Length;
    }

    private ITypeSymbol? ParseRdXmlTypeName(string text, ref int position, int end, string? typeAssembly, string? defaultAssembly)
    {
        var start = position;
        while (position < end && text[position] is not ('[' or '*' or '&'))
        {
            if (text[position] == '\\') position++;
            position++;
        }
        var metadataName = text[start..position].Trim().Replace("\\", "");
        var arguments = new List<ITypeSymbol>();
        // Generic arguments: "[" then either "[" (an assembly-qualified argument) or a plain name; "[]" / "[,]" are array suffixes.
        if (position < end && text[position] == '[' && position + 1 < end && text[position + 1] is not (']' or ',' or '*'))
        {
            position++;
            while (true)
            {
                if (position >= end) return null;
                ITypeSymbol? argument;
                if (text[position] == '[')
                {
                    position++;
                    argument = ParseRdXmlAssemblyQualified(text, ref position, defaultAssembly, bracketed: true);
                    if (position >= end || text[position] != ']') return null;
                    position++;
                }
                else
                {
                    var argumentEnd = RdXmlTypeNameEnd(text, position);
                    var savedPos = position;
                    argument = ParseRdXmlTypeName(text, ref position, argumentEnd, defaultAssembly, defaultAssembly);
                    if (argument is null && !string.Equals(typeAssembly, defaultAssembly, StringComparison.OrdinalIgnoreCase))
                    {
                        position = savedPos;
                        argument = ParseRdXmlTypeName(text, ref position, argumentEnd, typeAssembly, defaultAssembly);
                    }
                }
                if (argument is null) return null;
                arguments.Add(argument);
                while (position < end && text[position] == ' ') position++;
                if (position < end && text[position] == ',') { position++; continue; }
                if (position < end && text[position] == ']') { position++; break; }
                return null;
            }
        }
        if (ResolveRdXmlNamedType(metadataName, typeAssembly) is not { } named) return null;
        ITypeSymbol result = named;
        if (arguments.Count > 0)
        {
            if (arguments.Any(a => a.IsRefLikeType || a is IPointerTypeSymbol)) return null;
            if (ConstructNestedGeneric(named, arguments) is not { } constructed) return null;
            result = constructed;
        }
        else if (named.IsGenericType)
        {
            result = named.OriginalDefinition;
        }
        while (position < end)
        {
            switch (text[position])
            {
                case '[':
                {
                    var close = text.IndexOf(']', position);
                    if (close < 0 || close > end) return null;
                    var inside = text[(position + 1)..close];
                    if (inside.Trim('*', ',', ' ').Length != 0) return null;
                    var rank = inside == "*" ? 1 : inside.Count(c => c == ',') + 1;
                    result = rank == 1 && inside != "*" ? Compilation.CreateArrayTypeSymbol(result) : Compilation.CreateArrayTypeSymbol(result, rank);
                    position = close + 1;
                    break;
                }
                case '*':
                    result = Compilation.CreatePointerTypeSymbol(result);
                    position++;
                    break;
                case '&':
                    position++; // by-ref: the element type (a directive can't root a by-ref type of its own)
                    break;
                case ' ':
                    position++;
                    break;
                default:
                    return null;
            }
        }
        return result;
    }

    /// <summary>
    /// Constructs a generic type whose bracketed CLR argument list spans its enclosing-type chain
    /// (e.g. `Outer`1+Inner`1[[A],[B]]` -> `Outer&lt;A&gt;.Inner&lt;B&gt;`, or `Outer`1+Inner[[A]]` -> `Outer&lt;A&gt;.Inner`).
    /// </summary>
    private static INamedTypeSymbol? ConstructNestedGeneric(INamedTypeSymbol named, IReadOnlyList<ITypeSymbol> arguments)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var cur = named.OriginalDefinition; cur is not null; cur = cur.ContainingType) chain.Add(cur);
        chain.Reverse();
        var totalArity = 0;
        foreach (var part in chain) totalArity += part.Arity;
        if (totalArity != arguments.Count) return null;

        INamedTypeSymbol? current = null;
        var offset = 0;
        foreach (var part in chain)
        {
            var target = current is null
                ? part
                : current.GetTypeMembers(part.Name, part.Arity).FirstOrDefault();
            if (target is null) return null;
            if (part.Arity > 0)
            {
                var slice = new ITypeSymbol[part.Arity];
                for (var i = 0; i < part.Arity; i++) slice[i] = arguments[offset + i];
                offset += part.Arity;
                current = target.Construct(slice);
            }
            else
            {
                current = target;
            }
        }
        return current;
    }

    private static bool IsCoreLibOrBclAssemblyName(string assembly) =>
        assembly.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
        || assembly.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
        || assembly.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
        || assembly.StartsWith("System.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A named type in the specified assembly (following CLR type forwarders). When an explicit assembly name is given,
    /// only CoreLib/BCL forwarding aliases (`netstandard`, `mscorlib`, `System.*`) fall back to the framework/CoreLib
    /// symbols; an unrelated assembly name that doesn't contain the type returns null rather than binding another assembly's type.
    /// </summary>
    private INamedTypeSymbol? ResolveRdXmlNamedType(string metadataName, string? assembly)
    {
        if (metadataName.Length == 0) return null;
        if (assembly is not null)
        {
            foreach (var asm in ResolveDescriptorAssemblies(assembly))
                if (ResolveExactDescriptorType(asm, metadataName) is { TypeKind: not TypeKind.Error } found)
                    return found;
            if (!IsCoreLibOrBclAssemblyName(assembly)) return null;
            if (Compilation.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } bcl && !IsProgramOrPackageType(bcl))
                return MapDescriptorType(bcl);
            foreach (var il in Il.Assemblies)
                if ((il.IsCoreLib || IsSharedFrameworkAssembly(il.Path))
                    && il.Symbol.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } inBcl)
                    return MapDescriptorType(inBcl);
            return null;
        }
        if (Compilation.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } any) return MapDescriptorType(any);
        foreach (var il in Il.Assemblies)
            if (il.Symbol.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } inIl)
                return MapDescriptorType(inIl);
        return null;
    }
}
