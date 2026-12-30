using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Closures and delegates (docs/03-lowering.md#closures-and-delegates).
///
///   * Captured variables live in heap environments ({ header, parent, vars... }), one per CFG
///     region that declares captured variables, allocated each time control enters the region.
///   * Lambdas and local functions are ordinary functions taking their creation scope's
///     environment as a hidden first parameter.
///   * A delegate is { mt, target, fn }; invoking it calls fn(target, args...). For lambdas the
///     target is the environment, for instance method groups the receiver, and static methods
///     are adapted with a thunk that ignores it.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private readonly Dictionary<EnvScope, LLVMValueRef> _envSlots = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<EnvScope> _dbgDeclaredScopes = new(ReferenceEqualityComparer.Instance);

    private ClosureFunction CurrentClosure => _cfg!.Closure;

    /// <summary>Allocates the function-level scope (captured parameters / this) before the body runs.</summary>
    private void EnterFunctionScope()
    {
        var closure = CurrentClosure;
        if (_incomingEnv.Handle != 0 && closure.Incoming is { } incoming && _dbg is not null)
            _dbg.Owner.DeclareIncomingEnv(_dbg, _incomingEnv, incoming, _subst, _entry);
        if (closure.Analysis.ScopeOf(closure, closure.Cfg.Root) is not { } scope) return;
        var env = AllocateEnv(scope);
        foreach (var p in scope.Vars.OfType<IParameterSymbol>())
            if (_slots is not null && _slots.TryGetValue(p, out var spilled))
                _b.Store(_b.Load(T.Storage(S(p.Type)), spilled), _b.StructGep(scope.TypeFor(_subst), env, scope.FieldIndex[p]));
        if (scope.ThisField is { } thisField && _this.Handle != 0)
            _b.Store(_this, _b.StructGep(scope.TypeFor(_subst), env, thisField));
    }

    /// <summary>On a branch that enters regions with captured variables, allocate fresh environments.</summary>
    private LLVMBasicBlockRef EnterScopes(ControlFlowBranch branch, LLVMBasicBlockRef dest)
    {
        var closure = CurrentClosure;
        if (!closure.Analysis.HasCaptures || branch.EnteringRegions.IsEmpty) return dest;
        var scopes = branch.EnteringRegions
            .Select(r => closure.Analysis.ScopeOf(closure, r))
            .OfType<EnvScope>()
            .OrderBy(s => Depth(s.Region))
            .ToList();
        if (scopes.Count == 0) return dest;

        var current = _b.InsertBlock;
        var block = _b.AppendBlock(_fn.Fn, "enter.scope");
        _b.PositionAtEnd(block);
        foreach (var scope in scopes) AllocateEnv(scope);
        _b.Br(dest);
        _b.PositionAtEnd(current);
        return block;

        static int Depth(ControlFlowRegion r) { var d = 0; for (var x = r.EnclosingRegion; x is not null; x = x.EnclosingRegion) d++; return d; }
    }

    private LLVMValueRef AllocateEnv(EnvScope scope)
    {
        var size = T.Target.SizeOf(scope.TypeFor(_subst));
        // An environment expression trees read is a display class to them (FunctionCodeGen.ExpressionTrees.cs).
        var mt = scope.Owner.Analysis.HasExpressionTrees && (scope.CapturedByExpressionTree
            || RoslynClosureModel.For(scope.Owner.Analysis, _m) is { Invalid: null } model && model.EnvOf(scope) is not null)
            ? DisplayClassMethodTable(scope) : _m.ExternalGlobal("csrt_Object_MT");
        var env = CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], mt, L.ConstInt(L.I64, (long)size));
        env.SetName("env");
        _b.Store(EnvValue(scope.Parent), _b.StructGep(scope.TypeFor(_subst), env, EnvScope.ParentField));
        _b.Store(env, EnvSlot(scope));
        if (_dbg is not null && _dbgDeclaredScopes.Add(scope))
            _dbg.Owner.DeclareEnvScope(_dbg, EnvSlot(scope), scope, _subst, _b.InsertBlock);
        return env;
    }

    /// <summary>The current environment object for <paramref name="target"/>, walking parent links if needed.</summary>
    private LLVMValueRef EnvValue(EnvScope? target)
    {
        if (target is null) return LlvmContext.Null(L.Ptr);
        var closure = CurrentClosure;
        if (target.Owner == closure) return _b.Load(L.Ptr, EnvSlot(target));
        var env = _incomingEnv;
        for (var scope = closure.Incoming; scope != target; scope = scope.Parent)
        {
            if (scope is null) throw new CompileError("CSLLVM0004", "internal error: closure environment not reachable", null);
            env = _b.Load(L.Ptr, _b.StructGep(scope.TypeFor(_subst), env, EnvScope.ParentField), "env.parent");
        }
        return env;
    }

    /// <summary>The slot holding a scope's current environment (a filter function uses its parent's).</summary>
    private LLVMValueRef EnvSlot(EnvScope scope)
    {
        if (_envSlots.TryGetValue(scope, out var slot)) return slot;
        return _envSlots[scope] = _filterParent is { } parent ? ParentValue(parent.EnvSlot(scope)) : NewTemp(L.Ptr, "env.slot");
    }

    private LLVMValueRef? CapturedAddress(ISymbol variable)
    {
        if (_cfg is null || CurrentClosure.Analysis.ScopeOfVar(variable) is not { } scope) return null;
        return _b.StructGep(scope.TypeFor(_subst), EnvValue(scope), scope.FieldIndex[variable], variable.Name);
    }

    private LLVMValueRef ThisValue(IOperation at)
    {
        if (_this.Handle != 0) return _this;
        if (_cfg is not null && CurrentClosure.Analysis.ThisScope is { ThisField: { } field } scope)
            return _b.Load(L.Ptr, _b.StructGep(scope.TypeFor(_subst), EnvValue(scope), field), "this");
        throw CompileError.Unsupported("'this' outside an instance member", at);
    }

    private ClosureFunction NestedFunction(IMethodSymbol symbol, IOperation at) =>
        CurrentClosure.Analysis.FunctionFor(symbol)
        ?? throw CompileError.Unsupported($"reference to local function '{symbol.Name}' outside its declaring body", at);

    // ======================================================================================
    // Local function calls
    // ======================================================================================

    private LLVMValueRef CallLocalFunction(IInvocationOperation inv)
    {
        var target = S(inv.TargetMethod);
        if (ModuleCodeGen.IsPInvoke(target))
        {
            // Local `static extern` P/Invoke (what the [LibraryImport] generator emits): no environment.
            var stub = _m.PInvokeStub(target);
            var pinvokeArgs = new LLVMValueRef[target.Parameters.Length];
            foreach (var argument in inv.Arguments) pinvokeArgs[argument.Parameter!.Ordinal] = EmitArgument(argument, target);
            return _b.Call(stub.Type, stub.Fn, pinvokeArgs);
        }
        var callee = NestedFunction(target.OriginalDefinition, inv);
        var args = new LLVMValueRef[1 + target.Parameters.Length];
        args[0] = EnvValue(callee.Incoming);
        foreach (var argument in inv.Arguments) args[1 + argument.Parameter!.Ordinal] = EmitArgument(argument, target);
        var f = NestedFunctionInstance(callee, target, inv);
        return _b.Call(f.Type, f.Fn, args);
    }

    /// <summary>
    /// The lowered function for a lambda / local function referenced from this body. Nested functions
    /// share the enclosing substitution; a generic local function adds its own type arguments and is
    /// instantiated on first use (monomorphization, like generic methods).
    /// </summary>
    private LoweredFunction NestedFunctionInstance(ClosureFunction callee, IMethodSymbol symbol, IOperation at)
    {
        var outer = _subst.ForNested(symbol);
        if (!symbol.IsGenericMethod) return _m.GetNestedFunction(symbol, outer);
        if (TypeSubstitution.IsOpen(symbol)) throw CompileError.Unsupported($"open generic instantiation '{symbol}'", at);
        var subst = outer.With(symbol.OriginalDefinition.TypeParameters, symbol.TypeArguments, _m.Compilation);
        _m.RequestNested(callee, symbol, subst);
        return _m.GetNestedFunction(symbol, subst);
    }

    // ======================================================================================
    // Delegates: { ptr mt, ptr target, ptr fn, ptr invocationList } (list: see FunctionCodeGen.Events.cs)
    // ======================================================================================

    private LLVMTypeRef DelegateType => L.Struct(L.Ptr, L.Ptr, L.Ptr, L.Ptr);

    private LLVMValueRef EmitDelegateCreation(IDelegateCreationOperation creation)
    {
        // A lambda converted to Expression<TDelegate> is data (an expression tree), not a delegate.
        if (ClosureAnalysis.IsExpressionType(creation.Type))
            return creation.Target is IFlowAnonymousFunctionOperation tree
                ? EmitExpressionTree(tree.Symbol, tree.Syntax, creation.Type!, creation)
                : throw CompileError.Unsupported($"converting a {creation.Target.Kind} to an expression tree", creation);
        LLVMValueRef target, fn;
        var capturesNothing = false;
        IMethodSymbol? described = null; // what Delegate.Method reports (ModuleCodeGen.NoteDelegateMethod)
        var sourceLambda = false;
        // `Func<string> f = s.Ext`: Roslyn's operation tree has no receiver for an extension method group
        // closed over its first argument (only IL's ldftn form is lowered, FunctionCodeGen.IlCalls.cs).
        if (creation.Target is IMethodReferenceOperation { Method.IsExtensionMethod: true, Instance: null } extension
            && extension.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax access
            && access.Expression.ToString() != extension.Method.ContainingType.Name && access.Expression.ToString() != extension.Method.ContainingType.ToDisplayString())
            throw CompileError.Unsupported($"a delegate to extension method '{extension.Method}' closed over its receiver", creation);
        switch (creation.Target)
        {
            case IFlowAnonymousFunctionOperation lambda:
                target = EnvValue(NestedFunction(lambda.Symbol, creation).Incoming);
                fn = _m.GetNestedFunction(lambda.Symbol, _subst).Fn;
                (described, sourceLambda) = (lambda.Symbol, true);
                break;
            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local:
            {
                var callee = NestedFunction(local.Method.OriginalDefinition, creation);
                target = EnvValue(callee.Incoming);
                fn = NestedFunctionInstance(callee, S(local.Method), creation).Fn;
                capturesNothing = callee.Incoming is null; // compiled to a static method by C#, so cached too
                (described, sourceLambda) = (S(local.Method), true);
                break;
            }
            // A static method closed over its first argument (IL's `ldarg x; ldftn Ext; newobj D` for
            // `Func<T> f = x.Ext`): the delegate calls fn(target, rest...), which is the method itself when
            // its first parameter is a reference (the target's representation).
            // (shared code, ADR 0026 step 4: a method named over the markers is bound through the dictionary, which holds the exact
            // instantiation's function and has described it to Delegate.Method)
            case IMethodReferenceOperation { Method.IsStatic: true, Instance: { } closedOver } group
                when _m.IsUserMethod(S(group.Method)) && S(group.Method).Parameters is [{ RefKind: RefKind.None, Type.IsReferenceType: true }, ..]:
                target = EmitValue(closedOver);
                if (_m.IsCanonDependentMethod(S(group.Method))) fn = LoadSharedHandle(SharedHandle.DelegateTarget, _m.CoreLib.Map(S(group.Method)));
                else (fn, described) = (_m.GetFunction(S(group.Method)).Fn, S(group.Method));
                break;
            case IMethodReferenceOperation { Method.IsStatic: true } group
                when ResolveStaticInterfaceMember(S(group.Method), group.ConstrainedToType) is { } staticImpl:
                target = LlvmContext.Null(L.Ptr);
                if (_m.IsUserMethod(staticImpl))
                {
                    if (_m.IsCanonDependentMethod(staticImpl)) fn = LoadSharedHandle(SharedHandle.DelegateStaticThunk, _m.CoreLib.Map(staticImpl));
                    else (fn, described) = (_m.StaticThunk(staticImpl), staticImpl);
                }
                else if (LibraryDelegateTarget(staticImpl))
                {
                    fn = _m.LibraryDelegateThunk(staticImpl, isVirtual: false, creation.Syntax);
                    described = staticImpl;
                }
                else
                    throw CompileError.Unsupported($"delegate to library method '{staticImpl}'", creation);
                break;
            case IMethodReferenceOperation { Method.IsStatic: true } group when _m.IsUserMethod(S(group.Method)):
                target = LlvmContext.Null(L.Ptr);
                if (_m.IsCanonDependentMethod(S(group.Method))) fn = LoadSharedHandle(SharedHandle.DelegateStaticThunk, _m.CoreLib.Map(S(group.Method)));
                else (fn, described) = (_m.StaticThunk(S(group.Method)), S(group.Method));
                break;
            // An instance method of a struct (`Action<T> a = state.Register`, IL: `box S; ldftn S::M; newobj D`): the
            // delegate's target is a boxed copy (an object), while the method takes `this` as a pointer to the struct,
            // so the delegate calls the unboxing thunk that passes the payload. Calling the method itself would hand
            // it the box, eight bytes (the header) before the struct's fields.
            case IMethodReferenceOperation { Instance: { } structReceiver } group when !group.Method.IsStatic
                && S(group.Method).ContainingType.IsValueType && _m.IsUserMethod(S(group.Method)):
            {
                var receiver = EmitValue(structReceiver);
                var receiverType = TypeOf(structReceiver);
                target = receiverType is { IsValueType: true } ? Box(receiver, receiverType, creation) : receiver;
                var structMethod = S(group.Method);
                fn = _m.UnboxingThunk(structMethod);
                described = structMethod;
                break;
            }
            case IMethodReferenceOperation group when _m.IsUserMethod(S(group.Method))
                || (group.IsVirtual && group.Instance is not null
                    && S(group.Method) is { ContainingType.SpecialType: SpecialType.System_Object, Name: "ToString" or "Equals" or "GetHashCode", IsVirtual: true }
                    && TypeOf(group.Instance) is { } instType && S(instType) is INamedTypeSymbol { TypeKind: TypeKind.Class } recvClass
                    && (_m.IsUserType(recvClass) || _m.IsLibraryException(recvClass))):
            {
                // obj.Method: the receiver is the target; virtual methods are resolved now, as in .NET.
                target = EmitValue(group.Instance!);
                var method = S(group.Method);
                var dispatched = group.IsVirtual && (method.IsVirtual || method.IsAbstract || method.IsOverride);
                // A virtual method group compiles to `ldvirtftn`, which throws NullReferenceException on a
                // null receiver; `ldftn` + the delegate constructor reject it with an ArgumentException.
                if (dispatched) NullCheck(target);
                else if (group.Instance is not IInstanceReferenceOperation) DelegateTargetCheck(target);
                var isVirtual = dispatched && !method.IsSealed && !method.ContainingType.IsSealed;
                if (!isVirtual && _m.IsCanonDependentMethod(method)) fn = LoadSharedHandle(SharedHandle.DelegateTarget, _m.CoreLib.Map(method));
                else
                {
                    var virtualReceiver = !(_m.IsUserType(method.ContainingType) || _m.IsLibraryException(method.ContainingType))
                        && TypeOf(group.Instance!) is { } vrType && S(vrType) is INamedTypeSymbol { TypeKind: TypeKind.Class } rc ? rc : null;
                    fn = isVirtual ? LoadVirtualFunction(method, target, virtualReceiver) : _m.DelegateEntry(method, _m.GetFunction(method));
                    if (!isVirtual) described = method;
                }
                break;
            }
            // A library method (Path.GetFullPath, set.Contains, char.IsAscii...): a thunk with the delegate's
            // calling convention calls it through the ordinary call lowering (intrinsics, corelib, dispatch).
            case IMethodReferenceOperation group when LibraryDelegateTarget(Substitution.Apply(group.Method)):
            {
                var method = Substitution.Apply(group.Method); // the library member itself: an instance shadow is a static corelib method
                var constrainedTo = group.ConstrainedToType is { } ct ? Substitution.Apply(ct) : null;
                if (method.IsStatic) target = LlvmContext.Null(L.Ptr);
                else
                {
                    target = EmitValue(group.Instance!);
                    if (group.Instance is not IInstanceReferenceOperation) DelegateTargetCheck(target);
                }
                fn = _m.LibraryDelegateThunk(method, group.IsVirtual, creation.Syntax, constrainedTo);
                if (!group.IsVirtual || method.IsStatic || !(method.IsVirtual || method.IsAbstract || method.IsOverride))
                {
                    described = method;
                    if (method.IsStatic && constrainedTo is INamedTypeSymbol concrete
                        && concrete.FindImplementationForInterfaceMember(method.IsGenericMethod ? method.ConstructedFrom : method) is IMethodSymbol impl)
                        described = method.IsGenericMethod && impl.IsGenericMethod && SymbolEqualityComparer.Default.Equals(impl, impl.ConstructedFrom)
                            ? impl.Construct([.. method.TypeArguments]) : impl;
                }
                break;
            }
            case IMethodReferenceOperation group:
                throw CompileError.Unsupported($"delegate to library method '{group.Method}'", creation);
            default:
                throw CompileError.Unsupported($"delegate creation from {creation.Target.Kind}", creation);
        }
        var delegateType = (INamedTypeSymbol)TypeOf(creation)!;
        if (described is not null) _m.NoteDelegateMethod(fn, described, sourceLambda, delegateType);
        var mt = SharedHandleOf(SharedHandle.DelegateType, delegateType) ?? _m.DelegateMethodTable(delegateType);
        // C# 11+ caches a static method group's delegate in a static field of the converting type (Roslyn's
        // <>O container), so two conversions of M there are the same object: ReferenceEquals sees it.
        // IL has that cache spelled out (a static field); its `newobj` is always a new delegate.
        if (creation is not IlOperation && creation.Target is IMethodReferenceOperation { Method: var staticMethod, Instance: null } staticGroup
            && (staticMethod.MethodKind == MethodKind.LocalFunction ? capturesNothing : staticMethod.IsStatic)
            && creation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax && _method is not null
            && !_m.IsCanonDependent(_method.ContainingType) && _instantiatingArgument.IsNull
            && !_m.IsCanonDependent(delegateType))
        {
            var cachedTarget = described ?? S(staticMethod);
            if (!_m.IsCanonDependentMethod(cachedTarget))
            {
                var constraintTag = staticGroup.ConstrainedToType is { } ct
                    ? "." + Mangler.Type(S(ct))
                    : "";
                var key = $"{Mangler.TypeSymbol((INamedTypeSymbol)S(_method.ContainingType), "dcache")}.{Mangler.Type(delegateType)}.{Mangler.Method(cachedTarget)}{constraintTag}";
                var cache = _m.DelegateCache(key);
                var existing = _b.Load(L.Ptr, cache);
                Native.LLVMSetOrdering(existing, LLVMAtomicOrdering.Acquire);
                Native.LLVMSetAlignment(existing, (uint)T.PointerSize);
                var origin = _b.InsertBlock;
                var done = NewBlock("dcache.done");
                var create = NewBlock("dcache.create");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, existing, LlvmContext.Null(L.Ptr)), done, create);
                _b.PositionAtEnd(create);
                var fresh = NewDelegate(mt, target, fn);
                var st = _b.Store(fresh, cache);
                Native.LLVMSetOrdering(st, LLVMAtomicOrdering.Release);
                Native.LLVMSetAlignment(st, (uint)T.PointerSize);
                var createEnd = _b.InsertBlock;
                _b.Br(done);
                _b.PositionAtEnd(done);
                var phi = _b.Phi(L.Ptr, "dcache.value");
                IrBuilder.AddIncoming(phi, existing, origin);
                IrBuilder.AddIncoming(phi, fresh, createEnd);
                return phi;
            }
        }
        return NewDelegate(mt, target, fn);
    }

    private LLVMValueRef NewDelegate(LLVMValueRef mt, LLVMValueRef target, LLVMValueRef fn)
    {
        _m.MarkAddressSignificant(fn);
        var obj = CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], mt, L.ConstInt(L.I64, (long)T.Target.SizeOf(DelegateType)));
        _b.Store(target, _b.StructGep(DelegateType, obj, 1));
        _b.Store(fn, _b.StructGep(DelegateType, obj, 2));
        return obj;
    }

    /// <summary>Binding an instance method to null is an ArgumentException when the delegate is created, as in .NET.</summary>
    private void DelegateTargetCheck(LLVMValueRef target) =>
        ThrowLibraryExceptionIf(_b.ICmp(LLVMIntPredicate.EQ, target, LlvmContext.Null(L.Ptr)),
            "System.ArgumentException", "Delegate to an instance method cannot have null 'this'.");

    /// <summary>Library methods a delegate thunk can call: static methods or reference-type instance methods.</summary>
    private static bool LibraryDelegateTarget(IMethodSymbol method) =>
        (method.IsStatic || method.ContainingType.IsReferenceType) && !TypeSubstitution.IsOpen(method);

    /// <summary>The body of ModuleCodeGen.LibraryDelegateThunk: (target, args...) => method(args...).</summary>
    /// <summary>
    /// This function is a delegate's entry point to a library method (EmitLibraryDelegateThunk). NativeAOT compiles such a target from its
    /// IL rather than expanding it as an intrinsic, so the platform-specific members (MaxNative, MinNative) take CoreLib's portable body.
    /// </summary>
    internal bool InLibraryDelegateThunk { get; private set; }

    internal void EmitLibraryDelegateThunk(IMethodSymbol method, bool isVirtual, SyntaxNode syntax, ITypeSymbol? constrainedTo = null)
    {
        InLibraryDelegateThunk = true;
        var instance = method.IsStatic ? null
            : new IlValueOperation(syntax, method.ContainingType, () => _fn.Fn.Param(0), nonNull: true);
        var arguments = method.Parameters.Select((p, i) =>
        {
            var param = _fn.Fn.Param((uint)(i + 1));
            IOperation operand = p.RefKind == RefKind.None
                ? new IlValueOperation(syntax, p.Type, () => param)
                : new IlValueOperation(syntax, p.Type, () => LoadValue(param, S(p.Type)), param);
            return (IArgumentOperation)new IlArgumentOperation(syntax, p, operand);
        }).ToImmutableArray();
        var invocation = new IlInvocationOperation(syntax, method, instance, isVirtual && !method.IsStatic, arguments, constrainedTo);
        if (method.RefKind != RefKind.None) _b.Ret(EmitInvocation(invocation));
        else
        {
            var result = EmitValue(invocation);
            if (method.ReturnsVoid) _b.RetVoid();
            else _b.Ret(ToStorageIfNeeded(result, method.ReturnType));
        }
        Finish();
    }

    /// <summary>
    /// The body of ModuleCodeGen.OpenInstanceFunction: (ignored target, this, args...) => this.method(args...), the
    /// entry point of an open instance delegate (MethodInfo.CreateDelegate of an instance method without a target:
    /// the delegate's first parameter is the receiver). Virtual and interface methods dispatch on it, as in .NET.
    /// </summary>
    internal void EmitOpenInstanceThunk(IMethodSymbol method, SyntaxNode syntax)
    {
        var instance = new IlValueOperation(syntax, method.ContainingType, () => _fn.Fn.Param(1));
        var arguments = method.Parameters.Select((p, i) => (IArgumentOperation)new IlArgumentOperation(syntax, p,
            new IlValueOperation(syntax, p.Type, () => _fn.Fn.Param((uint)(i + 2))))).ToImmutableArray();
        var isVirtual = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        LLVMValueRef result = default;
        if (!_m.IsUserMethod(method) && method.AssociatedSymbol is IPropertySymbol property && method.ContainingType.TypeKind != TypeKind.Interface
            && method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet)
        {
            // Library accessors are properties to the source path (string.Length), not methods it can call.
            var indexArguments = method.MethodKind == MethodKind.PropertySet ? arguments.RemoveAt(arguments.Length - 1) : arguments;
            var reference = new IlPropertyReferenceOperation(syntax, property, instance, [.. indexArguments.Select((a, i) =>
                (IArgumentOperation)new IlArgumentOperation(syntax, property.Parameters[i], a.Value))], null);
            if (method.MethodKind == MethodKind.PropertyGet) result = EmitValue(reference);
            else
            {
                var value = arguments[^1].Value;
                EmitPropertySet(reference, () => EmitValue(value), S(property.Type));
            }
        }
        else result = EmitValue(new IlInvocationOperation(syntax, method, instance, isVirtual, arguments, null));
        if (method.ReturnsVoid) _b.RetVoid();
        else _b.Ret(ToStorageIfNeeded(result, method.ReturnType));
        Finish();
    }

    private LLVMValueRef ToStorageIfNeeded(LLVMValueRef value, ITypeSymbol type) =>
        value.Type.Handle == T.Value(type).Handle ? value : Coerce(value, type, type);

    /// <summary>Resolves a user virtual method on <paramref name="self"/> via its vtable (delegate binding).</summary>
    private LLVMValueRef LoadVirtualFunction(IMethodSymbol method, LLVMValueRef self, INamedTypeSymbol? receiverClass = null)
    {
        _m.NoteVirtualCall(method);
        if (method.IsGenericMethod)
        {
            if (_m.IsCanonDependentMethod(method))
            {
                _m.NoteGenericVirtualDelegateRoot(method);
                return LoadSharedHandle(SharedHandle.GenericVirtualDispatcher, method);
            }
            if (method.ContainingType.TypeKind == TypeKind.Interface)
            {
                if (_m.Compilation.GetSpecialType(SpecialType.System_String).AllInterfaces.Contains(method.ContainingType, SymbolEqualityComparer.Default))
                    _m.RequestStringInterface(method.ContainingType);
                _m.RequestArrayInterface(method.ContainingType);
            }
            var dispatcher = _m.GenericInterfaceDispatcherFor(method);
            _m.NoteGenericVirtualDelegateTarget(dispatcher.Fn, method);
            return dispatcher.Fn;
        }
        if (method.ContainingType.TypeKind == TypeKind.Interface)
        {
            // `ldvirtftn IFoo::M` / `obj.M` with obj typed as an interface: the implementation comes from
            // the object's interface map, like an interface call (InterfaceDispatch).
            var itf = method.ContainingType;
            var index = _m.InterfaceSlotIndex(itf, method);
            if (_m.IsCanonDependent(itf))
            {
                var handle = SharedHandleOf(SharedHandle.Interface, itf)!.Value;
                if (!_instantiatingArgument.IsNull)
                {
                    _m.NoteSharedMethodInterfaceDispatch(_method!, method, index);
                    _m.NoteSharedMethodInterfaceDelegateSlot(_method!, itf, index);
                }
                else
                {
                    var canonicalOwner = _m.GetLayout(_method!.ContainingType).Type;
                    _m.NoteSharedInterfaceDispatch(canonicalOwner, method, index);
                    _m.NoteSharedInterfaceDelegateSlot(canonicalOwner, itf, index);
                }
                var cached = CallRuntime("csrt_interface_slots_cached_shared", L.Ptr, [L.Ptr, L.Ptr, L.Ptr], self, handle, _m.NewInterfaceCallSiteCache(_fn.Fn, _icacheIndex++));
                return _b.Load(L.Ptr, _b.InBoundsGep(L.I8, cached, [L.ConstUInt(L.I64, (ulong)index * T.PointerSize)], "islot"), "ifn");
            }
            _m.NoteInterfaceDispatch(itf, index);
            _m.NoteInterfaceDelegateSlot(itf, index);
            var slots = InterfaceSlotTable(self, itf);
            return _b.Load(L.Ptr, _b.InBoundsGep(L.I8, slots, [L.ConstUInt(L.I64, (ulong)index * T.PointerSize)], "islot"), "ifn");
        }
        var layout = _m.GetLayout(receiverClass ?? method.ContainingType);
        var root = _m.RootOf(method);
        if (!layout.SlotOf.TryGetValue(root, out var slot))
            throw CompileError.Unsupported($"delegate to virtual method '{method}'", method);
        _m.NoteVirtualDispatch(root, layout);
        _m.NoteVirtualDelegateSlot(root, layout);
        var mt = _b.Load(L.Ptr, self, "mt");
        var offset = T.Target.SizeOf(T.MethodTableHeader) + (ulong)slot * T.PointerSize;
        return _b.Load(L.Ptr, _b.InBoundsGep(L.I8, mt, [L.ConstUInt(L.I64, offset)], "slot"), "vfn");
    }

    private LLVMValueRef EmitDelegateInvoke(IInvocationOperation inv)
    {
        var invoke = S(inv.TargetMethod);
        var d = EmitValue(inv.Instance!);
        NullCheck(d);
        var args = new LLVMValueRef[1 + invoke.Parameters.Length];
        foreach (var argument in inv.Arguments) args[1 + argument.Parameter!.Ordinal] = EmitArgument(argument, invoke);

        List<LLVMTypeRef> parameters = [L.Ptr];
        foreach (var p in invoke.Parameters) parameters.Add(p.RefKind == RefKind.None ? T.Value(p.Type) : L.Ptr);
        var returnType = invoke.RefKind != RefKind.None ? L.Ptr : T.Value(invoke.ReturnType);
        var fnType = L.FunctionType(returnType, [.. parameters]);
        return InvokeDelegate(d, returnType, (target, fn) =>
        {
            args[0] = target;
            return _b.Call(fnType, fn, args);
        });
    }

    /// <summary>
    /// Body of a runtime-implemented delegate Invoke method (an IL delegate's `Invoke` with
    /// MethodImplAttributes.Runtime, or a source delegate's `Invoke` bound via method group / ldftn):
    /// dispatches through the delegate's target/fn or multicast invocation list.
    /// </summary>
    internal void EmitDelegateInvokeThunk()
    {
        var invoke = _method!;
        var d = _this;
        NullCheck(d);
        List<LLVMTypeRef> parameters = [L.Ptr];
        var args = new LLVMValueRef[1 + invoke.Parameters.Length];
        foreach (var p in invoke.Parameters)
        {
            parameters.Add(p.RefKind == RefKind.None ? T.Value(S(p.Type)) : L.Ptr);
            args[1 + p.Ordinal] = ParamOf((uint)(1 + p.Ordinal));
        }
        var returnType = invoke.RefKind != RefKind.None ? L.Ptr : T.Value(S(invoke.ReturnType));
        var fnType = L.FunctionType(returnType, [.. parameters]);
        var result = InvokeDelegate(d, returnType, (target, fn) =>
        {
            args[0] = target;
            return _b.Call(fnType, fn, args);
        });
        if (returnType.IsVoid) _b.RetVoid();
        else _b.Ret(result);
        Finish();
    }
}
