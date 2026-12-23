using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// CsharpcCoreLib.CoreIntrinsics: extern generic helpers whose bodies codegen synthesizes per
/// instantiation. They give the corelib's EqualityComparer&lt;T&gt;.Default / Comparer&lt;T&gt;.Default exact
/// .NET semantics without boxing primitives (Dictionary&lt;int, V&gt; hashes an int inline):
///
///   AreEqual&lt;T&gt;(a, b)  — EqualityComparer&lt;T&gt;.Default.Equals: IEquatable&lt;T&gt; if implemented, else Equals(object);
///                         double.Equals(NaN, NaN) is true; nulls compare equal to each other only.
///   HashOf&lt;T&gt;(a)       — EqualityComparer&lt;T&gt;.Default.GetHashCode (0 for null).
///   Compare&lt;T&gt;(a, b)   — Comparer&lt;T&gt;.Default.Compare: primitives directly, strings with culture (ICU root)
///                         collation, IComparable&lt;T&gt; / IComparable; null sorts first.
/// </summary>
/// <summary>A property/indexer reference captured as an assignment target: receiver and arguments, already evaluated.</summary>
public sealed record PropertyCapture(IPropertySymbol Property, LLVMValueRef Self, LLVMValueRef[] Arguments);

public sealed partial class FunctionCodeGen
{
    /// <summary>
    /// `dict[key] = c ? a : b`: Roslyn's CFG captures the indexer reference before the branches.
    /// Evaluate its receiver and arguments once (spilled to slots); later reads/writes of the capture
    /// call the getter/setter with them.
    /// </summary>
    private PropertyCapture CaptureProperty(IPropertyReferenceOperation p)
    {
        var property = S(p.Property);
        var accessor = property.SetMethod ?? property.GetMethod!;
        LLVMValueRef self = default;
        if (!property.IsStatic)
        {
            var value = Receiver(p.Instance!, accessor);
            self = NewTemp(L.Ptr, "prop.self");
            _b.Store(value, self);
        }
        var args = p.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a =>
        {
            var v = EmitArgument(a, accessor);
            var slot = NewTemp(v.Type, "prop.arg");
            _b.Store(v, slot);
            return slot;
        }).ToArray();
        return new PropertyCapture(property, self, args);
    }

    private LLVMValueRef[] CapturedAccessorArgs(PropertyCapture pc, IMethodSymbol accessor, LLVMValueRef[] extra)
    {
        List<LLVMValueRef> args = [];
        if (pc.Self.Handle != 0) args.Add(_b.Load(L.Ptr, pc.Self));
        args.AddRange(pc.Arguments.Select(slot => _b.Load(Native.LLVMGetAllocatedType(slot), slot)));
        args.AddRange(extra);
        return [.. args];
    }

    private LLVMValueRef CallAccessorDirect(IMethodSymbol accessor, LLVMValueRef[] args)
    {
        if (accessor.ContainingType.TypeKind == TypeKind.Interface) return InterfaceDispatch(accessor, args[0], args);
        if (!_m.IsUserMethod(accessor)) throw CompileError.Unsupported($"captured library property accessor '{accessor}'", accessor);
        if (ModuleCodeGen.HasThis(accessor) && !accessor.ContainingType.IsValueType) NullCheck(args[0]);
        return CallMethod(accessor, args);
    }

    private LLVMValueRef GetCapturedProperty(PropertyCapture pc)
    {
        var getter = GetterOf(pc.Property) ?? throw CompileError.Unsupported($"reading set-only property '{pc.Property.Name}'", pc.Property);
        return CallAccessorDirect(getter, CapturedAccessorArgs(pc, getter, []));
    }

    private LLVMValueRef SetCapturedProperty(PropertyCapture pc, LLVMValueRef value)
    {
        // A getter-only override writes through the nearest overridden property's setter (as SetProperty does).
        var setter = pc.Property.SetMethod ?? (pc.Property.IsOverride ? SetterOf(pc.Property) : null);
        if (setter is null)
        {
            // Get-only auto-property assigned in a constructor: write its backing field.
            var field = BackingField(pc.Property);
            var address = field.IsStatic ? StaticFieldAddress(field) : FieldAddressOn(_b.Load(L.Ptr, pc.Self), field);
            StoreValue(ToStorage(value, S(field.Type)), address);
            return value;
        }
        CallAccessorDirect(setter, CapturedAccessorArgs(pc, setter, [value]));
        return value;
    }

    private bool IsCoreIntrinsic(IMethodSymbol target) =>
        _m.CoreLib.IntrinsicsType is { } ci && SymbolEqualityComparer.Default.Equals(target.ContainingType.OriginalDefinition, ci);

    private LLVMValueRef EmitCoreIntrinsic(IMethodSymbol target, IInvocationOperation inv)
    {
        var args = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, target)).ToArray();
        var t = target.TypeArguments.Length > 0 ? target.TypeArguments[0] : null;
        return target.Name switch
        {
            "AreEqual" => EqualsOf(t!, args[0], args[1], inv),
            "HashOf" => HashOf(t!, args[0], inv),
            "Compare" => CompareOf(t!, args[0], args[1], inv),
            "IsValueType" => t!.IsValueType ? L.True : L.False,
            "Box" => BoxOrThrow(t!, args[0], inv),
            "FormatValue" => FormatValueDirect(S(t!), args, inv),
            "Unbox" => UnboxOrThrow(t!, args[0], inv),
            "CastOrThrow" => CastOrThrow(t!, args[0], inv),
            "FastAllocateString" => FastAllocateString(args[0]),
            "NewPrimitiveArrayNoClear" => NewArray(S(t!), _b.Cast(LLVMOpcode.SExt, args[0], L.I64), clear: false),
            "ClearTaggedArray" => ClearTaggedArray(args[0]),
            "CloneTaggedArray" => CloneTaggedArray(args[0]),
            "ObjectAddress" => args[0],
            "MdArrayElement" => MdArrayElement(S(t!), args[0], args[1]),
            "StringChars" => MakeSpan(_b.StructGep(T.StringHeader, args[0], 2), LoadStringLength(args[0])),
            "DoubleToBits" => _b.Cast(LLVMOpcode.BitCast, args[0], L.I64),
            "BitsToDouble" => _b.Cast(LLVMOpcode.BitCast, args[0], L.F64),
            "SingleToBits" => _b.Cast(LLVMOpcode.BitCast, args[0], L.I32),
            "BitsToSingle" => _b.Cast(LLVMOpcode.BitCast, args[0], L.F32),
            // decimal is { i32 flags, i32 hi, i64 lo } (runtime/decimal.c)
            "DecimalFlags" => _b.ExtractValue(args[0], 0),
            "DecimalHi" => _b.ExtractValue(args[0], 1),
            "DecimalLo" => _b.ExtractValue(args[0], 2),
            "MakeDecimal" => _b.InsertValue(_b.InsertValue(_b.InsertValue(LlvmContext.Null(DecimalType), args[0], 0), args[1], 1), args[2], 2),
            // DateTime is its i64 _dateData (BclValueTypes.cs)
            "DateTimeData" or "MakeDateTime" => args[0],
            // An object reference as a native-sized integer and back (the GC never moves objects).
            "ObjectToPointer" => args[0].Type.Kind == LLVMTypeKind.Pointer
                ? _b.Cast(LLVMOpcode.PtrToInt, args[0], T.Value(_m.Compilation.GetSpecialType(SpecialType.System_IntPtr))) : args[0],
            "ReinterpretAs" => args[0],
            "ReverseThunkTable" or "NativeInvokeThunk" or "DelegateTypeTable" => DelegateThunkIntrinsic(target.Name, S(t!), inv),
            "ReverseThunkTableOf" => _b.Call(_m.ReverseThunkLookupFn().Type, _m.ReverseThunkLookupFn().Fn, [args[0]]),
            "SizeOf" => L.ConstInt(L.I32, (long)T.Target.SizeOf(T.Storage(S(t!)))),
            "SpanAddress" => _b.Cast(LLVMOpcode.PtrToInt, SpanPointer(args[0]), T.NativeInt),
            "SpanOf" or "ReadOnlySpanOf" or "MemoryOf" => MakeSpan(args[0], args[1]),
            "RefAddress" => _b.Cast(LLVMOpcode.PtrToInt, args[0], T.NativeInt),
            "PointerToObject" => args[0].Type.Kind == LLVMTypeKind.Pointer ? args[0] : _b.Cast(LLVMOpcode.IntToPtr, args[0], L.Ptr),
            "IsInstanceOfType" => CallRuntime("csrt_type_is_instance", L.I1, [L.Ptr, L.Ptr], args[0], args[1]),
            "CompareStrings" => CallRuntime("csrt_string_compare_culture", L.I32, [L.Ptr, L.Ptr, L.I1], args[0], args[1], L.False),
            "UnhandledException" => UnhandledException(args[0]),
            "CaptureStackTrace" => CallRuntime("csrt_exception_capture_trace", L.Ptr, [L.Ptr], args[0]),
            "LibraryFrames" => LibraryFrames(args[0], inv, preset: true),
            "AppendLibraryFrames" => LibraryFrames(args[0], inv, preset: false),
            "ThrowWithStackTrace" => ThrowWithStackTrace(args[0], args[1]),
            "ResourceStrings" => _m.ResourceStringsFn() is var rfn ? _b.Call(rfn.Type, rfn.Fn, []) : default,
            "IsCoroutineIterator" => CallRuntime("csrt_is_iterator", L.I1, [L.Ptr], args[0]),
            "RuntimeConfig" => _m.AppContextBlob(_b),
            "LoadableAssemblies" => _m.LoadableAssembliesBlob(_b),
            "MetadataAssemblies" => _m.MetadataAssembliesBlob(_b),
            "ManifestResourceIndex" => _m.ManifestResourceIndex(_b),
            "ModuleVersionIds" => _m.ModuleVersionIdsBlob(_b),
            "AssemblyReferences" => _m.AssemblyReferencesBlob(_b),
            "AssemblyTypeNames" => _m.AssemblyTypeNamesBlob(_b),
            "AssemblyTypeTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.AssemblyTypeTable(), T.NativeInt),
            "ManifestResourceData" => _m.ManifestResourceData(),
            // The shared framework the program was compiled against ("11.0.0"; "11.0.0-rc.2.26504.105" for an RC), as NativeAOT
            // bakes in its System.Private.CoreLib's version.
            "TargetArchitecture" => L.ConstInt(L.I32, _m.Types.Target.IsX86_64 ? (int)System.Runtime.InteropServices.Architecture.X64
                : _m.Types.Target.IsWasm ? (int)System.Runtime.InteropServices.Architecture.Wasm
                : _m.Types.Target.IsAArch64 ? (int)System.Runtime.InteropServices.Architecture.Arm64
                : (int)System.Runtime.InteropServices.Architecture.X64),
            "HasNativeIntegerConversion" => NativeIntegerConversionArch() is not null ? L.True : L.False,
            "ConvertToInt32Native" => NativeIntegerConversion(args[0], L.I32),
            "ConvertToInt64Native" => NativeIntegerConversion(args[0], L.I64),
            "FrameworkVersion" => _m.StringLiteral(Frontend.SharedFramework.ProductVersion
                ?? (Path.GetFileName(Frontend.SharedFramework.Directory?.TrimEnd('/', '\\') ?? "") is { Length: > 0 } version ? version : "11.0.0")),
            "TypeInfoTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.TypeInfoTable(), T.NativeInt),
            "TypeAttributesQueried" => NoteTypeAttributesQueried(),
            "MethodAttributesQueried" => NoteMethodAttributesQueried(),
            "DelegateMethodReflected" => NoteDelegateMethodReflected(),
            "AssemblyReferencesAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.AssemblyReferencesTable(), T.NativeInt),
            "NullabilityQueried" => NoteNullabilityQueried(),
            "EnumParseTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.EnumParseTable(), T.NativeInt),
            "AttributeDataUsed" => _m.NoteAttributeDataUsed(),
            "ReflectionTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.ReflectionTable(), T.NativeInt),
            "DelegateMethodTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.DelegateMethodTable(), T.NativeInt),
            "VirtualDelegateMethodTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.VirtualDelegateMethodTable(), T.NativeInt),
            "IsExactClass" => IsExactClass(S(t!), args[0], inv),
            "IsBitwiseEquatable" => IsBitwiseEquatable(S(t!)) ? L.True : L.False,
            "DelegateSignatureTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.DelegateSignatureTable(), T.NativeInt),
            "DefaultMemberTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.DefaultMemberTable(), T.NativeInt),
            "ObjectArrayThunkTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.ObjectArrayThunkTable(), T.NativeInt),
            "GenericMethodTableAddress" => _b.Cast(LLVMOpcode.PtrToInt, _m.GenericMethodTable(), T.NativeInt),
            "OperatorsKept" => _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.I8, _m.OperatorsKeptFlag()), L.ConstInt(L.I8, 0)),
            "TrimmedReflection" => L.ConstInt(L.I1, _m.TrimmedReflection ? 1 : 0),
            "UseSystemResourceKeys" => L.ConstInt(L.I1, _m.UsesSystemResourceKeys ? 1 : 0),
            "DelegateFunction" => _b.Cast(LLVMOpcode.PtrToInt, LastDelegateField(args[0], 2), T.NativeInt),
            "DelegateTargetObject" => LastDelegateField(args[0], 1),
            "TryFaultAsyncTask" => CallRuntime("csrt_task_try_fault_async", L.I1, [L.Ptr, L.Ptr], args[0], args[1]),
            "NewTypedTask" => EmitNewTypedTask(S(t!), args[0]),
            "CompareStringsWith" => CallRuntime("csrt_string_compare_with", L.I32, [L.Ptr, L.Ptr, L.I32], args[0], args[1], args[2]),
            "ResourceObjectHook" => ProgramHook("ResourceObject", target, args),
            "ResourceObjectFromBytesHook" => ProgramHook("ResourceObjectFromBytes", target, args),
            "ResourceObjectFromStreamHook" => ProgramHook("ResourceObjectFromStream", target, args),
            "HasConverterResources" => _m.HasConverterResources() ? L.True : L.False,
            "HasNonStringResources" => _m.HasNonStringResources() ? L.True : L.False,
            "EventSourcesOn" => _m.DefaultEventSourcesOn ? L.True : L.False,
            "EventSourcesOnFor" => _m.DefaultEventSourcesOn && !IsCsharpcOwn(S(t!)) ? L.True : L.False,
            "NestedTypeTable" => _b.Call(_m.NestedTypesFunction().Type, _m.NestedTypesFunction().Fn, [args[0], args[1]]),
            // A CancellationToken is its source object (null: None), a ValueTask its task (null: default), so these are reinterpretations.
            "TokenSource" or "SourceToken" or "ValueTaskObject" => args[0],
            "ArrayAcceptsValueType" => EmitArrayAcceptsValueType(S(t!), args[0], inv),
            // `extern R csrt_name(...)`: a direct call of that C runtime function (runtime/*.c).
            _ when target.Name.StartsWith("csrt_", StringComparison.Ordinal) => CallRuntime(target.Name,
                target.ReturnsVoid ? L.Void : T.Value(target.ReturnType), [.. target.Parameters.Select(p => T.Value(p.Type))], args),
            _ => throw CompileError.Unsupported($"corelib intrinsic '{target.Name}'", inv),
        };
    }

    /// <summary>CoreIntrinsics.ArrayAcceptsValueType&lt;T&gt;: whether a reference-element array can store boxed T values.</summary>
    private LLVMValueRef EmitArrayAcceptsValueType(ITypeSymbol type, LLVMValueRef array, IOperation inv)
    {
        if (!type.IsValueType) return L.False;
        var isNullable = TypeMapper.IsNullable(type);
        LLVMValueRef mt = LlvmContext.Null(L.Ptr);
        if (!isNullable)
        {
            if (SharedHandleOf(SharedHandle.CastOrNull, type) is { } shared) mt = shared;
            else
            {
                try { mt = TypeTestMethodTable(type) ?? MethodTableFor(type, inv); }
                catch (CompileError e) when (e.Id != "CSLLVM0004") { }
            }
        }
        return CallRuntime("csrt_array_accepts_value_type", L.I1, [L.Ptr, L.Ptr, L.I1], array, mt, isNullable ? L.True : L.False);
    }

    /// <summary>CoreIntrinsics.IsExactClass&lt;T&gt;: obj is non-null and its method table is T's.</summary>
    private LLVMValueRef IsExactClass(ITypeSymbol type, LLVMValueRef obj, IOperation at)
    {
        var mt = SharedHandleOf(SharedHandle.Cast, type) ?? MethodTableFor(type, at);
        var entry = _b.InsertBlock;
        var load = NewBlock("exact.load");
        var done = NewBlock("exact.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, obj, LlvmContext.Null(L.Ptr)), done, load);
        _b.PositionAtEnd(load);
        var same = _b.ICmp(LLVMIntPredicate.EQ, _b.Load(L.Ptr, obj, "mt"), mt);
        var loadEnd = _b.InsertBlock;
        _b.Br(done);
        _b.PositionAtEnd(done);
        var phi = _b.Phi(L.I1, "exact");
        IrBuilder.AddIncoming(phi, L.False, entry);
        IrBuilder.AddIncoming(phi, same, loadEnd);
        return phi;
    }

    /// <summary>
    /// CoreIntrinsics.*Hook: calls the CsharpcCoreLib.ProgramHooks member the front end generated into the
    /// program (Frontend/ResourceConverters.cs); without one, nothing happens (null for a value). A
    /// precompiled corelib (ADR 0015) can't name code of the program it is linked into.
    /// </summary>
    private LLVMValueRef ProgramHook(string name, IMethodSymbol intrinsic, LLVMValueRef[] args)
    {
        var hooks = _m.Compilation.Assembly.GetTypeByMetadataName(CoreLib.Namespace + ".ProgramHooks");
        if (hooks?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault() is not { } hook)
            return intrinsic.ReturnsVoid ? default : LlvmContext.Null(L.Ptr);
        return DirectCall(hook, args);
    }

    /// <summary>CoreIntrinsics.LibraryFrames: preset the exception's trace with these library frames (no-op without stack traces).</summary>
    private LLVMValueRef LibraryFrames(LLVMValueRef exception, IInvocationOperation inv, bool preset)
    {
        if (_m.StackTraces is null) return preset ? exception : L.False;
        var text = inv.Arguments.First(a => a.Parameter!.Ordinal == 1).Value.ConstantValue.Value as string
            ?? throw CompileError.Unsupported("LibraryFrames with a non-constant frame list", inv);
        var (table, count) = LibraryFrameTable(text);
        CallRuntime(preset ? "csrt_trace_preset" : "csrt_trace_append_library", L.Void, [L.Ptr, L.Ptr, L.I32], exception, table, L.ConstInt(L.I32, count));
        return preset ? exception : L.False;
    }

    /// <summary>
    /// The site descriptors of library frames, one per line (CoreIntrinsics.LibraryFrames): "---" is .NET's
    /// "--- End of stack trace from previous location ---" (an ExceptionDispatchInfo rethrow inside the
    /// library), a prefix "async " the frame of an async method (no such line follows it).
    /// </summary>
    internal (LLVMValueRef Table, int Count) LibraryFrameTable(string text)
    {
        var traces = _m.StackTraces!;
        if (traces.LibraryTables.TryGetValue(text, out var known)) return known;
        var sites = text.Split('\n').Select(frame => frame == "---" ? LlvmContext.Null(L.Ptr)
            : frame.StartsWith("async ", StringComparison.Ordinal)
                ? traces.SiteDescriptor(_m, traces.LibrarySite(frame["async ".Length..], StackTraceInfo.FrameFlags.Async))
                : traces.SiteDescriptor(_m, traces.LibrarySite(frame))).ToArray();
        var table = LlvmContext.ConstArray(L.Ptr, sites);
        return traces.LibraryTables[text] = (_m.Module.AddGlobal("csharpc.trace.library", Native.LLVMTypeOf(table), table, constant: true, linkage: LLVMLinkage.Internal), sites.Length);
    }

    private LLVMValueRef ThrowWithStackTrace(LLVMValueRef exception, LLVMValueRef captured)
    {
        CallRuntime("csrt_exception_throw_captured", L.Void, [L.Ptr, L.Ptr], exception, captured);
        return default;
    }

    private LLVMValueRef UnhandledException(LLVMValueRef exception)
    {
        CallRuntime("csrt_unhandled_exception", L.Void, [L.Ptr], exception);
        return default;
    }

    /// <summary>
    /// Calls a static CsharpcCoreLib.&lt;type&gt;.&lt;method&gt; (an implementation moved from the C runtime to C#),
    /// picked by name and parameter count. Its body is lowered on demand.
    /// </summary>
    /// <summary>A generic corelib helper instantiated for <paramref name="typeArgument"/>.</summary>
    internal LLVMValueRef CallCoreLibGeneric(string type, string method, ITypeSymbol typeArgument, params LLVMValueRef[] args)
    {
        var owner = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + type)
            ?? throw CompileError.Unsupported($"corelib type '{type}' not found", (ISymbol?)null!);
        var target = owner.GetMembers(method).OfType<IMethodSymbol>().Single(m => m.IsStatic && m.Parameters.Length == args.Length && m.IsGenericMethod);
        return DirectCall(target.Construct(S(typeArgument)), args);
    }

    private LLVMValueRef NoteNullabilityQueried()
    {
        _m.NoteNullabilityQueried();
        return default;
    }

    private LLVMValueRef NoteTypeAttributesQueried()
    {
        _m.NoteTypeAttributesQueried();
        return default;
    }

    private LLVMValueRef NoteDelegateMethodReflected()
    {
        _m.NoteDelegateMethodReflected(null);
        return default;
    }

    /// <summary>Records which delegate type's <c>Delegate.Method</c> / <c>GetMethodInfo()</c> was queried.</summary>
    internal void NoteDelegateMethodCall(Microsoft.CodeAnalysis.IOperation? receiver)
    {
        while (receiver is Microsoft.CodeAnalysis.Operations.IConversionOperation { Conversion.IsImplicit: true } conv)
            receiver = conv.Operand;
        var rawType = receiver is IlValueOperation { EntryType: { } et } ? et : receiver?.Type;
        var type = rawType is not null ? S(rawType) : null;
        _m.NoteDelegateMethodReflected(type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } del ? del : null);
    }

    private LLVMValueRef NoteMethodAttributesQueried()
    {
        _m.NoteMethodAttributesQueried();
        return default;
    }

    internal LLVMValueRef CallCoreLib(string type, string method, params LLVMValueRef[] args)
    {
        var owner = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + type)
            ?? throw CompileError.Unsupported($"corelib type '{type}' not found (is src/Csharpc/corelib shipped?)");
        var target = owner.GetMembers(method).OfType<IMethodSymbol>().Single(m => m.IsStatic && m.Parameters.Length == args.Length);
        return DirectCall(target, args);
    }

    /// <summary>A generic static method of a corelib type, e.g. ("ArrayChecks", "CopyToUntyped", [T]).</summary>
    internal LLVMValueRef CallCoreLibGenericMethod(string type, string method, ITypeSymbol[] typeArguments, params LLVMValueRef[] args)
    {
        var owner = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + type)
            ?? throw CompileError.Unsupported($"corelib type '{type}' not found (is src/Csharpc/corelib shipped?)");
        var target = owner.GetMembers(method).OfType<IMethodSymbol>()
            .Single(m => m.IsStatic && m.Parameters.Length == args.Length && m.TypeParameters.Length == typeArguments.Length);
        return DirectCall(target.Construct(typeArguments), args);
    }

    /// <summary>A static method of a (possibly generic) corelib type, e.g. ("ValueTaskSourceBridge`1", "Create", [T]).</summary>
    internal LLVMValueRef CallCoreLibGeneric(string metadataName, string method, ITypeSymbol[] typeArguments, params LLVMValueRef[] args)
    {
        var owner = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + metadataName)
            ?? throw CompileError.Unsupported($"corelib type '{metadataName}' not found (is src/Csharpc/corelib shipped?)", (ISymbol?)null!);
        if (typeArguments.Length > 0) owner = owner.Construct(typeArguments);
        var target = owner.GetMembers(method).OfType<IMethodSymbol>().Single(m => m.IsStatic && m.Parameters.Length == args.Length);
        return DirectCall(target, args);
    }

    /// <summary>
    /// string with `length` uninitialized chars (the GC never scans strings). The runtime helper throws
    /// OutOfMemoryException for negative lengths and above .NET's maximum string length, so no size
    /// computation in the corelib can turn into an undersized allocation.
    /// </summary>
    private LLVMValueRef ClearTaggedArray(LLVMValueRef array)
    {
        NullCheck(array);
        var mt = _b.Load(L.Ptr, array, "array.mt");
        var elem = _b.Cast(LLVMOpcode.ZExt, _b.Load(L.I32, _b.StructGep(T.MethodTableHeader, mt, 6), "array.elem"), L.I64);
        CallRuntime("csrt_array_clear", L.Void, [L.Ptr, L.I64, L.I64, L.I64], array, L.ConstInt(L.I64, 0), L.ConstInt(L.I64, -1), elem);
        return default;
    }

    private LLVMValueRef CloneTaggedArray(LLVMValueRef array)
    {
        NullCheck(array);
        var mt = _b.Load(L.Ptr, array, "array.mt");
        var elem = _b.Cast(LLVMOpcode.ZExt, _b.Load(L.I32, _b.StructGep(T.MethodTableHeader, mt, 6), "array.elem"), L.I64);
        var flags = _b.Load(L.I32, _b.StructGep(T.MethodTableHeader, mt, 3), "array.flags");
        var noRefs = _b.ICmp(LLVMIntPredicate.NE, _b.BinOp(LLVMOpcode.And, flags, L.ConstInt(L.I32, 8 /* CSRT_MT_NO_REFERENCES */)), L.ConstInt(L.I32, 0));
        var len = LoadArrayLength(array);
        var slot = NewTemp(L.Ptr, "clone.arr");
        var primBlock = NewBlock("clone.prim");
        var refBlock = NewBlock("clone.ref");
        var doneBlock = NewBlock("clone.done");
        _b.CondBr(noRefs, primBlock, refBlock);
        _b.PositionAtEnd(primBlock);
        _b.Store(CallRuntime("csrt_new_array_primitive_noclear", L.Ptr, [L.I64, L.I64], elem, len), slot);
        _b.Br(doneBlock);
        _b.PositionAtEnd(refBlock);
        _b.Store(CallRuntime("csrt_new_array", L.Ptr, [L.I64, L.I64], elem, len), slot);
        _b.Br(doneBlock);
        _b.PositionAtEnd(doneBlock);
        var copy = _b.Load(L.Ptr, slot, "clone");
        _b.Store(mt, copy);
        CallRuntime("csrt_array_copy", L.Void, [L.Ptr, L.I64, L.Ptr, L.I64, L.I64, L.I64], array, L.ConstInt(L.I64, 0), copy, L.ConstInt(L.I64, 0), len, elem);
        return copy;
    }

    internal LLVMValueRef FastAllocateString(LLVMValueRef length)
        => CallRuntime("csrt_string_alloc_checked", L.Ptr, [L.I64], _b.Cast(LLVMOpcode.SExt, length, L.I64));

    /// <summary>Throws a library exception; code emitted afterwards lands in an unreachable block.</summary>
    private void ThrowAndContinue(string typeName, string message)
    {
        ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName(typeName)!, message);
        _b.PositionAtEnd(NewBlock("after.throw"));
    }

    private static bool IsPointerElement(ITypeSymbol t) => t is IPointerTypeSymbol or IFunctionPointerTypeSymbol;

    /// <summary>
    /// Arrays of pointers (byte*[]) reach the corelib's generic array helpers through IList, GetValue and
    /// Array.Copy into object[]; .NET can't box their elements either and throws this exception.
    /// </summary>
    private void PointerElementNotSupported() => ThrowAndContinue("System.NotSupportedException", "Specified type is not supported");

    /// <summary>(object)value for any T; value types without a boxed representation yet throw at run time only.</summary>
    private LLVMValueRef BoxOrThrow(ITypeSymbol t, LLVMValueRef value, IOperation at)
    {
        if (IsPointerElement(t)) { PointerElementNotSupported(); return LlvmContext.Null(L.Ptr); }
        if (!t.IsValueType) return value;
        var boxType = TypeMapper.IsNullable(t) ? TypeMapper.NullableUnderlying(t) : t;
        if (SharedHandleOf(SharedHandle.CastOrNull, boxType) is { } sharedMt)
            return WithSharedMethodTableOrThrow(sharedMt, "csharpc: boxing this type is not supported yet.", L.Ptr,
                () => BoxWithMethodTable(value, t, sharedMt));
        try { return Box(value, t, at); }
        catch (CompileError e) when (e.Id != "CSLLVM0004")
        {
            ThrowAndContinue("System.NotSupportedException", $"csharpc: boxing '{t}' is not supported yet.");
            return LlvmContext.Null(L.Ptr);
        }
    }

    private LLVMValueRef BoxWithMethodTable(LLVMValueRef value, ITypeSymbol type, LLVMValueRef mt)
    {
        if (TypeMapper.IsNullable(type))
        {
            var (has, payload, underlying) = NullableParts(value, type);
            var result = NewTemp(L.Ptr, "box.nullable");
            _b.Store(LlvmContext.Null(L.Ptr), result);
            var boxBlock = NewBlock("box");
            var done = NewBlock("box.done");
            _b.CondBr(has, boxBlock, done);
            _b.PositionAtEnd(boxBlock);
            _b.Store(BoxWithMethodTable(payload, underlying, mt), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(L.Ptr, result);
        }
        var storage = T.Storage(type);
        var box = Allocate(mt, L.ConstInt(L.I64, 8 + (long)T.Target.SizeOf(storage)));
        StoreValue(ToStorage(value, type), _b.InBoundsGep(L.I8, box, [L.ConstInt(L.I64, 8)]));
        return box;
    }

    private LLVMValueRef WithSharedMethodTableOrThrow(LLVMValueRef mt, string message, LLVMTypeRef resultType, Func<LLVMValueRef> body)
    {
        var ok = NewBlock("shared.mt.ok");
        var bad = NewBlock("shared.mt.missing");
        var done = NewBlock("shared.mt.done");
        var slot = NewTemp(resultType, "shared.mt.res");
        _b.Store(LlvmContext.Null(resultType), slot);
        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, mt, LlvmContext.Null(L.Ptr)), ok, bad);
        _b.PositionAtEnd(ok);
        _b.Store(body(), slot);
        _b.Br(done);
        _b.PositionAtEnd(bad);
        ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.NotSupportedException")!, message);
        _b.PositionAtEnd(done);
        return _b.Load(resultType, slot);
    }

    /// <summary>
    /// CoreIntrinsics.FormatValue: a library struct with its own ToString(string, IFormatProvider) lowering
    /// (Int128...) is formatted through it, as `value.ToString(format, provider)` in source would be:
    /// its box (if it has one) isn't IFormattable. Null for every other T.
    /// </summary>
    private LLVMValueRef FormatValueDirect(ITypeSymbol t, LLVMValueRef[] args, IInvocationOperation inv)
    {
        // Index and Range have no box, and aren't IFormattable: their ToString().
        if (IsIndexType(t) || IsRangeType(t)) return FormatValue(args[0], t, inv);
        if (Int128Support.Is128(t))
        {
            // Int128/UInt128 have no box yet; without a format string they format as in source.
            var plain = NewBlock("i128.plain");
            var formatted = NewBlock("i128.format");
            var length = NewBlock("i128.length");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, args[1], LlvmContext.Null(L.Ptr)), plain, length);
            _b.PositionAtEnd(length);
            _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, LoadStringLength(args[1]), L.ConstInt(L.I32, 0)), formatted, plain);
            _b.PositionAtEnd(formatted);
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.NotSupportedException")!, $"csharpc: formatting '{t}' with a format string is not supported yet.");
            _b.PositionAtEnd(plain);
            return Int128Support.Format(this, args[0], TypeMapper.IsSigned(t));
        }
        if (t is not INamedTypeSymbol { IsValueType: true, TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } named || _m.IsUserType(named)
            || !named.AllInterfaces.Any(i => i is { Name: "IFormattable", ContainingNamespace.Name: "System" })
            || named.GetMembers("ToString").OfType<IMethodSymbol>().FirstOrDefault(m => !m.IsStatic
                && m.Parameters is [{ Type.SpecialType: SpecialType.System_String }, { Type: { Name: "IFormatProvider", ContainingNamespace.Name: "System" } }]) is not { } toString
            || !BclValueTypes.TryGet(toString, out _))
            return LlvmContext.Null(L.Ptr);
        var self = new IlValueOperation(inv.Syntax, named, () => args[0], Spill(args[0]), nonNull: true);
        ImmutableArray<IArgumentOperation> arguments =
        [
            new IlArgumentOperation(inv.Syntax, toString.Parameters[0], new IlValueOperation(inv.Syntax, toString.Parameters[0].Type, () => args[1])),
            new IlArgumentOperation(inv.Syntax, toString.Parameters[1], new IlValueOperation(inv.Syntax, toString.Parameters[1].Type, () => args[2])),
        ];
        return EmitValue(new IlInvocationOperation(inv.Syntax, toString, self, isVirtual: false, arguments, constrainedTo: null));
    }

    /// <summary>(T)obj with a checked cast; types csharpc can't type-test yet throw at run time only.</summary>
    private LLVMValueRef CastOrThrow(ITypeSymbol t, LLVMValueRef obj, IOperation at)
    {
        if (IsPointerElement(t)) { PointerElementNotSupported(); return LlvmContext.Null(T.Value(t)); }
        if (t.IsValueType) return UnboxOrThrow(t, obj, at);
        if (SharedHandleOf(SharedHandle.CastOrNull, t) is { } sharedMt)
            return WithSharedMethodTableOrThrow(sharedMt, "csharpc: casting to this type is not supported yet.", L.Ptr,
                () => CallRuntime("csrt_castclass", L.Ptr, [L.Ptr, L.Ptr], obj, sharedMt));
        try { return CastClass(obj, t, at); }
        catch (CompileError e) when (e.Id != "CSLLVM0004")
        {
            ThrowAndContinue("System.NotSupportedException", $"csharpc: casting to '{t}' is not supported yet.");
            return LlvmContext.Null(L.Ptr);
        }
    }

    private LLVMValueRef UnboxOrThrow(ITypeSymbol t, LLVMValueRef obj, IOperation at)
    {
        if (IsPointerElement(t)) { PointerElementNotSupported(); return LlvmContext.Null(T.Value(t)); }
        if (!t.IsValueType) return obj; // reference types: the corelib only uses this where the type is known
        if (TypeMapper.IsNullable(t))
        {
            var underlying = TypeMapper.NullableUnderlying(t);
            if (SharedHandleOf(SharedHandle.CastOrNull, underlying) is { } sharedMt)
                return WithSharedMethodTableOrThrow(sharedMt, "csharpc: unboxing this type is not supported yet.", T.Value(t),
                    () => UnboxNullable(t, obj, sharedMt));
            LLVMValueRef underlyingMt;
            try { underlyingMt = TypeTestMethodTable(underlying) ?? MethodTableFor(underlying, at); }
            catch (CompileError e) when (e.Id != "CSLLVM0004")
            {
                ThrowAndContinue("System.NotSupportedException", $"csharpc: unboxing '{t}' is not supported yet.");
                return LlvmContext.Null(T.Value(t));
            }
            return UnboxNullable(t, obj, underlyingMt);
        }
        if (SharedHandleOf(SharedHandle.CastOrNull, t) is { } sharedUnboxMt)
            return WithSharedMethodTableOrThrow(sharedUnboxMt, "csharpc: unboxing this type is not supported yet.", T.Value(t),
                () => LoadValue(CallRuntime("csrt_unbox", L.Ptr, [L.Ptr, L.Ptr], obj, sharedUnboxMt), t));
        try
        {
            var payload = CallRuntime("csrt_unbox", L.Ptr, [L.Ptr, L.Ptr], obj, TypeTestMethodTable(t) ?? MethodTableFor(t, at));
            return LoadValue(payload, t);
        }
        catch (CompileError e) when (e.Id != "CSLLVM0004")
        {
            ThrowAndContinue("System.NotSupportedException", $"csharpc: unboxing '{t}' is not supported yet.");
            return LlvmContext.Null(T.Value(t));
        }
    }

    /// <summary>
    /// `t == null` / `t != null` where an unconstrained T was substituted with a non-nullable value
    /// type: constant false / true (C# semantics) instead of boxing t.
    /// </summary>
    private LLVMValueRef? FoldValueTypeNullComparison(IBinaryOperation op)
    {
        if (op.OperatorKind is not (BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals)) return null;
        static IOperation Peel(IOperation o) { while (o is IConversionOperation c) o = c.Operand; return o; }
        var (l, r) = (Peel(op.LeftOperand), Peel(op.RightOperand));
        var other = l.ConstantValue is { HasValue: true, Value: null } ? r : r.ConstantValue is { HasValue: true, Value: null } ? l : null;
        if (other is null || TypeOf(other) is not { IsValueType: true } t || TypeMapper.IsNullable(t)
            || t.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer) return null;
        EmitValue(other); // keep side effects
        return op.OperatorKind == BinaryOperatorKind.Equals ? L.False : L.True;
    }

    internal IMethodSymbol ObjectGetHashCode => ObjectMethod("GetHashCode", 0);

    private IMethodSymbol ObjectMethod(string name, int parameters) =>
        _m.Compilation.GetSpecialType(SpecialType.System_Object).GetMembers(name).OfType<IMethodSymbol>()
            .First(m => !m.IsStatic && m.Parameters.Length == parameters);

    /// <summary>Implementation of IEquatable&lt;T&gt;.Equals / IComparable&lt;T&gt;.CompareTo on a user/corelib type, if any.</summary>
    private IMethodSymbol? GenericInterfaceImpl(ITypeSymbol t, string interfaceMetadataName, string member)
    {
        if (_m.Compilation.GetTypeByMetadataName(interfaceMetadataName) is not { } itfDef) return null;
        var itf = itfDef.Construct(t);
        if (!t.AllInterfaces.Contains(itf, SymbolEqualityComparer.Default)) return null;
        var slot = itf.GetMembers(member).OfType<IMethodSymbol>().First();
        return t.FindImplementationForInterfaceMember(slot) as IMethodSymbol is { } impl && _m.IsUserMethod(impl) ? impl : null;
    }

    private LLVMValueRef CallMethod(IMethodSymbol method, LLVMValueRef[] args)
    {
        var dispatch = ModuleCodeGen.HasThis(method) && (method.IsVirtual || method.IsOverride || method.IsAbstract)
            && !method.IsSealed && !method.ContainingType.IsSealed && method.ContainingType.TypeKind == TypeKind.Class;
        return dispatch ? VirtualCall(method, args[0], args) : DirectCall(method, args);
    }

    /// <summary>if (v == null) whenNull() else whenNotNull(), as a value of <paramref name="type"/>.</summary>
    private LLVMValueRef BranchOnNull(LLVMValueRef v, LLVMTypeRef type, Func<LLVMValueRef> whenNull, Func<LLVMValueRef> whenNotNull)
    {
        var result = NewTemp(type, "nullsel");
        var isNull = NewBlock("isnull");
        var notNull = NewBlock("notnull");
        var done = NewBlock("nulldone");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, v, LlvmContext.Null(L.Ptr)), isNull, notNull);
        _b.PositionAtEnd(isNull);
        _b.Store(whenNull(), result);
        _b.Br(done);
        _b.PositionAtEnd(notNull);
        _b.Store(whenNotNull(), result);
        _b.Br(done);
        _b.PositionAtEnd(done);
        return _b.Load(type, result);
    }

    private static bool IsIntegral(ITypeSymbol t) => t.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char
        or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
        or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    private ITypeSymbol EnumBase(ITypeSymbol t) => t is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } ? u : t;

    // ======================================================================================
    // Equality
    // ======================================================================================

    internal void EmitRefEqualsHelper(ITypeSymbol exact)
    {
        var a = exact.IsValueType ? _b.Load(T.Value(exact), ParamOf(0), "eq.a") : ParamOf(0);
        var b = exact.IsValueType ? _b.Load(T.Value(exact), ParamOf(1), "eq.b") : ParamOf(1);
        _b.Ret(EqualsOf(exact, a, b, null!));
        Finish();
    }

    private LLVMValueRef EqualsOf(ITypeSymbol t, LLVMValueRef a, LLVMValueRef b, IOperation at)
    {
        if (SharedHandleOf(SharedHandle.EqualsFn, t) is { } equalsFn)
            return _b.Call(L.FunctionType(L.I1, L.Ptr, L.Ptr), equalsFn, t.IsValueType ? [Spill(a), Spill(b)] : [a, b]);
        t = _m.CoreLib.Map(t);
        t = EnumBase(t);
        if (IsIntegral(t) || Int128Support.Is128(t)) return _b.ICmp(LLVMIntPredicate.EQ, a, b);
        if (BclValueTypes.IsTicks(t)) return _b.ICmp(LLVMIntPredicate.EQ, BclValueTypes.TicksOf(this, t, a), BclValueTypes.TicksOf(this, t, b));
        if (t.SpecialType == SpecialType.System_Decimal) // decimal equality is by value (1.0m == 1.00m)
            return _b.ICmp(LLVMIntPredicate.EQ, CallRuntime("csrt_decimal_compare", L.I32, [L.Ptr, L.Ptr], Spill(a), Spill(b)), L.ConstInt(L.I32, 0));
        if (TypeMapper.IsFloatingPoint(t))
            return _b.BinOp(LLVMOpcode.Or, _b.FCmp(LLVMRealPredicate.OEQ, a, b),
                _b.BinOp(LLVMOpcode.And, _b.FCmp(LLVMRealPredicate.UNO, a, a), _b.FCmp(LLVMRealPredicate.UNO, b, b)));
        if (t.SpecialType == SpecialType.System_String)
            return CallRuntime("csrt_string_equals", L.I1, [L.Ptr, L.Ptr], a, b);
        if (TypeMapper.IsMemory(t)) return MemoryEquals(a, b);
        if (IsSimdStruct(t)) return SimdEquals(ElementOfVector((INamedTypeSymbol)t, at), a, b);
        // Pointers (a struct's byte* field in ValueType.Equals): equal when the addresses are.
        if (IsPointerElement(t)) return _b.ICmp(LLVMIntPredicate.EQ, a, b);
        // Index is its encoded int, Range two of them (TypeMapper): equal when the encodings are.
        if (IsIndexType(t)) return _b.ICmp(LLVMIntPredicate.EQ, a, b);
        if (IsRangeType(t))
            return _b.BinOp(LLVMOpcode.And, _b.ICmp(LLVMIntPredicate.EQ, _b.ExtractValue(a, 0), _b.ExtractValue(b, 0)),
                _b.ICmp(LLVMIntPredicate.EQ, _b.ExtractValue(a, 1), _b.ExtractValue(b, 1)));
        if (t is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            // ValueTuple.Equals: Item1 && Item2 && ... — short-circuit once an element's Equals may run user code.
            var elements = Enumerable.Range(0, tuple.TupleElements.Length).Select(i => (Func<LLVMValueRef>)(() =>
                EqualsOf(tuple.TupleElements[i].Type, TupleElement(a, tuple, i), TupleElement(b, tuple, i), at))).ToList();
            if (!RunsNoUserCode(tuple, hash: false)) return ShortCircuit(isAnd: true, elements);
            var result = L.True;
            foreach (var element in elements) result = _b.BinOp(LLVMOpcode.And, result, element());
            return result;
        }
        if (TypeMapper.IsNullable(t))
        {
            // Nullable<T>: both null, or both set with equal values. Payloads are zero when empty, but
            // only compare them when both are set (keeps user Equals out of the null case).
            var u = ((INamedTypeSymbol)t).TypeArguments[0];
            var (ha, hb) = (NullableHas(a), NullableHas(b));
            var bothSet = _b.BinOp(LLVMOpcode.And, ha, hb);
            return ShortCircuit(isAnd: false,
            [
                () => _b.BinOp(LLVMOpcode.And, _b.Not(ha), _b.Not(hb)),
                () => ShortCircuit(isAnd: true, [() => bothSet, () => EqualsOf(u, NullablePayload(a, u), NullablePayload(b, u), at)]),
            ]);
        }

        var equatable = GenericInterfaceImpl(t, "System.IEquatable`1", "Equals");
        if (t.IsValueType)
        {
            if (equatable is not null) return CallMethod(equatable, [Spill(a), b]);
            if (UserStruct(t) is { } s) return ObjectEquals(s, a, b);  // its Equals override, or ValueType.Equals without boxing
            var boxA = Box(a, t, at);
            return VirtualCall(ObjectMethod("Equals", 1), boxA, [boxA, Box(b, t, at)]);
        }
        // (Object|Generic)EqualityComparer<T>.Equals: x.Equals(y) runs only when both are non-null.
        return BranchOnNull(a, L.I1,
            () => _b.ICmp(LLVMIntPredicate.EQ, b, LlvmContext.Null(L.Ptr)),
            () => ShortCircuit(isAnd: true,
            [
                () => _b.ICmp(LLVMIntPredicate.NE, b, LlvmContext.Null(L.Ptr)),
                () => equatable is not null ? CallMethod(equatable, [a, b]) : VirtualCall(ObjectMethod("Equals", 1), a, [a, b]),
            ]));
    }

    // ======================================================================================
    // Hashing
    // ======================================================================================

    internal LLVMValueRef HashOf(ITypeSymbol t, LLVMValueRef a, IOperation at)
    {
        t = _m.CoreLib.Map(t);
        t = EnumBase(t);
        var i32 = L.I32;
        if (t.SpecialType == SpecialType.System_Decimal) return CallRuntime("csrt_decimal_get_hash_code", i32, [L.Ptr], Spill(a));
        if (Int128Support.Is128(t)) // .NET combines the halves with the randomized HashCode: any fold of the bits will do
        {
            var folded = _b.BinOp(LLVMOpcode.Xor, _b.Cast(LLVMOpcode.Trunc, a, L.I64),
                _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, a, L.ConstInt(a.Type, 64)), L.I64));
            return _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.Xor, folded, _b.BinOp(LLVMOpcode.LShr, folded, L.ConstInt(L.I64, 32))), i32);
        }
        if (BclValueTypes.IsTicks(t)) // TimeSpan/DateTime.GetHashCode: (int)ticks ^ (int)(ticks >> 32), DateTime's Kind excluded
        {
            a = BclValueTypes.TicksOf(this, t, a);
            return _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.Xor, a, _b.BinOp(LLVMOpcode.AShr, a, L.ConstInt(L.I64, 32))), i32);
        }
        switch (t.SpecialType)
        {
            case SpecialType.System_Boolean: return _b.Cast(LLVMOpcode.ZExt, a, i32);
            case SpecialType.System_Char or SpecialType.System_UInt16 or SpecialType.System_Byte:
            {
                var v = _b.Cast(LLVMOpcode.ZExt, a, i32);
                return t.SpecialType == SpecialType.System_Char ? _b.BinOp(LLVMOpcode.Or, v, _b.BinOp(LLVMOpcode.Shl, v, L.ConstInt(i32, 16))) : v;
            }
            case SpecialType.System_SByte or SpecialType.System_Int16: return _b.Cast(LLVMOpcode.SExt, a, i32);
            case SpecialType.System_Int32 or SpecialType.System_UInt32: return a;
            case SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr:
            {
                if (a.Type.IntWidth == 32) return a; // nint/nuint on wasm32: (int)value — shifting an i32 by 32 is poison
                var lo = _b.Cast(LLVMOpcode.Trunc, a, i32);
                var hi = _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, a, L.ConstInt(a.Type, 32)), i32);
                return _b.BinOp(LLVMOpcode.Xor, lo, hi);
            }
            case SpecialType.System_Double or SpecialType.System_Single:
            {
                // double/float.GetHashCode: ±0 and every NaN (all Equal to each other) hash alike —
                // if (((bits - 1) & 0x7FF...F) >= 0x7FEF...F) bits &= 0x7FF0...0 (also maps ±infinity to itself).
                var isDouble = a.Type.Kind == LLVMTypeKind.Double;
                var bt = isDouble ? L.I64 : L.I32;
                var bits = _b.Cast(LLVMOpcode.BitCast, a, bt);
                var special = _b.ICmp(LLVMIntPredicate.UGE,
                    _b.BinOp(LLVMOpcode.And, _b.BinOp(LLVMOpcode.Sub, bits, L.ConstInt(bt, 1)), L.ConstInt(bt, isDouble ? long.MaxValue : int.MaxValue)),
                    L.ConstInt(bt, isDouble ? 0x7FEFFFFFFFFFFFFF : 0x7F7FFFFF));
                bits = _b.Select(special, _b.BinOp(LLVMOpcode.And, bits, L.ConstInt(bt, isDouble ? 0x7FF0000000000000 : 0x7F800000)), bits);
                if (!isDouble) return bits;
                return _b.BinOp(LLVMOpcode.Xor, _b.Cast(LLVMOpcode.Trunc, bits, i32),
                    _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, bits, L.ConstInt(L.I64, 32)), i32));
            }
            case SpecialType.System_String:
                return BranchOnNull(a, i32, () => L.ConstInt(i32, 0),
                    () => CallRuntime("csrt_string_get_hash_code", i32, [L.Ptr], a));
        }
        if (TypeMapper.IsMemory(t)) return MemoryHash(a);
        // Vector128<T>.GetHashCode: HashCode.Add of each element in .NET (seeded per process, so no program depends on the number); here each
        // element's own hash, mixed: lanes Equals treats as equal (NaN and NaN, +0 and -0) hash alike, as the element's hash does.
        if (IsSimdStruct(t)) return SimdHash(ElementOfVector((INamedTypeSymbol)t, at), a, at);
        // A pointer hashes as its address, like nint (SRM's MemoryBlock { byte* _pointer; int Length }).
        if (IsPointerElement(t))
        {
            var address = _b.Cast(LLVMOpcode.PtrToInt, a, L.I64);
            return _b.BinOp(LLVMOpcode.Xor, _b.Cast(LLVMOpcode.Trunc, address, i32),
                _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, address, L.ConstInt(L.I64, 32)), i32));
        }
        // Index.GetHashCode is its encoded value; Range's is HashCode.Combine of the two (seeded per process
        // in .NET, so no program can depend on the number): any mix of both encodings will do.
        if (IsIndexType(t)) return a;
        if (IsRangeType(t))
            return _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Mul, _b.ExtractValue(a, 0), L.ConstInt(i32, 31)), _b.ExtractValue(a, 1));
        if (t is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            LLVMValueRef h = L.ConstInt(i32, 17);
            for (var i = 0; i < tuple.TupleElements.Length; i++)
                h = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Mul, h, L.ConstInt(i32, 31)), HashOf(tuple.TupleElements[i].Type, TupleElement(a, tuple, i), at));
            return h;
        }
        if (TypeMapper.IsNullable(t))
        {
            var u = ((INamedTypeSymbol)t).TypeArguments[0];
            var has = NullableHas(a);
            if (RunsNoUserCode(u, hash: true)) return _b.Select(has, HashOf(u, NullablePayload(a, u), at), L.ConstInt(i32, 0));
            // An empty T? hashes to 0 without calling T's GetHashCode.
            var result = NewTemp(i32, "nullable.hash");
            _b.Store(L.ConstInt(i32, 0), result);
            var call = NewBlock("nullable.hash.call");
            var done = NewBlock("nullable.hash.done");
            _b.CondBr(has, call, done);
            _b.PositionAtEnd(call);
            _b.Store(HashOf(u, NullablePayload(a, u), at), result);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(i32, result);
        }
        var getHashCode = ObjectMethod("GetHashCode", 0);
        if (UserStruct(t) is { } s)
        {
            if (ModuleCodeGen.StructOverride(s, "GetHashCode") is { } overrider) return CallMethod(overrider, [Spill(a)]);
            var hash = _m.StructDefaultHash(s);
            return _b.Call(hash.Type, hash.Fn, [Spill(a)]);
        }
        if (t.IsValueType && Coroutines.IsTaskHandleType(t))
        {
            // A task-handle struct is the task / cancellation source pointer (docs/10-async.md): hash its
            // identity, like .NET's (reference-field) hash of these structs, and consistent with TaskHandleEquals.
            var address = _b.Cast(LLVMOpcode.PtrToInt, a, L.I64);
            return _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.Mul, _b.BinOp(LLVMOpcode.LShr, address, L.ConstInt(L.I64, 3)), L.ConstInt(L.I64, 2654435761)), i32);
        }
        if (t.IsValueType)
        {
            var box = Box(a, t, at);
            return VirtualCall(getHashCode, box, [box]);
        }
        return BranchOnNull(a, i32, () => L.ConstInt(i32, 0), () => VirtualCall(getHashCode, a, [a]));
    }

    // ======================================================================================
    // Ordering
    // ======================================================================================

    /// <summary>
    /// Calls a non-generic static corelib helper by name whose parameters are (string, IEnumerable&lt;string&gt;)-like:
    /// picks the overload whose parameter count matches and whose first parameter is a string.
    /// </summary>
    internal LLVMValueRef CallCoreLib(string typeName, string methodName, IOperation at, ITypeSymbol elementType, params LLVMValueRef[] args)
    {
        var type = _m.Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + typeName)
            ?? throw CompileError.Unsupported($"corelib type {typeName}", at);
        // Join(string, IEnumerable<string>) for strings, Join<T>(string, IEnumerable<T>) otherwise.
        var element = S(elementType);
        var isString = element.SpecialType == SpecialType.System_String;
        var method = type.GetMembers(methodName).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsStatic && m.IsGenericMethod != isString
            && m.Parameters.Length == args.Length && m.Parameters[0].Type.SpecialType == SpecialType.System_String
            && m.Parameters[^1].Type is INamedTypeSymbol { IsGenericType: true })
            ?? throw CompileError.Unsupported($"corelib helper {typeName}.{methodName}", at);
        return DirectCall(isString ? method : method.Construct(element), args);
    }

    private LLVMValueRef CompareOf(ITypeSymbol t, LLVMValueRef a, LLVMValueRef b, IOperation at)
    {
        t = _m.CoreLib.Map(t);
        t = EnumBase(t);
        var i32 = L.I32;
        LLVMValueRef Sign(LLVMValueRef gt, LLVMValueRef lt) =>
            _b.BinOp(LLVMOpcode.Sub, _b.Cast(LLVMOpcode.ZExt, gt, i32), _b.Cast(LLVMOpcode.ZExt, lt, i32));

        if (IsIntegral(t) || Int128Support.Is128(t)) return BclValueTypes.IntegerCompareTo(this, a, b, TypeMapper.IsSigned(t));
        if (TypeMapper.IsFloatingPoint(t))
        {
            // double.CompareTo: NaN is smaller than everything (and equal to NaN).
            var ordered = Sign(_b.FCmp(LLVMRealPredicate.OGT, a, b), _b.FCmp(LLVMRealPredicate.OLT, a, b));
            var aNaN = _b.FCmp(LLVMRealPredicate.UNO, a, a);
            var bNaN = _b.FCmp(LLVMRealPredicate.UNO, b, b);
            var nanResult = _b.Select(aNaN, _b.Select(bNaN, L.ConstInt(i32, 0), L.ConstInt(i32, -1)), L.ConstInt(i32, 1));
            return _b.Select(_b.BinOp(LLVMOpcode.Or, aNaN, bNaN), nanResult, ordered);
        }
        if (t.SpecialType == SpecialType.System_String)
            return CallRuntime("csrt_string_compare_culture", i32, [L.Ptr, L.Ptr, L.I1], a, b, L.False);
        if (t.SpecialType == SpecialType.System_Decimal)
            return CallRuntime("csrt_decimal_compare", i32, [L.Ptr, L.Ptr], Spill(a), Spill(b));
        if (BclValueTypes.IsTicks(t))
        {
            (a, b) = (BclValueTypes.TicksOf(this, t, a), BclValueTypes.TicksOf(this, t, b));
            return Sign(_b.ICmp(LLVMIntPredicate.SGT, a, b), _b.ICmp(LLVMIntPredicate.SLT, a, b));
        }
        if (TypeMapper.IsNullable(t))
        {
            // Comparer<T?>.Default: null < any value; two nulls are equal.
            var u = ((INamedTypeSymbol)t).TypeArguments[0];
            var (ha, hb) = (NullableHas(a), NullableHas(b));
            var both = NewBlock("nullable.cmp.both");
            var onlyNull = NewBlock("nullable.cmp.null");
            var done = NewBlock("nullable.cmp.done");
            var res = NewTemp(i32, "nullable.cmp");
            _b.CondBr(_b.BinOp(LLVMOpcode.And, ha, hb), both, onlyNull);
            _b.PositionAtEnd(both);
            _b.Store(CompareOf(u, NullablePayload(a, u), NullablePayload(b, u), at), res);
            _b.Br(done);
            _b.PositionAtEnd(onlyNull);
            _b.Store(Sign(_b.BinOp(LLVMOpcode.And, ha, _b.Not(hb)), _b.BinOp(LLVMOpcode.And, _b.Not(ha), hb)), res);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(i32, res);
        }
        if (t is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            // ValueTuple.CompareTo: lexicographic over the elements with Comparer<Ti>.Default, short-circuiting on non-zero.
            var res = NewTemp(i32, "tuple.cmp");
            _b.Store(L.ConstInt(i32, 0), res);
            var done = NewBlock("tuple.cmp.done");
            var elements = tuple.TupleElements;
            for (var i = 0; i < elements.Length; i++)
            {
                var c = CompareOf(elements[i].Type, TupleElement(a, tuple, i), TupleElement(b, tuple, i), at);
                _b.Store(c, res);
                if (i < elements.Length - 1)
                {
                    var next = NewBlock("tuple.cmp.next");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, c, L.ConstInt(i32, 0)), done, next);
                    _b.PositionAtEnd(next);
                }
            }
            _b.Br(done);
            _b.PositionAtEnd(done);
            return _b.Load(i32, res);
        }

        var comparable = GenericInterfaceImpl(t, "System.IComparable`1", "CompareTo");
        var nonGeneric = comparable is null ? NonGenericComparable(t) : null;
        if (comparable is null && nonGeneric is null && t.TypeKind is not (TypeKind.Interface or TypeKind.TypeParameter) && t.SpecialType != SpecialType.System_Object)
        {
            // .NET's Comparer<T>.Default for such a T is an ObjectComparer: Comparer.Default.Compare on the boxed values, which
            // throws ArgumentException("At least one object must implement IComparable.") unless they are the same reference
            // or null (#246). Sorts wrap it in their InvalidOperationException ("Failed to compare two elements in the array.").
            return CallCoreLib("ObjectComparison", "Compare", t.IsValueType ? Box(a, t, at) : a, t.IsValueType ? Box(b, t, at) : b);
        }

        LLVMValueRef Call()
        {
            if (comparable is not null) return CallMethod(comparable, [t.IsValueType ? Spill(a) : a, b]);
            if (nonGeneric is not null)
                return CallMethod(nonGeneric, [t.IsValueType ? Spill(a) : a, t.IsValueType ? Box(b, t, at) : b]);
            // Interface-/object-typed T: dispatch IComparable<T> at runtime when T itself is one; otherwise
            // .NET's Comparer<T>.Default is an ObjectComparer, i.e. the non-generic Comparer.Default.
            var itf = _m.Compilation.GetTypeByMetadataName("System.IComparable`1")!.Construct(t);
            if (!SymbolEqualityComparer.Default.Equals(t, itf) && !t.AllInterfaces.Contains(itf, SymbolEqualityComparer.Default))
                return CallCoreLib("ObjectComparison", "Compare", a, b);
            return InterfaceDispatch(itf.GetMembers("CompareTo").OfType<IMethodSymbol>().First(), a, [a, b]);
        }
        if (t.IsValueType) return Call();
        return BranchOnNull(a, i32,
            () => _b.Select(_b.ICmp(LLVMIntPredicate.EQ, b, LlvmContext.Null(L.Ptr)), L.ConstInt(i32, 0), L.ConstInt(i32, -1)),
            () => BranchOnNull(b, i32, () => L.ConstInt(i32, 1), Call));
    }

    private IMethodSymbol? NonGenericComparable(ITypeSymbol t)
    {
        var itf = _m.Compilation.GetTypeByMetadataName("System.IComparable");
        if (itf is null || !t.AllInterfaces.Contains(itf, SymbolEqualityComparer.Default)) return null;
        return t.FindImplementationForInterfaceMember(itf.GetMembers("CompareTo").First()) as IMethodSymbol is { } impl && _m.IsUserMethod(impl) ? impl : null;
    }

    private LLVMValueRef EmitNewTypedTask(ITypeSymbol resultType, LLVMValueRef payloadSize)
    {
        var task = CallRuntime("csrt_task_new", L.Ptr, [L.I32], payloadSize);
        StampTaskResult(task, resultType);
        return _b.Cast(LLVMOpcode.PtrToInt, task, T.NativeInt);
    }
}
