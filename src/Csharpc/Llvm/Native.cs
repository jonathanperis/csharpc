using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Csharpc.Llvm;

// Opaque LLVM C API handles. Each one is a blittable wrapper over a pointer, so arrays of
// them marshal by pinning (no copies) through the LibraryImport source generator.
public readonly record struct LLVMContextRef(nint Handle);
public readonly record struct LLVMModuleRef(nint Handle);
public readonly record struct LLVMTypeRef(nint Handle) { public bool IsNull => Handle == 0; }
public readonly record struct LLVMValueRef(nint Handle) { public bool IsNull => Handle == 0; }
public readonly record struct LLVMBasicBlockRef(nint Handle) { public bool IsNull => Handle == 0; }
public readonly record struct LLVMBuilderRef(nint Handle);
public readonly record struct LLVMTargetRef(nint Handle);
public readonly record struct LLVMTargetMachineRef(nint Handle);
public readonly record struct LLVMTargetDataRef(nint Handle);
public readonly record struct LLVMPassBuilderOptionsRef(nint Handle);
public readonly record struct LLVMAttributeRef(nint Handle);
public readonly record struct LLVMErrorRef(nint Handle);
public readonly record struct LLVMMemoryBufferRef(nint Handle);

public enum LLVMTypeKind
{
    Void, Half, Float, Double, X86_FP80, FP128, PPC_FP128, Label, Integer, Function, Struct, Array, Pointer,
    Vector, Metadata, X86_MMX, Token, ScalableVector, BFloat, X86_AMX, TargetExt,
}

public enum LLVMIntPredicate { EQ = 32, NE, UGT, UGE, ULT, ULE, SGT, SGE, SLT, SLE }

public enum LLVMRealPredicate { False, OEQ, OGT, OGE, OLT, OLE, ONE, ORD, UNO, UEQ, UGT, UGE, ULT, ULE, UNE, True }

public enum LLVMAtomicOrdering { NotAtomic = 0, Unordered = 1, Monotonic = 2, Acquire = 4, Release = 5, AcquireRelease = 6, SequentiallyConsistent = 7 }

public enum LLVMAtomicRMWBinOp { Xchg, Add, Sub, And, Nand, Or, Xor, Max, Min, UMax, UMin, FAdd, FSub }

public enum LLVMLinkage { External = 0, LinkOnceODR = 3, WeakAny = 5, Appending = 7, Internal = 8, Private = 9, ExternalWeak = 12 }
public enum LLVMThreadLocalMode { NotThreadLocal = 0, GeneralDynamicTLSModel = 1, LocalDynamicTLSModel = 2, InitialExecTLSModel = 3, LocalExecTLSModel = 4 }

public enum LLVMCodeGenOptLevel { None, Less, Default, Aggressive }
public enum LLVMRelocMode { Default, Static, PIC, DynamicNoPic }
public enum LLVMCodeModel { Default, JITDefault, Tiny, Small, Kernel, Medium, Large }
public enum LLVMCodeGenFileType { Assembly, Object }

/// <summary>
/// Hand-written P/Invoke surface over the LLVM C API (llvm-c/*.h), the same stable ABI used by
/// e.g. llvm-sys (Rust) and LLVMSharp. We only bind what the compiler actually uses.
/// </summary>
internal static unsafe partial class Native
{
    private const string Lib = "LLVM";

    static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);

    /// <summary>
    /// Probe order: $CSHARPC_LIBLLVM, a release bundle's lib/ next to the executable, then versioned
    /// sonames (newest supported first). Release archives ship libLLVM under lib/ (Apache-2.0 with
    /// LLVM exceptions); clang/lld stay a system prerequisite (see README Install).
    /// </summary>
    private static nint s_loadedHandle;

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return 0;
        var explicitPath = Environment.GetEnvironmentVariable("CSHARPC_LIBLLVM");
        if (!string.IsNullOrEmpty(explicitPath))
        {
            if (NativeLibrary.TryLoad(explicitPath, out var explicitHandle))
            {
                s_loadedHandle = explicitHandle;
                LoadedLibraryPath = TryResolveLoadedPath(explicitHandle) ?? explicitPath;
                return explicitHandle;
            }
            throw new DllNotFoundException($"CSHARPC_LIBLLVM='{explicitPath}' could not be loaded.");
        }
        var dir = AppContext.BaseDirectory;
        var lib = Path.Combine(dir, "lib");
        string?[] candidates =
        [
            // Bundled next to the NativeAOT / self-contained release layout.
            Path.Combine(lib, "libLLVM-20.so"), Path.Combine(lib, "libLLVM.so.20.1"),
            Path.Combine(lib, "libLLVM-18.so"), Path.Combine(lib, "libLLVM.so.18.1"),
            Path.Combine(lib, "libLLVM.dylib"), Path.Combine(lib, "libLLVM-20.dll"), Path.Combine(lib, "libLLVM-18.dll"),
            Path.Combine(dir, "libLLVM-20.so"), Path.Combine(dir, "libLLVM-18.so"),
            Path.Combine(dir, "libLLVM.dylib"), Path.Combine(dir, "libLLVM-20.dll"), Path.Combine(dir, "libLLVM-18.dll"),
            "libLLVM-20.so", "libLLVM.so.20.1", "/usr/lib/llvm-20/lib/libLLVM.so",
            "/usr/lib/llvm-20/lib/libLLVM.so.20.1", "/usr/lib/x86_64-linux-gnu/libLLVM.so.20.1", "/usr/lib/aarch64-linux-gnu/libLLVM.so.20.1",
            "libLLVM-19.so", "libLLVM.so.19.1",
            "libLLVM-18.so", "libLLVM.so.18.1", "/usr/lib/llvm-18/lib/libLLVM.so",
            "libLLVM.so",
            // macOS: Homebrew's llvm@20 (then llvm@18, Apple silicon prefix then Intel), then the loader's search path.
            "/opt/homebrew/opt/llvm@20/lib/libLLVM.dylib", "/usr/local/opt/llvm@20/lib/libLLVM.dylib",
            "/opt/homebrew/opt/llvm@18/lib/libLLVM.dylib", "/usr/local/opt/llvm@18/lib/libLLVM.dylib", "libLLVM.dylib",
            // Windows: LLVM-MinGW's libLLVM (on PATH next to its clang), or an official LLVM's C API DLL.
            "libLLVM-20.dll", "libLLVM-18.dll", "LLVM-C.dll",
        ];
        foreach (var candidate in candidates)
            if (candidate is not null && NativeLibrary.TryLoad(candidate, out var handle))
            {
                s_loadedHandle = handle;
                LoadedLibraryPath = TryResolveLoadedPath(handle) ?? candidate;
                return handle;
            }
        var bundledPresent = File.Exists(Path.Combine(lib, "libLLVM.so.20.1")) || File.Exists(Path.Combine(lib, "libLLVM-20.so"));
        var bundledHint = bundledPresent
            ? " A bundled libLLVM was found in lib/ but failed to load (for example, missing host libxml2.so.2 on Ubuntu 26.04 where libxml2-16 replaced it)."
            : "";
        throw new DllNotFoundException(
            "csharpc could not locate libLLVM (tried the release bundle's lib/, then LLVM 20-18 on the system)." + bundledHint + " " +
            "Install LLVM 20 (apt: libllvm20; brew: llvm@20; Windows: LLVM-MinGW) or set CSHARPC_LIBLLVM to the shared library path. " +
            "See https://github.com/jonathanperis/csharpc#install");
    }

    /// <summary>What libLLVM was loaded from (resolved filesystem path when available, else the candidate name).</summary>
    public static string? LoadedLibraryPath { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public nint FileName;
        public nint BaseAddress;
        public nint SymbolName;
        public nint SymbolAddress;
    }

    [DllImport("libc", EntryPoint = "dladdr")]
    private static extern int DlAddrLinux(nint addr, out DlInfo info);

    [DllImport("libc", EntryPoint = "prctl")]
    internal static extern int LinuxPrctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libdl.so.2", EntryPoint = "dladdr")]
    private static extern int DlAddrLinuxLibDl(nint addr, out DlInfo info);

    [DllImport("libSystem.B.dylib", EntryPoint = "dladdr")]
    private static extern int DlAddrDarwin(nint addr, out DlInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint module, char* filename, uint size);

    /// <summary>
    /// Resolves the actual filesystem path of a loaded shared library handle so sibling-tool
    /// discovery (Toolchain.SiblingClang) works even when libLLVM was loaded by bare soname (#977).
    /// </summary>
    private static string? TryResolveLoadedPath(nint handle)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var buf = new char[4096];
                fixed (char* p = buf)
                {
                    var len = GetModuleFileNameW(handle, p, (uint)buf.Length);
                    if (len > 0 && len < buf.Length)
                        return new string(p, 0, (int)len);
                }
                return null;
            }
            if (!NativeLibrary.TryGetExport(handle, "LLVMGetVersion", out var symbol))
                return null;
            DlInfo info;
            int ok;
            if (OperatingSystem.IsMacOS()) ok = DlAddrDarwin(symbol, out info);
            else if (OperatingSystem.IsLinux())
            {
                try { ok = DlAddrLinux(symbol, out info); }
                catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { ok = DlAddrLinuxLibDl(symbol, out info); }
            }
            else return null;
            return ok != 0 && info.FileName != 0 ? Marshal.PtrToStringUTF8(info.FileName) : null;
        }
        catch
        {
            return null;
        }
    }

    [LibraryImport(Lib)] private static partial void LLVMGetVersion(out uint major, out uint minor, out uint patch);

    /// <summary>The loaded libLLVM's version.</summary>
    public static (uint Major, uint Minor, uint Patch) LlvmVersion
    {
        get { LLVMGetVersion(out var major, out var minor, out var patch); return (major, minor, patch); }
    }

    /// <summary>csharpc is built and tested against LLVM 20 and takes 18 to 20; others fail with a message, not inside LLVM.</summary>
    public static void EnsureSupportedVersion()
    {
        var (major, minor, patch) = LlvmVersion;
        if (major is >= 18 and <= 20) return;
        throw new InvalidOperationException($"csharpc supports libLLVM 18 to 20, but loaded libLLVM {major}.{minor}.{patch}"
            + (LoadedLibraryPath is { } path ? $" ({path})" : "")
            + ": install LLVM 20 (apt: libllvm20; brew: llvm@20; Windows: LLVM-MinGW) or point CSHARPC_LIBLLVM at one of those.");
    }

    /// <summary>The name of a global value.</summary>
    public static string TakeName(LLVMValueRef value) =>
        Marshal.PtrToStringUTF8(LLVMGetValueName2(value, out var length), (int)length) ?? "";

    /// <summary>Takes ownership of an LLVM-allocated C string.</summary>
    public static string? TakeMessage(nint message)
    {
        if (message == 0) return null;
        var text = Marshal.PtrToStringUTF8(message);
        LLVMDisposeMessage(message);
        return text;
    }

    // ---- Core: context / module -------------------------------------------------------
    [LibraryImport(Lib)] public static partial LLVMContextRef LLVMContextCreate();
    [LibraryImport(Lib)] public static partial void LLVMContextDispose(LLVMContextRef c);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMModuleRef LLVMModuleCreateWithNameInContext(string id, LLVMContextRef c);
    [LibraryImport(Lib)] public static partial void LLVMDisposeModule(LLVMModuleRef m);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void LLVMSetTarget(LLVMModuleRef m, string triple);
    [LibraryImport(Lib)] public static partial void LLVMSetModuleDataLayout(LLVMModuleRef m, LLVMTargetDataRef dl);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void LLVMSetSourceFileName(LLVMModuleRef m, string name, nuint len);
    [LibraryImport(Lib)] public static partial nint LLVMPrintModuleToString(LLVMModuleRef m);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int LLVMPrintModuleToFile(LLVMModuleRef m, string filename, out nint errorMessage);
    [LibraryImport(Lib)] public static partial void LLVMDisposeMessage(nint message);
    [LibraryImport(Lib)] public static partial int LLVMVerifyModule(LLVMModuleRef m, int action, out nint message);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int LLVMWriteBitcodeToFile(LLVMModuleRef m, string path);

    // ---- Bitcode / linking (runtime LTO) ------------------------------------------------
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int LLVMCreateMemoryBufferWithContentsOfFile(string path, out LLVMMemoryBufferRef buffer, out nint message);
    [LibraryImport(Lib)] public static partial void LLVMDisposeMemoryBuffer(LLVMMemoryBufferRef buffer);
    [LibraryImport(Lib)]
    public static partial int LLVMParseBitcodeInContext2(LLVMContextRef c, LLVMMemoryBufferRef buffer, out LLVMModuleRef module);
    [LibraryImport(Lib)] public static partial int LLVMLinkModules2(LLVMModuleRef dest, LLVMModuleRef src);
    // Without a handler LLVM prints an error diagnostic and exits the process; a handler turns it into a failed call.
    [LibraryImport(Lib)] public static partial void LLVMContextSetDiagnosticHandler(LLVMContextRef c, delegate* unmanaged<nint, nint, void> handler, nint diagnosticContext);
    [LibraryImport(Lib)] public static partial nint LLVMGetDiagInfoDescription(nint info);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetFirstFunction(LLVMModuleRef m);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetNextFunction(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetFirstGlobal(LLVMModuleRef m);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetNextGlobal(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial int LLVMIsDeclaration(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial LLVMLinkage LLVMGetLinkage(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial nint LLVMGetValueName2(LLVMValueRef value, out nuint length);

    // ---- Types --------------------------------------------------------------------------
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMInt1TypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMInt8TypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMInt16TypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMInt32TypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMInt64TypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMIntTypeInContext(LLVMContextRef c, uint bits);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMFloatTypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMDoubleTypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMVoidTypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMTokenTypeInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGetReturnType(LLVMTypeRef functionType);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMStructGetTypeAtIndex(LLVMTypeRef structType, uint index);
    [LibraryImport(Lib)] public static partial uint LLVMCountStructElementTypes(LLVMTypeRef structType);
    [LibraryImport(Lib)] public static partial int LLVMIsOpaqueStruct(LLVMTypeRef structType);
    [LibraryImport(Lib)] public static partial ulong LLVMGetArrayLength2(LLVMTypeRef arrayType);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGetElementType(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMVectorType(LLVMTypeRef element, uint count);
    [LibraryImport(Lib)] public static partial LLVMAttributeRef LLVMCreateTypeAttribute(LLVMContextRef c, uint kind, LLVMTypeRef type);
    public static string LLVMGetValueName(LLVMValueRef value) =>
        System.Runtime.InteropServices.Marshal.PtrToStringUTF8(LLVMGetValueName2(value, out var n), (int)n);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMPointerTypeInContext(LLVMContextRef c, uint addressSpace);
    [LibraryImport(Lib)]
    public static partial LLVMTypeRef LLVMFunctionType(LLVMTypeRef ret, [In] LLVMTypeRef[] @params, uint count, int isVarArg);
    [LibraryImport(Lib)]
    public static partial LLVMTypeRef LLVMStructTypeInContext(LLVMContextRef c, [In] LLVMTypeRef[] elements, uint count, int packed);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMTypeRef LLVMStructCreateNamed(LLVMContextRef c, string name);
    [LibraryImport(Lib)] public static partial int LLVMIsPackedStruct(LLVMTypeRef structType);
    [LibraryImport(Lib)]
    public static partial void LLVMStructSetBody(LLVMTypeRef type, [In] LLVMTypeRef[] elements, uint count, int packed);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMArrayType2(LLVMTypeRef element, ulong count);
    [LibraryImport(Lib)] public static partial LLVMTypeKind LLVMGetTypeKind(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial uint LLVMGetIntTypeWidth(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMTypeOf(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGetAllocatedType(LLVMValueRef alloca);

    // ---- Values / globals / functions ----------------------------------------------------
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMAddFunction(LLVMModuleRef m, string name, LLVMTypeRef fnType);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMGetNamedFunction(LLVMModuleRef m, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetParam(LLVMValueRef fn, uint index);
    [LibraryImport(Lib)] public static partial void LLVMReplaceAllUsesWith(LLVMValueRef oldValue, LLVMValueRef newValue);
    [LibraryImport(Lib)] public static partial void LLVMDeleteGlobal(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial void LLVMDeleteFunction(LLVMValueRef fn);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void LLVMSetValueName2(LLVMValueRef value, string name, nuint len);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstInt(LLVMTypeRef type, ulong value, int signExtend);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstReal(LLVMTypeRef type, double value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstNull(LLVMTypeRef type);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMAddGlobal(LLVMModuleRef m, LLVMTypeRef type, string name);
    [LibraryImport(Lib)] public static partial void LLVMSetInitializer(LLVMValueRef global, LLVMValueRef value);
    [LibraryImport(Lib)] public static partial void LLVMSetGlobalConstant(LLVMValueRef global, int isConstant);
    [LibraryImport(Lib)] public static partial void LLVMSetLinkage(LLVMValueRef global, LLVMLinkage linkage);
    [LibraryImport(Lib)] public static partial void LLVMSetUnnamedAddress(LLVMValueRef global, int kind);
    [LibraryImport(Lib)] public static partial uint LLVMGetAlignment(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial void LLVMSetAlignment(LLVMValueRef value, uint bytes);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMConstArray2(LLVMTypeRef elementType, [In] LLVMValueRef[] values, ulong length);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMConstStringInContext(LLVMContextRef c, byte* str, uint length, int dontNullTerminate);

    // ---- Attributes ---------------------------------------------------------------------
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint LLVMGetEnumAttributeKindForName(string name, nuint length);
    [LibraryImport(Lib)] public static partial LLVMAttributeRef LLVMCreateEnumAttribute(LLVMContextRef c, uint kind, ulong value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMAttributeRef LLVMCreateStringAttribute(LLVMContextRef c, string key, uint keyLength, string value, uint valueLength);
    [LibraryImport(Lib)] public static partial void LLVMAddAttributeAtIndex(LLVMValueRef fn, uint index, LLVMAttributeRef attribute);
    [LibraryImport(Lib)] public static partial void LLVMAddCallSiteAttribute(LLVMValueRef call, uint index, LLVMAttributeRef attribute);

    // ---- Basic blocks / builder ---------------------------------------------------------
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMBasicBlockRef LLVMAppendBasicBlockInContext(LLVMContextRef c, LLVMValueRef fn, string name);
    [LibraryImport(Lib, EntryPoint = "LLVMAppendBasicBlockInContext")]
    public static unsafe partial LLVMBasicBlockRef LLVMAppendBasicBlockInContextPtr(LLVMContextRef c, LLVMValueRef fn, byte* name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetBasicBlockTerminator(LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial void LLVMDeleteBasicBlock(LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetFirstInstruction(LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetUndef(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMBuilderRef LLVMCreateBuilderInContext(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial void LLVMDisposeBuilder(LLVMBuilderRef b);
    [LibraryImport(Lib)] public static partial void LLVMPositionBuilderAtEnd(LLVMBuilderRef b, LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial void LLVMPositionBuilderBefore(LLVMBuilderRef b, LLVMValueRef instruction);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetInsertBlock(LLVMBuilderRef b);

    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildRetVoid(LLVMBuilderRef b);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildRet(LLVMBuilderRef b, LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildBr(LLVMBuilderRef b, LLVMBasicBlockRef dest);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMBuildCondBr(LLVMBuilderRef b, LLVMValueRef cond, LLVMBasicBlockRef then, LLVMBasicBlockRef @else);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildUnreachable(LLVMBuilderRef b);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMBuildSwitch(LLVMBuilderRef b, LLVMValueRef value, LLVMBasicBlockRef @else, uint numCases);
    [LibraryImport(Lib)] public static partial void LLVMAddCase(LLVMValueRef @switch, LLVMValueRef onValue, LLVMBasicBlockRef dest);

    // ---- Exception handling (invoke / landingpad) -----------------------------------------
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildLandingPad(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef personality, uint numClauses, string name);
    [LibraryImport(Lib)] public static partial void LLVMAddClause(LLVMValueRef landingPad, LLVMValueRef clause);
    [LibraryImport(Lib)] public static partial void LLVMSetCleanup(LLVMValueRef landingPad, int value);
    [LibraryImport(Lib)] public static partial void LLVMSetPersonalityFn(LLVMValueRef fn, LLVMValueRef personality);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildExtractValue(LLVMBuilderRef b, LLVMValueRef aggregate, uint index, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetBasicBlockParent(LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildResume(LLVMBuilderRef b, LLVMValueRef exception);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMConstInBoundsGEP2(LLVMTypeRef type, LLVMValueRef pointer, [In] LLVMValueRef[] indices, uint count);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildPhi(LLVMBuilderRef b, LLVMTypeRef type, string name);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildBinOp(LLVMBuilderRef b, LLVMOpcode op, LLVMValueRef lhs, LLVMValueRef rhs, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildICmp(LLVMBuilderRef b, LLVMIntPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildFCmp(LLVMBuilderRef b, LLVMRealPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildCast(LLVMBuilderRef b, LLVMOpcode op, LLVMValueRef value, LLVMTypeRef destType, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildSelect(LLVMBuilderRef b, LLVMValueRef cond, LLVMValueRef then, LLVMValueRef @else, string name);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildInsertValue(LLVMBuilderRef b, LLVMValueRef aggregate, LLVMValueRef element, uint index, string name);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildArrayAlloca(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef count, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildAlloca(LLVMBuilderRef b, LLVMTypeRef type, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildLoad2(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildStore(LLVMBuilderRef b, LLVMValueRef value, LLVMValueRef ptr);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMBuildAtomicRMW(LLVMBuilderRef b, LLVMAtomicRMWBinOp op, LLVMValueRef ptr, LLVMValueRef value,
        LLVMAtomicOrdering ordering, int singleThread);
    [LibraryImport(Lib)]
    public static partial LLVMValueRef LLVMBuildAtomicCmpXchg(LLVMBuilderRef b, LLVMValueRef ptr, LLVMValueRef cmp, LLVMValueRef value,
        LLVMAtomicOrdering success, LLVMAtomicOrdering failure, int singleThread);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildFence(LLVMBuilderRef b, LLVMAtomicOrdering ordering, int singleThread, string name);
    [LibraryImport(Lib)] public static partial void LLVMSetOrdering(LLVMValueRef memoryAccess, LLVMAtomicOrdering ordering);
    [LibraryImport(Lib)] public static partial void LLVMSetVolatile(LLVMValueRef memoryAccess, int isVolatile);
    /// <summary>LLVM 18: (type, asm, asm size, constraints, constraints size, side effects, align stack, dialect, can throw).</summary>
    [LibraryImport(Lib)]
    public static unsafe partial LLVMValueRef LLVMGetInlineAsm(LLVMTypeRef type, byte* asmString, nuint asmSize, byte* constraints, nuint constraintsSize,
        int hasSideEffects, int isAlignStack, int dialect, int canThrow);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint LLVMGetMDKindIDInContext(LLVMContextRef c, string name, uint length);
    [LibraryImport(Lib)] public static partial void LLVMSetMetadata(LLVMValueRef instruction, uint kindId, LLVMValueRef node);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetMetadata(LLVMValueRef instruction, uint kindId);
    [LibraryImport(Lib)] public static partial void LLVMSetThreadLocal(LLVMValueRef global, int isThreadLocal);
    [LibraryImport(Lib)] public static partial void LLVMSetThreadLocalMode(LLVMValueRef global, LLVMThreadLocalMode mode);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildStructGEP2(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, uint index, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildCall2(LLVMBuilderRef b, LLVMTypeRef fnType, LLVMValueRef fn, [In] LLVMValueRef[] args, uint count, string name);

    // ---- Targets ------------------------------------------------------------------------
    // LLVMInitializeNativeTarget() is a static inline in the headers, so we call the exported
    // per-architecture initializers directly.
    [LibraryImport(Lib)] public static partial void LLVMInitializeX86TargetInfo();
    [LibraryImport(Lib)] public static partial void LLVMInitializeX86Target();
    [LibraryImport(Lib)] public static partial void LLVMInitializeX86TargetMC();
    [LibraryImport(Lib)] public static partial void LLVMInitializeX86AsmPrinter();
    [LibraryImport(Lib)] public static partial void LLVMInitializeX86AsmParser();
    [LibraryImport(Lib)] public static partial void LLVMInitializeAArch64TargetInfo();
    [LibraryImport(Lib)] public static partial void LLVMInitializeAArch64Target();
    [LibraryImport(Lib)] public static partial void LLVMInitializeAArch64TargetMC();
    [LibraryImport(Lib)] public static partial void LLVMInitializeAArch64AsmPrinter();
    [LibraryImport(Lib)] public static partial void LLVMInitializeAArch64AsmParser();
    [LibraryImport(Lib)] public static partial void LLVMInitializeWebAssemblyTargetInfo();
    [LibraryImport(Lib)] public static partial void LLVMInitializeWebAssemblyTarget();
    [LibraryImport(Lib)] public static partial void LLVMInitializeWebAssemblyTargetMC();
    [LibraryImport(Lib)] public static partial void LLVMInitializeWebAssemblyAsmPrinter();

    [LibraryImport(Lib)] public static partial nint LLVMGetDefaultTargetTriple();
    [LibraryImport(Lib)] public static partial nint LLVMGetHostCPUName();
    [LibraryImport(Lib)] public static partial nint LLVMGetHostCPUFeatures();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int LLVMGetTargetFromTriple(string triple, out LLVMTargetRef target, out nint error);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMTargetMachineRef LLVMCreateTargetMachine(LLVMTargetRef target, string triple, string cpu, string features,
        LLVMCodeGenOptLevel level, LLVMRelocMode reloc, LLVMCodeModel codeModel);
    [LibraryImport(Lib)] public static partial void LLVMDisposeTargetMachine(LLVMTargetMachineRef tm);
    [LibraryImport(Lib)] public static partial LLVMTargetDataRef LLVMCreateTargetDataLayout(LLVMTargetMachineRef tm);
    [LibraryImport(Lib)] public static partial void LLVMDisposeTargetData(LLVMTargetDataRef td);
    [LibraryImport(Lib)] public static partial ulong LLVMABISizeOfType(LLVMTargetDataRef td, LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial ulong LLVMOffsetOfElement(LLVMTargetDataRef td, LLVMTypeRef type, uint element);
    [LibraryImport(Lib)] public static partial uint LLVMABIAlignmentOfType(LLVMTargetDataRef td, LLVMTypeRef type);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int LLVMTargetMachineEmitToFile(LLVMTargetMachineRef tm, LLVMModuleRef m, string path, LLVMCodeGenFileType type, out nint error);
    [LibraryImport(Lib)] public static partial void LLVMParseCommandLineOptions(int argc, byte** argv, byte* overview);

    // ---- New pass manager -----------------------------------------------------------------
    [LibraryImport(Lib)] public static partial LLVMPassBuilderOptionsRef LLVMCreatePassBuilderOptions();
    [LibraryImport(Lib)] public static partial void LLVMDisposePassBuilderOptions(LLVMPassBuilderOptionsRef options);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMErrorRef LLVMRunPasses(LLVMModuleRef m, string passes, LLVMTargetMachineRef tm, LLVMPassBuilderOptionsRef options);
    private static bool s_runPassesOnFunctionProbed;
    private static delegate* unmanaged[Cdecl]<LLVMValueRef, byte*, LLVMTargetMachineRef, LLVMPassBuilderOptionsRef, LLVMErrorRef> s_runPassesOnFunction;

    /// <summary>LLVM 19–20 export <c>LLVMRunPassesOnFunction</c>; returns null on LLVM 18 so callers fall back cleanly.</summary>
    public static delegate* unmanaged[Cdecl]<LLVMValueRef, byte*, LLVMTargetMachineRef, LLVMPassBuilderOptionsRef, LLVMErrorRef> TryGetRunPassesOnFunction()
    {
        if (!s_runPassesOnFunctionProbed)
        {
            if (s_loadedHandle != 0 && NativeLibrary.TryGetExport(s_loadedHandle, "LLVMRunPassesOnFunction", out var sym))
                s_runPassesOnFunction = (delegate* unmanaged[Cdecl]<LLVMValueRef, byte*, LLVMTargetMachineRef, LLVMPassBuilderOptionsRef, LLVMErrorRef>)sym;
            s_runPassesOnFunctionProbed = true;
        }
        return s_runPassesOnFunction;
    }

    [LibraryImport(Lib)] public static partial nint LLVMGetErrorMessage(LLVMErrorRef error);
    [LibraryImport(Lib)] public static partial void LLVMDisposeErrorMessage(nint message);

    // ---- Allocation-free pointer overloads (hot IR construction paths) --------------------
    [LibraryImport(Lib, EntryPoint = "LLVMFunctionType")]
    public static partial LLVMTypeRef LLVMFunctionTypePtr(LLVMTypeRef ret, LLVMTypeRef* @params, uint count, int isVarArg);
    [LibraryImport(Lib, EntryPoint = "LLVMStructTypeInContext")]
    public static partial LLVMTypeRef LLVMStructTypeInContextPtr(LLVMContextRef c, LLVMTypeRef* elements, uint count, int packed);
    [LibraryImport(Lib, EntryPoint = "LLVMStructSetBody")]
    public static partial void LLVMStructSetBodyPtr(LLVMTypeRef type, LLVMTypeRef* elements, uint count, int packed);
    [LibraryImport(Lib, EntryPoint = "LLVMConstStructInContext")]
    public static partial LLVMValueRef LLVMConstStructInContextPtr(LLVMContextRef c, LLVMValueRef* values, uint count, int packed);
    [LibraryImport(Lib, EntryPoint = "LLVMConstNamedStruct")]
    public static partial LLVMValueRef LLVMConstNamedStructPtr(LLVMTypeRef type, LLVMValueRef* values, uint count);
    [LibraryImport(Lib, EntryPoint = "LLVMConstArray2")]
    public static partial LLVMValueRef LLVMConstArray2Ptr(LLVMTypeRef elementType, LLVMValueRef* values, ulong length);
    [LibraryImport(Lib, EntryPoint = "LLVMAddIncoming")]
    public static partial void LLVMAddIncomingPtr(LLVMValueRef phi, LLVMValueRef* values, LLVMBasicBlockRef* blocks, uint count);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildCall2")]
    public static partial LLVMValueRef LLVMBuildCall2Ptr(LLVMBuilderRef b, LLVMTypeRef fnType, LLVMValueRef fn, LLVMValueRef* args, uint count, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildInvoke2")]
    public static partial LLVMValueRef LLVMBuildInvoke2Ptr(LLVMBuilderRef b, LLVMTypeRef fnType, LLVMValueRef fn, LLVMValueRef* args, uint count, LLVMBasicBlockRef then, LLVMBasicBlockRef @catch, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildInBoundsGEP2")]
    public static partial LLVMValueRef LLVMBuildInBoundsGEP2Ptr(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, LLVMValueRef* indices, uint count, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildGEP2")]
    public static partial LLVMValueRef LLVMBuildGEP2Ptr(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, LLVMValueRef* indices, uint count, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildLoad2")]
    public static partial LLVMValueRef LLVMBuildLoad2Ptr(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildBinOp")]
    public static partial LLVMValueRef LLVMBuildBinOpPtr(LLVMBuilderRef b, LLVMOpcode op, LLVMValueRef lhs, LLVMValueRef rhs, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildNeg")]
    public static partial LLVMValueRef LLVMBuildNegPtr(LLVMBuilderRef b, LLVMValueRef v, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildFNeg")]
    public static partial LLVMValueRef LLVMBuildFNegPtr(LLVMBuilderRef b, LLVMValueRef v, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildNot")]
    public static partial LLVMValueRef LLVMBuildNotPtr(LLVMBuilderRef b, LLVMValueRef v, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildICmp")]
    public static partial LLVMValueRef LLVMBuildICmpPtr(LLVMBuilderRef b, LLVMIntPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildFCmp")]
    public static partial LLVMValueRef LLVMBuildFCmpPtr(LLVMBuilderRef b, LLVMRealPredicate op, LLVMValueRef lhs, LLVMValueRef rhs, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildCast")]
    public static partial LLVMValueRef LLVMBuildCastPtr(LLVMBuilderRef b, LLVMOpcode op, LLVMValueRef value, LLVMTypeRef destType, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildSelect")]
    public static partial LLVMValueRef LLVMBuildSelectPtr(LLVMBuilderRef b, LLVMValueRef cond, LLVMValueRef then, LLVMValueRef @else, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildExtractValue")]
    public static partial LLVMValueRef LLVMBuildExtractValuePtr(LLVMBuilderRef b, LLVMValueRef aggregate, uint index, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildInsertValue")]
    public static partial LLVMValueRef LLVMBuildInsertValuePtr(LLVMBuilderRef b, LLVMValueRef aggregate, LLVMValueRef element, uint index, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildStructGEP2")]
    public static partial LLVMValueRef LLVMBuildStructGEP2Ptr(LLVMBuilderRef b, LLVMTypeRef type, LLVMValueRef ptr, uint index, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildAlloca")]
    public static partial LLVMValueRef LLVMBuildAllocaPtr(LLVMBuilderRef b, LLVMTypeRef type, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildPhi")]
    public static partial LLVMValueRef LLVMBuildPhiPtr(LLVMBuilderRef b, LLVMTypeRef type, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildExtractElement")]
    public static partial LLVMValueRef LLVMBuildExtractElementPtr(LLVMBuilderRef b, LLVMValueRef vector, LLVMValueRef index, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildInsertElement")]
    public static partial LLVMValueRef LLVMBuildInsertElementPtr(LLVMBuilderRef b, LLVMValueRef vector, LLVMValueRef element, LLVMValueRef index, byte* name);
    [LibraryImport(Lib, EntryPoint = "LLVMBuildShuffleVector")]
    public static partial LLVMValueRef LLVMBuildShuffleVectorPtr(LLVMBuilderRef b, LLVMValueRef v1, LLVMValueRef v2, LLVMValueRef mask, byte* name);
}

/// <summary>Instruction opcodes from llvm-c/Core.h (LLVMOpcode). Only the ones we emit or inspect.</summary>
public enum LLVMOpcode
{
    Ret = 1, Br = 2, Switch = 3, IndirectBr = 4, Invoke = 5, Unreachable = 7, CallBr = 67,
    Alloca = 26, Load = 27, Store = 28, GetElementPtr = 29, ICmp = 42, FCmp = 43, PHI = 44, Call = 45, Select = 46,
    ExtractElement = 50, ExtractValue = 53, InsertValue = 54, Fence = 55, AtomicCmpXchg = 56, AtomicRMW = 57, Resume = 58, LandingPad = 59,
    CleanupRet = 61, CatchRet = 62, CatchPad = 63, CleanupPad = 64, CatchSwitch = 65,
    Add = 8, FAdd = 9, Sub = 10, FSub = 11, Mul = 12, FMul = 13, UDiv = 14, SDiv = 15, FDiv = 16,
    URem = 17, SRem = 18, FRem = 19, Shl = 20, LShr = 21, AShr = 22, And = 23, Or = 24, Xor = 25,
    Trunc = 30, ZExt = 31, SExt = 32, FPToUI = 33, FPToSI = 34, UIToFP = 35, SIToFP = 36, FPTrunc = 37, FPExt = 38,
    PtrToInt = 39, IntToPtr = 40, BitCast = 41, AddrSpaceCast = 60, FNeg = 66, Freeze = 68,
}
