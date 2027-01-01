using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>What a shared generic body reads from its class's generic dictionary (ADR 0026, step 3b-1).</summary>
internal enum SharedHandle
{
    /// <summary>The method table a cast or type test compares against (csrt_isinst_class / csrt_castclass).</summary>
    Cast,
    /// <summary>Same as Cast, or null when MethodTableFor cannot describe the exact type (for CoreIntrinsics *OrThrow).</summary>
    CastOrNull,
    /// <summary>The method table that identifies the type to reflection (typeof).</summary>
    TypeOf,
    /// <summary>The method table of a type used only in a type-identity check (`t == typeof(U)`), without reflection visibility.</summary>
    TypeTest,
    /// <summary>The method table of the array type whose element is the slot's type (new T[], ldelema's exact-type check).</summary>
    Array,
    /// <summary>The process-wide singleton zero-length T[] in constant storage (Array.Empty&lt;T&gt;()).</summary>
    EmptyArray,
    /// <summary>The method table a `new` of the class allocates with.</summary>
    Alloc,
    /// <summary>The identity of an interface over T that shared code dispatches through (csrt_interface_slots_cached).</summary>
    Interface,
    /// <summary>The generic dictionary of a shared static or generic method the body calls (its hidden argument, ADR 0026 step 4).</summary>
    MethodDictionary,
    /// <summary>The method table of a delegate type over T the body creates (`ldftn; newobj D`).</summary>
    DelegateType,
    /// <summary>The function a delegate the body creates calls: the exact method's own entry (Delegate.Method describes it).</summary>
    DelegateTarget,
    /// <summary>The same for a static method bound with a null target: its thunk with the delegate's calling convention.</summary>
    DelegateStaticThunk,
    /// <summary>The address of an exact static field of a generic type over T.</summary>
    StaticField,
    /// <summary>The address of an exact generic type's csrt.cctor.desc { state, body, arg, message } constant.</summary>
    ClassInitDesc,
    /// <summary>Compact { state, arg } class-init descriptor when the canonical .cctor body is known at the call site.</summary>
    ClassInitCompactDesc,
    /// <summary>The closed-world dispatcher (GenericInterfaceDispatcherFor) of a generic virtual or generic interface method over T.</summary>
    GenericVirtualDispatcher,
    /// <summary>The method table of Task&lt;T&gt; for creation sites (observed: false, preserving pay-for-play).</summary>
    TaskTable,
    /// <summary>An i1 (ptr, ptr) equality function for a reference type T (CoreIntrinsics.AreEqual in shared code).</summary>
    EqualsFn,
    /// <summary>The 0-arg ptr () get_Default() function of EqualityComparer&lt;T&gt; or Comparer&lt;T&gt;.</summary>
    DefaultComparer,
}

/// <summary>
/// Generic dictionaries of shared generic code (ADR 0026, step 3b-1). A canonical body (List&lt;__Canon0&gt;.Grow) cannot name the method table
/// of T[], so it reads it from the dictionary of the object it runs on: this -> method table -> the dictionary slot of the generic class ->
/// entry. Slots are assigned per canonical class as its bodies are lowered, in lowering order (which is single-threaded and deterministic),
/// and every exact instantiation of the class gets every slot filled: the queue below is drained with the function worklists, because
/// filling an entry can need a new method table and what it references. The constants are emitted once nothing is left to lower.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private sealed class SharedDictionary
    {
        public readonly List<(SharedHandle Kind, ISymbol Symbol)> Slots = [];
        public readonly Dictionary<ISymbol, int>[] Index = [.. Enumerable.Range(0, Enum.GetValues<SharedHandle>().Length).Select(_ => new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default))];
        public readonly List<SharedInstance> Instances = [];
        /// <summary>Interface members over T the canonical bodies dispatch through, with their slot (step 3b-2).</summary>
        public readonly List<(IMethodSymbol Target, int Index)> Dispatches = [];
        public readonly HashSet<(IMethodSymbol, int)> DispatchSet = new(new DispatchComparer());
        /// <summary>Interface slots over T bound as delegates (ldvirtftn) by canonical bodies.</summary>
        public readonly List<(INamedTypeSymbol Interface, int Index)> InterfaceDelegateSlots = [];
        public readonly HashSet<(INamedTypeSymbol, int)> InterfaceDelegateSlotSet = new(new InterfaceSlotComparer());
        /// <summary>Array interfaces over T a canonical body converts a T[] to (e.g. passing T[] to Func&lt;IEnumerable&lt;T&gt;, int&gt;).</summary>
        public readonly List<INamedTypeSymbol> ArrayInterfaces = [];
        public readonly HashSet<INamedTypeSymbol> ArrayInterfaceSet = new(SymbolEqualityComparer.Default);
        /// <summary>Dynamically accessed reflection requests over marker-dependent types, replayed per exact instantiation.</summary>
        public readonly List<(ITypeSymbol Type, int Kinds, string? Name)> DynamicallyAccessed = [];
        public readonly HashSet<(ITypeSymbol, int, string?)> DynamicallyAccessedSet = new(new DynamicallyAccessedComparer());
        /// <summary>Reflection root types mentioning markers, replayed per exact instantiation.</summary>
        public readonly List<(ITypeSymbol Type, bool FrameworkCaller)> ReflectionRoots = [];
        public readonly HashSet<(ITypeSymbol, bool)> ReflectionRootSet = new(new ReflectionRootComparer());
        /// <summary>Program instantiations mentioning markers created in canonical user code, replayed per exact instantiation.</summary>
        public readonly List<ITypeSymbol> ProgramInstantiations = [];
        public readonly HashSet<ITypeSymbol> ProgramInstantiationSet = new(SymbolEqualityComparer.Default);
        /// <summary>Constructed user class types mentioning markers, replayed per exact instantiation.</summary>
        public readonly List<ITypeSymbol> ConstructedTypes = [];
        public readonly HashSet<ITypeSymbol> ConstructedTypeSet = new(SymbolEqualityComparer.Default);
        /// <summary>Signature-filtered [DynamicDependency] over marker-dependent types, replayed per exact instantiation.</summary>
        public readonly List<(ITypeSymbol Type, ParsedMethodSignature Signature)> DynamicallyAccessedSignatures = [];
        public readonly HashSet<(ITypeSymbol, ParsedMethodSignature)> DynamicallyAccessedSignatureSet = new(DynamicallyAccessedSignatureComparer.Instance);
        /// <summary>Call-site MakeGenericType registrations over marker-dependent targets/arguments, replayed per exact instantiation.</summary>
        public readonly List<(INamedTypeSymbol OpenType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args)> MakeGenericTypeSites = [];
        public readonly HashSet<(INamedTypeSymbol, System.Collections.Immutable.ImmutableArray<ITypeSymbol>)> MakeGenericTypeSiteSet = new(MakeGenericTypeSiteComparer.Instance);
        /// <summary>Call-site MakeGenericMethod registrations over marker-dependent targets/arguments, replayed per exact instantiation.</summary>
        public readonly List<(IMethodSymbol Method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args)> MakeGenericMethodSites = [];
        public readonly HashSet<(IMethodSymbol, System.Collections.Immutable.ImmutableArray<ITypeSymbol>)> MakeGenericMethodSiteSet = new(MakeGenericMethodSiteComparer.Instance);
    }

    private sealed class DynamicallyAccessedSignatureComparer : IEqualityComparer<(ITypeSymbol Type, ParsedMethodSignature Sig)>
    {
        public static readonly DynamicallyAccessedSignatureComparer Instance = new();
        public bool Equals((ITypeSymbol Type, ParsedMethodSignature Sig) x, (ITypeSymbol Type, ParsedMethodSignature Sig) y)
        {
            if (!SymbolEqualityComparer.Default.Equals(x.Type, y.Type)) return false;
            var a = x.Sig;
            var b = y.Sig;
            if (a.Name != b.Name || a.GenericArity != b.GenericArity || a.HasParens != b.HasParens
                || !string.Equals(a.ReturnType, b.ReturnType, StringComparison.Ordinal))
                return false;
            if (a.Parameters is null && b.Parameters is null) return true;
            if (a.Parameters is null || b.Parameters is null || a.Parameters.Count != b.Parameters.Count) return false;
            for (var i = 0; i < a.Parameters.Count; i++)
                if (!string.Equals(a.Parameters[i], b.Parameters[i], StringComparison.Ordinal)) return false;
            return true;
        }
        public int GetHashCode((ITypeSymbol Type, ParsedMethodSignature Sig) obj)
        {
            var h = new HashCode();
            h.Add(SymbolEqualityComparer.Default.GetHashCode(obj.Type));
            h.Add(obj.Sig.ReturnType, StringComparer.Ordinal);
            h.Add(obj.Sig.Name, StringComparer.Ordinal);
            h.Add(obj.Sig.GenericArity);
            h.Add(obj.Sig.HasParens);
            if (obj.Sig.Parameters is { } ps)
                for (var i = 0; i < ps.Count; i++) h.Add(ps[i], StringComparer.Ordinal);
            else h.Add(-1);
            return h.ToHashCode();
        }
    }

    private sealed class MakeGenericTypeSiteComparer : IEqualityComparer<(INamedTypeSymbol OpenType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args)>
    {
        public static readonly MakeGenericTypeSiteComparer Instance = new();
        public bool Equals((INamedTypeSymbol OpenType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) x, (INamedTypeSymbol OpenType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) y)
        {
            if (!SymbolEqualityComparer.Default.Equals(x.OpenType, y.OpenType) || x.Args.Length != y.Args.Length) return false;
            for (var i = 0; i < x.Args.Length; i++)
                if (!SymbolEqualityComparer.Default.Equals(x.Args[i], y.Args[i])) return false;
            return true;
        }
        public int GetHashCode((INamedTypeSymbol OpenType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) obj)
        {
            var h = new HashCode();
            h.Add(SymbolEqualityComparer.Default.GetHashCode(obj.OpenType));
            for (var i = 0; i < obj.Args.Length; i++) h.Add(SymbolEqualityComparer.Default.GetHashCode(obj.Args[i]));
            return h.ToHashCode();
        }
    }

    private sealed class MakeGenericMethodSiteComparer : IEqualityComparer<(IMethodSymbol Method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args)>
    {
        public static readonly MakeGenericMethodSiteComparer Instance = new();
        public bool Equals((IMethodSymbol Method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) x, (IMethodSymbol Method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) y)
        {
            if (!SymbolEqualityComparer.Default.Equals(x.Method, y.Method) || x.Args.Length != y.Args.Length) return false;
            for (var i = 0; i < x.Args.Length; i++)
                if (!SymbolEqualityComparer.Default.Equals(x.Args[i], y.Args[i])) return false;
            return true;
        }
        public int GetHashCode((IMethodSymbol Method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> Args) obj)
        {
            var h = new HashCode();
            h.Add(SymbolEqualityComparer.Default.GetHashCode(obj.Method));
            for (var i = 0; i < obj.Args.Length; i++) h.Add(SymbolEqualityComparer.Default.GetHashCode(obj.Args[i]));
            return h.ToHashCode();
        }
    }

    private sealed class DispatchComparer : IEqualityComparer<(IMethodSymbol, int)>
    {
        public bool Equals((IMethodSymbol, int) a, (IMethodSymbol, int) b) => a.Item2 == b.Item2 && SymbolEqualityComparer.Default.Equals(a.Item1, b.Item1);
        public int GetHashCode((IMethodSymbol, int) d) => HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(d.Item1), d.Item2);
    }

    private sealed class InterfaceSlotComparer : IEqualityComparer<(INamedTypeSymbol, int)>
    {
        public bool Equals((INamedTypeSymbol, int) a, (INamedTypeSymbol, int) b) => a.Item2 == b.Item2 && SymbolEqualityComparer.Default.Equals(a.Item1, b.Item1);
        public int GetHashCode((INamedTypeSymbol, int) d) => HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(d.Item1), d.Item2);
    }

    private sealed class DynamicallyAccessedComparer : IEqualityComparer<(ITypeSymbol, int, string?)>
    {
        public bool Equals((ITypeSymbol, int, string?) a, (ITypeSymbol, int, string?) b) =>
            a.Item2 == b.Item2 && string.Equals(a.Item3, b.Item3, StringComparison.Ordinal) && SymbolEqualityComparer.Default.Equals(a.Item1, b.Item1);
        public int GetHashCode((ITypeSymbol, int, string?) d) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(d.Item1), d.Item2, d.Item3);
    }

    private sealed class ReflectionRootComparer : IEqualityComparer<(ITypeSymbol, bool)>
    {
        public bool Equals((ITypeSymbol, bool) a, (ITypeSymbol, bool) b) =>
            a.Item2 == b.Item2 && SymbolEqualityComparer.Default.Equals(a.Item1, b.Item1);
        public int GetHashCode((ITypeSymbol, bool) d) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(d.Item1), d.Item2);
    }

    /// <summary>
    /// An exact instantiation of shared code: a class (its dictionary is reached through its method table) or a static or generic method
    /// (its dictionary is the hidden argument its exact entry passes: <see cref="MethodDictionary"/>).
    /// </summary>
    private sealed class SharedInstance(ClassLayout? layout, IMethodSymbol? method, SharedDictionary dictionary, List<ITypeSymbol> arguments)
    {
        public readonly ClassLayout? Layout = layout;
        public readonly IMethodSymbol? Method = method;
        public readonly SharedDictionary Dictionary = dictionary;
        public readonly List<ITypeSymbol> Arguments = arguments;
        public readonly List<LLVMValueRef> Entries = [];
        /// <summary>A method's dictionary as its users see it until it is emitted (its slots are assigned while lowering goes on).</summary>
        public LLVMValueRef Pending;
    }

    private readonly Dictionary<INamedTypeSymbol, SharedDictionary> _sharedDictionaries = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, SharedInstance> _sharedInstances = new(SymbolEqualityComparer.Default);
    private readonly Queue<(SharedInstance Instance, int Slot)> _pendingSharedFills = new();
    private bool _sharedDictionariesEmitted;
    private LLVMValueRef _canonMethodTable;

    /// <summary>
    /// The function a delegate to <paramref name="method"/> calls. A method compiled as its canonical form shares that function with every
    /// instantiation it stands for, and Delegate.Method answers from the function a delegate holds (the delegate-method table is keyed by
    /// it), so a delegate gets a forwarder of its own per exact instantiation: `Repo&lt;Customer&gt;.Name` and `Repo&lt;string&gt;.Name` stay
    /// two methods to reflection, and two delegates to the same instantiation still hold the same function (delegate equality).
    /// </summary>
    internal LLVMValueRef DelegateEntry(IMethodSymbol method, LoweredFunction lowered)
    {
        if (!SharedGenerics || !SharedGenericsInfo.Active || SharedGenericsInfo.ShareAs(method) is not { } canonical
            || SymbolEqualityComparer.Default.Equals(canonical, method)
            || SharedGenericsInfo.NeedsInstantiatingArgument(canonical)) return lowered.Fn; // (a method's exact entry is already its own)
        var key = "exact:" + Mangler.Method(method);
        if (_globals.TryGetValue(key, out var existing)) return existing;
        var entry = Module.AddFunction(Mangler.Method(method) + "$exact", lowered.Type);
        Native.LLVMSetLinkage(entry, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(entry, "entry"));
        var args = new LLVMValueRef[Native.LLVMCountParams(entry)];
        for (var i = 0; i < args.Length; i++) args[i] = entry.Param((uint)i);
        var result = b.Call(lowered.Type, lowered.Fn, args);
        if (Native.LLVMGetReturnType(lowered.Type).IsVoid) b.RetVoid(); else b.Ret(result);
        return _globals[key] = entry;
    }

    /// <summary>Does the method (its class or its own type arguments) name a canonical marker?</summary>
    internal bool IsCanonDependentMethod(IMethodSymbol method) => SharedGenerics && SharedGenericsInfo.Active
        && ((method.ContainingType is { } owner && SharedGenericsInfo.MentionsMarker(owner)) || method.TypeArguments.Any(SharedGenericsInfo.MentionsMarker));

    /// <summary>Is the method a canonical static, generic, or generic-struct method, which takes its dictionary as a hidden last argument?</summary>
    internal bool NeedsInstantiatingArgument(IMethodSymbol method) => IsCanonDependentMethod(method) && SharedGenericsInfo.NeedsInstantiatingArgument(method);

    /// <summary>The 0-based index of a handle in the dictionary of a canonical static or generic method.</summary>
    internal int MethodSharedSlot(IMethodSymbol canonical, SharedHandle kind, ISymbol symbol) =>
        SharedSlot(MethodSharedDictionaryOf(canonical), canonical, kind, symbol);

    internal void UpgradeMethodSharedTypeTest(IMethodSymbol canonical, ITypeSymbol type) =>
        UpgradeSharedTypeTest(MethodSharedDictionaryOf(canonical), type);

    internal void UpgradeSharedTypeTest(INamedTypeSymbol canonicalOwner, ITypeSymbol type) =>
        UpgradeSharedTypeTest(SharedDictionaryOf(canonicalOwner), type);

    private void UpgradeSharedTypeTest(SharedDictionary dictionary, ITypeSymbol type)
    {
        if (!dictionary.Index[(int)SharedHandle.TypeTest].TryGetValue(type, out var slot)
            || dictionary.Slots[slot].Kind != SharedHandle.TypeTest)
            return;
        dictionary.Slots[slot] = (SharedHandle.TypeOf, type);
        dictionary.Index[(int)SharedHandle.TypeOf].TryAdd(type, slot);
        foreach (var instance in dictionary.Instances) _pendingSharedFills.Enqueue((instance, slot));
    }

    /// <summary>Does the type name a canonical marker? Only shared generic code (--shared-generics) has such types.</summary>
    internal bool IsCanonDependent(ITypeSymbol? type) => SharedGenerics && type is not null && SharedGenericsInfo.Active && SharedGenericsInfo.MentionsMarker(type);

    /// <summary>
    /// Reflection describes exact types only: a canonical type reaching it is a lowering path that should have kept its method exact (or
    /// taken the type from the dictionary). An internal error that names the path, rather than metadata about "__Canon0".
    /// </summary>
    internal void CheckNotCanonical(ITypeSymbol type, string what)
    {
        if (IsCanonDependent(type))
            throw new CompileError("CSLLVM0004", $"internal error: {what} for the canonical type '{type}' (lowering {_currentCaller?.ToDisplayString() ?? "?"})", null);
    }

    /// <summary>
    /// What stands for the method table of a type that names a marker. No such table exists: shared code takes the exact one from its
    /// dictionary. Any use of this symbol left at the end is a lowering path that was not taught to, and fails the compile
    /// (<see cref="CheckSharedGenericLeaks"/>) rather than letting a marker reach the program.
    /// </summary>
    internal LLVMValueRef CanonMethodTable =>
        _canonMethodTable.IsNull ? _canonMethodTable = Module.AddGlobal("csharpc.shared.marker", Llvm.I8, constant: true) : _canonMethodTable;

    private SharedDictionary SharedDictionaryOf(INamedTypeSymbol canonical) =>
        _sharedDictionaries.TryGetValue(canonical, out var dictionary) ? dictionary : _sharedDictionaries[canonical] = new SharedDictionary();

    /// <summary>An exact instantiation of a shared generic class: its dictionary gets every slot the canonical bodies ask for.</summary>
    private void RegisterSharedInstance(ClassLayout layout)
    {
        if (SharedGenericsInfo.CanonicalizeArguments(layout.Type) is not { } canonical) return;
        var dictionary = SharedDictionaryOf(canonical);
        var instance = new SharedInstance(layout, null, dictionary, SharedGenericsInfo.MarkerArguments(layout.Type));
        _sharedInstances[layout.Type] = instance;
        AddSharedInstance(instance);
    }

    private void AddSharedInstance(SharedInstance instance)
    {
        var dictionary = instance.Dictionary;
        dictionary.Instances.Add(instance);
        _makeGenericFlowDirty = true;
        for (var slot = 0; slot < dictionary.Slots.Count; slot++) _pendingSharedFills.Enqueue((instance, slot));
        for (var i = 0; i < dictionary.Dispatches.Count; i++)
            NoteExactInterfaceDispatch(instance, dictionary.Dispatches[i].Target, dictionary.Dispatches[i].Index);
        for (var i = 0; i < dictionary.InterfaceDelegateSlots.Count; i++)
            NoteInterfaceDelegateSlot((INamedTypeSymbol)SharedGenericsInfo.Instantiate(dictionary.InterfaceDelegateSlots[i].Interface, instance.Arguments), dictionary.InterfaceDelegateSlots[i].Index);
        for (var i = 0; i < dictionary.ArrayInterfaces.Count; i++)
            RequestArrayInterface((INamedTypeSymbol)SharedGenericsInfo.Instantiate(dictionary.ArrayInterfaces[i], instance.Arguments));
        for (var i = 0; i < dictionary.DynamicallyAccessed.Count; i++)
        {
            var (type, kinds, name) = dictionary.DynamicallyAccessed[i];
            ReplaySharedDynamicallyAccessed(instance, type, kinds, name);
        }
        for (var i = 0; i < dictionary.ReflectionRoots.Count; i++)
        {
            var (type, frameworkCaller) = dictionary.ReflectionRoots[i];
            ReplaySharedReflectionRoot(instance, type, frameworkCaller);
        }
        for (var i = 0; i < dictionary.ProgramInstantiations.Count; i++)
            ReplaySharedProgramInstantiation(instance, dictionary.ProgramInstantiations[i]);
        for (var i = 0; i < dictionary.ConstructedTypes.Count; i++)
            ReplaySharedConstructedType(instance, dictionary.ConstructedTypes[i]);
        for (var i = 0; i < dictionary.DynamicallyAccessedSignatures.Count; i++)
            ReplaySharedDynamicallyAccessedSignature(instance, dictionary.DynamicallyAccessedSignatures[i].Type, dictionary.DynamicallyAccessedSignatures[i].Signature);
        for (var i = 0; i < dictionary.MakeGenericTypeSites.Count; i++)
            ReplaySharedMakeGenericTypeSite(instance, dictionary.MakeGenericTypeSites[i].OpenType, dictionary.MakeGenericTypeSites[i].Args);
        for (var i = 0; i < dictionary.MakeGenericMethodSites.Count; i++)
            ReplaySharedMakeGenericMethodSite(instance, dictionary.MakeGenericMethodSites[i].Method, dictionary.MakeGenericMethodSites[i].Args);
    }

    private SharedDictionary? CurrentSharedDictionary()
    {
        if (!SharedGenerics || !SharedGenericsInfo.Active || _currentCaller is null || !SharedGenericsInfo.IsShared(_currentCaller)) return null;
        if (NeedsInstantiatingArgument(_currentCaller)) return MethodSharedDictionaryOf(_currentCaller);
        if (_currentCaller.ContainingType is { TypeKind: TypeKind.Class } owner
            && SharedGenericsInfo.CanonicalizeArguments(GetLayout(owner).Type) is { } canonicalOwner)
            return SharedDictionaryOf(canonicalOwner);
        return null;
    }

    internal bool TryNoteSharedDynamicallyAccessed(ITypeSymbol type, int kinds, string? name)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.DynamicallyAccessedSet.Add((type, kinds, name))) return true;
        dictionary.DynamicallyAccessed.Add((type, kinds, name));
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedDynamicallyAccessed(dictionary.Instances[i], type, kinds, name);
        return true;
    }

    internal bool TryNoteSharedDynamicallyAccessedSignature(ITypeSymbol type, ParsedMethodSignature signature)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.DynamicallyAccessedSignatureSet.Add((type, signature))) return true;
        dictionary.DynamicallyAccessedSignatures.Add((type, signature));
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedDynamicallyAccessedSignature(dictionary.Instances[i], type, signature);
        return true;
    }

    internal bool TryNoteSharedMakeGenericTypeSite(INamedTypeSymbol openType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> args)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.MakeGenericTypeSiteSet.Add((openType, args))) return true;
        dictionary.MakeGenericTypeSites.Add((openType, args));
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedMakeGenericTypeSite(dictionary.Instances[i], openType, args);
        return true;
    }

    internal bool TryNoteSharedMakeGenericMethodSite(IMethodSymbol method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> args)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.MakeGenericMethodSiteSet.Add((method, args))) return true;
        dictionary.MakeGenericMethodSites.Add((method, args));
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedMakeGenericMethodSite(dictionary.Instances[i], method, args);
        return true;
    }

    private void ReplaySharedDynamicallyAccessedSignature(SharedInstance instance, ITypeSymbol type, ParsedMethodSignature signature)
    {
        var exact = SharedGenericsInfo.Instantiate(type, instance.Arguments);
        if (GenericDepth(exact) - 1 > MaxGenericDepth) return;
        MarkDynamicallyAccessedSignature(exact, signature);
    }

    private void ReplaySharedMakeGenericTypeSite(SharedInstance instance, INamedTypeSymbol openType, System.Collections.Immutable.ImmutableArray<ITypeSymbol> args)
    {
        var exactOpen = SharedGenericsInfo.Instantiate(openType, instance.Arguments);
        var exactArgs = new ITypeSymbol[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            exactArgs[i] = SharedGenericsInfo.Instantiate(args[i], instance.Arguments);
            if (GenericDepth(exactArgs[i]) - 1 > MaxGenericDepth) return;
        }
        NoteMakeGenericTypeSite(exactOpen, exactArgs);
    }

    private void ReplaySharedMakeGenericMethodSite(SharedInstance instance, IMethodSymbol method, System.Collections.Immutable.ImmutableArray<ITypeSymbol> args)
    {
        var exactOwner = (INamedTypeSymbol)SharedGenericsInfo.Instantiate(method.ContainingType, instance.Arguments);
        var exactMethod = SymbolEqualityComparer.Default.Equals(exactOwner, method.ContainingType)
            ? method.ConstructedFrom
            : exactOwner.GetMembers(method.Name).OfType<IMethodSymbol>().FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, method.OriginalDefinition))?.ConstructedFrom
                ?? SharedGenericsInfo.Instantiate(method, instance.Arguments).ConstructedFrom;
        var exactArgs = new ITypeSymbol[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            exactArgs[i] = SharedGenericsInfo.Instantiate(args[i], instance.Arguments);
            if (GenericDepth(exactArgs[i]) - 1 > MaxGenericDepth) return;
        }
        NoteMakeGenericMethodSite(exactMethod, exactArgs);
    }

    internal bool TryNoteSharedReflectionRoot(ITypeSymbol type, bool frameworkCaller)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.ReflectionRootSet.Add((type, frameworkCaller))) return true;
        dictionary.ReflectionRoots.Add((type, frameworkCaller));
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedReflectionRoot(dictionary.Instances[i], type, frameworkCaller);
        return true;
    }

    internal bool TryNoteSharedProgramInstantiation(ITypeSymbol type)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.ProgramInstantiationSet.Add(type)) return true;
        dictionary.ProgramInstantiations.Add(type);
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedProgramInstantiation(dictionary.Instances[i], type);
        return true;
    }

    internal bool TryNoteSharedConstructedType(ITypeSymbol type)
    {
        if (CurrentSharedDictionary() is not { } dictionary) return false;
        if (!dictionary.ConstructedTypeSet.Add(type)) return true;
        dictionary.ConstructedTypes.Add(type);
        var count = dictionary.Instances.Count;
        for (var i = 0; i < count; i++) ReplaySharedConstructedType(dictionary.Instances[i], type);
        return true;
    }

    private void ReplaySharedDynamicallyAccessed(SharedInstance instance, ITypeSymbol type, int kinds, string? name)
    {
        var exact = SharedGenericsInfo.Instantiate(type, instance.Arguments);
        if (GenericDepth(exact) - 1 > MaxGenericDepth) return;
        MarkDynamicallyAccessed(exact, kinds, name);
    }

    private void ReplaySharedReflectionRoot(SharedInstance instance, ITypeSymbol type, bool frameworkCaller)
    {
        var exact = SharedGenericsInfo.Instantiate(type, instance.Arguments);
        if (GenericDepth(exact) - 1 > MaxGenericDepth) return;
        if (frameworkCaller && !MentionsProgramOrPackageType(exact)) return;
        KeepReflectionType(exact);
    }

    private void ReplaySharedProgramInstantiation(SharedInstance instance, ITypeSymbol type)
    {
        var exact = SharedGenericsInfo.Instantiate(type, instance.Arguments);
        if (GenericDepth(exact) - 1 > MaxGenericDepth) return;
        NoteProgramInstantiation(exact);
    }

    private void ReplaySharedConstructedType(SharedInstance instance, ITypeSymbol type)
    {
        var exact = SharedGenericsInfo.Instantiate(type, instance.Arguments);
        if (GenericDepth(exact) - 1 > MaxGenericDepth) return;
        if (exact is INamedTypeSymbol { IsAnonymousType: true } anon && !TypeSubstitution.IsOpen(anon))
            NoteConstructed(GetAnonymousLayout(anon).MethodTable);
        else if (exact is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } named && IsUserType(named)
            && !TypeSubstitution.IsOpen(named))
            NoteConstructed(GetLayout(named).MethodTable);
        else
            NoteStructBoxed(exact);
    }

    private readonly Dictionary<IMethodSymbol, SharedDictionary> _methodSharedDictionaries = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, SharedInstance> _methodSharedInstances = new(SymbolEqualityComparer.Default);

    /// <summary>The dictionary layout every exact instantiation of a canonical static, generic, or generic-struct method shares.</summary>
    private SharedDictionary MethodSharedDictionaryOf(IMethodSymbol canonical) =>
        _methodSharedDictionaries.TryGetValue(canonical, out var dictionary) ? dictionary : _methodSharedDictionaries[canonical] = new SharedDictionary();

    /// <summary>
    /// The generic dictionary of an exact static, generic, or generic-struct method compiled as its canonical form (ADR 0026, step 4): the
    /// hidden argument its callers pass. One constant per exact instantiation, holding the entry of each 0-based slot its canonical body
    /// asks for (or null when the canonical body has 0 slots). Until the slots are all known it is a placeholder global, replaced when
    /// dictionaries are emitted (<see cref="FinishMethodDictionaries"/>).
    /// </summary>
    internal LLVMValueRef MethodDictionary(IMethodSymbol exact, IMethodSymbol canonical)
    {
        TrackMethodSpeculation(exact);
        TrackMethodSpeculation(canonical, explicitCaller: exact);
        if (IsCanonDependentMethod(exact))
            throw new CompileError("CSLLVM0004", $"internal error: generic dictionary requested for canonical method '{exact}'", null);
        if (_methodSharedInstances.TryGetValue(exact, out var existing)) return existing.Pending;
        if (_sharedDictionariesEmitted)
            throw new CompileError("CSLLVM0004", $"internal error: the generic dictionary of '{exact}' is requested after the dictionaries were emitted", null);
        CheckGenericDepth(exact);
        NoteDynamicallyAccessedInstantiation(exact);
        var instance = new SharedInstance(null, exact, MethodSharedDictionaryOf(canonical), SharedGenericsInfo.MarkerArguments(exact))
        {
            Pending = Module.AddGlobal(Mangler.Method(exact) + "$GDICT.pending", Llvm.I8, constant: true, linkage: LLVMLinkage.External),
        };
        _methodSharedInstances[exact] = instance;
        NoteSharedMethodContext(canonical, exact, instance.Arguments);
        AddSharedInstance(instance);
        return instance.Pending;
    }

    private readonly List<(LLVMValueRef Stub, nint TypeHandle, IMethodSymbol Canonical, IMethodSymbol Exact)> _instantiatingStubs = [];
    private readonly Dictionary<IMethodSymbol, LLVMValueRef> _resolvedMethodDictionaries = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The exact entry of a static, generic, or generic-struct method compiled as its canonical form: a function with the exact method's
    /// own signature that calls the canonical body with the instantiation's dictionary. It is what exact code calls, what a delegate binds
    /// (so Delegate.Method and delegate equality see the exact method) and what a generic virtual method's dispatcher calls; LLVM inlines it.
    /// </summary>
    private LoweredFunction InstantiatingStub(IMethodSymbol exact, IMethodSymbol canonical)
    {
        CheckGenericDepth(exact);
        var outerCaller = _currentCaller;
        _currentCaller = exact;
        try
        {
            TrackMethodSpeculation(canonical, explicitCaller: exact);
            var body = GetFunction(canonical);
            var type = FunctionTypeOf(exact);
            var stub = Module.AddFunction(Mangler.Method(exact), type);
            var lowered = _functions[exact] = new LoweredFunction(stub, type);
            _instantiatingStubs.Add((stub, type.Handle, canonical, exact));
            Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
            Llvm.AddFunctionAttribute(stub, "uwtable", 2);
            Llvm.AddFunctionAttribute(stub, "alwaysinline");
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(stub, "entry"));
            LLVMValueRef[] args;
            if (exact.MethodKind == MethodKind.StaticConstructor)
            {
                // Every .cctor takes one ptr (uniform csrt_call_catching_void ABI); forward the exact dictionary directly.
                args = [MethodDictionary(exact, canonical)];
            }
            else
            {
                var count = (int)Native.LLVMCountParams(stub);
                args = new LLVMValueRef[count + 1];
                for (var i = 0; i < count; i++) args[i] = stub.Param((uint)i);
                args[count] = MethodDictionary(exact, canonical);
            }
            var result = b.Call(body.Type, body.Fn, args);
            if (Native.LLVMGetReturnType(type).IsVoid) b.RetVoid(); else b.Ret(result);
            return lowered;
        }
        finally { _currentCaller = outerCaller; }
    }

    private readonly Dictionary<LLVMValueRef[], LLVMValueRef> _dedupGenericDictionaries = new(HandleSequenceComparer.Instance);
    private readonly HashSet<IMethodSymbol> _depthExceededSharedTargets = new(SymbolEqualityComparer.Default);
    private LLVMValueRef _depthExceededDictSentinel;
    private HashSet<nint>? _emptyMethodDictionaryPendings;

    /// <summary>
    /// Non-null sentinel dictionary passed solely by depth-exceeded shared-generic call sites so legitimate
    /// 0-slot shared generic calls (which receive <c>null</c>) never trip the depth-exceeded guard.
    /// </summary>
    private LLVMValueRef DepthExceededDictionarySentinel()
    {
        if (!_depthExceededDictSentinel.IsNull) return _depthExceededDictSentinel;
        _depthExceededDictSentinel = Module.AddGlobal("csharpc.depth_exceeded_dict", Llvm.I8, Llvm.ConstInt(Llvm.I8, 1), constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(_depthExceededDictSentinel, 0);
        return _depthExceededDictSentinel;
    }

    private HashSet<nint> EmptyMethodDictionaryPendings()
    {
        if (_emptyMethodDictionaryPendings is not null) return _emptyMethodDictionaryPendings;
        _emptyMethodDictionaryPendings = [];
        foreach (var instance in _methodSharedInstances.Values)
            if (instance.Entries.Count == 0)
                _emptyMethodDictionaryPendings.Add(instance.Pending.Handle);
        return _emptyMethodDictionaryPendings;
    }

    private LLVMValueRef InternGenericDictionary(IReadOnlyList<LLVMValueRef> rawEntries, string name)
    {
        if (rawEntries.Count == 0) return LlvmContext.Null(Llvm.Ptr);
        var emptyPendings = EmptyMethodDictionaryPendings();
        var nullPtr = LlvmContext.Null(Llvm.Ptr);
        var entries = new LLVMValueRef[rawEntries.Count];
        for (var i = 0; i < rawEntries.Count; i++)
            entries[i] = emptyPendings.Contains(rawEntries[i].Handle) ? nullPtr : rawEntries[i];
        if (_dedupGenericDictionaries.TryGetValue(entries, out var existing)) return existing;
        var init = LlvmContext.ConstArray(Llvm.Ptr, entries);
        var global = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(global, 2);
        return _dedupGenericDictionaries[entries] = global;
    }

    /// <summary>Emits the methods' dictionaries, once every slot is known and filled, in place of their placeholders.</summary>
    private void FinishMethodDictionaries()
    {
        if (_methodSharedInstances.Count == 0) return;
        _sharedDictionariesEmitted = true;
        if (_pendingSharedFills.Count != 0)
            throw new CompileError("CSLLVM0004", "internal error: the methods' generic dictionaries are emitted before they are filled", null);
        var emitted = new List<(LLVMValueRef Pending, LLVMValueRef Global)>();
        foreach (var (exact, instance) in _methodSharedInstances)
        {
            if (instance.Entries.Count != instance.Dictionary.Slots.Count)
                throw new CompileError("CSLLVM0004", $"internal error: the generic dictionary of '{exact}' is emitted before it is filled", null);
            var global = InternGenericDictionary(instance.Entries, Mangler.Method(exact) + "$GDICT");
            _resolvedMethodDictionaries[exact] = global;
            emitted.Add((instance.Pending, global));
        }
        foreach (var (pending, global) in emitted)
        {
            Native.LLVMReplaceAllUsesWith(pending, global);
            Native.LLVMDeleteGlobal(pending);
        }
        _emptyMethodDictionaryPendings = null;
        _dedupGenericDictionaries.Clear();
    }

    private readonly record struct InstantiatingStubKey(IMethodSymbol Canonical, nint TypeHandle, nint DictHandle);

    private sealed class InstantiatingStubKeyComparer : IEqualityComparer<InstantiatingStubKey>
    {
        public static readonly InstantiatingStubKeyComparer Instance = new();
        public bool Equals(InstantiatingStubKey x, InstantiatingStubKey y) =>
            x.TypeHandle == y.TypeHandle && x.DictHandle == y.DictHandle
            && SymbolEqualityComparer.Default.Equals(x.Canonical, y.Canonical);
        public int GetHashCode(InstantiatingStubKey obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Canonical), obj.TypeHandle, obj.DictHandle);
    }

    /// <summary>
    /// Collapses non-address-significant instantiating stubs (and their unboxing thunks) that call the same
    /// canonical body with the same resolved dictionary value (notably <c>ptr null</c> for 0-slot shared generic
    /// struct/static methods such as <c>List&lt;T&gt;.Enumerator</c>) before module verification and optimization.
    /// </summary>
    private void UpdateSharedDictionaryFunction(LLVMValueRef oldFn, LLVMValueRef newFn, bool updateInstantiatingStubs = true)
    {
        foreach (var instance in _sharedInstances.Values)
            for (var i = 0; i < instance.Entries.Count; i++)
                if (instance.Entries[i].Handle == oldFn.Handle) instance.Entries[i] = newFn;
        foreach (var instance in _methodSharedInstances.Values)
            for (var i = 0; i < instance.Entries.Count; i++)
                if (instance.Entries[i].Handle == oldFn.Handle) instance.Entries[i] = newFn;
        if (!updateInstantiatingStubs) return;
        for (var i = 0; i < _instantiatingStubs.Count; i++)
        {
            var entry = _instantiatingStubs[i];
            if (entry.Stub.Handle == oldFn.Handle)
                _instantiatingStubs[i] = (newFn, entry.TypeHandle, entry.Canonical, entry.Exact);
        }
    }

    private void UpdateSharedDictionaryFunctions(Dictionary<nint, LLVMValueRef> replacements)
    {
        foreach (var instance in _sharedInstances.Values)
            for (var i = 0; i < instance.Entries.Count; i++)
                if (replacements.TryGetValue(instance.Entries[i].Handle, out var replacement))
                    instance.Entries[i] = replacement;
        foreach (var instance in _methodSharedInstances.Values)
            for (var i = 0; i < instance.Entries.Count; i++)
                if (replacements.TryGetValue(instance.Entries[i].Handle, out var replacement))
                    instance.Entries[i] = replacement;
    }

    private void CollapseIdenticalInstantiatingStubs()
    {
        if (_instantiatingStubs.Count == 0) return;
        var stubReps = new Dictionary<InstantiatingStubKey, LLVMValueRef>(InstantiatingStubKeyComparer.Instance);
        var unboxReps = new Dictionary<InstantiatingStubKey, LLVMValueRef>(InstantiatingStubKeyComparer.Instance);
        var replacements = new Dictionary<nint, LLVMValueRef>();
        var toDelete = new List<LLVMValueRef>();

        void RecordReplacement(LLVMValueRef oldFn, LLVMValueRef newFn)
        {
            if (oldFn.IsNull || oldFn.Handle == newFn.Handle) return;
            UpdateClassInitBody(oldFn, newFn);
            if (_unboxingThunks.Remove(oldFn.Handle, out var thunk)) _unboxingThunks[newFn.Handle] = thunk;
            if (_addressSignificantFunctions.Remove(oldFn.Handle)) _addressSignificantFunctions.Add(newFn.Handle);
            replacements[oldFn.Handle] = newFn;
            toDelete.Add(oldFn);
        }

        foreach (var (stub, typeHandle, canonical, exact) in _instantiatingStubs)
        {
            if (!_resolvedMethodDictionaries.TryGetValue(exact, out var dict)) continue;
            var key = new InstantiatingStubKey(canonical, typeHandle, dict.Handle);
            var stubAddrSig = _addressSignificantFunctions.Contains(stub.Handle);
            var hasUnbox = _unboxingThunks.TryGetValue(stub.Handle, out var unbox);
            var unboxAddrSig = hasUnbox && _addressSignificantFunctions.Contains(unbox.Handle);

            void CollapseUnbox()
            {
                if (!hasUnbox || unboxAddrSig) return;
                if (unboxReps.TryGetValue(key, out var repUnbox))
                {
                    Native.LLVMReplaceAllUsesWith(unbox, repUnbox);
                    RecordReplacement(unbox, repUnbox);
                }
                else
                    unboxReps[key] = unbox;
            }

            if (!stubAddrSig)
            {
                if (stubReps.TryGetValue(key, out var repStub))
                {
                    CollapseUnbox();
                    if (_functions.TryGetValue(exact, out var oldLowered))
                        _functions[exact] = new LoweredFunction(repStub, oldLowered.Type);
                    Native.LLVMReplaceAllUsesWith(stub, repStub);
                    RecordReplacement(stub, repStub);
                    continue;
                }
                stubReps[key] = stub;
            }
            CollapseUnbox();
        }
        if (replacements.Count > 0)
        {
            UpdateSharedDictionaryFunctions(replacements);
            UpdateDirectRecordFunctions(replacements);
            foreach (var fn in toDelete) Native.LLVMDeleteFunction(fn);
        }
        _instantiatingStubs.Clear();
        _resolvedMethodDictionaries.Clear();
    }

    /// <summary>
    /// A canonical body of <paramref name="canonicalOwner"/> converts an array over T to <paramref name="itf"/> (such as passing T[]
    /// to Func&lt;IEnumerable&lt;T&gt;, int&gt;): request the exact interface on arrays for every exact instantiation, now and later.
    /// </summary>
    internal void NoteSharedArrayInterface(INamedTypeSymbol canonicalOwner, INamedTypeSymbol itf) =>
        NoteSharedArrayInterface(SharedDictionaryOf(canonicalOwner), itf);

    /// <summary>The same for a canonical static or generic method: every exact instantiation of it requests its array interface.</summary>
    internal void NoteSharedMethodArrayInterface(IMethodSymbol canonical, INamedTypeSymbol itf) =>
        NoteSharedArrayInterface(MethodSharedDictionaryOf(canonical), itf);

    private void NoteSharedArrayInterface(SharedDictionary dictionary, INamedTypeSymbol itf)
    {
        if (!dictionary.ArrayInterfaceSet.Add(itf)) return;
        dictionary.ArrayInterfaces.Add(itf);
        foreach (var instance in dictionary.Instances)
            RequestArrayInterface((INamedTypeSymbol)SharedGenericsInfo.Instantiate(itf, instance.Arguments));
    }

    /// <summary>
    /// A canonical body of <paramref name="canonicalOwner"/> dispatches through slot <paramref name="index"/> of an interface over T: every
    /// exact instantiation, now and later, dispatches through that slot of its own interface (reachability and interface-map slots).
    /// </summary>
    internal void NoteSharedInterfaceDispatch(INamedTypeSymbol canonicalOwner, IMethodSymbol target, int index) =>
        NoteSharedInterfaceDispatch(SharedDictionaryOf(canonicalOwner), target, index);

    /// <summary>The same for a canonical static or generic method: every exact instantiation of it dispatches on its own interface.</summary>
    internal void NoteSharedMethodInterfaceDispatch(IMethodSymbol canonical, IMethodSymbol target, int index) =>
        NoteSharedInterfaceDispatch(MethodSharedDictionaryOf(canonical), target, index);

    private void NoteSharedInterfaceDispatch(SharedDictionary dictionary, IMethodSymbol target, int index)
    {
        if (!dictionary.DispatchSet.Add((target, index))) return;
        dictionary.Dispatches.Add((target, index));
        foreach (var instance in dictionary.Instances) NoteExactInterfaceDispatch(instance, target, index);
    }

    internal void NoteSharedInterfaceDelegateSlot(INamedTypeSymbol canonicalOwner, INamedTypeSymbol itf, int index) =>
        NoteSharedInterfaceDelegateSlot(SharedDictionaryOf(canonicalOwner), itf, index);

    internal void NoteSharedMethodInterfaceDelegateSlot(IMethodSymbol canonical, INamedTypeSymbol itf, int index) =>
        NoteSharedInterfaceDelegateSlot(MethodSharedDictionaryOf(canonical), itf, index);

    private void NoteSharedInterfaceDelegateSlot(SharedDictionary dictionary, INamedTypeSymbol itf, int index)
    {
        if (!dictionary.InterfaceDelegateSlotSet.Add((itf, index))) return;
        dictionary.InterfaceDelegateSlots.Add((itf, index));
        foreach (var instance in dictionary.Instances)
            NoteInterfaceDelegateSlot((INamedTypeSymbol)SharedGenericsInfo.Instantiate(itf, instance.Arguments), index);
    }

    private void NoteExactInterfaceDispatch(SharedInstance instance, IMethodSymbol target, int index)
    {
        var exactInterface = (INamedTypeSymbol)SharedGenericsInfo.Instantiate(target.ContainingType, instance.Arguments);
        var exactTarget = exactInterface.GetMembers(target.Name).OfType<IMethodSymbol>()
            .First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, target.OriginalDefinition));
        NoteInterfaceDispatch(exactInterface, index);
        NoteVirtualCall(exactTarget);
        // The receiver is a T: it may be a string or an array, whose interface maps hold only what the program converts them to. Exact
        // code calls string.CompareTo directly where shared code dispatches through IComparable<string>, so the maps must hold it.
        if (Compilation.GetSpecialType(SpecialType.System_String).AllInterfaces.Contains(exactInterface, SymbolEqualityComparer.Default))
            RequestStringInterface(exactInterface);
        RequestArrayInterface(exactInterface);
    }

    /// <summary>
    /// The 0-based index, in the dictionaries of <paramref name="canonicalOwner"/>'s instantiations, of the handle a canonical body asks for.
    /// The body's method must have named the type: the eligibility analysis (SharedGenerics.ExactReason) decided from the same body that a
    /// dictionary can serve it.
    /// </summary>
    internal int SharedSlot(INamedTypeSymbol canonicalOwner, IMethodSymbol method, SharedHandle kind, ISymbol type) =>
        SharedSlot(SharedDictionaryOf(canonicalOwner), method, kind, type);

    /// <summary>The 0-based index of a handle in a dictionary layout, assigned the first time a canonical body of it asks (see above).</summary>
    private int SharedSlot(SharedDictionary dictionary, IMethodSymbol method, SharedHandle kind, ISymbol type)
    {
        if (dictionary.Index[(int)kind].TryGetValue(type, out var known)) return known;
        var valid = type switch
        {
            ITypeSymbol named => BodyNames(method, named),
            IFieldSymbol field when kind == SharedHandle.StaticField => SharedGenericsInfo.BodyUsesStaticField(method, field),
            IMethodSymbol callee => SharedGenericsInfo.BodyCalls(method, callee),
            _ => false,
        };
        if (!valid)
            throw new CompileError("CSLLVM0004", $"internal error: shared generic code '{method.OriginalDefinition}' asks its dictionary for the {kind} handle of '{type}', which its body does not name", null);
        if (_sharedDictionariesEmitted)
            throw new CompileError("CSLLVM0004", $"internal error: shared generic code '{method.OriginalDefinition}' lowered after the generic dictionaries were emitted", null);
        var slot = dictionary.Slots.Count;
        dictionary.Slots.Add((kind, type));
        dictionary.Index[(int)kind][type] = slot;
        foreach (var instance in dictionary.Instances) _pendingSharedFills.Enqueue((instance, slot));
        return slot;
    }

    private readonly Dictionary<IMethodSymbol, HashSet<ITypeSymbol>> _sharedNamedTypes = new(SymbolEqualityComparer.Default);

    /// <summary>Is the type one the canonical method's body names (SharedGenerics.NamedTypes), as lowering sees types: corelib-redirected?</summary>
    private bool BodyNames(IMethodSymbol method, ITypeSymbol type)
    {
        ITypeSymbol Lowered(ITypeSymbol t) => CoreLib.Map(CoreLib.Unmap(TypeSubstitution.EraseTupleNames(t, Compilation)));
        if (!_sharedNamedTypes.TryGetValue(method, out var named))
        {
            named = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var t in SharedGenericsInfo.NamedTypes(method)) named.Add(Lowered(t));
            _sharedNamedTypes[method] = named;
        }
        return named.Contains(Lowered(type));
    }

    /// <summary>Fills the dictionary entries queued since the last round; true when there were any (they may have queued functions).</summary>
    private bool FillSharedDictionaries()
    {
        if (_pendingSharedFills.Count == 0) return false;
        while (_pendingSharedFills.TryDequeue(out var fill))
        {
            var (instance, slot) = fill;
            var (kind, canonical) = instance.Dictionary.Slots[slot];
            while (instance.Entries.Count <= slot) instance.Entries.Add(default);
            var outerCaller = _currentCaller;
            if (instance.Method is not null) _currentCaller = instance.Method;
            try
            {
                if (canonical is IFieldSymbol canonicalField && kind == SharedHandle.StaticField)
                {
                    var exactOwner = (INamedTypeSymbol)SharedGenericsInfo.Instantiate(canonicalField.ContainingType, instance.Arguments);
                    if (GenericDepth(exactOwner) - 1 > MaxGenericDepth)
                        throw new CompileError("CSLLVM0001",
                            $"not supported by csharpc yet: generic instantiations nested more than {MaxGenericDepth} levels deep (recursive generic expansion in '{exactOwner.OriginalDefinition}')",
                            exactOwner.OriginalDefinition.Locations.FirstOrDefault()) { IsTypeLoad = IlcMode };
                    var exactField = exactOwner.GetMembers(canonicalField.Name).OfType<IFieldSymbol>()
                        .First(f => SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, canonicalField.OriginalDefinition));
                    instance.Entries[slot] = StaticField(CoreLib.Map(exactField));
                    continue;
                }
                if (canonical is IMethodSymbol target && kind is SharedHandle.DelegateTarget or SharedHandle.DelegateStaticThunk)
                {
                    // What exact code binds (FunctionCodeGen.EmitDelegateCreation), for the exact method this instantiation names.
                    var exactTarget = CoreLib.Map(SharedGenericsInfo.Instantiate(target, instance.Arguments));
                    if (CheckGenericDepth(exactTarget))
                    {
                        var stub = UnsupportedStub(Mangler.Method(exactTarget) + "$deltoodeep", FunctionTypeOf(exactTarget),
                            $"Could not load type '{exactTarget.OriginalDefinition}'.", "System.TypeLoadException");
                        instance.Entries[slot] = stub;
                        continue;
                    }
                    var fn = kind == SharedHandle.DelegateStaticThunk ? StaticThunk(exactTarget) : DelegateEntry(exactTarget, GetFunction(exactTarget));
                    NoteDelegateMethod(fn, exactTarget, sourceLambda: false);
                    instance.Entries[slot] = fn;
                    continue;
                }
                if (canonical is IMethodSymbol gvmTarget && kind == SharedHandle.GenericVirtualDispatcher)
                {
                    var exactTarget = CoreLib.Map(SharedGenericsInfo.Instantiate(gvmTarget, instance.Arguments));
                    if (CheckGenericDepth(exactTarget))
                    {
                        var stub = UnsupportedStub(Mangler.Method(exactTarget) + "$gvmtoodeep", FunctionTypeOf(exactTarget),
                            $"Could not load type '{exactTarget.OriginalDefinition}'.", "System.TypeLoadException");
                        MarkAddressSignificant(stub);
                        instance.Entries[slot] = stub;
                        continue;
                    }
                    NoteVirtualCall(exactTarget);
                    if (exactTarget.ContainingType.TypeKind == TypeKind.Interface)
                    {
                        if (Compilation.GetSpecialType(SpecialType.System_String).AllInterfaces.Contains(exactTarget.ContainingType, SymbolEqualityComparer.Default))
                            RequestStringInterface(exactTarget.ContainingType);
                        RequestArrayInterface(exactTarget.ContainingType);
                    }
                    var dispatcherFn = GenericInterfaceDispatcherFor(exactTarget).Fn;
                    MarkAddressSignificant(dispatcherFn);
                    if (_genericVirtualDelegateRoots.Contains(exactTarget.OriginalDefinition))
                        NoteGenericVirtualDelegateTarget(dispatcherFn, exactTarget);
                    instance.Entries[slot] = dispatcherFn;
                    continue;
                }
                if (canonical is IMethodSymbol callee)
                {
                    // The callee as this instantiation calls it, and the dictionary its canonical body takes.
                    var exactCallee = SharedGenericsInfo.Instantiate(callee, instance.Arguments);
                    if (CheckGenericDepth(exactCallee))
                    {
                        var mappedExceeded = CoreLib.Map(exactCallee);
                        var canonicalExceeded = SharedGenericsInfo.Canonicalize(mappedExceeded);
                        if (SharedGenericsInfo.NeedsInstantiatingArgument(canonicalExceeded))
                        {
                            _depthExceededSharedTargets.Add(canonicalExceeded);
                            GetFunction(canonicalExceeded);
                            instance.Entries[slot] = DepthExceededDictionarySentinel();
                            continue;
                        }
                    }
                    var mappedExact = CoreLib.Map(exactCallee);
                    var canonicalCallee = SharedGenericsInfo.Canonicalize(mappedExact);
                    if (!SharedGenericsInfo.NeedsInstantiatingArgument(canonicalCallee))
                        throw new CompileError("CSLLVM0004", $"internal error: '{exactCallee}', called from shared code, has no canonical form that takes a dictionary", null);
                    GetFunction(canonicalCallee);
                    instance.Entries[slot] = MethodDictionary(mappedExact, canonicalCallee);
                    continue;
                }
                var exact = SharedGenericsInfo.Instantiate((ITypeSymbol)canonical, instance.Arguments);
                IMethodSymbol? programTypeOfCaller = null;
                var noteProgramTypeOf = kind == SharedHandle.TypeOf
                    && (instance.Method is { } sharedMethod
                        ? (programTypeOfCaller = sharedMethod.ContainingType is { } owner && IsProgramType(owner) ? sharedMethod : null) is not null
                        : instance.Layout?.Type is { } ownerType && IsProgramType(ownerType) && !_speculativeInstances.Contains(ownerType));
                instance.Entries[slot] = SharedEntry(kind, exact, noteProgramTypeOf, programTypeOfCaller);
            }
            catch (CompileError error)
            {
                instance.Entries[slot] = LlvmContext.Null(Llvm.Ptr);
                if (!AllowUnsupported && error.Id != "CSLLVM0004"
                    && instance.Method is { } owner && !CoreLib.IsCoreLib(owner)
                    && (Il.OwnerOf(owner) is { IsCoreLib: false } || (Il.OwnerOf(owner) is null && IsProgramSourceMethod(owner))))
                {
                    if (error.Location is not { IsInSource: true } && owner.Locations.FirstOrDefault() is { IsInSource: true } at)
                        error = new CompileError(error.Id, error.Message, at);
                    _ilFailures.Add((owner, error));
                }
                else Errors.Add(error);
            }
            finally { _currentCaller = outerCaller; }
        }
        return true;
    }

    /// <summary>The handle exact code would have used for <paramref name="exact"/>: the same calls FunctionCodeGen makes for a known type.</summary>
    private LLVMValueRef SharedEntry(SharedHandle kind, ITypeSymbol exact, bool noteProgramTypeOf = false, IMethodSymbol? programTypeOfCaller = null)
    {
        // `new C<C<T>>()` in shared code: each exact instantiation's dictionary names a deeper one, and filling it would expand forever.
        // Exact code stops at the depth cutoff when the constructor is requested (CheckGenericDepth); shared code asks for the type
        // here, so the same cutoff and the same diagnostic apply here.
        if (GenericDepth(exact) - 1 > MaxGenericDepth)
        {
            if (kind == SharedHandle.Alloc && exact is INamedTypeSymbol allocated && allocated.InstanceConstructors.FirstOrDefault() is { } constructor)
                CheckGenericDepth(constructor);
            throw new CompileError("CSLLVM0001",
                $"not supported by csharpc yet: generic instantiations nested more than {MaxGenericDepth} levels deep (recursive generic expansion in '{exact.OriginalDefinition}')",
                exact.OriginalDefinition.Locations.FirstOrDefault()) { IsTypeLoad = IlcMode };
        }
        switch (kind)
        {
            case SharedHandle.Cast:
                // (a T[] can be cast to the interfaces arrays implement: IlCastClass / IsInstance request them for a known target)
                if (exact is INamedTypeSymbol { TypeKind: TypeKind.Interface } itf) RequestArrayInterface(itf);
                NoteTypeTestedClass(exact);
                NoteStructBoxed(exact);
                return FunctionCodeGen.MethodTableFor(this, exact, null!);
            case SharedHandle.CastOrNull:
                if (exact is INamedTypeSymbol { TypeKind: TypeKind.Interface } itf2) RequestArrayInterface(itf2);
                NoteTypeTestedClass(exact);
                try { return FunctionCodeGen.MethodTableFor(this, exact, null!); }
                catch (CompileError e) when (e.Id != "CSLLVM0004") { return LlvmContext.Null(Llvm.Ptr); }
            case SharedHandle.TypeOf:
                FunctionCodeGen.NoteTypeObject(this, exact);
                if (noteProgramTypeOf) NoteProgramTypeOf(exact, programTypeOfCaller);
                NoteStructBoxed(exact); // (typeof of a value type can make a box of it, as in unshared code)
                return TypeMethodTable(exact, null!);
            case SharedHandle.TypeTest:
                return TypeMethodTableForLookup(exact, null!);
            case SharedHandle.Array:
                return ArrayMethodTable(exact);
            case SharedHandle.EmptyArray:
                return EmptyArrayGlobal(exact);
            case SharedHandle.Interface:
                return InterfaceMethodTable((INamedTypeSymbol)exact);
            case SharedHandle.DelegateType:
                return DelegateMethodTable((INamedTypeSymbol)exact);
            case SharedHandle.TaskTable:
                return TaskTypeOf(exact) is { } taskType ? TaskMethodTable(taskType, observed: false) : ExternalGlobal("csrt_Task_MT");
            case SharedHandle.EqualsFn:
                return RefEqualsFunction(exact);
            case SharedHandle.DefaultComparer:
            {
                var mappedComparer = CoreLib.Map((INamedTypeSymbol)exact);
                var getter = mappedComparer.GetMembers("get_Default").OfType<IMethodSymbol>().First(m => m.IsStatic && m.Parameters.IsEmpty);
                return GetFunction(getter).Fn;
            }
            case SharedHandle.ClassInitDesc:
            case SharedHandle.ClassInitCompactDesc:
            {
                var exactNamed = (INamedTypeSymbol)exact;
                exactNamed = CoreLib.TryMap(exactNamed) ?? exactNamed;
                ForbidPreinit(exactNamed);
                var init = ClassInitFor(exactNamed)
                    ?? throw new CompileError("CSLLVM0004", $"internal error: shared generic code requested {kind} for '{exactNamed}', which has no class initializer", null);
                NoteClassInit(init.Type);
                return kind == SharedHandle.ClassInitCompactDesc ? ClassInitCompactDescriptor(init) : ClassInitDescriptor(init);
            }
            default:
                var layout = GetLayout((INamedTypeSymbol)exact);
                NoteConstructed(layout.MethodTable); // objects of it exist: its vtable slots can be dispatched
                return layout.MethodTable;
        }
    }

    private readonly Dictionary<ITypeSymbol, LLVMValueRef> _refEqualsFns = new(SymbolEqualityComparer.Default);
    private LLVMValueRef _defaultRefEqualsFn;

    /// <summary>
    /// i1 (ptr, ptr) equality helper for a reference type <paramref name="exact"/> (CoreIntrinsics.AreEqual in shared code):
    /// csrt_string_equals for string, a small cached wrapper for types implementing IEquatable&lt;T&gt;, and one shared
    /// object.Equals helper for every other reference type.
    /// </summary>
    private LLVMValueRef RefEqualsFunction(ITypeSymbol exact)
    {
        exact = CoreLib.Map(exact);
        if (exact.SpecialType == SpecialType.System_String)
            return Runtime("csrt_string_equals", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn;
        if (!exact.IsValueType)
        {
            var hasEquatable = Compilation.GetTypeByMetadataName("System.IEquatable`1") is { } eqDef
                && exact.AllInterfaces.Contains(eqDef.Construct(exact), SymbolEqualityComparer.Default)
                && exact.FindImplementationForInterfaceMember(eqDef.Construct(exact).GetMembers("Equals").OfType<IMethodSymbol>().First()) is IMethodSymbol impl
                && IsUserMethod(impl);
            if (!hasEquatable)
            {
                if (!_defaultRefEqualsFn.IsNull) return _defaultRefEqualsFn;
                var fnType = Llvm.FunctionType(Llvm.I1, Llvm.Ptr, Llvm.Ptr);
                var fn = Module.AddFunction("__csharpc_ref_equals", fnType);
                Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
                _defaultRefEqualsFn = fn;
                new FunctionCodeGen(this, null, new LoweredFunction(fn, fnType)).EmitRefEqualsHelper(Compilation.GetSpecialType(SpecialType.System_Object));
                return fn;
            }
        }
        if (_refEqualsFns.TryGetValue(exact, out var existing)) return existing;
        var eqType = Llvm.FunctionType(Llvm.I1, Llvm.Ptr, Llvm.Ptr);
        var eqFn = Module.AddFunction($"__csharpc_eq.{_refEqualsFns.Count}", eqType);
        Native.LLVMSetLinkage(eqFn, LLVMLinkage.Internal);
        _refEqualsFns[exact] = eqFn;
        new FunctionCodeGen(this, null, new LoweredFunction(eqFn, eqType)).EmitRefEqualsHelper(exact);
        return eqFn;
    }

    /// <summary>Did the canonical bodies of this exact class's canonical form ask for any handle?</summary>
    private bool HasDictionarySlots(ClassLayout exact) =>
        _sharedInstances.TryGetValue(exact.Type, out var instance) && instance.Dictionary.Slots.Count > 0;

    /// <summary>
    /// Constant array of handles for each slot of an exact instantiation of a shared generic class (0-based, deduplicated module-wide).
    /// Emitted with the method tables, once nothing is left to lower.
    /// </summary>
    private LLVMValueRef GenericDictionary(ClassLayout exact)
    {
        if (_genericDictionaries.TryGetValue(exact.Type, out var existing)) return existing;
        _sharedDictionariesEmitted = true;
        if (!_sharedInstances.TryGetValue(exact.Type, out var instance) || instance.Entries.Count == 0)
            return _genericDictionaries[exact.Type] = LlvmContext.Null(Llvm.Ptr);
        if (_pendingSharedFills.Count != 0 || instance.Entries.Count != instance.Dictionary.Slots.Count)
            throw new CompileError("CSLLVM0004", $"internal error: the generic dictionary of '{exact.Type}' is emitted before it is filled", null);
        return _genericDictionaries[exact.Type] = InternGenericDictionary(instance.Entries, Mangler.TypeSymbol(exact.Type, "GDICT"));
    }

    /// <summary>
    /// The end-of-module guard (ADR 0026: markers are never observable): no instruction or constant refers to the method table of a type
    /// that names a marker, and no global variable or type-name string does. A hit is an internal error, never a program that could show
    /// "__Canon0" to its user.
    /// </summary>
    private bool _depthExceededTypeLoadEnsured;

    private bool EnsureDepthExceededTypeLoadException()
    {
        if (_depthExceededSharedTargets.Count == 0 || _depthExceededTypeLoadEnsured) return false;
        _depthExceededTypeLoadEnsured = true;
        GetLayout(Compilation.GetTypeByMetadataName("System.TypeLoadException")!);
        return true;
    }

    private void EmitDepthExceededSharedGuards()
    {
        foreach (var canonical in _depthExceededSharedTargets)
        {
            if (!_functions.TryGetValue(canonical, out var old)) continue;
            var name = Native.TakeName(old.Fn);
            var linkage = Native.LLVMGetLinkage(old.Fn);
            var guard = Module.AddFunction(name + "$depthguard", old.Type);
            Native.LLVMSetLinkage(guard, linkage);
            Llvm.AddFunctionAttribute(guard, "uwtable", 2);
            Native.LLVMReplaceAllUsesWith(old.Fn, guard);
            OnFunctionReplaced(old.Fn, guard);
            var bodyName = name + "$depthbody";
            Native.LLVMSetValueName2(old.Fn, bodyName, (nuint)System.Text.Encoding.UTF8.GetByteCount(bodyName));
            Native.LLVMSetValueName2(guard, name, (nuint)System.Text.Encoding.UTF8.GetByteCount(name));
            var guardLowered = new LoweredFunction(guard, old.Type);
            _functions[canonical] = guardLowered;
            var count = (int)Native.LLVMCountParams(guard);
            if (count == 0) continue;
            var args = new LLVMValueRef[count];
            for (var i = 0; i < count; i++) args[i] = guard.Param((uint)i);
            var g = new FunctionCodeGen(this, null, guardLowered);
            g.EmitSynthetic(() =>
            {
                var throwBlock = g.NewBlock("depth.throw");
                var callBlock = g.NewBlock("depth.call");
                g.Builder.CondBr(g.Builder.ICmp(LLVMIntPredicate.EQ, args[count - 1], DepthExceededDictionarySentinel()), throwBlock, callBlock);
                g.Builder.PositionAtEnd(throwBlock);
                g.ThrowNewLibraryException(Compilation.GetTypeByMetadataName("System.TypeLoadException")!,
                    $"Could not load type '{canonical.OriginalDefinition}' (generic instantiations nested more than {MaxGenericDepth} levels deep).");
                g.Builder.PositionAtEnd(callBlock);
                var res = g.Builder.Call(old.Type, old.Fn, args);
                if (Native.LLVMGetReturnType(old.Type).IsVoid) g.Builder.RetVoid(); else g.Builder.Ret(res);
            });
        }
    }

    private void CheckSharedGenericLeaks()
    {
        if (!SharedGenerics) return;
        if (!_canonMethodTable.IsNull)
        {
            var users = new SortedSet<string>(StringComparer.Ordinal);
            // (through constant expressions and aggregates, up to the function or global that holds the use)
            void Collect(LLVMValueRef value, int depth)
            {
                for (var use = Native.LLVMGetFirstUse(value); use != 0; use = Native.LLVMGetNextUse(use))
                {
                    var user = Native.LLVMGetUser(use);
                    if (!Native.LLVMIsAInstruction(user).IsNull)
                        users.Add(Native.LLVMGetValueName(Native.LLVMGetBasicBlockParent(Native.LLVMGetInstructionParent(user))));
                    else if (!Native.LLVMIsAGlobalVariable(user).IsNull) users.Add("global " + Native.LLVMGetValueName(user));
                    else if (depth < 8) Collect(user, depth + 1);
                    else users.Add("(a constant)");
                }
            }
            Collect(_canonMethodTable, 0);
            if (users.Count > 0)
                throw new CompileError("CSLLVM0004", "internal error: shared generic code uses the method table of a canonical marker in "
                    + string.Join(", ", users.Take(8)) + (users.Count > 8 ? $" and {users.Count - 8} more" : ""), null);
            Native.LLVMDeleteGlobal(_canonMethodTable);
        }
        for (var global = Native.LLVMGetFirstGlobal(Module.Ref); !global.IsNull; global = Native.LLVMGetNextGlobal(global))
        {
            var globalName = Native.LLVMGetValueName(global);
            if (IsMarkerName(globalName))
                throw new CompileError("CSLLVM0004", $"internal error: the global '{globalName}' names a canonical marker", null);
            if (globalName.EndsWith("$GDICT.pending", StringComparison.Ordinal))
                throw new CompileError("CSLLVM0004", $"internal error: unresolved method generic dictionary '{globalName}'", null);
        }
        foreach (var key in _globals.Keys)
            if (key.StartsWith("c:", StringComparison.Ordinal) && IsMarkerName(key))
                throw new CompileError("CSLLVM0004", $"internal error: the type-name string '{key[2..]}' names a canonical marker", null);
    }

    private static bool IsMarkerName(string name)
    {
        for (var at = name.IndexOf("__Canon", StringComparison.Ordinal); at >= 0; at = name.IndexOf("__Canon", at + 1, StringComparison.Ordinal))
            if (at + 7 < name.Length && char.IsAsciiDigit(name[at + 7])) return true;
        return false;
    }
}
