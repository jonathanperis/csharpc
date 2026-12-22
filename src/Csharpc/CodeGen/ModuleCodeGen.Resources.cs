using System.Text;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Data the program reads at startup that .NET takes from files next to the app: string resources
/// embedded in the IL assemblies (ResourceManager, SR.GetResourceString) and runtimeconfig.json's
/// configProperties (AppContext). Both are compiled in as one string constant each and decoded by
/// the corelib on first use (corelib/Resources.cs).
/// </summary>
/// <summary>An embedded resource of the program's own assembly with its bytes.</summary>
public sealed record ProgramResourceData(string Assembly, string Name, byte[] Bytes);

public sealed partial class ModuleCodeGen
{
    /// <summary>runtimeconfig.json configProperties (FrontendSettings.RuntimeConfig).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> RuntimeConfig { get; init; } = [];

    /// <summary>The program's own embedded resources (EmbeddedResource items, .resx already converted by the SDK).</summary>
    public IReadOnlyList<ProgramResourceData> ProgramResources { get; init; } = [];

    private string? _resourceBlob;
    private bool? _usesSystemResourceKeys;

    internal bool UsesSystemResourceKeys => _usesSystemResourceKeys ??=
        RuntimeConfig.LastOrDefault(kv => kv.Key == "System.Resources.UseSystemResourceKeys").Value is { } value
        && bool.TryParse(value, out var on) && on;

    private bool IsCoreLibStringResource(Csharpc.Frontend.Il.IlAssembly assembly, string resourceName) =>
        UsesSystemResourceKeys && (assembly.IsCoreLib || resourceName == "System.Private.CoreLib.Strings.resources");

    /// <summary>(base name, key, value) triples of every IL assembly's string resources.</summary>
    internal string ResourceStringsText()
    {
        // Resources an ILLink substitution removes under the program's feature switches stay out (ModuleCodeGen.IlSubstitutions.cs).
        // The texts of a library's SR getters are literals in the getters (ModuleCodeGen.ResourceLiterals.cs); its table is kept only when a lowered
        // method in that assembly looks texts up dynamically.
        return _resourceBlob ??= Encode(Il.Assemblies.SelectMany(a => a.ReadStringResources().Where(e =>
                !IsResourceRemoved(a, e.BaseName + ".resources")
                && !IsCoreLibStringResource(a, e.BaseName + ".resources")
                && (_srAssembliesNeeded.Contains(a) || a.IsCoreLib || !IsSrBaseName(e.BaseName))))
            .Concat(ProgramResources.Where(r => !IsProgramResourceRemoved(r.Assembly, r.Name))
                .SelectMany(r => Csharpc.Frontend.Il.IlAssembly.StringResources(r.Name, r.Bytes, r.Assembly)))
            .SelectMany(e => new[] { e.BaseName, e.Key, e.Value }));
    }

    private (bool NonString, bool Converter)? _storedResourceKinds;

    /// <summary>
    /// Which kinds of stored values the program's string resources include (corelib/Resources.cs): any non-string value ("\uFFFF\u0001type..."),
    /// and any DeserializingResourceReader creates with a TypeConverter or a (Stream) constructor ("...\u00023\u0001text", formats 2 and 4 too). Constants for the corelib: without the first,
    /// ResourceManager's object creation (date, time-span, Guid parsing, the TypeConverters) is dead code, and without the second TypeDescriptor
    /// is, so a program that only constructs a ResourceManager (an EventSource's manifest builder takes one) does not link them.
    /// </summary>
    private (bool NonString, bool Converter) StoredResourceKinds() => _storedResourceKinds ??= Scan(
        Il.Assemblies.SelectMany(a => a.ReadStringResources().Where(e =>
                !IsResourceRemoved(a, e.BaseName + ".resources")
                && !IsCoreLibStringResource(a, e.BaseName + ".resources"))).Select(e => e.Value)
            .Concat(ProgramResources.Where(r => !IsProgramResourceRemoved(r.Assembly, r.Name))
                .SelectMany(r => Csharpc.Frontend.Il.IlAssembly.StringResources(r.Name, r.Bytes, r.Assembly)).Select(e => e.Value)));

    private static (bool, bool) Scan(IEnumerable<string> values)
    {
        bool nonString = false, converter = false;
        foreach (var v in values)
            if (v.StartsWith("\uFFFF\u0001", StringComparison.Ordinal))
            {
                nonString = true;
                // Formats 2 (the converter's byte array) and 4 (a stream for the constructor, #300) need the same machinery as 3.
                if (v.Contains("\u00023\u0001", StringComparison.Ordinal) || v.Contains("\u00022\u0001", StringComparison.Ordinal)
                    || v.Contains("\u00024\u0001", StringComparison.Ordinal)) { converter = true; break; }
            }
        return (nonString, converter);
    }

    internal bool HasNonStringResources() => StoredResourceKinds().NonString;

    internal bool HasConverterResources() => StoredResourceKinds().Converter;

    /// <summary>
    /// Full names of the assemblies Assembly.Load can return (corelib/Reflection/Assembly.cs): the program's
    /// own and the IL assemblies, whose code is compiled in.
    /// </summary>
    internal LLVMValueRef LoadableAssembliesBlob(IrBuilder b)
    {
        var names = new List<string>();
        foreach (var unit in ProgramAssemblies)
        {
            var name = unit.IsRoot ? Compilation.AssemblyName ?? unit.Name : unit.Name;
            var version = unit.Version == "source" ? (unit.IsRoot ? Compilation.Assembly.Identity.Version.ToString() : null) : unit.Version ?? "1.0.0.0";
            if (version is not null) names.Add($"{name}, Version={version}, Culture=neutral, PublicKeyToken=null");
        }
        if (ProgramAssemblies.Count == 0 && ProgramAssemblyName(null) is { } single) names.Add(single);
        foreach (var assembly in Il.Assemblies)
            if (!assembly.IsCoreLib) names.Add(assembly.Symbol.Identity.GetDisplayName());
        return LoadStringLiteral(b, Encode(names.Distinct()), cold: true);
    }

    private LLVMValueRef _metadataAssembliesGlobal;
    private readonly HashSet<string> _assembliesNamedInTypeNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An assembly a constant Type.GetType name qualifies a type with ("System.Object, mscorlib"): NativeAOT keeps its scope.</summary>
    internal void NoteAssemblyNamedInTypeName(string simpleName)
    {
        if (simpleName.Length > 0) _assembliesNamedInTypeNames.Add(simpleName);
    }

    /// <summary>
    /// The other assemblies Assembly.Load finds by simple name, as NativeAOT's binder does: those whose metadata is compiled in (the
    /// assembly of any type with compiled code, such as System.Console's) and those a constant type name names. Known once lowering
    /// is done, so the string is a global FinishMetadataAssemblies fills.
    /// </summary>
    internal LLVMValueRef MetadataAssembliesBlob(IrBuilder b)
    {
        if (_metadataAssembliesGlobal.IsNull)
            _metadataAssembliesGlobal = Module.AddGlobal("csharpc.metadataassemblies", Llvm.Ptr, constant: true, linkage: LLVMLinkage.Private);
        return b.Load(Llvm.Ptr, _metadataAssembliesGlobal);
    }

    /// <summary>
    /// The implementation assembly that defines a type in the shared framework (System.Console for Console, even when csharpc
    /// serves it from the CoreLib slice), the program's, or an IL assembly's; null for CoreLib's own types.
    /// </summary>
    private string? MetadataAssemblyOf(INamedTypeSymbol definition)
    {
        if (CoreLib.IsCoreLib(definition) || definition.ContainingAssembly is not { } assembly) return null;
        if (SymbolEqualityComparer.Default.Equals(assembly, Compilation.Assembly)) return ProgramAssemblyName(definition);
        if (Il.Contains(assembly)) return assembly.Identity.GetDisplayName();
        var top = definition;
        while (top.ContainingType is { } outer) top = outer;
        var ns = top.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : "";
        return Frontend.SharedFramework.DefiningAssembly(Frontend.TwinReference.OriginalName(assembly.Identity.Name), ns, top.MetadataName);
    }

    private void FinishMetadataAssemblies()
    {
        if (_metadataAssembliesGlobal.IsNull) return;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var owners = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var fn in _functions.Keys)
            if (fn.ContainingType is { } owner && owners.Add(owner.OriginalDefinition))
                try
                {
                    // A corelib shadow's code is the BCL type's (System.Console's): its assembly is the one it stands for.
                    var real = CoreLib.Unmap(owner.OriginalDefinition) as INamedTypeSymbol ?? owner.OriginalDefinition;
                    if (MetadataAssemblyOf(real.OriginalDefinition) is { } full) names.Add(full);
                }
                catch (CompileError) { }
        foreach (var (_, described) in _typeMts)
            if (described is INamedTypeSymbol nt && owners.Add(nt.OriginalDefinition))
                try
                {
                    var real = CoreLib.Unmap(nt.OriginalDefinition) as INamedTypeSymbol ?? nt.OriginalDefinition;
                    if (MetadataAssemblyOf(real.OriginalDefinition) is { } full) names.Add(full);
                }
                catch (CompileError) { }
        // The program's own IL names the framework types it uses (Console behind an intrinsic call included): each TypeRef's
        // defining assembly has metadata in NativeAOT's image; a facade it only goes through (System.Runtime) has none.
        var seenTypeRefs = new HashSet<(string Scope, string Ns, string Name)>();
        foreach (var il in Il.Assemblies)
        {
            if (il.IsFramework || il.IsCoreLib) continue;
            var reader = il.Reader;
            foreach (var handle in reader.TypeReferences)
            {
                var typeRef = reader.GetTypeReference(handle);
                if (typeRef.ResolutionScope.Kind != System.Reflection.Metadata.HandleKind.AssemblyReference) continue;
                var scope = reader.GetString(reader.GetAssemblyReference((System.Reflection.Metadata.AssemblyReferenceHandle)typeRef.ResolutionScope).Name);
                var ns = reader.GetString(typeRef.Namespace);
                var name = reader.GetString(typeRef.Name);
                if (!seenTypeRefs.Add((scope, ns, name))) continue;
                try
                {
                    if (Frontend.SharedFramework.DefiningAssembly(scope, ns, name) is { } defining)
                        names.Add(defining);
                }
                catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { }
            }
        }
        foreach (var simple in _assembliesNamedInTypeNames)
            if (!names.Any(n => n.StartsWith(simple + ",", StringComparison.OrdinalIgnoreCase)))
                names.Add(simple switch
                {
                    "mscorlib" => "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089",
                    _ => simple,
                });
        Native.LLVMSetInitializer(_metadataAssembliesGlobal, StringLiteral(Encode(names)));
    }

    private string? _manifestIndex;
    private LLVMValueRef _manifestData;

    /// <summary>
    /// Assembly.GetManifestResourceStream / GetManifestResourceNames (corelib/Reflection/Assembly.cs): the IL
    /// assemblies' embedded resources, as (assembly full name, resource name, offset, length) quadruples
    /// into one read-only data global. Built only when the program reaches those members, so programs that
    /// don't read resources carry none of the bytes.
    /// </summary>
    internal LLVMValueRef ManifestResourceIndex(IrBuilder b)
    {
        BuildManifestResources();
        return LoadStringLiteral(b, _manifestIndex!, cold: true);
    }

    internal LLVMValueRef ManifestResourceData()
    {
        BuildManifestResources();
        return _manifestData;
    }

    private void BuildManifestResources()
    {
        if (_manifestIndex is not null) return;
        var fields = new List<string>();
        var data = new MemoryStream();
        foreach (var assembly in Il.Assemblies)
        {
            if (assembly.IsCoreLib) continue;
            var fullName = assembly.Symbol.Identity.GetDisplayName();
            foreach (var (name, bytes) in assembly.ReadManifestResources())
            {
                if (IsResourceRemoved(assembly, name) || IsCoreLibStringResource(assembly, name) || IsIllinkControlResource(assembly.Name, name)) continue;
                while (data.Length % 8 != 0) data.WriteByte(0); // each resource 8-byte aligned, as the PE resource directory is
                fields.AddRange([fullName, name, data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                data.Write(bytes);
            }
        }
        foreach (var resource in ProgramResources)
        {
            if (IsProgramResourceRemoved(resource.Assembly, resource.Name) || IsIllinkControlResource(resource.Assembly, resource.Name)) continue;
            while (data.Length % 8 != 0) data.WriteByte(0);
            var fullName = ProgramAssemblies.FirstOrDefault(u => u.Name == resource.Assembly) is { } unit
                ? $"{unit.Name}, Version={(unit.Version == "source" ? Compilation.Assembly.Identity.Version.ToString() : unit.Version ?? "1.0.0.0")}, Culture=neutral, PublicKeyToken=null"
                : $"{resource.Assembly}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
            fields.AddRange([fullName, resource.Name, data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                resource.Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            data.Write(resource.Bytes);
        }
        if (data.Length == 0) data.WriteByte(0);
        var init = Llvm.ConstBytes(data.ToArray());
        _manifestData = Module.AddGlobal(".manifest_resources", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetAlignment(_manifestData, 8);
        _manifestIndex = Encode(fields);
    }

    private static bool IsIllinkControlResource(string assemblyName, string resourceName)
    {
        var simple = AssemblySimpleName(assemblyName);
        foreach (var kind in new[] { "Substitutions", "Descriptors", "LinkAttributes", "Suppressions" })
            if (resourceName == $"ILLink.{kind}.xml" || resourceName == $"{simple}.ILLink.{kind}.xml")
                return true;
        return false;
    }

    private string? _moduleIds;

    /// <summary>
    /// (assembly full name, module name, MVID) of every IL assembly (Assembly.ManifestModule, corelib/Reflection/Assembly.cs):
    /// emitted only when the program reaches ManifestModule.
    /// </summary>
    internal LLVMValueRef ModuleVersionIdsBlob(IrBuilder b)
    {
        if (_moduleIds is null)
        {
            var fields = new List<string>();
            foreach (var assembly in Il.Assemblies)
            {
                if (assembly.IsCoreLib) continue;
                var module = assembly.Reader.GetModuleDefinition();
                fields.AddRange([assembly.Symbol.Identity.GetDisplayName(), assembly.Reader.GetString(module.Name),
                    assembly.Reader.GetGuid(module.Mvid).ToString("D")]);
            }
            _moduleIds = Encode(fields);
        }
        return LoadStringLiteral(b, _moduleIds, cold: true);
    }

    private string? _assemblyReferences;

    /// <summary>
    /// (assembly full name, number of references, their full names...) of every IL assembly, from its AssemblyRef
    /// table in metadata order (Assembly.GetReferencedAssemblies): emitted only when the program reaches it.
    /// </summary>
    internal LLVMValueRef AssemblyReferencesBlob(IrBuilder b)
    {
        if (_assemblyReferences is null)
        {
            var fields = new List<string>();
            // The program's own assembly: the references csc would write, from its emitted metadata.
            if (MainIl is null && ProgramAssemblyName(null) is { } programName && ProgramReferences() is { } programReferences)
            {
                fields.Add(programName);
                fields.Add(programReferences.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                fields.AddRange(programReferences);
            }
            foreach (var assembly in Il.Assemblies)
            {
                if (assembly.IsCoreLib) continue;
                var reader = assembly.Reader;
                var names = reader.AssemblyReferences.Select(h => reader.GetAssemblyReference(h).GetAssemblyName().FullName).ToList();
                fields.Add(assembly.Symbol.Identity.GetDisplayName());
                fields.Add(names.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                fields.AddRange(names);
            }
            _assemblyReferences = Encode(fields);
        }
        return LoadStringLiteral(b, _assemblyReferences, cold: true);
    }

    /// <summary>(name, value) pairs of the runtime configuration.</summary>
    internal LLVMValueRef AppContextBlob(IrBuilder b) => LoadStringLiteral(b, Encode(RuntimeConfig.SelectMany(kv => new[] { kv.Key, kv.Value })), cold: true);

    /// <summary>Fields as [length high 16 bits][length low 16 bits][chars] (CsharpcCoreLib.Blob decodes it).</summary>
    private static string Encode(IEnumerable<string> fields)
    {
        var sb = new StringBuilder();
        foreach (var f in fields)
        {
            sb.Append((char)(f.Length >> 16)).Append((char)(f.Length & 0xFFFF)).Append(f);
        }
        return sb.ToString();
    }
}
