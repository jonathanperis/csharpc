using System.Text;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Csharpc.CodeGen;

public readonly record struct LoweredFunction(LLVMValueRef Fn, LLVMTypeRef Type);

/// <summary>
/// Lowers a whole Roslyn <see cref="Compilation"/> into one LLVM module. This is csharpc's
/// equivalent of clang's CodeGenModule / rustc's codegen_llvm crate-level driver.
/// </summary>
public sealed partial class ModuleCodeGen
{
    public Compilation Compilation { get; }
    public LlvmContext Llvm { get; }
    public LlvmModule Module { get; }
    public TypeMapper Types { get; }

    internal IMethodSymbol DelegateThunksMethod(string name, INamedTypeSymbol? typeArg = null)
    {
        var m = Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".DelegateThunks")!
            .GetMembers(name).OfType<IMethodSymbol>().Single();
        return typeArg is null ? m : m.Construct(typeArg);
    }

    internal ProgramAssembly? AssemblyUnitOf(ISymbol? symbol)
    {
        var path = symbol?.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
        var unit = ProgramAssemblies.Count > 1 && path is not null
            ? ProgramAssemblies.FirstOrDefault(a => a.Files.Contains(Path.GetFullPath(path)))
            : null;
        return unit ?? ProgramAssemblies.FirstOrDefault(a => a.IsRoot);
    }

    /// <summary>True when <paramref name="type"/> lives directly in the dot-separated namespace rooted at global.</summary>
    internal static bool IsInNamespace(ITypeSymbol? type, string @namespace)
    {
        if (type?.ContainingNamespace is not { } ns) return false;
        if (@namespace.Length == 0) return ns.IsGlobalNamespace;
        var end = @namespace.Length;
        while (true)
        {
            if (ns.IsGlobalNamespace) return false;
            var dot = @namespace.LastIndexOf('.', end - 1);
            var segment = dot < 0 ? @namespace.AsSpan(0, end) : @namespace.AsSpan(dot + 1, end - dot - 1);
            if (!ns.Name.AsSpan().SequenceEqual(segment)) return false;
            ns = ns.ContainingNamespace;
            if (dot < 0) return ns.IsGlobalNamespace;
            end = dot;
        }
    }

    internal static bool IsType(ITypeSymbol? type, string @namespace, string name, int? arity = null) =>
        type is INamedTypeSymbol named && named.ContainingType is null && named.Name == name
        && (arity is null || named.Arity == arity) && IsInNamespace(named, @namespace);

    internal static bool HasAttribute(ISymbol symbol, string @namespace, string name) =>
        symbol.GetAttributes().Any(a => IsType(a.AttributeClass, @namespace, name));

    /// <summary>Environment.NewLine of the target ("\r\n" on Windows): Console.WriteLine, AppendLine, ...</summary>
    public string NewLine => Types.Target.IsWindows ? "\r\n" : "\n";
    public MemoryFacts Facts { get; }
    public List<CompileError> Errors { get; } = [];
    public bool IlcMode { get; init; }

    /// <summary>Compile-time warnings about known run-time differences from .NET (printed, not fatal).</summary>
    public List<CompileError> Warnings { get; } = [];

    /// <summary>
    /// Exception.ToString() in .NET appends the stack trace ("   at Type.Method(...) in file:line N")
    /// of a thrown exception. csharpc records the frames of the program's own code and of every method
    /// it compiles from IL exactly (docs/adr/0012-stack-traces.md), but those of the .NET library code
    /// its corelib implements only where it reproduces them, as its internals differ: say so where a
    /// program turns an exception into text.
    /// </summary>
    public void WarnExceptionToString(ITypeSymbol? type, IOperation? at)
    {
        if (type is not INamedTypeSymbol named || at is null || !DerivesFromException(named)) return;
        // The corelib's own ToString overrides (Win32Exception, ...) are not the program's doing.
        if (at.Syntax.SyntaxTree.FilePath.StartsWith("<corelib>", StringComparison.Ordinal)) return;
        // A user override decides the text itself.
        for (var t = named; t is not null && !IsLibraryException(t); t = t.BaseType)
            if (t.GetMembers("ToString").OfType<IMethodSymbol>().Any(m => m.IsOverride && m.Parameters.IsEmpty)) return;
        WarnStackTraceFrames(at);
    }

    /// <summary>See <see cref="WarnExceptionToString"/>; also for reads of Exception.StackTrace.</summary>
    public void WarnStackTraceFrames(IOperation at)
    {
        if (StackTracesSuppressed) return;
        // A program given as IL records its frames when it names an exception type (StackTraceInfo.IlMayObserve);
        // one that doesn't, but still gets an exception's text, would print it without the program's frames.
        if (at is IlOperation && MainIl is not null && StackTraces is null && Il.OwnerOf(_currentCaller) == MainIl)
            throw CompileError.Unsupported("an exception's stack trace (Exception.ToString() or StackTrace) in a program compiled from IL: csharpc records the frames of C# source only", at);
        if (at.Syntax.SyntaxTree.FilePath.StartsWith("<corelib>", StringComparison.Ordinal)) return;
        // Code bound for a dynamic operation (ModuleCodeGen.Dynamic.cs), for run-time types it may never see.
        if (_dynamicOrigins.ContainsKey(at.Syntax.SyntaxTree)) return;
        Warnings.Add(new CompileError("CSLLVM0006",
            "stack traces list the frames of the program's own code and of the libraries compiled from IL as .NET does, but the frames of the .NET library code csharpc implements itself only for common members (an exception thrown by, or passing through, other BCL code shows fewer \"   at ...\" lines)",
            at.Syntax.GetLocation()));
    }

    private static bool DerivesFromException(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (t.MetadataName == "Exception" && t.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true }) return true;
        return false;
    }
    public TextWriter? CfgDump { get; init; }
    public CoreLib CoreLib { get; }

    /// <summary>DWARF emission (csharpc -g); null when debug info is off.</summary>
    public DebugInfo? Debug { get; set; }

    /// <summary>True when LLVM optimization is enabled (-O1+).</summary>
    public bool Optimized { get; init; }

    /// <summary>Optional PGO/SamplePGO profile for profile-ordered devirtualization and branch weights.</summary>
    public Csharpc.Driver.PgoProfile? PgoProfile { get; init; }

    /// <summary>Stack-trace recording (docs/adr/0012-stack-traces.md); null when the program never looks at one.</summary>
    public StackTraceInfo? StackTraces { get; init; }
    /// <summary>True when stack traces were explicitly disabled (<c>StackTraceSupport=false</c>, <c>--nostacktracedata</c>, or <c>--stacktracedata:none</c>).</summary>
    public bool StackTracesSuppressed { get; init; }
    /// <summary>--shared-generics (ADR 0026): enables canonical sharing of generic instantiations.</summary>
    public bool SharedGenerics { get; init; }

    /// <summary>Emit write barriers and build a nursery-default runtime (--gc-nursery / ADR 0004).</summary>
    public bool GcNursery { get; init; }
    /// <summary>--gc-concurrent: the concurrent marker's barrier (ModuleCodeGen.WriteBarriers.cs).</summary>
    public bool GcConcurrent { get; init; }

    private LLVMValueRef _traceTables;
    private LLVMValueRef _tracePadAnchor;

    /// <summary>`asm sideeffect ""`: record-only landing pads call it, so that LLVM keeps them (FunctionCodeGen.StackTraces.cs).</summary>
    internal unsafe LLVMValueRef TracePadAnchor()
    {
        if (!_tracePadAnchor.IsNull) return _tracePadAnchor;
        byte empty = 0;
        return _tracePadAnchor = Native.LLVMGetInlineAsm(Llvm.FunctionType(Llvm.Void), &empty, 0, &empty, 0, 1, 0, 0, 0);
    }

    private readonly Dictionary<IMethodSymbol, LoweredFunction> _functions = new(SymbolEqualityComparer.Default);
    internal readonly Dictionary<IMethodSymbol, AttributeData?> UnsafeAccessorCache = new(SymbolEqualityComparer.Default);
    internal readonly Dictionary<IMethodSymbol, bool> RequiresUnreferencedCodeCache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, ClassLayout> _layouts = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IFieldSymbol, LLVMValueRef> _staticFields = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, LoweredFunction> _runtime = [];
    private readonly Dictionary<string, LLVMValueRef> _globals = [];
    private readonly Dictionary<string, LLVMValueRef> _strings = [];
    /// <summary>Generic instantiations (constructed methods) whose bodies still need lowering.</summary>
    private readonly Queue<IMethodSymbol> _pendingInstantiations = new();
    private readonly Queue<(ClosureFunction Function, IMethodSymbol Symbol, TypeSubstitution Subst)> _pendingNested = new();
    private readonly HashSet<(ClosureFunction, string)> _enqueuedNested = [];
    private readonly Dictionary<IMethodSymbol, Dictionary<string, LoweredFunction>> _nestedFunctions = new(SymbolEqualityComparer.Default);
    private int _lambdaCounter;
    private readonly List<INamedTypeSymbol> _userTypes = [];

    public ModuleCodeGen(Compilation compilation, LlvmContext llvm, LlvmModule module, TargetMachine target)
    {
        Compilation = compilation;
        Llvm = llvm;
        Module = module;
        Types = new TypeMapper(llvm, target);
        FunctionCodeGen.Vector128Accelerated = FunctionCodeGen.TargetHasVector128(target.Triple); // folded into the framework's IsHardwareAccelerated tests
        FunctionCodeGen.ConfigureIsa(target); // the ISA classes' IsSupported, as NativeAOT answers for the target
        NanFolding.SetTarget(target.Triple);
        Facts = new MemoryFacts(llvm);
        Types.StructType = ResolveStructType;
        CoreLib = new CoreLib(compilation);
        Mangler.RealNameOf = CoreLib.RealNameOf; // shadow types report their BCL names (List`1[...])
    }


    /// <summary>Compiled by csharpc: defined in the program's sources (incl. the corelib) or in an IL assembly (ADR 0010).</summary>
    public bool IsUserType(ITypeSymbol? type) =>
        type is INamedTypeSymbol named && (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly)
            || (Il.Contains(type.ContainingAssembly) && !IsShadowedIlType(named)));

    public bool IsUserMethod(IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, Compilation.Assembly)
        || (Il.Contains(method.ContainingAssembly) && !(method.ContainingType is { } owner && IsShadowedIlType(owner)));

    // ======================================================================================
    // Driver
    // ======================================================================================

    public void Generate()
    {
        try { GenerateCore(); }
        finally
        {
            StopPrefetch();
            ReleaseRoslynCaches();
        }
    }

    /// <summary>
    /// The program's assembly when it is given as IL (`csharpc app.dll`, ADR 0010 "The program as IL"):
    /// its identity is the program's, and the source compilation holds none of its code.
    /// </summary>
    public Frontend.Il.IlAssembly? MainIl { get; init; }

    /// <summary>The entry point of an IL program (its CLI header's EntryPoint); null: Roslyn's, for sources.</summary>
    public IMethodSymbol? EntryPoint { get; init; }

    /// <summary>Main: the IL program's, or the one Roslyn chose among the sources.</summary>
    internal IMethodSymbol? ProgramEntryPoint => EntryPoint ?? Compilation.GetEntryPoint(CancellationToken.None);

    private void GenerateCore()
    {
        // A library (--nativelib) needs no Main and ignores one (ILC's): its exports are its entry points; with --splitinit
        // (CustomNativeMain) its Main is __managed__Main.
        var entryPoint = Hosting.NativeLib && !Hosting.SplitInit ? null : ProgramEntryPoint
            ?? throw new CompileError("CSLLVM0003", "program has no entry point (Main method or top-level statements)", null);
        // What module-level steps report their errors against.
        ISymbol anchor = (ISymbol?)entryPoint ?? MainIl?.Symbol ?? Compilation.Assembly;

        Facts.FieldTagsPerDefinition = SharedGenerics; // (shared code accesses the fields of every instantiation it stands for)
        PrepareUnsupportedStubs();
        ApplyIlSubstitutions();
        CollectTypes(Compilation.Assembly.GlobalNamespace);

        // 1. Layouts and method tables for every class (base classes first, via GetLayout recursion).
        foreach (var type in _userTypes)
            Guard(type, () =>
            {
                switch (type.TypeKind)
                {
                    // Generic definitions get layouts per instantiation, on demand (monomorphization).
                    case TypeKind.Class when !type.IsStatic && !TypeSubstitution.IsGenericContext(type): GetLayout(type); break;
                    case TypeKind.Class or TypeKind.Enum or TypeKind.Interface or TypeKind.Extension: break;
                    case TypeKind.Struct when !TypeSubstitution.IsGenericContext(type): GetStructLayout(type); break;
                    case TypeKind.Struct: break;
                    case TypeKind.Delegate: break; // runtime-implemented: { mt, target, fn } objects
                    default: throw CompileError.Unsupported($"{type.TypeKind} '{type.Name}'", type);
                }
            });

        // 2. Method bodies of non-generic code; generic instantiations are queued as they're referenced.
        var userMethods = _userTypes.Where(t => t.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Struct or TypeKind.Extension
                && !TypeSubstitution.IsGenericContext(t))
            .SelectMany(t => t.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsGenericMethod)).ToList();
        foreach (var method in userMethods) PrefetchCfg(method);
        foreach (var method in userMethods)
            Guard(method, () => EmitMethod(method));
        if (IlSurvey) QueueIlSurveyMethods();
        // A program given as IL has no eager methods: Main (and what it reaches) must be lowered before
        // main() registers the builtin types' interfaces, as source Mains are.
        if (MainIl is not null && entryPoint is not null) Guard(anchor, () => GetFunction(entryPoint));
        // The module constructors of the IL assemblies (ModuleCodeGen.ModuleInitializers.cs) run before Main.
        Guard(anchor, LowerModuleConstructors);
        if ((entryPoint is not null || Hosting.AggregateExes.Count > 0) && StartupHookInitMethod() is { } startupHookInit)
            Guard(anchor, () => GetFunction(startupHookInit));
        // [UnmanagedCallersOnly(EntryPoint)] exports (ModuleCodeGen.NativeHosting.cs) and XML descriptors (ModuleCodeGen.IlDescriptors.cs) are roots too.
        CollectNativeExports();
        CollectAggregateEntries(anchor);
        ApplyIlDescriptors();
        ApplyRdXml();

        DrainWorklists();

        // 3. Static initialization + the native entry point.
        Guard(anchor, EmitStaticInitializer);
        Guard(anchor, () => EmitNativeMain(entryPoint, anchor));
        Guard(anchor, EmitCallCatchingHelpers);
        // Type metadata describes every method table, and describing one can create more (and queue
        // their methods): iterate to a fixed point.
        do DrainWorklists();
        while (EmitMetadataRound());
        // Close the generic interface dispatchers, then lower what their last cases call.
        if (Timed("generic interface dispatchers", () => EmitGenericInterfaceDispatchers(final: true)) | Timed("variant delegate tests", () => EmitVariantDelegateTests(final: true)))
            do DrainWorklists();
            while (EmitMetadataRound());
        // Descriptor-kept nested/partial types can register additional method tables; finalize them before
        // FinishMethodTables so EnsureClassInitTableTypes / EnsureArrayInitMethods / DrainWorklists lower their hooks.
        while (FinishIlDescriptors() | EmitMetadataRound())
            DrainWorklists();
        Timed("check dispatchers", CheckGenericInterfaceDispatchers);
        Guard(anchor, FinishTypeMaps);
        Guard(anchor, FinishDeferredInstanceBodies);
        // Last: every dispatched slot is known once nothing is left to lower.
        // The IL methods that failed are reported even when finishing the tables fails too (that error
        // ends the compile anyway): a survey compile still lists every method it could not lower.
        try
        {
            EmitNativeExports();
            FinishDynamicTypeNames();
            Timed("finish method tables", FinishMethodTables);
            Timed("finish reflection metadata", () => Guard(anchor, FinishReflectionMetadata));
            Guard(anchor, FinishObjectArrayThunks);
            Timed("finish type metadata", () => Guard(anchor, FinishTypeMetadata));
            FinishClassInitTable();
            FinishArrayInitTable();
            FinishInvalidGenericTypes();
            EmitDepthExceededSharedGuards();
            FinishEnumParseTable();
            FinishResourceStrings();
            FinishMetadataAssemblies();
            FinishNestedTypes();
            FinishPInvokeResolver();
            FinishRuntimeMarshalRegistry();
            FinishDelegateThunkMap();
            ResolveTaskMethodTables();
            FinishMethodDictionaries();
            FinishStringPool();
            FinishTaggedArrayInterfaces();
            FinishMtNames();
            FinishConstantStringsTable();
            MarkVirtualDelegateAddressSignificant();
            CollapseIdenticalInstantiatingStubs();
            CollectDgmlTypeMetadata();
            ClearFunctionCaches();
            MarkUnnamedAddrFunctions();
            ShrinkMethodTables();
            CheckSharedGenericLeaks();
        }
        finally { Timed("IL failure reachability", ReportIlFailures); ReportWhyLowered(); WriteGenericReport(); DisposeBuilderPool(); DisposeFrameworkAssemblies(); Mangler.ClearCaches(); }
        // Every call site is known now: the stack-trace tables main registers.
        if (StackTraces is { } traces && !_traceTables.IsNull)
            Native.LLVMSetInitializer(_traceTables, traces.EmitTables(this));
    }

    private void DrainWorklists()
    {
        do DrainFunctionWorklists();
        while (Timed("class inits", EmitPendingClassInits) | Timed("builtin interface tables", EmitPendingBuiltinInterfaceTables)
               | Timed("generic interface dispatchers", () => EmitGenericInterfaceDispatchers(final: false))
               | Timed("variant delegate tests", () => EmitVariantDelegateTests(final: false)) | Timed("dispatched slots", RequestDispatchedSlots)
               | Timed("shared dictionaries", FillSharedDictionaries));
    }

    /// <summary>
    /// One round of the metadata that describing method tables can grow (every function is evaluated, as
    /// the non-short-circuiting | requires): true while a round adds work.
    /// </summary>
    private bool EmitMetadataRound() =>
        Timed("runtime exports", EmitRuntimeExports) | Timed("reflection metadata", EmitReflectionMetadata) | Timed("type metadata", EmitTypeMetadata)
        | Timed("class init table", EnsureClassInitTableTypes) | Timed("array init table", EnsureArrayInitMethods)
        | Timed("depth guard exception", EnsureDepthExceededTypeLoadException)
        | Timed("box registrations", EmitDeferredBclBoxRegistrations) | Timed("primitive slots", EmitDeferredPrimitiveSlots)
        | Timed("dynamic sites", EmitDynamicSites) | Timed("object-array thunks", EmitObjectArrayThunks) | EmitPInvokeResolver()
        | Timed("runtime marshal registry", EmitRuntimeMarshalRegistryRound)
        | Timed("delegate thunk map", EmitDelegateThunkMapRound)
        | Timed("lazy invokers", EmitLazyInvokers) | Timed("native exports", EmitNativeExportsRound)
        | Timed("js interop", EmitJsInteropRound)
        | Timed("type maps", TypeMapRound) | HasPendingInstantiations();

    /// <summary>Runs a module-level lowering step, adding its time to <see cref="LoweringStats.Steps"/> (csharpc -v).</summary>
    private bool Timed(string step, Func<bool> action)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return action(); }
        finally { Stats.AddStep(step, System.Diagnostics.Stopwatch.GetTimestamp() - start); }
    }

    private void Timed(string step, Action action) => Timed(step, () => { action(); return false; });

    private void DrainFunctionWorklists()
    {
        while (true)
        {
            if (_pendingNested.TryDequeue(out var nested))
                Guard(nested.Symbol, () => EmitNestedFunctionOrStub(nested.Function, nested.Symbol, nested.Subst));
            else if (_pendingInstantiations.TryDequeue(out var instance))
                Guard(instance, () => EmitMethod(instance));
            else break;
        }
    }

    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1";

    // CSHARPC_WHY_LOWERED=<substring>: for each lowered function whose name contains it, the chain of
    // functions whose lowering first referenced it (what keeps it in the binary).
    private static readonly string? s_whyLowered = Environment.GetEnvironmentVariable("CSHARPC_WHY_LOWERED");
    private readonly Dictionary<IMethodSymbol, (IMethodSymbol? Caller, string? How)> _loweredBy = new(SymbolEqualityComparer.Default);
    internal string? _whyContext;

    private void ReportWhyLowered()
    {
        if (s_whyLowered is null) return;
        foreach (var (method, _) in _loweredBy)
        {
            var name = method.ToDisplayString();
            if (!name.Contains(s_whyLowered, StringComparison.Ordinal)) continue;
            Console.Error.WriteLine($"why {name}:");
            var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            for (IMethodSymbol? m = method; m is not null && seen.Add(m) && _loweredBy.TryGetValue(m, out var by); m = by.Caller)
                Console.Error.WriteLine($"    <- {(by.How is null ? "" : "[" + by.How + "] ")}{by.Caller?.ToDisplayString() ?? "(root)"}");
        }
    }

    private void Guard(ISymbol symbol, Action action)
    {
        if (s_trace) Console.Error.WriteLine($"[csharpc] lowering {symbol.ToDisplayString()}");
        NoteGenericLowered(symbol);
        var outerCaller = _currentCaller;
        // The function being lowered, for the IL front-end's reachability (a type: its class initializer).
        _currentCaller = symbol switch { IMethodSymbol m => m, INamedTypeSymbol t => t.StaticConstructors.FirstOrDefault(), _ => null };
        try { action(); }
        catch (CompileError error)
        {
            if (s_trace) Console.Error.WriteLine(error.StackTrace);
            // Errors raised while mapping library types carry metadata locations; point at our symbol instead.
            Errors.Add(error.Location is not { IsInSource: true } && symbol.Locations.FirstOrDefault() is { IsInSource: true } loc
                ? new CompileError(error.Id, error.Message, loc) { IsTypeLoad = error.IsTypeLoad }
                : error);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A bug in csharpc: report it against the symbol being lowered instead of crashing.
            if (s_trace) Console.Error.WriteLine(e);
            Errors.Add(new CompileError("CSLLVM9999",
                $"internal compiler error while lowering '{symbol.ToDisplayString()}': {e.GetType().Name}: {e.Message} (set CSHARPC_TRACE=1 for details)",
                symbol.Locations.FirstOrDefault()));
        }
        finally { _currentCaller = outerCaller; }
    }

    private void CollectTypes(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol ns) CollectTypes(ns);
            // Corelib types are lowered on demand only (through GetFunction/GetLayout), never eagerly.
            else if (member is INamedTypeSymbol type && IsUserType(type) && type.Locations.Any(l => l.IsInSource) && !CoreLib.IsCoreLib(type))
            {
                if (type.IsImplicitlyDeclared && type.TypeKind != TypeKind.Class) continue;
                _userTypes.Add(type);
                CollectTypes(type);
            }
        }
    }

    // ======================================================================================
    // Functions
    // ======================================================================================

    private readonly Stack<IrBuilder> _builderPool = new();

    private readonly Stack<FunctionCodeGen.IlState> _ilStatePool = [];

    internal FunctionCodeGen.IlState RentIlState(Frontend.Il.IlMethodBody body, SyntaxNode syntax, SyntaxNode baseSyntax)
    {
        var state = _ilStatePool.Count > 0 ? _ilStatePool.Pop() : new FunctionCodeGen.IlState();
        state.Reset(body, syntax, baseSyntax);
        return state;
    }

    internal void ReturnIlState(FunctionCodeGen.IlState state)
    {
        state.Clear();
        _ilStatePool.Push(state);
    }

    internal IrBuilder RentBuilder() => _builderPool.Count > 0 ? _builderPool.Pop() : new IrBuilder(Llvm);

    internal void ReturnBuilder(IrBuilder builder)
    {
        builder.UnwindDest = default;
        builder.MayThrow = null;
        builder.UnwindHook = null;
        if (Debug is not null) Native.LLVMSetCurrentDebugLocation2(builder.Ref, default);
        _builderPool.Push(builder);
    }

    private void DisposeBuilderPool()
    {
        while (_builderPool.Count > 0) _builderPool.Pop().Dispose();
    }

    private readonly Dictionary<IMethodSymbol, (IMethodSymbol Key, LoweredFunction Fn)> _functionsByRef = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<IMethodSymbol, bool?> FeatureSwitchCache = new(SymbolEqualityComparer.Default);

    private void OnFunctionReplaced(LLVMValueRef oldFn, LLVMValueRef newFn, bool updateInstantiatingStubs = true)
    {
        if (oldFn.IsNull || oldFn.Handle == newFn.Handle) return;
        UpdateClassInitBody(oldFn, newFn);
        if (_unboxingThunks.Remove(oldFn.Handle, out var thunk)) _unboxingThunks[newFn.Handle] = thunk;
        if (_addressSignificantFunctions.Remove(oldFn.Handle)) _addressSignificantFunctions.Add(newFn.Handle);
        UpdateSharedDictionaryFunction(oldFn, newFn, updateInstantiatingStubs);
        UpdateDirectRecordFunction(oldFn, newFn);
    }

    private void ReplaceFunction(IMethodSymbol method, LoweredFunction replacement)
    {
        if (_functions.TryGetValue(method, out var previous) && previous.Fn.Handle != replacement.Fn.Handle)
            OnFunctionReplaced(previous.Fn, replacement.Fn);
        _functions[method] = replacement;
        ClearFunctionCaches();
    }

    private void ClearFunctionCaches()
    {
        _functionsByRef.Clear();
        _interfaceImplCache.Clear();
        _structInterfaceSlotCache.Clear();
    }

    public LoweredFunction GetFunction(IMethodSymbol method)
    {
        if (IsPInvoke(method)) return PInvokeStub(method);
        var trackSpec = _speculativeGenericMethods.Count > 0;
        if (IsNestedFunction(method))
        {
            TrackMethodSpeculation(method);
            if (!_slotReference) NoteReference(method, virtualCall: false);
            return GetNestedFunction(method, TypeSubstitution.Identity);
        }
        if (_functionsByRef.TryGetValue(method, out var fast))
        {
            if (trackSpec) TrackMethodSpeculation(fast.Key);
            if (!_slotReference) NoteReference(fast.Key, virtualCall: false);
            if (_deferredInstanceBodies.Count > 0) TriggerDeferredInstanceBody(fast.Key);
            return fast.Fn;
        }
        var original = method;
        method = CoreLib.Map(method);
        if (IsExtensionImplementation(method)) method = ExtensionMemberFor(method);
        // Generic code is keyed by the *constructed* symbol: one function per instantiation.
        var generic = TypeSubstitution.IsGenericContext(method);
        if (!generic) method = method.OriginalDefinition;
        if (method.PartialDefinitionPart is { } partialDefinition) method = partialDefinition; // one function per partial member
        TrackMethodSpeculation(method);
        if (ReflectionDataAll) NoteReflectionDataAllMethod(method);
        if (!_slotReference && method.MethodKind != MethodKind.StaticConstructor && (!trackSpec || !_speculativeGenericMethods.Contains(method)))
            NoteNonSpeculativeTypeInstance(method.ContainingType);
        if (!_slotReference) NoteReference(method, virtualCall: false);
        if (_functions.TryGetValue(method, out var existing))
        {
            _functionsByRef[original] = (method, existing);
            if (_deferredInstanceBodies.Count > 0) TriggerDeferredInstanceBody(method);
            return existing;
        }
        if (generic && CheckGenericDepth(method))
        {
            var stubType = FunctionTypeOf(method);
            var stubFn = Module.AddFunction(Mangler.Method(method), stubType);
            Native.LLVMSetLinkage(stubFn, LLVMLinkage.Internal);
            EmitThrowingBody(stubFn, stubType,
                $"Could not load type '{method.OriginalDefinition}' (generic instantiations nested more than {MaxGenericDepth} levels deep).",
                "System.TypeLoadException");
            var stubLowered = new LoweredFunction(stubFn, stubType);
            _functions[method] = stubLowered;
            _functionsByRef[original] = (method, stubLowered);
            return stubLowered;
        }
        // --shared-generics (ADR 0026, step 3a): an instantiation compiled once as its canonical form is that form's function.
        if (generic && SharedGenerics && SharedGenericsInfo.ShareAs(method) is { } canonical && !SymbolEqualityComparer.Default.Equals(canonical, method))
        {
            NoteDynamicallyAccessedInstantiation(method); // (the exact instantiation's [DynamicallyAccessedMembers] arguments, as exact code notes them)
            // (step 4: a static or generic method's canonical body takes its dictionary as a hidden argument; the exact entry passes it.
            // A canonical form reached from another canonical body is that body's own function: the caller passes the dictionary.)
            LoweredFunction shared;
            if (SharedGenericsInfo.NeedsInstantiatingArgument(canonical) && !IsCanonDependentMethod(method))
            {
                shared = InstantiatingStub(method, canonical);
            }
            else
            {
                var outerCaller = _currentCaller;
                _currentCaller = method;
                try { shared = GetFunction(canonical); }
                finally { _currentCaller = outerCaller; }
            }
            _functions[method] = shared;
            _functionsByRef[original] = (method, shared);
            return shared;
        }
        // (step 4: a static or generic method over the markers is lowered only as its canonical form, whose dictionary layout its callers
        // fill; any other spelling of it would read a dictionary nobody fills)
        if (generic && NeedsInstantiatingArgument(method)
            && (SharedGenericsInfo.TryCanonicalize(method) is not { } canonicalSelf || !SymbolEqualityComparer.Default.Equals(canonicalSelf, method)))
            throw new CompileError("CSLLVM0004", $"internal error: '{method}' is shared code named over markers that is not its canonical form", null);
        // (a canonical body, reached through an instantiation or called from another canonical body, reads its class's dictionary)
        if (generic && SharedGenerics && method.ContainingType is { } owner && IsCanonDependent(owner) && !NeedsInstantiatingArgument(method))
            _classesWithSharedCode.Add(owner.OriginalDefinition);
        if (method is { MethodKind: MethodKind.PropertyGet, ContainingType.IsAnonymousType: true })
        {
            var anonGet = AnonymousGetter(method);
            _functions[method] = anonGet;
            _functionsByRef[original] = (method, anonGet);
            return anonGet;
        }
        if (method is { MethodKind: MethodKind.Constructor, ContainingType.IsAnonymousType: true })
        {
            var anonCtor = AnonymousConstructor(method);
            _functions[method] = anonCtor;
            _functionsByRef[original] = (method, anonCtor);
            return anonCtor;
        }
        if (generic && TypeSubstitution.IsOpen(method))
            throw CompileError.Unsupported($"open generic instantiation '{method}'", method);
        if (generic) { CheckGenericDepth(method); NoteDynamicallyAccessedInstantiation(method); }
        if (s_whyLowered is not null) _loweredBy[method] = (_currentCaller, _whyContext ?? (_slotReference ? "slot" : null));

        var lowered = DeclareMethodFunction(method);
        // Generic instantiations, corelib and IL methods are lowered on demand, when first referenced.
        if ((generic || CoreLib.IsCoreLib(method) || IsIlMethod(method)
                || (method.ContainingType.TypeKind == TypeKind.Delegate && method.Name == "Invoke"))
            && IsUserMethod(method) && !method.IsAbstract && !IsExternal(method))
        {
            _pendingInstantiations.Enqueue(method);
            if (!IsIlMethod(method) && method.ContainingType.TypeKind != TypeKind.Delegate) PrefetchCfg(method);
        }
        _functions[method] = lowered;
        _functionsByRef[original] = (method, lowered);
        if (!_hasMakeGenericMethod && method.Name == "MakeGenericMethod"
            && method.ContainingType is { Name: "RuntimeMethodInfoImpl" or "MethodInfoImpl" }
            && CoreLib.IsCoreLib(method))
            _hasMakeGenericMethod = true;
        return lowered;
    }

    private LoweredFunction DeclareMethodFunction(IMethodSymbol method)
    {
        var type = FunctionTypeOf(method);
        var fn = Module.AddFunction(Mangler.Method(method), type);
        // Closed-world, whole-program compilation (like NativeAOT): everything but main is internal,
        // which lets LLVM's IPO passes inline, specialize and delete freely.
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2); // C# code may throw: keep async unwind tables (ADR 0005)
        // [MethodImpl(NoOptimization)] (e.g. FixedTimeEquals, ZeroMemory) must not be optimized or
        // inlined into optimizing callers; LLVM's verifier requires noinline and forbids optsize/minsize with optnone.
        var noOptimization = (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.NoOptimization) != 0;
        var aggressiveInline = (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.AggressiveInlining) != 0;
        if (noOptimization)
        {
            Llvm.AddFunctionAttribute(fn, "noinline");
            Llvm.AddFunctionAttribute(fn, "optnone");
        }
        // [MethodImpl(NoInlining)] keeps cold paths (growth, throw helpers) out of hot callers: LLVM
        // otherwise inlines every internal function with a single call site, however big.
        else if ((method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.NoInlining) != 0)
            Llvm.AddFunctionAttribute(fn, "noinline");
        // [MethodImpl(AggressiveInlining)]: inlined wherever it is called, as NativeAOT does (the framework marks its small hot helpers so;
        // LLVM's cost model alone leaves Random.Next's argument check and the like as calls). LLVM still refuses recursive or
        // otherwise uninlinable bodies.
        else if (aggressiveInline)
            Llvm.AddFunctionAttribute(fn, "alwaysinline");
        if (noOptimization)
        {
            if (IsColdMethod(method)) Llvm.AddFunctionAttribute(fn, "cold");
        }
        else if (IsColdMethod(method))
            MarkColdForSize(fn, allowInline: aggressiveInline);
        else if (CoreLib.IsCoreLib(method) && OptimizeForSize(method.ContainingType))
        {
            Llvm.AddFunctionAttribute(fn, "optsize");
            Llvm.AddFunctionAttribute(fn, "minsize");
        }
        MarkIfCoroutine(method, fn);
        if (GcConcurrent || GcNursery) NoteRefStructRootParameters(method, fn);
        return new LoweredFunction(fn, type);
    }

    /// <summary>A user source `extern` method with no implementation anywhere (no [DllImport], [UnsafeAccessor] or InternalCall).</summary>
    private bool IsBodylessExtern(IMethodSymbol method) =>
        !CoreLib.IsCoreLib(method) && !IsIlMethod(method) && !IsPInvoke(method)
        && (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.InternalCall) == 0
        && !method.GetAttributes().Any(a => a.AttributeClass?.Name is "UnsafeAccessorAttribute" or "WasmImportLinkageAttribute");

    /// <summary>
    /// No body to lower: `extern` (P/Invoke) or runtime-implemented. Roslyn's metadata symbols report
    /// [MethodImpl(InternalCall)] methods (the corelib's CoreIntrinsics, ADR 0015) as not extern.
    /// </summary>
    internal static bool IsExternal(IMethodSymbol method) =>
        method.IsExtern || ((method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.InternalCall) != 0 && CoreLib.IsCoreLib(method));

    private readonly Dictionary<INamedTypeSymbol, bool> _optimizeForSize = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, bool> _isExceptionType = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, bool> _isColdMethod = new(SymbolEqualityComparer.Default);

    /// <summary>Marks a cold function for code size and keeps it out of hot callers and cross-partition imports.</summary>
    internal void MarkColdForSize(LLVMValueRef fn, bool allowInline = false)
    {
        Llvm.AddFunctionAttribute(fn, "cold");
        Llvm.AddFunctionAttribute(fn, "optsize");
        Llvm.AddFunctionAttribute(fn, "minsize");
        if (!allowInline) Llvm.AddFunctionAttribute(fn, "noinline");
    }

    /// <summary>
    /// Methods that run only on startup or error paths: static constructors (.cctor), finalizers,
    /// System.SR resource getters, System.Exception subclass members, exception factories (returning
    /// an Exception subclass), ThrowHelper classes, and [DoesNotReturn] throw helpers.
    /// </summary>
    private bool IsColdMethod(IMethodSymbol method)
    {
        var def = method.OriginalDefinition;
        if (_isColdMethod.TryGetValue(def, out var cached)) return cached;
        if (method.MethodKind is MethodKind.StaticConstructor or MethodKind.Destructor) return _isColdMethod[def] = true;
        var owner = method.ContainingType;
        if (owner is { Name: "SR", ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            return _isColdMethod[def] = true;
        if (owner is { Name: "ThrowHelper" or "ThrowHelpers" or "LibraryThrowHelper" }) return _isColdMethod[def] = true;
        if (IsExceptionType(owner)) return _isColdMethod[def] = true;
        if (def.IsStatic && def.MethodKind == MethodKind.Ordinary && !def.ReturnsVoid
            && def.ReturnType is INamedTypeSymbol ret && IsExceptionType(ret))
            return _isColdMethod[def] = true;
        foreach (var attr in def.GetAttributes())
            if (attr.AttributeClass is { Name: "DoesNotReturnAttribute", ContainingNamespace: { Name: "CodeAnalysis" } })
                return _isColdMethod[def] = true;
        return _isColdMethod[def] = false;
    }

    private bool IsExceptionType(INamedTypeSymbol? type)
    {
        if (type is null) return false;
        var def = type.OriginalDefinition;
        if (_isExceptionType.TryGetValue(def, out var cached)) return cached;
        var result = def is { Name: "Exception", ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            || IsExceptionType(def.BaseType);
        return _isExceptionType[def] = result;
    }

    /// <summary>A corelib type (or one nested in it) marked [OptimizeForSize] (corelib/Core.cs).</summary>
    private bool OptimizeForSize(INamedTypeSymbol? type)
    {
        if (type is null) return false;
        type = type.OriginalDefinition;
        if (_optimizeForSize.TryGetValue(type, out var known)) return known;
        return _optimizeForSize[type] = type.GetAttributes().Any(a => a.AttributeClass?.Name == "OptimizeForSizeAttribute")
            || OptimizeForSize(type.ContainingType);
    }

    /// <summary>
    /// Code like `void M() => new C<C<T>>().M()` or `F<T>() => F<List<T>>()` is legal C#, and .NET
    /// instantiates lazily, as deep as execution goes. Ahead-of-time compilation would instantiate
    /// forever (and exhaust memory), so a nesting cutoff turns it into an explicit diagnostic.
    /// </summary>
    private const int MaxGenericDepth = 16;
    private readonly Dictionary<ITypeSymbol, int> _genericDepth = new(SymbolEqualityComparer.Default);

    private bool ExceedsGenericDepth(IMethodSymbol method)
    {
        var depth = 0;
        foreach (var arg in method.TypeArguments)
        {
            var argDepth = GenericDepth(arg);
            if (argDepth > depth) depth = argDepth;
        }
        if (method.ContainingType is { } owner)
        {
            var ownerDepth = GenericDepth(owner) - 1;
            if (ownerDepth > depth) depth = ownerDepth;
        }
        return depth > MaxGenericDepth;
    }

    private bool CheckGenericDepth(IMethodSymbol method)
    {
        if (!ExceedsGenericDepth(method)) return false;
        if (IlcMode) return true;
        throw CompileError.Unsupported(
            $"generic instantiations nested more than {MaxGenericDepth} levels deep (recursive generic expansion in '{method.OriginalDefinition}')",
            method.OriginalDefinition);
    }

    private int GenericDepth(ITypeSymbol type)
    {
        if (_genericDepth.TryGetValue(type, out var cached)) return cached;
        int depth;
        switch (type)
        {
            case IArrayTypeSymbol a:
                depth = 1 + GenericDepth(a.ElementType);
                break;
            case IPointerTypeSymbol p:
                depth = 1 + GenericDepth(p.PointedAtType);
                break;
            case INamedTypeSymbol n:
                var inner = 0;
                foreach (var arg in n.TypeArguments)
                {
                    var argDepth = GenericDepth(arg);
                    if (argDepth > inner) inner = argDepth;
                }
                if (n.ContainingType is { } outer)
                {
                    var outerDepth = GenericDepth(outer) - 1;
                    if (outerDepth > inner) inner = outerDepth;
                }
                depth = 1 + inner;
                break;
            default:
                depth = 1;
                break;
        }
        return _genericDepth[type] = depth;
    }

    /// <summary>
    /// Lambdas and local functions get one copy per substitution of their enclosing generic code
    /// (plus their own type arguments for generic local functions), keyed by (symbol, substitution).
    /// </summary>
    public LoweredFunction GetNestedFunction(IMethodSymbol method, TypeSubstitution subst)
    {
        var definition = method.OriginalDefinition;
        if (!_nestedFunctions.TryGetValue(definition, out var bySubst)) _nestedFunctions[definition] = bySubst = [];
        if (bySubst.TryGetValue(subst.Key, out var existing)) return existing;
        var type = FunctionTypeOf(definition, subst);
        var name = Mangler.Method(method);
        if (method.MethodKind == MethodKind.AnonymousFunction) name += "$lambda" + _lambdaCounter++;
        if (!subst.IsIdentity) name += "I" + subst.Key + "E";
        var fn = Module.AddFunction(name, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2); // lambdas / local functions may throw (ADR 0005)
        MarkIfCoroutine(method, fn);
        if (GcConcurrent || GcNursery) NoteRefStructRootParameters(definition, fn, subst);
        return bySubst[subst.Key] = new LoweredFunction(fn, type);
    }

    /// <summary>
    /// Whether the lowered function takes `this`. Non-static local functions report IsStatic=false
    /// but have no receiver (capturing ones get an environment from closure conversion instead).
    /// </summary>
    public static bool HasThis(IMethodSymbol method) => !method.IsStatic && !IsNestedFunction(method) && !IsExtensionMember(method);

    /// <summary>C# 14 `extension(T x) { ... }` members: lowered as static functions of their receiver.</summary>
    public static bool IsExtensionMember(IMethodSymbol method) => method.ContainingType?.TypeKind == TypeKind.Extension;

    private Dictionary<IMethodSymbol, IMethodSymbol>? _extensionImplementations;

    /// <summary>Implementation method -> extension block member, for every user extension member.</summary>
    private Dictionary<IMethodSymbol, IMethodSymbol> ExtensionImplementations
    {
        get
        {
            if (_extensionImplementations is { } existing) return existing;
            var map = new Dictionary<IMethodSymbol, IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var member in _userTypes.Where(t => t.TypeKind == TypeKind.Extension).SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()))
                if (member.AssociatedExtensionImplementation is { } implementation) map[implementation.OriginalDefinition] = member;
            return _extensionImplementations = map;
        }
    }

    private bool IsExtensionImplementation(IMethodSymbol method) =>
        method.IsStatic && method.IsImplicitlyDeclared && ExtensionImplementations.ContainsKey(method.OriginalDefinition);

    /// <summary>
    /// A call to an extension member in its static form (`E.WordCount(s)`) binds to Roslyn's synthesized
    /// implementation method, which has no body of its own: call the member's lowering instead. Its
    /// signature is the same (receiver first). Generic extension blocks take the implementation's
    /// leading type arguments, the member's own type parameters the rest.
    /// </summary>
    private IMethodSymbol ExtensionMemberFor(IMethodSymbol implementation)
    {
        var member = ExtensionImplementations[implementation.OriginalDefinition];
        if (implementation.TypeArguments.IsEmpty || SymbolEqualityComparer.Default.Equals(implementation, implementation.OriginalDefinition))
            return member;
        var block = member.ContainingType;
        var blockArity = block.TypeParameters.Length;
        if (blockArity > 0)
        {
            var constructed = block.Construct([.. implementation.TypeArguments.Take(blockArity)]);
            member = constructed.GetMembers(member.Name).OfType<IMethodSymbol>()
                .First(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, member));
        }
        return member.IsGenericMethod ? member.Construct([.. implementation.TypeArguments.Skip(blockArity)]) : member;
    }

#pragma warning disable RSEXPERIMENTAL006 // the union syntax is a preview API
    private static readonly Microsoft.CodeAnalysis.CSharp.SyntaxKind UnionDeclarationKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind.UnionDeclaration;
#pragma warning restore RSEXPERIMENTAL006

    /// <summary>
    /// A C# 15 union type: a `union` declaration (lowered by Roslyn to a struct with a constructor per case
    /// type and an `object? Value` property) or a struct/class marked [System.Runtime.CompilerServices.Union].
    /// </summary>
    internal static bool IsUnionType(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } named
        && (named.OriginalDefinition.DeclaringSyntaxReferences.Any(r => r.GetSyntax().IsKind(UnionDeclarationKind))
            || named.OriginalDefinition.GetAttributes().Any(a => a.AttributeClass is { Name: "UnionAttribute" } c && c.ToDisplayString() == "System.Runtime.CompilerServices.UnionAttribute"));

    /// <summary>Is <paramref name="method"/> a member Roslyn synthesizes for a `union` declaration (no syntax body)?</summary>
    internal static bool IsSynthesizedUnionMember(IMethodSymbol method) =>
        method.IsImplicitlyDeclared && method.ContainingType.OriginalDefinition.DeclaringSyntaxReferences.Any(r => r.GetSyntax().IsKind(UnionDeclarationKind));

    /// <summary>
    /// A union member the compiler uses for patterns (`Value`, `HasValue`, `TryGetValue`): on the nested
    /// IUnionMembers provider interface when the union has one (its implementation on the union is what runs),
    /// otherwise on the union type itself.
    /// </summary>
    internal static IEnumerable<ISymbol> UnionMembers(INamedTypeSymbol union, string name)
    {
        var provider = union.GetTypeMembers("IUnionMembers").FirstOrDefault(i => i.TypeKind == TypeKind.Interface
            && union.AllInterfaces.Contains(i, SymbolEqualityComparer.Default));
        if (provider is null) return union.GetMembers(name);
        return ((IEnumerable<INamedTypeSymbol>)[provider, .. provider.AllInterfaces]).SelectMany(i => i.GetMembers(name))
            .Select(m => union.FindImplementationForInterfaceMember(m) ?? m);
    }

    // Lambdas and local functions declared in an extension member have the extension type as their
    // containing type too, but reach the receiver through their closure environment.
    public static bool HasExtensionReceiver(IMethodSymbol method) => IsExtensionMember(method) && !method.IsStatic && !IsNestedFunction(method);

    /// <summary>
    /// env (nested functions) or this (instance) + parameters (by-ref as ptr) -> return; constructors
    /// return void. <paramref name="subst"/> maps type parameters when the signature mentions them.
    /// </summary>
    public LLVMTypeRef FunctionTypeOf(IMethodSymbol method, TypeSubstitution? subst = null, bool includeInstantiating = true)
    {
        subst ??= TypeSubstitution.Identity;
        List<LLVMTypeRef> parameters = [];
        // (shared code, ADR 0026 step 4: a canonical static or generic method takes its generic dictionary as a hidden last argument)
        var instantiating = includeInstantiating && NeedsInstantiatingArgument(method);
        if (IsNestedFunction(method)) parameters.Add(Llvm.Ptr); // closure environment (may be null)
        else if (HasThis(method)) parameters.Add(Llvm.Ptr);
        else if (HasExtensionReceiver(method) && method.ContainingType.ExtensionParameter is { } receiver)
            parameters.Add(receiver.RefKind == RefKind.None ? Types.Value(subst.Apply(receiver.Type)) : Llvm.Ptr);
        foreach (var p in method.Parameters)
            parameters.Add(p.RefKind == RefKind.None ? Types.Value(subst.Apply(p.Type)) : Llvm.Ptr);
        if (instantiating || method.MethodKind == MethodKind.StaticConstructor) parameters.Add(Llvm.Ptr);
        var returnType = method.MethodKind == MethodKind.Constructor ? Llvm.Void
            : method.RefKind != RefKind.None ? Llvm.Ptr // `ref T M()` returns the address
            : Types.Value(subst.Apply(method.ReturnType));
        return Llvm.FunctionType(returnType, [.. parameters]);
    }

    /// <summary>Declares (once) an external function implemented by the C runtime (csrt).</summary>
    private bool _arrayGetValueUsed;

    private void NoteArrayGetValueUsed()
    {
        if (_arrayGetValueUsed) return;
        _arrayGetValueUsed = true;
        foreach (var tagged in _taggedArrays) NoteStructBoxed(tagged.ElementType);
    }

    public LoweredFunction Runtime(string name, LLVMTypeRef ret, params LLVMTypeRef[] parameters)
    {
        if (name is "csrt_array_get_value" or "csrt_array_set_value") NoteArrayGetValueUsed();
        var type = Llvm.FunctionType(ret, parameters);
        if (_runtime.TryGetValue(name, out var existing))
        {
            if (existing.Type.Handle != type.Handle)
                throw new CompileError("CSLLVM0004", $"internal error: runtime helper '{name}' redeclared with mismatched signature", null);
            return existing;
        }
        var fn = Module.GetOrDeclare(name, type);
        if (name.StartsWith("csrt_throw", StringComparison.Ordinal) || name is "csrt_rethrow" or "csrt_propagate")
        {
            Llvm.AddFunctionAttribute(fn, "noreturn");
            Llvm.AddFunctionAttribute(fn, "cold");
        }
        // Array covariance slow paths and unsupported-method stubs.
        if (name is "csrt_array_store_check" or "csrt_array_exact_check" or "csrt_unsupported_method") Llvm.AddFunctionAttribute(fn, "cold");
        if (!RuntimeMayThrow(name))
        {
            Llvm.AddFunctionAttribute(fn, "nounwind");
            _noThrow.Add(fn.Handle);
        }
        // C ABI: bool/uint8_t/uint16_t arguments must be zero-extended by the caller (clang's
        // callees rely on it). Without `zeroext`, an i1 produced by `trunc` can carry garbage bits.
        for (var i = 0; i < parameters.Length; i++)
            if (parameters[i].IsInteger && parameters[i].IntWidth < 32 && !name.StartsWith("llvm.", StringComparison.Ordinal))
                Llvm.AddParameterAttribute(fn, (uint)i, "zeroext"); // (LLVM intrinsics have their own attributes, e.g. immarg)
        // Allocation returns fresh memory nothing else points to (non-moving GC), which lets LLVM
        // forward stores into new objects — e.g. devirtualize and inline a just-created delegate.
        if (name is "csrt_alloc" or "csrt_new_array") Llvm.AddReturnAttribute(fn, "noalias");
        if (name.StartsWith("csrt_", StringComparison.Ordinal)) Optimizations.AnnotateRuntimeDeclaration(Llvm, fn, ret, parameters);
        return _runtime[name] = new LoweredFunction(fn, type);
    }

    internal List<IMethodSymbol>? _getObjectDataOverrides;

    internal void GuardUnsupportedBuiltinSlots(ITypeSymbol builtinType, INamedTypeSymbol itf, LLVMValueRef slots)
    {
        if (builtinType is IArrayTypeSymbol || (!slots.IsNull && Native.LLVMIsNull(slots) == 0)) return;
        var slotCount = InterfaceSlots(itf).Count;
        if (slotCount > 64)
            throw CompileError.Unsupported(
                $"builtin type '{builtinType}' registered for interface '{itf}' with {slotCount} slots (exceeds csrt's 64-slot unsupported fallback table)",
                itf);
    }

    private readonly HashSet<nint> _noThrow = [];

    private int _ehTryCounter;
    /// <summary>Numbers the try statements with frame records (FunctionCodeGen.Filters.cs) for their symbol names.</summary>
    internal int NextEhTryId() => _ehTryCounter++;

    /// <summary>
    /// Can a runtime helper raise a managed exception (directly, or through a virtual call back into
    /// C# code)? Conservative: every csrt_* function may, except this allowlist of helpers that
    /// provably don't. LLVM intrinsics and libm never do. (Only matters inside try regions, where a
    /// may-throw call becomes an `invoke`.)
    /// </summary>
    private static bool RuntimeMayThrow(string name) =>
        name.StartsWith("csrt_", StringComparison.Ordinal)
        && !(s_noThrowRuntime.Contains(name)
             || name.StartsWith("csrt_console_write_", StringComparison.Ordinal)
             || name.StartsWith("csrt_gc_", StringComparison.Ordinal));

    private static readonly HashSet<string> s_noThrowRuntime =
    [
        "csrt_init", "csrt_shutdown", "csrt_get_args", "csrt_begin_catch", "csrt_personality",
        "csrt_isinst_class", "csrt_string_equals", "csrt_string_is_null_or_empty",
        "csrt_console_newline", "csrt_console_flush", "csrt_object_to_string_default", "csrt_object_equals_default",
        "csrt_object_get_hash_code_default", "csrt_exception_init", "csrt_environment_tick_count64",
        "csrt_environment_exit", "csrt_trace_frame", "csrt_trace_init",
        "csrt_exception_default_stack_trace",
        "csrt_exception_capture_trace", "csrt_trace_finally", "csrt_trace_new_stack", "csrt_trace_preset", "csrt_trace_append_library",
        "csrt_eh_push", "csrt_eh_enter", "csrt_eh_pop", "csrt_eh_selected", "csrt_x86_cpuid", "csrt_x86_isa", "csrt_arm64_isa",
        "csrt_type_from_mt", "csrt_type_is_mt", "csrt_type_has_handle",
        "csrt_use_system_resource_keys_init",
    ];

    /// <summary>False for callees known not to unwind (LLVM intrinsics, libm, most of csrt): no invoke needed.</summary>
    public bool MayThrow(LLVMValueRef callee) => !_noThrow.Contains(callee.Handle);

    private Func<LLVMValueRef, bool>? _mayThrowDelegate;
    internal Func<LLVMValueRef, bool> MayThrowDelegate => _mayThrowDelegate ??= MayThrow;

    /// <summary>Declares an LLVM intrinsic or libm function, e.g. "llvm.sqrt.f64" or "pow".</summary>
    public LoweredFunction Intrinsic(string name, LLVMTypeRef ret, params LLVMTypeRef[] parameters) =>
        Runtime(name, ret, parameters);

    /// <summary>Where lowering time goes (printed by `csharpc -v`).</summary>
    public sealed class LoweringStats
    {
        public int IlMethods, SourceMethods, CoreLibMethods;
        public int CfgBuilt, CfgRequests, CfgThreads = 1;
        public long IlTicks, IlDecodeTicks, SourceTicks, CoreLibTicks, CfgTicks, CfgWaitTicks;
        /// <summary>Module-level steps (tables, dispatchers, metadata, reachability), in first-run order.</summary>
        public readonly List<(string Name, long Ticks)> Steps = [];

        /// <summary>Times a part of a step (counted inside it, listed after it as "step/part"); disposed to add the elapsed time.</summary>
        internal Part Time(string name) => new(this, name);

        internal readonly struct Part(LoweringStats stats, string name) : IDisposable
        {
            private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
            public void Dispose() => stats.AddStep(name, System.Diagnostics.Stopwatch.GetTimestamp() - _start);
        }

        internal void AddStep(string name, long ticks)
        {
            var i = Steps.FindIndex(s => s.Name == name);
            if (i < 0) Steps.Add((name, ticks));
            else Steps[i] = (name, Steps[i].Ticks + ticks);
        }

        public override string ToString() =>
            $"IL {IlMethods} methods {Ms(IlTicks)} ms (decode {Ms(IlDecodeTicks)} ms), source {SourceMethods} methods {Ms(SourceTicks)} ms, corelib {CoreLibMethods} methods {Ms(CoreLibTicks)} ms\n"
            + $"             Roslyn CFGs: {CfgRequests} requested, {CfgBuilt} built in {Ms(CfgTicks)} ms on {CfgThreads} thread(s), lowering waited {Ms(CfgWaitTicks)} ms"
            + (Steps.Count == 0 ? "" : "\n             steps (ms, including what they lower): "
                + string.Join(", ", Steps.Where(s => Ms(s.Ticks) != "0").Select(s => $"{s.Name} {Ms(s.Ticks)}")));
        private static string Ms(long ticks) => (ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
    }

    public LoweringStats Stats { get; } = new();

    private void EmitMethod(IMethodSymbol method)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        NoteLowered(method);
        NoteDynamicDependencies(method);
        NoteMethodAttributeDataflow(method);
        NoteReflectionUse(method);
        var corelib = CoreLib.IsCoreLib(method);
        var il = !corelib && Il.OwnerOf(method) is not null;
        try { EmitMethodCore(method); }
        // A method of the program that can't be compiled becomes a stub; it is an error only if the program
        // can reach it (ReportIlFailures), as for IL methods: docs samples carry code their Main never runs.
        catch (CompileError error) when (!il && !corelib && IsProgramSourceMethod(method) && _functions.ContainsKey(method))
        {
            SourceMethodFailed(method, error);
        }
        // --allow-unsupported: any other method with a function (the corelib's, an instantiation's) throws instead.
        catch (CompileError error) when (IlcMode && error.IsTypeLoad && _functions.ContainsKey(method))
        {
            var old = _functions[method];
            ReplaceFunction(method, new LoweredFunction(ThrowingStub(old, ScrubCanonicalMarkers(error.Message), "System.TypeLoadException"), old.Type));
        }
        catch (CompileError error) when (AllowUnsupported && _functions.ContainsKey(method))
        {
            ConvertFailedMethod(method, error);
        }
        finally
        {
            var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            if (il) { Stats.IlMethods++; Stats.IlTicks += elapsed; }
            else if (corelib) { Stats.CoreLibMethods++; Stats.CoreLibTicks += elapsed; }
            else { Stats.SourceMethods++; Stats.SourceTicks += elapsed; }
        }
    }

    private void EmitMethodCore(IMethodSymbol method)
    {
        if (method.IsExtern && IsBodylessExtern(method))
        {
            new FunctionCodeGen(this, null, GetFunction(method)).EmitBodylessExternStub();
            return;
        }
        if (method.IsAbstract || method.IsExtern) return;
        if (!TypeSubstitution.IsOpen(method) && !(method.IsGenericMethod && method.IsDefinition)
            && TryGetSubstitutedMethodStub(method, out var substVal, out var hasStubVal))
        {
            new FunctionCodeGen(this, method, GetFunction(method)).EmitConstantStub(substVal, hasStubVal);
            return;
        }
        if (Il.OwnerOf(method) is { } ilAssembly)
        {
            EmitIlMethod(ilAssembly, method);
            return;
        }
        if (method.ContainingType.TypeKind == TypeKind.Delegate && method.Name == "Invoke")
        {
            new FunctionCodeGen(this, method, GetFunction(method)).EmitDelegateInvokeThunk();
            return;
        }
        if (method.IsPartialDefinition && method.PartialImplementationPart is null)
        {
            // Unimplemented partial void method: Roslyn drops the calls; give it an empty body anyway.
            if (!method.ReturnsVoid) return;
            var stub = GetFunction(method);
            using var sb = new IrBuilder(Llvm);
            sb.PositionAtEnd(sb.AppendBlock(stub.Fn, "entry"));
            sb.RetVoid();
            return;
        }
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor
            or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.UserDefinedOperator or MethodKind.Conversion
            or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.ExplicitInterfaceImplementation or MethodKind.Destructor))
            return;
        // Field-like events have synthesized accessors; `+=`/`-=` update the backing field inline, so a
        // function is only lowered when something references it (interface slots, virtual calls).
        if (method.MethodKind is MethodKind.EventAdd or MethodKind.EventRemove && method.IsImplicitlyDeclared)
        {
            if (!method.ContainingType.IsGenericType || !TypeSubstitution.IsOpen(method.ContainingType))
                new FunctionCodeGen(this, method, GetFunction(method)).EmitFieldLikeEventAccessor();
            return;
        }
        if (method.MethodKind == MethodKind.Constructor && method.ContainingType.IsStatic) return;
        // A generic type's static constructor runs from each instantiation's class initializer
        // (ModuleCodeGen.StaticInit.cs), lowered there under that instantiation's substitution.
        if (method.MethodKind == MethodKind.StaticConstructor && TypeSubstitution.IsOpen(method.ContainingType)) return;
        // Static field initializers run from __csharpc_static_init; only explicit cctors get a function.
        if (method.MethodKind == MethodKind.StaticConstructor && method.IsImplicitlyDeclared) return;

        // Extension blocks: Roslyn also synthesizes static "implementation" methods (sharing the member's
        // syntax); we lower the extension members themselves instead.
        if (IsExtensionImplementation(method)) return;

        // `union` declarations: Roslyn synthesizes a constructor per case type, the parameterless one and
        // the Value property, none of them with syntax.
        if (IsSynthesizedUnionMember(method))
        {
            var unionGen = new FunctionCodeGen(this, method, GetFunction(method));
            if (method.MethodKind == MethodKind.Constructor && method.Parameters.Length == 1) unionGen.EmitUnionConstructor();
            else if (method.MethodKind == MethodKind.Constructor) unionGen.EmitImplicitConstructor([], zeroThis: true);
            else if (method.AssociatedSymbol is IPropertySymbol) unionGen.EmitAutoPropertyAccessor();
            else throw CompileError.Unsupported($"union member '{method}'", method);
            return;
        }

        // Records: members the compiler synthesizes have no syntax; generate their bodies.
        if (method.ContainingType.IsRecord && method.IsImplicitlyDeclared
            && !(method.MethodKind == MethodKind.Constructor && method.Parameters.Length != 1))
        {
            var recordGen = new FunctionCodeGen(this, method, GetFunction(method));
            if (method.AssociatedSymbol is IPropertySymbol { Name: not "EqualityContract" }) recordGen.EmitAutoPropertyAccessor();
            else recordGen.EmitRecordMember();
            return;
        }
        var definition = method.OriginalDefinition;
        var syntax = (definition.PartialImplementationPart ?? definition).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        var fn = GetFunction(method);
        var gen = new FunctionCodeGen(this, method, fn);

        List<ControlFlowGraph> prologue = [];
        if (method.MethodKind == MethodKind.Constructor)
        {
            if (syntax is TypeDeclarationSyntax { ParameterList: not null } typeDecl && !method.IsImplicitlyDeclared)
            {
                // Primary constructor: captured-parameter fields, field initializers, then base(...).
                // Roslyn exposes the base call as a ConstructorBodyOperation on the type declaration.
                var body = CfgFor(typeDecl);
                if (body is not null) Dump(method, body);
                gen.EmitPrimaryConstructor([.. InitializerGraphs(method.ContainingType, isStatic: false)], body);
                return;
            }
            // C# runs field initializers before the base constructor call, except when chaining to this(...).
            var chainsToThis = syntax is ConstructorDeclarationSyntax { Initializer.ThisOrBaseKeyword.Text: "this" };
            // A struct's implicit parameterless constructor means default(S): no initializers run.
            var structDefault = method.IsImplicitlyDeclared && method.ContainingType.IsValueType;
            if (!chainsToThis && !structDefault) prologue.AddRange(InitializerGraphs(method.ContainingType, isStatic: false));
        }

        switch (syntax)
        {
            case AccessorDeclarationSyntax { Body: null, ExpressionBody: null }:
                gen.EmitAutoPropertyAccessor(); // `{ get; set; }`
                break;
            case MethodDeclarationSyntax or ConstructorDeclarationSyntax or DestructorDeclarationSyntax or AccessorDeclarationSyntax
                or ArrowExpressionClauseSyntax or CompilationUnitSyntax or OperatorDeclarationSyntax
                or ConversionOperatorDeclarationSyntax:
                var cfg = CfgFor(syntax)
                    ?? throw CompileError.Unsupported("method without a body", method);
                Dump(method, cfg);
                gen.Emit(prologue, cfg);
                break;
            case null or ClassDeclarationSyntax or StructDeclarationSyntax when method.MethodKind == MethodKind.Constructor:
                gen.EmitImplicitConstructor(prologue, zeroThis: method.ContainingType.IsValueType); // compiler-generated
                break;
            default:
                throw CompileError.Unsupported($"method body of kind {syntax?.GetType().Name ?? "null"}", method);
        }
    }

    /// <summary>Lambdas and local functions use the closure calling convention: env first.</summary>
    public static bool IsNestedFunction(IMethodSymbol method) =>
        method.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction;

    /// <summary>Queues the nested functions of a just-lowered body, instantiated with its substitution.</summary>
    internal void EnqueueNested(ClosureFunction function, TypeSubstitution subst)
    {
        foreach (var child in function.Children)
        {
            if (child.Symbol!.IsGenericMethod) continue; // generic local functions: instantiated on use
            if (child.IsExpressionTree) continue; // data: lowered to factory calls where it is converted
            RequestNested(child, child.Symbol, subst);
        }
    }

    /// <summary>Ensures (function, substitution) gets lowered; used directly for generic local functions.</summary>
    internal void RequestNested(ClosureFunction function, IMethodSymbol symbol, TypeSubstitution subst)
    {
        TrackMethodSpeculation(symbol);
        if (_enqueuedNested.Add((function, subst.Key))) _pendingNested.Enqueue((function, symbol, subst));
    }

    private void EmitNestedFunction(ClosureFunction function, IMethodSymbol symbol, TypeSubstitution subst)
    {
        NoteDynamicDependencies(symbol);
        NoteMethodAttributeDataflow(symbol);
        Dump(symbol, function.Cfg);
        new FunctionCodeGen(this, symbol, GetNestedFunction(symbol, subst), function, subst).Emit([], function.Cfg);
    }

    /// <summary>
    /// Adapts a static method to the delegate convention fn(target, args...): the thunk ignores target.
    /// </summary>
    private sealed class LibraryDelegateKeyComparer : IEqualityComparer<(IMethodSymbol Method, bool IsVirtual, ITypeSymbol? ConstrainedTo)>
    {
        public static readonly LibraryDelegateKeyComparer Instance = new();
        public bool Equals((IMethodSymbol Method, bool IsVirtual, ITypeSymbol? ConstrainedTo) x, (IMethodSymbol Method, bool IsVirtual, ITypeSymbol? ConstrainedTo) y) =>
            x.IsVirtual == y.IsVirtual && SymbolEqualityComparer.Default.Equals(x.Method, y.Method) && SymbolEqualityComparer.Default.Equals(x.ConstrainedTo, y.ConstrainedTo);
        public int GetHashCode((IMethodSymbol Method, bool IsVirtual, ITypeSymbol? ConstrainedTo) obj) =>
            HashCode.Combine(obj.IsVirtual, SymbolEqualityComparer.Default.GetHashCode(obj.Method), obj.ConstrainedTo is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(obj.ConstrainedTo));
    }

    private readonly Dictionary<(IMethodSymbol Method, bool IsVirtual, ITypeSymbol? ConstrainedTo), LLVMValueRef> _libraryDelegateThunks = new(LibraryDelegateKeyComparer.Instance);

    /// <summary>A delegate entry point (ptr target, args...) for a library method (FunctionCodeGen.EmitLibraryDelegateThunk).</summary>
    public LLVMValueRef LibraryDelegateThunk(IMethodSymbol method, bool isVirtual, SyntaxNode syntax, ITypeSymbol? constrainedTo = null)
    {
        if (IsCanonDependentMethod(method) || (constrainedTo is not null && IsCanonDependent(constrainedTo)))
            throw new CompileError("CSLLVM0004", $"internal error: library delegate thunk requested for canonical method '{method}'", null);
        var key = (method, isVirtual, constrainedTo);
        if (_libraryDelegateThunks.TryGetValue(key, out var existing)) return existing;
        var constraintSuffix = constrainedTo is not null ? "$c_" + Mangler.Type(constrainedTo) : "";
        List<LLVMTypeRef> parameters = [Llvm.Ptr];
        foreach (var p in method.Parameters) parameters.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var returnType = method.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(method.ReturnType);
        var type = Llvm.FunctionType(returnType, [.. parameters]);
        var thunk = Module.AddFunction(Mangler.Method(method) + constraintSuffix + (isVirtual ? "$vdelegate" : "$delegate"), type);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        try
        {
            new FunctionCodeGen(this, null, new LoweredFunction(thunk, type)).EmitLibraryDelegateThunk(method, isVirtual, syntax, constrainedTo);
            return _libraryDelegateThunks[key] = thunk;
        }
        catch
        {
            Native.LLVMDeleteFunction(thunk);
            throw;
        }
    }

    /// <summary>A static method group's cached delegate (null until first converted): a GC root in the data segment.</summary>
    public LLVMValueRef DelegateCache(string key)
    {
        if (_globals.TryGetValue("dcache:" + key, out var existing)) return existing;
        var global = Module.AddGlobal("csrt.dcache." + key, Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
        return _globals["dcache:" + key] = global;
    }

    public LLVMValueRef StaticThunk(IMethodSymbol method)
    {
        if (IsCanonDependentMethod(method))
            throw new CompileError("CSLLVM0004", $"internal error: static delegate thunk requested for canonical method '{method}'", null);
        var key = "thunk:" + Mangler.Method(method);
        if (_globals.TryGetValue(key, out var existing)) return existing;
        var target = GetFunction(method);
        List<LLVMTypeRef> parameters = [Llvm.Ptr];
        foreach (var p in method.Parameters) parameters.Add(p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr);
        var returnType = method.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(method.ReturnType);
        var type = Llvm.FunctionType(returnType, [.. parameters]);
        var thunk = Module.AddFunction(Mangler.Method(method) + "$thunk", type);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(thunk, "entry"));
        var args = Enumerable.Range(1, method.Parameters.Length).Select(i => thunk.Param((uint)i)).ToArray();
        var result = b.Call(target.Type, target.Fn, args);
        if (returnType.IsVoid) b.RetVoid(); else b.Ret(result);
        return _globals[key] = thunk;
    }

    /// <summary>Delegate objects get a per-type method table with System.Object's default vtable.</summary>
    public LLVMValueRef DelegateMethodTable(INamedTypeSymbol type)
    {
        if (IsCanonDependent(type)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        var name = Mangler.MetadataName(type); // includes generic arguments, e.g. System.Func`2[System.Int32,System.Int32]
        var key = "dmt:" + name;
        if (_globals.TryGetValue(key, out var g)) return MarkRuntimeHandle(g);
        // Delegates compare and hash by invocation list (runtime/delegates.c), as Delegate.Equals does.
        var (mtName, mtNameFlag) = MtNameField(name);
        var init = Llvm.ConstStruct(ExternalGlobal("csrt_Object_MT"), mtName, Llvm.ConstInt(Llvm.I32, (long)(4 * Types.PointerSize)), Llvm.ConstUInt(Llvm.I32, 1024u /* CSRT_MT_DELEGATE */ | mtNameFlag),
            LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0),
            LlvmContext.ConstArray(Llvm.Ptr, Runtime("csrt_object_to_string_default", Llvm.Ptr, Llvm.Ptr).Fn,
                Runtime("csrt_delegate_equals", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn, Runtime("csrt_delegate_get_hash_code", Llvm.I32, Llvm.Ptr).Fn));
        g = Module.AddGlobal("csrt.dmt." + name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        RegisterTypeMethodTable(g, type);
        _delegateTypes.Add(type);
        if (!_delegateTypesByDefinition.TryGetValue(type.OriginalDefinition, out var family))
            _delegateTypesByDefinition[type.OriginalDefinition] = family = [];
        family.Add(type);
        return _globals[key] = g;
    }

    private readonly HashSet<INamedTypeSymbol> _testedVariantDelegateDefs = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Marks a variant delegate definition as reachable by runtime variance checks (shared-generic casts,
    /// covariant delegate arrays, or nested variance), so <c>EmitNativeMain</c> registers variance descriptors
    /// only for delegate families that are actually tested (avoiding pinning dead types from untested signatures).
    /// </summary>
    internal void NoteVariantDelegateTested(INamedTypeSymbol d)
    {
        if (d.TypeKind == TypeKind.Delegate && d.IsGenericType && !TypeSubstitution.IsOpen(d)
            && d.TypeArguments.Length <= 21
            && d.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None))
            _testedVariantDelegateDefs.Add(d.OriginalDefinition);
    }

    /// <summary>Field and auto-property initializers of a type, each as its own small CFG.</summary>
    private IEnumerable<ControlFlowGraph> InitializerGraphs(INamedTypeSymbol type, bool isStatic)
    {
        foreach (var member in type.GetMembers())
        {
            if (member.IsStatic != isStatic || member is IFieldSymbol { IsConst: true } || member.IsImplicitlyDeclared) continue;
            EqualsValueClauseSyntax? init = member switch
            {
                IFieldSymbol f => f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax v ? v.Initializer : null,
                IPropertySymbol p => p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax pd ? pd.Initializer : null,
                _ => null,
            };
            if (init is null) continue;
            if (CfgFor(init) is { } cfg) yield return cfg;
        }
    }

    private void Dump(IMethodSymbol method, ControlFlowGraph cfg)
    {
        if (CfgDump is null) return;
        CfgDump.WriteLine($"=== CFG {method.ToDisplayString()}  [{Mangler.Method(method)}]");
        foreach (var block in cfg.Blocks)
        {
            CfgDump.WriteLine($"  B{block.Ordinal} ({block.Kind}{(block.IsReachable ? "" : ", unreachable")})");
            foreach (var op in block.Operations)
                CfgDump.WriteLine($"      {op.Kind,-24} {OneLine(op.Syntax.ToString())}");
            if (block.BranchValue is { } bv)
                CfgDump.WriteLine($"    branch-value: {bv.Kind} {OneLine(bv.Syntax.ToString())}  [{block.ConditionKind}]");
            if (block.ConditionalSuccessor is { } cs)
                CfgDump.WriteLine($"    if {block.ConditionKind} -> B{cs.Destination?.Ordinal} ({cs.Semantics})");
            if (block.FallThroughSuccessor is { } fs)
                CfgDump.WriteLine($"    next -> {(fs.Destination is null ? "-" : "B" + fs.Destination.Ordinal)} ({fs.Semantics})");
        }
        static string OneLine(string s) => s.ReplaceLineEndings(" ") is var t && t.Length > 70 ? t[..67] + "..." : t;
    }

    // ======================================================================================
    // Classes: layout + method tables
    // ======================================================================================

    /// <summary>The introducing virtual declaration of a method, redirected to the corelib when it's a shadowed library member.</summary>
    public IMethodSymbol RootOf(IMethodSymbol method) => CoreLib.Map(ClassLayout.RootOf(method));

    /// <summary>Canonicalize a named type's identity so references carrying upstream-sliced public types unify with reference-pack types.</summary>
    private INamedTypeSymbol CanonicalLayoutType(INamedTypeSymbol type)
    {
        var normalized = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(type, Compilation));
        return CoreLib.TryMap(normalized) ?? normalized;
    }

    /// <summary>Read-only layout lookup for debug info so `-g` never triggers layout creation or reflection roots.</summary>
    internal ClassLayout? TryExistingLayout(INamedTypeSymbol type)
    {
        type = CanonicalLayoutType(type);
        if (!TypeSubstitution.IsGenericContext(type)) type = type.OriginalDefinition;
        return _layouts.TryGetValue(type, out var existing) ? existing : null;
    }

    public ClassLayout GetLayout(INamedTypeSymbol type)
    {
        type = CanonicalLayoutType(type);
        if (!TypeSubstitution.IsGenericContext(type)) type = type.OriginalDefinition;
        if (_layouts.TryGetValue(type, out var existing))
            return existing;
        if (!IsUserType(type))
            return IsLibraryException(type)
                ? GetLibraryExceptionLayout(type)
                : IsRuntimeCancellationSource(type)
                    ? GetCancellationSourceLayout(type)
                    : IsRuntimeTaskSource(type)
                        ? GetTaskSourceLayout(type)
                        : IsRuntimeWaitHandleBase(type)
                            ? GetWaitHandleLayout(type)
                            : throw CompileError.Unsupported($"instances of library class '{type}'", type);
        if (TypeSubstitution.IsOpen(type)) throw CompileError.Unsupported($"open generic type '{type}'", type);
        NoteDynamicallyAccessedInstantiation(type);
        return BuildOrForget(_layouts, type, BuildLayout);
    }

    private readonly Dictionary<ITypeSymbol, CompileError> _failedLayouts = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Layouts register themselves before they are complete (members may refer back to the type). If
    /// building one fails (e.g. a field of an unsupported library struct), the half-built layout (an
    /// opaque LLVM struct without a method table) must not stay cached: a derived class, a boxing site
    /// or the method table emitter would build invalid IR from it and crash LLVM. The failure is
    /// cached instead, so every later use reports the same diagnostic.
    /// </summary>
    private TLayout BuildOrForget<TLayout>(Dictionary<INamedTypeSymbol, TLayout> cache, INamedTypeSymbol type, Func<INamedTypeSymbol, TLayout> build)
    {
        if (_failedLayouts.TryGetValue(type, out var failed)) throw failed;
        try { return build(type); }
        catch (Exception e)
        {
            if (cache.Remove(type)) _layoutRemovals++; // (IndexImplementers rescans after one)
            if (e is CompileError error) _failedLayouts[type] = error;
            throw;
        }
    }

    /// <summary>Storage type of an instance field; unsupported field types are reported at the field (or its property).</summary>
    private LLVMTypeRef FieldStorage(IFieldSymbol field)
    {
        // A ref field (C# 11, only in ref structs) stores the address it refers to.
        if (field.RefKind != RefKind.None) return Llvm.Ptr;
        try { return Types.Storage(field.Type); }
        catch (CompileError e) when (e.Location is not { IsInSource: true }
                                     && (field.AssociatedSymbol ?? field).Locations.FirstOrDefault() is { IsInSource: true } at)
        {
            throw new CompileError(e.Id, e.Message, at) { IsTypeLoad = e.IsTypeLoad };
        }
    }

    private ClassLayout BuildLayout(INamedTypeSymbol type)
    {
        ClassLayout? baseLayout = null;
        if (type.BaseType is { SpecialType: not SpecialType.System_Object } declaredBase)
        {
            var baseType = CoreLib.TryMap(declaredBase) ?? declaredBase; // e.g. `class ByLength : Comparer<string>`
            if (!IsUserType(baseType) && !IsLibraryException(baseType) && !IsRuntimeCancellationSource(baseType) && !IsRuntimeTaskSource(baseType)
                && !IsRuntimeWaitHandleBase(baseType))
                throw CompileError.Unsupported($"deriving from library class '{baseType}'{CompileError.NotCompiledHint(baseType)}", type);
            baseLayout = GetLayout(baseType);
        }

        var structType = Llvm.NamedStruct("class." + Mangler.MetadataName(type));
        var layout = new ClassLayout { Type = type, InstanceType = structType, Base = baseLayout };
        RecordLayout(type, layout);
        NoteAnnotatedHierarchy(type);

        // Fields: header, then inherited fields (same indices as in the base), then our own.
        // Inherit the base's storage verbatim (including synthesized library bases like System.Exception),
        // so every inherited field/event keeps its index.
        var elements = layout.Elements;
        if (baseLayout is null) elements.Add(Llvm.Ptr);
        else
        {
            elements.AddRange(baseLayout.Elements);
            layout.Fields.AddRange(baseLayout.Fields);
            foreach (var (f, index) in baseLayout.FieldIndex) layout.FieldIndex[f] = index;
            foreach (var (e, index) in baseLayout.EventFieldIndex) layout.EventFieldIndex[e] = index;
            layout.SlotOrder.AddRange(baseLayout.SlotOrder);
        }
        var fields = InstanceFields(type).ToList();
        var ilOwner = Il.OwnerOf(type);
        var events = type.GetMembers().OfType<IEventSymbol>().Where(e => !e.IsStatic
            && (e.AddMethod is null or { IsImplicitlyDeclared: true } || ilOwner?.HasBackingField(e) == true)).ToList();
        var custom = CustomLayoutOf(type);
        if (custom is not null && TryBuildCustomClassLayout(layout, baseLayout, fields, events, custom))
        {
            // Populated by TryBuildCustomClassLayout (sets structType body).
        }
        else
        {
            foreach (var f in fields)
            {
                layout.FieldIndex[f] = (uint)elements.Count;
                layout.FieldIndex.TryAdd(f.OriginalDefinition, (uint)elements.Count); // tuple-name-insensitive lookups
                layout.Fields.Add(f);
                layout.SlotOrder.Add(f);
                elements.Add(FieldStorage(f));
            }
            foreach (var e in events)
            {
                layout.EventFieldIndex[e] = (uint)elements.Count;
                layout.SlotOrder.Add(e);
                elements.Add(Llvm.Ptr);
            }
            LlvmContext.SetBody(structType, [.. elements]);
        }
        layout.InstanceSize = Types.Target.SizeOf(structType);

        // VTable: inherit the base's slots, override in place, append new virtuals.
        if (baseLayout is not null)
        {
            layout.VTable.AddRange(baseLayout.VTable);
            foreach (var (root, slot) in baseLayout.SlotOf) layout.SlotOf[root] = slot;
            foreach (var (slot, fn) in baseLayout.RuntimeSlots) layout.RuntimeSlots[slot] = fn;
            foreach (var (definition, slot) in baseLayout.DictionarySlots) layout.DictionarySlots[definition] = slot;
        }
        else AddObjectSlots(layout);
        foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (!(m.IsVirtual || m.IsAbstract || m.IsOverride)) continue;
            if (m.IsGenericMethod) continue; // generic virtuals: closed-world type switch at call sites (GenericVirtualCall)
            var root = RootOf(m);
            if (m.IsOverride)
            {
                if (!layout.SlotOf.TryGetValue(root, out var slot))
                {
                    RejectWaitHandleOverride(m);
                    if (IsUndispatchedLibraryVirtual(root)) continue;
                    throw CompileError.Unsupported($"overriding library member '{root}'", m);
                }
                layout.VTable[slot] = m;
            }
            else
            {
                layout.SlotOf[m.OriginalDefinition] = layout.VTable.Count;
                layout.VTable.Add(m.IsAbstract ? null : m);
            }
        }
        // --shared-generics (ADR 0026, step 2c): a generic class whose canonical form is shared code gets its dictionary slot after the
        // virtuals it introduces; it stays null until step 2d emits the dictionaries.
        var shared = SharedGenerics && SharedGenericsInfo.IsSharedType(type);
        if (shared) AddDictionarySlot(layout, type);
        // A canonical form (List<__Canon0>) is a layout only: field offsets and vtable slots, which every instantiation it stands for
        // shares. It has no method table of its own, so no vtable to fill and no type name; shared code takes the exact tables from
        // the dictionary (ModuleCodeGen.SharedDictionaries.cs).
        if (IsCanonDependent(type))
        {
            layout.MethodTable = CanonMethodTable;
            return layout;
        }
        EmitMethodTable(layout);
        if (shared) RegisterSharedInstance(layout);
        return layout;
    }

    /// <summary>
    /// Library virtuals nothing in a .NET 11 program dispatches to, so an override needs no slot (it stays
    /// an ordinary method): Exception.GetObjectData was only called by BinaryFormatter, which .NET 9
    /// removed. Most exception classes in framework IL still override it.
    /// </summary>
    internal static bool IsUndispatchedLibraryVirtual(IMethodSymbol root) =>
        root is { Name: "GetObjectData", ContainingType: { Name: "Exception", ContainingNamespace.Name: "System" } };

    private void AddObjectSlots(ClassLayout layout)
    {
        layout.VTable.AddRange([null, null, null]);
        var obj = Compilation.GetSpecialType(SpecialType.System_Object);
        foreach (var m in obj.GetMembers().OfType<IMethodSymbol>())
        {
            switch (m.Name)
            {
                case "ToString" when m.Parameters.IsEmpty: layout.SlotOf[m] = ClassLayout.ToStringSlot; break;
                case "Equals" when m.Parameters.Length == 1 && m.IsVirtual: layout.SlotOf[m] = ClassLayout.EqualsSlot; break;
                case "GetHashCode" when m.Parameters.IsEmpty: layout.SlotOf[m] = ClassLayout.GetHashCodeSlot; break;
            }
        }
    }

    // ======================================================================================
    // Library exception classes (System.Exception & friends) — layouts shared with src/runtime/eh.c
    // ======================================================================================

    /// <summary>Exception types whose method tables csrt defines (src/runtime/eh.c, "csrt_MT_" + name).</summary>
    private static readonly HashSet<string> s_runtimeExceptionTypes =
    [
        "System.Exception", "System.SystemException", "System.ArgumentException", "System.ArgumentNullException",
        "System.ArgumentOutOfRangeException", "System.InvalidOperationException", "System.ObjectDisposedException",
        "System.NotSupportedException", "System.PlatformNotSupportedException", "System.NotImplementedException", "System.NullReferenceException",
        "System.IndexOutOfRangeException", "System.ArithmeticException", "System.DivideByZeroException",
        "System.OverflowException", "System.OutOfMemoryException", "System.InvalidCastException", "System.FormatException", "System.ArrayTypeMismatchException", "System.RankException",
        "System.Collections.Generic.KeyNotFoundException", "System.OperationCanceledException",
        "System.Threading.Tasks.TaskCanceledException", "System.AggregateException",
        "System.Threading.ThreadStateException", "System.Threading.SynchronizationLockException",
        "System.Threading.ThreadInterruptedException", "System.ApplicationException", "System.Threading.AbandonedMutexException",
        "System.Threading.SemaphoreFullException", "System.Threading.WaitHandleCannotBeOpenedException", "System.TypeLoadException", "System.DllNotFoundException", "System.EntryPointNotFoundException",
    ];

    public const int ExceptionMessageSlot = 3, ExceptionStackTraceSlot = 4;
    public const uint ExceptionInnerField = 2, ExceptionParamNameField = 3;

    public bool IsLibraryException(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named || IsUserType(named)) return false;
        for (var t = named; t is not null; t = t.BaseType)
            if (t.SpecialType == SpecialType.System_Object) return false;
            else if (t.MetadataName == "Exception" && t.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true }) return true;
        return false;
    }

    /// <summary>
    /// System.Exception and its library subclasses: { mt, message, inner, paramName }, vtable
    /// [ToString, Equals, GetHashCode, get_Message] implemented in csrt. Types csrt doesn't define
    /// (e.g. SwitchExpressionException) get a compiler-emitted method table chained to their base.
    /// </summary>
    private ClassLayout GetLibraryExceptionLayout(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        if (_layouts.TryGetValue(type, out var existing))
            return existing;
        var name = Mangler.MetadataName(type);
        var baseLayout = type.BaseType is { SpecialType: not SpecialType.System_Object } b ? GetLibraryExceptionLayout(b) : null;

        var structType = Llvm.NamedStruct("class." + name);
        // { mt, message, inner, paramName, actualValue, trace, inners, token, hresult, ehClause, ehFrame, data, remoteTrace } — csrt_Exception
        // in src/runtime/csrt.h.
        LlvmContext.SetBody(structType, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var layout = new ClassLayout { Type = type, InstanceType = structType, Base = baseLayout, IsLibrary = true };
        layout.Elements.AddRange([Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr]);
        layout.InstanceSize = Types.Target.SizeOf(structType);
        AddObjectSlots(layout);
        layout.VTable.Add(null);
        layout.VTable.Add(null);
        layout.RuntimeSlots[ClassLayout.ToStringSlot] = "csrt_exception_to_string";
        layout.RuntimeSlots[ClassLayout.EqualsSlot] = "csrt_object_equals_default";
        layout.RuntimeSlots[ClassLayout.GetHashCodeSlot] = "csrt_object_get_hash_code_default";
        layout.RuntimeSlots[ExceptionMessageSlot] = "csrt_exception_get_message";
        layout.RuntimeSlots[ExceptionStackTraceSlot] = "csrt_exception_default_stack_trace";
        var exception = Compilation.GetTypeByMetadataName("System.Exception")!;
        var getMessage = exception.GetMembers("Message").OfType<IPropertySymbol>().First().GetMethod!;
        layout.SlotOf[getMessage.OriginalDefinition] = ExceptionMessageSlot;
        var getStackTrace = exception.GetMembers("StackTrace").OfType<IPropertySymbol>().First().GetMethod!;
        layout.SlotOf[getStackTrace.OriginalDefinition] = ExceptionStackTraceSlot;
        RecordLayout(type, layout);

        if (s_runtimeExceptionTypes.Contains(name))
        {
            layout.MethodTable = ExternalGlobal("csrt_MT_" + name.Replace('.', '_'));
            _pendingKnownLayoutMts.Enqueue((layout.MethodTable, layout.Type));
            MarkRuntimeHandle(layout.MethodTable);
        }
        else
            EmitMethodTable(layout);
        return layout;
    }

    private LLVMValueRef RuntimeSlotFunction(string name) => name switch
    {
        "csrt_object_equals_default" => Runtime(name, Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn,
        "csrt_object_get_hash_code_default" => Runtime(name, Llvm.I32, Llvm.Ptr).Fn,
        "csrt_cts_dispose_virtual" => Runtime(name, Llvm.Void, Llvm.Ptr).Fn,
        "csrt_cts_dispose_bool" => Runtime(name, Llvm.Void, Llvm.Ptr, Llvm.I1).Fn,
        "csrt_wait_handle_dispose" => Runtime(name, Llvm.Void, Llvm.Ptr).Fn,
        "csrt_wait_handle_dispose_bool" => Runtime(name, Llvm.Void, Llvm.Ptr, Llvm.I1).Fn,
        _ => Runtime(name, Llvm.Ptr, Llvm.Ptr).Fn,
    };

    private void EmitMethodTable(ClassLayout layout)
    {
        if (layout.IsLibrary && !layout.MethodTable.IsNull) return; // defined by csrt
        var vtableType = LlvmContext.Array(Llvm.Ptr, (ulong)layout.VTable.Count);
        // Same prefix as TypeMapper.MethodTableHeader / csrt_MethodTable, followed by the vtable.
        layout.MethodTableType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32, vtableType);
        var global = Module.AddGlobal(Mangler.TypeSymbol(layout.Type, "MT"), layout.MethodTableType,
            constant: true, linkage: LLVMLinkage.Internal);
        layout.MethodTable = global; // set before initializing: methods may reference it
        _pendingKnownLayoutMts.Enqueue((global, layout.Type));
        if (layout.IsLibrary) MarkRuntimeHandle(global);
        _layoutByMethodTable[global.Handle] = layout;
        // The initializer (vtable and interface slots) is set by FinishMethodTables (ModuleCodeGen.VTables.cs).
        var table = new PendingMethodTable { Layout = layout, Global = global };
        EmitInterfaceMap(table);
        AddPendingMethodTable(table);
    }

    // ======================================================================================
    // Globals: static fields, string literals, runtime symbols
    // ======================================================================================

    public LLVMValueRef StaticField(IFieldSymbol field)
    {
        field = CoreLib.Map(field);
        CheckNotCanonical(field.ContainingType, "static field");
        if (!TypeSubstitution.IsGenericContext(field.ContainingType)) field = field.OriginalDefinition;
        if (_staticFields.TryGetValue(field, out var global)) return global;
        if (!IsUserType(field.ContainingType)) throw CompileError.Unsupported($"static field '{field}' of a library type", field);
        var type = Types.Storage(field.Type);
        var created = Module.AddGlobal(Mangler.StaticField(field), type, LlvmContext.Null(type), linkage: LLVMLinkage.Internal);
        // [ThreadStatic]: one copy per thread (the GC scans every thread's TLS block).
        var isThreadStatic = field.GetAttributes().Any(a => a.AttributeClass is { Name: "ThreadStaticAttribute", ContainingNamespace.Name: "System" });
        if (isThreadStatic)
        {
            Native.LLVMSetThreadLocal(created, 1);
            // ELF executables resolve [ThreadStatic] directly off TPIDR_EL0 / %fs without :tlsdesc: calls.
            if (!Hosting.NativeLib && !Types.Target.IsDarwin && !Types.Target.IsWindows && !Types.Target.IsWasm)
                Native.LLVMSetThreadLocalMode(created, LLVMThreadLocalMode.LocalExecTLSModel);
        }
        else
            Debug?.DeclareStaticField(created, field);
        return _staticFields[field] = created;
    }

    /// <summary>Method table for a stateless library class (e.g. EventArgs): uses its shadowed class layout when present,
    /// otherwise a non-delegate Object-derived table with Object's default virtual slots.</summary>
    public LLVMValueRef StatelessLibraryMethodTable(INamedTypeSymbol type)
    {
        var mapped = CoreLib.TryMap(type) ?? type;
        if (IsUserType(mapped))
        {
            var mt = GetLayout(mapped).MethodTable;
            NoteConstructed(mt);
            return mt;
        }
        var name = Mangler.MetadataName(type);
        var key = "libmt:" + name;
        if (_globals.TryGetValue(key, out var g)) return MarkRuntimeHandle(g);
        var (mtName, mtNameFlag) = MtNameField(name);
        var init = Llvm.ConstStruct(ExternalGlobal("csrt_Object_MT"), mtName, Llvm.ConstInt(Llvm.I32, 16),
            Llvm.ConstUInt(Llvm.I32, 8u /* CSRT_MT_NO_REFERENCES */ | mtNameFlag),
            LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0),
            LlvmContext.ConstArray(Llvm.Ptr, Runtime("csrt_object_to_string_default", Llvm.Ptr, Llvm.Ptr).Fn,
                Runtime("csrt_object_equals_default", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn,
                Runtime("csrt_object_get_hash_code_default", Llvm.I32, Llvm.Ptr).Fn));
        g = Module.AddGlobal("csrt.libmt." + name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        RegisterTypeMethodTable(g, type);
        return _globals[key] = g;
    }

    /// <summary>A statically allocated, immutable instance of a library class (e.g. EventArgs.Empty).</summary>
    public LLVMValueRef LibrarySingleton(INamedTypeSymbol type)
    {
        var key = "single:" + Mangler.MetadataName(type);
        if (_globals.TryGetValue(key, out var g)) return MarkRuntimeHandle(g);
        var init = Llvm.ConstStruct(StatelessLibraryMethodTable(type), Llvm.ConstInt(Llvm.I64, 0));
        return _globals[key] = Module.AddGlobal("csrt.singleton." + Mangler.MetadataName(type), Native.LLVMTypeOf(init), init,
            constant: true, linkage: LLVMLinkage.Private);
    }

    /// <summary>Delegate slot of a static field-like event.</summary>
    public LLVMValueRef StaticEventField(IEventSymbol e)
    {
        CheckNotCanonical(e.ContainingType, "static event");
        var name = Mangler.TypeSymbol(e.ContainingType, e.Name + "$event");
        if (_globals.TryGetValue(name, out var g)) return g;
        return _globals[name] = Module.AddGlobal(name, Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
    }

    /// <summary>Runtime globals referenced only by main's builtin-interface registrations and by type tests (TypeTestGlobal) so far.</summary>
    private readonly HashSet<string> _registrationOnlyGlobals = [];

    public LLVMValueRef ExternalGlobal(string name)
    {
        _registrationOnlyGlobals.Remove(name);
        if (_globals.TryGetValue(name, out var g)) return g;
        return _globals[name] = Module.AddGlobal(name, Llvm.I8, constant: true);
    }

    /// <summary>A runtime box method table named by a type test only (FunctionCodeGen.TypeTestMethodTable): not a use of the type.</summary>
    public LLVMValueRef TypeTestGlobal(string name)
    {
        if (_globals.TryGetValue(name, out var g)) return g;
        _registrationOnlyGlobals.Add(name);
        return _globals[name] = Module.AddGlobal(name, Llvm.I8, constant: true);
    }

    /// <summary>A NUL-terminated UTF-8 constant (for type names in method tables).</summary>
    private readonly Dictionary<nint, string> _cStringText = [];

    internal static string Fnv1a64Hex(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var ch in text)
        {
            hash = (hash ^ (byte)ch) * 1099511628211UL;
            hash = (hash ^ (byte)(ch >> 8)) * 1099511628211UL;
        }
        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    public LLVMValueRef CString(string text)
    {
        var key = "c:" + text;
        if (_globals.TryGetValue(key, out var g)) return MarkRuntimeHandle(g);
        var init = Llvm.ConstCString(text);
        g = Module.AddGlobal(".str.c." + Fnv1a64Hex(text), Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(g, 2);
        _cStringText[g.Handle] = text;
        return _globals[key] = g;
    }

    /// <summary>
    /// String literals become constant, statically-initialized System.String objects in .rodata:
    /// { ptr @csrt_String_MT, i32 len, [len x i16] } — no allocation or interning table at runtime.
    /// </summary>
    public LLVMValueRef StringLiteral(string value)
    {
        if (_strings.TryGetValue(value, out var g)) return g;
        // "" is the runtime's one empty string (csrt_string_empty, #492): the object every empty string the runtime makes is, as in .NET.
        if (value.Length == 0) return _strings[value] = ExternalGlobal("csrt_string_empty");
        // The char after the last one is 0, as in .NET (`fixed (char* p = s)` and native code reading wide strings rely on it);
        // padding often provides it for free, but not on every layout (wasm32's 4-byte header).
        var chars = value.Select(c => Llvm.ConstInt(Llvm.I16, c)).Append(Llvm.ConstInt(Llvm.I16, 0)).ToArray();
        var init = Llvm.ConstStruct(ExternalGlobal("csrt_String_MT"), Llvm.ConstInt(Llvm.I32, value.Length),
            LlvmContext.ConstArray(Llvm.I16, chars));
        g = Module.AddGlobal(".str." + Fnv1a64Hex(value), Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        Native.LLVMSetUnnamedAddress(g, 2);
        Native.LLVMSetAlignment(g, 8);
        return _strings[value] = g;
    }

    private readonly Dictionary<INamedTypeSymbol, LoweredFunction> _enumFormatters = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Enum.ToString(): a generated `switch` from value to name literal; undefined values fall back
    /// to the number, as in .NET. [Flags] combinations are not decomposed yet.
    /// </summary>
    private readonly Dictionary<INamedTypeSymbol, LoweredFunction> _enumNameLookups = new(SymbolEqualityComparer.Default);

    /// <summary>Enum.GetName: the declared name, or null for values that have no name.</summary>
    public LoweredFunction EnumNameOrNull(INamedTypeSymbol enumType) => EnumFormatter(enumType, nullIfUndefined: true);

    public LoweredFunction EnumFormatter(INamedTypeSymbol enumType) => EnumFormatter(enumType, nullIfUndefined: false);

    private LoweredFunction EnumFormatter(INamedTypeSymbol enumType, bool nullIfUndefined)
    {
        enumType = enumType.OriginalDefinition;
        var cache = nullIfUndefined ? _enumNameLookups : _enumFormatters;
        if (cache.TryGetValue(enumType, out var existing)) return existing;
        var isFlags = !nullIfUndefined && enumType.GetAttributes().Any(a => a.AttributeClass?.Name == "FlagsAttribute");
        var underlying = enumType.EnumUnderlyingType!;
        var valueType = Types.Value(underlying);
        var type = Llvm.FunctionType(Llvm.Ptr, valueType);
        var fn = Module.AddFunction(Mangler.TypeSymbol(enumType, nullIfUndefined ? "GetName" : "ToString"), type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        var lowered = cache[enumType] = new LoweredFunction(fn, type);

        using var b = new IrBuilder(Llvm);
        var entry = b.AppendBlock(fn, "entry");
        var fallback = b.AppendBlock(fn, "number");
        List<(LLVMValueRef, LLVMBasicBlockRef)> cases = [];
        HashSet<ulong> seen = [];
        var sorted = EnumMembers(enumType);
        foreach (var (raw, _) in sorted)
        {
            if (!seen.Add(raw)) continue;
            var memberName = EnumNameOf(sorted, raw, isFlags);
            var block = b.AppendBlock(fn, memberName);
            b.PositionAtEnd(block);
            b.Ret(StringLiteral(memberName));
            cases.Add((Llvm.ConstUInt(valueType, raw), block));
        }
        b.PositionAtEnd(entry);
        b.Switch(fn.Param(0), fallback, cases);
        b.PositionAtEnd(fallback);
        if (nullIfUndefined)
        {
            b.Ret(LlvmContext.Null(Llvm.Ptr));
            return lowered;
        }
        if (isFlags)
        {
            // Not an exact name: let the runtime decompose into flag names (or fall back to the number).
            var members = sorted;
            var valuesInit = LlvmContext.ConstArray(Llvm.I64, [.. members.Select(m => Llvm.ConstUInt(Llvm.I64, m.Raw))]);
            var namesInit = LlvmContext.ConstArray(Llvm.Ptr, [.. members.Select(m => StringLiteral(m.Name))]);
            var valuesTable = Module.AddGlobal(Mangler.TypeSymbol(enumType, "FlagValues"), Native.LLVMTypeOf(valuesInit), valuesInit, constant: true, linkage: LLVMLinkage.Internal);
            var namesTable = Module.AddGlobal(Mangler.TypeSymbol(enumType, "FlagNames"), Native.LLVMTypeOf(namesInit), namesInit, constant: true, linkage: LLVMLinkage.Internal);
            var signed = TypeMapper.IsSigned(underlying);
            var asU64 = valueType.IntWidth == 64 ? fn.Param(0) : b.Cast(LLVMOpcode.ZExt, fn.Param(0), Llvm.I64);
            var asI64 = valueType.IntWidth == 64 ? fn.Param(0) : b.Cast(signed ? LLVMOpcode.SExt : LLVMOpcode.ZExt, fn.Param(0), Llvm.I64);
            var flags = Runtime("csrt_enum_format_flags", Llvm.Ptr, Llvm.I64, Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I1, Llvm.I64);
            var decomposed = b.Call(flags.Type, flags.Fn, [asU64, valuesTable, namesTable, Llvm.ConstInt(Llvm.I32, members.Count),
                signed ? Llvm.True : Llvm.False, asI64]);
            b.Ret(signed ? CultureNegative(b, decomposed, asI64) : decomposed);
            return lowered;
        }
        // An undefined value: the number, a negative one with the current culture's negative sign (#182).
        if (TypeMapper.IsSigned(underlying))
        {
            b.Ret(CultureInt64ToString(b, valueType.IntWidth == 64 ? fn.Param(0) : b.Cast(LLVMOpcode.SExt, fn.Param(0), Llvm.I64)));
            return lowered;
        }
        var format = Runtime("csrt_string_from_u64", Llvm.Ptr, Llvm.I64);
        b.Ret(b.Call(format.Type, format.Fn, [valueType.IntWidth == 64 ? fn.Param(0) : b.Cast(LLVMOpcode.ZExt, fn.Param(0), Llvm.I64)]));
        return lowered;
    }

    // ======================================================================================
    // Program startup
    // ======================================================================================

    private LoweredFunction _staticInit;

    /// <summary>
    /// Runs, before Main, the static initializers whose timing is unobservable: referenced corelib
    /// types and user types whose initializers are all constants. Everything else is initialized
    /// lazily, with .NET's triggers (ModuleCodeGen.StaticInit.cs).
    /// </summary>
    private void EmitStaticInitializer()
    {
        var type = Llvm.FunctionType(Llvm.Void);
        var fn = Module.AddFunction("__csharpc_static_init", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        _staticInit = new LoweredFunction(fn, type);

        List<ControlFlowGraph> graphs = [];
        List<IMethodSymbol> cctors = [];
        // Corelib types are lowered on demand: initialize the (non-generic) ones whose static fields the
        // program actually references — first, since user initializers may depend on them.
        var referencedCoreLibTypes = _staticFields.Keys.Select(f => f.ContainingType.OriginalDefinition)
            .Where(t => CoreLib.IsCoreLib(t) && !TypeSubstitution.IsGenericContext(t) && !IsIlType(t)) // IL: lazily, by its .cctor
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList();
        foreach (var t in referencedCoreLibTypes)
        {
            graphs.AddRange(InitializerGraphs(t, isStatic: true));
            cctors.AddRange(t.StaticConstructors.Where(c => !c.IsImplicitlyDeclared));
        }
        foreach (var t in _userTypes.Where(t => t.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface))
        {
            // Generic types are initialized lazily per instantiation (ModuleCodeGen.StaticInit.cs).
            if (TypeSubstitution.IsGenericContext(t)) continue;
            if (IsEagerlyInitialized(t)) graphs.AddRange(InitializerGraphs(t, isStatic: true));
        }
        new FunctionCodeGen(this, null, _staticInit).EmitStaticInit(graphs, cctors);
    }

    /// <summary>True once any async method or iterator was lowered (the driver must run CoroSplit).</summary>
    public bool HasCoroutines { get; set; }

    /// <summary>
    /// C-ABI entry points the runtime uses to resume/destroy coroutine frames. The split resume and
    /// destroy functions are fastcc, so the runtime goes through llvm.coro.resume/destroy here.
    /// </summary>
    private void MarkIfCoroutine(IMethodSymbol method, LLVMValueRef fn)
    {
        if ((Coroutines.KindOf(method) == CoroutineKind.None || Coroutines.CanLowerSyncAsync(method, method.ReturnType))
            && !(Il.OwnerOf(method) is { } owner && FunctionCodeGen.IsRuntimeAsync(owner, method))) return;
        Llvm.AddFunctionAttribute(fn, "presplitcoroutine"); // async/iterator: split by CoroSplit
        EnsureCoroutineSupport();
    }

    private void EnsureCoroutineSupport()
    {
        if (HasCoroutines) return;
        HasCoroutines = true;
        foreach (var (name, intrinsic) in new[] { ("csrt_coro_resume", "llvm.coro.resume"), ("csrt_coro_destroy", "llvm.coro.destroy") })
        {
            var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
            // A P/Invoke (e.g. SynchronizationContext's DllImport of csrt_coro_resume) or Runtime() call
            // may have already declared this symbol before the first coroutine was lowered. Define the
            // canonical void(ptr) function under `name` and redirect any prior declaration so LLVM
            // does not rename the definition to `name.N` and leave async.c's weak abort() stub active.
            var existing = Module.GetFunction(name);
            LLVMValueRef fn;
            if (existing.IsNull)
                fn = Module.AddFunction(name, type);
            else if (Native.LLVMGlobalGetValueType(existing).Handle == type.Handle)
                fn = existing;
            else
            {
                existing.SetName("");
                fn = Module.AddFunction(name, type);
                Native.LLVMReplaceAllUsesWith(existing, fn);
                Native.LLVMDeleteFunction(existing);
                if (_runtime.ContainsKey(name)) _runtime[name] = new LoweredFunction(fn, type);
            }
            Native.LLVMSetLinkage(fn, LLVMLinkage.External);
            var target = Intrinsic(intrinsic, Llvm.Void, Llvm.Ptr);
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(fn, "entry"));
            // --gc-concurrent: a resumed frame is running until it suspends again (gc.c, csrt_gc_frame_enter).
            var tracked = GcConcurrent && intrinsic == "llvm.coro.resume";
            var preserveMost = tracked && UsePreserveMostForBarriers();
            if (tracked)
            {
                var enter = Runtime("csrt_gc_frame_enter", Llvm.Void, Llvm.Ptr);
                Llvm.AddFunctionAttribute(enter.Fn, "nounwind");
                if (preserveMost) Native.LLVMSetFunctionCallConv(enter.Fn, PreserveMostCallConv);
                var enterCall = b.Call(enter.Type, enter.Fn, [fn.Param(0)]);
                if (preserveMost) Native.LLVMSetInstructionCallConv(enterCall, PreserveMostCallConv);
            }
            b.Call(target.Type, target.Fn, [fn.Param(0)]);
            if (tracked)
            {
                var exit = Runtime("csrt_gc_frame_exit", Llvm.Void, Llvm.Ptr);
                Llvm.AddFunctionAttribute(exit.Fn, "nounwind");
                if (preserveMost) Native.LLVMSetFunctionCallConv(exit.Fn, PreserveMostCallConv);
                var exitCall = b.Call(exit.Type, exit.Fn, [fn.Param(0)]);
                if (preserveMost) Native.LLVMSetInstructionCallConv(exitCall, PreserveMostCallConv);
            }
            b.RetVoid();
        }
    }

    /// <summary>
    /// ptr clone(ptr args): re-invokes an iterator method with its saved arguments, for
    /// GetEnumerator() on an enumerable that has already been enumerated.
    /// </summary>
    public LLVMValueRef IteratorCloneThunk(IMethodSymbol method, LoweredFunction target, LLVMTypeRef argsType, int count)
    {
        var key = "clone:" + Native.LLVMGetValueName(target.Fn);
        if (_globals.TryGetValue(key, out var existing)) return existing;
        var type = Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr);
        var fn = Module.AddFunction(Mangler.Method(method) + "$clone", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var args = new LLVMValueRef[count];
        for (var i = 0; i < count; i++)
            args[i] = b.Load(Native.LLVMStructGetTypeAtIndex(argsType, (uint)i + 1), b.StructGep(argsType, fn.Param(0), (uint)i + 1));  // [0] is the header
        b.Ret(b.Call(target.Type, target.Fn, args));
        return _globals[key] = fn;
    }

    private readonly List<INamedTypeSymbol> _variantInterfaces = [];

    /// <summary>Called for every interface MT: variant generic instantiations get a runtime descriptor.</summary>
    internal void NoteInterfaceInstantiation(INamedTypeSymbol itf)
    {
        if (itf.IsGenericType && itf.OriginalDefinition.TypeParameters.Any(p => p.Variance != VarianceKind.None))
            _variantInterfaces.Add(itf);
    }

    /// <summary>Does the method's IL assign the argument (`starg`)? A by-ref argument then needs a slot holding its address.</summary>
    internal bool IlStoresArgument(IMethodSymbol method, IParameterSymbol parameter, Frontend.Il.IlMethodBody? decodedBody = null)
    {
        var index = parameter.Ordinal + (method.IsStatic ? 0 : 1);
        if (decodedBody is not null)
        {
            foreach (var ins in decodedBody.Instructions)
                if (ins.OpCode is System.Reflection.Metadata.ILOpCode.Starg_s or System.Reflection.Metadata.ILOpCode.Starg && ins.Int == index)
                    return true;
            return false;
        }
        if (Il.OwnerOf(method) is not { } owner || owner.Body(method) is not { } block) return false;
        return Frontend.Il.IlDecoder.Decode(block.GetILReader()).Any(i =>
            i.OpCode is System.Reflection.Metadata.ILOpCode.Starg_s or System.Reflection.Metadata.ILOpCode.Starg && i.Int == index);
    }

    /// <summary>Does any syntax in the method (incl. lambdas/local functions inside it) bind to the parameter?</summary>
    private bool ParameterIsReferenced(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (Il.OwnerOf(method) is { } owner)
        {
            // IL: any instruction naming the argument (the synthesized <Main> of an async Main passes it on).
            if (owner.Body(method) is not { } block) return true;
            var index = parameter.Ordinal + (method.IsStatic ? 0 : 1);
            return Frontend.Il.IlDecoder.Decode(block.GetILReader()).Any(i => i.OpCode switch
            {
                System.Reflection.Metadata.ILOpCode.Ldarg_0 => index == 0,
                System.Reflection.Metadata.ILOpCode.Ldarg_1 => index == 1,
                System.Reflection.Metadata.ILOpCode.Ldarg_2 => index == 2,
                System.Reflection.Metadata.ILOpCode.Ldarg_3 => index == 3,
                System.Reflection.Metadata.ILOpCode.Ldarg_s or System.Reflection.Metadata.ILOpCode.Ldarg or System.Reflection.Metadata.ILOpCode.Ldarga_s
                    or System.Reflection.Metadata.ILOpCode.Ldarga or System.Reflection.Metadata.ILOpCode.Starg_s or System.Reflection.Metadata.ILOpCode.Starg => i.Int == index,
                _ => false,
            });
        }
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            var root = reference.GetSyntax();
            var model = ModelFor(root.SyntaxTree);
            // Top-level statements: the declaring syntax is the compilation unit.
            foreach (var id in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>())
                if (id.Identifier.ValueText == parameter.Name
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, parameter))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// The runtime's initialization and the process entry point. A program is its <c>main</c>: the initialization, then Main.
    /// When a host can enter elsewhere (ModuleCodeGen.NativeHosting.cs) the initialization is its own function, run once from
    /// whichever entry comes first; a library has no <c>main</c>.
    /// </summary>
    private void EmitNativeMain(IMethodSymbol? entryPoint, ISymbol anchor)
    {
        var separate = SeparateRuntimeInit;
        var main = separate
            ? Module.AddFunction("csharpc.runtime.init.body", Llvm.FunctionType(Llvm.Void, Llvm.I32, Llvm.Ptr))
            : Module.AddFunction("main", Llvm.FunctionType(Llvm.I32, Llvm.I32, Llvm.Ptr));
        if (separate) Native.LLVMSetLinkage(main, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(main, "entry"));
        // -g: an artificial subprogram, so code inlined into main (at -O2, usually Main itself) keeps line info.
        Debug?.BeginSynthetic(main, separate ? "csharpc.runtime.init" : "main", anchor)?.SetLocation(b, 0, 0);

        // A library's host, or the host whose main calls __managed__Main, owns the process (and its stdio).
        var init = Runtime(Hosting.NativeLib || Hosting.SplitInit ? "csrt_init_hosted" : "csrt_init", Llvm.Void, Llvm.I32, Llvm.Ptr);
        b.Call(init.Type, init.Fn, [main.Param(0), main.Param(1)]);
        if (UsesSystemResourceKeys)
        {
            var resKeysInit = Runtime("csrt_use_system_resource_keys_init", Llvm.Void);
            b.Call(resKeysInit.Type, resKeysInit.Fn, []);
        }
        var registerMtNamesType = Llvm.FunctionType(Llvm.Void);
        _mtNameRegister = Module.AddFunction("csharpc.register.mtnames", registerMtNamesType);
        Native.LLVMSetLinkage(_mtNameRegister, LLVMLinkage.Internal);
        using (var mb = new IrBuilder(Llvm))
        {
            mb.PositionAtEnd(mb.AppendBlock(_mtNameRegister, "entry"));
            if (_threadAllocTrackingEnabled && !_threadAllocTrackingEmitted)
            {
                _threadAllocTrackingEmitted = true;
                var enable = Runtime("csrt_gc_enable_thread_alloc_tracking", Llvm.Void);
                mb.Call(enable.Type, enable.Fn, []);
            }
            mb.RetVoid();
        }
        b.Call(registerMtNamesType, _mtNameRegister, []);
        if (StackTraces is not null)
        {
            // csrt_TraceTables (src/runtime/eh.c); filled in once codegen has seen every call site.
            var tablesType = Llvm.Struct(Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr);
            _traceTables = Module.AddGlobal("csharpc.trace.tables", tablesType, LlvmContext.Null(tablesType), constant: true, linkage: LLVMLinkage.Internal);
            var register = Runtime("csrt_trace_init", Llvm.Void, Llvm.Ptr);
            b.Call(register.Type, register.Fn, [_traceTables]);
        }
        // Builtin types implementing the program's interfaces (string, boxed primitives; arrays carry
        // exact interface maps in their per-element-type method tables instead):
        // Roslyn's conversion classification decides, so variance (string[] as IEnumerable<object>) is covered.
        SpecialType[] primitives = [SpecialType.System_Int32, SpecialType.System_Int64, SpecialType.System_Double, SpecialType.System_Boolean,
            SpecialType.System_Char, SpecialType.System_Single, SpecialType.System_Int16, SpecialType.System_UInt16, SpecialType.System_UInt32,
            SpecialType.System_UInt64, SpecialType.System_Byte, SpecialType.System_SByte];
        // Method tables are declared only for a builtin that implements one of the program's interfaces:
        // a declared boxed table counts as used for the Type metadata (ModuleCodeGen.TypeInfo.cs), and its
        // vtable would link that primitive's formatting code.
        // Registering doesn't box anything either: it doesn't count as a reference that triggers the
        // corelib's runtime exports for that type (ModuleCodeGen.RuntimeExports.cs).
        var builtins = new List<(ITypeSymbol Type, string MT)> { (Compilation.GetSpecialType(SpecialType.System_String), "csrt_String_MT") };
        // A Task is a runtime object with one method table (docs/10-async.md): it implements IAsyncResult, whose slots
        // are corelib/Tasks/TaskState.cs (IDisposable is the method table's flag, not a registration).
        var taskType = Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        if (taskType is not null) builtins.Add((taskType, "csrt_Task_MT"));
        foreach (var sp in primitives) builtins.Add((Compilation.GetSpecialType(sp), $"csrt_Boxed_{Compilation.GetSpecialType(sp).MetadataName}_MT"));
        // decimal, DateTime, TimeSpan, Int128/UInt128, and IntPtr/UIntPtr boxes are runtime method tables too (decimal.c, datetime.c, int128.c), registered
        // only once the program boxes one (EmitDeferredBclBoxRegistrations): most programs never do, and a
        // registration per interface they use is code in main.
        ITypeSymbol?[] bclBoxes = [Compilation.GetSpecialType(SpecialType.System_Decimal), Compilation.GetSpecialType(SpecialType.System_DateTime),
            Compilation.GetTypeByMetadataName("System.TimeSpan"), Compilation.GetTypeByMetadataName("System.Int128"), Compilation.GetTypeByMetadataName("System.UInt128"),
            Compilation.GetSpecialType(SpecialType.System_IntPtr), Compilation.GetSpecialType(SpecialType.System_UIntPtr)];
        var registerBcl = Module.AddFunction("csharpc.register.bclboxes", Llvm.FunctionType(Llvm.Void));
        Native.LLVMSetLinkage(registerBcl, LLVMLinkage.Internal);
        using (var rb = new IrBuilder(Llvm)) { rb.PositionAtEnd(rb.AppendBlock(registerBcl, "entry")); rb.RetVoid(); }
        _bclBoxRegister = registerBcl;
        foreach (var itf in _interfaceTables.Keys.ToList())
            foreach (var t in bclBoxes)
                if (t is not null && Compilation.ClassifyCommonConversion(t, itf) is { Exists: true, IsImplicit: true, IsUserDefined: false })
                    _bclBoxRegistrations.Add((t, $"csrt_Boxed_{t.MetadataName}_MT", itf));
        b.Call(Llvm.FunctionType(Llvm.Void), registerBcl, []);
        foreach (var itf in _interfaceTables.Keys.ToList())
            foreach (var (builtinType, mtName) in builtins)
            {
                var conversion = Compilation.ClassifyCommonConversion(builtinType, itf);
                if (!conversion.Exists || !conversion.IsImplicit || conversion.IsUserDefined) continue;
                var isTask = mtName == "csrt_Task_MT";
                if (isTask && itf.ToDisplayString() != "System.IAsyncResult") continue;
                // Registering doesn't box anything: it mustn't count as a reference for the runtime exports.
                if (!_globals.ContainsKey(mtName)) _registrationOnlyGlobals.Add(mtName);
                var mt = _globals.TryGetValue(mtName, out var existing) ? existing : _globals[mtName] = Module.AddGlobal(mtName, Llvm.I8, constant: true);
                if (builtinType is IArrayTypeSymbol { Rank: 1 }) RequestArrayInterface(itf);
                else if (builtinType.SpecialType == SpecialType.System_String) RequestStringInterface(itf);
                var registerBuiltin = Runtime("csrt_register_builtin_interface", Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
                var slots = isTask ? BuiltinSlotTable(itf, "csrt.tasktbl.IAsyncResult", LLVMLinkage.Private, TaskAsyncResultMember)
                    : builtinType.SpecialType != SpecialType.System_String && builtinType is not IArrayTypeSymbol
                    ? DeferredPrimitiveInterfaceSlots(builtinType, itf, mtName) : LlvmContext.Null(Llvm.Ptr);
                GuardUnsupportedBuiltinSlots(builtinType, itf, slots);
                _externalInterfaceReceivers.Add(InterfaceMethodTable(itf).Handle);
                b.Call(registerBuiltin.Type, registerBuiltin.Fn, [mt, InterfaceMethodTable(itf), slots]);
            }

        // Generic variance descriptors (see csrt.c). Collecting them here ensures type-argument MTs
        // exist before EmitMetadataRound; FinishMethodTables emits the flat batch tables once all
        // variant interfaces/delegates reach their fixed point.
        FinishVariantInterfaces();
        // On Windows ARM64, LLVM 20 libunwind's _Unwind_ForcedUnwind skips finally blocks because
        // getInfoFromSEH only fills handler data for x86-64. An explicit catch-all in the entry frame
        // forces NT's two-pass SEH dispatch to run filters and finally blocks before reporting.
        var unhandledPad = separate ? default : BeginWindowsArm64UnhandledGuard(b, main);
        b.Call(_staticInit.Type, _staticInit.Fn, []);
        EmitDefaultEventSources(b);

        // [ModuleInitializer] methods run when the module loads, before Main (Roslyn calls them from the
        // module's static constructor in source order: syntax tree order, then position).
        var treeOrder = Compilation.SyntaxTrees.Select((tree, index) => (tree, index)).ToDictionary(p => p.tree, p => p.index);
        var moduleInitializers = _userTypes
            .SelectMany(t => t.GetMembers().OfType<IMethodSymbol>())
            .Where(m => m.MethodKind == MethodKind.Ordinary && m.IsStatic && m.GetAttributes().Any(a =>
                a.AttributeClass is { Name: "ModuleInitializerAttribute" } c && c.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices"))
            .Select(m => (method: m, location: m.Locations.FirstOrDefault()))
            .OrderBy(p => p.location?.SourceTree is { } tree && treeOrder.TryGetValue(tree, out var index) ? index : int.MaxValue)
            .ThenBy(p => p.location?.SourceSpan.Start ?? 0)
            .Select(p => p.method)
            .Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
            .ToList();
        // Every assembly's module constructor runs at startup, referenced assemblies first and the program last, as NativeAOT
        // runs them (ModuleCodeGen.ModuleInitializers.cs): the IL assemblies', the source projects' in the same order, and an IL
        // program's own.
        EmitModuleConstructors(b, OrderSourceModuleInitializers(moduleInitializers));

        if (separate)
        {
            b.RetVoid();
            EmitRuntimeInitGuard(main);
            EmitAggregateEntries();
            if (entryPoint is null) return;
            // The program's main (or __managed__Main, which a host's main calls): the (guarded) initialization, then Main.
            var name = Hosting.SplitInit ? ManagedMainSymbol : "main";
            if (!Module.GetFunction(name).IsNull)
                throw new CompileError("CSLLVM0011", $"the program defines '{name}' itself, which csharpc's entry point is named", entryPoint.Locations.FirstOrDefault());
            var processMain = Module.AddFunction(name, Llvm.FunctionType(Llvm.I32, Llvm.I32, Llvm.Ptr));
            b.PositionAtEnd(b.AppendBlock(processMain, "entry"));
            Debug?.BeginSynthetic(processMain, name, entryPoint)?.SetLocation(b, 0, 0);
            var processUnhandledPad = BeginWindowsArm64UnhandledGuard(b, processMain);
            b.Call(_runtimeInit.Type, _runtimeInit.Fn, [processMain.Param(0), processMain.Param(1)]);
            if (Hosting.SplitInit)
            {
                // An export may have initialized the runtime first: Main's arguments are still these (NativeAOT's).
                var setArgs = Runtime("csrt_set_args", Llvm.Void, Llvm.I32, Llvm.Ptr);
                b.Call(setArgs.Type, setArgs.Fn, [processMain.Param(0), processMain.Param(1)]);
                _hostEntrySymbols.Add(ManagedMainSymbol);
            }
            EmitMainCall(b, entryPoint, hostedShutdown: Hosting.SplitInit);
            EndWindowsArm64UnhandledGuard(b, processUnhandledPad);
            return;
        }
        EmitMainCall(b, entryPoint!, hostedShutdown: false);
        EndWindowsArm64UnhandledGuard(b, unhandledPad);
    }

    private LLVMBasicBlockRef BeginWindowsArm64UnhandledGuard(IrBuilder b, LLVMValueRef fn)
    {
        if (!Types.Target.IsWindows || !Types.Target.IsAArch64 || Module.GetFunction("csrt_personality").IsNull)
            return default;
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        Native.LLVMSetPersonalityFn(fn, Runtime("csrt_personality", Llvm.I32).Fn);
        var pad = b.AppendBlock(fn, "unhandled.lpad");
        b.UnwindDest = pad;
        return pad;
    }

    private void EndWindowsArm64UnhandledGuard(IrBuilder b, LLVMBasicBlockRef pad)
    {
        if (pad.IsNull) return;
        EmitNativeExceptionFencePad(b, pad, default);
    }

    private bool IsStartupHookSupported =>
        RuntimeConfig.LastOrDefault(kv => kv.Key == "System.StartupHookProvider.IsSupported").Value is { } value
        && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private IMethodSymbol? StartupHookInitMethod()
    {
        if (!IsStartupHookSupported) return null;
        var provider = Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".StartupHookProviderImpl")
            ?? throw CompileError.Unsupported("corelib type 'StartupHookProviderImpl' not found (is src/Csharpc/corelib shipped?)");
        return provider.GetMembers("ProcessStartupHooks").OfType<IMethodSymbol>().Single(m => m.IsStatic && m.Parameters.IsEmpty);
    }

    /// <summary>Calls Main (string[] args, async Main's wait), ends the runtime and returns the exit code.</summary>
    private void EmitMainCall(IrBuilder b, IMethodSymbol entryPoint, bool hostedShutdown)
    {
        if (StartupHookInitMethod() is { } startupHookInit)
        {
            var hookFn = GetFunction(startupHookInit);
            b.Call(hookFn.Type, hookFn.Fn, []);
        }
        var target = GetFunction(entryPoint);
        LLVMValueRef[] args = [];
        if (entryPoint.Parameters.Length == 1)
        {
            // Building string[] args allocates; skip it when Main never reads `args` (top-level
            // statements always declare it). Unobservable, and hello world then needs no GC at all.
            if (ParameterIsReferenced(entryPoint, entryPoint.Parameters[0]))
            {
                var getArgs = Runtime("csrt_get_args", Llvm.Ptr);
                args = [b.Call(getArgs.Type, getArgs.Fn, [])];
                b.Store(ArrayMethodTable(Compilation.GetSpecialType(SpecialType.System_String)), args[0]); // "System.String[]"
            }
            else args = [LlvmContext.Null(Llvm.Ptr)];
        }
        var result = b.Call(target.Type, target.Fn, args);
        var returnsVoid = entryPoint.ReturnsVoid;
        if (Coroutines.IsTaskLike(entryPoint.ReturnType))
        {
            // async Main: drive the scheduler until the returned task completes.
            var wait = Runtime("csrt_task_wait", Llvm.Void, Llvm.Ptr);
            b.Call(wait.Type, wait.Fn, [result]);
            // A faulted main task rethrows its exception: unhandled, as in .NET (GetAwaiter().GetResult()).
            var rethrow = Runtime("csrt_task_throw_if_faulted", Llvm.Void, Llvm.Ptr);
            b.Call(rethrow.Type, rethrow.Fn, [result]);
            returnsVoid = Coroutines.AsyncResultType(entryPoint.ReturnType) is null;
            if (!returnsVoid)
            {
                var payload = Runtime("csrt_task_result_ptr", Llvm.Ptr, Llvm.Ptr);
                result = b.Load(Llvm.I32, b.Call(payload.Type, payload.Fn, [result]));
            }
        }

        // __managed__Main returns to the host's main, whose exports must still work: the runtime stays up.
        var shutdown = Runtime(hostedShutdown ? "csrt_shutdown_hosted" : "csrt_shutdown", Llvm.Void);
        b.Call(shutdown.Type, shutdown.Fn, []);
        LLVMValueRef exitCode;
        if (returnsVoid)
        {
            // void Main: the exit status is Environment.ExitCode (0 unless the program set it).
            var getExitCode = Runtime("csrt_get_exit_code", Llvm.I32);
            exitCode = b.Call(getExitCode.Type, getExitCode.Fn, []);
        }
        else exitCode = result;
        b.Ret(exitCode);
    }
}
