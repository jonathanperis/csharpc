using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Csharpc.Frontend.Il;

/// <summary>
/// The assemblies csharpc compiles from IL (docs/adr/0010-il-frontend.md): DLLs referenced without
/// sources (`-r`, project &lt;Reference&gt; items). Roslyn binds the program against them as ordinary
/// metadata references; this class connects Roslyn's PE symbols to the metadata they came from, so
/// codegen can ask for a method's IL body and resolve the tokens inside it back to Roslyn symbols.
/// </summary>
public sealed class IlAssemblySet : IDisposable
{
    private readonly List<IlAssembly> _assemblies = [];
    private readonly Dictionary<IAssemblySymbol, IlAssembly> _bySymbol = new(SymbolEqualityComparer.Default);

    public IReadOnlyList<IlAssembly> Assemblies => _assemblies;

    /// <summary>The metadata references Roslyn binds against (one per assembly).</summary>
    public ImmutableArray<MetadataReference> References => [.. _assemblies.Select(a => a.Reference)];

    public static IlAssemblySet Empty { get; } = new();

    public bool IsEmpty => _assemblies.Count == 0;

    /// <summary>
    /// Assemblies other than the precompiled corelib (ADR 0015): libraries the program references, whose
    /// failures become stubs and whose types join class-hierarchy analysis (ADR 0010).
    /// </summary>
    public bool HasLibraries => _assemblies.Any(a => !a.IsCoreLib);

    /// <summary>True for symbols of the precompiled corelib assembly.</summary>
    public bool IsCoreLib(ISymbol? symbol) => OwnerOf(symbol) is { IsCoreLib: true };

    /// <summary>Opens and validates the assemblies; throws <see cref="InvalidOperationException"/> with a user-facing message.</summary>
    public static IlAssemblySet Load(IEnumerable<string> paths)
    {
        var set = new IlAssemblySet();
        var images = new List<(string Path, byte[] Image)>();
        foreach (var path in paths.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(path)) throw new InvalidOperationException($"referenced assembly '{path}' not found");
            images.Add((path, File.ReadAllBytes(path)));
        }
        // An implementation whose types the reference pack keeps in System.Runtime (System.Private.Uri) binds with them hidden (ImplementationTwin.cs).
        ImplementationTwin.Prepare(images);
        Dictionary<string, byte[]>? knownTokens = null;
        foreach (var (path, bytes) in images)
        {
            var image = ImmutableCollectionsMarshal.AsImmutableArray(bytes);
            var pe = new PEReader(image);
            AssemblyMetadata? patchedMetadata = null;
            GCHandle patchedHandle = default;
            try
            {
                if (!pe.HasMetadata) throw new InvalidOperationException($"'{path}' is not a .NET assembly");
                // ReadyToRun images (the shared framework) carry native code next to complete IL (ILLibrary);
                // C++/CLI mixed-mode assemblies have native method bodies instead.
                if (pe.PEHeaders.CorHeader is { } cor && (cor.Flags & (CorFlags.ILOnly | CorFlags.ILLibrary)) == 0)
                    throw new InvalidOperationException($"'{path}' contains native code (mixed-mode / C++/CLI assembly); not supported by csharpc");
                var reader = pe.GetMetadataReader();
                if (!reader.IsAssembly) throw new InvalidOperationException($"'{path}' is a module, not an assembly");
                if (IsReferenceAssembly(reader))
                    throw new InvalidOperationException($"'{path}' is a reference assembly (no method bodies); reference the implementation assembly instead");
                MetadataReference reference;
                if (AssemblyRefTokenPatcher.HasNilAssemblyRefToken(reader)
                    && AssemblyRefTokenPatcher.TryCreatePatchedReference(pe, reader, bytes, path, knownTokens ??= AssemblyRefTokenPatcher.CollectKnownTokens(images), out var patchedRef, out patchedMetadata, out patchedHandle))
                    reference = patchedRef;
                else
                    reference = MetadataReference.CreateFromImage(image, filePath: path);
                set._assemblies.Add(new IlAssembly(path, pe, reader, reference, patchedMetadata, patchedHandle));
            }
            catch
            {
                patchedMetadata?.Dispose();
                if (patchedHandle.IsAllocated) patchedHandle.Free();
                pe.Dispose();
                throw;
            }
        }
        return set;
    }

    private static bool IsReferenceAssembly(MetadataReader reader)
    {
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind == HandleKind.TypeReference
                && reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name) == "ReferenceAssemblyAttribute")
                return true;
        }
        return false;
    }

    /// <summary>Connects every assembly to its symbol in the compilation codegen uses.</summary>
    public void Bind(Compilation compilation)
    {
        _bySymbol.Clear();
        var referenced = new Dictionary<string, IAssemblySymbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in compilation.SourceModule.ReferencedAssemblySymbols) referenced.TryAdd(asm.Identity.Name, asm);
        foreach (var assembly in _assemblies)
        {
            var symbol = compilation.GetAssemblyOrModuleSymbol(assembly.Reference) as IAssemblySymbol
                ?? throw new InvalidOperationException($"'{assembly.Path}' was not loaded by the compilation");
            assembly.Bind(compilation, symbol, referenced);
            _bySymbol[symbol] = assembly;
        }
    }

    /// <summary>The IL assembly a symbol is defined in, or null for source/library symbols.</summary>
    public IlAssembly? OwnerOf(ISymbol? symbol) =>
        symbol?.ContainingAssembly is { } asm && _bySymbol.TryGetValue(asm, out var owner) ? owner : null;

    public bool Contains(IAssemblySymbol? assembly) => assembly is not null && _bySymbol.ContainsKey(assembly);

    public void Dispose()
    {
        foreach (var a in _assemblies) a.Dispose();
    }
}

/// <summary>A type in a signature: Roslyn type plus the signature-only shapes Roslyn has no type for.</summary>
public sealed record IlType(ITypeSymbol Type, bool IsByRef = false, bool IsPinned = false, ImmutableArray<INamedTypeSymbol> CallingConventionModifiers = default)
{
    public override string ToString() => (IsPinned ? "pinned " : "") + Type.ToDisplayString() + (IsByRef ? "&" : "");
}

/// <summary>Generic parameters visible in a signature: !n (the type's, outermost first) and !!n (the method's).</summary>
public readonly struct IlGenericContext : IEquatable<IlGenericContext>
{
    public ImmutableArray<ITypeSymbol> TypeParameters { get; }
    public ImmutableArray<ITypeSymbol> MethodParameters { get; }
    private readonly int _hash;

    public IlGenericContext(ImmutableArray<ITypeSymbol> typeParameters, ImmutableArray<ITypeSymbol> methodParameters)
    {
        TypeParameters = typeParameters.IsDefault ? [] : typeParameters;
        MethodParameters = methodParameters.IsDefault ? [] : methodParameters;
        if (TypeParameters.IsEmpty && MethodParameters.IsEmpty) { _hash = 0; return; }
        var hash = new HashCode();
        hash.Add(TypeParameters.Length);
        foreach (var t in TypeParameters) hash.Add(t, SymbolEqualityComparer.Default);
        hash.Add(MethodParameters.Length);
        foreach (var m in MethodParameters) hash.Add(m, SymbolEqualityComparer.Default);
        _hash = hash.ToHashCode();
    }

    public bool Equals(IlGenericContext other) =>
        _hash == other._hash && SameSequence(TypeParameters, other.TypeParameters) && SameSequence(MethodParameters, other.MethodParameters);

    public override bool Equals(object? obj) => obj is IlGenericContext other && Equals(other);

    public override int GetHashCode() => _hash;

    public static bool operator ==(IlGenericContext left, IlGenericContext right) => left.Equals(right);
    public static bool operator !=(IlGenericContext left, IlGenericContext right) => !left.Equals(right);

    private static bool SameSequence(ImmutableArray<ITypeSymbol> a, ImmutableArray<ITypeSymbol> b)
    {
        if (a.IsDefault) a = [];
        if (b.IsDefault) b = [];
        if (a == b) return true;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!SymbolEqualityComparer.Default.Equals(a[i], b[i])) return false;
        return true;
    }

    /// <summary>The context inside a definition: its containing types' parameters and its own.</summary>
    public static IlGenericContext For(ISymbol member)
    {
        var method = member as IMethodSymbol;
        var type = member as INamedTypeSymbol ?? member.ContainingType;
        var methodParams = method is null ? [] : method.OriginalDefinition.TypeParameters;
        return new IlGenericContext(TypeParametersOf(type?.OriginalDefinition),
            methodParams.IsEmpty ? [] : ImmutableArray<ITypeSymbol>.CastUp(methodParams));
    }

    public static ImmutableArray<ITypeSymbol> TypeParametersOf(INamedTypeSymbol? type)
    {
        if (type is null) return [];
        if (type.ContainingType is null)
            return type.TypeParameters.IsEmpty ? [] : ImmutableArray<ITypeSymbol>.CastUp(type.TypeParameters);
        var count = 0;
        for (var t = type; t is not null; t = t.ContainingType) count += t.TypeParameters.Length;
        if (count == 0) return [];
        if (count == type.TypeParameters.Length)
            return ImmutableArray<ITypeSymbol>.CastUp(type.TypeParameters);
        var chain = new List<INamedTypeSymbol>();
        for (var t = type; t is not null; t = t.ContainingType) chain.Add(t);
        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>(count);
        for (var i = chain.Count - 1; i >= 0; i--)
            foreach (var p in chain[i].TypeParameters) builder.Add(p);
        return builder.MoveToImmutable();
    }
}

/// <summary>Raised for metadata or IL that csharpc cannot (or will not) interpret.</summary>
public sealed class IlException(string message) : Exception(message);

/// <summary>One assembly compiled from IL: its PE image, metadata, and the token ↔ symbol mapping.</summary>
public sealed class IlAssembly : IDisposable, ISignatureTypeProvider<IlType, IlGenericContext>
{
    public string Path { get; }
    public PEReader Pe { get; }
    public MetadataReader Reader { get; }
    public MetadataReference Reference { get; }
    public IAssemblySymbol Symbol { get; private set; } = null!;
    public Compilation Compilation { get; private set; } = null!;
    public string Name => Reader.GetString(Reader.GetAssemblyDefinition().Name);

    /// <summary>The precompiled corelib (ADR 0015): lowered from IL, but with the source corelib's policies.</summary>
    public bool IsCoreLib { get; }

    /// <summary>An assembly of a shared framework (Microsoft.NETCore.App, Microsoft.AspNetCore.App) rather than a package or the program's own.</summary>
    public bool IsFramework { get; }

    /// <summary>Decoded bodies by generic definition (IlMethodBody.For).</summary>
    internal Dictionary<IMethodSymbol, IlMethodBody> DecodedBodies { get; } = new(SymbolEqualityComparer.Default);

    private Dictionary<string, IAssemblySymbol> _referenced = [];
    private readonly Dictionary<int, ISymbol?> _byToken = [];
    private readonly HashSet<TypeDefinitionHandle> _indexedTypes = [];
    private bool _allTokensIndexed;
    private readonly Dictionary<EntityHandle, INamedTypeSymbol> _typeRefs = [];
    private readonly Dictionary<(TypeSpecificationHandle, IlGenericContext), IlType> _typeSpecs = [];
    private readonly Dictionary<(EntityHandle, IlGenericContext), ISymbol> _members = [];

    private readonly AssemblyMetadata? _patchedMetadata;
    private readonly GCHandle _patchedMetadataHandle;

    internal IlAssembly(string path, PEReader pe, MetadataReader reader, MetadataReference reference, AssemblyMetadata? patchedMetadata = null, GCHandle patchedMetadataHandle = default)
    {
        Path = path;
        Pe = pe;
        Reader = reader;
        Reference = reference;
        _patchedMetadata = patchedMetadata;
        _patchedMetadataHandle = patchedMetadataHandle;
        IsCoreLib = Name == CoreLibAssembly.Name;
        var normalized = path.Replace('\\', '/');
        IsFramework = normalized.Contains("/shared/Microsoft.", StringComparison.Ordinal);
    }

    internal void Bind(Compilation compilation, IAssemblySymbol symbol, Dictionary<string, IAssemblySymbol> referenced)
    {
        Compilation = compilation;
        Symbol = symbol;
        _referenced = referenced;
        _byToken.Clear();
        _indexedTypes.Clear();
        _allTokensIndexed = false;
        _typeRefs.Clear();
        _typeSpecs.Clear();
        _members.Clear();
        DecodedBodies.Clear();
    }

    /// <summary>The assembly's embedded manifest resources (name, bytes), in metadata order; linked ones are skipped.</summary>
    public IEnumerable<(string Name, byte[] Bytes)> ReadManifestResources()
    {
        if (Pe.PEHeaders.CorHeader is not { } cor || cor.ResourcesDirectory.Size == 0) yield break;
        var directory = Pe.GetSectionData(cor.ResourcesDirectory.RelativeVirtualAddress);
        foreach (var handle in Reader.ManifestResources)
        {
            var resource = Reader.GetManifestResource(handle);
            if (!resource.Implementation.IsNil) continue; // linked or in another assembly
            var block = directory.GetReader((int)resource.Offset, directory.Length - (int)resource.Offset);
            yield return (Reader.GetString(resource.Name), block.ReadBytes(block.ReadInt32()));
        }
    }

    /// <summary>
    /// The string entries of the assembly's embedded `.resources` (System.Resources.ResourceReader
    /// format): (base name, key, value), the base name being the manifest resource name without
    /// ".resources" — what `new ResourceManager(typeof(X))` / `("Ns.Resources", assembly)` look up.
    /// Other value types (streams, byte arrays, serialized objects) are not included.
    /// </summary>
    public IEnumerable<(string BaseName, string Key, string Value)> ReadStringResources()
    {
        foreach (var (name, bytes) in ReadManifestResources())
            foreach (var entry in StringResources(name, bytes, $"{Name}.dll")) yield return entry;
    }

    /// <summary>
    /// The entries of one embedded resource, when it is a `.resources` file (others: none): the base name, the key and
    /// the string value, or, for an entry of another type, the marker NonStringPrefix + the type's name (so the runtime
    /// can tell GetString/GetObject why it has no text instead of reporting a missing key).
    /// </summary>
    public static IEnumerable<(string BaseName, string Key, string Value)> StringResources(string name, byte[] bytes, string owner)
    {
        if (!name.EndsWith(".resources", StringComparison.Ordinal)) yield break;
        List<ResourcesFile.Entry> entries;
        try { entries = [.. ResourcesFile.Read(bytes)]; }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or FormatException)
        {
            throw new IlException($"embedded resource '{name}' of {owner} is not in the .resources format: {ex.Message}");
        }
        var baseName = name[..^".resources".Length];
        foreach (var entry in entries)
        {
            // A preserialized user type is marked with "\u0002<format>" after the type name (3: the value is the type converter's
            // string, else a byte array, an activator stream or BinaryFormatter output the runtime can't create), so the runtime
            // can tell it from a primitive stored by type code and say how it is stored.
            // Literal string resources that happen to begin with NonStringPrefix or EscapedStringPrefix are escaped with EscapedStringPrefix.
            string encoded = entry.Text is not null
                ? (entry.Text.StartsWith(NonStringPrefix, StringComparison.Ordinal) || entry.Text.StartsWith(EscapedStringPrefix, StringComparison.Ordinal)
                    ? EscapedStringPrefix + entry.Text
                    : entry.Text)
                : NonStringPrefix + entry.TypeName + (entry.Format != 0 ? "\u0002" + entry.Format : "") + "\u0001" + entry.Value;
            yield return (baseName, entry.Name, encoded);
        }
    }

    /// <summary>Starts the value of a resource entry that is not a string: the prefix, the type's full name, U+0001 and the value's text (corelib/Resources.cs reads it).</summary>
    public const string NonStringPrefix = "\uFFFF\u0001";

    /// <summary>Escapes a literal string resource whose text starts with <see cref="NonStringPrefix"/> or this prefix itself.</summary>
    public const string EscapedStringPrefix = "\uFFFF\u0000";

    public void Dispose()
    {
        _patchedMetadata?.Dispose();
        if (_patchedMetadataHandle.IsAllocated) _patchedMetadataHandle.Free();
        Pe.Dispose();
    }

    // ======================================================================================
    // Definitions: token -> symbol (resolved lazily per declaring type)
    // ======================================================================================

    private void EnsureAllTokensIndexed()
    {
        if (_allTokensIndexed) return;
        _allTokensIndexed = true;
        void AddType(INamedTypeSymbol type)
        {
            if (type.MetadataToken != 0) _byToken[type.MetadataToken] = type;
            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol nested) AddType(nested);
                else if (member.MetadataToken != 0) _byToken.TryAdd(member.MetadataToken, member);
            }
        }
        void AddNamespace(INamespaceSymbol ns)
        {
            foreach (var member in ns.GetMembers())
                if (member is INamespaceSymbol child) AddNamespace(child);
                else if (member is INamedTypeSymbol type) AddType(type);
        }
        AddNamespace(Symbol.GlobalNamespace);
    }

    private INamedTypeSymbol? ResolveTypeDefinition(TypeDefinitionHandle typeHandle)
    {
        var token = MetadataTokens.GetToken(typeHandle);
        if (_byToken.TryGetValue(token, out var cached)) return cached as INamedTypeSymbol;
        var td = Reader.GetTypeDefinition(typeHandle);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
        {
            var outer = ResolveTypeDefinition(declaring);
            if (outer is null)
            {
                _byToken[token] = null;
                return null;
            }
            INamedTypeSymbol? found = null;
            foreach (var nested in outer.GetTypeMembers())
            {
                if (nested.MetadataToken != 0)
                {
                    _byToken[nested.MetadataToken] = nested;
                    if (nested.MetadataToken == token) found = nested;
                }
            }
            if (found is null) _byToken[token] = null;
            return found;
        }
        var name = Reader.GetString(td.Name);
        var ns = Reader.GetString(td.Namespace);
        if (ns.Length == 0 && name == "<Module>")
        {
            _byToken[token] = null;
            return null;
        }
        INamedTypeSymbol? symbol = null;
        if (!name.Contains('.') && !name.Contains('+'))
        {
            var full = ns.Length > 0 ? ns + "." + name : name;
            var candidate = Symbol.GetTypeByMetadataName(full);
            if (candidate is not null && candidate.MetadataToken == token) symbol = candidate;
        }
        if (symbol is null)
        {
            var container = Symbol.GlobalNamespace;
            if (ns.Length > 0)
            {
                foreach (var part in ns.Split('.'))
                {
                    INamespaceSymbol? next = null;
                    foreach (var child in container.GetNamespaceMembers())
                        if (child.Name == part) { next = child; break; }
                    if (next is null) { container = null; break; }
                    container = next;
                }
            }
            if (container is not null)
            {
                foreach (var candidate in container.GetTypeMembers())
                {
                    if (candidate.MetadataToken == token) { symbol = candidate; break; }
                }
            }
        }
        _byToken[token] = symbol;
        return symbol;
    }

    private void IndexTypeMembers(TypeDefinitionHandle typeHandle)
    {
        if (!_indexedTypes.Add(typeHandle)) return;
        if (ResolveTypeDefinition(typeHandle) is not { } owner) return;
        foreach (var member in owner.GetMembers())
        {
            if (member.MetadataToken == 0) continue;
            if (member is INamedTypeSymbol) _byToken[member.MetadataToken] = member;
            else _byToken.TryAdd(member.MetadataToken, member);
        }
    }

    public ISymbol? Definition(EntityHandle handle)
    {
        var token = MetadataTokens.GetToken(handle);
        if (_byToken.TryGetValue(token, out var cached)) return cached;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return ResolveTypeDefinition((TypeDefinitionHandle)handle);
            case HandleKind.MethodDefinition:
                IndexTypeMembers(Reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType());
                return _byToken.TryGetValue(token, out var method) ? method : (_byToken[token] = null);
            case HandleKind.FieldDefinition:
                IndexTypeMembers(Reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType());
                return _byToken.TryGetValue(token, out var field) ? field : (_byToken[token] = null);
            default:
                EnsureAllTokensIndexed();
                return _byToken.GetValueOrDefault(token);
        }
    }

    public TypeDefinitionHandle TypeHandle(INamedTypeSymbol type) =>
        MetadataTokens.TypeDefinitionHandle(MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(type.OriginalDefinition.MetadataToken)));

    public TypeDefinition TypeDefinitionOf(INamedTypeSymbol type) => Reader.GetTypeDefinition(TypeHandle(type));

    public MethodDefinition MethodDefinitionOf(IMethodSymbol method) =>
        Reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(method.OriginalDefinition.MetadataToken))));

    public PropertyDefinition PropertyDefinitionOf(IPropertySymbol property) =>
        Reader.GetPropertyDefinition(MetadataTokens.PropertyDefinitionHandle(MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(property.OriginalDefinition.MetadataToken))));

    public EventDefinition EventDefinitionOf(IEventSymbol e) =>
        Reader.GetEventDefinition(MetadataTokens.EventDefinitionHandle(MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(e.OriginalDefinition.MetadataToken))));

    public FieldDefinition FieldDefinitionOf(IFieldSymbol field) =>
        Reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(field.OriginalDefinition.MetadataToken))));

    /// <summary>
    /// One thing the module constructor (`&lt;Module&gt;..cctor`) does: call a static method, with no argument or with a new
    /// instance of a class (<c>newobj C::.ctor(); call M(C)</c>, a registration some generators emit).
    /// </summary>
    public sealed record ModuleConstructorStep(IMethodSymbol Method, IMethodSymbol? NewArgument);

    /// <summary>
    /// What the module constructor (`&lt;Module&gt;..cctor`, which Roslyn's symbols hide) does: for C#, call the
    /// [ModuleInitializer] methods in the order csc chose; also <c>newobj C::.ctor(); call M(C)</c>, and
    /// <c>ldnull; call GC.KeepAlive</c> (nothing). A module constructor doing anything else (IL weavers) is rejected rather
    /// than half run.
    /// </summary>
    public List<ModuleConstructorStep> ModuleConstructorSteps()
    {
        List<ModuleConstructorStep> steps = [];
        if (Reader.TypeDefinitions.Count == 0) return steps;
        var module = Reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)); // <Module> is always row 1
        foreach (var handle in module.GetMethods())
        {
            var definition = Reader.GetMethodDefinition(handle);
            if (!Reader.StringComparer.Equals(definition.Name, ".cctor") || definition.RelativeVirtualAddress == 0) continue;
            var instructions = IlDecoder.Decode(Pe.GetMethodBody(definition.RelativeVirtualAddress).GetILReader()).Where(i => i.OpCode != ILOpCode.Nop).ToList();
            IlException Unsupported(IlInstruction instruction) =>
                new($"the module constructor of {Name} does more than call module initializers ({instruction}); not supported by csharpc yet");
            for (var k = 0; k < instructions.Count; k++)
            {
                var instruction = instructions[k];
                switch (instruction.OpCode)
                {
                    case ILOpCode.Ret: break;
                    case ILOpCode.Call when Definition(MetadataTokens.EntityHandle(instruction.Token)) is IMethodSymbol { IsStatic: true, Parameters.Length: 0 } target:
                        steps.Add(new ModuleConstructorStep(target, null));
                        break;
                    // ldnull; call GC.KeepAlive(object): keeps nothing alive.
                    case ILOpCode.Ldnull when k + 1 < instructions.Count && instructions[k + 1].OpCode == ILOpCode.Call
                            && ResolveMember(instructions[k + 1].Token, default) is IMethodSymbol { Name: "KeepAlive", IsStatic: true, Parameters.Length: 1, ContainingType: { Name: "GC" } gc }
                            && gc.ContainingNamespace?.ToDisplayString() == "System":
                        k++;
                        break;
                    // newobj C::.ctor(); call static M(C)
                    case ILOpCode.Newobj when k + 1 < instructions.Count && instructions[k + 1].OpCode == ILOpCode.Call
                            && ResolveMember(instruction.Token, default) is IMethodSymbol { MethodKind: MethodKind.Constructor, Parameters.Length: 0, ContainingType: { TypeKind: TypeKind.Class, IsAbstract: false } created } constructor
                            && ResolveMember(instructions[k + 1].Token, default) is IMethodSymbol { IsStatic: true, Parameters.Length: 1, ReturnsVoid: true } registration
                            && registration.Parameters[0].RefKind == RefKind.None && !registration.IsGenericMethod
                            && (registration.Parameters[0].Type.SpecialType == SpecialType.System_Object
                                || created.AllInterfaces.Contains(registration.Parameters[0].Type, SymbolEqualityComparer.Default)
                                || InheritsFrom(created, registration.Parameters[0].Type)):
                        steps.Add(new ModuleConstructorStep(registration, constructor));
                        k++;
                        break;
                    default:
                        throw Unsupported(instruction);
                }
            }
        }
        return steps;

        static bool InheritsFrom(INamedTypeSymbol type, ITypeSymbol baseType)
        {
            for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
                if (SymbolEqualityComparer.Default.Equals(t, baseType)) return true;
            return false;
        }
    }

    /// <summary>Every method the module constructor calls (<see cref="ModuleConstructorSteps"/>): the roots it adds.</summary>
    public IEnumerable<IMethodSymbol> ModuleConstructorMethods() =>
        ModuleConstructorSteps().SelectMany(s => s.NewArgument is { } constructor ? [constructor, s.Method] : new[] { s.Method });

    /// <summary>The IL body of a method defined in this assembly (null: abstract, extern, runtime-implemented).</summary>
    public MethodBodyBlock? Body(IMethodSymbol method)
    {
        if (method.OriginalDefinition.MetadataToken == 0) throw new IlException($"'{method}' has no metadata definition (synthesized by Roslyn)");
        var definition = MethodDefinitionOf(method);
        return definition.RelativeVirtualAddress == 0 ? null : Pe.GetMethodBody(definition.RelativeVirtualAddress);
    }

    /// <summary>The initial data of a field with an RVA (array initializers, UTF-8 / span literals).</summary>
    public byte[] FieldData(IFieldSymbol field, int size)
    {
        var definition = FieldDefinitionOf(field);
        var rva = definition.GetRelativeVirtualAddress();
        if (rva == 0) throw new IlException($"field '{field}' has no initial data (RVA)");
        var block = Pe.GetSectionData(rva);
        if (block.Length < size) throw new IlException($"field '{field}': its RVA data is shorter than {size} bytes");
        return block.GetContent(0, size).ToArray();
    }

    /// <summary>
    /// Roslyn hides a field-like event's backing field (same name as the event) from its PE symbols;
    /// IL accessors still read and write it. The event symbol stands for the field (its storage slot).
    /// </summary>
    private IEventSymbol? EventOfBackingField(FieldDefinitionHandle handle)
    {
        var field = Reader.GetFieldDefinition(handle);
        var name = Reader.GetString(field.Name);
        return Definition(field.GetDeclaringType()) is INamedTypeSymbol owner
            ? owner.GetMembers(name).OfType<IEventSymbol>().FirstOrDefault()
            : null;
    }

    /// <summary>Does the event have a backing field (a field-like event compiled from C#)?</summary>
    public bool HasBackingField(IEventSymbol e)
    {
        var type = TypeDefinitionOf(e.ContainingType);
        foreach (var handle in type.GetFields())
            if (Reader.StringComparer.Equals(Reader.GetFieldDefinition(handle).Name, e.Name)) return true;
        return false;
    }

    /// <summary>The FieldDef behind a field-like event (the field named like the event), or null.</summary>
    public (FieldDefinitionHandle Handle, FieldDefinition Definition)? BackingFieldOf(IEventSymbol e)
    {
        var type = TypeDefinitionOf(e.ContainingType);
        foreach (var handle in type.GetFields())
        {
            var definition = Reader.GetFieldDefinition(handle);
            if (Reader.StringComparer.Equals(definition.Name, e.Name)) return (handle, definition);
        }
        return null;
    }

    /// <summary>Explicit class size (.size) of a type, 0 if none.</summary>
    public int ClassSize(INamedTypeSymbol type) => TypeDefinitionOf(type).GetLayout().Size;

    public string UserString(int token) => Reader.GetUserString(MetadataTokens.UserStringHandle(token & 0x00FFFFFF));

    // ======================================================================================
    // Tokens in method bodies -> symbols
    // ======================================================================================

    public ITypeSymbol ResolveType(int token, IlGenericContext context) => ResolveType(MetadataTokens.EntityHandle(token), context).Type;

    public IlType ResolveType(EntityHandle handle, IlGenericContext context)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return new IlType(Definition(handle) as INamedTypeSymbol
                    ?? throw new IlException($"type definition 0x{MetadataTokens.GetToken(handle):X8} has no symbol"));
            case HandleKind.TypeReference:
                return new IlType(ResolveTypeReference((TypeReferenceHandle)handle));
            case HandleKind.TypeSpecification:
                var spec = (TypeSpecificationHandle)handle;
                if (_typeSpecs.TryGetValue((spec, context), out var cachedSpec)) return cachedSpec;
                return _typeSpecs[(spec, context)] = Reader.GetTypeSpecification(spec).DecodeSignature(this, context);
            default:
                throw new IlException($"token 0x{MetadataTokens.GetToken(handle):X8} is not a type");
        }
    }

    private static readonly Dictionary<string, string> CoreLibInternalTypes =
        CsharpcCoreLibRedirects.CoreLibInternalTypes.StringComparers.ToDictionary(pair => pair.Upstream, pair => pair.CoreLib, StringComparer.Ordinal);

    private INamedTypeSymbol ResolveTypeReference(TypeReferenceHandle handle)
    {
        if (_typeRefs.TryGetValue(handle, out var cached)) return cached;
        var reference = Reader.GetTypeReference(handle);
        var name = Reader.GetString(reference.Name);
        var ns = Reader.GetString(reference.Namespace);
        var full = ns.Length > 0 ? ns + "." + name : name;
        INamedTypeSymbol? result;
        switch (reference.ResolutionScope.Kind)
        {
            case HandleKind.TypeReference:
                var outer = ResolveTypeReference((TypeReferenceHandle)reference.ResolutionScope);
                result = outer.GetTypeMembers().FirstOrDefault(t => t.MetadataName == name);
                break;
            case HandleKind.AssemblyReference:
                var assemblyName = Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
                if (!_referenced.TryGetValue(assemblyName, out var assembly))
                {
                    // The corelib bound from its sources (--corelib source, CSHARPC_CHECK_CORELIB): its types are in the binding compilation, not in an
                    // assembly of their own. The slice of CoreLib types (UpstreamSupport, the string comparers) calls them.
                    if (assemblyName == "CsharpcCoreLib" && Compilation.GetTypeByMetadataName(full) is { } fromSource)
                    {
                        result = fromSource;
                        break;
                    }
                    throw new IlException($"'{full}' is defined in assembly '{assemblyName}', which '{Name}' references but csharpc was not given (pass it with -r)");
                }
                result = assembly.GetTypeByMetadataName(full) ?? assembly.ResolveForwardedType(full) ?? Compilation.GetTypeByMetadataName(full);
                // System.RuntimeType, CoreLib's internal implementation of System.Type: csharpc's Type objects are all of one runtime class,
                // so framework IL that casts to it or names it in a signature (RuntimeTypeHandle's members) means System.Type.
                if (result is null && full == "System.RuntimeType" && assemblyName == "System.Private.CoreLib") result = Compilation.GetTypeByMetadataName("System.Type");
                // CoreLib's internal comparer family for string keys (OrderedDictionary, SortedSet... name it): csharpc's own types of the same shape,
                // as the slicer's profile redirects them (tools/il-first/slicer, "no special comparer").
                if (result is null && assemblyName == "System.Private.CoreLib" && CoreLibInternalTypes.TryGetValue(full, out var internalType))
                    result = Compilation.GetTypeByMetadataName(internalType);
                // Public CoreLib types absent from the reference pack (e.g. DeserializationToken) live under their upstream-slice or shadow name.
                if (result is null && assemblyName == "System.Private.CoreLib")
                {
                    if (UpstreamSlice.Entries.Count > 0
                        && SliceTwinMap(UpstreamSlice.Entries).TryGetValue(full, out var upstreamName)
                        && upstreamName.StartsWith("CsharpcCoreLib.Upstream.", StringComparison.Ordinal))
                        result = Compilation.GetTypeByMetadataName(upstreamName);
                    if (result is null)
                        foreach (var declaration in CoreLibAssembly.ShadowsOf(Compilation))
                        {
                            if (!declaration.MembersOnly && declaration.Real == full)
                            {
                                result = Compilation.GetTypeByMetadataName(declaration.Shadow);
                                break;
                            }
                        }
                }
                break;
            case HandleKind.ModuleDefinition:
                result = Symbol.GetTypeByMetadataName(full);
                break;
            default:
                throw new IlException($"type reference '{full}' with a {reference.ResolutionScope.Kind} scope (multi-module assembly)");
        }
        return _typeRefs[handle] = result ?? throw new IlException($"type '{full}' referenced by '{Name}' was not found");
    }

    /// <summary>
    /// A private field of a built-in type that the reference pack doesn't declare and CoreLib's IL reads or writes: Int128's and UInt128's
    /// <c>_lower</c> / <c>_upper</c>, decimal's <c>_flags</c> / <c>_hi32</c> / <c>_lo64</c>. csharpc lays these types out as .NET does (an
    /// LLVM i128, little-endian: the lower half at byte 0; decimal as { int, uint, ulong }), so the field is the value's bytes at
    /// <paramref name="offset"/> (FunctionCodeGen.BuiltinPrivateFields.cs). <paramref name="afterHeader"/> is true for a field of a built-in
    /// reference type (string's _stringLength and _firstChar, which the String members hosted from CoreLib IL read through `this`): its offset
    /// counts from the end of the object header (the method-table pointer), whose size follows the target's pointer size (csrt_String in
    /// src/runtime/csrt.h: { mt, int32 length, uint16 chars[] }).
    /// </summary>
    public bool IsBuiltinPrivateField(int token, IlGenericContext context, out int offset, out SpecialType type, out bool afterHeader)
    {
        (offset, type, afterHeader) = (0, SpecialType.None, false);
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return false;
        var reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
        if (reference.GetKind() != MemberReferenceKind.Field || reference.Parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition)) return false;
        var cmp = Reader.StringComparer;
        if (!cmp.Equals(reference.Name, "_lower") && !cmp.Equals(reference.Name, "_upper")
            && !cmp.Equals(reference.Name, "_flags") && !cmp.Equals(reference.Name, "_hi32") && !cmp.Equals(reference.Name, "_lo64")
            && !cmp.Equals(reference.Name, "m_value") && !cmp.Equals(reference.Name, "_dateData") && !cmp.Equals(reference.Name, "_ticks")
            && !cmp.Equals(reference.Name, "_stringLength") && !cmp.Equals(reference.Name, "_firstChar"))
            return false;
        var name = Reader.GetString(reference.Name);
        var owner = ResolveType(reference.Parent, context).Type;
        if (owner.SpecialType == SpecialType.System_String)
        {
            (offset, type, afterHeader) = name switch
            {
                "_stringLength" => (0, SpecialType.System_Int32, true),
                "_firstChar" => (4, SpecialType.System_Char, true),
                _ => (0, SpecialType.None, false),
            };
            return type != SpecialType.None;
        }
        (offset, type) = (owner, name) switch
        {
            (_, "_lower") when CodeGen.Int128Support.Is128(owner) => (0, SpecialType.System_UInt64),
            (_, "_upper") when CodeGen.Int128Support.Is128(owner) => (8, SpecialType.System_UInt64),
            ({ SpecialType: SpecialType.System_Decimal }, "_flags") => (0, SpecialType.System_Int32),
            ({ SpecialType: SpecialType.System_Decimal }, "_hi32") => (4, SpecialType.System_UInt32),
            ({ SpecialType: SpecialType.System_Decimal }, "_lo64") => (8, SpecialType.System_UInt64),
            // A primitive's own value (int.m_value, which the members hosted from its IL read through `this`), DateTime's _dateData and
            // TimeSpan's _ticks: csharpc's representation of each is that value itself.
            ({ SpecialType: >= SpecialType.System_Boolean and <= SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr }, "m_value") => (0, owner.SpecialType),
            ({ SpecialType: SpecialType.System_DateTime }, "_dateData") => (0, SpecialType.System_UInt64),
            (_, "_ticks") when CodeGen.BclValueTypes.IsTimeSpan(owner) => (0, SpecialType.System_Int64),
            _ => (0, SpecialType.None),
        };
        return type != SpecialType.None;
    }

    /// <summary>
    /// Span&lt;T&gt;'s and ReadOnlySpan&lt;T&gt;'s private fields (_reference, _length), which CoreLib's IL reads (string.CopyTo(Span&lt;char&gt;):
    /// `ref destination._reference`): csharpc's span is .NET's layout, { ref T, int } (TypeMapper), so they are its two members.
    /// </summary>
    public bool IsSpanPrivateField(int token, IlGenericContext context, out INamedTypeSymbol? span, out bool isReference)
    {
        (span, isReference) = (null, false);
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return false;
        var reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
        if (reference.GetKind() != MemberReferenceKind.Field || reference.Parent.Kind != HandleKind.TypeSpecification) return false;
        var cmp = Reader.StringComparer;
        var isRef = cmp.Equals(reference.Name, "_reference");
        if (!isRef && !cmp.Equals(reference.Name, "_length")) return false;
        if (ResolveType(reference.Parent, context).Type is not INamedTypeSymbol { MetadataName: "Span`1" or "ReadOnlySpan`1", ContainingType: null } owner
            || owner.ContainingNamespace is not { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
            return false;
        (span, isReference) = (owner, isRef);
        return true;
    }

    /// <summary>
    /// Vector128/256/512&lt;T&gt;'s private halves (_lower, _upper), which CoreLib's vector IL reads when hardware acceleration is false:
    /// csharpc keeps Vector128 as 16 bytes, Vector256 as 32 bytes (&lt;32 x i8&gt; on x64, [2 x &lt;16 x i8&gt;] elsewhere), and Vector512 as 64 bytes.
    /// </summary>
    public bool IsVectorPrivateField(int token, IlGenericContext context, out INamedTypeSymbol? vector, out int vectorBits, out bool isUpper)
    {
        (vector, vectorBits, isUpper) = (null, 0, false);
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return false;
        var reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
        if (reference.GetKind() != MemberReferenceKind.Field || reference.Parent.Kind != HandleKind.TypeSpecification) return false;
        var cmp = Reader.StringComparer;
        var upper = cmp.Equals(reference.Name, "_upper");
        if (!upper && !cmp.Equals(reference.Name, "_lower")) return false;
        if (ResolveType(reference.Parent, context).Type is not INamedTypeSymbol { ContainingType: null } owner
            || owner.ContainingNamespace?.ToDisplayString() != "System.Runtime.Intrinsics")
            return false;
        var bits = owner.MetadataName switch { "Vector128`1" => 128, "Vector256`1" => 256, "Vector512`1" => 512, _ => 0 };
        if (bits == 0) return false;
        (vector, vectorBits, isUpper) = (owner, bits, upper);
        return true;
    }

    /// <summary>A field, method or constructor token (FieldDef, MethodDef, MemberRef, MethodSpec).</summary>
    public ISymbol ResolveMember(int token, IlGenericContext context)
    {
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodDefinition)
            return Definition(handle) ?? throw new IlException($"member 0x{token:X8} has no symbol (unsupported signature?)");
        if (_members.TryGetValue((handle, context), out var cached)) return cached;
        ISymbol result = handle.Kind switch
        {
            HandleKind.MethodDefinition or HandleKind.FieldDefinition =>
                Definition(handle) ?? (handle.Kind == HandleKind.FieldDefinition ? EventOfBackingField((FieldDefinitionHandle)handle) : null)
                ?? throw new IlException($"member 0x{token:X8} has no symbol (unsupported signature?)"),
            HandleKind.MemberReference => ResolveMemberReference((MemberReferenceHandle)handle, context),
            HandleKind.MethodSpecification => ResolveMethodSpecification((MethodSpecificationHandle)handle, context),
            _ => throw new IlException($"token 0x{token:X8} is not a member"),
        };
        return _members[(handle, context)] = result;
    }

    private IMethodSymbol ResolveMethodSpecification(MethodSpecificationHandle handle, IlGenericContext context)
    {
        var spec = Reader.GetMethodSpecification(handle);
        var method = ResolveMember(MetadataTokens.GetToken(spec.Method), context) as IMethodSymbol
            ?? throw new IlException("method specification of a non-method");
        var arguments = spec.DecodeSignature(this, context);
        if (arguments.Any(a => a.IsByRef)) throw new IlException($"by-ref type argument for '{method}'");
        return method.Construct([.. arguments.Select(a => a.Type)]);
    }

    /// <summary>
    /// A method of an array type itself (a MemberRef whose parent is an array TypeSpec): the runtime-provided
    /// constructor, Get, Set and Address of rectangular arrays, which have no symbol in Roslyn.
    /// </summary>
    public bool TryArrayAccessor(int token, IlGenericContext context, out IArrayTypeSymbol array, out string name, out int parameterCount)
    {
        array = null!;
        name = "";
        parameterCount = 0;
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return false;
        var reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
        if (reference.Parent.Kind != HandleKind.TypeSpecification || reference.GetKind() != MemberReferenceKind.Method) return false;
        // Fast reject: almost every TypeSpec-parented MemberRef is a GenericInstance (0x15), not an Array (0x14) or SZArray (0x1D).
        var specBlob = Reader.GetBlobReader(Reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).Signature);
        if (specBlob.Length == 0 || specBlob.ReadByte() is not ((byte)SignatureTypeCode.Array or (byte)SignatureTypeCode.SZArray)) return false;
        if (ResolveType(reference.Parent, context).Type is not IArrayTypeSymbol arrayType) return false;
        array = arrayType;
        name = Reader.GetString(reference.Name);
        parameterCount = reference.DecodeMethodSignature(this, context).ParameterTypes.Length;
        return true;
    }

    private ISymbol ResolveMemberReference(MemberReferenceHandle handle, IlGenericContext context)
    {
        var reference = Reader.GetMemberReference(handle);
        var name = Reader.GetString(reference.Name);
        var parent = reference.Parent.Kind switch
        {
            HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification => ResolveType(reference.Parent, context).Type,
            HandleKind.MethodDefinition => throw new IlException($"vararg call site of '{name}'"),
            _ => throw new IlException($"member reference '{name}' with a {reference.Parent.Kind} parent"),
        };
        if (parent is IArrayTypeSymbol array)
            throw new IlException($"multi-dimensional array accessor '{array}::{name}'");
        if (parent is not INamedTypeSymbol owner) throw new IlException($"member '{name}' of '{parent}'");
        var definition = owner.OriginalDefinition;
        var ownerContext = new IlGenericContext(IlGenericContext.TypeParametersOf(definition), []);

        if (reference.GetKind() == MemberReferenceKind.Field)
        {
            var fieldType = reference.DecodeFieldSignature(this, ownerContext);
            ISymbol? FindField(INamedTypeSymbol t)
            {
                var field = t.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault(f => SameType(f.Type, fieldType.Type))
                    ?? t.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault();
                if (field is not null) return OnConstructed(owner, field);
                // A field-like event's backing field (hidden from Roslyn's symbols), as a FieldDef token resolves.
                if (t.GetMembers(name).OfType<IEventSymbol>().FirstOrDefault() is { } backed) return OnConstructed(owner, backed);
                return null;
            }
            for (INamedTypeSymbol? t = definition; t is not null; t = t.BaseType)
                if (FindField(t) is { } found) return found;
            if (definition.TypeKind == TypeKind.Interface)
                foreach (var iface in definition.AllInterfaces)
                    if (FindField(iface) is { } found) return found;
            // A CoreLib-internal field the reference pack lacks: the field of the type's corelib shadow that stands for it
            // (SpinWait.SpinCountForSpinBeforeWait, which SemaphoreSlim reads; NumberFormatInfo._numberGroupSizes, which the framework's
            // number formatting reads).
            if (ShadowedField(definition, name) is { } shadowedField) return shadowedField;
            // A static readonly field the replacement keeps as a lazily initialized static property (CompareInfo.Invariant): its getter,
            // which ldsfld calls (FunctionCodeGen.IlInstructions.cs).
            if (ShadowedStaticProperty(definition, name) is { } getter) return getter;
            throw new IlException($"field '{owner}.{name}' not found");
        }

        var blobReader = Reader.GetBlobReader(reference.Signature);
        var header = Reader.GetBlobReader(reference.Signature).ReadSignatureHeader();
        if (header.CallingConvention == SignatureCallingConvention.VarArgs) throw new IlException($"vararg method '{owner}.{name}'");
        var arity = header.IsGeneric ? PeekGenericArity(blobReader) : 0;
        // Before the search below, which would decode the (ref T, int) signature in the context of a base type that has no !0.
        if (name == ".ctor" && definition.MetadataName is "Span`1" or "ReadOnlySpan`1" && ShadowedMember(owner, definition, reference, name, arity, header) is { } spanCreate) return spanCreate;
        IMethodSymbol? FindMethod(INamedTypeSymbol t)
        {
            foreach (var candidate in t.GetMembers(name).OfType<IMethodSymbol>())
            {
                if (candidate.Arity != arity || candidate.IsStatic == header.IsInstance) continue;
                var signature = reference.DecodeMethodSignature(this, candidate.TypeParameters.IsEmpty
                    ? ownerContext
                    : new IlGenericContext(ownerContext.TypeParameters, ImmutableArray<ITypeSymbol>.CastUp(candidate.TypeParameters)));
                if (Matches(candidate, signature)) return candidate;
            }
            return null;
        }
        // Walk constructed base types (and AllInterfaces for interfaces) while decoding signatures in ownerContext,
        // because ECMA-335 MemberRef !n parameters always index the MemberRef parent's definition.
        for (INamedTypeSymbol? t = definition; t is not null; t = t.BaseType)
            if (FindMethod(t) is { } found) return OnConstructed(owner, found);
        if (definition.TypeKind == TypeKind.Interface)
            foreach (var iface in definition.AllInterfaces)
                if (FindMethod(iface) is { } found) return OnConstructed(owner, found);
        // A member of System.Private.CoreLib the reference pack doesn't have (Debug.SetProvider, which System.Diagnostics.TraceSource
        // calls; string.GetRawStringData and the other internals the framework's own CoreLib IL calls): the corelib shadow that implements it.
        if (ShadowedMember(owner, definition, reference, name, arity, header) is { } shadowed) return shadowed;
        if (!header.IsInstance && HostedMember(definition, reference, name, arity) is { } hosted) return hosted;
        throw new IlException($"method '{owner}.{name}' with the referenced signature not found");
    }

    private IMethodSymbol? ShadowedStaticProperty(INamedTypeSymbol definition, string name)
    {
        if (definition.ContainingType is not null || definition.IsGenericType) return null;
        var full = definition.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + definition.MetadataName : definition.MetadataName;
        foreach (var declaration in CoreLibAssembly.ShadowsOf(Compilation))
            if (!declaration.MembersOnly && declaration.Real == full && Compilation.GetTypeByMetadataName(declaration.Shadow) is { } shadow
                && shadow.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic && p.Parameters.IsEmpty) is { GetMethod: { } get })
                return get;
        return null;
    }

    /// <summary>
    /// A non-public static helper of a built-in type that the reference pack doesn't declare (UInt128.LeadingZeroCountAsInt32, ulong's
    /// private TryConvertFromChecked&lt;TOther&gt;), which the slice carries in the type's host class next to the members that call it
    /// (tools/il-first/slicer: `host:` roots and what they reach).
    /// </summary>
    private IMethodSymbol? HostedMember(INamedTypeSymbol definition, MemberReference reference, string name, int arity)
    {
        if (definition.ContainingType is not null) return null;
        var full = definition.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + definition.MetadataName : definition.MetadataName;
        if (!UpstreamSlice.MemberClasses.TryGetValue(full, out var classes)) return null;
        foreach (var className in classes)
            foreach (var holder in Compilation.GetTypesByMetadataName(className))
                foreach (var candidate in holder.GetMembers(name).OfType<IMethodSymbol>())
                {
                    if (!candidate.IsStatic || candidate.Arity != arity) continue;
                    var signature = reference.DecodeMethodSignature(this, new IlGenericContext([], [.. candidate.TypeParameters]));
                    if (Matches(candidate, signature)) return candidate;
                }
        return null;
    }

    /// <summary>
    /// The corelib's implementation of a CoreLib-internal method the reference pack lacks: a static of the type's shadow or of a
    /// [ShadowMembers] class for it; an instance method of a (possibly generic) type shadow; or, for an instance method, a
    /// [ShadowInstance] static taking the receiver first. The IL call then targets that member directly, as for a static.
    /// </summary>
    private IMethodSymbol? ShadowedMember(INamedTypeSymbol owner, INamedTypeSymbol definition, MemberReference reference, string name, int arity, SignatureHeader header)
    {
        // new Span<T>(ref T, int) / new ReadOnlySpan<T>(ref readonly T, int): CoreLib's internal constructors, which csharpc's span structs
        // don't declare; MemoryMarshal.CreateSpan / CreateReadOnlySpan build the same value (the call site treats the result as the new object).
        if (name == ".ctor" && header.IsInstance && definition.MetadataName is "Span`1" or "ReadOnlySpan`1" && definition.ContainingNamespace.ToDisplayString() == "System")
        {
            var spanSignature = reference.DecodeMethodSignature(this, new IlGenericContext(IlGenericContext.TypeParametersOf(definition), []));
            if (spanSignature.ParameterTypes is [{ IsByRef: true }, { Type.SpecialType: SpecialType.System_Int32 }]
                && Compilation.GetTypeByMetadataName("System.Runtime.InteropServices.MemoryMarshal") is { } marshal
                && marshal.GetMembers(definition.Name == "Span" ? "CreateSpan" : "CreateReadOnlySpan").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Arity == 1 && m.Parameters.Length == 2) is { } create)
                return create.Construct(owner.TypeArguments[0]);
        }
        if (definition.ContainingType is null && definition.MetadataName is "Task" or "Task`1" && definition.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks"
            && TaskInternalMember(owner, reference, name, arity, header) is { } taskMember)
            return taskMember;
        // new Lock(bool useTrivialWaits), CoreLib-internal (the framework's ManualResetEventSlim): the flag only chooses how .NET's lock
        // parks a waiter, which csharpc's runtime lock decides itself, so it is the public new Lock().
        if (name == ".ctor" && header.IsInstance && definition.MetadataName == "Lock" && definition.ContainingType is null
            && definition.ContainingNamespace.ToDisplayString() == "System.Threading"
            && reference.DecodeMethodSignature(this, new IlGenericContext([], [])).ParameterTypes is [{ Type.SpecialType: SpecialType.System_Boolean }]
            && definition.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) is { } plainLock)
            return plainLock;
        if (definition.ContainingType is not null) return null;
        var full = definition.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + definition.MetadataName : definition.MetadataName;
        foreach (var declaration in CoreLibAssembly.ShadowsOf(Compilation))
        {
            if (declaration.Real != full || Compilation.GetTypeByMetadataName(declaration.Shadow) is not { } container) continue;
            // An internal constructor of a value type whose shadow carries only members: a [ShadowConstructor] static factory with the
            // constructor's parameters; `newobj` takes the factory's result as the new value (FunctionCodeGen.IlCalls.cs).
            if (name == ".ctor" && header.IsInstance && declaration.MembersOnly && definition.IsValueType && arity == 0)
            {
                var ctorSignature = reference.DecodeMethodSignature(this, new IlGenericContext([], []));
                foreach (var factory in container.GetMembers().OfType<IMethodSymbol>())
                    if (factory.IsStatic && SameType(factory.ReturnType, definition) && factory.GetAttributes().Any(a => a.AttributeClass?.Name == "ShadowConstructorAttribute")
                        && factory.Parameters.Length == ctorSignature.ParameterTypes.Length
                        && factory.Parameters.Zip(ctorSignature.ParameterTypes).All(p => (p.First.RefKind != RefKind.None) == p.Second.IsByRef && SameType(p.First.Type, p.Second.Type)))
                        return factory;
                continue;
            }
            var typeContext = new IlGenericContext(IlGenericContext.TypeParametersOf(container), []);
            foreach (var candidate in container.GetMembers(name).OfType<IMethodSymbol>())
            {
                if (candidate.Arity != arity) continue;
                var signature = reference.DecodeMethodSignature(this, candidate.TypeParameters.IsEmpty
                    ? typeContext
                    : new IlGenericContext(typeContext.TypeParameters, ImmutableArray<ITypeSymbol>.CastUp(candidate.TypeParameters)));
                if (!header.IsInstance && candidate.IsStatic && Matches(candidate, signature))
                    return container.IsGenericType && owner.IsGenericType ? (IMethodSymbol)OnConstructed(container.Construct([.. owner.TypeArguments]), candidate) : candidate;
                if (header.IsInstance && !declaration.MembersOnly && !candidate.IsStatic && Matches(candidate, signature))
                    return container.IsGenericType && owner.IsGenericType ? (IMethodSymbol)OnConstructed(container.Construct([.. owner.TypeArguments]), candidate) : candidate;
                // [ShadowInstance] static R Name(T @this, P1 p1, ...) stands for the instance method T.Name(P1, ...).
                if (header.IsInstance && candidate.IsStatic && declaration.MembersOnly && candidate.Parameters.Length == signature.ParameterTypes.Length + 1
                    && CodeGen.CoreLib.IsInstanceShadow(candidate) && SameType(candidate.Parameters[0].Type, definition)
                    && Matches(candidate, signature, skipFirst: true))
                    return candidate;
            }
        }
        // Types migrated to upstream IL live in UpstreamSlice.Entries rather than CoreLibAssembly.ShadowsOf.
        if (UpstreamSlice.Entries.Count > 0
            && SliceTwinMap(UpstreamSlice.Entries).TryGetValue(full, out var upstreamTypeName)
            && upstreamTypeName.StartsWith("CsharpcCoreLib.Upstream.", StringComparison.Ordinal)
            && Compilation.GetTypeByMetadataName(upstreamTypeName) is { } upstreamContainer)
        {
            var typeContext = new IlGenericContext(IlGenericContext.TypeParametersOf(upstreamContainer), []);
            foreach (var candidate in upstreamContainer.GetMembers(name).OfType<IMethodSymbol>())
            {
                if (candidate.Arity != arity) continue;
                var signature = reference.DecodeMethodSignature(this, candidate.TypeParameters.IsEmpty
                    ? typeContext
                    : new IlGenericContext(typeContext.TypeParameters, ImmutableArray<ITypeSymbol>.CastUp(candidate.TypeParameters)));
                if (!header.IsInstance && candidate.IsStatic && Matches(candidate, signature))
                    return upstreamContainer.IsGenericType && owner.IsGenericType ? (IMethodSymbol)OnConstructed(upstreamContainer.Construct([.. owner.TypeArguments]), candidate) : candidate;
                if (header.IsInstance && !candidate.IsStatic && Matches(candidate, signature))
                    return upstreamContainer.IsGenericType && owner.IsGenericType ? (IMethodSymbol)OnConstructed(upstreamContainer.Construct([.. owner.TypeArguments]), candidate) : candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// CoreLib-internal members of Task / Task&lt;TResult&gt; that the framework's own CoreLib IL uses for its promise-style tasks (SemaphoreSlim's
    /// TaskNode : Task&lt;bool&gt;). A csharpc task is the runtime's object and a TaskCompletionSource is its own task, so the task's internal
    /// (state, options) constructors and its TrySetResult/TrySetCanceled are TaskCompletionSource(&lt;T&gt;)'s members of the same name and
    /// signature, called on the task (a derived class's base-constructor call lays the object out over the runtime task,
    /// ModuleCodeGen.TaskSources.cs). The completed-task constructor (bool canceled, TResult, options, token) is the corelib's
    /// ColdTasks.Completed, whose result the newobj site takes as the new object.
    /// </summary>
    private IMethodSymbol? TaskInternalMember(INamedTypeSymbol owner, MemberReference reference, string name, int arity, SignatureHeader header)
    {
        if (arity != 0 || !header.IsInstance) return null;
        var signature = reference.DecodeMethodSignature(this, new IlGenericContext([.. owner.TypeArguments], []));
        if (name == ".ctor" && owner.TypeArguments is [var result] && signature.ParameterTypes is [{ Type.SpecialType: SpecialType.System_Boolean }, var value, { Type.Name: "TaskCreationOptions" }, { Type.Name: "CancellationToken" }]
            && SameType(value.Type, result) && Compilation.GetTypeByMetadataName("CsharpcCoreLib.ColdTasks") is { } coldTasks
            && coldTasks.GetMembers("Completed").OfType<IMethodSymbol>().FirstOrDefault(m => m.Arity == 1) is { } completed)
            return completed.Construct(result);
        var source = Compilation.GetTypeByMetadataName(owner.TypeArguments.IsEmpty ? "System.Threading.Tasks.TaskCompletionSource" : "System.Threading.Tasks.TaskCompletionSource`1");
        if (source is null) return null;
        var constructed = owner.TypeArguments.IsEmpty ? source : source.Construct([.. owner.TypeArguments]);
        return constructed.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m => m.Arity == 0 && !m.IsStatic && Matches(m, signature));
    }

    private IFieldSymbol? ShadowedField(INamedTypeSymbol definition, string name)
    {
        if (definition.ContainingType is not null || definition.IsGenericType) return null;
        var full = definition.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + definition.MetadataName : definition.MetadataName;
        foreach (var declaration in CoreLibAssembly.ShadowsOf(Compilation))
            if (declaration.Real == full && Compilation.GetTypeByMetadataName(declaration.Shadow) is { } container
                && container.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault() is { } field)
                return field;
        return null;
    }

    private static int PeekGenericArity(BlobReader blob)
    {
        blob.ReadSignatureHeader();
        return blob.ReadCompressedInteger();
    }

    private static bool Matches(IMethodSymbol candidate, MethodSignature<IlType> signature, bool skipFirst = false)
    {
        var offset = skipFirst ? 1 : 0;
        if (candidate.Parameters.Length - offset != signature.ParameterTypes.Length) return false;
        for (var i = 0; i < signature.ParameterTypes.Length; i++)
        {
            var p = candidate.Parameters[i + offset];
            var s = signature.ParameterTypes[i];
            if ((p.RefKind != RefKind.None) != s.IsByRef || !SameType(p.Type, s.Type)) return false;
        }
        var returnsByRef = candidate.RefKind != RefKind.None;
        if (candidate.MethodKind == MethodKind.Constructor) return signature.ReturnType.Type.SpecialType == SpecialType.System_Void;
        return returnsByRef == signature.ReturnType.IsByRef && SameType(candidate.ReturnType, signature.ReturnType.Type);
    }

    /// <summary>The member of a (possibly constructed) type that corresponds to a definition's member.</summary>
    private ISymbol OnConstructed(INamedTypeSymbol owner, ISymbol definitionMember)
    {
        // An inherited member found on a base: look it up on the corresponding constructed base type.
        for (INamedTypeSymbol? t = owner; t is not null; t = t.BaseType)
        {
            if (!SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, definitionMember.ContainingType.OriginalDefinition)) continue;
            if (SymbolEqualityComparer.Default.Equals(t, t.OriginalDefinition)) return definitionMember;
            var match = t.GetMembers(definitionMember.Name).FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definitionMember.OriginalDefinition));
            // A tuple type of more than seven elements wraps the first seven fields of ValueTuple`8 in its own symbols, which
            // don't compare equal to the definition's; its field names are unique.
            if (match is null && t.IsTupleType && definitionMember is IFieldSymbol)
                match = t.GetMembers(definitionMember.Name).OfType<IFieldSymbol>().FirstOrDefault();
            // ... and doesn't list ValueTuple's Rest field: it is the underlying type's.
            match ??= t.TupleUnderlyingType?.GetMembers(definitionMember.Name).FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definitionMember.OriginalDefinition));
            return match ?? throw new IlException($"member '{definitionMember.Name}' of '{t}' not found");
        }
        // An inherited member found on an interface in definition.AllInterfaces: substitute owner's type arguments into the interface.
        if (definitionMember.ContainingType is { TypeKind: TypeKind.Interface } iface)
        {
            var target = (INamedTypeSymbol)SubstituteOwnerTypeArguments(iface, IlGenericContext.TypeParametersOf(owner.OriginalDefinition), TypeArgumentsOf(owner));
            if (SymbolEqualityComparer.Default.Equals(target, iface)) return definitionMember;
            var match = target.GetMembers(definitionMember.Name).FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definitionMember.OriginalDefinition));
            return match ?? throw new IlException($"member '{definitionMember.Name}' of '{target}' not found");
        }
        return definitionMember;
    }

    private static ImmutableArray<ITypeSymbol> TypeArgumentsOf(INamedTypeSymbol type)
    {
        if (type.ContainingType is null) return type.TypeArguments;
        var count = 0;
        for (var t = type; t is not null; t = t.ContainingType) count += t.TypeArguments.Length;
        if (count == 0) return [];
        if (count == type.TypeArguments.Length) return type.TypeArguments;
        var chain = new List<INamedTypeSymbol>();
        for (var t = type; t is not null; t = t.ContainingType) chain.Add(t);
        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>(count);
        for (var i = chain.Count - 1; i >= 0; i--)
            foreach (var a in chain[i].TypeArguments) builder.Add(a);
        return builder.MoveToImmutable();
    }

    private ITypeSymbol SubstituteOwnerTypeArguments(ITypeSymbol type, ImmutableArray<ITypeSymbol> parameters, ImmutableArray<ITypeSymbol> arguments)
    {
        if (parameters.IsEmpty) return type;
        for (var i = 0; i < parameters.Length; i++)
            if (SymbolEqualityComparer.Default.Equals(type, parameters[i]))
                return arguments[i];
        switch (type)
        {
            case IArrayTypeSymbol arr:
            {
                var elem = SubstituteOwnerTypeArguments(arr.ElementType, parameters, arguments);
                return ReferenceEquals(elem, arr.ElementType) ? arr : arr.IsSZArray ? Compilation.CreateArrayTypeSymbol(elem) : Compilation.CreateArrayTypeSymbol(elem, arr.Rank);
            }
            case IPointerTypeSymbol ptr:
            {
                var elem = SubstituteOwnerTypeArguments(ptr.PointedAtType, parameters, arguments);
                return ReferenceEquals(elem, ptr.PointedAtType) ? ptr : Compilation.CreatePointerTypeSymbol(elem);
            }
            case INamedTypeSymbol named when named.IsGenericType:
            {
                var origArgs = TypeArgumentsOf(named);
                var changed = false;
                var newArgs = new ITypeSymbol[origArgs.Length];
                for (var i = 0; i < origArgs.Length; i++)
                {
                    newArgs[i] = SubstituteOwnerTypeArguments(origArgs[i], parameters, arguments);
                    if (!ReferenceEquals(newArgs[i], origArgs[i])) changed = true;
                }
                return changed ? Construct(named.OriginalDefinition, newArgs) : named;
            }
            default:
                return type;
        }
    }

    /// <summary>Type identity as metadata sees it: no tuple names, dynamic is object, nint is IntPtr.</summary>
    /// <summary>
    /// A CoreLib type served from the framework's IL and its reference-pack twin (System.Numerics.BFloat16 and the slice's
    /// CsharpcCoreLib.Upstream.System.Numerics.BFloat16): one type to the program, so a signature naming either matches the other (a corelib
    /// contract member returning BFloat16, called by the slice's IL).
    /// </summary>
    private sealed record SliceTwinCache(IReadOnlyList<(string Real, string Slice)> Source, Dictionary<string, string> Map);

    private static volatile SliceTwinCache? s_sliceTwinCache;

    private static Dictionary<string, string> SliceTwinMap(IReadOnlyList<(string Real, string Slice)> entries)
    {
        var cached = s_sliceTwinCache;
        if (cached is not null && ReferenceEquals(cached.Source, entries)) return cached.Map;
        var map = new Dictionary<string, string>(entries.Count * 2, StringComparer.Ordinal);
        foreach (var (real, slice) in entries)
        {
            map[real] = slice;
            map[slice] = real;
        }
        s_sliceTwinCache = new SliceTwinCache(entries, map);
        return map;
    }

    private static bool SliceTwins(INamedTypeSymbol a, INamedTypeSymbol b)
    {
        var entries = UpstreamSlice.Entries;
        if (a.Name != b.Name || (entries.Count == 0 && ImplementationTwin.Entries.Count == 0)) return false;
        var (na, nb) = (FullMetadataName(a), FullMetadataName(b));
        // A reference-pack type and the implementation's of the same name (System.Uri of System.Runtime and of System.Private.Uri).
        if (na == nb && ImplementationTwin.Serves(na)) return true;
        return entries.Count > 0 && SliceTwinMap(entries).TryGetValue(na, out var twin) && twin == nb;
    }

    private static string FullMetadataName(INamedTypeSymbol t) =>
        t.ContainingType is { } outer ? FullMetadataName(outer) + "+" + t.MetadataName
        : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;

    public static bool SameType(ITypeSymbol a, ITypeSymbol b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.TypeKind == TypeKind.Dynamic) return b.TypeKind == TypeKind.Dynamic || b.SpecialType == SpecialType.System_Object;
        if (b.TypeKind == TypeKind.Dynamic) return a.SpecialType == SpecialType.System_Object;
        switch (a)
        {
            case IArrayTypeSymbol aa:
                return b is IArrayTypeSymbol ba && aa.Rank == ba.Rank && SameType(aa.ElementType, ba.ElementType);
            case IPointerTypeSymbol ap:
                return b is IPointerTypeSymbol bp && SameType(ap.PointedAtType, bp.PointedAtType);
            case IFunctionPointerTypeSymbol af:
                return b is IFunctionPointerTypeSymbol bf && SameFunctionPointer(af.Signature, bf.Signature);
            case ITypeParameterSymbol:
                return SymbolEqualityComparer.Default.Equals(a, b);
            case INamedTypeSymbol an when b is INamedTypeSymbol bn:
                if (an.SpecialType != SpecialType.None || bn.SpecialType != SpecialType.None) return an.SpecialType == bn.SpecialType;
                if (!SymbolEqualityComparer.Default.Equals(an.OriginalDefinition, bn.OriginalDefinition) && !SliceTwins(an.OriginalDefinition, bn.OriginalDefinition)) return false;
                if (an.ContainingType is { } ac && bn.ContainingType is { } bc && !SameType(ac, bc)) return false;
                var at = an.TypeArguments;
                var bt = bn.TypeArguments;
                if (at.Length != bt.Length) return false;
                for (var i = 0; i < at.Length; i++)
                    if (!SameType(at[i], bt[i])) return false;
                return true;
            default:
                return SymbolEqualityComparer.Default.Equals(a, b);
        }
    }

    private static bool SameFunctionPointer(IMethodSymbol a, IMethodSymbol b)
    {
        if (a.CallingConvention != b.CallingConvention) return false;
        if (a.UnmanagedCallingConventionTypes.Length != b.UnmanagedCallingConventionTypes.Length) return false;
        foreach (var mod in a.UnmanagedCallingConventionTypes)
            if (!b.UnmanagedCallingConventionTypes.Contains(mod, SymbolEqualityComparer.Default)) return false;
        if ((a.RefKind != RefKind.None) != (b.RefKind != RefKind.None) || !SameType(a.ReturnType, b.ReturnType)) return false;
        if (a.Parameters.Length != b.Parameters.Length) return false;
        for (var i = 0; i < a.Parameters.Length; i++)
        {
            var ap = a.Parameters[i];
            var bp = b.Parameters[i];
            if ((ap.RefKind != RefKind.None) != (bp.RefKind != RefKind.None) || !SameType(ap.Type, bp.Type)) return false;
        }
        return true;
    }

    // ======================================================================================
    // ISignatureTypeProvider: signatures -> Roslyn types
    // ======================================================================================

    public IlType GetPrimitiveType(PrimitiveTypeCode typeCode) => new(Compilation.GetSpecialType(typeCode switch
    {
        PrimitiveTypeCode.Boolean => SpecialType.System_Boolean,
        PrimitiveTypeCode.Byte => SpecialType.System_Byte,
        PrimitiveTypeCode.SByte => SpecialType.System_SByte,
        PrimitiveTypeCode.Char => SpecialType.System_Char,
        PrimitiveTypeCode.Int16 => SpecialType.System_Int16,
        PrimitiveTypeCode.UInt16 => SpecialType.System_UInt16,
        PrimitiveTypeCode.Int32 => SpecialType.System_Int32,
        PrimitiveTypeCode.UInt32 => SpecialType.System_UInt32,
        PrimitiveTypeCode.Int64 => SpecialType.System_Int64,
        PrimitiveTypeCode.UInt64 => SpecialType.System_UInt64,
        PrimitiveTypeCode.Single => SpecialType.System_Single,
        PrimitiveTypeCode.Double => SpecialType.System_Double,
        PrimitiveTypeCode.IntPtr => SpecialType.System_IntPtr,
        PrimitiveTypeCode.UIntPtr => SpecialType.System_UIntPtr,
        PrimitiveTypeCode.Object => SpecialType.System_Object,
        PrimitiveTypeCode.String => SpecialType.System_String,
        PrimitiveTypeCode.Void => SpecialType.System_Void,
        PrimitiveTypeCode.TypedReference => SpecialType.System_TypedReference,
        _ => throw new IlException($"primitive type {typeCode}"),
    }));

    public IlType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
        ResolveType(handle, default);

    public IlType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
        new(ResolveTypeReference(handle));

    public IlType GetTypeFromSpecification(MetadataReader reader, IlGenericContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

    public IlType GetSZArrayType(IlType elementType) => new(Compilation.CreateArrayTypeSymbol(NoByRef(elementType)));

    public IlType GetArrayType(IlType elementType, ArrayShape shape) => new(Compilation.CreateArrayTypeSymbol(NoByRef(elementType), shape.Rank));

    public IlType GetByReferenceType(IlType elementType) => elementType with { IsByRef = true };

    public IlType GetPointerType(IlType elementType) => new(Compilation.CreatePointerTypeSymbol(NoByRef(elementType)));

    public IlType GetPinnedType(IlType elementType) => elementType with { IsPinned = true };

    public IlType GetModifiedType(IlType modifier, IlType unmodifiedType, bool isRequired)
    {
        if (!isRequired && modifier.Type is INamedTypeSymbol mod && mod.Name.StartsWith("CallConv", StringComparison.Ordinal)
            && mod.ContainingNamespace is { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
            return unmodifiedType with
            {
                CallingConventionModifiers = unmodifiedType.CallingConventionModifiers.IsDefaultOrEmpty
                    ? [mod]
                    : unmodifiedType.CallingConventionModifiers.Add(mod),
            };
        return unmodifiedType;
    }

    public IlType GetGenericInstantiation(IlType genericType, ImmutableArray<IlType> typeArguments) =>
        new(Construct((INamedTypeSymbol)genericType.Type, [.. typeArguments.Select(NoByRef)]));

    public IlType GetGenericTypeParameter(IlGenericContext genericContext, int index) =>
        index < genericContext.TypeParameters.Length ? new(genericContext.TypeParameters[index])
            : throw new IlException($"type parameter !{index} out of range");

    public IlType GetGenericMethodParameter(IlGenericContext genericContext, int index) =>
        index < genericContext.MethodParameters.Length ? new(genericContext.MethodParameters[index])
            : throw new IlException($"method type parameter !!{index} out of range");

    public IlType GetFunctionPointerType(MethodSignature<IlType> signature) =>
        new(Compilation.CreateFunctionPointerTypeSymbol(
            signature.ReturnType.Type, signature.ReturnType.IsByRef ? RefKind.Ref : RefKind.None,
            [.. signature.ParameterTypes.Select(p => p.Type)], [.. signature.ParameterTypes.Select(p => p.IsByRef ? RefKind.Ref : RefKind.None)],
            signature.Header.CallingConvention,
            signature.Header.CallingConvention == SignatureCallingConvention.Unmanaged && !signature.ReturnType.CallingConventionModifiers.IsDefault
                ? signature.ReturnType.CallingConventionModifiers : []));

    private static ITypeSymbol NoByRef(IlType type) =>
        type.IsByRef ? throw new IlException($"by-ref type '{type}' used as a type argument or element") : type.Type;

    /// <summary>
    /// Metadata instantiates a nested generic with all type arguments at once (Outer`1/Inner`1&lt;A, B&gt;);
    /// Roslyn constructs each level of the containing chain with its own arguments.
    /// </summary>
    private static INamedTypeSymbol Construct(INamedTypeSymbol definition, ITypeSymbol[] arguments)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var t = definition.OriginalDefinition; t is not null; t = t.ContainingType) chain.Add(t);
        chain.Reverse();
        if (chain.Sum(t => t.Arity) != arguments.Length)
            throw new IlException($"'{definition}' instantiated with {arguments.Length} type argument(s)");
        INamedTypeSymbol? current = null;
        var next = 0;
        foreach (var level in chain)
        {
            var levelDefinition = current is null ? level : current.GetTypeMembers(level.Name, level.Arity).First();
            current = level.Arity == 0 ? levelDefinition : levelDefinition.Construct(arguments[next..(next + level.Arity)]);
            next += level.Arity;
        }
        return current!;
    }

    /// <summary>Local variable types of a body (by-ref / pinned shapes kept).</summary>
    public ImmutableArray<IlType> DecodeLocals(MethodBodyBlock body, IlGenericContext context) =>
        body.LocalSignature.IsNil ? [] : Reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(this, context);

    /// <summary>The signature of a `calli` (a StandAloneSig token).</summary>
    public MethodSignature<IlType> DecodeCallSiteSignature(int token, IlGenericContext context) =>
        Reader.GetStandaloneSignature((StandaloneSignatureHandle)MetadataTokens.EntityHandle(token)).DecodeMethodSignature(this, context);

    /// <summary>The definition's own type attributes (layout kind, beforefieldinit, ...).</summary>
    public TypeAttributes AttributesOf(INamedTypeSymbol type) => TypeDefinitionOf(type).Attributes;
}
