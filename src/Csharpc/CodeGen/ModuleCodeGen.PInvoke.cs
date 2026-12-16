using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// [DllImport] (and the extern stubs the [LibraryImport] source generator emits): every P/Invoke
/// method becomes an internal function with the method's managed signature that marshals its
/// arguments, calls the native symbol with the platform C ABI (System V x86-64, Microsoft x64 or AAPCS64),
/// captures errno (Windows: the Win32 last error) for SetLastError, and converts the result back.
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

    private static readonly HashSet<string> s_directLinkLibraries =
        ["", "libc", "c", "libc.so", "libc.so.6", "libm", "m", "libm.so", "libm.so.6", "libdl", "libdl.so.2",
         "libpthread", "libpthread.so.0", "__Internal", "csrt"];

    /// <summary>Windows has no libc to load ("libc" is a DllNotFoundException under .NET there too):
    /// user code binds everything but the runtime through LoadLibrary/GetProcAddress. The corelib's own
    /// imports are linked directly: its "libc" functions are the UCRT's, and kernel32's import library
    /// is always linked.</summary>
    private static readonly HashSet<string> s_coreLibDirectLibrariesWindows =
        new(["", "libc", "libm", "kernel32", "kernel32.dll", "ole32", "ole32.dll", "ws2_32", "ws2_32.dll", "bcrypt", "bcrypt.dll"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The Windows framework assemblies whose calls that complete through a routine Windows runs on a thread of its own (GetAddrInfoExW,
    /// DnsQueryEx, NotifyStableUnicastIpAddressTable and its cancel) bind to csharpc's contract, which forwards the routine through the
    /// runtime's I/O completion port (corelib/Net/WindowsCompletionRoutines.cs, runtime/iocp.c).
    /// </summary>
    private static readonly HashSet<string> s_forwardedRoutineAssembliesWindows =
        new(["System.Net.NameResolution", "System.Net.NetworkInformation"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> s_forwardedRoutineLibrariesWindows = new(["ws2_32.dll", "dnsapi.dll", "iphlpapi.dll"], StringComparer.OrdinalIgnoreCase);

    public static bool IsPInvoke(IMethodSymbol method) => method.IsExtern && method.OriginalDefinition.GetDllImportData() is not null;

    private enum ParamKind { Direct, Bool, Char, String, Array, ByRef, Struct, StructByVal, SafeHandle, Delegate }

    /// <summary>
    /// Native string encodings (csrt_pinvoke_string_to/from_native): Ansi is the system ANSI code page
    /// on Windows and UTF-8 elsewhere, as in .NET; LPUTF8Str is UTF-8 everywhere.
    /// </summary>
    internal const int StringAnsi = 0, StringUtf16 = 1, StringUtf8 = 2;

    private sealed record NativeParam(ParamKind Kind, ITypeSymbol Type, LLVMTypeRef[] NativeTypes, bool Unicode = false,
        LLVMTypeRef StructType = default, int BoolSize = 4, int StringEncoding = 0);

    /// <summary>The managed-ABI stub for a P/Invoke method (params as csharpc passes them; no this/env).</summary>
    /// <summary>ObjectiveCMarshal.MessageSendFunction of a libobjc entry point (objc_msgSend and its variants), or -1.</summary>
    private static int ObjcMessageSendKind(string library, string entry) =>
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

    /// <summary>The .NET OpenSSL shim's module name, whose entry points the corelib's C# contract implements on Linux (corelib/Crypto/CryptoNative.cs).</summary>
    internal const string CryptoNativeLibrary = "libSystem.Security.Cryptography.Native.OpenSsl";

    /// <summary>The .NET GSS-API shim's module name, whose entry points the corelib's C# contract implements on Linux (corelib/Net/NetSecurityNative.cs).</summary>
    internal const string NetSecurityNativeLibrary = "libSystem.Net.Security.Native";

    public LoweredFunction PInvokeStub(IMethodSymbol method)
    {
        method = method.OriginalDefinition;
        if (_pinvokeStubs.TryGetValue(method, out var existing)) return existing;
        var data = method.GetDllImportData()!;
        if (method.IsGenericMethod) throw CompileError.Unsupported("generic P/Invoke methods", method);

        // CharSet.Auto is Unicode on Windows and Ansi elsewhere (.NET Core).
        var unicodeDefault = data.CharacterSet == System.Runtime.InteropServices.CharSet.Unicode
            || (data.CharacterSet == System.Runtime.InteropServices.CharSet.Auto && Types.Target.IsWindows);
        var managedParams = method.Parameters.Select(p => p.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(p.Type)).ToArray();
        var managedRet = method.ReturnsVoid ? Llvm.Void : method.RefKind != RefKind.None ? Llvm.Ptr : Types.Value(method.ReturnType);
        var managedType = Llvm.FunctionType(managedRet, managedParams);
        var stub = Module.AddFunction(Mangler.Method(method) + "$pinvoke" + _pinvokeCounter++, managedType);
        Native.LLVMSetLinkage(stub, LLVMLinkage.Internal);
        var lowered = _pinvokeStubs[method] = new LoweredFunction(stub, managedType);

        // ---- native signature ----
        List<NativeParam> parameters;
        (LLVMTypeRef, ParamKind, LLVMTypeRef, bool) classifiedReturn;
        try
        {
            parameters = method.Parameters.Select(p => ClassifyParameter(p, unicodeDefault)).ToList();
            classifiedReturn = ClassifyReturn(method, unicodeDefault);
        }
        catch (CompileError e) when (IsIlMethod(method) && !Il.IsCoreLib(method))
        {
            // A library's P/Invoke csharpc can't marshal (built-in COM objects in Roslyn's Windows PDB writer,
            // which NativeAOT doesn't marshal either): callers still compile; calling it ends the program
            // with the diagnostic, and a program that can reach it gets the CSLLVM0008 warning.
            _ilBoundaries.Add((method, e.Message));
            UnsupportedBody(stub, StubFailureMessage(method, e.Message));
            return lowered;
        }
        var (nativeRet, retKind, retStruct, sret) = classifiedReturn;
        List<LLVMTypeRef> nativeParamTypes = [];
        if (sret) nativeParamTypes.Add(Llvm.Ptr);
        foreach (var p in parameters) nativeParamTypes.AddRange(p.NativeTypes);
        var nativeType = Llvm.FunctionType(sret ? Llvm.Void : nativeRet, [.. nativeParamTypes]);

        var library = data.ModuleName ?? "";
        var entry = data.EntryPointName ?? method.Name;
        // Linux sonames (libm.so.6, ...) don't exist on macOS: .NET fails to load them there, so they
        // go through dlopen and throw DllNotFoundException like .NET instead of binding to libSystem.
        var runtimeSymbol = library is "__Internal" or "csrt";
        var coreLibSystemImport = Types.Target.IsWindows && CoreLib.IsCoreLib(method) && s_coreLibDirectLibrariesWindows.Contains(library);
        // .NET's own shims (libSystem.IO.Compression.Native) are linked statically, as NativeAOT does:
        // strong references, so the linker takes their members from the archives.
        var shim = LinkedShims.Contains(library);
        // libSystem.Native, which CoreLib's file-system IL P/Invokes, is csharpc's C# contract over its libc layer (corelib/IO/SystemNative.cs),
        // not the pack's shim: an internal call, bound by name. Only where the shim isn't linked for another library (Tar, ZipFile), whose
        // archive members would define the same symbols.
        // libSystem.Security.Cryptography.Native.OpenSsl, which the framework's crypto and TLS IL P/Invokes on Linux, is csharpc's C# contract over
        // OpenSSL's libcrypto and libssl (corelib/Crypto/CryptoNative*.cs) the same way, unless the native-TLS mode links the pack's shim.
        // CoreLib's QCalls into the runtime (EventPipe's, which System.Diagnostics.Tracing's IL makes) are the same kind of contract
        // (corelib/UpstreamTracing.cs), on every target.
        // libSystem.Net.Security.Native (Negotiate/Kerberos over GSS-API) likewise, over libgssapi_krb5 (corelib/Net/NetSecurityNative.cs).
        var nativeContract = !shim && ((library == "libSystem.Native" || library == CryptoNativeLibrary || library == NetSecurityNativeLibrary) && !Types.Target.IsWindows
                || library == "QCall")
            && TryRequestNativeContract(library, entry)
            // Kernel32's thread-pool I/O objects, which the Windows CoreLib's overlapped file I/O calls, are csharpc's contract too
            // (corelib/UpstreamThreadPoolIo.cs): their callbacks must run on threads csharpc's runtime knows.
            || coreLibSystemImport && TryRequestNativeContract("kernel32.dll", entry)
            || Types.Target.IsWindows && s_forwardedRoutineLibrariesWindows.Contains(library)
                && s_forwardedRoutineAssembliesWindows.Contains(method.ContainingAssembly?.Name ?? "") && TryRequestNativeContract(library.ToLowerInvariant(), entry);
        // CoreLib's SpanHelpers.memmove and memset are QCalls the runtime answers with the C library's functions of those names (large copies
        // in SpanHelpers.Memmove, which the sliced UnmanagedMemoryStream calls, go through memmove): bound to libc by name, on every target.
        var libcQCall = library == "QCall" && !nativeContract && entry is "memmove" or "memset" && CoreLib.IsCoreLib(method);
        if (library == "QCall" && !nativeContract && !libcQCall)
        {
            // A runtime QCall without a contract: never a dlopen of "QCall" (a DllNotFoundException .NET never throws), but the explicit
            // diagnostic, raised if the call is made (CSLLVM0008 for a program that can reach it).
            var message = $"the runtime entry point '{entry}' is not supported by csharpc yet";
            _ilBoundaries.Add((method, message));
            UnsupportedBody(stub, StubFailureMessage(method, message));
            return lowered;
        }
        var directPInvoke = DirectPInvokes.Count > 0 && (DirectPInvokes.Contains(library) || DirectPInvokes.Contains(library + "!" + entry));
        if ((library == CryptoNativeLibrary || library == NetSecurityNativeLibrary) && !shim && !nativeContract && !directPInvoke && IsIlMethod(method))
        {
            // No shim is linked and the contract lacks this entry point: an explicit diagnostic, never a library search that fails at run time.
            var message = $"'{method}' calls {entry} of {library}, which csharpc's {(library == CryptoNativeLibrary ? "OpenSSL" : "GSS-API")} contract does not provide: not supported by csharpc yet";
            _ilBoundaries.Add((method, message));
            UnsupportedBody(stub, ScrubCanonicalMarkers(message));
            return lowered;
        }
        var direct = shim || directPInvoke || nativeContract || libcQCall || (Types.Target.IsWindows ? runtimeSymbol || coreLibSystemImport
            : s_directLinkLibraries.Contains(library) && !(Types.Target.IsDarwin && library.Contains(".so", StringComparison.Ordinal)));
        // Swift's calling convention (ModuleCodeGen.SwiftCalls.cs): through a thunk with the error register, or an explicit diagnostic.
        LoweredFunction? swiftThunk = null;
        if (IsSwiftCall(method))
        {
            var why = SwiftUnsupported(method, parameters, retKind, sret)
                ?? (direct && !shim && !directPInvoke ? $"a Swift call into '{library}', which is bound by name at link time" : null);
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
        // WASI has no dynamic loading: libc/libm (wasi-libc, linked statically) and the runtime bind
        // directly; any other library fails to load at the call, with .NET's DllNotFoundException.
        var nativeAttributes = NativeAttributes(parameters, retKind, method, sret, retStruct, nativeRet);
        var isStrongDirect = coreLibSystemImport || shim || directPInvoke || nativeContract || libcQCall || Types.Target.IsWasm;
        LLVMValueRef native = default;
        if (direct && swiftThunk is null)
        {
            native = Module.GetFunction(entry);
            if (native.IsNull)
            {
                native = Module.AddFunction(entry, nativeType);
                // Weak: a symbol missing from libc becomes null (EntryPointNotFoundException at the call,
                // like .NET) instead of a link error. Not for the corelib's Windows imports: a COFF weak
                // external of, say, malloc would also capture the C runtime's own references to it (lld
                // then binds them all to the null default instead of the UCRT import).
                // Not on wasm either: wasm-ld doesn't extract archive members (wasi-libc) for weak references,
                // so a weak getenv would stay undefined; a symbol wasi-libc lacks is a link error instead.
                if (!isStrongDirect) Native.LLVMSetLinkage(native, (LLVMLinkage)12 /* LLVMExternalWeakLinkage */);
                foreach (var (index, attribute) in nativeAttributes) Native.LLVMAddAttributeAtIndex(native, index, attribute);
            }
            else if (isStrongDirect && Native.LLVMGetLinkage(native) == (LLVMLinkage)12)
            {
                // Upgrade a prior weak declaration to a strong external reference so archive extraction
                // pulls the symbol in and this strong caller skips the weak null check.
                Native.LLVMSetLinkage(native, LLVMLinkage.External);
            }
        }

        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(stub, "entry"));
        // A P/Invoke is a static method of its type: a precise static constructor runs before the call, as
        // in .NET (Llvm.Native registers its DllImport resolver there).
        if (TriggersClassInitOnEntry(method) && ClassInitFor(method.ContainingType) is { } init)
        {
            NoteClassInit(init.Type);
            var stateType = Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.Ptr);
            var state = b.Load(Llvm.I32, b.StructGep(stateType, init.State, 0), "cctor.state");
            Native.LLVMSetOrdering(state, LLVMAtomicOrdering.Acquire);
            Native.LLVMSetAlignment(state, 4);
            var run = b.AppendBlock(stub, "cctor.run");
            var initialized = b.AppendBlock(stub, "cctor.done");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, state, Llvm.ConstInt(Llvm.I32, 2)), initialized, run);
            b.PositionAtEnd(run);
            var slow = ClassInitSlow();
            b.Call(slow.Type, slow.Fn, [init.State, init.Body, init.Arg, init.TypeName]);
            b.Br(initialized);
            b.PositionAtEnd(initialized);
        }

        // ---- marshal arguments ----
        // SafeHandles first, in parameter order, before anything is allocated or add-ref'ed: a null or closed handle throws
        // .NET's exception (ArgumentNullException "pHandle", ObjectDisposedException) and nothing needs undoing.
        for (var i = 0; i < parameters.Count; i++)
            if (parameters[i].Kind == ParamKind.SafeHandle)
            {
                var check = SafeHandleMarshalling("Check");
                b.Call(check.Type, check.Fn, [stub.Param((uint)i)]);
            }
        List<LLVMValueRef> args = [];
        List<LLVMValueRef> temps = [];
        List<LLVMValueRef> addRefed = [];
        LLVMValueRef sretSlot = default;
        if (sret)
        {
            sretSlot = b.Alloca(retStruct, "sret");
            args.Add(sretSlot);
        }
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var value = stub.Param((uint)i);
            switch (p.Kind)
            {
                case ParamKind.Direct or ParamKind.ByRef:
                    args.Add(value);
                    break;
                case ParamKind.Bool:
                    // UnmanagedType.VariantBool (2 bytes): VARIANT_TRUE is -1 (0xFFFF), VARIANT_FALSE is 0.
                    args.Add(b.Cast(p.BoolSize == 2 ? LLVMOpcode.SExt : LLVMOpcode.ZExt, value, p.NativeTypes[0]));
                    break;
                case ParamKind.Char:
                    args.Add(p.Unicode ? value : b.Cast(LLVMOpcode.Trunc, value, Llvm.I8));
                    break;
                case ParamKind.String:
                {
                    var toNative = Runtime("csrt_pinvoke_string_to_native", Llvm.Ptr, Llvm.Ptr, Llvm.I32);
                    var nativeString = b.Call(toNative.Type, toNative.Fn, [value, Llvm.ConstInt(Llvm.I32, p.StringEncoding)]);
                    temps.Add(nativeString);
                    args.Add(nativeString);
                    break;
                }
                case ParamKind.SafeHandle:
                {
                    // As .NET's marshaller: DangerousAddRef for the call, the handle's value, DangerousRelease after it.
                    var addRef = SafeHandleMarshalling("AddRef");
                    args.Add(b.Call(addRef.Type, addRef.Fn, [value]));
                    addRefed.Add(value);
                    break;
                }
                case ParamKind.Delegate:
                {
                    // One of the delegate type's reverse thunks, the pointer Marshal.GetFunctionPointerForDelegate hands out; null
                    // stays null. The argument keeps the delegate alive for the call, as .NET's marshaller does; a callback kept
                    // past the call is the caller's to keep alive, as in .NET.
                    var thunks = Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".DelegateThunks")!
                        .GetMembers("GetPointerOrNull").OfType<IMethodSymbol>().Single();
                    var getPointer = GetFunction(thunks);
                    var table = b.Cast(LLVMOpcode.PtrToInt, ReverseThunkTable((INamedTypeSymbol)p.Type, null!), Types.NativeInt);
                    args.Add(b.Cast(LLVMOpcode.IntToPtr, b.Call(getPointer.Type, getPointer.Fn, [value, table]), Llvm.Ptr));
                    break;
                }
                case ParamKind.Array:
                {
                    // Blittable element arrays are passed by reference to element 0 (the GC never moves objects).
                    var element = ((IArrayTypeSymbol)p.Type).ElementType;
                    var data0 = b.InBoundsGep(Types.ArrayHeader(Types.Storage(element)), value,
                        [Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 2), Llvm.ConstInt(Llvm.I64, 0)]);
                    var isNull = b.ICmp(LLVMIntPredicate.EQ, value, LlvmContext.Null(Llvm.Ptr));
                    args.Add(b.Select(isNull, LlvmContext.Null(Llvm.Ptr), data0));
                    break;
                }
                case ParamKind.Struct:
                {
                    // Register-passed struct: split into the scalars the C ABI passes (System V eightbytes,
                    // or the single i64 / [2 x i64] / HFA array clang uses for AAPCS64).
                    var coerced = CoercedStruct(p.NativeTypes);
                    var slotType = LargerOf(p.StructType, coerced);
                    var slot = b.Alloca(slotType, "abi");
                    // Zero-initialize when the coerced register type is wider than the struct (e.g. AAPCS64
                    // i64/[2 x i64] for a 1..7 or 9..15 byte struct) so uninitialized stack bytes never leak.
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
            }
        }

        // ---- call ----
        LLVMValueRef callee = native;
        if (direct && swiftThunk is null && Native.LLVMGetLinkage(native) == (LLVMLinkage)12)
        {
            var missing = b.AppendBlock(stub, "missing");
            var present = b.AppendBlock(stub, "present");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, native, LlvmContext.Null(Llvm.Ptr)), missing, present);
            b.PositionAtEnd(missing);
            var thrower = Runtime("csrt_pinvoke_missing_entry", Llvm.Void, Llvm.Ptr, Llvm.Ptr);
            b.Call(thrower.Type, thrower.Fn, [CString(library), CString(entry)]);
            b.Unreachable();
            b.PositionAtEnd(present);
        }
        if (!direct)
        {
            var cache = Module.AddGlobal($"__pinvoke_cache{_pinvokeCounter}", Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
            var ptrAlign = (uint)Types.PointerSize;
            Native.LLVMSetAlignment(cache, ptrAlign);
            var cached = b.Load(Llvm.Ptr, cache, "fnptr");
            Native.LLVMSetOrdering(cached, LLVMAtomicOrdering.Acquire);
            Native.LLVMSetAlignment(cached, ptrAlign);
            var entryEnd = b.InsertBlock;
            var resolve = b.AppendBlock(stub, "resolve");
            var call = b.AppendBlock(stub, "call");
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
            callee = phi;
        }
        // libobjc's message-send functions: ObjectiveCMarshal.SetMessageSendCallback overrides them (ModuleCodeGen.PInvoke).
        var msgSendKind = Types.Target.IsDarwin ? ObjcMessageSendKind(library, entry) : -1;
        if (msgSendKind >= 0)
        {
            var select = Runtime("csrt_objc_msgsend_select", Llvm.Ptr, Llvm.I32, Llvm.Ptr);
            callee = b.Call(select.Type, select.Fn, [Llvm.ConstInt(Llvm.I32, msgSendKind), callee]);
        }
        if (data.SetLastError)
        {
            var clear = Runtime("csrt_pinvoke_clear_errno", Llvm.Void);
            b.Call(clear.Type, clear.Fn, []);
        }
        LLVMValueRef result;
        if (swiftThunk is { } thunk)
            result = b.Call(thunk.Type, thunk.Fn, direct ? [.. args] : [callee, .. args]);
        else
        {
            result = b.Call(nativeType, callee, [.. args]);
            foreach (var (index, attribute) in nativeAttributes) Native.LLVMAddCallSiteAttribute(result, index, attribute);
        }
        if (data.SetLastError)
        {
            var save = Runtime("csrt_pinvoke_save_errno", Llvm.Void);
            b.Call(save.Type, save.Fn, []);
        }
        foreach (var temp in temps)
        {
            var free = Runtime("csrt_pinvoke_free", Llvm.Void, Llvm.Ptr);
            b.Call(free.Type, free.Fn, [temp]);
        }
        foreach (var handle in addRefed)
        {
            var release = SafeHandleMarshalling("Release");
            b.Call(release.Type, release.Fn, [handle]);
        }
        if (msgSendKind >= 0)
        {
            // The exception ObjectiveCMarshal.SetMessageSendPendingException stored while the call ran is thrown here.
            var pending = Runtime("csrt_objc_throw_pending", Llvm.Void);
            b.Call(pending.Type, pending.Fn, []);
        }

        // ---- return ----
        switch (retKind)
        {
            case ParamKind.Direct when method.ReturnsVoid:
                b.RetVoid();
                break;
            case ParamKind.Direct or ParamKind.ByRef:
                b.Ret(result);
                break;
            case ParamKind.Bool:
                b.Ret(b.ICmp(LLVMIntPredicate.NE, result, Llvm.ConstInt(nativeRet, 0)));
                break;
            case ParamKind.Char:
                b.Ret(nativeRet.IntWidth == 16 ? result : b.Cast(LLVMOpcode.ZExt, result, Llvm.I16));
                break;
            case ParamKind.String:
            {
                var fromNative = Runtime("csrt_pinvoke_string_from_native", Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I1);
                var encoding = ReturnStringEncoding(method, unicodeDefault);
                b.Ret(b.Call(fromNative.Type, fromNative.Fn, [result, Llvm.ConstInt(Llvm.I32, encoding), Llvm.True]));
                break;
            }
            case ParamKind.Struct:
            {
                var slot = b.Alloca(LargerOf(retStruct, nativeRet), "ret");
                b.Store(result, slot);
                b.Ret(b.Load(retStruct, slot));
                break;
            }
            case ParamKind.StructByVal:
                b.Ret(b.Load(retStruct, sretSlot));
                break;
            default:
                throw CompileError.Unsupported($"P/Invoke return type '{method.ReturnType}'", method);
        }
        return lowered;
    }

    /// <summary>ABI attributes of the native call (sret, byval, extension of small integers). They go on
    /// the call instruction too: LLVM lowers a call from its call-site attributes and only falls back to
    /// the callee's when it calls a known function, which a dlsym'd pointer is not.</summary>
    private List<(uint Index, LLVMAttributeRef Attribute)> NativeAttributes(List<NativeParam> parameters, ParamKind retKind,
        IMethodSymbol method, bool sret, LLVMTypeRef retStruct, LLVMTypeRef nativeRet = default)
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
            // AAPCS64 and Microsoft x64 pass large structs as a plain pointer to a caller-owned copy (the
            // slot the stub made); byval would copy them onto the stack instead, the System V convention.
            if (p.Kind == ParamKind.StructByVal && Types.Target.IsX86_64 && !Types.Target.IsWindows)
                attributes.Add((index, Typed("byval", p.StructType)));
            // AAPCS64 composites that spill to the stack take 8-byte-aligned slots (clang: alignstack(8)).
            // Apple's arm64 ABI packs stack arguments at their natural alignment instead (clang adds
            // nothing there), and requires the caller to extend sub-int arguments (signext/zeroext below).
            else if (p.Kind == ParamKind.Struct && Types.Target.IsAArch64 && !Types.Target.IsDarwin)
                attributes.Add((index, Enum("alignstack", 8)));
            else if (p.NativeTypes.Length == 1 && p.NativeTypes[0].IsInteger && p.NativeTypes[0].IntWidth < 32)
            {
                var paramSigned = p.Kind == ParamKind.Direct ? TypeMapper.IsSigned(p.Type)
                    : p.Kind == ParamKind.Bool && p.BoolSize == 2; // VARIANT_BOOL is signed short
                attributes.Add((index, Enum(paramSigned ? "signext" : "zeroext")));
            }
            index += (uint)p.NativeTypes.Length;
        }
        if (!method.ReturnsVoid && retKind is ParamKind.Direct or ParamKind.Bool or ParamKind.Char)
        {
            var rt = !nativeRet.IsNull ? nativeRet
                : retKind == ParamKind.Bool ? Llvm.IntType(BoolMarshalSize(method.GetReturnTypeAttributes()) * 8)
                : Types.Value(method.ReturnType);
            if (rt is { IsInteger: true, IntWidth: < 32 })
            {
                var retSigned = retKind == ParamKind.Direct ? TypeMapper.IsSigned(method.ReturnType)
                    : retKind == ParamKind.Bool && rt.IntWidth == 16; // VARIANT_BOOL is signed short
                attributes.Add((0, Enum(retSigned ? "signext" : "zeroext")));
            }
        }
        return attributes;
    }

    /// <summary>Native byte width of a marshalled bool: UnmanagedType.I1/U1 = 1, VariantBool = 2, default Bool = 4.</summary>
    private static int BoolMarshalSize(System.Collections.Immutable.ImmutableArray<AttributeData> attributes) =>
        MarshalAsOf(attributes) switch { 3 or 4 => 1, 0x25 => 2, _ => 4 };

    private NativeParam ClassifyParameter(IParameterSymbol p, bool unicodeDefault)
    {
        var type = p.Type;
        var marshalAs = MarshalAsOf(p.GetAttributes());
        // .NET marshals DateTime as an OLE Automation date (a double), not as its 64-bit value.
        if (BclValueTypes.IsDateTime(type))
            throw CompileError.Unsupported("P/Invoke DateTime parameter (.NET marshals it as an OLE Automation date)", p);
        if (p.RefKind != RefKind.None)
        {
            if (!IsBlittable(type)) throw CompileError.Unsupported($"P/Invoke by-ref parameter of non-blittable type '{type}'", p);
            return new NativeParam(ParamKind.ByRef, type, [Llvm.Ptr]);
        }
        switch (type)
        {
            case { SpecialType: SpecialType.System_Boolean }:
            {
                // UnmanagedType: Bool = 2 (4-byte BOOL, the DllImport default), I1 = 3, U1 = 4, VariantBool = 0x25.
                var size = BoolMarshalSize(p.GetAttributes());
                return new NativeParam(ParamKind.Bool, type, [Llvm.IntType(size * 8)], BoolSize: size);
            }
            case { SpecialType: SpecialType.System_Char }:
            {
                var unicode = marshalAs switch { 6 => true, 3 or 4 => false, _ => unicodeDefault }; // U2 / I1, U1
                return new NativeParam(ParamKind.Char, type, [unicode ? Llvm.I16 : Llvm.I8], unicode);
            }
            case { SpecialType: SpecialType.System_String }:
            {
                var encoding = marshalAs switch { 0x15 => StringUtf16, 0x14 => StringAnsi, 0x30 => StringUtf8, _ => unicodeDefault ? StringUtf16 : StringAnsi }; // LPWStr, LPStr, LPUTF8Str
                return new NativeParam(ParamKind.String, type, [Llvm.Ptr], encoding == StringUtf16, StringEncoding: encoding);
            }
            case IArrayTypeSymbol { Rank: 1, ElementType: var element } when IsBlittable(element):
                return new NativeParam(ParamKind.Array, type, [Llvm.Ptr]);
            case INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsPrimitiveLike(s):
            {
                if (!IsBlittable(s)) throw CompileError.Unsupported($"P/Invoke parameter of non-blittable struct '{s}'", p);
                if (IsByteOffsetStruct(s)) throw CompileError.Unsupported($"P/Invoke by-value struct '{s}' with an overlapping or packed layout", p);
                var llvmType = Types.Value(s);
                return ClassifyStruct(llvmType, p) is { } eightbytes
                    ? new NativeParam(ParamKind.Struct, type, eightbytes, StructType: llvmType)
                    : new NativeParam(ParamKind.StructByVal, type, [Llvm.Ptr], StructType: llvmType);
            }
            // A SafeHandle by value: its handle value, add-ref'ed for the call (returning one or passing it by ref stays unsupported).
            case INamedTypeSymbol { TypeKind: TypeKind.Class } handleType when IsSafeHandle(handleType):
                return new NativeParam(ParamKind.SafeHandle, type, [Types.NativeInt]);
            // A delegate is passed as a native-callable pointer to it (ModuleCodeGen.ReverseThunks.cs).
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate } marshalled when CanMarshalDelegate(marshalled):
                return new NativeParam(ParamKind.Delegate, type, [Llvm.Ptr]);
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate }:
                throw CompileError.Unsupported("generic delegate P/Invoke parameters (use [UnmanagedCallersOnly] + function pointers)", p);
            default:
                if (type.IsReferenceType && type.SpecialType != SpecialType.None)
                    throw CompileError.Unsupported($"P/Invoke parameter of type '{type}'", p);
                if (type.IsReferenceType) throw CompileError.Unsupported($"P/Invoke parameter of reference type '{type}'", p);
                return new NativeParam(ParamKind.Direct, type, [Types.Value(type)]);
        }
    }

    private (LLVMTypeRef Native, ParamKind Kind, LLVMTypeRef Struct, bool Sret) ClassifyReturn(IMethodSymbol method, bool unicodeDefault)
    {
        if (method.ReturnsVoid) return (Llvm.Void, ParamKind.Direct, default, false);
        var type = method.ReturnType;
        var marshalAs = MarshalAsOf(method.GetReturnTypeAttributes());
        if (BclValueTypes.IsDateTime(type))
            throw CompileError.Unsupported("P/Invoke DateTime return (.NET marshals it as an OLE Automation date)", method);
        switch (type)
        {
            case { SpecialType: SpecialType.System_Boolean }:
                return (Llvm.IntType(BoolMarshalSize(method.GetReturnTypeAttributes()) * 8), ParamKind.Bool, default, false);
            case { SpecialType: SpecialType.System_Char }:
                return (unicodeDefault ? Llvm.I16 : Llvm.I8, ParamKind.Char, default, false);
            case { SpecialType: SpecialType.System_String }:
                return (Llvm.Ptr, ParamKind.String, default, false);
            case INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsPrimitiveLike(s):
            {
                if (!IsBlittable(s)) throw CompileError.Unsupported($"P/Invoke return of non-blittable struct '{s}'", method);
                if (IsByteOffsetStruct(s)) throw CompileError.Unsupported($"P/Invoke return of struct '{s}' with an overlapping or packed layout", method);
                var llvmType = Types.Value(s);
                return ClassifyStruct(llvmType, method) is { } eightbytes
                    ? (CoercedStruct(eightbytes), ParamKind.Struct, llvmType, false)
                    : (Llvm.Void, ParamKind.StructByVal, llvmType, true);
            }
            default:
                if (type.IsReferenceType) throw CompileError.Unsupported($"P/Invoke return of reference type '{type}'", method);
                return (Types.Value(type), ParamKind.Direct, default, false);
        }
    }

    private int ReturnStringEncoding(IMethodSymbol method, bool unicodeDefault) =>
        MarshalAsOf(method.GetReturnTypeAttributes()) switch
        {
            0x15 => StringUtf16, 0x14 => StringAnsi, 0x30 => StringUtf8, _ => unicodeDefault ? StringUtf16 : StringAnsi,
        };

    /// <summary>The UnmanagedType value of a [MarshalAs] attribute, or null.</summary>
    private static int? MarshalAsOf(System.Collections.Immutable.ImmutableArray<AttributeData> attributes)
    {
        var attr = attributes.FirstOrDefault(a => a.AttributeClass?.Name == "MarshalAsAttribute");
        if (attr is null || attr.ConstructorArguments.Length == 0) return null;
        return attr.ConstructorArguments[0].Value switch { short s => s, int i => i, var v => v is null ? null : Convert.ToInt32(v) };
    }

    private static bool IsPrimitiveLike(INamedTypeSymbol type) =>
        type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum;

    /// <summary>Blittable: primitives (not bool/char), enums, pointers, and structs made only of those.</summary>
    // ---- lazy P/Invoke binding and NativeLibrary.SetDllImportResolver ----------------------------------
    //
    // A lazily bound P/Invoke stub resolves its target through one internal function,
    // csharpc.pinvoke.resolve(library, entry, declaring assembly), whose body is written last: when the
    // program reaches NativeLibrary.SetDllImportResolver it calls the corelib's ResolveImport, which asks
    // the declaring assembly's resolver first (as .NET does, and in managed code, so a resolver's exception
    // reaches the P/Invoke's caller); otherwise it is csrt_pinvoke_resolve, as before.

    private LoweredFunction? _pinvokeResolve, _pinvokeManagedResolve;

    private LoweredFunction PInvokeResolveFunction()
    {
        if (_pinvokeResolve is { } existing) return existing;
        var type = Llvm.FunctionType(Llvm.Ptr, [Llvm.Ptr, Llvm.Ptr, Llvm.Ptr]);
        var fn = Module.AddFunction("csharpc.pinvoke.resolve", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        return (_pinvokeResolve = new LoweredFunction(fn, type)).Value;
    }

    private IMethodSymbol? CoreLibNativeLibraryMethod(string name) =>
        Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".NativeLibraryImpl")?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault();

    /// <summary>A step of the metadata rounds: once SetDllImportResolver is lowered, lower ResolveImport too.</summary>
    private bool EmitPInvokeResolver()
    {
        if (_pinvokeResolve is null || _pinvokeManagedResolve is not null) return false;
        if (CoreLibNativeLibraryMethod("SetDllImportResolver") is not { } set || !_functions.ContainsKey(set)) return false;
        _pinvokeManagedResolve = GetFunction(CoreLibNativeLibraryMethod("ResolveImport")!);
        return true;
    }

    private void FinishPInvokeResolver()
    {
        if (_pinvokeResolve is not { } resolve) return;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(resolve.Fn, "entry"));
        LLVMValueRef[] parameters = [Native.LLVMGetParam(resolve.Fn, 0), Native.LLVMGetParam(resolve.Fn, 1), Native.LLVMGetParam(resolve.Fn, 2)];
        var target = _pinvokeManagedResolve ?? Runtime("csrt_pinvoke_resolve", Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        b.Ret(b.Call(target.Type, target.Fn, _pinvokeManagedResolve is null ? parameters[..2] : parameters));
    }

    /// <summary>A struct laid out as opaque bytes (ByteOffsetLayout), or holding one: its LLVM type says nothing of
    /// the field classes the C ABI passes it by, so by-value passing would be guessed.</summary>
    private bool IsByteOffsetStruct(INamedTypeSymbol s) =>
        IsUserType(s) && (GetStructLayout(s).ByteOffset is not null
            || InstanceFields(s).Any(f => f.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } inner && !IsPrimitiveLike(inner) && IsByteOffsetStruct(inner)));

    private static bool IsSafeHandle(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            if (t is { Name: "SafeHandle", ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }) return true;
        return false;
    }

    private LoweredFunction SafeHandleMarshalling(string name) =>
        GetFunction(Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".SafeHandleMarshalling")!.GetMembers(name).OfType<IMethodSymbol>().Single());

    private bool IsBlittable(ITypeSymbol type) => type switch
    {
        IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
        { SpecialType: SpecialType.System_Boolean or SpecialType.System_Char } => false,
        { SpecialType: SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => true,
        // LayoutKind.Auto: .NET refuses to marshal it (MarshalDirectiveException), its runtime-chosen order being no native layout (#603).
        INamedTypeSymbol { TypeKind: TypeKind.Struct } s when IsUserType(s) => !IsAutoLayout(s) &&
            s.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst).All(f => IsBlittable(f.Type)),
        // Guid's corelib shadow has .NET's own fields (corelib/Guid.cs), so COM interop's `ref Guid` is
        // blittable as in .NET. Other shadows may lay their fields out differently from .NET: not blittable.
        INamedTypeSymbol { Name: "Guid", TypeKind: TypeKind.Struct, ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } s
            when CoreLib.TryMap(s) is { TypeKind: TypeKind.Struct } shadow && IsUserType(shadow) => IsBlittable(shadow),
        // A CoreLib struct served from the framework's IL (upstream-types/, ADR 0023) has .NET's own fields, so it is as
        // blittable as they are: NFloat (one double on 64-bit targets), which Apple's CGPoint/CGSize/CGRect are made of.
        INamedTypeSymbol { TypeKind: TypeKind.Struct } s when !IsUserType(s) && CoreLib.TryMap(s) is { TypeKind: TypeKind.Struct } served
            && served.ContainingNamespace.ToDisplayString().StartsWith(Frontend.UpstreamSlice.Prefix, StringComparison.Ordinal) && IsUserType(served) => IsBlittable(served),
        _ => false,
    };

    /// <summary>Register types of a by-value struct under the target's C ABI, or null if it goes through
    /// memory (System V: byval / sret; AAPCS64: pointer to a copy / sret in x8).</summary>
    private LLVMTypeRef[]? ClassifyStruct(LLVMTypeRef type, ISymbol at) =>
        Types.Target.IsWindows && Types.Target.IsX86_64 ? ClassifyWin64(type)
        : Types.Target.IsX86_64 ? ClassifySysV(type)
        : Types.Target.IsAArch64 ? ClassifyAapcs64(type)
        : Types.Target.IsWasm ? ClassifyWasm(type)
        : throw CompileError.Unsupported($"P/Invoke struct passing on target '{Types.Target.Triple}'", at);

    // ---- WebAssembly C ABI (clang's WebAssemblyABIInfo) -----------------------------------------

    /// <summary>A struct with a single scalar (after flattening) travels as that scalar; any other
    /// struct by reference to a caller-made copy, and is returned through a hidden pointer.</summary>
    private LLVMTypeRef[]? ClassifyWasm(LLVMTypeRef type)
    {
        List<(ulong Offset, LLVMTypeRef Type)> scalars = [];
        Flatten(type, 0, scalars);
        return scalars.Count == 1 && Types.Target.SizeOf(scalars[0].Type) == Types.Target.SizeOf(type) ? [scalars[0].Type] : null;
    }

    // ---- Microsoft x64 (Windows), mirroring clang's WinX86_64ABIInfo ----------------------------

    /// <summary>Structs of exactly 1, 2, 4 or 8 bytes travel as an integer of that size in one register
    /// (floating-point members included); any other size by reference to a caller-made copy, and is
    /// returned through a hidden pointer.</summary>
    private LLVMTypeRef[]? ClassifyWin64(LLVMTypeRef type) =>
        Types.Target.SizeOf(type) is var size && size is 1 or 2 or 4 or 8 ? [Llvm.IntType((int)size * 8)] : null;

    // ---- AAPCS64 classification (Linux and Apple arm64 alike), mirroring clang's AArch64ABIInfo ---

    private LLVMTypeRef[]? ClassifyAapcs64(LLVMTypeRef type)
    {
        var size = Types.Target.SizeOf(type);
        if (size == 0) return null;
        List<(ulong Offset, LLVMTypeRef Type)> scalars = [];
        Flatten(type, 0, scalars);
        // Homogeneous floating-point aggregate: 1-4 members of one FP type and no padding, passed in
        // consecutive SIMD registers (s0-s3 / d0-d3) whatever the total size.
        var first = scalars.Count > 0 ? scalars[0].Type : default;
        if (scalars.Count is >= 1 and <= 4 && first.IsFloatingPoint
            && scalars.All(s => s.Type.Kind == first.Kind)
            && size == (ulong)scalars.Count * Types.Target.SizeOf(first))
            return [LlvmContext.Array(first, (ulong)scalars.Count)];
        // Other composites ≤ 16 bytes travel in one or two GPRs; larger ones by reference.
        if (size > 16) return null;
        return [size <= 8 ? Llvm.I64 : LlvmContext.Array(Llvm.I64, 2)];
    }

    // ---- System V x86-64 classification of small structs ---------------------------------------

    /// <summary>Eightbyte types for a struct ≤ 16 bytes, or null if it's passed in memory.</summary>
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

    private LLVMTypeRef CoercedStruct(LLVMTypeRef[] eightbytes) =>
        eightbytes.Length == 1 ? Llvm.Struct(eightbytes[0]) : Llvm.Struct(eightbytes);

    private LLVMTypeRef LargerOf(LLVMTypeRef a, LLVMTypeRef b) =>
        Types.Target.SizeOf(a) >= Types.Target.SizeOf(b) ? a : b;
}
