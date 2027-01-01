using System.Reflection.Metadata;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Function pointers with an unmanaged calling convention (<c>delegate* unmanaged&lt;...&gt;</c>, IL <c>calli unmanaged</c>)
/// speak the platform's C ABI, as .NET marshals them like a P/Invoke: a <c>bool</c> is a 4-byte BOOL, a struct goes by value
/// the way the C compiler passes it (System V eightbytes, a byval copy, an sret result, AAPCS64 composites), small integers
/// are extended by the caller. Every other signature is already the C ABI under LLVM's default calling convention, so only
/// the signatures that need adapting get a stub:
///   - a call stub <c>R stub(ptr target, args...)</c> takes the managed representation and calls the pointer natively;
///   - an entry thunk is the address of an [UnmanagedCallersOnly] method (<c>&amp;M</c>), so native code, and the call stubs
///     above, reach it with the C ABI.
/// The classification is the P/Invoke stub's (ModuleCodeGen.PInvoke.cs), so a function pointer and a DllImport of the same
/// native function pass the same arguments.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<string, LoweredFunction> _nativeCallStubs = new();
    private readonly Dictionary<IMethodSymbol, LLVMValueRef> _nativeEntryThunks = new(SymbolEqualityComparer.Default);

    internal static bool IsUnmanagedConvention(SignatureCallingConvention convention) =>
        convention is SignatureCallingConvention.Unmanaged or SignatureCallingConvention.CDecl or SignatureCallingConvention.StdCall
            or SignatureCallingConvention.ThisCall or SignatureCallingConvention.FastCall;

    internal static bool IsUnmanagedCallersOnly(IMethodSymbol method) =>
        HasAttribute(method, "System.Runtime.InteropServices", "UnmanagedCallersOnlyAttribute");

    /// <summary>A function pointer type's native-ABI shape, or null when the managed ABI already is the native one.</summary>
    private sealed record NativeShape(List<NativeParam> Parameters, LLVMTypeRef NativeReturn, ParamKind ReturnKind, LLVMTypeRef ReturnStruct, bool Sret);

    internal static bool HasDisableRuntimeMarshalling(IMethodSymbol signature, IAssemblySymbol? contextAssembly = null) =>
        (contextAssembly ?? signature.ContainingAssembly) is { } assembly
        && assembly.GetAttributes().Any(a =>
            IsType(a.AttributeClass, "System.Runtime.CompilerServices", "DisableRuntimeMarshallingAttribute"));

    private NativeParam ClassifyNativeCallParameter(IParameterSymbol p, bool disableMarshalling)
    {
        if (disableMarshalling)
        {
            var type = CoreLib.Map(p.Type);
            if (p.RefKind != RefKind.None && type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char)
                return new NativeParam(ParamKind.ByRef, type, [Llvm.Ptr], p.RefKind, HasIn: true, HasOut: true);
            if (p.RefKind == RefKind.None)
            {
                if (type.SpecialType == SpecialType.System_Boolean)
                    return new NativeParam(ParamKind.Bool, type, [Llvm.I8], BoolSize: 1);
                if (type.SpecialType == SpecialType.System_Char)
                    return new NativeParam(ParamKind.Direct, type, [Llvm.I16]);
            }
        }
        return ClassifyParameter(p, unicodeDefault: false);
    }

    private (LLVMTypeRef Native, ParamKind Kind, LLVMTypeRef Struct, bool Sret)
        ClassifyNativeCallReturn(IMethodSymbol signature, bool disableMarshalling)
    {
        if (disableMarshalling && !signature.ReturnsVoid && signature.RefKind == RefKind.None)
        {
            var type = CoreLib.Map(signature.ReturnType);
            if (type.SpecialType == SpecialType.System_Boolean)
                return (Llvm.I8, ParamKind.Bool, default, false);
            if (type.SpecialType == SpecialType.System_Char)
                return (Llvm.I16, ParamKind.Direct, default, false);
        }
        return ClassifyReturn(signature, unicodeDefault: false);
    }

    private NativeShape? NativeShapeOf(IMethodSymbol signature, IAssemblySymbol? contextAssembly = null)
    {
        if (signature.RefKind != RefKind.None) throw CompileError.Unsupported("an unmanaged function pointer that returns by reference");
        var disableMarshalling = HasDisableRuntimeMarshalling(signature, contextAssembly);
        var adapt = signature.ReturnType.SpecialType == SpecialType.System_Boolean || IsStructByValue(signature.ReturnType)
            || signature.Parameters.Any(p => p.RefKind == RefKind.None && (p.Type.SpecialType == SpecialType.System_Boolean || IsStructByValue(p.Type)));
        // Without DisableRuntimeMarshalling, .NET marshals char as ANSI (and strings, arrays, delegates via P/Invoke rules).
        // With [assembly: DisableRuntimeMarshalling], char is a blittable 16-bit UTF-16 code unit; strings/arrays/delegates remain unsupported.
        foreach (var type in signature.Parameters.Where(p => p.RefKind == RefKind.None).Select(p => p.Type).Append(signature.ReturnType))
            if ((!disableMarshalling && type.SpecialType == SpecialType.System_Char)
                || type.SpecialType == SpecialType.System_String || type is IArrayTypeSymbol || type.TypeKind == TypeKind.Delegate)
                throw CompileError.Unsupported($"'{type}' in the signature of an unmanaged function pointer or [UnmanagedCallersOnly] method (marshalled by .NET)");
        if (!adapt) return null;
        var parameters = signature.Parameters.Select(p => ClassifyNativeCallParameter(p, disableMarshalling)).ToList();
        if (parameters.FirstOrDefault(p => p.Layout is not null) is { } nonBlittable)
            throw CompileError.Unsupported($"non-blittable struct '{nonBlittable.Type}' in the signature of an unmanaged function pointer or [UnmanagedCallersOnly] method");
        var (native, kind, structType, sret) = ClassifyNativeCallReturn(signature, disableMarshalling);
        return new NativeShape(parameters, native, kind, structType, sret);
    }

    private static bool IsStructByValue(ITypeSymbol type) => type is INamedTypeSymbol { TypeKind: TypeKind.Struct } s && !IsPrimitiveLike(s);

    private LLVMTypeRef NativeFunctionType(NativeShape shape)
    {
        List<LLVMTypeRef> types = [];
        if (shape.Sret) types.Add(Llvm.Ptr);
        foreach (var p in shape.Parameters) types.AddRange(p.NativeTypes);
        return Llvm.FunctionType(shape.Sret ? Llvm.Void : shape.NativeReturn, [.. types]);
    }

    /// <summary>
    /// The function to call for an unmanaged function pointer of this signature, <c>R f(ptr target, managed args...)</c>, or
    /// null if a plain call through the pointer is already C-ABI correct (<see cref="NativeAttributes"/> still apply).
    /// </summary>
    internal LoweredFunction? NativeCallStub(IMethodSymbol signature, IAssemblySymbol? contextAssembly = null)
    {
        if (NativeShapeOf(signature, contextAssembly) is not { } shape) return null;
        var key = (HasDisableRuntimeMarshalling(signature, contextAssembly) ? "raw:" : "")
            + string.Join(",", signature.Parameters.Select(p => (p.RefKind == RefKind.None ? "" : "&") + IdentityKey(p.Type)))
            + "->" + IdentityKey(signature.ReturnType);
        if (_nativeCallStubs.TryGetValue(key, out var existing)) return existing;

        List<LLVMTypeRef> managed = [Llvm.Ptr];
        managed.AddRange(signature.Parameters.Select(p => p.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(p.Type)));
        var managedType = Llvm.FunctionType(signature.ReturnsVoid ? Llvm.Void : Types.Value(signature.ReturnType), [.. managed]);
        var stub = Module.AddFunction("csharpc.nativecall." + _nativeCallStubs.Count, managedType);
        Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
        var lowered = _nativeCallStubs[key] = new LoweredFunction(stub, managedType);

        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(stub, "entry"));
        List<LLVMValueRef> args = [];
        LLVMValueRef sretSlot = default;
        if (shape.Sret) args.Add(sretSlot = b.Alloca(shape.ReturnStruct, "sret"));
        for (var i = 0; i < shape.Parameters.Count; i++)
        {
            var p = shape.Parameters[i];
            var value = stub.Param((uint)i + 1);
            switch (p.Kind)
            {
                case ParamKind.Direct or ParamKind.ByRef:
                    args.Add(value);
                    break;
                case ParamKind.Bool:
                    args.Add(b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, p.NativeTypes[0]));
                    break;
                case ParamKind.Struct:
                {
                    var coerced = CoercedStruct(p.NativeTypes);
                    var slotType = LargerOf(p.StructType, coerced);
                    var slot = b.Alloca(slotType, "abi");
                    if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(p.StructType))
                        b.Store(LlvmContext.Null(slotType), slot);
                    b.Store(value, slot);
                    for (var k = 0; k < p.NativeTypes.Length; k++)
                        args.Add(b.Load(p.NativeTypes[k], b.StructGep(coerced, slot, (uint)k)));
                    break;
                }
                case ParamKind.StructByVal:
                {
                    var slot = b.Alloca(p.StructType, "byval");
                    b.Store(value, slot);
                    args.Add(slot);
                    break;
                }
                default:
                    throw CompileError.Unsupported($"'{p.Type}' in the signature of an unmanaged function pointer");
            }
        }
        var nativeType = NativeFunctionType(shape);
        var result = b.Call(nativeType, stub.Param(0), [.. args]);
        foreach (var (index, attribute) in NativeAttributes(shape, signature)) Native.LLVMAddCallSiteAttribute(result, index, attribute);
        switch (shape.ReturnKind)
        {
            case ParamKind.Direct when signature.ReturnsVoid:
                b.RetVoid();
                break;
            case ParamKind.Direct:
                b.Ret(result);
                break;
            case ParamKind.Bool:
                b.Ret(b.ICmp(LLVMIntPredicate.NE, result, Llvm.ConstInt(shape.NativeReturn, 0)));
                break;
            case ParamKind.Struct:
            {
                var slotType = LargerOf(shape.ReturnStruct, shape.NativeReturn);
                var slot = b.Alloca(slotType, "ret");
                if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(shape.NativeReturn))
                    b.Store(LlvmContext.Null(slotType), slot);
                b.Store(result, slot);
                b.Ret(b.Load(shape.ReturnStruct, slot));
                break;
            }
            case ParamKind.StructByVal:
                b.Ret(b.Load(shape.ReturnStruct, sretSlot));
                break;
            default:
                throw CompileError.Unsupported($"'{signature.ReturnType}' returned by an unmanaged function pointer");
        }
        return lowered;
    }

    /// <summary>ABI attributes (sret, byval, extension of small integers) of a native call of this shape; see <see cref="NativeAttributes(List{NativeParam}, ParamKind, IMethodSymbol, bool, LLVMTypeRef)"/>.</summary>
    private List<(uint Index, LLVMAttributeRef Attribute)> NativeAttributes(NativeShape shape, IMethodSymbol signature) =>
        NativeAttributes(shape.Parameters, shape.ReturnKind, signature, shape.Sret, shape.ReturnStruct, shape.NativeReturn);

    /// <summary>
    /// Call-site attributes for a direct call of a native-compatible signature: sub-int arguments and results are
    /// extended by the caller (zeroext/signext), as clang declares them, and callers of C code rely on it.
    /// </summary>
    internal LLVMAttributeRef ExtensionAttr(bool signed)
    {
        var name = signed ? "signext" : "zeroext";
        return Native.LLVMCreateEnumAttribute(Llvm.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), 0);
    }

    internal List<(uint Index, LLVMAttributeRef Attribute)> NativeExtensionAttributes(IMethodSymbol signature)
    {
        List<(uint, LLVMAttributeRef)> attributes = [];
        uint index = 1;
        foreach (var p in signature.Parameters)
        {
            if (p.RefKind == RefKind.None && Types.Value(p.Type) is { IsInteger: true, IntWidth: < 32 }) attributes.Add((index, ExtensionAttr(TypeMapper.IsSigned(p.Type))));
            index++;
        }
        if (!signature.ReturnsVoid && Types.Value(signature.ReturnType) is { IsInteger: true, IntWidth: < 32 }) attributes.Add((0, ExtensionAttr(TypeMapper.IsSigned(signature.ReturnType))));
        return attributes;
    }

    /// <summary>
    /// Attaches a foreign OS thread entering managed code through a native callback or export so the GC scans its stack
    /// and TLS. WASI is single-threaded.
    /// </summary>
    internal void EmitNativeThreadAttach(IrBuilder b)
    {
        if (Types.Target.IsWasm) return;
        var attach = Runtime("csrt_gc_attach_native_thread", Llvm.Void);
        b.Call(attach.Type, attach.Fn, []);
    }

    /// <summary>
    /// Prepares an unmanaged-to-managed boundary function to fence managed exceptions: sets uwtable + personality,
    /// creates a catch-all landing pad, and (on WASI) pushes a filter barrier so an outer managed `when` filter
    /// cannot walk across the native boundary.
    /// </summary>
    internal (LLVMBasicBlockRef Pad, LLVMValueRef WasmBarrier) BeginNativeExceptionFence(IrBuilder b, LLVMValueRef fn)
    {
        Llvm.AddFunctionAttribute(fn, "uwtable", 2);
        var personality = Runtime("csrt_personality", Llvm.I32).Fn;
        Native.LLVMSetPersonalityFn(fn, personality);
        b.MayThrow ??= MayThrowDelegate;
        var barrier = default(LLVMValueRef);
        if (Types.Target.IsWasm)
        {
            var frameType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
            var saved = b.InsertBlock;
            var entry = Native.LLVMGetEntryBasicBlock(fn);
            var first = Native.LLVMGetFirstInstruction(entry);
            if (first.IsNull) b.PositionAtEnd(entry);
            else Native.LLVMPositionBuilderBefore(b.Ref, first);
            barrier = b.Alloca(frameType, "eh.barrier");
            b.PositionAtEnd(saved);
            b.Store(ExternalGlobal("csrt_eh_barrier"), b.StructGep(frameType, barrier, 1));
            var push = Runtime("csrt_eh_push", Llvm.Void, Llvm.Ptr);
            b.Call(push.Type, push.Fn, [barrier]);
        }
        var pad = b.AppendBlock(fn, "eh.fence");
        b.UnwindDest = pad;
        return (pad, barrier);
    }

    /// <summary>Ends the fenced region on the normal return path (clears UnwindDest and pops any WASI barrier).</summary>
    internal void EndNativeExceptionFenceNormal(IrBuilder b, LLVMValueRef wasmBarrier)
    {
        b.UnwindDest = default;
        if (!wasmBarrier.IsNull)
        {
            var pop = Runtime("csrt_eh_pop", Llvm.Void, Llvm.Ptr);
            b.Call(pop.Type, pop.Fn, [wasmBarrier]);
        }
    }

    /// <summary>
    /// Emits the catch-all landing pad for a native boundary: unwraps any escaping managed exception and routes it
    /// to csrt_unhandled_exception (fail-fast) so it never unwinds across a C ABI frame.
    /// </summary>
    internal void EmitNativeExceptionFencePad(IrBuilder b, LLVMBasicBlockRef pad, LLVMValueRef wasmBarrier)
    {
        b.UnwindDest = default;
        b.PositionAtEnd(pad);
        var personality = Runtime("csrt_personality", Llvm.I32).Fn;
        var lp = b.LandingPad(Llvm.Struct(Llvm.Ptr, Llvm.I32), personality, [LlvmContext.Null(Llvm.Ptr)], cleanup: false);
        if (!wasmBarrier.IsNull)
        {
            var pop = Runtime("csrt_eh_pop", Llvm.Void, Llvm.Ptr);
            b.Call(pop.Type, pop.Fn, [wasmBarrier]);
        }
        var beginCatch = Runtime("csrt_begin_catch", Llvm.Ptr, Llvm.Ptr);
        var ex = b.Call(beginCatch.Type, beginCatch.Fn, [b.ExtractValue(lp, 0)]);
        var unhandled = Runtime("csrt_unhandled_exception", Llvm.Void, Llvm.Ptr);
        b.Call(unhandled.Type, unhandled.Fn, [ex]);
        b.Unreachable();
    }

    /// <summary>
    /// The address of an [UnmanagedCallersOnly] method: a C-ABI entry thunk that attaches foreign native threads to
    /// the GC, adapts the C ABI when needed (bools, structs by value, small-integer extensions), and fences escaping
    /// managed exceptions so they never unwind across native frames.
    /// </summary>
    internal LLVMValueRef NativeEntryThunk(IMethodSymbol method, LoweredFunction target)
    {
        method = method.OriginalDefinition;
        if (_nativeEntryThunks.TryGetValue(method, out var existing)) return existing;
        NativeShape? shape;
        try { shape = NativeShapeOf(method); }
        catch (MarshalDirectivePInvokeException md)
        {
            var errThunk = Module.AddFunction(Mangler.Method(method) + "$native", target.Type);
            Native.LLVMSetLinkage(errThunk, LLVMLinkage.Internal);
            _nativeEntryThunks[method] = errThunk;
            using var eb = new IrBuilder(Llvm);
            eb.MayThrow = MayThrowDelegate;
            eb.PositionAtEnd(eb.AppendBlock(errThunk, "entry"));
            EmitNativeThreadAttach(eb);
            var (errPad, errBarrier) = BeginNativeExceptionFence(eb, errThunk);
            var throwHelper = CoreLibHelperMethod("ThrowHelper", "MarshalDirective");
            eb.Call(throwHelper.Type, throwHelper.Fn, [StringLiteral(md.Message)]);
            eb.Unreachable();
            EmitNativeExceptionFencePad(eb, errPad, errBarrier);
            return errThunk;
        }
        var nativeType = shape is null ? target.Type : NativeFunctionType(shape);
        var thunk = Module.AddFunction(Mangler.Method(method) + "$native", nativeType);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        _nativeEntryThunks[method] = thunk;
        var attributes = shape is null ? NativeExtensionAttributes(method) : NativeAttributes(shape, method);
        foreach (var (index, attribute) in attributes) Native.LLVMAddAttributeAtIndex(thunk, index, attribute);

        using var b = new IrBuilder(Llvm);
        b.MayThrow = MayThrowDelegate;
        b.PositionAtEnd(b.AppendBlock(thunk, "entry"));
        EmitNativeThreadAttach(b);
        if (shape is null)
        {
            var count = Native.LLVMCountParams(thunk);
            var directArgs = new LLVMValueRef[count];
            for (uint i = 0; i < count; i++) directArgs[i] = thunk.Param(i);
            var (directPad, directBarrier) = BeginNativeExceptionFence(b, thunk);
            var directResult = b.Call(target.Type, target.Fn, directArgs);
            EndNativeExceptionFenceNormal(b, directBarrier);
            if (method.ReturnsVoid) b.RetVoid();
            else b.Ret(directResult);
            EmitNativeExceptionFencePad(b, directPad, directBarrier);
            return thunk;
        }
        var next = shape.Sret ? 1u : 0u;
        List<LLVMValueRef> args = [];
        foreach (var p in shape.Parameters)
        {
            switch (p.Kind)
            {
                case ParamKind.Direct or ParamKind.ByRef:
                    args.Add(thunk.Param(next));
                    break;
                case ParamKind.Bool:
                    args.Add(b.ICmp(LLVMIntPredicate.NE, thunk.Param(next), Llvm.ConstInt(p.NativeTypes[0], 0)));
                    break;
                case ParamKind.Struct:
                {
                    var coerced = CoercedStruct(p.NativeTypes);
                    var slotType = LargerOf(p.StructType, coerced);
                    var slot = b.Alloca(slotType, "abi");
                    if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(coerced))
                        b.Store(LlvmContext.Null(slotType), slot);
                    for (var k = 0; k < p.NativeTypes.Length; k++) b.Store(thunk.Param(next + (uint)k), b.StructGep(coerced, slot, (uint)k));
                    args.Add(b.Load(p.StructType, slot));
                    break;
                }
                case ParamKind.StructByVal:
                    args.Add(b.Load(p.StructType, thunk.Param(next)));
                    break;
                default:
                    throw CompileError.Unsupported($"'{p.Type}' in the signature of an [UnmanagedCallersOnly] method", method);
            }
            next += (uint)p.NativeTypes.Length;
        }
        LLVMValueRef retSlot = default;
        if (shape.ReturnKind == ParamKind.Struct)
        {
            var slotType = LargerOf(shape.ReturnStruct, shape.NativeReturn);
            retSlot = b.Alloca(slotType, "ret");
            if (Types.Target.SizeOf(slotType) > Types.Target.SizeOf(shape.ReturnStruct))
                b.Store(LlvmContext.Null(slotType), retSlot);
        }
        var (fencePad, wasmBarrier) = BeginNativeExceptionFence(b, thunk);
        var result = b.Call(target.Type, target.Fn, [.. args]);
        EndNativeExceptionFenceNormal(b, wasmBarrier);
        switch (shape.ReturnKind)
        {
            case ParamKind.Direct when method.ReturnsVoid:
                b.RetVoid();
                break;
            case ParamKind.Direct:
                b.Ret(result);
                break;
            case ParamKind.Bool:
                b.Ret(b.Cast(shape.NativeReturn.IntWidth == 16 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, result, shape.NativeReturn));
                break;
            case ParamKind.Struct:
                b.Store(result, retSlot);
                b.Ret(b.Load(shape.NativeReturn, retSlot));
                break;
            case ParamKind.StructByVal:
                b.Store(result, thunk.Param(0));
                b.RetVoid();
                break;
            default:
                throw CompileError.Unsupported($"'{method.ReturnType}' returned by an [UnmanagedCallersOnly] method", method);
        }
        EmitNativeExceptionFencePad(b, fencePad, wasmBarrier);
        return thunk;
    }

    private sealed class LibraryFunctionPointerKeyComparer : IEqualityComparer<(IMethodSymbol Method, ITypeSymbol? ConstrainedTo)>
    {
        public static readonly LibraryFunctionPointerKeyComparer Instance = new();
        public bool Equals((IMethodSymbol Method, ITypeSymbol? ConstrainedTo) x, (IMethodSymbol Method, ITypeSymbol? ConstrainedTo) y) =>
            SymbolEqualityComparer.Default.Equals(x.Method, y.Method) && SymbolEqualityComparer.Default.Equals(x.ConstrainedTo, y.ConstrainedTo);
        public int GetHashCode((IMethodSymbol Method, ITypeSymbol? ConstrainedTo) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Method), obj.ConstrainedTo is null ? 0 : SymbolEqualityComparer.Default.GetHashCode(obj.ConstrainedTo));
    }

    private readonly Dictionary<(IMethodSymbol Method, ITypeSymbol? ConstrainedTo), LLVMValueRef> _libraryFunctionPointers = new(LibraryFunctionPointerKeyComparer.Instance);

    /// <summary>The address of a thunk with the method's managed signature that calls the library method (`&amp;Math.Sqrt`).</summary>
    internal LLVMValueRef LibraryFunctionPointer(IMethodSymbol method, IOperation? at, ITypeSymbol? constrainedTo = null)
    {
        if (!method.IsStatic || method.TypeArguments.Any(t => t.TypeKind == TypeKind.TypeParameter) || IsCanonDependentMethod(method)
            || (constrainedTo is not null && (constrainedTo.TypeKind == TypeKind.TypeParameter || IsCanonDependent(constrainedTo))))
            throw CompileError.Unsupported($"function pointer to library method '{method}'", at);
        var key = (method, constrainedTo);
        if (_libraryFunctionPointers.TryGetValue(key, out var existing)) return existing;
        var constraintSuffix = constrainedTo is not null ? "$c_" + Mangler.Type(constrainedTo) : "";
        var parameters = method.Parameters.Select(p => p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr).ToArray();
        var ret = method.RefKind != RefKind.None ? Llvm.Ptr : method.ReturnsVoid ? Llvm.Void : Types.Value(method.ReturnType);
        try
        {
            var thunk = SyntheticFunction(Mangler.Method(method) + constraintSuffix + ".fnptr", Llvm.FunctionType(ret, parameters), (g, syntax) => g.EmitLibraryMethodThunk(method, syntax, constrainedTo));
            return _libraryFunctionPointers[key] = thunk;
        }
        catch (CompileError e) when (at is not null)
        {
            // Reported where the pointer is taken, not at the synthetic call.
            throw new CompileError(e.Id, e.Message, at?.Syntax.GetLocation());
        }
    }
}
