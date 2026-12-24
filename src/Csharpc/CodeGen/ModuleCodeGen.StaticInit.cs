using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Static initialization with .NET's timing (ECMA-335 II.10.5.3.3, docs/03-lowering.md):
///
///  * A type with an explicit static constructor runs its static field initializers and then the
///    constructor exactly once, on the first call of one of its static methods or constructors (or,
///    for a struct, instance methods — CoreCLR does that too). Those functions start with a check.
///  * A type with static field initializers only (C# marks it beforefieldinit) is initialized on the
///    first access to one of its static fields — CoreCLR's behavior; method calls don't trigger it.
///    If every initializer is a side-effect-free constant expression, the timing is unobservable
///    and the type is initialized at startup instead, so its fields need no checks.
///
/// Each lazily initialized type has a csrt_ClassInit { i32 state, ptr owner, ptr exception } global
/// (src/runtime/threads.c). The fast path is one acquire load and compare against "done"; the slow
/// path (`__csharpc_cctor_check.T`) runs the initializer through csrt_class_init_begin/end, which
/// serialize threads and let the initializing thread re-enter (cycles see default values, as in
/// .NET). An exception escaping the initializer becomes a TypeInitializationException that is
/// cached and rethrown on every later access, like the CLR does.
/// </summary>
public sealed partial class ModuleCodeGen
{
    public sealed class ClassInit(INamedTypeSymbol type, LLVMValueRef state, LLVMValueRef body, LLVMValueRef arg, bool precise, LoweredFunction? wrapperBody)
    {
        public INamedTypeSymbol Type { get; } = type;
        public LLVMValueRef State { get; } = state;
        public LLVMValueRef Body { get; set; } = body;
        public LLVMValueRef Arg { get; } = arg;
        public bool Precise { get; } = precise;
        public LoweredFunction? WrapperBody { get; } = wrapperBody;
    }

    private readonly Dictionary<INamedTypeSymbol, ClassInit?> _classInits = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<nint, List<ClassInit>> _classInitsByBody = [];
    private readonly Dictionary<ClassInit, LLVMValueRef> _classInitDescs = [];
    private readonly Dictionary<ClassInit, LLVMValueRef> _classInitCompactDescs = [];
    private readonly Queue<ClassInit> _pendingClassInits = new();
    private LLVMValueRef _classInitTable;
    private int _classInitTableScanDone, _classInitLastVisibleCount, _classInitLastInitsCount, _classInitLastHandleCount;
    private readonly List<(LLVMValueRef Mt, INamedTypeSymbol Named, INamedTypeSymbol Mapped)> _deferredClassInitMts = [];
    private readonly List<(LLVMValueRef Mt, ClassInit Init)> _runtimeClassInits = [];
    private LoweredFunction? _classInitSlow;
    private LoweredFunction? _classInitSlowDesc;
    private LoweredFunction? _classInitSlowCompact;
    private bool _pendingClassInitSlow;
    private bool _pendingClassInitSlowDesc;
    private bool _pendingClassInitSlowCompact;

    /// <summary>Layout of csrt.cctor.desc: { state, body, arg } for non-canonical shared generic class-init checks.</summary>
    internal LLVMTypeRef ClassInitDescType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);

    /// <summary>Layout of csrt.cctor.cdesc: { state, arg } when the canonical .cctor body is known at the call site.</summary>
    internal LLVMTypeRef ClassInitCompactDescType => Llvm.Struct(Llvm.Ptr, Llvm.Ptr);

    /// <summary>Shared slow path for every class initializer: csrt_class_init_begin -> csrt_call_catching_void(body, arg) -> end / throw TIE.</summary>
    internal LoweredFunction ClassInitSlow()
    {
        if (_classInitSlow is { } existing) return existing;
        var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var fn = Module.AddFunction("__csharpc_class_init_slow", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        MarkColdForSize(fn);
        _pendingClassInitSlow = true;
        return (_classInitSlow = new LoweredFunction(fn, type)).Value;
    }

    /// <summary>Descriptor-based wrapper around <see cref="ClassInitSlow"/> used by shared generic code when the cctor body varies per instantiation.</summary>
    internal LoweredFunction ClassInitSlowDesc()
    {
        if (_classInitSlowDesc is { } existing) return existing;
        ClassInitSlow();
        var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr);
        var fn = Module.AddFunction("__csharpc_class_init_slow_desc", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        MarkColdForSize(fn);
        _pendingClassInitSlowDesc = true;
        return (_classInitSlowDesc = new LoweredFunction(fn, type)).Value;
    }

    /// <summary>Compact descriptor wrapper around <see cref="ClassInitSlow"/> when the canonical .cctor body is known at the call site.</summary>
    internal LoweredFunction ClassInitSlowCompact()
    {
        if (_classInitSlowCompact is { } existing) return existing;
        ClassInitSlow();
        var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var fn = Module.AddFunction("__csharpc_class_init_slow_compact", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        MarkColdForSize(fn);
        _pendingClassInitSlowCompact = true;
        return (_classInitSlowCompact = new LoweredFunction(fn, type)).Value;
    }

    internal LLVMValueRef ClassInitTypeName(INamedTypeSymbol type) =>
        CString(Mangler.MetadataName(type.OriginalDefinition)); // .NET names the definition (Broken`1); formatted lazily on throw

    internal LLVMValueRef ClassInitTypeName(ClassInit init) => ClassInitTypeName(init.Type);

    /// <summary>Returns the shared canonical .cctor function when every instantiation of <paramref name="canonicalType"/> invokes the same body.</summary>
    internal LLVMValueRef? CanonicalClassInitBody(INamedTypeSymbol canonicalType)
    {
        if (!SharedGenerics) return null;
        var cctors = canonicalType.StaticConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        if (!((IsIlType(canonicalType) || !StaticInitializers(canonicalType.OriginalDefinition).Any()) && cctors is [var singleCctor]))
            return null;
        var mappedCctor = CoreLib.Map(singleCctor);
        if (SharedGenericsInfo.ShareAs(mappedCctor) is not { } canonicalCctor) return null;
        return GetFunction(canonicalCctor).Fn;
    }

    internal LLVMValueRef ClassInitDescriptor(ClassInit init)
    {
        if (_classInitDescs.TryGetValue(init, out var existing)) return existing;
        var desc = Llvm.ConstStruct(init.State, init.Body, init.Arg);
        var g = Module.AddGlobal("csrt.cctor.desc." + Mangler.MetadataName(init.Type), ClassInitDescType, desc, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetUnnamedAddress(g, 2);
        return _classInitDescs[init] = g;
    }

    internal LLVMValueRef ClassInitCompactDescriptor(ClassInit init)
    {
        if (_classInitCompactDescs.TryGetValue(init, out var existing)) return existing;
        var desc = Llvm.ConstStruct(init.State, init.Arg);
        var g = Module.AddGlobal("csrt.cctor.cdesc." + Mangler.MetadataName(init.Type), ClassInitCompactDescType, desc, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetUnnamedAddress(g, 2);
        return _classInitCompactDescs[init] = g;
    }

    /// <summary>The lazy-initialization state of a user type, or null if it needs no checks.</summary>
    public ClassInit? ClassInitFor(INamedTypeSymbol type, IMethodSymbol? caller = null)
    {
        CheckNotCanonical(type, "class initializer");
        // Generic types initialize every instantiation separately (each has its own statics), as the CLR does.
        if (TypeSubstitution.IsGenericContext(type))
        {
            if (TypeSubstitution.IsOpen(type)) return null;
        }
        else type = type.OriginalDefinition;
        var effectiveCaller = caller ?? _currentCaller;
        if (effectiveCaller is not null && !CanTrackPreinitCaller(effectiveCaller))
            ForbidPreinit(type);
        if (_classInits.TryGetValue(type, out var existing))
        {
            if (existing is null) NotePreinitCaller(type, effectiveCaller);
            return existing;
        }
        ClassInit? init = null;
        if (IsIlType(type))
        {
            // IL: the .cctor holds the field initializers too; beforefieldinit decides the trigger.
            if (type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface && HasExplicitStaticConstructor(type))
            {
                if (TryPreinitType(type))
                {
                    NotePreinitCaller(type, effectiveCaller);
                    return null;
                }
                init = CreateClassInit(type, precise: !IlBeforeFieldInit(type));
            }
        }
        else if (TypeSubstitution.IsGenericContext(type) && (IsUserType(type) || CoreLib.IsCoreLib(type))
            && type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
        {
            // A generic instantiation can't be initialized at startup (the instantiations aren't known
            // up front), so even constant initializers run lazily: on first static field access, or on
            // entry to a member when there is an explicit static constructor.
            var precise = HasExplicitStaticConstructor(type);
            if (precise || StaticInitializers(type.OriginalDefinition).Any())
                init = CreateClassInit(type, precise);
        }
        // Interfaces too: their static fields (C# 8+) have initializers and static constructors like classes'.
        else if (IsUserType(type) && !CoreLib.IsCoreLib(type) && type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
        {
            var precise = HasExplicitStaticConstructor(type);
            if (precise || (StaticInitializers(type).Any() && !HasConstantStaticInitializers(type)))
                init = CreateClassInit(type, precise);
        }
        return _classInits[type] = init;
    }

    private static bool HasExplicitStaticConstructor(INamedTypeSymbol type) =>
        type.StaticConstructors.Any(c => !c.IsImplicitlyDeclared);

    /// <summary>Types initialized eagerly at startup: initializers only, all side-effect-free constants.</summary>
    private bool IsEagerlyInitialized(INamedTypeSymbol type) =>
        !HasExplicitStaticConstructor(type) && HasConstantStaticInitializers(type);

    /// <summary>
    /// Whether a canonical generic type needs a lazy class initializer (and whether its trigger is precise, i.e. an explicit
    /// static constructor rather than beforefieldinit), matching <see cref="ClassInitFor"/> without synthesizing any state global.
    /// </summary>
    internal (bool Needed, bool Precise) CanonicalClassInitKind(INamedTypeSymbol type)
    {
        type = CoreLib.TryMap(type) ?? type;
        if (IsIlType(type))
        {
            var needed = type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface && HasExplicitStaticConstructor(type);
            return (needed, needed && !IlBeforeFieldInit(type));
        }
        if (TypeSubstitution.IsGenericContext(type) && (IsUserType(type) || CoreLib.IsCoreLib(type))
            && type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
        {
            var precise = HasExplicitStaticConstructor(type);
            return (precise || StaticInitializers(type.OriginalDefinition).Any(), precise);
        }
        return (false, false);
    }

    /// <summary>Does this function trigger its type's static constructor on entry?</summary>
    public bool TriggersClassInitOnEntry(IMethodSymbol method)
    {
        if (IsNestedFunction(method) || method.MethodKind == MethodKind.StaticConstructor
            || !(method.IsStatic || method.MethodKind == MethodKind.Constructor || method.ContainingType.IsValueType))
            return false;
        if (IsCanonDependent(method.ContainingType))
            return CanonicalClassInitKind(method.ContainingType).Precise;
        return ClassInitFor(method.ContainingType, method) is { Precise: true };
    }

    private IEnumerable<EqualsValueClauseSyntax> StaticInitializers(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            if (!member.IsStatic || member is IFieldSymbol { IsConst: true } || member.IsImplicitlyDeclared) continue;
            var init = member switch
            {
                IFieldSymbol f => f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax v ? v.Initializer : null,
                IPropertySymbol p => p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax pd ? pd.Initializer : null,
                _ => null,
            };
            if (init is not null) yield return init;
        }
    }

    /// <summary>
    /// Every static initializer is a constant, default value, typeof, or an array of those: running
    /// it can't have side effects or observe other types, so when it runs is unobservable.
    /// </summary>
    private bool HasConstantStaticInitializers(INamedTypeSymbol type) =>
        StaticInitializers(type).All(init => ModelFor(init.SyntaxTree).GetOperation(init.Value) is { } op && IsConstantExpression(op));

    private static bool IsConstantExpression(IOperation op) => op switch
    {
        { ConstantValue.HasValue: true } => true,
        IDefaultValueOperation or ITypeOfOperation => true,
        IConversionOperation { OperatorMethod: null } c => IsConstantExpression(c.Operand),
        IArrayCreationOperation a => IsSafeConstantArrayCreation(a),
        IArrayInitializerOperation i => i.ElementValues.All(IsConstantExpression),
        _ => false,
    };

    private static bool IsSafeConstantArrayCreation(IArrayCreationOperation creation)
    {
        const long MaxDim = 1024, MaxElements = 4096;
        long total = 1;
        foreach (var d in creation.DimensionSizes)
        {
            if (!d.ConstantValue.HasValue) return false;
            long dim = d.ConstantValue.Value switch
            {
                sbyte v => v,
                byte v => v,
                short v => v,
                ushort v => v,
                int v => v,
                uint v => v,
                long v => v,
                ulong v when v <= (ulong)MaxDim => (long)v,
                _ => -1,
            };
            if (dim is < 0 or > MaxDim) return false;
            if (dim == 0) total = 0;
            else if (total > MaxElements / dim) return false;
            else total *= dim;
        }
        return creation.Initializer is null || creation.Initializer.ElementValues.All(IsConstantExpression);
    }

    private ClassInit CreateClassInit(INamedTypeSymbol type, bool precise)
    {
        var name = Mangler.MetadataName(type);
        // csrt_ClassInit { i32 state, i32 pad, ptr owner, ptr exception } — a GC root (writable data, .bss).
        var stateType = Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr);
        var state = Module.AddGlobal("csrt.cctor.state." + name, stateType, LlvmContext.Null(stateType), linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(state, 8);

        LLVMValueRef body;
        LLVMValueRef arg;
        LoweredFunction? wrapperBody = null;
        var cctors = type.StaticConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        if ((IsIlType(type) || !StaticInitializers(type.OriginalDefinition).Any()) && cctors is [var singleCctor])
        {
            var mappedCctor = CoreLib.Map(singleCctor);
            if (SharedGenerics && SharedGenericsInfo.ShareAs(mappedCctor) is { } canonicalCctor)
            {
                body = GetFunction(canonicalCctor).Fn;
                arg = MethodDictionary(mappedCctor, canonicalCctor);
            }
            else
            {
                body = GetFunction(mappedCctor).Fn;
                arg = LlvmContext.Null(Llvm.Ptr);
            }
        }
        else
        {
            var bodyType = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
            var bodyFn = Module.AddFunction("__csharpc_cctor_body." + name, bodyType);
            Native.LLVMSetLinkage(bodyFn, LLVMLinkage.Internal);
            Llvm.AddFunctionAttribute(bodyFn, "uwtable", 2);
            MarkColdForSize(bodyFn);
            wrapperBody = new LoweredFunction(bodyFn, bodyType);
            body = bodyFn;
            arg = LlvmContext.Null(Llvm.Ptr);
        }

        var init = new ClassInit(type, state, body, arg, precise, wrapperBody);
        if (!_classInitsByBody.TryGetValue(body.Handle, out var byBody))
            _classInitsByBody[body.Handle] = byBody = [];
        byBody.Add(init);
        if (wrapperBody is not null) _pendingClassInits.Enqueue(init);
        return init;
    }

    private void UpdateClassInitBody(LLVMValueRef oldFn, LLVMValueRef newFn)
    {
        if (oldFn.Handle == newFn.Handle || !_classInitsByBody.Remove(oldFn.Handle, out var list)) return;
        if (!_classInitsByBody.TryGetValue(newFn.Handle, out var dest))
            _classInitsByBody[newFn.Handle] = dest = [];
        foreach (var init in list)
        {
            init.Body = newFn;
            dest.Add(init);
        }
    }

    /// <summary>Emits the bodies of newly referenced class initializers and the shared slow-path helpers; true if any.</summary>
    private bool EmitPendingClassInits()
    {
        var any = false;
        if (_pendingClassInitSlow)
        {
            _pendingClassInitSlow = false;
            any = true;
            EmitClassInitSlowBody();
        }
        if (_pendingClassInitSlowDesc)
        {
            _pendingClassInitSlowDesc = false;
            any = true;
            EmitClassInitSlowDescBody();
        }
        if (_pendingClassInitSlowCompact)
        {
            _pendingClassInitSlowCompact = false;
            any = true;
            EmitClassInitSlowCompactBody();
        }
        while (_pendingClassInits.TryDequeue(out var init))
        {
            any = true;
            Guard(init.Type, () => EmitClassInit(init));
        }
        return any;
    }

    private void EmitClassInit(ClassInit init)
    {
        // The initializer: static field initializers in declaration order, then the static constructor.
        var graphs = InitializerGraphs(init.Type, isStatic: true).ToList();
        var cctors = init.Type.StaticConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        // Generic instantiations lower their (definition's) initializers under the type's substitution.
        new FunctionCodeGen(this, null, init.WrapperBody!.Value, substitution: IsIlType(init.Type) ? null : TypeSubstitution.ForType(init.Type, Compilation),
            initializingType: init.Type).EmitStaticInit(graphs, cctors);
    }

    internal LLVMValueRef ClassInitTable()
    {
        if (_classInitTable.IsNull)
            _classInitTable = Module.AddGlobal("csharpc.cctor_table", Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr), constant: true, linkage: LLVMLinkage.Private);
        return _classInitTable;
    }

    private bool EnsureClassInitTableTypes()
    {
        if (_classInitTable.IsNull) return false;
        // Flush pending class/struct/enum/interface method tables into _typeMts even when TypeInfoTable is unused.
        RegisterKnownMethodTables();
        var added = false;
        bool TryRegister(LLVMValueRef mt, INamedTypeSymbol named, INamedTypeSymbol mapped)
        {
            // RuntimeHelpers.RunClassConstructor can only receive a RuntimeTypeHandle for a type that actually has
            // one at runtime (not a metadata-only or layout-only type). Limiting eager cctor registration to types
            // that are either already class-initialized or reflection-visible with a runtime handle avoids pulling
            // thousands of dead library static constructors into large apps (e.g. ASP.NET Core / Npgsql).
            if (!_runtimeHandleMts.Contains(mt.Handle)) return false;
            if (!_classInits.ContainsKey(mapped) && !_reflectionVisibleTypes.Contains(named)) return false;
            if (ClassInitFor(mapped) is not { } init) return true; // no cctor needed; don't recheck
            NoteClassInit(init.Type);
            _runtimeClassInits.Add((mt, init));
            added = true;
            return true;
        }
        if (_deferredClassInitMts.Count > 0
            && (_reflectionVisibleOrder.Count != _classInitLastVisibleCount
                || _classInits.Count != _classInitLastInitsCount
                || _runtimeHandleMts.Count != _classInitLastHandleCount))
        {
            var write = 0;
            for (var i = 0; i < _deferredClassInitMts.Count; i++)
            {
                var entry = _deferredClassInitMts[i];
                if (!TryRegister(entry.Mt, entry.Named, entry.Mapped))
                    _deferredClassInitMts[write++] = entry;
            }
            if (write < _deferredClassInitMts.Count)
                _deferredClassInitMts.RemoveRange(write, _deferredClassInitMts.Count - write);
        }
        for (; _classInitTableScanDone < _typeMts.Count; _classInitTableScanDone++)
        {
            var (mt, typeObj) = _typeMts[_classInitTableScanDone];
            if (typeObj is not ITypeSymbol ts || IsOpenInstance(ts)) continue;
            if (RealType(ts) is not INamedTypeSymbol named) continue;
            var mapped = CoreLib.Map(named) as INamedTypeSymbol ?? named;
            if (TypeSubstitution.IsOpen(mapped)) continue;
            if (!TryRegister(mt, named, mapped))
                _deferredClassInitMts.Add((mt, named, mapped));
        }
        _classInitLastVisibleCount = _reflectionVisibleOrder.Count;
        _classInitLastInitsCount = _classInits.Count;
        _classInitLastHandleCount = _runtimeHandleMts.Count;
        if (added) ClassInitSlow();
        return added;
    }

    private void FinishClassInitTable()
    {
        if (_classInitTable.IsNull) return;
        var nullPtr = LlvmContext.Null(Llvm.Ptr);
        if (_runtimeClassInits.Count == 0)
        {
            Native.LLVMSetInitializer(_classInitTable, Llvm.ConstStruct(
                Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0),
                nullPtr, nullPtr, nullPtr, nullPtr, nullPtr));
            return;
        }
        var slow = ClassInitSlow().Fn;
        var recordType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var seen = new HashSet<nint>();
        var plainRecords = new List<LLVMValueRef>();
        var sharedRecords = new List<LLVMValueRef>();
        var sharedBodyIdx = new List<LLVMValueRef>();
        var sharedBodies = new List<LLVMValueRef>();
        var bodyMap = new Dictionary<nint, ushort>();
        foreach (var (mt, init) in _runtimeClassInits)
        {
            if (!seen.Add(mt.Handle)) continue;
            if (Native.LLVMIsNull(init.Arg) != 0)
            {
                plainRecords.Add(Llvm.ConstStruct(mt, init.State, init.Body));
            }
            else
            {
                if (!bodyMap.TryGetValue(init.Body.Handle, out var idx))
                {
                    if (sharedBodies.Count > ushort.MaxValue)
                        throw new CompileError("CSLLVM0001", "shared class initializer table exceeded 65535 distinct bodies", null);
                    idx = (ushort)sharedBodies.Count;
                    bodyMap[init.Body.Handle] = idx;
                    sharedBodies.Add(init.Body);
                }
                sharedRecords.Add(Llvm.ConstStruct(mt, init.State, init.Arg));
                sharedBodyIdx.Add(Llvm.ConstUInt(Llvm.I16, idx));
            }
        }
        var plainGlobal = plainRecords.Count > 0 ? TablePart("csharpc.cctor_plain", recordType, plainRecords) : nullPtr;
        var sharedGlobal = sharedRecords.Count > 0 ? TablePart("csharpc.cctor_shared", recordType, sharedRecords) : nullPtr;
        var idxGlobal = sharedBodyIdx.Count > 0 ? TablePart("csharpc.cctor_body_idx", Llvm.I16, sharedBodyIdx) : nullPtr;
        var bodiesGlobal = sharedBodies.Count > 0 ? TablePart("csharpc.cctor_bodies", Llvm.Ptr, sharedBodies) : nullPtr;
        Native.LLVMSetInitializer(_classInitTable, Llvm.ConstStruct(
            Llvm.ConstInt(Llvm.I32, plainRecords.Count), Llvm.ConstInt(Llvm.I32, sharedRecords.Count),
            plainGlobal, sharedGlobal, idxGlobal, bodiesGlobal, slow));
    }

    private void EmitClassInitSlowDescBody()
    {
        var fn = _classInitSlowDesc!.Value.Fn;
        var desc = fn.Param(0);
        var typeName = fn.Param(1);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var state = b.Load(Llvm.Ptr, b.StructGep(ClassInitDescType, desc, 0));
        var body = b.Load(Llvm.Ptr, b.StructGep(ClassInitDescType, desc, 1));
        var arg = b.Load(Llvm.Ptr, b.StructGep(ClassInitDescType, desc, 2));
        var slow = _classInitSlow!.Value;
        b.Call(slow.Type, slow.Fn, [state, body, arg, typeName]);
        b.RetVoid();
    }

    private void EmitClassInitSlowCompactBody()
    {
        var fn = _classInitSlowCompact!.Value.Fn;
        var desc = fn.Param(0);
        var body = fn.Param(1);
        var typeName = fn.Param(2);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var state = b.Load(Llvm.Ptr, b.StructGep(ClassInitCompactDescType, desc, 0));
        var arg = b.Load(Llvm.Ptr, b.StructGep(ClassInitCompactDescType, desc, 1));
        var slow = _classInitSlow!.Value;
        b.Call(slow.Type, slow.Fn, [state, body, arg, typeName]);
        b.RetVoid();
    }

    private void EmitClassInitSlowBody()
    {
        var fn = _classInitSlow!.Value.Fn;
        var state = fn.Param(0);
        var body = fn.Param(1);
        var arg = fn.Param(2);
        var typeName = fn.Param(3);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var run = b.AppendBlock(fn, "run");
        var done = b.AppendBlock(fn, "done");
        var failed = b.AppendBlock(fn, "failed");
        var other = b.AppendBlock(fn, "other");
        var begin = Runtime("csrt_class_init_begin", Llvm.I32, Llvm.Ptr);
        var status = b.Call(begin.Type, begin.Fn, [state]);
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, status, Llvm.ConstInt(Llvm.I32, 0)), run, other);
        b.PositionAtEnd(other);
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, status, Llvm.ConstInt(Llvm.I32, 2)), failed, done);

        b.PositionAtEnd(run);
        EmitCallCatchingHelpers(); // the module's definition catches C# exceptions (the runtime's weak one can't)
        var catching = Runtime("csrt_call_catching_void", Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var exception = b.Call(catching.Type, catching.Fn, [body, arg]);
        var end = Runtime("csrt_class_init_end", Llvm.Void, Llvm.Ptr, Llvm.Ptr);
        var threw = b.AppendBlock(fn, "threw");
        var succeeded = b.AppendBlock(fn, "succeeded");
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, exception, LlvmContext.Null(Llvm.Ptr)), succeeded, threw);
        b.PositionAtEnd(succeeded);
        b.Call(end.Type, end.Fn, [state, LlvmContext.Null(Llvm.Ptr)]);
        b.Br(done);

        b.PositionAtEnd(threw);
        var tieType = Compilation.GetTypeByMetadataName("System.TypeInitializationException")!;
        var layout = GetLayout(tieType);
        var fmtMsg = Runtime("csrt_type_init_message", Llvm.Ptr, Llvm.Ptr);
        var message = b.Call(fmtMsg.Type, fmtMsg.Fn, [typeName]);
        var alloc = Runtime("csrt_alloc", Llvm.Ptr, Llvm.Ptr, Llvm.I64);
        NoteConstructed(layout.MethodTable);
        var tie = b.Call(alloc.Type, alloc.Fn, [layout.MethodTable, Llvm.ConstInt(Llvm.I64, (long)layout.InstanceSize)]);
        var exceptionInit = Runtime("csrt_exception_init", Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        b.Call(exceptionInit.Type, exceptionInit.Fn, [tie, message, exception, LlvmContext.Null(Llvm.Ptr)]);
        b.Call(end.Type, end.Fn, [state, tie]);
        var throwObject = Runtime("csrt_throw_object", Llvm.Void, Llvm.Ptr);
        b.Call(throwObject.Type, throwObject.Fn, [tie]);
        b.Unreachable();

        b.PositionAtEnd(failed);
        // Every later access rethrows the same TypeInitializationException.
        var cached = b.Load(Llvm.Ptr, b.StructGep(Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr), state, 3));
        b.Call(throwObject.Type, throwObject.Fn, [cached]);
        b.Unreachable();

        b.PositionAtEnd(done);
        b.RetVoid();
    }
}
