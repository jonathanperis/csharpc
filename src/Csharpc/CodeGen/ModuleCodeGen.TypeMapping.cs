using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// System.Runtime.InteropServices.TypeMapping (.NET 10): the external and proxy type maps of a type map group,
/// built at compile time from the assembly attributes [TypeMap&lt;G&gt;], [TypeMapAssociation&lt;G&gt;] and
/// [TypeMapAssemblyTarget&lt;G&gt;], with NativeAOT's trimming rules (ILCompiler's TypeMapMetadata, ExternalTypeMapNode,
/// ProxyTypeMapNode and RuntimeConstructableTypeDependencies):
/// <list type="bullet">
/// <item>the attributes come from the entry assembly and, per group, the assemblies its [TypeMapAssemblyTarget&lt;G&gt;]
/// attributes name (transitively); a duplicate key makes the map's creation throw BadImageFormatException, a target
/// assembly the program doesn't have FileNotFoundException;</item>
/// <item>an external entry without a trim target is always kept; one with a trim target is kept when the program uses
/// that type as a runtime type (a cast, typeof, an allocation: ILCompiler's necessary type). Arrays the type loader could
/// make at run time from their element (pointers, multi-dimensional arrays, arrays of reference types or pointers) are
/// conditioned on their element instead;</item>
/// <item>a proxy entry is kept when its source type can be constructed (an allocated class; a value type, interface or
/// abstract class used as a runtime type);</item>
/// <item>a kept entry's value only gets metadata (a Type with its name): it is not constructed by being in a map.</item>
/// </list>
/// Lowering is lazy, so a map's table is a placeholder until every function is lowered: TypeMapRound (one of the
/// metadata rounds) keeps the entries whose condition has become true, FinishTypeMaps writes the tables.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private sealed record TypeMapExternalEntry(string Key, ITypeSymbol Target, ITypeSymbol? TrimTarget);

    private sealed record TypeMapProxyEntry(ITypeSymbol Source, ITypeSymbol Proxy);

    private sealed class TypeMapGroupState
    {
        public required INamedTypeSymbol Group { get; init; }
        public List<TypeMapExternalEntry> External { get; } = [];
        public List<TypeMapProxyEntry> Proxy { get; } = [];
        /// <summary>The exception creating the map throws (ILCompiler's invalid map stub): -1 BadImageFormatException, -2 FileNotFoundException.</summary>
        public (int Status, string Message)? ExternalError, ProxyError;
        public LLVMValueRef ExternalPlaceholder, ProxyPlaceholder;
        public HashSet<int> ExternalKept { get; } = [];
        public HashSet<int> ProxyKept { get; } = [];
    }

    private const string BadImageFormatGenericMessage = "The format of a DLL or executable being loaded is invalid.";

    /// <summary>Custom entry assembly name (--typemap-entry-assembly / MSBuild TypeMapEntryAssembly).</summary>
    public string? TypeMapEntryAssembly { get; init; }

    private readonly Dictionary<INamedTypeSymbol, TypeMapGroupState> _typeMapGroups = new(SymbolEqualityComparer.Default);
    /// <summary>Each described method table's type and, for arrays and pointers, its element types (keys of <see cref="TypeMapKey"/>).</summary>
    private readonly Dictionary<string, List<nint>> _typeMapMtsByKey = new(StringComparer.Ordinal);
    private int _typeMapMtsIndexed;

    /// <summary>
    /// TypeMapping.GetOrCreateExternalTypeMapping&lt;G&gt;() / GetOrCreateProxyTypeMapping&lt;G&gt;(): the address of the map's table,
    /// which FinishTypeMaps fills in.
    /// </summary>
    internal LLVMValueRef TypeMapTable(INamedTypeSymbol group, bool proxy)
    {
        var state = TypeMapGroupFor(group);
        ref var placeholder = ref proxy ? ref state.ProxyPlaceholder : ref state.ExternalPlaceholder;
        if (placeholder.IsNull)
            placeholder = Module.AddGlobal(proxy ? "csharpc.typemap.proxy" : "csharpc.typemap.external", Llvm.I64, Llvm.ConstInt(Llvm.I64, 0),
                constant: true, linkage: LLVMLinkage.Private);
        return placeholder;
    }

    private TypeMapGroupState TypeMapGroupFor(INamedTypeSymbol group)
    {
        if (_typeMapGroups.TryGetValue(group, out var existing)) return existing;
        var state = new TypeMapGroupState { Group = group };
        _typeMapGroups[group] = state;
        ScanTypeMapAttributes(state);
        return state;
    }

    private enum TypeMapAttributeKind { None, TypeMap, Association, AssemblyTarget }

    private static TypeMapAttributeKind TypeMapKindOf(string? ns, string? name) =>
        ns == "System.Runtime.InteropServices"
            ? name switch
            {
                "TypeMapAttribute`1" or "TypeMapAttribute" => TypeMapAttributeKind.TypeMap,
                "TypeMapAssociationAttribute`1" or "TypeMapAssociationAttribute" => TypeMapAttributeKind.Association,
                "TypeMapAssemblyTargetAttribute`1" or "TypeMapAssemblyTargetAttribute" => TypeMapAttributeKind.AssemblyTarget,
                _ => TypeMapAttributeKind.None,
            }
            : TypeMapAttributeKind.None;

    private static TypeMapAttributeKind TypeMapKindOf(INamedTypeSymbol? attribute) =>
        attribute is { Arity: 1, ContainingType: null, ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }
            ? TypeMapKindOf("System.Runtime.InteropServices", attribute.Name)
            : TypeMapAttributeKind.None;

    private sealed record TypeMapAssemblySource(IlAssembly? Il, IEnumerable<AttributeData>? SourceAttributes);

    /// <summary>The group's entries, from the entry assembly and the assemblies its [TypeMapAssemblyTarget&lt;G&gt;] attributes reach.</summary>
    private void ScanTypeMapAttributes(TypeMapGroupState state)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var entryName = !string.IsNullOrEmpty(TypeMapEntryAssembly)
            ? TypeMapEntryAssembly
            : MainIl?.Symbol.Identity.Name ?? ProgramAssemblies.FirstOrDefault(a => a.IsRoot)?.Name ?? Compilation.AssemblyName ?? "";
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entryName };
        var queue = new Queue<TypeMapAssemblySource>();
        if (TypeMapSourceOf(entryName) is { } entrySource) queue.Enqueue(entrySource);
        while (queue.TryDequeue(out var source))
        {
            if (source.Il is { } il)
            {
                ScanIlTypeMapAttributes(il, state, keys, sources, visited, queue);
                continue;
            }
            foreach (var attribute in source.SourceAttributes!)
            {
                var kind = TypeMapKindOf(attribute.AttributeClass);
                if (kind == TypeMapAttributeKind.None || !SymbolEqualityComparer.Default.Equals(attribute.AttributeClass!.TypeArguments[0], state.Group)) continue;
                var args = attribute.ConstructorArguments;
                switch (kind)
                {
                    case TypeMapAttributeKind.TypeMap
                        when args.Length is 2 or 3 && args[0].Value is string key && IsValidTypeMapType(args[1].Value, out var target)
                            && (args.Length == 2 || IsValidTypeMapType(args[2].Value, out _)):
                        var trim = args.Length == 3 ? (ITypeSymbol)args[2].Value! : null;
                        if (!keys.Add(key)) state.ExternalError ??= (-1, BadImageFormatGenericMessage);
                        else state.External.Add(new TypeMapExternalEntry(key, target, trim));
                        break;
                    case TypeMapAttributeKind.Association when args.Length == 2 && IsValidTypeMapType(args[0].Value, out var assocSource) && IsValidTypeMapType(args[1].Value, out var proxy):
                        if (!sources.Add(assocSource)) state.ProxyError ??= (-1, BadImageFormatGenericMessage);
                        else state.Proxy.Add(new TypeMapProxyEntry(assocSource, proxy));
                        break;
                    case TypeMapAttributeKind.AssemblyTarget when args.Length == 1 && args[0].Value is string assemblyName:
                        EnqueueTypeMapAssemblyTarget(assemblyName, state, visited, queue);
                        break;
                    default:
                        RecordTypeMapError(kind, state);
                        break;
                }
            }
        }
    }

    private static bool IsValidTypeMapType(object? value, out ITypeSymbol type)
    {
        if (value is ITypeSymbol t && t.TypeKind != TypeKind.Error)
        {
            type = t;
            return true;
        }
        type = null!;
        return false;
    }

    private static void RecordTypeMapError(TypeMapAttributeKind kind, TypeMapGroupState state)
    {
        if (kind is TypeMapAttributeKind.TypeMap or TypeMapAttributeKind.AssemblyTarget)
            state.ExternalError ??= (-1, BadImageFormatGenericMessage);
        if (kind is TypeMapAttributeKind.Association or TypeMapAttributeKind.AssemblyTarget)
            state.ProxyError ??= (-1, BadImageFormatGenericMessage);
    }

    private void EnqueueTypeMapAssemblyTarget(string assemblyName, TypeMapGroupState state, HashSet<string> visited, Queue<TypeMapAssemblySource> queue)
    {
        var name = assemblyName.Split(',')[0].Trim();
        if (!visited.Add(name)) return;
        if (TypeMapSourceOf(name) is { } targetSource) queue.Enqueue(targetSource);
        else
        {
            var message = $"Could not load file or assembly '{assemblyName}'. The system cannot find the file specified.";
            state.ExternalError = (-2, message);
            state.ProxyError = (-2, message);
        }
    }

    /// <summary>
    /// Reads [assembly: TypeMap&lt;G&gt;], [TypeMapAssociation&lt;G&gt;] and [TypeMapAssemblyTarget&lt;G&gt;] directly from an IL
    /// assembly's metadata so assemblies emitted without PublicKeyTokens (dotnet/android's PEAssemblyBuilder) or with
    /// simple assembly-qualified names (self-qualified, cross-reference, or closed generics) decode cleanly instead of
    /// becoming Roslyn IErrorTypeSymbols.
    /// </summary>
    private void ScanIlTypeMapAttributes(IlAssembly il, TypeMapGroupState state, HashSet<string> keys, HashSet<ITypeSymbol> sources,
        HashSet<string> visited, Queue<TypeMapAssemblySource> queue)
    {
        var reader = il.Reader;
        AttributeTypeProvider? provider = null;
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var row = reader.GetCustomAttribute(handle);
            if (row.Constructor.Kind != HandleKind.MemberReference) continue;
            var mref = reader.GetMemberReference((MemberReferenceHandle)row.Constructor);
            if (mref.GetKind() != MemberReferenceKind.Method || !reader.StringComparer.Equals(mref.Name, ".ctor")) continue;
            if (mref.Parent.Kind != HandleKind.TypeSpecification) continue;
            TypeMapAttributeKind kind;
            try { kind = PeekTypeMapAttributeKind(reader, (TypeSpecificationHandle)mref.Parent); }
            catch (Exception e) when (e is BadImageFormatException or ArgumentOutOfRangeException) { continue; }
            if (kind == TypeMapAttributeKind.None) continue;

            INamedTypeSymbol? attrType;
            try { attrType = il.ResolveType(mref.Parent, default).Type as INamedTypeSymbol; }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException or NotSupportedException)
            {
                continue;
            }
            if (attrType is not { Arity: 1 } || !SymbolEqualityComparer.Default.Equals(attrType.TypeArguments[0], state.Group)) continue;

            CustomAttributeValue<ITypeSymbol> value;
            try { value = row.DecodeValue(provider ??= new AttributeTypeProvider(this, il)); }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or NotSupportedException or IlException)
            {
                RecordTypeMapError(kind, state);
                continue;
            }
            var args = value.FixedArguments;
            switch (kind)
            {
                case TypeMapAttributeKind.TypeMap
                    when args.Length is 2 or 3 && args[0].Value is string key && IsValidTypeMapType(args[1].Value, out var target)
                        && (args.Length == 2 || IsValidTypeMapType(args[2].Value, out _)):
                    var trim = args.Length == 3 ? (ITypeSymbol)args[2].Value! : null;
                    if (!keys.Add(key)) state.ExternalError ??= (-1, BadImageFormatGenericMessage);
                    else state.External.Add(new TypeMapExternalEntry(key, target, trim));
                    break;
                case TypeMapAttributeKind.Association when args.Length == 2 && IsValidTypeMapType(args[0].Value, out var assocSource) && IsValidTypeMapType(args[1].Value, out var proxy):
                    if (!sources.Add(assocSource)) state.ProxyError ??= (-1, BadImageFormatGenericMessage);
                    else state.Proxy.Add(new TypeMapProxyEntry(assocSource, proxy));
                    break;
                case TypeMapAttributeKind.AssemblyTarget when args.Length == 1 && args[0].Value is string assemblyName:
                    EnqueueTypeMapAssemblyTarget(assemblyName, state, visited, queue);
                    break;
                default:
                    RecordTypeMapError(kind, state);
                    break;
            }
        }
    }

    private static TypeMapAttributeKind PeekTypeMapAttributeKind(MetadataReader reader, TypeSpecificationHandle specHandle)
    {
        var blob = reader.GetBlobReader(reader.GetTypeSpecification(specHandle).Signature);
        if (blob.RemainingBytes < 3 || (SignatureTypeCode)blob.ReadByte() != SignatureTypeCode.GenericTypeInstance)
            return TypeMapAttributeKind.None;
        // ECMA-335 II.23.2.12: GENERICINST (0x15) CLASS (0x12) TypeDefOrRefOrSpecEncoded GenArgCount Type*.
        if (blob.ReadByte() != 0x12 || !blob.TryReadCompressedInteger(out var coded))
            return TypeMapAttributeKind.None;
        var row = coded >> 2;
        if (row <= 0) return TypeMapAttributeKind.None;
        string ns, name;
        switch (coded & 3)
        {
            case 0:
                if (row > reader.GetTableRowCount(TableIndex.TypeDef)) return TypeMapAttributeKind.None;
                var td = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(row));
                ns = reader.GetString(td.Namespace);
                name = reader.GetString(td.Name);
                break;
            case 1:
                if (row > reader.GetTableRowCount(TableIndex.TypeRef)) return TypeMapAttributeKind.None;
                var tr = reader.GetTypeReference(MetadataTokens.TypeReferenceHandle(row));
                ns = reader.GetString(tr.Namespace);
                name = reader.GetString(tr.Name);
                break;
            default:
                return TypeMapAttributeKind.None;
        }
        return TypeMapKindOf(ns, name);
    }

    /// <summary>The program's assembly <paramref name="name"/> (IL metadata reader or source attributes), or null when absent.</summary>
    private TypeMapAssemblySource? TypeMapSourceOf(string name)
    {
        if (MainIl is not null && string.Equals(MainIl.Symbol.Identity.Name, name, StringComparison.OrdinalIgnoreCase))
            return new TypeMapAssemblySource(MainIl, null);
        if (MainIl is null)
        {
            // Projects folded into the source compilation: each one's [assembly: ...] attributes are in its own files.
            var project = ProgramAssemblies.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (project is not null || (ProgramAssemblies.Count == 0 && string.Equals(Compilation.AssemblyName, name, StringComparison.OrdinalIgnoreCase)))
                return new TypeMapAssemblySource(null, Compilation.Assembly.GetAttributes().Where(a => ProgramAssemblies.Count <= 1 || project is null
                    || a.ApplicationSyntaxReference?.SyntaxTree.FilePath is not { } path
                    || (project.IsRoot ? path == Frontend.RoslynFrontend.AssemblyInfoTreePath || project.Files.Contains(Path.GetFullPath(path)) : project.Files.Contains(Path.GetFullPath(path)))));
        }
        foreach (var il in Il.Assemblies)
            if (string.Equals(il.Symbol.Identity.Name, name, StringComparison.OrdinalIgnoreCase))
                return new TypeMapAssemblySource(il, null);
        return null;
    }

    /// <summary>
    /// One metadata round: keeps the entries whose condition the program now meets, giving their values (and proxy keys)
    /// metadata. True when it kept any (their metadata may need another round).
    /// </summary>
    private bool TypeMapRound()
    {
        if (_typeMapGroups.Count == 0) return false;
        var any = false;
        foreach (var state in _typeMapGroups.Values)
        {
            if (!state.ExternalPlaceholder.IsNull && state.ExternalError is null)
                for (var i = 0; i < state.External.Count; i++)
                {
                    var entry = state.External[i];
                    if (state.ExternalKept.Contains(i) || (entry.TrimTarget is { } trim && !IsNecessaryType(EffectiveTrimTarget(trim)))) continue;
                    state.ExternalKept.Add(i);
                    KeepTypeMapValue(entry.Target);
                    any = true;
                }
            if (!state.ProxyPlaceholder.IsNull && state.ProxyError is null)
                for (var i = 0; i < state.Proxy.Count; i++)
                {
                    var entry = state.Proxy[i];
                    if (state.ProxyKept.Contains(i) || !IsMaximallyConstructed(entry.Source)) continue;
                    state.ProxyKept.Add(i);
                    KeepTypeMapValue(entry.Source);
                    KeepTypeMapValue(entry.Proxy);
                    any = true;
                }
        }
        return any;
    }

    /// <summary>A kept entry's type: a Type with metadata (its name, reflection-visible), not a constructed type.</summary>
    private void KeepTypeMapValue(ITypeSymbol type)
    {
        FunctionCodeGen.NoteTypeObject(this, type);
        NoteReflectionVisibleType(type);
        MetadataMethodTable(type);
    }

    /// <summary>
    /// RuntimeConstructableTypeDependencies.GetEffectiveTrimTargetType: the type loader can make pointers, multi-dimensional
    /// arrays and arrays without a template of their own (elements that are pointers or reference types, all sharing
    /// __Canon[]) from their element at run time, so the condition is on the element.
    /// </summary>
    private static ITypeSymbol EffectiveTrimTarget(ITypeSymbol type)
    {
        while (true)
        {
            switch (type)
            {
                case IArrayTypeSymbol { IsSZArray: true, ElementType: { IsValueType: true } and not (IPointerTypeSymbol or IFunctionPointerTypeSymbol) }:
                    return type;
                case IArrayTypeSymbol array:
                    type = array.ElementType;
                    break;
                case IPointerTypeSymbol pointer:
                    type = pointer.PointedAtType;
                    break;
                default:
                    return type;
            }
        }
    }

    /// <summary>
    /// Does the program use <paramref name="type"/> as a runtime type (ILCompiler's necessary type: a cast, typeof, an
    /// allocation)? An array or pointer type used so needs its element's type too (an array's method table refers to its element's).
    /// </summary>
    private bool IsNecessaryType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class } named && ExistingLayout(named) is { MethodTable.IsNull: false } layout
            && _runtimeHandleMts.Contains(layout.MethodTable.Handle)) return true;
        for (; _typeMapMtsIndexed < _typeMts.Count; _typeMapMtsIndexed++)
            if (_typeMts[_typeMapMtsIndexed] is (var mt, ITypeSymbol described))
                for (ITypeSymbol? t = described; t is not null; t = t switch { IArrayTypeSymbol a => a.ElementType, IPointerTypeSymbol p => p.PointedAtType, _ => null })
                {
                    var k = TypeMapKey(t);
                    if (!_typeMapMtsByKey.TryGetValue(k, out var list)) _typeMapMtsByKey[k] = list = [];
                    list.Add(mt.Handle);
                }
        var key = TypeMapKey(type);
        if (_typeMapMtsByKey.TryGetValue(key, out var handles))
            foreach (var handle in handles)
                if (_runtimeHandleMts.Contains(handle)) return true;
        return false;
    }

    /// <summary>ILCompiler's MaximallyConstructableType: an allocated class; any other type (struct, interface, abstract class) used as a runtime type.</summary>
    private bool IsMaximallyConstructed(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } named && ExistingLayout(named) is { } layout)
            return IsConstructed(layout);
        return IsNecessaryType(type);
    }

    /// <summary>The class layout already built for <paramref name="type"/> (none is built here: that would bring it into the program).</summary>
    private ClassLayout? ExistingLayout(INamedTypeSymbol type)
    {
        type = TypeSubstitution.EraseTupleNames(CoreLib.TryMap(type) ?? type, Compilation);
        if (!TypeSubstitution.IsGenericContext(type)) type = type.OriginalDefinition;
        return _layouts.TryGetValue(type, out var layout) ? layout : null;
    }

    private string TypeMapKey(ITypeSymbol type) => IdentityKey(CoreLib.Map(TypeSubstitution.EraseTupleNames(type, Compilation)));

    /// <summary>Writes each requested map's table: its kept entries, or the exception its creation throws.</summary>
    private void FinishTypeMaps()
    {
        foreach (var state in _typeMapGroups.Values)
        {
            if (!state.ExternalPlaceholder.IsNull)
                ReplaceTypeMapPlaceholder(state.ExternalPlaceholder, "csharpc.typemap.external", state.ExternalError,
                    state.ExternalKept.Order().Select(i => (StringLiteral(state.External[i].Key), MetadataMethodTable(state.External[i].Target))));
            if (!state.ProxyPlaceholder.IsNull)
                ReplaceTypeMapPlaceholder(state.ProxyPlaceholder, "csharpc.typemap.proxy", state.ProxyError,
                    state.ProxyKept.Order().Select(i => (MetadataMethodTable(state.Proxy[i].Source), MetadataMethodTable(state.Proxy[i].Proxy))));
        }
    }

    private void ReplaceTypeMapPlaceholder(LLVMValueRef placeholder, string name, (int Status, string Message)? error, IEnumerable<(LLVMValueRef Key, LLVMValueRef Value)> entries)
    {
        var pairs = error is { } e ? [StringLiteral(e.Message)] : entries.SelectMany(p => new[] { p.Key, p.Value }).ToList();
        var status = error is { } failed ? failed.Status : pairs.Count / 2;
        var init = Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, status), LlvmContext.ConstArray(Llvm.Ptr, [.. pairs]));
        var table = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMReplaceAllUsesWith(placeholder, table);
        Native.LLVMDeleteGlobal(placeholder);
    }
}
