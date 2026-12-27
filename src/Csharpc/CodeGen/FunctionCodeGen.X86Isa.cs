using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// The hardware-intrinsic classes (<c>System.Runtime.Intrinsics.X86/Arm/Wasm</c>, issue #434). Their <c>IsSupported</c> is observable and the
/// framework's code picks its paths by it, so it answers what NativeAOT compiles for the same target:
/// <list type="bullet">
/// <item>x86-64: NativeAOT's default instruction set is x86-64-v2, fixed at compile time: X86Base, Sse, Sse2, Sse3, Ssse3, Sse41, Sse42 and Popcnt
/// (and their X64 classes) are supported where the target has them (every x86-64-v2 CPU; csharpc's x86-64 targets are at least that unless
/// <c>--cpu</c>/<c>--features</c> name less). Aes with Pclmulqdq, Gfni and X86Serialize are tested at run time (NativeAOT's g_cpuFeatures; here
/// <c>csrt_x86_isa</c>). Default builds (no explicit <c>--cpu</c>/<c>--features</c>) keep AVX-encoded classes and Vector256/512 disabled to match
/// NativeAOT's default x86-64-v2 observability; explicit wide targets (<c>x86-64-v3</c>, <c>x86-64-v4</c>, <c>native</c>, <c>IlcInstructionSet</c>)
/// enable the matching classes (FunctionCodeGen.X86Avx.cs) and Vector256/512 acceleration.</item>
/// <item>arm64 (FunctionCodeGen.Arm64Isa.cs): AdvSimd and ArmBase (and their Arm64 classes) are supported, and Vector64 is accelerated; Aes, Sha1 and
/// Sha256 are tested at run time (<c>csrt_arm64_isa</c>), as are Crc32, Dp and Rdm on Linux, which NativeAOT's macOS baseline (Apple M1) fixes as
/// supported. Sha3 and Sm4 stay disabled on default ARM64 builds (matching NativeAOT's baseline) and are enabled via explicit <c>--cpu</c>/<c>--features</c>/<c>IlcInstructionSet</c>. Sve, Sve2 and the rest are unsupported.</item>
/// <item>wasm32 (FunctionCodeGen.WasmIsa.cs): every class unsupported by default; explicit <c>+simd128</c> (<c>IlcInstructionSet=simd128</c>) enables
/// Vector128, Vector&lt;T&gt;, and PackedSimd.</item>
/// </list>
/// A supported class's members lower to the instruction .NET emits (an LLVM x86 intrinsic, or generic IR that LLVM selects to it), so results
/// are the hardware's, bit for bit; a member of an unsupported class throws PlatformNotSupportedException, as in .NET. A supported member
/// without a lowering is an explicit diagnostic.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private enum IsaSupport { No, Yes, AtRunTime }

    private static bool s_isaX86, s_isaArm64, s_isaDarwin, s_isaWasmSimd128;
    private static HashSet<string> s_isaX86Static = [];
    private static Dictionary<string, IsaSupport> s_isaRuntimeOverride = new(StringComparer.Ordinal);

    /// <summary>The bit of <c>csrt_x86_isa()</c> for the classes NativeAOT tests at run time.</summary>
    private static int X86RuntimeIsaBit(string isa) => isa switch { "Aes" or "Pclmulqdq" => 1, "Gfni" => 2, "X86Serialize" => 4, _ => 0 };

    /// <summary>The bit of <c>csrt_arm64_isa()</c> for the classes NativeAOT tests at run time on arm64 (Crc32, Dp and Rdm: not on macOS).</summary>
    private static int Arm64RuntimeIsaBit(string isa) => isa switch { "Aes" => 1, "Crc32" => 2, "Dp" => 4, "Rdm" => 8, "Sha1" => 16, "Sha256" => 32, "Sha3" => 64, "Sm4" => 128, _ => 0 };

    internal static void ConfigureIsa(TargetMachine target)
    {
        Vector64Accelerated = TargetHasVector64(target.Triple);
        (s_isaArm64, s_isaDarwin) = (target.IsAArch64, target.IsDarwin);
        s_isaX86 = target.IsX86_64;
        s_isaWasmSimd128 = target.IsWasm && target.HasWasmFeature("simd128");
        Vector128Accelerated = TargetHasVector128(target.Triple) || s_isaWasmSimd128;
        var wide = s_isaX86 && target.HasExplicitCpuOrFeatures;
        Vector256Accelerated = wide && target.HasX86Feature("avx2");
        Vector512Accelerated = wide && target.HasX86Feature("avx512f") && target.HasX86Feature("avx512cd")
            && target.HasX86Feature("avx512bw") && target.HasX86Feature("avx512dq") && target.HasX86Feature("avx512vl");
        VectorWidthBits = Vector256Accelerated ? 256 : 128;
        s_isaX86Static = !s_isaX86 ? [] :
        [
            "X86Base", "Sse", "Sse2",
            .. target.HasX86Feature("sse3") ? ["Sse3"] : Array.Empty<string>(),
            .. target.HasX86Feature("ssse3") ? ["Ssse3"] : Array.Empty<string>(),
            .. target.HasX86Feature("sse4.1") ? ["Sse41"] : Array.Empty<string>(),
            .. target.HasX86Feature("sse4.2") ? ["Sse42"] : Array.Empty<string>(),
            .. target.HasX86Feature("popcnt") ? ["Popcnt"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("lzcnt") ? ["Lzcnt"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("bmi") ? ["Bmi1"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("bmi2") ? ["Bmi2"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("fma") ? ["Fma"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx") ? ["Avx"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx2") ? ["Avx2"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512f") ? ["Avx512F"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512cd") ? ["Avx512CD"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512bw") ? ["Avx512BW"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512dq") ? ["Avx512DQ"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512vl") ? ["Avx512VL"] : Array.Empty<string>(),
            .. wide && target.HasX86Feature("avx512vbmi") ? ["Avx512Vbmi"] : Array.Empty<string>(),
        ];
        s_isaRuntimeOverride = [];
        if (!target.HasExplicitCpuOrFeatures)
        {
            if (s_isaArm64)
            {
                s_isaRuntimeOverride["Sha3"] = IsaSupport.No;
                s_isaRuntimeOverride["Sm4"] = IsaSupport.No;
            }
            return;
        }
        (string Isa, string Feature)[] pairs = s_isaX86
            ? [("Aes", "aes"), ("Pclmulqdq", "pclmul"), ("Gfni", "gfni"), ("X86Serialize", "serialize")]
            : s_isaArm64
                ? [("Aes", "aes"), ("Crc32", "crc"), ("Dp", "dotprod"), ("Rdm", "rdm"), ("Sha1", "sha2"), ("Sha256", "sha2"), ("Sha3", "sha3"), ("Sm4", "sm4")]
                : [];
        foreach (var (isa, feature) in pairs)
        {
            if (target.ExplicitFeatureState(feature) is { } explicitState)
                s_isaRuntimeOverride[isa] = explicitState ? IsaSupport.Yes : IsaSupport.No;
            else if (!target.OptimisticIsa && !(s_isaArm64 && s_isaDarwin && isa is "Crc32" or "Dp" or "Rdm"))
                s_isaRuntimeOverride[isa] = IsaSupport.No;
        }
    }

    /// <summary>The outermost class of an ISA class (Sse2 for Sse2.X64), whether only X64/Arm64/VL nested classes sit in between, and whether VL is present.</summary>
    private static (string Isa, bool OnlySupportedNested, bool HasVl) IsaOf(INamedTypeSymbol type)
    {
        var onlySupported = true;
        var hasVl = false;
        while (type.ContainingType is { } outer)
        {
            if (type.Name == "VL") hasVl = true;
            else if (type.Name is not ("X64" or "Arm64")) onlySupported = false;
            type = outer;
        }
        return (type.Name, onlySupported, hasVl);
    }

    private static IsaSupport IsaSupportOf(INamedTypeSymbol type)
    {
        if (!s_isaX86 && !s_isaArm64 && !s_isaWasmSimd128 || !IsHardwareIntrinsicClass(type)) return IsaSupport.No;
        var outer = type;
        while (outer.ContainingType is { } containing) outer = containing;
        var (isa, onlySupported, hasVl) = IsaOf(type);
        var ns = outer.ContainingNamespace?.Name;
        if (ns == "Wasm")
            return s_isaWasmSimd128 && onlySupported && !hasVl && isa == "PackedSimd" ? IsaSupport.Yes : IsaSupport.No;
        if (ns != (s_isaX86 ? "X86" : s_isaArm64 ? "Arm" : null)) return IsaSupport.No;
        if (s_isaArm64)
            return !onlySupported || hasVl ? IsaSupport.No
                : s_isaRuntimeOverride.TryGetValue(isa, out var armOverride) ? armOverride
                : isa is "AdvSimd" or "ArmBase" || s_isaDarwin && isa is "Crc32" or "Dp" or "Rdm" ? IsaSupport.Yes
                : Arm64RuntimeIsaBit(isa) != 0 ? IsaSupport.AtRunTime : IsaSupport.No;
        if (!onlySupported) return IsaSupport.No; // V256 / V512 nested classes stay unsupported
        if (hasVl)
            return s_isaX86Static.Contains(isa) && s_isaX86Static.Contains("Avx512VL") ? IsaSupport.Yes : IsaSupport.No;
        if (s_isaX86Static.Contains(isa)) return IsaSupport.Yes;
        if (s_isaRuntimeOverride.TryGetValue(isa, out var x86Override)) return x86Override;
        return X86RuntimeIsaBit(isa) != 0 ? IsaSupport.AtRunTime : IsaSupport.No;
    }

    /// <summary><c>X.IsSupported</c> as a compile-time constant, or null when it is tested at run time.</summary>
    internal static bool? IsaSupportedConstant(INamedTypeSymbol type) => IsaSupportOf(type) switch
    {
        IsaSupport.Yes => true,
        IsaSupport.No => false,
        _ => null,
    };

    private LLVMValueRef IsaSupportedValue(INamedTypeSymbol type)
    {
        if (IsaSupportedConstant(type) is { } constant) return constant ? L.True : L.False;
        var flags = CallRuntime(s_isaX86 ? "csrt_x86_isa" : "csrt_arm64_isa", L.I32, []);
        var bit = s_isaX86 ? X86RuntimeIsaBit(IsaOf(type).Isa) : Arm64RuntimeIsaBit(IsaOf(type).Isa);
        return _b.ICmp(LLVMIntPredicate.NE, _b.BinOp(LLVMOpcode.And, flags, L.ConstInt(L.I32, bit)), L.ConstInt(L.I32, 0));
    }

    /// <summary>A call of an ISA class's member (both front-ends), or null for other methods.</summary>
    private LLVMValueRef? TryIsaCall(IInvocationOperation inv, IMethodSymbol target)
    {
        if (!target.IsStatic || !IsHardwareIntrinsicClass(target.ContainingType)) return null;
        if (target.Name == "get_IsSupported" && target.Parameters.IsEmpty) return IsaSupportedValue(target.ContainingType);
        var arguments = inv.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => EmitArgument(a, target)).ToArray();
        if (IsaSupportOf(target.ContainingType) == IsaSupport.No)
        {
            // As .NET: a member of an unsupported instruction set throws (the framework never calls one: its IsSupported guards are folded).
            ThrowNewLibraryException(_m.Compilation.GetTypeByMetadataName("System.PlatformNotSupportedException")!, "Operation is not supported on this platform.");
            _b.PositionAtEnd(NewBlock("isa.unreachable"));
            return target.ReturnsVoid ? default : Native.LLVMGetPoison(T.Value(S(target.ReturnType)));
        }
        return (s_isaX86 ? EmitX86Isa(target, arguments, inv) : s_isaArm64 ? EmitArmIsa(target, arguments, inv) : EmitWasmIsa(target, arguments, inv)) ?? throw UnsupportedIsaMember(target, inv);
    }

    private static Exception UnsupportedIsaMember(IMethodSymbol target, IOperation at) =>
        CompileError.Unsupported($"'{target}' (the {(s_isaX86 ? "x86" : s_isaArm64 ? "arm64" : "wasm")} instruction-set classes are lowered for the members the framework's vector paths use)", at);

    private LLVMTypeRef VecType(LLVMTypeRef element, int count) => Native.LLVMVectorType(element, (uint)count);

    /// <summary>An LLVM x86 intrinsic on the given operands (the instruction .NET emits for the member).</summary>
    private LLVMValueRef X86Intrinsic(string name, LLVMTypeRef ret, params LLVMValueRef[] args)
    {
        var f = _m.Intrinsic(name, ret, [.. args.Select(a => a.Type)]);
        return _b.Call(f.Type, f.Fn, args);
    }

    /// <summary>The value of an immediate operand (.NET's [ConstantExpected] byte), when it is a constant here.</summary>
    private static int? ConstantImmediate(LLVMValueRef value) =>
        Native.LLVMIsAConstantInt(value).Handle != IntPtr.Zero ? (int)(Native.LLVMConstIntGetZExtValue(value) & 0xFF) : null;

    private LLVMValueRef ShuffleConst(LLVMValueRef a, LLVMValueRef b, ReadOnlySpan<int> mask)
    {
        var values = new LLVMValueRef[mask.Length];
        for (var i = 0; i < mask.Length; i++) values[i] = L.ConstInt(L.I32, mask[i]);
        return _b.ShuffleVector(a, b, Native.LLVMConstVector(values, (uint)mask.Length));
    }

    private LLVMValueRef? EmitX86Isa(IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var (isa, _, _) = IsaOf(target.ContainingType);
        if (isa is "Lzcnt" or "Bmi1" or "Bmi2" or "Fma")
            return EmitX86WideIsa(isa, target, a, at);
        if (isa is "Avx" or "Avx2" or "Avx512F" or "Avx512CD" or "Avx512BW" or "Avx512DQ" or "Avx512Vbmi")
        {
            if (EmitX86WideIsa(isa, target, a, at) is { } wideRes) return wideRes;
            // 128-bit .VL / Avx / Avx2 calls without a wide-specific lowering reuse the existing 128-bit SSE lowering below.
        }
        var name = target.Name;
        var parameters = target.Parameters;
        SimdElement? ElementAt(ITypeSymbol type) => S(type) is INamedTypeSymbol { Name: "Vector128", Arity: 1 } v && InIntrinsicsNamespace(v) ? ElementOf(v.TypeArguments[0], at) : null;
        SimdElement? PointeeAt(ITypeSymbol type) => S(type) is IPointerTypeSymbol { PointedAtType: var p } && p.SpecialType != SpecialType.System_Void ? ElementOf(p, at) : null;
        var vectorParameters = parameters.Select(p => ElementAt(p.Type)).ToArray();
        var first = vectorParameters.FirstOrDefault(v => v is not null);
        var result = target.ReturnsVoid ? null : ElementAt(target.ReturnType);
        var e = first ?? result ?? (parameters.Length > 0 ? PointeeAt(parameters[0].Type) : null);
        var v16i8 = VecType(L.I8, 16);
        var v8i16 = VecType(L.I16, 8);
        var v4i32 = VecType(L.I32, 4);
        var v2i64 = VecType(L.I64, 2);
        var v4f32 = VecType(L.F32, 4);
        var v2f64 = VecType(L.F64, 2);
        LLVMValueRef Typed(int i, SimdElement el) => View(a[i], el);
        LLVMValueRef AsVec(int i, LLVMTypeRef type) => _b.Cast(LLVMOpcode.BitCast, a[i], type);
        LLVMValueRef Intrinsic(string intrinsic, LLVMTypeRef ret, params LLVMValueRef[] args) => Raw(X86Intrinsic(intrinsic, ret, args));
        LLVMValueRef Mask(LLVMValueRef lanes, SimdElement el) => Raw(_b.Cast(LLVMOpcode.SExt, lanes, IntVectorOf(el)));
        int? Immediate(int i) => ConstantImmediate(a[i]);
        string Bits(SimdElement el) => el.Bits switch { 8 => "b", 16 => "w", 32 => "d", _ => "q" };

        // X86Base, Popcnt, Sse42.Crc32 (scalars), the dynamic classes
        switch (isa, name)
        {
            case ("X86Base", "CpuId") when a.Length == 3: // the internal CpuId(int* registers, leaf, subleaf)
                CallRuntime("csrt_x86_cpuid", L.Void, [L.I32, L.I32, L.Ptr], a[1], a[2], a[0]);
                return default(LLVMValueRef);
            case ("X86Base", "DivRem") when a.Length == 3:
                return X86DivRem(target, a);
            case ("X86Base", "BigMul") when a.Length == 2: // (Lower, Upper) of the full product (mul / imul)
            {
                var signed = target.Parameters[0].Type.SpecialType == SpecialType.System_Int64;
                var wide = L.IntType(128);
                var product = _b.BinOp(LLVMOpcode.Mul, _b.Cast(signed ? LLVMOpcode.SExt : LLVMOpcode.ZExt, a[0], wide), _b.Cast(signed ? LLVMOpcode.SExt : LLVMOpcode.ZExt, a[1], wide));
                var pair = Native.LLVMGetPoison(T.Storage(S(target.ReturnType)));
                pair = _b.InsertValue(pair, _b.Cast(LLVMOpcode.Trunc, product, L.I64), 0);
                return _b.InsertValue(pair, _b.Cast(LLVMOpcode.Trunc, _b.BinOp(LLVMOpcode.LShr, product, L.ConstInt(wide, 64)), L.I64), 1);
            }
            case ("X86Base", "CpuId"):
            {
                var registers = _allocas.Alloca(LlvmContext.Array(L.I32, 4), "cpuid");
                CallRuntime("csrt_x86_cpuid", L.Void, [L.I32, L.I32, L.Ptr], a[0], a[1], registers);
                var tuple = (INamedTypeSymbol)S(target.ReturnType);
                var value = Native.LLVMGetPoison(T.Storage(tuple));
                for (var i = 0; i < 4; i++)
                    value = _b.InsertValue(value, _b.Load(L.I32, _b.Gep(L.I32, registers, [L.ConstInt(L.I32, i)])), (uint)i);
                return value;
            }
            case ("X86Base", "Pause"):
            {
                var f = _m.Intrinsic("llvm.x86.sse2.pause", L.Void);
                _b.Call(f.Type, f.Fn, []);
                return default(LLVMValueRef);
            }
            case ("X86Base", "BitScanForward"): // never called with 0 by .NET (the instruction leaves its destination undefined then)
                return BitCountOf("cttz", a[0]);
            case ("X86Base", "BitScanReverse"):
                return _b.BinOp(LLVMOpcode.Xor, BitCountOf("ctlz", a[0]), L.ConstInt(a[0].Type, a[0].Type.IntWidth - 1));
            case ("Popcnt", "PopCount"):
                return BitCountOf("ctpop", a[0]);
            case ("Sse42", "Crc32"):
            {
                var data = a[1];
                var width = data.Type.IntWidth;
                return width == 64
                    ? X86Intrinsic("llvm.x86.sse42.crc32.64.64", L.I64, a[0], data)
                    : X86Intrinsic($"llvm.x86.sse42.crc32.32.{width}", L.I32, a[0], data);
            }
            case ("Sse", "StoreFence") or ("Sse2", "LoadFence" or "MemoryFence"):
            {
                var f = _m.Intrinsic(name switch { "StoreFence" => "llvm.x86.sse.sfence", "LoadFence" => "llvm.x86.sse2.lfence", _ => "llvm.x86.sse2.mfence" }, L.Void);
                _b.Call(f.Type, f.Fn, []);
                return default(LLVMValueRef);
            }
            case ("Sse", "Prefetch0" or "Prefetch1" or "Prefetch2" or "PrefetchNonTemporal"):
            {
                var locality = name switch { "Prefetch0" => 3, "Prefetch1" => 2, "Prefetch2" => 1, _ => 0 };
                var f = _m.Intrinsic("llvm.prefetch.p0", L.Void, L.Ptr, L.I32, L.I32, L.I32);
                _b.Call(f.Type, f.Fn, [a[0], L.ConstInt(L.I32, 0), L.ConstInt(L.I32, locality), L.ConstInt(L.I32, 1)]);
                return default(LLVMValueRef);
            }
            case ("Aes" or "Pclmulqdq" or "Gfni" or "X86Serialize", _):
                return EmitRuntimeIsa(isa, name, target, a, at);
        }
        if (e is not { } el0) return null;
        var el = el0;
        var vector = VectorOf(el);

        switch (name)
        {
            // --- loads and stores ---
            case "LoadVector128" or "LoadAlignedVector128" or "LoadDquVector128" or "LoadAlignedVector128NonTemporal":
                return Load128(a[0]);
            case "LoadScalarVector128":
            {
                var pointee = PointeeAt(parameters[0].Type)!.Value;
                var scalar = _b.Load(pointee.Llvm, a[0]);
                Native.LLVMSetAlignment(scalar, 1);
                return Raw(_b.InsertElement(LlvmContext.Null(VectorOf(pointee)), scalar, L.ConstInt(L.I32, 0)));
            }
            case "LoadAndDuplicateToVector128":
            {
                var scalar = _b.Load(el.Llvm, a[0]);
                Native.LLVMSetAlignment(scalar, 1);
                return Raw(Splat(scalar, el));
            }
            case "Store" or "StoreAligned" or "StoreAlignedNonTemporal" when a.Length == 2 && a[1].Type == RawVector:
                Native.LLVMSetAlignment(_b.Store(a[1], a[0]), 1);
                return default(LLVMValueRef);
            case "StoreScalar" when a.Length == 2:
            {
                var lane = ElementAt(parameters[1].Type)!.Value;
                Native.LLVMSetAlignment(_b.Store(_b.ExtractElement(View(a[1], lane), L.ConstInt(L.I32, 0)), a[0]), 1);
                return default(LLVMValueRef);
            }
            case "StoreLow" or "StoreHigh" when a.Length == 2: // the lower or upper 8 bytes
            {
                var halves = _b.Cast(LLVMOpcode.BitCast, a[1], v2i64);
                Native.LLVMSetAlignment(_b.Store(_b.ExtractElement(halves, L.ConstInt(L.I32, name == "StoreLow" ? 0 : 1)), a[0]), 1);
                return default(LLVMValueRef);
            }
            case "StoreNonTemporal" when a.Length == 2 && a[1].Type.Kind == LLVMTypeKind.Integer:
                Native.LLVMSetAlignment(_b.Store(a[1], a[0]), 1);
                return default(LLVMValueRef);
            case "LoadLow" or "LoadHigh" when a.Length == 2: // the lower (upper) 8 bytes from memory, the other half kept
            {
                var halves = _b.Cast(LLVMOpcode.BitCast, a[0], v2i64);
                var loaded = _b.Load(L.I64, a[1]);
                Native.LLVMSetAlignment(loaded, 1);
                return Raw(_b.InsertElement(halves, loaded, L.ConstInt(L.I32, name == "LoadLow" ? 0 : 1)));
            }

            // --- bitwise and arithmetic ---
            case "And": return _b.BinOp(LLVMOpcode.And, a[0], a[1]);
            case "Or": return _b.BinOp(LLVMOpcode.Or, a[0], a[1]);
            case "Xor": return _b.BinOp(LLVMOpcode.Xor, a[0], a[1]);
            case "AndNot": return _b.BinOp(LLVMOpcode.And, _b.Not(a[0]), a[1]); // ~left & right (pandn), unlike Vector128.AndNot
            case "Add" when a.Length == 2: return Raw(_b.BinOp(el.IsFloat ? LLVMOpcode.FAdd : LLVMOpcode.Add, Typed(0, el), Typed(1, el)));
            case "Subtract" when a.Length == 2: return Raw(_b.BinOp(el.IsFloat ? LLVMOpcode.FSub : LLVMOpcode.Sub, Typed(0, el), Typed(1, el)));
            case "Multiply" when el.IsFloat: return Raw(_b.BinOp(LLVMOpcode.FMul, Typed(0, el), Typed(1, el)));
            case "Divide" when el.IsFloat: return Raw(_b.BinOp(LLVMOpcode.FDiv, Typed(0, el), Typed(1, el)));
            case "Sqrt" when el.IsFloat && a.Length == 1:
            {
                var f = _m.Intrinsic($"llvm.sqrt.v{el.Count}f{el.Bits}", vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, el)]));
            }
            case "AddScalar" or "SubtractScalar" or "MultiplyScalar" or "DivideScalar" when el.IsFloat:
            {
                var op = name switch { "AddScalar" => LLVMOpcode.FAdd, "SubtractScalar" => LLVMOpcode.FSub, "MultiplyScalar" => LLVMOpcode.FMul, _ => LLVMOpcode.FDiv };
                var zero = L.ConstInt(L.I32, 0);
                var lane = _b.BinOp(op, _b.ExtractElement(Typed(0, el), zero), _b.ExtractElement(Typed(1, el), zero));
                return Raw(_b.InsertElement(Typed(0, el), lane, zero));
            }
            case "MultiplyLow" when !el.IsFloat: return Raw(_b.BinOp(LLVMOpcode.Mul, Typed(0, el), Typed(1, el)));
            case "MultiplyHigh" when el.Bits == 16:
                return Intrinsic(el.IsSigned ? "llvm.x86.sse2.pmulh.w" : "llvm.x86.sse2.pmulhu.w", v8i16, Typed(0, el), Typed(1, el));
            case "Multiply" when el.Bits == 32 && !el.IsFloat: // pmuludq / pmuldq: lanes 0 and 2, widened, to two 64-bit products
            {
                var wide = VecType(L.I64, 2);
                LLVMValueRef Even(int i) => _b.Cast(el.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, ShuffleConst(Typed(i, el), Native.LLVMGetPoison(vector), [0, 2]), wide);
                return Raw(_b.BinOp(LLVMOpcode.Mul, Even(0), Even(1)));
            }
            case "MultiplyAddAdjacent" when el.Bits == 16:
                return Intrinsic("llvm.x86.sse2.pmadd.wd", v4i32, Typed(0, el), Typed(1, el));
            case "MultiplyAddAdjacent" when el.Bits == 8:
                return Intrinsic("llvm.x86.ssse3.pmadd.ub.sw.128", v8i16, AsVec(0, v16i8), AsVec(1, v16i8));
            case "MultiplyHighRoundScale": return Intrinsic("llvm.x86.ssse3.pmul.hr.sw.128", v8i16, Typed(0, el), Typed(1, el));
            case "SumAbsoluteDifferences": return Intrinsic("llvm.x86.sse2.psad.bw", v2i64, AsVec(0, v16i8), AsVec(1, v16i8));
            case "AddSaturate" or "SubtractSaturate" when !el.IsFloat:
            {
                var op = (el.IsSigned ? "s" : "u") + (name == "AddSaturate" ? "add" : "sub");
                var f = _m.Intrinsic($"llvm.{op}.sat.v{el.Count}i{el.Bits}", vector, vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, el), Typed(1, el)]));
            }
            case "Average": // (a + b + 1) >> 1 without overflow (pavgb / pavgw)
            {
                var wide = VecType(el.Bits == 8 ? L.I16 : L.I32, el.Count);
                var sum = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.Add, _b.Cast(LLVMOpcode.ZExt, Typed(0, el), wide), _b.Cast(LLVMOpcode.ZExt, Typed(1, el), wide)),
                    Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(el.Bits == 8 ? L.I16 : L.I32, 1), el.Count)], (uint)el.Count));
                var shifted = _b.BinOp(LLVMOpcode.LShr, sum, Native.LLVMConstVector([.. Enumerable.Repeat(L.ConstInt(el.Bits == 8 ? L.I16 : L.I32, 1), el.Count)], (uint)el.Count));
                return Raw(_b.Cast(LLVMOpcode.Trunc, shifted, vector));
            }
            case "Abs" when !el.IsFloat:
            {
                var f = _m.Intrinsic($"llvm.abs.v{el.Count}i{el.Bits}", vector, vector, L.I1);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, el), L.False])); // int.MinValue stays itself (as unsigned, its magnitude)
            }
            case "Sign": return Intrinsic($"llvm.x86.ssse3.psign.{Bits(el)}.128", vector, Typed(0, el), Typed(1, el));
            case "HorizontalAdd" or "HorizontalSubtract" or "HorizontalAddSaturate" or "HorizontalSubtractSaturate":
            {
                var add = name.StartsWith("HorizontalAdd", StringComparison.Ordinal);
                var intrinsic = el.IsFloat
                    ? $"llvm.x86.sse3.h{(add ? "add" : "sub")}.p{(el.Bits == 32 ? "s" : "d")}"
                    : $"llvm.x86.ssse3.ph{(add ? "add" : "sub")}.{(name.EndsWith("Saturate", StringComparison.Ordinal) ? "sw" : Bits(el))}.128";
                return Intrinsic(intrinsic, vector, Typed(0, el), Typed(1, el));
            }
            case "AddSubtract" when el.IsFloat: return Intrinsic($"llvm.x86.sse3.addsub.p{(el.Bits == 32 ? "s" : "d")}", vector, Typed(0, el), Typed(1, el));
            case "Min" or "Max" when !el.IsFloat:
                return IntMinMax(name == "Min", el, a[0], a[1]);
            case "Min" or "Max" or "MinScalar" or "MaxScalar" when el.IsFloat: // minps & co.: the second operand when either is NaN or both are zero
            {
                var scalar = name.EndsWith("Scalar", StringComparison.Ordinal);
                var op = name.StartsWith("Min", StringComparison.Ordinal) ? "min" : "max";
                var prefix = el.Bits == 32 ? "llvm.x86.sse" : "llvm.x86.sse2";
                return Intrinsic($"{prefix}.{op}.{(scalar ? "s" : "p")}{(el.Bits == 32 ? "s" : "d")}", vector, Typed(0, el), Typed(1, el));
            }
            case "Reciprocal" or "ReciprocalSqrt" when el.Bits == 32 && el.IsFloat && a.Length == 1: // the hardware's approximation, as .NET's
                return Intrinsic(name == "Reciprocal" ? "llvm.x86.sse.rcp.ps" : "llvm.x86.sse.rsqrt.ps", vector, Typed(0, el));

            // --- comparisons ---
            case "CompareEqual" when !el.IsFloat: return Mask(_b.ICmp(LLVMIntPredicate.EQ, Typed(0, el), Typed(1, el)), el);
            case "CompareGreaterThan" when !el.IsFloat: return Mask(_b.ICmp(LLVMIntPredicate.SGT, Typed(0, el), Typed(1, el)), el);
            case "CompareLessThan" when !el.IsFloat: return Mask(_b.ICmp(LLVMIntPredicate.SLT, Typed(0, el), Typed(1, el)), el);
            case "CompareEqual" or "CompareNotEqual" or "CompareGreaterThan" or "CompareGreaterThanOrEqual" or "CompareLessThan" or "CompareLessThanOrEqual"
                or "CompareNotGreaterThan" or "CompareNotGreaterThanOrEqual" or "CompareNotLessThan" or "CompareNotLessThanOrEqual"
                or "CompareOrdered" or "CompareUnordered" when el.IsFloat:
            {
                // cmpps/cmppd: the ordered predicates are false with a NaN, the "Not" ones (and not-equal) true
                var predicate = name switch
                {
                    "CompareEqual" => LLVMRealPredicate.OEQ, "CompareNotEqual" => LLVMRealPredicate.UNE,
                    "CompareGreaterThan" => LLVMRealPredicate.OGT, "CompareGreaterThanOrEqual" => LLVMRealPredicate.OGE,
                    "CompareLessThan" => LLVMRealPredicate.OLT, "CompareLessThanOrEqual" => LLVMRealPredicate.OLE,
                    "CompareNotGreaterThan" => LLVMRealPredicate.ULE, "CompareNotGreaterThanOrEqual" => LLVMRealPredicate.ULT,
                    "CompareNotLessThan" => LLVMRealPredicate.UGE, "CompareNotLessThanOrEqual" => LLVMRealPredicate.UGT,
                    "CompareOrdered" => LLVMRealPredicate.ORD, _ => LLVMRealPredicate.UNO,
                };
                return Mask(_b.FCmp(predicate, Typed(0, el), Typed(1, el)), el);
            }
            case "MoveMask" when el.IsFloat: return _b.Cast(LLVMOpcode.ZExt, MaskBits(a[0], el), L.I32);
            case "MoveMask": return _b.Cast(LLVMOpcode.ZExt, MaskBits(a[0], ElementOf(_m.Compilation.GetSpecialType(SpecialType.System_Byte), at)), L.I32);
            case "TestZ":
                return _b.ICmp(LLVMIntPredicate.NE, X86Intrinsic("llvm.x86.sse41.ptestz", L.I32, AsVec(0, v2i64), AsVec(1, v2i64)), L.ConstInt(L.I32, 0));
            case "TestC":
                return _b.ICmp(LLVMIntPredicate.NE, X86Intrinsic("llvm.x86.sse41.ptestc", L.I32, AsVec(0, v2i64), AsVec(1, v2i64)), L.ConstInt(L.I32, 0));
            case "TestNotZAndNotC":
                return _b.ICmp(LLVMIntPredicate.NE, X86Intrinsic("llvm.x86.sse41.ptestnzc", L.I32, AsVec(0, v2i64), AsVec(1, v2i64)), L.ConstInt(L.I32, 0));

            // --- shifts ---
            case "ShiftLeftLogical" or "ShiftRightLogical" or "ShiftRightArithmetic" when el.Bits >= 16:
            {
                var kind = name switch { "ShiftLeftLogical" => "psll", "ShiftRightLogical" => "psrl", _ => "psra" };
                var typed = View(a[0], ElementOf(el.Bits switch { 16 => Special(SpecialType.System_Int16), 32 => Special(SpecialType.System_Int32), _ => Special(SpecialType.System_Int64) }, at));
                if (a[1].Type == RawVector) // the count is the low 64 bits of a vector; a count above the width clears the lanes (fills with the sign)
                    return Intrinsic($"llvm.x86.sse2.{kind}.{Bits(el)}", typed.Type, typed, _b.Cast(LLVMOpcode.BitCast, a[1], typed.Type));
                return Intrinsic($"llvm.x86.sse2.{kind}i.{Bits(el)}", typed.Type, typed, _b.Cast(LLVMOpcode.ZExt, a[1], L.I32));
            }
            case "ShiftLeftLogical128BitLane" or "ShiftRightLogical128BitLane": // pslldq / psrldq: whole bytes, past 15 zero
            {
                var left = name.StartsWith("ShiftLeft", StringComparison.Ordinal);
                if (Immediate(1) is { } bytes)
                {
                    var zero = LlvmContext.Null(v16i8);
                    var source = AsVec(0, v16i8);
                    Span<int> mask = stackalloc int[16];
                    for (var i = 0; i < 16; i++)
                    {
                        var from = left ? i - bytes : i + bytes;
                        mask[i] = from is >= 0 and < 16 ? from : 16;
                    }
                    return Raw(ShuffleConst(source, zero, mask));
                }
                // Runtime byte count: mask to 0..15 before shifting i128 so LLVM never sees a poison shift >= 128,
                // then zero the result whenever the original unsigned byte count is >= 16.
                var count = a[1].Type == L.I32
                    ? _b.BinOp(LLVMOpcode.And, a[1], L.ConstInt(L.I32, 0xFF))
                    : _b.Cast(LLVMOpcode.ZExt, a[1], L.I32);
                var inRange = _b.ICmp(LLVMIntPredicate.ULT, count, L.ConstInt(L.I32, 16));
                var safeBytes = _b.Select(inRange, count, L.ConstInt(L.I32, 0));
                var i128 = L.IntType(128);
                var bitShift = _b.Cast(LLVMOpcode.ZExt, _b.BinOp(LLVMOpcode.Shl, safeBytes, L.ConstInt(L.I32, 3)), i128);
                var shifted = _b.BinOp(left ? LLVMOpcode.Shl : LLVMOpcode.LShr, _b.Cast(LLVMOpcode.BitCast, a[0], i128), bitShift);
                var masked = _b.Select(inRange, shifted, LlvmContext.Null(i128));
                return _b.Cast(LLVMOpcode.BitCast, masked, RawVector);
            }

            // --- shuffles, unpacks, packs, blends ---
            case "UnpackLow" or "UnpackHigh":
            {
                var start = name == "UnpackLow" ? 0 : el.Count / 2;
                Span<int> mask = stackalloc int[el.Count];
                for (var i = 0; i < el.Count; i++) mask[i] = (i % 2 == 0 ? 0 : el.Count) + start + i / 2;
                return Raw(ShuffleConst(Typed(0, el), Typed(1, el), mask));
            }
            case "Shuffle" when a.Length == 2 && a[1].Type == RawVector && el.Bits == 8: // pshufb: a control byte with its high bit set gives zero
                return Intrinsic("llvm.x86.ssse3.pshuf.b.128", v16i8, AsVec(0, v16i8), AsVec(1, v16i8));
            case "Shuffle" when a.Length == 2 && el.Bits == 32 && !el.IsFloat: // pshufd
                return Raw(PermuteByControl(Typed(0, el), Typed(0, el), a[1], el.Count, i => (i, 2 * i, 3)));
            case "ShuffleLow" or "ShuffleHigh" when el.Bits == 16: // pshuflw / pshufhw: four lanes permuted, the other four kept
            {
                var low = name == "ShuffleLow";
                return Raw(PermuteByControl(Typed(0, el), Typed(0, el), a[1], 8, i => (low ? i < 4 : i >= 4) ? (i, 2 * (i % 4), 3) : (i, -1, 0), low ? 0 : 4));
            }
            case "Shuffle" when a.Length == 3 && el.IsFloat && el.Bits == 32: // shufps: two lanes of the left, two of the right
                return Raw(PermuteByControl(Typed(0, el), Typed(1, el), a[2], 4, i => (i, 2 * i, 3)));
            case "Shuffle" when a.Length == 3 && el.IsFloat && el.Bits == 64: // shufpd
                return Raw(PermuteByControl(Typed(0, el), Typed(1, el), a[2], 2, i => (i, i, 1)));
            case "AlignRight" when Immediate(2) is { } count: // palignr: (left:right) >> count bytes, zero past 31
            {
                Span<int> bothMask = stackalloc int[32];
                for (var i = 0; i < 32; i++) bothMask[i] = i;
                var both = ShuffleConst(AsVec(1, v16i8), AsVec(0, v16i8), bothMask);
                var zero = LlvmContext.Null(VecType(L.I8, 32));
                Span<int> shiftMask = stackalloc int[16];
                for (var i = 0; i < 16; i++) shiftMask[i] = i + count < 32 ? i + count : 32;
                return Raw(ShuffleConst(both, zero, shiftMask));
            }
            case "PackSignedSaturate":
                return el.Bits == 16 ? Intrinsic("llvm.x86.sse2.packsswb.128", v16i8, Typed(0, el), Typed(1, el))
                    : Intrinsic("llvm.x86.sse2.packssdw.128", v8i16, Typed(0, el), Typed(1, el));
            case "PackUnsignedSaturate":
                return el.Bits == 16 ? Intrinsic("llvm.x86.sse2.packuswb.128", v16i8, Typed(0, el), Typed(1, el))
                    : Intrinsic("llvm.x86.sse41.packusdw", v8i16, Typed(0, el), Typed(1, el));
            case "BlendVariable" when el.IsFloat: // blendvps / blendvpd: by each lane's sign bit
            {
                var lanes = IntVectorOf(el);
                var pick = _b.ICmp(LLVMIntPredicate.SLT, _b.Cast(LLVMOpcode.BitCast, a[2], lanes), LlvmContext.Null(lanes));
                return Raw(_b.Select(pick, Typed(1, el), Typed(0, el)));
            }
            case "BlendVariable": // pblendvb, for every integer element type: by each byte's high bit
            {
                var pick = _b.ICmp(LLVMIntPredicate.SLT, AsVec(2, v16i8), LlvmContext.Null(v16i8));
                return Raw(_b.Select(pick, AsVec(1, v16i8), AsVec(0, v16i8)));
            }
            case "Blend" when Immediate(2) is { } control && el.Bits >= 16: // pblendw / blendps / blendpd: bit i takes lane i from the right
            {
                Span<int> mask = stackalloc int[el.Count];
                for (var i = 0; i < el.Count; i++) mask[i] = (control >> i & 1) != 0 ? el.Count + i : i;
                return Raw(ShuffleConst(Typed(0, el), Typed(1, el), mask));
            }
            case "MoveScalar" when a.Length == 1: // movq: the low 64 bits, the upper zeroed
                return Raw(_b.InsertElement(LlvmContext.Null(v2i64), _b.ExtractElement(AsVec(0, v2i64), L.ConstInt(L.I32, 0)), L.ConstInt(L.I32, 0)));
            case "MoveScalar" when a.Length == 2 && el.IsFloat: // movss / movsd: lane 0 of the value, the rest of upper
                return Raw(_b.InsertElement(Typed(0, el), _b.ExtractElement(Typed(1, el), L.ConstInt(L.I32, 0)), L.ConstInt(L.I32, 0)));
            case "MoveHighToLow" when el.IsFloat: return Raw(ShuffleConst(Typed(0, el), Typed(1, el), [6, 7, 2, 3]));
            case "MoveLowToHigh" when el.IsFloat: return Raw(ShuffleConst(Typed(0, el), Typed(1, el), [0, 1, 4, 5]));
            case "MoveAndDuplicate" when el.Bits == 64: return Raw(ShuffleConst(Typed(0, el), Typed(0, el), [0, 0]));
            case "MoveLowAndDuplicate" when el.Bits == 32: return Raw(ShuffleConst(Typed(0, el), Typed(0, el), [0, 0, 2, 2]));
            case "MoveHighAndDuplicate" when el.Bits == 32: return Raw(ShuffleConst(Typed(0, el), Typed(0, el), [1, 1, 3, 3]));
            case "MinHorizontal": return Intrinsic("llvm.x86.sse41.phminposuw", v8i16, Typed(0, el));

            // --- lanes and conversions ---
            case "Extract" when !el.IsFloat || el.Bits == 32: // pextrb/w/d/q (extractps: the float's bits as a float): the index wraps
                return _b.ExtractElement(Typed(0, el), _b.BinOp(LLVMOpcode.And, _b.Cast(LLVMOpcode.ZExt, a[1], L.I32), L.ConstInt(L.I32, el.Count - 1)));
            case "Insert" when !el.IsFloat && a.Length == 3:
                return Raw(_b.InsertElement(Typed(0, el), a[1], _b.BinOp(LLVMOpcode.And, _b.Cast(LLVMOpcode.ZExt, a[2], L.I32), L.ConstInt(L.I32, el.Count - 1))));
            case "ConvertToInt32" or "ConvertToUInt32" or "ConvertToInt64" or "ConvertToUInt64" when !el.IsFloat: // movd / movq: lane 0
                return _b.ExtractElement(Typed(0, el), L.ConstInt(L.I32, 0));
            case "ConvertScalarToVector128Int32" or "ConvertScalarToVector128UInt32" or "ConvertScalarToVector128Int64" or "ConvertScalarToVector128UInt64":
                return Raw(_b.InsertElement(LlvmContext.Null(vector), a[0], L.ConstInt(L.I32, 0)));
            case "ConvertToInt32WithTruncation" or "ConvertToInt64WithTruncation" or "ConvertToInt32" or "ConvertToInt64" when el.IsFloat:
            {
                // cvt(t)ss2si / cvt(t)sd2si: NaN and out-of-range give the integer's minimum; the non-truncating ones round to nearest even
                var wide = name.Contains("Int64", StringComparison.Ordinal);
                var truncate = name.EndsWith("WithTruncation", StringComparison.Ordinal);
                var intrinsic = (el.Bits == 32 ? "llvm.x86.sse.cvt" : "llvm.x86.sse2.cvt") + (truncate ? "t" : "") + (el.Bits == 32 ? "ss2si" : "sd2si") + (wide ? "64" : "");
                return X86Intrinsic(intrinsic, wide ? L.I64 : L.I32, Typed(0, el));
            }
            case "ConvertToVector128Int32WithTruncation" when el.IsFloat:
                return Intrinsic(el.Bits == 32 ? "llvm.x86.sse2.cvttps2dq" : "llvm.x86.sse2.cvttpd2dq", v4i32, Typed(0, el));
            case "ConvertToVector128Int32" when el.IsFloat:
                return Intrinsic(el.Bits == 32 ? "llvm.x86.sse2.cvtps2dq" : "llvm.x86.sse2.cvtpd2dq", v4i32, Typed(0, el));
            case "ConvertToVector128Single" when el.Bits == 32 && !el.IsFloat: return Raw(_b.Cast(LLVMOpcode.SIToFP, Typed(0, el), v4f32));
            case "ConvertToVector128Double" when el.Bits == 32: // the lower two lanes
            {
                var low = ShuffleConst(Typed(0, el), Native.LLVMGetPoison(vector), [0, 1]);
                return Raw(_b.Cast(el.IsFloat ? LLVMOpcode.FPExt : LLVMOpcode.SIToFP, low, v2f64));
            }
            case "ConvertToVector128Int16" or "ConvertToVector128Int32" or "ConvertToVector128Int64" or "ConvertToVector128UInt16"
                or "ConvertToVector128UInt32" or "ConvertToVector128UInt64" when result is { } wide && !el.IsFloat: // pmovzx / pmovsx: the lowest lanes, widened
            {
                // (from a vector, or from memory: the lanes the widening reads)
                if (first is null) el = PointeeAt(parameters[0].Type) ?? el;
                vector = VectorOf(el);
                var source = first is null ? null : (LLVMValueRef?)Typed(0, el);
                var count = 128 / wide.Bits;
                LLVMValueRef narrow;
                if (source is { } s)
                {
                    Span<int> mask = stackalloc int[count];
                    for (var i = 0; i < count; i++) mask[i] = i;
                    narrow = ShuffleConst(s, Native.LLVMGetPoison(vector), mask);
                }
                else
                {
                    var load = _b.Load(VecType(el.Llvm, count), a[0]);
                    Native.LLVMSetAlignment(load, 1);
                    narrow = load;
                }
                return Raw(_b.Cast(el.IsSigned ? LLVMOpcode.SExt : LLVMOpcode.ZExt, narrow, VectorOf(wide)));
            }
            case "Floor" or "Ceiling" or "RoundToNearestInteger" or "RoundToZero" or "RoundToNegativeInfinity" or "RoundToPositiveInfinity" or "RoundCurrentDirection"
                when el.IsFloat && a.Length == 1:
            {
                var op = name switch
                {
                    "Floor" or "RoundToNegativeInfinity" => "floor", "Ceiling" or "RoundToPositiveInfinity" => "ceil",
                    "RoundToZero" => "trunc", "RoundCurrentDirection" => "rint", _ => "roundeven",
                };
                var f = _m.Intrinsic($"llvm.{op}.v{el.Count}f{el.Bits}", vector, vector);
                return Raw(_b.Call(f.Type, f.Fn, [Typed(0, el)]));
            }
        }
        return null;
    }

    /// <summary>
    /// X86Base.DivRem (and X64's): (upper:lower) / divisor with div / idiv, as .NET emits it. Its callers (decimal, UInt128, BigInteger) keep
    /// the quotient in range and the divisor non-zero; the instruction itself faults otherwise.
    /// </summary>
    private LLVMValueRef X86DivRem(IMethodSymbol target, LLVMValueRef[] a)
    {
        var width = a[0].Type.IntWidth;
        var tuple = (INamedTypeSymbol)S(target.ReturnType);
        var signed = tuple.TypeArguments[0].SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_IntPtr;
        var integer = a[0].Type;
        var asmType = L.FunctionType(L.Struct(integer, integer), integer, integer, integer);
        ReadOnlySpan<byte> text = (signed, width == 64) switch
        {
            (true, true) => "idivq $4"u8,
            (true, false) => "idivl $4"u8,
            (false, true) => "divq $4"u8,
            (false, false) => "divl $4"u8,
        };
        ReadOnlySpan<byte> constraints = "={ax},={dx},0,1,r,~{dirflag},~{fpsr},~{flags}"u8;
        LLVMValueRef asm;
        unsafe
        {
            fixed (byte* t = text)
            fixed (byte* c = constraints)
                asm = Native.LLVMGetInlineAsm(asmType, t, (nuint)text.Length, c, (nuint)constraints.Length, 1, 0, 0, 0);
        }
        var both = _b.Call(asmType, asm, [a[0], a[1], a[2]]);
        var pair = Native.LLVMGetPoison(T.Storage(tuple));
        pair = _b.InsertValue(pair, _b.ExtractValue(both, 0), 0);
        return _b.InsertValue(pair, _b.ExtractValue(both, 1), 1);
    }

    private LLVMValueRef BitCountOf(string op, LLVMValueRef value)
    {
        var f = op == "ctpop" ? _m.Intrinsic($"llvm.ctpop.i{value.Type.IntWidth}", value.Type, value.Type) : _m.Intrinsic($"llvm.{op}.i{value.Type.IntWidth}", value.Type, value.Type, L.I1);
        // X86Base.BitScanForward/Reverse are only called with non-zero values (x86 bsf/bsr leaves destination undefined on 0);
        // passing is_zero_poison=true lets LLVM emit a single bsf/bsr without an extra test+cmov on x86-64-v2.
        return op == "ctpop" ? _b.Call(f.Type, f.Fn, [value]) : _b.Call(f.Type, f.Fn, [value, L.True]);
    }

    /// <summary>
    /// A shuffle whose lane <c>i</c> comes from <paramref name="left"/> (first half of the lanes) or <paramref name="right"/> (second half) at the
    /// index the control byte's bits select: <paramref name="field"/> gives (lane, bit offset, mask) or a negative offset to keep the lane as is
    /// (the offset field is relative to <paramref name="baseLane"/>). A constant control folds to one shufflevector; a run-time one picks lanes.
    /// </summary>
    private LLVMValueRef PermuteByControl(LLVMValueRef left, LLVMValueRef right, LLVMValueRef control, int count, Func<int, (int Lane, int Shift, int Mask)> field, int baseLane = 0)
    {
        var half = count / 2;
        LLVMValueRef SourceOf(int i) => i < half || left.Handle == right.Handle ? left : right;
        if (ConstantImmediate(control) is { } c)
        {
            Span<int> mask = stackalloc int[count];
            for (var i = 0; i < count; i++)
            {
                var (_, shift, bits) = field(i);
                if (shift < 0) { mask[i] = i; continue; }
                var index = baseLane + (c >> shift & bits);
                mask[i] = SourceOf(i).Handle == left.Handle ? index : count + index;
            }
            return ShuffleConst(left, right, mask);
        }
        var byteControl = _b.Cast(LLVMOpcode.ZExt, control, L.I32);
        var result = left;
        for (var i = 0; i < count; i++)
        {
            var (_, shift, bits) = field(i);
            if (shift < 0) continue;
            var index = _b.BinOp(LLVMOpcode.Add, _b.BinOp(LLVMOpcode.And, _b.BinOp(LLVMOpcode.LShr, byteControl, L.ConstInt(L.I32, shift)), L.ConstInt(L.I32, bits)), L.ConstInt(L.I32, baseLane));
            result = _b.InsertElement(result, _b.ExtractElement(SourceOf(i), index), L.ConstInt(L.I32, i));
        }
        return result;
    }

    /// <summary>
    /// Aes, Pclmulqdq, Gfni and X86Serialize, which NativeAOT tests at run time: their instructions are emitted in a small function with the
    /// feature enabled (the module's CPU may lack it), called only where the program's IsSupported test passed.
    /// </summary>
    private LLVMValueRef? EmitRuntimeIsa(string isa, string name, IMethodSymbol target, LLVMValueRef[] a, IOperation at)
    {
        var v16i8 = VecType(L.I8, 16);
        var v2i64 = VecType(L.I64, 2);
        int Imm(int i) => ConstantImmediate(a[i])
            ?? throw CompileError.Unsupported($"'{target}' with a control byte that is not a constant (as .NET requires for this instruction)", at);
        (string Intrinsic, string Feature, LLVMTypeRef Type, LLVMValueRef[] Args, int? Imm)? call = (isa, name, a.Length) switch
        {
            ("Aes", "Encrypt", 2) => ("llvm.x86.aesni.aesenc", "+aes", v2i64, new[] { a[0], a[1] }, (int?)null),
            ("Aes", "EncryptLast", 2) => ("llvm.x86.aesni.aesenclast", "+aes", v2i64, new[] { a[0], a[1] }, (int?)null),
            ("Aes", "Decrypt", 2) => ("llvm.x86.aesni.aesdec", "+aes", v2i64, new[] { a[0], a[1] }, (int?)null),
            ("Aes", "DecryptLast", 2) => ("llvm.x86.aesni.aesdeclast", "+aes", v2i64, new[] { a[0], a[1] }, (int?)null),
            ("Aes", "InverseMixColumns", 1) => ("llvm.x86.aesni.aesimc", "+aes", v2i64, new[] { a[0] }, (int?)null),
            ("Aes", "KeygenAssist", 2) => ("llvm.x86.aesni.aeskeygenassist", "+aes", v2i64, new[] { a[0] }, Imm(1)),
            ("Pclmulqdq", "CarrylessMultiply", 3) => ("llvm.x86.pclmulqdq", "+pclmul", v2i64, new[] { a[0], a[1] }, Imm(2)),
            ("Gfni", "GaloisFieldMultiply", 2) => ("llvm.x86.vgf2p8mulb.128", "+gfni", v16i8, new[] { a[0], a[1] }, (int?)null),
            ("Gfni", "GaloisFieldAffineTransform", 3) => ("llvm.x86.vgf2p8affineqb.128", "+gfni", v16i8, new[] { a[0], a[1] }, Imm(2)),
            ("Gfni", "GaloisFieldAffineTransformInverse", 3) => ("llvm.x86.vgf2p8affineinvqb.128", "+gfni", v16i8, new[] { a[0], a[1] }, Imm(2)),
            _ => null,
        };
        if (isa == "X86Serialize" && name == "Serialize" && a.Length == 0)
        {
            var helper = _m.FeatureHelper("csharpc.isa.serialize", "+serialize", L.Void, [], (b, fn) =>
            {
                var f = _m.Intrinsic("llvm.x86.serialize", L.Void);
                b.Call(f.Type, f.Fn, []);
                b.RetVoid();
            });
            _b.Call(helper.Type, helper.Fn, []);
            return default(LLVMValueRef);
        }
        if (call is not { } c) return null;
        var args = c.Args.Select(x => _b.Cast(LLVMOpcode.BitCast, x, c.Type)).ToArray();
        var helperName = $"csharpc.isa.{c.Intrinsic["llvm.x86.".Length..]}{(c.Imm is { } imm ? "." + imm : "")}";
        var fnHelper = _m.FeatureHelper(helperName, c.Feature, c.Type, [.. args.Select(x => x.Type)], (b, fn) =>
        {
            LLVMValueRef[] values = [.. Enumerable.Range(0, args.Length).Select(i => fn.Param((uint)i))];
            if (c.Imm is { } immediate) values = [.. values, L.ConstInt(L.I8, immediate)];
            var f = _m.Intrinsic(c.Intrinsic, c.Type, [.. values.Select(v => v.Type)]);
            b.Ret(b.Call(f.Type, f.Fn, values));
        });
        return Raw(_b.Call(fnHelper.Type, fnHelper.Fn, args));
    }
}
