using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Csharpc.Frontend;
using Csharpc.Frontend.Il;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// ILLink XML descriptors (--descriptor / MSBuild TrimmerRootDescriptor and embedded ILLink.Descriptors.xml resources):
/// roots matched types, nested types, constructors, methods, fields, properties, and events under the program's feature switches.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int DamAllDescriptorMembers = DamConstructors | DamMethods | DamProperties | DamFields | DamEvents | DamNestedTypes;

    /// <summary>Standalone ILLink XML descriptor paths (--descriptor / MSBuild TrimmerRootDescriptor).</summary>
    public IReadOnlyList<string> DescriptorFiles { get; init; } = [];

    /// <summary>Assemblies whose types are rooted for reflection (--root / MSBuild TrimmerRootAssembly).</summary>
    public IReadOnlyList<string> RootAssemblies { get; init; } = [];

    private readonly HashSet<INamedTypeSymbol> _descriptorPartialTypes = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<IMethodSymbol>> _descriptorExactMethods = new(SymbolEqualityComparer.Default);
    private readonly List<(INamedTypeSymbol Owner, INamedTypeSymbol Nested)> _descriptorNestedTypes = [];
    private readonly HashSet<(INamedTypeSymbol Owner, INamedTypeSymbol Nested)> _descriptorNestedTypeSet = new(NestedTypePairComparer.Instance);

    private sealed class NestedTypePairComparer : IEqualityComparer<(INamedTypeSymbol Owner, INamedTypeSymbol Nested)>
    {
        public static readonly NestedTypePairComparer Instance = new();
        public bool Equals((INamedTypeSymbol Owner, INamedTypeSymbol Nested) x, (INamedTypeSymbol Owner, INamedTypeSymbol Nested) y) =>
            SymbolEqualityComparer.Default.Equals(x.Owner, y.Owner) && SymbolEqualityComparer.Default.Equals(x.Nested, y.Nested);
        public int GetHashCode((INamedTypeSymbol Owner, INamedTypeSymbol Nested) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Owner), SymbolEqualityComparer.Default.GetHashCode(obj.Nested));
    }
    private Dictionary<IAssemblySymbol, Csharpc.Frontend.Il.IlAssembly>? _ilAssembliesBySymbol;

    private Csharpc.Frontend.Il.IlAssembly? IlAssemblyForSymbol(IAssemblySymbol assembly)
    {
        if (_ilAssembliesBySymbol is null)
        {
            _ilAssembliesBySymbol = new(SymbolEqualityComparer.Default);
            foreach (var a in Il.Assemblies) _ilAssembliesBySymbol.TryAdd(a.Symbol, a);
        }
        return _ilAssembliesBySymbol.GetValueOrDefault(assembly);
    }

    /// <summary>Parses and applies standalone --descriptor files and embedded ILLink.Descriptors.xml resources before draining worklists.</summary>
    private void ApplyIlDescriptors()
    {
        foreach (var path in DescriptorFiles)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (XmlException ex)
            {
                throw new CompileError("CSLLVM0011", $"--descriptor '{path}': invalid XML: {ex.Message}", null);
            }
            if (doc.Root is { Name.LocalName: "linker" } root && ConditionHolds(root))
                ApplyDescriptorElement(root, defaultAssembly: null);
        }

        foreach (var resource in ProgramResources)
        {
            if (resource.Name != "ILLink.Descriptors.xml" && resource.Name != $"{resource.Assembly}.ILLink.Descriptors.xml")
                continue;
            ApplyEmbeddedDescriptor(resource.Bytes, resource.Assembly);
        }

        foreach (var assembly in Il.Assemblies)
        {
            // Framework and CoreLib assemblies ship internal ILLink descriptors for types/features csharpc replaces
            // or omits (mirrors ModuleCodeGen.DynamicDependency.cs); only the program and non-framework packages apply.
            if (assembly.IsCoreLib || IsSharedFrameworkAssembly(assembly.Path)) continue;
            var xml = TryReadManifestResource(assembly, "ILLink.Descriptors.xml")
                ?? TryReadManifestResource(assembly, $"{assembly.Name}.ILLink.Descriptors.xml");
            if (xml is not null) ApplyEmbeddedDescriptor(xml, assembly.Name);
        }

        foreach (var rootAssembly in RootAssemblies)
            foreach (var asm in ResolveDescriptorAssemblies(rootAssembly))
                RootAssemblyAllTypes(asm, "all", rootAssembly);
    }

    private void ApplyEmbeddedDescriptor(byte[] bytes, string assemblyName)
    {
        try
        {
            var doc = XDocument.Load(new MemoryStream(bytes));
            if (doc.Root is { Name.LocalName: "linker" } root && ConditionHolds(root))
                ApplyDescriptorElement(root, defaultAssembly: assemblyName);
        }
        catch (XmlException) { } // mirrors ModuleCodeGen.IlSubstitutions.cs: malformed embedded XML is ignored
    }

    private void ApplyDescriptorElement(XElement element, string? defaultAssembly)
    {
        foreach (var child in element.Elements())
        {
            if (!ConditionHolds(child)) continue;
            switch (child.Name.LocalName)
            {
                case "assembly":
                    var fullname = (string?)child.Attribute("fullname");
                    if (!string.IsNullOrWhiteSpace(fullname))
                        ApplyAssemblyChildren(child, AssemblySimpleName(fullname));
                    break;
                case "namespace":
                case "type":
                    ApplyTypeOrNamespaceChild(child, defaultAssembly);
                    break;
            }
        }
    }

    private void ApplyAssemblyChildren(XElement assemblyElement, string assemblySpec)
    {
        var children = assemblyElement.Elements().Where(ConditionHolds).ToList();
        var preserve = ((string?)assemblyElement.Attribute("preserve"))?.Trim().ToLowerInvariant();
        if (preserve is not (null or "all" or "fields" or "methods" or "nothing"))
            throw new CompileError("CSLLVM0011", $"--descriptor: preserve=\"{preserve}\" on assembly '{assemblySpec}' is not supported by csharpc yet", null);

        if (preserve is not null || children.Count == 0)
        {
            var mode = preserve ?? "all";
            foreach (var asm in ResolveDescriptorAssemblies(assemblySpec))
                RootAssemblyAllTypes(asm, mode, assemblySpec);
        }

        foreach (var child in children)
            ApplyTypeOrNamespaceChild(child, assemblySpec);
    }

    private void RootAssemblyAllTypes(IAssemblySymbol assembly, string preserve, string? assemblySpec)
    {
        HashSet<INamedTypeSymbol> allTypes = new(SymbolEqualityComparer.Default);
        foreach (var t in AllNamespaceTypes(assembly.GlobalNamespace))
            if (!t.MetadataName.StartsWith('<') && TypeBelongsToDescriptorAssembly(t, assembly, assemblySpec))
                allTypes.Add(MapDescriptorType(t));
        if (IlAssemblyForSymbol(assembly) is { } ilAsm)
            foreach (var exportedName in ForwardedTypeNames(ilAsm))
                if (ResolveExactDescriptorType(assembly, exportedName) is { } forwarded)
                    allTypes.Add(forwarded);
        foreach (var type in allTypes)
            RootDescriptorType(type, element: null, isNamespace: false, preserveOverride: preserve);
    }

    private void ApplyTypeOrNamespaceChild(XElement child, string? assemblySpec)
    {
        var fullname = ((string?)child.Attribute("fullname"))?.Trim();
        if (string.IsNullOrEmpty(fullname)) return;
        var assemblies = ResolveDescriptorAssemblies(assemblySpec).ToList();
        if (assemblies.Count == 0) return;

        switch (child.Name.LocalName)
        {
            case "namespace":
                var prefix = fullname + ".";
                foreach (var asm in assemblies)
                {
                    foreach (var t in AllNamespaceTypes(asm.GlobalNamespace))
                    {
                        if (!TypeBelongsToDescriptorAssembly(t, asm, assemblySpec)) continue;
                        var illinkName = FormatIllinkTypeName(t);
                        if (illinkName.StartsWith(prefix, StringComparison.Ordinal) || t.ContainingNamespace.ToDisplayString() == fullname)
                            RootDescriptorType(t, child, isNamespace: true);
                    }
                }
                break;
            case "type":
                foreach (var asm in assemblies)
                    foreach (var t in ResolveDescriptorTypes(asm, fullname, assemblySpec))
                        RootDescriptorType(t, child, isNamespace: false);
                break;
        }
    }

    private IEnumerable<IAssemblySymbol> ResolveDescriptorAssemblies(string? assemblySpec)
    {
        HashSet<IAssemblySymbol> seen = new(SymbolEqualityComparer.Default);
        bool wildcard = assemblySpec is null or "*";

        void AddIfNew(IAssemblySymbol asm, List<IAssemblySymbol> list)
        {
            if (seen.Add(asm)) list.Add(asm);
        }

        List<IAssemblySymbol> result = [];
        if (wildcard)
        {
            if (MainIl is null) AddIfNew(Compilation.Assembly, result);
            foreach (var il in Il.Assemblies)
                if (!il.IsCoreLib && !IsSharedFrameworkAssembly(il.Path)) AddIfNew(il.Symbol, result);
            return result;
        }

        foreach (var reference in Compilation.References)
        {
            if (Compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol refAsm
                && refAsm.Identity.Name.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase))
                AddIfNew(refAsm, result);
        }
        foreach (var il in Il.Assemblies)
        {
            if (il.Name.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase))
                AddIfNew(il.Symbol, result);
        }
        if (MainIl is null && (RootAssemblyName.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase)
            || ProgramAssemblies.Any(p => p.Name.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase))))
        {
            AddIfNew(Compilation.Assembly, result);
        }
        return result;
    }

    private IEnumerable<INamedTypeSymbol> ResolveDescriptorTypes(IAssemblySymbol assembly, string fullname, string? assemblySpec)
    {
        if (fullname.Contains('*'))
        {
            var pattern = new Regex("^" + Regex.Escape(fullname).Replace("\\*", ".*") + "$", RegexOptions.CultureInvariant);
            HashSet<INamedTypeSymbol> matched = new(SymbolEqualityComparer.Default);
            foreach (var type in AllNamespaceTypes(assembly.GlobalNamespace))
                if (TypeBelongsToDescriptorAssembly(type, assembly, assemblySpec) && pattern.IsMatch(FormatIllinkTypeName(type)))
                    matched.Add(MapDescriptorType(type));
            if (IlAssemblyForSymbol(assembly) is { } ilAsm)
                foreach (var exportedName in ForwardedTypeNames(ilAsm))
                    if (pattern.IsMatch(exportedName) && ResolveExactDescriptorType(assembly, exportedName) is { } forwarded)
                        matched.Add(forwarded);
            return matched;
        }

        return ResolveExactDescriptorType(assembly, fullname) is { } single
            && TypeBelongsToDescriptorAssembly(single, assembly, assemblySpec)
            ? [single] : [];
    }

    private bool TypeBelongsToDescriptorAssembly(INamedTypeSymbol type, IAssemblySymbol assembly, string? assemblySpec)
    {
        if (MainIl is not null || ProgramAssemblies.Count <= 1 || assemblySpec is null or "*"
            || !SymbolEqualityComparer.Default.Equals(assembly, Compilation.Assembly))
            return true;

        bool sawMappedFile = false;
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            foreach (var loc in cur.Locations)
            {
                if (!loc.IsInSource || loc.SourceTree?.FilePath is not { } path) continue;
                var fullPath = Path.GetFullPath(path);
                foreach (var unit in ProgramAssemblies)
                {
                    if (!unit.Files.Contains(fullPath)) continue;
                    sawMappedFile = true;
                    if (unit.Name.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase)
                        || (unit.IsRoot && RootAssemblyName.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
        }
        if (sawMappedFile) return false;
        var root = ProgramAssemblies.FirstOrDefault(a => a.IsRoot);
        return root is not null
            && (root.Name.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase)
                || RootAssemblyName.Equals(assemblySpec, StringComparison.OrdinalIgnoreCase));
    }

    private INamedTypeSymbol? ResolveExactDescriptorType(IAssemblySymbol assembly, string illinkName, int depth = 0)
    {
        if (depth > 8) return null;
        var metadataName = illinkName.Replace('/', '+');
        if (assembly.GetTypeByMetadataName(metadataName) is { } direct)
            return MapDescriptorType(direct);

        if (IlAssemblyForSymbol(assembly) is { } ilAsm
            && TryResolveForwardedType(ilAsm, illinkName, out var targetAsmName, out var targetName))
        {
            foreach (var targetAsm in ResolveDescriptorAssemblies(targetAsmName))
                if (ResolveExactDescriptorType(targetAsm, targetName, depth + 1) is { } forwarded)
                    return forwarded;
        }

        if (SymbolEqualityComparer.Default.Equals(assembly, Compilation.Assembly) && ProgramAssemblies.Count > 1
            && Compilation.GetTypeByMetadataName(metadataName) is { } merged)
            return MapDescriptorType(merged);

        return null;
    }

    private INamedTypeSymbol MapDescriptorType(INamedTypeSymbol type) =>
        CoreLib.TryMap(type) as INamedTypeSymbol ?? type;

    private static bool TryResolveForwardedType(IlAssembly ilAsm, string illinkName, out string targetAssembly, out string targetName)
    {
        var reader = ilAsm.Reader;
        foreach (var handle in reader.ExportedTypes)
        {
            var exported = reader.GetExportedType(handle);
            if (!exported.IsForwarder && exported.Implementation.Kind != HandleKind.ExportedType) continue;
            var full = FormatExportedTypeName(reader, exported);
            if (!string.Equals(full, illinkName, StringComparison.Ordinal)) continue;
            if (FindForwarderAssembly(reader, exported) is { } asmName)
            {
                targetAssembly = asmName;
                targetName = full;
                return true;
            }
        }
        targetAssembly = "";
        targetName = "";
        return false;
    }

    private static IEnumerable<string> ForwardedTypeNames(IlAssembly ilAsm)
    {
        var reader = ilAsm.Reader;
        foreach (var handle in reader.ExportedTypes)
        {
            var exported = reader.GetExportedType(handle);
            if (exported.IsForwarder || exported.Implementation.Kind == HandleKind.ExportedType)
                yield return FormatExportedTypeName(reader, exported);
        }
    }

    private static string FormatExportedTypeName(MetadataReader reader, ExportedType exported)
    {
        var name = reader.GetString(exported.Name);
        if (exported.Implementation.Kind == HandleKind.ExportedType)
            return FormatExportedTypeName(reader, reader.GetExportedType((ExportedTypeHandle)exported.Implementation)) + "/" + name;
        var ns = reader.GetString(exported.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static string? FindForwarderAssembly(MetadataReader reader, ExportedType exported)
    {
        EntityHandle impl = exported.Implementation;
        while (impl.Kind == HandleKind.ExportedType)
            impl = reader.GetExportedType((ExportedTypeHandle)impl).Implementation;
        return impl.Kind == HandleKind.AssemblyReference
            ? reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)impl).Name)
            : null;
    }

    private void RootDescriptorType(INamedTypeSymbol type, XElement? element, bool isNamespace, string? preserveOverride = null)
    {
        if (type.TypeKind == TypeKind.Error) return;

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

        if (isNamespace)
        {
            MarkDynamicallyAccessed(type, DamAllDescriptorMembers);
            return;
        }

        var children = element?.Elements().Where(ConditionHolds).ToList() ?? [];
        var preserve = preserveOverride ?? ((string?)element?.Attribute("preserve"))?.Trim().ToLowerInvariant();
        if (preserve is not (null or "all" or "fields" or "methods" or "nothing"))
            throw new CompileError("CSLLVM0011", $"--descriptor: preserve=\"{preserve}\" on type '{type.ToDisplayString()}' is not supported by csharpc yet", null);

        if (preserve == "all" || (preserve is null && children.Count == 0))
        {
            MarkDynamicallyAccessed(type, DamAllDescriptorMembers);
            return;
        }

        if (preserve == "fields")
            MarkDynamicallyAccessed(type, DamFields);
        else if (preserve == "methods")
            MarkDynamicallyAccessed(type, DamConstructors | DamMethods);

        _descriptorPartialTypes.Add(type);
        if (children.Count > 0) ApplyDescriptorTypeChildren(type, children);
    }

    private void ApplyDescriptorTypeChildren(INamedTypeSymbol type, List<XElement> children)
    {
        bool isOpen = type.IsGenericType && TypeSubstitution.IsOpen(type);
        foreach (var child in children)
        {
            switch (child.Name.LocalName)
            {
                case "method": ApplyDescriptorMethod(type, child, isOpen); break;
                case "field": ApplyDescriptorField(type, child); break;
                case "property": ApplyDescriptorProperty(type, child, isOpen); break;
                case "event": ApplyDescriptorEvent(type, child); break;
            }
        }
    }

    private void ApplyDescriptorMethod(INamedTypeSymbol type, XElement element, bool isOpen)
    {
        var nameAttr = ((string?)element.Attribute("name"))?.Trim();
        var signatureAttr = ((string?)element.Attribute("signature"))?.Trim();
        if (string.IsNullOrEmpty(nameAttr) && string.IsNullOrEmpty(signatureAttr)) return;

        if (!string.IsNullOrEmpty(nameAttr))
        {
            var matched = type.GetMembers(nameAttr).OfType<IMethodSymbol>().ToList();
            KeepMatchedMethods(type, matched, isOpen, allOverloadsWithName: true);
            return;
        }

        var parsed = ParseMethodSignature(signatureAttr!);
        if (string.IsNullOrEmpty(parsed.Name)) return;
        var candidates = type.GetMembers(parsed.Name).OfType<IMethodSymbol>().ToList();
        var exact = candidates.Where(m => MethodSignatureMatches(m, parsed)).ToList();
        if (exact.Count == 0 && !parsed.HasParens)
            exact = candidates;
        if (exact.Count == 0) return;

        KeepMatchedMethods(type, exact, isOpen, allOverloadsWithName: exact.Count == candidates.Count);
    }

    private void KeepMatchedMethods(INamedTypeSymbol type, List<IMethodSymbol> methods, bool isOpen, bool allOverloadsWithName)
    {
        if (methods.Count == 0) return;
        List<IMethodSymbol> ctors = [];
        List<IMethodSymbol> nonCtors = [];
        foreach (var m in methods)
        {
            if (m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor) ctors.Add(m);
            else nonCtors.Add(m);
        }

        if (nonCtors.Count > 0)
        {
            if (allOverloadsWithName || isOpen)
            {
                foreach (var name in nonCtors.Select(m => m.MetadataName).Distinct(StringComparer.Ordinal))
                    MarkDynamicallyAccessed(type, DamMethods, name);
            }
            else if (GetOrCreateDescriptorEntry(type) is { } entry)
            {
                foreach (var m in nonCtors)
                {
                    if (!entry.Listed.Add(m)) continue;
                    try
                    {
                        entry.Methods.Add(MethodRecord(m, invoker: true, lazy: true));
                        entry.Described |= m.DeclaredAccessibility == Accessibility.Public ? RiPublicMethods : RiNonPublicMethods;
                        if (!_descriptorExactMethods.TryGetValue(type, out var kept))
                            _descriptorExactMethods[type] = kept = new(SymbolEqualityComparer.Default);
                        kept.Add(m);
                    }
                    catch (CompileError) { }
                }
            }
        }

        if (ctors.Count > 0)
        {
            if (isOpen)
            {
                int kinds = 0;
                foreach (var c in ctors)
                    kinds |= c.DeclaredAccessibility == Accessibility.Public ? DamPublicConstructors : DamNonPublicConstructors;
                MarkDynamicallyAccessed(type, kinds);
            }
            else if (GetOrCreateDescriptorEntry(type) is { } ctorEntry)
            {
                foreach (var c in ctors)
                {
                    if (!ctorEntry.Listed.Add(c)) continue;
                    try
                    {
                        ctorEntry.Constructors.Add(MethodRecord(c, invoker: !c.IsStatic));
                        ctorEntry.Described |= c.DeclaredAccessibility == Accessibility.Public ? RiPublicConstructors : RiNonPublicConstructors;
                        if (!_descriptorExactMethods.TryGetValue(type, out var kept))
                            _descriptorExactMethods[type] = kept = new(SymbolEqualityComparer.Default);
                        kept.Add(c);
                    }
                    catch (CompileError) { }
                }
            }
        }
    }

    private void ApplyDescriptorField(INamedTypeSymbol type, XElement element)
    {
        var name = ((string?)element.Attribute("name"))?.Trim();
        string? expectedType = null;
        if (string.IsNullOrEmpty(name))
        {
            if (((string?)element.Attribute("signature"))?.Trim() is not { Length: > 0 } sig) return;
            var (retType, memberName) = SplitTypedMemberName(sig);
            name = memberName;
            expectedType = retType;
        }
        if (string.IsNullOrEmpty(name)) return;

        if (expectedType is not null && !type.GetMembers(name).OfType<IFieldSymbol>().Any(f => TypeSignatureMatches(f.Type, expectedType)))
            return;
        MarkDynamicallyAccessed(type, DamFields, name);
    }

    private void ApplyDescriptorProperty(INamedTypeSymbol type, XElement element, bool isOpen)
    {
        var name = ((string?)element.Attribute("name"))?.Trim();
        var sig = ((string?)element.Attribute("signature"))?.Trim();
        string? expectedType = null;
        string? indexerParams = null;
        if (string.IsNullOrEmpty(name))
        {
            if (string.IsNullOrEmpty(sig)) return;
            var (retType, memberAndIndex) = SplitTypedMemberName(sig);
            expectedType = retType;
            var bracket = memberAndIndex.IndexOf('[');
            if (bracket >= 0 && memberAndIndex.EndsWith(']'))
            {
                name = memberAndIndex[..bracket].Trim();
                indexerParams = memberAndIndex[(bracket + 1)..^1];
            }
            else name = memberAndIndex;
        }
        if (string.IsNullOrEmpty(name)) return;

        var matched = type.GetMembers(name).OfType<IPropertySymbol>().Where(p =>
            (expectedType is null || TypeSignatureMatches(p.Type, expectedType))
            && (indexerParams is null || ParametersMatch(p.Parameters, indexerParams))).ToList();
        if (matched.Count == 0 && !(isOpen && type.GetMembers(name).OfType<IPropertySymbol>().Any())) return;

        MarkDynamicallyAccessed(type, DamProperties, name);

        var accessors = ((string?)element.Attribute("accessors"))?.Trim().ToLowerInvariant() ?? "all";
        bool keepGet = accessors is "all" or "get";
        bool keepSet = accessors is "all" or "set";
        foreach (var p in matched)
        {
            if (keepGet && p.GetMethod is { } getter) MarkDynamicallyAccessed(type, DamMethods, getter.MetadataName);
            if (keepSet && p.SetMethod is { } setter) MarkDynamicallyAccessed(type, DamMethods, setter.MetadataName);
        }
    }

    private void ApplyDescriptorEvent(INamedTypeSymbol type, XElement element)
    {
        var name = ((string?)element.Attribute("name"))?.Trim();
        string? expectedType = null;
        if (string.IsNullOrEmpty(name))
        {
            if (((string?)element.Attribute("signature"))?.Trim() is not { Length: > 0 } sig) return;
            var (handlerType, memberName) = SplitTypedMemberName(sig);
            name = memberName;
            expectedType = handlerType;
        }
        if (string.IsNullOrEmpty(name)) return;

        var matched = type.GetMembers(name).OfType<IEventSymbol>()
            .Where(e => expectedType is null || TypeSignatureMatches(e.Type, expectedType)).ToList();
        if (matched.Count == 0) return;

        MarkDynamicallyAccessed(type, DamEvents, name);
        foreach (var e in matched)
        {
            if (e.AddMethod is { } add) MarkDynamicallyAccessed(type, DamMethods, add.MetadataName);
            if (e.RemoveMethod is { } remove) MarkDynamicallyAccessed(type, DamMethods, remove.MetadataName);
            if (e.RaiseMethod is { } raise) MarkDynamicallyAccessed(type, DamMethods, raise.MetadataName);
        }
    }

    private ReflectionEntry? GetOrCreateDescriptorEntry(ITypeSymbol type)
    {
        if (_reflectionEntries.TryGetValue(type, out var existing)) return existing;
        try
        {
            var entry = new ReflectionEntry { Type = type, Mt = MetadataMethodTable(type) };
            _reflectionEntries[type] = entry;
            _reflectionOrder.Add(entry);
            return entry;
        }
        catch (CompileError) { return null; }
    }

    /// <summary>
    /// Applied after EmitMetadataRound() before reflection/nested-type tables finalize: publishes exact
    /// descriptor-kept nested types (without exposing siblings) and marks unkept member categories empty on
    /// partial descriptor types so GetMembers() does not throw NotSupportedException.
    /// </summary>
    private bool FinishIlDescriptors()
    {
        RegisterKnownMethodTables();
        var changed = false;
        var typeMtCount = _typeMts.Count;
        foreach (var (owner, nested) in _descriptorNestedTypes)
        {
            try
            {
                MetadataMethodTable(owner);
                MetadataMethodTable(nested);
            }
            catch (CompileError) { continue; }
            if (!_nestedTypes.TryGetValue(owner, out var kept))
            {
                _nestedTypes[owner] = kept = [];
                changed = true;
            }
            if (!kept.Contains(nested, SymbolEqualityComparer.Default))
            {
                kept.Add(nested);
                changed = true;
            }
        }

        if (_descriptorPartialTypes.Count == 0)
            return changed || _typeMts.Count != typeMtCount;

        foreach (var type in _descriptorPartialTypes)
            if (!type.IsGenericType || !TypeSubstitution.IsOpen(type))
                MarkPartialDescriptorTypeComplete(type);

        // Closed instantiations of open-generic descriptor types (e.g. OpenGen`1 -> OpenGen<int>) inherit partial
        // member visibility rules so GetConstructors/GetMembers on them return kept subsets without throwing.
        foreach (var (_, mtType) in _typeMts.ToArray())
            if (mtType is INamedTypeSymbol closed && !TypeSubstitution.IsOpen(closed)
                && _descriptorPartialTypes.Contains(closed.OriginalDefinition))
                MarkPartialDescriptorTypeComplete(closed);
        foreach (var key in _reflectionEntries.Keys.ToArray())
            if (key is INamedTypeSymbol closed && !TypeSubstitution.IsOpen(closed)
                && _descriptorPartialTypes.Contains(closed.OriginalDefinition))
                MarkPartialDescriptorTypeComplete(closed);

        return changed || _typeMts.Count != typeMtCount;

        void MarkPartialDescriptorTypeComplete(INamedTypeSymbol target)
        {
            var hadEntry = _reflectionEntries.ContainsKey(target);
            if (GetOrCreateDescriptorEntry(target) is { } entry)
            {
                var before = entry.Described;
                entry.Described |= RiPublicConstructors | RiNonPublicConstructors
                    | RiPublicMethods | RiNonPublicMethods
                    | RiPublicProperties | RiNonPublicProperties
                    | RiPublicFields | RiNonPublicFields;
                if (_eventsQueried)
                    entry.Described |= RiPublicEvents | RiNonPublicEvents;
                if (!hadEntry || entry.Described != before)
                    changed = true;
            }
            if (!_nestedTypes.ContainsKey(target))
            {
                _nestedTypes[target] = [];
                changed = true;
            }
        }
    }

    internal readonly record struct ParsedMethodSignature(string? ReturnType, string Name, int GenericArity, List<string>? Parameters, bool HasParens);

    internal static ParsedMethodSignature ParseMethodSignature(string signature)
    {
        var openParen = signature.IndexOf('(');
        string head = signature;
        List<string>? parameters = null;
        bool hasParens = openParen >= 0;
        if (hasParens)
        {
            var closeParen = signature.LastIndexOf(')');
            if (closeParen < openParen) return new ParsedMethodSignature(null, "", 0, null, false);
            head = signature[..openParen].Trim();
            var paramText = signature[(openParen + 1)..closeParen].Trim();
            parameters = paramText.Length == 0 ? [] : SplitTopLevelComma(paramText);
        }

        var (returnType, rawName) = SplitTypedMemberName(head);
        int arity = 0;
        var angle = rawName.IndexOf('<');
        if (angle >= 0 && rawName.EndsWith('>'))
        {
            arity = SplitTopLevelComma(rawName[(angle + 1)..^1]).Count;
            rawName = rawName[..angle];
        }
        else
        {
            var backtick = rawName.LastIndexOf("``", StringComparison.Ordinal);
            if (backtick >= 0 && int.TryParse(rawName[(backtick + 2)..], out var parsedArity))
            {
                arity = parsedArity;
                rawName = rawName[..backtick];
            }
            else
            {
                var singleBacktick = rawName.LastIndexOf('`');
                if (singleBacktick >= 0 && int.TryParse(rawName[(singleBacktick + 1)..], out var parsedSingleArity))
                {
                    arity = parsedSingleArity;
                    rawName = rawName[..singleBacktick];
                }
            }
        }
        return new ParsedMethodSignature(returnType, rawName.Trim(), arity, parameters, hasParens);
    }

    internal static bool MethodSignatureMatches(IMethodSymbol method, ParsedMethodSignature sig, bool matchGenericArity = false)
    {
        if (matchGenericArity && sig.HasParens ? method.Arity != sig.GenericArity : sig.GenericArity > 0 && method.Arity != sig.GenericArity)
            return false;
        if (sig.ReturnType is not null && !TypeSignatureMatches(method.ReturnType, sig.ReturnType, method.ReturnsByRef || method.ReturnsByRefReadonly))
            return false;
        if (sig.Parameters is null) return true;
        if (method.Parameters.Length != sig.Parameters.Count) return false;
        for (int i = 0; i < method.Parameters.Length; i++)
        {
            var p = method.Parameters[i];
            if (!TypeSignatureMatches(p.Type, sig.Parameters[i], p.RefKind != RefKind.None)) return false;
        }
        return true;
    }

    private static bool ParametersMatch(IReadOnlyList<IParameterSymbol> parameters, string paramText)
    {
        var parts = string.IsNullOrWhiteSpace(paramText) ? [] : SplitTopLevelComma(paramText);
        if (parameters.Count != parts.Count) return false;
        for (int i = 0; i < parameters.Count; i++)
            if (!TypeSignatureMatches(parameters[i].Type, parts[i], parameters[i].RefKind != RefKind.None)) return false;
        return true;
    }

    internal static bool TypeSignatureMatches(ITypeSymbol type, string expected, bool isByRef = false)
    {
        var normExpected = NormalizeTypeSignature(expected);
        var formatted = NormalizeTypeSignature(FormatSignatureType(type) + (isByRef ? "&" : ""));
        if (string.Equals(formatted, normExpected, StringComparison.Ordinal)) return true;
        if (type is ITypeParameterSymbol tp)
        {
            if (tp.TypeParameterKind == TypeParameterKind.Method && (normExpected == $"!!{tp.Ordinal}" || normExpected == $"``{tp.Ordinal}")) return true;
            if (tp.TypeParameterKind == TypeParameterKind.Type && (normExpected == $"!{tp.Ordinal}" || normExpected == $"`{tp.Ordinal}")) return true;
            if (normExpected == $"!{tp.Ordinal}" || normExpected == $"!!{tp.Ordinal}") return true;
        }
        return false;
    }

    private static string FormatSignatureType(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol arr => FormatSignatureType(arr.ElementType) + (arr.IsSZArray ? "[]" : "[" + new string(',', arr.Rank - 1) + "]"),
        IPointerTypeSymbol ptr => FormatSignatureType(ptr.PointedAtType) + "*",
        INamedTypeSymbol named => FormatIllinkTypeName(named, includeTypeArgs: named.IsGenericType && !named.IsDefinition && !named.IsUnboundGenericType),
        ITypeParameterSymbol tp => tp.Name,
        _ => type.ToDisplayString(),
    };

    private static string FormatIllinkTypeName(INamedTypeSymbol type, bool includeTypeArgs = false)
    {
        var sb = new StringBuilder();
        AppendChain(type);
        return sb.ToString();

        void AppendChain(INamedTypeSymbol current)
        {
            if (current.ContainingType is { } outer)
            {
                AppendChain(outer);
                sb.Append('/');
            }
            else
            {
                var ns = current.ContainingNamespace;
                if (ns is { IsGlobalNamespace: false })
                    sb.Append(ns.ToDisplayString()).Append('.');
            }
            sb.Append(current.MetadataName);
            if (includeTypeArgs && current.TypeArguments.Length > 0 && !current.IsUnboundGenericType && !current.IsDefinition)
                sb.Append('<').Append(string.Join(',', current.TypeArguments.Select(FormatSignatureType))).Append('>');
        }
    }

    private static string NormalizeTypeSignature(string s)
    {
        s = s.Trim();
        if (s.StartsWith("ref ", StringComparison.Ordinal) || s.StartsWith("out ", StringComparison.Ordinal)) s = s[4..].Trim() + "&";
        else if (s.StartsWith("in ", StringComparison.Ordinal)) s = s[3..].Trim() + "&";
        var suffix = "";
        while (s.EndsWith('&') || s.EndsWith('*') || s.EndsWith("[]", StringComparison.Ordinal))
        {
            if (s.EndsWith("[]", StringComparison.Ordinal)) { suffix = "[]" + suffix; s = s[..^2].Trim(); }
            else { suffix = s[^1] + suffix; s = s[..^1].Trim(); }
        }
        s = s switch
        {
            "void" => "System.Void",
            "bool" => "System.Boolean",
            "byte" => "System.Byte",
            "sbyte" => "System.SByte",
            "char" => "System.Char",
            "short" => "System.Int16",
            "ushort" => "System.UInt16",
            "int" => "System.Int32",
            "uint" => "System.UInt32",
            "long" => "System.Int64",
            "ulong" => "System.UInt64",
            "nint" => "System.IntPtr",
            "nuint" => "System.UIntPtr",
            "float" => "System.Single",
            "double" => "System.Double",
            "decimal" => "System.Decimal",
            "string" => "System.String",
            "object" => "System.Object",
            _ => s.Replace(" ", "").Replace('+', '/'),
        };
        return s + suffix;
    }

    private static (string? ReturnType, string MemberName) SplitTypedMemberName(string text)
    {
        text = text.Trim();
        int angle = 0, paren = 0, bracket = 0, lastSpace = -1;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<': angle++; break;
                case '>': angle--; break;
                case '(': paren++; break;
                case ')': paren--; break;
                case '[': bracket++; break;
                case ']': bracket--; break;
                case ' ' or '\t' when angle == 0 && paren == 0 && bracket == 0: lastSpace = i; break;
            }
        }
        return lastSpace < 0 ? (null, text) : (text[..lastSpace].Trim(), text[(lastSpace + 1)..].Trim());
    }

    private static List<string> SplitTopLevelComma(string text)
    {
        List<string> result = [];
        int angle = 0, paren = 0, bracket = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<': angle++; break;
                case '>': angle--; break;
                case '(': paren++; break;
                case ')': paren--; break;
                case '[': bracket++; break;
                case ']': bracket--; break;
                case ',' when angle == 0 && paren == 0 && bracket == 0:
                    result.Add(text[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }
        result.Add(text[start..].Trim());
        return result;
    }

    private static string AssemblySimpleName(string fullname)
    {
        var comma = fullname.IndexOf(',');
        return (comma >= 0 ? fullname[..comma] : fullname).Trim();
    }

    private static IEnumerable<INamedTypeSymbol> AllNamespaceTypes(INamespaceSymbol ns)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol inner)
            {
                foreach (var t in AllNamespaceTypes(inner)) yield return t;
            }
            else if (member is INamedTypeSymbol type)
            {
                foreach (var t in NestedAndSelf(type)) yield return t;
            }
        }

        static IEnumerable<INamedTypeSymbol> NestedAndSelf(INamedTypeSymbol type)
        {
            yield return type;
            foreach (var inner in type.GetTypeMembers())
                foreach (var t in NestedAndSelf(inner)) yield return t;
        }
    }
}
