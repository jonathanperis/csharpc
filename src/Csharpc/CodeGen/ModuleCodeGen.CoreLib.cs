using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Arrays and strings as BCL interfaces (int[] as IEnumerable&lt;int&gt;/IList&lt;int&gt;, string as
/// IEnumerable&lt;char&gt;). They share one runtime method table each, so instead of interface maps the
/// *interface's* identity table carries the implementation: its `interfaces` field points at a slot
/// table of CsharpcCoreLib.SZArrayHelper&lt;T&gt; static methods (used when the receiver is an array), its
/// `base` field at CsharpcCoreLib.StringInterfaces methods (receiver is a string); csrt falls back
/// to them (src/runtime/csrt.c builtin_interface_slots). A static (T[] self, args...) method has the
/// same ABI as the interface method (ptr this, args...).
///
/// Tables are only built for interfaces the program actually converts an array/string to.
///
/// Arrays allocated by generated code carry a per-element-type method table ("System.Int32[]",
/// ModuleCodeGen.Bcl.cs). Those get a real interface map: the requested interfaces their element
/// type implements (with array covariance for reference elements), so `object is IEnumerable&lt;X&gt;`
/// checks the element type, and the non-generic IEnumerable/IList, which have to box elements, get
/// per-element-type tables. The shared tables only serve untagged arrays made by the C runtime.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly HashSet<INamedTypeSymbol> _arrayInterfaces = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _stringInterfaces = new(SymbolEqualityComparer.Default);
    private readonly Queue<INamedTypeSymbol> _pendingBuiltinInterfaces = new();
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _arraySlotTables = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _stringSlotTables = new(SymbolEqualityComparer.Default);

    /// <summary>_arrayInterfaces in the order they were requested, so array maps are extended incrementally.</summary>
    private readonly List<INamedTypeSymbol> _arrayInterfaceOrder = [];

    private sealed record TaggedArray(string Name, ITypeSymbol ElementType, LLVMValueRef Global)
    {
        public int InterfaceCount { get; set; }
        public LLVMValueRef Element { get; set; } // csrt_ArrayMethodTable.element
        /// <summary>The requested interfaces this array implements.</summary>
        public List<INamedTypeSymbol> Implemented { get; } = [];
        public HashSet<INamedTypeSymbol> ImplementedSet { get; } = new(SymbolEqualityComparer.Default);
    }

    private int _arrayInterfacesIndexed, _taggedArraysIndexed;
    private readonly List<INamedTypeSymbol> _alwaysArrayInterfaces = [];
    private readonly Dictionary<ITypeSymbol, List<INamedTypeSymbol>> _valueArrayInterfacesByElement = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, List<INamedTypeSymbol>> _valueArrayInterfacesByReduced = new(StringComparer.Ordinal);
    private readonly Dictionary<ITypeSymbol, List<INamedTypeSymbol>> _refArrayInterfacesByTarget = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, List<INamedTypeSymbol>> _refArrayInterfacesByVariantDef = new(SymbolEqualityComparer.Default);
    private readonly List<INamedTypeSymbol> _refArrayInterfacesFallback = [];
    private readonly List<INamedTypeSymbol> _allRefArrayInterfaces = [];
    private readonly Dictionary<ITypeSymbol, List<TaggedArray>> _taggedArraysByValueElement = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, List<TaggedArray>> _taggedArraysByValueReduced = new(StringComparer.Ordinal);
    private readonly Dictionary<ITypeSymbol, List<TaggedArray>> _taggedArraysByRefSupertype = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, List<TaggedArray>> _taggedArraysByRefSupertypeDef = new(SymbolEqualityComparer.Default);
    private readonly List<TaggedArray> _taggedArraysRefFallback = [];
    private readonly List<TaggedArray> _allRefTaggedArrays = [];

    private readonly List<TaggedArray> _taggedArrays = [];

    /// <summary>A rectangular array's method table: its own interface map only has the element-typed IEnumerable.</summary>
    private sealed record MdArrayTable(string Name, IArrayTypeSymbol Type, Action<LLVMValueRef, int> SetInterfaceMap)
    {
        public bool HasMap { get; set; }
    }

    private readonly List<MdArrayTable> _mdArrays = [];
    private readonly Dictionary<(INamedTypeSymbol, ITypeSymbol?), LLVMValueRef> _elementSlotTables = new(new ElementSlotTableKeyComparer());
    /// <summary>Requested element-agnostic non-generic tagged-array interfaces registered once at startup (csrt.c).</summary>
    private readonly Dictionary<(INamedTypeSymbol Itf, bool RefOnly), LLVMValueRef> _sharedTaggedArrayInterfaces = new(new SharedTaggedArrayInterfaceComparer());

    private sealed class SharedTaggedArrayInterfaceComparer : IEqualityComparer<(INamedTypeSymbol Itf, bool RefOnly)>
    {
        public bool Equals((INamedTypeSymbol Itf, bool RefOnly) x, (INamedTypeSymbol Itf, bool RefOnly) y) =>
            x.RefOnly == y.RefOnly && SymbolEqualityComparer.Default.Equals(x.Itf, y.Itf);
        public int GetHashCode((INamedTypeSymbol Itf, bool RefOnly) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Itf), obj.RefOnly);
    }

    private sealed class ElementSlotTableKeyComparer : IEqualityComparer<(INamedTypeSymbol Itf, ITypeSymbol? Element)>
    {
        public bool Equals((INamedTypeSymbol Itf, ITypeSymbol? Element) x, (INamedTypeSymbol Itf, ITypeSymbol? Element) y) =>
            SymbolEqualityComparer.Default.Equals(x.Itf, y.Itf) && SymbolEqualityComparer.Default.Equals(x.Element, y.Element);
        public int GetHashCode((INamedTypeSymbol Itf, ITypeSymbol? Element) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Itf), obj.Element is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(obj.Element));
    }

    /// <summary>Non-generic interfaces of T[] (System.Array) that csharpc implements.</summary>
    private static bool IsNonGenericArrayInterface(INamedTypeSymbol itf) =>
        itf.Name is "ICollection" or "IEnumerable" or "IList" or "IStructuralComparable" or "IStructuralEquatable" or "ICloneable"
        && itf.ToDisplayString() is "System.Collections.ICollection" or "System.Collections.IEnumerable" or "System.Collections.IList"
            or "System.Collections.IStructuralComparable" or "System.Collections.IStructuralEquatable"
            or "System.ICloneable";

    /// <summary>Non-generic interfaces whose members depend on the element type (boxing).</summary>
    private static bool NeedsElementTable(INamedTypeSymbol itf) =>
        !itf.IsGenericType && IsNonGenericArrayInterface(itf);

    public void RequestArrayInterface(INamedTypeSymbol itf)
    {
        itf = TypeSubstitution.EraseTupleNames(itf, Compilation);
        if (IsCanonDependent(itf))
        {
            if (_currentCaller is not null && SharedGenericsInfo.IsShared(_currentCaller))
            {
                if (NeedsInstantiatingArgument(_currentCaller))
                    NoteSharedMethodArrayInterface(_currentCaller, itf);
                else if (_currentCaller.ContainingType is { } owner
                    && SharedGenericsInfo.CanonicalizeArguments(GetLayout(owner).Type) is { } canonicalOwner)
                    NoteSharedArrayInterface(canonicalOwner, itf);
            }
            return;
        }
        foreach (var raw in (IEnumerable<INamedTypeSymbol>)[itf, .. itf.AllInterfaces])
        {
            var i = TypeSubstitution.EraseTupleNames(raw, Compilation);
            if ((i.IsGenericType ? IsGenericArrayInterface(i) : IsNonGenericArrayInterface(i))
                && _arrayInterfaces.Add(i))
            {
                _arrayInterfaceOrder.Add(i);
                _pendingBuiltinInterfaces.Enqueue(i);
                if (s_whyLowered is not null) Console.Error.WriteLine($"array interface {i.ToDisplayString()} (as {itf.ToDisplayString()}) by {_currentCaller?.ToDisplayString() ?? _whyContext}");
            }
        }
    }

    private static bool IsGenericArrayInterface(INamedTypeSymbol itf) =>
        itf.IsGenericType && itf.TypeArguments.Length == 1
        && itf.OriginalDefinition.MetadataName is "IEnumerable`1" or "ICollection`1" or "IList`1" or "IReadOnlyCollection`1" or "IReadOnlyList`1"
        && !TypeSubstitution.IsOpen(itf)
        && s_arrayGenericInterfaces.Contains(itf.OriginalDefinition.ToDisplayString());

    private static readonly HashSet<string> s_arrayGenericInterfaces =
    [
        "System.Collections.Generic.IEnumerable<T>", "System.Collections.Generic.ICollection<T>", "System.Collections.Generic.IList<T>",
        "System.Collections.Generic.IReadOnlyCollection<T>", "System.Collections.Generic.IReadOnlyList<T>",
    ];

    /// <summary>Per requested interface, once: does every array implement it, and else the (mapped) element type that makes one.</summary>
    private readonly Dictionary<INamedTypeSymbol, (bool Always, ITypeSymbol? Element)> _arrayInterfaceKinds = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, ITypeSymbol> _mappedElements = new(SymbolEqualityComparer.Default);

    /// <summary>Does an array with this element type implement the (requested) interface?</summary>
    private bool ArrayImplements(ITypeSymbol element, INamedTypeSymbol itf)
    {
        // Every (array, interface) pair is tested once, and there are millions of them in a Roslyn-sized program:
        // what depends on the interface alone (its name, its mapped type argument) and on the element alone is computed once.
        var kind = ArrayInterfaceKindOf(itf);
        if (kind.Always) return true;
        if (kind.Element is not { } u) return false;
        // Compare as codegen sees types: List<T> and its corelib shadow are the same element type,
        // and ValueTuple element names do not affect runtime type identity.
        element = TypeSubstitution.EraseTupleNames(element, Compilation);
        if (!_mappedElements.TryGetValue(element, out var mapped)) _mappedElements[element] = mapped = CoreLib.Map(element);
        element = mapped;
        if (SymbolEqualityComparer.Default.Equals(element, u)) return true;
        // Array covariance: string[] is an IList<object>.
        if (element.IsReferenceType && u.IsReferenceType)
        {
            // (#93) Roslyn's conversion classification costs more than every other step here, once per (array, interface) pair. For a
            // target whose only implicit reference conversions are identity and inheritance (a class, a non-generic or invariant
            // interface), the answer is whether it is the element, one of its base types or interfaces, or object: a set lookup.
            if (ReferenceSupertypes(element) is { } supertypes)
            {
                if (IsInheritanceOnlyTarget(u)) return supertypes.Contains(u);
                // A variant interface or a delegate: a conversion to it by variance starts at a supertype constructed from the same
                // generic definition (IEnumerable<string> for IEnumerable<object>, Func<string> for Func<object>), and a non-generic one
                // takes only identity and inheritance. Most pairs have neither, and need no classification.
                if (u is INamedTypeSymbol named && !SupertypeDefinitions(element, supertypes).Contains(named.OriginalDefinition)) return false;
            }
            return Compilation.ClassifyCommonConversion(element, u) is { IsImplicit: true, IsReference: true };
        }
        // The CLR's array-element compatibility (ECMA-335 I.8.7.1): enums reduce to their underlying
        // type and signed/unsigned integers of one size are interchangeable, so a Day[] (enum : int)
        // is an IEnumerable<int> and an int[] an IList<uint>.
        return ReducedElementType(element) is { } re && re == ReducedElementType(u);
    }

    /// <summary>
    /// A type every implicit reference conversion to which is an identity or inheritance one: a class (classes are never variant), or an
    /// interface without variant type parameters. Not a variant interface (IEnumerable&lt;object&gt; takes IEnumerable&lt;string&gt;), an
    /// array (covariance), a delegate (variance) or a type parameter.
    /// </summary>
    private static bool IsInheritanceOnlyTarget(ITypeSymbol u) => u is INamedTypeSymbol named && named.TypeKind switch
    {
        TypeKind.Class => true,
        TypeKind.Interface => !named.IsGenericType || named.OriginalDefinition.TypeParameters.All(p => p.Variance == VarianceKind.None),
        _ => false,
    };

    private readonly Dictionary<ITypeSymbol, HashSet<ITypeSymbol>?> _referenceSupertypes = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The element, its base types, all its interfaces and object: the types an inheritance-only target can be for an implicit reference
    /// conversion from it. Null for an element whose conversions go further (a type parameter), which keeps the general test.
    /// </summary>
    private HashSet<ITypeSymbol>? ReferenceSupertypes(ITypeSymbol element)
    {
        element = TypeSubstitution.EraseTupleNames(element, Compilation);
        if (_referenceSupertypes.TryGetValue(element, out var set)) return set;
        // An array element converts by array covariance too (string[] is an IList<object>, which string[]'s own interface list does not
        // name): only a named type keeps to inheritance.
        if (element is not INamedTypeSymbol) return _referenceSupertypes[element] = null;
        set = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { element, Compilation.GetSpecialType(SpecialType.System_Object) };
        for (var t = element.BaseType; t is not null; t = t.BaseType) set.Add(TypeSubstitution.EraseTupleNames(t, Compilation));
        foreach (var i in element.AllInterfaces) set.Add(TypeSubstitution.EraseTupleNames(i, Compilation));
        return _referenceSupertypes[element] = set;
    }

    private readonly Dictionary<ITypeSymbol, HashSet<ITypeSymbol>> _supertypeDefinitions = new(SymbolEqualityComparer.Default);

    /// <summary>The generic definitions (or the types themselves, when not generic) of an element's <see cref="ReferenceSupertypes"/>.</summary>
    private HashSet<ITypeSymbol> SupertypeDefinitions(ITypeSymbol element, HashSet<ITypeSymbol> supertypes)
    {
        if (_supertypeDefinitions.TryGetValue(element, out var set)) return set;
        set = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var t in supertypes) set.Add(t.OriginalDefinition);
        return _supertypeDefinitions[element] = set;
    }

    private static string? ReducedElementType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }) type = underlying;
        return type.SpecialType switch
        {
            SpecialType.System_SByte or SpecialType.System_Byte => "int8",
            SpecialType.System_Int16 or SpecialType.System_UInt16 => "int16",
            SpecialType.System_Int32 or SpecialType.System_UInt32 => "int32",
            SpecialType.System_Int64 or SpecialType.System_UInt64 => "int64",
            SpecialType.System_IntPtr or SpecialType.System_UIntPtr => "native int",
            _ => null,
        };
    }

    private readonly Dictionary<INamedTypeSymbol, string> _displayNames = new(SymbolEqualityComparer.Default);

    /// <summary>ToDisplayString of an interface, once: an array's interface map is sorted by it every time the array gains an interface.</summary>
    private string DisplayNameOf(INamedTypeSymbol type)
    {
        if (!_displayNames.TryGetValue(type, out var name)) _displayNames[type] = name = type.ToDisplayString();
        return name;
    }

    private (bool Always, ITypeSymbol? Element) ArrayInterfaceKindOf(INamedTypeSymbol itf)
    {
        itf = TypeSubstitution.EraseTupleNames(itf, Compilation);
        if (!_arrayInterfaceKinds.TryGetValue(itf, out var kind))
            _arrayInterfaceKinds[itf] = kind = !itf.IsGenericType ? (true, null)
                : itf.TypeArguments.Length == 1 && s_arrayGenericInterfaces.Contains(itf.OriginalDefinition.ToDisplayString())
                    ? (false, CoreLib.Map(TypeSubstitution.EraseTupleNames(itf.TypeArguments[0], Compilation)))
                : (false, null);
        return kind;
    }

    /// <summary>Whether this non-generic array interface shares one slot table across all (or all reference-element) tagged T[]s.</summary>
    private static bool IsSharedTaggedArrayInterface(INamedTypeSymbol itf, ITypeSymbol element) =>
        NeedsElementTable(itf) && (itf.Name != "IList" || element.IsReferenceType);

    private bool RegisterSharedTaggedArrayInterface(INamedTypeSymbol itf, bool refOnly, ITypeSymbol representativeElement)
    {
        var key = (itf, refOnly);
        if (_sharedTaggedArrayInterfaces.ContainsKey(key)) return false;
        var table = TaggedArrayNonGenericSlotTable(itf, representativeElement, representativeElement.IsReferenceType ? "System.Object" : ClrName(representativeElement) + "[]");
        _sharedTaggedArrayInterfaces[key] = table;
        return true;
    }

    /// <summary>Registers the shared non-generic tagged-array interfaces once at startup (csrt.c builtin_interface_slots).</summary>
    private void FinishTaggedArrayInterfaces()
    {
        if (_sharedTaggedArrayInterfaces.Count == 0 || _bclBoxRegister.IsNull) return;
        using var b = new IrBuilder(Llvm);
        b.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_bclBoxRegister)));
        var register = Runtime("csrt_register_tagged_array_interface", Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.I32);
        foreach (var ((itf, refOnly), slots) in _sharedTaggedArrayInterfaces.OrderBy(kv => DisplayNameOf(kv.Key.Itf), StringComparer.Ordinal).ThenBy(kv => kv.Key.RefOnly))
            b.Call(register.Type, register.Fn, [InterfaceMethodTable(itf), slots, Llvm.ConstInt(Llvm.I32, refOnly ? 1 : 0)]);
    }

    private bool AddImplementedInterface(TaggedArray arr, INamedTypeSymbol itf)
    {
        if (IsSharedTaggedArrayInterface(itf, arr.ElementType))
            return RegisterSharedTaggedArrayInterface(itf, refOnly: itf.Name == "IList", arr.ElementType);
        if (arr.ImplementedSet.Add(itf)) arr.Implemented.Add(itf);
        return false;
    }

    private bool IndexNewArrayInterfaces()
    {
        var changed = false;
        for (; _arrayInterfacesIndexed < _arrayInterfaceOrder.Count; _arrayInterfacesIndexed++)
        {
            var itf = _arrayInterfaceOrder[_arrayInterfacesIndexed];
            var kind = ArrayInterfaceKindOf(itf);
            if (kind.Always)
            {
                _alwaysArrayInterfaces.Add(itf);
                for (var a = 0; a < _taggedArraysIndexed; a++) changed |= AddImplementedInterface(_taggedArrays[a], itf);
                continue;
            }
            if (kind.Element is not { } u) continue;
            if (!u.IsReferenceType)
            {
                if (!_valueArrayInterfacesByElement.TryGetValue(u, out var byElem)) _valueArrayInterfacesByElement[u] = byElem = [];
                byElem.Add(itf);
                if (_taggedArraysByValueElement.TryGetValue(u, out var matchingElem))
                    foreach (var arr in matchingElem) AddImplementedInterface(arr, itf);
                if (ReducedElementType(u) is { } ru)
                {
                    if (!_valueArrayInterfacesByReduced.TryGetValue(ru, out var byRed)) _valueArrayInterfacesByReduced[ru] = byRed = [];
                    byRed.Add(itf);
                    if (_taggedArraysByValueReduced.TryGetValue(ru, out var matchingRed))
                        foreach (var arr in matchingRed) AddImplementedInterface(arr, itf);
                }
            }
            else
            {
                _allRefArrayInterfaces.Add(itf);
                if (IsInheritanceOnlyTarget(u))
                {
                    if (!_refArrayInterfacesByTarget.TryGetValue(u, out var byTarget)) _refArrayInterfacesByTarget[u] = byTarget = [];
                    byTarget.Add(itf);
                    if (_taggedArraysByRefSupertype.TryGetValue(u, out var matching))
                        foreach (var arr in matching) AddImplementedInterface(arr, itf);
                }
                else if (u is INamedTypeSymbol named)
                {
                    var def = named.OriginalDefinition;
                    if (!_refArrayInterfacesByVariantDef.TryGetValue(def, out var byDef)) _refArrayInterfacesByVariantDef[def] = byDef = [];
                    byDef.Add(itf);
                    if (_taggedArraysByRefSupertypeDef.TryGetValue(def, out var matching))
                        foreach (var arr in matching)
                            if (ArrayImplements(arr.ElementType, itf)) AddImplementedInterface(arr, itf);
                }
                else
                {
                    _refArrayInterfacesFallback.Add(itf);
                    foreach (var arr in _allRefTaggedArrays)
                        if (ArrayImplements(arr.ElementType, itf)) AddImplementedInterface(arr, itf);
                }
                foreach (var arr in _taggedArraysRefFallback)
                    if (ArrayImplements(arr.ElementType, itf)) AddImplementedInterface(arr, itf);
            }
        }
        return changed;
    }

    /// <summary>(Re)builds the interface maps of per-element-type array method tables; true if any changed.</summary>
    private bool RefreshArrayInterfaceMaps()
    {
        var changed = false;
        using (Stats.Time("builtin interface tables/array implements"))
        {
            // Two-sided incremental index: newly requested interfaces push to already-indexed arrays,
            // and newly created arrays match against already-indexed interfaces and join the index.
            changed |= IndexNewArrayInterfaces();
            for (; _taggedArraysIndexed < _taggedArrays.Count; _taggedArraysIndexed++)
            {
                var array = _taggedArrays[_taggedArraysIndexed];
                foreach (var itf in _alwaysArrayInterfaces) changed |= AddImplementedInterface(array, itf);
                var arrayElement = TypeSubstitution.EraseTupleNames(array.ElementType, Compilation);
                if (!_mappedElements.TryGetValue(arrayElement, out var element)) _mappedElements[arrayElement] = element = CoreLib.Map(arrayElement);
                if (!element.IsReferenceType)
                {
                    if (!_taggedArraysByValueElement.TryGetValue(element, out var byElem)) _taggedArraysByValueElement[element] = byElem = [];
                    byElem.Add(array);
                    if (_valueArrayInterfacesByElement.TryGetValue(element, out var exact))
                        foreach (var itf in exact) AddImplementedInterface(array, itf);
                    if (ReducedElementType(element) is { } re)
                    {
                        if (!_taggedArraysByValueReduced.TryGetValue(re, out var byRed)) _taggedArraysByValueReduced[re] = byRed = [];
                        byRed.Add(array);
                        if (_valueArrayInterfacesByReduced.TryGetValue(re, out var red))
                            foreach (var itf in red) AddImplementedInterface(array, itf);
                    }
                }
                else
                {
                    _allRefTaggedArrays.Add(array);
                    if (ReferenceSupertypes(element) is { } supertypes)
                    {
                        foreach (var st in supertypes)
                        {
                            if (!_taggedArraysByRefSupertype.TryGetValue(st, out var bySt)) _taggedArraysByRefSupertype[st] = bySt = [];
                            bySt.Add(array);
                            if (_refArrayInterfacesByTarget.TryGetValue(st, out var list))
                                foreach (var itf in list) AddImplementedInterface(array, itf);
                        }
                        foreach (var def in SupertypeDefinitions(element, supertypes))
                        {
                            if (!_taggedArraysByRefSupertypeDef.TryGetValue(def, out var byDef)) _taggedArraysByRefSupertypeDef[def] = byDef = [];
                            byDef.Add(array);
                            if (_refArrayInterfacesByVariantDef.TryGetValue(def, out var list))
                                foreach (var itf in list)
                                    if (ArrayImplements(array.ElementType, itf)) AddImplementedInterface(array, itf);
                        }
                        foreach (var itf in _refArrayInterfacesFallback)
                            if (ArrayImplements(array.ElementType, itf)) AddImplementedInterface(array, itf);
                    }
                    else
                    {
                        _taggedArraysRefFallback.Add(array);
                        foreach (var itf in _allRefArrayInterfaces)
                            if (ArrayImplements(array.ElementType, itf)) AddImplementedInterface(array, itf);
                    }
                }
            }
        }
        for (var a = 0; a < _taggedArrays.Count; a++)
        {
            var array = _taggedArrays[a];
            if (array.Implemented.Count == array.InterfaceCount) continue;
            List<INamedTypeSymbol> interfaces;
            using (Stats.Time("builtin interface tables/array map order"))
                interfaces = array.Implemented.OrderBy(DisplayNameOf, StringComparer.Ordinal).ToList();
            changed = true;
            var entries = interfaces.Select(i => (InterfaceMethodTable(i), ArraySlotTable(i, array))).ToArray();
            var map = InternInterfaceMap(entries, $"csrt.arraymap.{array.Name}.{interfaces.Count}");
            Native.LLVMSetInitializer(array.Global, ArrayMethodTableInit(array, map, interfaces.Count));
            array.InterfaceCount = interfaces.Count;
        }
        // Rectangular arrays used as IEnumerable box their elements (MdArrayHelper<T>); their other
        // non-generic interfaces only need what the untyped array tables do (csrt.c falls back to them).
        if (_arrayInterfaces.FirstOrDefault(i => !i.IsGenericType && IsType(i, "System.Collections", "IEnumerable")) is { } enumerable)
            foreach (var md in _mdArrays)
            {
                if (md.HasMap) continue;
                var element = md.Type.ElementType;
                var shared = element.IsReferenceType ? Compilation.GetSpecialType(SpecialType.System_Object) : element;
                if (BuiltinHelper("MdArrayHelper", enumerable, InterfaceSlots(enumerable)[0], shared) is not { } helper) continue;
                changed = true;
                md.HasMap = true;
                var helperFn = GetFunction(helper).Fn;
                RecordExtraInterfaceSlots(enumerable, [helperFn]);
                var slots = InternSlotTable([helperFn], default, $"csrt.mdarraytbl.{md.Name}");
                var mdMap = InternInterfaceMap([(InterfaceMethodTable(enumerable), slots)], $"csrt.mdarraymap.{md.Name}");
                md.SetInterfaceMap(mdMap, 1);
            }
        return changed;
    }

    private LLVMValueRef ArraySlotTable(INamedTypeSymbol itf, TaggedArray array)
    {
        if (!NeedsElementTable(itf))
        {
            if (!_arraySlotTables.TryGetValue(itf, out var shared))
                _arraySlotTables[itf] = shared = SlotTable(itf, "ATBL", m => ArraySlotHelper(itf, m));
            return shared;
        }
        return TaggedArrayNonGenericSlotTable(itf, array.ElementType, array.Name, array);
    }

    private LLVMValueRef TaggedArrayNonGenericSlotTable(INamedTypeSymbol itf, ITypeSymbol elementType, string arrayName, TaggedArray? array = null)
    {
        // Tagged non-generic array interfaces: IEnumerable, ICollection, IStructuralComparable, IStructuralEquatable,
        // and ICloneable are element-type-agnostic (TaggedSZArrayHelper) and share one slot table across all tagged arrays.
        // IList shares one System.Object table for reference-type arrays and one System.ValueType table for non-nullable
        // value-type arrays (boxing/unboxing via csrt_ArrayMethodTable.element); only Nullable<T>[] stays per element type.
        ITypeSymbol? elementKey = null;
        var sharedValueTypeIList = false;
        if (itf.ToDisplayString() == "System.Collections.IList")
        {
            if (elementType.IsReferenceType)
                elementKey = Compilation.GetSpecialType(SpecialType.System_Object);
            else if (array is not null && TryEnsureValueTypeArrayBoxElement(array))
            {
                elementKey = Compilation.GetSpecialType(SpecialType.System_ValueType);
                sharedValueTypeIList = true;
            }
            else
                elementKey = CoreLib.Map(elementType);
        }
        if (_elementSlotTables.TryGetValue((itf, elementKey), out var table)) return table;
        var tableSuffix = elementKey is null ? "tagged"
            : elementType.IsReferenceType ? "System.Object"
            : sharedValueTypeIList ? "System.ValueType"
            : arrayName;
        table = BuiltinSlotTable(itf, $"csrt.arraytbl.{tableSuffix}.{itf.Name}", LLVMLinkage.Private,
            m => sharedValueTypeIList ? ValueTypeIListHelper(itf, m) : ElementHelper(itf, m, elementType));
        return _elementSlotTables[(itf, elementKey)] = table;
    }

    private bool TryEnsureValueTypeArrayBoxElement(TaggedArray array)
    {
        if (!array.Element.IsNull && Native.LLVMIsNull(array.Element) == 0) return true;
        var element = array.ElementType;
        if (!element.IsValueType || TypeSubstitution.IsOpen(element) || IsCanonDependent(element) || TypeMapper.IsNullable(element))
            return false;
        if (Types.Target.SizeOf(Types.Storage(element)) == 0) return false;
        LLVMValueRef boxMt;
        try { boxMt = FunctionCodeGen.MethodTableFor(this, element, null!); }
        catch (CompileError) { return false; }
        array.Element = boxMt;
        NoteConstructed(boxMt);
        NoteStructBoxed(element);
        return true;
    }

    private IMethodSymbol? ValueTypeIListHelper(INamedTypeSymbol itf, IMethodSymbol member)
    {
        if (member.Name is "get_Item" or "set_Item"
            && CoreLib.TypeNamed("TaggedSZArrayHelper") is { } helper
            && helper.GetMembers($"IList_{member.Name}_ValueType").OfType<IMethodSymbol>().FirstOrDefault() is { } shared)
            return shared;
        return BuiltinHelper("TaggedSZArrayHelper", itf, member, null);
    }

    public void RequestStringInterface(INamedTypeSymbol itf)
    {
        // Generic interfaces (IEnumerable<char> ...) and non-generic string interfaces have corelib helpers (StringInterfaces).
        foreach (var i in (IEnumerable<INamedTypeSymbol>)[itf, .. itf.AllInterfaces])
            if ((i.IsGenericType || IsType(i, "System", "IConvertible") || IsType(i, "System", "ICloneable") || IsType(i, "System", "IComparable") || IsType(i, "System.Collections", "IEnumerable"))
                && _stringInterfaces.Add(i))
                _pendingBuiltinInterfaces.Enqueue(i);
    }

    /// <summary>Corelib helper implementing <paramref name="member"/> of <paramref name="itf"/> for arrays, if any.</summary>
    public IMethodSymbol? ArrayInterfaceHelper(INamedTypeSymbol itf, IMethodSymbol member) =>
        BuiltinHelper("SZArrayHelper", itf, member, itf.TypeArguments.FirstOrDefault());

    /// <summary>
    /// The helper in a generic array interface's slot table (IList&lt;U&gt;, ICollection&lt;U&gt;, IReadOnlyList&lt;U&gt;,
    /// ...). For a reference type U the elements are pointers, so SZArrayHelper&lt;object&gt;'s member does the
    /// same thing with the same ABI and one copy serves every U — Contains/IndexOf included, since .NET
    /// compares reference-type elements there with Equals(object) (CoreCLR's shared __Canon code), not
    /// IEquatable&lt;U&gt;. GetEnumerator stays per U: its result must be an IEnumerator&lt;U&gt;. Only slot
    /// tables share: a direct call is typed by the helper's U-typed signature.
    /// </summary>
    private IMethodSymbol? ArraySlotHelper(INamedTypeSymbol itf, IMethodSymbol member)
    {
        if (itf.TypeArguments.FirstOrDefault() is { } element && !TypeSubstitution.IsOpen(element))
        {
            // Signatures without T (Count, IsReadOnly, Clear, RemoveAt) share SZArrayHelper<object> across value types too.
            var elementAgnostic = (itf.MetadataName, member.Name) is ("ICollection`1", "get_Count" or "get_IsReadOnly" or "Clear")
                or ("IList`1", "RemoveAt") or ("IReadOnlyCollection`1", "get_Count");
            if (elementAgnostic || (element.IsReferenceType && member.Name != "GetEnumerator"))
                return BuiltinHelper("SZArrayHelper", itf, member, Compilation.GetSpecialType(SpecialType.System_Object));
        }
        return ArrayInterfaceHelper(itf, member);
    }

    /// <summary>The helper for a call on an array whose element type is known statically.</summary>
    public IMethodSymbol? ArrayInterfaceHelper(INamedTypeSymbol itf, IMethodSymbol member, ITypeSymbol element) =>
        NeedsElementTable(itf) ? ElementHelper(itf, member, element) : ArrayInterfaceHelper(itf, member);

    /// <summary>
    /// The helper behind a non-generic interface slot of a tagged T[]. Element-agnostic members live once on
    /// TaggedSZArrayHelper; reference-type IList.get_Item / set_Item and ICollection.CopyTo share SZArrayHelper&lt;object&gt;
    /// (CopyToUntyped&lt;object&gt; checks runtime source/destination method tables via csrt_array_copy_checked / untyped).
    /// Only value-type IList.get_Item / set_Item and ICollection.CopyTo stay per element type.
    /// </summary>
    private IMethodSymbol? ElementHelper(INamedTypeSymbol itf, IMethodSymbol member, ITypeSymbol element)
    {
        if (BuiltinHelper("TaggedSZArrayHelper", itf, member, null) is { } shared) return shared;
        var target = element.IsReferenceType ? Compilation.GetSpecialType(SpecialType.System_Object) : element;
        return BuiltinHelper("SZArrayHelper", itf, member, target);
    }

    public IMethodSymbol? StringInterfaceHelper(INamedTypeSymbol itf, IMethodSymbol member) =>
        BuiltinHelper("StringInterfaces", itf, member, null);

    private IMethodSymbol? BuiltinHelper(string helperName, INamedTypeSymbol itf, IMethodSymbol member, ITypeSymbol? elementType)
    {
        var helper = CoreLib.TypeNamed(helperName + (elementType is null ? "" : "`1"));
        if (helper is null) return null;
        if (elementType is not null) helper = helper.Construct(elementType);
        var name = itf.MetadataName.Replace("`", "") + "_" + member.Name;
        return helper.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault();
    }

    /// <summary>Builds slot tables for newly requested interfaces; true if anything was emitted.</summary>
    private bool EmitPendingBuiltinInterfaceTables()
    {
        var any = false;
        using (Stats.Time("builtin interface tables/slot tables"))
            while (_pendingBuiltinInterfaces.TryDequeue(out var itf))
            {
                any = true;
                if (_arrayInterfaces.Contains(itf) && !_arraySlotTables.ContainsKey(itf))
                    _arraySlotTables[itf] = SlotTable(itf, "ATBL", m => ArraySlotHelper(itf, m));
                if (_stringInterfaces.Contains(itf) && !_stringSlotTables.ContainsKey(itf))
                    _stringSlotTables[itf] = SlotTable(itf, "STBL", m => StringInterfaceHelper(itf, m));
                RefreshInterfaceTable(itf);
            }
        // CreateInstance may need T[] for newly requested IEnumerable<T> / IList<T> element types.
        using (Stats.Time("builtin interface tables/create-instance arrays")) EnsureCreateInstanceArrays();
        using (Stats.Time("builtin interface tables/array maps")) return RefreshArrayInterfaceMaps() || any;
    }

    private LLVMValueRef SlotTable(INamedTypeSymbol itf, string suffix, Func<IMethodSymbol, IMethodSymbol?> helper) =>
        BuiltinSlotTable(itf, Mangler.TypeSymbol(itf, suffix), LLVMLinkage.Internal, helper);

    /// <summary>
    /// An array or string slot table: like a class's interface map entry (ModuleCodeGen.VTables.cs), a slot
    /// gets its helper only once emitted code dispatches through that interface member; the others point
    /// at csrt_pruned_virtual. Without this every array type the program allocates (a Dictionary's Entry[],
    /// an interpreter's Instruction[]) carried all ~30 IList/ICollection/IEnumerable helpers.
    /// </summary>
    private sealed class PendingBuiltinSlotTable
    {
        public required LLVMValueRef Global { get; init; }
        public required IMethodSymbol?[] Helpers { get; init; }
        public required string Name { get; init; }
        public required string? Instantiation { get; init; }
        public required INamedTypeSymbol Interface { get; init; }
        public HashSet<int> Requested { get; } = [];
    }

    private readonly List<PendingBuiltinSlotTable> _builtinSlotTables = [];
    private readonly Dictionary<INamedTypeSymbol, List<PendingBuiltinSlotTable>> _builtinSlotTablesByInterface = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<(string? Instantiation, LLVMValueRef[] Slots)>> _extraInterfaceSlotTables = new(SymbolEqualityComparer.Default);
    private readonly Queue<(PendingBuiltinSlotTable Table, int Slot)> _builtinSlotRequests = new();

    private void RecordExtraInterfaceSlots(INamedTypeSymbol itf, LLVMValueRef[] slots)
    {
        var definition = itf.OriginalDefinition;
        if (!_extraInterfaceSlotTables.TryGetValue(definition, out var list)) _extraInterfaceSlotTables[definition] = list = [];
        list.Add((InterfaceDispatchKey(itf), slots));
    }

    private LLVMValueRef BuiltinSlotTable(INamedTypeSymbol itf, string name, LLVMLinkage linkage, Func<IMethodSymbol, IMethodSymbol?> helper)
    {
        var helpers = InterfaceSlots(itf).Select(helper).ToArray();
        var type = LlvmContext.Array(Llvm.Ptr, (ulong)helpers.Length);
        var table = new PendingBuiltinSlotTable { Global = Module.AddGlobal(name, type, constant: true, linkage: linkage), Helpers = helpers, Name = name,
            Instantiation = InterfaceDispatchKey(itf), Interface = itf };
        Native.LLVMSetUnnamedAddress(table.Global, 2);
        _builtinSlotTables.Add(table);
        var definition = itf.OriginalDefinition;
        if (!_builtinSlotTablesByInterface.TryGetValue(definition, out var tables)) _builtinSlotTablesByInterface[definition] = tables = [];
        tables.Add(table);
        if (_dispatchedInterfaceSlots.TryGetValue(definition, out var dispatched))
            foreach (var dispatch in dispatched)
                if (DispatchReaches(dispatch, table.Instantiation)) _builtinSlotRequests.Enqueue((table, dispatch.Slot));
        SetBuiltinSlotTableInitializer(table);
        return table.Global;
    }

    /// <summary>Queues the helpers of builtin slot tables for a newly dispatched interface member.</summary>
    private void NoteBuiltinInterfaceDispatch(INamedTypeSymbol definition, (int Slot, string? Instantiation) dispatch)
    {
        if (_builtinSlotTablesByInterface.TryGetValue(definition, out var tables))
            foreach (var table in tables)
                if (DispatchReaches(dispatch, table.Instantiation)) _builtinSlotRequests.Enqueue((table, dispatch.Slot));
    }

    /// <summary>Declares (queues the lowering of) the helpers of dispatched builtin slots; true when anything was requested.</summary>
    private bool RequestDispatchedBuiltinSlots()
    {
        var requested = false;
        while (_builtinSlotRequests.TryDequeue(out var request))
        {
            var (table, slot) = request;
            if (slot >= table.Helpers.Length || table.Helpers[slot] is not { } helper || !table.Requested.Add(slot)) continue;
            if (s_whyLowered is not null) _whyContext = $"slot of {table.Name}";
            try { GetFunction(helper); }
            catch (CompileError error) { Errors.Add(error); }
            _whyContext = null;
            requested = true;
        }
        return requested;
    }

    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _missingBuiltinSlots = new(SymbolEqualityComparer.Default);

    private LLVMValueRef MissingBuiltinSlot(INamedTypeSymbol itf)
    {
        if (_missingBuiltinSlots.TryGetValue(itf, out var stub)) return stub;
        return _missingBuiltinSlots[itf] = UnsupportedStub($"csharpc.missingslot.{_missingBuiltinSlots.Count}", Llvm.FunctionType(Llvm.Void, []),
            $"not supported by csharpc yet: calling a member of '{itf.ToDisplayString()}' on a string or an array through the interface");
    }

    private void SetBuiltinSlotTableInitializer(PendingBuiltinSlotTable table)
    {
        var pruned = Runtime("csrt_pruned_virtual", Llvm.Void).Fn;
        // A member the corelib has no helper for: a call through it ends the program with an explicit diagnostic, never a jump to null.
        var slots = table.Helpers.Select((h, i) => h is null ? MissingBuiltinSlot(table.Interface)
            : table.Requested.Contains(i) ? GetFunction(h).Fn : pruned).ToArray();
        Native.LLVMSetInitializer(table.Global, LlvmContext.ConstArray(Llvm.Ptr, slots));
    }

    /// <summary>Sets the builtin slot tables' final initializers (at the dispatch fixed point, with the method tables).</summary>
    private void FinishBuiltinSlotTables()
    {
        foreach (var table in _builtinSlotTables) SetBuiltinSlotTableInitializer(table);
    }

    private void RefreshInterfaceTable(INamedTypeSymbol itf)
    {
        var global = InterfaceMethodTable(itf);
        var (itfMtName, itfMtNameFlag) = MtNameField(Mangler.MetadataName(itf));
        var init = Llvm.ConstStruct(
            _stringSlotTables.GetValueOrDefault(itf, LlvmContext.Null(Llvm.Ptr)), itfMtName,
            Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstUInt(Llvm.I32, 2u /* CSRT_MT_INTERFACE */ | itfMtNameFlag),
            _arraySlotTables.GetValueOrDefault(itf, LlvmContext.Null(Llvm.Ptr)), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0));
        Native.LLVMSetInitializer(global, init);
    }
}
