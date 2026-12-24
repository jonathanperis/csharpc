using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Trimming dataflow parity for <c>[DynamicallyAccessedMembers]</c> and <c>[DynamicDependency]</c> (NativeAOT / ILLink
/// semantics): return-value flow, attribute fixed and named argument flow, <see cref="BindingFlags"/>-scoped reflection
/// lookups, property/event accessor keeping, <c>DynamicallyAccessedMemberTypes.All</c> base-type propagation, array
/// metadata, signature-filtered <c>[DynamicDependency]</c> on open and closed types, live-instance <c>object.GetType()</c>
/// hierarchy flow, and targeted <c>MakeGenericType</c>/<c>MakeGenericMethod</c> call-site tracking.
/// </summary>
public sealed partial class ModuleCodeGen
{
    internal const int DamAll = -1;
    internal const int DamInterfaces = 0x2000;

    private readonly HashSet<ISymbol> _keptAttributeDataflowSymbols = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _attrDataflowTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _attrDataflowMethods = new(SymbolEqualityComparer.Default);

    // Signature-filtered [DynamicDependency] requests ("M(System.Int32,System.String)"), separate from name-only keeping
    // so unrelated overloads on both closed types and open generic definitions stay trimmed.
    private readonly Dictionary<ITypeSymbol, List<ParsedMethodSignature>> _damSignatures = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, List<ParsedMethodSignature>> _openSignatures = new(SymbolEqualityComparer.Default);
    private readonly Queue<(ITypeSymbol Type, ParsedMethodSignature Signature)> _damSignatureQueue = [];
    private readonly HashSet<INamedTypeSymbol> _openDefinitionsReflectable = new(SymbolEqualityComparer.Default);

    // Exact types instantiated with Runtime Type identity / allocation (excluding eager unconstructed Source layouts).
    private readonly HashSet<ITypeSymbol> _reflectionVisibleTypes = new(SymbolEqualityComparer.Default);
    private readonly List<ITypeSymbol> _reflectionVisibleOrder = [];
    private readonly HashSet<INamedTypeSymbol> _liveInstanceTypes = new(SymbolEqualityComparer.Default);

    // Monotonic 1-based identity counter shared across symbol and synthetic array method records.
    private uint _nextMemberIdentityId;

    // Targeted generic methods requested by MakeGenericMethod call sites (handles any arity and canonical replay).
    private readonly Queue<(IMethodSymbol Definition, ImmutableArray<ITypeSymbol> Arguments)> _targetedGenericMethods = [];
    private readonly HashSet<(IMethodSymbol Definition, IMethodSymbol Closed)> _targetedGenericMethodSeen = new(new GenericMethodKeyComparer());

    internal bool IsDamTypeLocation(ITypeSymbol? type)
    {
        if (type is null) return false;
        var unwrapped = CoreLib.Unmap(type);
        if (unwrapped is not INamedTypeSymbol named) return false;
        return (named.Name == "Type" && named.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
            || (named.Name is "TypeInfo" or "IReflect" && named.ContainingNamespace is { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } });
    }

    internal static bool IsDamStringLocation(ITypeSymbol? type) => type?.SpecialType == SpecialType.System_String;

    internal static int ReturnDamKindsOf(IMethodSymbol method)
    {
        var def = method.OriginalDefinition;
        var kinds = DamKindsOf(def.GetReturnTypeAttributes());
        if (kinds != 0) return kinds;
        if (def is { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol property })
            return DamKindsOf(property.OriginalDefinition.GetAttributes());
        return 0;
    }

    internal static int? TryExtractBindingFlags(IMethodSymbol method, Func<int, object?> constantAt)
    {
        var parameters = method.OriginalDefinition.Parameters;
        for (var i = 0; i < parameters.Length; i++)
        {
            if (IsType(parameters[i].Type, "System.Reflection", "BindingFlags"))
                return constantAt(i) is int value ? value : null;
        }
        return null;
    }

    internal static bool HasBindingFlagsParameter(IMethodSymbol method)
    {
        foreach (var p in method.OriginalDefinition.Parameters)
            if (IsType(p.Type, "System.Reflection", "BindingFlags")) return true;
        return false;
    }

    /// <summary>
    /// Computes the exact <c>Dam*</c> visibility bits requested by a <see cref="System.Type"/> reflection lookup,
    /// honouring literal <see cref="System.Reflection.BindingFlags"/> arguments and default Public-only overloads.
    /// </summary>
    internal static int ReflectedDamKinds(IMethodSymbol target, bool hasBindingFlags, int? constantFlags)
    {
        bool keepPublic, keepNonPublic;
        if (!hasBindingFlags)
        {
            // Type.GetMethod(name) / GetConstructor(types) / GetProperty(name) / GetDefaultMembers() default to Public only.
            keepPublic = true;
            keepNonPublic = false;
        }
        else if (constantFlags is { } flags)
        {
            keepPublic = (flags & 0x10) != 0;
            keepNonPublic = (flags & 0x20) != 0;
            // InvokeMember treats empty action/visibility flags in the low byte as DefaultLookup (Public | Instance | Static).
            if (!keepPublic && !keepNonPublic && target.Name == "InvokeMember" && (flags & 0xFF) == 0)
                keepPublic = true;
        }
        else
        {
            keepPublic = true;
            keepNonPublic = true;
        }

        int Select(int pub, int nonPub) => (keepPublic ? pub : 0) | (keepNonPublic ? nonPub : 0);

        return target.Name switch
        {
            "GetProperty" or "GetProperties" => Select(DamPublicProperties, DamNonPublicProperties),
            "GetMethod" or "GetMethods" => Select(DamPublicMethods, DamNonPublicMethods),
            "GetConstructor" or "GetConstructors" => Select(DamPublicConstructors, DamNonPublicConstructors),
            "GetField" or "GetFields" => Select(DamPublicFields, DamNonPublicFields),
            "GetEvent" or "GetEvents" => Select(DamPublicEvents, DamNonPublicEvents),
            "GetNestedType" or "GetNestedTypes" => Select(DamPublicNestedTypes, DamNonPublicNestedTypes),
            "GetMember" or "GetMembers" or "GetDefaultMembers" =>
                Select(DamPublicMethods | DamPublicConstructors | DamPublicProperties | DamPublicFields | DamPublicEvents,
                    DamNonPublicMethods | DamNonPublicConstructors | DamNonPublicProperties | DamNonPublicFields | DamNonPublicEvents),
            "InvokeMember" =>
                Select(DamPublicMethods | DamPublicConstructors | DamPublicProperties | DamPublicFields,
                    DamNonPublicMethods | DamNonPublicConstructors | DamNonPublicProperties | DamNonPublicFields),
            _ => 0,
        };
    }

    internal static bool ShouldUseNameFilter(IMethodSymbol target) => target.Name is
        "GetProperty" or "GetMethod" or "GetField" or "GetEvent" or "GetNestedType" or "GetMember" or "InvokeMember";

    internal void NoteOpenDefinitionReflectable(INamedTypeSymbol definition)
    {
        var orig = definition.OriginalDefinition;
        if (_openDefinitionsReflectable.Add(orig) && (_damMarks.ContainsKey(orig) || _damNames.ContainsKey(orig) || _damSignatures.ContainsKey(orig)))
        {
            _damQueue.Enqueue(orig);
        }
    }

    internal uint NextSyntheticIdentityId(string key)
    {
        if (_syntheticIdentityIds.TryGetValue(key, out var existing)) return existing;
        return _syntheticIdentityIds[key] = ++_nextMemberIdentityId;
    }

    private readonly Dictionary<string, uint> _syntheticIdentityIds = new(StringComparer.Ordinal);

    internal void MarkDynamicallyAccessedSignature(ITypeSymbol type, ParsedMethodSignature signature)
    {
        if (IsCanonDependent(type))
        {
            if (!TryNoteSharedDynamicallyAccessedSignature(type, signature))
                CheckNotCanonical(type, "dynamically-accessed reflection metadata");
            return;
        }
        if (type.TypeKind == TypeKind.Error || type is ITypeParameterSymbol) return;
        if (type is INamedTypeSymbol named && (named.IsUnboundGenericType || TypeSubstitution.IsOpen(named)))
        {
            if (!named.IsUnboundGenericType && !named.IsDefinition) return;
            type = named.OriginalDefinition;
            NoteOpenDefinitionReflectable((INamedTypeSymbol)type);
            if (!_openSignatures.TryGetValue(type, out var openList)) _openSignatures[type] = openList = [];
            if (!ContainsSignature(openList, signature))
            {
                openList.Add(signature);
                _closedServicesScanned = 0;
            }
        }
        if (!_damSignatures.TryGetValue(type, out var list)) _damSignatures[type] = list = [];
        if (ContainsSignature(list, signature)) return;
        list.Add(signature);
        _damSignatureQueue.Enqueue((type, signature));
    }

    private static bool ContainsSignature(List<ParsedMethodSignature> list, ParsedMethodSignature candidate)
    {
        foreach (var existing in list)
        {
            if (existing.Name != candidate.Name || existing.GenericArity != candidate.GenericArity
                || existing.HasParens != candidate.HasParens || !string.Equals(existing.ReturnType, candidate.ReturnType, StringComparison.Ordinal))
                continue;
            if (existing.Parameters is null && candidate.Parameters is null) return true;
            if (existing.Parameters is null || candidate.Parameters is null || existing.Parameters.Count != candidate.Parameters.Count) continue;
            var same = true;
            for (var i = 0; i < existing.Parameters.Count; i++)
                if (!string.Equals(existing.Parameters[i], candidate.Parameters[i], StringComparison.Ordinal)) { same = false; break; }
            if (same) return true;
        }
        return false;
    }

    private void DescribeSignature(ITypeSymbol type, ParsedMethodSignature sig)
    {
        if (type is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error) return;
        CheckNotCanonical(type, "reflection metadata");
        var real = RealType(named) as INamedTypeSymbol ?? named;
        if (!_reflectionEntries.TryGetValue(type, out var entry))
        {
            entry = new ReflectionEntry { Type = type, Mt = MetadataMethodTable(type) };
            _reflectionEntries[type] = entry;
            _reflectionOrder.Add(entry);
        }

        if (sig.Name is "#ctor" or ".ctor")
        {
            foreach (var ctor in real.InstanceConstructors)
            {
                if (ctor.IsImplicitlyDeclared && real.IsValueType) continue;
                if (!MethodSignatureMatches(ctor, sig, matchGenericArity: true)) continue;
                var bit = ctor.DeclaredAccessibility == Accessibility.Public ? RiPublicConstructors : RiNonPublicConstructors;
                entry.Described |= bit;
                if (entry.Listed.Add(ctor)) entry.Constructors.Add(MethodRecord(ctor, invoker: true));
            }
            return;
        }
        if (sig.Name == "#cctor")
        {
            foreach (var cctor in real.StaticConstructors)
            {
                if (!MethodSignatureMatches(cctor, sig, matchGenericArity: true)) continue;
                entry.Described |= RiNonPublicConstructors;
                if (entry.Listed.Add(cctor)) entry.Constructors.Add(MethodRecord(cctor, invoker: false));
            }
            return;
        }

        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var listed in entry.Methods)
            if (listed.Method is { } lm) seen.Add(ClassLayout.RootOf(lm.OriginalDefinition));
        for (INamedTypeSymbol? t = real; t is not null; t = t.BaseType)
        {
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
                        or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.UserDefinedOperator or MethodKind.Conversion
                        or MethodKind.ExplicitInterfaceImplementation or MethodKind.DelegateInvoke))
                    continue;
                if (!SymbolEqualityComparer.Default.Equals(t, real) && m.DeclaredAccessibility == Accessibility.Private) continue;
                if (m.Name != sig.Name || !MethodSignatureMatches(m, sig, matchGenericArity: true)) continue;
                var root = ClassLayout.RootOf(m.OriginalDefinition);
                if ((m.IsVirtual || m.IsOverride || m.IsAbstract) && !seen.Add(root)) continue;
                var bit = m.DeclaredAccessibility == Accessibility.Public ? RiPublicMethods : RiNonPublicMethods;
                if (entry.Listed.Contains(m)) { entry.Described |= bit; continue; }
                try
                {
                    var record = MethodRecord(m, invoker: true, lazy: true);
                    entry.Described |= bit;
                    entry.Listed.Add(m);
                    entry.Methods.Add(record);
                }
                catch (CompileError) { }
            }
        }
    }

    private void DescribeArrayType(IArrayTypeSymbol array, int kinds, string? name)
    {
        CheckNotCanonical(array, "reflection metadata");
        if (!_reflectionEntries.TryGetValue(array, out var entry))
        {
            entry = new ReflectionEntry { Type = array, Mt = MetadataMethodTable(array) };
            _reflectionEntries[array] = entry;
            _reflectionOrder.Add(entry);
        }
        bool wantAllPublicCtors = (kinds & DamPublicConstructors) == DamPublicConstructors;
        uint wanted = (wantAllPublicCtors ? RiPublicConstructors : 0) | ((kinds & DamNonPublicConstructors) != 0 ? RiNonPublicConstructors : 0)
            | ((kinds & DamPublicMethods) != 0 ? RiPublicMethods : 0) | ((kinds & DamNonPublicMethods) != 0 ? RiNonPublicMethods : 0)
            | ((kinds & DamPublicProperties) != 0 ? RiPublicProperties : 0) | ((kinds & DamNonPublicProperties) != 0 ? RiNonPublicProperties : 0)
            | ((kinds & DamPublicFields) != 0 ? RiPublicFields : 0) | ((kinds & DamNonPublicFields) != 0 ? RiNonPublicFields : 0)
            | ((kinds & DamPublicEvents) != 0 ? RiPublicEvents : 0) | ((kinds & DamNonPublicEvents) != 0 ? RiNonPublicEvents : 0);
        if (!_eventsQueried) wanted &= ~(RiPublicEvents | RiNonPublicEvents);
        var added = wanted & ~entry.Complete;
        if (name is null) added &= ~entry.Described;
        if (added == 0) return;
        entry.Described |= added;
        if (name is null) entry.Complete |= added;

        var arrayKey = IdentityKey(array);
        var int32 = Compilation.GetSpecialType(SpecialType.System_Int32);

        if ((added & RiPublicConstructors) != 0 && name is null or ".ctor")
        {
            void AddArrayCtor(int paramCount)
            {
                var key = $"arrayctor:{arrayKey}:{paramCount}";
                if (!entry.SyntheticKeys.Add(key)) return;
                entry.Constructors.Add(SyntheticArrayMethodRecord(".ctor", entry.Mt, LlvmContext.Null(Llvm.Ptr),
                    Enumerable.Range(0, paramCount).Select(i => (paramCount == 1 ? "length" : $"length{i}", (ITypeSymbol)int32, false)).ToArray(),
                    byRefReturn: false, methodAttributes: 0x1886u, key));
            }
            AddArrayCtor(array.Rank);
            if (!array.IsSZArray) AddArrayCtor(array.Rank * 2);
        }

        var systemArray = Compilation.GetSpecialType(SpecialType.System_Array);
        if ((added & (RiPublicProperties | RiNonPublicProperties)) != 0) DescribeProperties(entry, systemArray, added, name);
        if ((added & (RiPublicFields | RiNonPublicFields)) != 0) DescribeFields(entry, systemArray, added, name);
        if ((added & (RiPublicEvents | RiNonPublicEvents)) != 0) DescribeEvents(entry, systemArray, added, name);
        if ((added & (RiPublicMethods | RiNonPublicMethods)) == 0) return;

        if ((added & RiPublicMethods) != 0)
        {
            var dimParams = Enumerable.Range(0, array.Rank).Select(i => (array.Rank == 1 ? "index" : $"index{i}", (ITypeSymbol)int32, false)).ToArray();
            var elemMt = MetadataMethodTable(DynamicErasure.Erase(array.ElementType, Compilation));
            if (name is null or "Get" && entry.SyntheticKeys.Add($"arraymethod:{arrayKey}:Get"))
                entry.Methods.Add(SyntheticArrayMethodRecord("Get", entry.Mt, elemMt, dimParams, byRefReturn: false, methodAttributes: 0x86u, $"arraymethod:{arrayKey}:Get"));
            if (name is null or "Set" && entry.SyntheticKeys.Add($"arraymethod:{arrayKey}:Set"))
                entry.Methods.Add(SyntheticArrayMethodRecord("Set", entry.Mt, LlvmContext.Null(Llvm.Ptr),
                    [.. dimParams, ("value", DynamicErasure.Erase(array.ElementType, Compilation), false)], byRefReturn: false, methodAttributes: 0x86u, $"arraymethod:{arrayKey}:Set"));
            if (name is null or "Address" && entry.SyntheticKeys.Add($"arraymethod:{arrayKey}:Address"))
                entry.Methods.Add(SyntheticArrayMethodRecord("Address", entry.Mt, elemMt, dimParams, byRefReturn: true, methodAttributes: 0x86u, $"arraymethod:{arrayKey}:Address"));
        }

        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var listed in entry.Methods)
            if (listed.Method is { } lm) seen.Add(ClassLayout.RootOf(lm.OriginalDefinition));
        for (INamedTypeSymbol? t = systemArray; t is not null; t = t.BaseType)
        {
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
                        or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.UserDefinedOperator or MethodKind.Conversion
                        or MethodKind.ExplicitInterfaceImplementation))
                    continue;
                if (m.DeclaredAccessibility == Accessibility.Private) continue;
                if ((added & (m.DeclaredAccessibility == Accessibility.Public ? RiPublicMethods : RiNonPublicMethods)) == 0) continue;
                if (name is not null && m.MetadataName != name) continue;
                var root = ClassLayout.RootOf(m.OriginalDefinition);
                if ((m.IsVirtual || m.IsOverride || m.IsAbstract) && !seen.Add(root)) continue;
                if (entry.Listed.Contains(m)) continue;
                try
                {
                    var record = MethodRecord(m, invoker: true, lazy: true);
                    entry.Listed.Add(m);
                    entry.Methods.Add(record);
                }
                catch (CompileError) { }
            }
        }
    }

    private MethodRecordData SyntheticArrayMethodRecord(string name, LLVMValueRef declaringMt, LLVMValueRef returnTypeMt,
        (string Name, ITypeSymbol Type, bool ByRef)[] parameters, bool byRefReturn, uint methodAttributes, string syntheticKey)
    {
        var none = LlvmContext.Null(Llvm.Ptr);
        var paramRecords = new List<ParameterRecordData>(parameters.Length);
        foreach (var (pName, pType, byRef) in parameters)
            paramRecords.Add(new ParameterRecordData(CString(pName), MetadataMethodTable(pType), none, [], byRef ? (1u << 17) : 0u));
        return new MethodRecordData
        {
            Method = null,
            SyntheticKey = syntheticKey,
            Name = CString(name),
            Declaring = declaringMt,
            ReturnType = returnTypeMt,
            Invoke = none,
            Function = none,
            OpenFunction = none,
            Parameters = paramRecords,
            Attributes = [],
            ReturnAttributes = [],
            MethodAttributes = methodAttributes,
            Flags = byRefReturn ? 8u /* CSRT_METHOD_BYREF_RETURN */ : 0u,
            ImplFlags = (uint)System.Reflection.MethodImplAttributes.Runtime,
        };
    }

    internal void MarkPropertyAccessors(IPropertySymbol property)
    {
        var declaring = property.ContainingType;
        if (declaring is null || TypeSubstitution.IsOpen(declaring) || IsCanonDependent(declaring)) return;
        if (property.GetMethod is { } getter)
            MarkDynamicallyAccessed(declaring, getter.DeclaredAccessibility == Accessibility.Public ? DamPublicMethods : DamNonPublicMethods, getter.MetadataName);
        if (property.SetMethod is { } setter)
            MarkDynamicallyAccessed(declaring, setter.DeclaredAccessibility == Accessibility.Public ? DamPublicMethods : DamNonPublicMethods, setter.MetadataName);
    }

    internal void MarkEventAccessors(IEventSymbol ev)
    {
        var declaring = ev.ContainingType;
        if (declaring is null || TypeSubstitution.IsOpen(declaring) || IsCanonDependent(declaring)) return;
        void MarkAccessor(IMethodSymbol? accessor)
        {
            if (accessor is null) return;
            MarkDynamicallyAccessed(declaring, accessor.DeclaredAccessibility == Accessibility.Public ? DamPublicMethods : DamNonPublicMethods, accessor.MetadataName);
        }
        MarkAccessor(ev.AddMethod);
        MarkAccessor(ev.RemoveMethod);
        MarkAccessor(ev.RaiseMethod);
    }

    private bool IsFrameworkAssemblySymbol(ISymbol symbol)
    {
        var def = symbol.OriginalDefinition;
        return def.MetadataToken != 0 && Il.OwnerOf(def) is { } il && IsSharedFrameworkAssembly(il.Path);
    }

    private bool ShouldApplyAttributeDataflow(ISymbol owner)
    {
        if (owner is INamedTypeSymbol named)
            return !IsFrameworkAssemblySymbol(named) || _damMarks.ContainsKey(named) || _damMarks.ContainsKey(named.OriginalDefinition)
                || _damNames.ContainsKey(named) || _damSignatures.ContainsKey(named);
        if (owner.ContainingType is { } ct) return ShouldApplyAttributeDataflow(ct);
        return !IsFrameworkAssemblySymbol(owner);
    }

    private INamedTypeSymbol? ResolveAssemblyQualifiedType(string fullName)
    {
        var comma = fullName.IndexOf(',');
        if (comma < 0) return Compilation.GetTypeByMetadataName(fullName.Trim());
        var metadataName = fullName[..comma].Trim();
        var rest = fullName[(comma + 1)..];
        var nextComma = rest.IndexOf(',');
        var asmName = (nextComma < 0 ? rest : rest[..nextComma]).Trim();
        if (asmName.Length > 0)
        {
            if (string.Equals(Compilation.Assembly.Identity.Name, asmName, StringComparison.OrdinalIgnoreCase)
                && Compilation.Assembly.GetTypeByMetadataName(metadataName) is { } local)
                return local;
            foreach (var referenced in Compilation.SourceModule.ReferencedAssemblySymbols)
                if (string.Equals(referenced.Identity.Name, asmName, StringComparison.OrdinalIgnoreCase)
                    && referenced.GetTypeByMetadataName(metadataName) is { } found)
                    return found;
        }
        return Compilation.GetTypeByMetadataName(metadataName);
    }

    /// <summary>
    /// Propagates <c>[DynamicallyAccessedMembers]</c> from fixed and named arguments of custom attributes on
    /// methods, return values, parameters, associated properties/events, types and fields.
    /// </summary>
    internal void KeepDamAttributeArguments(IEnumerable<AttributeInstance> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (IsType(attribute.Constructor.ContainingType, "System.ComponentModel", "TypeConverterAttribute")
                && attribute.Fixed is [{ Value: string converterName }]
                && ResolveAssemblyQualifiedType(converterName) is { } converter)
                MarkDynamicallyAccessed(converter, DamConstructors);

            var parameters = attribute.Constructor.OriginalDefinition.Parameters;
            for (var i = 0; i < attribute.Fixed.Length && i < parameters.Length; i++)
            {
                if (DamKindsOf(parameters[i].GetAttributes()) is var kinds and not 0)
                    KeepDamAttributeValue(attribute.Fixed[i].Value, parameters[i].Type, kinds);
            }

            foreach (var (argName, isField, val) in attribute.Named)
            {
                for (var at = attribute.Constructor.ContainingType; at is not null; at = at.BaseType)
                {
                    var matched = false;
                    foreach (var member in at.GetMembers(argName))
                    {
                        var memberType = isField && member is IFieldSymbol f ? f.Type : !isField && member is IPropertySymbol p ? p.Type : null;
                        if (memberType is null) continue;
                        if (DamKindsOf(member.OriginalDefinition.GetAttributes()) is var kinds and not 0)
                            KeepDamAttributeValue(val.Value, memberType, kinds);
                        matched = true;
                        break;
                    }
                    if (matched) break;
                }
            }
        }
    }

    private void KeepDamAttributeValue(object? value, ITypeSymbol locationType, int kinds)
    {
        if (value is ITypeSymbol type)
            MarkDynamicallyAccessed(type, kinds);
        else if (value is string name && IsDamStringLocation(locationType) && ResolveAssemblyQualifiedType(name) is { } named)
            MarkDynamicallyAccessed(named, kinds);
    }

    private void ApplyDamFromSymbolAttributes(ISymbol? symbol, ImmutableArray<AttributeData> data)
    {
        if (symbol is null || data.IsDefaultOrEmpty || !_keptAttributeDataflowSymbols.Add(symbol)) return;
        List<AttributeInstance>? list = null;
        foreach (var a in data)
        {
            if (FromAttributeData(a) is { } inst) (list ??= []).Add(inst);
        }
        if (list is not null) KeepDamAttributeArguments(list);
    }

    internal void NoteMethodAttributeDataflow(IMethodSymbol method)
    {
        var def = method.OriginalDefinition;
        if (CoreLib.IsCoreLib(def) || IsFrameworkAssemblySymbol(def) || !_attrDataflowMethods.Add(def)) return;
        ApplyDamFromSymbolAttributes(def, def.GetAttributes());
        var returnAttrs = def.GetReturnTypeAttributes();
        if (!returnAttrs.IsDefaultOrEmpty)
        {
            List<AttributeInstance>? returnList = null;
            foreach (var a in returnAttrs)
                if (FromAttributeData(a) is { } inst) (returnList ??= []).Add(inst);
            if (returnList is not null) KeepDamAttributeArguments(returnList);
        }
        foreach (var p in def.Parameters)
            ApplyDamFromSymbolAttributes(p, p.GetAttributes());
        if (def.AssociatedSymbol is { } assoc)
            ApplyDamFromSymbolAttributes(assoc, assoc.OriginalDefinition.GetAttributes());
        if (def.ContainingType is { } ct) NoteTypeAttributeDataflow(ct);
    }

    internal void NoteTypeAttributeDataflow(INamedTypeSymbol type)
    {
        var orig = type.OriginalDefinition;
        if (IsCompilerInternalType(orig) || CoreLib.IsCoreLib(orig) || IsFrameworkAssemblySymbol(orig) || !_attrDataflowTypes.Add(orig)) return;
        ApplyDamFromSymbolAttributes(orig, orig.GetAttributes());
        foreach (var member in orig.GetMembers())
            if (member is IFieldSymbol or IPropertySymbol or IEventSymbol)
                ApplyDamFromSymbolAttributes(member, member.OriginalDefinition.GetAttributes());
    }

    internal void NoteDataflowInstantiationHierarchy(INamedTypeSymbol type)
    {
        if (type.IsDefinition || type.IsUnboundGenericType || TypeSubstitution.IsOpen(type) || IsCanonDependent(type)) return;
        void WalkType(INamedTypeSymbol start)
        {
            if (!_damInstantiations.Add(start)) return;
            for (var b = start; b is not null && b.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum); b = b.BaseType)
                WalkContainingAndArgs(b);
            foreach (var itf in start.AllInterfaces)
                WalkContainingAndArgs(itf);
        }
        void WalkContainingAndArgs(INamedTypeSymbol node)
        {
            for (INamedTypeSymbol? t = node; t is not null; t = t.ContainingType)
            {
                if (!t.IsGenericType || t.IsDefinition || t.IsUnboundGenericType || TypeSubstitution.IsOpen(t)) continue;
                if (!ReferenceEquals(t, node) && !_damInstantiations.Add(t)) continue;
                for (var i = 0; i < t.TypeParameters.Length; i++)
                {
                    if (DamKindsOf(t.OriginalDefinition.TypeParameters[i].GetAttributes()) is var kinds and not 0)
                        MarkDynamicallyAccessed(t.TypeArguments[i], kinds);
                    if (t.TypeArguments[i] is INamedTypeSymbol nestedArg)
                        WalkType(nestedArg);
                }
            }
        }
        WalkType(type);
    }

    internal static bool IsCompilerInternalType(ITypeSymbol type)
    {
        for (var cur = type as INamedTypeSymbol; cur is not null; cur = cur.ContainingType)
            if (!cur.IsAnonymousType && cur.MetadataName.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal))
                return true;
        return false;
    }

    internal void NoteReflectionVisibleType(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error || type is ITypeParameterSymbol || IsCanonDependent(type) || IsCompilerInternalType(type)) return;
        var real = RealType(type);
        if (real is INamedTypeSymbol nr && (nr.IsUnboundGenericType || TypeSubstitution.IsOpen(nr)) && !nr.IsDefinition)
            real = nr.OriginalDefinition;
        if (IsCompilerInternalType(real)) return;
        if (_reflectionVisibleTypes.Add(real))
        {
            _reflectionVisibleOrder.Add(real);
            if (real is INamedTypeSymbol named && !TypeSubstitution.IsOpen(named) && !named.IsUnboundGenericType)
            {
                NoteTypeAttributeDataflow(named);
                TriggerBranchGate(BranchGateKind.ReflectionVisible, named);
            }
        }
    }

    internal void NoteLiveInstanceClass(ClassLayout layout)
    {
        NoteClassConstructedForGatedMethods(layout);
        for (var cur = layout; cur is not null; cur = cur.Base)
        {
            var type = cur.Type;
            if (type.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) break;
            NoteReflectionVisibleType(type);
            if (!_liveInstanceTypes.Add(type)) break;
            NoteAnnotatedHierarchy(type);
        }
    }

    internal void NoteLiveInstanceStruct(INamedTypeSymbol type)
    {
        NoteReflectionVisibleType(type);
        if (_liveInstanceTypes.Add(type)) NoteAnnotatedHierarchy(type);
    }

    /// <summary>
    /// Exposes reflection-visible nested types (including open definitions of generic nested types) under their enclosing
    /// type for <c>Type.GetNestedType(s)</c> without marking unreached siblings or forcing <c>DamWholeType</c> onto types
    /// reached only via <c>typeof</c>.
    /// </summary>
    private Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> CollectNestedTypeEntries()
    {
        var merged = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
        foreach (var (owner, kept) in _nestedTypes)
            merged[owner] = [.. kept];
        foreach (var t in _reflectionVisibleOrder)
        {
            if (t is not INamedTypeSymbol { ContainingType: { } owner } nested || owner.IsGenericType) continue;
            if (nested.IsGenericType) nested = nested.OriginalDefinition;
            if (nested.TypeKind == TypeKind.Error || owner.TypeKind == TypeKind.Error || IsCompilerInternalType(nested) || IsCompilerInternalType(owner)) continue;
            if (_descriptorPartialTypes.Contains(owner)) continue;
            if (!merged.TryGetValue(owner, out var list)) merged[owner] = list = [];
            if (!list.Contains(nested, SymbolEqualityComparer.Default))
                list.Add(nested);
        }
        return merged;
    }

    internal void NoteMakeGenericTypeSite(ITypeSymbol targetType, IReadOnlyList<ITypeSymbol> argTypes)
    {
        if (targetType is not INamedTypeSymbol { IsGenericType: true } open) return;
        TriggerBranchGateForGenericDef(open.OriginalDefinition);
        open = open.ConstructedFrom;
        if (IsCanonDependent(open) || argTypes.Any(IsCanonDependent))
        {
            TryNoteSharedMakeGenericTypeSite(open.OriginalDefinition, [.. argTypes]);
            return;
        }
        if (argTypes.Any(a => TypeSubstitution.IsOpen(a) || a is ITypeParameterSymbol)) return;
        INamedTypeSymbol closed;
        if (open.ContainingType is { } enclosing && TypeSubstitution.IsOpen(enclosing))
        {
            if (ConstructNestedGeneric(open, argTypes) is not { } nested || TypeSubstitution.IsOpen(nested)) return;
            if (IsCanonDependent(nested))
            {
                TryNoteSharedMakeGenericTypeSite(open.OriginalDefinition, [.. argTypes]);
                return;
            }
            var chain = new List<INamedTypeSymbol>();
            for (var cur = nested; cur is not null; cur = cur.ContainingType) chain.Add(cur);
            chain.Reverse();
            var allParams = ImmutableArray.CreateBuilder<ITypeParameterSymbol>();
            var allArgs = ImmutableArray.CreateBuilder<ITypeSymbol>();
            foreach (var part in chain)
            {
                allParams.AddRange(part.OriginalDefinition.TypeParameters);
                allArgs.AddRange(part.TypeArguments);
            }
            if (allParams.Count > 0 && !SatisfiesConstraints(allParams.ToImmutable(), allArgs.ToImmutable())) return;
            closed = nested;
        }
        else
        {
            if (open.TypeParameters.Length != argTypes.Count) return;
            var args = argTypes.ToImmutableArray();
            if (!SatisfiesConstraints(open.TypeParameters, args)) return;
            closed = open.Construct([.. args]);
        }
        try
        {
            NoteDynamicallyAccessedInstantiation(closed);
            MarkDynamicallyAccessed(closed, DamConstructors);
            var real = RealType(closed);
            _programInstantiatedSet.Add(real);
            NoteReflectionVisibleType(closed);
            MetadataMethodTable(closed);
        }
        catch (CompileError) { }
    }

    internal void NoteMakeGenericMethodSite(IMethodSymbol targetMethod, IReadOnlyList<ITypeSymbol> argTypes)
    {
        if (!targetMethod.IsGenericMethod) return;
        var def = targetMethod.ConstructedFrom;
        if (IsCanonDependentMethod(def) || argTypes.Any(IsCanonDependent))
        {
            TryNoteSharedMakeGenericMethodSite(def, [.. argTypes]);
            return;
        }
        if (TypeSubstitution.IsOpen(def.ContainingType) || def.TypeParameters.Length != argTypes.Count) return;
        if (argTypes.Any(a => TypeSubstitution.IsOpen(a) || a is ITypeParameterSymbol)) return;
        var args = argTypes.ToImmutableArray();
        if (!SatisfiesConstraints(def.TypeParameters, args)) return;
        var closed = def.Construct([.. args]);
        NoteDynamicallyAccessedInstantiation(closed);
        if (_genericMethodDefSeen.Add(def)) _genericMethodDefinitions.Add(def);
        GenericMethodTable();
        if (_targetedGenericMethodSeen.Add((def, closed)))
            _targetedGenericMethods.Enqueue((def, args));
    }

    private bool EmitDataflowMetadataRound()
    {
        var any = false;
        while (_damSignatureQueue.TryDequeue(out var entry))
        {
            any = true;
            try { DescribeSignature(entry.Type, entry.Signature); }
            catch (CompileError error) { Errors.Add(error); }
        }
        if (_targetedGenericMethods.Count > 0)
        {
            var tablePtr = GenericMethodTable();
            while (_targetedGenericMethods.TryDequeue(out var item))
            {
                var (def, args) = item;
                if (_methodRecords.TryGetValue(def, out var defRec) && defRec.OpenFunction.IsNull)
                    defRec.OpenFunction = tablePtr;
                var closed = def.Construct([.. args]);
                if (!_genericMethodKeys.Add((def, closed))) continue;
                try
                {
                    var argMts = args.Select(a => MetadataMethodTable(a)).ToList();
                    var defGlobal = DeferredMethodRecordGlobal(def);
                    PromoteNonSpeculative(closed);
                    var closedGlobal = DeferredMethodRecordGlobal(closed);
                    _genericMethods.Add((MemberIdentity(def), defGlobal, argMts, MemberIdentity(closed), closedGlobal));
                    any = true;
                }
                catch (CompileError) { }
            }
        }
        return any;
    }

    internal static IReadOnlyList<IMethodSymbol> ResolveCandidateMethods(ITypeSymbol targetType, string methodName, int? genericArity = null, int? parameterCount = null)
    {
        if (targetType is not INamedTypeSymbol named) return [];
        var matches = new List<IMethodSymbol>();
        for (INamedTypeSymbol? t = named; t is not null; t = t.BaseType)
        {
            foreach (var m in t.GetMembers(methodName).OfType<IMethodSymbol>())
            {
                if (genericArity is { } ga && m.Arity != ga) continue;
                if (parameterCount is { } pc && m.Parameters.Length != pc) continue;
                matches.Add(m);
            }
        }
        return matches;
    }

    private ITypeSymbol? TryConstructNestedResult(INamedTypeSymbol named, ITypeSymbol[]? concreteArgs)
    {
        if (concreteArgs is null || concreteArgs.Length == 0) return null;
        var constructed = ConstructNestedGeneric(named, concreteArgs);
        return constructed is not null && !IsCanonDependent(constructed) && !TypeSubstitution.IsOpen(constructed)
            ? constructed : null;
    }

    internal ITypeSymbol? ResolveConstructedResult(ITypeSymbol openType, IReadOnlyList<ITypeSymbol?>? argTypes)
    {
        if (openType is not INamedTypeSymbol { IsGenericType: true } named) return null;
        var def = named.ConstructedFrom;
        if (def.ContainingType is { } enclosing && TypeSubstitution.IsOpen(enclosing))
        {
            if (argTypes is { Count: > 0 })
            {
                var nestedArgs = new ITypeSymbol[argTypes.Count];
                var ok = true;
                for (var i = 0; i < argTypes.Count; i++)
                {
                    var arg = argTypes[i];
                    if (arg is null || TypeSubstitution.IsOpen(arg) || arg is ITypeParameterSymbol || IsCanonDependent(arg)) { ok = false; break; }
                    nestedArgs[i] = arg;
                }
                if (ok && TryConstructNestedResult(named, nestedArgs) is { } nested) return nested;
            }
            return named;
        }
        if (argTypes is null || argTypes.Count != def.TypeParameters.Length) return def;
        var nonNullArgs = new ITypeSymbol[argTypes.Count];
        for (var i = 0; i < argTypes.Count; i++)
        {
            var arg = argTypes[i];
            if (arg is null || TypeSubstitution.IsOpen(arg) || arg is ITypeParameterSymbol) return def;
            nonNullArgs[i] = arg;
        }
        return IsCanonDependent(def) || nonNullArgs.Any(IsCanonDependent) ? def : def.Construct(nonNullArgs);
    }

    internal ITypeSymbol? ResolveConstructedResult(ITypeSymbol openType, IlTypeArray? argTypes)
    {
        if (openType is not INamedTypeSymbol { IsGenericType: true } named) return null;
        var def = named.ConstructedFrom;
        if (def.ContainingType is { } enclosing && TypeSubstitution.IsOpen(enclosing))
        {
            if (argTypes is { Length: > 0 })
            {
                var nestedArgs = new ITypeSymbol[argTypes.Length];
                var ok = true;
                for (var i = 0; i < argTypes.Length; i++)
                {
                    if (argTypes.HasUnknown[i] || argTypes.Slots[i].Count != 1) { ok = false; break; }
                    var arg = argTypes.Slots[i][0];
                    if (TypeSubstitution.IsOpen(arg) || arg is ITypeParameterSymbol || IsCanonDependent(arg)) { ok = false; break; }
                    nestedArgs[i] = arg;
                }
                if (ok && TryConstructNestedResult(named, nestedArgs) is { } nested) return nested;
            }
            return named;
        }
        if (argTypes is null || argTypes.Length != def.TypeParameters.Length) return def;
        var singleArgs = new ITypeSymbol[argTypes.Length];
        for (var i = 0; i < argTypes.Length; i++)
        {
            if (argTypes.HasUnknown[i] || argTypes.Slots[i].Count != 1) return def;
            var arg = argTypes.Slots[i][0];
            if (TypeSubstitution.IsOpen(arg) || arg is ITypeParameterSymbol) return def;
            singleArgs[i] = arg;
        }
        return IsCanonDependent(def) || singleArgs.Any(IsCanonDependent) ? def : def.Construct(singleArgs);
    }

    internal static IReadOnlyList<ITypeSymbol[]>? ExpandTypeArrayCombinations(IlTypeArray? argTypes, Func<ITypeSymbol, ITypeSymbol> substitute)
    {
        if (argTypes is null || argTypes.Length == 0 || argTypes.Length > 16) return null;
        long total = 1;
        for (var i = 0; i < argTypes.Length; i++)
        {
            if (argTypes.HasUnknown[i] || argTypes.Slots[i].Count == 0) return null;
            total *= argTypes.Slots[i].Count;
            if (total > 32) return null;
        }
        var result = new List<ITypeSymbol[]>((int)total);
        void Build(int idx, ITypeSymbol[] cur)
        {
            if (idx == argTypes.Length) { result.Add((ITypeSymbol[])cur.Clone()); return; }
            foreach (var raw in argTypes.Slots[idx])
            {
                cur[idx] = substitute(raw);
                Build(idx + 1, cur);
            }
        }
        Build(0, new ITypeSymbol[argTypes.Length]);
        return result;
    }
}

/// <summary>Per-element candidate types stored into a fixed-length <c>Type[]</c> across IL blocks/branches.</summary>
internal sealed class IlTypeArray(int length)
{
    public int Length { get; } = length;
    public List<ITypeSymbol>[] Slots { get; } = [.. Enumerable.Range(0, length).Select(_ => new List<ITypeSymbol>())];
    public bool[] HasUnknown { get; } = new bool[length];

    public void Record(int index, IReadOnlyList<ITypeSymbol> types)
    {
        if ((uint)index >= (uint)Length) return;
        if (types.Count == 0) { HasUnknown[index] = true; return; }
        var slot = Slots[index];
        foreach (var t in types)
            if (!slot.Contains(t, SymbolEqualityComparer.Default)) slot.Add(t);
    }

    public void MarkAllUnknown() => Array.Fill(HasUnknown, true);

    public IlTypeArray Clone()
    {
        var copy = new IlTypeArray(Length);
        for (var i = 0; i < Length; i++)
        {
            copy.Slots[i].AddRange(Slots[i]);
            copy.HasUnknown[i] = HasUnknown[i];
        }
        return copy;
    }

    public static IlTypeArray? Merge(IlTypeArray? a, IlTypeArray? b)
    {
        if (a is null || b is null || a.Length != b.Length) return null;
        var merged = a.Clone();
        for (var i = 0; i < merged.Length; i++)
        {
            merged.HasUnknown[i] |= b.HasUnknown[i];
            foreach (var t in b.Slots[i])
                if (!merged.Slots[i].Contains(t, SymbolEqualityComparer.Default)) merged.Slots[i].Add(t);
        }
        return merged;
    }
}
