using System.Runtime.InteropServices;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// [DllImport] (and the extern stubs the [LibraryImport] source generator emits): every P/Invoke
/// method becomes an internal function with the method's managed signature that marshals its
/// arguments, calls the native symbol with the platform C ABI (System V x86-64, Microsoft x64 or AAPCS64),
/// captures errno (Windows: the Win32 last error) for SetLastError, handles PreserveSig = false HRESULTs,
/// and converts the result back.
///
/// Libraries: libc/libm (Windows: kernel32) and "__Internal"/"csrt" are resolved by the static linker — a
/// direct call, as fast as C. Any other library is bound lazily with dlopen/dlsym (LoadLibrary/
/// GetProcAddress) on first call (cached), with .NET's probing rules and DllNotFoundException /
/// EntryPointNotFoundException on failure.
/// Marshalling here covers what DllImport does implicitly; [LibraryImport] marshalling is C#.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<IMethodSymbol, LoweredFunction> _pinvokeStubs = new(SymbolEqualityComparer.Default);

    /// <summary>.NET shim libraries linked into the program from the NativeAOT runtime pack (Frontend/NativeAotPack.cs).</summary>
    public IReadOnlySet<string> LinkedShims { get; init; } = new HashSet<string>();
    /// <summary>
    /// NativeAOT's DirectPInvoke entries (--directpinvoke, DirectPInvoke and DirectPInvokeList items): "library" or
    /// "library!entry", compared with the [DllImport] module name as written. Those P/Invokes are direct calls
    /// resolved by the linker, strong references (a missing symbol is a link error, as with ILC), whatever the library.
    /// </summary>
    public IReadOnlySet<string> DirectPInvokes { get; init; } = new HashSet<string>();
    private int _pinvokeCounter;
    internal int NextPInvokeId() => _pinvokeCounter++;

    private static readonly HashSet<string> s_directLinkLibraries =
        ["", "libc", "c", "libc.so", "libc.so.6", "libm", "m", "libm.so", "libm.so.6", "libdl", "libdl.so.2",
         "libpthread", "libpthread.so.0", "__Internal", "csrt"];

    private static readonly HashSet<string> s_coreLibDirectLibrariesWindows =
        new(["", "libc", "libm", "kernel32", "kernel32.dll", "ole32", "ole32.dll", "ws2_32", "ws2_32.dll", "bcrypt", "bcrypt.dll"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> s_forwardedRoutineAssembliesWindows =
        new(["System.Net.NameResolution", "System.Net.NetworkInformation"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> s_forwardedRoutineLibrariesWindows = new(["ws2_32.dll", "dnsapi.dll", "iphlpapi.dll"], StringComparer.OrdinalIgnoreCase);

    public static bool IsPInvoke(IMethodSymbol method) => method.IsExtern && method.OriginalDefinition.GetDllImportData() is not null;

    internal enum ParamKind
    {
        Direct, Bool, Char, String, StringBuilder, Array, AnsiCharArray, StringArray, StructArray,
        ByRef, Struct, StructByVal, StructRef, ClassPtr, SafeHandle, HandleRef, Delegate, UntypedDelegate, AsAny
    }

    internal const int StringAnsi = 0, StringUtf16 = 1, StringUtf8 = 2;

    internal sealed record NativeParam(
        ParamKind Kind,
        ITypeSymbol Type,
        LLVMTypeRef[] NativeTypes,
        RefKind RefKind = RefKind.None,
        bool HasIn = true,
        bool HasOut = false,
        bool Unicode = false,
        LLVMTypeRef StructType = default,
        int BoolSize = 4,
        int StringEncoding = 0,
        MarshalSpec? MarshalSpec = null,
        NativeLayout? Layout = null);

    private sealed class MarshalDirectivePInvokeException(string message) : Exception(message);

    internal static int ObjcMessageSendKind(string library, string entry) =>
        library.Contains("libobjc", StringComparison.OrdinalIgnoreCase)
            ? entry switch
            {
                "objc_msgSend" => 0,
                "objc_msgSend_fpret" => 1,
                "objc_msgSend_stret" => 2,
                "objc_msgSendSuper" => 3,
                "objc_msgSendSuper_stret" => 4,
                _ => -1,
            }
            : -1;

    internal const string CryptoNativeLibrary = "libSystem.Security.Cryptography.Native.OpenSsl";
    internal const string NetSecurityNativeLibrary = "libSystem.Net.Security.Native";

    public LoweredFunction PInvokeStub(IMethodSymbol method)
    {
        method = method.OriginalDefinition;
        if (_pinvokeStubs.TryGetValue(method, out var existing)) return existing;
        var data = method.GetDllImportData()!;
        if (method.IsGenericMethod) throw CompileError.Unsupported("generic P/Invoke methods", method);

        var defaultCharSet = data.CharacterSet switch
        {
            CharSet.Unicode => 3,
            CharSet.Auto => 4,
            _ => 2,
        };
        var unicodeDefault = defaultCharSet == 3 || (defaultCharSet == 4 && Types.Target.IsWindows);
        var preserveSig = IsPreserveSig(method);
        var managedParams = method.Parameters.Select(p => p.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(p.Type)).ToArray();
        var managedRet = method.ReturnsVoid ? Llvm.Void : method.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(method.ReturnType);
        var managedType = Llvm.FunctionType(managedRet, managedParams);
        var stub = Module.AddFunction(Mangler.Method(method) + "$pinvoke" + _pinvokeCounter++, managedType);
        Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
        var lowered = _pinvokeStubs[method] = new LoweredFunction(stub, managedType);

        // ---- native signature ----
        List<NativeParam> parameters;
        (LLVMTypeRef Native, ParamKind Kind, LLVMTypeRef Struct, bool Sret, int BoolSize, int StrEncoding, bool Unicode) classifiedReturn;
        try
        {
            parameters = new List<NativeParam>(method.Parameters.Length);
            for (var i = 0; i < method.Parameters.Length; i++)
                parameters.Add(ClassifyParameter(method, i, method.Parameters[i], defaultCharSet, unicodeDefault));
            classifiedReturn = ClassifyReturnFull(method, defaultCharSet, unicodeDefault);
        }
        catch (MarshalDirectivePInvokeException md)
        {
            var gThrow = new FunctionCodeGen(this, null, lowered);
            gThrow.CallCoreLib("ThrowHelper", "MarshalDirective", gThrow.Module.StringLiteral(md.Message));
            gThrow.Builder.Unreachable();
            gThrow.Finish();
            return lowered;
        }
        catch (CompileError e) when (IsIlMethod(method) && !Il.IsCoreLib(method))
        {
            _ilBoundaries.Add((method, e.Message));
            UnsupportedBody(stub, StubFailureMessage(method, e.Message));
            return lowered;
        }

        var (nativeRet, retKind, retStruct, sret, retBoolSize, retStrEncoding, retUnicode) = classifiedReturn;
        List<LLVMTypeRef> nativeParamTypes = [];
        List<bool> nativeParamSigned = [];
        if (preserveSig && sret) { nativeParamTypes.Add(Llvm.Ptr); nativeParamSigned.Add(false); }
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var signed = p.RefKind == RefKind.None && p.NativeTypes.Length == 1 && p.NativeTypes[0].Kind == LLVMTypeKind.Integer
                && (p.Kind == ParamKind.Direct ? TypeMapper.IsSigned(p.Type)
                    : p.Kind == ParamKind.Bool && p.BoolSize == 2);
            for (var k = 0; k < p.NativeTypes.Length; k++)
            {
                nativeParamTypes.Add(p.NativeTypes[k]);
                nativeParamSigned.Add(k == 0 && signed);
            }
        }
        if (!preserveSig && !method.ReturnsVoid) { nativeParamTypes.Add(Llvm.Ptr); nativeParamSigned.Add(false); }
        var actualNativeRet = preserveSig ? (sret ? Llvm.Void : nativeRet) : Llvm.I32;
        var nativeType = Llvm.FunctionType(actualNativeRet, [.. nativeParamTypes]);

        var library = data.ModuleName ?? "";
        var entry = data.EntryPointName ?? method.Name;
        var runtimeSymbol = library is "__Internal" or "csrt";
        var coreLibSystemImport = Types.Target.IsWindows && CoreLib.IsCoreLib(method) && s_coreLibDirectLibrariesWindows.Contains(library);
        var shim = LinkedShims.Contains(library);
        var paramSignedArray = nativeParamSigned.Count > 0 ? nativeParamSigned.ToArray() : null;
        var nativeContract = !shim && ((library == "libSystem.Native" || library == CryptoNativeLibrary || library == NetSecurityNativeLibrary) && !Types.Target.IsWindows
                || library == "QCall")
            && TryRequestNativeContract(library, entry, paramSignedArray)
            || coreLibSystemImport && TryRequestNativeContract("kernel32.dll", entry, paramSignedArray)
            || Types.Target.IsWindows && s_forwardedRoutineLibrariesWindows.Contains(library)
                && s_forwardedRoutineAssembliesWindows.Contains(method.ContainingAssembly?.Name ?? "") && TryRequestNativeContract(library.ToLowerInvariant(), entry, paramSignedArray);
        var libcQCall = library == "QCall" && !nativeContract && entry is "memmove" or "memset" && CoreLib.IsCoreLib(method);
        if (library == "QCall" && !nativeContract && !libcQCall)
        {
            var message = $"the runtime entry point '{entry}' is not supported by csharpc yet";
            _ilBoundaries.Add((method, message));
            UnsupportedBody(stub, StubFailureMessage(method, message));
            return lowered;
        }
        var directPInvoke = IsDirectPInvoke(library, entry);
        if ((library == CryptoNativeLibrary || library == NetSecurityNativeLibrary) && !shim && !nativeContract && !directPInvoke && IsIlMethod(method))
        {
            var message = $"'{method}' calls {entry} of {library}, which csharpc's {(library == CryptoNativeLibrary ? "OpenSSL" : "GSS-API")} contract does not provide: not supported by csharpc yet";
            _ilBoundaries.Add((method, message));
            UnsupportedBody(stub, ScrubCanonicalMarkers(message));
            return lowered;
        }
        var wasmImport = Types.Target.IsWasm
            && (library == "env" || method.GetAttributes().Any(a => a.AttributeClass?.Name == "WasmImportLinkageAttribute"));
        var direct = shim || directPInvoke || nativeContract || libcQCall || wasmImport || (Types.Target.IsWindows ? runtimeSymbol || coreLibSystemImport
            : s_directLinkLibraries.Contains(library) && !(Types.Target.IsDarwin && library.Contains(".so", StringComparison.Ordinal)));

        LoweredFunction? swiftThunk = null;
        if (IsSwiftCall(method))
        {
            var why = preserveSig ? SwiftUnsupported(method, parameters, retKind, sret)
                ?? (direct && !shim && !directPInvoke ? $"a Swift call into '{library}', which is bound by name at link time" : null)
                : "PreserveSig = false on a Swift call";
            if (why is not null)
            {
                var message = $"'{method}' calls {entry} with {why}: not supported by csharpc yet";
                if (!IsIlMethod(method)) throw CompileError.Unsupported(why, method);
                _ilBoundaries.Add((method, message));
                UnsupportedBody(stub, message);
                return lowered;
            }
            swiftThunk = SwiftThunk(method, entry, parameters, nativeRet, direct);
        }

        var nativeAttributes = NativeAttributes(parameters, retKind, method, preserveSig && sret, retStruct, preserveSig ? nativeRet : Llvm.I32, preserveSig);
        var isStrongDirect = coreLibSystemImport || shim || directPInvoke || nativeContract || libcQCall || Types.Target.IsWasm;
        LLVMValueRef native = default;
        if (direct && swiftThunk is null)
        {
            native = Module.GetFunction(entry);
            if (native.IsNull)
            {
                native = Module.AddFunction(entry, nativeType);
                // Leave param/return ABI attributes off the shared declaration: another [DllImport] may bind
                // the same entry symbol with a different signature, and EmitPInvokeBody attaches each
                // declaration's exact nativeAttributes at its own call site.
                if (!isStrongDirect) Native.LLVMSetLinkage(native, (LLVMLinkage)12 /* LLVMExternalWeakLinkage */);
            }
            else if (isStrongDirect && Native.LLVMGetLinkage(native) == (LLVMLinkage)12)
            {
                Native.LLVMSetLinkage(native, LLVMLinkage.External);
            }
            if (wasmImport && !native.IsNull)
            {
                Llvm.AddStringFunctionAttribute(native, "wasm-import-module", library.Length > 0 ? library : "env");
                Llvm.AddStringFunctionAttribute(native, "wasm-import-name", entry);
            }
        }

        var g = new FunctionCodeGen(this, null, lowered);
        g.EmitPInvokeBody(this, method, data, parameters, classifiedReturn, nativeType, nativeAttributes,
            library, entry, direct, swiftThunk, native, preserveSig);
        g.Finish();
        return lowered;
    }

    private bool IsDirectPInvoke(string library, string entry)
    {
        if (DirectPInvokes.Count == 0) return false;
        if (DirectPInvokes.Contains(library) || DirectPInvokes.Contains(library + "!" + entry)) return true;
        if (!Types.Target.IsWindows && library.StartsWith("lib", StringComparison.Ordinal))
        {
            var unprefixed = library[3..];
            if (DirectPInvokes.Contains(unprefixed) || DirectPInvokes.Contains(unprefixed + "!" + entry)) return true;
        }
        return false;
    }

    private List<(uint Index, LLVMAttributeRef Attribute)> NativeAttributes(List<NativeParam> parameters, ParamKind retKind,
        IMethodSymbol method, bool sret, LLVMTypeRef retStruct, LLVMTypeRef nativeRet = default, bool preserveSig = true)
    {
        List<(uint, LLVMAttributeRef)> attributes = [];
        LLVMAttributeRef Enum(string name, ulong value = 0) =>
            Native.LLVMCreateEnumAttribute(Llvm.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), value);
        LLVMAttributeRef Typed(string name, LLVMTypeRef type) =>
            Native.LLVMCreateTypeAttribute(Llvm.Ref, Native.LLVMGetEnumAttributeKindForName(name, (nuint)name.Length), type);
        uint index = 1;
        if (sret) attributes.Add((index++, Typed("sret", retStruct)));
        foreach (var p in parameters)
        {
            if (p.Kind == ParamKind.StructByVal && Types.Target.IsX86_64 && !Types.Target.IsWindows)
                attributes.Add((index, Typed("byval", p.StructType)));
            else if (p.Kind == ParamKind.Struct && Types.Target.IsAArch64 && !Types.Target.IsDarwin)
                attributes.Add((index, Enum("alignstack", 8)));
            else if (p.NativeTypes.Length == 1 && p.NativeTypes[0].IsInteger && p.NativeTypes[0].IntWidth < 32)
            {
                var paramSigned = p.Kind == ParamKind.Direct ? TypeMapper.IsSigned(p.Type)
                    : p.Kind == ParamKind.Bool && p.BoolSize == 2;
                attributes.Add((index, Enum(paramSigned ? "signext" : "zeroext")));
            }
            index += (uint)p.NativeTypes.Length;
        }
        if (preserveSig && !method.ReturnsVoid && retKind is ParamKind.Direct or ParamKind.Bool or ParamKind.Char)
        {
            var rt = !nativeRet.IsNull ? nativeRet
                : retKind == ParamKind.Bool ? Llvm.IntType(BoolMarshalSize(ParameterMarshalInfo(method, -1).MarshalAs, -1) * 8)
                : Types.Value(method.ReturnType);
            if (rt is { IsInteger: true, IntWidth: < 32 })
            {
                var retSigned = retKind == ParamKind.Direct ? TypeMapper.IsSigned(method.ReturnType)
                    : retKind == ParamKind.Bool && rt.IntWidth == 16;
                attributes.Add((0, Enum(retSigned ? "signext" : "zeroext")));
            }
        }
        return attributes;
    }

    // Compatible entry point kept for ModuleCodeGen.NativeCalls.cs (`NativeShapeOf`)
    private NativeParam ClassifyParameter(IParameterSymbol p, bool unicodeDefault) =>
        ClassifyParameter(p.ContainingSymbol as IMethodSymbol ?? throw new InvalidOperationException(), p.Ordinal, p,
            unicodeDefault ? 3 : 2, unicodeDefault);

    private NativeParam ClassifyParameter(IMethodSymbol method, int ordinal, IParameterSymbol p, int defaultCharSet, bool unicodeDefault)
    {
        var type = CoreLib.Map(p.Type);
        var (hasIn, hasOut, marshalAs) = ordinal < method.OriginalDefinition.Parameters.Length
            ? ParameterMarshalInfo(method, ordinal)
            : new ParamMarshalFacts(false, false, null);

        if (BclValueTypes.IsDateTime(type))
            throw CompileError.Unsupported("P/Invoke DateTime parameter (.NET marshals it as an OLE Automation date)", p);

        if (marshalAs?.UnmanagedType == 40 /* AsAny */)
        {
            if (p.RefKind != RefKind.None || type.SpecialType != SpecialType.System_Object)
                throw CompileError.Unsupported($"[MarshalAs(UnmanagedType.AsAny)] on '{p.Type}'", p);
            _ = RuntimeMarshalHead();
            var effIn = hasIn || !hasOut;
            var enc = StringEncodingFor(null, defaultCharSet);
            return new NativeParam(ParamKind.AsAny, type, [Llvm.Ptr], p.RefKind, effIn, hasOut, StringEncoding: enc);
        }

        if (p.RefKind != RefKind.None)
        {
            var effIn = hasIn || p.RefKind != RefKind.Out;
            var effOut = hasOut || p.RefKind is RefKind.Out or RefKind.Ref;
            if (hasIn && !hasOut && p.RefKind == RefKind.Ref) effOut = false;

            if (type.SpecialType == SpecialType.System_String)
            {
                var enc = StringEncodingFor(marshalAs, defaultCharSet);
                return new NativeParam(ParamKind.String, type, [Llvm.Ptr], p.RefKind, effIn, effOut, StringEncoding: enc);
            }
            if (type.SpecialType == SpecialType.System_Boolean)
            {
                var bs = BoolMarshalSize(marshalAs, ordinal);
                return new NativeParam(ParamKind.Bool, type, [Llvm.Ptr], p.RefKind, effIn, effOut, BoolSize: bs);
            }
            if (type.SpecialType == SpecialType.System_Char)
            {
                var uni = CharUnicodeFor(marshalAs, unicodeDefault);
                return new NativeParam(ParamKind.Char, type, [Llvm.Ptr], p.RefKind, effIn, effOut, Unicode: uni);
            }
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Class } sh && IsSafeHandle(sh))
            {
                return new NativeParam(ParamKind.SafeHandle, type, [Llvm.Ptr], p.RefKind, effIn, effOut);
            }
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } d && CanMarshalDelegate(d))
            {
                return new NativeParam(ParamKind.Delegate, type, [Llvm.Ptr], p.RefKind, effIn, effOut);
            }
            if (type is IArrayTypeSymbol { Rank: 1, ElementType: var arrElem } && IsBlittable(CoreLib.Map(arrElem)))
            {
                return new NativeParam(ParamKind.Array, type, [Llvm.Ptr], p.RefKind, effIn, effOut, MarshalSpec: marshalAs);
            }
            if (IsBlittable(type))
            {
                return new NativeParam(ParamKind.ByRef, type, [Llvm.Ptr], p.RefKind, effIn, effOut);
            }
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Struct } rs && !IsPrimitiveLike(rs))
            {
                NativeLayout nl;
                try { nl = NativeLayoutOfType(rs, sizeOf: false); }
                catch (NativeLayoutException e) when (e.NotMarshalable) { throw new MarshalDirectivePInvokeException($"Cannot marshal 'parameter #{ordinal + 1}': Invalid managed/unmanaged type combination (LayoutKind.Auto)."); }
                catch (NativeLayoutException e) { throw CompileError.Unsupported(e.Message, p); }
                return new NativeParam(ParamKind.StructRef, type, [Llvm.Ptr], p.RefKind, effIn, effOut, Layout: nl);
            }
            throw CompileError.Unsupported($"P/Invoke by-ref parameter of non-blittable type '{p.Type}'", p);
        }

        switch (type)
        {
            case { SpecialType: SpecialType.System_Boolean }:
            {
                var size = BoolMarshalSize(marshalAs, ordinal);
                return new NativeParam(ParamKind.Bool, type, [Llvm.IntType(size * 8)], BoolSize: size);
            }
            case { SpecialType: SpecialType.System_Char }:
            {
                var unicode = CharUnicodeFor(marshalAs, unicodeDefault);
                return new NativeParam(ParamKind.Char, type, [unicode ? Llvm.I16 : Llvm.I8], Unicode: unicode);
            }
            case { SpecialType: SpecialType.System_String }:
            {
                var encoding = StringEncodingFor(marshalAs, defaultCharSet);
                return new NativeParam(ParamKind.String, type, [Llvm.Ptr], Unicode: encoding == StringUtf16, StringEncoding: encoding);
            }
            case INamedTypeSymbol when IsStringBuilder(p.Type) || IsStringBuilder(type):
            {
                var effIn = !hasIn && !hasOut ? true : hasIn;
                var effOut = !hasIn && !hasOut ? true : hasOut;
                var encoding = StringEncodingFor(marshalAs, defaultCharSet);
                return new NativeParam(ParamKind.StringBuilder, type, [Llvm.Ptr], HasIn: effIn, HasOut: effOut, StringEncoding: encoding);
            }
            case IArrayTypeSymbol { Rank: 1, ElementType: var element }:
            {
                var mappedElem = CoreLib.Map(element);
                var effIn = hasIn || !hasOut;
                if (IsBlittable(mappedElem))
                    return new NativeParam(ParamKind.Array, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, MarshalSpec: marshalAs);
                if (mappedElem.SpecialType == SpecialType.System_Char)
                {
                    var subMarshal = marshalAs?.ArraySubType is { } st ? new MarshalSpec(st) : null;
                    var uni = CharUnicodeFor(subMarshal, unicodeDefault);
                    if (uni) return new NativeParam(ParamKind.Array, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, MarshalSpec: marshalAs);
                    return new NativeParam(ParamKind.AnsiCharArray, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, MarshalSpec: marshalAs);
                }
                if (mappedElem.SpecialType == SpecialType.System_String)
                {
                    var subMarshal = marshalAs?.ArraySubType is { } st ? new MarshalSpec(st) : null;
                    var enc = StringEncodingFor(subMarshal, defaultCharSet);
                    return new NativeParam(ParamKind.StringArray, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, StringEncoding: enc, MarshalSpec: marshalAs);
                }
                if (mappedElem is INamedTypeSymbol { TypeKind: TypeKind.Struct } ms && !IsPrimitiveLike(ms))
                {
                    NativeLayout nl;
                    try { nl = NativeLayoutOfType(ms, sizeOf: false); }
                    catch (NativeLayoutException e) when (e.NotMarshalable) { throw new MarshalDirectivePInvokeException($"Cannot marshal 'parameter #{ordinal + 1}': Invalid managed/unmanaged type combination (LayoutKind.Auto)."); }
                    catch (NativeLayoutException e) { throw CompileError.Unsupported(e.Message, p); }
                    return new NativeParam(ParamKind.StructArray, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, Layout: nl, MarshalSpec: marshalAs);
                }
                throw CompileError.Unsupported($"P/Invoke parameter array of non-blittable type '{p.Type}'", p);
            }
            case INamedTypeSymbol { TypeKind: TypeKind.Struct } s when IsHandleRef(s):
                return new NativeParam(ParamKind.HandleRef, type, [Types.NativeInt]);
            case INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsPrimitiveLike(s):
            {
                if (IsBlittable(s) && !IsByteOffsetStruct(s))
                {
                    var llvmType = Types.Value(s);
                    return ClassifyStruct(llvmType, p) is { } eightbytes
                        ? new NativeParam(ParamKind.Struct, type, eightbytes, StructType: llvmType)
                        : new NativeParam(ParamKind.StructByVal, type, [Llvm.Ptr], StructType: llvmType);
                }
                NativeLayout nl;
                try { nl = NativeLayoutOfType(s, sizeOf: false); }
                catch (NativeLayoutException e) when (e.NotMarshalable) { throw new MarshalDirectivePInvokeException($"Cannot marshal 'parameter #{ordinal + 1}': Invalid managed/unmanaged type combination (LayoutKind.Auto)."); }
                catch (NativeLayoutException e) { throw CompileError.Unsupported(e.Message, p); }

                var nativeStructType = TryBuildNativeLlvmType(nl) ?? LlvmContext.Array(Llvm.I8, (uint)nl.Size);
                var classified = TryBuildNativeLlvmType(nl) is { } exact ? ClassifyStruct(exact, p)
                    : Types.Target.IsX86_64 && !Types.Target.IsWindows && nl.Size <= 16 ? throw CompileError.Unsupported($"P/Invoke by-value struct '{s}' with an overlapping or packed layout", p)
                    : Types.Target.IsAArch64 && nl.Size <= 16 ? throw CompileError.Unsupported($"P/Invoke by-value struct '{s}' with an overlapping or packed layout", p)
                    : Types.Target.IsWindows && nl.Size <= 8 ? throw CompileError.Unsupported($"P/Invoke by-value struct '{s}' with an overlapping or packed layout", p)
                    : null;
                return classified is { } eb
                    ? new NativeParam(ParamKind.Struct, type, eb, StructType: nativeStructType, Layout: nl)
                    : new NativeParam(ParamKind.StructByVal, type, [Llvm.Ptr], StructType: nativeStructType, Layout: nl);
            }
            case INamedTypeSymbol { TypeKind: TypeKind.Class } handleType when IsSafeHandle(handleType):
                return new NativeParam(ParamKind.SafeHandle, type, [Types.NativeInt]);
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate } marshalled when CanMarshalDelegate(marshalled):
                return new NativeParam(ParamKind.Delegate, type, [Llvm.Ptr]);
            case INamedTypeSymbol { SpecialType: SpecialType.System_Delegate or SpecialType.System_MulticastDelegate }:
                return new NativeParam(ParamKind.UntypedDelegate, type, [Llvm.Ptr]);
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate }:
                throw CompileError.Unsupported("generic delegate P/Invoke parameters (use [UnmanagedCallersOnly] + function pointers)", p);
            case INamedTypeSymbol { TypeKind: TypeKind.Class } cls when IsUserType(cls):
            {
                NativeLayout nl;
                try { nl = NativeLayoutOfType(cls, sizeOf: false); }
                catch (NativeLayoutException e) when (e.NotMarshalable) { throw new MarshalDirectivePInvokeException($"Cannot marshal 'parameter #{ordinal + 1}': Invalid managed/unmanaged type combination."); }
                catch (NativeLayoutException e) { throw CompileError.Unsupported(e.Message, p); }
                var effIn = hasIn || !hasOut;
                return new NativeParam(ParamKind.ClassPtr, type, [Llvm.Ptr], HasIn: effIn, HasOut: hasOut, Layout: nl);
            }
            default:
                if (type.IsReferenceType && type.SpecialType != SpecialType.None)
                    throw CompileError.Unsupported($"P/Invoke parameter of type '{p.Type}'", p);
                if (type.IsReferenceType) throw CompileError.Unsupported($"P/Invoke parameter of reference type '{p.Type}'", p);
                return new NativeParam(ParamKind.Direct, type, [Types.Value(type)]);
        }
    }

    private (LLVMTypeRef Native, ParamKind Kind, LLVMTypeRef Struct, bool Sret)
        ClassifyReturn(IMethodSymbol method, bool unicodeDefault)
    {
        var r = ClassifyReturnFull(method, unicodeDefault ? 3 : 2, unicodeDefault);
        return (r.Native, r.Kind, r.Struct, r.Sret);
    }

    private (LLVMTypeRef Native, ParamKind Kind, LLVMTypeRef Struct, bool Sret, int BoolSize, int StrEncoding, bool Unicode)
        ClassifyReturnFull(IMethodSymbol method, int defaultCharSet, bool unicodeDefault)
    {
        if (method.ReturnsVoid) return (Llvm.Void, ParamKind.Direct, default, false, 0, 0, false);
        if (method.RefKind != RefKind.None)
        {
            if (!IsBlittable(CoreLib.Map(method.ReturnType)))
                throw CompileError.Unsupported($"P/Invoke ref return of non-blittable type '{method.ReturnType}'", method);
            return (Llvm.Ptr, ParamKind.ByRef, default, false, 0, 0, false);
        }
        var type = CoreLib.Map(method.ReturnType);
        var marshalAs = ParameterMarshalInfo(method, -1).MarshalAs;
        if (BclValueTypes.IsDateTime(type))
            throw CompileError.Unsupported("P/Invoke DateTime return (.NET marshals it as an OLE Automation date)", method);
        switch (type)
        {
            case { SpecialType: SpecialType.System_Boolean }:
            {
                var bs = BoolMarshalSize(marshalAs, -1);
                return (Llvm.IntType(bs * 8), ParamKind.Bool, default, false, bs, 0, false);
            }
            case { SpecialType: SpecialType.System_Char }:
            {
                var uni = CharUnicodeFor(marshalAs, unicodeDefault);
                return (uni ? Llvm.I16 : Llvm.I8, ParamKind.Char, default, false, 0, 0, uni);
            }
            case { SpecialType: SpecialType.System_String }:
            {
                var enc = StringEncodingFor(marshalAs, defaultCharSet);
                return (Llvm.Ptr, ParamKind.String, default, false, 0, enc, enc == StringUtf16);
            }
            case INamedTypeSymbol { TypeKind: TypeKind.Class } sh when IsSafeHandle(sh):
                return (Types.NativeInt, ParamKind.SafeHandle, default, false, 0, 0, false);
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate } d when CanMarshalDelegate(d):
                return (Llvm.Ptr, ParamKind.Delegate, default, false, 0, 0, false);
            case INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsPrimitiveLike(s):
            {
                if (!IsBlittable(s)) throw CompileError.Unsupported($"P/Invoke return of non-blittable struct '{s}'", method);
                if (IsByteOffsetStruct(s)) throw CompileError.Unsupported($"P/Invoke return of struct '{s}' with an overlapping or packed layout", method);
                var llvmType = Types.Value(s);
                return ClassifyStruct(llvmType, method) is { } eightbytes
                    ? (CoercedStruct(eightbytes), ParamKind.Struct, llvmType, false, 0, 0, false)
                    : (Llvm.Void, ParamKind.StructByVal, llvmType, true, 0, 0, false);
            }
            default:
                if (type.IsReferenceType) throw CompileError.Unsupported($"P/Invoke return of reference type '{method.ReturnType}'", method);
                return (Types.Value(type), ParamKind.Direct, default, false, 0, 0, false);
        }
    }

    private static bool IsPrimitiveLike(INamedTypeSymbol type) =>
        type.SpecialType is not (SpecialType.None or SpecialType.System_Decimal) || type.TypeKind == TypeKind.Enum;

    // ---- lazy P/Invoke binding and NativeLibrary.SetDllImportResolver ----------------------------------

    private LLVMValueRef _pinvokeResolveFn;
    private LLVMTypeRef _pinvokeResolveFnType;
    private LoweredFunction? _pinvokeManagedResolve;

    private LoweredFunction PInvokeResolveFunction()
    {
        if (!_pinvokeResolveFn.IsNull) return new LoweredFunction(_pinvokeResolveFn, _pinvokeResolveFnType);
        _pinvokeResolveFnType = Llvm.FunctionType(Llvm.Ptr, [Llvm.Ptr, Llvm.Ptr, Llvm.Ptr]);
        _pinvokeResolveFn = Module.AddFunction("csharpc.pinvoke.resolve", _pinvokeResolveFnType);
        Native.LLVMSetLinkage(_pinvokeResolveFn, LLVMLinkage.Internal);
        return new LoweredFunction(_pinvokeResolveFn, _pinvokeResolveFnType);
    }

    private IMethodSymbol? CoreLibNativeLibraryMethod(string name) =>
        Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".NativeLibraryImpl")?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault();

    internal bool EmitPInvokeResolver()
    {
        if (_pinvokeResolveFn.IsNull || _pinvokeManagedResolve is not null) return false;
        if (CoreLibNativeLibraryMethod("SetDllImportResolver") is not { } set || !_functions.ContainsKey(set)) return false;
        _pinvokeManagedResolve = GetFunction(CoreLibNativeLibraryMethod("ResolveImport")!);
        return true;
    }

    private void FinishPInvokeResolver()
    {
        if (_pinvokeResolveFn.IsNull) return;
        var resolve = new LoweredFunction(_pinvokeResolveFn, _pinvokeResolveFnType);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(resolve.Fn, "entry"));
        LLVMValueRef[] parameters = [Native.LLVMGetParam(resolve.Fn, 0), Native.LLVMGetParam(resolve.Fn, 1), Native.LLVMGetParam(resolve.Fn, 2)];
        var target = _pinvokeManagedResolve ?? Runtime("csrt_pinvoke_resolve", Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        b.Ret(b.Call(target.Type, target.Fn, _pinvokeManagedResolve is null ? parameters[..2] : parameters));
    }

    private bool IsByteOffsetStruct(INamedTypeSymbol s) =>
        IsUserType(s) && (GetStructLayout(s).ByteOffset is not null
            || InstanceFields(s).Any(f => f.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } inner && !IsPrimitiveLike(inner) && IsByteOffsetStruct(inner)));

    private static bool IsStringBuilder(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "StringBuilder", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        || (type is INamedTypeSymbol { Name: "StringBuilder" } sb
            && sb.ContainingNamespace.ToDisplayString() == Frontend.UpstreamSlice.Prefix + ".System.Text");

    private static bool IsSafeHandle(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            if (t is { Name: "SafeHandle", ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }
                or { Name: "SafeHandleImpl", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } })
                return true;
        return false;
    }

    internal LoweredFunction SafeHandleMarshallingFn(string name) =>
        GetFunction(Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".SafeHandleMarshalling")!.GetMembers(name).OfType<IMethodSymbol>().Single());

    internal LoweredFunction CoreLibHelperMethod(string className, string methodName) =>
        GetFunction(Compilation.GetTypeByMetadataName(CoreLib.Namespace + "." + className)!.GetMembers(methodName).OfType<IMethodSymbol>().Single());

    internal LLVMValueRef ResolvePInvokeTarget(IMethodSymbol method, string library, string entry, bool direct, bool hasSwiftThunk, LLVMValueRef directNative,
        LLVMTypeRef nativeType, IrBuilder b, LLVMValueRef fn, int pinvokeId)
    {
        if (direct && !hasSwiftThunk && Native.LLVMGetLinkage(directNative) == (LLVMLinkage)12)
        {
            var missing = b.AppendBlock(fn, "missing");
            var present = b.AppendBlock(fn, "present");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, directNative, LlvmContext.Null(Llvm.Ptr)), missing, present);
            b.PositionAtEnd(missing);
            var thrower = Runtime("csrt_pinvoke_missing_entry", Llvm.Void, Llvm.Ptr, Llvm.Ptr);
            b.Call(thrower.Type, thrower.Fn, [CString(library), CString(entry)]);
            b.Unreachable();
            b.PositionAtEnd(present);
            return directNative;
        }
        if (direct) return directNative;
        var cache = Module.AddGlobal($"__pinvoke_cache{pinvokeId}", Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
        var ptrAlign = (uint)Types.PointerSize;
        Native.LLVMSetAlignment(cache, ptrAlign);
        var cached = b.Load(Llvm.Ptr, cache, "fnptr");
        Native.LLVMSetOrdering(cached, LLVMAtomicOrdering.Acquire);
        Native.LLVMSetAlignment(cached, ptrAlign);
        var entryEnd = b.InsertBlock;
        var resolve = b.AppendBlock(fn, "resolve");
        var call = b.AppendBlock(fn, "call");
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, cached, LlvmContext.Null(Llvm.Ptr)), resolve, call);
        b.PositionAtEnd(resolve);
        var resolver = PInvokeResolveFunction();
        var declaringAssembly = AssemblyOf(method.ContainingType);
        var resolved = b.Call(resolver.Type, resolver.Fn,
            [CString(library), CString(entry), declaringAssembly is null ? LlvmContext.Null(Llvm.Ptr) : CString(declaringAssembly)]);
        var store = b.Store(resolved, cache);
        Native.LLVMSetOrdering(store, LLVMAtomicOrdering.Release);
        Native.LLVMSetAlignment(store, ptrAlign);
        var resolveEnd = b.InsertBlock;
        b.Br(call);
        b.PositionAtEnd(call);
        var phi = b.Phi(Llvm.Ptr, "fn");
        IrBuilder.AddIncoming(phi, cached, entryEnd);
        IrBuilder.AddIncoming(phi, resolved, resolveEnd);
        return phi;
    }

    private bool IsBlittable(ITypeSymbol type) => type switch
    {
        IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
        { SpecialType: SpecialType.System_Boolean or SpecialType.System_Char } => false,
        { SpecialType: SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Struct } s when IsUserType(s) => ReadStructLayoutFacts(s) is { Kind: not 3, Pack: >= 0, Size: >= 0 } &&
            s.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst).All(f => IsBlittable(CoreLib.Map(f.Type))),
        INamedTypeSymbol { Name: "Guid", TypeKind: TypeKind.Struct, ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } s
            when CoreLib.TryMap(s) is { TypeKind: TypeKind.Struct } shadow && IsUserType(shadow) => IsBlittable(shadow),
        INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsUserType(s) && CoreLib.TryMap(s) is { TypeKind: TypeKind.Struct } served
            && served.ContainingNamespace.ToDisplayString().StartsWith(Frontend.UpstreamSlice.Prefix, StringComparison.Ordinal) && IsUserType(served) => IsBlittable(served),
        _ => false,
    };

    private LLVMTypeRef[]? ClassifyStruct(LLVMTypeRef type, ISymbol at) =>
        Types.Target.IsWindows && Types.Target.IsX86_64 ? ClassifyWin64(type)
        : Types.Target.IsX86_64 ? ClassifySysV(type)
        : Types.Target.IsAArch64 ? ClassifyAapcs64(type)
        : Types.Target.IsWasm ? ClassifyWasm(type)
        : throw CompileError.Unsupported($"P/Invoke struct passing on target '{Types.Target.Triple}'", at);

    private LLVMTypeRef[]? ClassifyWasm(LLVMTypeRef type)
    {
        List<(ulong Offset, LLVMTypeRef Type)> scalars = [];
        Flatten(type, 0, scalars);
        return scalars.Count == 1 && Types.Target.SizeOf(scalars[0].Type) == Types.Target.SizeOf(type) ? [scalars[0].Type] : null;
    }

    private LLVMTypeRef[]? ClassifyWin64(LLVMTypeRef type) =>
        Types.Target.SizeOf(type) is var size && size is 1 or 2 or 4 or 8 ? [Llvm.IntType((int)size * 8)] : null;

    private LLVMTypeRef[]? ClassifyAapcs64(LLVMTypeRef type)
    {
        var size = Types.Target.SizeOf(type);
        if (size == 0) return null;
        List<(ulong Offset, LLVMTypeRef Type)> scalars = [];
        Flatten(type, 0, scalars);
        var first = scalars.Count > 0 ? scalars[0].Type : default;
        if (scalars.Count is >= 1 and <= 4 && first.IsFloatingPoint
            && scalars.All(s => s.Type.Kind == first.Kind)
            && size == (ulong)scalars.Count * Types.Target.SizeOf(first))
            return [LlvmContext.Array(first, (ulong)scalars.Count)];
        if (size > 16) return null;
        return [size <= 8 ? Llvm.I64 : LlvmContext.Array(Llvm.I64, 2)];
    }

    private LLVMTypeRef[]? ClassifySysV(LLVMTypeRef type)
    {
        var size = Types.Target.SizeOf(type);
        if (size == 0 || size > 16) return null;
        List<(ulong Offset, LLVMTypeRef Type)> scalars = [];
        Flatten(type, 0, scalars);
        var count = (int)((size + 7) / 8);
        var result = new LLVMTypeRef[count];
        for (var i = 0; i < count; i++)
        {
            var lo = (ulong)i * 8;
            var inside = scalars.Where(s => s.Offset >= lo && s.Offset < lo + 8).ToList();
            var sse = inside.Count > 0 && inside.All(s => s.Type.IsFloatingPoint);
            if (sse)
            {
                var doubles = inside.Any(s => s.Type.Kind == LLVMTypeKind.Double);
                result[i] = doubles ? Llvm.F64 : inside.Count >= 2 ? Native.LLVMVectorType(Llvm.F32, 2) : Llvm.F32;
            }
            else
            {
                var bytes = Math.Min(8UL, size - lo);
                result[i] = Llvm.IntType((int)bytes * 8);
            }
        }
        return result;
    }

    private void Flatten(LLVMTypeRef type, ulong offset, List<(ulong, LLVMTypeRef)> scalars)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Struct:
                for (uint i = 0; i < Native.LLVMCountStructElementTypes(type); i++)
                    Flatten(Native.LLVMStructGetTypeAtIndex(type, i), offset + Native.LLVMOffsetOfElement(Types.Target.DataLayout, type, i), scalars);
                break;
            case LLVMTypeKind.Array:
            {
                var element = Native.LLVMGetElementType(type);
                var elementSize = Types.Target.SizeOf(element);
                for (ulong i = 0; i < Native.LLVMGetArrayLength2(type); i++) Flatten(element, offset + i * elementSize, scalars);
                break;
            }
            default:
                scalars.Add((offset, type));
                break;
        }
    }

    internal LLVMTypeRef CoercedStruct(LLVMTypeRef[] eightbytes) =>
        eightbytes.Length == 1 ? Llvm.Struct(eightbytes[0]) : Llvm.Struct(eightbytes);

    internal LLVMTypeRef LargerOf(LLVMTypeRef a, LLVMTypeRef b) =>
        Types.Target.SizeOf(a) >= Types.Target.SizeOf(b) ? a : b;
}

public sealed partial class FunctionCodeGen
{
    internal void EmitPInvokeBody(
        ModuleCodeGen m,
        IMethodSymbol method,
        DllImportData data,
        List<ModuleCodeGen.NativeParam> parameters,
        (LLVMTypeRef Native, ModuleCodeGen.ParamKind Kind, LLVMTypeRef Struct, bool Sret, int BoolSize, int StrEncoding, bool Unicode) classifiedReturn,
        LLVMTypeRef nativeType,
        List<(uint Index, LLVMAttributeRef Attribute)> nativeAttributes,
        string library,
        string entry,
        bool direct,
        LoweredFunction? swiftThunk,
        LLVMValueRef directNative,
        bool preserveSig)
    {
        m.ForbidPreinit(method.ContainingType);
        if (m.TriggersClassInitOnEntry(method) && m.ClassInitFor(method.ContainingType) is { } init)
        {
            m.NoteClassInit(init.Type);
            var stateType = L.Struct(L.I32, L.I32, L.Ptr, L.Ptr);
            var state = _b.Load(L.I32, _b.StructGep(stateType, init.State, 0), "cctor.state");
            Native.LLVMSetOrdering(state, LLVMAtomicOrdering.Acquire);
            Native.LLVMSetAlignment(state, 4);
            var run = NewBlock("cctor.run");
            var initialized = NewBlock("cctor.done");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, state, L.ConstInt(L.I32, 2)), initialized, run);
            _b.PositionAtEnd(run);
            var slow = m.ClassInitSlow();
            _b.Call(slow.Type, slow.Fn, [init.State, init.Body, init.Arg, m.ClassInitTypeName(init)]);
            _b.Br(initialized);
            _b.PositionAtEnd(initialized);
        }

        // Validate SafeHandles first (for ByVal and Ref parameters that take existing handles).
        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i].Kind == ModuleCodeGen.ParamKind.SafeHandle && parameters[i].HasIn)
            {
                var check = m.SafeHandleMarshallingFn("Check");
                var val = parameters[i].RefKind != RefKind.None ? _b.Load(L.Ptr, ParamOf((uint)i)) : ParamOf((uint)i);
                _b.Call(check.Type, check.Fn, [val]);
            }
        }

        var (nativeRet, retKind, retStruct, sret, retBoolSize, retStrEncoding, retUnicode) = classifiedReturn;
        List<LLVMValueRef> args = [];
        List<LLVMValueRef> mallocTemps = [];
        List<LLVMValueRef> addRefed = [];
        List<LLVMValueRef> keepAliveSlots = [];
        List<Action> cleanupNonArray = [];
        List<Action> cleanupSizeParamArrays = [];

        LLVMValueRef sretSlot = default;
        if (preserveSig && sret)
        {
            sretSlot = _allocas.Alloca(retStruct, "sret");
            args.Add(sretSlot);
        }

        LLVMValueRef[] nativeParamValueForIndex = new LLVMValueRef[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var value = ParamOf((uint)i);
            if (p.RefKind != RefKind.None)
            {
                switch (p.Kind)
                {
                    case ModuleCodeGen.ParamKind.ByRef:
                        nativeParamValueForIndex[i] = value;
                        args.Add(value);
                        break;
                    case ModuleCodeGen.ParamKind.Bool:
                    {
                        var nt = L.IntTypeOf(p.BoolSize * 8);
                        var slot = _allocas.Alloca(nt, "pbool");
                        nativeParamValueForIndex[i] = slot;
                        if (p.HasIn)
                        {
                            var flag = _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.I8, value), L.ConstInt(L.I8, 0));
                            _b.Store(_b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, flag, nt), slot);
                        }
                        else _b.Store(LlvmContext.Null(nt), slot);
                        args.Add(slot);
                        if (p.HasOut) cleanupNonArray.Add(() =>
                        {
                            var b = _b.ICmp(LLVMIntPredicate.NE, _b.Load(nt, slot), L.ConstInt(nt, 0));
                            _b.Store(_b.Cast(LLVMOpcode.ZExt, b, L.I8), value);
                        });
                        break;
                    }
                    case ModuleCodeGen.ParamKind.Char:
                    {
                        var nt = p.Unicode ? L.I16 : L.I8;
                        var slot = _allocas.Alloca(nt, "pchar");
                        nativeParamValueForIndex[i] = slot;
                        if (p.HasIn)
                        {
                            var ch = _b.Load(L.I16, value);
                            _b.Store(p.Unicode ? ch : _b.Cast(LLVMOpcode.Trunc, ch, L.I8), slot);
                        }
                        else _b.Store(LlvmContext.Null(nt), slot);
                        args.Add(slot);
                        if (p.HasOut) cleanupNonArray.Add(() =>
                        {
                            var rch = _b.Load(nt, slot);
                            _b.Store(p.Unicode ? rch : _b.Cast(LLVMOpcode.ZExt, rch, L.I16), value);
                        });
                        break;
                    }
                    case ModuleCodeGen.ParamKind.String:
                    {
                        var slot = _allocas.Alloca(L.Ptr, "pstr");
                        nativeParamValueForIndex[i] = slot;
                        LLVMValueRef orig = default;
                        if (p.HasIn)
                        {
                            orig = CallRuntime("csrt_pinvoke_string_to_cotask", L.Ptr, [L.Ptr, L.I32],
                                _b.Load(L.Ptr, value), L.ConstInt(L.I32, p.StringEncoding));
                            _b.Store(orig, slot);
                        }
                        else _b.Store(LlvmContext.Null(L.Ptr), slot);
                        args.Add(slot);
                        cleanupNonArray.Add(() =>
                        {
                            var cur = _b.Load(L.Ptr, slot);
                            if (p.HasOut)
                            {
                                var ms = CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1],
                                    cur, L.ConstInt(L.I32, p.StringEncoding), L.True);
                                _b.Store(ms, value);
                            }
                            else if (orig.Handle != 0)
                            {
                                var freeB = NewBlock("pstr.free");
                                var doneB = NewBlock("pstr.done");
                                _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, cur, orig), freeB, doneB);
                                _b.PositionAtEnd(freeB);
                                CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], orig);
                                _b.Br(doneB);
                                _b.PositionAtEnd(doneB);
                            }
                        });
                        break;
                    }
                    case ModuleCodeGen.ParamKind.SafeHandle:
                    {
                        var shType = (INamedTypeSymbol)p.Type;
                        var slot = _allocas.Alloca(T.NativeInt, "psh");
                        nativeParamValueForIndex[i] = slot;
                        LLVMValueRef origHandle = default;
                        if (p.HasIn)
                        {
                            var curObj = _b.Load(L.Ptr, value);
                            var addRef = m.SafeHandleMarshallingFn("AddRef");
                            origHandle = _b.Call(addRef.Type, addRef.Fn, [curObj]);
                            addRefed.Add(curObj);
                            _b.Store(origHandle, slot);
                        }
                        else _b.Store(L.ConstInt(T.NativeInt, 0), slot);
                        args.Add(slot);
                        if (p.HasOut) cleanupNonArray.Add(() =>
                        {
                            var finalHnd = _b.Load(T.NativeInt, slot);
                            if (origHandle.Handle != 0)
                            {
                                var changed = NewBlock("sh.changed");
                                var same = NewBlock("sh.same");
                                _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, finalHnd, origHandle), changed, same);
                                _b.PositionAtEnd(changed);
                                _b.Store(CreateSafeHandleWrapper(m, shType, finalHnd, method), value);
                                _b.Br(same);
                                _b.PositionAtEnd(same);
                            }
                            else
                            {
                                _b.Store(CreateSafeHandleWrapper(m, shType, finalHnd, method), value);
                            }
                        });
                        break;
                    }
                    case ModuleCodeGen.ParamKind.Delegate:
                    {
                        var dType = (INamedTypeSymbol)p.Type;
                        var slot = _allocas.Alloca(L.Ptr, "pdel");
                        nativeParamValueForIndex[i] = slot;
                        if (p.HasIn)
                        {
                            var getPtr = m.CoreLibHelperMethod("DelegateThunks", "GetPointerOrNull");
                            var tbl = _b.Cast(LLVMOpcode.PtrToInt, m.ReverseThunkTable(dType, null!), T.NativeInt);
                            var fnPtr = _b.Cast(LLVMOpcode.IntToPtr, _b.Call(getPtr.Type, getPtr.Fn, [_b.Load(L.Ptr, value), tbl]), L.Ptr);
                            _b.Store(fnPtr, slot);
                        }
                        else _b.Store(LlvmContext.Null(L.Ptr), slot);
                        args.Add(slot);
                        if (p.HasOut) cleanupNonArray.Add(() =>
                        {
                            var outPtr = _b.Cast(LLVMOpcode.PtrToInt, _b.Load(L.Ptr, slot), T.NativeInt);
                            var fromPtr = m.DelegateThunksMethod("FromPointerOrNull", dType);
                            _b.Store(DirectCall(fromPtr, [outPtr]), value);
                        });
                        break;
                    }
                    case ModuleCodeGen.ParamKind.StructRef:
                    {
                        var nl = p.Layout!;
                        var fns = m.GetStructMarshalFns(nl);
                        var bufType = LlvmContext.Array(L.I8, (uint)Math.Max(1, nl.Size));
                        var nativeBuf = _allocas.Alloca(bufType, "psref");
                        Native.LLVMSetAlignment(nativeBuf, (uint)Math.Max(nl.Align, (int)T.PointerSize));
                        nativeParamValueForIndex[i] = nativeBuf;
                        LLVMValueRef origStrings = LlvmContext.Null(L.Ptr);
                        if (nl.StringSlotCount > 0)
                        {
                            origStrings = _allocas.Alloca(LlvmContext.Array(L.Ptr, (uint)nl.StringSlotCount), "origs");
                            MemSet(origStrings, L.ConstInt(L.I64, (long)nl.StringSlotCount * (long)T.PointerSize));
                        }
                        if (p.HasIn)
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.ToNative, [value, nativeBuf, origStrings, L.ConstInt(L.I8, 1)]);
                        else
                            MemSet(nativeBuf, L.ConstInt(L.I64, nl.Size));
                        args.Add(nativeBuf);
                        if (p.HasOut)
                            cleanupNonArray.Add(() =>
                                _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.FromNative, [nativeBuf, value, origStrings, L.ConstInt(L.I8, 1)]));
                        else if (!fns.Destroy.IsNull)
                            cleanupNonArray.Add(() =>
                                _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr]), fns.Destroy, [nativeBuf, origStrings]));
                        break;
                    }
                    case ModuleCodeGen.ParamKind.Array:
                    {
                        var slot = _allocas.Alloca(L.Ptr, "parr");
                        var origSlot = _allocas.Alloca(L.Ptr, "parr.orig");
                        nativeParamValueForIndex[i] = slot;
                        _b.Store(LlvmContext.Null(L.Ptr), slot);
                        _b.Store(LlvmContext.Null(L.Ptr), origSlot);
                        var elemType = S(((IArrayTypeSymbol)p.Type).ElementType);
                        var elemSize = T.Target.SizeOf(T.Storage(elemType));
                        if (p.HasIn)
                        {
                            var inArr = _b.Load(L.Ptr, value);
                            var nn = NewBlock("parrin.nn");
                            var dn = NewBlock("parrin.dn");
                            _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, inArr, LlvmContext.Null(L.Ptr)), nn, dn);
                            _b.PositionAtEnd(nn);
                            var len = _b.Load(L.I64, _b.StructGep(T.ArrayHeader(L.I8), inArr, 1));
                            var copyBytes = CheckedByteCount(len, elemSize);
                            var allocBytes = _b.Select(_b.ICmp(LLVMIntPredicate.SGT, copyBytes, L.ConstInt(L.I64, 0)), copyBytes, L.ConstInt(L.I64, 1));
                            // Allocate with CoTaskMemAlloc on Windows (malloc on Unix) to match .NET's
                            // ref/out array ownership contract and csrt_pinvoke_free_cotask.
                            var nBuf = CallRuntime("csrt_pinvoke_alloc_cotask", L.Ptr, [L.I64], allocBytes);
                            MemMove(nBuf, ArrayElementAddress(inArr, elemType, L.ConstInt(L.I64, 0)), copyBytes, noReferences: true);
                            _b.Store(nBuf, slot);
                            _b.Store(nBuf, origSlot);
                            _b.Br(dn);
                            _b.PositionAtEnd(dn);
                        }
                        args.Add(slot);
                        if (p.HasOut)
                        {
                            cleanupSizeParamArrays.Add(() =>
                            {
                                var nData = _b.Load(L.Ptr, slot);
                                var nn = NewBlock("parrout.nn");
                                var isN = NewBlock("parrout.null");
                                var dn = NewBlock("parrout.dn");
                                _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, nData, LlvmContext.Null(L.Ptr)), nn, isN);
                                _b.PositionAtEnd(isN);
                                _b.Store(LlvmContext.Null(L.Ptr), value);
                                _b.Br(dn);
                                _b.PositionAtEnd(nn);
                                LLVMValueRef count;
                                if (p.MarshalSpec?.SizeParamIndex is { } spi && spi >= 0 && spi < parameters.Count)
                                {
                                    var sp = parameters[spi];
                                    LLVMValueRef rawCnt = sp.RefKind != RefKind.None
                                        ? _b.Load(T.Storage(sp.Type), ParamOf((uint)spi))
                                        : ParamOf((uint)spi);
                                    if (sp.Type.SpecialType == SpecialType.System_Boolean) rawCnt = _b.ICmp(LLVMIntPredicate.NE, rawCnt, L.ConstInt(rawCnt.Type, 0));
                                    count = ConvertIntegralToI64(rawCnt, sp.Type);
                                }
                                else count = L.ConstInt(L.I64, p.MarshalSpec?.SizeConst ?? 1);
                                count = _b.Select(_b.ICmp(LLVMIntPredicate.SGT, count, L.ConstInt(L.I64, 0)), count, L.ConstInt(L.I64, 0));
                                var outArr = NewArray(elemType, count);
                                MemMove(ArrayElementAddress(outArr, elemType, L.ConstInt(L.I64, 0)), nData,
                                    CheckedByteCount(count, elemSize), noReferences: true);
                                CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], nData);
                                _b.Store(outArr, value);
                                _b.Br(dn);
                                _b.PositionAtEnd(dn);
                            });
                        }
                        else if (p.HasIn)
                        {
                            cleanupNonArray.Add(() =>
                            {
                                var orig = _b.Load(L.Ptr, origSlot);
                                var cur = _b.Load(L.Ptr, slot);
                                var freeB = NewBlock("parrin.free");
                                var doneB = NewBlock("parrin.done");
                                var shouldFree = _b.BinOp(LLVMOpcode.And,
                                    _b.ICmp(LLVMIntPredicate.NE, orig, LlvmContext.Null(L.Ptr)),
                                    _b.ICmp(LLVMIntPredicate.EQ, cur, orig));
                                _b.CondBr(shouldFree, freeB, doneB);
                                _b.PositionAtEnd(freeB);
                                CallRuntime("csrt_pinvoke_free_cotask", L.Void, [L.Ptr], orig);
                                _b.Br(doneB);
                                _b.PositionAtEnd(doneB);
                            });
                        }
                        break;
                    }
                }
                continue;
            }

            switch (p.Kind)
            {
                case ModuleCodeGen.ParamKind.Direct:
                    nativeParamValueForIndex[i] = value;
                    args.Add(value);
                    break;
                case ModuleCodeGen.ParamKind.Bool:
                    args.Add(_b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, p.NativeTypes[0]));
                    break;
                case ModuleCodeGen.ParamKind.Char:
                    args.Add(p.Unicode ? value : _b.Cast(LLVMOpcode.Trunc, value, L.I8));
                    break;
                case ModuleCodeGen.ParamKind.String:
                {
                    var ns = CallRuntime("csrt_pinvoke_string_to_native", L.Ptr, [L.Ptr, L.I32], value, L.ConstInt(L.I32, p.StringEncoding));
                    mallocTemps.Add(ns);
                    args.Add(ns);
                    break;
                }
                case ModuleCodeGen.ParamKind.StringBuilder:
                {
                    var sbToNative = m.CoreLibHelperMethod("StringBuilderMarshalling", "ToNative");
                    var buf = _b.Call(sbToNative.Type, sbToNative.Fn, [value, L.ConstInt(L.I32, p.StringEncoding), L.ConstInt(L.I8, p.HasIn ? 1 : 0)]);
                    args.Add(buf);
                    if (p.HasOut) cleanupNonArray.Add(() =>
                    {
                        var fromNative = m.CoreLibHelperMethod("StringBuilderMarshalling", "FromNative");
                        _b.Call(fromNative.Type, fromNative.Fn, [value, buf, L.ConstInt(L.I32, p.StringEncoding)]);
                    });
                    else cleanupNonArray.Add(() =>
                    {
                        var sbFree = m.CoreLibHelperMethod("StringBuilderMarshalling", "Free");
                        _b.Call(sbFree.Type, sbFree.Fn, [buf]);
                    });
                    break;
                }
                case ModuleCodeGen.ParamKind.SafeHandle:
                {
                    var addRef = m.SafeHandleMarshallingFn("AddRef");
                    args.Add(_b.Call(addRef.Type, addRef.Fn, [value]));
                    addRefed.Add(value);
                    break;
                }
                case ModuleCodeGen.ParamKind.HandleRef:
                {
                    var slot = _allocas.Alloca(L.Ptr, "hr.keepalive");
                    var wrapper = _b.ExtractValue(value, 0);
                    Native.LLVMSetVolatile(_b.Store(wrapper, slot), 1);
                    keepAliveSlots.Add(slot);
                    args.Add(_b.ExtractValue(value, 1));
                    break;
                }
                case ModuleCodeGen.ParamKind.Delegate:
                {
                    var getPtr = m.CoreLibHelperMethod("DelegateThunks", "GetPointerOrNull");
                    var tbl = _b.Cast(LLVMOpcode.PtrToInt, m.ReverseThunkTable((INamedTypeSymbol)p.Type, null!), T.NativeInt);
                    args.Add(_b.Cast(LLVMOpcode.IntToPtr, _b.Call(getPtr.Type, getPtr.Fn, [value, tbl]), L.Ptr));
                    break;
                }
                case ModuleCodeGen.ParamKind.UntypedDelegate:
                {
                    var getPtr = m.CoreLibHelperMethod("DelegateThunks", "GetPointerOrNullUntyped");
                    args.Add(_b.Cast(LLVMOpcode.IntToPtr, _b.Call(getPtr.Type, getPtr.Fn, [value]), L.Ptr));
                    break;
                }
                case ModuleCodeGen.ParamKind.Array:
                {
                    var element = ((IArrayTypeSymbol)p.Type).ElementType;
                    var data0 = ArrayElementAddress(value, element, L.ConstInt(L.I64, 0));
                    args.Add(_b.Select(_b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(L.Ptr)), LlvmContext.Null(L.Ptr), data0));
                    break;
                }
                case ModuleCodeGen.ParamKind.AnsiCharArray:
                {
                    var buf = CallRuntime("csrt_pinvoke_char_array_to_ansi", L.Ptr, [L.Ptr, L.I1], value, L.ConstInt(L.I1, p.HasIn ? 1 : 0));
                    args.Add(buf);
                    if (p.HasOut) cleanupNonArray.Add(() => CallRuntime("csrt_pinvoke_char_array_from_ansi", L.Void, [L.Ptr, L.Ptr], buf, value));
                    cleanupNonArray.Add(() => CallRuntime("csrt_pinvoke_free", L.Void, [L.Ptr], buf));
                    break;
                }
                case ModuleCodeGen.ParamKind.StringArray:
                {
                    var origSlot = _allocas.Alloca(L.Ptr, "sa.orig");
                    var toN = m.CoreLibHelperMethod("StringArrayMarshalling", "ToNative");
                    var nArr = _b.Call(toN.Type, toN.Fn, [value, L.ConstInt(L.I32, p.StringEncoding), L.ConstInt(L.I8, p.HasIn ? 1 : 0), origSlot]);
                    args.Add(nArr);
                    cleanupNonArray.Add(() =>
                    {
                        var fromN = m.CoreLibHelperMethod("StringArrayMarshalling", "FromNative");
                        _b.Call(fromN.Type, fromN.Fn, [value, nArr, _b.Load(L.Ptr, origSlot), L.ConstInt(L.I32, p.StringEncoding), L.ConstInt(L.I8, p.HasOut ? 1 : 0)]);
                    });
                    break;
                }
                case ModuleCodeGen.ParamKind.StructArray:
                {
                    var nl = p.Layout!;
                    var fns = m.GetStructMarshalFns(nl);
                    var elemType = S(((IArrayTypeSymbol)p.Type).ElementType);
                    var nArrSlot = _allocas.Alloca(L.Ptr, "starr.nat");
                    var origSlot = _allocas.Alloca(L.Ptr, "starr.orig");
                    _b.Store(LlvmContext.Null(L.Ptr), nArrSlot);
                    _b.Store(LlvmContext.Null(L.Ptr), origSlot);
                    var nn = NewBlock("starr.nn");
                    var dn = NewBlock("starr.dn");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), nn, dn);
                    _b.PositionAtEnd(nn);
                    var len = _b.Load(L.I64, _b.StructGep(T.ArrayHeader(L.I8), value, 1));
                    var bufBytes = CheckedByteCount(len, (ulong)nl.Size);
                    LLVMValueRef origCount = default;
                    if (nl.StringSlotCount > 0)
                    {
                        origCount = CheckedByteCount(len, (ulong)nl.StringSlotCount);
                        FailIf(_b.ICmp(LLVMIntPredicate.UGT, origCount, L.ConstInt(L.I64, long.MaxValue / (long)T.PointerSize)), "csrt_throw_overflow");
                    }
                    var allocFn = m.CoreLibHelperMethod("Libc", "Alloc");
                    var nBuf = _b.Call(allocFn.Type, allocFn.Fn, [_b.Select(_b.ICmp(LLVMIntPredicate.SGT, bufBytes, L.ConstInt(L.I64, 0)), bufBytes, L.ConstInt(L.I64, 1))]);
                    _b.Store(nBuf, nArrSlot);
                    LLVMValueRef origBase = LlvmContext.Null(L.Ptr);
                    if (nl.StringSlotCount > 0)
                    {
                        var origBytes = CheckedByteCount(origCount, T.PointerSize);
                        origBase = _b.Call(allocFn.Type, allocFn.Fn, [_b.Select(_b.ICmp(LLVMIntPredicate.SGT, origBytes, L.ConstInt(L.I64, 0)), origBytes, L.ConstInt(L.I64, 1))]);
                        MemSet(origBase, origBytes);
                        _b.Store(origBase, origSlot);
                    }
                    if (p.HasIn)
                    {
                        EmitCountedLoop(len, idx =>
                        {
                            var mElem = ArrayElementAddress(value, elemType, idx);
                            var nElem = _b.Gep(L.I8, nBuf, [_b.BinOp(LLVMOpcode.Mul, idx, L.ConstInt(L.I64, nl.Size))]);
                            var oElem = nl.StringSlotCount == 0 ? LlvmContext.Null(L.Ptr)
                                : _b.InBoundsGep(L.Ptr, origBase, [_b.BinOp(LLVMOpcode.Mul, idx, L.ConstInt(L.I64, nl.StringSlotCount))]);
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.ToNative, [mElem, nElem, oElem, L.ConstInt(L.I8, 1)]);
                        });
                    }
                    else MemSet(nBuf, bufBytes);
                    _b.Br(dn);
                    _b.PositionAtEnd(dn);
                    var nArr = _b.Load(L.Ptr, nArrSlot);
                    args.Add(nArr);
                    cleanupNonArray.Add(() =>
                    {
                        var cNn = NewBlock("starr.cnn");
                        var cDn = NewBlock("starr.cdn");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, nArr, LlvmContext.Null(L.Ptr)), cNn, cDn);
                        _b.PositionAtEnd(cNn);
                        var cLen = _b.Load(L.I64, _b.StructGep(T.ArrayHeader(L.I8), value, 1));
                        var oBase = _b.Load(L.Ptr, origSlot);
                        if (p.HasOut || !fns.Destroy.IsNull)
                        {
                            EmitCountedLoop(cLen, idx =>
                            {
                                var mElem = ArrayElementAddress(value, elemType, idx);
                                var nElem = _b.Gep(L.I8, nArr, [_b.BinOp(LLVMOpcode.Mul, idx, L.ConstInt(L.I64, nl.Size))]);
                                var oElem = nl.StringSlotCount == 0 ? LlvmContext.Null(L.Ptr)
                                    : _b.InBoundsGep(L.Ptr, oBase, [_b.BinOp(LLVMOpcode.Mul, idx, L.ConstInt(L.I64, nl.StringSlotCount))]);
                                if (p.HasOut)
                                    _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.FromNative, [nElem, mElem, oElem, L.ConstInt(L.I8, 1)]);
                                else
                                    _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr]), fns.Destroy, [nElem, oElem]);
                            });
                        }
                        if (nl.StringSlotCount > 0) CallRuntime("csrt_pinvoke_free", L.Void, [L.Ptr], oBase);
                        CallRuntime("csrt_pinvoke_free", L.Void, [L.Ptr], nArr);
                        _b.Br(cDn);
                        _b.PositionAtEnd(cDn);
                    });
                    break;
                }
                case ModuleCodeGen.ParamKind.Struct:
                case ModuleCodeGen.ParamKind.StructByVal:
                {
                    if (p.Layout is null)
                    {
                        if (p.Kind == ModuleCodeGen.ParamKind.Struct)
                        {
                            var coerced = m.CoercedStruct(p.NativeTypes);
                            var slotType = m.LargerOf(p.StructType, coerced);
                            var slot = _allocas.Alloca(slotType, "abi");
                            if (T.Target.SizeOf(slotType) > T.Target.SizeOf(p.StructType)) _b.Store(LlvmContext.Null(slotType), slot);
                            _b.Store(value, slot);
                            for (var k = 0; k < p.NativeTypes.Length; k++)
                                args.Add(_b.Load(p.NativeTypes[k], _b.StructGep(coerced, slot, (uint)k)));
                        }
                        else
                        {
                            var slot = _allocas.Alloca(p.StructType, "byval");
                            _b.Store(value, slot);
                            args.Add(slot);
                        }
                    }
                    else
                    {
                        var nl = p.Layout;
                        var fns = m.GetStructMarshalFns(nl);
                        var mSlot = Spill(value);
                        if (p.Kind == ModuleCodeGen.ParamKind.Struct)
                        {
                            var coerced = m.CoercedStruct(p.NativeTypes);
                            var slotType = m.LargerOf(p.StructType, coerced);
                            var slot = _allocas.Alloca(slotType, "abi");
                            if (T.Target.SizeOf(slotType) > T.Target.SizeOf(p.StructType)) _b.Store(LlvmContext.Null(slotType), slot);
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.ToNative, [mSlot, slot, LlvmContext.Null(L.Ptr), L.ConstInt(L.I8, 1)]);
                            for (var k = 0; k < p.NativeTypes.Length; k++)
                                args.Add(_b.Load(p.NativeTypes[k], _b.StructGep(coerced, slot, (uint)k)));
                            if (!fns.Destroy.IsNull)
                                cleanupNonArray.Add(() => _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr]), fns.Destroy, [slot, LlvmContext.Null(L.Ptr)]));
                        }
                        else
                        {
                            var bufType = LlvmContext.Array(L.I8, (uint)Math.Max(1, nl.Size));
                            var nBuf = _allocas.Alloca(bufType, "byval");
                            Native.LLVMSetAlignment(nBuf, (uint)Math.Max(nl.Align, (int)T.PointerSize));
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.ToNative, [mSlot, nBuf, LlvmContext.Null(L.Ptr), L.ConstInt(L.I8, 1)]);
                            args.Add(nBuf);
                            if (!fns.Destroy.IsNull)
                                cleanupNonArray.Add(() => _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr]), fns.Destroy, [nBuf, LlvmContext.Null(L.Ptr)]));
                        }
                    }
                    break;
                }
                case ModuleCodeGen.ParamKind.ClassPtr:
                {
                    var nl = p.Layout!;
                    var fns = m.GetStructMarshalFns(nl);
                    var nSlot = _allocas.Alloca(L.Ptr, "cls.ptr");
                    var nBuf = _allocas.Alloca(LlvmContext.Array(L.I8, (uint)Math.Max(1, nl.Size)), "cls.buf");
                    Native.LLVMSetAlignment(nBuf, (uint)Math.Max(nl.Align, (int)T.PointerSize));
                    LLVMValueRef origStrings = LlvmContext.Null(L.Ptr);
                    if (nl.StringSlotCount > 0)
                    {
                        origStrings = _allocas.Alloca(LlvmContext.Array(L.Ptr, (uint)nl.StringSlotCount), "cls.orig");
                        MemSet(origStrings, L.ConstInt(L.I64, (long)nl.StringSlotCount * (long)T.PointerSize));
                    }
                    _b.Store(LlvmContext.Null(L.Ptr), nSlot);
                    var nn = NewBlock("cls.nn");
                    var dn = NewBlock("cls.dn");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), nn, dn);
                    _b.PositionAtEnd(nn);
                    _b.Store(nBuf, nSlot);
                    if (p.HasIn)
                        _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.ToNative, [value, nBuf, origStrings, L.ConstInt(L.I8, 1)]);
                    else
                        MemSet(nBuf, L.ConstInt(L.I64, nl.Size));
                    _b.Br(dn);
                    _b.PositionAtEnd(dn);
                    args.Add(_b.Load(L.Ptr, nSlot));
                    cleanupNonArray.Add(() =>
                    {
                        var cNn = NewBlock("cls.cnn");
                        var cDn = NewBlock("cls.cdn");
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, value, LlvmContext.Null(L.Ptr)), cNn, cDn);
                        _b.PositionAtEnd(cNn);
                        if (p.HasOut)
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr, L.Ptr, L.I8]), fns.FromNative, [nBuf, value, origStrings, L.ConstInt(L.I8, 1)]);
                        else if (!fns.Destroy.IsNull)
                            _b.Call(L.FunctionType(L.Void, [L.Ptr, L.Ptr]), fns.Destroy, [nBuf, origStrings]);
                        _b.Br(cDn);
                        _b.PositionAtEnd(cDn);
                    });
                    break;
                }
                case ModuleCodeGen.ParamKind.AsAny:
                {
                    var stateBuf = _allocas.Alloca(LlvmContext.Array(T.NativeInt, 5), "asany");
                    var toNat = m.CoreLibHelperMethod("AsAnyMarshalling", "ToNative");
                    var headPtr = _b.Load(L.Ptr, m.RuntimeMarshalHead());
                    var ptr = _b.Call(toNat.Type, toNat.Fn, [value, L.ConstInt(L.I32, p.StringEncoding), L.ConstInt(L.I8, p.HasIn ? 1 : 0), headPtr, stateBuf]);
                    args.Add(ptr);
                    cleanupNonArray.Add(() =>
                    {
                        var fromNat = m.CoreLibHelperMethod("AsAnyMarshalling", "FromNative");
                        _b.Call(fromNat.Type, fromNat.Fn, [stateBuf, value, L.ConstInt(L.I32, p.StringEncoding), L.ConstInt(L.I8, p.HasOut ? 1 : 0)]);
                    });
                    break;
                }
            }
        }

        LLVMValueRef retvalSlot = default;
        LLVMTypeRef retvalStorage = default;
        if (!preserveSig && !method.ReturnsVoid)
        {
            retvalStorage = retKind switch
            {
                ModuleCodeGen.ParamKind.Bool or ModuleCodeGen.ParamKind.Char or ModuleCodeGen.ParamKind.String
                    or ModuleCodeGen.ParamKind.SafeHandle or ModuleCodeGen.ParamKind.Delegate or ModuleCodeGen.ParamKind.ByRef => nativeRet,
                ModuleCodeGen.ParamKind.Struct or ModuleCodeGen.ParamKind.StructByVal => retStruct,
                _ => T.Value(S(method.ReturnType)),
            };
            retvalSlot = _allocas.Alloca(retvalStorage, "retval");
            _b.Store(LlvmContext.Null(retvalStorage), retvalSlot);
            args.Add(retvalSlot);
        }

        // ---- call ----
        var callee = m.ResolvePInvokeTarget(method, library, entry, direct, swiftThunk is not null, directNative, nativeType, _b, _fn.Fn, m.NextPInvokeId());
        var msgSendKind = Types.Target.IsDarwin ? ModuleCodeGen.ObjcMessageSendKind(library, entry) : -1;
        if (msgSendKind >= 0)
            callee = CallRuntime("csrt_objc_msgsend_select", L.Ptr, [L.I32, L.Ptr], L.ConstInt(L.I32, msgSendKind), callee);
        if (data.SetLastError)
            CallRuntime("csrt_pinvoke_clear_errno", L.Void, []);

        LLVMValueRef result;
        if (swiftThunk is { } thunk)
        {
            result = _b.Call(thunk.Type, thunk.Fn, direct ? [.. args] : [callee, .. args]);
        }
        else
        {
            result = _b.Call(nativeType, callee, [.. args]);
            foreach (var (index, attribute) in nativeAttributes) Native.LLVMAddCallSiteAttribute(result, index, attribute);
        }

        if (data.SetLastError) CallRuntime("csrt_pinvoke_save_errno", L.Void, []);
        foreach (var keepSlot in keepAliveSlots) Native.LLVMSetVolatile(_b.Load(L.Ptr, keepSlot), 1);
        foreach (var temp in mallocTemps) CallRuntime("csrt_pinvoke_free", L.Void, [L.Ptr], temp);
        foreach (var handle in addRefed)
        {
            var rel = m.SafeHandleMarshallingFn("Release");
            _b.Call(rel.Type, rel.Fn, [handle]);
        }
        foreach (var action in cleanupNonArray) action();
        foreach (var action in cleanupSizeParamArrays) action();
        if (msgSendKind >= 0) CallRuntime("csrt_objc_throw_pending", L.Void, []);

        if (!preserveSig)
        {
            var failHr = NewBlock("hr.fail");
            var okHr = NewBlock("hr.ok");
            _b.CondBr(_b.ICmp(LLVMIntPredicate.SLT, result, L.ConstInt(L.I32, 0)), failHr, okHr);
            _b.PositionAtEnd(failHr);
            CallCoreLib("MarshalImpl", "ThrowExceptionForHR", result);
            _b.Unreachable();
            _b.PositionAtEnd(okHr);
            if (method.ReturnsVoid) { _b.RetVoid(); return; }
            result = _b.Load(retvalStorage, retvalSlot);
            sret = false; // retvalSlot already holds final nativeRet / retStruct directly
        }

        switch (retKind)
        {
            case ModuleCodeGen.ParamKind.Direct when method.ReturnsVoid:
                _b.RetVoid();
                break;
            case ModuleCodeGen.ParamKind.Direct or ModuleCodeGen.ParamKind.ByRef:
                _b.Ret(result);
                break;
            case ModuleCodeGen.ParamKind.Bool:
                _b.Ret(_b.ICmp(LLVMIntPredicate.NE, result, L.ConstInt(nativeRet, 0)));
                break;
            case ModuleCodeGen.ParamKind.Char:
                _b.Ret(retUnicode ? result : _b.Cast(LLVMOpcode.ZExt, result, L.I16));
                break;
            case ModuleCodeGen.ParamKind.String:
                _b.Ret(CallRuntime("csrt_pinvoke_string_from_native", L.Ptr, [L.Ptr, L.I32, L.I1], result, L.ConstInt(L.I32, retStrEncoding), L.True));
                break;
            case ModuleCodeGen.ParamKind.SafeHandle:
                _b.Ret(CreateSafeHandleWrapper(m, (INamedTypeSymbol)S(method.ReturnType), result, method));
                break;
            case ModuleCodeGen.ParamKind.Delegate:
            {
                var dType = (INamedTypeSymbol)S(method.ReturnType);
                var fromPtr = m.DelegateThunksMethod("FromPointerOrNull", dType);
                _b.Ret(DirectCall(fromPtr, [_b.Cast(LLVMOpcode.PtrToInt, result, T.NativeInt)]));
                break;
            }
            case ModuleCodeGen.ParamKind.Struct:
            {
                if (!preserveSig) { _b.Ret(result); break; }
                var slot = _allocas.Alloca(m.LargerOf(retStruct, nativeRet), "ret");
                _b.Store(result, slot);
                _b.Ret(_b.Load(retStruct, slot));
                break;
            }
            case ModuleCodeGen.ParamKind.StructByVal:
                _b.Ret(preserveSig ? _b.Load(retStruct, sretSlot) : result);
                break;
            default:
                throw CompileError.Unsupported($"P/Invoke return type '{method.ReturnType}'", method);
        }
    }

    private LLVMValueRef CreateSafeHandleWrapper(ModuleCodeGen m, INamedTypeSymbol shType, LLVMValueRef nativeHandle, IMethodSymbol at)
    {
        var ctor = shType.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty)
            ?? throw CompileError.Unsupported($"P/Invoke SafeHandle type '{shType}' without a parameterless constructor", at);
        var shLayout = m.GetLayout(shType);
        var instance = Allocate(shLayout.MethodTable, L.ConstInt(L.I64, (long)shLayout.InstanceSize));
        DirectCall(ctor, [instance]);
        var setHnd = m.SafeHandleMarshallingFn("SetHandle");
        _b.Call(setHnd.Type, setHnd.Fn, [instance, nativeHandle]);
        return instance;
    }
}
