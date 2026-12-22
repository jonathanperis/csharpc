using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Compile-time static constructor preinitialization (ILCompiler's <c>TypePreinit</c>) for user IL types whose
/// <c>.cctor</c> is pure and whose escaping static values are scalars, strings, or deeply immutable class instances:
/// <list type="bullet">
/// <item>Non-escaping temporary allocations inside <c>.cctor</c> (e.g. helper objects) live only inside the
/// bounded interpreter and never allocate a <c>MethodTable</c> or mark the helper type constructed.</item>
/// <item>Escaping class instances are emitted as constant frozen LLVM globals (<c>align 8</c>) in <c>.rodata</c>
/// (safe under csrt's GC, <c>GetHashCode</c>, <c>ToString</c>, and <c>Monitor</c>) only when every instance field
/// in their class hierarchy is unmodifiable and unreflected.</item>
/// <item>Demand-driven invalidation (monotone, reusing <see cref="PrepareRelowerIfPending"/>): any later
/// <c>stsfld</c>/<c>ldsflda</c> outside the declaring <c>.cctor</c>, <c>stfld</c>/<c>ldflda</c> outside the declaring
/// <c>.ctor</c> (including <c>init</c> property setters), or field reflection (<c>DamFields</c>) invalidates dependent
/// preinits, resets their static field globals back to zero/null, emits the real <c>.cctor</c>, and re-lowers callers.</item>
/// </list>
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int PreinitMaxSteps = 512;
    private const int PreinitMaxCallDepth = 8;

    private enum PreinitValueKind : byte { Null, Int32, Int64, Float, Double, NativeInt, String, Object }

    private readonly struct PreinitValue
    {
        public PreinitValueKind Kind { get; init; }
        public long Bits { get; init; }
        public double Real { get; init; }
        public string? Str { get; init; }
        public PreinitObject? Obj { get; init; }

        public static readonly PreinitValue Null = new() { Kind = PreinitValueKind.Null };
        public static PreinitValue FromI32(int v) => new() { Kind = PreinitValueKind.Int32, Bits = v };
        public static PreinitValue FromI64(long v) => new() { Kind = PreinitValueKind.Int64, Bits = v };
        public static PreinitValue FromF32(float v) => new() { Kind = PreinitValueKind.Float, Real = v };
        public static PreinitValue FromF64(double v) => new() { Kind = PreinitValueKind.Double, Real = v };
        public static PreinitValue FromNint(long v) => new() { Kind = PreinitValueKind.NativeInt, Bits = v };
        public static PreinitValue FromString(string s) => new() { Kind = PreinitValueKind.String, Str = s };
        public static PreinitValue FromObject(PreinitObject o) => new() { Kind = PreinitValueKind.Object, Obj = o };

        public bool IsTruthy => Kind switch
        {
            PreinitValueKind.Null => false,
            PreinitValueKind.Int32 or PreinitValueKind.Int64 or PreinitValueKind.NativeInt => Bits != 0,
            PreinitValueKind.String => Str is not null,
            PreinitValueKind.Object => Obj is not null,
            _ => Real != 0,
        };
    }

    private sealed class PreinitObject(INamedTypeSymbol type)
    {
        public INamedTypeSymbol Type { get; } = type;
        public Dictionary<IFieldSymbol, PreinitValue> Fields { get; } = new(SymbolEqualityComparer.Default);
        public bool IsFrozen { get; set; }
    }

    private sealed class PreinitRecord
    {
        public required INamedTypeSymbol Type { get; init; }
        public Dictionary<IFieldSymbol, PreinitValue> StaticValues { get; } = new(SymbolEqualityComparer.Default);
        public List<(IFieldSymbol Field, LLVMValueRef Global)> InitializedStatics { get; } = [];
        public List<(PreinitObject Obj, LLVMValueRef Global)> OwnedFrozenObjects { get; } = [];
        public HashSet<IMethodSymbol> DependentCallers { get; } = new(SymbolEqualityComparer.Default);
    }

    private sealed class PreinitDeps
    {
        public HashSet<IFieldSymbol> ReadStaticFields { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<INamedTypeSymbol> FrozenObjectClasses { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<INamedTypeSymbol> PreinitedTypeDeps { get; } = new(SymbolEqualityComparer.Default);
    }

    private readonly Dictionary<INamedTypeSymbol, PreinitRecord> _preinitedTypes = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<PreinitObject, LLVMValueRef> _frozenObjectGlobals = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<INamedTypeSymbol> _forbiddenPreinits = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _preinitInProgress = new(SymbolEqualityComparer.Default);

    // Observed mutations and reflection: monotone sets that trigger invalidation of any dependent preinits.
    private readonly HashSet<IFieldSymbol> _modifiedStaticFields = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IFieldSymbol> _modifiedStaticFieldDefs = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IFieldSymbol> _modifiedInstanceFields = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IFieldSymbol> _modifiedInstanceFieldDefs = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _reflectedFieldTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _reflectedFieldTypeDefs = new(SymbolEqualityComparer.Default);

    // Reverse dependency indexes: field/class/type -> preinited types to invalidate.
    private readonly Dictionary<IFieldSymbol, HashSet<INamedTypeSymbol>> _staticFieldPreinitWatchers = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IFieldSymbol, HashSet<INamedTypeSymbol>> _staticFieldDefPreinitWatchers = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>> _frozenClassPreinitWatchers = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>> _frozenClassDefPreinitWatchers = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>> _typePreinitDependents = new(SymbolEqualityComparer.Default);

    private static IFieldSymbol NormalizeFieldKey(IFieldSymbol field) =>
        TypeSubstitution.IsGenericContext(field.ContainingType) ? field : field.OriginalDefinition;

    private INamedTypeSymbol NormalizePreinitType(INamedTypeSymbol type)
    {
        var mapped = CoreLib.TryMap(type) ?? type;
        return TypeSubstitution.IsGenericContext(mapped) ? mapped : mapped.OriginalDefinition;
    }

    internal bool CanTrackPreinitCaller(IMethodSymbol caller) =>
        IsIlMethod(caller) && !CoreLib.IsCoreLib(caller) && !IsCanonDependentMethod(caller)
        && _functions.ContainsKey(caller);

    /// <summary>Records that <paramref name="caller"/> observed <paramref name="type"/> as preinitialized.</summary>
    internal void NotePreinitCaller(INamedTypeSymbol type, IMethodSymbol? caller)
    {
        type = NormalizePreinitType(type);
        if (caller is null || !_preinitedTypes.TryGetValue(type, out var record)) return;
        if (!CanTrackPreinitCaller(caller))
        {
            InvalidatePreinit(type);
            return;
        }
        record.DependentCallers.Add(caller);
    }

    /// <summary>Prevents <paramref name="type"/> from staying preinitialized (e.g. shared generic dictionary slot).</summary>
    internal void ForbidPreinit(INamedTypeSymbol type)
    {
        type = NormalizePreinitType(type);
        if (_preinitedTypes.ContainsKey(type)) InvalidatePreinit(type);
        else _forbiddenPreinits.Add(type);
    }

    /// <summary>Records a static field write or address-take outside the declaring type's own static constructor.</summary>
    internal void NoteStaticFieldModified(IFieldSymbol field, IMethodSymbol? accessor)
    {
        var mapped = CoreLib.Map(field);
        var key = NormalizeFieldKey(mapped);
        if (accessor is { MethodKind: MethodKind.StaticConstructor }
            && SymbolEqualityComparer.Default.Equals(NormalizePreinitType(accessor.ContainingType), NormalizePreinitType(key.ContainingType)))
            return;
        if (IsCanonDependent(mapped.ContainingType))
        {
            var def = mapped.OriginalDefinition;
            if (_modifiedStaticFieldDefs.Add(def) && _staticFieldDefPreinitWatchers.Remove(def, out var defDeps))
                foreach (var dep in defDeps.ToList()) InvalidatePreinit(dep);
            return;
        }
        if (!_modifiedStaticFields.Add(key)) return;
        if (_staticFieldPreinitWatchers.Remove(key, out var dependents))
            foreach (var dep in dependents.ToList()) InvalidatePreinit(dep);
    }

    /// <summary>Records an instance field write or address-take outside the declaring class's own instance constructors on <c>this</c>.</summary>
    internal void NoteInstanceFieldModified(IFieldSymbol field, IMethodSymbol? accessor, bool onThis = false)
    {
        var mapped = CoreLib.Map(field);
        var key = NormalizeFieldKey(mapped);
        var owner = NormalizePreinitType(key.ContainingType);
        if (onThis && accessor is { MethodKind: MethodKind.Constructor }
            && SymbolEqualityComparer.Default.Equals(NormalizePreinitType(accessor.ContainingType), owner))
            return;
        if (IsCanonDependent(mapped.ContainingType))
        {
            var fieldDef = mapped.OriginalDefinition;
            var ownerDef = owner.OriginalDefinition;
            _modifiedInstanceFieldDefs.Add(fieldDef);
            if (_frozenClassDefPreinitWatchers.Remove(ownerDef, out var defDeps))
                foreach (var dep in defDeps.ToList()) InvalidatePreinit(dep);
            return;
        }
        if (!_modifiedInstanceFields.Add(key)) return;
        if (_frozenClassPreinitWatchers.Remove(owner, out var dependents))
            foreach (var dep in dependents.ToList()) InvalidatePreinit(dep);
    }

    /// <summary>Records that fields of <paramref name="type"/> (and its bases) are exposed to reflection.</summary>
    internal void NoteFieldsReflected(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named) return;
        if (named.IsGenericType)
        {
            for (var curDef = NormalizePreinitType(named.OriginalDefinition);
                 curDef is not null && curDef.SpecialType != SpecialType.System_Object && curDef.IsGenericType;
                 curDef = curDef.BaseType is { } b ? NormalizePreinitType(b.OriginalDefinition) : null)
            {
                if (!_reflectedFieldTypeDefs.Add(curDef)) continue;
                if (_frozenClassDefPreinitWatchers.Remove(curDef, out var defFrozenDeps))
                    foreach (var dep in defFrozenDeps.ToList()) InvalidatePreinit(dep);
                foreach (var f in curDef.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsStatic && !f.IsConst))
                {
                    var fkDef = CoreLib.Map(f).OriginalDefinition;
                    if (_staticFieldDefPreinitWatchers.Remove(fkDef, out var defStaticDeps))
                        foreach (var dep in defStaticDeps.ToList()) InvalidatePreinit(dep);
                }
            }
        }
        if (TypeSubstitution.IsOpen(named) || IsCanonDependent(named)) return;
        for (var cur = NormalizePreinitType(named); cur is not null && cur.SpecialType != SpecialType.System_Object;
             cur = cur.BaseType is { } b ? NormalizePreinitType(b) : null)
        {
            if (!_reflectedFieldTypes.Add(cur)) continue;
            if (_frozenClassPreinitWatchers.Remove(cur, out var frozenDeps))
                foreach (var dep in frozenDeps.ToList()) InvalidatePreinit(dep);
            foreach (var f in cur.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsStatic && !f.IsConst))
            {
                var fk = NormalizeFieldKey(CoreLib.Map(f));
                if (_staticFieldPreinitWatchers.Remove(fk, out var staticDeps))
                    foreach (var dep in staticDeps.ToList()) InvalidatePreinit(dep);
            }
        }
    }

    /// <summary>
    /// Invalidates a previously preinitialized type: restores zero initializers and recreates its real
    /// <c>ClassInit</c> before invalidating dependents (so no dependent initializer sees it cached as
    /// preinitialized), then deletes its orphaned frozen globals once dependents drop their references.
    /// </summary>
    private void InvalidatePreinit(INamedTypeSymbol type)
    {
        type = NormalizePreinitType(type);
        _forbiddenPreinits.Add(type);
        if (!_preinitedTypes.Remove(type, out var record)) return;
        _classInits.Remove(type);

        foreach (var (field, global) in record.InitializedStatics)
            Native.LLVMSetInitializer(global, LlvmContext.Null(Types.Storage(field.Type)));

        // Restore the real ClassInit immediately before cascading invalidation to dependents.
        if (!_methodTablesFinished)
        {
            _classInitTableScanDone = 0;
            if (ClassInitFor(type) is { } realInit) NoteClassInit(realInit.Type);
        }

        foreach (var caller in record.DependentCallers)
        {
            if (!_functions.ContainsKey(caller) || !_relowerPending.Add(caller)) continue;
            _pendingInstantiations.Enqueue(caller);
        }

        // Invalidate dependent preinits before deleting owned frozen globals so downstream statics
        // and wrapper globals drop their references to our frozen objects first.
        if (_typePreinitDependents.Remove(type, out var dependents))
            foreach (var dep in dependents.ToList()) InvalidatePreinit(dep);

        for (var i = record.OwnedFrozenObjects.Count - 1; i >= 0; i--)
        {
            var (obj, frozen) = record.OwnedFrozenObjects[i];
            _frozenObjectGlobals.Remove(obj);
            obj.IsFrozen = false;
            if (Native.LLVMGetFirstUse(frozen) == 0) Native.LLVMDeleteGlobal(frozen);
        }
    }

    /// <summary>Attempts to preinitialize an IL type's static constructor at compile time. Returns true on success.</summary>
    private bool TryPreinitType(INamedTypeSymbol type)
    {
        type = NormalizePreinitType(type);
        if (_preinitedTypes.ContainsKey(type)) return true;
        if (MainIl is null || _methodTablesFinished || (Debug is not null && !Optimized)) return false;
        if (_forbiddenPreinits.Contains(type) || _preinitInProgress.Contains(type)) return false;
        if (!IsIlType(type) || CoreLib.IsCoreLib(type) || IsFrameworkAssemblySymbol(type)) return false;
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || TypeSubstitution.IsOpen(type) || IsCanonDependent(type)) return false;

        var cctors = type.StaticConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        if (cctors is not [var cctor]) return false;
        var mappedCctor = CoreLib.Map(cctor);
        if (Il.OwnerOf(mappedCctor) is not { } owner || owner.IsCoreLib || IsFrameworkAssemblySymbol(mappedCctor)) return false;
        if (owner.Body(mappedCctor) is not { } body || !body.ExceptionRegions.IsEmpty) return false;

        _preinitInProgress.Add(type);
        var deps = new PreinitDeps();
        var writtenStatics = new Dictionary<IFieldSymbol, PreinitValue>(SymbolEqualityComparer.Default);
        var steps = 0;
        bool ok;
        try
        {
            ok = InterpretPreinitMethod(type, owner, mappedCctor, body, [], writtenStatics, deps, ref steps, depth: 0, out _);
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException or CompileError)
        {
            ok = false;
        }
        finally
        {
            _preinitInProgress.Remove(type);
        }

        if (!ok || !ValidateEscapingValues(writtenStatics, deps))
        {
            _forbiddenPreinits.Add(type);
            return false;
        }

        return CommitPreinit(type, writtenStatics, deps);
    }

    private bool InterpretPreinitMethod(
        INamedTypeSymbol preinitType,
        IlAssembly owner,
        IMethodSymbol method,
        MethodBodyBlock body,
        PreinitValue[] args,
        Dictionary<IFieldSymbol, PreinitValue> writtenStatics,
        PreinitDeps deps,
        ref int steps,
        int depth,
        out PreinitValue returnValue)
    {
        returnValue = PreinitValue.Null;
        if (depth > PreinitMaxCallDepth || !body.ExceptionRegions.IsEmpty) return false;
        var instructions = IlDecoder.Decode(body.GetILReader());
        var indexOf = new Dictionary<int, int>(instructions.Length);
        for (var k = 0; k < instructions.Length; k++) indexOf[instructions[k].Offset] = k;

        var ctx = IlGenericContext.For(method);
        var locals = InitializePreinitLocals(owner, body, ctx);
        var stack = new Stack<PreinitValue>();

        for (var i = 0; i < instructions.Length;)
        {
            if (++steps > PreinitMaxSteps) return false;
            var ins = instructions[i];
            var op = ins.OpCode;
            switch (op)
            {
                case ILOpCode.Nop:
                    i++;
                    break;
                case ILOpCode.Ldnull:
                    stack.Push(PreinitValue.Null);
                    i++;
                    break;
                case ILOpCode.Ldc_i4_m1: stack.Push(PreinitValue.FromI32(-1)); i++; break;
                case ILOpCode.Ldc_i4_0: stack.Push(PreinitValue.FromI32(0)); i++; break;
                case ILOpCode.Ldc_i4_1: stack.Push(PreinitValue.FromI32(1)); i++; break;
                case ILOpCode.Ldc_i4_2: stack.Push(PreinitValue.FromI32(2)); i++; break;
                case ILOpCode.Ldc_i4_3: stack.Push(PreinitValue.FromI32(3)); i++; break;
                case ILOpCode.Ldc_i4_4: stack.Push(PreinitValue.FromI32(4)); i++; break;
                case ILOpCode.Ldc_i4_5: stack.Push(PreinitValue.FromI32(5)); i++; break;
                case ILOpCode.Ldc_i4_6: stack.Push(PreinitValue.FromI32(6)); i++; break;
                case ILOpCode.Ldc_i4_7: stack.Push(PreinitValue.FromI32(7)); i++; break;
                case ILOpCode.Ldc_i4_8: stack.Push(PreinitValue.FromI32(8)); i++; break;
                case ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4:
                    stack.Push(PreinitValue.FromI32((int)ins.Int));
                    i++;
                    break;
                case ILOpCode.Ldc_i8:
                    stack.Push(PreinitValue.FromI64(ins.Int));
                    i++;
                    break;
                case ILOpCode.Ldc_r4:
                    stack.Push(PreinitValue.FromF32((float)ins.Real));
                    i++;
                    break;
                case ILOpCode.Ldc_r8:
                    stack.Push(PreinitValue.FromF64(ins.Real));
                    i++;
                    break;
                case ILOpCode.Ldstr:
                    stack.Push(PreinitValue.FromString(owner.UserString(ins.Token)));
                    i++;
                    break;
                case ILOpCode.Dup:
                    if (stack.Count == 0) return false;
                    stack.Push(stack.Peek());
                    i++;
                    break;
                case ILOpCode.Pop:
                    if (stack.Count == 0) return false;
                    stack.Pop();
                    i++;
                    break;
                case ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3 or ILOpCode.Ldarg_s or ILOpCode.Ldarg:
                {
                    var idx = op switch { ILOpCode.Ldarg_0 => 0, ILOpCode.Ldarg_1 => 1, ILOpCode.Ldarg_2 => 2, ILOpCode.Ldarg_3 => 3, _ => (int)ins.Int };
                    if ((uint)idx >= (uint)args.Length) return false;
                    stack.Push(args[idx]);
                    i++;
                    break;
                }
                case ILOpCode.Starg_s or ILOpCode.Starg:
                {
                    var idx = (int)ins.Int;
                    if ((uint)idx >= (uint)args.Length || stack.Count == 0) return false;
                    args[idx] = stack.Pop();
                    i++;
                    break;
                }
                case ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc:
                {
                    var idx = op switch { ILOpCode.Ldloc_0 => 0, ILOpCode.Ldloc_1 => 1, ILOpCode.Ldloc_2 => 2, ILOpCode.Ldloc_3 => 3, _ => (int)ins.Int };
                    if ((uint)idx >= (uint)locals.Length) return false;
                    stack.Push(locals[idx]);
                    i++;
                    break;
                }
                case ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 or ILOpCode.Stloc_s or ILOpCode.Stloc:
                {
                    var idx = op switch { ILOpCode.Stloc_0 => 0, ILOpCode.Stloc_1 => 1, ILOpCode.Stloc_2 => 2, ILOpCode.Stloc_3 => 3, _ => (int)ins.Int };
                    if ((uint)idx >= (uint)locals.Length || stack.Count == 0) return false;
                    locals[idx] = stack.Pop();
                    i++;
                    break;
                }
                case ILOpCode.Br or ILOpCode.Br_s:
                    if (!indexOf.TryGetValue(ins.Target, out i)) return false;
                    break;
                case ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s:
                {
                    if (stack.Count == 0) return false;
                    var truthy = stack.Pop().IsTruthy;
                    var take = op is ILOpCode.Brtrue or ILOpCode.Brtrue_s ? truthy : !truthy;
                    if (!take) { i++; break; }
                    if (!indexOf.TryGetValue(ins.Target, out i)) return false;
                    break;
                }
                case ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s
                    or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s
                    or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
                    or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
                    or ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s:
                {
                    if (stack.Count < 2) return false;
                    var r = stack.Pop();
                    var l = stack.Pop();
                    if (!TryEvalPreinitBranchCmp(op, l, r, out var take)) return false;
                    if (!take) { i++; break; }
                    if (!indexOf.TryGetValue(ins.Target, out i)) return false;
                    break;
                }
                case ILOpCode.Add or ILOpCode.Sub or ILOpCode.Mul or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor
                    or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un
                    or ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un:
                {
                    if (stack.Count < 2) return false;
                    var r = stack.Pop();
                    var l = stack.Pop();
                    if (!TryEvalPreinitBinary(op, l, r, out var res)) return false;
                    stack.Push(res);
                    i++;
                    break;
                }
                case ILOpCode.Neg or ILOpCode.Not or ILOpCode.Conv_i1 or ILOpCode.Conv_u1 or ILOpCode.Conv_i2 or ILOpCode.Conv_u2
                    or ILOpCode.Conv_i4 or ILOpCode.Conv_u4 or ILOpCode.Conv_i8 or ILOpCode.Conv_u8 or ILOpCode.Conv_i or ILOpCode.Conv_u:
                {
                    if (stack.Count == 0) return false;
                    var v = stack.Pop();
                    if (!TryEvalPreinitUnary(op, v, out var res)) return false;
                    stack.Push(res);
                    i++;
                    break;
                }
                case ILOpCode.Ldsfld:
                {
                    if (owner.ResolveMember(ins.Token, ctx) is not IFieldSymbol rawField || !rawField.IsStatic) return false;
                    var field = NormalizeFieldKey(CoreLib.Map(rawField));
                    if (IsThreadStatic(field)) return false;
                    var fieldOwner = NormalizePreinitType(field.ContainingType);
                    if (SymbolEqualityComparer.Default.Equals(fieldOwner, preinitType))
                    {
                        stack.Push(writtenStatics.TryGetValue(field, out var ownVal) ? ownVal : DefaultPreinitValue(field.Type));
                    }
                    else
                    {
                        if (_modifiedStaticFields.Contains(field) || _modifiedStaticFieldDefs.Contains(field.OriginalDefinition)
                            || _reflectedFieldTypes.Contains(fieldOwner)
                            || (fieldOwner.IsGenericType && _reflectedFieldTypeDefs.Contains(fieldOwner.OriginalDefinition)))
                            return false;
                        deps.ReadStaticFields.Add(field);
                        if (HasExplicitStaticConstructor(fieldOwner))
                        {
                            if (!TryPreinitType(fieldOwner)) return false;
                            deps.PreinitedTypeDeps.Add(fieldOwner);
                            var otherVal = _preinitedTypes[fieldOwner].StaticValues.TryGetValue(field, out var sv)
                                ? sv : DefaultPreinitValue(field.Type);
                            stack.Push(otherVal);
                        }
                        else if (IsIlType(fieldOwner) && !CoreLib.IsCoreLib(fieldOwner) && !IsFrameworkAssemblySymbol(fieldOwner))
                        {
                            stack.Push(DefaultPreinitValue(field.Type));
                        }
                        else return false;
                    }
                    i++;
                    break;
                }
                case ILOpCode.Stsfld:
                {
                    if (stack.Count == 0 || owner.ResolveMember(ins.Token, ctx) is not IFieldSymbol rawField || !rawField.IsStatic) return false;
                    var field = NormalizeFieldKey(CoreLib.Map(rawField));
                    if (IsThreadStatic(field)) return false;
                    var fieldOwner = NormalizePreinitType(field.ContainingType);
                    if (!SymbolEqualityComparer.Default.Equals(fieldOwner, preinitType)) return false;
                    writtenStatics[field] = CoercePreinitValue(stack.Pop(), field.Type);
                    i++;
                    break;
                }
                case ILOpCode.Ldfld:
                {
                    if (stack.Count == 0 || owner.ResolveMember(ins.Token, ctx) is not IFieldSymbol rawField || rawField.IsStatic) return false;
                    var recv = stack.Pop();
                    if (recv.Kind != PreinitValueKind.Object || recv.Obj is null) return false;
                    var field = NormalizeFieldKey(CoreLib.Map(rawField));
                    stack.Push(recv.Obj.Fields.TryGetValue(field, out var fv) ? fv : DefaultPreinitValue(field.Type));
                    i++;
                    break;
                }
                case ILOpCode.Stfld:
                {
                    if (stack.Count < 2 || owner.ResolveMember(ins.Token, ctx) is not IFieldSymbol rawField || rawField.IsStatic) return false;
                    var val = stack.Pop();
                    var recv = stack.Pop();
                    if (recv.Kind != PreinitValueKind.Object || recv.Obj is null || recv.Obj.IsFrozen) return false;
                    var field = NormalizeFieldKey(CoreLib.Map(rawField));
                    recv.Obj.Fields[field] = CoercePreinitValue(val, field.Type);
                    i++;
                    break;
                }
                case ILOpCode.Newobj:
                {
                    if (owner.ResolveMember(ins.Token, ctx) is not IMethodSymbol rawCtor) return false;
                    var ctor = CoreLib.Map(rawCtor);
                    var cls = NormalizePreinitType(ctor.ContainingType);
                    if (cls.TypeKind != TypeKind.Class || cls.IsAbstract || cls.IsStatic || cls.IsAnonymousType || TypeSubstitution.IsOpen(cls) || IsCanonDependent(cls))
                        return false;
                    if (cls.SpecialType == SpecialType.System_Object && ctor.Parameters.IsEmpty)
                    {
                        stack.Push(PreinitValue.FromObject(cls.OriginalDefinition is { } objCls ? new PreinitObject(objCls) : throw new InvalidOperationException()));
                        i++;
                        break;
                    }
                    if (!IsIlType(cls) || CoreLib.IsCoreLib(cls) || IsFrameworkAssemblySymbol(cls) || IsLibraryException(cls) || HasFinalizer(cls))
                        return false;
                    if (!SymbolEqualityComparer.Default.Equals(cls, preinitType) && HasExplicitStaticConstructor(cls) && !IlBeforeFieldInit(cls))
                    {
                        if (!TryPreinitType(cls)) return false;
                        deps.PreinitedTypeDeps.Add(cls);
                    }
                    var paramCount = ctor.Parameters.Length;
                    if (stack.Count < paramCount) return false;
                    var callArgs = new PreinitValue[1 + paramCount];
                    for (var a = paramCount - 1; a >= 0; a--) callArgs[1 + a] = stack.Pop();
                    var obj = new PreinitObject(cls);
                    callArgs[0] = PreinitValue.FromObject(obj);
                    if (Il.OwnerOf(ctor) is not { } ctorOwner || ctorOwner.Body(ctor) is not { } ctorBody) return false;
                    if (!InterpretPreinitMethod(preinitType, ctorOwner, ctor, ctorBody, callArgs, writtenStatics, deps, ref steps, depth + 1, out _))
                        return false;
                    stack.Push(PreinitValue.FromObject(obj));
                    i++;
                    break;
                }
                case ILOpCode.Call or ILOpCode.Callvirt:
                {
                    if (owner.ResolveMember(ins.Token, ctx) is not IMethodSymbol rawCallee) return false;
                    var callee = CoreLib.Map(rawCallee);
                    var argCount = callee.Parameters.Length + (callee.IsStatic ? 0 : 1);
                    if (stack.Count < argCount) return false;
                    var callArgs = new PreinitValue[argCount];
                    for (var a = argCount - 1; a >= 0; a--) callArgs[a] = stack.Pop();

                    // System.Object..ctor() base call in constructors is a pure no-op.
                    if (callee is { MethodKind: MethodKind.Constructor, ContainingType.SpecialType: SpecialType.System_Object, Parameters.IsEmpty: true })
                    {
                        if (callArgs[0].Kind != PreinitValueKind.Object || callArgs[0].Obj is null) return false;
                        i++;
                        break;
                    }
                    if (!callee.IsStatic)
                    {
                        if (op == ILOpCode.Callvirt && (callArgs[0].Kind != PreinitValueKind.Object || callArgs[0].Obj is null))
                            return false;
                        if (op == ILOpCode.Callvirt && (callee.IsVirtual || callee.IsOverride || callee.IsAbstract))
                        {
                            if (callArgs[0].Obj is not { } recvObj) return false;
                            if (ResolveSlot(recvObj.Type, ClassLayout.RootOf(callee)) is not { } resolved) return false;
                            callee = CoreLib.Map(resolved);
                        }
                    }
                    else
                    {
                        var calleeOwner = NormalizePreinitType(callee.ContainingType);
                        if (!SymbolEqualityComparer.Default.Equals(calleeOwner, preinitType) && HasExplicitStaticConstructor(calleeOwner) && !IlBeforeFieldInit(calleeOwner))
                        {
                            if (!TryPreinitType(calleeOwner)) return false;
                            deps.PreinitedTypeDeps.Add(calleeOwner);
                        }
                    }
                    if (callee.IsAbstract || IsExternal(callee) || IsPInvoke(callee)) return false;
                    if (Il.OwnerOf(callee) is not { } calleeOwnerAsm || calleeOwnerAsm.IsCoreLib || IsFrameworkAssemblySymbol(callee)) return false;
                    if (calleeOwnerAsm.Body(callee) is not { } calleeBody) return false;
                    if (!InterpretPreinitMethod(preinitType, calleeOwnerAsm, callee, calleeBody, callArgs, writtenStatics, deps, ref steps, depth + 1, out var retVal))
                        return false;
                    if (!callee.ReturnsVoid) stack.Push(retVal);
                    i++;
                    break;
                }
                case ILOpCode.Ret:
                    if (method.ReturnsVoid) { returnValue = PreinitValue.Null; return stack.Count == 0; }
                    if (stack.Count != 1) return false;
                    returnValue = stack.Pop();
                    return true;
                default:
                    return false;
            }
        }
        return false;
    }

    private static PreinitValue[] InitializePreinitLocals(IlAssembly owner, MethodBodyBlock body, IlGenericContext ctx)
    {
        if (body.LocalSignature.IsNil) return [];
        var types = owner.DecodeLocals(body, ctx);
        var locals = new PreinitValue[types.Length];
        for (var k = 0; k < types.Length; k++) locals[k] = DefaultPreinitValue(types[k].Type);
        return locals;
    }

    private static bool TryEvalPreinitBranchCmp(ILOpCode op, PreinitValue l, PreinitValue r, out bool take)
    {
        take = false;
        if (op is ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s
            && l.Kind is PreinitValueKind.Null or PreinitValueKind.Object or PreinitValueKind.String
            && r.Kind is PreinitValueKind.Null or PreinitValueKind.Object or PreinitValueKind.String)
        {
            if (!TryEvalPreinitBinary(ILOpCode.Ceq, l, r, out var eq)) return false;
            take = op is ILOpCode.Beq or ILOpCode.Beq_s ? eq.Bits != 0 : eq.Bits == 0;
            return true;
        }
        if (l.Kind == PreinitValueKind.Int32 && r.Kind == PreinitValueKind.Int32)
        {
            int a = (int)l.Bits, b = (int)r.Bits;
            take = op switch
            {
                ILOpCode.Beq or ILOpCode.Beq_s => a == b,
                ILOpCode.Bne_un or ILOpCode.Bne_un_s => a != b,
                ILOpCode.Bge or ILOpCode.Bge_s => a >= b,
                ILOpCode.Bge_un or ILOpCode.Bge_un_s => (uint)a >= (uint)b,
                ILOpCode.Bgt or ILOpCode.Bgt_s => a > b,
                ILOpCode.Bgt_un or ILOpCode.Bgt_un_s => (uint)a > (uint)b,
                ILOpCode.Ble or ILOpCode.Ble_s => a <= b,
                ILOpCode.Ble_un or ILOpCode.Ble_un_s => (uint)a <= (uint)b,
                ILOpCode.Blt or ILOpCode.Blt_s => a < b,
                _ => (uint)a < (uint)b,
            };
            return true;
        }
        return false;
    }

    private static PreinitValue DefaultPreinitValue(ITypeSymbol type) =>
        (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } ? u : type).SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 => PreinitValue.FromI32(0),
            SpecialType.System_Int64 or SpecialType.System_UInt64 => PreinitValue.FromI64(0),
            SpecialType.System_IntPtr or SpecialType.System_UIntPtr => PreinitValue.FromNint(0),
            SpecialType.System_Single => PreinitValue.FromF32(0),
            SpecialType.System_Double => PreinitValue.FromF64(0),
            _ => PreinitValue.Null,
        };

    private static PreinitValue CoercePreinitValue(PreinitValue val, ITypeSymbol targetType)
    {
        if (val.Kind is not (PreinitValueKind.Int32 or PreinitValueKind.Int64 or PreinitValueKind.NativeInt))
            return val;
        var st = (targetType is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } ? u : targetType).SpecialType;
        return st switch
        {
            SpecialType.System_Boolean => PreinitValue.FromI32(val.Bits != 0 ? 1 : 0),
            SpecialType.System_SByte => PreinitValue.FromI32((sbyte)val.Bits),
            SpecialType.System_Byte => PreinitValue.FromI32((byte)val.Bits),
            SpecialType.System_Int16 => PreinitValue.FromI32((short)val.Bits),
            SpecialType.System_UInt16 or SpecialType.System_Char => PreinitValue.FromI32((ushort)val.Bits),
            SpecialType.System_Int32 or SpecialType.System_UInt32 => PreinitValue.FromI32((int)val.Bits),
            SpecialType.System_Int64 or SpecialType.System_UInt64 => PreinitValue.FromI64(val.Bits),
            SpecialType.System_IntPtr or SpecialType.System_UIntPtr => PreinitValue.FromNint(val.Bits),
            _ => val,
        };
    }

    private static bool TryEvalPreinitBinary(ILOpCode op, PreinitValue l, PreinitValue r, out PreinitValue result)
    {
        result = PreinitValue.Null;
        if (op == ILOpCode.Ceq && l.Kind is PreinitValueKind.Null or PreinitValueKind.Object or PreinitValueKind.String
            && r.Kind is PreinitValueKind.Null or PreinitValueKind.Object or PreinitValueKind.String)
        {
            bool eq = (l.Kind, r.Kind) switch
            {
                (PreinitValueKind.Null, PreinitValueKind.Null) => true,
                (PreinitValueKind.Object, PreinitValueKind.Object) => ReferenceEquals(l.Obj, r.Obj),
                // Preinit string constants come from metadata literals and emit as pooled StringLiteral globals.
                (PreinitValueKind.String, PreinitValueKind.String) => string.Equals(l.Str, r.Str, StringComparison.Ordinal),
                _ => false,
            };
            result = PreinitValue.FromI32(eq ? 1 : 0);
            return true;
        }
        if (l.Kind == PreinitValueKind.Int32 && r.Kind == PreinitValueKind.Int32)
        {
            int a = (int)l.Bits, b = (int)r.Bits;
            result = PreinitValue.FromI32(op switch
            {
                ILOpCode.Add => unchecked(a + b),
                ILOpCode.Sub => unchecked(a - b),
                ILOpCode.Mul => unchecked(a * b),
                ILOpCode.And => a & b,
                ILOpCode.Or => a | b,
                ILOpCode.Xor => a ^ b,
                ILOpCode.Shl => a << (b & 31),
                ILOpCode.Shr => a >> (b & 31),
                ILOpCode.Shr_un => (int)((uint)a >> (b & 31)),
                ILOpCode.Ceq => a == b ? 1 : 0,
                ILOpCode.Cgt => a > b ? 1 : 0,
                ILOpCode.Cgt_un => (uint)a > (uint)b ? 1 : 0,
                ILOpCode.Clt => a < b ? 1 : 0,
                ILOpCode.Clt_un => (uint)a < (uint)b ? 1 : 0,
                _ => 0,
            });
            return true;
        }
        if (l.Kind == PreinitValueKind.Int64 && r.Kind == PreinitValueKind.Int64)
        {
            long a = l.Bits, b = r.Bits;
            result = op switch
            {
                ILOpCode.Add => PreinitValue.FromI64(unchecked(a + b)),
                ILOpCode.Sub => PreinitValue.FromI64(unchecked(a - b)),
                ILOpCode.Mul => PreinitValue.FromI64(unchecked(a * b)),
                ILOpCode.And => PreinitValue.FromI64(a & b),
                ILOpCode.Or => PreinitValue.FromI64(a | b),
                ILOpCode.Xor => PreinitValue.FromI64(a ^ b),
                ILOpCode.Ceq => PreinitValue.FromI32(a == b ? 1 : 0),
                ILOpCode.Cgt => PreinitValue.FromI32(a > b ? 1 : 0),
                ILOpCode.Cgt_un => PreinitValue.FromI32((ulong)a > (ulong)b ? 1 : 0),
                ILOpCode.Clt => PreinitValue.FromI32(a < b ? 1 : 0),
                ILOpCode.Clt_un => PreinitValue.FromI32((ulong)a < (ulong)b ? 1 : 0),
                _ => PreinitValue.Null,
            };
            return result.Kind != PreinitValueKind.Null;
        }
        return false;
    }

    private bool TryEvalPreinitUnary(ILOpCode op, PreinitValue v, out PreinitValue result)
    {
        result = PreinitValue.Null;
        if (v.Kind is not (PreinitValueKind.Int32 or PreinitValueKind.Int64 or PreinitValueKind.NativeInt)) return false;
        var is32Bit = Types.PointerSize == 4;
        result = op switch
        {
            ILOpCode.Neg => v.Kind switch
            {
                PreinitValueKind.Int64 => PreinitValue.FromI64(unchecked(-v.Bits)),
                PreinitValueKind.NativeInt => PreinitValue.FromNint(is32Bit ? unchecked(-(int)v.Bits) : unchecked(-v.Bits)),
                _ => PreinitValue.FromI32(unchecked(-(int)v.Bits)),
            },
            ILOpCode.Not => v.Kind switch
            {
                PreinitValueKind.Int64 => PreinitValue.FromI64(~v.Bits),
                PreinitValueKind.NativeInt => PreinitValue.FromNint(is32Bit ? ~(int)v.Bits : ~v.Bits),
                _ => PreinitValue.FromI32(~(int)v.Bits),
            },
            ILOpCode.Conv_i1 => PreinitValue.FromI32((sbyte)v.Bits),
            ILOpCode.Conv_u1 => PreinitValue.FromI32((byte)v.Bits),
            ILOpCode.Conv_i2 => PreinitValue.FromI32((short)v.Bits),
            ILOpCode.Conv_u2 => PreinitValue.FromI32((ushort)v.Bits),
            ILOpCode.Conv_i4 => PreinitValue.FromI32((int)v.Bits),
            ILOpCode.Conv_u4 => PreinitValue.FromI32((int)(uint)v.Bits),
            ILOpCode.Conv_i8 => PreinitValue.FromI64(v.Kind == PreinitValueKind.Int32 || (v.Kind == PreinitValueKind.NativeInt && is32Bit) ? (int)v.Bits : v.Bits),
            ILOpCode.Conv_u8 => PreinitValue.FromI64(v.Kind == PreinitValueKind.Int32 || (v.Kind == PreinitValueKind.NativeInt && is32Bit) ? (long)(uint)v.Bits : v.Bits),
            ILOpCode.Conv_i => PreinitValue.FromNint(v.Kind == PreinitValueKind.Int32 || is32Bit ? (int)v.Bits : v.Bits),
            ILOpCode.Conv_u => PreinitValue.FromNint(is32Bit ? (long)(uint)v.Bits : (v.Kind == PreinitValueKind.Int32 ? (long)(uint)v.Bits : v.Bits)),
            _ => PreinitValue.Null,
        };
        return result.Kind != PreinitValueKind.Null;
    }

    private static bool IsThreadStatic(IFieldSymbol field) =>
        field.GetAttributes().Any(a => a.AttributeClass is { Name: "ThreadStaticAttribute", ContainingNamespace.Name: "System" });

    private static bool HasFinalizer(INamedTypeSymbol type)
    {
        for (var cur = type; cur is not null && cur.SpecialType != SpecialType.System_Object; cur = cur.BaseType)
            if (cur.GetMembers().OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Destructor
                    || m is { Name: "Finalize", IsStatic: false, Parameters.IsEmpty: true, IsOverride: true }))
                return true;
        return false;
    }

    /// <summary>Verifies every escaping static value can be represented as a compile-time constant or deeply immutable frozen object.</summary>
    private bool ValidateEscapingValues(Dictionary<IFieldSymbol, PreinitValue> writtenStatics, PreinitDeps deps)
    {
        var visiting = new HashSet<PreinitObject>(ReferenceEqualityComparer.Instance);
        foreach (var (field, value) in writtenStatics)
            if (!ValidateEscapingValue(value, field.Type, deps, visiting)) return false;
        return true;
    }

    private bool ValidateEscapingValue(PreinitValue value, ITypeSymbol expectedType, PreinitDeps deps, HashSet<PreinitObject> visiting)
    {
        switch (value.Kind)
        {
            case PreinitValueKind.Null:
                return expectedType.IsReferenceType;
            case PreinitValueKind.String:
                return expectedType.SpecialType is SpecialType.System_String or SpecialType.System_Object;
            case PreinitValueKind.Int32 or PreinitValueKind.Int64 or PreinitValueKind.NativeInt:
                return IsIntegralPreinitType(expectedType);
            case PreinitValueKind.Float or PreinitValueKind.Double:
                return expectedType.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
            case PreinitValueKind.Object when value.Obj is { } obj:
                if (!expectedType.IsReferenceType) return false;
                if (!visiting.Add(obj)) return false; // reject cycles in frozen graphs
                if (!IsFreezableClass(obj.Type, deps)) return false;
                foreach (var (f, fv) in obj.Fields)
                    if (!ValidateEscapingValue(fv, f.Type, deps, visiting)) return false;
                visiting.Remove(obj);
                return true;
            default:
                return false;
        }
    }

    private static bool IsIntegralPreinitType(ITypeSymbol type) =>
        (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } ? u : type).SpecialType is
            SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    private static bool IsScalarPreinitType(ITypeSymbol type) =>
        IsIntegralPreinitType(type) || type.SpecialType is SpecialType.System_Single or SpecialType.System_Double;

    private bool IsFreezableClass(INamedTypeSymbol cls, PreinitDeps deps)
    {
        cls = NormalizePreinitType(cls);
        if (cls.SpecialType == SpecialType.System_Object) return false;
        if (HasFinalizer(cls) || CustomLayoutOf(cls) is not null) return false;
        for (var cur = cls; cur is not null && cur.SpecialType != SpecialType.System_Object;
             cur = cur.BaseType is { } b ? NormalizePreinitType(b) : null)
        {
            if (!IsIlType(cur) || CoreLib.IsCoreLib(cur) || IsFrameworkAssemblySymbol(cur) || IsLibraryException(cur)
                || IsRuntimeCancellationSource(cur) || IsRuntimeTaskSource(cur) || IsRuntimeWaitHandleBase(cur)
                || CustomLayoutOf(cur) is not null)
                return false;
            if (_reflectedFieldTypes.Contains(cur) || (cur.IsGenericType && _reflectedFieldTypeDefs.Contains(cur.OriginalDefinition))) return false;
            if (cur.GetMembers().OfType<IEventSymbol>().Any(e => !e.IsStatic)) return false;
            foreach (var f in InstanceFields(cur))
            {
                var fk = NormalizeFieldKey(CoreLib.Map(f));
                if (_modifiedInstanceFields.Contains(fk) || _modifiedInstanceFieldDefs.Contains(fk.OriginalDefinition)) return false;
                if (!f.Type.IsReferenceType && !IsScalarPreinitType(f.Type)) return false;
            }
            deps.FrozenObjectClasses.Add(cur);
        }
        return true;
    }

    private bool CommitPreinit(INamedTypeSymbol type, Dictionary<IFieldSymbol, PreinitValue> writtenStatics, PreinitDeps deps)
    {
        var record = new PreinitRecord { Type = type };
        try
        {
            foreach (var (field, value) in writtenStatics)
            {
                record.StaticValues[field] = value;
                var global = StaticField(field);
                var storageType = Types.Storage(field.Type);
                var constVal = EmitPreinitConstant(value, field.Type, storageType, record.OwnedFrozenObjects);
                Native.LLVMSetInitializer(global, constVal);
                record.InitializedStatics.Add((field, global));
            }
        }
        catch (CompileError)
        {
            foreach (var (field, global) in record.InitializedStatics)
                Native.LLVMSetInitializer(global, LlvmContext.Null(Types.Storage(field.Type)));
            for (var i = record.OwnedFrozenObjects.Count - 1; i >= 0; i--)
            {
                var (obj, fg) = record.OwnedFrozenObjects[i];
                _frozenObjectGlobals.Remove(obj);
                obj.IsFrozen = false;
                if (Native.LLVMGetFirstUse(fg) == 0) Native.LLVMDeleteGlobal(fg);
            }
            _forbiddenPreinits.Add(type);
            return false;
        }

        _preinitedTypes[type] = record;
        _classInits[type] = null;

        foreach (var f in deps.ReadStaticFields)
        {
            if (!_staticFieldPreinitWatchers.TryGetValue(f, out var set))
                _staticFieldPreinitWatchers[f] = set = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            set.Add(type);
            if (f.ContainingType.IsGenericType)
            {
                if (!_staticFieldDefPreinitWatchers.TryGetValue(f.OriginalDefinition, out var defSet))
                    _staticFieldDefPreinitWatchers[f.OriginalDefinition] = defSet = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                defSet.Add(type);
            }
        }
        foreach (var cls in deps.FrozenObjectClasses)
        {
            if (!_frozenClassPreinitWatchers.TryGetValue(cls, out var set))
                _frozenClassPreinitWatchers[cls] = set = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            set.Add(type);
            if (cls.IsGenericType)
            {
                if (!_frozenClassDefPreinitWatchers.TryGetValue(cls.OriginalDefinition, out var defSet))
                    _frozenClassDefPreinitWatchers[cls.OriginalDefinition] = defSet = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                defSet.Add(type);
            }
        }
        foreach (var dep in deps.PreinitedTypeDeps)
        {
            if (!_typePreinitDependents.TryGetValue(dep, out var set))
                _typePreinitDependents[dep] = set = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            set.Add(type);
        }
        return true;
    }

    private LLVMValueRef EmitPreinitConstant(
        PreinitValue value,
        ITypeSymbol type,
        LLVMTypeRef storageType,
        List<(PreinitObject Obj, LLVMValueRef Global)> ownedFrozenObjects)
    {
        switch (value.Kind)
        {
            case PreinitValueKind.Null:
                return LlvmContext.Null(storageType);
            case PreinitValueKind.String:
                return StringLiteral(value.Str!);
            case PreinitValueKind.Int32 or PreinitValueKind.Int64 or PreinitValueKind.NativeInt:
                return Llvm.ConstInt(storageType, value.Bits);
            case PreinitValueKind.Float or PreinitValueKind.Double:
                return LlvmContext.ConstReal(storageType, type.SpecialType == SpecialType.System_Single ? (float)value.Real : value.Real);
            case PreinitValueKind.Object when value.Obj is { } obj:
            {
                // Reuse the exact LLVM global already emitted for this PreinitObject so identity persists across types.
                if (_frozenObjectGlobals.TryGetValue(obj, out var existing)) return existing;
                var layout = GetLayout(obj.Type);
                NoteConstructed(layout.MethodTable);
                var values = new LLVMValueRef[layout.Elements.Count];
                for (var k = 0; k < values.Length; k++) values[k] = LlvmContext.Null(layout.Elements[k]);
                values[0] = layout.MethodTable;
                foreach (var (f, fv) in obj.Fields)
                {
                    if (!layout.FieldIndex.TryGetValue(f, out var idx) && !layout.FieldIndex.TryGetValue(f.OriginalDefinition, out idx))
                        throw CompileError.Unsupported($"frozen field '{f}'", f);
                    values[idx] = EmitPreinitConstant(fv, f.Type, layout.Elements[(int)idx], ownedFrozenObjects);
                }
                var init = LlvmContext.ConstNamedStruct(layout.InstanceType, values);
                var global = Module.AddGlobal("csharpc.frozen." + Mangler.MetadataName(obj.Type), layout.InstanceType, init, constant: true, linkage: LLVMLinkage.Internal);
                Native.LLVMSetAlignment(global, 8);
                _frozenObjectGlobals[obj] = global;
                obj.IsFrozen = true;
                ownedFrozenObjects.Add((obj, global));
                return global;
            }
            default:
                throw CompileError.Unsupported($"preinitialized value of kind {value.Kind}", type);
        }
    }
}
