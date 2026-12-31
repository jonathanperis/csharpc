using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Member reflection as NativeAOT does it (docs/adr/0018-reflection-metadata.md): metadata for
/// constructors, methods, their parameters and custom attributes is generated at compile time for the
/// types that reach a [DynamicallyAccessedMembers] location — a generic parameter so annotated
/// instantiated with the type, or `typeof(T)` passed straight to an annotated Type parameter — and only
/// when the program can read it (a Type.GetConstructors()-like member is lowered: the table global is
/// requested). Invocation goes through a generated stub per member. Open generic registrations
/// (`Singleton(typeof(IOptions&lt;&gt;), typeof(OptionsManager&lt;&gt;))`) get the closed instantiations the
/// program can request (the service types it has method tables for), so MakeGenericType finds them.
/// The tables are csrt_ReflectionInfo &amp; co. (src/runtime/csrt.h), read by corelib/Reflection/Members.cs.
/// </summary>
public sealed partial class ModuleCodeGen
{
    // DynamicallyAccessedMemberTypes values csharpc keeps metadata for.
    internal const int DamPublicParameterlessConstructor = 0x1, DamPublicConstructors = 0x3, DamNonPublicConstructors = 0x4,
        DamPublicMethods = 0x8, DamNonPublicMethods = 0x10, DamPublicFields = 0x20, DamNonPublicFields = 0x40,
        DamPublicProperties = 0x200, DamNonPublicProperties = 0x400, DamPublicEvents = 0x800, DamNonPublicEvents = 0x1000;
    internal const int DamConstructors = DamPublicConstructors | DamNonPublicConstructors, DamMethods = DamPublicMethods | DamNonPublicMethods,
        DamProperties = DamPublicProperties | DamNonPublicProperties, DamFields = DamPublicFields | DamNonPublicFields,
        DamEvents = DamPublicEvents | DamNonPublicEvents;

    // CSRT_RI_* (csrt.h)
    private const uint RiPublicConstructors = 1, RiNonPublicConstructors = 2, RiPublicMethods = 4, RiNonPublicMethods = 8,
        RiPublicProperties = 32, RiNonPublicProperties = 64, RiPublicFields = 256, RiNonPublicFields = 512,
        RiPublicEvents = 1024, RiNonPublicEvents = 2048;

    private readonly Dictionary<ITypeSymbol, int> _damMarks = new(SymbolEqualityComparer.Default);
    private readonly Queue<ITypeSymbol> _damQueue = new();
    // typeof(X).GetMethod("Name") / GetProperty("Name"): only the members with that name (ILLink's rule).
    private readonly Dictionary<ITypeSymbol, List<(int Kinds, string Name)>> _damNames = new(SymbolEqualityComparer.Default);
    private readonly Queue<(ITypeSymbol Type, int Kinds, string Name)> _damNamedQueue = new();
    private readonly HashSet<ISymbol> _damInstantiations = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, List<(int Kinds, string Name)>> _openNamed = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, int> _closedGenericSiblingMarks = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<(int Kinds, string Name)>> _closedGenericSiblingNames = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, ReflectionEntry> _reflectionEntries = new(SymbolEqualityComparer.Default);
    private readonly List<ReflectionEntry> _reflectionOrder = [];
    // Open generic registrations: service definition -> implementation definitions (with what they keep).
    private readonly Dictionary<INamedTypeSymbol, List<(INamedTypeSymbol Implementation, int Kinds)>> _openGenericPairs = new(SymbolEqualityComparer.Default);
    private int _closedServicesScanned;
    private LLVMValueRef _reflectionTable, _delegateMethodTable, _virtualDelegateMethodTable, _delegateSignatureTable, _defaultMemberTable, _interfaceMapTable, _genericMethodTable;
    private int _interfaceMapsScanned, _valueTypeOpenScanned, _genericMethodTypesScanned, _genericMethodFunctionsScanned, _genericMethodProgramTypeOfsScanned, _genericMethodRootsScanned, _genericMethodInstantiatedScanned;
    private readonly HashSet<(nint TargetMt, nint IfaceMt)> _interfaceMapSeen = [];
    private readonly List<(LLVMValueRef TargetMt, LLVMValueRef IfaceMt, List<LLVMValueRef> IfaceMethods, List<LLVMValueRef> TargetMethods)> _interfaceMaps = [];
    private readonly Dictionary<IMethodSymbol, (LLVMValueRef Global, MethodRecordData Record)> _deferredMethodGlobals = new(SymbolEqualityComparer.Default);
    private readonly List<MethodRecordData> _valueTypeOpenRecords = [];
    private readonly List<IMethodSymbol> _genericMethodDefinitions = [];
    private readonly HashSet<IMethodSymbol> _genericMethodDefSeen = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _genericMethodDefRowsAdded = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _genericMethodDefsClosed = new(SymbolEqualityComparer.Default);
    private readonly HashSet<(IMethodSymbol Def, IMethodSymbol Closed)> _genericMethodKeys = new(new GenericMethodKeyComparer());
    private bool _hasMakeGenericMethod;
    private readonly List<(LLVMValueRef DefId, LLVMValueRef DefGlobal, List<LLVMValueRef> ArgMts, LLVMValueRef ClosedId, LLVMValueRef ClosedGlobal)> _genericMethods = [];
    private readonly HashSet<ITypeSymbol> _programTypeOfs = new(SymbolEqualityComparer.Default);
    private readonly List<ITypeSymbol> _programTypeOfOrder = [];
    internal IReadOnlyList<ITypeSymbol> ProgramTypeOfs => _programTypeOfOrder;
    private readonly HashSet<IMethodSymbol> _speculativeGenericMethods = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _nonSpeculativeMethods = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, List<IMethodSymbol>> _speculativeCallees = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, List<ITypeSymbol>> _deferredSpeculativeTypeOfs = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, Dictionary<(string Name, int ParamCount, int GenCount), int>?> _frameworkInterfaceOrder = new(SymbolEqualityComparer.Default);
    // Delegate types the program names (typeof(D)): MethodInfo.CreateDelegate checks a method against their Invoke.
    private readonly HashSet<INamedTypeSymbol> _delegateSignatureTypes = new(SymbolEqualityComparer.Default);
    private readonly Queue<INamedTypeSymbol> _delegateSignatureQueue = new();
    private readonly List<(LLVMValueRef Mt, LLVMValueRef Return, List<LLVMValueRef> Parameters, uint ByRefMask)> _delegateSignatures = [];

    private sealed class GenericMethodKeyComparer : IEqualityComparer<(IMethodSymbol Def, IMethodSymbol Closed)>
    {
        public bool Equals((IMethodSymbol Def, IMethodSymbol Closed) x, (IMethodSymbol Def, IMethodSymbol Closed) y) =>
            SymbolEqualityComparer.Default.Equals(x.Def, y.Def) && SymbolEqualityComparer.Default.Equals(x.Closed, y.Closed);
        public int GetHashCode((IMethodSymbol Def, IMethodSymbol Closed) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Def), SymbolEqualityComparer.Default.GetHashCode(obj.Closed));
    }
    private readonly Dictionary<IMethodSymbol, MethodRecordData> _methodRecords = new(SymbolEqualityComparer.Default);
    // By function name: an IL method that fails to compile is replaced by a stub of the same name (its old value is deleted).
    private readonly Dictionary<nint, (LLVMValueRef Fn, IMethodSymbol Method, bool SourceLambda, string Name)> _delegateCreations = [];
    private readonly Dictionary<nint, (string Fn, MethodRecordData Record)> _delegateMethods = [];
    private readonly HashSet<nint> _delegateDescribed = [];
    private readonly Dictionary<IMethodSymbol, List<ClassLayout>> _virtualDelegateRoots = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<(int Slot, string? Instantiation)>> _interfaceDelegateSlots = new(SymbolEqualityComparer.Default);
    private readonly List<(LLVMValueRef DispatcherFn, IMethodSymbol Target)> _genericVirtualDelegateMethods = [];
    private readonly HashSet<nint> _genericVirtualDelegateFnHandles = [];
    private readonly HashSet<IMethodSymbol> _genericVirtualDelegateRoots = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(nint TargetMt, string Fn), (LLVMValueRef TargetMt, string Fn, MethodRecordData Record)> _virtualDelegateMethods = [];
    private readonly HashSet<(nint TargetMt, string Fn)> _virtualDelegateDescribed = [];
    private SyntaxNode? _reflectionSyntax;

    private const uint MemberRiMask = RiPublicConstructors | RiNonPublicConstructors
        | RiPublicMethods | RiNonPublicMethods
        | RiPublicProperties | RiNonPublicProperties
        | RiPublicFields | RiNonPublicFields
        | RiPublicEvents | RiNonPublicEvents;

    private sealed class ReflectionEntry
    {
        public required ITypeSymbol Type;
        public required LLVMValueRef Mt;
        public uint Described;
        public uint Complete; // the Described kinds listed in full (the others: only members asked for by name)
        public bool PublicParameterlessCtorDescribed; // DamPublicParameterlessConstructor (0x1) kept without full DamPublicConstructors (0x3)
        public HashSet<ISymbol> Listed = new(SymbolEqualityComparer.Default); // the constructors and methods listed so far
        public HashSet<ISymbol> ListedBackingFields = new(SymbolEqualityComparer.Default); // field-like events whose backing field is listed
        public HashSet<string> SyntheticKeys = new(StringComparer.Ordinal);
        public List<MethodRecordData> Constructors = [], Methods = [];
        public List<AttributeRecordData> Attributes = [];
        public List<AttributeRecordData>? InheritedAttributes; // Type.GetCustomAttributes(inherit: true): own plus the base types' inheritable ones; null: not known
        public List<PropertyRecordData> Properties = [];
        public List<FieldRecordData> Fields = [];
        public List<EventRecordData> Events = [];
    }

    /// <summary>A field: accessor stubs (object Get(object), void Set(object, object)), attributes and FieldAttributes.</summary>
    internal sealed record FieldRecordData(LLVMValueRef Name, LLVMValueRef Declaring, LLVMValueRef Type, LLVMValueRef Get, LLVMValueRef Set,
        List<AttributeRecordData> Attributes, uint FieldAttributes);

    /// <summary>
    /// An event: the handler type, its add/remove/raise accessors' method records (null: none visible from the reflected type),
    /// attributes, CSRT_EVENT_* flags and EventAttributes.
    /// </summary>
    internal sealed record EventRecordData(IEventSymbol Event, LLVMValueRef Name, LLVMValueRef Declaring, LLVMValueRef Type, MethodRecordData? Add, MethodRecordData? Remove,
        MethodRecordData? Raise, List<AttributeRecordData> Attributes, uint Flags, uint EventAttributes);

    /// <summary>A property: its accessors' method records (null: none), attributes, and CSRT_PROPERTY_* flags.</summary>
    internal sealed record PropertyRecordData(IPropertySymbol Property, LLVMValueRef Name, LLVMValueRef Type, MethodRecordData? Getter, MethodRecordData? Setter,
        List<AttributeRecordData> Attributes, uint Flags);

    internal sealed class MethodRecordData
    {
        public IMethodSymbol? Method;
        public string? SyntheticKey;
        public required LLVMValueRef Name, Declaring, ReturnType, Invoke;
        // The method's own function, for MethodInfo.CreateDelegate (instance methods of classes; else null).
        public LLVMValueRef Function;
        // Original LLVM name when Function was seeded from _functions[Method], so FinishReflectionMetadata can refresh
        // it if ReplaceWithStub, ThrowingStub, or FillSharedDictionaries later replaces and deletes that LLVM function.
        public string? DirectFunctionName;
        // The thunk (ignored target, this, args...) of an instance method, for an open instance delegate (CreateDelegate without a target).
        public LLVMValueRef OpenFunction;
        public required List<ParameterRecordData> Parameters;
        public required List<AttributeRecordData> Attributes;
        public List<AttributeRecordData> ReturnAttributes = [];
        public required uint MethodAttributes, Flags;
        public uint ImplFlags;
        // A listed method's invoker and function are made only once the program can use them (ModuleCodeGen.LazyInvokers.cs).
        public bool InvokePending, FunctionPending, OpenPending, AttributesPending;
    }

    internal sealed record ParameterRecordData(LLVMValueRef Name, LLVMValueRef Type, LLVMValueRef DefaultValue, List<AttributeRecordData> Attributes, uint Flags);
    internal sealed class AttributeRecordData(LLVMValueRef type, LLVMValueRef create, LLVMValueRef data)
    {
        public LLVMValueRef Type { get; } = type;
        public LLVMValueRef Create { get; } = create;
        public LLVMValueRef Data { get; set; } = data;
    }

    /// <summary>A custom attribute as metadata stores it: the constructor, fixed and named arguments.</summary>
    internal sealed record AttributeInstance(IMethodSymbol Constructor, ImmutableArray<AttributeValue> Fixed, ImmutableArray<(string Name, bool IsField, AttributeValue Value)> Named);

    /// <summary>A typed attribute argument: primitives, strings and enums (underlying value), Types, arrays, null.</summary>
    internal sealed record AttributeValue(ITypeSymbol Type, object? Value);

    /// <summary>The program's csrt_ReflectionTable (filled in once codegen is done).</summary>
    internal LLVMValueRef ReflectionTable()
    {
        if (_reflectionTable.IsNull)
            _reflectionTable = Module.AddGlobal("csharpc.reflection", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _reflectionTable;
    }

    /// <summary>The delegate signatures behind MethodInfo.CreateDelegate (programs that call it have one).</summary>
    internal LLVMValueRef DefaultMemberTable()
    {
        if (_defaultMemberTable.IsNull)
            _defaultMemberTable = Module.AddGlobal("csharpc.defaultmembers", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _defaultMemberTable;
    }

    /// <summary>Target/interface method mappings for Type.GetInterfaceMap (only programs that call it have one).</summary>
    internal LLVMValueRef InterfaceMapTable()
    {
        if (_interfaceMapTable.IsNull)
            _interfaceMapTable = Module.AddGlobal("csharpc.interfacemaps", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _interfaceMapTable;
    }

    /// <summary>Generic method instantiations behind MethodInfo.MakeGenericMethod (only programs that call it have one).</summary>
    internal LLVMValueRef GenericMethodTable()
    {
        if (_genericMethodTable.IsNull)
            _genericMethodTable = Module.AddGlobal("csharpc.genericmethods", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _genericMethodTable;
    }

    internal LLVMValueRef DelegateSignatureTable()
    {
        if (_delegateSignatureTable.IsNull)
            _delegateSignatureTable = Module.AddGlobal("csharpc.delegatesignatures", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _delegateSignatureTable;
    }

    /// <summary>typeof(D) for a delegate type D: its Invoke signature may be needed by CreateDelegate.</summary>
    internal void NoteDelegateType(INamedTypeSymbol type)
    {
        if (IsCanonDependent(type)) return;
        if (type.TypeKind == TypeKind.Delegate && type.DelegateInvokeMethod is not null && !TypeSubstitution.IsOpen(type) && _delegateSignatureTypes.Add(type))
            _delegateSignatureQueue.Enqueue(type);
    }

    private bool DescribeDelegateSignatures()
    {
        var any = false;
        while (_delegateSignatureQueue.TryDequeue(out var type))
        {
            any = true;
            var invoke = type.DelegateInvokeMethod!;
            if (invoke.Parameters.Length > 31
                || invoke.Parameters.Any(p => p.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol || (p.Type.IsRefLikeType && p.RefKind == RefKind.None))
                || invoke.RefKind != RefKind.None || invoke.ReturnType.IsRefLikeType || invoke.ReturnType is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
                continue; // ref-like by-value and pointer signatures: CreateDelegate reports them as not supported
            try
            {
                uint byRefMask = 0;
                foreach (var p in invoke.Parameters)
                    if (p.RefKind != RefKind.None) byRefMask |= 1u << p.Ordinal;
                _delegateSignatures.Add((MetadataMethodTable(type), invoke.ReturnsVoid ? LlvmContext.Null(Llvm.Ptr) : MetadataMethodTable(invoke.ReturnType),
                    invoke.Parameters.Select(p => MetadataMethodTable(p.Type)).ToList(), byRefMask));
            }
            catch (CompileError) { }
        }
        return any;
    }

    /// <summary>The csrt_DelegateMethodTable behind Delegate.Method (only programs that read it have one).</summary>
    internal LLVMValueRef DelegateMethodTable()
    {
        if (_delegateMethodTable.IsNull)
            _delegateMethodTable = Module.AddGlobal("csharpc.delegatemethods", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _delegateMethodTable;
    }

    /// <summary>The csrt_VirtualDelegateMethodTable behind Delegate.Method for virtual/interface slots (only emitted when Delegate.Method is read).</summary>
    internal LLVMValueRef VirtualDelegateMethodTable()
    {
        if (_virtualDelegateMethodTable.IsNull)
            _virtualDelegateMethodTable = Module.AddGlobal("csharpc.virtualdelegatemethods", TypeTableHeader, constant: true, linkage: LLVMLinkage.Private);
        return _virtualDelegateMethodTable;
    }

    // ======================================================================================
    // Which types are reflected over: the [DynamicallyAccessedMembers] dataflow
    // ======================================================================================

    /// <summary>The DynamicallyAccessedMemberTypes an attribute list asks for (0: none).</summary>
    private static readonly bool s_traceDam = Environment.GetEnvironmentVariable("CSHARPC_TRACE_REFLECTION") == "1";

    internal static int DamKindsOf(ImmutableArray<AttributeData> attributes)
    {
        foreach (var a in attributes)
            if (a.AttributeClass is { Name: "DynamicallyAccessedMembersAttribute" } c
                && IsInNamespace(c, "System.Diagnostics.CodeAnalysis")
                && a.ConstructorArguments is [{ Value: int kinds }])
                return kinds;
        return 0;
    }

    /// <summary>Keeps metadata for the members of <paramref name="type"/> that <paramref name="kinds"/> names.</summary>
    internal bool MarkDynamicallyAccessed(ITypeSymbol type, int kinds, string? name = null, bool describeOpen = false)
    {
        if (IsCanonDependent(type))
        {
            if (!TryNoteSharedDynamicallyAccessed(type, kinds, name)) CheckNotCanonical(type, "dynamically-accessed reflection metadata");
            return false;
        }
        var propagateAllToBase = name is null && kinds == DamAll;
        if ((kinds & DamNestedTypes) != 0 && type is INamedTypeSymbol owner && !TypeSubstitution.IsOpen(owner)) MarkNestedTypes(owner, kinds, name);
        kinds &= DamConstructors | DamMethods | DamProperties | DamFields | DamEvents;
        if (s_traceDam) Console.Error.WriteLine($"[csharpc] keep {kinds:x} {(name is null ? "(all)" : name)} of {type} by {_currentCaller?.ToDisplayString() ?? _whyContext}");
        if (kinds == 0 || type is ITypeParameterSymbol || type.TypeKind == TypeKind.Error) return false;
        if (type is IArrayTypeSymbol arr && TypeSubstitution.IsOpen(arr.ElementType)) return false;
        var changed = false;
        if (type is INamedTypeSymbol named && (named.IsUnboundGenericType || TypeSubstitution.IsOpen(named)))
        {
            if (named.IsUnboundGenericType || named.IsDefinition) type = named.OriginalDefinition;
            else return false;
            var wasOpen = _openDefinitionsReflectable.Contains((INamedTypeSymbol)type);
            NoteOpenDefinitionReflectable((INamedTypeSymbol)type);
            if (!wasOpen) changed = true;
            // typeof(Impl<>).GetMethod("Name"): the instantiations keep just that member, as ILLink does
            // (typeof(Expression<>).GetMethod("Compile") must not keep Expression's 400 static factories
            // for every Expression<TDelegate>).
            if (name is not null)
            {
                if (!_openNamed.TryGetValue(type, out var openNames)) _openNamed[type] = openNames = [];
                if (!openNames.Contains((kinds, name)))
                {
                    openNames.Add((kinds, name));
                    _closedServicesScanned = 0;
                    changed = true;
                }
            }
        }
        else if (describeOpen && !_inSpeculativeInstantiation && type is INamedTypeSymbol { IsGenericType: true } closed
            && !closed.IsDefinition && !closed.IsUnboundGenericType && !TypeSubstitution.IsOpen(closed) && !CoreLib.IsCoreLib(closed))
        {
            var def = closed.OriginalDefinition;
            if (name is null)
            {
                var prevSibling = _closedGenericSiblingMarks.GetValueOrDefault(def);
                if ((prevSibling | kinds) != prevSibling)
                {
                    _closedGenericSiblingMarks[def] = prevSibling | kinds;
                    _closedServicesScanned = 0;
                    changed = true;
                }
            }
            else if ((_closedGenericSiblingMarks.GetValueOrDefault(def) & kinds) != kinds)
            {
                if (!_closedGenericSiblingNames.TryGetValue(def, out var sNames))
                    _closedGenericSiblingNames[def] = sNames = [];
                if (!sNames.Contains((kinds, name)))
                {
                    sNames.Add((kinds, name));
                    _closedServicesScanned = 0;
                    changed = true;
                }
            }
        }
        if (type is INamedTypeSymbol { BaseType: { } baseType } && baseType.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum))
        {
            if (propagateAllToBase)
                MarkDynamicallyAccessed(TypeSubstitution.IsOpen(baseType) ? baseType.OriginalDefinition : baseType, DamAll);
            else if (name is null)
            {
                // ILLink propagates public member kinds (PublicMethods/Fields/Properties/Events) across base types
                // so base.GetProperties(DeclaredOnly) (TypeDescriptor, reflection walkers) sees inherited public members.
                var inheritedPublic = kinds & (DamPublicMethods | DamPublicFields | DamPublicProperties | DamPublicEvents);
                if (inheritedPublic != 0)
                    MarkDynamicallyAccessed(TypeSubstitution.IsOpen(baseType) ? baseType.OriginalDefinition : baseType, inheritedPublic);
            }
        }
        if (!TypeSubstitution.IsOpen(type)) NoteReflectionVisibleType(type);
        if ((kinds & DamFields) != 0) NoteFieldsReflected(type);
        var previous = _damMarks.GetValueOrDefault(type);
        if (name is not null)
        {
            if ((previous | kinds) == previous) return changed;
            if (!_damNames.TryGetValue(type, out var names)) _damNames[type] = names = [];
            if (names.Contains((kinds, name))) return changed;
            if (s_traceDam) Console.Error.WriteLine($"[csharpc] keep {kinds:x} {name} of {type} by {_currentCaller?.ToDisplayString() ?? _whyContext}");
            names.Add((kinds, name));
            _damNamedQueue.Enqueue((type, kinds, name));
            return true;
        }
        if ((previous | kinds) == previous) return changed;
        if (s_traceDam) Console.Error.WriteLine($"[csharpc] keep {kinds:x} (all) of {type} by {_currentCaller?.ToDisplayString() ?? _whyContext}");
        _damMarks[type] = previous | kinds;
        _damQueue.Enqueue(type);
        if ((kinds & DamConstructors) != 0) NoteStructBoxed(type);
        if (type is INamedTypeSymbol { IsGenericType: true, IsDefinition: true }) _closedServicesScanned = 0; // its instantiations too
        return true;
    }

    /// <summary>
    /// `Type.GetType("Ns.Name")` / `assembly.GetType("Ns.Name")` with a constant name: the type is kept (it gets a
    /// method table, so the run-time lookup finds it), as ILLink keeps it for NativeAOT. Generic and
    /// assembly-qualified names resolve as metadata names; a name that resolves to nothing keeps nothing.
    /// </summary>
    internal INamedTypeSymbol? NoteTypeByName(string name)
    {
        var comma = name.IndexOf(',');
        if (comma >= 0 && name.IndexOf('[') < 0) name = name[..comma];
        if (name.IndexOfAny(['[', '*', '&']) >= 0) return null;
        if (Compilation.GetTypeByMetadataName(name.Trim()) is not { } type || type.TypeKind == TypeKind.Error) return null;
        var resolved = type.IsGenericType ? type.OriginalDefinition : type;
        try
        {
            TypeMethodTable(resolved, null!);
            if (!resolved.IsGenericType) NoteStructBoxed(resolved);
            return resolved;
        }
        catch (CompileError) { return null; }
    }

    /// <summary>A generic method or type instantiation: its annotated type parameters keep members of their arguments.</summary>
    internal void NoteDynamicallyAccessedInstantiation(ISymbol symbol)
    {
        // A canonical form stands for instantiations, each noted itself (GetFunction notes the exact method before it redirects to the
        // shared one, GetLayout every exact class): [DynamicallyAccessedMembers] on a marker would describe nothing real.
        if (symbol is ITypeSymbol canonicalType ? IsCanonDependent(canonicalType)
            : symbol is IMethodSymbol canonicalMethod ? IsCanonDependentMethod(canonicalMethod)
            : symbol.ContainingType is { } owner0 && IsCanonDependent(owner0)) return;
        switch (symbol)
        {
            case IMethodSymbol { IsGenericMethod: true } method when !method.IsDefinition && !TypeSubstitution.IsOpen(method):
                for (var cur = method; cur is not null; cur = cur.OverriddenMethod)
                {
                    if (!_damInstantiations.Add(cur)) break;
                    for (var i = 0; i < cur.TypeParameters.Length; i++)
                        if (DamKindsOf(cur.OriginalDefinition.TypeParameters[i].GetAttributes()) is var kinds and not 0)
                        {
                            MarkDynamicallyAccessed(cur.TypeArguments[i], kinds);
                            if (IsEventSourceWrite(cur)) MarkEventPayloadGraph(cur.TypeArguments[i]);
                        }
                }
                if (method.ContainingType is { } owner) NoteDataflowInstantiationHierarchy(owner);
                break;
            case IMethodSymbol { ContainingType: { } declaring }:
                NoteDataflowInstantiationHierarchy(declaring);
                break;
            case INamedTypeSymbol type when !type.IsDefinition && !type.IsUnboundGenericType && !TypeSubstitution.IsOpen(type):
                NoteDataflowInstantiationHierarchy(type);
                break;
        }
    }

    /// <summary>
    /// A call site: a `typeof(T)` argument for a parameter annotated with [DynamicallyAccessedMembers] keeps
    /// T's members; two open-generic typeof arguments, one of them annotated, register an implementation
    /// for a service (DI's ServiceDescriptor(typeof(IOptions&lt;&gt;), typeof(OptionsManager&lt;&gt;))).
    /// </summary>
    internal void NoteDynamicallyAccessedArguments(IMethodSymbol method, Func<int, ITypeSymbol?> typeofArgument, Func<int, string?>? stringArgument = null)
    {
        INamedTypeSymbol? openArgument = null;
        (INamedTypeSymbol Type, int Kinds)? openAnnotated = null;
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            var param = method.OriginalDefinition.Parameters[i];
            var kinds = DamKindsOf(param.GetAttributes());
            // A property's [DynamicallyAccessedMembers] covers its setter's value, as ILLink applies it
            // (`info.BoxType = typeof(Box)`, later Activator.CreateInstance(info.BoxType)).
            if (kinds == 0 && i == method.Parameters.Length - 1
                && method.OriginalDefinition is { MethodKind: MethodKind.PropertySet, AssociatedSymbol: IPropertySymbol property })
                kinds = DamKindsOf(property.GetAttributes());
            if (typeofArgument(i) is { } type)
            {
                if (type is INamedTypeSymbol { IsGenericType: true } open && (open.IsUnboundGenericType || open.IsDefinition))
                {
                    if (kinds != 0 && openAnnotated is null) openAnnotated = (open.OriginalDefinition, kinds);
                    else openArgument ??= open.OriginalDefinition;
                }
                if (kinds != 0) MarkDynamicallyAccessed(type, kinds);
            }
            else if (kinds != 0 && stringArgument is not null && IsDamStringLocation(param.Type) && stringArgument(i) is { Length: > 0 } typeName)
            {
                if (ResolveDamTypeName(typeName) is { } named)
                {
                    MarkDynamicallyAccessed(named, kinds);
                    if (!TypeSubstitution.IsOpen(named) && !IsCanonDependent(named))
                    {
                        try { TypeMethodTable(named, null!); }
                        catch (CompileError) { }
                    }
                }
            }
        }
        if (openArgument is { } service && openAnnotated is { } implementation && service.Arity == implementation.Type.Arity
            && !SymbolEqualityComparer.Default.Equals(service, implementation.Type))
        {
            if (!_openGenericPairs.TryGetValue(service, out var list)) _openGenericPairs[service] = list = [];
            if (!list.Any(p => SymbolEqualityComparer.Default.Equals(p.Implementation, implementation.Type)))
            {
                list.Add(implementation);
                _closedServicesScanned = 0; // rescan the services seen so far for this new pair
            }
        }
    }

    internal INamedTypeSymbol? ResolveDamTypeName(string typeName)
    {
        var comma = typeName.IndexOf(',');
        var metadataName = (comma >= 0 ? typeName[..comma] : typeName).Trim();
        if (metadataName.Length == 0 || metadataName.IndexOfAny(['[', '*', '&']) >= 0) return null;
        if (comma >= 0)
        {
            var rest = typeName[(comma + 1)..];
            var nextComma = rest.IndexOf(',');
            var asmName = (nextComma >= 0 ? rest[..nextComma] : rest).Trim();
            if (asmName.Length > 0)
            {
                if (MainIl is not null && string.Equals(MainIl.Symbol.Identity.Name, asmName, StringComparison.OrdinalIgnoreCase)
                    && MainIl.Symbol.GetTypeByMetadataName(metadataName) is { } inMain)
                    return inMain;
                foreach (var reference in Compilation.References)
                    if (Compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol asm
                        && string.Equals(asm.Identity.Name, asmName, StringComparison.OrdinalIgnoreCase)
                        && asm.GetTypeByMetadataName(metadataName) is { } inRef)
                        return inRef;
            }
        }
        return MainIl?.Symbol.GetTypeByMetadataName(metadataName) ?? Compilation.GetTypeByMetadataName(metadataName);
    }

    /// <summary>
    /// Closes over the instantiations the program can ask for: a closed instantiation of a marked open
    /// definition keeps the definition's members; one of a registered service definition gets the registered
    /// implementation instantiated with the same arguments, when they satisfy its constraints (DI's
    /// implementationType.MakeGenericType(serviceType.GenericTypeArguments)).
    /// </summary>
    private bool CloseOpenGenericRegistrations()
    {
        var any = false;
        for (; _closedServicesScanned < _typeMts.Count; _closedServicesScanned++)
        {
            if (_typeMts[_closedServicesScanned].Type is not INamedTypeSymbol { IsGenericType: true } closedType
                || closedType.IsDefinition || TypeSubstitution.IsOpen(closedType))
                continue;
            if (_nullabilityQueried && _damMarks.TryGetValue(closedType, out var describedKinds))
                any |= MarkDynamicallyAccessed(closedType.OriginalDefinition, describedKinds);
            if (closedType.TypeArguments.All(a => ReflectionNestingDepth(a) <= 4))
            {
                if (_damMarks.TryGetValue(closedType.OriginalDefinition, out var definitionKinds))
                    any |= MarkDynamicallyAccessed(closedType, definitionKinds);
                if (_openNamed.TryGetValue(closedType.OriginalDefinition, out var openNames))
                    foreach (var (namedKinds, name) in openNames.ToList())
                        any |= MarkDynamicallyAccessed(closedType, namedKinds, name);
                if (_closedGenericSiblingMarks.TryGetValue(closedType.OriginalDefinition, out var siblingKinds))
                    any |= MarkDynamicallyAccessed(closedType, siblingKinds);
                if (_closedGenericSiblingNames.TryGetValue(closedType.OriginalDefinition, out var siblingNames))
                    foreach (var (sKinds, sName) in siblingNames.ToList())
                        any |= MarkDynamicallyAccessed(closedType, sKinds, sName);
                if (_openSignatures.TryGetValue(closedType.OriginalDefinition, out var openSigs))
                    foreach (var sig in openSigs.ToList())
                    {
                        MarkDynamicallyAccessedSignature(closedType, sig);
                        any = true;
                    }
            }
            if (!_openGenericPairs.TryGetValue(closedType.OriginalDefinition, out var implementations)) continue;
            foreach (var (implementation, kinds) in implementations)
            {
                if (!SatisfiesConstraints(implementation, closedType.TypeArguments)) continue;
                // A bounded nesting depth keeps a registration from instantiating itself forever.
                if (closedType.TypeArguments.Any(a => ReflectionNestingDepth(a) > 4)) continue;
                var closed = implementation.Construct([.. closedType.TypeArguments]);
                try
                {
                    var prevMts = _typeMts.Count;
                    TypeMethodTable(closed, null!);
                    any |= _typeMts.Count > prevMts;
                    any |= MarkDynamicallyAccessed(closed, kinds);
                }
                catch (CompileError) { } // not representable: MakeGenericType throws NotSupportedException at run time
            }
        }
        return any;
    }

    private static int ReflectionNestingDepth(ITypeSymbol type) => type switch
    {
        INamedTypeSymbol { IsGenericType: true } n => 1 + n.TypeArguments.Select(ReflectionNestingDepth).DefaultIfEmpty(0).Max(),
        IArrayTypeSymbol a => 1 + ReflectionNestingDepth(a.ElementType),
        IPointerTypeSymbol p => 1 + ReflectionNestingDepth(p.PointedAtType),
        _ => 0,
    };

    private bool SatisfiesConstraints(INamedTypeSymbol definition, ImmutableArray<ITypeSymbol> arguments) =>
        SatisfiesConstraints(definition.TypeParameters, arguments);

    private bool SatisfiesParameterBasics(ITypeParameterSymbol p, ITypeSymbol a)
    {
        if (!CanBeGenericArgument(a, p)) return false;
        if (p.HasReferenceTypeConstraint && !a.IsReferenceType) return false;
        if (p.HasValueTypeConstraint && (!a.IsValueType || TypeMapper.IsNullable(a))) return false;
        if (p.HasUnmanagedTypeConstraint && !a.IsUnmanagedType) return false;
        if (p.HasConstructorConstraint && !a.IsValueType
            && (a.IsAbstract || a is not INamedTypeSymbol { InstanceConstructors: var ctors } || !ctors.Any(c => c.Parameters.IsEmpty && c.DeclaredAccessibility == Accessibility.Public)))
            return false;
        return true;
    }

    private bool SatisfiesConstraintType(ITypeSymbol a, ITypeSymbol targetConstraint)
    {
        var conversion = ((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)Compilation).ClassifyConversion(a, targetConstraint);
        if (!conversion.IsImplicit || !(conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing))
            return IsClrArrayInterfaceCast(a, targetConstraint);
        if (a is INamedTypeSymbol { TypeKind: TypeKind.Interface } ifaceArg && targetConstraint is INamedTypeSymbol { TypeKind: TypeKind.Interface } constraintIface
            && HasUnimplementedStaticAbstract(ifaceArg, constraintIface))
            return false;
        return true;
    }

    /// <summary>
    /// The CLR's cast from an array to a generic interface of a primitive of the same storage, which C# doesn't have: uint[] is an
    /// IEnumerable&lt;int&gt; (and an enum's array one of its underlying type), so it satisfies `where T : IEnumerable&lt;int&gt;`.
    /// </summary>
    private static bool IsClrArrayInterfaceCast(ITypeSymbol a, ITypeSymbol target) =>
        a is IArrayTypeSymbol { IsSZArray: true, ElementType: var element }
        && target is INamedTypeSymbol { TypeKind: TypeKind.Interface, TypeArguments: [var item] } itf
        && itf.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or SpecialType.System_Collections_Generic_IList_T
            or SpecialType.System_Collections_Generic_ICollection_T or SpecialType.System_Collections_Generic_IReadOnlyList_T
            or SpecialType.System_Collections_Generic_IReadOnlyCollection_T
        && ElementClass(element) is var elementClass and not 0 && elementClass == ElementClass(item);

    private bool SatisfiesConstraints(ImmutableArray<ITypeParameterSymbol> typeParameters, ImmutableArray<ITypeSymbol> arguments)
    {
        var subst = TypeSubstitution.Identity.With(typeParameters, arguments, Compilation);
        for (var i = 0; i < typeParameters.Length; i++)
        {
            var p = typeParameters[i];
            var a = arguments[i];
            if (!SatisfiesParameterBasics(p, a)) return false;
            foreach (var constraint in p.ConstraintTypes)
                if (!SatisfiesConstraintType(a, subst.Apply(constraint))) return false;
        }
        return true;
    }

    private bool HasUnimplementedStaticAbstract(INamedTypeSymbol ifaceArg, INamedTypeSymbol constraintIface)
    {
        var candidates = ifaceArg.AllInterfaces.Add(ifaceArg);
        foreach (var itf in constraintIface.AllInterfaces.Add(constraintIface))
        {
            foreach (var m in itf.GetMembers().OfType<IMethodSymbol>())
            {
                if (!m.IsStatic || (!m.IsAbstract && !m.IsVirtual)) continue;
                var satisfied = false;
                foreach (var candTarget in candidates)
                {
                    if (!SymbolEqualityComparer.Default.Equals(candTarget, itf) && !IsVariantInterfaceConvertible(candTarget, itf)) continue;
                    var targetM = SymbolEqualityComparer.Default.Equals(candTarget, itf) ? m : MemberOnInterface(candTarget, m);
                    if (targetM is null) continue;
                    var overrides = new List<(INamedTypeSymbol Owner, IMethodSymbol Method)>();
                    foreach (var cand in candidates)
                    {
                        foreach (var cm in cand.GetMembers().OfType<IMethodSymbol>())
                        {
                            if (cm.IsStatic && cm.ExplicitInterfaceImplementations.Contains(targetM, SymbolEqualityComparer.Default))
                                overrides.Add((cand, cm));
                        }
                    }
                    if (overrides.Count == 0)
                    {
                        if (!targetM.IsAbstract) { satisfied = true; break; }
                        continue;
                    }
                    var mostSpecificCount = 0;
                    IMethodSymbol? chosen = null;
                    Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>>? otherInterfaces = null;
                    if (overrides.Count > 1)
                    {
                        otherInterfaces = new(SymbolEqualityComparer.Default);
                        foreach (var (o, _) in overrides)
                            if (!otherInterfaces.ContainsKey(o))
                                otherInterfaces[o] = new(o.AllInterfaces, SymbolEqualityComparer.Default);
                    }
                    foreach (var (owner, cm) in overrides)
                    {
                        var shadowed = false;
                        if (otherInterfaces is not null)
                            foreach (var (otherOwner, _) in overrides)
                            {
                                if (!SymbolEqualityComparer.Default.Equals(owner, otherOwner)
                                    && otherInterfaces[otherOwner].Contains(owner))
                                {
                                    shadowed = true;
                                    break;
                                }
                            }
                        if (!shadowed)
                        {
                            mostSpecificCount++;
                            chosen = cm;
                        }
                    }
                    if (mostSpecificCount == 1 && !chosen!.IsAbstract) { satisfied = true; break; }
                }
                if (!satisfied) return true;
            }
        }
        return false;
    }

    private bool CanBeGenericArgument(ITypeSymbol type, ITypeParameterSymbol param)
    {
        if (TypeSubstitution.IsOpen(type) || IsCanonDependent(type)) return false;
        if (type.SpecialType == SpecialType.System_Void) return false;
        if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return false;
        if (type.IsStatic) return false;
        if (type.IsRefLikeType && !param.AllowsRefLikeType) return false;
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Error }) return false;
        return true;
    }

    // ======================================================================================
    // Describing the marked types
    // ======================================================================================

    /// <summary>Describes newly marked types; true when anything was created (the worklists must drain again).</summary>
    private int _typeAttrTypesScanned;

    /// <summary>
    /// NativeAOT keeps the attribute classes applied to compiled types even when reflection queries only look up types by
    /// name (Type.GetType), while still trimming attribute classes applied only to methods when method attributes are not queried.
    /// </summary>
    private bool KeepTypeAttributeTypes()
    {
        if (_typeInfoTable.IsNull) return false;
        var any = false;
        for (; _typeAttrTypesScanned < _typeMts.Count; _typeAttrTypesScanned++)
        {
            if (_typeMts[_typeAttrTypesScanned].Type is not INamedTypeSymbol named) continue;
            if (!DescribesOwnAttributes(named) || !IsProgramType(named) || CoreLib.IsCoreLib(named)) continue;
            foreach (var attr in named.OriginalDefinition.GetAttributes())
            {
                if (IsUnlistedAttribute(attr) || attr.AttributeClass is not { } attrClass) continue;
                if (TypeSubstitution.IsOpen(attrClass) || !IsUserType(attrClass)) continue;
                if (attrClass.GetAttributes().Any(x => x.AttributeClass is { Name: "EmbeddedAttribute" } e && IsInNamespace(e, "Microsoft.CodeAnalysis")))
                    continue;
                var prev = _typeMts.Count;
                NoteLookupVisibleClass(attrClass);
                MetadataMethodTable(attrClass);
                if (_typeMts.Count > prev) any = true;
            }
        }
        return any;
    }

    private LLVMValueRef DeferredMethodRecordGlobal(IMethodSymbol method)
    {
        if (_standaloneMethods.TryGetValue(method, out var standalone)) return standalone.Global;
        if (_deferredMethodGlobals.TryGetValue(method, out var existing)) return existing.Global;
        var record = MethodRecord(method, invoker: true, lazy: true, includeAttributes: _methodAttributesQueried);
        var global = Module.AddGlobal("csharpc.reflection.methodrecord", MethodRecordType, constant: true, linkage: LLVMLinkage.Private);
        _deferredMethodGlobals[method] = (global, record);
        return global;
    }

    private bool RefreshDeferredMethodAttributes()
    {
        if (!_methodAttributesQueried) return false;
        var any = false;
        foreach (var (_, record) in _deferredMethodGlobals.Values)
            if (record.AttributesPending && record.Method is { } m)
            {
                Guard(m, () => FillMethodAttributes(record));
                any = true;
            }
        return any;
    }

    private Dictionary<(string Name, int ParamCount, int GenCount), int>? FrameworkInterfaceMethodOrder(INamedTypeSymbol itf)
    {
        var def = itf.OriginalDefinition;
        if (_frameworkInterfaceOrder.TryGetValue(def, out var cached)) return cached;
        Dictionary<(string, int, int), int>? result = null;
        if (FrameworkTypeDefinition(def) is { } resolved)
        {
            var reader = resolved.Assembly.Reader;
            result = [];
            var idx = 0;
            foreach (var mh in reader.GetTypeDefinition(resolved.Type).GetMethods())
            {
                var md = reader.GetMethodDefinition(mh);
                var sig = reader.GetBlobReader(md.Signature);
                var hdr = sig.ReadByte();
                var genCount = (hdr & 0x10) != 0 ? sig.ReadCompressedInteger() : 0;
                var paramCount = sig.ReadCompressedInteger();
                result.TryAdd((reader.GetString(md.Name), paramCount, genCount), idx++);
            }
        }
        return _frameworkInterfaceOrder[def] = result;
    }

    private List<IMethodSymbol> InterfaceMapMethods(INamedTypeSymbol itf)
    {
        static bool Include(IMethodSymbol m) =>
            (m.IsAbstract || m.IsVirtual)
            && m.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
                or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.UserDefinedOperator or MethodKind.Conversion;
        var fwOrder = FrameworkInterfaceMethodOrder(itf);
        List<IMethodSymbol> Ordered(IEnumerable<IMethodSymbol> group)
        {
            var list = group.ToList();
            // Reference assemblies sort members alphabetically; recover implementation MethodDef order when available.
            if (fwOrder is not null && list.Count > 1)
                list.Sort((a, b) => fwOrder.GetValueOrDefault((a.MetadataName, a.Parameters.Length, a.TypeParameters.Length), int.MaxValue)
                    .CompareTo(fwOrder.GetValueOrDefault((b.MetadataName, b.Parameters.Length, b.TypeParameters.Length), int.MaxValue)));
            else if (list.Count > 1 && list.All(m => m.OriginalDefinition.MetadataToken != 0))
                list.Sort((a, b) => (a.OriginalDefinition.MetadataToken & 0x00FFFFFF).CompareTo(b.OriginalDefinition.MetadataToken & 0x00FFFFFF));
            return list;
        }
        var instance = Ordered(itf.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsStatic && Include(m)));
        var statics = Ordered(itf.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsStatic && Include(m)));
        instance.AddRange(statics);
        return instance;
    }

    private IMethodSymbol MapInterfaceMemberFor(INamedTypeSymbol target, IMethodSymbol member)
    {
        var memberIface = member.ContainingType;
        var mappedIface = RealType(memberIface) as INamedTypeSymbol;
        if (mappedIface is not null && !SymbolEqualityComparer.Default.Equals(mappedIface, memberIface))
        {
            foreach (var candidate in mappedIface.GetMembers(member.Name).OfType<IMethodSymbol>())
                if (candidate.MetadataName == member.MetadataName
                    && candidate.Parameters.Length == member.Parameters.Length
                    && candidate.TypeParameters.Length == member.TypeParameters.Length)
                    return candidate;
        }
        return member;
    }

    private IMethodSymbol? ResolveInterfaceMapImplementation(ITypeSymbol targetType, INamedTypeSymbol iface, IMethodSymbol ifaceMethod)
    {
        var lookupType = targetType is IArrayTypeSymbol
            ? Compilation.GetSpecialType(SpecialType.System_Array)
            : targetType as INamedTypeSymbol;
        if (lookupType is null) return null;

        var realTarget = RealType(lookupType) as INamedTypeSymbol ?? lookupType;
        var mappedMember = MapInterfaceMemberFor(realTarget, ifaceMethod);
        var impl = (IsUserType(lookupType)
                ? ResolveInterfaceMemberClr(lookupType, ifaceMethod, null, wantStatic: ifaceMethod.IsStatic)
                : lookupType.FindImplementationForInterfaceMember(ifaceMethod) as IMethodSymbol)
            ?? (!SymbolEqualityComparer.Default.Equals(realTarget, lookupType)
                ? (IsUserType(realTarget)
                    ? ResolveInterfaceMemberClr(realTarget, mappedMember, null, wantStatic: ifaceMethod.IsStatic)
                    : realTarget.FindImplementationForInterfaceMember(mappedMember) as IMethodSymbol)
                : null);

        if (impl is null && ShadowedBaseOf(lookupType) is { } shadowBase)
            impl = shadowBase.FindImplementationForInterfaceMember(MapInterfaceMemberFor(shadowBase, ifaceMethod)) as IMethodSymbol;

        if (impl is not null) impl = CoreLib.Map(impl);
        if (impl is null)
            return ifaceMethod.IsAbstract ? null : ifaceMethod;

        if (impl.ContainingType.TypeKind == TypeKind.Interface)
            return impl.IsAbstract ? null : impl;

        if (impl.IsVirtual || impl.IsOverride || impl.IsAbstract)
        {
            var root = ClassLayout.RootOf(impl.OriginalDefinition);
            for (var t = realTarget; t is not null && !SymbolEqualityComparer.Default.Equals(t, impl.ContainingType); t = t.BaseType)
            {
                var found = t.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m =>
                    (m.IsVirtual || m.IsOverride) && !m.IsAbstract
                    && m.IsGenericMethod == impl.IsGenericMethod
                    && m.TypeParameters.Length == impl.TypeParameters.Length
                    && SymbolEqualityComparer.Default.Equals(ClassLayout.RootOf(m.OriginalDefinition), root));
                if (found is not null) { impl = found; break; }
                if (SymbolEqualityComparer.Default.Equals(t, realTarget) && !SymbolEqualityComparer.Default.Equals(realTarget, lookupType))
                    t = lookupType;
            }
        }
        return impl.IsAbstract && !lookupType.IsAbstract ? null : impl;
    }

    private bool DescribeInterfaceMaps()
    {
        if (_interfaceMapTable.IsNull) return false;
        var any = false;
        for (; _interfaceMapsScanned < _typeMts.Count; _interfaceMapsScanned++)
        {
            if (_typeMts[_interfaceMapsScanned].Type is not ITypeSymbol type) continue;
            if (TypeSubstitution.IsOpen(type) || IsCanonDependent(type)) continue;
            if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) continue;
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Interface }) continue;

            var interfaces = type is IArrayTypeSymbol
                ? Compilation.GetSpecialType(SpecialType.System_Array).AllInterfaces
                : ((INamedTypeSymbol)type).AllInterfaces;
            if (interfaces.IsEmpty) continue;

            LLVMValueRef targetMt;
            try { targetMt = MetadataMethodTable(type); }
            catch (CompileError) { continue; }

            foreach (var iface in interfaces)
            {
                if (TypeSubstitution.IsOpen(iface) || IsCanonDependent(iface)) continue;
                try
                {
                    var ifaceMt = MetadataMethodTable(iface);
                    if (!_interfaceMapSeen.Add((targetMt.Handle, ifaceMt.Handle))) continue;

                    var members = InterfaceMapMethods(iface);
                    var pairs = new List<(IMethodSymbol InterfaceMethod, IMethodSymbol TargetMethod)>(members.Count);
                    var ok = true;
                    foreach (var member in members)
                    {
                        var impl = ResolveInterfaceMapImplementation(type, iface, member);
                        if (impl is null) { ok = false; break; }
                        pairs.Add((member, impl));
                    }
                    if (!ok) continue;

                    var ifaceRecords = new List<LLVMValueRef>(pairs.Count);
                    var targetRecords = new List<LLVMValueRef>(pairs.Count);
                    foreach (var (im, tm) in pairs)
                    {
                        ifaceRecords.Add(DeferredMethodRecordGlobal(im));
                        targetRecords.Add(DeferredMethodRecordGlobal(tm));
                    }
                    _interfaceMaps.Add((targetMt, ifaceMt, ifaceRecords, targetRecords));
                    any = true;
                }
                catch (CompileError) { }
            }
        }
        return any;
    }

    private static bool ValueTypeOpenDelegatable(IMethodSymbol method) =>
        !method.IsStatic && method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
        && method.ContainingType is { TypeKind: TypeKind.Struct }
        && method.Parameters.All(p => p.RefKind == RefKind.None && p.Type is not (IPointerTypeSymbol or IFunctionPointerTypeSymbol) && !p.Type.IsRefLikeType)
        && method.ReturnType is not (IPointerTypeSymbol or IFunctionPointerTypeSymbol) && !method.ReturnType.IsRefLikeType && method.RefKind == RefKind.None
        && !method.IsGenericMethod && !TypeSubstitution.IsOpen(method);

    private LLVMValueRef ValueTypeOpenInstanceFunction(IMethodSymbol method)
    {
        try
        {
            List<LLVMTypeRef> parameters = [Llvm.Ptr, Llvm.Ptr];
            foreach (var p in method.Parameters) parameters.Add(Types.Value(p.Type));
            var type = Llvm.FunctionType(Types.Value(method.ReturnType), [.. parameters]);
            return SyntheticFunction(Mangler.Method(method) + "$opendelegate", type, (g, _) => g.EmitSynthetic(() =>
            {
                var args = new LLVMValueRef[method.Parameters.Length + 1];
                args[0] = g.ParamOf(1);
                for (var i = 0; i < method.Parameters.Length; i++) args[i + 1] = g.ParamOf((uint)(i + 2));
                var result = g.DirectCall(method, args);
                if (method.ReturnsVoid) g.Builder.RetVoid();
                else g.Builder.Ret(result);
            }));
        }
        catch (CompileError error)
        {
            if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine($"[csharpc] no value-type open delegate function for {method}: {error.Message}");
            return LlvmContext.Null(Llvm.Ptr);
        }
    }

    private bool EmitValueTypeOpenFunctions()
    {
        if (!_methodDelegateLowered || _valueTypeOpenScanned == _valueTypeOpenRecords.Count) return false;
        var any = false;
        for (; _valueTypeOpenScanned < _valueTypeOpenRecords.Count; _valueTypeOpenScanned++)
        {
            var record = _valueTypeOpenRecords[_valueTypeOpenScanned];
            if (!record.OpenFunction.IsNull || record.Method is not { } method) continue;
            var outerCaller = _currentCaller;
            _currentCaller = method;
            try { record.OpenFunction = ValueTypeOpenInstanceFunction(method); }
            finally { _currentCaller = outerCaller; }
            any = true;
        }
        return any;
    }

    internal void NoteProgramTypeOf(ITypeSymbol type, IMethodSymbol? sourceMethod = null)
    {
        if (type is ITypeParameterSymbol || TypeSubstitution.IsOpen(type) || IsCanonDependent(type) || type.TypeKind == TypeKind.Error) return;
        var real = RealType(type);
        if (sourceMethod is not null && _speculativeGenericMethods.Contains(sourceMethod))
        {
            if (!_deferredSpeculativeTypeOfs.TryGetValue(sourceMethod, out var list))
                _deferredSpeculativeTypeOfs[sourceMethod] = list = [];
            list.Add(real);
            return;
        }
        if (_programTypeOfs.Add(real))
        {
            _programTypeOfOrder.Add(real);
            NoteNonSpeculativeTypeInstance(real);
        }
        NoteTypeOfByScope(real, sourceMethod);
    }

    internal void PromoteNonSpeculative(IMethodSymbol root)
    {
        if (!_nonSpeculativeMethods.Add(root)) return;
        if (_speculativeGenericMethods.Count == 0 && _deferredSpeculativeTypeOfs.Count == 0 && _speculativeCallees.Count == 0) return;
        _speculativeGenericMethods.Remove(root);
        if (_deferredSpeculativeTypeOfs.Remove(root, out var rootDeferred))
            foreach (var t in rootDeferred.Where(_programTypeOfs.Add)) _programTypeOfOrder.Add(t);
        if (!_speculativeCallees.Remove(root, out var rootCallees)) return;
        var queue = new Queue<IMethodSymbol>();
        foreach (var c in rootCallees.Where(_nonSpeculativeMethods.Add)) queue.Enqueue(c);
        while (queue.TryDequeue(out var m))
        {
            _speculativeGenericMethods.Remove(m);
            if (_deferredSpeculativeTypeOfs.Remove(m, out var deferred))
                foreach (var t in deferred) if (_programTypeOfs.Add(t)) _programTypeOfOrder.Add(t);
            if (_speculativeCallees.Remove(m, out var callees))
                foreach (var c in callees)
                    if (_nonSpeculativeMethods.Add(c)) queue.Enqueue(c);
        }
    }

    internal void TrackMethodSpeculation(IMethodSymbol callee, IMethodSymbol? explicitCaller = null)
    {
        var caller = explicitCaller ?? _currentCaller;
        if (caller is not null && _speculativeGenericMethods.Contains(caller))
        {
            if (!_nonSpeculativeMethods.Contains(callee))
            {
                _speculativeGenericMethods.Add(callee);
                if (!SymbolEqualityComparer.Default.Equals(caller, callee))
                {
                    if (!_speculativeCallees.TryGetValue(caller, out var list))
                        _speculativeCallees[caller] = list = [];
                    list.Add(callee);
                }
            }
        }
        else
        {
            PromoteNonSpeculative(callee);
        }
    }

    private bool IsSpeculativeGenericCandidate(ITypeSymbol candidate)
    {
        if (candidate is not INamedTypeSymbol nc) return true;
        if (!nc.IsAnonymousType && nc.MetadataName.StartsWith("<", StringComparison.Ordinal)) return false;
        var mapped = CoreLib.Map(nc);
        var mc = mapped as INamedTypeSymbol ?? nc;
        if (mc.TypeKind == TypeKind.Class && mc.SpecialType == SpecialType.None && !IsUserType(mc) && !IsLibraryException(mc))
        {
            return IsSystemTypeOrCoreLib(mc);
        }
        return true;
    }

    private static bool IsSystemTypeOrCoreLib(INamedTypeSymbol mc) =>
        (IsInNamespace(mc, "System") && mc.MetadataName is "Type" or "RuntimeType" or "Delegate" or "MulticastDelegate" or "Array" or "ValueType" or "Enum" or "Exception" or "Attribute" or "DBNull")
        || IsInNamespace(mc, "System.Reflection")
        || (IsInNamespace(mc, "System.Threading") && mc.MetadataName is "Thread" or "Lock" or "WaitHandle" or "EventWaitHandle" or "ManualResetEvent" or "AutoResetEvent" or "Mutex" or "Semaphore" or "CancellationTokenSource")
        || (IsInNamespace(mc, "System.Threading.Tasks") && mc.MetadataName is "Task" or "Task`1");

    private static bool IsInUpstreamSliceNamespace(INamedTypeSymbol named)
    {
        var ns = named.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace) return false;
        while (!ns.ContainingNamespace.IsGlobalNamespace)
        {
            if (ns.Name == "Upstream" && ns.ContainingNamespace is { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true })
                return true;
            ns = ns.ContainingNamespace;
        }
        return false;
    }

    private bool IsEligibleSpeculativeArgument(ITypeSymbol candidate, ITypeSymbol rawCandidate)
    {
        if (rawCandidate is INamedTypeSymbol spec && _speculativeInstances.Contains(spec)) return false;
        if (ReflectionNestingDepth(candidate) > 2 || !IsSpeculativeGenericCandidate(candidate)) return false;
        return candidate.SpecialType != SpecialType.None
            || (candidate is INamedTypeSymbol pn && IsProgramType(pn))
            || _programTypeOfs.Contains(candidate)
            || _reflectionRoots.Contains(candidate) || (!ReferenceEquals(candidate, rawCandidate) && _reflectionRoots.Contains(rawCandidate))
            || _programInstantiatedSet.Contains(candidate);
    }

    private bool CloseGenericMethods()
    {
        if (_genericMethodDefinitions.Count == 0) return false;
        if (_hasMakeGenericMethod && _genericMethodTable.IsNull) GenericMethodTable();
        if (_genericMethodTable.IsNull) return false;
        var tablePtr = GenericMethodTable();
        var any = false;
        for (var d = 0; d < _genericMethodDefinitions.Count; d++)
        {
            var def = _genericMethodDefinitions[d];
            if (!_genericMethodDefRowsAdded.Add(def)) continue;
            try
            {
                var defGlobal = DeferredMethodRecordGlobal(def);
                var defId = MemberIdentity(def);
                var argMts = def.TypeParameters.Select(p => MetadataMethodTable(p)).ToList();
                _genericMethods.Add((LlvmContext.Null(Llvm.Ptr), defGlobal, argMts, defId, defGlobal));
                any = true;
            }
            catch (CompileError) { }
        }

        var hasNewFns = _functions.Count > _genericMethodFunctionsScanned;
        var hasNewDef = false;
        for (var d = 0; d < _genericMethodDefinitions.Count; d++)
            if (!_genericMethodDefsClosed.Contains(_genericMethodDefinitions[d])) { hasNewDef = true; break; }
        Dictionary<IMethodSymbol, List<IMethodSymbol>>? closedByOrigDef = null;
        if (hasNewFns || hasNewDef)
        {
            closedByOrigDef = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
            foreach (var fn in _functions.Keys)
            {
                if (!fn.IsGenericMethod || TypeSubstitution.IsOpen(fn)) continue;
                var origDef = fn.OriginalDefinition;
                if (!closedByOrigDef.TryGetValue(origDef, out var bucket))
                    closedByOrigDef[origDef] = bucket = [];
                bucket.Add(fn);
            }
        }
        _genericMethodFunctionsScanned = _functions.Count;

        var prevTypeCount = _genericMethodTypesScanned;
        var typeCount = _typeMts.Count;
        var hasNewProgramRefs = _programTypeOfs.Count > _genericMethodProgramTypeOfsScanned
            || _reflectionRoots.Count > _genericMethodRootsScanned
            || _programInstantiatedSet.Count > _genericMethodInstantiatedScanned;
        var hasNewTypes = typeCount > prevTypeCount || hasNewProgramRefs;
        _genericMethodTypesScanned = typeCount;
        _genericMethodProgramTypeOfsScanned = _programTypeOfs.Count;
        _genericMethodRootsScanned = _reflectionRoots.Count;
        _genericMethodInstantiatedScanned = _programInstantiatedSet.Count;

        void TryAdd(IMethodSymbol def, ImmutableArray<ITypeSymbol> args, bool speculative)
        {
            // Limited (native-layout-only) metadata has no invoke stubs: MakeGenericMethod is NotSupportedException, as on NativeAOT.
            if (IsLimitedMetadata(def)) return;
            if (args.Any(a => ReflectionNestingDepth(a) > (speculative ? 2 : 4))) return;
            if (!SatisfiesConstraints(def.TypeParameters, args)) return;
            var closed = def.Construct([.. args]);
            if (!_genericMethodKeys.Add((def, closed))) return;
            try
            {
                var argMts = args.Select(a => MetadataMethodTable(a)).ToList();
                var defGlobal = DeferredMethodRecordGlobal(def);
                if (speculative && !_nonSpeculativeMethods.Contains(closed) && !_functions.ContainsKey(closed))
                    _speculativeGenericMethods.Add(closed);
                var closedGlobal = DeferredMethodRecordGlobal(closed);
                _genericMethods.Add((MemberIdentity(def), defGlobal, argMts, MemberIdentity(closed), closedGlobal));
                any = true;
            }
            catch (CompileError) { }
        }

        // Snapshot count: creating closed method records may discover extra type MTs for the next round.
        for (var d = 0; d < _genericMethodDefinitions.Count; d++)
        {
            var def = _genericMethodDefinitions[d];
            if (_methodRecords.TryGetValue(def, out var defRec) && defRec.OpenFunction.IsNull)
            {
                defRec.OpenFunction = tablePtr;
                any = true;
            }
            if (TypeSubstitution.IsOpen(def.ContainingType)) continue;
            var arity = def.TypeParameters.Length;
            if (arity == 0) continue;

            var isNewDef = _genericMethodDefsClosed.Add(def);
            if (closedByOrigDef is not null && closedByOrigDef.TryGetValue(def.OriginalDefinition, out var matches))
            {
                foreach (var fn in matches)
                    if (SymbolEqualityComparer.Default.Equals(fn.ContainingType, def.ContainingType)
                        && fn.TypeArguments.Length == arity)
                        TryAdd(def, fn.TypeArguments, speculative: false);
            }
            if (!isNewDef && !hasNewTypes) continue;
            if (!_hasMakeGenericMethod || !HasUnknownArgMakeGenericMethod(def)) continue;
            if (def.ContainingType is null) continue;
            var isProgramOwner = IsProgramType(def.ContainingType);
            if (!isProgramOwner)
            {
                // Framework generic methods explicitly targeted by MakeGenericMethod with unknown runtime types
                // (e.g. FastInvokerBuilder.Make<T>, CreateGetterInternal/CreateSetterInternal<DeclaringType, PropertyType>):
                // bound arity-1 to program/reflected types, and arity-2 to (owner, memberType) pairs (no N*N cross-product).
                if (!HasUnknownArgMakeGenericMethod(def)) continue;
                if (arity == 1)
                {
                    foreach (var cand in CollectProgramReflectedOwners())
                        TryAdd(def, [cand], speculative: true);
                }
                else if (arity == 2)
                {
                    foreach (var (ownerType, memberType) in CollectOwnerMemberTypePairs())
                        TryAdd(def, [ownerType, memberType], speculative: true);
                }
                continue;
            }

            if (arity == 1)
            {
                var startIdx = (isNewDef || hasNewProgramRefs) ? 0 : prevTypeCount;
                for (var i = startIdx; i < typeCount; i++)
                {
                    if (_typeMts[i].Type is not ITypeSymbol rawCandidate) continue;
                    var candidate = RealType(rawCandidate);
                    if (!IsEligibleSpeculativeArgument(candidate, rawCandidate)) continue;
                    TryAdd(def, [candidate], speculative: true);
                }
            }
            else if (arity == 2)
            {
                var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                var candidates = new List<ITypeSymbol>();
                for (var i = 0; i < typeCount; i++)
                {
                    if (_typeMts[i].Type is not ITypeSymbol rawCandidate) continue;
                    var candidate = RealType(rawCandidate);
                    if (!IsEligibleSpeculativeArgument(candidate, rawCandidate)) continue;
                    if (seen.Add(candidate)) candidates.Add(candidate);
                }
                if (candidates.Count > 24)
                {
                    var focused = new List<ITypeSymbol>();
                    var focusedSeen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                    void AddFocused(ITypeSymbol raw)
                    {
                        var r = RealType(raw);
                        if (ReflectionNestingDepth(r) <= 2 && IsSpeculativeGenericCandidate(r) && focusedSeen.Add(r)) focused.Add(r);
                    }
                    foreach (var t in _programTypeOfOrder) AddFocused(t);
                    foreach (var t in _reflectionRootOrder) AddFocused(t);
                    foreach (var t in _programInstantiated) AddFocused(t);
                    candidates = focused;
                }
                List<ITypeSymbol> FilterParam(ITypeParameterSymbol p)
                {
                    var list = new List<ITypeSymbol>(candidates.Count);
                    foreach (var a in candidates)
                    {
                        if (!SatisfiesParameterBasics(p, a)) continue;
                        var ok = true;
                        foreach (var c in p.ConstraintTypes)
                            if (!TypeSubstitution.IsOpen(c) && !SatisfiesConstraintType(a, c)) { ok = false; break; }
                        if (ok) list.Add(a);
                    }
                    return list;
                }
                var c0 = FilterParam(def.TypeParameters[0]);
                var c1 = FilterParam(def.TypeParameters[1]);
                if ((long)c0.Count * c1.Count > 1024 && def.ContainingType is { } ownerType)
                {
                    static bool SharesEnclosing(ITypeSymbol t, INamedTypeSymbol owner)
                    {
                        for (var n = t as INamedTypeSymbol; n is not null; n = n.ContainingType)
                            if (SymbolEqualityComparer.Default.Equals(n, owner)) return true;
                        return false;
                    }
                    List<ITypeSymbol> Trim(List<ITypeSymbol> list, int cap) => list.Count <= cap ? list
                        : [.. list.OrderByDescending(t => SharesEnclosing(t, ownerType)).ThenBy(t => t is IArrayTypeSymbol).Take(cap)];
                    c0 = Trim(c0, Math.Max(32, 1024 / Math.Max(1, c1.Count)));
                    c1 = Trim(c1, Math.Max(1, 1024 / Math.Max(1, c0.Count)));
                }
                if ((long)c0.Count * c1.Count <= 1024)
                    foreach (var a0 in c0)
                        foreach (var a1 in c1)
                            TryAdd(def, [a0, a1], speculative: true);
            }
        }
        return any || _functions.Count > _genericMethodFunctionsScanned || _typeMts.Count > _genericMethodTypesScanned;
    }

    private bool EmitReflectionMetadata()
    {
        var rooted = KeepTypeAttributeTypes() | DescribeInterfaceMaps() | CloseReflectionInstantiations()
            | CloseGenericMethods() | DescribeNativeLayoutGenericMethods() | RefreshDeferredMethodAttributes() | EmitValueTypeOpenFunctions()
            | DescribeStandaloneMethodAttributes() | KeepReflectableDelegateTargets() | EmitDataflowMetadataRound();
        if (_reflectionTable.IsNull && _delegateMethodTable.IsNull && _virtualDelegateMethodTable.IsNull) return DescribeDelegateSignatures() | rooted;
        var any = rooted | CloseOpenGenericRegistrations() | DescribeDelegateMethods() | DescribeDelegateSignatures();
        if (_attributeDataUsed) any |= FlushDeferredAttributeData();
        if (_reflectionTable.IsNull) return any;
        any |= DescribeTypeAttributes();
        if (_replayEvents)
        {
            _replayEvents = false;
            foreach (var (marked, kinds) in _damMarks)
                if ((kinds & DamEvents) != 0) _damQueue.Enqueue(marked);
            foreach (var (marked, names) in _damNames)
                foreach (var (kinds, name) in names)
                    if ((kinds & DamEvents) != 0) _damNamedQueue.Enqueue((marked, kinds, name));
        }
        while (_damQueue.TryDequeue(out var type))
        {
            any = true;
            try { Describe(type, _damMarks[type]); }
            catch (CompileError error) { Errors.Add(error); }
        }
        while (_damNamedQueue.TryDequeue(out var named))
        {
            any = true;
            try { Describe(named.Type, named.Kinds, named.Name); }
            catch (CompileError error) { Errors.Add(error); }
        }
        return any;
    }

    private bool _nullabilityQueried;

    /// <summary>
    /// The program uses NullabilityInfoContext, which reads the open generic definition's members (the declared types in terms of its
    /// type parameters) of every constructed generic type it is asked about: those definitions are described like their instantiations.
    /// </summary>
    internal void NoteNullabilityQueried()
    {
        if (_nullabilityQueried) return;
        if (s_traceDam) Console.Error.WriteLine("[csharpc] NullabilityInfoContext is used: open generic definitions are described");
        _nullabilityQueried = true;
        _closedServicesScanned = 0;
        // Open definitions marked before this (typeof(G<>) passed to an annotated Type) were skipped: describe them now.
        foreach (var marked in _damMarks.Keys)
            if (marked is INamedTypeSymbol { IsGenericType: true, IsDefinition: true }) _damQueue.Enqueue(marked);
        ReflectionTable();
    }

    private bool _eventsQueried, _replayEvents;

    /// <summary>The program calls Type.GetEvent/GetEvents: events are described (also for what was marked before).</summary>
    internal void NoteEventsQueried()
    {
        if (_eventsQueried) return;
        _eventsQueried = true;
        _replayEvents = true;
        ReflectionTable();
    }

    private void Describe(ITypeSymbol type, int kinds)
    {
        // Members listed by name first: list everything again in RuntimeType's order, then the named ones not
        // covered (a GetMethod("Name") on kinds still described by name only).
        if (_reflectionEntries.TryGetValue(type, out var entry))
        {
            var memberDescribed = entry.Described & MemberRiMask;
            if (entry.PublicParameterlessCtorDescribed) memberDescribed &= ~RiPublicConstructors;
            if (memberDescribed != (entry.Complete & MemberRiMask))
            {
                var nonMemberDescribed = entry.Described & ~MemberRiMask;
                entry.Constructors.Clear();
                entry.Methods.Clear();
                entry.Properties.Clear();
                entry.Fields.Clear();
                entry.Events.Clear();
                entry.Listed.Clear();
                entry.ListedBackingFields.Clear();
                entry.SyntheticKeys.Clear();
                entry.PublicParameterlessCtorDescribed = false;
                entry.Described = nonMemberDescribed;
                entry.Complete = 0;
                Describe(type, kinds, null);
                foreach (var (namedKinds, name) in _damNames.GetValueOrDefault(type) ?? []) Describe(type, namedKinds, name);
                foreach (var sig in _damSignatures.GetValueOrDefault(type) ?? []) DescribeSignature(type, sig);
                if (type is INamedTypeSymbol descriptorOwner && _descriptorExactMethods.TryGetValue(descriptorOwner, out var keptMethods))
                {
                    foreach (var m in keptMethods)
                    {
                        if (!entry.Listed.Add(m)) continue;
                        try
                        {
                            if (m.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor)
                            {
                                entry.Constructors.Add(MethodRecord(m, invoker: !m.IsStatic));
                                entry.Described |= m.DeclaredAccessibility == Accessibility.Public ? RiPublicConstructors : RiNonPublicConstructors;
                            }
                            else
                            {
                                entry.Methods.Add(MethodRecord(m, invoker: true, lazy: true));
                                entry.Described |= m.DeclaredAccessibility == Accessibility.Public ? RiPublicMethods : RiNonPublicMethods;
                            }
                        }
                        catch (CompileError) { }
                    }
                }
                return;
            }
        }
        Describe(type, kinds, null);
    }

    // ======================================================================================
    // A type's own custom attributes (Type.GetCustomAttributes/GetCustomAttributesData/IsDefined)
    // ======================================================================================
    // Once the program asks a Type for its attributes, the types reflection can see get them
    // (CSRT_RI_ATTRIBUTES, possibly an empty list): the program's own types, the types kept for
    // [DynamicallyAccessedMembers], and every generic parameter (dependency injection reads the annotations
    // of open generics' parameters; a parameter without an entry has none). Other types have no entry and
    // the query throws NotSupportedException, as their attribute classes aren't compiled in. Where csharpc
    // can't know the exact list .NET returns, the entry says so (CSRT_RI_ATTRIBUTES_UNKNOWN) and the query
    // throws rather than answering with a different list.

    private const uint RiAttributes = 16, RiAttributesUnknown = 128, RiNullableExplicit = 4096, RiFieldsHidden = 8192;
    private bool _typeAttributesQueried;
    private int _typeAttributesScanned;

    internal void NoteTypeAttributesQueried()
    {
        _typeAttributesQueried = true;
        ReflectionTable();
    }

    private bool DescribeTypeAttributes()
    {
        if (!_typeAttributesQueried) return false;
        var any = false;
        for (; _typeAttributesScanned < _typeMts.Count; _typeAttributesScanned++)
        {
            var (mt, described) = _typeMts[_typeAttributesScanned];
            ITypeSymbol key;
            List<AttributeInstance>? attributes;
            var synthesizedUnknown = false;
            var explicitNullable = false;
            var nullableExplicit = false;
            switch (described)
            {
                case INamedTypeSymbol named when DescribesOwnAttributes(named) && ((IsProgramType(named) && !CoreLib.IsCoreLib(named)) || IsIlLibraryType(named)):
                    // Closed generic types share their open definition's custom attributes (ECMA-335 attaches attributes to TypeDef, not TypeSpec).
                    // When this closed instantiation has no member-reflection entry of its own, describe its definition once instead.
                    if (ChainArguments(named).Count > 0 && !IsDef(named) && !_reflectionEntries.ContainsKey(named))
                    {
                        var def = named.OriginalDefinition;
                        if (_reflectionEntries.TryGetValue(def, out var existingDef) && (existingDef.Described & (RiAttributes | RiAttributesUnknown)) != 0)
                            continue;
                        key = def;
                        mt = MetadataMethodTable(def);
                    }
                    else key = named;
                    attributes = Decoded(() => { var list = TypeAttributeInstances(named.OriginalDefinition, out var unknown, out var hasNullable); synthesizedUnknown = unknown; nullableExplicit = hasNullable; return list; });
                    break;
                case GenericParameter parameter:
                    key = parameter.Parameter;
                    attributes = Decoded(() => GenericParameterAttributeInstances(parameter.Parameter));
                    explicitNullable = attributes is not null && parameter.Parameter.ContainingSymbol is INamedTypeSymbol parameterOwner
                        && ((ExplicitInfoOfMember(parameter.Parameter) is not null && AnnotationsEnabled(parameterOwner)) || IsFrameworkReferenceType(parameterOwner));
                    nullableExplicit = explicitNullable;
                    break;
                default:
                    continue;
            }
            if (attributes is { Count: 0 } && key is ITypeParameterSymbol) continue;
            if (!_reflectionEntries.TryGetValue(key, out var entry))
            {
                entry = new ReflectionEntry { Type = key, Mt = mt };
                _reflectionEntries[key] = entry;
                _reflectionOrder.Add(entry);
            }
            SetTypeAttributes(entry, attributes, synthesizedUnknown, nullableExplicit);
            if (explicitNullable) entry.Described |= RiAttributesUnknown | RiNullableExplicit; // a list only the nullability reader may use
            any = true;
        }
        // Types kept for [DynamicallyAccessedMembers] (whenever their entry appeared).
        for (var i = 0; i < _reflectionOrder.Count; i++)
        {
            var entry = _reflectionOrder[i];
            if ((entry.Described & (RiAttributes | RiAttributesUnknown)) != 0 || entry.Type is not INamedTypeSymbol named) continue;
            if (named.IsAnonymousType)
            {
                // csc gives an anonymous type [CompilerGenerated] and [DebuggerDisplay]: csharpc lists only the first, so the program's own query is the
                // explicit error and the framework's gets [CompilerGenerated] (System.Text.Json looks for its own attributes; TraceLogging's Write<T>
                // takes a [CompilerGenerated] type as an anonymous payload). csc never emits [Nullable]/[NullableContext] on anonymous types
                // (even under #nullable enable), so NullableExplicit matches AnonymousTypeSet() on their members.
                SetTypeAttributes(entry, PseudoAttribute("System.Runtime.CompilerServices.CompilerGeneratedAttribute") is { } generated ? [generated] : [], synthesizedUnknown: true, nullableExplicit: true);
                any = true;
                continue;
            }
            // A type of the CoreLib slice (the framework's IL, CsharpcUpstream.dll) carries the attributes the slicer keeps ([EventData] on the event
            // counters' payloads, which TraceLogging asks for): a partial list, so only the framework's own queries read it.
            var slice = IsInUpstreamSliceNamespace(named);
            if (!DescribesOwnAttributes(named) || CoreLib.IsCoreLib(named) && !slice) continue;
            var unknownSynthesized = false;
            var hasNullable = false;
            var list = Decoded(() => { var l = TypeAttributeInstances(named.OriginalDefinition, out var unknown, out var n); unknownSynthesized = unknown; hasNullable = n; return l; });
            SetTypeAttributes(entry, list, unknownSynthesized || slice, nullableExplicit: hasNullable && !slice);
            any = true;
        }
        return any;
    }

    /// <summary>A type of the program's own code: from its sources, or from its assembly when it is given as IL.</summary>
    internal bool IsProgramType(INamedTypeSymbol type) =>
        !CoreLib.IsCoreLib(type)
        && (type.OriginalDefinition.Locations.Any(l => l.IsInSource) || (MainIl is not null && Il.OwnerOf(type.OriginalDefinition) == MainIl));

    /// <summary>A type of an IL assembly that is neither the program's nor System.Private.CoreLib (a package, the shared framework's libraries): its attributes are in its metadata.</summary>
    private bool IsIlLibraryType(INamedTypeSymbol type) => !IsShadowedIlType(type) && Il.OwnerOf(type.OriginalDefinition) is { IsCoreLib: false };

    private static bool DescribesOwnAttributes(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Enum or TypeKind.Delegate && !type.IsAnonymousType && !type.IsTupleType;

    private void SetTypeAttributes(ReflectionEntry entry, List<AttributeInstance>? attributes, bool synthesizedUnknown = false, bool nullableExplicit = false)
    {
        if (attributes is null) entry.Described |= RiAttributesUnknown;
        else
        {
            if (entry.Type is INamedTypeSymbol described && ShouldApplyAttributeDataflow(described))
                KeepDamAttributeArguments(attributes);
            // The declared attributes are exact; the list's count word says csc synthesizes more (Nullable, ...), which
            // makes the untyped queries and those for System attributes throw while a program's own attributes stay exact.
            // Only mark NullableExplicit when exact nullable attributes were actually produced.
            entry.Attributes = synthesizedUnknown ? Attributes(new AttributeSet(attributes, 0, true, NullableExplicit: nullableExplicit)) : Attributes(attributes);
            entry.Described |= RiAttributes;
            if (synthesizedUnknown && entry.Type is INamedTypeSymbol frameworkType && IsFrameworkReferenceType(frameworkType))
            {
                entry.Described |= RiAttributesUnknown;
                if (nullableExplicit) entry.Described |= RiNullableExplicit;
            }
            entry.InheritedAttributes = !synthesizedUnknown && entry.Type is INamedTypeSymbol { TypeKind: TypeKind.Class } named ? InheritedTypeAttributes(named, attributes) : null;
        }
    }

    /// <summary>
    /// What Type.GetCustomAttributes(inherit: true) lists for a class: its own attributes, then those of its base classes whose
    /// attribute class is [AttributeUsage(Inherited = true)] (not repeated when it does not AllowMultiple). Null when a base's list is
    /// not known exactly (the run-time query then reports it).
    /// </summary>
    private List<AttributeRecordData>? InheritedTypeAttributes(INamedTypeSymbol type, List<AttributeInstance> own)
    {
        var list = new List<AttributeInstance>(own);
        for (var b = type.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
        {
            if (!IsProgramType(b) && (b.OriginalDefinition.MetadataToken == 0 || Il.OwnerOf(b.OriginalDefinition) is null))
                return null; // unresolvable/reference-assembly base: inherited attributes are not known exactly
            var unknown = false;
            var baseList = Decoded(() => { var l = TypeAttributeInstances(b.OriginalDefinition, out var u, out _); unknown = u; return l; });
            if (baseList is null || unknown) return null;
            foreach (var a in baseList)
            {
                var attributeClass = a.Constructor.ContainingType;
                if (!IsInheritedAttribute(attributeClass)) continue;
                if (!IsAllowMultipleAttribute(attributeClass) && list.Any(x => SymbolEqualityComparer.Default.Equals(x.Constructor.ContainingType, attributeClass))) continue;
                list.Add(a);
            }
        }
        return Attributes(list);
    }

    /// <summary>An attribute csharpc can't decode yet (a typeof argument it can't represent...) makes the list unknown.</summary>
    private static List<AttributeInstance>? Decoded(Func<List<AttributeInstance>?> decode)
    {
        try { return decode(); }
        catch (CompileError) { return null; }
    }

    /// <summary>A type definition's attributes as RuntimeType reports them; null when csharpc can't know them exactly.</summary>
    private List<AttributeInstance>? TypeAttributeInstances(INamedTypeSymbol definition, out bool synthesizedUnknown, out bool nullableExplicit)
    {
        synthesizedUnknown = false;
        nullableExplicit = false;
        var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
        if (il is not null)
        {
            // [ComImport] is a pseudo-attribute CoreCLR adds to the list that csharpc does not model. [Serializable] is one too, after the
            // declared attributes (typeof(Point).GetCustomAttributes(): TypeForwardedFrom, TypeConverter, Serializable).
            var flags = il.AttributesOf(definition);
            if ((flags & System.Reflection.TypeAttributes.Import) != 0) return null;
            var listed = DecodeAttributes(il, il.TypeDefinitionOf(definition).GetCustomAttributes(), IlGenericContext.For(definition)).ToList();
#pragma warning disable SYSLIB0050 // ECMA-335 TypeAttributes.Serializable metadata flag inspection
            if ((flags & System.Reflection.TypeAttributes.Serializable) != 0)
#pragma warning restore SYSLIB0050
            {
                var serializable = Compilation.GetTypeByMetadataName("System.SerializableAttribute")?.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty);
                if (serializable is null) return null;
                listed.Add(new AttributeInstance(serializable, [], []));
            }
            return listed;
        }
        // Reference-assembly types (the BCL): Roslyn hides the attributes the compiler decodes, and reference
        // assemblies differ from the implementation .NET loads.
        if (definition.MetadataToken != 0 || !definition.Locations.Any(l => l.IsInSource))
        {
            // A BCL type: its nullable attributes come from the implementation assembly, the rest of its list is unknown.
            if (FrameworkTypeNullable(definition) is { } frameworkList) { synthesizedUnknown = true; nullableExplicit = true; return frameworkList; }
            return null;
        }
        // Source types: Roslyn's symbols omit the attributes the compiler synthesizes into metadata.
        synthesizedUnknown = SynthesizesTypeAttributes(definition);
        // [StructLayout] is the type's layout flag, not a listed attribute. [NullableContext] and [Nullable] come first.
        var declared = definition.GetAttributes().Where(a => !IsUnlistedAttribute(a)).Select(FromAttributeData).OfType<AttributeInstance>().ToList();
        if (NullableTypeAttributes(definition) is { } nullable) { declared.InsertRange(0, nullable); nullableExplicit = true; }
        else if (NullableOf(definition) is { Explicit: true, Oblivious: true }) nullableExplicit = true;
        // A type that declares `required` members is marked [RequiredMember] (after the nullable ones).
        if (definition.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }) && RequiredMemberInstance() is { } required) declared.Add(required);
        // A C# 15 `union` declaration carries [Union] in metadata even though Roslyn omits it from source symbol attributes.
        if (IsUnionType(definition)
            && !declared.Any(a => a.Constructor.ContainingType is { Name: "UnionAttribute", ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace.Name: "System" } } })
            && PseudoAttribute("System.Runtime.CompilerServices.UnionAttribute") is { } unionAttr)
            declared.Add(unionAttr);
        return declared;
    }

    /// <summary>Whether Roslyn emits attributes for a source type that its symbol doesn't list (Nullable, DefaultMember, Extension, IsReadOnly...).</summary>
    private bool SynthesizesTypeAttributes(INamedTypeSymbol type)
    {
        if (type.IsRecord || type.IsReadOnly || type.IsRefLikeType || type.IsSerializable || type.IsImplicitlyDeclared) return true;
        if (type.GetMembers().Any(m => m is IPropertySymbol { IsIndexer: true } or IMethodSymbol { IsExtensionMethod: true }))
            return true;
        // Nullable annotations in the declaration become [NullableContext]/[Nullable] attributes: on the type when its base
        // class or members mention reference types.
        return !NullableOf(type).Exact && TypeHasNullableAttributes(type);
    }

    /// <summary>A generic parameter's attributes; null when csharpc can't know them exactly.</summary>
    private List<AttributeInstance>? GenericParameterAttributeInstances(ITypeParameterSymbol parameter)
    {
        var owner = parameter.ContainingSymbol.OriginalDefinition;
        var il = owner.MetadataToken != 0 ? Il.OwnerOf(owner) : null;
        if (il is not null)
        {
            var handles = owner is INamedTypeSymbol type ? il.TypeDefinitionOf(type).GetGenericParameters() : il.MethodDefinitionOf((IMethodSymbol)owner).GetGenericParameters();
            var idx = owner is INamedTypeSymbol paramOwnerType ? EnclosingTypeParameterCount(paramOwnerType) + parameter.Ordinal : parameter.Ordinal;
            if (idx < 0 || idx >= handles.Count) return null;
            var row = il.Reader.GetGenericParameter(handles[idx]);
            return DecodeAttributes(il, row.GetCustomAttributes(), owner is INamedTypeSymbol t ? IlGenericContext.For(t) : IlGenericContext.For((IMethodSymbol)owner)).ToList();
        }
        if (owner.MetadataToken != 0 || !owner.Locations.Any(l => l.IsInSource))
            return owner is INamedTypeSymbol frameworkOwner && FrameworkGenericParameterNullable(frameworkOwner, parameter.Ordinal) is { } frameworkList ? frameworkList : null;
        // Source: [Nullable] where the parameter's value differs from the context (ModuleCodeGen.NullableAttributes.cs).
        if (NullableGenericParameterAttributes(parameter) is { } nullable)
            return [.. nullable, .. parameter.GetAttributes().Select(FromAttributeData).OfType<AttributeInstance>()];
        // A parameter of a record or a type with a primary constructor: its byte is known, csc's omission of it (it equals the context) is not.
        if (owner is INamedTypeSymbol explicitOwner && ExplicitInfoOfMember(parameter) is not null && AnnotationsEnabled(explicitOwner))
        {
            try { return [NullableInstance([TypeParameterValue(parameter, true, explicitOwner)])!, .. parameter.GetAttributes().Select(FromAttributeData).OfType<AttributeInstance>()]; }
            catch (NullableUnsupported) { }
        }
        // Otherwise [Nullable] on constrained or annotated parameters is synthesized.
        if (parameter.HasNotNullConstraint || parameter.ConstraintTypes.Length > 0
            || (AnnotationsEnabled(owner) && !parameter.HasValueTypeConstraint && !parameter.HasUnmanagedTypeConstraint)
            || (owner is INamedTypeSymbol ownerType ? SynthesizesTypeAttributes(ownerType) : owner.ContainingType is { } c && SynthesizesTypeAttributes(c)))
            return null;
        return parameter.GetAttributes().Select(FromAttributeData).OfType<AttributeInstance>().ToList();
    }

    /// <summary>Lists the members <paramref name="kinds"/> names; with <paramref name="name"/>, only those called that.</summary>
    private void Describe(ITypeSymbol type, int kinds, string? name)
    {
        if (type is IArrayTypeSymbol array) { DescribeArrayType(array, kinds, name); return; }
        if (type is not INamedTypeSymbol named || named.TypeKind is TypeKind.Error) return;
        CheckNotCanonical(type, "reflection metadata");
        var real = RealType(named) as INamedTypeSymbol ?? named;
        if (!_reflectionEntries.TryGetValue(type, out var entry))
        {
            entry = new ReflectionEntry { Type = type, Mt = MetadataMethodTable(type) };
            _reflectionEntries[type] = entry;
            _reflectionOrder.Add(entry);
        }
        // Open definitions (typeof(Impl<>)) list no members unless explicitly queried/marked or NullabilityInfoContext asked.
        if (named.IsDefinition && named.IsGenericType && !_nullabilityQueried && !_openDefinitionsReflectable.Contains(named.OriginalDefinition)) return;
        // Distinguish PublicParameterlessConstructor (0x1) from PublicConstructors (0x3) so types annotated with
        // only 0x1 keep only their parameterless public constructor rather than rooting all multi-arg constructors.
        bool wantAllPublicCtors = (kinds & DamPublicConstructors) == DamPublicConstructors;
        bool wantParamlessPublicCtor = !wantAllPublicCtors && (kinds & DamPublicParameterlessConstructor) != 0;
        uint wanted = (wantAllPublicCtors ? RiPublicConstructors : 0) | ((kinds & DamNonPublicConstructors) != 0 ? RiNonPublicConstructors : 0)
            | ((kinds & DamPublicMethods) != 0 ? RiPublicMethods : 0) | ((kinds & DamNonPublicMethods) != 0 ? RiNonPublicMethods : 0)
            | ((kinds & DamPublicProperties) != 0 ? RiPublicProperties : 0) | ((kinds & DamNonPublicProperties) != 0 ? RiNonPublicProperties : 0)
            | ((kinds & DamPublicFields) != 0 ? RiPublicFields : 0) | ((kinds & DamNonPublicFields) != 0 ? RiNonPublicFields : 0)
            | ((kinds & DamPublicEvents) != 0 ? RiPublicEvents : 0) | ((kinds & DamNonPublicEvents) != 0 ? RiNonPublicEvents : 0);
        // Events are described only for programs that read them (Type.GetEvent/GetEvents): like the table itself, they
        // cost nothing otherwise. NoteEventsQueried replays what was marked before the first such call.
        if (!_eventsQueried) wanted &= ~(RiPublicEvents | RiNonPublicEvents);
        var added = wanted & ~entry.Complete;
        if (name is null)
        {
            var alreadyDescribed = entry.Described;
            if (entry.PublicParameterlessCtorDescribed) alreadyDescribed &= ~RiPublicConstructors;
            added &= ~alreadyDescribed;
        }
        bool addParamlessPublicCtor = name is null && wantParamlessPublicCtor
            && !entry.PublicParameterlessCtorDescribed && (entry.Complete & RiPublicConstructors) == 0;
        if (added == 0 && !addParamlessPublicCtor) return;
        if (name is null && (added & RiPublicConstructors) != 0 && entry.PublicParameterlessCtorDescribed)
        {
            // Upgrading from 0x1 to 0x3: remove the earlier parameterless entry so all public constructors stay in declaration order.
            for (var i = entry.Constructors.Count - 1; i >= 0; i--)
                if (entry.Constructors[i].Method is { IsStatic: false, DeclaredAccessibility: Accessibility.Public } prev)
                {
                    entry.Listed.Remove(prev);
                    entry.Constructors.RemoveAt(i);
                }
            entry.PublicParameterlessCtorDescribed = false;
        }
        entry.Described |= added;
        if (name is null) entry.Complete |= added;
        if (addParamlessPublicCtor)
        {
            entry.PublicParameterlessCtorDescribed = true;
            entry.Described |= RiPublicConstructors;
        }
        bool Wanted(ISymbol member, uint publicBit, uint nonPublicBit) =>
            (added & (member.DeclaredAccessibility == Accessibility.Public ? publicBit : nonPublicBit)) != 0
            && (name is null || member.MetadataName == name) && !entry.Listed.Contains(member);
        foreach (var ctor in real.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared && real.IsValueType) continue; // a struct's default constructor isn't metadata
            bool keepCtor = (name is null or ".ctor") && (Wanted(ctor, RiPublicConstructors, RiNonPublicConstructors)
                || (addParamlessPublicCtor && ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.IsEmpty && !entry.Listed.Contains(ctor)));
            if (keepCtor && entry.Listed.Add(ctor))
                entry.Constructors.Add(MethodRecord(ctor, invoker: true));
        }
        // The type initializer is a (static, private) constructor in metadata: GetConstructors(Static | NonPublic)
        // and TypeInfo.DeclaredConstructors list it. Not invocable, as in .NET.
        foreach (var cctor in real.StaticConstructors)
            if ((name is null or ".cctor") && Wanted(cctor, RiPublicConstructors, RiNonPublicConstructors) && entry.Listed.Add(cctor))
                entry.Constructors.Add(MethodRecord(cctor, invoker: false));
        if ((added & (RiPublicProperties | RiNonPublicProperties)) != 0) DescribeProperties(entry, real, added, name);
        if ((added & (RiPublicFields | RiNonPublicFields)) != 0) DescribeFields(entry, real, added, name);
        if ((added & (RiPublicEvents | RiNonPublicEvents)) != 0) DescribeEvents(entry, real, added, name);
        if ((added & (RiPublicMethods | RiNonPublicMethods)) == 0) return;
        // Local functions and lambdas that use `this` are non-public methods csc adds to a type (and its subtypes see the
        // internal ones); Roslyn doesn't list them, so a list of the non-public methods would be short.
        if (name is null && (added & RiNonPublicMethods) != 0)
            for (INamedTypeSymbol? t = real; t is not null; t = t.BaseType)
                if (t.OriginalDefinition.Locations.Any(l => l.IsInSource) && HasCompilerGeneratedMethods(t.OriginalDefinition))
                {
                    added &= ~RiNonPublicMethods;
                    entry.Described &= ~RiNonPublicMethods;
                    entry.Complete &= ~RiNonPublicMethods;
                    break;
                }
        // Declared methods, then inherited ones not overridden (RuntimeType's order: most derived first).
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
                if (!Wanted(m, RiPublicMethods, RiNonPublicMethods)) continue;
                var root = ClassLayout.RootOf(m.OriginalDefinition);
                if ((m.IsVirtual || m.IsOverride || m.IsAbstract) && !seen.Add(root)) continue; // overridden lower down
                MethodRecordData record;
                try { record = MethodRecord(m, invoker: true, lazy: true); }
                catch (CompileError error)
                {
                    if (s_traceDam) Console.Error.WriteLine($"[csharpc] cannot describe {m} of {real}: {error.Message}");
                    // A method csharpc can't describe (a parameter of a type it doesn't support, such as Half in a
                    // Razor slice's Write overloads): listing methods of that visibility throws instead of omitting it.
                    var bit = m.DeclaredAccessibility == Accessibility.Public ? RiPublicMethods : RiNonPublicMethods;
                    entry.Described &= ~bit;
                    entry.Complete &= ~bit;
                    added &= ~bit;
                    continue;
                }
                entry.Listed.Add(m);
                entry.Methods.Add(record);
                if (name is not null && m.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
                    && m.AssociatedSymbol is IPropertySymbol accessorProp && accessorProp.ContainingType is { } propOwner)
                {
                    var propPublic = accessorProp.GetMethod?.DeclaredAccessibility == Accessibility.Public
                        || accessorProp.SetMethod?.DeclaredAccessibility == Accessibility.Public;
                    MarkDynamicallyAccessed(propOwner, propPublic ? DamPublicProperties : DamNonPublicProperties, accessorProp.MetadataName);
                }
            }
        }
    }

    /// <summary>Declared properties, then inherited ones not overridden; public when an accessor is (RuntimePropertyInfo's rule).</summary>
    private void DescribeProperties(ReflectionEntry entry, INamedTypeSymbol real, uint added, string? name)
    {
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var listed in entry.Properties) seen.Add(PropertyRoot(listed.Property));
        for (INamedTypeSymbol? t = real; t is not null; t = t.BaseType)
        {
            foreach (var p in t.GetMembers().OfType<IPropertySymbol>())
            {
                if (name is not null && p.MetadataName != name) continue;
                bool isPublic = p.GetMethod?.DeclaredAccessibility == Accessibility.Public || p.SetMethod?.DeclaredAccessibility == Accessibility.Public;
                if (!SymbolEqualityComparer.Default.Equals(t, real) && !isPublic
                    && (p.GetMethod?.DeclaredAccessibility ?? Accessibility.Private) == Accessibility.Private
                    && (p.SetMethod?.DeclaredAccessibility ?? Accessibility.Private) == Accessibility.Private)
                    continue; // inherited private properties aren't listed
                if ((added & (isPublic ? RiPublicProperties : RiNonPublicProperties)) == 0) continue;
                if (!seen.Add(PropertyRoot(p))) continue; // overridden lower down
                var definition = p.OriginalDefinition;
                var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
                AttributeSet attributes;
                if (il is not null)
                    attributes = new AttributeSet(DecodeAttributes(il, il.PropertyDefinitionOf(definition).GetCustomAttributes(), IlGenericContext.For(definition.ContainingType)).ToList(), 0, false);
                else
                {
                    var pset = SourcePropertyAttributes(definition);
                    attributes = (definition.MetadataToken != 0 || !definition.Locations.Any(l => l.IsInSource))
                        ? pset with { Unknown = true, NullableExplicit = pset.NullableExplicit || FrameworkPropertyNullable(definition) is not null }
                        : pset;
                }
                if (ShouldApplyAttributeDataflow(p)) KeepDamAttributeArguments(attributes.Instances);
                MarkPropertyAccessors(p);
                uint flags = (isPublic ? 1u : 0u) | (p.IsStatic ? 2u : 0u) | (p.RefKind != RefKind.None ? 4u /* CSRT_PROPERTY_BYREF */ : 0u)
                    | (HasModReqIn(p.RefCustomModifiers) ? 8u /* CSRT_PROPERTY_MODREQ_IN */ : 0u);
                entry.Properties.Add(new PropertyRecordData(p, CString(p.MetadataName), MetadataMethodTable(DynamicErasure.Erase(p.Type, Compilation)),
                    p.GetMethod is { } getter ? MethodRecord(getter, invoker: true) : null,
                    p.SetMethod is { } setter ? MethodRecord(setter, invoker: true) : null, Attributes(attributes), flags));
                var overriddenProp = p.OverriddenProperty
                    ?? (p.GetMethod?.OverriddenMethod?.AssociatedSymbol as IPropertySymbol)
                    ?? (p.SetMethod?.OverriddenMethod?.AssociatedSymbol as IPropertySymbol);
                if (overriddenProp is { ContainingType: { } baseOwner } && !SymbolEqualityComparer.Default.Equals(baseOwner, t))
                {
                    var basePublic = overriddenProp.GetMethod?.DeclaredAccessibility == Accessibility.Public
                        || overriddenProp.SetMethod?.DeclaredAccessibility == Accessibility.Public;
                    MarkDynamicallyAccessed(baseOwner, basePublic ? DamPublicProperties : DamNonPublicProperties, overriddenProp.MetadataName);
                }
            }
        }
    }

    /// <summary>
    /// Declared fields, then the non-private fields of base types (RuntimeType's
    /// PopulateFields). A reference-assembly type in the chain hides its non-public fields, so those
    /// aren't listed at all: asking for them throws instead of answering with fewer fields than .NET.
    /// </summary>
    private void DescribeFields(ReflectionEntry entry, INamedTypeSymbol real, uint added, string? name)
    {
        for (INamedTypeSymbol? t = real; t is not null; t = t.BaseType)
        {
            if (t.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum) break;
            if ((added & RiNonPublicFields) != 0 && t.OriginalDefinition.MetadataToken != 0 && Il.OwnerOf(t.OriginalDefinition) is null)
            {
                Unknown(RiNonPublicFields);
                // Only the framework's own IL (FrameworkGetFields) and a by-name lookup (GetField) may read
                // what was listed above this hidden base; GetFields still throws NotSupportedException.
                entry.Described |= RiFieldsHidden;
                entry.Complete |= RiFieldsHidden;
            }
            var own = SymbolEqualityComparer.Default.Equals(t, real);
            if (own && t.TypeKind == TypeKind.Enum && (added & RiPublicFields) != 0 && (name is null || name == "value__"))
            {
                // The enum's instance field: Roslyn has no symbol for it.
                var underlying = t.EnumUnderlyingType!;
                var message = $"Reading 'value__' of '{t.ToDisplayString()}' through reflection is not supported by csharpc yet.";
                var stub = SyntheticFunction(Mangler.TypeSymbol(t, "value__$reflectget"), Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr), (g, _) => g.EmitThrowingFactory(message), cold: true);
                var setStub = SyntheticFunction(Mangler.TypeSymbol(t, "value__$reflectset"), Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr), (g, _) => g.EmitThrowingFactory(message), cold: true);
                entry.Fields.Add(new FieldRecordData(CString("value__"), MetadataMethodTable(t), MetadataMethodTable(underlying), stub, setStub, [], 0x606));
            }
            // CoreCLR's order: instance fields, then static ones (its FieldDescs), then constants (metadata only).
            var members = FieldMembersInOrder(t, out var unknownEventBits);
            foreach (var member in members)
            {
                if (member is IEventSymbol fieldLike)
                {
                    // The compiler-generated private backing field of a field-like event: Roslyn hides it, .NET lists it.
                    if (name is not null && fieldLike.MetadataName != name) continue;
                    var eventBit = EventBackingFieldBit(fieldLike);
                    if (!own && eventBit == RiNonPublicFields && EventBackingFieldIsPrivate(fieldLike)) continue; // inherited private fields aren't listed
                    if ((added & eventBit) == 0 || entry.ListedBackingFields.Contains(fieldLike)) continue;
                    FieldRecordData? backing = null;
                    try { backing = EventBackingFieldRecord(fieldLike); }
                    catch (CompileError) { }
                    if (backing is null)
                    {
                        Unknown(eventBit); // listing that kind throws instead of omitting the field
                        continue;
                    }
                    entry.ListedBackingFields.Add(fieldLike);
                    entry.Fields.Add(backing);
                    continue;
                }
                var f = (IFieldSymbol)member;
                if (name is not null && f.MetadataName != name) continue;
                if (!own && f.DeclaredAccessibility == Accessibility.Private) continue;
                var bit = f.DeclaredAccessibility == Accessibility.Public ? RiPublicFields : RiNonPublicFields;
                if ((added & bit) == 0 || entry.Listed.Contains(f)) continue;
                FieldRecordData? record = null;
                // Pointer fields read and write as System.Reflection.Pointer boxes (FieldInfo.GetValue/SetValue, as .NET's).
                if (!f.IsFixedSizeBuffer && !f.Type.IsRefLikeType && f.RefKind == RefKind.None && f.Type is not IFunctionPointerTypeSymbol)
                    try { record = FieldRecord(f); }
                    catch (CompileError) { }
                if (record is null)
                {
                    Unknown(bit); // a field csharpc can't describe: listing that kind throws instead of omitting it
                    continue;
                }
                entry.Listed.Add(f);
                entry.Fields.Add(record);
            }
            if ((unknownEventBits & RiPublicFields) != 0) Unknown(RiPublicFields);
            if ((unknownEventBits & RiNonPublicFields) != 0) Unknown(RiNonPublicFields);
        }

        void Unknown(uint bit)
        {
            entry.Described &= ~bit;
            entry.Complete &= ~bit;
            added &= ~bit;
        }
    }

    /// <summary>
    /// A type's fields and the field-like events (standing for their backing fields) in CoreCLR's order: instance
    /// fields, static ones, constants, each in declaration order (metadata order for IL types, where an event's
    /// backing field is the FieldDef named like it).
    /// </summary>
    private List<ISymbol> FieldMembersInOrder(INamedTypeSymbol type, out uint unknownEventBits)
    {
        var il = type.OriginalDefinition.MetadataToken != 0 ? Il.OwnerOf(type.OriginalDefinition) : null;
        var items = new List<(ISymbol Member, int Class, int Order)>();
        unknownEventBits = 0;
        int position = 0;
        foreach (var member in type.GetMembers())
        {
            position++;
            if (member is IFieldSymbol f)
            {
                var row = il is not null && f.OriginalDefinition.MetadataToken != 0
                    ? MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(f.OriginalDefinition.MetadataToken)) : position;
                items.Add((f, f.IsConst ? 2 : f.IsStatic ? 1 : 0, row));
            }
            else if (member is IEventSymbol e)
            {
                try
                {
                    if (HasEventBackingField(e, il))
                    {
                        var row = il is not null ? MetadataTokens.GetRowNumber(il.BackingFieldOf(e)!.Value.Handle) : position;
                        items.Add((e, e.IsStatic ? 1 : 0, row));
                    }
                }
                catch (CompileError)
                {
                    unknownEventBits |= RiNonPublicFields;
                }
            }
        }
        return items.OrderBy(i => i.Class).ThenBy(i => i.Order).Select(i => i.Member).ToList();
    }

    /// <summary>
    /// Whether the event is field-like: csc gives it a private backing field (named like the event) of the handler type.
    /// A source event with explicit accessors, an abstract or extern one and an interface's have none; IL events are
    /// field-like when a field named like them exists.
    /// </summary>
    private bool HasEventBackingField(IEventSymbol e, IlAssembly? il)
    {
        if (il is not null) return il.HasBackingField(e);
        if (e.OriginalDefinition.MetadataToken != 0) return false; // a reference assembly's: its private fields are hidden (and reported unknown)
        if (e.IsAbstract || e.IsExtern || e.ContainingType.TypeKind == TypeKind.Interface || e.AddMethod is not { IsImplicitlyDeclared: true }) return false;
        // Partial events (C# 14) are described by neither part's symbol alone.
        if (e.PartialDefinitionPart is not null || e.PartialImplementationPart is not null)
            throw CompileError.Unsupported($"reflection over the backing field of the partial event '{e}'", e);
        return true;
    }

    /// <summary>The backing field's FieldAttributes: as csc emits it for source (private, static for a static event), metadata's for IL.</summary>
    private uint EventBackingFieldAttributes(IEventSymbol e)
    {
        var definition = e.OriginalDefinition;
        if (definition.MetadataToken != 0 && Il.OwnerOf(definition) is { } il)
            return (uint)il.BackingFieldOf(definition)!.Value.Definition.Attributes;
        return 1u | (e.IsStatic ? 0x10u : 0);
    }

    private bool EventBackingFieldIsPrivate(IEventSymbol e) => (EventBackingFieldAttributes(e) & 7) == 1;

    private uint EventBackingFieldBit(IEventSymbol e) => (EventBackingFieldAttributes(e) & 7) == 6 ? RiPublicFields : RiNonPublicFields;

    private const uint FieldAttributesUnknown = 1u << 30; // CSRT_FIELD_ATTRIBUTES_UNKNOWN

    private FieldRecordData EventBackingFieldRecord(IEventSymbol e)
    {
        var definition = e.OriginalDefinition;
        var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
        uint attributes = EventBackingFieldAttributes(e);
        List<AttributeInstance> instances;
        if (il is not null)
            instances = DecodeAttributes(il, il.BackingFieldOf(definition)!.Value.Definition.GetCustomAttributes(), IlGenericContext.For(definition.ContainingType)).ToList();
        else
        {
            instances = [];
            // csc puts a [Nullable] attribute on the backing field where it does on the event, before [CompilerGenerated].
            if (NullableEventAttributes(definition) is { } nullable) instances.AddRange(nullable);
            else if (NeedsNullableAttribute(definition)) attributes |= FieldAttributesUnknown;
            AddCompilerGeneratedFieldAttributes(instances);
            // `[field: X] event E;`: Roslyn's event symbol doesn't expose the attributes the field gets.
            if (definition.DeclaringSyntaxReferences.Any(r => r.GetSyntax().AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax>()
                    .Any(d => d.AttributeLists.Any(l => l.Target?.Identifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.FieldKeyword) == true))))
                attributes |= FieldAttributesUnknown;
        }
        if (ShouldApplyAttributeDataflow(e)) KeepDamAttributeArguments(instances);
        return new FieldRecordData(CString(e.MetadataName), MetadataMethodTable(e.ContainingType), MetadataMethodTable(DynamicErasure.Erase(e.Type, Compilation)),
            EventFieldAccessor(e, set: false), EventFieldAccessor(e, set: true), Attributes(instances), attributes);
    }

    /// <summary>[CompilerGenerated] and [DebuggerBrowsable(Never)]: what the compiler puts on the backing field of an auto-property or a field-like event.</summary>
    private void AddCompilerGeneratedFieldAttributes(List<AttributeInstance> instances)
    {
        if (PseudoAttribute("System.Runtime.CompilerServices.CompilerGeneratedAttribute") is { } generated) instances.Add(generated);
        if (Compilation.GetTypeByMetadataName("System.Diagnostics.DebuggerBrowsableAttribute") is { } browsable
            && Compilation.GetTypeByMetadataName("System.Diagnostics.DebuggerBrowsableState") is { } state
            && browsable.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 1) is { } ctor)
            instances.Add(new AttributeInstance(ctor, [new AttributeValue(state, 0)], []));
    }

    private LLVMValueRef EventFieldAccessor(IEventSymbol e, bool set)
    {
        if (_fieldAccessors.TryGetValue((e, set), out var existing)) return existing;
        return _fieldAccessors[(e, set)] = NewEventFieldAccessor(e, set);
    }

    private LLVMValueRef NewEventFieldAccessor(IEventSymbol e, bool set)
    {
        var name = Mangler.TypeSymbol(e.ContainingType, e.Name + (set ? "$eventfield$reflectset" : "$eventfield$reflectget"));
        var type = set ? Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr) : Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr);
        try { return SyntheticFunction(name, type, (g, syntax) => g.EmitEventFieldAccessor(e, set, syntax), cold: true); }
        catch (CompileError)
        {
            var message = $"{(set ? "Setting" : "Reading")} the backing field of the event '{e.ToDisplayString()}' through reflection is not supported by csharpc yet.";
            return SyntheticFunction(name, type, (g, _) => g.EmitThrowingFactory(message), cold: true);
        }
    }

    /// <summary>
    /// RuntimeType.GetEvents' list: the declared events, then those of the base types (inherited private ones aren't
    /// listed); public when an accessor is. Hiding by name is the query's job (GetEvents drops a base event of a
    /// name the derived type has).
    /// </summary>
    private void DescribeEvents(ReflectionEntry entry, INamedTypeSymbol real, uint added, string? name)
    {
        for (INamedTypeSymbol? t = real; t is not null; t = t.BaseType)
        {
            if (t.SpecialType is SpecialType.System_Object) break;
            var own = SymbolEqualityComparer.Default.Equals(t, real);
            foreach (var e in t.GetMembers().OfType<IEventSymbol>())
            {
                if (name is not null && e.MetadataName != name) continue;
                bool isPublic = e.AddMethod?.DeclaredAccessibility == Accessibility.Public || e.RemoveMethod?.DeclaredAccessibility == Accessibility.Public;
                bool anyVisible = isPublic || e.AddMethod?.DeclaredAccessibility is not (null or Accessibility.Private)
                    || e.RemoveMethod?.DeclaredAccessibility is not (null or Accessibility.Private);
                if (!own && !anyVisible) continue; // inherited private events aren't listed
                var bit = isPublic ? RiPublicEvents : RiNonPublicEvents;
                if ((added & bit) == 0 || entry.Listed.Contains(e)) continue;
                EventRecordData? record = null;
                try { record = EventRecord(e, inherited: !own); }
                catch (CompileError) { }
                if (record is null)
                {
                    // An event csharpc can't describe: listing that kind throws instead of omitting it.
                    entry.Described &= ~bit;
                    entry.Complete &= ~bit;
                    added &= ~bit;
                    continue;
                }
                entry.Listed.Add(e);
                entry.Events.Add(record);
                MarkEventAccessors(e);
            }
        }
    }

    private EventRecordData EventRecord(IEventSymbol e, bool inherited)
    {
        var definition = e.OriginalDefinition;
        var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
        uint eventAttributes = 0, flags = 0;
        List<AttributeInstance> instances;
        if (il is not null)
        {
            var row = il.EventDefinitionOf(definition);
            eventAttributes = (uint)row.Attributes;
            instances = DecodeAttributes(il, row.GetCustomAttributes(), IlGenericContext.For(definition.ContainingType)).ToList();
            if (row.GetAccessors().Others.Length > 0) flags |= 8; // CSRT_EVENT_HAS_OTHER_METHODS
        }
        else
        {
            instances = definition.GetAttributes().Select(FromAttributeData).OfType<AttributeInstance>().ToList();
            // Reference-assembly events: the implementation's attributes can differ. Source events whose type needs
            // a [Nullable] attribute csc synthesizes (Roslyn's symbols omit them) have it listed first when csharpc can reproduce it.
            var nullable = definition.MetadataToken == 0 ? NullableEventAttributes(definition) : null;
            if (nullable is not null) instances.InsertRange(0, nullable);
            if (definition.MetadataToken != 0 || (nullable is null && NeedsNullableAttribute(definition))) flags |= 4; // CSRT_EVENT_ATTRIBUTES_UNKNOWN
        }
        // Inherited events don't expose private accessors; a virtual one stands for the override visible from the
        // reflected type, which a C# override of an event lists as its own event instead.
        MethodRecordData? Accessor(IMethodSymbol? m) =>
            m is null || (inherited && m.DeclaredAccessibility == Accessibility.Private) ? null : MethodRecord(m, invoker: true, lazy: true);
        var add = Accessor(e.AddMethod);
        var remove = Accessor(e.RemoveMethod);
        if (e.AddMethod?.DeclaredAccessibility == Accessibility.Public || e.RemoveMethod?.DeclaredAccessibility == Accessibility.Public) flags |= 1; // CSRT_EVENT_PUBLIC
        if (e.IsStatic) flags |= 2; // CSRT_EVENT_STATIC
        if (ShouldApplyAttributeDataflow(e)) KeepDamAttributeArguments(instances);
        return new EventRecordData(e, CString(e.MetadataName), MetadataMethodTable(e.ContainingType), MetadataMethodTable(e.Type), add, remove, null,
            Attributes(instances), flags, eventAttributes);
    }

    /// <summary>
    /// A source event in an annotations-enabled context whose type is annotated (`event Action? E`) or that shares a
    /// type with such events gets [Nullable]/[NullableContext] attributes from csc, which Roslyn's symbols hide.
    /// </summary>
    private bool NeedsNullableAttribute(IEventSymbol e)
    {
        // The annotations come from the syntax (codegen's compilation has the nullable context off): any reference type may carry one.
        return AnnotationsEnabled(e) && NullableRelevant(e.Type);
    }

    private FieldRecordData FieldRecord(IFieldSymbol field)
    {
        var definition = field.OriginalDefinition;
        var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
        uint attributes;
        AttributeSet set;
        if (il is not null)
        {
            var row = il.FieldDefinitionOf(definition);
            attributes = (uint)row.Attributes;
            // [NonSerialized], [MarshalAs] and [FieldOffset] are pseudo-custom attributes CoreCLR adds from flags.
#pragma warning disable SYSLIB0050 // ECMA-335 FieldAttributes.NotSerialized metadata flag inspection
            var pseudoFlags = row.Attributes.HasFlag(System.Reflection.FieldAttributes.NotSerialized) || row.Attributes.HasFlag(System.Reflection.FieldAttributes.HasFieldMarshal)
                || row.GetOffset() != -1;
#pragma warning restore SYSLIB0050
            set = new AttributeSet(DecodeAttributes(il, row.GetCustomAttributes(), IlGenericContext.For(definition.ContainingType)).ToList(), 0, pseudoFlags);
        }
        else
        {
            attributes = field.DeclaredAccessibility switch
            {
                Accessibility.Private => 1u, Accessibility.ProtectedAndInternal => 2u, Accessibility.Internal => 3u,
                Accessibility.Protected => 4u, Accessibility.ProtectedOrInternal => 5u, _ => 6u,
            };
            if (field.IsStatic) attributes |= 0x10;
            if (field.IsReadOnly) attributes |= 0x20;
            if (field.IsConst) attributes |= 0x40 | 0x8000; // Literal | HasDefault
            if (field.IsImplicitlyDeclared && field.AssociatedSymbol is not IPropertySymbol)
                throw CompileError.Unsupported($"reflection over the compiler-generated field '{field}'", field);
            var fset = SourceFieldAttributes(definition);
            set = (definition.MetadataToken != 0 || !definition.Locations.Any(l => l.IsInSource))
                ? fset with { Unknown = true, NullableExplicit = fset.NullableExplicit || FrameworkFieldNullable(definition) is not null }
                : fset;
        }
        if (field.IsVolatile) attributes |= 1u << 29; // CSRT_FIELD_VOLATILE
        if (ShouldApplyAttributeDataflow(field)) KeepDamAttributeArguments(set.Instances);
        return new FieldRecordData(CString(field.MetadataName), MetadataMethodTable(field.ContainingType), MetadataMethodTable(DynamicErasure.Erase(field.Type, Compilation)),
            FieldAccessor(field, set: false), FieldAccessor(field, set: true), Attributes(set), attributes);
    }

    /// <summary>object Get(object target) / void Set(object target, object value); one that throws when csharpc can't access the field.</summary>
    private LLVMValueRef FieldAccessor(IFieldSymbol field, bool set)
    {
        if (_fieldAccessors.TryGetValue((field, set), out var existing)) return existing;
        return _fieldAccessors[(field, set)] = NewFieldAccessor(field, set);
    }

    private readonly Dictionary<(ISymbol, bool), LLVMValueRef> _fieldAccessors = new(FieldAccessorKey.Instance);

    private sealed class FieldAccessorKey : IEqualityComparer<(ISymbol Field, bool Set)>
    {
        public static readonly FieldAccessorKey Instance = new();
        public bool Equals((ISymbol Field, bool Set) x, (ISymbol Field, bool Set) y) => x.Set == y.Set && SymbolEqualityComparer.Default.Equals(x.Field, y.Field);
        public int GetHashCode((ISymbol Field, bool Set) key) => SymbolEqualityComparer.Default.GetHashCode(key.Field) * 2 + (key.Set ? 1 : 0);
    }

    private LLVMValueRef NewFieldAccessor(IFieldSymbol field, bool set)
    {
        var name = Mangler.TypeSymbol(field.ContainingType, field.Name + (set ? "$reflectset" : "$reflectget"));
        var type = set ? Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr) : Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr);
        // A field of an open generic type (described for NullabilityInfoContext): there is no code for it to read or write.
        if (TypeSubstitution.IsOpen(field.ContainingType))
        {
            var openMessage = $"{(set ? "Setting" : "Reading")} the field '{field.ToDisplayString()}' of an open generic type through reflection is not possible.";
            return SyntheticFunction(name, type, (g, _) => g.EmitThrowingFactory(openMessage), cold: true);
        }
        try { return SyntheticFunction(name, type, (g, syntax) => g.EmitFieldAccessor(field, set, syntax), cold: true); }
        catch (CompileError)
        {
            var message = $"{(set ? "Setting" : "Reading")} the field '{field.ToDisplayString()}' through reflection is not supported by csharpc yet.";
            return SyntheticFunction(name, type, (g, _) => g.EmitThrowingFactory(message), cold: true);
        }
    }

    private static ISymbol PropertyRoot(IPropertySymbol p)
    {
        while (p.OverriddenProperty is { } overridden) p = overridden;
        return p.OriginalDefinition;
    }

    internal MethodRecordData MethodRecord(IMethodSymbol method, bool invoker, bool lazy = false, bool includeAttributes = true)
    {
        if (_methodRecords.TryGetValue(method, out var existing))
        {
            if (includeAttributes && existing.AttributesPending) FillMethodAttributes(existing);
            // A use that needs the invoker now (a property accessor's record) makes a lazily listed method's.
            if (invoker && !lazy && (existing.InvokePending || existing.FunctionPending)) FillLazyInvoker(existing, invoke: true, function: true);
            if (!invoker || !existing.Invoke.IsNull || existing.InvokePending) return existing;
        }
        var none = LlvmContext.Null(Llvm.Ptr);
        var parameters = new List<ParameterRecordData>();
        var definition = method.OriginalDefinition;
        var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
        var ilParameters = il is not null ? IlParameters(il, definition) : null;
        // A generic method definition (typeof(C).GetMethod("M") of `void M<T>(T x)`): its parameters,
        // return type and generic arguments expose type parameter Type objects; invoking or MakeGenericMethod without closing still checks flags.
        var genericDefinition = method.IsGenericMethod && method.TypeArguments.Any(t => t is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method });
        LLVMValueRef SignatureType(ITypeSymbol type) => MetadataMethodTable(DynamicErasure.Erase(type, Compilation));
        // Metadata only native layout needed (a generic method of a type made with MakeGenericType, trimmed metadata): NativeAOT
        // keeps its name and signature, but no parameter names, default values or custom attributes, and no invoke stub.
        var limited = IsLimitedMetadata(definition);
        var applyAttrDataflow = !limited && ShouldApplyAttributeDataflow(method);
        foreach (var p in method.Parameters)
        {
            (IlAssembly, Parameter)? row = ilParameters is not null && ilParameters.TryGetValue(p.Ordinal + 1, out var r) ? r : null;
            uint flags = ParameterAttributesOf(p, row);
            if (p.RefKind != RefKind.None) flags |= 1u << 17; // CSRT_PARAM_BYREF
            if (HasModReqIn(p.RefCustomModifiers)) flags |= 1u << 18; // CSRT_PARAM_MODREQ_IN
            if (p.IsParams) flags |= 1u << 19; // CSRT_PARAM_PARAMARRAY
            var defaultValue = none;
            if (limited)
            {
                parameters.Add(new ParameterRecordData(none, SignatureType(p.Type), none, [], flags & ~0xFFFFu));
                continue;
            }
            if (p.HasExplicitDefaultValue)
            {
                flags |= 1u << 16; // CSRT_PARAM_HAS_DEFAULT
                defaultValue = DefaultValueFactory(p);
            }
            var paramAttrSet = ParameterAttributeSet(p, row);
            if (applyAttrDataflow) KeepDamAttributeArguments(paramAttrSet.Instances);
            var attributes = Attributes(paramAttrSet);
            parameters.Add(new ParameterRecordData(p.Name.Length == 0 ? none : CString(p.Name), SignatureType(p.Type), defaultValue, attributes, flags));
        }
        var invokable = invoker && !limited
            && method.Parameters.All(p => IsInvokableType(p.Type))
            && IsInvokableType(method.ReturnType)
            && (!method.IsAbstract || !method.IsStatic)
            && !method.IsExtern
            && !(method.MethodKind == MethodKind.Constructor && method.ContainingType.IsAbstract)
            && !(method.ContainingType.TypeKind == TypeKind.Delegate && method.MethodKind != MethodKind.DelegateInvoke)
            && ((method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.Runtime) == 0 || method.MethodKind == MethodKind.DelegateInvoke)
            && !TypeSubstitution.IsOpen(method);
        if (invokable)
        {
            // Parameters of an invokable reflected method can be activated via the ParameterInfo's Type
            // (CreateDelegate, RuntimeHelpers.Box, Array.CreateInstanceFromArrayType, params InvokeMember).
            foreach (var p in method.Parameters)
            {
                var pt = DynamicErasure.Erase(p.Type, Compilation);
                if (IsCanonDependent(pt) || TypeSubstitution.IsOpen(pt)) continue;
                try
                {
                    if (pt is INamedTypeSymbol { TypeKind: TypeKind.Delegate } del) { NoteDelegateType(del); TypeMethodTable(del, null!); }
                    else if (pt is IArrayTypeSymbol { IsSZArray: true }) TypeMethodTable(pt, null!);
                    else if (pt.IsValueType && !pt.IsRefLikeType) { TypeMethodTable(pt, null!); NoteStructBoxed(pt); }
                }
                catch (CompileError) { }
            }
        }
        var deferred = invokable && lazy;
        AttributeRecordList methodAttributes = [];
        uint inheritedAttrFlags = 0u;
        if (!limited)
        {
            if (includeAttributes)
            {
                if (applyAttrDataflow) KeepDamAttributeArguments(MethodAttributeSet(method, il).Instances);
                (methodAttributes, inheritedAttrFlags) = MethodAttributesWithInheritance(method, il);
            }
            else if (method.IsOverride && InheritsNoAttributes(method))
            {
                inheritedAttrFlags = 2u;
            }
        }
        AttributeRecordList returnAttributes = [];
        if (!limited)
        {
            var returnAttrSet = ReturnAttributeSet(method, il, ilParameters);
            if (applyAttrDataflow) KeepDamAttributeArguments(returnAttrSet.Instances);
            returnAttributes = Attributes(returnAttrSet);
        }
        var record = new MethodRecordData
        {
            Method = method,
            Name = CString(method.MethodKind == MethodKind.Constructor ? ".ctor" : method.MetadataName),
            Declaring = MetadataMethodTable(method.ContainingType),
            ReturnType = method.ReturnsVoid || method.MethodKind == MethodKind.Constructor ? none : SignatureType(method.ReturnType),
            Invoke = deferred ? default : invokable ? ReflectionInvoker(method) : none,
            Function = deferred ? default : none,
            InvokePending = deferred,
            FunctionPending = deferred,
            OpenPending = OpenInstanceDelegatable(method),
            Parameters = parameters,
            Attributes = methodAttributes,
            ReturnAttributes = returnAttributes,
            MethodAttributes = MethodAttributesOf(method),
            Flags = inheritedAttrFlags
                | (genericDefinition ? 4u /* CSRT_METHOD_GENERIC_DEFINITION */ : 0)
                | (method.RefKind != RefKind.None ? 8u /* CSRT_METHOD_BYREF_RETURN */ : 0)
                | (method.IsInitOnly ? 16u /* CSRT_METHOD_INIT_ONLY */ : 0) | (HasModReqIn(method.RefCustomModifiers) ? 32u /* CSRT_METHOD_RETURN_MODREQ_IN */ : 0)
                | (HasReturnRow(definition, ilParameters) ? 64u /* CSRT_METHOD_RETURN_ROW */ : 0)
                | (method.IsGenericMethod && !genericDefinition && !TypeSubstitution.IsOpen(method) ? 128u : 0)
                | ((uint)method.TypeParameters.Length << 16),
            ImplFlags = (uint)method.OriginalDefinition.MethodImplementationFlags,
            AttributesPending = !includeAttributes && !limited,
        };
        if (invokable && !deferred) AssignRecordFunction(record);
        if (genericDefinition && _genericMethodDefSeen.Add(method)) _genericMethodDefinitions.Add(method);
        if (!record.OpenPending && ValueTypeOpenDelegatable(method) && IsUserMethod(method) && !CoreLib.IsInstanceShadow(method))
            _valueTypeOpenRecords.Add(record);
        // The reflection stub is a root of the program: what it calls is reachable (IL failures there are errors).
        if (invokable && !deferred) NoteReference(method, virtualCall: method.MethodKind != MethodKind.Constructor);
        if (deferred || record.OpenPending) _lazyInvokerRecords.Add(record);
        return _methodRecords[method] = record;
    }

    private static bool IsInvokableType(ITypeSymbol type) => !type.IsRefLikeType && type is not IFunctionPointerTypeSymbol;

    /// <summary>
    /// GetCustomAttributes(inherit: true) of an override adds the inheritable attributes of the methods it
    /// overrides: when none of them has one, the answer is the method's own list; otherwise own attributes come
    /// first followed by inherited ones (bits 8..15 of Flags carry the inherited count).
    /// </summary>
    private (AttributeRecordList Attributes, uint InheritedFlags) MethodAttributesWithInheritance(IMethodSymbol method, IlAssembly? il)
    {
        var ownSet = MethodAttributeSet(method, il);
        var own = Attributes(ownSet);
        if (!method.IsOverride) return (own, 0u);
        var inherited = new List<AttributeInstance>();
        var seenSingle = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var a in ownSet.Instances)
            if (!IsAllowMultipleAttribute(a.Constructor.ContainingType)) seenSingle.Add(a.Constructor.ContainingType);
        for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
        {
            var definition = m.OriginalDefinition;
            var baseIl = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
            IEnumerable<AttributeInstance> attributes;
            try { attributes = MemberAttributeInstances(m, baseIl); }
            catch (CompileError) { return (own, 0u); }
            foreach (var a in attributes)
            {
                var attrClass = a.Constructor.ContainingType;
                if (!IsInheritedAttribute(attrClass)) continue;
                if (!IsAllowMultipleAttribute(attrClass) && !seenSingle.Add(attrClass)) continue;
                inherited.Add(a);
            }
        }
        if (inherited.Count == 0) return (own, 2u /* CSRT_METHOD_NO_INHERITED_ATTRIBUTES */);
        if (inherited.Count > 255) return (own, 0u);
        own.AddRange(Attributes(inherited));
        return (own, 2u | ((uint)inherited.Count << 8));
    }

    internal HashSet<(Frontend.Il.IlAssembly Owner, int Rid)> ReflectedIlMethodRids()
    {
        var set = new HashSet<(Frontend.Il.IlAssembly, int)>();
        void Add(IMethodSymbol method)
        {
            var def = method.OriginalDefinition;
            if (def.MetadataToken != 0 && Il.OwnerOf(def) is { } il)
                set.Add((il, def.MetadataToken & 0xFFFFFF));
        }
        foreach (var m in _methodRecords.Keys) Add(m);
        foreach (var m in _standaloneMethods.Keys) Add(m);
        foreach (var m in _genericMethodDefinitions) Add(m);
        return set;
    }

    private bool InheritsNoAttributes(IMethodSymbol method)
    {
        for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
        {
            var definition = m.OriginalDefinition;
            var il = definition.MetadataToken != 0 ? Il.OwnerOf(definition) : null;
            IEnumerable<AttributeInstance> attributes;
            try { attributes = MemberAttributeInstances(m, il); }
            catch (CompileError) { return false; }
            if (attributes.Any(a => IsInheritedAttribute(a.Constructor.ContainingType))) return false;
        }
        return true;
    }

    /// <summary>[AttributeUsage(Inherited = ...)] of an attribute class (true when not stated, as in .NET).</summary>
    private static bool IsInheritedAttribute(INamedTypeSymbol attribute)
    {
        for (var t = attribute; t is not null; t = t.BaseType)
            if (t.GetAttributes().FirstOrDefault(a => IsType(a.AttributeClass, "System", "AttributeUsageAttribute")) is { } usage)
                return usage.NamedArguments.FirstOrDefault(n => n.Key == "Inherited").Value.Value as bool? ?? true;
        return true;
    }

    /// <summary>[AttributeUsage(AllowMultiple = ...)] of an attribute class (false when not stated, as in .NET).</summary>
    private static bool IsAllowMultipleAttribute(INamedTypeSymbol attribute)
    {
        for (var t = attribute; t is not null; t = t.BaseType)
            if (t.GetAttributes().FirstOrDefault(a => IsType(a.AttributeClass, "System", "AttributeUsageAttribute")) is { } usage)
                return usage.NamedArguments.FirstOrDefault(n => n.Key == "AllowMultiple").Value.Value as bool? ?? false;
        return false;
    }

    /// <summary>The method's MethodAttributes: from metadata for IL methods, as Roslyn emits them for source.</summary>
    private uint MethodAttributesOf(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        if (definition.MetadataToken != 0 && Il.OwnerOf(definition) is { } il)
            return (uint)il.MethodDefinitionOf(definition).Attributes;
        uint access = definition.DeclaredAccessibility switch
        {
            Accessibility.Private => 1, Accessibility.ProtectedAndInternal => 2, Accessibility.Internal => 3,
            Accessibility.Protected => 4, Accessibility.ProtectedOrInternal => 5, Accessibility.Public => 6, _ => 1,
        };
        uint flags = access | 0x80; // C# emits hidebysig
        if (definition.IsStatic) flags |= 0x10;
        var implementsInterface = !definition.IsStatic && definition.MethodKind != MethodKind.Constructor
            && (definition.ExplicitInterfaceImplementations.Length > 0 || ImplementsInterfaceMember(definition));
        if (definition.IsVirtual || definition.IsAbstract || definition.IsOverride || implementsInterface)
        {
            flags |= 0x40;
            if (!definition.IsOverride && !definition.IsStatic) flags |= 0x100; // newslot
            if (definition.IsSealed || (implementsInterface && !definition.IsVirtual && !definition.IsAbstract && !definition.IsOverride)) flags |= 0x20; // final
        }
        if (definition.IsAbstract) flags |= 0x400;
        if (definition.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor) flags |= 0x800 | 0x1000;
        else if (definition.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove
                 or MethodKind.UserDefinedOperator or MethodKind.Conversion) flags |= 0x800;
        if (definition.GetDllImportData() is not null) flags |= 0x2000;
        return flags;
    }

    private readonly Dictionary<INamedTypeSymbol, HashSet<IMethodSymbol>> _implementedInterfaceMembers = new(SymbolEqualityComparer.Default);

    private bool ImplementsInterfaceMember(IMethodSymbol method)
    {
        var owner = method.ContainingType;
        if (!_implementedInterfaceMembers.TryGetValue(owner, out var set))
        {
            set = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var itf in owner.AllInterfaces)
                foreach (var member in itf.GetMembers().OfType<IMethodSymbol>())
                    if (owner.FindImplementationForInterfaceMember(member) is IMethodSymbol impl)
                        set.Add(impl);
            _implementedInterfaceMembers[owner] = set;
        }
        return set.Contains(method);
    }

    /// <summary>The parameter rows of an IL method by sequence number (0: the return value).</summary>
    private static Dictionary<int, (IlAssembly Assembly, Parameter Row)> IlParameters(IlAssembly il, IMethodSymbol method)
    {
        var rows = new Dictionary<int, (IlAssembly, Parameter)>();
        foreach (var handle in il.MethodDefinitionOf(method).GetParameters())
        {
            var row = il.Reader.GetParameter(handle);
            rows[row.SequenceNumber] = (il, row);
        }
        return rows;
    }

    /// <summary>
    /// Whether the return value has a parameter row: an IL method's table says; csc writes one for declared or synthesized attributes
    /// ([IsReadOnly], [Dynamic]...). One only [Nullable] may call for is the list's own "unknown" bit.
    /// </summary>
    private static bool HasReturnRow(IMethodSymbol method, Dictionary<int, (IlAssembly Assembly, Parameter Row)>? ilParameters) =>
        ilParameters is not null ? ilParameters.ContainsKey(0)
            : !method.GetReturnTypeAttributes().IsEmpty || method.RefKind == RefKind.RefReadOnly || NeedsTypeAttribute(method.ReturnType);

    /// <summary>modreq(InAttribute): ref readonly returns, and in parameters of virtual, interface and delegate methods.</summary>
    private static bool HasModReqIn(ImmutableArray<CustomModifier> modifiers) => modifiers.Any(m => m is { IsOptional: false, Modifier.Name: "InAttribute" });

    private static uint ParameterAttributesOf(IParameterSymbol p, (IlAssembly Assembly, Parameter Row)? row)
    {
        if (row is { } r) return (uint)r.Row.Attributes & 0xFFFF;
        uint flags = 0;
        if (p.RefKind == RefKind.Out) flags |= 0x2;                                // Out
        if (p.RefKind is RefKind.In or RefKind.RefReadOnlyParameter) flags |= 0x1; // In
        if (p.IsOptional) flags |= 0x10;                                           // Optional
        if (p.HasExplicitDefaultValue && (p.Type.SpecialType is not (SpecialType.System_Decimal or SpecialType.System_DateTime)
            || p.Type.SpecialType == SpecialType.System_DateTime && p.ExplicitDefaultValue is null)) flags |= 0x1000; // HasDefault (a decimal's is an attribute)
        return flags;
    }

    // ======================================================================================
    // Custom attributes
    // ======================================================================================

    private AttributeRecordList Attributes(IEnumerable<AttributeInstance> instances)
    {
        var list = new AttributeRecordList();
        if (Compilation.GetTypeByMetadataName("System.Attribute") is { } attribute) ArrayMethodTable(attribute); // Attribute.GetCustomAttributes' Attribute[]
        foreach (var instance in instances)
        {
            var type = instance.Constructor.ContainingType;
            // GetCustomAttributes(typeof(A), ...) returns an A[]: the program needs that array type.
            ArrayMethodTable(type);
            var key = AttributeKey(instance);
            if (!_attributeFactories.TryGetValue(key, out var factories))
            {
                var data = _attributeDataUsed ? AttributeData(instance) : default;
                _attributeFactories[key] = factories = (AttributeFactory(instance), data);
                if (!_attributeDataUsed) _deferredAttributeData.Add((key, instance));
            }
            else if (_attributeDataUsed && factories.Data.IsNull)
            {
                _attributeFactories[key] = factories = (factories.Create, AttributeData(instance));
            }
            var record = new AttributeRecordData(MetadataMethodTable(type), factories.Create, factories.Data);
            if (!_attributeDataUsed && factories.Data.IsNull) _deferredAttributeRecords.Add((record, key));
            list.Add(record);
        }
        return list;
    }

    // Identical applications (the compiler's [Nullable(1)] on hundreds of members) share their factories:
    // each call still creates a new attribute object, as GetCustomAttributes does.
    private readonly Dictionary<string, (LLVMValueRef Create, LLVMValueRef Data)> _attributeFactories = new(StringComparer.Ordinal);
    private readonly List<(string Key, AttributeInstance Instance)> _deferredAttributeData = [];
    private readonly List<(AttributeRecordData Record, string Key)> _deferredAttributeRecords = [];

    private bool FlushDeferredAttributeData()
    {
        if (_deferredAttributeData.Count == 0 && _deferredAttributeRecords.Count == 0) return false;
        for (var i = 0; i < _deferredAttributeData.Count; i++)
        {
            var (key, instance) = _deferredAttributeData[i];
            if (_attributeFactories.TryGetValue(key, out var factories) && factories.Data.IsNull)
                _attributeFactories[key] = (factories.Create, AttributeData(instance));
        }
        _deferredAttributeData.Clear();
        for (var i = 0; i < _deferredAttributeRecords.Count; i++)
        {
            var (record, key) = _deferredAttributeRecords[i];
            if (record.Data.IsNull) record.Data = _attributeFactories[key].Data;
        }
        _deferredAttributeRecords.Clear();
        return true;
    }

    private static string AttributeKey(AttributeInstance instance)
    {
        var key = new System.Text.StringBuilder(Mangler.Method(instance.Constructor));
        foreach (var value in instance.Fixed) AppendAttributeValue(key.Append('|'), value);
        foreach (var (name, isField, value) in instance.Named) AppendAttributeValue(key.Append('|').Append(isField ? 'F' : 'P').Append(name).Append('='), value);
        return key.ToString();
    }

    private static void AppendAttributeValue(System.Text.StringBuilder key, AttributeValue value)
    {
        key.Append(value.Type.ToDisplayString()).Append('@').Append(value.Type.ContainingAssembly?.Name).Append(':');
        switch (value.Value)
        {
            case null: key.Append('~'); break;
            case ImmutableArray<AttributeValue> array:
                key.Append('[').Append(array.Length).Append(']');
                foreach (var element in array) AppendAttributeValue(key.Append(','), element);
                break;
            case ITypeSymbol type: key.Append('T').Append(type.ToDisplayString()).Append('@').Append(type.ContainingAssembly?.Name); break;
            case string text: key.Append('"').Append(text.Length).Append(':').Append(text); break;
            case IFormattable number: key.Append(value.Value.GetType().Name).Append(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture)); break;
            default: key.Append(value.Value.GetType().Name).Append(value.Value); break;
        }
    }

    /// <summary>
    /// The custom attributes of a member as reflection returns them. IL members: read from metadata (Roslyn's
    /// symbols hide the compiler's own attributes, such as NullableAttribute, which .NET returns). Source
    /// members: the declared attributes plus those csc synthesizes (ModuleCodeGen.SourceAttributes.cs).
    /// </summary>
    private AttributeSet MethodAttributeSet(IMethodSymbol method, IlAssembly? il)
    {
        var definition = method.OriginalDefinition;
        if (il is null)
        {
            var mset = SourceMethodAttributes(definition);
            return (definition.MetadataToken != 0 || !definition.Locations.Any(l => l.IsInSource))
                ? mset with { Unknown = true, NullableExplicit = mset.NullableExplicit || FrameworkMethodNullable(definition) is not null }
                : mset;
        }
        var row = il.MethodDefinitionOf(definition);
        // [PreserveSig] is a pseudo-custom attribute taken from the method's flags ([DllImport] is another in CoreCLR; NativeAOT keeps none).
        var list = DecodeAttributes(il, row.GetCustomAttributes(), IlGenericContext.For(definition)).ToList();
        var pseudo = (row.ImplAttributes & System.Reflection.MethodImplAttributes.PreserveSig) != 0 && PseudoAttribute(PreserveSigName) is { } preserve ? preserve : null;
        if (pseudo is not null) list.Add(pseudo);
        return new AttributeSet(list, pseudo is null ? 0 : 1, false);
    }

    private IEnumerable<AttributeInstance> MemberAttributeInstances(IMethodSymbol method, IlAssembly? il) => MethodAttributeSet(method, il).Instances;

    /// <summary>The attributes of the return value: the sequence-0 parameter row of an IL method, csc's for source.</summary>
    private AttributeSet ReturnAttributeSet(IMethodSymbol method, IlAssembly? il, Dictionary<int, (IlAssembly Assembly, Parameter Row)>? ilParameters)
    {
        if (il is null || ilParameters is null)
        {
            // Reference-assembly methods (the BCL): Roslyn hides the attributes the compiler decodes, so the list is not known.
            if (!method.OriginalDefinition.Locations.Any(l => l.IsInSource)) return FrameworkParameterNullable(method.OriginalDefinition, 0) is { } returnNullable ? FrameworkNullableSet(returnNullable) : new AttributeSet([], 0, true);
            return SourceReturnAttributes(method.OriginalDefinition);
        }
        if (!ilParameters.TryGetValue(0, out var row)) return new AttributeSet([], 0, false);
        if ((row.Row.Attributes & System.Reflection.ParameterAttributes.HasFieldMarshal) != 0)
            return new AttributeSet([], 0, true);
        return new AttributeSet(DecodeAttributes(row.Assembly, row.Row.GetCustomAttributes(), IlGenericContext.For(method.OriginalDefinition)).ToList(), 0, false);
    }

    private AttributeSet ParameterAttributeSet(IParameterSymbol p, (IlAssembly Assembly, Parameter Row)? row)
    {
        if (row is not { } r)
        {
            var pset = SourceParameterAttributes(p);
            var owner = p.ContainingSymbol.OriginalDefinition;
            return (owner.MetadataToken != 0 || !owner.Locations.Any(l => l.IsInSource))
                ? pset with { Unknown = true, NullableExplicit = pset.NullableExplicit || (owner is IMethodSymbol ms && FrameworkParameterNullable(ms, p.Ordinal + 1) is not null) }
                : pset;
        }
        var list = DecodeAttributes(r.Assembly, r.Row.GetCustomAttributes(), IlGenericContext.For(p.ContainingSymbol.OriginalDefinition)).ToList();
        // Pseudo-custom attributes come last, as CoreCLR lists them: [In], [Out], [Optional].
        var pseudo = 0;
        var attributes = r.Row.Attributes;
        if ((attributes & System.Reflection.ParameterAttributes.In) != 0 && PseudoAttribute("System.Runtime.InteropServices.InAttribute") is { } inAttribute) { list.Add(inAttribute); pseudo++; }
        if ((attributes & System.Reflection.ParameterAttributes.Out) != 0 && PseudoAttribute("System.Runtime.InteropServices.OutAttribute") is { } outAttribute) { list.Add(outAttribute); pseudo++; }
        if ((attributes & System.Reflection.ParameterAttributes.Optional) != 0 && PseudoAttribute("System.Runtime.InteropServices.OptionalAttribute") is { } optional) { list.Add(optional); pseudo++; }
        // [MarshalAs] (a pseudo-custom attribute csharpc does not build): the parameter's attribute list is unknown, so reading it throws the
        // "not supported" NotSupportedException at run time, as for a return value with [MarshalAs], while its method stays listed and
        // describable (NativeRuntimeEventSource's QCall declarations, #455: the source's manifest lists its methods and reads only [Event]s).
        if ((attributes & System.Reflection.ParameterAttributes.HasFieldMarshal) != 0)
            return new AttributeSet(list, pseudo, true);
        return new AttributeSet(list, pseudo, false);
    }

    /// <summary>
    /// An assembly's attributes as a record array plus its count word (Assembly.GetCustomAttributesData). One an attribute of which
    /// csharpc can't decode, or an <paramref name="unknown"/> list (csc synthesizes attributes of a source assembly that csharpc
    /// doesn't reproduce), makes the list unknown: the query then throws NotSupportedException at run time instead of answering short.
    /// </summary>
    internal (LLVMValueRef Records, LLVMValueRef Count) AssemblyAttributeRecords(IEnumerable<AttributeData> declared, bool unknown)
    {
        var instances = new List<AttributeInstance>();
        foreach (var data in declared)
        {
            if (FromAttributeData(data) is { } instance) instances.Add(instance);
            else unknown = true;
        }
        KeepDamAttributeArguments(instances);
        var list = Attributes(new AttributeSet(instances, 0, unknown));
        return (AttributeArray(list), AttributeCount(list));
    }

    /// <summary>The type has `required` members, declared or inherited: csc marks every constructor of it that does not say [SetsRequiredMembers].</summary>
    private static bool HasRequiredMembers(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (t.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })) return true;
        return false;
    }

    private AttributeInstance? RequiredMemberInstance() => PseudoAttribute("System.Runtime.CompilerServices.RequiredMemberAttribute");

    /// <summary>[Obsolete("Constructors of types with required members are not supported in this version of your compiler.", true)] and [CompilerFeatureRequired("RequiredMembers")].</summary>
    private IEnumerable<AttributeInstance?> RequiredConstructorAttributes()
    {
        var stringType = Compilation.GetSpecialType(SpecialType.System_String);
        var obsolete = Compilation.GetTypeByMetadataName("System.ObsoleteAttribute")?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 2 && c.Parameters[0].Type.SpecialType == SpecialType.System_String);
        yield return obsolete is null ? null : new AttributeInstance(obsolete,
            [new AttributeValue(stringType, "Constructors of types with required members are not supported in this version of your compiler."), new AttributeValue(Compilation.GetSpecialType(SpecialType.System_Boolean), true)], []);
        var feature = Compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute")?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 1);
        yield return feature is null ? null : new AttributeInstance(feature, [new AttributeValue(stringType, "RequiredMembers")], []);
    }

    private AttributeInstance? PseudoAttribute(string name) =>
        Compilation.GetTypeByMetadataName(name)?.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) is { } ctor
            ? new AttributeInstance(ctor, [], []) : null;

    private static AttributeInstance? FromAttributeData(AttributeData data)
    {
        if (data.AttributeConstructor is not { } ctor) return null;
        AttributeValue Value(TypedConstant c, ITypeSymbol declared) => c.Kind == TypedConstantKind.Array
            ? new AttributeValue(c.Type ?? declared, c.IsNull ? null : c.Values.Select(v => Value(v, ((IArrayTypeSymbol)(c.Type ?? declared)).ElementType)).ToImmutableArray())
            : new AttributeValue(c.Type ?? declared, c.Value);
        var fixedArgs = data.ConstructorArguments.Select((c, i) => Value(c, ctor.Parameters[Math.Min(i, ctor.Parameters.Length - 1)].Type)).ToImmutableArray();
        var named = data.NamedArguments.Select(n =>
        {
            ISymbol? member = null;
            for (var t = data.AttributeClass; t is not null && member is null; t = t.BaseType)
                member = t.GetMembers(n.Key).FirstOrDefault(m => m is IFieldSymbol or IPropertySymbol);
            var type = member switch { IPropertySymbol prop => prop.Type, IFieldSymbol f => f.Type, _ => n.Value.Type! };
            return (n.Key, member is IFieldSymbol, Value(n.Value, type));
        }).ToImmutableArray();
        return new AttributeInstance(ctor, fixedArgs, named);
    }

    /// <summary>Decodes metadata custom attribute rows (constructor + value blob) into AttributeInstances.</summary>
    private IEnumerable<AttributeInstance> DecodeAttributes(IlAssembly il, CustomAttributeHandleCollection handles, IlGenericContext context)
    {
        var provider = new AttributeTypeProvider(this, il);
        foreach (var handle in handles)
        {
            var row = il.Reader.GetCustomAttribute(handle);
            if (il.ResolveMember(MetadataTokens.GetToken(row.Constructor), context) is not IMethodSymbol ctor) continue;
            CustomAttributeValue<ITypeSymbol> value;
            try { value = row.DecodeValue(provider); }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or NotSupportedException)
            {
                throw CompileError.Unsupported($"custom attribute '{ctor.ContainingType}' in {il.Name}.dll: {e.Message}", ctor);
            }
            yield return new AttributeInstance(ctor,
                [.. value.FixedArguments.Select(a => ToAttributeValue(a.Type, a.Value))],
                [.. value.NamedArguments.Select(n => (n.Name!, n.Kind == CustomAttributeNamedArgumentKind.Field, ToAttributeValue(n.Type, n.Value)))]);
        }
    }

    private static AttributeValue ToAttributeValue(ITypeSymbol type, object? value) => value switch
    {
        ImmutableArray<CustomAttributeTypedArgument<ITypeSymbol>> array =>
            new AttributeValue(type, array.Select(e => ToAttributeValue(e.Type, e.Value)).ToImmutableArray()),
        _ => new AttributeValue(type, value),
    };

    /// <summary>System.Reflection.Metadata's attribute blob decoding in Roslyn's type symbols.</summary>
    private sealed class AttributeTypeProvider(ModuleCodeGen m, IlAssembly il) : ICustomAttributeTypeProvider<ITypeSymbol>
    {
        public ITypeSymbol GetPrimitiveType(PrimitiveTypeCode typeCode) => il.GetPrimitiveType(typeCode).Type;
        public ITypeSymbol GetSystemType() => m.Compilation.GetTypeByMetadataName("System.Type")!;
        public ITypeSymbol GetSZArrayType(ITypeSymbol elementType) => m.Compilation.CreateArrayTypeSymbol(elementType);
        public ITypeSymbol GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => il.GetTypeFromDefinition(reader, handle, rawTypeKind).Type;
        public ITypeSymbol GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => il.GetTypeFromReference(reader, handle, rawTypeKind).Type;
        public ITypeSymbol GetTypeFromSerializedName(string? name) => name is null ? null! // a null Type argument
            : ResolveSerialized(name) ?? throw new NotSupportedException($"type '{name}' in a custom attribute");
        public PrimitiveTypeCode GetUnderlyingEnumType(ITypeSymbol type) => ((INamedTypeSymbol)type).EnumUnderlyingType!.SpecialType switch
        {
            SpecialType.System_SByte => PrimitiveTypeCode.SByte, SpecialType.System_Byte => PrimitiveTypeCode.Byte,
            SpecialType.System_Int16 => PrimitiveTypeCode.Int16, SpecialType.System_UInt16 => PrimitiveTypeCode.UInt16,
            SpecialType.System_Int32 => PrimitiveTypeCode.Int32, SpecialType.System_UInt32 => PrimitiveTypeCode.UInt32,
            SpecialType.System_Int64 => PrimitiveTypeCode.Int64, SpecialType.System_UInt64 => PrimitiveTypeCode.UInt64,
            _ => throw new NotSupportedException($"enum '{type}' with underlying type {((INamedTypeSymbol)type).EnumUnderlyingType}"),
        };
        public bool IsSystemType(ITypeSymbol type) => IsType(type, "System", "Type");

        // CLR type names: "Ns.Type, Assembly, ...", "Ns.Outer+Inner", "Ns.Generic`1[[System.String, System.Runtime, ...]]"
        // (type arguments are bracketed assembly-qualified names, themselves possibly generic) and "T[]" / "T[,]" / "T*".
        private ITypeSymbol? ResolveSerialized(string name)
        {
            var position = 0;
            return ParseSerialized(name, ref position, nested: false);
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        private ITypeSymbol? ParseSerialized(string s, ref int pos, bool nested, bool bare = false)
        {
            SkipWhitespace(s, ref pos);
            var nameBuilder = new System.Text.StringBuilder();
            while (pos < s.Length)
            {
                var ch = s[pos];
                if (ch is '[' or ',' or ']' or '*') break;
                if (ch == '\\' && pos + 1 < s.Length)
                {
                    pos++;
                    nameBuilder.Append(s[pos++]);
                    continue;
                }
                nameBuilder.Append(ch);
                pos++;
            }
            var typeName = nameBuilder.ToString().Trim();
            if (typeName.Length == 0) return null;

            List<ITypeSymbol> arguments = [];
            // Modifiers in postfix order: -1 for pointer '*', >= 1 for array rank.
            List<int> modifiers = [];
            while (pos < s.Length)
            {
                var ch = s[pos];
                if (ch == '*')
                {
                    modifiers.Add(-1);
                    pos++;
                }
                else if (ch == '[')
                {
                    if (pos + 1 < s.Length && s[pos + 1] == '[')
                    {
                        if (arguments.Count > 0 || modifiers.Count > 0) return null;
                        pos++; // the list's '['; each argument is "[type, assembly]"
                        while (true)
                        {
                            SkipWhitespace(s, ref pos);
                            if (pos >= s.Length || s[pos] != '[') return null;
                            pos++;
                            if (ParseSerialized(s, ref pos, nested: true) is not { } argument) return null;
                            SkipWhitespace(s, ref pos);
                            if (pos >= s.Length || s[pos] != ']') return null;
                            pos++;
                            arguments.Add(argument);
                            SkipWhitespace(s, ref pos);
                            if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                            break;
                        }
                        if (pos >= s.Length || s[pos] != ']') return null;
                        pos++;
                    }
                    else if (pos + 1 < s.Length && (s[pos + 1] == ',' || s[pos + 1] == ']' || s[pos + 1] == '*'))
                    {
                        var close = s.IndexOf(']', pos);
                        if (close < 0) return null;
                        modifiers.Add(s[pos..close].Count(c => c == ',') + 1);
                        pos = close + 1;
                    }
                    else
                    {
                        // Type arguments of the attribute's own assembly or the core library, written without assembly names: "Gen`1[A,B`1[C]]".
                        if (arguments.Count > 0 || modifiers.Count > 0) return null;
                        pos++;
                        while (true)
                        {
                            if (ParseSerialized(s, ref pos, nested: true, bare: true) is not { } argument) return null;
                            arguments.Add(argument);
                            SkipWhitespace(s, ref pos);
                            if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                            break;
                        }
                        if (pos >= s.Length || s[pos] != ']') return null;
                        pos++;
                    }
                }
                else break;
            }
            string? assemblyName = null;
            if (!bare && pos < s.Length && s[pos] == ',')
            {
                pos++;
                SkipWhitespace(s, ref pos);
                var asmStart = pos;
                while (pos < s.Length && s[pos] != ',' && (!nested || s[pos] != ']')) pos++;
                assemblyName = s[asmStart..pos].Trim();
                while (pos < s.Length && (!nested || s[pos] != ']')) pos++;
            }
            if (m.ResolveSerializedMetadataType(typeName, assemblyName, il) is not { } definition) return null;
            ITypeSymbol type = definition;
            if (arguments.Count > 0)
            {
                var chain = new List<INamedTypeSymbol>();
                for (var cur = definition.OriginalDefinition; cur is not null; cur = cur.ContainingType) chain.Add(cur);
                chain.Reverse();
                var totalArity = 0;
                foreach (var level in chain) totalArity += level.Arity;
                if (totalArity != arguments.Count) return null;
                INamedTypeSymbol? built = null;
                var next = 0;
                foreach (var level in chain)
                {
                    var levelDef = built is null ? level : built.GetTypeMembers(level.Name, level.Arity).First();
                    built = level.Arity == 0 ? levelDef : levelDef.Construct([.. arguments.Skip(next).Take(level.Arity)]);
                    next += level.Arity;
                }
                type = built!;
            }
            foreach (var modifier in modifiers)
                type = modifier < 0 ? m.Compilation.CreatePointerTypeSymbol(type) : m.Compilation.CreateArrayTypeSymbol(type, modifier);
            return type;
        }
    }

    private INamedTypeSymbol? ResolveSerializedMetadataType(string typeName, string? assemblyName, IlAssembly? owner)
    {
        static INamedTypeSymbol? Lookup(IAssemblySymbol? asm, string metadataName) =>
            asm?.GetTypeByMetadataName(metadataName) ?? asm?.ResolveForwardedType(metadataName);

        if (!string.IsNullOrEmpty(assemblyName))
        {
            if (owner is not null && string.Equals(owner.Symbol.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                && Lookup(owner.Symbol, typeName) is { } inOwner)
                return inOwner;
            if (MainIl is not null && string.Equals(MainIl.Symbol.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                && Lookup(MainIl.Symbol, typeName) is { } inMain)
                return inMain;
            foreach (var il in Il.Assemblies)
                if (string.Equals(il.Symbol.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                    && Lookup(il.Symbol, typeName) is { } inIl)
                    return inIl;
            if (string.Equals(Compilation.Assembly.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                && Lookup(Compilation.Assembly, typeName) is { } inComp)
                return inComp;
            foreach (var referenced in Compilation.SourceModule.ReferencedAssemblySymbols)
                if (string.Equals(referenced.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase)
                    && Lookup(referenced, typeName) is { } inRef)
                    return inRef;
            if (assemblyName.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase)
                || assemblyName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
                || assemblyName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
                || assemblyName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase))
                return Compilation.GetTypeByMetadataName(typeName) ?? owner?.Compilation.GetTypeByMetadataName(typeName);
            return null;
        }

        return Lookup(owner?.Symbol, typeName)
            ?? Compilation.GetTypeByMetadataName(typeName)
            ?? owner?.Compilation.GetTypeByMetadataName(typeName)
            ?? Lookup(Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly, typeName);
    }

    // ======================================================================================
    // Generated functions: invokers, attribute and default-value factories
    // ======================================================================================

    private SyntaxNode ReflectionSyntax => _reflectionSyntax ??=
        Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.Create(Microsoft.CodeAnalysis.CSharp.SyntaxFactory.IdentifierName("Reflection"), path: "<reflection>").GetRoot();

    private LLVMValueRef SyntheticFunction(string name, LLVMTypeRef type, Action<FunctionCodeGen, SyntaxNode> body, bool cold = false)
    {
        var fn = Module.AddFunction(name, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        if (cold) MarkColdForSize(fn);
        try { body(new FunctionCodeGen(this, null, new LoweredFunction(fn, type)), ReflectionSyntax); }
        catch
        {
            // This function, not an earlier one of the same name (several attribute instances share a
            // constructor: LLVM suffixes the later names).
            Native.LLVMDeleteFunction(fn);
            throw;
        }
        return fn;
    }

    /// <summary>object Invoke(object target, object[] args): the corelib has checked the argument count and types.</summary>
    /// <summary>
    /// The method's invoker, or, when csharpc can't call it yet (a library method without an implementation,
    /// an argument it can't unbox), one that throws NotSupportedException: invoking that member fails
    /// explicitly at run time instead of the whole program failing to compile, as reading it keeps working.
    /// </summary>
    private LLVMValueRef ReflectionInvoker(IMethodSymbol method)
    {
        var name = Mangler.Method(method) + "$invoke";
        var type = Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        try { return SyntheticFunction(name, type, (g, syntax) => g.EmitReflectionInvoker(method, syntax), cold: true); }
        catch (CompileError error)
        {
            if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine($"[csharpc] no reflection invoker for {method}: {error.Message}");
            var message = $"Invoking '{method.ToDisplayString()}' through reflection is not supported by csharpc yet.";
            return SyntheticFunction(name, type, (g, _) => g.EmitThrowingFactory(message), cold: true);
        }
    }

    /// <summary>
    /// The attribute's factory, or, when csharpc can't construct the attribute class yet (a library attribute
    /// without a corelib implementation), one that throws NotSupportedException: reading that member's
    /// attributes fails explicitly at run time instead of the whole program failing to compile.
    /// </summary>
    private LLVMValueRef AttributeFactory(AttributeInstance instance)
    {
        var name = Mangler.Method(instance.Constructor) + "$attribute";
        try { return SyntheticFunction(name, Llvm.FunctionType(Llvm.Ptr), (g, syntax) => g.EmitAttributeFactory(instance, syntax), cold: true); }
        catch (CompileError)
        {
            var message = $"Creating the custom attribute '{instance.Constructor.ContainingType}' is not supported by csharpc yet.";
            return SyntheticFunction(name, Llvm.FunctionType(Llvm.Ptr), (g, _) => g.EmitThrowingFactory(message), cold: true);
        }
    }

    private LLVMValueRef DefaultValueFactory(IParameterSymbol p) =>
        SyntheticFunction(Mangler.Method((IMethodSymbol)p.ContainingSymbol) + "$default" + p.Ordinal, Llvm.FunctionType(Llvm.Ptr),
            (g, syntax) => g.EmitDefaultValueFactory(p, syntax), cold: true);

    // ======================================================================================
    // Delegate.Method
    // ======================================================================================

    private readonly HashSet<nint> _addressSignificantFunctions = [];

    /// <summary>
    /// Marks a function whose code pointer identity is observable (delegate targets, function pointers,
    /// reflection MethodInfo.CreateDelegate targets, reverse P/Invoke thunks) so it stays address-significant.
    /// </summary>
    internal void MarkAddressSignificant(LLVMValueRef fn)
    {
        if (!fn.IsNull && !Native.LLVMIsAFunction(fn).IsNull) _addressSignificantFunctions.Add(fn.Handle);
    }

    /// <summary>
    /// Marks every internal/private managed function whose code address is not observable as <c>unnamed_addr</c>,
    /// allowing LLVM's <c>mergefunc</c> pass to fold identical bodies cleanly without leaving trampoline stubs.
    /// </summary>
    private void MarkUnnamedAddrFunctions()
    {
        for (var fn = Native.LLVMGetFirstFunction(Module.Ref); !fn.IsNull; fn = Native.LLVMGetNextFunction(fn))
        {
            if (Native.LLVMIsDeclaration(fn) != 0) continue;
            var linkage = Native.LLVMGetLinkage(fn);
            if (linkage is not (LLVMLinkage.Internal or LLVMLinkage.Private)) continue;
            if (_addressSignificantFunctions.Contains(fn.Handle)) continue;
            Native.LLVMSetUnnamedAddress(fn, 2);
        }
    }

    /// <summary>
    /// Marks concrete implementations of virtual/interface slots targeted by delegate creation (`ldvirtftn`) as
    /// address-significant even when `Delegate.Method` is never read, so `Delegate.Equals` keeps distinct slots apart.
    /// </summary>
    private void MarkVirtualDelegateAddressSignificant()
    {
        if (_virtualDelegateRoots.Count == 0 && _interfaceDelegateSlots.Count == 0) return;
        foreach (var table in _pendingMethodTables)
        {
            if (!IsConstructed(table.Layout) || IsCanonDependent(table.Layout.Type)) continue;
            if (_virtualDelegateRoots.Count > 0)
                foreach (var (root, slot) in table.Layout.SlotOf)
                    if (table.RequestedSlots.Contains(slot)
                        && _virtualDelegateRoots.TryGetValue(root, out var receivers)
                        && receivers.Any(r => VirtualDelegateMatches(table.Layout, r))
                        && table.Layout.VTable[slot] is { IsAbstract: false } impl)
                        MarkAddressSignificant(SlotFunction(impl));
            if (_interfaceDelegateSlots.Count > 0)
                for (var j = 0; j < table.Interfaces.Count; j++)
                {
                    var (itf, members) = table.Interfaces[j];
                    if (!_interfaceDelegateSlots.TryGetValue(itf.OriginalDefinition, out var slots)) continue;
                    var dispatchKey = InterfaceDispatchKey(itf);
                    foreach (var (slot, slotKey) in slots)
                        if (slot < members.Count && table.RequestedInterfaceSlots.Contains((j, slot))
                            && DispatchReaches((slot, slotKey), dispatchKey))
                        {
                            var (impl, fn) = ResolveInterfaceImplementation(table.Layout, members[slot]);
                            if (impl is not null) MarkAddressSignificant(fn);
                        }
                }
        }
        if (_interfaceDelegateSlots.Count > 0)
        {
            foreach (var (structType, sl) in _structs)
            {
                if (sl.MethodTable.IsNull || IsCanonDependent(structType)) continue;
                foreach (var itf in structType.AllInterfaces)
                {
                    if (!_interfaceDelegateSlots.TryGetValue(itf.OriginalDefinition, out var slots)) continue;
                    var dispatchKey = InterfaceDispatchKey(itf);
                    var members = InterfaceSlots(itf);
                    foreach (var (slot, slotKey) in slots)
                        if (slot < members.Count && DispatchReaches((slot, slotKey), dispatchKey)
                            && structType.FindImplementationForInterfaceMember(members[slot]) is IMethodSymbol impl
                            && !impl.IsAbstract
                            && (IsUserMethod(impl) || (IsPointerLibraryStruct(structType) && !SymbolEqualityComparer.Default.Equals(CoreLib.Map(impl), impl))))
                            MarkAddressSignificant(UnboxingThunk(impl, slot: true));
                }
            }
            // Builtin (array, string, task, boxed enum/primitive) and extra (iterator, primitive, mdarray) interface slot tables.
            foreach (var (itfDef, slots) in _interfaceDelegateSlots)
            {
                if (_builtinSlotTablesByInterface.TryGetValue(itfDef, out var builtinTables))
                    foreach (var table in builtinTables)
                        foreach (var (slot, slotKey) in slots)
                            if (slot < table.Helpers.Length && table.Requested.Contains(slot)
                                && table.Helpers[slot] is { } helper
                                && DispatchReaches((slot, slotKey), table.Instantiation))
                                MarkAddressSignificant(GetFunction(helper).Fn);
                if (_extraInterfaceSlotTables.TryGetValue(itfDef, out var extraTables))
                    foreach (var (instantiation, extraSlots) in extraTables)
                        foreach (var (slot, slotKey) in slots)
                            if (slot < extraSlots.Length && !extraSlots[slot].IsNull
                                && DispatchReaches((slot, slotKey), instantiation))
                                MarkAddressSignificant(extraSlots[slot]);
            }
        }
    }

    /// <summary>A delegate over <paramref name="fn"/> was created: Delegate.Method can answer for it, if asked.</summary>
    internal void NoteDelegateMethod(LLVMValueRef fn, IMethodSymbol method, bool sourceLambda, INamedTypeSymbol? delegateType = null)
    {
        MarkAddressSignificant(fn);
        _delegateCreations.TryAdd(fn.Handle, (fn, method, sourceLambda, Native.LLVMGetValueName(fn)));
        var delegateDef = delegateType is { TypeKind: TypeKind.Delegate } ? (INamedTypeSymbol)CoreLib.Unmap(delegateType).OriginalDefinition : null;
        if (_delegateReflectionSeen.Add((fn.Handle, delegateDef)))
        {
            _delegateReflectionPending.Add((method, sourceLambda, delegateDef));
            _delegateReflectionDirty = true;
        }
    }

    private sealed class DelegateReflectionKeyComparer : IEqualityComparer<(nint Handle, INamedTypeSymbol? DelegateDef)>
    {
        public bool Equals((nint Handle, INamedTypeSymbol? DelegateDef) x, (nint Handle, INamedTypeSymbol? DelegateDef) y) =>
            x.Handle == y.Handle && SymbolEqualityComparer.Default.Equals(x.DelegateDef, y.DelegateDef);
        public int GetHashCode((nint Handle, INamedTypeSymbol? DelegateDef) obj) =>
            HashCode.Combine(obj.Handle, obj.DelegateDef is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(obj.DelegateDef));
    }

    private bool _allDelegateMethodsReflected;
    private bool _delegateReflectionDirty;
    private readonly HashSet<INamedTypeSymbol> _reflectedDelegateTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<(nint Handle, INamedTypeSymbol? DelegateDef)> _delegateReflectionSeen = new(new DelegateReflectionKeyComparer());
    private readonly List<(IMethodSymbol Method, bool SourceLambda, INamedTypeSymbol? DelegateDef)> _delegateReflectionPending = [];

    /// <summary>
    /// Delegate.Method (or GetMethodInfo) is used on <paramref name="delegateType"/> (or any delegate when null):
    /// only targets bound to matching delegate types become reflectable.
    /// </summary>
    internal void NoteDelegateMethodReflected(INamedTypeSymbol? delegateType = null)
    {
        if (delegateType is { TypeKind: TypeKind.Delegate })
        {
            var def = (INamedTypeSymbol)CoreLib.Unmap(delegateType).OriginalDefinition;
            if (_reflectedDelegateTypes.Add(def)) _delegateReflectionDirty = true;
        }
        else if (!_allDelegateMethodsReflected)
        {
            _allDelegateMethodsReflected = true;
            _delegateReflectionDirty = true;
        }
    }

    /// <summary>
    /// As NativeAOT, the target methods of the program's delegates keep reflection metadata only for delegate types
    /// whose Delegate.Method / GetMethodInfo() is queried (or all delegates if queried on System.Delegate);
    /// DiagnosticMethodInfo.Create(delegate) uses stack trace metadata alone (dotnet/runtime#108688).
    /// </summary>
    private bool KeepReflectableDelegateTargets()
    {
        if (!_delegateReflectionDirty || _delegateReflectionPending.Count == 0) return false;
        _delegateReflectionDirty = false;
        if (!_allDelegateMethodsReflected && _reflectedDelegateTypes.Count == 0) return false;
        var any = false;
        for (var i = _delegateReflectionPending.Count - 1; i >= 0; i--)
        {
            var (method, sourceLambda, delegateDef) = _delegateReflectionPending[i];
            if (!_allDelegateMethodsReflected && delegateDef is not null && !_reflectedDelegateTypes.Contains(delegateDef))
                continue;
            _delegateReflectionPending.RemoveAt(i);
            if (!sourceLambda && method.MethodKind != MethodKind.Constructor && !method.IsAbstract
                && RealType(method.ContainingType) is INamedTypeSymbol owner
                && IsProgramOrPackageType(owner) && !CoreLib.IsCoreLib(owner) && !IsCanonDependent(owner))
            {
                MarkDynamicallyAccessed(owner, DamMethods, method.MetadataName);
                any = true;
            }
        }
        return any;
    }

    /// <summary>The records of the delegate targets (once Delegate.Method is lowered).</summary>
    private bool DescribeDelegateMethods()
    {
        if (_delegateMethodTable.IsNull) return false;
        var any = false;
        foreach (var (handle, (_, method, lambda, name)) in _delegateCreations.ToList())
        {
            if (!_delegateDescribed.Add(handle)) continue;
            any = true;
            try
            {
                var record = MethodRecord(method, invoker: false);
                if (lambda)
                    record = new MethodRecordData
                    {
                        Method = record.Method, SyntheticKey = record.SyntheticKey, Name = record.Name, Declaring = record.Declaring, ReturnType = record.ReturnType,
                        Invoke = LlvmContext.Null(Llvm.Ptr), Parameters = record.Parameters, Attributes = [], ReturnAttributes = record.ReturnAttributes, MethodAttributes = record.MethodAttributes,
                        Flags = 1, // CSRT_METHOD_SOURCE_LAMBDA
                        ImplFlags = record.ImplFlags,
                    };
                _delegateMethods[handle] = (name, record);
            }
            catch (CompileError error) { Errors.Add(error); }
        }
        any |= DescribeVirtualDelegateMethods();
        return any;
    }

    /// <summary>
    /// Registers reflection-assigned direct and open-instance functions in <see cref="_delegateMethods"/> after
    /// <see cref="FinishLazyInvokers"/> and <see cref="RefreshDirectRecordFunctions"/> have resolved live functions.
    /// </summary>
    private void RegisterLazyDelegateMethods()
    {
        if (_delegateMethodTable.IsNull) return;
        void Register(LLVMValueRef fn, MethodRecordData record)
        {
            if (fn.IsNull || Native.LLVMIsAFunction(fn).IsNull) return;
            var name = Native.LLVMGetValueName(fn);
            if (string.IsNullOrEmpty(name) || Module.GetFunction(name).IsNull) return;
            if (!_delegateDescribed.Add(fn.Handle)) return;
            MarkAddressSignificant(fn);
            _delegateMethods[fn.Handle] = (name, record);
        }
        foreach (var record in _lazyInvokerRecords)
        {
            Register(record.Function, record);
            Register(record.OpenFunction, record);
        }
        foreach (var record in _valueTypeOpenRecords)
        {
            Register(record.Function, record);
            Register(record.OpenFunction, record);
        }
        foreach (var record in _methodRecords.Values)
        {
            Register(record.Function, record);
            Register(record.OpenFunction, record);
        }
    }

    internal void NoteVirtualDelegateSlot(IMethodSymbol root, ClassLayout receiver)
    {
        if (!_virtualDelegateRoots.TryGetValue(root, out var receivers)) _virtualDelegateRoots[root] = receivers = [];
        if (!receivers.Contains(receiver)) receivers.Add(receiver);
    }

    internal void NoteInterfaceDelegateSlot(INamedTypeSymbol itf, int index)
    {
        var definition = itf.OriginalDefinition;
        if (!_interfaceDelegateSlots.TryGetValue(definition, out var slots)) _interfaceDelegateSlots[definition] = slots = [];
        slots.Add((index, InterfaceDispatchKey(itf)));
    }

    internal void NoteGenericVirtualDelegateTarget(LLVMValueRef dispatcherFn, IMethodSymbol target)
    {
        MarkAddressSignificant(dispatcherFn);
        if (_genericVirtualDelegateFnHandles.Add(dispatcherFn.Handle))
            _genericVirtualDelegateMethods.Add((dispatcherFn, target));
    }

    internal void NoteGenericVirtualDelegateRoot(IMethodSymbol method) =>
        _genericVirtualDelegateRoots.Add(method.OriginalDefinition);

    private bool VirtualDelegateMatches(ClassLayout tableLayout, ClassLayout receiverLayout)
    {
        var target = receiverLayout.Type;
        if (!IsCanonDependent(target))
        {
            for (var l = tableLayout; l is not null; l = l.Base)
                if (SymbolEqualityComparer.Default.Equals(l.Type, target)) return true;
            return false;
        }
        var targetDef = target.OriginalDefinition;
        for (var l = tableLayout; l is not null; l = l.Base)
            if (SymbolEqualityComparer.Default.Equals(l.Type.OriginalDefinition, targetDef)
                && SharedGenericsInfo.CanonicalizeArguments(l.Type) is { } canonical
                && SymbolEqualityComparer.Default.Equals(canonical, target))
                return true;
        return false;
    }

    private bool DescribeVirtualDelegateMethods()
    {
        if (_virtualDelegateMethodTable.IsNull
            || (_virtualDelegateRoots.Count == 0 && _interfaceDelegateSlots.Count == 0 && _genericVirtualDelegateMethods.Count == 0))
            return false;
        var any = false;
        void Record(LLVMValueRef targetMt, LLVMValueRef fn, IMethodSymbol impl)
        {
            if (fn.IsNull) return;
            var fnName = Native.LLVMGetValueName(fn);
            var key = (targetMt.Handle, fnName);
            if (!_virtualDelegateDescribed.Add(key)) return;
            any = true;
            try { _virtualDelegateMethods[key] = (targetMt, fnName, MethodRecord(impl, invoker: false)); }
            catch (CompileError error) { Errors.Add(error); }
        }
        foreach (var table in _pendingMethodTables.ToList())
        {
            if (!IsConstructed(table.Layout) || IsCanonDependent(table.Layout.Type)) continue;
            if (_virtualDelegateRoots.Count > 0)
                foreach (var (root, slot) in table.Layout.SlotOf)
                    if (table.RequestedSlots.Contains(slot)
                        && _virtualDelegateRoots.TryGetValue(root, out var receivers)
                        && receivers.Any(r => VirtualDelegateMatches(table.Layout, r)))
                    {
                        if (table.Layout.VTable[slot] is { IsAbstract: false } impl)
                            Record(table.Global, SlotFunction(impl), impl);
                        else if (table.Layout.VTable[slot] is null && slot < ClassLayout.ObjectSlotCount)
                            Record(table.Global, RuntimeSlotFunction(slot switch
                            {
                                ClassLayout.ToStringSlot => "csrt_object_to_string_default",
                                ClassLayout.EqualsSlot => "csrt_object_equals_default",
                                _ => "csrt_object_get_hash_code_default",
                            }), root);
                    }
            if (_interfaceDelegateSlots.Count > 0)
                for (var j = 0; j < table.Interfaces.Count; j++)
                {
                    var (itf, members) = table.Interfaces[j];
                    if (!_interfaceDelegateSlots.TryGetValue(itf.OriginalDefinition, out var slots)) continue;
                    var dispatchKey = InterfaceDispatchKey(itf);
                    foreach (var (slot, slotKey) in slots)
                        if (slot < members.Count && table.RequestedInterfaceSlots.Contains((j, slot))
                            && DispatchReaches((slot, slotKey), dispatchKey))
                        {
                            var (impl, fn) = ResolveInterfaceImplementation(table.Layout, members[slot]);
                            if (impl is not null) Record(table.Global, fn, impl);
                        }
                }
        }
        if (_interfaceDelegateSlots.Count > 0)
            foreach (var (structType, sl) in _structs.ToList())
            {
                if (sl.MethodTable.IsNull || IsCanonDependent(structType)) continue;
                foreach (var itf in structType.AllInterfaces)
                {
                    if (!_interfaceDelegateSlots.TryGetValue(itf.OriginalDefinition, out var slots)) continue;
                    var dispatchKey = InterfaceDispatchKey(itf);
                    var members = InterfaceSlots(itf);
                    foreach (var (slot, slotKey) in slots)
                        if (slot < members.Count && DispatchReaches((slot, slotKey), dispatchKey)
                            && structType.FindImplementationForInterfaceMember(members[slot]) is IMethodSymbol impl
                            && !impl.IsAbstract
                            && (IsUserMethod(impl) || (IsPointerLibraryStruct(structType) && !SymbolEqualityComparer.Default.Equals(CoreLib.Map(impl), impl))))
                            Record(sl.MethodTable, UnboxingThunk(impl, slot: true), impl);
                }
            }
        foreach (var (dispatcherFn, target) in _genericVirtualDelegateMethods.ToList())
        {
            var (classes, structs) = CandidatesOf(target);
            foreach (var cls in classes)
                if (!IsCanonDependent(cls) && IsDispatchable(cls, isStruct: false, out var mt)
                    && DispatchCallee(target, cls) is { } callee)
                    Record(mt, dispatcherFn, callee);
            foreach (var st in structs)
                if (!IsCanonDependent(st) && IsDispatchable(st, isStruct: true, out var mt)
                    && DispatchCallee(target, st) is { } callee)
                    Record(mt, dispatcherFn, callee);
        }
        return any;
    }

    // ======================================================================================
    // The tables
    // ======================================================================================

    private LLVMTypeRef AttributeRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
    private LLVMTypeRef ParameterRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
    private LLVMTypeRef MethodRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
    private LLVMTypeRef DelegateSignatureType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
    private LLVMTypeRef ReflectionInfoType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32);
    private LLVMTypeRef EventRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32);
    private LLVMTypeRef FieldRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
    private LLVMTypeRef PropertyRecordType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);

    private LLVMValueRef PropertyRecordConstant(PropertyRecordData p, Dictionary<MethodRecordData, LLVMValueRef> methodGlobals)
    {
        return Llvm.ConstStruct(p.Name, Checked(p.Type, "property type"), AccessorRecordGlobal(p.Getter, methodGlobals), AccessorRecordGlobal(p.Setter, methodGlobals),
            AttributeArray(p.Attributes), AttributeCount(p.Attributes), Llvm.ConstUInt(Llvm.I32, p.Flags));
    }

    private LLVMValueRef EventRecordConstant(EventRecordData e, Dictionary<MethodRecordData, LLVMValueRef> methodGlobals)
    {
        return Llvm.ConstStruct(e.Name, Checked(e.Declaring, "event declaring type"), Checked(e.Type, "event handler type"),
            AccessorRecordGlobal(e.Add, methodGlobals), AccessorRecordGlobal(e.Remove, methodGlobals), AccessorRecordGlobal(e.Raise, methodGlobals),
            AttributeArray(e.Attributes), AttributeCount(e.Attributes), Llvm.ConstUInt(Llvm.I32, e.Flags), Llvm.ConstUInt(Llvm.I32, e.EventAttributes), Llvm.ConstInt(Llvm.I32, 0));
    }

    private LLVMValueRef AccessorRecordGlobal(MethodRecordData? m, Dictionary<MethodRecordData, LLVMValueRef> methodGlobals)
    {
        if (m is null) return LlvmContext.Null(Llvm.Ptr);
        if (methodGlobals.TryGetValue(m, out var existing)) return existing;
        var g = Module.AddGlobal("csharpc.reflection.accessor", MethodRecordType, MethodRecordConstant(m), constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(g, 2);
        return methodGlobals[m] = g;
    }

    private LLVMValueRef ConstTable(string name, LLVMTypeRef entryType, IReadOnlyList<LLVMValueRef> entries)
    {
        if (entries.Count == 0) return LlvmContext.Null(Llvm.Ptr);
        var init = LlvmContext.ConstArray(entryType, [.. entries]);
        var g = Module.AddGlobal(name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(g, 2);
        return g;
    }

    private readonly Dictionary<LLVMValueRef[], LLVMValueRef> _attributeArrays = new(HandleSequenceComparer.Instance);
    private readonly Dictionary<long[], LLVMValueRef> _parameterArrays = new(LongSequenceComparer.Instance);
    private readonly HashSet<nint> _emptyAttributeMts = [];
    private readonly HashSet<nint> _emptyInheritedAttributeMts = [];

    private sealed class LongSequenceComparer : IEqualityComparer<long[]>
    {
        public static readonly LongSequenceComparer Instance = new();
        public bool Equals(long[]? x, long[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            return x.AsSpan().SequenceEqual(y);
        }
        public int GetHashCode(long[] obj)
        {
            var h = new HashCode();
            for (var i = 0; i < obj.Length; i++) h.Add(obj[i]);
            return h.ToHashCode();
        }
    }

    private LLVMValueRef AttributeArray(List<AttributeRecordData> attributes)
    {
        if (attributes.Count == 0) return LlvmContext.Null(Llvm.Ptr);
        var key = new LLVMValueRef[attributes.Count * 3];
        var records = new List<LLVMValueRef>(attributes.Count);
        for (var i = 0; i < attributes.Count; i++)
        {
            var a = attributes[i];
            var t = Checked(a.Type, "attribute type");
            var c = Checked(a.Create, "attribute factory");
            var d = _attributeDataUsed ? Checked(a.Data, "attribute data") : LlvmContext.Null(Llvm.Ptr);
            key[i * 3] = t;
            key[i * 3 + 1] = c;
            key[i * 3 + 2] = d;
            records.Add(Llvm.ConstStruct(t, c, d));
        }
        if (_attributeArrays.TryGetValue(key, out var existing)) return existing;
        return _attributeArrays[key] = ConstTable("csharpc.reflection.attributes", AttributeRecordType, records);
    }

    private LLVMValueRef ParameterArray(List<ParameterRecordData> parameters)
    {
        if (parameters.Count == 0) return LlvmContext.Null(Llvm.Ptr);
        var key = new long[parameters.Count * 6];
        var records = new List<LLVMValueRef>(parameters.Count);
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var attrs = AttributeArray(p.Attributes);
            var attrCount = AttributeCountValue(p.Attributes);
            var k = i * 6;
            key[k] = p.Name.Handle;
            key[k + 1] = p.Type.Handle;
            key[k + 2] = p.DefaultValue.Handle;
            key[k + 3] = attrs.Handle;
            key[k + 4] = attrCount;
            key[k + 5] = p.Flags;
            records.Add(Llvm.ConstStruct(p.Name, p.Type, p.DefaultValue, attrs, Llvm.ConstInt(Llvm.I32, attrCount), Llvm.ConstUInt(Llvm.I32, p.Flags)));
        }
        if (_parameterArrays.TryGetValue(key, out var existing)) return existing;
        return _parameterArrays[key] = ConstTable("csharpc.reflection.parameters", ParameterRecordType, records);
    }

    private static LLVMValueRef Checked(LLVMValueRef value, string what) =>
        value.IsNull ? throw new InvalidOperationException("reflection metadata: missing " + what) : value;

    private LLVMValueRef MethodRecordConstant(MethodRecordData m)
    {
        foreach (var (value, what) in new[] { (m.Name, "name"), (m.Declaring, "declaring type"), (m.ReturnType, "return type"), (m.Invoke, "invoker") })
            if (value.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)m.Method ?? m.SyntheticKey}' has no {what}");
        foreach (var p in m.Parameters)
            if (p.Name.IsNull || p.Type.IsNull || p.DefaultValue.IsNull) throw new InvalidOperationException($"reflection record of '{(object?)m.Method ?? m.SyntheticKey}' has an incomplete parameter");
        var parameters = ParameterArray(m.Parameters);
        MarkAddressSignificant(m.Function);
        MarkAddressSignificant(m.OpenFunction);
        var identityId = m.Method is not null ? MemberIdentityId(m.Method) : NextSyntheticIdentityId(m.SyntheticKey!);
        var identityToken = ((ulong)identityId << 1) | 1UL;
        var identityPtr = Native.LLVMConstIntToPtr(Llvm.ConstUInt(Types.NativeInt, identityToken), Llvm.Ptr);
        return Llvm.ConstStruct(m.Name, m.Declaring, m.ReturnType, m.Invoke, parameters, AttributeArray(m.Attributes),
            Llvm.ConstInt(Llvm.I32, m.Parameters.Count), AttributeCount(m.Attributes),
            Llvm.ConstUInt(Llvm.I32, m.MethodAttributes), Llvm.ConstUInt(Llvm.I32, m.Flags), m.Function.IsNull ? LlvmContext.Null(Llvm.Ptr) : m.Function,
            identityPtr, m.OpenFunction.IsNull ? LlvmContext.Null(Llvm.Ptr) : m.OpenFunction,
            AttributeArray(m.ReturnAttributes), AttributeCount(m.ReturnAttributes), Llvm.ConstUInt(Llvm.I32, m.ImplFlags));
    }

    private readonly Dictionary<ISymbol, uint> _memberIdentityIds = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A unique 1-based integer ID per member, encoded as odd non-zero pointer tokens <c>((id &lt;&lt; 1) | 1)</c>
    /// so records of the same method across uncompressed and compressed tables compare equal without allocating
    /// writable globals or pointer-pool slots.
    /// </summary>
    internal uint MemberIdentityId(ISymbol member)
    {
        if (_memberIdentityIds.TryGetValue(member, out var id)) return id;
        return _memberIdentityIds[member] = ++_nextMemberIdentityId;
    }

    internal LLVMValueRef MemberIdentity(ISymbol member)
    {
        var token = ((ulong)MemberIdentityId(member) << 1) | 1UL;
        return Native.LLVMConstIntToPtr(Llvm.ConstUInt(Types.NativeInt, token), Llvm.Ptr);
    }

    private LLVMValueRef _assemblyReferencesTable;

    /// <summary>A pointer to the C string "assembly:reference,reference;..." of the framework assemblies the program has types of (what an attribute class's assembly must be among for a type to carry it).</summary>
    internal LLVMValueRef AssemblyReferencesTable()
    {
        if (_assemblyReferencesTable.IsNull)
            _assemblyReferencesTable = Module.AddGlobal("csharpc.assemblyrefs", Llvm.Ptr, constant: true, linkage: LLVMLinkage.Private);
        return _assemblyReferencesTable;
    }

    private void FinishAssemblyReferences()
    {
        if (_assemblyReferencesTable.IsNull) return;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, described) in _typeMts)
            if (described is ITypeSymbol { ContainingAssembly: { } assembly } type && !SymbolEqualityComparer.Default.Equals(assembly, Compilation.Assembly))
            {
                // The name Type.Assembly reports (the implementation assembly: System.Private.Uri, not the reference assembly System.Runtime).
                var full = AssemblyOf(type);
                names.Add(full is null ? assembly.Name : full.Split(',')[0]);
            }
        var text = new System.Text.StringBuilder();
        var directory = Frontend.SharedFramework.Directory;
        foreach (var name in names)
        {
            if (directory is null || name.Contains('/') || name.Contains((char)92)) continue;
            var path = Path.Combine(directory, name + ".dll");
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
                var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                var references = reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name));
                text.Append(name).Append(':').Append(string.Join(',', references)).Append(';');
            }
            catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException) { }
        }
        Native.LLVMSetInitializer(_assemblyReferencesTable, CString(text.ToString()));
    }

    private string? DefaultMemberNameOf(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null && cur.SpecialType != SpecialType.System_Object; cur = cur.BaseType)
        {
            var def = cur.OriginalDefinition;
            var real = RealType(def) as INamedTypeSymbol ?? def;
            if (TryDeclaredDefaultMemberName(real, out var name)
                || (!SymbolEqualityComparer.Default.Equals(real, def) && TryDeclaredDefaultMemberName(def, out name)))
                return name;
            if (cur.TypeKind == TypeKind.Interface) break;
        }
        return null;
    }

    private bool TryDeclaredDefaultMemberName(INamedTypeSymbol def, out string? name)
    {
        foreach (var attr in def.GetAttributes())
            if (attr.AttributeClass is { Name: "DefaultMemberAttribute" } c
                && IsInNamespace(c, "System.Reflection"))
            {
                name = attr.ConstructorArguments.Length == 1 ? attr.ConstructorArguments[0].Value as string : null;
                return true;
            }
        if (def.MetadataToken != 0 && Il.OwnerOf(def) is { } il
            && TryReadDefaultMemberAttribute(il.Reader, il.TypeDefinitionOf(def), out name))
            return true;
        if (IsFrameworkReferenceType(def) && FrameworkTypeDefinition(def) is var (fwAsm, fwHandle)
            && TryReadDefaultMemberAttribute(fwAsm.Reader, fwAsm.Reader.GetTypeDefinition(fwHandle), out name))
            return true;
        if (def.Locations.Any(l => l.IsInSource) || IsFrameworkReferenceType(def))
        {
            foreach (var m in def.GetMembers())
                if (m is IPropertySymbol { IsIndexer: true, ExplicitInterfaceImplementations.IsEmpty: true } indexer)
                {
                    name = indexer.MetadataName;
                    return true;
                }
        }
        name = null;
        return false;
    }

    private static bool TryReadDefaultMemberAttribute(MetadataReader reader, TypeDefinition typeDef, out string? name)
    {
        foreach (var handle in typeDef.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(handle);
            string attrName, attrNs;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var parent = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
                if (parent.Kind == HandleKind.TypeReference)
                {
                    var tr = reader.GetTypeReference((TypeReferenceHandle)parent);
                    (attrName, attrNs) = (reader.GetString(tr.Name), reader.GetString(tr.Namespace));
                }
                else if (parent.Kind == HandleKind.TypeDefinition)
                {
                    var td = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                    (attrName, attrNs) = (reader.GetString(td.Name), reader.GetString(td.Namespace));
                }
                else continue;
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var decl = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor).GetDeclaringType();
                if (decl.IsNil) continue;
                var td = reader.GetTypeDefinition(decl);
                (attrName, attrNs) = (reader.GetString(td.Name), reader.GetString(td.Namespace));
            }
            else continue;
            if (attrName != "DefaultMemberAttribute" || attrNs != "System.Reflection") continue;
            var blob = reader.GetBlobReader(attr.Value);
            if (blob.RemainingBytes >= 3 && blob.ReadUInt16() == 0x0001)
            {
                name = blob.ReadSerializedString();
                return true;
            }
        }
        name = null;
        return false;
    }

    private void FinishReflectionMetadata()
    {
        FinishLazyInvokers();
        RefreshDirectRecordFunctions();
        RegisterLazyDelegateMethods();
        FinishMemberRecords();
        FinishAssemblyReferences();
        LLVMValueRef Header(LLVMValueRef array, int count) => Llvm.ConstStruct(Llvm.ConstInt(Llvm.I64, count), array);
        var sharedPtrs = new ReflectionPointerPool(this);
        var compressedTables = new List<(LLVMValueRef TableGlobal, long EntryCount, string Prefix, byte[] Raw)>();
        var uncompressedMethodGlobals = new Dictionary<MethodRecordData, LLVMValueRef>(ReferenceEqualityComparer.Instance);
        if (!_reflectionTable.IsNull)
        {
            var hasTypeInfo = !_typeInfoTable.IsNull ? _typeInfoRecords.Select(r => r.Fields[0].Handle).ToHashSet() : null;
            var kept = new List<ReflectionEntry>(_reflectionOrder.Count);
            foreach (var e in _reflectionOrder)
            {
                var mt = Checked(e.Mt, "method table of " + e.Type);
                if (hasTypeInfo is not null && e.Constructors.Count == 0 && e.Methods.Count == 0
                    && e.Properties.Count == 0 && e.Fields.Count == 0 && e.Events.Count == 0
                    && e.Described == RiAttributes && AttributeCountValue(e.Attributes) == 0
                    && (e.InheritedAttributes is null || AttributeCountValue(e.InheritedAttributes) == 0)
                    && hasTypeInfo.Contains(mt.Handle))
                {
                    _emptyAttributeMts.Add(mt.Handle);
                    if (e.InheritedAttributes is not null) _emptyInheritedAttributeMts.Add(mt.Handle);
                    continue;
                }
                kept.Add(e);
            }
            if (TryPrepareCompressedReflectionTable(kept, sharedPtrs) is { } reflRaw)
            {
                compressedTables.Add((_reflectionTable, kept.Count, "csharpc.reflection", reflRaw));
            }
            else
            {
                var entries = new List<LLVMValueRef>(kept.Count);
                foreach (var e in kept)
                {
                    var mt = Checked(e.Mt, "method table of " + e.Type);
                    var ctors = ConstTable("csharpc.reflection.ctors", MethodRecordType, e.Constructors.Select(MethodRecordConstant).ToList());
                    var methods = ConstTable("csharpc.reflection.methods", MethodRecordType, e.Methods.Select(MethodRecordConstant).ToList());
                    for (var i = 0; i < e.Methods.Count; i++)
                        uncompressedMethodGlobals.TryAdd(e.Methods[i], Native.LLVMConstInBoundsGEP2(MethodRecordType, methods, [Llvm.ConstInt(Llvm.I32, i)], 1));
                    var properties = ConstTable("csharpc.reflection.properties", PropertyRecordType, e.Properties.Select(p => PropertyRecordConstant(p, uncompressedMethodGlobals)).ToList());
                    var fields = ConstTable("csharpc.reflection.fields", FieldRecordType, e.Fields.Select(f => Llvm.ConstStruct(f.Name, Checked(f.Declaring, "field declaring type"),
                        Checked(f.Type, "field type"), f.Get, f.Set, AttributeArray(f.Attributes), AttributeCount(f.Attributes), Llvm.ConstUInt(Llvm.I32, f.FieldAttributes))).ToList());
                    var events = ConstTable("csharpc.reflection.events", EventRecordType, e.Events.Select(ev => EventRecordConstant(ev, uncompressedMethodGlobals)).ToList());
                    entries.Add(Llvm.ConstStruct(mt, ctors, methods, AttributeArray(e.Attributes), properties,
                        Llvm.ConstInt(Llvm.I32, e.Constructors.Count), Llvm.ConstInt(Llvm.I32, e.Methods.Count), AttributeCount(e.Attributes),
                        Llvm.ConstUInt(Llvm.I32, e.Described), Llvm.ConstInt(Llvm.I32, e.Properties.Count), Llvm.ConstInt(Llvm.I32, e.Fields.Count), fields,
                        events, Llvm.ConstInt(Llvm.I32, e.Events.Count),
                        AttributeArray(e.InheritedAttributes ?? []), Llvm.ConstInt(Llvm.I32, e.InheritedAttributes?.Count ?? 0), Llvm.ConstInt(Llvm.I32, e.InheritedAttributes is null ? 0 : 1)));
                }
                Native.LLVMSetInitializer(_reflectionTable, Header(ConstTable("csharpc.reflection.entries", ReflectionInfoType, entries), entries.Count));
            }
        }
        if (!_delegateSignatureTable.IsNull)
        {
            var entries = _delegateSignatures.Select(s => Llvm.ConstStruct(s.Mt, s.Return,
                ConstTable("csharpc.delegatesignature.parameters", Llvm.Ptr, s.Parameters), Llvm.ConstInt(Llvm.I32, s.Parameters.Count), Llvm.ConstUInt(Llvm.I32, s.ByRefMask))).ToList();
            Native.LLVMSetInitializer(_delegateSignatureTable, Header(ConstTable("csharpc.delegatesignatures.entries", DelegateSignatureType, entries), entries.Count));
        }
        if (!_delegateMethodTable.IsNull)
        {
            if (TryPrepareCompressedDelegateMethodTable(sharedPtrs) is { } delRaw)
                compressedTables.Add((_delegateMethodTable, _delegateMethods.Count, "csharpc.delegatemethods", delRaw));
            else
            {
                var entries = new List<LLVMValueRef>();
                foreach (var (fn, record) in _delegateMethods.Values)
                {
                    var global = AccessorRecordGlobal(record, uncompressedMethodGlobals);
                    entries.Add(Llvm.ConstStruct(Checked(Module.GetFunction(fn), "delegate function of " + record.Method), global));
                }
                Native.LLVMSetInitializer(_delegateMethodTable, Header(ConstTable("csharpc.delegatemethods.entries", Llvm.Struct(Llvm.Ptr, Llvm.Ptr), entries), entries.Count));
            }
        }
        if (!_virtualDelegateMethodTable.IsNull)
        {
            if (TryPrepareCompressedVirtualDelegateMethodTable(sharedPtrs) is { } vdelRaw)
                compressedTables.Add((_virtualDelegateMethodTable, _virtualDelegateMethods.Count, "csharpc.virtualdelegatemethods", vdelRaw));
            else
            {
                var entries = new List<LLVMValueRef>();
                foreach (var (targetMt, fn, record) in _virtualDelegateMethods.Values)
                {
                    var global = AccessorRecordGlobal(record, uncompressedMethodGlobals);
                    entries.Add(Llvm.ConstStruct(targetMt, Checked(Module.GetFunction(fn), "virtual delegate function of " + record.Method), global));
                }
                Native.LLVMSetInitializer(_virtualDelegateMethodTable, Header(ConstTable("csharpc.virtualdelegatemethods.entries", Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr), entries), entries.Count));
            }
        }
        if (compressedTables.Count > 0)
            EmitCompressedReflectionTables(sharedPtrs, compressedTables);
        if (!_defaultMemberTable.IsNull)
        {
            var entries = new List<LLVMValueRef>();
            var seen = new HashSet<nint>();
            foreach (var (mt, type) in _typeMts)
                if (type is INamedTypeSymbol named && seen.Add(mt.Handle) && DefaultMemberNameOf(named) is { } name)
                    entries.Add(Llvm.ConstStruct(Checked(mt, "default member type " + named), CString(name)));
            Native.LLVMSetInitializer(_defaultMemberTable, Header(ConstTable("csharpc.defaultmembers.entries", Llvm.Struct(Llvm.Ptr, Llvm.Ptr), entries), entries.Count));
        }
        foreach (var (global, record) in _deferredMethodGlobals.Values)
            Native.LLVMSetInitializer(global, MethodRecordConstant(record));
        if (!_interfaceMapTable.IsNull)
        {
            var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
            var entries = new List<LLVMValueRef>(_interfaceMaps.Count);
            foreach (var (targetMt, ifaceMt, ifaceRecords, targetRecords) in _interfaceMaps)
            {
                var ifaceArr = ConstTable("csharpc.interfacemap.ifacemethods", Llvm.Ptr, ifaceRecords);
                var targetArr = ConstTable("csharpc.interfacemap.targetmethods", Llvm.Ptr, targetRecords);
                entries.Add(Llvm.ConstStruct(targetMt, ifaceMt, ifaceArr, targetArr, Llvm.ConstInt(Llvm.I32, ifaceRecords.Count), Llvm.ConstInt(Llvm.I32, 0)));
            }
            Native.LLVMSetInitializer(_interfaceMapTable, Header(ConstTable("csharpc.interfacemaps.entries", entryType, entries), entries.Count));
        }
        if (!_genericMethodTable.IsNull)
        {
            var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
            var entries = new List<LLVMValueRef>(_genericMethods.Count);
            foreach (var (defId, defGlobal, argMts, closedId, closedGlobal) in _genericMethods)
            {
                var argsArr = ConstTable("csharpc.genericmethod.args", Llvm.Ptr, argMts);
                entries.Add(Llvm.ConstStruct(defId, defGlobal, argsArr, closedId, closedGlobal, Llvm.ConstInt(Llvm.I32, argMts.Count), Llvm.ConstInt(Llvm.I32, 0)));
            }
            // Argument lists that violate the constraints (ModuleCodeGen.InvalidGenerics.cs): flags 1 | the failing position << 8, and in
            // place of the instantiation the name of the type parameter whose constraint fails.
            foreach (var (defId, argMts, index, parameter) in _invalidGenericMethods)
                entries.Add(Llvm.ConstStruct(defId, LlvmContext.Null(Llvm.Ptr), ConstTable("csharpc.genericmethod.args", Llvm.Ptr, argMts), CString(parameter),
                    LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, argMts.Count), Llvm.ConstInt(Llvm.I32, 1 | (index << 8))));
            Native.LLVMSetInitializer(_genericMethodTable, Header(ConstTable("csharpc.genericmethods.entries", entryType, entries), entries.Count));
        }
    }
}
