using System.Runtime.InteropServices;
using System.Text;
using static Csharpc.Llvm.Native;

namespace Csharpc.Llvm;

/// <summary>C# 14 extension members give the raw handles a little object-model feel.</summary>
public static class LlvmHandleExtensions
{
    extension(LLVMTypeRef type)
    {
        public LLVMTypeKind Kind => LLVMGetTypeKind(type);
        public bool IsInteger => type.Kind == LLVMTypeKind.Integer;
        public bool IsFloatingPoint => type.Kind is LLVMTypeKind.Float or LLVMTypeKind.Double;
        public bool IsPointer => type.Kind == LLVMTypeKind.Pointer;
        public bool IsVoid => type.Kind == LLVMTypeKind.Void;
        public uint IntWidth => LLVMGetIntTypeWidth(type);
    }

    extension(LLVMValueRef value)
    {
        public LLVMTypeRef Type => LLVMTypeOf(value);
        public LLVMValueRef Param(uint index) => LLVMGetParam(value, index);
        public void SetName(string name) => LLVMSetValueName2(value, name, (nuint)Encoding.UTF8.GetByteCount(name));
    }
}

public sealed class LlvmContext : IDisposable
{
    public LLVMContextRef Ref { get; } = LLVMContextCreate();

    // Types are uniqued per context: fetch the common ones once (each getter is a P/Invoke).
    public LLVMTypeRef I1 => _i1.IsNull ? _i1 = LLVMInt1TypeInContext(Ref) : _i1;
    public LLVMTypeRef I8 => _i8.IsNull ? _i8 = LLVMInt8TypeInContext(Ref) : _i8;
    public LLVMTypeRef I16 => _i16.IsNull ? _i16 = LLVMInt16TypeInContext(Ref) : _i16;
    public LLVMTypeRef I32 => _i32.IsNull ? _i32 = LLVMInt32TypeInContext(Ref) : _i32;
    public LLVMTypeRef IntType(int bits) => LLVMIntTypeInContext(Ref, (uint)bits);
    public LLVMTypeRef I64 => _i64.IsNull ? _i64 = LLVMInt64TypeInContext(Ref) : _i64;
    public LLVMTypeRef IntTypeOf(int bits) => bits switch { 1 => I1, 8 => I8, 16 => I16, 32 => I32, 64 => I64, _ => LLVMIntTypeInContext(Ref, (uint)bits) };
    public LLVMTypeRef F32 => _f32.IsNull ? _f32 = LLVMFloatTypeInContext(Ref) : _f32;
    public LLVMTypeRef F64 => _f64.IsNull ? _f64 = LLVMDoubleTypeInContext(Ref) : _f64;
    public LLVMTypeRef Void => _void.IsNull ? _void = LLVMVoidTypeInContext(Ref) : _void;
    /// <summary>The `token` type (coroutine ids, `token none`).</summary>
    public LLVMTypeRef Token => _token.IsNull ? _token = LLVMTokenTypeInContext(Ref) : _token;
    /// <summary>LLVM 15+ uses opaque pointers: every managed reference is just <c>ptr</c>.</summary>
    public LLVMTypeRef Ptr => _ptr.IsNull ? _ptr = LLVMPointerTypeInContext(Ref, 0) : _ptr;

    private LLVMTypeRef _i1, _i8, _i16, _i32, _i64, _f32, _f64, _void, _token, _ptr;
    private LLVMValueRef _true, _false;
    private readonly Dictionary<nint, byte> _specialAlignments = [];
    private HashSet<nint>? _floatLoadFunctions;
    private HashSet<nint>? _nanGuardFunctions;
    internal bool DiscardValueNames { get; private set; }
    private readonly Dictionary<string, uint> _attrKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Name, ulong Value), LLVMAttributeRef> _enumAttrs = [];

    /// <summary>
    /// Required load/store alignment override for <paramref name="type"/>: 1 when it holds a vector
    /// (Vector128&lt;T&gt; accesses are unaligned like RyuJIT MOVUPS), 8 when it holds an i128 (objects
    /// and boxes are 8-aligned), or 0 for default ABI alignment. Cached per uniqued LLVM type.
    /// </summary>
    internal byte SpecialAlignment(LLVMTypeRef type)
    {
        var h = type.Handle;
        if (h == _ptr.Handle || h == _i32.Handle || h == _i64.Handle || h == _i8.Handle
            || h == _i1.Handle || h == _i16.Handle || h == _f64.Handle || h == _f32.Handle)
            return 0;
        if (_specialAlignments.TryGetValue(h, out var cached)) return cached;
        var align = ComputeSpecialAlignment(type);
        _specialAlignments[h] = align;
        return align;
    }

    private static byte ComputeSpecialAlignment(LLVMTypeRef type) => type.Kind switch
    {
        LLVMTypeKind.Vector => 1,
        LLVMTypeKind.Integer => type.IntWidth == 128 ? (byte)8 : (byte)0,
        LLVMTypeKind.Array => ComputeSpecialAlignment(LLVMGetElementType(type)),
        LLVMTypeKind.Struct => ComputeStructAlignment(type),
        _ => 0,
    };

    private static byte ComputeStructAlignment(LLVMTypeRef type)
    {
        byte result = 0;
        for (uint i = 0, n = LLVMCountStructElementTypes(type); i < n; i++)
        {
            var a = ComputeSpecialAlignment(LLVMStructGetTypeAtIndex(type, i));
            if (a == 1) return 1;
            if (a == 8) result = 8;
        }
        return result;
    }

    private static readonly HashSet<nint> s_emptyHandles = [];

    internal void SetDiscardValueNames(bool discard)
    {
        DiscardValueNames = discard;
        LLVMContextSetDiscardValueNames(Ref, discard ? 1 : 0);
    }

    internal void NoteFloatLoad(LLVMValueRef fn)
    {
        if (!fn.IsNull) (_floatLoadFunctions ??= []).Add(fn.Handle);
    }

    internal IReadOnlySet<nint> FloatLoadFunctions => _floatLoadFunctions ?? s_emptyHandles;

    internal void NoteNanGuardCandidate(LLVMValueRef fn)
    {
        if (!fn.IsNull) (_nanGuardFunctions ??= []).Add(fn.Handle);
    }

    internal IReadOnlySet<nint> NanGuardFunctions => _nanGuardFunctions ?? s_emptyHandles;

    public unsafe LLVMTypeRef FunctionType(LLVMTypeRef ret, params ReadOnlySpan<LLVMTypeRef> parameters)
    {
        var carried = ReturnCarrier(ret);
        fixed (LLVMTypeRef* p = parameters)
            return LLVMFunctionTypePtr(carried, p, (uint)parameters.Length, 0);
    }

    /// <summary>
    /// x86-64 (#619): LLVM returns a first-class aggregate's first two floating-point or vector members in XMM0/XMM1 and the next
    /// scalar ones on the x87 stack, and loading a float there quiets a signalling NaN, where .NET returns the bits unchanged. With
    /// this set, a function type returning such an aggregate returns its carrier instead: the same layout with float and double as
    /// i32 and i64, a named struct (so a genuine integer struct is never taken for one). IrBuilder converts at every call and ret.
    /// </summary>
    public bool AvoidX87Returns { get; set; }

    private readonly Dictionary<IntPtr, LLVMTypeRef> _carriers = [];
    private readonly Dictionary<IntPtr, LLVMTypeRef> _carried = [];

    /// <summary>The carrier a function returning <paramref name="type"/> returns (the type itself when no x87 register is involved).</summary>
    public LLVMTypeRef ReturnCarrier(LLVMTypeRef type)
    {
        if (!AvoidX87Returns
            || type.Handle == Void.Handle || type.Handle == Ptr.Handle
            || type.Handle == I32.Handle || type.Handle == I64.Handle
            || type.Handle == I1.Handle || type.Handle == I8.Handle
            || type.Kind is not (LLVMTypeKind.Struct or LLVMTypeKind.Array)) return type;
        if (_carriers.TryGetValue(type.Handle, out var known)) return known;
        var (scalars, vectors) = (0, 0);
        CountFloatingLeaves(type, ref scalars, ref vectors);
        if (scalars == 0 || scalars + vectors <= 2) return _carriers[type.Handle] = type;
        var carrier = LLVMStructCreateNamed(Ref, "csharpc.x87free.ret");
        SetStructTwinBody(carrier, type);
        _carried[carrier.Handle] = type;
        return _carriers[type.Handle] = carrier;
    }

    /// <summary>True once at least one x87-free return carrier type exists in this context.</summary>
    public bool HasCarriedReturnTypes => _carried.Count > 0;

    /// <summary>The type a carrier stands for, if <paramref name="type"/> is one.</summary>
    public bool TryGetCarried(LLVMTypeRef type, out LLVMTypeRef carried) => _carried.TryGetValue(type.Handle, out carried);

    private static void CountFloatingLeaves(LLVMTypeRef type, ref int scalars, ref int vectors)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Float or LLVMTypeKind.Double: scalars++; break;
            case LLVMTypeKind.Vector: vectors++; break;
            case LLVMTypeKind.Struct:
                for (uint i = 0, n = LLVMCountStructElementTypes(type); i < n; i++) CountFloatingLeaves(LLVMStructGetTypeAtIndex(type, i), ref scalars, ref vectors);
                break;
            case LLVMTypeKind.Array:
                var each = (0, 0);
                CountFloatingLeaves(LLVMGetElementType(type), ref each.Item1, ref each.Item2);
                scalars += each.Item1 * (int)Math.Min(LLVMGetArrayLength2(type), 1024);
                vectors += each.Item2 * (int)Math.Min(LLVMGetArrayLength2(type), 1024);
                break;
        }
    }

    private unsafe void SetStructTwinBody(LLVMTypeRef target, LLVMTypeRef source)
    {
        if (source.Kind != LLVMTypeKind.Struct)
        {
            var single = IntegerTwin(source);
            LLVMStructSetBodyPtr(target, &single, 1, 0);
            return;
        }
        var count = LLVMCountStructElementTypes(source);
        var packed = LLVMIsPackedStruct(source);
        if (count <= 16)
        {
            Span<LLVMTypeRef> body = stackalloc LLVMTypeRef[(int)count];
            for (uint i = 0; i < count; i++) body[(int)i] = IntegerTwin(LLVMStructGetTypeAtIndex(source, i));
            fixed (LLVMTypeRef* p = body) LLVMStructSetBodyPtr(target, p, count, packed);
            return;
        }
        var rented = new LLVMTypeRef[count];
        for (uint i = 0; i < count; i++) rented[i] = IntegerTwin(LLVMStructGetTypeAtIndex(source, i));
        LLVMStructSetBody(target, rented, count, packed);
    }

    private unsafe LLVMTypeRef StructTwin(LLVMTypeRef type)
    {
        var count = LLVMCountStructElementTypes(type);
        var packed = LLVMIsPackedStruct(type);
        if (count <= 16)
        {
            Span<LLVMTypeRef> body = stackalloc LLVMTypeRef[(int)count];
            for (uint i = 0; i < count; i++) body[(int)i] = IntegerTwin(LLVMStructGetTypeAtIndex(type, i));
            fixed (LLVMTypeRef* p = body) return LLVMStructTypeInContextPtr(Ref, p, count, packed);
        }
        var rented = new LLVMTypeRef[count];
        for (uint i = 0; i < count; i++) rented[i] = IntegerTwin(LLVMStructGetTypeAtIndex(type, i));
        return LLVMStructTypeInContext(Ref, rented, count, packed);
    }

    // The same layout with every float and double as an integer of its width.
    private LLVMTypeRef IntegerTwin(LLVMTypeRef type) => type.Kind switch
    {
        LLVMTypeKind.Float => I32,
        LLVMTypeKind.Double => I64,
        LLVMTypeKind.Struct => StructTwin(type),
        LLVMTypeKind.Array => LLVMArrayType2(IntegerTwin(LLVMGetElementType(type)), LLVMGetArrayLength2(type)),
        _ => type,
    };

    public unsafe LLVMTypeRef Struct(params ReadOnlySpan<LLVMTypeRef> elements)
    {
        fixed (LLVMTypeRef* p = elements)
            return LLVMStructTypeInContextPtr(Ref, p, (uint)elements.Length, 0);
    }

    public LLVMTypeRef NamedStruct(string name) => LLVMStructCreateNamed(Ref, name);

    public static unsafe void SetBody(LLVMTypeRef structType, params ReadOnlySpan<LLVMTypeRef> elements)
    {
        fixed (LLVMTypeRef* p = elements)
            LLVMStructSetBodyPtr(structType, p, (uint)elements.Length, 0);
    }

    public static LLVMTypeRef Array(LLVMTypeRef element, ulong count) => LLVMArrayType2(element, count);

    public LLVMValueRef ConstInt(LLVMTypeRef type, long value) => LLVMConstInt(type, unchecked((ulong)value), 1);
    public LLVMValueRef ConstUInt(LLVMTypeRef type, ulong value) => LLVMConstInt(type, value, 0);
    public static LLVMValueRef ConstReal(LLVMTypeRef type, double value) => LLVMConstReal(type, value);
    public static LLVMValueRef Null(LLVMTypeRef type) => LLVMConstNull(type);
    public LLVMValueRef True => _true.IsNull ? _true = ConstInt(I1, 1) : _true;
    public LLVMValueRef False => _false.IsNull ? _false = ConstInt(I1, 0) : _false;

    public unsafe LLVMValueRef ConstStruct(params ReadOnlySpan<LLVMValueRef> values)
    {
        fixed (LLVMValueRef* p = values)
            return LLVMConstStructInContextPtr(Ref, p, (uint)values.Length, 0);
    }

    public static unsafe LLVMValueRef ConstNamedStruct(LLVMTypeRef type, params ReadOnlySpan<LLVMValueRef> values)
    {
        fixed (LLVMValueRef* p = values)
            return LLVMConstNamedStructPtr(type, p, (uint)values.Length);
    }

    public static unsafe LLVMValueRef ConstArray(LLVMTypeRef element, params ReadOnlySpan<LLVMValueRef> values)
    {
        fixed (LLVMValueRef* p = values)
            return LLVMConstArray2Ptr(element, p, (ulong)values.Length);
    }

    /// <summary>An [N x i8] constant of raw bytes (no terminator).</summary>
    public unsafe LLVMValueRef ConstBytes(byte[] bytes)
    {
        fixed (byte* p = bytes) return LLVMConstStringInContext(Ref, p, (uint)bytes.Length, 1);
    }

    public unsafe LLVMValueRef ConstCString(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes) return LLVMConstStringInContext(Ref, p, (uint)bytes.Length, 0);
    }

    private LLVMAttributeRef EnumAttribute(string name, ulong value = 0)
    {
        var key = (name, value);
        if (_enumAttrs.TryGetValue(key, out var cached)) return cached;
        if (!_attrKinds.TryGetValue(name, out var kind))
            _attrKinds[name] = kind = LLVMGetEnumAttributeKindForName(name, (nuint)Encoding.UTF8.GetByteCount(name));
        var attr = LLVMCreateEnumAttribute(Ref, kind, value);
        _enumAttrs[key] = attr;
        return attr;
    }

    /// <summary>Adds an enum attribute at an attribute index (0 = return value, i + 1 = parameter i).</summary>
    public void AddAttributeAt(LLVMValueRef fn, uint index, string name) =>
        LLVMAddAttributeAtIndex(fn, index, EnumAttribute(name));

    public void AddStringFunctionAttribute(LLVMValueRef fn, string key, string value)
    {
        var attribute = LLVMCreateStringAttribute(Ref, key, (uint)Encoding.UTF8.GetByteCount(key), value, (uint)Encoding.UTF8.GetByteCount(value));
        LLVMAddAttributeAtIndex(fn, uint.MaxValue /* LLVMAttributeFunctionIndex */, attribute);
    }

    public void AddFunctionAttribute(LLVMValueRef fn, string name, ulong value = 0) =>
        LLVMAddAttributeAtIndex(fn, uint.MaxValue /* LLVMAttributeFunctionIndex */, EnumAttribute(name, value));

    /// <summary>Adds an enum attribute (e.g. "zeroext") to parameter <paramref name="index"/> (0-based).</summary>
    public void AddParameterAttribute(LLVMValueRef fn, uint index, string name) =>
        LLVMAddAttributeAtIndex(fn, index + 1, EnumAttribute(name));

    public void AddReturnAttribute(LLVMValueRef fn, string name) =>
        LLVMAddAttributeAtIndex(fn, 0 /* LLVMAttributeReturnIndex */, EnumAttribute(name));

    private bool _disposed;

    /// <summary>Idempotent: parallel code generation frees the context with the program module, before the partitions parse.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LLVMContextDispose(Ref);
    }
}

public sealed class LlvmModule(LlvmContext context, string name) : IDisposable
{
    public LlvmContext Context { get; } = context;
    public LLVMModuleRef Ref { get; } = LLVMModuleCreateWithNameInContext(name, context.Ref);

    public string SourceFileName { set => LLVMSetSourceFileName(Ref, value, (nuint)Encoding.UTF8.GetByteCount(value)); }

    public LLVMValueRef AddFunction(string name, LLVMTypeRef type) => LLVMAddFunction(Ref, name, type);

    public LLVMValueRef GetFunction(string name) => LLVMGetNamedFunction(Ref, name);

    public LLVMValueRef GetOrDeclare(string name, LLVMTypeRef type)
    {
        var fn = GetFunction(name);
        return fn.IsNull ? AddFunction(name, type) : fn;
    }

    public LLVMValueRef AddGlobal(string name, LLVMTypeRef type, LLVMValueRef? initializer = null,
        bool constant = false, LLVMLinkage linkage = LLVMLinkage.External)
    {
        var global = LLVMAddGlobal(Ref, type, name);
        if (initializer is { } init) LLVMSetInitializer(global, init);
        LLVMSetGlobalConstant(global, constant ? 1 : 0);
        LLVMSetLinkage(global, linkage);
        return global;
    }

    public void ConfigureFor(TargetMachine target)
    {
        LLVMSetTarget(Ref, target.Triple);
        LLVMSetModuleDataLayout(Ref, target.DataLayout);
    }

    public string PrintToString() => TakeMessage(LLVMPrintModuleToString(Ref)) ?? "";

    /// <summary>The module as text, written by LLVM straight to a file (a whole program's IR reaches gigabytes, too big for a string).</summary>
    public bool PrintToFile(string path)
    {
        var failed = LLVMPrintModuleToFile(Ref, path, out var message) != 0;
        TakeMessage(message);
        return !failed;
    }

    public bool Verify(out string? error)
    {
        var failed = LLVMVerifyModule(Ref, 2 /* LLVMReturnStatusAction */, out var message) != 0;
        error = TakeMessage(message);
        return !failed;
    }

    public void WriteBitcode(string path)
    {
        if (LLVMWriteBitcodeToFile(Ref, path) != 0) throw new IOException($"failed to write bitcode to '{path}'");
    }

    /// <summary>Runs an LLVM new-pass-manager pipeline, e.g. <c>default&lt;O2&gt;</c>.</summary>
    public void RunPasses(string pipeline, TargetMachine target) => RunPasses(Ref, pipeline, target);

    public static void RunPasses(LLVMModuleRef module, string pipeline, TargetMachine target)
    {
        var options = LLVMCreatePassBuilderOptions();
        try
        {
            var error = LLVMRunPasses(module, pipeline, target.Ref, options);
            if (error.Handle != 0)
            {
                var message = LLVMGetErrorMessage(error);
                var text = Marshal.PtrToStringUTF8(message);
                LLVMDisposeErrorMessage(message);
                throw new InvalidOperationException($"LLVM pass pipeline '{pipeline}' failed: {text}");
            }
        }
        finally { LLVMDisposePassBuilderOptions(options); }
    }

    /// <summary>
    /// Runs a function-level pass pipeline (without an outer <c>function(...)</c> wrapper) on only the
    /// specified defined functions. Uses <c>LLVMRunPassesOnFunction</c> on LLVM 19–20, and fences
    /// excluded functions with temporary <c>optnone</c> on LLVM 18.
    /// </summary>
    public static unsafe void RunPassesOnFunctions(LLVMModuleRef module, IReadOnlyCollection<LLVMValueRef> functions, string pipeline, TargetMachine target)
    {
        if (functions.Count == 0) return;
        var runOnFn = TryGetRunPassesOnFunction();
        if (runOnFn != null)
        {
            var byteCount = Encoding.UTF8.GetByteCount(pipeline);
            var utf8 = new byte[byteCount + 1];
            Encoding.UTF8.GetBytes(pipeline, utf8);
            var options = LLVMCreatePassBuilderOptions();
            try
            {
                fixed (byte* p = utf8)
                {
                    foreach (var fn in functions.Where(static fn => !fn.IsNull && LLVMIsDeclaration(fn) == 0 && !LLVMGetFirstBasicBlock(fn).IsNull))
                    {
                        var error = runOnFn(fn, p, target.Ref, options);
                        if (error.Handle != 0)
                        {
                            var message = LLVMGetErrorMessage(error);
                            var text = Marshal.PtrToStringUTF8(message);
                            LLVMDisposeErrorMessage(message);
                            throw new InvalidOperationException($"LLVM function pass pipeline '{pipeline}' failed: {text}");
                        }
                    }
                }
            }
            finally { LLVMDisposePassBuilderOptions(options); }
            return;
        }
        // LLVM 18 fallback: fence functions not in the target set with optnone (+ noinline as the verifier requires).
        var targetSet = functions as HashSet<LLVMValueRef> ?? [.. functions];
        var ctx = LLVMGetModuleContext(module);
        var optnone = LLVMGetEnumAttributeKindForName("optnone", 7);
        var noinline = LLVMGetEnumAttributeKindForName("noinline", 8);
        var alwaysinline = LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        var optnoneAttr = LLVMCreateEnumAttribute(ctx, optnone, 0);
        var noinlineAttr = LLVMCreateEnumAttribute(ctx, noinline, 0);
        List<(LLVMValueRef Fn, bool AddedOptnone, bool AddedNoinline)> fenced = [];
        for (var fn = LLVMGetFirstFunction(module); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0 || targetSet.Contains(fn)) continue;
            if (LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, optnone).Handle != 0) continue;
            if (LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, alwaysinline).Handle != 0) continue;
            var needNoinline = LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, noinline).Handle == 0;
            LLVMAddAttributeAtIndex(fn, uint.MaxValue, optnoneAttr);
            if (needNoinline) LLVMAddAttributeAtIndex(fn, uint.MaxValue, noinlineAttr);
            fenced.Add((fn, true, needNoinline));
        }
        try
        {
            RunPasses(module, $"function({pipeline})", target);
        }
        finally
        {
            foreach (var (fn, addedOptnone, addedNoinline) in fenced)
            {
                if (addedOptnone) LLVMRemoveEnumAttributeAtIndex(fn, uint.MaxValue, optnone);
                if (addedNoinline) LLVMRemoveEnumAttributeAtIndex(fn, uint.MaxValue, noinline);
            }
        }
    }

    private bool _disposed;

    /// <summary>Idempotent: parallel code generation frees the module as soon as it is serialized.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LLVMDisposeModule(Ref);
    }
}

public sealed class TargetMachine : IDisposable
{
    public LLVMTargetMachineRef Ref { get; }
    public LLVMTargetDataRef DataLayout { get; }
    public string Triple { get; }
    public bool IsX86_64 => Triple.StartsWith("x86_64", StringComparison.Ordinal);
    public bool IsAArch64 => Triple.StartsWith("aarch64", StringComparison.Ordinal) || Triple.StartsWith("arm64", StringComparison.Ordinal);
    /// <summary>macOS (Mach-O, libSystem, Apple's linker).</summary>
    public bool IsDarwin => IsDarwinTriple(Triple);
    public static bool IsDarwinTriple(string triple) => triple.Contains("-apple-", StringComparison.Ordinal);
    private static bool IsDarwinArm64Triple(string triple) =>
        IsDarwinTriple(triple) && (triple.StartsWith("arm64", StringComparison.Ordinal) || triple.StartsWith("aarch64", StringComparison.Ordinal));
    /// <summary>Windows (PE/COFF). csharpc targets the MinGW-w64 environment (x86_64-w64-windows-gnu):
    /// Itanium-style exceptions on SEH unwind tables, linked by lld against the UCRT.</summary>
    public bool IsWindows => IsWindowsTriple(Triple);
    /// <summary>WebAssembly with WASI preview 1 or preview 2 (wasm32-wasip1 / wasm32-wasi / wasm32-wasip2):
    /// wasi-libc, wasm-ld / wasm-component-ld, a WASI runtime such as wasmtime. Single-threaded (docs/adr/0011-wasm32.md).</summary>
    public bool IsWasm => IsWasmTriple(Triple);
    public static bool IsWasmTriple(string triple) =>
        triple.StartsWith("wasm", StringComparison.Ordinal) || triple == "browser-wasm";
    /// <summary>Android (Linux kernel + bionic libc, NDK clang/lld, API 28+ default).</summary>
    public bool IsAndroid => IsAndroidTriple(Triple);
    public static bool IsAndroidTriple(string triple) => triple.Contains("-android", StringComparison.OrdinalIgnoreCase);
    /// <summary>Default Android API level when a triple omits one (Android 9).</summary>
    public const int DefaultAndroidApiLevel = 28;
    /// <summary>
    /// Normalizes an Android triple for LLVM and the NDK: maps <c>arm64-</c> to <c>aarch64-</c>, and appends
    /// <see cref="DefaultAndroidApiLevel"/> when the environment omits an API level (without a level, NDK clang
    /// cannot locate <c>crtbegin_dynamic.o</c>).
    /// </summary>
    public static string NormalizeAndroidTriple(string triple)
    {
        if (triple.StartsWith("arm64-", StringComparison.OrdinalIgnoreCase))
            triple = "aarch64-" + triple["arm64-".Length..];
        if (triple.EndsWith("-android", StringComparison.OrdinalIgnoreCase)
            || triple.EndsWith("-androideabi", StringComparison.OrdinalIgnoreCase))
            triple += DefaultAndroidApiLevel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return triple;
    }
    public static bool IsWindowsTriple(string triple) =>
        triple.Contains("-windows", StringComparison.Ordinal) || triple.Contains("-mingw", StringComparison.Ordinal) || triple.Contains("-win32", StringComparison.Ordinal);

    private readonly (LLVMTargetRef Target, string Cpu, string Features, LLVMCodeGenOptLevel Level, LLVMRelocMode Reloc) _settings;

    private TargetMachine(LLVMTargetMachineRef machine, string triple, (LLVMTargetRef, string, string, LLVMCodeGenOptLevel, LLVMRelocMode) settings,
        bool fusedMultiplyAddEstimate, bool hasExplicitCpuOrFeatures, bool optimisticIsa)
    {
        Ref = machine;
        Triple = triple;
        DataLayout = LLVMCreateTargetDataLayout(machine);
        _settings = settings;
        FusedMultiplyAddEstimate = fusedMultiplyAddEstimate;
        HasExplicitCpuOrFeatures = hasExplicitCpuOrFeatures;
        OptimisticIsa = optimisticIsa;
    }

    public bool HasExplicitCpuOrFeatures { get; }
    public bool OptimisticIsa { get; }

    /// <summary>
    /// Whether <c>MultiplyAddEstimate</c> (and what CoreLib builds on it: <c>Lerp</c>, the System.Numerics transforms) is a fused multiply-add,
    /// as NativeAOT compiles it: RyuJIT emits FMA only when the instruction set it targets has it. That is every arm64; on x64 NativeAOT's
    /// default instruction set has no FMA (a separate multiply and add), and csharpc's default CPU (the host's best x86-64 level, chosen for
    /// speed) must not change results, so x64 fuses only when the CPU or the features were named (<c>--cpu</c>, <c>--features</c>), as
    /// <c>IlcInstructionSet</c> does for NativeAOT. WebAssembly has no FMA instruction (unfused). <c>FusedMultiplyAdd</c> is always exact.
    /// </summary>
    public bool FusedMultiplyAddEstimate { get; }

    /// <summary>The LLVM CPU name and feature string the machine was created with (the host's for native builds, else the named ones).</summary>
    public string Cpu => _settings.Cpu;
    public string Features => _settings.Features;
    public LLVMCodeGenOptLevel OptLevel => _settings.Level;
    public LLVMRelocMode RelocMode => _settings.Reloc;

    /// <summary>
    /// Which x86-64 extensions (<c>sse3</c>, <c>ssse3</c>, <c>sse4.1</c>, <c>sse4.2</c>, <c>popcnt</c>, <c>avx</c>, <c>avx2</c>, <c>fma</c>,
    /// <c>bmi</c>, <c>bmi2</c>, <c>lzcnt</c>, <c>avx512f</c>, <c>avx512cd</c>, <c>avx512bw</c>, <c>avx512dq</c>, <c>avx512vl</c>, <c>avx512vbmi</c>)
    /// the target has: its CPU's baseline, then the feature string's <c>+f</c>/<c>-f</c> in order with LLVM-style prerequisite propagation.
    /// </summary>
    public bool HasX86Feature(string feature)
    {
        if (!IsX86_64) return false;
        var (_, cpu, features, _, _) = _settings;
        string[] chain = ["sse3", "ssse3", "sse4.1", "sse4.2"];
        var (level, popcnt) = s_x86OldCpus.TryGetValue(cpu, out var old) ? old : (4, true);
        var ext = new HashSet<string>(StringComparer.Ordinal);
        if (s_x86AvxCpus.Contains(cpu)) ext.Add("avx");
        if (s_x86Avx2Cpus.Contains(cpu))
        {
            ext.Add("avx"); ext.Add("avx2"); ext.Add("fma");
            ext.Add("bmi"); ext.Add("bmi2"); ext.Add("lzcnt");
        }
        if (s_x86Avx512Cpus.Contains(cpu))
        {
            ext.Add("avx"); ext.Add("avx2"); ext.Add("fma");
            ext.Add("bmi"); ext.Add("bmi2"); ext.Add("lzcnt");
            ext.Add("avx512f"); ext.Add("avx512cd"); ext.Add("avx512bw"); ext.Add("avx512dq"); ext.Add("avx512vl");
        }
        if (s_x86Avx512VbmiCpus.Contains(cpu)) ext.Add("avx512vbmi");
        if (cpu is "bdver1") { ext.Add("avx"); ext.Add("lzcnt"); }
        else if (cpu is "bdver2" or "bdver3") { ext.Add("avx"); ext.Add("fma"); ext.Add("bmi"); ext.Add("lzcnt"); }
        else if (cpu is "bdver4") { ext.Add("avx"); ext.Add("avx2"); ext.Add("fma"); ext.Add("bmi"); ext.Add("bmi2"); ext.Add("lzcnt"); }

        void DisableAvx512()
        {
            ext.Remove("avx512f"); ext.Remove("avx512cd"); ext.Remove("avx512bw");
            ext.Remove("avx512dq"); ext.Remove("avx512vl"); ext.Remove("avx512vbmi");
        }

        foreach (var f in features.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var enable = f[0] == '+';
            var name = f[1..];
            var at = Array.IndexOf(chain, name) + 1;
            if (enable && at > 0) level = Math.Max(level, at);
            else if (!enable && at > 0)
            {
                level = Math.Min(level, at - 1);
                if (at <= 4) { ext.Remove("avx"); ext.Remove("avx2"); ext.Remove("fma"); DisableAvx512(); }
            }
            else if (name == "popcnt") popcnt = enable;
            else if (!enable && name is "sse" or "sse2")
            {
                level = 0;
                ext.Remove("avx"); ext.Remove("avx2"); ext.Remove("fma"); DisableAvx512();
            }
            else if (name == "avx")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); }
                else { ext.Remove("avx"); ext.Remove("avx2"); ext.Remove("fma"); DisableAvx512(); }
            }
            else if (name == "avx2")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("avx2"); }
                else { ext.Remove("avx2"); DisableAvx512(); }
            }
            else if (name == "fma")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("fma"); }
                else ext.Remove("fma");
            }
            else if (name is "bmi" or "bmi2" or "lzcnt")
            {
                if (enable) ext.Add(name);
                else ext.Remove(name);
            }
            else if (name == "avx512f")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("avx2"); ext.Add("avx512f"); }
                else DisableAvx512();
            }
            else if (name is "avx512cd" or "avx512dq" or "avx512vl")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("avx2"); ext.Add("avx512f"); ext.Add(name); }
                else ext.Remove(name);
            }
            else if (name == "avx512bw")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("avx2"); ext.Add("avx512f"); ext.Add("avx512bw"); }
                else { ext.Remove("avx512bw"); ext.Remove("avx512vbmi"); }
            }
            else if (name == "avx512vbmi")
            {
                if (enable) { level = Math.Max(level, 4); ext.Add("avx"); ext.Add("avx2"); ext.Add("avx512f"); ext.Add("avx512bw"); ext.Add("avx512vbmi"); }
                else ext.Remove("avx512vbmi");
            }
        }
        return feature == "popcnt" ? popcnt
            : Array.IndexOf(chain, feature) is var i and >= 0 ? i < level
            : ext.Contains(feature);
    }

    /// <summary>Whether the target x86-64 CPU and feature string include FMA3 (so LLVM can emit <c>vfmadd*</c> directly).</summary>
    public bool HasX86Fma
    {
        get
        {
            if (!IsX86_64) return false;
            var (_, cpu, features, _, _) = _settings;
            var has = !s_x86WithoutFma.Contains(cpu);
            foreach (var f in features.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (f == "+fma") has = true;
                else if (f is "-fma" or "-avx") has = false;
            }
            return has;
        }
    }

    /// <summary>
    /// Whether the feature string enables an arm64 extension (<c>crc</c>, <c>dotprod</c>, <c>rdm</c>, <c>aes</c>, <c>sha2</c>, <c>sha3</c>, <c>sm4</c>):
    /// every function may then use it. Ordered <c>+feature</c>/<c>-feature</c> tokens apply last-wins.
    /// </summary>
    public bool HasArm64Feature(string feature) => IsAArch64 && HasOrderedFeature(feature);

    /// <summary>Whether the feature string enables a WebAssembly feature (e.g. <c>simd128</c>). Ordered <c>+feature</c>/<c>-feature</c> tokens apply last-wins.</summary>
    public bool HasWasmFeature(string feature) => IsWasm && HasOrderedFeature(feature);

    private bool HasOrderedFeature(string feature)
    {
        var enabled = false;
        foreach (var f in _settings.Features.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (f.Length > 1 && f[1..] == feature)
                enabled = f[0] == '+';
        return enabled;
    }

    /// <summary>Explicit <c>+feature</c> / <c>-feature</c> state when CPU or features were configured explicitly; null otherwise.</summary>
    public bool? ExplicitFeatureState(string feature)
    {
        if (!HasExplicitCpuOrFeatures) return null;
        bool? state = null;
        foreach (var f in _settings.Features.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (f.Length > 1 && f[1..] == feature)
                state = f[0] == '+';
        return state;
    }

    /// <summary>The x86 CPUs LLVM knows below x86-64-v2: how many of SSE3, SSSE3, SSE4.1, SSE4.2 they have, and POPCNT (every other has all).</summary>
    private static readonly Dictionary<string, (int Level, bool Popcnt)> s_x86OldCpus = new(StringComparer.Ordinal)
    {
        ["generic"] = (0, false), ["x86-64"] = (0, false), ["i386"] = (0, false), ["i486"] = (0, false), ["i586"] = (0, false), ["i686"] = (0, false),
        ["pentium"] = (0, false), ["pentium-mmx"] = (0, false), ["pentiumpro"] = (0, false), ["pentium2"] = (0, false), ["pentium3"] = (0, false),
        ["pentium3m"] = (0, false), ["pentium-m"] = (0, false), ["pentium4"] = (0, false), ["pentium4m"] = (0, false), ["k6"] = (0, false),
        ["k6-2"] = (0, false), ["k6-3"] = (0, false), ["athlon"] = (0, false), ["athlon-tbird"] = (0, false), ["athlon-xp"] = (0, false),
        ["athlon-mp"] = (0, false), ["athlon-4"] = (0, false), ["k8"] = (0, false), ["opteron"] = (0, false), ["athlon64"] = (0, false),
        ["athlon-fx"] = (0, false), ["lakemont"] = (0, false), ["geode"] = (0, false), ["winchip-c6"] = (0, false), ["winchip2"] = (0, false),
        ["c3"] = (0, false), ["c3-2"] = (0, false), ["yonah"] = (1, false), ["prescott"] = (1, false), ["nocona"] = (1, false),
        ["k8-sse3"] = (1, false), ["opteron-sse3"] = (1, false), ["athlon64-sse3"] = (1, false), ["amdfam10"] = (1, true), ["barcelona"] = (1, true),
        ["core2"] = (2, false), ["bonnell"] = (2, false), ["atom"] = (2, false), ["btver1"] = (2, true), ["penryn"] = (3, false),
    };

    private static readonly HashSet<string> s_x86AvxCpus = new(StringComparer.Ordinal)
    {
        "sandybridge", "corei7-avx", "ivybridge", "core-avx-i", "btver2",
    };

    private static readonly HashSet<string> s_x86Avx2Cpus = new(StringComparer.Ordinal)
    {
        "x86-64-v3", "haswell", "core-avx2", "broadwell", "skylake", "alderlake", "raptorlake", "meteorlake",
        "znver1", "znver2", "znver3",
    };

    private static readonly HashSet<string> s_x86Avx512Cpus = new(StringComparer.Ordinal)
    {
        "x86-64-v4", "skylake-avx512", "skx", "cascadelake", "cooperlake",
        "cannonlake", "icelake-client", "icelake-server", "tigerlake", "rocketlake",
        "sapphirerapids", "emeraldrapids", "graniterapids", "znver4", "znver5",
    };

    private static readonly HashSet<string> s_x86Avx512VbmiCpus = new(StringComparer.Ordinal)
    {
        "cannonlake", "icelake-client", "icelake-server", "tigerlake", "rocketlake",
        "sapphirerapids", "emeraldrapids", "graniterapids", "znver4", "znver5",
    };

    /// <summary>The x86-64 CPUs LLVM knows that lack FMA (everything from Haswell and Piledriver on, and x86-64-v3/v4, has it).</summary>
    private static readonly HashSet<string> s_x86WithoutFma = new(StringComparer.Ordinal)
    {
        "generic", "x86-64", "x86-64-v2", "i386", "i486", "i586", "i686", "pentium", "pentium-mmx", "pentiumpro", "pentium2", "pentium3", "pentium3m",
        "pentium-m", "pentium4", "pentium4m", "prescott", "nocona", "core2", "penryn", "bonnell", "atom", "silvermont", "slm", "goldmont",
        "goldmont-plus", "tremont", "nehalem", "corei7", "westmere", "sandybridge", "corei7-avx", "ivybridge", "core-avx-i", "k8", "k8-sse3",
        "opteron", "opteron-sse3", "athlon64", "athlon64-sse3", "athlon-fx", "amdfam10", "barcelona", "btver1", "btver2", "lakemont", "geode",
    };

    private static bool FusesMultiplyAddEstimate(string triple, string resolvedCpu, string? explicitCpu, string? explicitFeatures, string hostCpu)
    {
        if (triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal)) return true;
        if (!triple.StartsWith("x86_64", StringComparison.Ordinal) || explicitCpu is null && explicitFeatures is null) return false;
        var has = resolvedCpu == hostCpu && explicitCpu is "native"
            ? (TakeMessage(LLVMGetHostCPUFeatures()) ?? "").Split(',').Contains("+fma")
            : !s_x86WithoutFma.Contains(resolvedCpu);
        foreach (var f in (explicitFeatures ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (f == "+fma") has = true;
            else if (f is "-fma" or "-avx") has = false;
        }
        return has;
    }

    /// <summary>
    /// An identical machine (same CPU, features, relocation model, and optional override level) for
    /// another thread: an LLVM target machine must not emit two modules at once (Driver/ParallelCodegen.cs).
    /// </summary>
    public TargetMachine CreateSibling(LLVMCodeGenOptLevel? optLevel = null)
    {
        var (target, cpu, features, level, reloc) = _settings;
        if (optLevel is { } requested)
        {
            level = requested;
            // Preserve the Darwin ARM64 GlobalISel ABI workaround (see Create).
            if (level == LLVMCodeGenOptLevel.None && IsDarwin && IsAArch64)
                level = LLVMCodeGenOptLevel.Less;
        }
        var settings = (target, cpu, features, level, reloc);
        return new TargetMachine(LLVMCreateTargetMachine(target, Triple, cpu, features, level, reloc, LLVMCodeModel.Default), Triple, settings,
            FusedMultiplyAddEstimate, HasExplicitCpuOrFeatures, OptimisticIsa);
    }

    private static bool s_initialized;
    private static readonly Lock s_llvmOptLock = new();
    private static bool s_wasmExnRefConfigured;
    private static bool s_orderedReductionsConfigured;
    public static bool OrderedReductionsEnabled => Environment.GetEnvironmentVariable("CSHARPC_ORDERED_REDUCTIONS") != "0";
    private const string WasmExnRefFeatures =
        "+exception-handling,+reference-types,+multivalue,+bulk-memory,+mutable-globals,+nontrapping-fptoint,+sign-ext";

    private static unsafe void EnsureWasmExnRefOptions()
    {
        if (s_wasmExnRefConfigured) return;
        lock (s_llvmOptLock)
        {
            if (s_wasmExnRefConfigured) return;
            fixed (byte* a0 = "csharpc\0"u8, a1 = "-exception-model=wasm\0"u8, a2 = "-wasm-enable-eh\0"u8, a3 = "-wasm-use-legacy-eh=false\0"u8)
            {
                byte** argv = stackalloc byte*[4];
                argv[0] = a0; argv[1] = a1; argv[2] = a2; argv[3] = a3;
                LLVMParseCommandLineOptions(4, argv, null);
            }
            s_wasmExnRefConfigured = true;
        }
    }

    private static unsafe void EnsureOrderedReductionsOptions()
    {
        if (!OrderedReductionsEnabled || s_orderedReductionsConfigured) return;
        lock (s_llvmOptLock)
        {
            if (s_orderedReductionsConfigured) return;
            fixed (byte* a0 = "csharpc\0"u8, a1 = "-force-ordered-reductions\0"u8)
            {
                byte** argv = stackalloc byte*[2];
                argv[0] = a0; argv[1] = a1;
                LLVMParseCommandLineOptions(2, argv, null);
            }
            s_orderedReductionsConfigured = true;
        }
    }

    private static void InitializeTargets()
    {
        if (s_initialized) return;
        s_initialized = true;
        // The asm parsers assemble inline asm when emitting objects (the runtime's LTO bitcode has some
        // on Windows, from the MinGW headers' intrinsics).
        LLVMInitializeX86TargetInfo(); LLVMInitializeX86Target(); LLVMInitializeX86TargetMC(); LLVMInitializeX86AsmPrinter();
        LLVMInitializeX86AsmParser();
        try
        {
            LLVMInitializeAArch64TargetInfo(); LLVMInitializeAArch64Target(); LLVMInitializeAArch64TargetMC(); LLVMInitializeAArch64AsmPrinter();
            LLVMInitializeAArch64AsmParser();
        }
        catch (EntryPointNotFoundException) { /* LLVM built without AArch64 */ }
        try
        {
            LLVMInitializeWebAssemblyTargetInfo(); LLVMInitializeWebAssemblyTarget(); LLVMInitializeWebAssemblyTargetMC();
            LLVMInitializeWebAssemblyAsmPrinter();
        }
        catch (EntryPointNotFoundException) { /* LLVM built without WebAssembly */ }
    }

    public static string HostTriple
    {
        get
        {
            InitializeTargets();
            var triple = TakeMessage(LLVMGetDefaultTargetTriple())!;
            // LLVM's default on macOS names the host kernel (arm64-apple-darwin24.6.0), which would make
            // the host's macOS release the minimum the executable runs on. Use a deployment target
            // instead: $MACOSX_DEPLOYMENT_TARGET (as clang does) or csharpc's default.
            if (IsDarwinTriple(triple) && triple.Contains("-darwin", StringComparison.Ordinal))
                triple = $"{triple[..triple.IndexOf('-')]}-apple-macosx{DeploymentTarget}";
            // An LLVM built for MSVC defaults to *-pc-windows-msvc; csharpc's Windows target is MinGW.
            if (IsWindowsTriple(triple))
                triple = $"{triple[..triple.IndexOf('-')]}-w64-windows-gnu";
            return triple;
        }
    }

    /// <summary>Minimum macOS version of host builds (the oldest release .NET 11 supports).</summary>
    public static string DeploymentTarget =>
        Environment.GetEnvironmentVariable("MACOSX_DEPLOYMENT_TARGET") is { Length: > 0 } v ? v : "14.0";

    /// <summary>Known 128-bit SVE Armv9 CPUs where LLVM's VLA SVE lowering adds predication overhead vs NEON 2D (and breaks Valgrind in instructions.sh).</summary>
    private static readonly HashSet<string> s_arm64Sve128Cpus = new(StringComparer.Ordinal)
    {
        "neoverse-n2", "neoverse-n3", "neoverse-v2", "neoverse-v3", "cobalt-100", "grace",
        "cortex-a510", "cortex-a710", "cortex-a715", "cortex-a720",
        "cortex-x2", "cortex-x3", "cortex-x4",
    };

    private static bool? s_hostSve128Bit;

    /// <summary>
    /// Queries Linux PR_SVE_GET_VL (51) so virtualized Armv9 hosts where LLVMGetHostCPUName()
    /// falls back to "generic" (e.g. Cobalt 100 on LLVM 20) still detect 128-bit SVE accurately.
    /// </summary>
    private static bool IsHostSve128Bit()
    {
        if (s_hostSve128Bit is { } cached) return cached;
        var result = false;
        if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            try
            {
                const int PrSveGetVl = 51;
                const int PrSveVlLenMask = 0xffff;
                var vl = LinuxPrctl(PrSveGetVl, 0, 0, 0, 0);
                result = vl > 0 && (vl & PrSveVlLenMask) == 16;
            }
            catch { }
        }
        s_hostSve128Bit = result;
        return result;
    }

    private static bool IsAArch64Triple(string triple) =>
        triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal);

    /// <param name="cpu">LLVM CPU name; null = host CPU (native builds) or "generic".</param>
    /// <param name="features">LLVM feature string ("+avx2,-avx512f"); null = host features for native builds.</param>
    public static TargetMachine Create(string? triple, LLVMCodeGenOptLevel level, string? cpu = null, string? features = null, bool optimisticIsa = true)
    {
        InitializeTargets();
        var host = triple is null;
        triple ??= HostTriple;
        if (LLVMGetTargetFromTriple(triple, out var target, out var error) != 0)
            throw new InvalidOperationException($"unknown target '{triple}': {TakeMessage(error)}");
        var hostCpu = TakeMessage(LLVMGetHostCPUName())!;
        var (explicitCpu, explicitFeatures) = (cpu, features);
        if (cpu is "native") cpu = hostCpu;
        // A cross build for x86-64 targets NativeAOT's baseline (x86-64-v2): its SSE4.2 and POPCNT are what the framework's Sse42/Popcnt
        // paths, reported supported as under NativeAOT (FunctionCodeGen.X86Isa.cs), compile to.
        cpu ??= host
            ? DefaultHostCpu(triple, hostCpu)
            : triple.StartsWith("x86_64", StringComparison.Ordinal) ? "x86-64-v2"
            : IsDarwinArm64Triple(triple) ? "apple-m1"
            : "generic";
        if (host && cpu == hostCpu)
        {
            var hostFeatures = TakeMessage(LLVMGetHostCPUFeatures())!;
            features = string.IsNullOrEmpty(features) ? hostFeatures : hostFeatures + "," + features;
            if (explicitCpu is null && explicitFeatures is null && IsAArch64Triple(triple)
                && (IsHostSve128Bit() || s_arm64Sve128Cpus.Contains(cpu)))
                features += ",-sve,-sve2";
        }
        else
        {
            features ??= "";
        }
        EnsureOrderedReductionsOptions();
        if (IsWasmTriple(triple) && Csharpc.Wasm.ExnRefLowering.IsEnabled)
        {
            EnsureWasmExnRefOptions();
            features = string.IsNullOrEmpty(features) ? WasmExnRefFeatures : WasmExnRefFeatures + "," + features;
        }
        // AArch64 selects -O0 code with GlobalISel, falling back to SelectionDAG per function for what it
        // can't select (e.g. a saturating double -> long conversion). With LLVM 18 on Darwin the two lay
        // out the stack part of a split aggregate argument differently (GlobalISel packs small fields as
        // Apple's ABI does, SelectionDAG gives each a 4-byte slot), so a fallback caller passing a struct
        // like Guid by value to a GlobalISel callee hands it garbage. The backend's -O1 uses
        // SelectionDAG everywhere, as -O2 does (merely turning GlobalISel off left FastISel code in which
        // thrown exceptions aborted on macOS); the IR itself stays unoptimized.
        if (level == LLVMCodeGenOptLevel.None && IsDarwinArm64Triple(triple))
            level = LLVMCodeGenOptLevel.Less;
        // WebAssembly executables are statically linked (PIC there means dynamic linking: GOT imports).
        var reloc = IsWasmTriple(triple) ? LLVMRelocMode.Static : LLVMRelocMode.PIC;
        var machine = LLVMCreateTargetMachine(target, triple, cpu, features, level, reloc, LLVMCodeModel.Default);
        return new TargetMachine(machine, triple, (target, cpu, features, level, reloc),
            FusesMultiplyAddEstimate(triple, cpu, explicitCpu, explicitFeatures, hostCpu),
            explicitCpu is not null || explicitFeatures is not null,
            optimisticIsa);
    }

    /// <summary>
    /// Default CPU for host builds on x86-64: the highest x86-64 microarchitecture level the host
    /// supports (v3 = AVX2/FMA/BMI2), with LLVM's generic tuning — not the host model. Measured on
    /// Zen 4 (benchmarks/RESULTS.md): -mcpu=znver4 (AVX-512 + its scheduling model) was up to 30% slower
    /// on scalar FP loops (spectral-norm 121 -> 160 ms, matmul 63 -> 82 ms) because of false
    /// register dependencies in EVEX-encoded conversions and less suitable unrolling; nothing in the
    /// suite gained from it. `--cpu native` opts into full host tuning.
    /// </summary>
    private static string DefaultHostCpu(string triple, string hostCpu)
    {
        // Every Apple Silicon Mac is at least M1 (matching clang's macOS arm64 default). Virtualized
        // runners where LLVM's host probe falls back to "generic" otherwise lose M1 ISA/scheduling
        // (and generic's -O1 scheduler reorders loads across -O0 -g line boundaries).
        if (IsDarwinArm64Triple(triple) && (string.IsNullOrEmpty(hostCpu) || hostCpu == "generic"))
            return "apple-m1";
        if (!triple.StartsWith("x86_64", StringComparison.Ordinal)) return hostCpu;
        var features = (TakeMessage(LLVMGetHostCPUFeatures()) ?? "").Split(',').ToHashSet();
        bool Has(params string[] names) => names.All(n => features.Contains("+" + n));
        if (Has("avx2", "fma", "bmi", "bmi2", "lzcnt", "movbe", "f16c")) return "x86-64-v3";
        if (Has("sse4.2", "popcnt", "ssse3", "cx16")) return "x86-64-v2";
        return "x86-64";
    }

    public ulong SizeOf(LLVMTypeRef type) => LLVMABISizeOfType(DataLayout, type);
    public uint AlignOf(LLVMTypeRef type) => LLVMABIAlignmentOfType(DataLayout, type);
    public ulong OffsetOf(LLVMTypeRef structType, uint element) => LLVMOffsetOfElement(DataLayout, structType, element);

    public void Emit(LlvmModule module, string path, LLVMCodeGenFileType kind)
    {
        if (LLVMTargetMachineEmitToFile(Ref, module.Ref, path, kind, out var error) != 0)
            throw new InvalidOperationException($"LLVM code generation failed: {TakeMessage(error)}");
    }

    public void Dispose()
    {
        LLVMDisposeTargetData(DataLayout);
        LLVMDisposeTargetMachine(Ref);
    }
}
