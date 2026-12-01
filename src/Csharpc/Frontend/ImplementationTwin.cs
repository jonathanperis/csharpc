using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Csharpc.Frontend;

/// <summary>
/// A System.Private.* implementation assembly whose public types the reference pack defines in an assembly that stays bound
/// (System.Private.Uri: System.Uri, UriBuilder, UriKind... are System.Runtime's in the reference pack, and System.Runtime stays the
/// reference pack's because its implementation is a facade of CoreLib, which the corelib serves). Compiled from IL as it is, Roslyn would
/// see each such type twice (CS0433). Instead, the image Roslyn binds against has those types made non-public (the visibility bits of
/// their TypeDef rows, as <see cref="TwinReference"/> does), so the program and every other IL assembly bind to the reference pack's type,
/// and codegen maps that type to the implementation's, as it maps a CoreLib type to its slice or shadow (<see cref="Entries"/>,
/// CodeGen/CoreLib.cs). One definition of System.Uri for the program, the implementation's IL and the framework's other IL (System.Net.Http
/// names [System.Runtime]System.Uri). Nothing in it is library-specific: an implementation whose types the reference pack keeps in a
/// replaced twin (System.Private.Xml behind System.Xml.ReaderWriter, whose facade replaces the twin) has nothing to hide and is unchanged.
/// </summary>
internal static class ImplementationTwin
{
    private static IReadOnlyList<(string Real, string Assembly)> s_entries = [];

    /// <summary>
    /// The reference-pack types served by an implementation assembly of the current IL set: (metadata name, implementation assembly name).
    /// Set by <see cref="Il.IlAssemblySet.Load"/>.
    /// </summary>
    public static IReadOnlyList<(string Real, string Assembly)> Entries => s_entries;

    /// <summary>Whether the reference-pack type of this metadata name is served by an implementation assembly (one type to the program).</summary>
    public static bool Serves(string real) => s_entries.Any(e => e.Real == real);

    /// <summary>
    /// The image to bind against for each loaded assembly (by full path): a copy with the twin types hidden, or the image itself. Records
    /// <see cref="Entries"/> for the set.
    /// </summary>
    public static void Prepare(IReadOnlyList<(string Path, byte[] Image)> assemblies)
    {
        var entries = new List<(string, string)>();
        s_entries = entries;
        if (SharedFramework.Directory is not { } framework) return;
        var candidates = assemblies.Where(a => IsImplementation(a.Path, framework)).ToList();
        if (candidates.Count == 0) return;
        var loaded = assemblies.Select(a => Path.GetFileNameWithoutExtension(a.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The public top-level types of the reference assemblies that stay bound (no IL assembly of the set replaces them).
        var kept = KeptReferenceTypes(loaded);
        foreach (var (path, image) in candidates)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var hidden = Hide(image, kept);
            foreach (var type in hidden) entries.Add((type, name));
        }
    }

    private static bool IsImplementation(string path, string framework) =>
        Path.GetFileNameWithoutExtension(path) is var name
        && name.StartsWith("System.Private.", StringComparison.Ordinal) && name != "System.Private.CoreLib"
        && string.Equals(Path.GetFullPath(Path.GetDirectoryName(path)!), Path.GetFullPath(framework).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    private static HashSet<string> KeptReferenceTypes(HashSet<string> replaced)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in RoslynFrontend.ReferenceAssemblies().OfType<PortableExecutableReference>())
        {
            if (reference.FilePath is not { } file || replaced.Contains(Path.GetFileNameWithoutExtension(file))) continue;
            try
            {
                using var pe = new PEReader(File.OpenRead(file));
                var md = pe.GetMetadataReader();
                foreach (var h in md.TypeDefinitions)
                {
                    var t = md.GetTypeDefinition(h);
                    if (t.GetDeclaringType().IsNil && (t.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
                        names.Add(FullName(md, t));
                }
            }
            catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { }
        }
        return names;
    }

    private static string FullName(MetadataReader md, TypeDefinition t) =>
        md.GetString(t.Namespace) is { Length: > 0 } ns ? ns + "." + md.GetString(t.Name) : md.GetString(t.Name);

    /// <summary>Makes the public top-level types of the image that <paramref name="kept"/> names non-public, in place; returns their names.</summary>
    private static List<string> Hide(byte[] image, HashSet<string> kept)
    {
        var hidden = new List<string>();
        using var pe = new PEReader(ImmutableArray.Create(image));
        var md = pe.GetMetadataReader();
        var rows = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.TypeDef);
        var rowSize = md.GetTableRowSize(TableIndex.TypeDef);
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            if (!type.GetDeclaringType().IsNil || (type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
            var name = FullName(md, type);
            if (!kept.Contains(name)) continue;
            // TypeDef rows start with their 4-byte flags; TypeAttributes.VisibilityMask is the low 3 bits, 0 is NotPublic.
            image[rows + (MetadataTokens.GetRowNumber(handle) - 1) * rowSize] &= unchecked((byte)~0x07);
            hidden.Add(name);
        }
        return hidden;
    }
}
