using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Interface dispatch (docs/03-lowering.md#interfaces).
///
/// Every interface (user or library, each constructed generic interface separately) gets an
/// identity "method table" global flagged CSRT_MT_INTERFACE. Every class method table carries an
/// interface map: one { interface MT, slot table } entry per implemented interface, flattened over
/// the class hierarchy and interface inheritance, where the slot table lists the implementing
/// functions in the interface's member order.
///
///   call:  slots = csrt_interface_slots(obj, @IFoo.MT)   ; linear scan of a short map
///          fn    = slots[index of member in IFoo]
///
/// When the receiver's static type is a concrete class (very common after monomorphization:
/// `T : IComparable&lt;T&gt;` with T = Person) the call is devirtualized at compile time instead.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _interfaceTables = new(SymbolEqualityComparer.Default);

    private int _interfaceCallSites;

    /// <summary>A call site's receiver cache for csrt_interface_slots_cached: one zeroed word (.bss).</summary>
    public LLVMValueRef NewInterfaceCallSiteCache()
    {
        var cache = Module.AddGlobal($"csrt.icache.{_interfaceCallSites++}", Llvm.I64, Llvm.ConstInt(Llvm.I64, 0), linkage: LLVMLinkage.Private);
        Native.LLVMSetAlignment(cache, 8);
        return cache;
    }

    /// <summary>A call site's receiver cache scoped to its owning function so edits elsewhere never renumber it.</summary>
    public LLVMValueRef NewInterfaceCallSiteCache(LLVMValueRef ownerFn, int localIndex)
    {
        var ownerHash = Fnv1a64Hex(Native.TakeName(ownerFn));
        var cache = Module.AddGlobal($"csrt.icache.{ownerHash}.{localIndex}", Llvm.I64, Llvm.ConstInt(Llvm.I64, 0), linkage: LLVMLinkage.Private);
        Native.LLVMSetAlignment(cache, 8);
        return cache;
    }

    public LLVMValueRef InterfaceMethodTable(INamedTypeSymbol itf)
    {
        if (IsCanonDependent(itf)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        itf = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
        if (_interfaceTables.TryGetValue(itf, out var g)) return MarkRuntimeHandle(g);
        if (TypeSubstitution.IsOpen(itf)) throw CompileError.Unsupported($"open generic interface '{itf}'", itf);
        var (itfMtName, itfMtNameFlag) = MtNameField(Mangler.MetadataName(itf), preferRelroFree: true);
        var isDynamicImpl = IsDynamicInterfaceCastableImplementation(itf);
        var dynFlag = isDynamicImpl ? CsrtMtDynamicCastable : 0u;
        var init = Llvm.ConstStruct(LlvmContext.Null(Llvm.Ptr), itfMtName,
            Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstUInt(Llvm.I32, 2u /* CSRT_MT_INTERFACE */ | dynFlag | itfMtNameFlag),
            LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0));
        g = Module.AddGlobal(Mangler.TypeSymbol(itf, "IMT"), Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(g, 8);
        NoteInterfaceInstantiation(itf);
        _interfaceTables[itf] = g;
        _interfaceTableOrder.Add(itf);
        _pendingKnownInterfaceMts.Enqueue((g, itf));
        MarkRuntimeHandle(g);
        if (isDynamicImpl && !_methodTablesFinished)
        {
            ForceRuntimeHandle(g);
            AddPendingDynamicImplTable(itf, g, itfMtName, itfMtNameFlag);
        }
        if (_enumsAwaitingSpanFormattable.Count > 0 && itf is { Name: "ISpanFormattable", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
        {
            var waiting = _enumsAwaitingSpanFormattable.ToArray();
            _enumsAwaitingSpanFormattable.Clear();
            foreach (var add in waiting) add();
        }
        return g;
    }

    private readonly HashSet<INamedTypeSymbol> _interfaceBasesListed = new(SymbolEqualityComparer.Default);
    private readonly List<(LLVMValueRef Itf, LLVMValueRef[] Bases)> _interfaceBasesRecords = [];

    /// <summary>
    /// An interface that is a type argument of a variant interface (IEnumerable&lt;IDerived&gt; tested as
    /// IEnumerable&lt;IBase&gt;) registers its base interfaces (all of them) at startup, so the runtime's variance
    /// check sees IDerived : IBase (csrt.c argument_assignable). A side table: interface method tables'
    /// own fields already hold their string and array slot tables (RefreshInterfaceTable).
    /// </summary>
    internal void RegisterInterfaceBases(INamedTypeSymbol itf)
    {
        itf = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
        if (itf.AllInterfaces.IsEmpty || !_interfaceBasesListed.Add(itf)) return;
        var bases = itf.AllInterfaces.Select(InterfaceMethodTable).ToArray();
        _interfaceBasesRecords.Add((InterfaceMethodTable(itf), bases));
    }

    /// <summary>Dispatchable members of one interface (not inherited ones), in slot order.</summary>
    public IReadOnlyList<IMethodSymbol> InterfaceSlots(INamedTypeSymbol itf)
    {
        if (_interfaceSlotsList.TryGetValue(itf, out var cached)) return cached;
        // Generic interface methods (generic virtual methods) have no slots: they'd need one per instantiation.
        var slots = InterfaceSlotsArray(itf);
        return _interfaceSlotsList[itf] = slots;
    }

    private ImmutableArray<IMethodSymbol> InterfaceSlotsArray(INamedTypeSymbol itf)
    {
        if (_interfaceSlots.TryGetValue(itf, out var cached)) return cached;
        return _interfaceSlots[itf] = [.. itf.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsStatic && (m.IsAbstract || m.IsVirtual) && !m.IsGenericMethod)];
    }

    public int InterfaceSlotIndex(INamedTypeSymbol itf, IMethodSymbol member)
    {
        var slots = InterfaceSlotsArray(itf);
        for (var i = 0; i < slots.Length; i++)
            if (SymbolEqualityComparer.Default.Equals(slots[i], member)) return i;
        for (var i = 0; i < slots.Length; i++)
            if (SymbolEqualityComparer.Default.Equals(slots[i].OriginalDefinition, member.OriginalDefinition)) return i;
        throw CompileError.Unsupported($"interface member '{member}'", member);
    }

    /// <summary>
    /// Records a class method table's interfaces and creates their interface method tables now so the
    /// builtin-type and variance registrations in main see them; slot tables and interface maps are
    /// materialized and deduplicated in FinishMethodTables once construction and dispatch reach a fixed point.
    /// </summary>
    private void EmitInterfaceMap(PendingMethodTable table)
    {
        var layout = table.Layout;
        var interfaces = DerivedFirstInterfaces(layout.Type);
        if (interfaces.Count == 0) return;
        // The runtime's interface cache keeps a map index in 16 bits (csrt_interface_slots).
        if (interfaces.Count >= 0x10000) throw CompileError.Unsupported($"type '{layout.Type}' implementing {interfaces.Count} interfaces", layout.Type);
        HashSet<INamedTypeSymbol> seenIfaces = new(SymbolEqualityComparer.Default);
        foreach (var itf in interfaces)
        {
            var canonical = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
            if (!seenIfaces.Add(canonical)) continue;
            MapInterfaceMethodTable(itf);
            table.Interfaces.Add((itf, InterfaceSlots(itf)));
        }
    }

    internal LLVMValueRef MapInterfaceMethodTable(INamedTypeSymbol itf)
    {
        _metadataMethodTableDepth++;
        try { return InterfaceMethodTable(itf); }
        finally { _metadataMethodTableDepth--; }
    }

    internal static bool IsDynamicInterfaceCastableType(INamedTypeSymbol itf) =>
        itf.MetadataName == "IDynamicInterfaceCastable" && itf.ContainingType is null
        && itf.ContainingNamespace is { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };

    internal bool ImplementsDynamicInterfaceCastable(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(IsDynamicInterfaceCastableType);

    private static bool IsDynamicInterfaceCastableImplementation(INamedTypeSymbol itf) =>
        itf.TypeKind == TypeKind.Interface && itf.OriginalDefinition.GetAttributes().Any(a =>
            a.AttributeClass is { MetadataName: "DynamicInterfaceCastableImplementationAttribute", ContainingType: null,
                ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } });

    /// <summary>
    /// Interfaces of <paramref name="type"/> ordered derived-type-first, preserving declaration order at each level
    /// (with base interfaces included once). Keeps variant dispatch scanning consistent with CLR MethodTable order.
    /// </summary>
    private static List<INamedTypeSymbol> DerivedFirstInterfaces(INamedTypeSymbol type, bool includeSelf = false)
    {
        List<INamedTypeSymbol> result = [];
        HashSet<INamedTypeSymbol> seen = new(SymbolEqualityComparer.Default);
        void AddWithBases(INamedTypeSymbol itf)
        {
            if (!seen.Add(itf)) return;
            result.Add(itf);
            foreach (var baseItf in itf.Interfaces) AddWithBases(baseItf);
            foreach (var baseItf in itf.AllInterfaces) AddWithBases(baseItf);
        }
        if (type.TypeKind == TypeKind.Interface)
        {
            if (includeSelf) AddWithBases(type);
            else { foreach (var direct in type.Interfaces) AddWithBases(direct); foreach (var all in type.AllInterfaces) AddWithBases(all); }
            return result;
        }
        for (var cur = type; cur is not null; cur = cur.BaseType)
            foreach (var direct in cur.Interfaces) AddWithBases(direct);
        foreach (var remaining in type.AllInterfaces) AddWithBases(remaining);
        return result;
    }

    private static List<INamedTypeSymbol> DeclaredInterfaceClosure(INamedTypeSymbol type)
    {
        List<INamedTypeSymbol> result = [];
        HashSet<INamedTypeSymbol> seen = new(SymbolEqualityComparer.Default);
        void AddWithBases(INamedTypeSymbol itf)
        {
            if (!seen.Add(itf)) return;
            result.Add(itf);
            foreach (var baseItf in itf.Interfaces) AddWithBases(baseItf);
            foreach (var baseItf in itf.AllInterfaces) AddWithBases(baseItf);
        }
        foreach (var direct in type.Interfaces) AddWithBases(direct);
        return result;
    }

    internal bool IsVariantInterfaceConvertible(INamedTypeSymbol fromItf, INamedTypeSymbol toItf)
    {
        var a = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(fromItf, Compilation));
        var b = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(toItf, Compilation));
        if (SymbolEqualityComparer.Default.Equals(a, b)) return true;
        if (!a.IsGenericType || !b.IsGenericType || !SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition))
            return false;
        for (var (oa, ob) = (a.ContainingType, b.ContainingType); oa is not null || ob is not null; (oa, ob) = (oa?.ContainingType, ob?.ContainingType))
        {
            if (oa is null || ob is null || !SymbolEqualityComparer.Default.Equals(oa.OriginalDefinition, ob.OriginalDefinition)) return false;
            if (oa.TypeArguments.Length != ob.TypeArguments.Length) return false;
            for (var k = 0; k < oa.TypeArguments.Length; k++)
                if (!SymbolEqualityComparer.Default.Equals(oa.TypeArguments[k], ob.TypeArguments[k])) return false;
        }
        var tparams = a.OriginalDefinition.TypeParameters;
        var csharp = (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)Compilation;
        for (var i = 0; i < tparams.Length; i++)
        {
            var argA = a.TypeArguments[i];
            var argB = b.TypeArguments[i];
            if (SymbolEqualityComparer.Default.Equals(argA, argB)) continue;
            var variance = tparams[i].Variance;
            if (variance == VarianceKind.None || !argA.IsReferenceType || !argB.IsReferenceType) return false;
            var conv = variance == VarianceKind.Out
                ? csharp.ClassifyConversion(argA, argB)
                : csharp.ClassifyConversion(argB, argA);
            if (!conv.IsImplicit || !(conv.IsIdentity || conv.IsReference)) return false;
        }
        return true;
    }

    internal static IMethodSymbol? MemberOnInterface(INamedTypeSymbol itf, IMethodSymbol targetMember, bool constructMethod = true)
    {
        var def = targetMember.OriginalDefinition;
        foreach (var m in itf.GetMembers(targetMember.Name).OfType<IMethodSymbol>())
        {
            if (!SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, def)) continue;
            if (constructMethod && targetMember.IsGenericMethod && m.IsGenericMethod
                && SymbolEqualityComparer.Default.Equals(m, m.ConstructedFrom)
                && m.TypeParameters.Length == targetMember.TypeArguments.Length)
                return m.Construct([.. targetMember.TypeArguments]);
            return m;
        }
        return null;
    }

    private static IMethodSymbol? MapImplFromDefinition(INamedTypeSymbol cur, IMethodSymbol implOnDef, IMethodSymbol targetMember)
    {
        var def = implOnDef.OriginalDefinition;
        var ownerDef = implOnDef.ContainingType.OriginalDefinition;
        for (var anc = cur; anc is not null; anc = anc.BaseType)
        {
            if (!SymbolEqualityComparer.Default.Equals(anc.OriginalDefinition, ownerDef)) continue;
            foreach (var m in anc.GetMembers(implOnDef.Name).OfType<IMethodSymbol>())
            {
                if (!SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, def)) continue;
                if (m.IsGenericMethod && targetMember.IsGenericMethod && SymbolEqualityComparer.Default.Equals(m, m.ConstructedFrom)
                    && m.TypeParameters.Length == targetMember.TypeArguments.Length)
                    return m.Construct([.. targetMember.TypeArguments]);
                return m;
            }
        }
        return null;
    }

    private IMethodSymbol? ResolveExactClassImplAtType(INamedTypeSymbol cur, IMethodSymbol ifaceMember, bool wantStatic, ClassLayout? derivedLayout)
    {
        var curDef = cur.OriginalDefinition;
        var subst = TypeSubstitution.ForType(cur, Compilation);
        var targetItfErased = TypeSubstitution.EraseTupleNames(ifaceMember.ContainingType, Compilation);
        foreach (var itfOnDef in DeclaredInterfaceClosure(curDef))
        {
            var substItf = (INamedTypeSymbol)TypeSubstitution.EraseTupleNames(subst.Apply(itfOnDef), Compilation);
            if (!SymbolEqualityComparer.Default.Equals(substItf, targetItfErased)) continue;
            var memberOnDef = MemberOnInterface(itfOnDef, ifaceMember.OriginalDefinition, constructMethod: false);
            if (memberOnDef is null) continue;
            var implOnDef = curDef.FindImplementationForInterfaceMember(memberOnDef) as IMethodSymbol;
            if (implOnDef is null || implOnDef.ContainingType.TypeKind == TypeKind.Interface) continue;
            var mapped = MapImplFromDefinition(cur, implOnDef, ifaceMember);
            if (mapped is not null && mapped.IsStatic == wantStatic) return mapped;
        }
        if (!wantStatic && derivedLayout is not null
            && cur.FindImplementationForInterfaceMember(ifaceMember.IsGenericMethod ? ifaceMember.ConstructedFrom : ifaceMember) is IMethodSymbol directImpl
            && directImpl.ContainingType.TypeKind != TypeKind.Interface)
        {
            if (directImpl.IsGenericMethod && ifaceMember.IsGenericMethod && SymbolEqualityComparer.Default.Equals(directImpl, directImpl.ConstructedFrom)
                && directImpl.TypeParameters.Length == ifaceMember.TypeArguments.Length)
                directImpl = directImpl.Construct([.. ifaceMember.TypeArguments]);
            if (SymbolEqualityComparer.Default.Equals(directImpl.ContainingType, cur)) return directImpl;
            if ((directImpl.IsVirtual || directImpl.IsOverride || directImpl.IsAbstract)
                && derivedLayout.SlotOf.TryGetValue(ClassLayout.RootOf(directImpl), out var slot)
                && derivedLayout.VTable[slot] is { } vtableImpl
                && SymbolEqualityComparer.Default.Equals(vtableImpl.ContainingType, cur))
                return vtableImpl;
        }
        return null;
    }

    private IMethodSymbol? FindMostSpecificInterfaceOverride(IReadOnlyList<INamedTypeSymbol> allInterfaces, IMethodSymbol targetMember)
    {
        var targetDef = targetMember.OriginalDefinition;
        var targetItfErased = TypeSubstitution.EraseTupleNames(targetMember.ContainingType, Compilation);
        var overrides = new List<(INamedTypeSymbol Owner, IMethodSymbol Method)>();
        foreach (var cand in allInterfaces)
        {
            foreach (var cm in cand.GetMembers().OfType<IMethodSymbol>())
            {
                if (cm.IsStatic != targetMember.IsStatic) continue;
                foreach (var ei in cm.ExplicitInterfaceImplementations)
                {
                    if (SymbolEqualityComparer.Default.Equals(ei, targetMember)
                        || (SymbolEqualityComparer.Default.Equals(ei.OriginalDefinition, targetDef)
                            && SymbolEqualityComparer.Default.Equals(TypeSubstitution.EraseTupleNames(ei.ContainingType, Compilation), targetItfErased)))
                    {
                        overrides.Add((cand, cm));
                        break;
                    }
                }
            }
        }
        if (overrides.Count == 0) return targetMember.IsAbstract ? null : targetMember;
        IMethodSymbol? chosen = null;
        var unshadowedCount = 0;
        foreach (var (owner, cm) in overrides)
        {
            var shadowed = false;
            foreach (var (otherOwner, _) in overrides)
            {
                if (!SymbolEqualityComparer.Default.Equals(owner, otherOwner)
                    && otherOwner.AllInterfaces.Contains(owner, SymbolEqualityComparer.Default))
                {
                    shadowed = true;
                    break;
                }
            }
            if (!shadowed)
            {
                unshadowedCount++;
                chosen = cm;
            }
        }
        if (unshadowedCount != 1 || chosen is null || chosen.IsAbstract) return null;
        if (targetMember.IsGenericMethod && chosen.IsGenericMethod && SymbolEqualityComparer.Default.Equals(chosen, chosen.ConstructedFrom)
            && chosen.TypeParameters.Length == targetMember.TypeArguments.Length)
            return chosen.Construct([.. targetMember.TypeArguments]);
        return chosen;
    }

    internal IMethodSymbol? ResolveInterfaceMemberClr(INamedTypeSymbol concrete, IMethodSymbol member, ClassLayout? layout, bool wantStatic)
    {
        var targetItf = member.ContainingType;
        var targetQuery = member.IsGenericMethod ? member.ConstructedFrom : member;
        // Pass 1: non-default class/struct implementations, walking derived -> base.
        if (concrete.TypeKind != TypeKind.Interface)
        {
            for (var cur = concrete; cur is not null; cur = cur.BaseType)
            {
                if (ResolveExactClassImplAtType(cur, member, wantStatic, layout) is { } exactImpl)
                    return exactImpl;
                foreach (var candItf in DeclaredInterfaceClosure(cur))
                {
                    if (SymbolEqualityComparer.Default.Equals(candItf, targetItf) || !IsVariantInterfaceConvertible(candItf, targetItf)) continue;
                    if (MemberOnInterface(candItf, member) is { } candMember
                        && ResolveExactClassImplAtType(cur, candMember, wantStatic, layout) is { } varImpl)
                        return varImpl;
                }
            }
        }
        // Pass 2: default interface implementations (exact before variant).
        var allInterfaces = DerivedFirstInterfaces(concrete, includeSelf: concrete.TypeKind == TypeKind.Interface);
        var hasExact = SymbolEqualityComparer.Default.Equals(concrete, targetItf)
            || allInterfaces.Contains(targetItf, SymbolEqualityComparer.Default);
        if (hasExact)
        {
            if (FindMostSpecificInterfaceOverride(allInterfaces, member) is { } exactDim)
                return exactDim;
            if (!wantStatic && concrete.TypeKind != TypeKind.Interface
                && concrete.FindImplementationForInterfaceMember(targetQuery) is IMethodSymbol roslynDim && !roslynDim.IsAbstract)
            {
                if (roslynDim.IsGenericMethod && member.IsGenericMethod && SymbolEqualityComparer.Default.Equals(roslynDim, roslynDim.ConstructedFrom)
                    && roslynDim.TypeParameters.Length == member.TypeArguments.Length)
                    return roslynDim.Construct([.. member.TypeArguments]);
                return roslynDim;
            }
            return null;
        }
        foreach (var candItf in allInterfaces)
        {
            if (!IsVariantInterfaceConvertible(candItf, targetItf)) continue;
            if (MemberOnInterface(candItf, member) is { } candMember
                && FindMostSpecificInterfaceOverride(allInterfaces, candMember) is { } varDim)
                return varDim;
        }
        return null;
    }

    private INamedTypeSymbol? ShadowedBaseOf(INamedTypeSymbol type)
    {
        for (var b = type.BaseType; b is not null; b = b.BaseType)
            if (CoreLib.TryMap(b) is { } shadow) return shadow;
        return null;
    }

    private readonly Dictionary<(ClassLayout Layout, IMethodSymbol Member), (IMethodSymbol? Method, LLVMValueRef Fn)> _interfaceImplCache = new(new InterfaceImplKeyComparer());

    private sealed class InterfaceImplKeyComparer : IEqualityComparer<(ClassLayout Layout, IMethodSymbol Member)>
    {
        public bool Equals((ClassLayout Layout, IMethodSymbol Member) x, (ClassLayout Layout, IMethodSymbol Member) y) =>
            ReferenceEquals(x.Layout, y.Layout) && (ReferenceEquals(x.Member, y.Member) || SymbolEqualityComparer.Default.Equals(x.Member, y.Member));
        public int GetHashCode((ClassLayout Layout, IMethodSymbol Member) obj) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Layout), SymbolEqualityComparer.Default.GetHashCode(obj.Member));
    }

    private LLVMValueRef ImplementationFor(ClassLayout layout, IMethodSymbol member) =>
        ResolveInterfaceImplementation(layout, member).Fn;

    private (IMethodSymbol? Method, LLVMValueRef Fn) ResolveInterfaceImplementation(ClassLayout layout, IMethodSymbol member)
    {
        var cacheKey = (layout, member);
        if (_interfaceImplCache.TryGetValue(cacheKey, out var cached)) return cached;
        var result = ResolveInterfaceImplementationCore(layout, member);
        return _interfaceImplCache[cacheKey] = result;
    }

    private readonly Dictionary<(INamedTypeSymbol Type, IMethodSymbol Member), LLVMValueRef> _dynamicImplCache = new(new DynamicImplKeyComparer());

    private sealed class DynamicImplKeyComparer : IEqualityComparer<(INamedTypeSymbol Type, IMethodSymbol Member)>
    {
        public bool Equals((INamedTypeSymbol Type, IMethodSymbol Member) x, (INamedTypeSymbol Type, IMethodSymbol Member) y) =>
            SymbolEqualityComparer.Default.Equals(x.Type, y.Type) && SymbolEqualityComparer.Default.Equals(x.Member, y.Member);
        public int GetHashCode((INamedTypeSymbol Type, IMethodSymbol Member) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Type), SymbolEqualityComparer.Default.GetHashCode(obj.Member));
    }

    private LLVMValueRef DynamicImplImplementationFor(INamedTypeSymbol implItf, IMethodSymbol member)
    {
        var key = (implItf, member);
        if (_dynamicImplCache.TryGetValue(key, out var cached)) return cached;
        var all = DerivedFirstInterfaces(implItf, includeSelf: true);
        var impl = FindMostSpecificInterfaceOverride(all, member);
        if (impl is not null) impl = CoreLib.Map(impl);
        var fn = impl is not null && !impl.IsAbstract && IsUserMethod(impl) ? SlotFunction(impl) : LlvmContext.Null(Llvm.Ptr);
        return _dynamicImplCache[key] = fn;
    }

    private int _variantInterfacesProcessed;
    private readonly HashSet<INamedTypeSymbol> _registeredVariantDelegates = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, int> _variantDelegateRegisteredCount = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _variantInterfacesRecorded = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, uint> _variantDefIds = new(SymbolEqualityComparer.Default);
    private readonly List<(LLVMValueRef TargetMt, uint DefId, LLVMValueRef[] Args, ulong Mask)> _variantRecords = [];

    /// <summary>
    /// Collects variant descriptors and interface base lists for variant interfaces/delegates
    /// discovered so far (both at EmitNativeMain and later during DrainWorklists/EmitMetadataRound).
    /// Returns true when any new descriptor or tested delegate family was recorded.
    /// </summary>
    internal bool FinishVariantInterfaces()
    {
        if (_mtNameRegister.IsNull) return false;
        var changed = false;
        void EnqueueTestedVariantDelegates()
        {
            foreach (var def in _testedVariantDelegateDefs)
            {
                if (!_delegateTypesByDefinition.TryGetValue(def, out var fam)) continue;
                _variantDelegateRegisteredCount.TryGetValue(def, out var start);
                for (var idx = start; idx < fam.Count; idx++)
                {
                    var d = fam[idx];
                    if (d.TypeKind == TypeKind.Delegate && !TypeSubstitution.IsOpen(d) && d.TypeArguments.Length <= 21
                        && _registeredVariantDelegates.Add(d))
                        _variantInterfaces.Add(d);
                }
                _variantDelegateRegisteredCount[def] = fam.Count;
            }
        }
        EnqueueTestedVariantDelegates();
        if (_variantInterfacesProcessed >= _variantInterfaces.Count) return false;
        for (; _variantInterfacesProcessed < _variantInterfaces.Count; _variantInterfacesProcessed++)
        {
            var itf = _variantInterfaces[_variantInterfacesProcessed];
            if (itf.TypeArguments.Length > 21) continue;
            if (!_variantInterfacesRecorded.Add(itf)) continue;
            var definition = itf.OriginalDefinition;
            // Generic variance only applies to reference-type arguments (ECMA-335 / csrt.c variant_compatible).
            // An instantiation with no reference-typed variant parameter can never match a different instantiation.
            var hasVariantRefArg = false;
            for (var k = 0; k < itf.TypeArguments.Length; k++)
            {
                if (definition.TypeParameters[k].Variance != VarianceKind.None && itf.TypeArguments[k].IsReferenceType)
                {
                    hasVariantRefArg = true;
                    break;
                }
            }
            if (!hasVariantRefArg) continue;
            foreach (var argument in itf.TypeArguments)
            {
                if (argument is INamedTypeSymbol { TypeKind: TypeKind.Interface } argumentInterface) RegisterInterfaceBases(argumentInterface);
                else if (argument is INamedTypeSymbol { TypeKind: TypeKind.Delegate } argumentDelegate)
                {
                    DelegateMethodTable(argumentDelegate);
                    NoteVariantDelegateTested(argumentDelegate);
                }
            }
            EnqueueTestedVariantDelegates();
            var argTables = itf.TypeArguments.Select(a => a.SpecialType switch
            {
                SpecialType.System_Delegate => ExternalGlobal("csrt_Delegate_MT"),
                SpecialType.System_MulticastDelegate => ExternalGlobal("csrt_MulticastDelegate_MT"),
                _ => TypeMethodTable(a, null!),
            }).ToArray();
            ulong mask = 0;
            for (var k = 0; k < itf.TypeArguments.Length; k++)
            {
                var bits = definition.TypeParameters[k].Variance switch { VarianceKind.Out => 1ul, VarianceKind.In => 2ul, _ => 0ul };
                if (itf.TypeArguments[k].IsReferenceType) bits |= 4ul;
                mask |= bits << (3 * k);
            }
            if (!_variantDefIds.TryGetValue(definition, out var defId))
                _variantDefIds[definition] = defId = (uint)_variantDefIds.Count + 1u;
            var targetMt = itf.TypeKind == TypeKind.Delegate ? DelegateMethodTable(itf) : InterfaceMethodTable(itf);
            _variantRecords.Add((targetMt, defId, argTables, mask));
            changed = true;
        }
        return changed;
    }

    private sealed class HandleSequenceComparer : IEqualityComparer<LLVMValueRef[]>
    {
        public static readonly HandleSequenceComparer Instance = new();
        public bool Equals(LLVMValueRef[]? x, LLVMValueRef[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
                if (x[i].Handle != y[i].Handle) return false;
            return true;
        }
        public int GetHashCode(LLVMValueRef[] obj)
        {
            var h = new HashCode();
            for (var i = 0; i < obj.Length; i++) h.Add(obj[i].Handle);
            return h.ToHashCode();
        }
    }

    /// <summary>
    /// Emits flat, slice-deduplicated tables for variant interfaces/delegates and their base interfaces,
    /// registered once at startup from <c>csharpc.register.mtnames</c> (replacing per-entry calls and globals).
    /// </summary>
    internal void EmitVariantInterfaceTables()
    {
        if (_mtNameRegister.IsNull) return;
        using var b = new IrBuilder(Llvm);
        b.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));

        if (_variantRecords.Count > 0)
        {
            var seenMts = new HashSet<nint>();
            var unique = new List<(LLVMValueRef TargetMt, uint DefId, LLVMValueRef[] Args, ulong Mask)>(_variantRecords.Count);
            var defCounts = new Dictionary<uint, int>();
            foreach (var rec in _variantRecords)
            {
                if (!seenMts.Add(rec.TargetMt.Handle)) continue;
                unique.Add(rec);
                defCounts[rec.DefId] = defCounts.GetValueOrDefault(rec.DefId) + 1;
            }
            var argsPool = new List<LLVMValueRef>();
            var argsSlices = new Dictionary<LLVMValueRef[], uint>(HandleSequenceComparer.Instance);
            var masks64 = new List<LLVMValueRef>();
            var denseDefIds = new Dictionary<uint, uint>();
            var recordType = Llvm.Struct(Llvm.Ptr, Llvm.I32, Llvm.I32);
            var records = new List<LLVMValueRef>(unique.Count);
            foreach (var (targetMt, rawDefId, args, mask) in unique)
            {
                // A generic definition with only one instantiation can never match a different instantiation.
                if (defCounts[rawDefId] < 2) continue;
                if (!denseDefIds.TryGetValue(rawDefId, out var defId))
                    denseDefIds[rawDefId] = defId = (uint)denseDefIds.Count + 1u;
                if (!argsSlices.TryGetValue(args, out var offset))
                {
                    offset = (uint)argsPool.Count;
                    argsSlices[args] = offset;
                    argsPool.AddRange(args);
                }
                if (defId >= (1u << 12) || offset >= (1u << 15))
                    throw new CompileError("CSLLVM0001", "variant interface table exceeded compact packing bounds", null);
                var defAndArgs = ((uint)args.Length & 31u) | (defId << 5) | (offset << 17);
                uint maskOrIdx;
                if (args.Length <= 10)
                    maskOrIdx = (uint)mask;
                else
                {
                    maskOrIdx = 0x80000000u | (uint)masks64.Count;
                    masks64.Add(Llvm.ConstUInt(Llvm.I64, mask));
                }
                records.Add(Llvm.ConstStruct(targetMt, Llvm.ConstUInt(Llvm.I32, defAndArgs), Llvm.ConstUInt(Llvm.I32, maskOrIdx)));
            }
            if (records.Count > 0)
            {
                var argsGlobal = TablePart("csharpc.variant_args", Llvm.Ptr, argsPool);
                var recordsGlobal = TablePart("csharpc.variant_records", recordType, records);
                var masksGlobal = masks64.Count > 0 ? TablePart("csharpc.variant_masks64", Llvm.I64, masks64) : LlvmContext.Null(Llvm.Ptr);
                var register = Runtime("csrt_register_variant_interfaces_batch", Llvm.Void, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.Ptr);
                b.Call(register.Type, register.Fn, [recordsGlobal, Llvm.ConstInt(Llvm.I32, records.Count), argsGlobal, masksGlobal]);
            }
        }

        if (_interfaceBasesRecords.Count > 0)
        {
            var seenMts = new HashSet<nint>();
            var basesPool = new List<LLVMValueRef>();
            var basesSlices = new Dictionary<LLVMValueRef[], uint>(HandleSequenceComparer.Instance);
            var recordType = Llvm.Struct(Llvm.Ptr, Llvm.I32, Llvm.I32);
            var records = new List<LLVMValueRef>(_interfaceBasesRecords.Count);
            foreach (var (itfMt, bases) in _interfaceBasesRecords)
            {
                if (!seenMts.Add(itfMt.Handle)) continue;
                if (!basesSlices.TryGetValue(bases, out var offset))
                {
                    offset = (uint)basesPool.Count;
                    basesSlices[bases] = offset;
                    basesPool.AddRange(bases);
                }
                records.Add(Llvm.ConstStruct(itfMt, Llvm.ConstUInt(Llvm.I32, offset), Llvm.ConstUInt(Llvm.I32, (uint)bases.Length)));
            }
            if (records.Count > 0)
            {
                var basesGlobal = TablePart("csharpc.interface_bases_pool", Llvm.Ptr, basesPool);
                var recordsGlobal = TablePart("csharpc.interface_bases_records", recordType, records);
                var register = Runtime("csrt_register_interface_bases_batch", Llvm.Void, Llvm.Ptr, Llvm.I32, Llvm.Ptr);
                b.Call(register.Type, register.Fn, [recordsGlobal, Llvm.ConstInt(Llvm.I32, records.Count), basesGlobal]);
            }
        }
    }

    private (IMethodSymbol? Method, LLVMValueRef Fn) ResolveInterfaceImplementationCore(ClassLayout layout, IMethodSymbol member)
    {
        var impl = ResolveInterfaceMemberClr(layout.Type, member, layout, wantStatic: false);
        if (impl is not null) impl = CoreLib.Map(impl); // implemented by a shadowed library base class
        // A class deriving from a shadowed library class (class Names : List<string>): reference assemblies
        // don't list the base's explicit implementations, so ask the corelib shadow that implements it.
        if ((impl is null || !IsUserMethod(impl)) && ShadowedBaseOf(layout.Type) is { } shadowBase
            && shadowBase.FindImplementationForInterfaceMember(member) is IMethodSymbol shadowImpl)
            impl = shadowImpl;
        if (impl is null)
            return member.IsAbstract ? (null, LlvmContext.Null(Llvm.Ptr)) : (member, GetFunction(member).Fn); // default interface method
        // A virtual implementation may be overridden further down: take this class's vtable entry.
        if (impl.ContainingType.TypeKind != TypeKind.Interface && (impl.IsVirtual || impl.IsOverride || impl.IsAbstract)
            && layout.SlotOf.TryGetValue(RootOf(impl), out var slot))
            impl = layout.VTable[slot];
        if (impl is null || impl.IsAbstract) return (null, LlvmContext.Null(Llvm.Ptr));
        // A class deriving from CancellationTokenSource: IDisposable.Dispose is Dispose(true) through its vtable.
        if (!IsUserMethod(impl) && IsRuntimeCancellationSource(impl.ContainingType) && impl.Name == "Dispose" && impl.Parameters.IsEmpty)
            return (impl, RuntimeSlotFunction("csrt_cts_dispose_virtual"));
        // A class deriving from WaitHandle: IDisposable.Dispose is Dispose(true) through its vtable (ModuleCodeGen.WaitHandles.cs).
        if (!IsUserMethod(impl) && IsRuntimeWaitHandleBase(impl.ContainingType) && impl.Name == "Dispose" && impl.Parameters.IsEmpty)
            return (impl, RuntimeSlotFunction("csrt_wait_handle_dispose"));
        if (!IsUserMethod(impl)) return (null, LlvmContext.Null(Llvm.Ptr)); // e.g. object.ToString satisfying an interface
        return (impl, SlotFunction(impl));
    }
}

public sealed partial class FunctionCodeGen
{
    /// <summary>foreach-over-array plumbing goes through the array intrinsics, not interface dispatch.</summary>
    private bool IsArrayEnumeration(IOperation receiver)
    {
        if (TryArrayEnumerator(receiver, out _)) return true;
        var source = receiver;
        while (source is IConversionOperation { Conversion.IsImplicit: true } c) source = c.Operand;
        return TypeOf(source) is IArrayTypeSymbol;
    }

    /// <summary>
    /// A struct's public method matching an interface member by name and arity. Corelib shadow structs
    /// (List&lt;T&gt;.Enumerator...) implement the BCL interfaces by pattern rather than declaration.
    /// </summary>
    /// <summary>
    /// The public instance method of a value type that implements an interface member by name and signature. A framework slice's struct
    /// implements the interface over its own copy of the type (Guid : IEquatable&lt;its Guid&gt;), which Roslyn does not match with the
    /// reference's IEquatable&lt;System.Guid&gt;; the overload whose parameter types are the member's (through the corelib's type map) is the
    /// implementation, never another overload of the same arity (Equals(object) is not IEquatable&lt;Guid&gt;.Equals).
    /// </summary>
    private IMethodSymbol? PatternImplementation(ITypeSymbol type, IMethodSymbol member)
    {
        var candidates = type.GetMembers(member.Name).OfType<IMethodSymbol>()
            .Where(m => !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public && m.Parameters.Length == member.Parameters.Length).ToList();
        ITypeSymbol Mapped(ITypeSymbol t) => S(t) is INamedTypeSymbol n ? _m.CoreLib.TryMap(n) ?? n : S(t);
        return candidates.FirstOrDefault(m => m.Parameters.Select(p => Mapped(p.Type)).SequenceEqual(member.Parameters.Select(p => Mapped(p.Type)), SymbolEqualityComparer.Default))
            ?? (candidates.Count == 1 ? candidates[0] : null);
    }

    /// <summary>Peels implicit conversions (boxing, upcasts to the interface) off a receiver.</summary>
    internal IOperation ConcreteReceiver(IOperation receiver)
    {
        var source = receiver;
        while (source is IConversionOperation { Conversion.IsImplicit: true, OperatorMethod: null } c && TypeOf(c.Operand) is { } t
               && t.TypeKind is not TypeKind.TypeParameter)
            source = c.Operand;
        return source;
    }

    internal LLVMValueRef EmitInterfaceCall(IMethodSymbol target, IOperation receiver, ImmutableArray<IArgumentOperation> arguments,
        LLVMValueRef[] extra, IInvocationOperation? invocation)
    {
        if (TryGuardedDefaultComparer(target, receiver, arguments, extra, invocation) is { } guarded) return guarded;
        var concrete = ConcreteReceiver(receiver);
        var staticType = TypeOf(concrete);
        var canonicalReceiver = staticType is not null && _m.IsCanonDependent(staticType);
        if (staticType is not null && !canonicalReceiver) target = InterfaceMemberOverShadow(staticType, target);

        // Shared generic code (ADR 0026): a receiver typed by a canonical form (List<__Canon0>, __Canon0[]) is some exact instantiation at
        // run time, so the call is dispatched through the object it is, never bound to the canonical form's own implementation (which may
        // be a method the eligibility analysis kept exact: List<T>'s IEnumerable<T>.GetEnumerator boxes its struct enumerator).
        if (canonicalReceiver && (staticType is IArrayTypeSymbol || _m.SharedGenericsInfo.IsMarker(staticType!)) && !_m.IsCanonDependent(target.ContainingType))
            _m.RequestArrayInterface(target.ContainingType);
        // Devirtualize when the receiver's type is known to be a class / primitive.
        // Not when a subclass re-implements the interface: its implementation replaces the static type's for those objects.
        if (staticType is not null && !canonicalReceiver && staticType.TypeKind is not (TypeKind.Interface or TypeKind.TypeParameter)
            && !(target.IsGenericMethod && _m.IsCanonDependentMethod(target))
            && !(staticType is INamedTypeSymbol { TypeKind: TypeKind.Class } receiverClass && _m.InterfaceReimplementedBelow(receiverClass, target.ContainingType))
            && ((staticType is INamedTypeSymbol staticNamed && _m.IsUserType(staticNamed)
                    ? _m.ResolveInterfaceMemberClr(staticNamed, target, staticNamed.TypeKind == TypeKind.Class ? _m.GetLayout(staticNamed) : null, wantStatic: false)
                    : staticType.FindImplementationForInterfaceMember(target) as IMethodSymbol)
                ?? (staticType.IsValueType ? PatternImplementation(staticType, target) : null)) is IMethodSymbol impl)
        {
            // A generic virtual method (`constrained. TDecoder callvirt IBase64Decoder<T>::Wrapper<TDecoder>` in Base64's IL): Roslyn answers
            // with the implementing method's definition, which takes the call's own type arguments, or its body would be lowered open.
            if (impl.IsGenericMethod && target.IsGenericMethod && SymbolEqualityComparer.Default.Equals(impl, impl.ConstructedFrom)
                && impl.TypeParameters.Length == target.TypeArguments.Length)
                impl = impl.Construct([.. target.TypeArguments.Select(a => S(a))]);
            if (_m.IsUserMethod(impl) && impl.ContainingType.TypeKind == TypeKind.Class)
            {
                var self = EmitValue(concrete);
                return EmitUserCall(impl, self, concrete is IInstanceReferenceOperation, arguments, isVirtual: true, extra.Length > 0 ? extra : null, receiver: concrete);
            }
            // Constrained call on a struct (e.g. `using`/foreach disposing a struct enumerator): no boxing,
            // `this` is the receiver's address.
            if (_m.IsUserMethod(impl) && impl.ContainingType.IsValueType)
                return EmitUserCall(impl, AddressOrSpill(concrete), selfIsNonNull: true, arguments, isVirtual: false, extra.Length > 0 ? extra : null);
            if (invocation is not null && Intrinsics.TryGet(impl, out var handler)) return handler(this, invocation);
            // Vector128<T> through an interface it implements (IEquatable<Vector128<T>>.Equals over a TVector in generic code): its own lowering.
            if (invocation is not null && IsSimdStruct(staticType))
                return EmitSimd(impl, (INamedTypeSymbol)staticType, EmitValue(concrete),
                    [.. invocation.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, impl))], invocation);
            if (invocation is not null && BclValueTypes.TryGet(impl, out var bcl)) return CallBcl(bcl, impl, concrete, invocation.Arguments, invocation);
            // A corelib [ShadowInstance] member implementing it (int.TryFormat for ISpanFormattable...).
            // (Value types only: a class's shadow member may itself make the interface call, as Array.GetEnumerator does.)
            if (invocation is not null && staticType.IsValueType && !_m.IsUserMethod(impl) && _m.CoreLib.Map(impl) is var mappedImpl
                && !SymbolEqualityComparer.Default.Equals(mappedImpl, impl) && _m.IsUserMethod(mappedImpl) && CoreLib.IsInstanceShadow(mappedImpl))
                return EmitUserCall(mappedImpl, EmitValue(concrete), selfIsNonNull: true, invocation.Arguments, isVirtual: false, extra.Length > 0 ? extra : null);
            // IEquatable<T>.Equals on a primitive (MemoryExtensions' IL over a Span<nuint>, `where T : IEquatable<T>`): its value equality,
            // as Equals(T) is (NaN equals NaN for the floating-point types).
            if (invocation is not null && target is { Name: "Equals", ContainingType: { Name: "IEquatable", Arity: 1 } } && target.Parameters.Length == 1
                && staticType.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
                return EqualsOf(staticType, EmitValue(concrete), Coerce(EmitValue(invocation.Arguments[0].Value), TypeOf(invocation.Arguments[0].Value), staticType), invocation);
            // A built-in value type's own member served from its CoreLib IL (decimal.TryFormat for ISpanFormattable, the slicer's `this.`
            // host roots): called directly on the receiver's address. Boxing and dispatching instead would reach the boxed type's slot, which
            // for these interfaces is a corelib thunk that makes this same constrained call again (endless recursion).
            if (invocation is not null && extra.Length == 0 && staticType.IsValueType && !_m.IsUserMethod(impl) && HostedBuiltinInstanceMember(impl) is { } hostedImpl)
                return EmitHostedInstanceCall(hostedImpl, impl, concrete, invocation.Arguments);
            if (staticType.IsValueType && !CanDispatchBoxedStruct(staticType, target))
                throw CompileError.Unsupported($"interface call '{target}' on value type '{staticType}'", receiver);
        }
        // Constrained / interface calls on a primitive or user value type that did not devirtualize directly
        // (interface DIMs, inherited Object/ValueType slots, variant or generic interface calls): box when unboxed
        // so InterfaceDispatch runs against the boxed value's method table and interface map.
        var alreadyBoxed = !ReferenceEquals(concrete, receiver) && TypeOf(receiver) is { IsReferenceType: true };
        LLVMValueRef? boxed = !alreadyBoxed && CanDispatchBoxedStruct(staticType, target)
            ? Box(EmitValue(concrete), staticType!, receiver) : null;

        // Arrays / strings statically known: call the corelib helper directly (no runtime lookup).
        if (!canonicalReceiver && staticType is IArrayTypeSymbol { Rank: 1 } staticArray && target.ContainingType is { } arrayItf
            && !_m.IsCanonDependent(arrayItf)
            && _m.ArrayInterfaceHelper(arrayItf, target, staticArray.ElementType) is { } arrayHelper)
            return CallBuiltinHelper(arrayHelper, concrete, arguments, extra, target);
        if (staticType?.SpecialType == SpecialType.System_String && !_m.IsCanonDependent(target.ContainingType)
            && _m.StringInterfaceHelper(target.ContainingType, target) is { } stringHelper)
            return CallBuiltinHelper(stringHelper, concrete, arguments, extra, target);

        var receiverValue = boxed ?? EmitValue(receiver);
        // A struct value no path above handles (IL's `constrained.` call on a corelib struct that lacks the interface):
        // an explicit error rather than dispatching on the struct as if it were an object.
        if (boxed is null && !receiverValue.Type.IsPointer)
            throw CompileError.Unsupported($"interface call '{target}' on value type '{staticType}'", receiver);
        if (boxed is null) NullCheck(receiverValue);
        var args = new LLVMValueRef[1 + target.Parameters.Length];
        args[0] = receiverValue;
        foreach (var argument in arguments) args[1 + argument.Parameter!.Ordinal] = EmitArgument(argument, target);
        for (var i = 0; i < extra.Length; i++) args[args.Length - extra.Length + i] = extra[i];
        return InterfaceDispatch(target, receiverValue, args);
    }

    private bool CanDispatchBoxedStruct(ITypeSymbol? staticType, IMethodSymbol target)
    {
        if (staticType is not { IsValueType: true } || TypeMapper.IsNullable(staticType)) return false;
        if (ModuleCodeGen.PrimitiveSlotSupported(staticType, target.ContainingType, target)) return true;
        return staticType is INamedTypeSymbol { TypeKind: TypeKind.Struct } valueType
            && _m.IsUserType(valueType)
            && (valueType.AllInterfaces.Contains(target.ContainingType, SymbolEqualityComparer.Default)
                || ((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)_m.Compilation).ClassifyConversion(valueType, target.ContainingType) is { IsImplicit: true, IsBoxing: true });
    }

    internal IMethodSymbol? ResolveStaticInterfaceMemberCore(IMethodSymbol target, ITypeSymbol? constrainedTo)
    {
        if (!target.IsStatic || target.ContainingType.TypeKind != TypeKind.Interface || constrainedTo is null) return null;
        var concrete = S(constrainedTo);
        if (concrete is ITypeParameterSymbol) return null;
        var isUserConcrete = _m.IsUserType(concrete);
        if (!isUserConcrete && concrete.TypeKind != TypeKind.Interface) return BuiltinStaticInterfaceMember(target, concrete);
        target = InterfaceMemberOverShadow(concrete, target);
        IMethodSymbol? implementation = concrete is INamedTypeSymbol concreteNamed
            ? _m.ResolveInterfaceMemberClr(concreteNamed, target, null, wantStatic: true)
            : concrete.FindImplementationForInterfaceMember(target.IsGenericMethod ? target.ConstructedFrom : target) as IMethodSymbol;
        implementation ??= ShadowStaticMember(concrete, target);
        if (implementation is { IsGenericMethod: true } && target.IsGenericMethod && SymbolEqualityComparer.Default.Equals(implementation, implementation.ConstructedFrom)
            && implementation.TypeParameters.Length == target.TypeArguments.Length)
            implementation = implementation.Construct([.. target.TypeArguments.Select(a => S(a))]);
        if (implementation is { ContainingType.TypeKind: TypeKind.Interface } && HostedDefaultInterfaceMember(implementation) is { } hostedDefault)
            return hostedDefault;
        if (!isUserConcrete)
            return implementation is not null && _m.IsUserMethod(implementation)
                ? implementation
                : HostedDefaultInterfaceMember(target)
                    ?? (_m.IsUserType(target.ContainingType) && target.IsAbstract
                        ? throw CompileError.Unsupported($"no implementation of '{target}' on '{concrete}'", target)
                        : null);
        return implementation
            ?? (target.IsAbstract ? throw CompileError.Unsupported($"no implementation of '{target}' on '{concrete}'", target) : HostedDefaultInterfaceMember(target) ?? target);
    }

    private LLVMValueRef CallBuiltinHelper(IMethodSymbol helper, IOperation receiver, ImmutableArray<IArgumentOperation> arguments,
        LLVMValueRef[] extra, IMethodSymbol target)
    {
        var self = EmitValue(receiver);
        NullCheck(self);
        var args = new LLVMValueRef[1 + target.Parameters.Length];
        args[0] = self;
        foreach (var argument in arguments) args[1 + argument.Parameter!.Ordinal] = EmitArgument(argument, target);
        for (var i = 0; i < extra.Length; i++) args[args.Length - extra.Length + i] = extra[i];
        return DirectCall(helper, args);
    }

    /// <summary>A generic interface method: a closed-world type switch (ModuleCodeGen.GenericInterfaces.cs).</summary>
    private LLVMValueRef GenericInterfaceCall(IMethodSymbol target, LLVMValueRef self, LLVMValueRef[] args)
    {
        _m.NoteVirtualCall(target);
        if (_m.IsCanonDependentMethod(target))
        {
            var dispatcherFn = LoadSharedHandle(SharedHandle.GenericVirtualDispatcher, target);
            return _b.Call(_m.FunctionTypeOf(target, includeInstantiating: false), dispatcherFn, args);
        }
        var dispatcher = _m.GenericInterfaceDispatcherFor(target);
        return _b.Call(dispatcher.Type, dispatcher.Fn, args);
    }

    /// <summary>The slot table of <paramref name="itf"/> in the receiver's interface map, through this call site's cache.</summary>
    internal LLVMValueRef InterfaceSlotTable(LLVMValueRef self, INamedTypeSymbol itf) =>
        CallRuntime("csrt_interface_slots_cached", L.Ptr, [L.Ptr, L.Ptr, L.Ptr], self, _m.InterfaceMethodTable(itf), _m.NewInterfaceCallSiteCache(_fn.Fn, _icacheIndex++));

    private LLVMValueRef InterfaceDispatch(IMethodSymbol target, LLVMValueRef self, LLVMValueRef[] args)
    {
        if (target.IsGenericMethod) return GenericInterfaceCall(target, self, args);
        // A non-virtual interface instance member (C#'s `sealed`, or a private one) has no slot: csc calls it with `call`.
        if (!target.IsStatic && !target.IsVirtual && !target.IsAbstract && !target.IsOverride)
            return DirectCall(target, args);
        var itf = target.ContainingType;
        var index = _m.InterfaceSlotIndex(itf, target);
        // Shared generic code (ADR 0026, step 3b-2): an interface over T (IEqualityComparer<__Canon0>) is a different interface per exact
        // instantiation. Its identity comes from the dictionary, and the dispatch is noted for every exact instantiation, so each one's
        // implementations are lowered and its interface-map slots filled. One site sees several interfaces, possibly on the same
        // receiver class (a class implementing IComparer<string> and IComparer<Animal>), so a cache hit also checks the interface.
        if (_m.IsCanonDependent(itf))
        {
            var handle = SharedHandleOf(SharedHandle.Interface, itf)!.Value;
            if (!_instantiatingArgument.IsNull) _m.NoteSharedMethodInterfaceDispatch(_method!, target, index);
            else _m.NoteSharedInterfaceDispatch(_m.GetLayout(_method!.ContainingType).Type, target, index);
            var cached = CallRuntime("csrt_interface_slots_cached_shared", L.Ptr, [L.Ptr, L.Ptr, L.Ptr], self, handle, _m.NewInterfaceCallSiteCache(_fn.Fn, _icacheIndex++));
            var sharedSlot = _b.InBoundsGep(L.I8, cached, [L.ConstUInt(L.I64, (ulong)index * T.PointerSize)], "islot");
            var sharedFn = _b.Load(L.Ptr, sharedSlot, "ifn");
            return _b.Call(_m.FunctionTypeOf(target), sharedFn, args);
        }
        _m.NoteInterfaceDispatch(itf, index);
        _m.NoteVirtualCall(target);
        // Through the slot's stub (ModuleCodeGen.InterfaceStubs.cs): guarded direct calls, then this site's cache.
        // Not in the corelib: its collections are tuned for LLVM's inliner, and the guards' code on their
        // rarely taken custom-comparer paths kept Dictionary's Hash out of hot loops (wordfreq: +14 % executed
        // instructions even with the cached path out of line).
        if (_method is null || !CoreLib.IsCoreLib(_method))
        {
            var stub = _m.InterfaceCallStubFor(itf, index, target, _m.FunctionTypeOf(target));
            return _b.Call(stub.Type, stub.Fn, [.. args, _m.NewInterfaceCallSiteCache(_fn.Fn, _icacheIndex++)]);
        }
        var slots = InterfaceSlotTable(self, itf);
        var slotAddress = _b.InBoundsGep(L.I8, slots, [L.ConstUInt(L.I64, (ulong)index * T.PointerSize)], "islot");
        var fn = _b.Load(L.Ptr, slotAddress, "ifn");
        return _b.Call(_m.FunctionTypeOf(target), fn, args);
    }
}
