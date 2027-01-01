using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Lowers one method from Roslyn's <see cref="ControlFlowGraph"/> to LLVM IR.
///
/// Roslyn's CFG plays the role rustc's MIR plays: structured control flow (loops, &amp;&amp;/||, ?:, ??,
/// ?., switch, patterns) is already lowered to basic blocks with conditional branches, and
/// intermediate values that must survive across blocks are "flow captures". So the job here is
/// mostly 1:1 — every CFG block becomes an LLVM block — plus expression lowering.
///
/// Like clang, every local/parameter/capture gets an entry-block alloca; LLVM's mem2reg/SROA
/// turn them into SSA registers, so we never have to build phi nodes ourselves.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private readonly ModuleCodeGen _m;
    private readonly IMethodSymbol? _method;
    private readonly LoweredFunction _fn;
    private int _icacheIndex;
    private int _ehTryIndex;
    private readonly IrBuilder _b;
    private readonly IrBuilder _allocas;
    private readonly LLVMBasicBlockRef _entry;
    private readonly LLVMBasicBlockRef _start;
    private LLVMValueRef _this; // set per case in dynamic-site functions (FunctionCodeGen.Dynamic.cs)
    private LLVMValueRef _instantiatingArgument; // shared static and generic methods: their generic dictionary (ADR 0026, step 4)
    /// <summary>Set when this is a lambda / local function: its closure-tree node and incoming env.</summary>
    private readonly ClosureFunction? _nested;
    private LLVMValueRef _incomingEnv; // a filter function (FunctionCodeGen.Filters.cs) loads its parent's
    private Dictionary<ISymbol, LLVMValueRef>? _slots;
    private Dictionary<ISymbol, LLVMValueRef> Slots => _slots ??= new(SymbolEqualityComparer.Default);
    private HashSet<IParameterSymbol>? _byRefParams;
    /// <summary>By-ref arguments an IL method reassigns: their slot holds the address (IlStoreArg).</summary>
    private HashSet<IParameterSymbol>? _byRefArgumentSlots;
    private HashSet<ILocalSymbol>? _ownLocals;
    private Dictionary<string, LLVMBasicBlockRef>? _throwBlocks;
    private bool _buildersReleased;
    private CfgState? _cfg;

    private sealed class CfgState(ControlFlowGraph graph, LLVMBasicBlockRef? continuation)
    {
        public ControlFlowGraph Graph { get; } = graph;
        public LLVMBasicBlockRef? Continuation { get; } = continuation;
        public Dictionary<BasicBlock, LLVMBasicBlockRef> Blocks { get; } = [];
        public Dictionary<CaptureId, (LLVMValueRef Slot, ITypeSymbol? Type)> Captures { get; } = [];
        /// <summary>Captures used as assignment targets: they hold an address, not a value.</summary>
        public HashSet<CaptureId> LvalueCaptures { get; } = [];
        /// <summary>Lvalue captures of property/indexer references: saved receiver + arguments (FunctionCodeGen.CoreLib.cs).</summary>
        public Dictionary<CaptureId, PropertyCapture> PropertyCaptures { get; } = [];
        /// <summary>Lvalue captures of covariance-checked array elements: a slot holding the array, and its static type.</summary>
        public Dictionary<CaptureId, (LLVMValueRef Slot, IArrayTypeSymbol Type)> CapturedArrays { get; } = [];
        /// <summary>Captured array lvalues produced by a `ref` expression (e.g. `c ? ref a[0] : ref b[0]`): writable consumption requires exact element type.</summary>
        public HashSet<CaptureId> RefCapturedArrays { get; } = [];
        /// <summary>Captures holding a foreach enumerator -> the (unsubstituted) enumerable type, if it may be an array.</summary>
        public Dictionary<CaptureId, ITypeSymbol> ArrayEnumerators { get; } = [];
        /// <summary>Per finally region: the continuation selector and where each value resumes.</summary>
        public Dictionary<ControlFlowRegion, (LLVMValueRef Selector, List<LLVMBasicBlockRef> Continuations)> Finally { get; } =
            new(ReferenceEqualityComparer.Instance);
        public List<(LLVMBasicBlockRef Block, ControlFlowRegion Region)> FinallyEnds { get; } = [];
        public LLVMBasicBlockRef Exit { get; set; }
        public LLVMBasicBlockRef Unreachable { get; set; }
        /// <summary>The closure-tree node for this graph (captured variables live in env scopes).</summary>
        public ClosureFunction Closure { get; set; } = null!;
    }

    private LlvmContext L => _m.Llvm;
    private TypeMapper T => _m.Types;
    internal ModuleCodeGen Module => _m;
    /// <summary>The method being lowered (null for synthesized helpers).</summary>
    internal IMethodSymbol? CurrentMethod => _method;

    /// <summary>The method being lowered is the shared framework's own IL (not the program's code).</summary>
    // (the CoreLib slice, CsharpcUpstream.dll, is the framework's IL too: TraceLogging asks String and Int32 for [EventData])
    internal bool InFrameworkIl => _method is not null && _m.Il.OwnerOf(_method.OriginalDefinition) is { IsFramework: true } or { Name: "CsharpcUpstream" };
    internal IrBuilder Builder => _b;

    public FunctionCodeGen(ModuleCodeGen module, IMethodSymbol? method, LoweredFunction fn, ClosureFunction? nested = null,
        TypeSubstitution? substitution = null, INamedTypeSymbol? initializingType = null, Frontend.Il.IlMethodBody? ilBody = null)
        : this(module, method, fn, nested, substitution, initializingType, filterParent: null, filterTry: null, ilBody: ilBody) { }

    /// <summary>With <paramref name="filterParent"/>: the filter function of one of its `when` clauses (FunctionCodeGen.Filters.cs).</summary>
    private FunctionCodeGen(ModuleCodeGen module, IMethodSymbol? method, LoweredFunction fn, ClosureFunction? nested,
        TypeSubstitution? substitution, INamedTypeSymbol? initializingType, FunctionCodeGen? filterParent, EhTry? filterTry, Frontend.Il.IlMethodBody? ilBody = null)
    {
        _m = module;
        _initializingType = initializingType ?? (method?.MethodKind == MethodKind.StaticConstructor ? method.ContainingType : null);
        _nested = nested;
        _method = method;
        _subst = substitution ?? TypeSubstitution.For(method, module.Compilation);
        _fn = fn;
        _filterParent = filterParent;
        _filterTry = filterTry;
        _traceFrame = filterParent is null ? TraceFrameOf(module, method) : -1;
        _b = module.RentBuilder();
        _allocas = module.RentBuilder();
        var discardNames = L.DiscardValueNames;
        _entry = _b.AppendBlock(fn.Fn, discardNames ? "" : "entry");
        _allocas.PositionAtEnd(_entry);
        // -g: describe the function and give every instruction a location (starting at its declaration).
        _dbg = module.Debug?.BeginFunction(fn.Fn, method);
        if (_dbg is not null)
        {
            _dbg.SetLocation(_b, _dbg.Line, 0);
            _dbg.SetLocation(_allocas, _dbg.Line, 0);
        }

        if (filterParent is not null)
        {
            // (frame, exception): the parent's variables come through the frame record.
            _start = _b.AppendBlock(fn.Fn, discardNames ? "" : "start");
            _b.PositionAtEnd(_start);
            return;
        }
        // Spill parameters to allocas (mem2reg will undo this) so they're assignable like locals.
        uint index = 0;
        if (method is not null && ModuleCodeGen.IsNestedFunction(method))
        {
            _incomingEnv = fn.Fn.Param(index++);
            if (!discardNames) _incomingEnv.SetName("env");
        }
        else if (method is not null && ModuleCodeGen.HasThis(method))
        {
            _this = fn.Fn.Param(index++);
            if (!discardNames) _this.SetName("this");
            if (_dbg is not null) _dbg.Owner.DeclareThis(_dbg, _this, S(method.ContainingType), _entry);
        }
        if (method is not null && ModuleCodeGen.HasExtensionReceiver(method) && method.ContainingType.ExtensionParameter is { } receiver)
        {
            var value = fn.Fn.Param(index++);
            if (!discardNames) value.SetName(receiver.Name);
            LLVMValueRef slot;
            if (receiver.RefKind != RefKind.None) slot = value; // `extension(ref T x)`: already an address
            else
            {
                var receiverType = S(receiver.Type);
                slot = _allocas.Alloca(T.Storage(receiverType), discardNames ? "" : receiver.Name + ".addr");
                _allocas.Store(receiverType.SpecialType == SpecialType.System_Boolean ? _allocas.Cast(LLVMOpcode.ZExt, value, L.I8) : value, slot);
            }
            var slots = Slots;
            slots[receiver] = slot;
            slots[receiver.OriginalDefinition] = slot;
        }
        foreach (var p in method?.Parameters ?? [])
        {
            var value = fn.Fn.Param(index++);
            if (!discardNames) value.SetName(p.Name);
            // CFG operations reference the *definition's* parameter symbols, so key by those.
            if (p.RefKind != RefKind.None)
            {
                (_byRefParams ??= new(SymbolEqualityComparer.Default)).Add(p);
                if (method is not null && _m.IlStoresArgument(method, p, ilBody))
                {
                    // IL may reassign a by-ref argument (`starg`: `data = ref Unsafe.Add(ref data, 4)`): a slot holds the address.
                    var addressSlot = _allocas.Alloca(L.Ptr, discardNames ? "" : p.Name + ".addr");
                    _allocas.Store(value, addressSlot);
                    Slots[p.OriginalDefinition] = addressSlot;
                    (_byRefArgumentSlots ??= new(SymbolEqualityComparer.Default)).Add(p.OriginalDefinition);
                    continue;
                }
                Slots[p.OriginalDefinition] = value; // already an address
                continue;
            }
            var pType = S(p.Type);
            var slot = _allocas.Alloca(T.Storage(pType), discardNames ? "" : p.Name + ".addr");
            if (pType.SpecialType == SpecialType.System_Boolean) value = _allocas.Cast(LLVMOpcode.ZExt, value, L.I8);
            _allocas.Store(value, slot);
            Slots[p.OriginalDefinition] = slot;
            _dbg?.Owner.DeclareVariable(_dbg, slot, p.Name, pType, p.Locations.FirstOrDefault(), index, _entry);
        }

        if (method is not null && _m.NeedsInstantiatingArgument(method))
        {
            _instantiatingArgument = fn.Fn.Param(index++);
            if (!discardNames) _instantiatingArgument.SetName("generic.dictionary");
        }

        // Partial members: the implementation part's parameters are distinct symbols — alias them.
        if (method?.PartialImplementationPart is { } impl && _slots is not null)
            for (var i = 0; i < impl.Parameters.Length; i++)
                if (_slots.TryGetValue(method.Parameters[i], out var shared)) _slots[impl.Parameters[i]] = shared;
        if (method?.AssociatedSymbol is IPropertySymbol { PartialImplementationPart: { } implProperty } && method.MethodKind == MethodKind.PropertySet
            && implProperty.SetMethod is { } implSetter && _slots is not null)
            for (var i = 0; i < implSetter.Parameters.Length; i++)
                if (_slots.TryGetValue(method.Parameters[i], out var shared)) _slots[implSetter.Parameters[i]] = shared;
        _start = _b.AppendBlock(fn.Fn, discardNames ? "" : "start");
        _b.PositionAtEnd(_start);
        // Types with a static constructor run it on entry to their static methods and constructors.
        if (method is not null && _m.TriggersClassInitOnEntry(method)) EnsureClassInitialized(method.ContainingType, onEntry: true);
    }

    /// <summary>The type whose static initializer this function is (its own static fields need no checks).</summary>
    private readonly INamedTypeSymbol? _initializingType;

    /// <summary>
    /// Runs <paramref name="type"/>'s static initialization if it hasn't run yet (ModuleCodeGen.StaticInit.cs):
    /// before a static field access, or on entry to a member that triggers it.
    /// </summary>
    internal void EnsureClassInitialized(INamedTypeSymbol type, bool onEntry = false)
    {
        if (_m.IsCanonDependent(type))
        {
            if (_m.SharedGenericsInfo.IsMarker(type))
                throw new CompileError("CSLLVM0004", $"internal error: class initializer for canonical marker '{type}'", null);
            var mappedType = (INamedTypeSymbol)(_m.CoreLib.TryMap(type) ?? type);
            var (needed, _) = _m.CanonicalClassInitKind(mappedType);
            if (!needed) return;
            if (!onEntry && _method is { } cm && SymbolEqualityComparer.Default.Equals(cm.ContainingType, mappedType)
                && (cm.MethodKind == MethodKind.StaticConstructor || _m.TriggersClassInitOnEntry(cm))) return;
            if (SymbolEqualityComparer.Default.Equals(_initializingType, mappedType)) return;
            var canonStateType = ClassInitStateType;
            var canonBody = _m.CanonicalClassInitBody(mappedType);
            var descPtr = SharedHandleOf(canonBody is not null ? SharedHandle.ClassInitCompactDesc : SharedHandle.ClassInitDesc, mappedType)!.Value;
            var descType = canonBody is not null ? _m.ClassInitCompactDescType : _m.ClassInitDescType;
            var statePtr = _b.Load(L.Ptr, _b.StructGep(descType, descPtr, 0), "cctor.state.ptr");
            EmitClassInitStateCheck(statePtr, canonStateType, () =>
            {
                if (canonBody is { } bodyFn)
                {
                    var slowCompact = _m.ClassInitSlowCompact();
                    _b.Call(slowCompact.Type, slowCompact.Fn, [descPtr, bodyFn, _m.ClassInitTypeName(mappedType)]);
                }
                else
                {
                    var slowDesc = _m.ClassInitSlowDesc();
                    _b.Call(slowDesc.Type, slowDesc.Fn, [descPtr, _m.ClassInitTypeName(mappedType)]);
                }
            });
            return;
        }
        if (_method is null) _m.ForbidPreinit(type);
        if (_m.ClassInitFor(type, _method) is not { } init) return;
        _m.NoteClassInit(init.Type);
        if (SymbolEqualityComparer.Default.Equals(_initializingType, init.Type)) return;
        // Code of a type whose members check on entry has already initialized it (or is doing so).
        if (!onEntry && _method is { } m && (SymbolEqualityComparer.Default.Equals(m.ContainingType.OriginalDefinition, init.Type)
            || SymbolEqualityComparer.Default.Equals(m.ContainingType, init.Type)) && _m.TriggersClassInitOnEntry(m)) return;
        EmitClassInitStateCheck(init.State, ClassInitStateType, () =>
        {
            var slowFn = _m.ClassInitSlow();
            _b.Call(slowFn.Type, slowFn.Fn, [init.State, init.Body, init.Arg, _m.ClassInitTypeName(init)]);
        });
    }

    private LLVMTypeRef ClassInitStateType => L.Struct(L.I32, L.I32, L.Ptr, L.Ptr);

    private void EmitClassInitStateCheck(LLVMValueRef statePtr, LLVMTypeRef stateType, Action emitSlow)
    {
        var state = _b.Load(L.I32, _b.StructGep(stateType, statePtr, 0), "cctor.state");
        Native.LLVMSetOrdering(state, LLVMAtomicOrdering.Acquire);
        Native.LLVMSetAlignment(state, 4);
        var slow = NewBlock("cctor.run");
        var cont = NewBlock("cctor.done");
        var br = _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, state, L.ConstInt(L.I32, 2)), cont, slow);
        MarkBranchUnlikely(br, trueIsCold: false);
        _b.PositionAtEnd(slow);
        emitSlow();
        _b.Br(cont);
        _b.PositionAtEnd(cont);
    }

    /// <summary>Byte offset of a boxed value type's payload, mirroring BOX_PAYLOAD in src/runtime/csrt.c.</summary>
    internal const int BoxPayloadOffset = 8;

    private LLVMValueRef BoxPayload(LLVMValueRef box) =>
        _b.InBoundsGep(L.I8, box, [L.ConstInt(T.NativeInt, BoxPayloadOffset)]);

    /// <summary>Address of a static field, after its type's lazy static initialization.</summary>
    internal LLVMValueRef StaticFieldAddress(IFieldSymbol field)
    {
        _m.NoteReflectionDataAllField(field);
        if (_m.IsCanonDependent(field.ContainingType))
        {
            var mapped = _m.CoreLib.Map(field);
            EnsureClassInitialized(mapped.ContainingType);
            return LoadSharedHandle(SharedHandle.StaticField, mapped);
        }
        EnsureClassInitialized(field.ContainingType);
        return _m.StaticField(field);
    }

    private ITypeSymbol? ReturnType =>
        _method is null || _method.MethodKind == MethodKind.Constructor ? null : S(_method.ReturnType);

    // ======================================================================================
    // Entry points
    // ======================================================================================

    /// <summary>Lowers <paramref name="prologue"/> graphs (field initializers) in sequence, then the body.</summary>
    public void Emit(IReadOnlyList<ControlFlowGraph> prologue, ControlFlowGraph body)
    {
        if (_method is not null && Coroutines.KindOf(_method) is var kind and not CoroutineKind.None)
        {
            if (kind == CoroutineKind.Async && Coroutines.CanLowerSyncAsync(_method, S(_method.ReturnType)))
                BeginSyncAsync();
            else
                BeginCoroutine(kind);
        }
        LowerPrologue(prologue);
        LowerCfg(body, continuation: null);
        Finish();
    }

    public void EmitImplicitConstructor(IReadOnlyList<ControlFlowGraph> prologue, bool zeroThis = false)
    {
        // A struct's implicit parameterless constructor (reached via `: this()`) zero-initializes.
        if (zeroThis) _b.Store(LlvmContext.Null(T.Value(_method!.ContainingType)), _this);
        LowerPrologue(prologue);
        // The base may be a corelib shadow (class Log : EventSource): its constructor runs too.
        if (_method!.ContainingType.BaseType is { } declaredBase && S(declaredBase) is INamedTypeSymbol baseType
            && _m.IsUserType(baseType))
        {
            var baseCtor = baseType.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty)
                ?? ImplicitBaseConstructorWithDefaults(baseType)
                ?? throw CompileError.Unsupported("base class without a parameterless constructor", _method);
            var f = _m.GetFunction(baseCtor);
            // `class R : CSharpSyntaxRewriter { }` calls `base(visitIntoStructuredTrivia: false)`: C# fills in
            // the optional parameters' defaults, as at any call site.
            LLVMValueRef[] args = [_this, .. baseCtor.Parameters.Select(p => Constant(p.ExplicitDefaultValue, S(p.Type)))];
            _b.Call(f.Type, f.Fn, args);
        }
        else if (ModuleCodeGen.IsRuntimeWaitHandleBase(_method.ContainingType.BaseType))
            CallRuntime("csrt_wait_handle_init", L.Void, [L.Ptr], _this);
        _b.RetVoid();
        Finish();
    }

    /// <summary>
    /// The base constructor an implicit constructor calls when the base has no parameterless one: the single
    /// constructor whose parameters all have constant defaults (C# reports two such as ambiguous). Only the
    /// defaults <see cref="Constant"/> lowers exactly: primitives, enums, strings and null.
    /// </summary>
    private IMethodSymbol? ImplicitBaseConstructorWithDefaults(INamedTypeSymbol baseType)
    {
        var candidates = baseType.InstanceConstructors.Where(c => c.DeclaredAccessibility != Accessibility.Private
            && c.Parameters.All(p => p is { HasExplicitDefaultValue: true, IsParams: false, RefKind: RefKind.None }
                && !TypeMapper.IsNullable(p.Type) && p.ExplicitDefaultValue is null or string or bool or char or sbyte or byte
                    or short or ushort or int or uint or long or ulong or float or double)).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    public void EmitPrimaryConstructor(IReadOnlyList<ControlFlowGraph> initializers, ControlFlowGraph? baseCall)
    {
        // Parameters used outside initializers live in compiler-synthesized "<name>P" fields.
        foreach (var p in _method!.Parameters)
            if (CapturedParameterField(p) is { } field)
                StoreValue(ToStorage(LoadValue(Slots[p.OriginalDefinition], p.Type), p.Type), FieldAddressOn(_this, S(field)));
        InitializePositionalProperties();
        if (baseCall is null)
        {
            EmitImplicitConstructor(initializers);
            return;
        }
        LowerPrologue(initializers);
        LowerCfg(baseCall, continuation: null);
        Finish();
    }

    private static IFieldSymbol? CapturedParameterField(IParameterSymbol p) =>
        p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
            ? ctor.ContainingType.GetMembers($"<{p.Name}>P").OfType<IFieldSymbol>().FirstOrDefault()
            : null;

    public void EmitAutoPropertyAccessor()
    {
        var property = (IPropertySymbol)_method!.AssociatedSymbol!;
        var field = BackingField(property);
        var address = field.IsStatic ? StaticFieldAddress(field) : FieldAddressOn(_this, field);
        if (_method.MethodKind == MethodKind.PropertyGet)
            _b.Ret(LoadValue(address, field.Type));
        else
        {
            StoreValue(ToStorage(_fn.Fn.Param(field.IsStatic ? 0u : 1u), field.Type), address);
            _b.RetVoid();
        }
        Finish();
    }

    public void EmitStaticInit(IReadOnlyList<ControlFlowGraph> initializers, IReadOnlyList<IMethodSymbol> staticConstructors)
    {
        LowerPrologue(initializers);
        foreach (var cctor in staticConstructors)
        {
            var mapped = _m.CoreLib.Map(cctor);
            if (_m.SharedGenerics && _m.SharedGenericsInfo.ShareAs(mapped) is { } canonical)
            {
                var f = _m.GetFunction(canonical);
                _b.Call(f.Type, f.Fn, [_m.MethodDictionary(mapped, canonical)]);
            }
            else
            {
                var f = _m.GetFunction(mapped);
                _b.Call(f.Type, f.Fn, [LlvmContext.Null(L.Ptr)]);
            }
        }
        _b.RetVoid();
        Finish();
    }

    private void LowerPrologue(IReadOnlyList<ControlFlowGraph> graphs)
    {
        foreach (var graph in graphs)
        {
            var next = _b.AppendBlock(_fn.Fn, "init.done");
            LowerCfg(graph, next);
            _b.PositionAtEnd(next);
        }
    }

    internal void Finish()
    {
        EraseUnusedCalls();
        // The entry block holds only allocas and parameter spills; jump to the real code.
        _allocas.PositionAtEnd(_entry);
        _allocas.Br(_start);
        ReleaseBuilders();
    }

    internal void ReleaseBuilders()
    {
        NoteSurvivingTypeObjects(); // (a function finished without Finish: its typeof lookups all stay)
        if (_buildersReleased) return;
        _buildersReleased = true;
        _m.ReturnBuilder(_b);
        _m.ReturnBuilder(_allocas);
    }

    internal void DisposeBuilders()
    {
        NoteSurvivingTypeObjects();
        if (_buildersReleased) return;
        _buildersReleased = true;
        _b.Dispose();
        _allocas.Dispose();
    }

    // ======================================================================================
    // CFG lowering
    // ======================================================================================

    private void LowerCfg(ControlFlowGraph graph, LLVMBasicBlockRef? continuation)
    {
        var outer = _cfg;
        var state = _cfg = new CfgState(graph, continuation);
        state.Closure = _nested is { } n && ReferenceEquals(n.Cfg, graph)
            ? n
            : new ClosureAnalysis(graph, _method?.OriginalDefinition, _m).Root;
        _m.EnqueueNested(state.Closure, _subst);
        ScanRegions(graph, graph.Root);
        FindLvalueCaptures(graph, state.LvalueCaptures, _method is { RefKind: not RefKind.None });
        PreallocateCapturedArrays(graph, state);
        FindArrayEnumerators(graph, state.ArrayEnumerators);

        var reachableSourceBlocks = _m.HasSubstitutions
            && graph.Blocks.Any(b => b.ConditionKind != ControlFlowConditionKind.None && TryFoldSourceCondition(b.BranchValue, out _))
            ? ReachableSourceBlocks(graph) : null;
        foreach (var block in graph.Blocks)
            if (block is { Kind: BasicBlockKind.Block, IsReachable: true } && !InFilter(block)
                && (reachableSourceBlocks is null || reachableSourceBlocks.Contains(block))) // filters: functions of their own
                state.Blocks[block] = _b.AppendBlock(_fn.Fn, $"bb{block.Ordinal}");

        EnterFunctionScope();
        _b.Br(Target(graph.Blocks[0].FallThroughSuccessor!));

        foreach (var (block, llvmBlock) in state.Blocks)
        {
            BeginBlock(block); // selects the landing pad for calls in this block (if inside a try)
            _b.PositionAtEnd(llvmBlock);
            _currentBlock = block;
            foreach (var operation in block.Operations) WithLocation(operation, () => EmitStatement(operation));
            WithLocation(block.BranchValue ?? block.Operations.LastOrDefault(), () => EmitTerminator(block));
        }

        EndCfg();

        // End of each finally: dispatch to whichever continuation entered it.
        foreach (var (block, region) in state.FinallyEnds)
        {
            _b.PositionAtEnd(block);
            if (!state.Finally.TryGetValue(region, out var info) || info.Continuations.Count == 0) { _b.Unreachable(); continue; }
            if (info.Continuations.Count == 1) { _b.Br(info.Continuations[0]); continue; }
            var selector = _b.Load(L.I32, info.Selector, "finally.next");
            var cases = info.Continuations.Skip(1).Select((c, i) => (L.ConstInt(L.I32, i + 1), c)).ToList();
            _b.Switch(selector, info.Continuations[0], cases);
        }
        FinishEhTrys(graph, state);
        _cfg = outer;
    }

    /// <summary>Errors raised deep inside (e.g. mapping a library type) get the operation's source location.</summary>
    private void WithLocation(IOperation? at, Action action)
    {
        SetDebugLocation(at);
        var (savedTraceAt, savedTraceAtEnd) = (_traceAt, _traceAtEnd);
        if (at is not null && Traced) (_traceAt, _traceAtEnd) = TraceLocation(at);
        try { action(); }
        catch (CompileError e) when (e.Location is not { IsInSource: true } && at is not null)
        {
            throw new CompileError(e.Id, e.Message, at.Syntax.GetLocation());
        }
        finally { (_traceAt, _traceAtEnd) = (savedTraceAt, savedTraceAtEnd); }
    }

    private void ScanRegions(ControlFlowGraph graph, ControlFlowRegion region)
    {
        foreach (var local in region.Locals) (_ownLocals ??= new(SymbolEqualityComparer.Default)).Add(local);
        foreach (var nested in region.NestedRegions) ScanRegions(graph, nested);
    }

    /// <summary>
    /// When an assignment's right-hand side contains control flow (`n = c ? a : b`), Roslyn captures
    /// the *target* before the branches to preserve evaluation order, then assigns through the
    /// capture. Those captures must alias the location, so we find them up front.
    /// </summary>
    private static void FindLvalueCaptures(ControlFlowGraph graph, HashSet<CaptureId> result, bool returnsByRef = false)
    {
        foreach (var block in graph.Blocks)
        {
            IEnumerable<IOperation> roots = block.BranchValue is { } bv ? [.. block.Operations, bv] : block.Operations;
            foreach (var op in roots.SelectMany(r => r.DescendantsAndSelf()))
            {
                var target = op switch
                {
                    ISimpleAssignmentOperation { IsRef: true, Value: IFlowCaptureReferenceOperation source } => source, // `ref (c ? ref a : ref b)`
                    IReturnOperation { ReturnedValue: IFlowCaptureReferenceOperation ret } when returnsByRef => ret,
                    IAssignmentOperation a => a.Target,
                    IIncrementOrDecrementOperation i => i.Target,
                    IArgumentOperation { Parameter.RefKind: not RefKind.None } arg => arg.Value,
                    // Mutating struct members through a captured receiver must reach the original storage.
                    IInvocationOperation { Instance.Type.IsValueType: true, TargetMethod.IsReadOnly: false } inv => inv.Instance,
                    _ => null,
                };
                // `(p, _) = (new Point { X = 3 }, 0)` / `var (a, b) = ...`: the right side's control flow makes Roslyn capture the
                // deconstruction's elements, which are assigned through those captures (#386).
                if (target is IDeclarationExpressionOperation { Expression: ITupleOperation declared }) target = declared;
                if (target is ITupleOperation tuple) AddTupleElementCaptures(tuple, result);
                else AddLvalueCapture(target, result);
            }
        }
        // `s with { X = 1 }` on a struct captures a *copy* of s and mutates that copy.
        foreach (var capture in graph.Blocks.SelectMany(b => b.Operations).OfType<IFlowCaptureOperation>())
            if (capture.Value.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.WithExpressionSyntax
                || capture.Value.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.WithExpressionSyntax { Expression: var operand }
                    && operand == capture.Value.Syntax)
                result.Remove(capture.Id);
    }

    /// <summary>The capture an assignment writes through: the target itself, or the captured struct whose field or property it sets
    /// (`s.X = v` / `s.P = v` where s is a captured struct must reach the original storage).</summary>
    private static void AddLvalueCapture(IOperation? target, HashSet<CaptureId> result)
    {
        while (target is IFieldReferenceOperation { Instance.Type.IsValueType: true } or IPropertyReferenceOperation { Instance.Type.IsValueType: true })
            target = target is IFieldReferenceOperation f ? f.Instance : ((IPropertyReferenceOperation)target).Instance;
        if (target is IFlowCaptureReferenceOperation r) result.Add(r.Id);
    }

    private static void AddTupleElementCaptures(ITupleOperation tuple, HashSet<CaptureId> result)
    {
        foreach (var element in tuple.Elements)
        {
            var e = element;
            while (e is IConversionOperation { IsImplicit: true } conversion) e = conversion.Operand;
            if (e is IDeclarationExpressionOperation declaration) e = declaration.Expression;
            if (e is ITupleOperation nested) AddTupleElementCaptures(nested, result);
            else AddLvalueCapture(e, result);
        }
    }

    private static void FindArrayEnumerators(ControlFlowGraph graph, Dictionary<CaptureId, ITypeSymbol> result)
    {
        foreach (var capture in graph.Blocks.SelectMany(b => b.Operations).OfType<IFlowCaptureOperation>())
        {
            if (capture.Value is not IInvocationOperation { TargetMethod.Name: "GetEnumerator", Instance: { } instance }) continue;
            while (instance is IConversionOperation { Conversion.IsImplicit: true } c) instance = c.Operand;
            // Store the enumerable's type; whether it's an array is decided after substitution.
            if (instance.Type is IArrayTypeSymbol or ITypeParameterSymbol) result[capture.Id] = instance.Type;
        }
    }

    internal bool TryArrayEnumerator(IOperation? enumerator, out ITypeSymbol elementType)
    {
        elementType = null!;
        if (enumerator is not IFlowCaptureReferenceOperation r || !_cfg!.ArrayEnumerators.TryGetValue(r.Id, out var raw)) return false;
        if (S(raw) is not IArrayTypeSymbol array) return false;
        elementType = array.ElementType;
        return true;
    }

    private LLVMBasicBlockRef Target(ControlFlowBranch branch) =>
        FilterExit(branch) ?? ThroughFinally(branch, EnterScopes(branch, EnterEhFrames(branch, DirectTarget(branch))));

    private static bool InFilter(BasicBlock block)
    {
        // A lambda's graph is rooted in the region it is declared in (`when (list.Any(x => ...))`): its blocks
        // are not part of the filter, which is the enclosing graph's.
        for (var r = block.EnclosingRegion; r is not null && r.Kind != ControlFlowRegionKind.Root; r = r.EnclosingRegion)
            if (r.Kind == ControlFlowRegionKind.Filter) return true;
        return false;
    }

    /// <summary>
    /// A branch that leaves try regions must first run their finally blocks (innermost first). Each
    /// finally is emitted once; a trampoline stores which continuation to resume and jumps in.
    /// </summary>
    private LLVMBasicBlockRef ThroughFinally(ControlFlowBranch branch, LLVMBasicBlockRef dest)
    {
        if (!LeavesEhFrames(branch)) return ThroughFinally(branch.FinallyRegions, dest);
        // Records of the trys left are unlinked in order with the finally blocks (FunctionCodeGen.Filters.cs).
        var steps = ExitSteps(branch);
        var target = dest;
        for (var i = steps.Count - 1; i >= 0; i--)
            target = steps[i] is EhTry eh ? EhPopTo(eh, target) : ThroughFinally([(ControlFlowRegion)steps[i]], target);
        return target;
    }

    /// <summary>Does a branch run anything on its way (finally blocks, record unlinking)?</summary>
    private bool PassesThrough(ControlFlowBranch branch) => !branch.FinallyRegions.IsEmpty || LeavesEhFrames(branch);

    private LLVMBasicBlockRef ThroughFinally(System.Collections.Immutable.ImmutableArray<ControlFlowRegion> regions, LLVMBasicBlockRef dest)
    {
        var target = dest;
        for (var i = regions.Length - 1; i >= 0; i--)
        {
            var region = regions[i];
            if (!_cfg!.Finally.TryGetValue(region, out var info))
                _cfg.Finally[region] = info = (_allocas.Alloca(L.I32, "finally.sel"), []);
            var index = info.Continuations.Count;
            info.Continuations.Add(target);
            var current = _b.InsertBlock;
            var trampoline = _b.AppendBlock(_fn.Fn, "to.finally");
            _b.PositionAtEnd(trampoline);
            _b.Store(L.ConstInt(L.I32, index), info.Selector);
            NoteFinallyEntry(region, normal: true);
            _b.Br(_cfg.Blocks[_cfg.Graph.Blocks[region.FirstBlockOrdinal]]);
            _b.PositionAtEnd(current);
            target = trampoline;
        }
        return target;
    }

    private static ControlFlowRegion? EnclosingFinally(BasicBlock block)
    {
        for (var r = block.EnclosingRegion; r is not null; r = r.EnclosingRegion)
            if (r.Kind == ControlFlowRegionKind.Finally) return r;
        return null;
    }

    private LLVMBasicBlockRef DirectTarget(ControlFlowBranch branch)
    {
        // `if (...) throw;` in a catch: the conditional edge itself rethrows.
        if (branch is { Destination: null, Semantics: ControlFlowBranchSemantics.Rethrow })
        {
            var current = _b.InsertBlock;
            var rethrow = _b.AppendBlock(_fn.Fn, "rethrow");
            _b.PositionAtEnd(rethrow);
            EmitRethrow(null);
            _b.PositionAtEnd(current);
            return rethrow;
        }
        var dest = branch.Destination ?? throw CompileError.Unsupported($"branch with {branch.Semantics} semantics");
        if (dest.Kind != BasicBlockKind.Exit)
        {
            if (_cfg!.Blocks.TryGetValue(dest, out var block)) return block;
            // A reachable block may branch to one Roslyn proved unreachable (e.g. an impossible switch arm).
            if (_cfg.Unreachable.IsNull)
            {
                var current = _b.InsertBlock;
                _cfg.Unreachable = _b.AppendBlock(_fn.Fn, "unreachable");
                _b.PositionAtEnd(_cfg.Unreachable);
                _b.Unreachable();
                _b.PositionAtEnd(current);
            }
            return _cfg.Unreachable;
        }

        // Falling into the exit block: continue to the next prologue graph, or return void.
        if (_cfg!.Exit.IsNull)
        {
            var current = _b.InsertBlock;
            _cfg.Exit = _b.AppendBlock(_fn.Fn, "exit");
            _b.PositionAtEnd(_cfg.Exit);
            if (_coro is not null && _cfg.Continuation is null) _b.Br(_coro.Complete); // end of async method / iterator
            else if (_cfg.Continuation is { } next) _b.Br(next);
            else if (ReturnType is null or { SpecialType: SpecialType.System_Void }) _b.RetVoid();
            else _b.Unreachable();
            _b.PositionAtEnd(current);
        }
        return _cfg.Exit;
    }

    private HashSet<BasicBlock> ReachableSourceBlocks(ControlFlowGraph graph)
    {
        var reachable = new HashSet<BasicBlock>();
        var queue = new Queue<BasicBlock>();
        var reachedHandlers = new HashSet<ControlFlowRegion>();

        void Visit(BasicBlock? bb)
        {
            if (bb is { Kind: BasicBlockKind.Block, IsReachable: true } && reachable.Add(bb))
                queue.Enqueue(bb);
        }

        void VisitOrdinal(int ordinal)
        {
            if ((uint)ordinal < (uint)graph.Blocks.Length)
                Visit(graph.Blocks[ordinal]);
        }

        if (graph.Blocks.Length == 0) return reachable;
        Visit(graph.Blocks[0].FallThroughSuccessor?.Destination);
        while (queue.TryDequeue(out var bb))
        {
            for (var r = bb.EnclosingRegion; r is not null; r = r.EnclosingRegion)
            {
                if (r.Kind != ControlFlowRegionKind.Try || r.EnclosingRegion is not { Kind: ControlFlowRegionKind.TryAndCatch or ControlFlowRegionKind.TryAndFinally } parent
                    || !reachedHandlers.Add(parent))
                    continue;
                foreach (var h in parent.NestedRegions)
                {
                    if (h.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.Finally)
                        VisitOrdinal(h.FirstBlockOrdinal);
                    else if (h.Kind == ControlFlowRegionKind.FilterAndHandler)
                        foreach (var sub in h.NestedRegions)
                            if (sub.Kind is ControlFlowRegionKind.Filter or ControlFlowRegionKind.Catch)
                                VisitOrdinal(sub.FirstBlockOrdinal);
                }
            }
            if (bb.ConditionKind != ControlFlowConditionKind.None && TryFoldSourceCondition(bb.BranchValue, out var cond))
            {
                var taken = (bb.ConditionKind == ControlFlowConditionKind.WhenTrue) == cond ? bb.ConditionalSuccessor : bb.FallThroughSuccessor;
                Visit(taken?.Destination);
            }
            else
            {
                Visit(bb.ConditionalSuccessor?.Destination);
                Visit(bb.FallThroughSuccessor?.Destination);
            }
        }
        return reachable;
    }

    private readonly record struct ConstantSourceScalar(long Signed, ulong Unsigned, bool IsUnsigned);

    private bool TryFoldSourceCondition(IOperation? op, out bool result)
    {
        if (TryConstantSourceScalar(op, out var scalar))
        {
            result = scalar.IsUnsigned ? scalar.Unsigned != 0 : scalar.Signed != 0;
            return true;
        }
        result = false;
        return false;
    }

    private bool TryConstantSourceScalar(IOperation? op, out ConstantSourceScalar scalar)
    {
        scalar = default;
        if (op is null) return false;
        if (op.ConstantValue.HasValue && TryBoxedScalar(op.ConstantValue.Value, op.Type, out scalar)) return true;
        switch (op)
        {
            case IConversionOperation c when c.Conversion.IsImplicit && IsSupportedScalarType(c.Type):
                if (!TryConstantSourceScalar(c.Operand, out var inner)) return false;
                var targetUnsigned = IsUnsignedScalarType(c.Type);
                if (!inner.IsUnsigned && targetUnsigned && inner.Signed < 0) return false;
                scalar = new ConstantSourceScalar(inner.Signed, inner.IsUnsigned ? inner.Unsigned : unchecked((ulong)inner.Signed), targetUnsigned);
                return true;
            case IInvocationOperation { Instance: null, Arguments.IsEmpty: true } inv:
                var target = S(inv.TargetMethod);
                if (!IsCheckedFeatureGuard(target) && FeatureSwitchValue(target) is { } fs)
                {
                    scalar = new ConstantSourceScalar(fs ? 1 : 0, fs ? 1UL : 0UL, IsUnsigned: false);
                    return true;
                }
                return _m.TryGetSubstitutedMethodStub(target, out var methodVal, out var hasVal)
                    && hasVal
                    && TryBoxedScalar(methodVal, target.ReturnType, out scalar);
            case IFieldReferenceOperation { Field.IsStatic: true } f:
                return _m.TryGetSubstitutedFieldValue(f.Field, out var fieldVal)
                    && TryBoxedScalar(fieldVal, f.Field.Type, out scalar);
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } u when TryConstantSourceScalar(u.Operand, out var operand):
                var zero = operand.IsUnsigned ? operand.Unsigned == 0 : operand.Signed == 0;
                scalar = new ConstantSourceScalar(zero ? 1 : 0, zero ? 1UL : 0UL, IsUnsigned: false);
                return true;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or BinaryOperatorKind.LessThan
                or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual } bin
                when TryConstantSourceScalar(bin.LeftOperand, out var l) && TryConstantSourceScalar(bin.RightOperand, out var r):
                bool unsigned = l.IsUnsigned || r.IsUnsigned || IsUnsignedScalarType(bin.LeftOperand.Type) || IsUnsignedScalarType(bin.RightOperand.Type);
                bool cmp = unsigned
                    ? bin.OperatorKind switch
                    {
                        BinaryOperatorKind.Equals => l.Unsigned == r.Unsigned,
                        BinaryOperatorKind.NotEquals => l.Unsigned != r.Unsigned,
                        BinaryOperatorKind.LessThan => l.Unsigned < r.Unsigned,
                        BinaryOperatorKind.LessThanOrEqual => l.Unsigned <= r.Unsigned,
                        BinaryOperatorKind.GreaterThan => l.Unsigned > r.Unsigned,
                        _ => l.Unsigned >= r.Unsigned,
                    }
                    : bin.OperatorKind switch
                    {
                        BinaryOperatorKind.Equals => l.Signed == r.Signed,
                        BinaryOperatorKind.NotEquals => l.Signed != r.Signed,
                        BinaryOperatorKind.LessThan => l.Signed < r.Signed,
                        BinaryOperatorKind.LessThanOrEqual => l.Signed <= r.Signed,
                        BinaryOperatorKind.GreaterThan => l.Signed > r.Signed,
                        _ => l.Signed >= r.Signed,
                    };
                scalar = new ConstantSourceScalar(cmp ? 1 : 0, cmp ? 1UL : 0UL, IsUnsigned: false);
                return true;
            default:
                return false;
        }
    }

    private static ITypeSymbol? EffectiveScalarType(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } ? underlying : type;

    private static bool IsUnsignedScalarType(ITypeSymbol? type) =>
        EffectiveScalarType(type)?.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt64;

    private static bool IsSupportedScalarType(ITypeSymbol? type) =>
        EffectiveScalarType(type)?.SpecialType is SpecialType.System_Boolean or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64;

    private static bool TryBoxedScalar(object? boxed, ITypeSymbol? type, out ConstantSourceScalar scalar)
    {
        bool unsigned = IsUnsignedScalarType(type);
        switch (boxed)
        {
            case bool b: scalar = new ConstantSourceScalar(b ? 1 : 0, b ? 1UL : 0UL, unsigned); return true;
            case sbyte sb: scalar = new ConstantSourceScalar(sb, unchecked((ulong)(long)sb), unsigned); return true;
            case byte by: scalar = new ConstantSourceScalar(by, by, unsigned); return true;
            case short s: scalar = new ConstantSourceScalar(s, unchecked((ulong)(long)s), unsigned); return true;
            case ushort us: scalar = new ConstantSourceScalar(us, us, unsigned); return true;
            case char c: scalar = new ConstantSourceScalar(c, c, unsigned); return true;
            case int i: scalar = new ConstantSourceScalar(i, unchecked((ulong)(long)i), unsigned); return true;
            case uint ui: scalar = new ConstantSourceScalar(ui, ui, true); return true;
            case long l: scalar = new ConstantSourceScalar(l, unchecked((ulong)l), unsigned); return true;
            case ulong ul: scalar = new ConstantSourceScalar(unchecked((long)ul), ul, true); return true;
            default: scalar = default; return false;
        }
    }

    private void EmitTerminator(BasicBlock block)
    {
        if (block.ConditionKind != ControlFlowConditionKind.None)
        {
            if (_m.HasSubstitutions && TryFoldSourceCondition(block.BranchValue, out var constCond))
            {
                var taken = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) == constCond
                    ? block.ConditionalSuccessor! : block.FallThroughSuccessor!;
                _b.Br(Target(taken));
                return;
            }
            var condition = EmitValue(block.BranchValue!);
            var whenCondition = Target(block.ConditionalSuccessor!);
            var otherwise = Target(block.FallThroughSuccessor!);
            if (block.ConditionKind == ControlFlowConditionKind.WhenTrue) _b.CondBr(condition, whenCondition, otherwise);
            else _b.CondBr(condition, otherwise, whenCondition);
            return;
        }

        var next = block.FallThroughSuccessor!;
        switch (next.Semantics)
        {
            case ControlFlowBranchSemantics.Regular:
                _b.Br(Target(next));
                break;
            case ControlFlowBranchSemantics.Return:
                EmitReturn(block.BranchValue, next);
                break;
            case ControlFlowBranchSemantics.StructuredExceptionHandling when _filterRegion is not null:
                _b.Br(Target(next)); // the end of a filter that declines
                break;
            case ControlFlowBranchSemantics.StructuredExceptionHandling when EnclosingFinally(block) is { } finallyRegion:
                _cfg!.FinallyEnds.Add((_b.InsertBlock, finallyRegion)); // terminated once all entries are known
                break;
            case ControlFlowBranchSemantics.Throw:
                EmitThrow(block.BranchValue);
                break;
            case ControlFlowBranchSemantics.Rethrow:
                EmitRethrow(block.BranchValue);
                break;
            case ControlFlowBranchSemantics.ProgramTermination or ControlFlowBranchSemantics.Error:
                _b.Unreachable();
                break;
            default:
                throw CompileError.Unsupported($"control flow with {next.Semantics} semantics", block.BranchValue);
        }
    }

    private void EmitReturn(IOperation? value, ControlFlowBranch branch)
    {
        if (_coro is not null) { CoroutineReturn(value, branch); return; }
        if (value is not null && _method is not null && ModuleCodeGen.ReturnDamKindsOf(_method) is var returnDam && returnDam != 0)
            foreach (var known in KnownTypeofValues(value)) _m.MarkDynamicallyAccessed(S(known), returnDam);
        var isVoid = value is null || ReturnType is null or { SpecialType: SpecialType.System_Void };
        if (_cfg!.Continuation is { } next || isVoid)
        {
            if (value is not null) EmitValue(value);
            if (_cfg.Continuation is { } cont) _b.Br(ThroughFinally(branch, cont));
            else if (!PassesThrough(branch)) _b.RetVoid();
            else _b.Br(ThroughFinally(branch, DirectTarget(branch)));
            return;
        }
        var result = _method!.RefKind == RefKind.RefReadOnly ? ReadOnlyAddressOf(value!) : _method!.RefKind != RefKind.None ? AddressOf(value!) : Coerce(EmitValue(value!), TypeOf(value), ReturnType!);
        if (value is not IlOperation) RecordSourceReturnFlow(value);
        if (!PassesThrough(branch)) { _b.Ret(result); return; }

        // `return x;` inside try/finally: x is evaluated before the finally runs.
        _retSlot = _retSlot.IsNull ? _allocas.Alloca(result.Type, "retval") : _retSlot;
        _b.Store(result, _retSlot);
        if (_retBlock.IsNull)
        {
            var current = _b.InsertBlock;
            _retBlock = _b.AppendBlock(_fn.Fn, "return");
            _b.PositionAtEnd(_retBlock);
            _b.Ret(_b.Load(result.Type, _retSlot));
            _b.PositionAtEnd(current);
        }
        _b.Br(ThroughFinally(branch, _retBlock));
    }

    private LLVMValueRef _retSlot;
    private LLVMBasicBlockRef _retBlock;

    private void EmitStatement(IOperation operation)
    {
        if (operation is IReturnOperation { Kind: OperationKind.YieldReturn } yieldReturn)
        {
            EmitYieldReturn(yieldReturn);
            return;
        }
        // Captured get/set properties are re-invoked later; ref-returning ones (Span<T>'s indexer) are
        // captured as an address by the general lvalue path below.
        if (operation is IFlowCaptureOperation { Value: IPropertyReferenceOperation { Property.RefKind: RefKind.None } capturedProperty } propertyCapture
            && _cfg!.LvalueCaptures.Contains(propertyCapture.Id))
        {
            _cfg.PropertyCaptures[propertyCapture.Id] = CaptureProperty(capturedProperty);
            return;
        }
        if (operation is IFlowCaptureOperation { Value.Type: not null } lvalue && _cfg!.LvalueCaptures.Contains(lvalue.Id))
        {
            var address = CaptureLvalueAddress(lvalue);
            if (!TryGetCapture(lvalue.Id, out var existing))
                existing = _cfg.Captures[lvalue.Id] = (_allocas.Alloca(L.Ptr, "capture.addr"), TypeOf(lvalue.Value));
            _b.Store(address, existing.Slot);
            return;
        }
        if (operation is IFlowCaptureOperation capture)
        {
            RecordSourceCaptureFlow(capture);
            var value = EmitValue(capture.Value);
            var valueType = TypeOf(capture.Value);
            var (slot, type) = CaptureSlot(capture.Id, valueType);
            if (type is not null && valueType is not null) value = Coerce(value, valueType, type);
            StoreValue(type is null ? value : ToStorage(value, type), slot);
            return;
        }
        _statementOperation = operation; // its value is discarded (a dynamic call may then bind to a void method)
        EmitValue(operation);
        _statementOperation = null;
    }

    private IOperation? _statementOperation;

    private (LLVMValueRef Slot, ITypeSymbol? Type) CaptureSlot(CaptureId id, ITypeSymbol? type)
    {
        if (TryGetCapture(id, out var existing)) return existing;
        var slot = _allocas.Alloca(type is null ? L.Ptr : T.Storage(type), "capture");
        return _cfg!.Captures[id] = (slot, type);
    }

    /// <summary>A flow capture's slot; a filter function reads the ones its parent defined before the try.</summary>
    private bool TryGetCapture(CaptureId id, out (LLVMValueRef Slot, ITypeSymbol? Type) capture)
    {
        if (_cfg!.Captures.TryGetValue(id, out capture)) return true;
        if (_filterParent?._cfg is not { } parentState || !parentState.Captures.TryGetValue(id, out var parentCapture)) return false;
        capture = _cfg.Captures[id] = (ParentValue(parentCapture.Slot), parentCapture.Type);
        return true;
    }

    // ======================================================================================
    // Storage helpers
    // ======================================================================================

    internal LLVMValueRef BoolFromStorageIfNeeded(LLVMValueRef value, ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Boolean && value.Type.IntWidth != 1
            ? _b.ICmp(LLVMIntPredicate.NE, value, L.ConstInt(value.Type, 0))
            : value;

    internal LLVMValueRef LoadValue(LLVMValueRef address, ITypeSymbol type)
    {
        var value = _b.Load(T.Storage(type), address);
        TagDataAccess(value, address);
        return BoolFromStorageIfNeeded(value, type);
    }

    /// <summary>Converts an SSA value to its storage representation (bool: i1 -> i8).</summary>
    internal LLVMValueRef ToStorage(LLVMValueRef value, ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Boolean && value.Type.IntWidth == 1 ? _b.Cast(LLVMOpcode.ZExt, value, L.I8) : value;

    internal void StoreValue(LLVMValueRef storageValue, LLVMValueRef address) => TagDataAccess(_b.Store(storageValue, address), address);

    /// <summary>Alignment guaranteed at an object's payload offset (box +8, task +56): at most the pointer size.</summary>
    private uint PayloadAlignment(ITypeSymbol type) =>
        Math.Min(T.Target.AlignOf(T.Storage(type)), (uint)T.PointerSize);

    internal LLVMValueRef LoadPayload(LLVMValueRef address, ITypeSymbol type)
    {
        var value = _b.Load(T.Storage(type), address);
        Native.LLVMSetAlignment(value, PayloadAlignment(type));
        TagDataAccess(value, address);
        return BoolFromStorageIfNeeded(value, type);
    }

    internal void StorePayload(LLVMValueRef value, LLVMValueRef address, ITypeSymbol type)
    {
        var store = _b.Store(ToStorage(value, type), address);
        Native.LLVMSetAlignment(store, PayloadAlignment(type));
        TagDataAccess(store, address);
    }

    internal LLVMValueRef LocalSlot(ILocalSymbol local)
    {
        if (CapturedAddress(local) is { } captured) return captured;
        if (_slots is not null && _slots.TryGetValue(local, out var slot)) return slot;
        if (local.IsRef) return _b.Load(L.Ptr, RefLocalPointer(local), L.DiscardValueNames ? "" : local.Name); // ref locals hold an address
        if (FilterLocal(local) is { } parentLocal) return parentLocal;
        return LocalStorage(local);
    }

    /// <summary>A (not captured, not ref) local's alloca, created on first use.</summary>
    private LLVMValueRef LocalStorage(ILocalSymbol local)
    {
        if (_slots is not null && _slots.TryGetValue(local, out var slot)) return slot;
        if (_ownLocals is null || !_ownLocals.Contains(local))
            throw CompileError.Unsupported($"closure: local function or lambda capturing '{local.Name}'", local);
        var localSlot = Slots[local] = _allocas.Alloca(T.Storage(S(local.Type)), L.DiscardValueNames ? "" : local.Name);
        _dbg?.Owner.DeclareVariable(_dbg, localSlot, local.Name, S(local.Type), local.Locations.FirstOrDefault(), 0, _entry);
        return localSlot;
    }

    private readonly FunctionDebug? _dbg;

    /// <summary>-g: subsequent instructions get the source position of <paramref name="at"/>.</summary>
    private void SetDebugLocation(IOperation? at)
    {
        if (_dbg is null || at is null || at.Syntax.SyntaxTree.FilePath is not { Length: > 0 }) return;
        var position = at.Syntax.GetLocation().GetLineSpan().StartLinePosition;
        _dbg.SetLocation(_b, position.Line + 1, position.Character + 1);
    }

    private Dictionary<ILocalSymbol, LLVMValueRef>? _refLocals;

    /// <summary>The slot holding a ref local's target address.</summary>
    internal LLVMValueRef RefLocalPointer(ILocalSymbol local) =>
        (_refLocals ??= new(SymbolEqualityComparer.Default)).TryGetValue(local, out var slot) ? slot
        : _refLocals[local] = _filterParent is { } parent ? ParentValue(parent.RefLocalPointer(local)) : _allocas.Alloca(L.Ptr, L.DiscardValueNames ? "" : local.Name + ".ref");

    internal LLVMValueRef ParameterSlot(IParameterSymbol parameter, IOperation at)
    {
        if (CapturedAddress(parameter) is { } captured) return captured;
        if (_slots is not null && _slots.TryGetValue(parameter, out var slot)) return slot;
        if (FilterParameter(parameter) is { } parentSlot) return parentSlot;
        // A primary-constructor parameter referenced from a member: read its captured field.
        if (CapturedParameterField(parameter) is { } field)
            return FieldAddressOn(ThisValue(at), S(field));
        throw CompileError.Unsupported($"closure: local function or lambda capturing parameter '{parameter.Name}'", at);
    }

    // A partial property's backing field (`field`, or a semi-auto `set;`) belongs to one of its two parts.
    internal IFieldSymbol BackingField(IPropertySymbol property) =>
        property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)
                || (f.AssociatedSymbol is not null && (SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property.PartialImplementationPart)
                    || SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property.PartialDefinitionPart))))
        ?? throw CompileError.Unsupported($"property '{property.Name}' without accessor or backing field", property);

    internal LLVMValueRef FieldAddressOn(LLVMValueRef instance, IFieldSymbol field)
    {
        _m.NoteReflectionDataAllField(field);
        if (field.ContainingType.IsValueType)
        {
            var parentUnaligned = _unalignedAddresses is not null && _unalignedAddresses.Contains(instance.Handle);
            if (!field.ContainingType.IsTupleType)
            {
                var structLayout = _m.GetStructLayout(field.ContainingType);
                // Overlapping, packed, or unaligned explicit fields (ModuleCodeGen.ByteOffsetLayout): the CLR's byte offset into the struct.
                if (structLayout.ByteOffset is { } offsets && offsets.TryGetValue(field.OriginalDefinition, out var byteOffset))
                {
                    var fieldStorage = field is { IsFixedSizeBuffer: true, Type: IPointerTypeSymbol bp } ? T.Storage(S(bp.PointedAtType)) : T.Storage(S(field.Type));
                    var fieldAlign = T.Target.AlignOf(fieldStorage);
                    var structAlign = T.Target.AlignOf(structLayout.LlvmType);
                    return DataAddress(_b.InBoundsGep(L.I8, instance, [L.ConstInt(L.I64, byteOffset)]), DataKind.Any,
                        unaligned: parentUnaligned || structAlign < fieldAlign || byteOffset % fieldAlign != 0);
                }
                if (structLayout.FieldIndex.TryGetValue(field.OriginalDefinition, out var fieldIndex))
                    return DataAddress(_b.StructGep(structLayout.LlvmType, instance, fieldIndex, field.Name), DataKind.Any, unaligned: parentUnaligned);
            }
            var (structType, index) = _m.ValueTypeField(field);
            return DataAddress(_b.StructGep(structType, instance, index, field.Name), DataKind.Any, unaligned: parentUnaligned); // the struct may be an array element
        }
        var layout = _m.GetLayout(field.ContainingType);
        if (layout.ByteOffset is { } classOffsets && (classOffsets.TryGetValue(field, out var classByteOffset) || classOffsets.TryGetValue(field.OriginalDefinition, out classByteOffset)))
        {
            var payloadOffset = T.PointerSize + classByteOffset;
            var fieldAlign = T.Target.AlignOf(T.Storage(S(field.Type)));
            var unaligned = T.PointerSize < fieldAlign || payloadOffset % fieldAlign != 0;
            return DataAddress(_b.InBoundsGep(L.I8, instance, [L.ConstInt(L.I64, (long)payloadOffset)]), DataKind.Any, unaligned: unaligned);
        }
        if (!layout.FieldIndex.TryGetValue(field, out var slotIndex) && !layout.FieldIndex.TryGetValue(field.OriginalDefinition, out slotIndex))
            throw CompileError.Unsupported($"field '{field}' not found in the layout of '{layout.Type}'", field);
        return DataAddress(_b.StructGep(layout.InstanceType, instance, slotIndex, field.Name), DataKind.ObjectField, field);
    }

    // ======================================================================================
    // Runtime checks — explicit, because LLVM treats null derefs / sdiv-by-zero as UB
    // ======================================================================================

    private LLVMBasicBlockRef ThrowBlock(string helper)
    {
        // One shared block per helper *and* landing pad: inside a try the throw must be an invoke.
        // Traced: one per call site too, which has its own landing pad (FunctionCodeGen.StackTraces.cs).
        var key = $"{helper}@{_b.UnwindDest.Handle}" + (Traced ? $"#{CurrentTraceSite()}" : "");
        if (_throwBlocks is not null && _throwBlocks.TryGetValue(key, out var block)) return block;
        var current = _b.InsertBlock;
        block = _b.AppendBlock(_fn.Fn, helper["csrt_".Length..]);
        _b.PositionAtEnd(block);
        var f = _m.Runtime(helper, L.Void);
        _b.Call(f.Type, f.Fn, []);
        _b.Unreachable();
        _b.PositionAtEnd(current);
        return (_throwBlocks ??= [])[key] = block;
    }

    /// <summary>Branches to a shared throw block when <paramref name="failed"/> is true.</summary>
    internal void FailIf(LLVMValueRef failed, string helper)
    {
        var ok = _b.AppendBlock(_fn.Fn, "ok");
        var br = _b.CondBr(failed, ThrowBlock(helper), ok);
        MarkBranchUnlikely(br);
        _b.PositionAtEnd(ok);
    }

    internal void NullCheck(LLVMValueRef reference) =>
        FailIf(_b.ICmp(LLVMIntPredicate.EQ, reference, LlvmContext.Null(L.Ptr)), "csrt_throw_null_reference");

    internal LLVMValueRef CallRuntime(string name, LLVMTypeRef ret, LLVMTypeRef[] parameterTypes, params LLVMValueRef[] args)
    {
        // Runtime entry points that moved from C to the C# corelib: call the C# implementation instead.
        if (CoreLibRuntime.TryGet(name, out var moved)) return CallCoreLib(moved.Type, moved.Method, args);
        var f = _m.Runtime(name, ret, parameterTypes);
        return _b.Call(f.Type, f.Fn, args);
    }

    internal LLVMBasicBlockRef NewBlock(string name) => _b.AppendBlock(_fn.Fn, name);

    internal LLVMValueRef NewTemp(LLVMTypeRef type, string name) => _allocas.Alloca(type, name);
}
