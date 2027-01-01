using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// How a host enters the program (docs/04-runtime.md, "Native hosting"), with NativeAOT's ILC options:
/// <c>--nativelib</c> builds a library (no <c>main</c>; a Main is not needed); <c>--splitinit</c> names the program's entry
/// <c>__managed__Main</c> for a host's <c>main</c> to call; <c>--generateunmanagedentrypoints:A[,HIDDEN]</c>
/// names assemblies whose <c>[UnmanagedCallersOnly(EntryPoint = "X")]</c> methods become symbols <c>X</c> (a library's own
/// assembly always does, as ILC's input module).
/// </summary>
public sealed record NativeHosting
{
    public static readonly NativeHosting None = new();

    /// <summary>--nativelib (MSBuild NativeLib=Shared|Static): a library entered through its exports.</summary>
    public bool NativeLib { get; init; }

    /// <summary>
    /// --splitinit (MSBuild CustomNativeMain=true): the host owns <c>main</c>; the program's is <c>__managed__Main(argc, argv)</c>,
    /// which initializes the runtime (unless an export already did), runs Main and returns its exit code.
    /// </summary>
    public bool SplitInit { get; init; }

    /// <summary>--export-unmanaged-entrypoints (MSBuild IlcExportUnmanagedEntrypoints): export the root assembly's entry points too.</summary>
    public bool ExportUnmanagedEntryPoints { get; init; }

    /// <summary>--generateunmanagedentrypoints:&lt;assembly&gt;[,HIDDEN] (MSBuild item UnmanagedEntryPointsAssembly), in order.</summary>
    public IReadOnlyList<(string Assembly, bool Hidden)> EntryPointAssemblies { get; init; } = [];

    /// <summary>--aggregateexe:&lt;assembly&gt;=&lt;entrypoint&gt;: aggregate executable entry points to export from a shared library.</summary>
    public IReadOnlyList<(string AssemblyName, string EntryPointSymbol)> AggregateExes { get; init; } = [];
}

/// <summary>A generated export: the symbol, hidden (not in the dynamic symbol table) or default visibility.</summary>
public sealed record NativeExport(string Name, bool Hidden, IMethodSymbol Method);

/// <summary>
/// The host contract (#294): [UnmanagedCallersOnly(EntryPoint)] exports and the runtime initialization they share.
///   - An export is a global function named by EntryPoint with the method's C ABI (the entry thunk's signature,
///     <see cref="NativeEntryThunk"/>): it initializes the runtime if nothing has yet, registers a host thread with the
///     collector on its first entry, then calls the method — NativeAOT's reverse P/Invoke prolog.
///   - When anything can enter besides <c>main</c> (exports, a library), the runtime's initialization (csrt, type
///     registrations, static and module initializers) is the function <c>csharpc.runtime.init.body</c>, run once through
///     <c>csharpc.runtime.init(argc, argv)</c> (csrt_init_once); <c>main</c> calls it too. Otherwise <c>main</c> holds it,
///     as before: a program without exports is unchanged.
/// </summary>
public sealed partial class ModuleCodeGen
{
    public NativeHosting Hosting { get; init; } = NativeHosting.None;

    private sealed record CandidateNativeExport(string Name, bool Hidden, IMethodSymbol Method, ITypeSymbol? AssociatedSourceType)
    {
        public bool Emitted { get; set; }
    }

    private readonly List<NativeExport> _nativeExports = [];
    private readonly List<CandidateNativeExport> _candidateNativeExports = [];
    private readonly Dictionary<string, IMethodSymbol> _activeExportNames = new(StringComparer.Ordinal);
    private readonly HashSet<ITypeSymbol> _metadataUsedTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _constructedSZArrays = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IArrayTypeSymbol> _constructedMdArrays = new(SymbolEqualityComparer.Default);

    private readonly List<(string EntryPointSymbol, IMethodSymbol EntryPoint)> _aggregateEntries = [];
    private readonly List<string> _hostEntrySymbols = [];

    /// <summary>The exports of this program (Driver: kept through runtime LTO and the linker, listed in the exports file).</summary>
    public IReadOnlyList<NativeExport> NativeExports => _nativeExports;

    /// <summary><c>csharpc.runtime.init(i32 argc, ptr argv)</c>, once the initialization is its own function.</summary>
    private LoweredFunction _runtimeInit;

    /// <summary>The initialization runs on its own (guarded) rather than at the top of <c>main</c>.</summary>
    private bool SeparateRuntimeInit => Hosting.NativeLib || Hosting.SplitInit || _nativeExports.Count > 0 || _candidateNativeExports.Count > 0 || _aggregateEntries.Count > 0;

    /// <summary>The program's entry symbol: <c>main</c>, or <c>__managed__Main</c> under --splitinit (NativeAOT's name).</summary>
    public const string ManagedMainSymbol = "__managed__Main";

    /// <summary>Symbols a host calls besides the exports (Driver: kept like them): __managed__Main and aggregate executable entry points.</summary>
    public IReadOnlyList<string> HostEntrySymbols => _hostEntrySymbols;

    /// <summary>
    /// The assembly a method's [UnmanagedCallersOnly] export belongs to, by simple name: an IL assembly's, or for the
    /// program's sources, the project (ProgramAssembly) whose files hold it.
    /// </summary>
    private string ExportAssemblyName(IMethodSymbol method)
    {
        if (Il.OwnerOf(method.OriginalDefinition) is { } owner) return owner.Name;
        var unit = AssemblyUnitOf(method);
        return unit is { IsRoot: false } ? unit.Name : Compilation.AssemblyName ?? unit?.Name ?? "";
    }

    /// <summary>The program's root assembly: a library's input module, whose entry points ILC always generates.</summary>
    private string RootAssemblyName => MainIl?.Name ?? Compilation.AssemblyName ?? ProgramAssemblies.FirstOrDefault(a => a.IsRoot)?.Name ?? "";

    internal void NoteMetadataUsed(ITypeSymbol type)
    {
        type = NormalizeAssociatedType(type);
        _metadataUsedTypes.Add(type);
        if (type is INamedTypeSymbol nt && CoreLib.TryMap(nt) is { } mapped && !SymbolEqualityComparer.Default.Equals(mapped, nt))
            _metadataUsedTypes.Add(NormalizeAssociatedType(mapped));
    }

    internal void NoteConstructedSZArray(ITypeSymbol elementType)
    {
        elementType = NormalizeAssociatedType(elementType);
        _constructedSZArrays.Add(elementType);
        if (elementType is INamedTypeSymbol nt && CoreLib.TryMap(nt) is { } mapped && !SymbolEqualityComparer.Default.Equals(mapped, nt))
            _constructedSZArrays.Add(NormalizeAssociatedType(mapped));
    }

    internal void NoteConstructedMdArray(IArrayTypeSymbol arrayType)
    {
        _constructedMdArrays.Add(arrayType);
        NoteMetadataUsed(arrayType.ElementType);
    }

    private static ITypeSymbol NormalizeAssociatedType(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsUnboundGenericType: true } unbound ? unbound.OriginalDefinition : type;

    private static (string? EntryPoint, ITypeSymbol? AssociatedSourceType) UnmanagedCallersOnlyArgs(IMethodSymbol method)
    {
        var attribute = method.GetAttributes().FirstOrDefault(a => a.AttributeClass is { Name: "UnmanagedCallersOnlyAttribute" } c
            && IsInNamespace(c, "System.Runtime.InteropServices"));
        if (attribute is null) return (null, null);
        string? entryPoint = null;
        ITypeSymbol? associatedSourceType = null;
        foreach (var arg in attribute.NamedArguments)
        {
            if (arg.Key == "EntryPoint") entryPoint = arg.Value.Value as string;
            else if (arg.Key == "AssociatedSourceType") associatedSourceType = arg.Value.Value as ITypeSymbol;
        }
        return (entryPoint, associatedSourceType);
    }

    /// <summary>
    /// Finds the exports (ILC's UnmanagedEntryPointsRootProvider): every [UnmanagedCallersOnly] method with an EntryPoint in the
    /// assemblies named by --generateunmanagedentrypoints, and in the program's own assembly when it is a library or
    /// --export-unmanaged-entrypoints is set. Unconditional exports are lowered immediately; conditional ones (with
    /// AssociatedSourceType) activate as their source types become constructed or metadata-used during lowering.
    /// </summary>
    private void CollectNativeExports()
    {
        Dictionary<string, bool> assemblies = new(StringComparer.OrdinalIgnoreCase);
        if (Hosting.NativeLib || Hosting.SplitInit || Hosting.ExportUnmanagedEntryPoints) assemblies[RootAssemblyName] = false;
        foreach (var (name, hidden) in Hosting.EntryPointAssemblies)
            assemblies[name] = assemblies.TryGetValue(name, out var before) ? before && hidden : hidden;
        if (assemblies.Count == 0) return;

        List<(IMethodSymbol Method, string Name, ITypeSymbol? AssociatedSourceType)> found = [];
        foreach (var type in _userTypes)
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly) && !CoreLib.IsCoreLib(type))
                ScanType(type);
        foreach (var assembly in Il.Assemblies)
            if (!assembly.IsCoreLib && assemblies.ContainsKey(assembly.Name))
                foreach (var type in AllTypes(assembly.Symbol.GlobalNamespace))
                    if (!IsShadowedIlType(type))
                        ScanType(type);

        foreach (var (method, name, associatedSourceType) in found)
        {
            if (!assemblies.TryGetValue(ExportAssemblyName(method), out var hidden)) continue;
            Guard(method, () =>
            {
                if (!method.IsStatic || method.IsGenericMethod || TypeSubstitution.IsGenericContext(method.ContainingType))
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{name}\")] '{method.ToDisplayString()}' must be a static, non-generic method of a non-generic type", method.Locations.FirstOrDefault());
                if (name.Length == 0 || name.Any(c => c is '\0' or ' ' or '\t' or '\n' or '\r'))
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{name}\")] '{method.ToDisplayString()}': not a valid symbol name", method.Locations.FirstOrDefault());
                var candidate = new CandidateNativeExport(name, hidden, method, associatedSourceType);
                _candidateNativeExports.Add(candidate);
                if (associatedSourceType is null) ActivateExport(candidate);
                else _nativeExportsAllEmitted = false;
            });
        }

        void ScanType(INamedTypeSymbol type)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol method && UnmanagedCallersOnlyArgs(method) is ({ } entryPoint, var associatedSourceType))
                    found.Add((method, entryPoint, associatedSourceType));
            }
        }
        static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
        {
            foreach (var member in ns.GetMembers())
                if (member is INamespaceSymbol inner) foreach (var t in AllTypes(inner)) yield return t;
                else if (member is INamedTypeSymbol type) foreach (var t in Nested(type)) yield return t;
        }
        static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol type)
        {
            yield return type;
            foreach (var inner in type.GetTypeMembers()) foreach (var t in Nested(inner)) yield return t;
        }
    }

    private bool _nativeExportsAllEmitted;

    /// <summary>Activates conditional [UnmanagedCallersOnly(AssociatedSourceType = ...)] exports whose source type is active.</summary>
    private bool EmitNativeExportsRound()
    {
        if (_nativeExportsAllEmitted || _candidateNativeExports.Count == 0) return false;
        bool added = false, pending = false;
        foreach (var candidate in _candidateNativeExports)
        {
            if (candidate.Emitted || candidate.AssociatedSourceType is null) continue;
            if (!IsAssociatedSourceTypeActive(candidate.AssociatedSourceType)) { pending = true; continue; }
            Guard(candidate.Method, () =>
            {
                ActivateExport(candidate);
                added = true;
            });
        }
        if (!pending) _nativeExportsAllEmitted = true;
        return added;
    }

    private void ActivateExport(CandidateNativeExport candidate)
    {
        candidate.Emitted = true;
        if (_activeExportNames.TryGetValue(candidate.Name, out var first))
            throw new CompileError("CSLLVM0011", $"two [UnmanagedCallersOnly] methods export the symbol '{candidate.Name}': '{first.ToDisplayString()}' and '{candidate.Method.ToDisplayString()}'", candidate.Method.Locations.FirstOrDefault());
        _activeExportNames[candidate.Name] = candidate.Method;
        _nativeExports.Add(new NativeExport(candidate.Name, candidate.Hidden, candidate.Method));
        GetFunction(candidate.Method);
        // Queue ThrowHelper.MarshalDirective before DrainWorklists ends if NativeEntryThunk will emit a runtime throw stub
        // (e.g. UnmanagedType.VariantBool on non-Windows).
        try { _ = NativeShapeOf(candidate.Method.OriginalDefinition); }
        catch (MarshalDirectivePInvokeException) { CoreLibHelperMethod("ThrowHelper", "MarshalDirective"); }
    }

    private bool IsAssociatedSourceTypeActive(ITypeSymbol associatedType)
    {
        if (associatedType.TypeKind == TypeKind.Error) return false;
        ITypeSymbol current = associatedType;
        bool unwrapped = false;
        while (current is IArrayTypeSymbol array && (!array.IsSZArray || !array.ElementType.IsValueType))
        {
            current = array.ElementType;
            unwrapped = true;
        }
        if (current is IArrayTypeSymbol szValueArray)
        {
            var elem = NormalizeAssociatedType(szValueArray.ElementType);
            return _constructedSZArrays.Contains(elem)
                || (elem is INamedTypeSymbol elemNamed && CoreLib.TryMap(elemNamed) is { } mappedElem && _constructedSZArrays.Contains(NormalizeAssociatedType(mappedElem)))
                || (unwrapped && IsMetadataUsed(szValueArray));
        }
        return IsTypeTargetActive(current, unwrapped);
    }

    private bool IsMetadataUsed(ITypeSymbol type)
    {
        type = NormalizeAssociatedType(type);
        if (_metadataUsedTypes.Contains(type) || (_reflectionEntries.TryGetValue(type, out var entry) && entry.Described != 0))
            return true;
        if (type is INamedTypeSymbol nt && CoreLib.TryMap(nt) is { } mapped)
        {
            var mappedNorm = NormalizeAssociatedType(mapped);
            if (_metadataUsedTypes.Contains(mappedNorm) || (_reflectionEntries.TryGetValue(mappedNorm, out var mappedEntry) && mappedEntry.Described != 0))
                return true;
        }
        return false;
    }

    private bool IsTypeTargetActive(ITypeSymbol target, bool allowMetadataForClass)
    {
        target = NormalizeAssociatedType(target);
        if (target is not INamedTypeSymbol named) return allowMetadataForClass && IsMetadataUsed(target);

        if (named.IsGenericType && SymbolEqualityComparer.Default.Equals(named, named.OriginalDefinition) && TypeSubstitution.IsOpen(named))
        {
            if (IsMetadataUsed(named)) return true;
            foreach (var candidate in _metadataUsedTypes)
                if (candidate is INamedTypeSymbol cn && SymbolEqualityComparer.Default.Equals(cn.OriginalDefinition, named) && IsTypeTargetActive(cn, allowMetadataForClass))
                    return true;
            foreach (var (t, layout) in _layouts)
                if (IsConstructed(layout) && DerivesFromGenericDef(t, named))
                    return true;
            foreach (var (s, _) in _structs)
                if (SymbolEqualityComparer.Default.Equals(s.OriginalDefinition, named) && IsStructActive(s))
                    return true;
            return false;
        }

        if (named.TypeKind == TypeKind.Enum || named.IsValueType)
            return IsStructActive(named);

        if (named.TypeKind == TypeKind.Interface || named.IsStatic)
            return allowMetadataForClass && IsMetadataUsed(named);

        if (allowMetadataForClass && IsMetadataUsed(named)) return true;
        return IsClassConstructedOrDerived(named);
    }

    private bool IsStructActive(INamedTypeSymbol s)
    {
        if (IsMetadataUsed(s)) return true;
        if (HasConstructedStruct(s)) return true;
        if (CoreLib.TryMap(s) is INamedTypeSymbol mapped && HasConstructedStruct(mapped)) return true;
        if (s.SpecialType != SpecialType.None && _globals.ContainsKey($"csrt_Boxed_{s.MetadataName}_MT")) return true;
        return false;

        bool HasConstructedStruct(INamedTypeSymbol target) =>
            _structs.TryGetValue(target, out var layout) && !layout.MethodTable.IsNull && _constructedMethodTables.Contains(layout.MethodTable.Handle);
    }

    private bool IsClassConstructedOrDerived(INamedTypeSymbol target)
    {
        var mapped = CoreLib.TryMap(target);
        foreach (var (t, layout) in _layouts)
        {
            if (!IsConstructed(layout)) continue;
            for (INamedTypeSymbol? c = t; c is not null; c = c.BaseType)
                if (SymbolEqualityComparer.Default.Equals(c, target)
                    || (mapped is not null && SymbolEqualityComparer.Default.Equals(c, mapped)))
                    return true;
        }
        return false;
    }

    private static bool DerivesFromGenericDef(INamedTypeSymbol t, INamedTypeSymbol openDef)
    {
        for (INamedTypeSymbol? c = t; c is not null; c = c.BaseType)
            if (SymbolEqualityComparer.Default.Equals(c.OriginalDefinition, openDef)) return true;
        return false;
    }

    private void CollectAggregateEntries(ISymbol anchor)
    {
        if (Hosting.AggregateExes.Count == 0) return;
        Guard(anchor, () =>
        {
            var seenSymbols = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (asmName, sym) in Hosting.AggregateExes)
            {
                if (sym.Length == 0 || sym.Any(c => c is '\0' or ' ' or '\t' or '\n' or '\r'))
                    throw new CompileError("CSLLVM0011", $"--aggregateexe '{asmName}={sym}': not a valid symbol name", null);
                if (!seenSymbols.Add(sym) || _activeExportNames.ContainsKey(sym))
                    throw new CompileError("CSLLVM0011", $"--aggregateexe symbol '{sym}' is already exported", null);
                var asm = Il.Assemblies.FirstOrDefault(a => !a.IsCoreLib && string.Equals(a.Name, asmName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new CompileError("CSLLVM0011", $"--aggregateexe assembly '{asmName}' not found in referenced assemblies", null);
                var token = asm.Pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;
                if (token == 0 || System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token).Kind != System.Reflection.Metadata.HandleKind.MethodDefinition)
                    throw new CompileError("CSLLVM0003", $"--aggregateexe '{asmName}' has no managed entry point", null);
                var ep = asm.Definition(System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token)) as IMethodSymbol
                    ?? throw new CompileError("CSLLVM0003", $"--aggregateexe '{asmName}': entry point token 0x{token:X8} is not a method", null);
                _aggregateEntries.Add((sym, ep));
                GetFunction(ep);
            }
        });
    }

    private void EmitAggregateEntries()
    {
        if (_aggregateEntries.Count == 0 || _runtimeInit.Fn.IsNull) return;
        foreach (var (entrySym, aggEntryPoint) in _aggregateEntries)
        {
            if (!Module.GetFunction(entrySym).IsNull || !Native.LLVMGetNamedGlobal(Module.Ref, entrySym).IsNull)
                throw new CompileError("CSLLVM0011", $"--aggregateexe '{entrySym}': the symbol '{entrySym}' is already defined by csharpc's output", null);
            var aggFn = Module.AddFunction(entrySym, Llvm.FunctionType(Llvm.I32, Llvm.I32, Llvm.Ptr));
            using var ab = new IrBuilder(Llvm);
            ab.PositionAtEnd(ab.AppendBlock(aggFn, "entry"));
            Debug?.BeginSynthetic(aggFn, entrySym, aggEntryPoint)?.SetLocation(ab, 0, 0);
            ab.Call(_runtimeInit.Type, _runtimeInit.Fn, [aggFn.Param(0), aggFn.Param(1)]);
            var setArgs = Runtime("csrt_set_args", Llvm.Void, Llvm.I32, Llvm.Ptr);
            ab.Call(setArgs.Type, setArgs.Fn, [aggFn.Param(0), aggFn.Param(1)]);
            _hostEntrySymbols.Add(entrySym);
            EmitMainCall(ab, aggEntryPoint, hostedShutdown: false);
        }
    }

    /// <summary>
    /// <c>csharpc.runtime.init(argc, argv)</c>: runs <paramref name="body"/> once (csrt_init_once, src/runtime/csrt.c). The
    /// state is checked inline first, so an export pays one load once the runtime is up. argc &lt; 0: an export entered first.
    /// </summary>
    private void EmitRuntimeInitGuard(LLVMValueRef body)
    {
        var type = Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.Ptr);
        var guard = Module.AddFunction("csharpc.runtime.init", type);
        Native.LLVMSetLinkage(guard, LLVMLinkage.Internal);
        _runtimeInit = new LoweredFunction(guard, type);
        var state = Module.AddGlobal("csharpc.runtime.state", Llvm.I32, LlvmContext.Null(Llvm.I32), linkage: LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        var entry = b.AppendBlock(guard, "entry");
        var slow = b.AppendBlock(guard, "init");
        var done = b.AppendBlock(guard, "done");
        b.PositionAtEnd(entry);
        var current = b.Load(Llvm.I32, state);
        Native.LLVMSetOrdering(current, LLVMAtomicOrdering.Acquire);
        Native.LLVMSetAlignment(current, 4);
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, current, Llvm.ConstInt(Llvm.I32, 2)), done, slow);
        b.PositionAtEnd(slow);
        var once = Runtime("csrt_init_once", Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.Ptr);
        b.Call(once.Type, once.Fn, [state, body, guard.Param(0), guard.Param(1)]);
        b.Br(done);
        b.PositionAtEnd(done);
        b.RetVoid();
    }

    /// <summary>
    /// The export functions, once the methods are lowered: <c>X(native args) { init; attach thread; return thunk(args); }</c>
    /// with the entry thunk's C signature and ABI attributes (sret, byval, extensions), external linkage, default or hidden
    /// visibility. The thunk itself stays internal: <c>&amp;M</c> in the program needs no initialization check.
    /// </summary>
    private void EmitNativeExports()
    {
        // No runtime init: emitting main failed, and that error is already reported. Each export calls the init first, and a call
        // through its null function would crash LLVM before the diagnostic is printed.
        if (_runtimeInit.Fn.IsNull) return;
        foreach (var export in _nativeExports)
            Guard(export.Method, () =>
            {
                var target = GetFunction(export.Method);
                var inner = NativeEntryThunk(export.Method, target);
                NativeShape? shape = null;
                try { shape = NativeShapeOf(export.Method.OriginalDefinition); }
                catch (MarshalDirectivePInvokeException) { }
                var type = Native.LLVMGlobalGetValueType(inner);
                if (!Module.GetFunction(export.Name).IsNull || !Native.LLVMGetNamedGlobal(Module.Ref, export.Name).IsNull)
                    throw new CompileError("CSLLVM0011", $"[UnmanagedCallersOnly(EntryPoint = \"{export.Name}\")] '{export.Method.ToDisplayString()}': the symbol '{export.Name}' is already defined by csharpc's output", export.Method.Locations.FirstOrDefault());
                var fn = Module.AddFunction(export.Name, type);
                if (export.Hidden) Native.LLVMSetVisibility(fn, Native.HiddenVisibility);
                List<(uint Index, LLVMAttributeRef Attribute)> attributes = shape is null ? NativeExtensionAttributes(export.Method) : NativeAttributes(shape, export.Method);
                foreach (var (index, attribute) in attributes) Native.LLVMAddAttributeAtIndex(fn, index, attribute);
                using var b = new IrBuilder(Llvm);
                b.MayThrow = MayThrowDelegate;
                b.PositionAtEnd(b.AppendBlock(fn, "entry"));
                var (fencePad, wasmBarrier) = BeginNativeExceptionFence(b, fn);
                b.Call(_runtimeInit.Type, _runtimeInit.Fn, [Llvm.ConstInt(Llvm.I32, -1), LlvmContext.Null(Llvm.Ptr)]);
                // NativeEntryThunk (inner) calls EmitNativeThreadAttach before entering managed code.
                var parameters = Native.LLVMCountParams(fn);
                var args = new LLVMValueRef[parameters];
                for (uint i = 0; i < parameters; i++) args[i] = fn.Param(i);
                var call = b.Call(type, inner, args);
                foreach (var (index, attribute) in attributes) Native.LLVMAddCallSiteAttribute(call, index, attribute);
                EndNativeExceptionFenceNormal(b, wasmBarrier);
                if (Native.LLVMGetReturnType(type) == Llvm.Void) b.RetVoid();
                else b.Ret(call);
                EmitNativeExceptionFencePad(b, fencePad, wasmBarrier);
            });
    }
}
