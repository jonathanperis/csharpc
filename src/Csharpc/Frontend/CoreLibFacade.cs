using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Csharpc.Frontend;

/// <summary>
/// Programs bind against the reference pack, where System.Runtime & co. define the core types. A
/// framework assembly compiled from IL may instead name them in System.Private.CoreLib, the
/// implementation (System.Diagnostics.TraceSource's Trace.WriteLine(object)), and Roslyn then rejects
/// a call into it with CS0012 ("'Object' is defined in an assembly that is not referenced"). This
/// builds the missing piece: an assembly with System.Private.CoreLib's identity that only forwards each
/// of its public types to the reference assembly defining it — the shared framework's System.Runtime
/// forwards the other way — so both names unify to the reference pack's types (or the corelib's, for
/// the few public CoreLib types the pack leaves out). The same holds for any other System.Private.* assembly an IL
/// reference names that is not compiled from IL.
/// </summary>
internal static class CoreLibFacade
{
    private static readonly Dictionary<string, MetadataReference> s_facades = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_lock = new();

    /// <summary>
    /// A facade for each System.Private.* assembly an IL reference names that isn't itself compiled from IL
    /// (empty without a shared framework).
    /// </summary>
    public static IEnumerable<MetadataReference> For(IEnumerable<MetadataReference> ilReferences, IEnumerable<MetadataReference> referencePack)
    {
        var il = ilReferences.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>().ToList();
        var compiled = il.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = il.SelectMany(PrivateReferences).Where(n => !compiled.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0 || SharedFramework.Directory is not { } dir) return [];
        var result = new List<MetadataReference>();
        var basePaths = referencePack.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>().ToList();
        var activeCorelibPath = CoreLibAssembly.Current?.Path;
        var keySuffix = "|" + string.Join("|", basePaths.Select(Path.GetFileName)) + (activeCorelibPath is null ? "" : "|" + activeCorelibPath);
        (Dictionary<(string Ns, string Name), int> DefinedIn, List<(string Name, Version Version, byte[] PublicKey, string Culture)> References)? index = null;
        lock (s_lock)
        {
            foreach (var name in names)
            {
                // The facade forwards to the assemblies it is given, which differ when an implementation replaced a twin (TwinReference).
                var key = name + keySuffix;
                if (s_facades.TryGetValue(key, out var cached)) { result.Add(cached); continue; }
                var frameworkDllPath = Path.Combine(dir, name + ".dll");
                if (!File.Exists(frameworkDllPath)) continue;
                if (index is null)
                {
                    // The reference pack first; then the corelib, for public CoreLib types the pack doesn't have
                    // (System.Diagnostics.DebugProvider) that the corelib defines under the same name.
                    var paths = activeCorelibPath is null ? basePaths : [.. basePaths, activeCorelibPath];
                    index = IndexReferencePack(paths);
                }
                result.Add(s_facades[key] = Build(name, frameworkDllPath, index.Value.DefinedIn, index.Value.References));
            }
        }
        return result;
    }

    private static IEnumerable<string> PrivateReferences(string path) =>
        ReferencePackIndex.GetAssemblyReferences(path)
            .Where(n => n.StartsWith("System.Private.", StringComparison.Ordinal));

    private static (Dictionary<(string Ns, string Name), int> DefinedIn, List<(string Name, Version Version, byte[] PublicKey, string Culture)> References) IndexReferencePack(IReadOnlyList<string> referencePaths)
    {
        // Which reference assembly defines each public top-level type (the first one, if several do).
        var definedIn = new Dictionary<(string Ns, string Name), int>();
        var references = new List<(string Name, Version Version, byte[] PublicKey, string Culture)>(referencePaths.Count);
        foreach (var entry in ReferencePackIndex.Load(referencePaths, tolerateErrors: false))
        {
            if (entry is null) continue;
            int index = references.Count;
            references.Add((entry.Name, entry.Version, entry.PublicKey, entry.Culture));
            foreach (var typeName in entry.PublicTopLevelTypes)
                definedIn.TryAdd(typeName, index);
        }
        return (definedIn, references);
    }

    private static MetadataReference Build(string Name, string coreLibPath,
        Dictionary<(string Ns, string Name), int> definedIn,
        List<(string Name, Version Version, byte[] PublicKey, string Culture)> references)
    {

        using var coreLib = new PEReader(File.OpenRead(coreLibPath));
        var cmd = coreLib.GetMetadataReader();
        var definition = cmd.GetAssemblyDefinition();

        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(Name + ".dll"), metadata.GetOrAddGuid(new Guid("6e1d5b5a-2f43-4c1c-9a0e-0c5a1f0e7a11")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(Name), definition.Version, default,
            metadata.GetOrAddBlob(cmd.GetBlobBytes(definition.PublicKey)), AssemblyFlags.PublicKey, AssemblyHashAlgorithm.Sha1);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var referenceHandles = new Dictionary<int, AssemblyReferenceHandle>();
        AssemblyReferenceHandle ReferenceFor(int index)
        {
            if (referenceHandles.TryGetValue(index, out var handle)) return handle;
            var (name, version, publicKey, culture) = references[index];
            return referenceHandles[index] = metadata.AddAssemblyReference(metadata.GetOrAddString(name), version,
                culture.Length == 0 ? default : metadata.GetOrAddString(culture), metadata.GetOrAddBlob(publicKey),
                publicKey.Length > 0 ? AssemblyFlags.PublicKey : 0, default);
        }
        const TypeAttributes forwarder = (TypeAttributes)0x00200000; // tdForwarder (ECMA-335 II.23.1.15)
        foreach (var th in cmd.TypeDefinitions)
        {
            var t = cmd.GetTypeDefinition(th);
            if (!t.GetDeclaringType().IsNil || (t.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
            var ns = cmd.GetString(t.Namespace);
            var name = cmd.GetString(t.Name);
            if (!definedIn.TryGetValue((ns, name), out var index)) continue;
            metadata.AddExportedType(forwarder, metadata.GetOrAddString(ns), metadata.GetOrAddString(name), ReferenceFor(index), 0);
        }

        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: CorFlags.ILOnly, deterministicIdProvider: _ => new BlobContentId(Guid.Empty, 0));
        var blob = new BlobBuilder();
        builder.Serialize(blob);
        return MetadataReference.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(blob.ToArray()));
    }
}
