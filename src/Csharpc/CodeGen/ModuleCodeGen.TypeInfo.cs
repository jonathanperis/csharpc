using Csharpc.Frontend;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// An assembly whose sources are part of the program (the root project and its project references). InitOrder: where its module
/// initializers run (ModuleCodeGen.ModuleInitializers.cs): a project's references before it, the root last.
/// </summary>
public sealed record ProgramAssembly(string Name, string? Version, IReadOnlySet<string> Files, bool IsRoot, int InitOrder = 0)
{
    public static IReadOnlyList<ProgramAssembly> From(FrontendSettings settings, string assemblyName)
    {
        if (settings.Projects.Count == 0) return [new ProgramAssembly(assemblyName, settings.AssemblyVersion, new HashSet<string>(), IsRoot: true)];
        var byPath = settings.Projects.ToDictionary(p => Path.GetFullPath(p.ProjectPath), StringComparer.Ordinal);
        var ordered = ModuleCodeGen.InitializationOrder(settings.Projects.Where(p => p.IsRoot).Concat(settings.Projects),
            p => p.References.Select(r => byPath.GetValueOrDefault(Path.GetFullPath(r))).OfType<ProjectUnit>());
        var order = ordered.Select((p, i) => (p, i)).ToDictionary(x => Path.GetFullPath(x.p.ProjectPath), x => x.i, StringComparer.Ordinal);
        return [.. settings.Projects.Select(p => new ProgramAssembly(p.AssemblyName, p.AssemblyVersion,
            p.Files.Select(Path.GetFullPath).Concat(RoslynFrontend.GeneratedFilesOf(p.ProjectPath)).ToHashSet(StringComparer.Ordinal), p.IsRoot,
            order[Path.GetFullPath(p.ProjectPath)]))];
    }
}

/// <summary>
/// System.Type metadata generated at compile time (closed world, ADR 0006): a csrt_TypeInfo per
/// method table the program has (csrt.h), emitted only when the program uses a Type member that
/// needs it (IsGenericType, BaseType, IsAssignableFrom, Assembly, ...), plus the much smaller
/// FullName table for Type.FullName. Runtime functions take the table as an argument, so programs
/// that don't ask carry neither. See docs/12-corelib.md, "Type metadata".
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>The program's own assemblies, for Type.Assembly (Driver: ProgramAssembly.From).</summary>
    public IReadOnlyList<ProgramAssembly> ProgramAssemblies { get; init; } = [];

    /// <summary>A generic parameter of a type definition, as reflection sees it (owned by the innermost type).</summary>
    private sealed record GenericParameter(INamedTypeSymbol Owner, ITypeParameterSymbol Parameter, int Position, IMethodSymbol? OwnerMethod = null);
    private readonly Dictionary<(IMethodSymbol Method, int Position), LLVMValueRef> _methodGenericParamTables = new(new MethodParamKeyComparer());

    private sealed class MethodParamKeyComparer : IEqualityComparer<(IMethodSymbol Method, int Position)>
    {
        public bool Equals((IMethodSymbol Method, int Position) x, (IMethodSymbol Method, int Position) y) =>
            x.Position == y.Position && SymbolEqualityComparer.Default.Equals(x.Method, y.Method);
        public int GetHashCode((IMethodSymbol Method, int Position) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Method), obj.Position);
    }

    // Every method table and what it describes (an ITypeSymbol or a GenericParameter), in creation order.
    private readonly List<(LLVMValueRef Mt, object Type)> _typeMts = [];
    private readonly List<(LLVMValueRef Mt, IFunctionPointerTypeSymbol Type)> _functionPointerMts = [];
    private int _fnPtrMembersDone;
    private readonly HashSet<nint> _typeMtSeen = [];
    private LLVMValueRef _typeInfoTable, _typeNameTable, _functionPointerTable;
    internal const int FunctionPointerMtFlag = 1 << 22;
    internal const int UnmanagedFunctionPointerMtFlag = 1 << 23;
    private readonly List<TypeInfoRecord> _typeInfoRecords = [];
    private int _typeInfoDone;
    private readonly Dictionary<string, INamedTypeSymbol?> _metadataTypeByName = new(StringComparer.Ordinal);
    private readonly Dictionary<object, (IReadOnlyList<object> Order, bool Exact)> _clrInterfaceOrder = new(InterfaceIdentity.Instance);
    private readonly Dictionary<INamedTypeSymbol, string?> _assemblyOfDef = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, ulong> _metadataFlagsDef = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, bool> _isSerializableDef = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, bool> _canDescribeLazily = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, (string? Name, bool Unknown)> _fullNameCache = new(SymbolEqualityComparer.Default);
    private readonly Queue<(LLVMValueRef Mt, object Type)> _pendingKnownLayoutMts = new();
    private readonly Queue<(LLVMValueRef Mt, object Type)> _pendingKnownStructMts = new();
    private readonly Queue<(LLVMValueRef Mt, object Type)> _pendingKnownEnumMts = new();
    private readonly Queue<(LLVMValueRef Mt, object Type)> _pendingKnownInterfaceMts = new();
    private readonly List<INamedTypeSymbol> _interfaceTableOrder = [];
    private int _selectVariantRecordsDone, _selectVariantTablesDone;
    private readonly HashSet<nint> _selectGetRecordsHandled = [];
    private readonly HashSet<INamedTypeSymbol> _variantInterfaceDefs = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _variantInterfacesByDef = new(SymbolEqualityComparer.Default);
    private readonly HashSet<object> _selectGetSeen = new(InterfaceIdentity.Instance);
    private readonly Queue<object> _selectGetWork = new();
    private bool _knownRuntimeMtsRegistered, _knownRuntimeTypeMtRegistered;
    /// <summary>Array.CreateInstance appears: keep T[] for types with reflection member metadata.</summary>
    private bool _arrayCreateInstanceUsed;

    /// <summary>Called when lowering Array.CreateInstance so reflection-kept types also get T[].</summary>
    internal void NoteArrayCreateInstance() => _arrayCreateInstanceUsed = true;

    /// <summary>Type.GetInterfaces() appears: every described type lists all its interfaces, not only
    /// the ones the program converts to (those are all casts and type tests need).</summary>
    private bool _getInterfacesUsed;
    internal void NoteGetInterfaces() => _getInterfacesUsed = true;

    /// <summary>A csrt_TypeInfo under construction: everything but the interface list, chosen at the end.</summary>
    private sealed class TypeInfoRecord
    {
        public required LLVMValueRef[] Fields;                  // mt, base, element, definition, declaring (csrt_TypeInfo order)
        public IReadOnlyList<LLVMValueRef> Arguments = [];
        public required string? Namespace, Assembly;
        public required ulong Flags;
        public required int Rank, Variance;
        public IReadOnlyList<object> Interfaces = [];            // candidates: every interface the type implements (symbols, HiddenInterfaces)
    }

    private int _metadataMethodTableDepth;
    private readonly HashSet<nint> _runtimeHandleMts = [];
    private readonly Dictionary<nint, TypeInfoRecord> _typeInfoByHandle = [];
    private readonly Queue<TypeInfoRecord> _selectGetPendingRecords = [];

    private void AddRuntimeHandleMt(nint handle)
    {
        if (_runtimeHandleMts.Add(handle) && _typeInfoByHandle.TryGetValue(handle, out var rec))
            _selectGetPendingRecords.Enqueue(rec);
    }

    internal LLVMValueRef MarkRuntimeHandle(LLVMValueRef mt)
    {
        if (_metadataMethodTableDepth == 0 && !mt.IsNull) AddRuntimeHandleMt(mt.Handle);
        return mt;
    }

    internal void ForceRuntimeHandle(LLVMValueRef mt)
    {
        if (!mt.IsNull) AddRuntimeHandleMt(mt.Handle);
    }

    internal void RegisterTypeMethodTable(LLVMValueRef mt, object type)
    {
        if (!_canonMethodTable.IsNull && mt.Handle == _canonMethodTable.Handle) return; // a canonical form is not a type
        if (_metadataMethodTableDepth == 0) AddRuntimeHandleMt(mt.Handle);
        if (_typeMtSeen.Add(mt.Handle)) { _typeMts.Add((mt, type)); _typeOfMt[mt.Handle] = type; }
    }

    private readonly Dictionary<nint, object> _typeOfMt = [];

    /// <summary>
    /// The flags the table would record for this method table's type (the same <see cref="TypeFlags"/>), or null when
    /// the method table describes no known closed type. Lets `typeof(T).IsEnum` in generic code fold to a constant
    /// after monomorphization instead of pulling the whole table into the program (#466).
    /// </summary>
    internal ulong? KnownTypeFlags(LLVMValueRef mt) =>
        _typeOfMt.TryGetValue(mt.Handle, out var described) && described is ITypeSymbol type && !TypeSubstitution.IsOpen(type)
            ? TypeFlags(RealType(type)) : null;

    /// <summary>
    /// Compile-time Type flag answer for a canonical-dependent type in shared generic code: a marker stands only for
    /// closed plain reference types (never value types, enums, primitives, pointers, by-ref-like, open generics, or MD arrays),
    /// and a constructed generic/array over markers fixes every flag except argument-dependent visibility/serializability.
    /// </summary>
    internal bool? KnownCanonicalTypeFlag(ITypeSymbol type, ulong mask)
    {
        if (!IsCanonDependent(type) || TypeSubstitution.IsOpen(type)) return null;
        if (SharedGenericsInfo.IsMarker(type))
        {
            const ulong markerAlwaysFalse = TI.ValueType | TI.Enum | TI.Primitive | TI.Pointer | TI.ByRefLike
                | TI.Nullable | TI.GenericParameter | TI.GenericTypeParameter | TI.GenericMethodParameter
                | TI.GenericDefinition | TI.ContainsGenericParameters | TI.VariableBoundArray;
            return (mask & markerAlwaysFalse) == mask ? false : null;
        }
        const ulong argDependent = TI.Visible | TI.Serializable | TI.MetadataSerializable;
        if ((mask & argDependent) != 0) return null;
        return (TypeFlags(RealType(type)) & mask) != 0;
    }

    /// <summary>csrt_TypeInfoTable.</summary>
    private LLVMTypeRef TypeInfoTableType => Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
    /// <summary>csrt_TypeNameTable.</summary>
    private LLVMTypeRef TypeNameTableType => Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
    /// <summary>csrt_FunctionPointerTable.</summary>
    private LLVMTypeRef FunctionPointerTableType => Llvm.Struct(Llvm.I32, Llvm.Ptr);
    private LLVMTypeRef FunctionPointerRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I8, Llvm.I8, Llvm.I16);
    private LLVMTypeRef TypeTableHeader => Llvm.Struct(Llvm.I64, Llvm.Ptr);

    /// <summary>The program's csrt_FunctionPointerTable (Type.GetFunctionPointerReturnType / ParameterTypes).</summary>
    internal LLVMValueRef FunctionPointerTable()
    {
        if (_functionPointerTable.IsNull)
            _functionPointerTable = Module.AddGlobal("csharpc.fnptrs", FunctionPointerTableType, constant: true, linkage: LLVMLinkage.Private);
        return _functionPointerTable;
    }

    /// <summary>The program's csrt_TypeInfoTable (filled in once codegen is done).</summary>
    internal LLVMValueRef TypeInfoTable()
    {
        if (_typeInfoTable.IsNull)
            _typeInfoTable = Module.AddGlobal("csharpc.typeinfo", TypeInfoTableType, constant: true, linkage: LLVMLinkage.Private);
        return _typeInfoTable;
    }

    /// <summary>The program's csrt_TypeNameTable (Type.FullName, AssemblyQualifiedName).</summary>
    internal LLVMValueRef TypeNameTable()
    {
        if (_typeNameTable.IsNull)
            _typeNameTable = Module.AddGlobal("csharpc.typenames", TypeNameTableType, constant: true, linkage: LLVMLinkage.Private);
        return _typeNameTable;
    }

    /// <summary>
    /// Describes the method tables created since the last call. Describing a type can create method
    /// tables (a base class never instantiated, a generic argument) and queue their vtable methods,
    /// so Generate() alternates this with draining the worklists until neither has work left.
    /// </summary>
    /// <summary>
    /// Array.CreateInstance looks up T[] in the TypeInfo table; binders then cast to IEnumerable&lt;T&gt;.
    /// Keep T[] for element types of closed array interfaces the program already has method tables for
    /// (DI open-generic casts close T at run time but the closed IEnumerable&lt;U&gt; MT exists) and
    /// requested array interfaces — not every TypeInfo entry. Reflection-kept types don't need one
    /// (an array of a reference type is synthesized at run time; GetCustomAttributes' arrays come with
    /// the attribute metadata), and keeping theirs added 0.35 MB to the TechEmpower app.
    /// </summary>
    private int _createInstanceInterfacesScanned, _createInstanceTypesScanned;

    private void EnsureCreateInstanceArrays()
    {
        if (!_arrayCreateInstanceUsed) return;
        void KeepArrayOf(ITypeSymbol element)
        {
            if (element is not INamedTypeSymbol named || TypeSubstitution.IsOpen(named)) return;
            if (!named.IsReferenceType || named.TypeKind == TypeKind.Delegate) return;
            ArrayMethodTable(named);
        }
        // Both lists only grow and each step is idempotent: scan only what was added since the last round.
        for (; _createInstanceInterfacesScanned < _arrayInterfaceOrder.Count; _createInstanceInterfacesScanned++)
        {
            var itf = _arrayInterfaceOrder[_createInstanceInterfacesScanned];
            if (itf.IsGenericType && itf.TypeArguments.Length == 1) KeepArrayOf(itf.TypeArguments[0]);
        }
        for (; _createInstanceTypesScanned < _typeMts.Count; _createInstanceTypesScanned++)
        {
            var type = _typeMts[_createInstanceTypesScanned].Type;
            if (type is not INamedTypeSymbol { IsGenericType: true } named || TypeSubstitution.IsOpen(named)) continue;
            if (named.TypeArguments.Length != 1) continue;
            if (!s_arrayInterfaces.Contains(Mangler.MetadataName(named.OriginalDefinition))) continue;
            // Only reference-type U, like KeepArrayOf: CreateInstance makes no other U[] than the program's
            // own (whose casts request their interfaces), and every Dictionary's ICollection<KeyValuePair<K, V>>
            // and every enumerator's IEnumerable<Entry> would otherwise put IList<...> on KeyValuePair[] and Entry[].
            if (!named.TypeArguments[0].IsReferenceType) continue;
            KeepArrayOf(named.TypeArguments[0]);
            // So RefreshArrayInterfaceMaps puts IEnumerable<U> on U[] (open-generic binder casts).
            RequestArrayInterface(named);
        }
    }

    private bool EmitTypeMetadata()
    {
        if (_typeInfoTable.IsNull) return false;
        var any = false;
        while (true)
        {
            if (_typeInfoDone == _typeMts.Count)
            {
                RegisterKnownMethodTables();
                EnsureCreateInstanceArrays();
                EnsureFunctionPointerMembers();
                if (_typeInfoDone == _typeMts.Count) SelectInterfaces();
                if (_typeInfoDone == _typeMts.Count) break;
            }
            var (mt, type) = _typeMts[_typeInfoDone++];
            any = true;
            // Open types other than definitions (scratch tables of generic code) have no Type objects.
            if (type is ITypeSymbol symbol && IsOpenInstance(symbol)) continue;
            // A type that can't be described is an error of its own; keep describing the rest (and
            // lowering what they reference) so one compile reports everything.
            try
            {
                var rec = TypeInfoRecordFor(mt, type);
                _typeInfoRecords.Add(rec);
                var h = rec.Fields[0].Handle;
                _typeInfoByHandle[h] = rec;
                if (_runtimeHandleMts.Contains(h)) _selectGetPendingRecords.Enqueue(rec);
            }
            catch (CompileError error) { Errors.Add(error); }
        }
        return any;
    }

    /// <summary>
    /// Interface lists only need the interfaces a Type object can exist for (the program's interface
    /// method tables: typeof, interface maps, generic arguments) — int alone implements ~30 generic-math
    /// interfaces nobody asks about. Variant interfaces are kept when the program has another
    /// instantiation of the same definition (IEnumerable&lt;string&gt; for IsAssignableFrom(IEnumerable&lt;object&gt;)),
    /// which gives them method tables, and so entries, of their own.
    /// </summary>
    private void SelectInterfaces()
    {
        static bool HasVariance(INamedTypeSymbol definition)
        {
            foreach (var p in definition.TypeParameters)
                if (p.Variance != VarianceKind.None) return true;
            return false;
        }
        // Incremental variant-interface selection: index newly described records' variant interfaces and
        // newly created generic interface MTs, materializing MTs for any matching pair once.
        for (; _selectVariantRecordsDone < _typeInfoRecords.Count; _selectVariantRecordsDone++)
        {
            foreach (var entry in _typeInfoRecords[_selectVariantRecordsDone].Interfaces)
            {
                if (entry is not INamedTypeSymbol { IsGenericType: true } itf) continue;
                var def = itf.OriginalDefinition;
                if (!HasVariance(def)) continue;
                if (_variantInterfaceDefs.Contains(def)) InterfaceMethodTable(itf);
                else
                {
                    if (!_variantInterfacesByDef.TryGetValue(def, out var list)) _variantInterfacesByDef[def] = list = [];
                    list.Add(itf);
                }
            }
        }
        for (; _selectVariantTablesDone < _interfaceTableOrder.Count; _selectVariantTablesDone++)
        {
            var i = _interfaceTableOrder[_selectVariantTablesDone];
            if (!i.IsGenericType) continue;
            var def = i.OriginalDefinition;
            if (!HasVariance(def) || !_variantInterfaceDefs.Add(def)) continue;
            if (_variantInterfacesByDef.Remove(def, out var waiting))
                foreach (var itf in waiting) InterfaceMethodTable(itf);
        }
        if (_getInterfacesUsed)
        {
            // Type.GetInterfaces() lists every interface of every described type. One the program has no
            // method table for is described lazily (FinishTypeMetadata): only what its
            // description points at needs a method table — its definition, its arguments, and (the same
            // way) its own interfaces. int's ~30 generic-math interfaces and each array's IList<T> family
            // were a method table, a name and an entry each: ~190 KB of an expression-tree program.
            while (_selectGetPendingRecords.TryDequeue(out var rec))
            {
                var handle = rec.Fields[0].Handle;
                if (!_selectGetRecordsHandled.Add(handle)) continue;
                foreach (var entry in rec.Interfaces)
                    _selectGetWork.Enqueue(entry);
            }
            while (_selectGetWork.TryDequeue(out var next))
            {
                if (next is HiddenInterface hidden)
                {
                    // A framework-internal interface: always described lazily, from its arguments.
                    if (!_selectGetSeen.Add(hidden)) continue;
                    foreach (var argument in hidden.Arguments) MetadataMethodTable(argument);
                    foreach (var inner in ClrInterfaceOrder(hidden)) _selectGetWork.Enqueue(inner);
                    continue;
                }
                var itf = (INamedTypeSymbol)next;
                var key = InterfaceKey(itf);
                if (!_selectGetSeen.Add(key)) continue;
                if (_interfaceTables.ContainsKey(key) || !CanDescribeLazily(key)) { InterfaceMethodTable(itf); continue; }
                if (key.IsGenericType)
                {
                    MetadataMethodTable(key.OriginalDefinition);
                    foreach (var argument in key.TypeArguments) MetadataMethodTable(argument);
                }
                foreach (var inner in ClrInterfaceOrder(key)) _selectGetWork.Enqueue(inner);
            }
        }
        RegisterKnownMethodTables();
    }

    /// <summary>
    /// Can Type.GetInterfaces() hand out this interface without a method table (a lazy interface, csrt.h)? csrt
    /// composes its name from its definition's and its arguments', so not nested types (their arguments
    /// span the declaring types) nor corelib-internal ones (their names aren't .NET's).
    /// </summary>
    private bool CanDescribeLazily(INamedTypeSymbol itf) =>
        _canDescribeLazily.TryGetValue(itf, out var cached) ? cached
        : _canDescribeLazily[itf] = itf.TypeKind == TypeKind.Interface && itf.ContainingType is null && !TypeSubstitution.IsOpen(itf)
            && !CoreLib.IsCoreLib(itf.OriginalDefinition) && !itf.AllInterfaces.Any(TypeSubstitution.IsOpen)
            && itf.TypeArguments.All(a => a is INamedTypeSymbol or IArrayTypeSymbol);

    private void FinishTypeMetadata()
    {
        Dictionary<nint, uint>? tiTypeIndex = null;
        uint tiTypeCount = 0;
        if (!_typeInfoTable.IsNull)
        {
            // Interfaces without a method table that GetInterfaces lists: lazy interface records,
            // numbered before anything refers to them.
            var lazyIndex = new Dictionary<object, int>(InterfaceIdentity.Instance);
            var nonLazy = new HashSet<object>(InterfaceIdentity.Instance);
            var lazyOrder = new List<object>();
            // What a description points at must be described already (SelectInterfaces made sure of it while
            // types could still be added): one that isn't is left out, as interfaces without tables were before.
            var described = _typeMts.Select(e => e.Type).OfType<ITypeSymbol>().Select(RealType).ToHashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            bool IsLazy(INamedTypeSymbol key) => _getInterfacesUsed && !_interfaceTables.ContainsKey(key) && CanDescribeLazily(key)
                && _selectGetSeen.Contains(key)
                && (!key.IsGenericType || described.Contains(RealType(key.OriginalDefinition))) && key.TypeArguments.All(a => described.Contains(RealType(a)));
            bool IsLazyHidden(HiddenInterface hidden) => _getInterfacesUsed && _selectGetSeen.Contains(hidden) && hidden.Arguments.All(a => described.Contains(RealType(a)));
            void Collect(object entry)
            {
                if (entry is HiddenInterface hidden)
                {
                    if (lazyIndex.ContainsKey(hidden) || nonLazy.Contains(hidden)) return;
                    if (!IsLazyHidden(hidden)) { nonLazy.Add(hidden); return; }
                    lazyIndex[hidden] = lazyOrder.Count;
                    lazyOrder.Add(hidden);
                    foreach (var inner in ClrInterfaceOrder(hidden)) Collect(inner);
                    return;
                }
                var key = InterfaceKey((INamedTypeSymbol)entry);
                if (lazyIndex.ContainsKey(key) || nonLazy.Contains(key)) return;
                if (!IsLazy(key)) { nonLazy.Add(key); return; }
                lazyIndex[key] = lazyOrder.Count;
                lazyOrder.Add(key);
                foreach (var inner in ClrInterfaceOrder(key)) Collect(inner);
            }
            foreach (var record in _typeInfoRecords)
                foreach (var itf in record.Interfaces) Collect(itf);
            Native.LLVMSetInitializer(_typeInfoTable, PackTypeInfo(lazyIndex, lazyOrder, out tiTypeIndex, out tiTypeCount));
        }
        if (!_typeNameTable.IsNull)
        {
            RegisterKnownMethodTables();
            var types = new List<LLVMValueRef>();
            var codes = new List<uint>();
            var compositions = new List<uint>();
            var stringTexts = new List<string>();
            var stringIndex = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint String(string text)
            {
                if (stringIndex.TryGetValue(text, out var known)) return known;
                stringTexts.Add(text);
                return stringIndex[text] = (uint)stringTexts.Count - 1;
            }
            var arguments = new List<(int Position, LLVMValueRef Mt)>(); // type indices into `types`, once its entries are all known
            // The method table of each described type (by its .NET type), for composed names' arguments.
            var mtOf = new Dictionary<ITypeSymbol, LLVMValueRef>(SymbolEqualityComparer.Default);
            foreach (var (mt, type) in _typeMts)
                if (type is ITypeSymbol symbol && !IsOpenInstance(symbol)) mtOf.TryAdd(RealType(symbol), mt);
            foreach (var (mt, type) in _typeMts)
            {
                // Only types whose FullName differs from the method table's name (ToString's form).
                if (type is ITypeSymbol symbol && IsOpenInstance(symbol)) continue;
                if (type is DisplayClassType or RuntimeTypeMarker or SynthesizedType) continue; // FullName is the method table's name
                var real = type is GenericParameter ? null : RealType((ITypeSymbol)type);
                if (real is not null && !HasGenericArguments(real) && !IsCoreLibInternal(real) && !IsFunctionPointerBased(real)) continue;
                var unknown = false;
                var fullName = real is null ? null : FullNameOf(real, ref unknown);
                // A generic instantiation whose arguments all have method tables: the runtime composes its
                // name from the definition's and the arguments' (csrt.h), each long name stored once.
                types.Add(mt);
                if (!unknown && fullName is not null && real is INamedTypeSymbol named && !IsDef(named)
                    && ChainArguments(named) is { Count: > 0 and <= 64 } typeArguments
                    && typeArguments.All(a => mtOf.ContainsKey(a) && AssemblyOf(a) is not null))
                {
                    codes.Add((uint)compositions.Count << 2 | 3);
                    compositions.Add(String(Mangler.MetadataName(named.OriginalDefinition)));
                    compositions.Add((uint)typeArguments.Count);
                    foreach (var argument in typeArguments)
                    {
                        arguments.Add((compositions.Count, mtOf[argument]));
                        compositions.Add(0);
                        compositions.Add(String(AssemblyOf(argument)!));
                    }
                    continue;
                }
                // An unknown name is never read (csrt reports it as not supported): no string for it.
                codes.Add(unknown ? 1u : fullName is null ? 0u : String(fullName) << 2 | 2);
            }
            var typeIndex = new Dictionary<nint, uint>();
            for (var i = 0; i < types.Count; i++) typeIndex[types[i].Handle] = (uint)i;
            foreach (var (position, mt) in arguments)
            {
                if (!typeIndex.TryGetValue(mt.Handle, out var index))
                {
                    typeIndex[mt.Handle] = index = (uint)types.Count;
                    types.Add(mt);
                }
                compositions[position] = index;
            }
            var compBytes = new List<byte>();
            static void WriteUleb(List<byte> dst, uint v)
            {
                while (v >= 0x80) { dst.Add((byte)((v & 0x7fu) | 0x80u)); v >>= 7; }
                dst.Add((byte)v);
            }
            for (var i = 0; i < codes.Count; i++)
            {
                if ((codes[i] & 3u) != 3u) continue;
                var pos = (int)(codes[i] >> 2);
                var offset = (uint)compBytes.Count;
                var argCount = compositions[pos + 1];
                WriteUleb(compBytes, compositions[pos]);
                WriteUleb(compBytes, argCount);
                for (var k = 0; k < (int)argCount; k++)
                {
                    WriteUleb(compBytes, compositions[pos + 2 + 2 * k]);
                    WriteUleb(compBytes, compositions[pos + 2 + 2 * k + 1]);
                }
                codes[i] = (offset << 2) | 3u;
            }
            var narrowCodes = codes.All(c => c <= ushort.MaxValue);
            var codesBytes = codes.Count * (narrowCodes ? 2 : 4);
            var rawStrings = new MemoryStream();
            foreach (var s in stringTexts)
            {
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                rawStrings.Write(utf8, 0, utf8.Length);
                rawStrings.WriteByte(0);
            }
            var rawPayloadBytes = checked(codesBytes + compBytes.Count + checked((int)rawStrings.Length));
            var emittedCompressed = false;
            if (!_mtNameRegister.IsNull && rawPayloadBytes > 4096)
            {
                var shareTypes = tiTypeIndex is not null && tiTypeCount > 0 && types.Count > 0;
                uint[]? typeIndices = null;
                List<LLVMValueRef>? extraTypes = null;
                if (shareTypes)
                {
                    typeIndices = new uint[types.Count];
                    extraTypes = [];
                    var extraIndex = new Dictionary<nint, uint>();
                    for (var i = 0; i < types.Count; i++)
                    {
                        var mt = types[i];
                        if (tiTypeIndex!.TryGetValue(mt.Handle, out var tiIdx))
                            typeIndices[i] = tiIdx - 1u; // PackTypeInfo indices are 1-based
                        else
                        {
                            if (!extraIndex.TryGetValue(mt.Handle, out var exIdx))
                            {
                                exIdx = (uint)extraTypes.Count;
                                extraTypes.Add(mt);
                                extraIndex[mt.Handle] = exIdx;
                            }
                            typeIndices[i] = tiTypeCount + exIdx;
                        }
                    }
                }
                var typesRawBytes = shareTypes ? checked(types.Count * 4) : 0;
                var rawTotal = checked(typesRawBytes + rawPayloadBytes);
                var raw = new byte[rawTotal];
                if (shareTypes)
                    for (var i = 0; i < types.Count; i++)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4, 4), typeIndices![i]);
                if (narrowCodes)
                    for (var i = 0; i < codes.Count; i++)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(typesRawBytes + i * 2, 2), (ushort)codes[i]);
                else
                    for (var i = 0; i < codes.Count; i++)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(typesRawBytes + i * 4, 4), codes[i]);
                if (compBytes.Count > 0)
                    compBytes.CopyTo(raw, typesRawBytes + codesBytes);
                if (rawStrings.Length > 0)
                    Buffer.BlockCopy(rawStrings.GetBuffer(), 0, raw, typesRawBytes + codesBytes + compBytes.Count, (int)rawStrings.Length);
                var blob = new MemoryStream();
                using (var deflate = new System.IO.Compression.DeflateStream(blob, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                    deflate.Write(raw, 0, raw.Length);
                var uncompressedEstimate = rawPayloadBytes + (shareTypes ? (types.Count - extraTypes!.Count) * (int)Types.PointerSize : 0);
                if (blob.Length + 24 < uncompressedEstimate)
                {
                    var blobInit = Llvm.ConstBytes(blob.ToArray());
                    var blobGlobal = Module.AddGlobal("csharpc.typenames.blob", Native.LLVMTypeOf(blobInit), blobInit, constant: true, linkage: LLVMLinkage.Private);
                    Native.LLVMSetUnnamedAddress(blobGlobal, 2);
                    var compInit = Llvm.ConstStruct(
                        Llvm.ConstUInt(Llvm.I32, checked((uint)blob.Length)),
                        Llvm.ConstUInt(Llvm.I32, checked((uint)raw.Length)),
                        Llvm.ConstUInt(Llvm.I32, checked((uint)stringTexts.Count)),
                        Llvm.ConstUInt(Llvm.I32, checked((uint)compBytes.Count)),
                        Llvm.ConstUInt(Llvm.I32, shareTypes ? checked((uint)types.Count) : 0u),
                        Llvm.ConstUInt(Llvm.I32, shareTypes ? checked((uint)extraTypes!.Count) : 0u));
                    var compGlobal = Module.AddGlobal("csharpc.typenames.compressed", Native.LLVMTypeOf(compInit), compInit, constant: true, linkage: LLVMLinkage.Private);
                    Native.LLVMSetUnnamedAddress(compGlobal, 2);
                    var typesField = shareTypes
                        ? TablePart("csharpc.typenames.extratypes", Llvm.Ptr, extraTypes!)
                        : TablePart("csharpc.typenames.types", Llvm.Ptr, types);
                    var stringsField = shareTypes ? _typeInfoTable : LlvmContext.Null(Llvm.Ptr);
                    Native.LLVMSetInitializer(_typeNameTable, Llvm.ConstStruct(
                        Llvm.ConstInt(Llvm.I32, codes.Count),
                        Llvm.ConstInt(Llvm.I32, (narrowCodes ? 1 : 0) | 2 | (shareTypes ? 4 : 0)),
                        typesField, compGlobal, stringsField, blobGlobal));
                    EnableTypeInfoCompression();
                    emittedCompressed = true;
                }
            }
            if (!emittedCompressed)
            {
                var typesGlobal = TablePart("csharpc.typenames.types", Llvm.Ptr, types);
                var strings = stringTexts.Select(CString).ToList();
                var encodedCodes = narrowCodes
                    ? TablePart("csharpc.typenames.codes", Llvm.I16, [.. codes.Select(w => Llvm.ConstUInt(Llvm.I16, w))])
                    : TablePart("csharpc.typenames.codes", Llvm.I32, [.. codes.Select(w => Llvm.ConstUInt(Llvm.I32, w))]);
                var encodedCompositions = TablePart("csharpc.typenames.compositions", Llvm.I8, [.. compBytes.Select(b => Llvm.ConstUInt(Llvm.I8, b))]);
                Native.LLVMSetInitializer(_typeNameTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I32, codes.Count), Llvm.ConstInt(Llvm.I32, narrowCodes ? 1 : 0),
                    typesGlobal, encodedCodes, TablePart("csharpc.typenames.strings", Llvm.Ptr, strings), encodedCompositions));
            }
        }
        FinishFunctionPointerTable();
    }

    private void EnsureFunctionPointerMembers()
    {
        if (_functionPointerTable.IsNull) return;
        for (; _fnPtrMembersDone < _functionPointerMts.Count; _fnPtrMembersDone++)
        {
            var (_, fp) = _functionPointerMts[_fnPtrMembersDone];
            if (IsOpenInstance(fp)) continue;
            MetadataMethodTable(fp.Signature.ReturnType);
            foreach (var p in fp.Signature.Parameters) MetadataMethodTable(p.Type);
        }
    }

    private void FinishFunctionPointerTable()
    {
        if (_functionPointerTable.IsNull) return;
        var records = new List<LLVMValueRef>();
        foreach (var (mt, fp) in _functionPointerMts)
        {
            if (IsOpenInstance(fp)) continue;
            var sig = fp.Signature;
            var returnMt = MetadataMethodTable(sig.ReturnType);
            var paramMts = new List<LLVMValueRef>(sig.Parameters.Length);
            var hasByRefParam = false;
            foreach (var p in sig.Parameters)
            {
                paramMts.Add(MetadataMethodTable(p.Type));
                if (p.RefKind != RefKind.None) hasByRefParam = true;
            }
            var paramMtsGlobal = TablePart("csharpc.fnptr.params", Llvm.Ptr, paramMts);
            var paramByRefGlobal = hasByRefParam
                ? TablePart("csharpc.fnptr.byrefs", Llvm.I8, [.. sig.Parameters.Select(p => Llvm.ConstUInt(Llvm.I8, p.RefKind != RefKind.None ? 1u : 0u))])
                : LlvmContext.Null(Llvm.Ptr);
            var isUnmanaged = sig.CallingConvention != System.Reflection.Metadata.SignatureCallingConvention.Default;
            records.Add(Llvm.ConstStruct(
                mt, returnMt, paramMtsGlobal, paramByRefGlobal,
                Llvm.ConstUInt(Llvm.I32, (uint)sig.Parameters.Length),
                Llvm.ConstUInt(Llvm.I8, sig.RefKind != RefKind.None ? 1u : 0u),
                Llvm.ConstUInt(Llvm.I8, isUnmanaged ? 1u : 0u),
                Llvm.ConstUInt(Llvm.I16, 0u)));
        }
        var recordsGlobal = TablePart("csharpc.fnptr.records", FunctionPointerRecordType, records);
        Native.LLVMSetInitializer(_functionPointerTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I32, records.Count), recordsGlobal));
    }

    private bool _typeInfoCompressionEnabled;

    private void EnableTypeInfoCompression()
    {
        if (_typeInfoCompressionEnabled) return;
        _typeInfoCompressionEnabled = true;
        using var rb = new IrBuilder(Llvm);
        rb.PositionBefore(Native.LLVMGetBasicBlockTerminator(Native.LLVMGetFirstBasicBlock(_mtNameRegister)));
        var enable = Runtime("csrt_typeinfo_enable_compression", Llvm.Void);
        rb.Call(enable.Type, enable.Fn, []);
    }

    private LLVMValueRef TablePart(string name, LLVMTypeRef type, List<LLVMValueRef> entries)
    {
        if (entries.Count == 0) return LlvmContext.Null(Llvm.Ptr);
        var init = LlvmContext.ConstArray(type, [.. entries]);
        return Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
    }

    /// <summary>
    /// A type's interfaces in CoreCLR's order (Type.GetInterfaces): the base class's first, then each
    /// interface in metadata order followed by the interfaces it inherits, each listed once
    /// (string: IComparable, IEnumerable, IConvertible, IEnumerable`1, ..., ISpanParsable`1, IParsable`1).
    /// A framework type's (and a framework interface's) are the implementation assembly's, which lists
    /// them in that order and includes the framework-internal ones (HiddenInterface); the reference
    /// assemblies Roslyn reads sort them alphabetically and leave those out. <paramref name="exact"/>
    /// is false when that list couldn't be mapped onto the program's types: the answer would be wrong.
    /// </summary>
    private INamedTypeSymbol? TypeByMetadataName(string fullName) =>
        _metadataTypeByName.TryGetValue(fullName, out var known) ? known : _metadataTypeByName[fullName] = Compilation.GetTypeByMetadataName(fullName);

    private readonly HashSet<object> _clrOrderSeen = new(64, InterfaceIdentity.Instance);
    private int _clrOrderDepth;

    private IReadOnlyList<object> ClrInterfaceOrder(object type, out bool exact)
    {
        if (_clrInterfaceOrder.TryGetValue(type, out var cached))
        {
            exact = cached.Exact;
            return cached.Order;
        }
        var order = new List<object>();
        var reuseSeen = _clrOrderDepth++ == 0;
        var seen = reuseSeen ? _clrOrderSeen : new HashSet<object>(16, InterfaceIdentity.Instance);
        var ok = true;
        try
        {
            void Expand(object itf)
            {
                if (!seen.Add(itf)) return;
                order.Add(itf);
                foreach (var inherited in DeclaredInterfaces(itf, ref ok)) Expand(inherited);
            }
            if (type is INamedTypeSymbol { TypeKind: not TypeKind.Interface } named)
            {
                var chain = new List<object>();
                for (var t = named; t is not null; t = t.BaseType) chain.Add(t);
                for (var i = chain.Count - 1; i >= 0; i--)
                    foreach (var itf in DeclaredInterfaces(chain[i], ref ok)) Expand(itf);
            }
            else
            {
                foreach (var itf in DeclaredInterfaces(type, ref ok)) Expand(itf);
            }
            // Anything Roslyn reports that the walk missed (it shouldn't) still belongs to the set.
            if (type is INamedTypeSymbol symbol)
                foreach (var itf in symbol.AllInterfaces) Expand(itf);
        }
        finally
        {
            if (reuseSeen) seen.Clear();
            _clrOrderDepth--;
        }
        exact = ok;
        _clrInterfaceOrder[type] = (order, ok);
        return order;
    }

    private IReadOnlyList<object> ClrInterfaceOrder(object type) => ClrInterfaceOrder(type, out _);

    /// <summary>
    /// An interface internal to the framework (IBinaryIntegerParseAndFormatInfo&lt;int&gt; on int, ITupleInternal
    /// on Tuple&lt;T&gt;): reference assemblies leave it out, so there is no symbol, but Type.GetInterfaces lists it.
    /// </summary>
    private sealed record HiddenInterface(string FullName, string Namespace, string Name, IReadOnlyList<ITypeSymbol> Arguments,
        string Assembly, IReadOnlyList<int> Variances)
    {
        public string Key { get; } = FullName + "[" + string.Join(",", Arguments.Select(IdentityKey)) + "]";
    }

    /// <summary>Interface identity across symbols and HiddenInterfaces.</summary>
    private sealed class InterfaceIdentity : IEqualityComparer<object>
    {
        public static readonly InterfaceIdentity Instance = new();
        public new bool Equals(object? a, object? b) => a is HiddenInterface x
            ? b is HiddenInterface y && x.Key == y.Key
            : a is ISymbol sa && b is ISymbol sb && SymbolEqualityComparer.Default.Equals(sa, sb);
        public int GetHashCode(object o) => o is HiddenInterface h ? h.Key.GetHashCode(StringComparison.Ordinal) : SymbolEqualityComparer.Default.GetHashCode((ISymbol)o);
    }

    /// <summary>
    /// The interfaces a type declares, in metadata order: for a shared-framework type, its implementation
    /// assembly's (with the type's arguments substituted); otherwise Roslyn's (source order, or the
    /// metadata of the assembly the type comes from).
    /// </summary>
    private IReadOnlyList<object> DeclaredInterfaces(object type, ref bool exact)
    {
        if (type is HiddenInterface hidden)
            return SharedFramework.InterfacesOf(hidden.Assembly, hidden.FullName) is { } own ? MapInterfaces(own, hidden.Arguments, ref exact) : [];
        var named = (INamedTypeSymbol)type;
        var definition = named.OriginalDefinition;
        if (!definition.DeclaringSyntaxReferences.IsEmpty || definition.ContainingAssembly is not { } assembly || CoreLib.IsCoreLib(definition)
            || SharedFramework.InterfacesOf(Frontend.TwinReference.OriginalName(assembly.Name), Mangler.MetadataName(definition)) is not { } metadata)
            return named.Interfaces;
        var mapped = MapInterfaces(metadata, ChainArguments(named), ref exact);
        return mapped;
    }

    private List<object> MapInterfaces(TypeInterfaces metadata, IReadOnlyList<ITypeSymbol> arguments, ref bool exact)
    {
        var result = new List<object>();
        foreach (var signature in metadata.Interfaces)
        {
            if (signature is not MetadataNamed named) { exact = false; continue; }
            var typeArguments = new List<ITypeSymbol>();
            foreach (var argument in named.Arguments)
                if (MapType(argument, arguments) is { } mapped) typeArguments.Add(mapped);
                else exact = false;
            if (typeArguments.Count != named.Arguments.Count) continue;
            if (TypeByMetadataName(named.FullName) is { TypeKind: TypeKind.Interface } definition)
            {
                if (typeArguments.Count == 0) result.Add(definition);
                else if (definition.ContainingType is null && definition.Arity == typeArguments.Count) result.Add(definition.Construct([.. typeArguments]));
                else exact = false;
            }
            else if (named.Declaring is null && SharedFramework.InterfacesOf(metadata.Assembly, named.FullName) is { } own)
                result.Add(new HiddenInterface(named.FullName, named.Namespace, named.Name, typeArguments, own.Assembly, own.Variances));
            else exact = false;
        }
        return result;
    }

    /// <summary>A metadata signature's type in the program, with the declaring type's arguments for its generic parameters.</summary>
    private ITypeSymbol? MapType(MetadataTypeSig signature, IReadOnlyList<ITypeSymbol> arguments)
    {
        switch (signature)
        {
            case MetadataGenericParameter p: return p.Index < arguments.Count ? arguments[p.Index] : null;
            case MetadataPrimitive p:
                SpecialType? special = p.Code switch
                {
                    System.Reflection.Metadata.PrimitiveTypeCode.Boolean => SpecialType.System_Boolean,
                    System.Reflection.Metadata.PrimitiveTypeCode.Char => SpecialType.System_Char,
                    System.Reflection.Metadata.PrimitiveTypeCode.SByte => SpecialType.System_SByte,
                    System.Reflection.Metadata.PrimitiveTypeCode.Byte => SpecialType.System_Byte,
                    System.Reflection.Metadata.PrimitiveTypeCode.Int16 => SpecialType.System_Int16,
                    System.Reflection.Metadata.PrimitiveTypeCode.UInt16 => SpecialType.System_UInt16,
                    System.Reflection.Metadata.PrimitiveTypeCode.Int32 => SpecialType.System_Int32,
                    System.Reflection.Metadata.PrimitiveTypeCode.UInt32 => SpecialType.System_UInt32,
                    System.Reflection.Metadata.PrimitiveTypeCode.Int64 => SpecialType.System_Int64,
                    System.Reflection.Metadata.PrimitiveTypeCode.UInt64 => SpecialType.System_UInt64,
                    System.Reflection.Metadata.PrimitiveTypeCode.Single => SpecialType.System_Single,
                    System.Reflection.Metadata.PrimitiveTypeCode.Double => SpecialType.System_Double,
                    System.Reflection.Metadata.PrimitiveTypeCode.IntPtr => SpecialType.System_IntPtr,
                    System.Reflection.Metadata.PrimitiveTypeCode.UIntPtr => SpecialType.System_UIntPtr,
                    System.Reflection.Metadata.PrimitiveTypeCode.Object => SpecialType.System_Object,
                    System.Reflection.Metadata.PrimitiveTypeCode.String => SpecialType.System_String,
                    _ => null,
                };
                return special is { } st ? Compilation.GetSpecialType(st) : null;
            case MetadataArray a:
                return MapType(a.Element, arguments) is { } element ? Compilation.CreateArrayTypeSymbol(element, Math.Max(1, a.Rank)) : null;
            case MetadataPointer p:
                return MapType(p.Element, arguments) is { } pointed ? Compilation.CreatePointerTypeSymbol(pointed) : null;
            case MetadataNamed n:
                if (TypeByMetadataName(n.FullName) is not { } definition) return null;
                if (n.Arguments.Count == 0) return definition;
                var mapped = n.Arguments.Select(x => MapType(x, arguments)).ToList();
                if (mapped.Any(x => x is null) || definition.ContainingType is not null || definition.Arity != mapped.Count) return null;
                return definition.Construct([.. mapped!]);
            default: return null;
        }
    }

    /// <summary>The record of a HiddenInterface: no definition Type (csrt reports that as not supported).</summary>
    private TypeInfoRecord HiddenInterfaceRecord(HiddenInterface hidden)
    {
        var none = LlvmContext.Null(Llvm.Ptr);
        var variance = 0;
        for (var k = 0; k < hidden.Variances.Count && k < hidden.Arguments.Count && k < 16; k++) variance |= (hidden.Variances[k] & 3) << (2 * k);
        var flags = TI.Interface | TI.Abstract | TI.NotPublic | TI.ReferenceType
            | (hidden.Arguments.Count > 0 ? TI.GenericType | TI.ConstructedGeneric : TI.TypeDefinition);
        var assembly = AssemblyOf(Compilation.GetSpecialType(SpecialType.System_Object)) is { } coreLib && hidden.Assembly == "System.Private.CoreLib"
            ? coreLib : null;
        return new TypeInfoRecord
        {
            Fields = [none, none, none, none, none], Arguments = [.. hidden.Arguments.Select(MetadataMethodTable)],
            Namespace = hidden.Namespace, Assembly = assembly, Flags = flags, Rank = 0, Variance = variance, Interfaces = ClrInterfaceOrder(hidden),
        };
    }

    /// <summary>The record of an interface only GetInterfaces lists (CanDescribeLazily).</summary>
    private TypeInfoRecord LazyInterfaceRecord(INamedTypeSymbol itf)
    {
        var none = LlvmContext.Null(Llvm.Ptr);
        var variance = VarianceBits(itf.OriginalDefinition, 0);
        return new TypeInfoRecord
        {
            Fields = [none, none, none, itf.IsGenericType ? MetadataMethodTable(itf.OriginalDefinition) : none, none],
            Arguments = [.. itf.TypeArguments.Select(MetadataMethodTable)],
            Namespace = NamespaceOf(itf), Assembly = AssemblyOf(itf),
            Flags = TypeFlags(RealType(itf)), Rank = 0, Variance = variance, Interfaces = ClrInterfaceOrder(itf),
        };
    }

    /// <summary>
    /// The csrt_TypeInfoTable (csrt.h): pointer-free records that refer to types by index, with each distinct argument or interface
    /// list and each namespace/assembly pair stored once.
    /// </summary>
    private LLVMValueRef PackTypeInfo(Dictionary<object, int> lazyIndex, List<object> lazyOrder,
        out Dictionary<nint, uint> tiTypeIndex, out uint tiTypeCount)
    {
        var records = _typeInfoRecords.ToList();
        foreach (var lazy in lazyOrder) records.Add(lazy is HiddenInterface hidden ? HiddenInterfaceRecord(hidden) : LazyInterfaceRecord((INamedTypeSymbol)lazy));

        var types = new List<LLVMValueRef>();
        var typeIndex = new Dictionary<nint, uint>();
        foreach (var record in _typeInfoRecords)
        {
            types.Add(record.Fields[0]);
            typeIndex.Add(record.Fields[0].Handle, (uint)types.Count);
        }
        uint Ref(LLVMValueRef mt)
        {
            if (mt.Handle == LlvmContext.Null(Llvm.Ptr).Handle) return 0;
            if (typeIndex.TryGetValue(mt.Handle, out var known)) return known;
            types.Add(mt); // referred to, not described
            return typeIndex[mt.Handle] = (uint)types.Count;
        }

        // Every reference first: a lazy interface's number follows all of the types'.
        const uint LazyTag = 0x80000000;
        var lists = new List<uint>();
        var lazyPositions = new List<int>(); // a variance word may have any bit set: only these words are lazy interfaces
        var listStarts = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint List(List<uint> items, uint? variance)
        {
            var key = string.Join(',', items) + "|" + variance;
            if (listStarts.TryGetValue(key, out var start)) return start;
            listStarts[key] = start = (uint)lists.Count;
            lists.Add((uint)items.Count);
            foreach (var item in items)
            {
                if ((item & LazyTag) != 0) lazyPositions.Add(lists.Count);
                lists.Add(item);
            }
            if (variance is { } v) lists.Add(v);
            return start;
        }
        uint? InterfaceRef(object entry)
        {
            object key = entry;
            if (entry is INamedTypeSymbol itf)
            {
                var symbolKey = InterfaceKey(itf);
                if (_interfaceTables.TryGetValue(symbolKey, out var mt))
                    return _runtimeHandleMts.Contains(mt.Handle) || _selectGetSeen.Contains(symbolKey) ? Ref(mt) : null;
                key = symbolKey;
            }
            return lazyIndex.TryGetValue(key, out var index) ? LazyTag | (uint)index : null;
        }
        var namePairs = new List<(string? Ns, string? Asm)>();
        var nameIndex = new Dictionary<(string?, string?), int>();
        int Names(string? ns, string? assembly)
        {
            if (nameIndex.TryGetValue((ns, assembly), out var known)) return known;
            namePairs.Add((ns, assembly));
            return nameIndex[(ns, assembly)] = namePairs.Count - 1;
        }
        List([], 0); // no arguments (and, when interfaces refer to it, no interfaces)
        // Enclosing types of reflection-visible nested types (e.g. NeverUsedContainerType.UsedNestedType) are
        // lookup-visible by name (without giving them a runtime EEType handle), while isinst-only classes stay hidden.
        var lookupVisibleContainers = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        void AddContainers(INamedTypeSymbol? owner)
        {
            for (var cur = owner; cur is not null; cur = cur.ContainingType)
            {
                var realOwner = RealType(cur) as INamedTypeSymbol ?? cur;
                if (!lookupVisibleContainers.Add(realOwner)) break;
                if (realOwner.IsGenericType) lookupVisibleContainers.Add(realOwner.OriginalDefinition);
            }
        }
        foreach (var owner in _nestedTypes.Keys) AddContainers(owner);
        foreach (var vis in _reflectionVisibleOrder)
            if (vis is INamedTypeSymbol { ContainingType: { } visOwner }) AddContainers(visOwner);
        var packedRows = new List<(uint F0, uint F1, uint F2, uint F3, uint F4, uint F5, uint F6, uint F7, uint F8)>(records.Count);
        foreach (var record in records)
        {
            var arguments = record.Arguments.Select(Ref).ToList();
            var interfaces = record.Interfaces.Select(InterfaceRef).OfType<uint>().ToList();
            var mtHandle = record.Fields[0].Handle;
            var notByName = _typeOfMt.TryGetValue(mtHandle, out var describedObj)
                && describedObj is INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None, IsStatic: false } describedClass
                && IsTypeTestedClass(describedClass)
                && !IsLookupVisibleClass(describedClass, lookupVisibleContainers);
            var emptyAttrFlags = (_emptyAttributeMts.Contains(mtHandle) ? TI.AttributesEmpty : 0UL)
                | (_emptyInheritedAttributeMts.Contains(mtHandle) ? TI.AttributesEmptyInherited : 0UL)
                | (!_runtimeHandleMts.Contains(mtHandle) ? TI.NoEeType : 0UL)
                | (notByName ? TI.NotByName : 0UL);
            const int maxPackedRank = (1 << (64 - TI.RankShift)) - 1;
            if ((uint)record.Rank > maxPackedRank)
                throw new CompileError("CSLLVM0001",
                    $"not supported by csharpc yet: type metadata rank/payload offset {record.Rank} exceeds {maxPackedRank}",
                    (describedObj as ISymbol)?.Locations.FirstOrDefault());
            var flags = record.Flags | emptyAttrFlags | (ulong)(uint)record.Rank << TI.RankShift;
            packedRows.Add(((uint)flags, (uint)(flags >> 32),
                Ref(record.Fields[1]), Ref(record.Fields[2]), Ref(record.Fields[3]), Ref(record.Fields[4]),
                List(arguments, (uint)record.Variance), interfaces.Count == 0 ? 0 : List(interfaces, null), (uint)Names(record.Namespace, record.Assembly)));
        }
        foreach (var position in lazyPositions) lists[position] = (uint)types.Count + 1 + (lists[position] & ~LazyTag);
        var lazyNameTexts = lazyOrder.Select(lazy => lazy is HiddenInterface hidden ? hidden.FullName
            : Mangler.MetadataName(((INamedTypeSymbol)lazy).IsGenericType ? ((INamedTypeSymbol)lazy).OriginalDefinition : (INamedTypeSymbol)lazy)).ToList();
        const int typeInfoCompressThresholdBytes = 8192;
        var rawBytes = (long)packedRows.Count * 36 + (long)lists.Count * 4;
        LLVMValueRef recordsGlobal, refsGlobal, namesGlobal, lazyNamesGlobal;
        uint compSize = 0;
        if (rawBytes > typeInfoCompressThresholdBytes && !_mtNameRegister.IsNull)
        {
            var tiStrings = new List<string>();
            var tiStringIndex = new Dictionary<string, uint>(StringComparer.Ordinal);
            using var rawStrings = new MemoryStream();
            uint StrIdx(string? s)
            {
                if (s is null) return 0u;
                if (tiStringIndex.TryGetValue(s, out var idx)) return idx;
                tiStrings.Add(s);
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                rawStrings.Write(utf8, 0, utf8.Length);
                rawStrings.WriteByte(0);
                return tiStringIndex[s] = (uint)tiStrings.Count; // 1-based; 0 is NULL
            }
            var nsIndices = new uint[namePairs.Count];
            var asmIndices = new uint[namePairs.Count];
            for (var i = 0; i < namePairs.Count; i++)
            {
                nsIndices[i] = StrIdx(namePairs[i].Ns);
                asmIndices[i] = StrIdx(namePairs[i].Asm);
            }
            var lazyIndices = new uint[lazyNameTexts.Count];
            for (var i = 0; i < lazyNameTexts.Count; i++)
                lazyIndices[i] = StrIdx(lazyNameTexts[i]);

            // Column-major (SoA) layout groups identical flag words, sparse columns, and string indices before DEFLATE.
            var rawTotalBytes = checked(rawBytes + (long)namePairs.Count * 8 + (long)lazyNameTexts.Count * 4 + rawStrings.Length);
            var raw = new byte[checked((int)rawTotalBytes)];
            var n = packedRows.Count;
            var stride = n * 4;
            for (var i = 0; i < n; i++)
            {
                var r = packedRows[i];
                var off = i * 4;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(0 * stride + off, 4), r.F0);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(1 * stride + off, 4), r.F1);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(2 * stride + off, 4), r.F2);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(3 * stride + off, 4), r.F3);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4 * stride + off, 4), r.F4);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(5 * stride + off, 4), r.F5);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(6 * stride + off, 4), r.F6);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(7 * stride + off, 4), r.F7);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8 * stride + off, 4), r.F8);
            }
            var refsOff = 9 * stride;
            for (var i = 0; i < lists.Count; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(refsOff + i * 4, 4), lists[i]);
            var nsOff = refsOff + lists.Count * 4;
            for (var i = 0; i < nsIndices.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(nsOff + i * 4, 4), nsIndices[i]);
            var asmOff = nsOff + nsIndices.Length * 4;
            for (var i = 0; i < asmIndices.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(asmOff + i * 4, 4), asmIndices[i]);
            var lazyOff = asmOff + asmIndices.Length * 4;
            for (var i = 0; i < lazyIndices.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(lazyOff + i * 4, 4), lazyIndices[i]);
            var strOff = lazyOff + lazyIndices.Length * 4;
            if (rawStrings.Length > 0)
                Buffer.BlockCopy(rawStrings.GetBuffer(), 0, raw, strOff, (int)rawStrings.Length);

            using var blob = new MemoryStream();
            Span<byte> hdr = stackalloc byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], (uint)lists.Count);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], (uint)namePairs.Count);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], (uint)tiStrings.Count);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], checked((uint)rawStrings.Length));
            blob.Write(hdr);
            using (var deflate = new System.IO.Compression.DeflateStream(blob, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(raw, 0, raw.Length);
            var uncompressedEstimate = rawBytes + (long)namePairs.Count * 2 * (long)Types.PointerSize
                + (long)lazyNameTexts.Count * (long)Types.PointerSize + rawStrings.Length;
            if (blob.Length < uncompressedEstimate)
            {
                var blobInit = Llvm.ConstBytes(blob.ToArray());
                recordsGlobal = Module.AddGlobal("csharpc.typeinfo.records", Native.LLVMTypeOf(blobInit), blobInit, constant: true, linkage: LLVMLinkage.Private);
                Native.LLVMSetUnnamedAddress(recordsGlobal, 2);
                refsGlobal = LlvmContext.Null(Llvm.Ptr);
                namesGlobal = LlvmContext.Null(Llvm.Ptr);
                lazyNamesGlobal = LlvmContext.Null(Llvm.Ptr);
                compSize = checked((uint)blob.Length);
                EnableTypeInfoCompression();
            }
            else
            {
                recordsGlobal = EmitUncompressedRecords();
                refsGlobal = EmitUncompressedRefs();
                namesGlobal = EmitUncompressedNames();
                lazyNamesGlobal = EmitUncompressedLazyNames();
            }
        }
        else
        {
            recordsGlobal = EmitUncompressedRecords();
            refsGlobal = EmitUncompressedRefs();
            namesGlobal = EmitUncompressedNames();
            lazyNamesGlobal = EmitUncompressedLazyNames();
        }
        LLVMValueRef EmitUncompressedRecords()
        {
            LLVMValueRef Word(uint value) => Llvm.ConstUInt(Llvm.I32, value);
            var packed = packedRows.Select(r => Llvm.ConstStruct(
                Word(r.F0), Word(r.F1), Word(r.F2), Word(r.F3), Word(r.F4), Word(r.F5), Word(r.F6), Word(r.F7), Word(r.F8))).ToList();
            var recordType = Llvm.Struct([.. Enumerable.Repeat(Llvm.I32, 9)]);
            return TablePart("csharpc.typeinfo.records", recordType, packed);
        }
        LLVMValueRef EmitUncompressedRefs() => TablePart("csharpc.typeinfo.refs", Llvm.I32, [.. lists.Select(r => Llvm.ConstUInt(Llvm.I32, r))]);
        LLVMValueRef EmitUncompressedNames()
        {
            var nullPtr = LlvmContext.Null(Llvm.Ptr);
            var names = namePairs.Select(p => Llvm.ConstStruct(p.Ns is null ? nullPtr : CString(p.Ns), p.Asm is null ? nullPtr : CString(p.Asm))).ToList();
            return TablePart("csharpc.typeinfo.names", Llvm.Struct(Llvm.Ptr, Llvm.Ptr), names);
        }
        LLVMValueRef EmitUncompressedLazyNames() =>
            TablePart("csharpc.typeinfo.lazynames", Llvm.Ptr, [.. lazyNameTexts.Select(CString)]);
        tiTypeIndex = typeIndex;
        tiTypeCount = checked((uint)types.Count);
        return Llvm.ConstStruct(Llvm.ConstInt(Llvm.I32, _typeInfoRecords.Count), Llvm.ConstInt(Llvm.I32, types.Count), Llvm.ConstInt(Llvm.I32, lazyOrder.Count),
            Llvm.ConstUInt(Llvm.I32, compSize), TablePart("csharpc.typeinfo.types", Llvm.Ptr, types), recordsGlobal, refsGlobal,
            namesGlobal, lazyNamesGlobal);
    }

    private INamedTypeSymbol InterfaceKey(INamedTypeSymbol itf) => (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));

    /// <summary>Method tables kept in per-kind caches (classes, structs, enums, interfaces) and the runtime's own.</summary>
    private void RegisterKnownMethodTables()
    {
        _metadataMethodTableDepth++;
        try
        {
            while (_pendingKnownLayoutMts.TryDequeue(out var item)) RegisterTypeMethodTable(item.Mt, item.Type);
            while (_pendingKnownStructMts.TryDequeue(out var item)) RegisterTypeMethodTable(item.Mt, item.Type);
            while (_pendingKnownEnumMts.TryDequeue(out var item)) RegisterTypeMethodTable(item.Mt, item.Type);
            while (_pendingKnownInterfaceMts.TryDequeue(out var item)) RegisterTypeMethodTable(item.Mt, item.Type);
        }
        finally { _metadataMethodTableDepth--; }
        if (!_knownRuntimeMtsRegistered)
        {
            _knownRuntimeMtsRegistered = true;
            RegisterTypeMethodTable(ExternalGlobal("csrt_Object_MT"), Compilation.GetSpecialType(SpecialType.System_Object));
            RegisterTypeMethodTable(ExternalGlobal("csrt_String_MT"), Compilation.GetSpecialType(SpecialType.System_String));
        }
        // Type objects themselves, which System.Linq.Expressions reflects over (Expression.Constant(typeof(int),
        // typeof(Type)) checks typeof(Type).IsAssignableFrom(value.GetType())); only its programs pay for the entry.
        if (!_knownRuntimeTypeMtRegistered && (UsesLinqExpressions || !_reflectionTable.IsNull)) // a Type passed to Invoke as an argument, or tested against Type, is an instance of it too
        {
            _knownRuntimeTypeMtRegistered = true;
            RegisterTypeMethodTable(ExternalGlobal("csrt_Type_MT"), RuntimeTypeMarker.Instance);
        }
        // Boxed primitives the program uses (boxing references these without going through typeof).
        foreach (var special in s_boxedPrimitives)
        {
            var type = Compilation.GetSpecialType(special);
            if (_globals.TryGetValue($"csrt_Boxed_{type.MetadataName}_MT", out var mt)) RegisterTypeMethodTable(mt, type);
        }
        foreach (var (table, name) in s_boxedRuntimeTypes)
            if (_globals.TryGetValue(table, out var mt) && Compilation.GetTypeByMetadataName(name) is { } type) RegisterTypeMethodTable(mt, type);
    }

    /// <summary>System.RuntimeType, the class of csharpc's Type objects (csrt_Type_MT): internal to CoreLib, so no symbol.</summary>
    private sealed class RuntimeTypeMarker
    {
        public static readonly RuntimeTypeMarker Instance = new();
    }

    private TypeInfoRecord RuntimeTypeRecord(LLVMValueRef mt)
    {
        var none = LlvmContext.Null(Llvm.Ptr);
        var typeInfo = Compilation.GetTypeByMetadataName("System.Reflection.TypeInfo")!;
        var assembly = AssemblyOf(Compilation.GetSpecialType(SpecialType.System_Object));
        return new TypeInfoRecord
        {
            Fields = [mt, MetadataMethodTable(typeInfo), none, none, none],
            Namespace = "System", Assembly = assembly,
            Flags = TI.Class | TI.Sealed | TI.NotPublic | TI.TypeDefinition | TI.ReferenceType,
            Rank = 0, Variance = 0, Interfaces = ClrInterfaceOrder(typeInfo, out _),
        };
    }

    private static readonly SpecialType[] s_boxedPrimitives =
    [
        SpecialType.System_Int32, SpecialType.System_Int64, SpecialType.System_UInt32, SpecialType.System_UInt64,
        SpecialType.System_Int16, SpecialType.System_UInt16, SpecialType.System_Byte, SpecialType.System_SByte,
        SpecialType.System_Double, SpecialType.System_Single, SpecialType.System_Boolean, SpecialType.System_Char,
        SpecialType.System_IntPtr, SpecialType.System_UIntPtr,
    ];

    private static readonly (string Table, string Type)[] s_boxedRuntimeTypes =
    [
        ("csrt_Boxed_Decimal_MT", "System.Decimal"), ("csrt_Boxed_TimeSpan_MT", "System.TimeSpan"),
        ("csrt_Boxed_DateTime_MT", "System.DateTime"),
        ("csrt_Boxed_Int128_MT", "System.Int128"), ("csrt_Boxed_UInt128_MT", "System.UInt128"),
    ];

    /// <summary>The method table reflection hands out for a type (typeof's), without requiring a runtime TypeHandle.</summary>
    internal LLVMValueRef MetadataMethodTable(ITypeSymbol type)
    {
        _metadataMethodTableDepth++;
        try { return TypeMethodTable(type, null!); }
        finally { _metadataMethodTableDepth--; }
    }

    /// <summary>The Type object of a generic parameter: name only ("T"), described by the metadata table.</summary>
    private LLVMValueRef GenericParameterMethodTable(INamedTypeSymbol owner, int position)
    {
        var parameters = ChainArguments(owner);
        var parameter = (ITypeParameterSymbol)parameters[position];
        var key = "typeparam:" + IdentityKey(owner) + ":" + position;
        if (_arrayMethodTables.TryGetValue(key, out var existing)) return existing;
        return _arrayMethodTables[key] = CreateGenericParameterMethodTable(owner, null, parameter, position);
    }

    private LLVMValueRef GenericParameterMethodTable(IMethodSymbol ownerMethod, int position)
    {
        var key = (ownerMethod, position);
        if (_methodGenericParamTables.TryGetValue(key, out var existing)) return existing;
        var parameter = ownerMethod.TypeParameters[position];
        return _methodGenericParamTables[key] = CreateGenericParameterMethodTable(ownerMethod.ContainingType, ownerMethod, parameter, position);
    }

    private LLVMValueRef CreateGenericParameterMethodTable(INamedTypeSymbol owner, IMethodSymbol? ownerMethod, ITypeParameterSymbol parameter, int position)
    {
        var (paramMtName, paramMtNameFlag) = MtNameField(parameter.Name, preferRelroFree: true);
        var init = Llvm.ConstStruct(LlvmContext.Null(Llvm.Ptr), paramMtName, Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstUInt(Llvm.I32, paramMtNameFlag),
            LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0));
        var global = Module.AddGlobal("csrt.typeparam." + parameter.Name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        RegisterTypeMethodTable(global, new GenericParameter(owner, parameter, position, ownerMethod));
        return global;
    }

    private TypeInfoRecord TypeInfoRecordFor(LLVMValueRef mt, object described)
    {
        if (described is DisplayClassType displayClass) return DisplayClassRecord(mt, displayClass);
        if (described is SynthesizedType synthesized) return SynthesizedRecord(mt, synthesized);
        if (described is RuntimeTypeMarker) return RuntimeTypeRecord(mt);
        var none = LlvmContext.Null(Llvm.Ptr);
        LLVMValueRef baseMt = none, element = none, definition = none, declaring = none;
        IReadOnlyList<LLVMValueRef> arguments = [];
        string? namespaceName = null, assembly = null;
        int rank = 0, variance = 0;
        ulong flags;
        IReadOnlyList<object> interfaces = [];

        if (described is GenericParameter gp)
        {
            var p = gp.Parameter;
            var valueType = p.HasValueTypeConstraint || p.HasUnmanagedTypeConstraint;
            flags = TI.GenericParameter | TI.ContainsGenericParameters | TI.Public | TI.Nested | TI.Visible
                | (gp.OwnerMethod is null ? TI.GenericTypeParameter : TI.GenericMethodParameter)
                | (valueType ? TI.ValueType : TI.Class) | (p.IsReferenceType ? TI.ReferenceType : 0);
            var constraint = valueType ? Compilation.GetSpecialType(SpecialType.System_ValueType)
                : p.ConstraintTypes.FirstOrDefault(c => c.TypeKind == TypeKind.Class) ?? Compilation.GetSpecialType(SpecialType.System_Object);
            if (TypeSubstitution.IsOpen(constraint)) flags |= TI.NoHierarchy;
            else baseMt = MetadataMethodTable(constraint);
            declaring = MetadataMethodTable(gp.Owner);
            rank = gp.Position;
            variance = gp.OwnerMethod is not null
                ? GenericParameterAttributes(p)
                : GenericParameterAttributes((ITypeParameterSymbol)ChainArguments((INamedTypeSymbol)CoreLib.Unmap(gp.Owner))[gp.Position]);
            namespaceName = NamespaceOf(gp.Owner);
            assembly = AssemblyOf(gp.Owner);
        }
        else
        {
            var type = RealType((ITypeSymbol)described);
            flags = TypeFlags(type);
            assembly = AssemblyOf(type);
            switch (type)
            {
                case IArrayTypeSymbol array:
                    baseMt = MetadataMethodTable(Compilation.GetSpecialType(SpecialType.System_Array));
                    element = MetadataMethodTable(array.ElementType);
                    rank = array.Rank;
                    // System.Array's interfaces; IList<T> & co. are answered from the element type
                    // (CSRT_TI_ARRAY_INTERFACE in type.c), covariance included.
                    // GetInterfaces lists them too for a one-dimensional array (T[]: IList`1, ICollection`1,
                    // IEnumerable`1, IReadOnlyList`1, IReadOnlyCollection`1 after Array's own).
                    var arrayInterfaces = new List<object>(ClrInterfaceOrder(Compilation.GetSpecialType(SpecialType.System_Array), out var arrayExact));
                    if (!arrayExact) flags |= TI.InterfacesInexact;
                    if (array.IsSZArray && array.ElementType is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol)
                        foreach (var generic in new[] { SpecialType.System_Collections_Generic_IList_T, SpecialType.System_Collections_Generic_ICollection_T,
                                     SpecialType.System_Collections_Generic_IEnumerable_T, SpecialType.System_Collections_Generic_IReadOnlyList_T,
                                     SpecialType.System_Collections_Generic_IReadOnlyCollection_T })
                            arrayInterfaces.Add(Compilation.GetSpecialType(generic).Construct(array.ElementType));
                    interfaces = arrayInterfaces;
                    // No generic arguments, as NativeAOT (the JIT reports the innermost element type's).
                    break;
                case IPointerTypeSymbol pointer:
                    element = MetadataMethodTable(pointer.PointedAtType);
                    break;
                case IFunctionPointerTypeSymbol:
                    break;
                case INamedTypeSymbol named:
                {
                    // An enum's `element` is its underlying type (Type.GetEnumUnderlyingType; GetElementType is null).
                    if (named is { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlyingType }) element = MetadataMethodTable(underlyingType);
                    if (named.TypeKind != TypeKind.Interface && named.BaseType is { } baseType)
                    {
                        if (TypeSubstitution.IsOpen(baseType)) flags |= TI.NoHierarchy;
                        else baseMt = MetadataMethodTable(baseType);
                    }
                    if (named.AllInterfaces.Any(TypeSubstitution.IsOpen)) flags |= TI.NoInterfaces;
                    else
                    {
                        interfaces = ClrInterfaceOrder(named, out var exact);
                        // The framework's list couldn't be read faithfully: Type.GetInterfaces() says so (csrt).
                        if (!exact) flags |= TI.InterfacesInexact;
                    }
                    var chain = ChainArguments(named);
                    if (chain.Count > 0)
                    {
                        definition = MetadataMethodTable(named.OriginalDefinition);
                        var owner = named.OriginalDefinition;
                        arguments = IsDef(named)
                            ? [.. chain.Select((_, i) => GenericParameterMethodTable(owner, i))]
                            : [.. chain.Select(MetadataMethodTable)];
                        if (!IsDef(named)) variance = VarianceBits(named.OriginalDefinition, chain.Count - named.TypeParameters.Length);
                    }
                    if (named.ContainingType is { } outer) declaring = MetadataMethodTable(outer.OriginalDefinition);
                    if (TypeMapper.IsNullable(named) && !TypeSubstitution.IsOpen(named))
                    {
                        // Store the exact LLVM payload offset inside { i8 hasValue, T value } so csrt_runtime_box never guesses from size.
                        try { rank = checked((int)Types.Target.OffsetOf(Types.Value(named), 1)); }
                        catch (CompileError) { }
                    }
                    break;
                }
            }
        }
        return new TypeInfoRecord
        {
            Fields = [mt, baseMt, element, definition, declaring], Arguments = arguments,
            Namespace = namespaceName, Assembly = assembly, Flags = flags,
            Rank = rank, Variance = variance, Interfaces = interfaces,
        };
    }

    /// <summary>
    /// csrt_TypeInfo.variance of an instantiation: 2 bits for each of the first 16 arguments (the type's own follow
    /// <paramref name="offset"/> of its declaring types'); csrt asks the definition's parameters about the rest.
    /// </summary>
    private static int VarianceBits(INamedTypeSymbol definition, int offset)
    {
        var variance = 0;
        for (var k = 0; k < definition.TypeParameters.Length && offset + k < 16; k++)
            variance |= definition.TypeParameters[k].Variance switch { VarianceKind.Out => 1, VarianceKind.In => 2, _ => 0 } << (2 * (offset + k));
        return variance;
    }

    /// <summary>System.Reflection.GenericParameterAttributes as the compiler writes them in metadata.</summary>
    private static int GenericParameterAttributes(ITypeParameterSymbol p) =>
        p.Variance switch { VarianceKind.Out => 1, VarianceKind.In => 2, _ => 0 }
        | (p.HasReferenceTypeConstraint ? 4 : 0)
        | (p.HasValueTypeConstraint || p.HasUnmanagedTypeConstraint ? 8 | 16 : 0) // struct (and unmanaged) also says new()
        | (p.HasConstructorConstraint ? 16 : 0)
        | (p.AllowsRefLikeType ? 32 : 0);

    private static readonly string[] s_arrayInterfaces =
    [
        "System.Collections.Generic.IList`1", "System.Collections.Generic.ICollection`1", "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.IReadOnlyList`1", "System.Collections.Generic.IReadOnlyCollection`1",
    ];

    /// <summary>csrt_TypeInfo flags (csrt.h, CSRT_TI_*).</summary>
    private static class TI
    {
        public const ulong Class = 1 << 0, ValueType = 1 << 1, Enum = 1 << 2, Array = 1 << 3, Primitive = 1 << 4, Abstract = 1 << 5,
            Sealed = 1 << 6, Interface = 1 << 7, Public = 1 << 8, NotPublic = 1 << 9, Nested = 1 << 10, NestedPublic = 1 << 11,
            NestedPrivate = 1 << 12, NestedAssembly = 1 << 13, NestedFamily = 1 << 14, NestedFamOrAssem = 1 << 15,
            NestedFamAndAssem = 1 << 16, Visible = 1 << 17, GenericType = 1 << 18, GenericDefinition = 1 << 19,
            ConstructedGeneric = 1 << 20, GenericParameter = 1 << 21, ContainsGenericParameters = 1 << 22, Pointer = 1 << 23,
            SZArray = 1 << 24, VariableBoundArray = 1 << 25, TypeDefinition = 1 << 26, ByRefLike = 1 << 27, Nullable = 1 << 28,
            HasElementType = 1 << 29;
        public const ulong ReferenceType = 1UL << 32, NoHierarchy = 1UL << 33, Serializable = 1UL << 34,
            ArrayInterface = 1UL << 35, NoInterfaces = 1UL << 36, InterfacesInexact = 1UL << 37;
        public const ulong MetadataSerializable = 1UL << 31, BeforeFieldInit = 1UL << 38, SequentialLayout = 1UL << 39, ExplicitLayout = 1UL << 44, SpecialName = 1UL << 47,
            AttributesEmpty = 1UL << 48, AttributesEmptyInherited = 1UL << 49, NoEeType = 1UL << 50,
            GenericTypeParameter = 1UL << 51, GenericMethodParameter = 1UL << 52, NotByName = 1UL << 53;
        public const int ElementClassShift = 40, StringFormatShift = 45, RankShift = 54;
    }

    private readonly HashSet<INamedTypeSymbol> _typeTestedClasses = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _lookupVisibleClasses = new(SymbolEqualityComparer.Default);

    internal void NoteTypeTestedClass(ITypeSymbol type)
    {
        if (IsCanonDependent(type) || RealType(type) is not INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } cls)
            return;
        for (INamedTypeSymbol? cur = cls; cur is not null && cur.SpecialType == SpecialType.None; cur = cur.BaseType)
        {
            var real = RealType(cur) as INamedTypeSymbol ?? cur;
            if (!_typeTestedClasses.Add(real)) break;
        }
    }

    internal void NoteLookupVisibleClass(ITypeSymbol type)
    {
        if (RealType(type) is INamedTypeSymbol cls)
            _lookupVisibleClasses.Add(cls);
    }

    private bool IsTypeTestedClass(INamedTypeSymbol cls) =>
        RealType(cls) is INamedTypeSymbol real && _typeTestedClasses.Contains(real);

    private bool IsLookupVisibleClass(INamedTypeSymbol cls, HashSet<INamedTypeSymbol> containers)
    {
        var real = RealType(cls);
        if (_reflectionVisibleTypes.Contains(real) || _damMarks.ContainsKey(real)
            || _damNames.ContainsKey(real) || _damSignatures.ContainsKey(real))
            return true;
        if (real is INamedTypeSymbol rn)
        {
            if (_constructedExactClasses.Contains(rn) || _lookupVisibleClasses.Contains(rn) || containers.Contains(rn)) return true;
            if (rn.IsGenericType && (_reflectionVisibleTypes.Contains(RealType(rn.OriginalDefinition))
                || _lookupVisibleClasses.Contains(rn.OriginalDefinition) || containers.Contains(rn.OriginalDefinition))) return true;
        }
        return false;
    }

    /// <summary>The Type property a flag answers, by getter name (BclValueTypes.Reflection.cs).</summary>
    internal static readonly IReadOnlyDictionary<string, ulong> TypeFlagProperties = new Dictionary<string, ulong>
    {
        ["IsClass"] = TI.Class, ["IsValueType"] = TI.ValueType, ["IsEnum"] = TI.Enum, ["IsArray"] = TI.Array,
        ["IsPrimitive"] = TI.Primitive, ["IsAbstract"] = TI.Abstract, ["IsSealed"] = TI.Sealed, ["IsInterface"] = TI.Interface,
        ["IsPublic"] = TI.Public, ["IsNotPublic"] = TI.NotPublic, ["IsNested"] = TI.Nested, ["IsNestedPublic"] = TI.NestedPublic,
        ["IsNestedPrivate"] = TI.NestedPrivate, ["IsNestedAssembly"] = TI.NestedAssembly, ["IsNestedFamily"] = TI.NestedFamily,
        ["IsNestedFamORAssem"] = TI.NestedFamOrAssem, ["IsNestedFamANDAssem"] = TI.NestedFamAndAssem, ["IsVisible"] = TI.Visible,
        ["IsGenericType"] = TI.GenericType, ["IsGenericTypeDefinition"] = TI.GenericDefinition,
        ["IsConstructedGenericType"] = TI.ConstructedGeneric, ["IsGenericParameter"] = TI.GenericParameter,
        ["IsGenericTypeParameter"] = TI.GenericTypeParameter, ["IsGenericMethodParameter"] = TI.GenericMethodParameter,
        ["ContainsGenericParameters"] = TI.ContainsGenericParameters,
        ["IsPointer"] = TI.Pointer, ["IsSZArray"] = TI.SZArray, ["IsVariableBoundArray"] = TI.VariableBoundArray,
        ["IsTypeDefinition"] = TI.TypeDefinition, ["IsByRefLike"] = TI.ByRefLike, ["HasElementType"] = TI.HasElementType,
        ["IsSerializable"] = TI.Serializable,
    };

    private ulong TypeFlags(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return TI.Class | TI.Public | TI.Sealed | TI.Array | TI.HasElementType | TI.ReferenceType | TI.Serializable | TI.MetadataSerializable
                    | (array.IsSZArray ? TI.SZArray : TI.VariableBoundArray) | (IsVisible(array.ElementType) ? TI.Visible : 0);
            case IPointerTypeSymbol pointer:
                return TI.Class | TI.Public | TI.Pointer | TI.HasElementType | (IsVisible(pointer.PointedAtType) ? TI.Visible : 0);
            case IFunctionPointerTypeSymbol fp:
                return TI.Class | TI.Public
                    | (TypeSubstitution.IsOpen(fp) ? TI.ContainsGenericParameters : 0)
                    | (IsVisible(fp) ? TI.Visible : 0);
            case INamedTypeSymbol named:
            {
                ulong f = 0;
                if (named.TypeKind == TypeKind.Interface) f |= TI.Interface | TI.Abstract;
                else if (named.IsValueType) f |= TI.ValueType;
                else f |= TI.Class;
                if (named.TypeKind == TypeKind.Enum) f |= TI.Enum;
                if (named.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
                    or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
                    or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
                    or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
                    f |= TI.Primitive;
                if (named.IsAbstract || named.IsStatic) f |= TI.Abstract;
                if (named.TypeKind != TypeKind.Interface && (named.IsSealed || named.IsStatic || named.IsValueType || named.TypeKind == TypeKind.Delegate))
                    f |= TI.Sealed;
                if (named.ContainingType is null)
                    f |= IsPublicType(named) ? TI.Public : TI.NotPublic;
                else
                    f |= TI.Nested | NestedAccessibility(named) switch
                    {
                        Accessibility.Public => TI.NestedPublic,
                        Accessibility.Private => TI.NestedPrivate,
                        Accessibility.Internal => TI.NestedAssembly,
                        Accessibility.Protected => TI.NestedFamily,
                        Accessibility.ProtectedOrInternal => TI.NestedFamOrAssem,
                        Accessibility.ProtectedAndInternal => TI.NestedFamAndAssem,
                        _ => 0,
                    };
                if (IsVisible(named)) f |= TI.Visible;
                if (ChainArguments(named).Count > 0)
                    f |= TI.GenericType | (IsDef(named) ? TI.GenericDefinition : TI.ConstructedGeneric);
                if (IsDef(named)) f |= TI.TypeDefinition;
                if (TypeSubstitution.IsOpen(named)) f |= TI.ContainsGenericParameters;
                if (named.IsRefLikeType) f |= TI.ByRefLike;
                if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) f |= TI.Nullable;
                if (named.IsReferenceType) f |= TI.ReferenceType;
                if (IsSerializable(named)) f |= TI.Serializable;
                f |= MetadataFlags(named);
                if (!IsDef(named) && s_arrayInterfaces.Contains(Mangler.MetadataName(named.OriginalDefinition))) f |= TI.ArrayInterface;
                f |= (ulong)ElementClass(named) << TI.ElementClassShift;
                return f;
            }
            default:
                return 0;
        }
    }

    /// <summary>
    /// The TypeAttributes bits no other flag answers: from metadata for a type that has it (an IL type's own, a framework type's
    /// implementation), as the C# compiler writes them for a source type.
    /// </summary>
    private ulong MetadataFlags(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        if (_metadataFlagsDef.TryGetValue(definition, out var cached)) return cached;
        System.Reflection.TypeAttributes attributes = 0;
        if (definition.DeclaringSyntaxReferences.IsEmpty)
        {
            if (Il.OwnerOf(definition) is { } il && definition.MetadataToken != 0)
                attributes = il.Reader.GetTypeDefinition((System.Reflection.Metadata.TypeDefinitionHandle)System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(definition.MetadataToken)).Attributes;
            else if (definition.ContainingAssembly is { } assembly
                && Frontend.FrameworkAttributes.TypeAttributesOf(assembly.Name, MetadataFullName(definition)) is { } framework)
                attributes = framework;
            else if (definition is { IsValueType: true, TypeKind: not TypeKind.Enum }) attributes = System.Reflection.TypeAttributes.SequentialLayout;
        }
        else
        {
            if (definition.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface && !definition.StaticConstructors.Any(c => !c.IsImplicitlyDeclared))
                attributes |= System.Reflection.TypeAttributes.BeforeFieldInit;
#pragma warning disable SYSLIB0050 // ECMA-335 TypeAttributes.Serializable metadata flag inspection
            if (definition.IsSerializable) attributes |= System.Reflection.TypeAttributes.Serializable;
#pragma warning restore SYSLIB0050
            if (definition.TypeKind == TypeKind.Struct) attributes |= System.Reflection.TypeAttributes.SequentialLayout;
            foreach (var attribute in definition.GetAttributes())
                switch (attribute.AttributeClass?.ToDisplayString())
                {
                    case "System.Runtime.InteropServices.StructLayoutAttribute" when attribute.ConstructorArguments is [{ Value: { } kind }]:
                        attributes &= ~System.Reflection.TypeAttributes.LayoutMask;
                        attributes |= Convert.ToInt32(kind, System.Globalization.CultureInfo.InvariantCulture) switch
                        {
                            0 => System.Reflection.TypeAttributes.SequentialLayout, 2 => System.Reflection.TypeAttributes.ExplicitLayout, _ => 0,
                        };
                        attributes |= attribute.NamedArguments.FirstOrDefault(n => n.Key == "CharSet").Value.Value switch
                        {
                            3 => System.Reflection.TypeAttributes.UnicodeClass, 4 => System.Reflection.TypeAttributes.AutoClass, _ => 0,
                        };
                        break;
                    case "System.Runtime.CompilerServices.SpecialNameAttribute": attributes |= System.Reflection.TypeAttributes.SpecialName; break;
                }
        }
#pragma warning disable SYSLIB0050 // ECMA-335 TypeAttributes.Serializable metadata flag inspection
        return _metadataFlagsDef[definition] = ((attributes & System.Reflection.TypeAttributes.Serializable) != 0 ? TI.MetadataSerializable : 0)
#pragma warning restore SYSLIB0050
            | ((attributes & System.Reflection.TypeAttributes.BeforeFieldInit) != 0 ? TI.BeforeFieldInit : 0)
            | ((attributes & System.Reflection.TypeAttributes.SpecialName) != 0 ? TI.SpecialName : 0)
            | ((attributes & System.Reflection.TypeAttributes.LayoutMask) switch
            {
                System.Reflection.TypeAttributes.SequentialLayout => TI.SequentialLayout,
                System.Reflection.TypeAttributes.ExplicitLayout => TI.ExplicitLayout,
                _ => 0UL,
            })
            | (ulong)((int)(attributes & System.Reflection.TypeAttributes.StringFormatMask) >> 16) << TI.StringFormatShift;
    }

    /// <summary>
    /// Type.IsSerializable (#104), as .NET's: the [Serializable] flag of the type's metadata, or a type that is or derives from System.Enum or
    /// System.Delegate (every enum and delegate type, which .NET counts as serializable whatever their flags say).
    /// </summary>
    private bool IsSerializable(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        if (_isSerializableDef.TryGetValue(definition, out var cached)) return cached;
        if (definition.IsSerializable) return _isSerializableDef[definition] = true;
        // A framework type bound from a reference assembly: the implementation's flag (Frontend.FrameworkAttributes.IsSerializable).
        if (definition.DeclaringSyntaxReferences.IsEmpty && definition.ContainingAssembly is { } assembly && Il.OwnerOf(definition) is null
            && Frontend.FrameworkAttributes.IsSerializable(assembly.Name, MetadataFullName(definition)))
            return _isSerializableDef[definition] = true;
        for (ITypeSymbol? t = definition; t is not null; t = t.BaseType)
            if (t.SpecialType is SpecialType.System_Enum or SpecialType.System_Delegate) return _isSerializableDef[definition] = true;
        return _isSerializableDef[definition] = false;
    }

    /// <summary>"Ns.Outer+Inner`1": a type's full name as metadata stores it.</summary>
    private static string MetadataFullName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? MetadataFullName(outer) + "+" + type.MetadataName
            : type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + type.MetadataName : type.MetadataName;

    /// <summary>Primitives that share array storage: int[] and uint[] (and enums over int) are castable to each other.</summary>
    private static int ElementClass(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } ? ElementClass(underlying) : type.SpecialType switch
        {
            SpecialType.System_SByte or SpecialType.System_Byte => 1,
            SpecialType.System_Int16 or SpecialType.System_UInt16 => 2,
            SpecialType.System_Int32 or SpecialType.System_UInt32 => 3,
            SpecialType.System_Int64 or SpecialType.System_UInt64 => 4,
            SpecialType.System_IntPtr or SpecialType.System_UIntPtr => 5,
            _ => 0,
        };

    /// <summary>Type.IsVisible: public all the way out, and so are the type arguments.</summary>
    /// <summary>
    /// A nested type's accessibility, read from the assembly's own metadata (the binding compilation may see a private nested type as internal).
    /// </summary>
    private Accessibility NestedAccessibility(INamedTypeSymbol type)
    {
        if (type.DeclaredAccessibility == Accessibility.Internal && Il.OwnerOf(type) is { IsCoreLib: false } owner && type.OriginalDefinition is { } definition)
            return (owner.AttributesOf(definition) & System.Reflection.TypeAttributes.VisibilityMask) switch
            {
                System.Reflection.TypeAttributes.NestedPrivate => Accessibility.Private,
                System.Reflection.TypeAttributes.NestedFamily => Accessibility.Protected,
                System.Reflection.TypeAttributes.NestedFamANDAssem => Accessibility.ProtectedAndInternal,
                _ => Accessibility.Internal,
            };
        return type.DeclaredAccessibility;
    }

    /// <summary>
    /// Public, as .NET declares it: an implementation's type that the reference pack also defines is bound non-public (Frontend/ImplementationTwin.cs)
    /// and is the public System.Uri all the same.
    /// </summary>
    private static bool IsPublicType(INamedTypeSymbol named) => named.DeclaredAccessibility == Accessibility.Public
        || (named.ContainingType is null && Frontend.ImplementationTwin.Entries.Count > 0 && Frontend.ImplementationTwin.Serves(Mangler.MetadataName(named.OriginalDefinition)));

    private static bool IsVisible(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => IsVisible(array.ElementType),
        IPointerTypeSymbol pointer => IsVisible(pointer.PointedAtType),
        IFunctionPointerTypeSymbol fp => IsVisible(fp.Signature.ReturnType) && fp.Signature.Parameters.All(p => IsVisible(p.Type)),
        ITypeParameterSymbol => true,
        INamedTypeSymbol named => IsPublicType(named)
            && (named.ContainingType is null || IsVisible(named.ContainingType.OriginalDefinition))
            && named.TypeArguments.All(a => a is ITypeParameterSymbol || IsVisible(a)),
        _ => false,
    };

    /// <summary>Type arguments of a type and the types it is nested in, outermost first (the CLR's view).</summary>
    private static List<ITypeSymbol> ChainArguments(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var t = type; t is not null; t = t.ContainingType) chain.Add(t);
        var arguments = new List<ITypeSymbol>();
        for (var i = chain.Count - 1; i >= 0; i--)
            if (!chain[i].TypeArguments.IsEmpty) arguments.AddRange(chain[i].TypeArguments);
        return arguments;
    }

    /// <summary>
    /// A type definition (not constructed). Roslyn's IsDefinition is reference-based, and symbols that
    /// went through nullable annotations (special types from typeof) are wrappers: compare instead.
    /// </summary>
    internal static bool IsDef(INamedTypeSymbol type) => SymbolEqualityComparer.Default.Equals(type, type.OriginalDefinition);

    private static bool IsOpenInstance(ITypeSymbol type) =>
        TypeSubstitution.IsOpen(type) && !(type is INamedTypeSymbol definition && IsDef(definition))
        || type is INamedTypeSymbol named && ChainArguments(named).Any(a => a.TypeKind == TypeKind.Error);

    private static bool HasGenericArguments(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => HasGenericArguments(array.ElementType),
        IPointerTypeSymbol pointer => HasGenericArguments(pointer.PointedAtType),
        INamedTypeSymbol named => ChainArguments(named).Count > 0,
        _ => true,
    };

    private static bool IsCoreLibInternal(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => IsCoreLibInternal(array.ElementType),
        IPointerTypeSymbol pointer => IsCoreLibInternal(pointer.PointedAtType),
        IFunctionPointerTypeSymbol fp => IsCoreLibInternal(fp.Signature.ReturnType) || fp.Signature.Parameters.Any(p => IsCoreLibInternal(p.Type)),
        INamedTypeSymbol named => CoreLib.IsCoreLib(named.OriginalDefinition) || named.TypeArguments.Any(IsCoreLibInternal),
        _ => false,
    };

    private static bool IsFunctionPointerBased(ITypeSymbol type) => type switch
    {
        IFunctionPointerTypeSymbol => true,
        IArrayTypeSymbol array => IsFunctionPointerBased(array.ElementType),
        IPointerTypeSymbol pointer => IsFunctionPointerBased(pointer.PointedAtType),
        _ => false,
    };

    /// <summary>The BCL type a corelib shadow stands for (List&lt;int&gt;.Enumerator for ListImpl&lt;int&gt;.Enumerator).</summary>
    internal ITypeSymbol RealType(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                var element = RealType(array.ElementType);
                return ReferenceEquals(element, array.ElementType) ? array : Compilation.CreateArrayTypeSymbol(element, array.Rank);
            case IPointerTypeSymbol pointer:
                var pointed = RealType(pointer.PointedAtType);
                return ReferenceEquals(pointed, pointer.PointedAtType) ? pointer : Compilation.CreatePointerTypeSymbol(pointed);
            case IFunctionPointerTypeSymbol fp:
                return TypeSubstitution.RewriteFunctionPointer(Compilation, fp, RealType);
            case INamedTypeSymbol named:
                // Rebuilding a definition from its own parameters would make it a constructed type.
                var unmapped = IsDef(named)
                    ? ((INamedTypeSymbol)CoreLib.Unmap(named)).OriginalDefinition
                    : (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(named, Compilation));
                if (unmapped.ContainingType is { } outer && CoreLib.IsCoreLib(unmapped.OriginalDefinition)
                    && RealType(outer) is INamedTypeSymbol realOuter && !ReferenceEquals(realOuter, outer)
                    && realOuter.GetTypeMembers(unmapped.Name, unmapped.Arity).FirstOrDefault() is { } nested)
                    return unmapped.Arity > 0 && !IsDef(unmapped) ? nested.Construct([.. unmapped.TypeArguments.Select(RealType)]) : nested;
                return unmapped;
            default:
                return type;
        }
    }

    /// <summary>
    /// Type.FullName: like the method table's name, but generic arguments are assembly-qualified
    /// ("List`1[[System.Int32, System.Private.CoreLib, ...]]"); null for generic parameters and types
    /// containing them (except definitions). <paramref name="unknown"/> is set when csharpc can't tell.
    /// </summary>
    private string? FullNameOf(ITypeSymbol type, ref bool unknown)
    {
        if (_fullNameCache.TryGetValue(type, out var cached))
        {
            if (cached.Unknown) unknown = true;
            return cached.Name;
        }
        var localUnknown = false;
        string? name;
        switch (type)
        {
            case IArrayTypeSymbol array:
                name = FullNameOf(array.ElementType, ref localUnknown) is { } e ? e + ArraySuffix(array) : null;
                break;
            case IPointerTypeSymbol pointer:
                name = FullNameOf(pointer.PointedAtType, ref localUnknown) is { } p ? p + "*" : null;
                break;
            case IFunctionPointerTypeSymbol:
                name = null;
                break;
            case INamedTypeSymbol named:
            {
                var definition = Mangler.MetadataName(named.OriginalDefinition);
                // A type of a framework slice (ADR 0023) the reference pack doesn't name, such as a private nested type
                // (SemaphoreSlim+TaskNode): the slice copies CoreLib's types under a namespace prefix, so the name is .NET's without it.
                // Any other corelib-internal type has no .NET counterpart.
                // (Mangler.MetadataName already gives the name without the prefix.)
                if (CoreLib.IsCoreLib(named.OriginalDefinition) && !IsSliceType(named.OriginalDefinition)) localUnknown = true;
                var arguments = ChainArguments(named);
                if (arguments.Count == 0 || IsDef(named)) { name = definition; break; }
                if (arguments.Any(TypeSubstitution.IsOpen)) { name = null; break; }
                var parts = new List<string>(arguments.Count);
                foreach (var argument in arguments)
                {
                    var argName = FullNameOf(argument, ref localUnknown);
                    var assembly = AssemblyOf(argument);
                    if (assembly is null) localUnknown = true;
                    parts.Add("[" + argName + ", " + assembly + "]");
                }
                name = definition + "[" + string.Join(",", parts) + "]";
                break;
            }
            default:
                name = null;
                break;
        }
        _fullNameCache[type] = (name, localUnknown);
        if (localUnknown) unknown = true;
        return name;
    }

    private static bool IsSliceType(INamedTypeSymbol type)
    {
        while (type.ContainingType is { } outer) type = outer;
        // Some symbols have no namespace (an error type, a function pointer's signature type): none of them is a slice type.
        return type.ContainingNamespace is { } ns && ns.ToDisplayString().StartsWith(Frontend.UpstreamSlice.Prefix + ".", StringComparison.Ordinal);
    }

    private static string ArraySuffix(IArrayTypeSymbol array) =>
        array.IsSZArray ? "[]" : array.Rank == 1 ? "[*]" : "[" + new string(',', array.Rank - 1) + "]";

    private static string? NamespaceOf(INamedTypeSymbol type)
    {
        while (type.ContainingType is { } outer) type = outer;
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;
    }

    /// <summary>
    /// Type.Assembly.FullName, as .NET reports it at run time; null when csharpc can't tell (then the
    /// program gets a NotSupportedException instead of a wrong answer).
    /// </summary>
    internal string? AssemblyOf(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array: return AssemblyOf(array.ElementType);
            case IPointerTypeSymbol pointer: return AssemblyOf(pointer.PointedAtType);
            case IFunctionPointerTypeSymbol: return AssemblyOf(Compilation.GetSpecialType(SpecialType.System_Object));
            case ITypeParameterSymbol parameter:
                return parameter.ContainingType is { } owner ? AssemblyOf(owner) : null;
            case INamedTypeSymbol named:
            {
                var origDef = named.OriginalDefinition;
                if (_assemblyOfDef.TryGetValue(origDef, out var cachedAssembly)) return cachedAssembly;
                var definition = RealType(origDef) is INamedTypeSymbol real ? real.OriginalDefinition : origDef;
                // A type of the upstream slice is CoreLib's own, cut out of System.Private.CoreLib (EventSource's manifest builder asks an internal
                // event source such as RuntimeEventSource for its assembly, #455).
                if (IsSliceType(definition) && !SymbolEqualityComparer.Default.Equals(definition, Compilation.GetSpecialType(SpecialType.System_Object)))
                    return _assemblyOfDef[origDef] = AssemblyOf(Compilation.GetSpecialType(SpecialType.System_Object));
                if (CoreLib.IsCoreLib(definition)) return _assemblyOfDef[origDef] = null;
                var assembly = definition.ContainingAssembly;
                if (assembly is null) return _assemblyOfDef[origDef] = null;
                if (SymbolEqualityComparer.Default.Equals(assembly, Compilation.Assembly)) return _assemblyOfDef[origDef] = ProgramAssemblyName(definition);
                if (Il.Contains(assembly)) return _assemblyOfDef[origDef] = assembly.Identity.GetDisplayName();
                // A reference assembly: follow the shared framework's type forwards (List<T> is in
                // System.Collections.dll's reference assembly but System.Private.CoreLib at run time).
                var top = definition;
                while (top.ContainingType is { } outer) top = outer;
                var ns = top.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : "";
                return _assemblyOfDef[origDef] = SharedFramework.DefiningAssembly(Frontend.TwinReference.OriginalName(assembly.Identity.Name), ns, top.MetadataName);
            }
            default:
                return null;
        }
    }

    /// <summary>"name, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" for the program's own types.</summary>
    internal string? ProgramAssemblyName(ISymbol? symbol)
    {
        if (MainIl is not null) return MainIl.Symbol.Identity.GetDisplayName();
        var unit = AssemblyUnitOf(symbol);
        var name = unit?.IsRoot != false ? Compilation.AssemblyName ?? unit?.Name : unit.Name;
        var version = unit is null ? "1.0.0.0" : unit.Version;
        if (version == "source")
        {
            // No SDK-generated [AssemblyVersion]: the program's own, or 0.0.0.0 (unless it is in another
            // project of the build, whose attributes this compilation doesn't see).
            if (unit is { IsRoot: false }) return null;
            version = Compilation.Assembly.Identity.Version.ToString();
        }
        return name is null || version is null ? null : $"{name}, Version={version}, Culture=neutral, PublicKeyToken=null";
    }
}
