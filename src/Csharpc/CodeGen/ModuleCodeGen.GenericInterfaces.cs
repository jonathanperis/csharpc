using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Generic interface methods (`ILogger.Log&lt;TState&gt;`, visitors' `Accept&lt;TResult&gt;`): interface maps
/// have no slots for them (each instantiation would need one). The program is closed, so a call goes
/// through a dispatcher per method instantiation that compares the receiver's method table with every
/// class (and boxed struct) implementing the interface and calls that type's implementation
/// instantiated with the same type arguments.
///
/// Which types exist is only known once lowering is done (generic classes are instantiated on demand,
/// and lowering an implementation can instantiate more), so dispatchers are filled in rounds: each
/// round appends the types discovered since the last one and ends with a call to the next round's
/// (still empty) continuation; the last continuation, emitted when nothing changes any more, throws.
/// Types are matched by exact method table, so the order of the rounds doesn't matter.
///
/// Generic virtual methods of classes overridden in generic classes (FrozenDictionary's
/// GetAlternateLookupDelegate&lt;T&gt; in DefaultFrozenDictionary&lt;K, V&gt;) use the same dispatchers: the cases
/// are the classes deriving from the method's class, each calling its most-derived override.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private sealed class GenericInterfaceDispatcher
    {
        public required IMethodSymbol Target { get; init; }
        public required LLVMTypeRef Type { get; init; }
        public required LLVMValueRef Entry { get; init; }
        public required LLVMValueRef Tail { get; set; }
        public int Rounds { get; set; }
        public bool Closed { get; set; }
        public HashSet<INamedTypeSymbol> Covered { get; } = new(SymbolEqualityComparer.Default);
        // Where the next round continues in the candidate lists (ModuleCodeGen.NextCases), and the candidates passed over
        // because their method table was not constructed yet.
        public int ClassCursor, StructCursor;
        public List<int> ClassPending { get; } = [];
        public List<int> StructPending { get; } = [];
    }

    private readonly Dictionary<IMethodSymbol, GenericInterfaceDispatcher> _genericInterfaceDispatchers = new(SymbolEqualityComparer.Default);

    /// <summary>The deepest type arguments a dispatcher case is compiled for (see EmitGenericInterfaceDispatchers).</summary>
    private const int MaxDispatcherDepth = 6;

    /// <summary>The dispatcher for a call to the generic interface method instantiation <paramref name="target"/>.</summary>
    internal LoweredFunction GenericInterfaceDispatcherFor(IMethodSymbol target)
    {
        NoteDynamicallyAccessedInstantiation(target);
        if (_genericInterfaceDispatchers.TryGetValue(target, out var existing)) return new LoweredFunction(existing.Entry, existing.Type);
        var type = FunctionTypeOf(target);
        var fn = NewDispatcherFunction(Mangler.Method(target) + "$gim", type);
        _genericInterfaceDispatchers[target] = new GenericInterfaceDispatcher { Target = target, Type = type, Entry = fn, Tail = fn };
        return new LoweredFunction(fn, type);
    }

    private LLVMValueRef NewDispatcherFunction(string name, LLVMTypeRef type)
    {
        var fn = Module.AddFunction(name, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2); // implementations may throw (ADR 0005)
        return fn;
    }

    /// <summary>
    /// One round: every dispatcher gets cases for the implementing types that exist now and it doesn't
    /// cover yet. <paramref name="final"/> closes them instead. True when a case was added (lowering
    /// the implementations may have queued more work).
    /// </summary>
    private bool EmitGenericInterfaceDispatchers(bool final)
    {
        var changed = false;
        using var rounds = Stats.Time("generic interface dispatchers/rounds");
        foreach (var d in _genericInterfaceDispatchers.Values.ToList())
            Guard(d.Target, () =>
            {
                if (d.Closed) return;
                List<(INamedTypeSymbol Type, LLVMValueRef MethodTable, IMethodSymbol Callee)> cases;
                using (Stats.Time("generic interface dispatchers/implementing types")) cases = NextCases(d);
                if (cases.Count == 0 && !final) return;
                changed |= cases.Count > 0;
                using var b = new IrBuilder(Llvm);
                b.PositionAtEnd(b.AppendBlock(d.Tail, "entry"));
                var paramCount = (int)Native.LLVMCountParams(d.Tail);
                var parameters = new LLVMValueRef[paramCount];
                for (var i = 0; i < paramCount; i++) parameters[i] = d.Tail.Param((uint)i);
                var self = parameters[0];
                var mt = b.Load(Llvm.Ptr, self, "mt");
                var returnsVoid = d.Target.ReturnsVoid;
                foreach (var (type, methodTable, callee) in cases)
                {
                    d.Covered.Add(type);
                    var hit = b.AppendBlock(d.Tail, "hit");
                    var next = b.AppendBlock(d.Tail, "next");
                    b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mt, methodTable), hit, next);
                    b.PositionAtEnd(hit);
                    // The dispatcher instantiates every candidate type's implementation, more than the program
                    // can call: a generic virtual method whose overrides wrap its type argument (PLINQ's
                    // WrapPartitionedStream<Pair<TKey, ...>>) would expand without end. Past a depth no real
                    // program reaches, a case ends the program with a diagnostic instead of being compiled.
                    var maxDepth = 0;
                    foreach (var ta in callee.TypeArguments)
                    {
                        var depth = GenericDepth(ta);
                        if (depth > maxDepth) maxDepth = depth;
                    }
                    var f = maxDepth > MaxDispatcherDepth
                        ? UnsupportedStub(Mangler.Method(callee) + "$toodeep", FunctionTypeOf(callee),
                            IlcMode
                                ? $"Could not load type '{callee}' (generic method instantiation nested more than {MaxDispatcherDepth} levels deep)."
                                : $"not supported by csharpc yet: '{callee}', a generic method instantiation nested more than {MaxDispatcherDepth} levels deep",
                            IlcMode ? "System.TypeLoadException" : null)
                        : SlotFunction(callee);
                    var args = (LLVMValueRef[])parameters.Clone();
                    // A boxed struct's own implementation runs on the payload after the method-table pointer;
                    // an interface default implementation (or inherited Object/ValueType method) expects the boxed object.
                    if (type.IsValueType && callee.ContainingType.IsValueType)
                        args[0] = b.InBoundsGep(Llvm.I8, self, [Llvm.ConstInt(Llvm.I64, 8)]);
                    var result = b.Call(FunctionTypeOf(callee), f, args);
                    if (returnsVoid) b.RetVoid(); else b.Ret(result);
                    b.PositionAtEnd(next);
                }
                if (final)
                {
                    d.Closed = true;
                    var fail = Runtime("csrt_throw_null_reference", Llvm.Void); // unreachable for receivers of the interface type
                    b.Call(fail.Type, fail.Fn, []);
                    b.Unreachable();
                    return;
                }
                var tail = NewDispatcherFunction(Mangler.Method(d.Target) + "$gim" + ++d.Rounds, d.Type);
                var rest = b.Call(d.Type, tail, parameters);
                if (returnsVoid) b.RetVoid(); else b.Ret(rest);
                d.Tail = tail;
            });
        return changed;
    }

    /// <summary>
    /// The implementation a generic virtual method (or generic interface method) <paramref name="target"/> runs for
    /// <paramref name="type"/>, or null when the type has none or is not one the dispatcher handles. A fact of the symbols
    /// alone: it never changes once the type exists.
    /// </summary>
    private IMethodSymbol? DispatchCallee(IMethodSymbol target, INamedTypeSymbol type)
    {
        // The candidates' types are in their runtime identity (tuple element names erased, as the layouts are keyed); a call
        // through `Iterator<(string Name, int Price)>` must still find `OrderedIterator<(string, int)>` derived from it.
        var itf = TypeSubstitution.EraseTupleNames(target.ContainingType, Compilation);
        var typeArgs = target.TypeArguments.ToArray();
        if (itf.TypeKind != TypeKind.Interface)
        {
            // A generic virtual method of a class overridden in generic classes: the classes deriving from the
            // method's class, each calling its most-derived override.
            if (TypeSubstitution.IsOpen(type)) return null;
            bool derives = false;
            for (INamedTypeSymbol? t = type; t is not null && !derives; t = t.BaseType)
                derives = SymbolEqualityComparer.Default.Equals(t, itf);
            if (!derives) return null;
            var root = ClassLayout.RootOf(target.OriginalDefinition);
            IMethodSymbol? callee = null;
            for (INamedTypeSymbol? t = type; t is not null && callee is null; t = t.BaseType)
                callee = t.GetMembers(target.Name).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsGenericMethod && !m.IsAbstract
                    && m.TypeParameters.Length == typeArgs.Length && SymbolEqualityComparer.Default.Equals(ClassLayout.RootOf(m.OriginalDefinition), root));
            return callee?.Construct(typeArgs);
        }
        var matchingItf = type.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i, itf));
        if (matchingItf is null && itf.IsGenericType && itf.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None))
            matchingItf = type.AllInterfaces.FirstOrDefault(i => IsVariantInterfaceConvertible(i, itf));
        if (matchingItf is null) return null;
        var member = target.ConstructedFrom;
        if (!SymbolEqualityComparer.Default.Equals(matchingItf, target.ContainingType))
            member = matchingItf.GetMembers(target.Name).OfType<IMethodSymbol>().First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, target.OriginalDefinition));
        var impl = type.FindImplementationForInterfaceMember(member) as IMethodSymbol;
        if (impl is null) return member.IsAbstract ? null : member.Construct(typeArgs); // the interface's default body
        if (impl.ContainingType.TypeKind == TypeKind.Interface) return impl.IsAbstract ? null : impl.Construct(typeArgs);
        if (impl is { IsVirtual: true } or { IsOverride: true } or { IsAbstract: true })
        {
            // Implemented by a virtual method: the type's most-derived override runs.
            var root = ClassLayout.RootOf(impl.OriginalDefinition);
            impl = null;
            for (INamedTypeSymbol? t = type; t is not null && impl is null; t = t.BaseType)
                impl = t.GetMembers(root.Name).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsGenericMethod && !m.IsAbstract
                    && SymbolEqualityComparer.Default.Equals(ClassLayout.RootOf(m.OriginalDefinition), root));
            if (impl is null) return null;
        }
        return impl.Construct(typeArgs);
    }

    /// <summary>The candidate classes and structs of a dispatcher, in layout order: the types implementing its interface, or every concrete class.</summary>
    private (List<INamedTypeSymbol> Classes, List<INamedTypeSymbol> Structs) CandidatesOf(IMethodSymbol target)
    {
        IndexImplementers();
        var itf = TypeSubstitution.EraseTupleNames(target.ContainingType, Compilation);
        // A generic virtual method of a class: the classes deriving from it (every concrete class made a dispatcher per such method
        // scan the whole program, dispatchers x classes, which Linq's iterator classes from the framework's IL turned into hours).
        if (target.ContainingType.TypeKind != TypeKind.Interface) return (_classesByBase.GetValueOrDefault(itf) ?? [], []);
        if (itf.IsGenericType && itf.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None))
            return (_classesByVariantInterfaceDef.GetValueOrDefault(itf.OriginalDefinition) ?? [],
                    _structsByVariantInterfaceDef.GetValueOrDefault(itf.OriginalDefinition) ?? []);
        return (_classesByInterface.GetValueOrDefault(itf) ?? [], _structsByInterface.GetValueOrDefault(itf) ?? []);
    }

    /// <summary>Is the method table of this candidate there to dispatch on (a class: and constructed)?</summary>
    private bool IsDispatchable(INamedTypeSymbol type, bool isStruct, out LLVMValueRef methodTable)
    {
        methodTable = default;
        if (isStruct) { if (!_structs.TryGetValue(type, out var sl) || sl.MethodTable.IsNull) return false; methodTable = sl.MethodTable; return true; }
        if (!_layouts.TryGetValue(type, out var layout) || layout.MethodTable.IsNull || !IsConstructed(layout)) return false;
        methodTable = layout.MethodTable;
        return true;
    }

    /// <summary>
    /// The cases a dispatcher does not have yet, in layout order (classes, then structs). A dispatcher continues where
    /// its last round stopped: candidates seen before are not examined again, except the ones that had no constructed
    /// method table then. (Every round used to resolve the implementation of every candidate of every dispatcher again.)
    /// </summary>
    private List<(INamedTypeSymbol Type, LLVMValueRef MethodTable, IMethodSymbol Callee)> NextCases(GenericInterfaceDispatcher d)
    {
        var (classes, structs) = CandidatesOf(d.Target);
        List<(INamedTypeSymbol Type, LLVMValueRef MethodTable, IMethodSymbol Callee)> found = [];
        void Scan(List<INamedTypeSymbol> list, ref int cursor, List<int> pending, bool isStruct)
        {
            var positions = pending.ToList();
            pending.Clear();
            for (; cursor < list.Count; cursor++) positions.Add(cursor);
            foreach (var i in positions)
            {
                var type = list[i];
                if (d.Covered.Contains(type)) continue;
                if (!IsDispatchable(type, isStruct, out var methodTable)) pending.Add(i);
                else if (DispatchCallee(d.Target, type) is { } callee) found.Add((type, methodTable, callee));
            }
        }
        Scan(classes, ref d.ClassCursor, d.ClassPending, isStruct: false);
        Scan(structs, ref d.StructCursor, d.StructPending, isStruct: true);
        return found;
    }

    private void CheckGenericInterfaceDispatchers()
    {
        foreach (var d in _genericInterfaceDispatchers.Values)
            if (UncoveredCase(d) is { Type: { } missed })
                Errors.Add(CompileError.Unsupported($"generic interface method '{d.Target}' implemented by '{missed}', which appeared after its dispatcher was closed", d.Target));
        foreach (var t in _variantDelegateTests.Values)
            if (DelegatesConvertibleTo(t.Target).FirstOrDefault(d => !t.Covered.Contains(d)) is { } late)
                Errors.Add(CompileError.Unsupported($"type test against '{t.Target}' with delegate type '{late}' created after the test was closed", t.Target));
    }

    /// <summary>
    /// The first case a closed dispatcher lacks. Its last round settled every candidate before its cursors (DispatchCallee is a fact
    /// of the symbols), so only the candidates appended since and the ones still without a method table then are checked (#209: a pass
    /// over every candidate of every dispatcher was dispatchers × types).
    /// </summary>
    private (INamedTypeSymbol Type, LLVMValueRef MethodTable, IMethodSymbol Callee)? UncoveredCase(GenericInterfaceDispatcher d)
    {
        var (classes, structs) = CandidatesOf(d.Target);
        return Find(classes, d.ClassCursor, d.ClassPending, false) ?? Find(structs, d.StructCursor, d.StructPending, true);

        (INamedTypeSymbol Type, LLVMValueRef MethodTable, IMethodSymbol Callee)? Find(List<INamedTypeSymbol> list, int cursor, List<int> pending, bool isStruct)
        {
            foreach (var i in pending)
            {
                var type = list[i];
                if (!d.Covered.Contains(type) && IsDispatchable(type, isStruct, out var methodTable) && DispatchCallee(d.Target, type) is { } callee)
                    return (type, methodTable, callee);
            }
            for (var i = cursor; i < list.Count; i++)
            {
                var type = list[i];
                if (!d.Covered.Contains(type) && IsDispatchable(type, isStruct, out var methodTable) && DispatchCallee(d.Target, type) is { } callee)
                    return (type, methodTable, callee);
            }
            return null;
        }
    }

    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _classesByInterface = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _structsByInterface = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _classesByVariantInterfaceDef = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _structsByVariantInterfaceDef = new(SymbolEqualityComparer.Default);
    private readonly List<INamedTypeSymbol> _classSequence = [];
    /// <summary>Concrete classes in layout order, under the class itself and each of its base classes (tuple names erased, as a dispatcher's target is).</summary>
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _classesByBase = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _indexedImplementers = new(SymbolEqualityComparer.Default);
    // What IndexImplementers has seen (#209: it ran over every layout once per dispatcher per round). _layouts and _structs only lose
    // an entry when its layout fails to build (BuildOrForget, a compile error). A Dictionary that never had a removal enumerates in
    // insertion order, so the entries past the counts seen are the new ones; once one has had a removal, a later entry can take the
    // freed slot in the middle, so from then on every call scans everything (the compilation is failing anyway).
    private int _indexedLayoutCount, _indexedStructCount;
    private int _layoutRemovals;
    // The layout tables as the last rescan saw them: after a removal every call used to walk every layout again, once per dispatcher
    // per round, which --allow-unsupported (a failed layout is a warning there, and the compilation goes on) made the bulk of lowering.
    private (int Layouts, int Structs, int Removals) _rescanned = (-1, -1, -1);

    /// <summary>
    /// Files the concrete classes and structs with a layout, in the order their layouts appeared, in one list and under
    /// each interface (instantiation) they implement: what a dispatcher has to consider.
    /// </summary>
    private void IndexImplementers()
    {
        bool rescan = _layoutRemovals != 0;
        if (!rescan && _layouts.Count == _indexedLayoutCount && _structs.Count == _indexedStructCount) return;
        // Every change to the tables is an addition (a count goes up) or a removal (counted): unchanged since the last rescan, nothing to do.
        if (rescan && _rescanned == (_layouts.Count, _structs.Count, _layoutRemovals)) return;
        if (rescan) _rescanned = (_layouts.Count, _structs.Count, _layoutRemovals);
        using var timer = Stats.Time("generic interface dispatchers/index");
        foreach (var (type, _) in rescan ? _layouts : _layouts.Skip(_indexedLayoutCount))
        {
            // (a canonical form is a layout, not a class objects can have: the dispatchers see its exact instantiations)
            if (type is not { TypeKind: TypeKind.Class, IsAbstract: false } || IsCanonDependent(type) || !_indexedImplementers.Add(type)) continue;
            _classSequence.Add(type);
            HashSet<INamedTypeSymbol>? variantDefs = null;
            foreach (var itf in type.AllInterfaces)
            {
                AddImplementer(_classesByInterface, itf, type);
                if (itf.IsGenericType && itf.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None)
                    && (variantDefs ??= new(SymbolEqualityComparer.Default)).Add(itf.OriginalDefinition))
                    AddImplementer(_classesByVariantInterfaceDef, itf.OriginalDefinition, type);
            }
            for (INamedTypeSymbol? t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
                AddImplementer(_classesByBase, TypeSubstitution.EraseTupleNames(t, Compilation), type);
        }
        foreach (var (type, _) in rescan ? _structs : _structs.Skip(_indexedStructCount))
        {
            if (IsCanonDependent(type) || !_indexedImplementers.Add(type)) continue;
            HashSet<INamedTypeSymbol>? variantDefs = null;
            foreach (var itf in type.AllInterfaces)
            {
                AddImplementer(_structsByInterface, itf, type);
                if (itf.IsGenericType && itf.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None)
                    && (variantDefs ??= new(SymbolEqualityComparer.Default)).Add(itf.OriginalDefinition))
                    AddImplementer(_structsByVariantInterfaceDef, itf.OriginalDefinition, type);
            }
        }
        (_indexedLayoutCount, _indexedStructCount) = (_layouts.Count, _structs.Count);
    }

    private static void AddImplementer(Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> index, INamedTypeSymbol itf, INamedTypeSymbol type)
    {
        if (!index.TryGetValue(itf, out var list)) index[itf] = list = [];
        list.Add(type);
    }
}
