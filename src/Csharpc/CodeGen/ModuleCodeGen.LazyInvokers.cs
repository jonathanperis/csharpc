using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Pay-for-play invokers of the methods a type's member lists describe (GetMethods, [DynamicallyAccessedMembers],
/// [DynamicDependency]). A method record's invoker (MethodBase.Invoke's stub) and function (MethodInfo.CreateDelegate)
/// call the method, so making them compiles it and everything it reaches. They are made only once the program
/// can use them: when the corelib's RuntimeMethodInfo.Invoke or CreateDelegate is lowered. A program that lists a
/// slice's ~100 Write overloads to find properties or attributes, and never invokes a method through reflection,
/// carries their metadata but not their code. Constructors and property accessors keep eager invokers
/// (Activator, DI and PropertyInfo.GetValue reach them through other paths).
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly List<MethodRecordData> _lazyInvokerRecords = [];
    private readonly List<MethodRecordData> _directFunctionRecords = [];
    private bool _methodInvokeLowered, _methodDelegateLowered;
    private int _lazyInvokersFilled = -1;

    /// <summary>Notes the corelib members that read a method record's invoker or function.</summary>
    private void NoteReflectionUse(IMethodSymbol method)
    {
        if (method.ContainingType is not { Name: "RuntimeMethodInfoImpl" } || !CoreLib.IsCoreLib(method)) return;
        if (method.Name == "Invoke" && method.Parameters.Length == 5) _methodInvokeLowered = true;
        else if (method.Name == "CreateDelegate" && method.Parameters.Length == 2) _methodDelegateLowered = true;
    }

    /// <summary>Makes the invokers and functions the program can now use; true when that created work.</summary>
    private bool EmitLazyInvokers()
    {
        if (!_methodInvokeLowered && !_methodDelegateLowered) return false;
        // Every record is visited once per state of the two flags (records added meanwhile are visited too).
        var state = (_methodInvokeLowered ? 1 : 0) | (_methodDelegateLowered ? 2 : 0);
        if (_lazyInvokersFilled == state && _lazyInvokerRecords.Count == _lazyInvokerScanned) return false;
        if (_lazyInvokersFilled != state) _lazyInvokerScanned = 0;
        _lazyInvokersFilled = state;
        var any = false;
        while (_lazyInvokerScanned < _lazyInvokerRecords.Count)
            any |= FillLazyInvoker(_lazyInvokerRecords[_lazyInvokerScanned++], _methodInvokeLowered, _methodDelegateLowered);
        return any;
    }

    private int _lazyInvokerScanned;

    /// <summary>
    /// Makes a listed method's invoker and/or function. They aren't roots of the program: what they reach counts as
    /// reached from the method itself, so an IL method below one that csharpc can't compile (a Razor slice's
    /// Write(decimal) reaching decimal's IUtf8SpanFormattable) becomes the explicit run-time stub of an unreached
    /// method, not a compile error of a program that never invokes it.
    /// </summary>
    private bool FillLazyInvoker(MethodRecordData record, bool invoke, bool function)
    {
        if (record.Method is not { } method) return false;
        if (!(invoke && record.InvokePending) && !(function && record.FunctionPending) && !(function && record.OpenPending)) return false;
        var outerCaller = _currentCaller;
        _currentCaller = method;
        try
        {
            if (invoke && record.InvokePending)
            {
                record.InvokePending = false;
                record.Invoke = ReflectionInvoker(method);
            }
            if (function && record.FunctionPending)
            {
                record.FunctionPending = false;
                AssignRecordFunction(record);
            }
            if (function && record.OpenPending)
            {
                record.OpenPending = false;
                record.OpenFunction = OpenInstanceFunction(method);
            }
        }
        finally { _currentCaller = outerCaller; }
        return true;
    }

    /// <summary>Records whose invoker or function the program never needed: none (nothing reads them).</summary>
    private void FinishLazyInvokers()
    {
        foreach (var record in _lazyInvokerRecords)
        {
            if (record.InvokePending) record.Invoke = LlvmContext.Null(Llvm.Ptr);
            if (record.FunctionPending) record.Function = LlvmContext.Null(Llvm.Ptr);
            if (record.OpenPending) record.OpenFunction = LlvmContext.Null(Llvm.Ptr);
            record.InvokePending = record.FunctionPending = record.OpenPending = false;
        }
    }

    /// <summary>
    /// The method's own function for MethodInfo.CreateDelegate: an instance method of a class is called as a delegate
    /// calls its function, (target, args...); a static method through the thunk with the delegate calling convention
    /// (an ignored target first); null otherwise.
    /// A method csharpc can't compile (a parameter of a type it doesn't support) has none: CreateDelegate of it throws
    /// NotSupportedException, as invoking it does (ReflectionInvoker).
    /// </summary>
    private void AssignRecordFunction(MethodRecordData record)
    {
        if (record.Method is not { } method) return;
        var fn = RecordFunction(method, out var isDirect);
        record.Function = fn;
        if (isDirect && !fn.IsNull)
        {
            record.DirectFunctionName = Native.LLVMGetValueName(fn);
            _directFunctionRecords.Add(record);
        }
    }

    /// <summary>
    /// Refreshes direct method functions cached in <see cref="MethodRecordData.Function"/> in case subsequent
    /// lowering or dictionary passes (<c>ReplaceWithStub</c>, <c>ThrowingStub</c>, <c>FillSharedDictionaries</c>)
    /// deleted and replaced the original LLVM function before reflection metadata emission.
    /// </summary>
    private void RefreshDirectRecordFunctions()
    {
        foreach (var record in _directFunctionRecords)
        {
            if (record.Method is not { } method) continue;
            var fn = record.DirectFunctionName is { Length: > 0 } name ? Module.GetFunction(name) : default;
            if (fn.IsNull && _functions.TryGetValue(FunctionKeyOf(method), out var live)) fn = live.Fn;
            record.Function = fn.IsNull ? LlvmContext.Null(Llvm.Ptr) : fn;
            if (!fn.IsNull) record.DirectFunctionName = Native.LLVMGetValueName(fn);
        }
    }

    private void UpdateDirectRecordFunction(LLVMValueRef oldFn, LLVMValueRef newFn)
    {
        var newName = Native.LLVMGetValueName(newFn);
        foreach (var record in _directFunctionRecords)
        {
            if (record.Function.Handle != oldFn.Handle) continue;
            record.Function = newFn;
            record.DirectFunctionName = newName;
        }
    }

    private void UpdateDirectRecordFunctions(Dictionary<nint, LLVMValueRef> replacements)
    {
        foreach (var record in _directFunctionRecords)
        {
            if (!replacements.TryGetValue(record.Function.Handle, out var newFn)) continue;
            record.Function = newFn;
            record.DirectFunctionName = Native.LLVMGetValueName(newFn);
        }
    }

    private IMethodSymbol FunctionKeyOf(IMethodSymbol method)
    {
        method = CoreLib.Map(method);
        if (IsExtensionImplementation(method)) method = ExtensionMemberFor(method);
        var generic = TypeSubstitution.IsGenericContext(method);
        if (!generic) method = method.OriginalDefinition;
        if (method.PartialDefinitionPart is { } partialDefinition) method = partialDefinition;
        if (generic && SharedGenerics && SharedGenericsInfo.ShareAs(method) is { } canonical
            && !SymbolEqualityComparer.Default.Equals(canonical, method)
            && (!SharedGenericsInfo.NeedsInstantiatingArgument(canonical) || IsCanonDependentMethod(method)))
            return canonical;
        return method;
    }

    private LLVMValueRef RecordFunction(IMethodSymbol method, out bool isDirect)
    {
        isDirect = false;
        try
        {
            if (!method.IsAbstract && !method.IsStatic && method.MethodKind == MethodKind.Ordinary && method.ContainingType.IsReferenceType
                && !TypeSubstitution.IsOpen(method.ContainingType) && IsUserMethod(method))
            {
                isDirect = true;
                return GetFunction(method).Fn;
            }
            if (!method.IsAbstract && !method.IsStatic && method.MethodKind == MethodKind.Ordinary && method.ContainingType.TypeKind == TypeKind.Struct
                && !TypeSubstitution.IsOpen(method.ContainingType) && IsUserMethod(method) && !CoreLib.IsInstanceShadow(method))
            {
                var unbox = UnboxingThunk(method);
                MarkAddressSignificant(unbox);
                return unbox;
            }
            return method is { IsStatic: true, MethodKind: MethodKind.Ordinary } && IsUserMethod(method) ? StaticThunk(method)
                : LlvmContext.Null(Llvm.Ptr);
        }
        catch (CompileError error)
        {
            isDirect = false;
            if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine($"[csharpc] no delegate function for {method}: {error.Message}");
            return LlvmContext.Null(Llvm.Ptr);
        }
    }

    /// <summary>
    /// Can a record's method be the target of an open instance delegate (CreateDelegate without a target)? An instance
    /// method of a class or interface, by-value parameters and result, no open generics: the delegate's first parameter
    /// is the receiver, and a value type's would be a `ref` one.
    /// </summary>
    private static bool OpenInstanceDelegatable(IMethodSymbol method) =>
        !method.IsStatic && method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
        && method.ContainingType is { TypeKind: TypeKind.Class or TypeKind.Interface }
        && method.Parameters.All(p => p.RefKind == RefKind.None && p.Type is not (IPointerTypeSymbol or IFunctionPointerTypeSymbol) && !p.Type.IsRefLikeType)
        && method.ReturnType is not (IPointerTypeSymbol or IFunctionPointerTypeSymbol) && !method.ReturnType.IsRefLikeType && method.RefKind == RefKind.None
        && !method.IsGenericMethod && !TypeSubstitution.IsOpen(method);

    /// <summary>
    /// The entry point (ignored target, this, args...) of an open instance delegate over <paramref name="method"/>
    /// (MethodInfo.CreateDelegate(Type) of an instance method); null when csharpc can't call the method, which makes
    /// the corelib's CreateDelegate throw NotSupportedException.
    /// </summary>
    private LLVMValueRef OpenInstanceFunction(IMethodSymbol method)
    {
        // The signature's types are inside the try: a method whose parameter or result is a type csharpc can't map
        // (Type.TypeHandle returns System.RuntimeTypeHandle) has no open delegate function, it is not a compile error.
        try
        {
            List<LLVMTypeRef> parameters = [Llvm.Ptr, Llvm.Ptr];
            foreach (var p in method.Parameters) parameters.Add(Types.Value(p.Type));
            var type = Llvm.FunctionType(Types.Value(method.ReturnType), [.. parameters]);
            return SyntheticFunction(Mangler.Method(method) + "$opendelegate", type, (g, syntax) => g.EmitOpenInstanceThunk(method, syntax));
        }
        catch (CompileError error)
        {
            if (Environment.GetEnvironmentVariable("CSHARPC_TRACE") == "1") Console.Error.WriteLine($"[csharpc] no open delegate function for {method}: {error.Message}");
            return LlvmContext.Null(Llvm.Ptr);
        }
    }
}
