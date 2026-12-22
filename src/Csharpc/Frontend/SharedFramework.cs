using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Csharpc.Frontend;

/// <summary>
/// The implementation assemblies of the .NET shared framework (shared/Microsoft.NETCore.App/&lt;ver&gt;),
/// read with System.Reflection.Metadata. User code binds against reference assemblies, where e.g.
/// List&lt;T&gt; lives in System.Collections.dll; at run time .NET resolves it through type forwards to
/// System.Private.CoreLib, and that is what Type.Assembly reports. Following the same forwards at
/// compile time gives csharpc the identical answer (and works when csharpc itself runs as NativeAOT).
/// </summary>
public static class SharedFramework
{
    private sealed class IndexedAssembly
    {
        public PEReader Pe { get; }
        public MetadataReader Metadata { get; }
        public string AssemblyFullName { get; }
        public Dictionary<(string Ns, string Name), TypeDefinitionHandle> Types { get; }
        public Dictionary<(string Ns, string Name), string?> ExportedTo { get; }

        public IndexedAssembly(PEReader pe, MetadataReader metadata)
        {
            Pe = pe;
            Metadata = metadata;
            AssemblyFullName = metadata.GetAssemblyDefinition().GetAssemblyName().FullName;
            Types = new Dictionary<(string Ns, string Name), TypeDefinitionHandle>(metadata.TypeDefinitions.Count);
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if (type.GetDeclaringType().IsNil)
                    Types.TryAdd((metadata.GetString(type.Namespace), metadata.GetString(type.Name)), handle);
            }
            ExportedTo = new Dictionary<(string Ns, string Name), string?>(metadata.ExportedTypes.Count);
            foreach (var handle in metadata.ExportedTypes)
            {
                var exported = metadata.GetExportedType(handle);
                var key = (metadata.GetString(exported.Namespace), metadata.GetString(exported.Name));
                if (!ExportedTo.ContainsKey(key))
                    ExportedTo[key] = exported.Implementation.Kind == HandleKind.AssemblyReference
                        ? metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name)
                        : null;
            }
        }
    }

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<string, IndexedAssembly?> s_readers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string, string, string), string?> s_cache = [];
    private static string? s_directory;
    private static bool s_searched;

    /// <summary>Override with CSHARPC_SHARED_FRAMEWORK=&lt;directory containing System.Private.CoreLib.dll&gt;.</summary>
    public static string? Directory
    {
        get
        {
            lock (s_lock)
            {
                if (!s_searched) { s_directory = Find(); s_searched = true; }
                return s_directory;
            }
        }
    }

    private static string? s_productVersion;

    /// <summary>
    /// The runtime's public product version, as .NET reports it (RuntimeInformation.FrameworkDescription,
    /// Environment.Version) and as NuGet versions the matching runtime packs: the shared framework directory's
    /// name ("11.0.0", "11.0.0-rc.2.26504.105"). Not System.Private.CoreLib's [AssemblyInformationalVersion]:
    /// for a stable release that carries the internal build label ("11.0.0-rtm.26529.118+commit"), which .NET
    /// does not show and NuGet does not publish (the NativeAOT pack 11.0.0 could not be restored under that
    /// name). The attribute is the fallback only for a framework directory not named after its version.
    /// </summary>
    public static string? ProductVersion
    {
        get
        {
            lock (s_lock)
                if (s_productVersion is not null) return s_productVersion;
            if (Directory is not { } dir) return null;
            string version = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
            if (version.Length == 0 || !char.IsAsciiDigit(version[0])) version = InformationalVersion(dir) ?? version;
            if (version.IndexOf('+') is var plus and >= 0) version = version[..plus];
            lock (s_lock) return s_productVersion = version;
        }
    }

    private static string? InformationalVersion(string dir)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(Path.Combine(dir, "System.Private.CoreLib.dll")));
            var md = pe.GetMetadataReader();
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = md.GetCustomAttribute(h);
                var type = attribute.Constructor.Kind switch
                {
                    HandleKind.MethodDefinition => md.GetString(md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType()).Name),
                    HandleKind.MemberReference when md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is { Kind: HandleKind.TypeReference } parent
                        => md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name),
                    _ => null,
                };
                if (type != "AssemblyInformationalVersionAttribute") continue;
                var blob = md.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() == 1) return blob.ReadSerializedString(); // after the prolog
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { }
        return null;
    }

    /// <summary>
    /// Another shared framework of the same installation (Microsoft.AspNetCore.App): the directory next to
    /// <see cref="Directory"/> with the same version, else that framework's newest 11.x; null if absent.
    /// </summary>
    public static string? DirectoryOf(string framework)
    {
        if (Directory is not { } netcore) return null;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(netcore)));
        if (root is null) return null;
        var frameworkRoot = Path.Combine(root, framework);
        var same = Path.Combine(frameworkRoot, Path.GetFileName(Path.TrimEndingDirectorySeparator(netcore)));
        if (System.IO.Directory.Exists(same)) return same;
        if (!System.IO.Directory.Exists(frameworkRoot)) return null;
        return System.IO.Directory.EnumerateDirectories(frameworkRoot)
            .Where(d => Path.GetFileName(d).StartsWith("11.", StringComparison.Ordinal))
            .OrderByDescending(d => RoslynFrontend.ParseVersion(Path.GetFileName(d)))
            .ThenByDescending(d => !Path.GetFileName(d).Contains('-'))
            .ThenByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Assembly.FullName of the assembly that defines the top-level type <paramref name="ns"/>.<paramref name="name"/>
    /// (metadata name, e.g. "List`1"), starting from the reference assembly Roslyn bound it in and
    /// following type forwards; null when it can't be found.
    /// </summary>
    public static string? DefiningAssembly(string assemblyName, string ns, string name)
    {
        lock (s_lock)
        {
            if (s_cache.TryGetValue((assemblyName, ns, name), out var known)) return known;
            return s_cache[(assemblyName, ns, name)] = Resolve(assemblyName, ns, name, depth: 0);
        }
    }

    private static string? Resolve(string assemblyName, string ns, string name, int depth)
    {
        if (depth > 8 || Assembly(assemblyName) is not { } asm) return null;
        if (asm.Types.ContainsKey((ns, name))) return asm.AssemblyFullName;
        if (asm.ExportedTo.TryGetValue((ns, name), out var target))
            return target is null ? null : Resolve(target, ns, name, depth + 1);
        return null;
    }

    private static readonly Dictionary<(string, string, string), string[]?> s_fieldOrder = [];

    /// <summary>
    /// Field names of the top-level type <paramref name="ns"/>.<paramref name="name"/> in declaration order,
    /// read from the implementation assembly that defines it (following type forwards from
    /// <paramref name="assemblyName"/>); null when it can't be found. Reference assemblies list members
    /// alphabetically, but .NET resolves enum aliases (TypeAttributes.NotPublic = AnsiClass = 0) by the
    /// implementation's order.
    /// </summary>
    public static string[]? FieldOrder(string assemblyName, string ns, string name)
    {
        lock (s_lock)
        {
            if (s_fieldOrder.TryGetValue((assemblyName, ns, name), out var known)) return known;
            return s_fieldOrder[(assemblyName, ns, name)] = FindFields(assemblyName, ns, name, depth: 0);
        }
    }

    private static string[]? FindFields(string assemblyName, string ns, string name, int depth)
    {
        if (depth > 8 || Assembly(assemblyName) is not { } asm) return null;
        if (asm.Types.TryGetValue((ns, name), out var handle))
        {
            var reader = asm.Metadata;
            return [.. reader.GetTypeDefinition(handle).GetFields().Select(f => reader.GetString(reader.GetFieldDefinition(f).Name))];
        }
        if (asm.ExportedTo.TryGetValue((ns, name), out var target))
            return target is null ? null : FindFields(target, ns, name, depth + 1);
        return null;
    }

    private static readonly Dictionary<(string, string), TypeInterfaces?> s_interfaceSignatures = [];

    /// <summary>
    /// The interfaces the implementation assembly declares for <paramref name="fullName"/> ("Ns.Name`1",
    /// "Ns.Outer+Inner"), in metadata order, with their type arguments, following type forwards from
    /// <paramref name="assemblyName"/>; null when it can't be found. Unlike the reference assemblies,
    /// this includes interfaces internal to the framework (int's IBinaryIntegerParseAndFormatInfo&lt;int&gt;),
    /// which Type.GetInterfaces reports too.
    /// </summary>
    public static TypeInterfaces? InterfacesOf(string assemblyName, string fullName)
    {
        lock (s_lock)
        {
            if (s_interfaceSignatures.TryGetValue((assemblyName, fullName), out var known)) return known;
            return s_interfaceSignatures[(assemblyName, fullName)] = FindInterfaceSignatures(assemblyName, fullName, depth: 0);
        }
    }

    private static TypeInterfaces? FindInterfaceSignatures(string assemblyName, string fullName, int depth)
    {
        if (depth > 8 || Assembly(assemblyName) is not { } asm) return null;
        var reader = asm.Metadata;
        var names = fullName.Split('+');
        var dot = names[0].LastIndexOf('.');
        var (ns, name) = dot < 0 ? ("", names[0]) : (names[0][..dot], names[0][(dot + 1)..]);
        if (asm.Types.TryGetValue((ns, name), out var handle))
        {
            var type = reader.GetTypeDefinition(handle);
            for (var i = 1; i < names.Length; i++)
            {
                var nested = type.GetNestedTypes().Select(reader.GetTypeDefinition).Where(n => reader.StringComparer.Equals(n.Name, names[i])).ToList();
                if (nested.Count != 1) return null;
                type = nested[0];
            }
            var provider = new SignatureProvider();
            var interfaces = new List<MetadataTypeSig>();
            foreach (var impl in type.GetInterfaceImplementations())
            {
                var itf = reader.GetInterfaceImplementation(impl).Interface;
                interfaces.Add(itf.Kind switch
                {
                    HandleKind.TypeDefinition => provider.GetTypeFromDefinition(reader, (TypeDefinitionHandle)itf, 0),
                    HandleKind.TypeReference => provider.GetTypeFromReference(reader, (TypeReferenceHandle)itf, 0),
                    HandleKind.TypeSpecification => provider.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)itf, 0),
                    _ => new MetadataUnsupported(),
                });
            }
            var variances = type.GetGenericParameters().Select(p => (int)(reader.GetGenericParameter(p).Attributes & GenericParameterAttributes.VarianceMask)).ToList();
            return new TypeInterfaces(interfaces, assemblyName, variances);
        }
        if (names.Length > 1) return null; // a nested type is forwarded with its declaring type
        if (asm.ExportedTo.TryGetValue((ns, name), out var target))
            return target is null ? null : FindInterfaceSignatures(target, fullName, depth + 1);
        return null;
    }

    /// <summary>Decodes metadata type signatures into <see cref="MetadataTypeSig"/> trees.</summary>
    private sealed class SignatureProvider : ISignatureTypeProvider<MetadataTypeSig, object?>
    {
        public MetadataTypeSig GetPrimitiveType(PrimitiveTypeCode typeCode) => new MetadataPrimitive(typeCode);

        public MetadataTypeSig GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            var declaring = type.GetDeclaringType();
            return new MetadataNamed(reader.GetString(type.Namespace), reader.GetString(type.Name),
                declaring.IsNil ? null : (MetadataNamed)GetTypeFromDefinition(reader, declaring, 0), []);
        }

        public MetadataTypeSig GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            var declaring = type.ResolutionScope.Kind == HandleKind.TypeReference
                ? (MetadataNamed)GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0) : null;
            return new MetadataNamed(reader.GetString(type.Namespace), reader.GetString(type.Name), declaring, []);
        }

        public MetadataTypeSig GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public MetadataTypeSig GetGenericInstantiation(MetadataTypeSig genericType, System.Collections.Immutable.ImmutableArray<MetadataTypeSig> typeArguments) =>
            genericType is MetadataNamed named ? named with { Arguments = typeArguments } : new MetadataUnsupported();

        public MetadataTypeSig GetGenericTypeParameter(object? genericContext, int index) => new MetadataGenericParameter(index);
        public MetadataTypeSig GetGenericMethodParameter(object? genericContext, int index) => new MetadataUnsupported();
        public MetadataTypeSig GetSZArrayType(MetadataTypeSig elementType) => new MetadataArray(elementType, 0);
        public MetadataTypeSig GetArrayType(MetadataTypeSig elementType, ArrayShape shape) => new MetadataArray(elementType, shape.Rank);
        public MetadataTypeSig GetPointerType(MetadataTypeSig elementType) => new MetadataPointer(elementType);
        public MetadataTypeSig GetByReferenceType(MetadataTypeSig elementType) => new MetadataUnsupported();
        public MetadataTypeSig GetFunctionPointerType(MethodSignature<MetadataTypeSig> signature) => new MetadataUnsupported();
        public MetadataTypeSig GetModifiedType(MetadataTypeSig modifier, MetadataTypeSig unmodifiedType, bool isRequired) => unmodifiedType;
        public MetadataTypeSig GetPinnedType(MetadataTypeSig elementType) => new MetadataUnsupported();
    }

    private static IndexedAssembly? Assembly(string assemblyName)
    {
        if (s_readers.TryGetValue(assemblyName, out var cached)) return cached;
        IndexedAssembly? entry = null;
        if (assemblyName.Length > 0 && assemblyName.IndexOfAny(['/', '\\', ':', '\0']) < 0 && !assemblyName.Contains("..", StringComparison.Ordinal)
            && Directory is { } dir && Path.Combine(dir, assemblyName + ".dll") is var path && File.Exists(path))
        {
            // Kept open for the compiler's lifetime: a handful of small framework assemblies.
            // Retain the PEReader alongside its MetadataReader so GC cannot finalize the backing memory block.
            PEReader? pe = null;
            try
            {
                pe = new PEReader(File.OpenRead(path));
                if (pe.HasMetadata) entry = new IndexedAssembly(pe, pe.GetMetadataReader());
                else pe.Dispose();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                pe?.Dispose();
            }
        }
        s_readers[assemblyName] = entry;
        return entry;
    }

    private static string? Find()
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_SHARED_FRAMEWORK") is { Length: > 0 } explicitDir) return explicitDir;
        // Running on the JIT: the framework csharpc itself runs on is .NET 11's.
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        if (runtimeDir.Length > 0 && File.Exists(Path.Combine(runtimeDir, "System.Private.CoreLib.dll"))
            && Path.GetFileName(Path.TrimEndingDirectorySeparator(runtimeDir)).StartsWith("11.", StringComparison.Ordinal))
            return runtimeDir;
        // A release bundle (NativeAOT csharpc) carries the framework's managed assemblies next to the executable
        // (Csharpc.csproj, CsharpcBundleSharedFramework): the version its CsharpcUpstream.dll was cut from, so it wins over an
        // installed .NET of any version, and it is what a machine without one compiles from (#375).
        if (Newest11(AppContext.BaseDirectory) is { } bundled) return bundled;
        IEnumerable<string?> roots =
        [
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet11"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"),
            "/usr/share/dotnet", "/usr/lib/dotnet", "/usr/local/share/dotnet",
            Environment.GetEnvironmentVariable("ProgramFiles") is { } pf ? Path.Combine(pf, "dotnet") : null,
        ];
        return Newest11([.. roots]);
    }

    /// <summary>The newest shared/Microsoft.NETCore.App/11.* with a System.Private.CoreLib.dll under any of these roots.</summary>
    private static string? Newest11(params string?[] roots) =>
        roots.Where(r => r is not null && System.IO.Directory.Exists(Path.Combine(r, "shared", "Microsoft.NETCore.App")))
            .SelectMany(r => System.IO.Directory.EnumerateDirectories(Path.Combine(r!, "shared", "Microsoft.NETCore.App")))
            .Where(d => Path.GetFileName(d).StartsWith("11.", StringComparison.Ordinal) && File.Exists(Path.Combine(d, "System.Private.CoreLib.dll")))
            .OrderByDescending(d => RoslynFrontend.ParseVersion(Path.GetFileName(d)))
            .ThenByDescending(d => !Path.GetFileName(d).Contains('-'))
            .ThenByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .FirstOrDefault();
}

/// <summary>A type as a metadata signature names it (SharedFramework.InterfacesOf).</summary>
public abstract record MetadataTypeSig;

/// <summary>A named type: "Ns.Name`n" (nested: its declaring type's), with type arguments when instantiated.</summary>
public sealed record MetadataNamed(string Namespace, string Name, MetadataNamed? Declaring, IReadOnlyList<MetadataTypeSig> Arguments) : MetadataTypeSig
{
    public string FullName => Declaring is { } d ? d.FullName + "+" + Name : Namespace.Length > 0 ? Namespace + "." + Name : Name;
}

/// <summary>The type's own generic parameter #Index (outer types' parameters first, as metadata numbers them).</summary>
public sealed record MetadataGenericParameter(int Index) : MetadataTypeSig;
public sealed record MetadataPrimitive(PrimitiveTypeCode Code) : MetadataTypeSig;
/// <summary>An array; Rank 0: one-dimensional, zero-based.</summary>
public sealed record MetadataArray(MetadataTypeSig Element, int Rank) : MetadataTypeSig;
public sealed record MetadataPointer(MetadataTypeSig Element) : MetadataTypeSig;
/// <summary>Something csharpc doesn't map (by-refs, function pointers, method generic parameters).</summary>
public sealed record MetadataUnsupported : MetadataTypeSig;

/// <summary>A type's declared interfaces (metadata order), the assembly defining it, and its generic parameters' variance (1 out, 2 in).</summary>
public sealed record TypeInterfaces(IReadOnlyList<MetadataTypeSig> Interfaces, string Assembly, IReadOnlyList<int> Variances);
