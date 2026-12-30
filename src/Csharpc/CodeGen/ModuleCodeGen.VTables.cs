using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Vtable and interface-map pruning (rapid type analysis on dispatch slots).
///
/// A method table that referenced every virtual of its class would keep all of them alive: creating one
/// CultureInfo would drag in its calendars, CompareInfo, TextInfo, ... although a program formatting a
/// number only ever calls NumberFormat. So a slot is filled only when some emitted code dispatches
/// through it (VirtualCall / LoadVirtualFunction for class slots, InterfaceDispatch for interface
/// slots); the others point at csrt_pruned_virtual, which fails loudly rather than jumping to null.
/// Method-table initializers are therefore set at the very end, once the set of dispatched slots has
/// reached its fixed point (filling a slot can emit code that dispatches through further slots).
/// The three System.Object slots, and Exception.Message, are always kept: the runtime calls them.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private sealed class PendingMethodTable
    {
        public required ClassLayout Layout { get; init; }
        public required LLVMValueRef Global { get; init; }
        public List<(INamedTypeSymbol Interface, IReadOnlyList<IMethodSymbol> Members)> Interfaces { get; } = [];
        public HashSet<int> RequestedSlots { get; } = [];
        public HashSet<(int Interface, int Slot)> RequestedInterfaceSlots { get; } = [];
    }

    private sealed class PendingStructTable
    {
        public required StructLayout Layout { get; init; }
        public required LLVMValueRef Global { get; init; }
        public required ulong Size { get; init; }
        public List<(INamedTypeSymbol Interface, IReadOnlyList<IMethodSymbol> Members)> Interfaces { get; } = [];
        public bool Constructed { get; set; }
        public bool ObjectSlotsRequested { get; set; }
        public HashSet<(int Interface, int Slot)> RequestedInterfaceSlots { get; } = [];
    }

    private sealed class PendingDynamicImplTable
    {
        public required INamedTypeSymbol Type { get; init; }
        public required LLVMValueRef Global { get; init; }
        public required LLVMValueRef NameField { get; init; }
        public required uint NameFlag { get; init; }
        public List<(INamedTypeSymbol Interface, IReadOnlyList<IMethodSymbol> Members)> Interfaces { get; } = [];
        public HashSet<(int Interface, int Slot)> RequestedInterfaceSlots { get; } = [];
    }

    private const uint CsrtMtDynamicCastable = 1u << 21; // CSRT_MT_DYNAMIC_CASTABLE (src/runtime/csrt.h)
    private const uint CsrtMtRefBitmap = 1u << 24; // CSRT_MT_REF_BITMAP (src/runtime/csrt.h)

    private readonly List<PendingMethodTable> _pendingMethodTables = [];
    private readonly List<PendingStructTable> _pendingStructTables = [];
    private readonly List<PendingDynamicImplTable> _pendingDynamicImplTables = [];
    private readonly Dictionary<nint, PendingStructTable> _unconstructedStructTables = [];
    private readonly Dictionary<INamedTypeSymbol, Keyed<(PendingStructTable Table, int Interface)>> _structInterfaceEntries = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, Keyed<(PendingDynamicImplTable Table, int Interface)>> _dynamicImplEntries = new(SymbolEqualityComparer.Default);
    private readonly Queue<(PendingStructTable Table, int Slot, int Interface)> _structSlotRequests = new();
    private readonly Queue<(PendingDynamicImplTable Table, int Slot, int Interface)> _dynamicSlotRequests = new();
    private bool _dynamicCastableTriggered;
    // Per root: the instantiations of its declaring class dispatched through (VirtualDispatchKey); a null one is any.
    private readonly Dictionary<IMethodSymbol, HashSet<string?>> _dispatchedVirtuals = new(SymbolEqualityComparer.Default);
    // Per generic definition: the dispatched (slot, instantiation) pairs; a null instantiation is any (InterfaceDispatchKey).
    private readonly Dictionary<INamedTypeSymbol, HashSet<(int Slot, string? Instantiation)>> _dispatchedInterfaceSlots = new(SymbolEqualityComparer.Default);
    // Slots waiting for their root / interface member to be dispatched.
    private readonly Dictionary<IMethodSymbol, List<(PendingMethodTable Table, int Slot, string? Key)>> _slotsByRoot = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(ClassLayout Layout, INamedTypeSymbol Definition), string?> _virtualDispatchKeys = [];
    private readonly Dictionary<INamedTypeSymbol, InterfaceEntries> _interfaceEntries = new(SymbolEqualityComparer.Default);
    // Per generic definition: the dispatched slots, indexed like InterfaceEntries.
    private readonly Dictionary<INamedTypeSymbol, Keyed<int>> _dispatchedSlotsByKey = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, string?> _interfaceDispatchKeys = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, ImmutableArray<IMethodSymbol>> _interfaceSlots = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, IReadOnlyList<IMethodSymbol>> _interfaceSlotsList = new(SymbolEqualityComparer.Default);

    private uint _profKind;
    private LLVMValueRef _unlikelyTrueProf;
    private LLVMValueRef _unlikelyFalseProf;

    internal uint ProfMetadataKind => _profKind != 0 ? _profKind : _profKind = Native.LLVMGetMDKindIDInContext(Llvm.Ref, "prof", 4);

    internal LLVMValueRef BranchWeightsUnlikely(bool trueIsCold)
    {
        _ = ProfMetadataKind;
        ref var cached = ref (trueIsCold ? ref _unlikelyTrueProf : ref _unlikelyFalseProf);
        if (cached.IsNull)
        {
            var tag = Native.LLVMMDStringInContext2(Llvm.Ref, "branch_weights", 14);
            var wTrue = Native.LLVMValueAsMetadata(Llvm.ConstUInt(Llvm.I32, trueIsCold ? 1u : 2000u));
            var wFalse = Native.LLVMValueAsMetadata(Llvm.ConstUInt(Llvm.I32, trueIsCold ? 2000u : 1u));
            cached = Native.LLVMMetadataAsValue(Llvm.Ref, Native.LLVMMDNodeInContext2(Llvm.Ref, [tag, wTrue, wFalse], 3));
        }
        return cached;
    }

    internal LLVMValueRef BranchWeightsRatio(ulong trueWeight, ulong falseWeight)
    {
        _ = ProfMetadataKind;
        var max = Math.Max(trueWeight, falseWeight);
        if (max > uint.MaxValue)
        {
            var shift = 64 - System.Numerics.BitOperations.LeadingZeroCount(max) - 32;
            trueWeight >>= shift;
            falseWeight >>= shift;
        }
        var t = (uint)Math.Clamp(trueWeight, 1UL, uint.MaxValue);
        var f = (uint)Math.Clamp(falseWeight, 1UL, uint.MaxValue);
        var tag = Native.LLVMMDStringInContext2(Llvm.Ref, "branch_weights", 14);
        var wTrue = Native.LLVMValueAsMetadata(Llvm.ConstUInt(Llvm.I32, t));
        var wFalse = Native.LLVMValueAsMetadata(Llvm.ConstUInt(Llvm.I32, f));
        return Native.LLVMMetadataAsValue(Llvm.Ref, Native.LLVMMDNodeInContext2(Llvm.Ref, [tag, wTrue, wFalse], 3));
    }

    /// <summary>
    /// Items of one generic interface definition indexed by <see cref="InterfaceDispatchKey"/> (#93: programs have thousands of
    /// IEnumerable&lt;T&gt; method-table entries, and every new dispatch through one instantiation used to visit all of them, each
    /// recomputing its key). Each item keeps its insertion number, so the reachable ones are merged back in insertion order, the
    /// order the full scan enqueued them in, and the emitted module does not change.
    /// </summary>
    private sealed class Keyed<T>
    {
        public List<(long Order, T Item)> All { get; } = [];
        public List<(long Order, T Item)> AnyInstantiation { get; } = [];
        public Dictionary<string, List<(long Order, T Item)>> ByInstantiation { get; } = new(StringComparer.Ordinal);

        public void Add(long order, string? key, T item)
        {
            All.Add((order, item));
            if (key is null) AnyInstantiation.Add((order, item));
            else
            {
                if (!ByInstantiation.TryGetValue(key, out var list)) ByInstantiation[key] = list = [];
                list.Add((order, item));
            }
        }

        /// <summary>
        /// The items a key reaches (DispatchReaches), in insertion order: every item for no key, else the keyless ones and the
        /// key's own.
        /// </summary>
        public IEnumerable<T> Reached(string? key)
        {
            if (key is null) { foreach (var (_, item) in All) yield return item; yield break; }
            var any = AnyInstantiation;
            var own = ByInstantiation.TryGetValue(key, out var list) ? list : [];
            int i = 0, j = 0;
            while (i < any.Count || j < own.Count)
                yield return j >= own.Count || (i < any.Count && any[i].Order < own[j].Order) ? any[i++].Item : own[j++].Item;
        }
    }

    private sealed class InterfaceEntries
    {
        public Keyed<(PendingMethodTable Table, int Interface)> Entries { get; } = new();
    }

    private long _keyedOrder;
    // Slots to fill: (table, vtable slot, -1) or (table, interface member index, interface entry).
    private readonly Queue<(PendingMethodTable Table, int Slot, int Interface)> _slotRequests = new();
    private bool _methodTablesFinished;

    /// <summary>
    /// Emitted code dispatches through the vtable slot of <paramref name="root"/> (a SlotOf key) on a receiver whose static class is
    /// <paramref name="receiver"/>. Only the method tables deriving from the same instantiation of the root's class are reached
    /// (VirtualDispatchKey): classes have no variance, so a call through Iterator&lt;R0&gt;.MoveNext never runs an Iterator&lt;R1&gt;'s.
    /// NativeAOT conditions a slot's implementation on the use of the exact instantiated slot too (EETypeNode: VirtualMethodUse(decl),
    /// decl from the type's own instantiated slots). Keyed on the definition alone, one MoveNext call kept the slot of every select
    /// iterator pair Iterator&lt;T&gt;.Select's dispatchers construct (#613).
    /// </summary>
    internal void NoteVirtualDispatch(IMethodSymbol root, ClassLayout? receiver)
    {
        var key = receiver is null ? null : VirtualDispatchKey(receiver, root);
        if (!_dispatchedVirtuals.TryGetValue(root, out var keys)) _dispatchedVirtuals[root] = keys = [];
        if (keys.Contains(null) || !keys.Add(key)) return;
        CheckNotFinished();
        if (!_slotsByRoot.TryGetValue(root, out var slots)) return;
        List<(PendingMethodTable Table, int Slot, string? Key)> waiting = [];
        foreach (var entry in slots)
            if (DispatchReaches((0, key), entry.Key)) _slotRequests.Enqueue((entry.Table, entry.Slot, -1));
            else waiting.Add(entry);
        if (waiting.Count == 0) _slotsByRoot.Remove(root); else _slotsByRoot[root] = waiting;
    }

    /// <summary>
    /// The instantiation of <paramref name="root"/>'s declaring class that <paramref name="layout"/>'s class derives from, by run-time
    /// identity (.NET metadata names, which corelib shadows share), or null for any: a non-generic class, an open or canonical (shared generics)
    /// instantiation, or no such base (conservatively any).
    /// </summary>
    private readonly Dictionary<ITypeSymbol, string> _runtimeIdentities = new(ReferenceEqualityComparer.Instance);

    private string RuntimeIdentity(ITypeSymbol type)
    {
        if (_runtimeIdentities.TryGetValue(type, out var cached)) return cached;
        string result;
        switch (type)
        {
            case IDynamicTypeSymbol:
                result = "System.Object";
                break;
            case IArrayTypeSymbol a:
                result = a.Rank == 1
                    ? RuntimeIdentity(a.ElementType) + "[]"
                    : RuntimeIdentity(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]";
                break;
            case IPointerTypeSymbol p:
                result = RuntimeIdentity(p.PointedAtType) + "*";
                break;
            case INamedTypeSymbol n:
                var baseName = Mangler.MetadataName(n.OriginalDefinition);
                if (n.IsDefinition) result = baseName;
                else
                {
                    var sb = new System.Text.StringBuilder(baseName);
                    sb.Append('<');
                    var first = true;
                    AppendAllTypeArgIdentities(n, sb, ref first);
                    sb.Append('>');
                    result = sb.ToString();
                }
                break;
            default:
                result = "?";
                break;
        }
        return _runtimeIdentities[type] = result;
    }

    private void AppendAllTypeArgIdentities(INamedTypeSymbol type, System.Text.StringBuilder sb, ref bool first)
    {
        if (type.ContainingType is { } outer) AppendAllTypeArgIdentities(outer, sb, ref first);
        var args = type.TypeArguments;
        for (var i = 0; i < args.Length; i++)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(RuntimeIdentity(args[i]));
        }
    }

    private string? VirtualDispatchKey(ClassLayout layout, IMethodSymbol root)
    {
        var definition = root.ContainingType.OriginalDefinition;
        if (!TypeSubstitution.IsGenericContext(definition)) return null;
        if (_virtualDispatchKeys.TryGetValue((layout, definition), out var key)) return key;
        var name = Mangler.MetadataName(definition);
        for (var l = layout; l is not null; l = l.Base)
        {
            var type = l.Type;
            if (Mangler.MetadataName(type.OriginalDefinition) != name) continue;
            key = TypeSubstitution.IsOpen(type) || IsCanonDependent(type) || type.IsDefinition ? null : RuntimeIdentity(type);
            break;
        }
        return _virtualDispatchKeys[(layout, definition)] = key;
    }

    /// <summary>
    /// Which instantiations of a generic interface a dispatch through <paramref name="itf"/> can reach: only
    /// itself when every type parameter is invariant (ICollection&lt;T&gt;, IList&lt;T&gt;, IDictionary&lt;K, V&gt;: a call
    /// through ICollection&lt;int&gt; never runs a Dictionary's ICollection&lt;KeyValuePair&lt;K, V&gt;&gt;.CopyTo), else
    /// null, any of them (variance lets an IEnumerable&lt;object&gt; call use an IEnumerable&lt;string&gt; table; an
    /// open instantiation is conservatively any). Compared by .NET metadata name, which corelib shadows share.
    /// </summary>
    private string? InterfaceDispatchKey(INamedTypeSymbol itf)
    {
        if (_interfaceDispatchKeys.TryGetValue(itf, out var key)) return key;
        key = itf.IsGenericType && !TypeSubstitution.IsOpen(itf) && itf.OriginalDefinition.TypeParameters.All(p => p.Variance == VarianceKind.None)
            ? Mangler.MetadataName(itf) : null;
        return _interfaceDispatchKeys[itf] = key;
    }

    private static bool DispatchReaches((int Slot, string? Instantiation) dispatch, string? table) =>
        dispatch.Instantiation is null || table is null || dispatch.Instantiation == table;

    /// <summary>Emitted code dispatches through slot <paramref name="index"/> of <paramref name="itf"/>.</summary>
    internal void NoteInterfaceDispatch(INamedTypeSymbol itf, int index)
    {
        var definition = itf.OriginalDefinition;
        var dispatch = (index, InterfaceDispatchKey(itf));
        if (!_dispatchedInterfaceSlots.TryGetValue(definition, out var dispatched)) _dispatchedInterfaceSlots[definition] = dispatched = [];
        if (!dispatched.Add(dispatch)) return;
        CheckNotFinished();
        if (!_dispatchedSlotsByKey.TryGetValue(definition, out var slots)) _dispatchedSlotsByKey[definition] = slots = new Keyed<int>();
        slots.Add(_keyedOrder++, dispatch.Item2, index);
        if (_interfaceEntries.TryGetValue(definition, out var entries))
            foreach (var (table, entry) in entries.Entries.Reached(dispatch.Item2)) _slotRequests.Enqueue((table, index, entry));
        if (_structInterfaceEntries.TryGetValue(definition, out var structEntries))
            foreach (var (table, entry) in structEntries.Reached(dispatch.Item2)) _structSlotRequests.Enqueue((table, index, entry));
        if (_dynamicImplEntries.TryGetValue(definition, out var dynEntries))
            foreach (var (table, entry) in dynEntries.Reached(dispatch.Item2)) _dynamicSlotRequests.Enqueue((table, index, entry));
        NoteBuiltinInterfaceDispatch(definition, dispatch);
    }

    internal void NoteDynamicCastableUsed()
    {
        if (_dynamicCastableTriggered) return;
        _dynamicCastableTriggered = true;
        Runtime("csrt_dic_enable", Llvm.Void);
    }

    private void AddPendingDynamicImplTable(INamedTypeSymbol implItf, LLVMValueRef global, LLVMValueRef nameField, uint nameFlag)
    {
        var table = new PendingDynamicImplTable { Type = implItf, Global = global, NameField = nameField, NameFlag = nameFlag };
        foreach (var subItf in DerivedFirstInterfaces(implItf, includeSelf: true))
        {
            MapInterfaceMethodTable(subItf);
            table.Interfaces.Add((subItf, InterfaceSlots(subItf)));
        }
        _pendingDynamicImplTables.Add(table);
        for (var j = 0; j < table.Interfaces.Count; j++)
        {
            var definition = table.Interfaces[j].Interface.OriginalDefinition;
            if (!_dynamicImplEntries.TryGetValue(definition, out var entries))
                _dynamicImplEntries[definition] = entries = new Keyed<(PendingDynamicImplTable, int)>();
            var key = InterfaceDispatchKey(table.Interfaces[j].Interface);
            entries.Add(_keyedOrder++, key, (table, j));
            if (_dispatchedSlotsByKey.TryGetValue(definition, out var slots))
                foreach (var slot in slots.Reached(key)) _dynamicSlotRequests.Enqueue((table, slot, j));
        }
    }

    private void CheckNotFinished()
    {
        if (_methodTablesFinished) throw new InvalidOperationException("virtual dispatch emitted after the method tables were finished");
    }

    // Rapid type analysis proper: only a class something allocates can be a receiver, so the slots of a
    // method table nothing allocates (abstract classes, bases, classes only named in casts, signatures or
    // typeof) stay pruned, and generic virtual dispatchers get no case for it. A visitor base class with
    // 30 subclasses, of which the program creates two, no longer keeps the other 28's overrides.
    // A table waits here (keyed on its global) until NoteConstructed sees an allocation with it. One that
    // never is gets instance size 0 too, which csrt's GetUninitializedObject reports as "no instances"
    // (a type known only at run time; `GetUninitializedObject(typeof(C))` constructs C).
    private readonly Dictionary<nint, PendingMethodTable> _unconstructedTables = [];
    private readonly HashSet<nint> _constructedMethodTables = [];

    /// <summary>
    /// Generated code allocates an object with this method table (csrt_alloc). Other method tables
    /// (csrt's, arrays', boxes') are ignored.
    /// </summary>
    internal void NoteConstructed(LLVMValueRef methodTable)
    {
        if (!_canonMethodTable.IsNull && methodTable.Handle == _canonMethodTable.Handle)
            throw new CompileError("CSLLVM0004", "internal error: an object of a canonical form would be constructed (shared generic code must allocate the exact class)", null);
        ForceRuntimeHandle(methodTable);
        if (!_constructedMethodTables.Add(methodTable.Handle)) return;
        if (_unconstructedTables.Remove(methodTable.Handle, out var table))
        {
            if (s_whyLowered is not null) Console.Error.WriteLine($"constructed {table.Layout.Type.ToDisplayString()} by {_currentCaller?.ToDisplayString()}");
            RegisterMethodTableSlots(table);
        }
        if (_unconstructedStructTables.Remove(methodTable.Handle, out var structTable))
        {
            if (s_whyLowered is not null) Console.Error.WriteLine($"boxed {structTable.Layout.Type.ToDisplayString()} by {_currentCaller?.ToDisplayString()}");
            RegisterStructTableSlots(structTable);
        }
    }

    /// <summary>Can an object with this class layout's method table exist at run time (as far as lowering has seen)?</summary>
    internal bool IsConstructed(ClassLayout layout) =>
        !layout.MethodTable.IsNull && _constructedMethodTables.Contains(layout.MethodTable.Handle);

    // Instance-method RTA: a null-checked call (callvirt or devirtualized callvirt) on a class receiver can run
    // only if the exact receiver class (for sealed/exact calls) or some class deriving from the receiver's static
    // type is constructed. Until NoteConstructed sees one, the callee's LLVM declaration exists so callers emit
    // direct calls, but its body is not lowered; if no matching class is ever constructed, FinishDeferredInstanceBodies
    // fills it with csrt_pruned_virtual + unreachable (same as pruned vtable slots).
    private readonly HashSet<INamedTypeSymbol> _constructedExactClasses = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _constructedSubtreeClasses = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<IMethodSymbol>> _gatedExactMethods = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<IMethodSymbol>> _gatedSubtreeMethods = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _deferredInstanceBodies = new(SymbolEqualityComparer.Default);

    internal LoweredFunction GetFunctionGated(IMethodSymbol method, INamedTypeSymbol gateType, bool exactOnly)
    {
        if (_methodTablesFinished || IsPInvoke(method) || IsNestedFunction(method)) return GetFunction(method);
        var gate = TypeSubstitution.EraseTupleNames(CoreLib.TryMap(gateType) ?? gateType, Compilation);
        if (!TypeSubstitution.IsGenericContext(gate)) gate = gate.OriginalDefinition;
        if (exactOnly ? _constructedExactClasses.Contains(gate) : _constructedSubtreeClasses.Contains(gate))
            return GetFunction(method);
        if (gate is not { TypeKind: TypeKind.Class, IsStatic: false, SpecialType: SpecialType.None, IsAnonymousType: false, IsUnboundGenericType: false }
            || CoreLib.IsCoreLib(gate) || !IsUserType(gate) || IsLibraryException(gate)
            || IsRuntimeCancellationSource(gate) || IsRuntimeTaskSource(gate) || IsRuntimeWaitHandleBase(gate)
            || IsCanonDependent(gate) || TypeSubstitution.IsOpen(gate))
            return GetFunction(method);

        var original = method;
        method = CoreLib.Map(method);
        if (IsExtensionImplementation(method)) method = ExtensionMemberFor(method);
        var generic = TypeSubstitution.IsGenericContext(method);
        if (!generic) method = method.OriginalDefinition;
        if (method.PartialDefinitionPart is { } partialDefinition) method = partialDefinition;

        if (method.IsStatic || method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet)
            || !(generic || IsIlMethod(method)) || CoreLib.IsCoreLib(method) || !IsUserMethod(method) || method.IsAbstract || IsExternal(method)
            || method.ContainingType.IsAnonymousType
            || (generic && (TypeSubstitution.IsOpen(method) || IsCanonDependentMethod(method) || CheckGenericDepth(method)
                || (SharedGenerics && SharedGenericsInfo.ShareAs(method) is not null))))
            return GetFunction(original);

        if (_functions.TryGetValue(method, out var existing))
        {
            if (_deferredInstanceBodies.Contains(method)) RegisterGatedMethod(gate, exactOnly, method);
            return existing;
        }

        if (s_whyLowered is not null) _loweredBy[method] = (_currentCaller, _whyContext ?? "gated");
        var lowered = DeclareMethodFunction(method);
        _functions[method] = lowered;
        _functionsByRef[original] = (method, lowered);
        _deferredInstanceBodies.Add(method);
        RegisterGatedMethod(gate, exactOnly, method);
        return lowered;
    }

    private void RegisterGatedMethod(INamedTypeSymbol gate, bool exactOnly, IMethodSymbol method)
    {
        var map = exactOnly ? _gatedExactMethods : _gatedSubtreeMethods;
        if (!map.TryGetValue(gate, out var list)) map[gate] = list = [];
        list.Add(method);
    }

    internal void NoteClassConstructedForGatedMethods(ClassLayout layout)
    {
        if (_constructedExactClasses.Add(layout.Type))
        {
            if (_gatedExactMethods.Remove(layout.Type, out var exactList))
                foreach (var m in exactList) TriggerDeferredInstanceBody(m);
            TriggerBranchGate(BranchGateKind.ExactConstructed, layout.Type);
            TriggerBranchGate(BranchGateKind.ReflectionVisible, layout.Type);
        }
        for (var cur = layout; cur is not null; cur = cur.Base)
        {
            if (cur.Type.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) break;
            if (!_constructedSubtreeClasses.Add(cur.Type)) break;
            if (_gatedSubtreeMethods.Remove(cur.Type, out var subList))
                foreach (var m in subList) TriggerDeferredInstanceBody(m);
            TriggerBranchGate(BranchGateKind.SubtreeConstructed, cur.Type);
        }
    }

    private void TriggerDeferredInstanceBody(IMethodSymbol method)
    {
        if (!_deferredInstanceBodies.Remove(method)) return;
        var generic = TypeSubstitution.IsGenericContext(method);
        if (generic) NoteDynamicallyAccessedInstantiation(method);
        TrackMethodSpeculation(method);
        NoteReflectionDataAllMethod(method);
        if (method.MethodKind != MethodKind.StaticConstructor && !_speculativeGenericMethods.Contains(method))
            NoteNonSpeculativeTypeInstance(method.ContainingType);
        NoteReference(method, virtualCall: false);
        _pendingInstantiations.Enqueue(method);
        if (!IsIlMethod(method) && method.ContainingType.TypeKind != TypeKind.Delegate) PrefetchCfg(method);
    }

    private void FinishDeferredInstanceBodies()
    {
        if (_deferredInstanceBodies.Count == 0) return;
        var pruned = Runtime("csrt_pruned_virtual", Llvm.Void);
        using var b = new IrBuilder(Llvm);
        foreach (var method in _deferredInstanceBodies)
        {
            if (!_functions.TryGetValue(method, out var lowered) || Native.LLVMIsDeclaration(lowered.Fn) == 0) continue;
            b.PositionAtEnd(b.AppendBlock(lowered.Fn, "entry"));
            b.Call(pruned.Type, pruned.Fn, []);
            b.Unreachable();
        }
        _deferredInstanceBodies.Clear();
        _gatedExactMethods.Clear();
        _gatedSubtreeMethods.Clear();
    }

    /// <summary>Registers a struct method table: its slots and interface maps stay pruned until the struct is boxed.</summary>
    private void AddPendingStructTable(PendingStructTable table)
    {
        if (_methodTablesFinished)
        {
            FinalizeStructTable(table, Runtime("csrt_pruned_virtual", Llvm.Void).Fn);
            return;
        }
        _pendingStructTables.Add(table);
        if (_constructedMethodTables.Contains(table.Global.Handle)) RegisterStructTableSlots(table);
        else _unconstructedStructTables[table.Global.Handle] = table;
    }

    private void RegisterStructTableSlots(PendingStructTable table)
    {
        CheckNotFinished();
        table.Constructed = true;
        NoteLiveInstanceStruct(table.Layout.Type);
        _structSlotRequests.Enqueue((table, -1, -1));
        if (table.Layout.Type.IsRefLikeType) return;
        for (var j = 0; j < table.Interfaces.Count; j++)
        {
            var definition = table.Interfaces[j].Interface.OriginalDefinition;
            if (!_structInterfaceEntries.TryGetValue(definition, out var entries))
                _structInterfaceEntries[definition] = entries = new Keyed<(PendingStructTable, int)>();
            var key = InterfaceDispatchKey(table.Interfaces[j].Interface);
            entries.Add(_keyedOrder++, key, (table, j));
            if (_dispatchedSlotsByKey.TryGetValue(definition, out var slots))
                foreach (var slot in slots.Reached(key)) _structSlotRequests.Enqueue((table, slot, j));
        }
    }

    private readonly Dictionary<LLVMValueRef[], LLVMValueRef> _dedupSlotTables = new(HandleSequenceComparer.Instance);
    private readonly Dictionary<LLVMValueRef[], LLVMValueRef> _dedupInterfaceMaps = new(HandleSequenceComparer.Instance);
    private LLVMValueRef _sharedPrunedItbl;
    private int _sharedPrunedItblLen;
    private LLVMValueRef _emptySlotTable;

    private LLVMValueRef EmptySlotTable()
    {
        // exact_interface_slots / variant_interface_slots return entry->slots and callers treat NULL as
        // "not implemented", so 0-slot interfaces and unconstructed classes/structs need a non-null sentinel.
        if (!_sharedPrunedItbl.IsNull) return _sharedPrunedItbl;
        if (_emptySlotTable.IsNull)
        {
            var init = LlvmContext.ConstArray(Llvm.I8, [Llvm.ConstInt(Llvm.I8, 0)]);
            _emptySlotTable = Module.AddGlobal("csharpc.itbl.empty", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(_emptySlotTable, 2);
        }
        return _emptySlotTable;
    }

    internal LLVMValueRef InternSlotTable(LLVMValueRef[] slots, LLVMValueRef pruned, string name)
    {
        if (slots.Length == 0) return EmptySlotTable();
        if (!_sharedPrunedItbl.IsNull && slots.Length <= _sharedPrunedItblLen)
        {
            var allPruned = true;
            for (var i = 0; i < slots.Length; i++)
                if (slots[i].Handle != pruned.Handle) { allPruned = false; break; }
            if (allPruned) return _sharedPrunedItbl;
        }
        if (_dedupSlotTables.TryGetValue(slots, out var existing)) return existing;
        var init = LlvmContext.ConstArray(Llvm.Ptr, slots);
        var global = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(global, 2);
        return _dedupSlotTables[slots] = global;
    }

    internal LLVMValueRef InternInterfaceMap((LLVMValueRef InterfaceMt, LLVMValueRef SlotTable)[] entries, string name)
    {
        if (entries.Length == 0) return LlvmContext.Null(Llvm.Ptr);
        var key = new LLVMValueRef[entries.Length * 2];
        for (var i = 0; i < entries.Length; i++)
        {
            key[i * 2] = entries[i].InterfaceMt;
            key[i * 2 + 1] = entries[i].SlotTable;
        }
        if (_dedupInterfaceMaps.TryGetValue(key, out var existing)) return existing;
        var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr);
        var constEntries = new LLVMValueRef[entries.Length];
        for (var i = 0; i < entries.Length; i++)
            constEntries[i] = LlvmContext.ConstNamedStruct(entryType, entries[i].InterfaceMt, entries[i].SlotTable);
        var init = LlvmContext.ConstArray(entryType, constEntries);
        var global = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(global, 2);
        return _dedupInterfaceMaps[key] = global;
    }

    private void FinalizeStructTable(PendingStructTable table, LLVMValueRef pruned)
    {
        var layout = table.Layout;
        LLVMValueRef[] entries = table.Constructed ? EmitStructObjectSlots(layout) : [pruned, pruned, pruned];
        LLVMValueRef map;
        var count = table.Interfaces.Count;
        if (count == 0)
        {
            map = LlvmContext.Null(Llvm.Ptr);
        }
        else
        {
            var mapEntries = new (LLVMValueRef InterfaceMt, LLVMValueRef SlotTable)[count];
            for (var j = 0; j < count; j++)
            {
                var (itf, members) = table.Interfaces[j];
                LLVMValueRef slotTable;
                if (!table.Constructed || layout.Type.IsRefLikeType || members.Count == 0)
                {
                    // Unboxed structs and 0-slot interfaces keep a non-null sentinel slot table so
                    // exact_interface_slots / variant_interface_slots still report the interface as implemented.
                    slotTable = EmptySlotTable();
                }
                else
                {
                    var slots = members.Select((member, index) =>
                        table.RequestedInterfaceSlots.Contains((j, index)) ? StructInterfaceSlotFunction(layout.Type, member) : pruned).ToArray();
                    slotTable = InternSlotTable(slots, pruned, Mangler.TypeSymbol(layout.Type, "ITBL" + j));
                }
                mapEntries[j] = (MapInterfaceMethodTable(itf), slotTable);
            }
            map = InternInterfaceMap(mapEntries, Mangler.TypeSymbol(layout.Type, "IMAP"));
        }
        var (structMtName, structMtNameFlag) = MtNameField(Mangler.MetadataName(layout.Type));
        var structNoRefsFlag = TypeHasNoReferences(layout.Type) && !LlvmTypeContainsPointer(layout.LlvmType) ? 8u /* CSRT_MT_NO_REFERENCES */ : 0u;
        uint structRefBitmap = 0;
        var structRefBitmapFlag = structNoRefsFlag == 0 && table.Constructed && TryComputeStructRefBitmap(layout, out structRefBitmap)
            ? CsrtMtRefBitmap : 0u;
        var mtInit = Llvm.ConstStruct(
            ExternalGlobal("csrt_Object_MT"),
            structMtName,
            Llvm.ConstInt(Llvm.I32, table.Constructed ? (long)table.Size : 0),
            Llvm.ConstUInt(Llvm.I32, 64u /* CSRT_MT_VALUE_TYPE */ | structNoRefsFlag | structRefBitmapFlag | structMtNameFlag),
            map, Llvm.ConstInt(Llvm.I32, count), Llvm.ConstUInt(Llvm.I32, structRefBitmap),
            LlvmContext.ConstArray(Llvm.Ptr, entries));
        Native.LLVMSetInitializer(table.Global, mtInit);
        if (!table.Constructed && entries.Length > 0)
            _shrinkMethodTables.Add((table.Global, 0));
    }

    internal void NoteStructBoxed(ITypeSymbol type)
    {
        if (TypeMapper.IsNullable(type)) type = TypeMapper.NullableUnderlying(type);
        var mapped = type is INamedTypeSymbol nt ? CoreLib.TryMap(nt) ?? nt : type;
        if (mapped is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false } s
            && !s.IsUnboundGenericType && !TypeSubstitution.IsOpen(s) && !IsCanonDependent(s)
            && !s.IsTupleType && !TypeMapper.IsNullable(s) && !TypeMapper.IsSpan(s) && !TypeMapper.IsMemory(s)
            && (IsUserType(s) || IsPointerLibraryStruct(s)))
            NoteConstructed(StructMethodTable(s));
    }

    private static readonly string[] s_objectSlotDefaults = ["csrt_object_to_string_default", "csrt_object_equals_default", "csrt_object_get_hash_code_default"];

    /// <summary>Registers a class method table: its slots are filled as dispatches through them appear, once it is constructed.</summary>
    private void AddPendingMethodTable(PendingMethodTable table)
    {
        if (_methodTablesFinished)
        {
            FinalizeMethodTable(table, Runtime("csrt_pruned_virtual", Llvm.Void).Fn);
            return;
        }
        _pendingMethodTables.Add(table);
        if (_constructedMethodTables.Contains(table.Global.Handle)) RegisterMethodTableSlots(table);
        else _unconstructedTables[table.Global.Handle] = table;
    }

    private void FinalizeMethodTable(PendingMethodTable table, LLVMValueRef pruned)
    {
        var layout = table.Layout;
        var constructed = IsConstructed(layout);
        // An abstract override (`public abstract override string ToString()`) leaves its slot without a body.
        var slots = layout.VTable.Select((m, i) => m is not null
            ? table.RequestedSlots.Contains(i) && !m.IsAbstract ? SlotFunction(m) : pruned
            : layout.RuntimeSlots.TryGetValue(i, out var runtimeSlot)
                ? RuntimeSlotFunction(runtimeSlot)
            : i < ClassLayout.ObjectSlotCount
                ? RuntimeSlotFunction(s_objectSlotDefaults[i])
            : constructed && DictionaryForSlot(layout, i) is { } dictionary
                ? dictionary
                : LlvmContext.Null(Llvm.Ptr)).ToArray();

        LLVMValueRef map;
        if (table.Interfaces.Count == 0)
        {
            map = LlvmContext.Null(Llvm.Ptr);
        }
        else
        {
            var mapEntries = new (LLVMValueRef InterfaceMt, LLVMValueRef SlotTable)[table.Interfaces.Count];
            for (var j = 0; j < table.Interfaces.Count; j++)
            {
                var (itf, members) = table.Interfaces[j];
                LLVMValueRef slotTable;
                if (!constructed || members.Count == 0)
                {
                    // Unconstructed classes and 0-slot interfaces keep a non-null sentinel slot table so
                    // exact_interface_slots / variant_interface_slots still report the interface as implemented.
                    slotTable = EmptySlotTable();
                }
                else
                {
                    var implementations = members.Select((member, index) => table.RequestedInterfaceSlots.Contains((j, index))
                        ? ImplementationFor(layout, member) : pruned).ToArray();
                    slotTable = InternSlotTable(implementations, pruned, Mangler.TypeSymbol(layout.Type, "ITBL" + j));
                }
                mapEntries[j] = (MapInterfaceMethodTable(itf), slotTable);
            }
            map = InternInterfaceMap(mapEntries, Mangler.TypeSymbol(layout.Type, "IMAP"));
        }

        var baseMt = layout.Base?.MethodTable ?? ExternalGlobal("csrt_Object_MT");
        var (classMtName, classMtNameFlag) = MtNameField(Mangler.MetadataName(layout.Type));
        var classNoRefsFlag = ClassHasNoReferences(layout) ? 8u /* CSRT_MT_NO_REFERENCES */ : 0u;
        uint classRefBitmap = 0;
        var classRefBitmapFlag = classNoRefsFlag == 0 && constructed && TryComputeClassRefBitmap(layout, out classRefBitmap)
            ? CsrtMtRefBitmap : 0u;
        var classDynFlag = ImplementsDynamicInterfaceCastable(layout.Type) ? CsrtMtDynamicCastable : 0u;
        Native.LLVMSetInitializer(table.Global, Llvm.ConstStruct(
            baseMt,
            classMtName,
            Llvm.ConstInt(Llvm.I32, constructed ? (long)layout.InstanceSize : 0),
            Llvm.ConstUInt(Llvm.I32, (uint)((layout.Type.IsAbstract ? 1 : 0) | (IsTrackedReference(layout) ? CsrtMtTrackedReference : 0)) | classNoRefsFlag | classRefBitmapFlag | classMtNameFlag | classDynFlag),
            map,
            Llvm.ConstInt(Llvm.I32, table.Interfaces.Count),
            Llvm.ConstUInt(Llvm.I32, classRefBitmap),
            LlvmContext.ConstArray(Llvm.Ptr, slots)));

        var trimmedSlots = 0;
        if (constructed)
        {
            var lastUsed = ClassLayout.ObjectSlotCount;
            var nullHandle = LlvmContext.Null(Llvm.Ptr).Handle;
            for (var i = slots.Length - 1; i >= ClassLayout.ObjectSlotCount; i--)
                if (slots[i].Handle != pruned.Handle && slots[i].Handle != nullHandle) { lastUsed = i + 1; break; }
            trimmedSlots = Math.Min(lastUsed, slots.Length);
        }
        if (trimmedSlots < slots.Length)
            _shrinkMethodTables.Add((table.Global, trimmedSlots));
    }

    private void RegisterMethodTableSlots(PendingMethodTable table)
    {
        CheckNotFinished();
        var layout = table.Layout;
        NoteLiveInstanceClass(layout);
        if (ImplementsDynamicInterfaceCastable(layout.Type)) NoteDynamicCastableUsed();
        var runtimeBase = LibraryBaseOf(layout);
        var keepMessage = runtimeBase is not null && IsLibraryException(runtimeBase);
        // Classes deriving from CancellationTokenSource: csrt calls Dispose(bool) (CancellationTokenSource.Dispose()).
        // Classes deriving from WaitHandle: csrt calls Dispose(bool) too (WaitHandle.Dispose(), csrt_wait_handle_dispose).
        var keepDispose = runtimeBase is not null && (IsRuntimeCancellationSource(runtimeBase) || IsRuntimeWaitHandleBase(runtimeBase));
        Dictionary<int, List<IMethodSymbol>>? rootsBySlot = null;
        if (layout.SlotOf.Count > 0)
        {
            rootsBySlot = [];
            foreach (var kv in layout.SlotOf)
            {
                if (!rootsBySlot.TryGetValue(kv.Value, out var list)) rootsBySlot[kv.Value] = list = [];
                list.Add(kv.Key);
            }
        }
        for (var i = 0; i < layout.VTable.Count; i++)
        {
            if (layout.VTable[i] is null) continue;
            // The runtime calls the System.Object slots (and Exception.Message) itself.
            if (i < ClassLayout.ObjectSlotCount || ((i is ExceptionMessageSlot or ExceptionStackTraceSlot) && keepMessage) || (i == CancellationDisposeBoolSlot && keepDispose))
            { _slotRequests.Enqueue((table, i, -1)); continue; }
            if (rootsBySlot is null || !rootsBySlot.TryGetValue(i, out var roots)) continue;
            foreach (var root in roots)
            {
                var key = VirtualDispatchKey(layout, root);
                if (_dispatchedVirtuals.TryGetValue(root, out var keys)
                    && (key is null ? keys.Count > 0 : (keys.Contains(null) || keys.Contains(key))))
                { _slotRequests.Enqueue((table, i, -1)); break; }
                if (!_slotsByRoot.TryGetValue(root, out var waiting)) _slotsByRoot[root] = waiting = [];
                waiting.Add((table, i, key));
            }
        }
        for (var j = 0; j < table.Interfaces.Count; j++)
        {
            var definition = table.Interfaces[j].Interface.OriginalDefinition;
            if (!_interfaceEntries.TryGetValue(definition, out var entries)) _interfaceEntries[definition] = entries = new InterfaceEntries();
            var key = InterfaceDispatchKey(table.Interfaces[j].Interface);
            entries.Entries.Add(_keyedOrder++, key, (table, j));
            if (_dispatchedSlotsByKey.TryGetValue(definition, out var slots))
                foreach (var slot in slots.Reached(key)) _slotRequests.Enqueue((table, slot, j));
        }
    }

    /// <summary>The csrt-implemented class a class derives from (a library exception, CancellationTokenSource), or null.</summary>
    private static INamedTypeSymbol? LibraryBaseOf(ClassLayout layout)
    {
        for (var l = layout; l is not null; l = l.Base)
            if (l.IsLibrary) return l.Type;
        return null;
    }

    /// <summary>
    /// Declares the implementations of newly dispatched slots (queueing their bodies); true when anything
    /// was requested, so the worklists must be drained again.
    /// </summary>
    private bool RequestDispatchedSlots()
    {
        var requested = false;
        while (true)
        {
            var round = RequestDispatchedBuiltinSlots();
            while (_slotRequests.TryDequeue(out var request))
            {
                var (table, slot, entry) = request;
                if (s_whyLowered is not null)
                    _whyContext = $"slot of {table.Layout.Type.ToDisplayString()}" + (entry < 0 ? "" : $" for {table.Interfaces[entry].Interface.ToDisplayString()}");
                // One slot that can't be declared (a library method whose signature mentions an unsupported
                // type) is that slot's error, not the end of code generation for every other method.
                try
                {
                    if (entry < 0)
                    {
                        if (table.RequestedSlots.Add(slot) && table.Layout.VTable[slot] is { IsAbstract: false } implementation)
                        { SlotFunction(implementation); round = true; }
                    }
                    else if (slot < table.Interfaces[entry].Members.Count && table.RequestedInterfaceSlots.Add((entry, slot)))
                    {
                        ImplementationFor(table.Layout, table.Interfaces[entry].Members[slot]);
                        round = true;
                    }
                }
                catch (CompileError error) { Errors.Add(error); }
                _whyContext = null;
            }
            while (_structSlotRequests.TryDequeue(out var sreq))
            {
                var (table, slot, entry) = sreq;
                if (s_whyLowered is not null)
                    _whyContext = $"struct slot of {table.Layout.Type.ToDisplayString()}" + (entry < 0 ? "" : $" for {table.Interfaces[entry].Interface.ToDisplayString()}");
                try
                {
                    if (entry < 0)
                    {
                        if (!table.ObjectSlotsRequested)
                        {
                            table.ObjectSlotsRequested = true;
                            EmitStructObjectSlots(table.Layout);
                            round = true;
                        }
                    }
                    else if (slot < table.Interfaces[entry].Members.Count && table.RequestedInterfaceSlots.Add((entry, slot)))
                    {
                        if (!StructInterfaceSlotFunction(table.Layout.Type, table.Interfaces[entry].Members[slot]).IsNull)
                            round = true;
                    }
                }
                catch (CompileError error) { Errors.Add(error); }
                _whyContext = null;
            }
            while (_dynamicSlotRequests.TryDequeue(out var dreq))
            {
                var (table, slot, entry) = dreq;
                if (s_whyLowered is not null)
                    _whyContext = $"dynamic impl slot of {table.Type.ToDisplayString()} for {table.Interfaces[entry].Interface.ToDisplayString()}";
                try
                {
                    if (slot < table.Interfaces[entry].Members.Count && table.RequestedInterfaceSlots.Add((entry, slot)))
                    {
                        DynamicImplImplementationFor(table.Type, table.Interfaces[entry].Members[slot]);
                        round = true;
                    }
                }
                catch (CompileError error) { Errors.Add(error); }
                _whyContext = null;
            }
            if (FinishVariantInterfaces()) round = true;
            if (!round) break;
            requested = true;
        }
        return requested;
    }

    /// <summary>Sets every class method table's initializer, with the slots nothing dispatches through pruned.</summary>
    private void FinishMethodTables()
    {
        while (FinishVariantInterfaces()) DrainWorklists();
        if (RequestDispatchedSlots()) throw new InvalidOperationException("method tables finished before the dispatch fixed point");
        _methodTablesFinished = true;
        EmitVariantInterfaceTables();
        FinishBuiltinSlotTables();
        EmitInterfaceCallStubs();
        EmitVirtualCallStubs();
        var pruned = Runtime("csrt_pruned_virtual", Llvm.Void).Fn;
        var maxPrunedItbl = 0;
        foreach (var table in _pendingMethodTables)
        {
            if (!IsConstructed(table.Layout)) continue;
            for (var j = 0; j < table.Interfaces.Count; j++)
            {
                var count = table.Interfaces[j].Members.Count;
                if (count > maxPrunedItbl && !HasRequestedSlot(table.RequestedInterfaceSlots, j, count))
                    maxPrunedItbl = count;
            }
        }
        foreach (var structTable in _pendingStructTables)
        {
            if (!structTable.Constructed || structTable.Layout.Type.IsRefLikeType) continue;
            for (var j = 0; j < structTable.Interfaces.Count; j++)
            {
                var count = structTable.Interfaces[j].Members.Count;
                if (count > maxPrunedItbl && !HasRequestedSlot(structTable.RequestedInterfaceSlots, j, count))
                    maxPrunedItbl = count;
            }
        }
        foreach (var dtable in _pendingDynamicImplTables)
        {
            for (var j = 0; j < dtable.Interfaces.Count; j++)
            {
                var count = dtable.Interfaces[j].Members.Count;
                if (count > maxPrunedItbl && !HasRequestedSlot(dtable.RequestedInterfaceSlots, j, count))
                    maxPrunedItbl = count;
            }
        }
        if (maxPrunedItbl > 0)
        {
            var prunedSlots = new LLVMValueRef[maxPrunedItbl];
            Array.Fill(prunedSlots, pruned);
            var prunedInit = LlvmContext.ConstArray(Llvm.Ptr, prunedSlots);
            _sharedPrunedItbl = Module.AddGlobal("csharpc.itbl.pruned", Native.LLVMTypeOf(prunedInit), prunedInit, constant: true, linkage: LLVMLinkage.Private);
            Native.LLVMSetUnnamedAddress(_sharedPrunedItbl, 2);
            _sharedPrunedItblLen = maxPrunedItbl;
        }
        static bool HasRequestedSlot(HashSet<(int Interface, int Slot)> requested, int itfIndex, int memberCount)
        {
            if (requested.Count == 0) return false;
            for (var k = 0; k < memberCount; k++)
                if (requested.Contains((itfIndex, k))) return true;
            return false;
        }
        foreach (var table in _pendingMethodTables)
            FinalizeMethodTable(table, pruned);
        foreach (var dtable in _pendingDynamicImplTables)
        {
            LLVMValueRef map;
            if (dtable.Interfaces.Count == 0)
            {
                map = LlvmContext.Null(Llvm.Ptr);
            }
            else
            {
                var mapEntries = new (LLVMValueRef InterfaceMt, LLVMValueRef SlotTable)[dtable.Interfaces.Count];
                for (var j = 0; j < dtable.Interfaces.Count; j++)
                {
                    var (itf, members) = dtable.Interfaces[j];
                    LLVMValueRef slotTable;
                    if (members.Count == 0)
                    {
                        slotTable = EmptySlotTable();
                    }
                    else
                    {
                        var implementations = members.Select((member, index) => dtable.RequestedInterfaceSlots.Contains((j, index))
                            ? DynamicImplImplementationFor(dtable.Type, member) : pruned).ToArray();
                        slotTable = InternSlotTable(implementations, pruned, Mangler.TypeSymbol(dtable.Type, "DITBL" + j));
                    }
                    mapEntries[j] = (MapInterfaceMethodTable(itf), slotTable);
                }
                map = InternInterfaceMap(mapEntries, Mangler.TypeSymbol(dtable.Type, "DIMAP"));
            }
            Native.LLVMSetInitializer(dtable.Global, Llvm.ConstStruct(
                LlvmContext.Null(Llvm.Ptr), dtable.NameField,
                Llvm.ConstInt(Llvm.I32, 0),
                Llvm.ConstUInt(Llvm.I32, 2u /* CSRT_MT_INTERFACE */ | CsrtMtDynamicCastable | dtable.NameFlag),
                map, Llvm.ConstInt(Llvm.I32, dtable.Interfaces.Count), Llvm.ConstInt(Llvm.I32, 0)));
        }
        foreach (var structTable in _pendingStructTables)
            FinalizeStructTable(structTable, pruned);
    }

    private readonly Dictionary<ITypeSymbol, bool> _typeHasNoReferences = new(SymbolEqualityComparer.Default);

    private static bool IsPointerFreePrimitive(ITypeSymbol type) => type switch
    {
        { SpecialType: SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double } => true,
        { TypeKind: TypeKind.Enum } => true,
        _ when BclValueTypes.IsDecimal(type) || BclValueTypes.IsTicks(type) || Int128Support.Is128(type) => true,
        _ => false,
    };

    /// <summary>
    /// True when storage of <paramref name="type"/> is guaranteed to hold no managed heap references:
    /// verified at both the Roslyn field level (with CoreLib mapping, catching explicit-layout structs
    /// lowered as byte arrays and IntPtr/raw-pointer handles such as RuntimeTypeHandle) and the lowered
    /// LLVM type level (catching hidden pointers/handles).
    /// </summary>
    internal bool TypeHasNoReferences(ITypeSymbol type)
    {
        if (_typeHasNoReferences.TryGetValue(type, out var cached)) return cached;
        var mapped = CoreLib.Map(type);
        if (IsPointerFreePrimitive(mapped)) return _typeHasNoReferences[type] = true;
        if (!mapped.IsValueType || mapped.IsRefLikeType || TypeSubstitution.IsOpen(mapped) || IsCanonDependent(mapped))
            return _typeHasNoReferences[type] = false;
        if (ContainsReferencesMapped(mapped, 0)) return _typeHasNoReferences[type] = false;
        try { return _typeHasNoReferences[type] = !LlvmTypeContainsPointer(Types.Storage(mapped)); }
        catch (CompileError) { return _typeHasNoReferences[type] = false; }
    }

    private bool ContainsReferencesMapped(ITypeSymbol type, int depth)
    {
        var mapped = CoreLib.Map(type);
        if (IsPointerFreePrimitive(mapped)) return false;
        if (mapped.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr
            || mapped is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
            return true;
        if (!mapped.IsValueType || mapped.IsRefLikeType || depth > 32 || TypeSubstitution.IsOpen(mapped) || IsCanonDependent(mapped))
            return true;
        if (TypeMapper.IsSpan(mapped) || TypeMapper.IsMemory(mapped) || TypeMapper.IsSpanEnumerator(mapped)) return true;
        if (mapped is INamedTypeSymbol taskLike && Coroutines.IsTaskHandleType(taskLike)) return true;
        if (TypeMapper.IsNullable(mapped)) return ContainsReferencesMapped(TypeMapper.NullableUnderlying(mapped), depth + 1);
        if (mapped is INamedTypeSymbol { IsTupleType: true } tuple)
            return tuple.TupleElements.Any(e => ContainsReferencesMapped(e.Type, depth + 1));
        // Reference-assembly generic structs (ValueTuple<T>, InlineArrayN<T>, etc.) may omit private T fields;
        // check their type arguments as well so reference-bearing explicit-layout structs are never missed.
        if (mapped is INamedTypeSymbol named && !IsUserType(named))
        {
            for (var cur = named; cur is not null; cur = cur.ContainingType)
                foreach (var arg in cur.TypeArguments)
                    if (ContainsReferencesMapped(arg, depth + 1)) return true;
        }
        foreach (var member in mapped.GetMembers())
        {
            if (member is IEventSymbol { IsStatic: false }) return true;
            if (member is IFieldSymbol { IsStatic: false, IsConst: false } field
                && !field.IsFixedSizeBuffer && ContainsReferencesMapped(field.Type, depth + 1))
                return true;
        }
        return false;
    }

    private bool ClassHasNoReferences(ClassLayout layout)
    {
        if (layout.Type.IsAbstract || layout.IsLibrary || IsTrackedReference(layout)
            || TypeSubstitution.IsOpen(layout.Type) || IsCanonDependent(layout.Type))
            return false;
        for (var l = layout; l is not null; l = l.Base)
        {
            if (l.IsLibrary || l.EventFieldIndex.Count > 0 || l.RuntimeSlots.Count > 0) return false;
            if (l.Base is null && l.Type.BaseType?.SpecialType != SpecialType.System_Object) return false;
        }
        if (layout.ByteOffset is not null || layout.Elements.Count != 1 + layout.SlotOrder.Count) return false;
        for (var i = 0; i < layout.SlotOrder.Count; i++)
        {
            if (layout.SlotOrder[i] is not IFieldSymbol field) return false;
            if (!TypeHasNoReferences(field.Type) || LlvmTypeContainsPointer(layout.Elements[1 + i])) return false;
        }
        return true;
    }

    private static bool MarkRefWord(ulong byteOffset, ulong pointerSize, ref uint bitmap)
    {
        if (byteOffset < pointerSize || byteOffset % pointerSize != 0) return false;
        var word = (byteOffset / pointerSize) - 1;
        if (word >= 32) return false;
        bitmap |= 1u << (int)word;
        return true;
    }

    private static bool HasExplicitLayout(INamedTypeSymbol type)
    {
        foreach (var attr in type.GetAttributes())
            if (attr.AttributeClass is { Name: "StructLayoutAttribute", ContainingNamespace.Name: "InteropServices" }
                && attr.ConstructorArguments.Length > 0
                && attr.ConstructorArguments[0].Value is int kind
                && kind == 2 /* LayoutKind.Explicit */)
                return true;
        return false;
    }

    /// <summary>
    /// Computes a 32-word GC pointer bitmap stored in <c>csrt_MethodTable.reserved</c> for classes up to
    /// <c>33 * PointerSize</c> bytes (0 B MT growth), verified against both Roslyn fields and lowered LLVM layout.
    /// </summary>
    private bool TryComputeClassRefBitmap(ClassLayout layout, out uint bitmap)
    {
        bitmap = 0;
        if (layout.Type.IsAbstract || layout.IsLibrary || IsTrackedReference(layout)
            || TypeSubstitution.IsOpen(layout.Type) || IsCanonDependent(layout.Type))
            return false;
        var pointerSize = Types.PointerSize;
        if (layout.InstanceSize == 0 || layout.InstanceSize > 33 * pointerSize) return false;
        for (var l = layout; l is not null; l = l.Base)
        {
            if (l.IsLibrary || l.RuntimeSlots.Count > 0 || HasExplicitLayout(l.Type)) return false;
            if (l.Base is null && l.Type.BaseType?.SpecialType != SpecialType.System_Object) return false;
        }
        if (layout.ByteOffset is not null || layout.Elements.Count != 1 + layout.SlotOrder.Count) return false;
        if (Native.LLVMGetTypeKind(layout.InstanceType) != LLVMTypeKind.Struct
            || Native.LLVMIsOpaqueStruct(layout.InstanceType) != 0
            || Native.LLVMCountStructElementTypes(layout.InstanceType) != (uint)layout.Elements.Count
            || Types.Target.SizeOf(layout.InstanceType) != layout.InstanceSize)
            return false;

        uint bits = 0;
        uint llvmBitmap = 0;
        for (var i = 0; i < layout.SlotOrder.Count; i++)
        {
            var elemIndex = (uint)(1 + i);
            var elemType = layout.Elements[1 + i];
            var offset = Types.Target.OffsetOf(layout.InstanceType, elemIndex);
            switch (layout.SlotOrder[i])
            {
                case IFieldSymbol field:
                    if (!TryMarkFieldRefWords(field.Type, elemType, offset, pointerSize, ref bits, 0))
                        return false;
                    break;
                case IEventSymbol:
                    if (Native.LLVMGetTypeKind(elemType) != LLVMTypeKind.Pointer
                        || !MarkRefWord(offset, pointerSize, ref bits))
                        return false;
                    break;
                default:
                    return false;
            }
            if (!TryMarkLlvmPointers(elemType, offset, pointerSize, ref llvmBitmap, 0))
                return false;
        }
        bits |= llvmBitmap;
        if (bits == 0) return false;
        bitmap = bits;
        return true;
    }

    private bool TryComputeStructRefBitmap(StructLayout layout, out uint bitmap)
    {
        bitmap = 0;
        if (layout.Type.IsRefLikeType || layout.ByteOffset is not null || IsPointerLibraryStruct(layout.Type)
            || HasExplicitLayout(layout.Type) || TypeSubstitution.IsOpen(layout.Type) || IsCanonDependent(layout.Type))
            return false;
        var pointerSize = Types.PointerSize;
        const ulong payloadOffset = FunctionCodeGen.BoxPayloadOffset; // 8 on both 64-bit and wasm32
        if (payloadOffset + Types.Target.SizeOf(layout.LlvmType) > 33 * pointerSize) return false;
        uint bits = 0;
        if (!TryMarkFieldRefWords(layout.Type, layout.LlvmType, payloadOffset, pointerSize, ref bits, 0))
            return false;
        uint llvmBitmap = 0;
        if (!TryMarkLlvmPointers(layout.LlvmType, payloadOffset, pointerSize, ref llvmBitmap, 0))
            return false;
        bits |= llvmBitmap;
        if (bits == 0) return false;
        bitmap = bits;
        return true;
    }

    private bool TryMarkFieldRefWords(ITypeSymbol type, LLVMTypeRef llvmType, ulong baseOffset, ulong pointerSize, ref uint bitmap, int depth)
    {
        var mapped = CoreLib.Map(type);
        if (IsPointerFreePrimitive(mapped)) return !LlvmTypeContainsPointer(llvmType);
        if (depth > 32 || TypeSubstitution.IsOpen(mapped) || IsCanonDependent(mapped)) return false;
        if (mapped.IsReferenceType
            || mapped.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr
            || mapped is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
            return Native.LLVMGetTypeKind(llvmType) == LLVMTypeKind.Pointer && MarkRefWord(baseOffset, pointerSize, ref bitmap);
        if (!mapped.IsValueType || mapped.IsRefLikeType) return false;
        if (TypeMapper.IsSpan(mapped) || TypeMapper.IsSpanEnumerator(mapped)) return false;
        if (TypeMapper.IsMemory(mapped)
            || (mapped is INamedTypeSymbol taskLike && Coroutines.IsTaskHandleType(taskLike))
            || (mapped is INamedTypeSymbol ptrStruct && IsPointerLibraryStruct(ptrStruct)))
            return TryMarkLlvmPointers(llvmType, baseOffset, pointerSize, ref bitmap, depth + 1);
        if (TypeMapper.IsNullable(mapped))
        {
            if (Native.LLVMGetTypeKind(llvmType) != LLVMTypeKind.Struct
                || Native.LLVMIsOpaqueStruct(llvmType) != 0
                || Native.LLVMCountStructElementTypes(llvmType) != 2
                || LlvmTypeContainsPointer(Native.LLVMStructGetTypeAtIndex(llvmType, 0)))
                return false;
            var valueType = Native.LLVMStructGetTypeAtIndex(llvmType, 1);
            return TryMarkFieldRefWords(TypeMapper.NullableUnderlying(mapped), valueType, baseOffset + Types.Target.OffsetOf(llvmType, 1), pointerSize, ref bitmap, depth + 1);
        }
        if (mapped is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            if (Native.LLVMGetTypeKind(llvmType) != LLVMTypeKind.Struct || Native.LLVMIsOpaqueStruct(llvmType) != 0)
                return false;
            var slots = Types.TupleLayout(tuple).Slots;
            if (slots.Length != tuple.TupleElements.Length) return false;
            for (var i = 0; i < slots.Length; i++)
            {
                var idx = (uint)slots[i];
                var elem = Native.LLVMStructGetTypeAtIndex(llvmType, idx);
                if (!TryMarkFieldRefWords(tuple.TupleElements[i].Type, elem, baseOffset + Types.Target.OffsetOf(llvmType, idx), pointerSize, ref bitmap, depth + 1))
                    return false;
            }
            return true;
        }
        if (mapped is INamedTypeSymbol named && IsUserType(named))
        {
            if (HasExplicitLayout(named)) return false;
            var layout = GetStructLayout(named);
            if (layout.ByteOffset is not null
                || layout.LlvmType.Handle != llvmType.Handle
                || Native.LLVMGetTypeKind(layout.LlvmType) != LLVMTypeKind.Struct
                || Native.LLVMIsOpaqueStruct(layout.LlvmType) != 0)
                return false;
            HashSet<uint>? seenIndices = null;
            foreach (var member in mapped.GetMembers())
            {
                if (member is IEventSymbol { IsStatic: false }) return false;
                if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field) continue;
                if (field.IsFixedSizeBuffer)
                {
                    if (!TypeHasNoReferences(field.Type)) return false;
                    continue;
                }
                if (!layout.FieldIndex.TryGetValue(field.OriginalDefinition, out var idx)) return false;
                seenIndices ??= [];
                if (!seenIndices.Add(idx)) return false;
                var fieldLlvmType = Native.LLVMStructGetTypeAtIndex(layout.LlvmType, idx);
                if (!TryMarkFieldRefWords(field.Type, fieldLlvmType, baseOffset + Types.Target.OffsetOf(layout.LlvmType, idx), pointerSize, ref bitmap, depth + 1))
                    return false;
            }
            return true;
        }
        return TypeHasNoReferences(mapped) && !LlvmTypeContainsPointer(llvmType);
    }

    private bool TryMarkLlvmPointers(LLVMTypeRef type, ulong baseOffset, ulong pointerSize, ref uint bitmap, int depth)
    {
        if (type.IsNull || depth > 32) return false;
        switch (Native.LLVMGetTypeKind(type))
        {
            case LLVMTypeKind.Pointer:
                return MarkRefWord(baseOffset, pointerSize, ref bitmap);
            case LLVMTypeKind.Integer or LLVMTypeKind.Half or LLVMTypeKind.Float or LLVMTypeKind.Double
                or LLVMTypeKind.BFloat or LLVMTypeKind.FP128 or LLVMTypeKind.X86_FP80 or LLVMTypeKind.PPC_FP128:
                return true;
            case LLVMTypeKind.Vector:
                return !LlvmTypeContainsPointer(Native.LLVMGetElementType(type), depth + 1);
            case LLVMTypeKind.Array:
            {
                var elem = Native.LLVMGetElementType(type);
                var len = Native.LLVMGetArrayLength2(type);
                if (len == 0 || !LlvmTypeContainsPointer(elem, depth + 1)) return true;
                var stride = Types.Target.SizeOf(elem);
                for (ulong i = 0; i < len; i++)
                    if (!TryMarkLlvmPointers(elem, baseOffset + i * stride, pointerSize, ref bitmap, depth + 1))
                        return false;
                return true;
            }
            case LLVMTypeKind.Struct:
            {
                if (Native.LLVMIsOpaqueStruct(type) != 0) return false;
                var count = Native.LLVMCountStructElementTypes(type);
                for (var i = 0u; i < count; i++)
                    if (!TryMarkLlvmPointers(Native.LLVMStructGetTypeAtIndex(type, i), baseOffset + Types.Target.OffsetOf(type, i), pointerSize, ref bitmap, depth + 1))
                        return false;
                return true;
            }
            default:
                return false;
        }
    }

    private static bool LlvmTypeContainsPointer(LLVMTypeRef type, int depth = 0)
    {
        if (type.IsNull || depth > 32) return true;
        switch (Native.LLVMGetTypeKind(type))
        {
            case LLVMTypeKind.Pointer:
                return true;
            case LLVMTypeKind.Integer or LLVMTypeKind.Half or LLVMTypeKind.Float or LLVMTypeKind.Double
                or LLVMTypeKind.BFloat or LLVMTypeKind.FP128 or LLVMTypeKind.X86_FP80 or LLVMTypeKind.PPC_FP128:
                return false;
            case LLVMTypeKind.Array or LLVMTypeKind.Vector or LLVMTypeKind.ScalableVector:
                return LlvmTypeContainsPointer(Native.LLVMGetElementType(type), depth + 1);
            case LLVMTypeKind.Struct:
                if (Native.LLVMIsOpaqueStruct(type) != 0) return true;
                var count = Native.LLVMCountStructElementTypes(type);
                for (var i = 0u; i < count; i++)
                    if (LlvmTypeContainsPointer(Native.LLVMStructGetTypeAtIndex(type, i), depth + 1)) return true;
                return false;
            default:
                return true;
        }
    }

    private readonly List<(LLVMValueRef Global, int TrimmedSlots)> _shrinkMethodTables = [];

    /// <summary>
    /// Replaces method tables that have unused trailing (or all-pruned unconstructed) vtable slots with
    /// shorter constant globals once every metadata table has emitted its references into LLVM IR.
    /// </summary>
    private void ShrinkMethodTables()
    {
        if (_shrinkMethodTables.Count == 0) return;
        foreach (var (old, trimmedSlots) in _shrinkMethodTables)
        {
            var init = Native.LLVMGetInitializer(old);
            if (init.IsNull) continue;
            var name = Native.TakeName(old);
            Native.LLVMSetValueName2(old, "", 0);
            var oldVTable = Native.LLVMGetAggregateElement(init, 7);
            var kept = new LLVMValueRef[trimmedSlots];
            for (var i = 0; i < trimmedSlots; i++)
                kept[i] = Native.LLVMGetAggregateElement(oldVTable, (uint)i);
            var trimmedInit = Llvm.ConstStruct(
                Native.LLVMGetAggregateElement(init, 0),
                Native.LLVMGetAggregateElement(init, 1),
                Native.LLVMGetAggregateElement(init, 2),
                Native.LLVMGetAggregateElement(init, 3),
                Native.LLVMGetAggregateElement(init, 4),
                Native.LLVMGetAggregateElement(init, 5),
                Native.LLVMGetAggregateElement(init, 6),
                LlvmContext.ConstArray(Llvm.Ptr, kept));
            var trimmed = Module.AddGlobal(name, Native.LLVMTypeOf(trimmedInit), trimmedInit, constant: true, linkage: Native.LLVMGetLinkage(old));
            Native.LLVMReplaceAllUsesWith(old, trimmed);
            Native.LLVMDeleteGlobal(old);
        }
        _shrinkMethodTables.Clear();
    }
}
