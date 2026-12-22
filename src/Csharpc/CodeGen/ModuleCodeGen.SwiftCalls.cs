using System.Text;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// P/Invokes with <c>[UnmanagedCallConv(CallConvs = [typeof(CallConvSwift)])]</c>: .NET 11's macOS System.Security.Cryptography calls
/// the Apple crypto shim's CryptoKit entry points that way (digests, HMAC, HKDF, X25519, AES-GCM, ChaCha20-Poly1305, AES key wrap).
/// Swift's convention is LLVM's <c>swiftcc</c>; what C's lacks is the error register (x21 on arm64): a throwing Swift function
/// returns its error there, and .NET passes a <c>SwiftError*</c> argument that the runtime fills from it. A C call in its place
/// would never see the error (an AES-GCM tag mismatch would decrypt "successfully") and would let the callee clobber a register
/// the caller keeps, so every such call goes through a small internal thunk with the real convention. The C API cannot mark an
/// alloca <c>swifterror</c>, so the thunk is textual IR parsed into the module's context and linked in.
/// What is lowered: integer, pointer and floating-point arguments and results, structs of up to four pointer-sized fields (Swift
/// passes them as their fields, which for such structs is what the C classification already produced), and one <c>SwiftError*</c>.
/// Anything else (<c>SwiftSelf</c>, <c>SwiftIndirectResult</c>, other structs, struct results) is an explicit diagnostic, never a C
/// call. Only Apple targets have Swift (.NET throws PlatformNotSupportedException elsewhere).
/// </summary>
public sealed partial class ModuleCodeGen
{
    private int _swiftThunkCounter;

    internal static bool IsSwiftCall(IMethodSymbol method) =>
        method.GetAttributes().Any(a => IsType(a.AttributeClass, "System.Runtime.InteropServices", "UnmanagedCallConvAttribute")
            && a.NamedArguments.Any(n => n.Key == "CallConvs" && !n.Value.IsNull
                && n.Value.Values.Any(v => v.Value is ITypeSymbol t && IsType(t, "System.Runtime.CompilerServices", "CallConvSwift"))));

    private static bool IsSwiftType(ITypeSymbol type, string name) =>
        IsType(type, "System.Runtime.InteropServices.Swift", name);

    private static bool IsSwiftErrorPointer(ITypeSymbol type) => type is IPointerTypeSymbol { PointedAtType: var t } && IsSwiftType(t, "SwiftError");

    /// <summary>Why this Swift P/Invoke can't be lowered, or null.</summary>
    private string? SwiftUnsupported(IMethodSymbol method, List<NativeParam> parameters, ParamKind retKind, bool sret)
    {
        if (!Types.Target.IsDarwin) return "the Swift calling convention exists only on Apple platforms";
        if (!Types.Target.IsAArch64) return "the Swift calling convention is lowered for arm64 only";
        if (sret || retKind != ParamKind.Direct) return $"a Swift call returning '{method.ReturnType}'";
        if (!method.ReturnsVoid && Types.Value(method.ReturnType) is var rt && rt.Kind is not (LLVMTypeKind.Integer or LLVMTypeKind.Pointer or LLVMTypeKind.Float or LLVMTypeKind.Double))
            return $"a Swift call returning '{method.ReturnType}'";
        var errors = 0;
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var type = method.Parameters[i].Type;
            if (IsSwiftErrorPointer(type)) { errors++; continue; }
            if (type is INamedTypeSymbol named && IsInNamespace(named, "System.Runtime.InteropServices.Swift"))
                return $"the Swift parameter type '{named.Name}'";
            switch (p.Kind)
            {
                case ParamKind.Direct when p.NativeTypes[0].Kind is LLVMTypeKind.Integer or LLVMTypeKind.Pointer or LLVMTypeKind.Float or LLVMTypeKind.Double:
                case ParamKind.ByRef or ParamKind.Array or ParamKind.SafeHandle:
                    break;
                case ParamKind.Struct when PointerSizedFields((INamedTypeSymbol)type) is { } count && count is > 0 and <= 4:
                    break;
                default:
                    return $"the Swift parameter '{method.Parameters[i].Name}' of type '{type}'";
            }
        }
        return errors > 1 ? "a Swift call with more than one SwiftError" : null;
    }

    /// <summary>The number of fields of a struct made only of pointer-sized integers and pointers (nested structs flattened), or null.</summary>
    private int? PointerSizedFields(INamedTypeSymbol s)
    {
        var layout = ReadStructLayoutFacts(s);
        if (layout.Kind == 3 || layout.Pack < 0 || layout.Size < 0) return null;
        var isExplicit = layout.Kind == 2;
        var ptrBytes = (int)Types.PointerSize;
        var count = 0;
        foreach (var field in s.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
        {
            var t = field.Type;
            int added;
            if (t is IPointerTypeSymbol or IFunctionPointerTypeSymbol
                || t.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Int64 or SpecialType.System_UInt64)
                added = 1;
            else if (t is INamedTypeSymbol { TypeKind: TypeKind.Struct } inner && PointerSizedFields(inner) is { } n)
                added = n;
            else return null;
            if (isExplicit)
            {
                if (ReadFieldMarshalInfo(field).Offset is not { } offset || offset < 0 || offset != count * ptrBytes)
                    return null;
            }
            count += added;
        }
        return count;
    }

    private static string EscapeLlvmIdentifier(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (b is >= 0x20 and < 0x7F && b is not ((byte)'"' or (byte)'\\'))
                sb.Append((char)b);
            else
                sb.Append('\\').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// The thunk for a Swift P/Invoke: a C-convention internal function taking (the callee's address, when it is bound at run
    /// time, then) the stub's native arguments, which calls the callee with swiftcc, its struct arguments as their fields and the
    /// SwiftError argument in the error register, and stores the error (null when none) where the SwiftError* points.
    /// </summary>
    private LoweredFunction SwiftThunk(IMethodSymbol method, string entry, List<NativeParam> parameters, LLVMTypeRef nativeRet, bool direct)
    {
        string T(LLVMTypeRef t) => Native.TakeMessage(Native.LLVMPrintTypeToString(t)) ?? throw new InvalidOperationException("LLVMPrintTypeToString");
        string Ext(ITypeSymbol type, LLVMTypeRef t) => t.Kind == LLVMTypeKind.Integer && t.IntWidth < 32
            ? (TypeMapper.IsSigned(type) ? "signext " : "zeroext ") : "";
        var name = $"csharpc.swift.{entry}.{_swiftThunkCounter++}";
        var ret = method.ReturnsVoid ? "void" : Ext(method.ReturnType, nativeRet) + T(nativeRet);
        List<string> thunkParams = direct ? [] : ["ptr %fn"];
        List<string> calleeParams = [], callArgs = [], body = [];
        string? errorSlot = null;
        var thunkTypes = new List<LLVMTypeRef>();
        if (!direct) thunkTypes.Add(Llvm.Ptr);
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var type = method.Parameters[i].Type;
            if (IsSwiftErrorPointer(type))
            {
                thunkParams.Add($"ptr %a{i}");
                thunkTypes.Add(Llvm.Ptr);
                errorSlot = $"%a{i}";
                calleeParams.Add("ptr swifterror");
                callArgs.Add("ptr swifterror %err");
                continue;
            }
            for (var k = 0; k < p.NativeTypes.Length; k++)
            {
                var t = p.NativeTypes[k];
                var value = $"%a{i}.{k}";
                thunkParams.Add($"{T(t)} {value}");
                thunkTypes.Add(t);
                if (t.Kind == LLVMTypeKind.Array)
                {
                    // A struct coerced to [n x i64]: Swift passes each field as its own argument.
                    var element = Native.LLVMGetElementType(t);
                    for (ulong e = 0; e < Native.LLVMGetArrayLength2(t); e++)
                    {
                        body.Add($"  %a{i}.{k}.{e} = extractvalue {T(t)} {value}, {e}");
                        calleeParams.Add(T(element));
                        callArgs.Add($"{T(element)} %a{i}.{k}.{e}");
                    }
                }
                else
                {
                    var ext = p.Kind == ParamKind.Direct ? Ext(type, t) : "";
                    calleeParams.Add((T(t) + " " + ext).TrimEnd());
                    callArgs.Add($"{T(t)} {ext}{value}");
                }
            }
        }
        var ir = new StringBuilder();
        ir.Append("target datalayout = \"").Append(Marshal(Native.LLVMGetDataLayoutStr(Module.Ref))).Append("\"\n");
        ir.Append("target triple = \"").Append(Marshal(Native.LLVMGetTarget(Module.Ref))).Append("\"\n");
        var escapedEntry = EscapeLlvmIdentifier(entry);
        var escapedName = EscapeLlvmIdentifier(name);
        var callee = direct ? $"@\"{escapedEntry}\"" : "%fn";
        // nounwind: a Swift function reports failure in the error register and never unwinds, so the call is never an invoke, even
        // where the stub is inlined into a try region. That also keeps it clear of an LLVM 18 AArch64 bug: an invoke of a swifterror
        // call whose landing pad does not resume loses its end-of-range label, and the exception table cannot be assembled
        // (".uleb128 expression is not absolute", sample 1605 at -O2).
        if (direct) ir.Append($"declare swiftcc {ret} @\"{escapedEntry}\"({string.Join(", ", calleeParams)}) #0\n");
        ir.Append($"define hidden {(method.ReturnsVoid ? "void" : T(nativeRet))} @\"{escapedName}\"({string.Join(", ", thunkParams)}) #0 {{\nentry:\n");
        if (errorSlot is not null) ir.Append("  %err = alloca swifterror ptr, align 8\n  store ptr null, ptr %err, align 8\n");
        foreach (var line in body) ir.Append(line).Append('\n');
        ir.Append(method.ReturnsVoid ? "  " : "  %r = ").Append($"call swiftcc {ret} {callee}({string.Join(", ", callArgs)}) #0\n");
        if (errorSlot is not null) ir.Append($"  %e = load ptr, ptr %err, align 8\n  store ptr %e, ptr {errorSlot}, align 8\n");
        ir.Append(method.ReturnsVoid ? "  ret void\n" : $"  ret {T(nativeRet)} %r\n").Append("}\nattributes #0 = { nounwind }\n");

        LinkIrText(ir.ToString(), name);
        var fn = Module.GetFunction(name);
        if (fn.IsNull) throw new InvalidOperationException($"the Swift thunk '{name}' was not linked");
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        return new LoweredFunction(fn, Llvm.FunctionType(method.ReturnsVoid ? Llvm.Void : nativeRet, [.. thunkTypes]));

        static string Marshal(nint s) => System.Runtime.InteropServices.Marshal.PtrToStringUTF8(s) ?? "";
    }

    /// <summary>Parses textual IR into the module's context and links it into the module.</summary>
    private unsafe void LinkIrText(string text, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        LLVMMemoryBufferRef buffer;
        fixed (byte* p = bytes) buffer = Native.LLVMCreateMemoryBufferWithMemoryRangeCopy(p, (nuint)bytes.Length, name);
        // The IR parser refuses a context that discards local names (the driver's setting for speed): kept for the parse only.
        var discard = Native.LLVMContextShouldDiscardValueNames(Llvm.Ref);
        Native.LLVMContextSetDiscardValueNames(Llvm.Ref, 0);
        var failed = Native.LLVMParseIRInContext(Llvm.Ref, buffer, out var parsed, out var message) != 0;
        Native.LLVMContextSetDiscardValueNames(Llvm.Ref, discard);
        if (failed)
            throw new InvalidOperationException($"internal error: the generated IR of '{name}' does not parse: {Native.TakeMessage(message)}\n{text}");
        if (Native.LLVMLinkModules2(Module.Ref, parsed) != 0)
            throw new InvalidOperationException($"internal error: the generated IR of '{name}' does not link\n{text}");
    }
}
