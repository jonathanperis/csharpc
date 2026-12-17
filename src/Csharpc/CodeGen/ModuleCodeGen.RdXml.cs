using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// NativeAOT runtime directives (--rdxml, MSBuild RdXmlFile): `&lt;Directives&gt;&lt;Application&gt;&lt;Assembly Name="A"&gt;&lt;Type Name="N"
/// Dynamic="Required All"&gt;&lt;Method Name="M"&gt;&lt;GenericArgument Name="T, A"/&gt;...` roots the named types (with all their members,
/// as ILCompiler's RdXmlRootProvider does), generic instantiations and generic method instantiations.
///
/// A rooted generic instantiation is also a template, as in NativeAOT, where its canonical code serves every instantiation of the
/// same shape that the program makes at run time (`List&lt;object&gt;` serves `typeof(List&lt;&gt;).MakeGenericType(typeof(My))`). csharpc
/// compiles closed-world (ADR 0006): the MakeGenericType closure (ModuleCodeGen.MakeGeneric.cs) compiles the instantiations a call
/// site can receive, and one with a template's shape gets the template's directives — its members are kept for reflection and it
/// can be constructed — even over a framework definition the closure otherwise leaves to the framework's own code.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>Runtime directive files (--rdxml / MSBuild RdXmlFile).</summary>
    public IReadOnlyList<string> RdXmlFiles { get; init; } = [];

    /// <summary>The shapes (definition and canonical arguments: <see cref="RdXmlShape"/>) of the rooted generic instantiations.</summary>
    private readonly HashSet<string> _rdXmlTemplates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rdXmlTemplateDefinitions = new(StringComparer.Ordinal);
    private readonly HashSet<INamedTypeSymbol> _rdXmlTemplateInstances = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _rdXmlRootedTypes = new(SymbolEqualityComparer.Default);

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
                        ApplyRdXmlElement(element, assembly: null, path);
        }
    }

    private void ApplyRdXmlElement(XElement element, string? assembly, string path)
    {
        switch (element.Name.LocalName)
        {
            case "Assembly":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                if (string.IsNullOrEmpty(name)) throw new CompileError("CSLLVM0011", $"--rdxml '{path}': <Assembly> without a Name", null);
                if (RdXmlDynamic(element, path))
                    foreach (var asm in ResolveDescriptorAssemblies(name))
                        RootAssemblyAllTypes(asm, "all", name);
                foreach (var child in element.Elements()) ApplyRdXmlElement(child, name, path);
                break;
            }
            case "Namespace":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                if (string.IsNullOrEmpty(name) || !RdXmlDynamic(element, path)) break;
                foreach (var asm in ResolveDescriptorAssemblies(assembly))
                    foreach (var type in AllNamespaceTypes(asm.GlobalNamespace))
                        if (type.ContainingNamespace.ToDisplayString() == name && !type.MetadataName.StartsWith('<'))
                            RootRdXmlType(MapDescriptorType(type));
                break;
            }
            case "Type":
            {
                var name = ((string?)element.Attribute("Name"))?.Trim();
                if (string.IsNullOrEmpty(name)) throw new CompileError("CSLLVM0011", $"--rdxml '{path}': <Type> without a Name", null);
                // A type the program doesn't have is skipped, as ILCompiler skips a directive it can't resolve (with a warning).
                if (ResolveRdXmlTypeName(name, assembly) is not INamedTypeSymbol type) break;
                if (RdXmlDynamic(element, path)) RootRdXmlType(type);
                foreach (var child in element.Elements())
                    if (child.Name.LocalName == "Method") ApplyRdXmlMethod(type, child, assembly, path);
                break;
            }
        }
    }

    /// <summary>Does the element ask for its target to be rooted (Dynamic="Required All")?</summary>
    private static bool RdXmlDynamic(XElement element, string path)
    {
        var dynamic = ((string?)element.Attribute("Dynamic"))?.Trim();
        if (dynamic is null) return false;
        if (dynamic is "Required All" or "Required Public" or "Required PublicAndInternal" or "Required") return true;
        throw new CompileError("CSLLVM0011", $"--rdxml '{path}': Dynamic=\"{dynamic}\" is not supported by csharpc yet (supported: \"Required All\")", null);
    }

    /// <summary>A rooted type: constructed, with every member kept for reflection; a generic instantiation is a template too.</summary>
    private void RootRdXmlType(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error) return;
        var real = RealType(type) as INamedTypeSymbol ?? type;
        if (!_rdXmlRootedTypes.Add(real)) return;
        if (type.IsGenericType && (type.IsUnboundGenericType || TypeSubstitution.IsOpen(type)))
        {
            // A generic definition: NativeAOT roots its canonical (__Canon) form, a template for every reference-type instantiation.
            var definition = real.OriginalDefinition;
            if (definition.TypeArguments.Length > 0)
            {
                _rdXmlTemplates.Add(RdXmlShape(definition, [.. definition.TypeParameters.Select(_ => (ITypeSymbol?)null)]));
                _rdXmlTemplateDefinitions.Add(RdXmlDefKey(definition));
            }
            MarkDynamicallyAccessed(definition, DamAllDescriptorMembers, describeOpen: true);
            return;
        }
        if (type.IsGenericType)
        {
            _rdXmlTemplates.Add(RdXmlShapeOf(real));
            _rdXmlTemplateDefinitions.Add(RdXmlDefKey(real.OriginalDefinition));
            _rdXmlTemplateInstances.Add(real);
            NoteNonSpeculativeTypeInstance(real);
        }
        RootDescriptorType(type, element: null, isNamespace: false);
        try
        {
            TypeMethodTable(type, null!);
            if (!type.IsAbstract && !type.IsStatic) MarkDynamicallyAccessed(type, DamConstructors);
        }
        catch (CompileError) { }
        for (var b = type.BaseType; b is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate) }; b = b.BaseType)
        {
            var realBase = RealType(b) as INamedTypeSymbol ?? b;
            if (_rdXmlRootedTypes.Contains(realBase) || (!realBase.IsGenericType && !IsProgramOrPackageType(realBase))) continue;
            RootRdXmlType(b);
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
            _targetedGenericMethodDefs.Add(method);
            TryAddTargetedGenericMethod(method, [.. genericArguments]);
            if (method.IsAbstract || !SatisfiesConstraints(method.TypeParameters, [.. genericArguments])) continue;
            try { GetFunction(method.Construct([.. genericArguments])); }
            catch (CompileError) { }
        }
    }

    /// <summary>
    /// Does an instantiation the MakeGenericType closure makes have a rooted template's shape? It then gets the template's directives:
    /// every member kept for reflection, and its constructors (NativeAOT builds it at run time from the template's canonical code).
    /// </summary>
    internal bool HasRdXmlTemplate(INamedTypeSymbol closed)
    {
        if (_rdXmlTemplates.Count == 0 || !closed.IsGenericType) return false;
        var real = RealType(closed) as INamedTypeSymbol ?? closed;
        return _rdXmlTemplateDefinitions.Contains(RdXmlDefKey(real.OriginalDefinition)) && _rdXmlTemplates.Contains(RdXmlShapeOf(real));
    }

    internal bool IsRdXmlTemplateDefinition(INamedTypeSymbol definition) =>
        _rdXmlTemplateDefinitions.Count > 0
        && _rdXmlTemplateDefinitions.Contains(RdXmlDefKey((RealType(definition) as INamedTypeSymbol ?? definition).OriginalDefinition));

    private static string RdXmlDefKey(INamedTypeSymbol definition) =>
        Mangler.MetadataName(definition.OriginalDefinition);

    /// <summary>Applies a template's directives to an instantiation of its shape (see <see cref="HasRdXmlTemplate"/>).</summary>
    private void ApplyRdXmlTemplate(INamedTypeSymbol closed)
    {
        var real = RealType(closed) as INamedTypeSymbol ?? closed;
        if (_rdXmlTemplateInstances.Contains(real)) return;
        _rdXmlTemplateInstances.Add(real);
        NoteNonSpeculativeTypeInstance(real);
        MarkDynamicallyAccessed(real, DamAllDescriptorMembers);
    }

    private static bool IsRdXmlCanonical(ITypeSymbol type) =>
        type is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol && !type.IsValueType && type is not ITypeParameterSymbol;

    /// <summary>NativeAOT's canonical form as a key: reference-type arguments (at any depth) are __Canon, value types stay exact.</summary>
    private static string RdXmlShapeOf(INamedTypeSymbol closed) =>
        RdXmlShape(closed.OriginalDefinition, [.. closed.TypeArguments.Select(a => (ITypeSymbol?)a)]);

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
                for (var i = 0; i < named.TypeArguments.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendCanonical(sb, named.TypeArguments[i]);
                }
                sb.Append('>');
                return;
            }
            sb.Append(type is INamedTypeSymbol nt ? Mangler.MetadataName(nt) : type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
    }

    // ---- Type names in custom-attribute syntax: N.T`1[[A, Asm],[B, Asm]], N.Outer+Inner, N.T`1[A], T[], T[,], T*, T&, with ", Asm" ----

    private ITypeSymbol? ResolveRdXmlTypeName(string text, string? defaultAssembly)
    {
        var position = 0;
        var type = ParseRdXmlAssemblyQualified(text, ref position, defaultAssembly, bracketed: false);
        return position == text.Length ? type : null;
    }

    private ITypeSymbol? ParseRdXmlAssemblyQualified(string text, ref int position, string? defaultAssembly, bool bracketed)
    {
        // The assembly name follows the whole type name (its generic arguments and suffixes): find it first, so the type resolves in it.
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
        var type = ParseRdXmlTypeName(text, ref position, end, assembly);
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

    private ITypeSymbol? ParseRdXmlTypeName(string text, ref int position, int end, string? assembly)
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
                    argument = ParseRdXmlAssemblyQualified(text, ref position, assembly, bracketed: true);
                    if (position >= end || text[position] != ']') return null;
                    position++;
                }
                else
                {
                    var argumentEnd = RdXmlTypeNameEnd(text, position);
                    argument = ParseRdXmlTypeName(text, ref position, argumentEnd, assembly);
                }
                if (argument is null) return null;
                arguments.Add(argument);
                while (position < end && text[position] == ' ') position++;
                if (position < end && text[position] == ',') { position++; continue; }
                if (position < end && text[position] == ']') { position++; break; }
                return null;
            }
        }
        if (ResolveRdXmlNamedType(metadataName, assembly) is not { } named) return null;
        ITypeSymbol result = named;
        if (arguments.Count > 0)
        {
            if (named.Arity != arguments.Count || arguments.Any(a => a.IsRefLikeType || a is IPointerTypeSymbol)) return null;
            result = named.Construct([.. arguments]);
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
    /// A named type: in the named assembly (following type forwarders, so "netstandard" finds CoreLib's types), else anywhere in the
    /// program — the system module, as ILCompiler falls back to for a name without an assembly.
    /// </summary>
    private INamedTypeSymbol? ResolveRdXmlNamedType(string metadataName, string? assembly)
    {
        if (metadataName.Length == 0) return null;
        if (assembly is not null)
            foreach (var asm in ResolveDescriptorAssemblies(assembly))
                if (ResolveExactDescriptorType(asm, metadataName) is { TypeKind: not TypeKind.Error } found)
                    return found;
        if (Compilation.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } any) return MapDescriptorType(any);
        foreach (var il in Il.Assemblies)
            if (il.Symbol.GetTypeByMetadataName(metadataName) is { TypeKind: not TypeKind.Error } inIl)
                return MapDescriptorType(inIl);
        return null;
    }
}
