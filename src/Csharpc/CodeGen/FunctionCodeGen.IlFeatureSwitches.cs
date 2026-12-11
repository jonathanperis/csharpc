using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Feature switches with a value fixed at compile time, folded in IL the way NativeAOT's ILCompiler does
/// (ILLink substitutions, [FeatureGuard]): `if (RuntimeFeature.IsDynamicCodeCompiled) ...` in
/// Microsoft.Extensions.DependencyInjection guards the Reflection.Emit-based resolver. Lowering is
/// flow-insensitive, so a guarded branch would otherwise be lowered (and the code it reaches compiled,
/// or reported as unsupported) although it can never run. The getter becomes its constant, a conditional
/// branch on it becomes a jump, and IL blocks no path reaches are not lowered.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>
    /// The compile-time value of a feature-switch getter, or null: a known switch, or (like ILCompiler's
    /// constant propagation) a static bool getter of an IL assembly whose body only forwards to one —
    /// `[FeatureGuard(typeof(RequiresDynamicCodeAttribute))] static bool CanCompileToIL =>
    /// RuntimeFeature.IsDynamicCodeSupported` in System.Linq.Expressions, without which Compile() would
    /// reach the LambdaCompiler (Reflection.Emit) and CallInstruction its ~20,000 generic fast paths.
    /// </summary>
    private bool? FeatureSwitchValue(IMethodSymbol method) => KnownFeatureSwitch(method) ?? TargetFeatureSwitch(method, _m.Types) ?? CoreIntrinsicConstant(method) ?? DisabledEventSourceIsEnabled(method) ?? _m.SubstitutedSwitch(method) ?? _m.FeatureSwitchDefinitionValue(method) ?? _m.ForwardingFeatureSwitch(method, 0);

    /// <summary>Target-constant platform/architecture bool queries (OperatingSystem.Is*, Environment.Is64BitProcess), matching NativeAOT's compile-time target folding.</summary>
    internal static bool? TargetFeatureSwitch(IMethodSymbol method, TypeMapper types)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod) return null;
        var target = types.Target;
        var owner = method.ContainingType.ToDisplayString();
        if (owner is "System.OperatingSystem" or "CsharpcCoreLib.OperatingSystemImpl")
            return method.Name switch
            {
                "IsWindows" => target.IsWindows,
                "IsLinux" => !target.IsWindows && !target.IsDarwin && !target.IsWasm,
                "IsMacOS" => target.IsDarwin,
                "IsWasi" => target.IsWasm,
                "IsBrowser" or "IsFreeBSD" or "IsAndroid" or "IsIOS" or "IsMacCatalyst" or "IsTvOS" or "IsWatchOS" => false,
                _ => null,
            };
        if (owner is "System.Environment" or "CsharpcCoreLib.EnvironmentImpl" && method.Name == "get_Is64BitProcess")
            return types.PointerSize == 8;
        return null;
    }

    /// <summary>Target-constant int/enum getters (IntPtr.Size, UIntPtr.Size, RuntimeInformation.ProcessArchitecture).</summary>
    internal static int? TargetIntFeatureSwitch(IMethodSymbol method, TypeMapper types)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod) return null;
        var target = types.Target;
        return (method.ContainingType.ToDisplayString(), method.Name) switch
        {
            ("System.IntPtr" or "System.UIntPtr" or "nint" or "nuint", "get_Size") => (int)types.PointerSize,
            ("System.Runtime.InteropServices.RuntimeInformation" or "CsharpcCoreLib.RuntimeInformationMembers", "get_ProcessArchitecture") =>
                target.IsX86_64 ? (int)System.Runtime.InteropServices.Architecture.X64
                : target.IsWasm ? (int)System.Runtime.InteropServices.Architecture.Wasm
                : target.IsAArch64 ? (int)System.Runtime.InteropServices.Architecture.Arm64
                : null,
            _ => null,
        };
    }

    /// <summary>Target-constant answer for RuntimeInformation.IsOSPlatform(OSPlatform.X).</summary>
    internal static bool? TargetOSPlatformValue(IMethodSymbol platformGetter, TargetMachine target)
    {
        if (!platformGetter.IsStatic || !platformGetter.Parameters.IsEmpty
            || platformGetter.ContainingType.ToDisplayString() is not ("System.Runtime.InteropServices.OSPlatform" or "CsharpcCoreLib.OSPlatformImpl"))
            return null;
        return platformGetter.Name switch
        {
            "get_Windows" => target.IsWindows,
            "get_Linux" => !target.IsWindows && !target.IsDarwin && !target.IsWasm,
            "get_OSX" => target.IsDarwin,
            "get_FreeBSD" => false,
            _ => null,
        };
    }

    internal static bool? TargetOSPlatformName(string platform, TargetMachine target) => platform.ToUpperInvariant() switch
    {
        "WINDOWS" => target.IsWindows,
        "LINUX" => !target.IsWindows && !target.IsDarwin && !target.IsWasm,
        "OSX" or "MACOS" => target.IsDarwin,
        "WASI" => target.IsWasm,
        "BROWSER" or "FREEBSD" or "ANDROID" or "IOS" or "MACCATALYST" or "TVOS" or "WATCHOS" => false,
        _ => null,
    };

    /// <summary>
    /// EventSource.IsEnabled() (each overload) when the program turns event sources off (EventSourceSupport=false, the file-based and PublishAot
    /// default): false, as CoreLib's ILLink.Substitutions.xml stubs it for ILCompiler. The framework guards its own events with it
    /// (`if (CDSCollectionETWBCLProvider.Log.IsEnabled()) ...` in ConcurrentBag), so what only an event writes is not lowered. (The receiver
    /// is still evaluated; the call, which reads two fields, is not made.)
    /// </summary>
    private bool? DisabledEventSourceIsEnabled(IMethodSymbol method) =>
        method is { Name: "IsEnabled", IsStatic: false, ContainingType: { Name: "EventSource" } owner }
        && Frontend.UpstreamSlice.RealNamespace(owner.ContainingNamespace?.ToDisplayString() ?? "") == "System.Diagnostics.Tracing"
        && _m.RuntimeConfig.Any(c => c.Key == "System.Diagnostics.Tracing.EventSource.IsSupported" && c.Value == "false")
            ? false : null;

    /// <summary>
    /// The corelib's compile-time constants about the program (CoreIntrinsics.HasNonStringResources, HasConverterResources): folded like a feature
    /// switch, so the code a false one guards (ResourceManager's object creation, TypeDescriptor) is not lowered at all.
    /// </summary>
    private bool? CoreIntrinsicConstant(IMethodSymbol method) =>
        method is { IsStatic: true, Parameters.IsEmpty: true, ContainingType.Name: "CoreIntrinsics" } && CoreLib.IsCoreLib(method)
            ? method.Name switch
            {
                "EventSourcesOnFor" when method.TypeArguments is [var stateMachine] => _m.DefaultEventSourcesOn && !IsCsharpcOwn(S(stateMachine)),
                "HasNonStringResources" => _m.HasNonStringResources(),
                "HasConverterResources" => _m.HasConverterResources(),
                "EventSourcesOn" => _m.DefaultEventSourcesOn,
                _ => null,
            }
            : null;

    internal static bool? KnownFeatureSwitch(IMethodSymbol method) =>
        (method.ContainingType.ToDisplayString(), method.Name) switch
        {
            // No code is generated at run time (as under NativeAOT): corelib/RuntimeServices.cs answers the same.
            ("System.Runtime.CompilerServices.RuntimeFeature", "get_IsDynamicCodeSupported" or "get_IsDynamicCodeCompiled") => false,
            // [FeatureSwitchDefinition("System.Linq.Expressions.CanEmitObjectArrayDelegate")], which NativeAOT's
            // targets set to false: the interpreter's delegates come from DynamicDelegateAugments
            // (corelib/Reflection/ObjectArrayDelegates.cs), not Reflection.Emit.
            ("System.Dynamic.Utils.DelegateHelpers", "get_CanEmitObjectArrayDelegate") => false,
            // No hot reload (no edits are applied to a native program): [FeatureSwitchDefinition
            // ("System.Reflection.Metadata.MetadataUpdater.IsSupported")], false under NativeAOT and in the
            // runtimeconfig PublishAot writes. RazorSlices' HotReloadService and others guard their handlers with it.
            ("System.Reflection.Metadata.MetadataUpdater", "get_IsSupported") => false,
            // csharpc has no QUIC: false, as .NET answers without MsQuic; the getter itself still runs and stops
            // the program where MsQuic is installed (IsCheckedFeatureGuard). Kestrel's UseQuic tests it on start.
            ("System.Net.Quic.QuicListener" or "System.Net.Quic.QuicConnection", "get_IsSupported") => false,
            // Sse2.IsSupported, AdvSimd.Arm64.IsSupported...: what NativeAOT compiles for the target (FunctionCodeGen.X86Isa.cs); null for
            // the classes it tests at run time (Aes, Gfni...), whose getter is then lowered to that test.
            (_, "get_IsSupported") when IsHardwareIntrinsicClass(method.ContainingType) => IsaSupportedConstant(method.ContainingType),
            // Vector128 and Vector<T> (16 bytes, NativeAOT's default) are on LLVM vectors where the target has a 128-bit unit
            // (FunctionCodeGen.Simd.cs), and Vector64 on arm64; Vector256/512 are not.
            ("System.Runtime.Intrinsics.Vector128" or "System.Numerics.Vector", "get_IsHardwareAccelerated") => Vector128Accelerated,
            ("System.Runtime.Intrinsics.Vector64", "get_IsHardwareAccelerated") => Vector64Accelerated,
            ("System.Runtime.Intrinsics.Vector256" or "System.Runtime.Intrinsics.Vector512", "get_IsHardwareAccelerated") => false,
            _ => null,
        };

    /// <summary>A known feature switch whose getter must still be called for its checks (it may throw).</summary>
    internal static bool IsCheckedFeatureGuard(IMethodSymbol method) =>
        method.Name == "get_IsSupported" && method.ContainingType.ToDisplayString() is "System.Net.Quic.QuicListener" or "System.Net.Quic.QuicConnection";

    private static bool IsHardwareIntrinsicClass(INamedTypeSymbol type)
    {
        var outer = type;
        while (outer.ContainingType is { } containing) outer = containing;
        return outer.ContainingNamespace?.ToDisplayString() is "System.Runtime.Intrinsics.X86" or "System.Runtime.Intrinsics.Arm" or "System.Runtime.Intrinsics.Wasm";
    }

    /// <summary>The value a conditional branch tests, when the instruction before it in its block is a constant.</summary>
    private bool? IlConstantCondition(IlBlock block, int index)
    {
        if (index <= block.First) return null;
        var previous = IlBody.Instructions[index - 1];
        switch (previous.OpCode)
        {
            case ILOpCode.Ldc_i4_0: return false;
            case ILOpCode.Ldc_i4_1: return true;
            // csc's guard around a dynamic call site's creation: csharpc binds the site, there is nothing to create.
            case ILOpCode.Ldsfld when IlIsDynamicGuard(previous.Token): return true;
            // All supported targets (x86_64, arm64, macos-arm64, windows-x64, wasm32) are little-endian.
            case ILOpCode.Ldsfld:
                try
                {
                    if (IlAssembly.ResolveMember(previous.Token, IlBody.Context) is IFieldSymbol { IsStatic: true, Name: "IsLittleEndian", ContainingType: { Name: "BitConverter", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
                        return true;
                }
                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
                return null;
            // `box T; isinst X; brtrue` once T is a known value type (Base64Helper's `decoder is Base64DecoderByte`): the branch it does not
            // take is not lowered, so the code only the other instantiation reaches is not compiled.
            case ILOpCode.Isinst when index - 2 >= block.First && IlBody.Instructions[index - 2].OpCode == ILOpCode.Box:
                try { return BoxedIsInstance(S(ResolveIlType(IlBody.Instructions[index - 2].Token)), S(ResolveIlType(previous.Token))); }
                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return null; }
            case ILOpCode.Ceq when index - 2 >= block.First
                && IlConstantIntAt(block, index - 2, out var ceqRightStart) is { } ceqR
                && ceqRightStart - 1 >= block.First
                && IlConstantIntAt(block, ceqRightStart - 1, out _) is { } ceqL:
                return ceqL == ceqR;
            case ILOpCode.Call or ILOpCode.Callvirt:
                try
                {
                    if (IlAssembly.ResolveMember(previous.Token, IlBody.Context) is not IMethodSymbol m) return null;
                    return IlTypeEqualityConstant(block, index - 1, m) ?? IlTypeQueryConstant(block, index - 1, m)
                        ?? IlTargetPlatformCondition(block, index - 1, m) ?? FeatureSwitchValue(m);
                }
                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return null; }
            default: return null;
        }
    }

    /// <summary>
    /// `typeof(A) == typeof(B)` / `!=` (ldtoken, GetTypeFromHandle, ldtoken, GetTypeFromHandle, op_Equality) with both types known: in a generic
    /// method lowered for one instantiation that is a constant, and the branch it guards is never lowered. This is what keeps
    /// `if (typeof(T) == typeof(string)) ... else general-path` from compiling the general path (and everything it reaches) for T = string, as
    /// ILCompiler's dead-branch elimination does; the framework's collections and formatting are full of it.
    /// </summary>
    private bool? IlTypeEqualityConstant(IlBlock block, int callIndex, IMethodSymbol equality)
    {
        if (equality is not { Name: "op_Equality" or "op_Inequality", ContainingType: { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            || callIndex - 4 < block.First) return null;
        var instructions = IlBody.Instructions;
        ITypeSymbol? TypeLoadedAt(int tokenIndex, int getIndex)
        {
            if (instructions[tokenIndex].OpCode != ILOpCode.Ldtoken || instructions[getIndex].OpCode != ILOpCode.Call) return null;
            var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(instructions[tokenIndex].Token);
            if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return null;
            if (IlAssembly.ResolveMember(instructions[getIndex].Token, IlBody.Context) is not IMethodSymbol { Name: "GetTypeFromHandle", ContainingType.Name: "Type" }) return null;
            return S(ResolveIlType(instructions[tokenIndex].Token));
        }
        if (TypeLoadedAt(callIndex - 4, callIndex - 3) is not { } left || TypeLoadedAt(callIndex - 2, callIndex - 1) is not { } right) return null;
        if (left is ITypeParameterSymbol || right is ITypeParameterSymbol) return null;
        var same = SymbolEqualityComparer.Default.Equals(left, right);
        // Shared generic code: a marker stands for any reference type, so two different types that name one are only known to differ when
        // one is a value type and the other a reference type.
        if (!same && (_m.IsCanonDependent(left) || _m.IsCanonDependent(right)) && left.IsReferenceType == right.IsReferenceType) return null;
        return equality.Name == "op_Equality" ? same : !same;
    }

    /// <summary>
    /// Whether the GetTypeFromHandle call at <paramref name="getIndex"/> is one of the two in a `typeof(A) == typeof(B)` whose only use is a
    /// branch folded at compile time (the equality's result is not kept anywhere else, so the Type objects need not exist).
    /// </summary>
    private bool IlTypeofFoldedAt(int getIndex)
    {
        if (_il?.CurrentBlock is not { } block) return false;
        var instructions = IlBody.Instructions;
        if (getIndex + 1 <= block.Last && instructions[getIndex + 1].OpCode is ILOpCode.Call or ILOpCode.Callvirt)
        {
            try
            {
                if (IlAssembly.ResolveMember(instructions[getIndex + 1].Token, IlBody.Context) is IMethodSymbol query
                    && IlTypeQueryConstant(block, getIndex + 1, query) is not null)
                    return true;
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
        }
        bool CallAt(int i) => i <= block.Last && instructions[i].OpCode == ILOpCode.Call;
        // the left operand's call (ldtoken; call; ldtoken; call; op_Equality; br) or the right one's (... call; op_Equality; br)
        var equalityIndex = CallAt(getIndex + 3) && instructions[getIndex + 1].OpCode == ILOpCode.Ldtoken && CallAt(getIndex + 2) ? getIndex + 3
            : CallAt(getIndex + 1) && getIndex - 3 >= block.First && instructions[getIndex - 1].OpCode == ILOpCode.Ldtoken ? getIndex + 1 : -1;
        if (equalityIndex < 0 || equalityIndex + 1 > block.Last) return false;
        try
        {
            return IlAssembly.ResolveMember(instructions[equalityIndex].Token, IlBody.Context) is IMethodSymbol { Name: "op_Equality" or "op_Inequality", ContainingType.Name: "Type" }
                && IlFoldedBranch(block, equalityIndex + 1) is not null;
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return false; }
    }

    /// <summary>`typeof(T).IsEnum` / `.IsValueType` (ldtoken, GetTypeFromHandle, callvirt) for a known T: a constant, like <see cref="IlTypeEqualityConstant"/>.</summary>
    private bool? IlTypeQueryConstant(IlBlock block, int callIndex, IMethodSymbol query)
    {
        if (query is not { Name: "get_IsEnum" or "get_IsValueType", ContainingType: { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            || callIndex - 2 < block.First) return null;
        var instructions = IlBody.Instructions;
        if (instructions[callIndex - 2].OpCode != ILOpCode.Ldtoken || instructions[callIndex - 1].OpCode != ILOpCode.Call) return null;
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(instructions[callIndex - 2].Token);
        if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return null;
        if (IlAssembly.ResolveMember(instructions[callIndex - 1].Token, IlBody.Context) is not IMethodSymbol { Name: "GetTypeFromHandle", ContainingType.Name: "Type" }) return null;
        var type = S(ResolveIlType(instructions[callIndex - 2].Token));
        if (type is ITypeParameterSymbol) return null;
        return query.Name == "get_IsEnum" ? type.TypeKind == TypeKind.Enum : type.IsValueType;
    }

    /// <summary>
    /// Target-constant platform checks with pure constant arguments: <c>RuntimeInformation.IsOSPlatform(OSPlatform.Windows)</c>,
    /// <c>OperatingSystem.IsOSPlatform("WINDOWS")</c>, and <c>OperatingSystem.Is*VersionAtLeast(c1, ...)</c> for non-target OSes.
    /// </summary>
    private bool? IlTargetPlatformCondition(IlBlock block, int callIndex, IMethodSymbol method)
    {
        if (!method.IsStatic) return null;
        var instructions = IlBody.Instructions;
        var owner = method.ContainingType.ToDisplayString();
        if (owner is "System.Runtime.InteropServices.RuntimeInformation" or "CsharpcCoreLib.RuntimeInformationMembers"
            && method.Name == "IsOSPlatform" && method.Parameters.Length == 1 && callIndex - 1 >= block.First
            && instructions[callIndex - 1].OpCode == ILOpCode.Call
            && IlAssembly.ResolveMember(instructions[callIndex - 1].Token, IlBody.Context) is IMethodSymbol getter)
            return TargetOSPlatformValue(getter, _m.Types.Target);
        if (owner is "System.OperatingSystem" or "CsharpcCoreLib.OperatingSystemImpl")
        {
            if (method.Name == "IsOSPlatform" && method.Parameters.Length == 1 && callIndex - 1 >= block.First
                && instructions[callIndex - 1].OpCode == ILOpCode.Ldstr)
                return TargetOSPlatformName(IlAssembly.UserString(instructions[callIndex - 1].Token), _m.Types.Target);
            bool alwaysFalse = method.Name switch
            {
                "IsWindowsVersionAtLeast" => !_m.Types.Target.IsWindows,
                "IsMacOSVersionAtLeast" => !_m.Types.Target.IsDarwin,
                "IsIOSVersionAtLeast" or "IsMacCatalystVersionAtLeast" or "IsTvOSVersionAtLeast"
                    or "IsWatchOSVersionAtLeast" or "IsAndroidVersionAtLeast" or "IsFreeBSDVersionAtLeast" => true,
                _ => false,
            };
            if (alwaysFalse && method.Parameters.Length > 0 && callIndex - method.Parameters.Length >= block.First)
            {
                for (var k = 1; k <= method.Parameters.Length; k++)
                    if (IlConstInt(instructions[callIndex - k]) is not >= 0) return null;
                return false;
            }
        }
        return null;
    }

    internal static int? IlConstInt(IlInstruction instr) => instr.OpCode switch
    {
        ILOpCode.Ldc_i4_m1 => -1,
        ILOpCode.Ldc_i4_0 => 0,
        ILOpCode.Ldc_i4_1 => 1,
        ILOpCode.Ldc_i4_2 => 2,
        ILOpCode.Ldc_i4_3 => 3,
        ILOpCode.Ldc_i4_4 => 4,
        ILOpCode.Ldc_i4_5 => 5,
        ILOpCode.Ldc_i4_6 => 6,
        ILOpCode.Ldc_i4_7 => 7,
        ILOpCode.Ldc_i4_8 => 8,
        ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4 => (int)instr.Int,
        _ => null,
    };

    /// <summary>
    /// An int32 constant pushed by the instruction sequence ending at <paramref name="endIndex"/> in <paramref name="block"/>:
    /// an integer literal, a compile-time SIMD <c>Count</c>/<c>ElementCount</c> property getter (including a constrained
    /// <c>ISimdVector&lt;TSelf, T&gt;.get_ElementCount</c>), or a compile-time int/bool feature-switch getter.
    /// </summary>
    private int? IlConstantIntAt(IlBlock block, int endIndex, out int startIndex)
    {
        startIndex = endIndex;
        if (endIndex < block.First) return null;
        var instructions = IlBody.Instructions;
        var ins = instructions[endIndex];
        if (IlConstInt(ins) is { } c) return c;
        if (ins.OpCode is ILOpCode.Call or ILOpCode.Callvirt)
        {
            try
            {
                if (IlAssembly.ResolveMember(ins.Token, IlBody.Context) is not IMethodSymbol { IsStatic: true, Parameters.IsEmpty: true } method)
                    return null;
                var hasConstrained = endIndex - 1 >= block.First && instructions[endIndex - 1].OpCode == ILOpCode.Constrained;
                if (ins.OpCode == ILOpCode.Call && method.Name is "get_ElementCount" or "get_Count")
                {
                    var vectorType = hasConstrained ? S(ResolveIlType(instructions[endIndex - 1].Token)) : S(method.ContainingType);
                    if (vectorType is INamedTypeSymbol { Arity: 1, ContainingType: null } named)
                    {
                        int? totalBits = named.Name switch
                        {
                            "Vector64" when InIntrinsicsNamespace(named) => 64,
                            "Vector128" when InIntrinsicsNamespace(named) => 128,
                            "Vector256" when InIntrinsicsNamespace(named) => 256,
                            "Vector512" when InIntrinsicsNamespace(named) => 512,
                            "Vector" when InNumericsNamespace(named) => 128,
                            _ => null,
                        };
                        int? elemBits = totalBits is not null
                            ? S(named.TypeArguments[0]).SpecialType switch
                            {
                                SpecialType.System_Byte or SpecialType.System_SByte => 8,
                                SpecialType.System_Int16 or SpecialType.System_UInt16 => 16,
                                SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 32,
                                SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double => 64,
                                SpecialType.System_IntPtr or SpecialType.System_UIntPtr => (int)T.PointerSize * 8,
                                _ => null,
                            }
                            : null;
                        if (totalBits is not null && elemBits is not null)
                        {
                            if (hasConstrained) startIndex = endIndex - 1;
                            return totalBits.Value / elemBits.Value;
                        }
                    }
                }
                if (!hasConstrained && !IsCheckedFeatureGuard(method))
                    return TargetIntFeatureSwitch(method, _m.Types) ?? _m.ConstantIntFeatureSwitch(method) ?? (FeatureSwitchValue(method) is { } b ? (b ? 1 : 0) : null);
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return null; }
        }
        return null;
    }

    /// <summary>
    /// For brtrue/brfalse on a constant, or a binary comparison branch over compile-time int32 constants
    /// (such as <c>ISimdVector.ElementCount</c> in CoreLib's <c>VectorMath</c> or folded feature switches): the block the branch always goes to.
    /// </summary>
    private int? IlFoldedBranch(IlBlock block, int index)
    {
        var instruction = IlBody.Instructions[index];
        if (instruction.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s)
        {
            if (IlConstantCondition(block, index) is not { } value) return null;
            var jumpsWhenTrue = instruction.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
            return value == jumpsWhenTrue ? instruction.Target : instruction.Next;
        }
        bool? taken = instruction.OpCode switch
        {
            ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s or ILOpCode.Bge or ILOpCode.Bge_s
                or ILOpCode.Bge_un or ILOpCode.Bge_un_s or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
                or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s or ILOpCode.Blt or ILOpCode.Blt_s
                or ILOpCode.Blt_un or ILOpCode.Blt_un_s
                when index - 1 >= block.First && IlConstantIntAt(block, index - 1, out var rightStart) is { } r
                     && rightStart - 1 >= block.First && IlConstantIntAt(block, rightStart - 1, out _) is { } l =>
                instruction.OpCode switch
                {
                    ILOpCode.Beq or ILOpCode.Beq_s => l == r,
                    ILOpCode.Bne_un or ILOpCode.Bne_un_s => l != r,
                    ILOpCode.Bge or ILOpCode.Bge_s => l >= r,
                    ILOpCode.Bge_un or ILOpCode.Bge_un_s => (uint)l >= (uint)r,
                    ILOpCode.Bgt or ILOpCode.Bgt_s => l > r,
                    ILOpCode.Bgt_un or ILOpCode.Bgt_un_s => (uint)l > (uint)r,
                    ILOpCode.Ble or ILOpCode.Ble_s => l <= r,
                    ILOpCode.Ble_un or ILOpCode.Ble_un_s => (uint)l <= (uint)r,
                    ILOpCode.Blt or ILOpCode.Blt_s => l < r,
                    ILOpCode.Blt_un or ILOpCode.Blt_un_s => (uint)l < (uint)r,
                    _ => (bool?)null,
                },
            _ => null,
        };
        return taken is { } branchTaken ? (branchTaken ? instruction.Target : instruction.Next) : null;
    }

    /// <summary>
    /// Block starts reachable from the entry and from every handler and filter (entered by exceptions),
    /// following folded branches only one way.
    /// </summary>
    private HashSet<int> IlReachableBlocks(IlState il)
    {
        var reachable = new HashSet<int>();
        var work = new Stack<int>();
        void Reach(int offset)
        {
            if (il.BlockAt.ContainsKey(offset) && reachable.Add(offset)) work.Push(offset);
        }
        Reach(il.Blocks[0].Start);
        foreach (var region in il.Body.Regions)
        {
            Reach(region.HandlerOffset);
            if (region.Kind == ExceptionRegionKind.Filter) Reach(region.FilterOffset);
        }
        while (work.Count > 0)
        {
            var block = il.BlockAt[work.Pop()];
            var last = IlBody.Instructions[block.Last];
            if (IlFoldedBranch(block, block.Last) is { } only)
            {
                Reach(only);
                continue;
            }
            if (last.Targets is { } targets) foreach (var t in targets) Reach(t);
            if (!IlDecoder.EndsBlock(last.OpCode)) Reach(block.End);
        }
        return reachable;
    }

    /// <summary>
    /// Target-constant platform call result evaluated during IL lowering (so its constant propagates across
    /// <c>dup</c>, <c>stloc</c>, <c>ceq</c>, and forward branches): <c>RuntimeInformation.IsOSPlatform(OSPlatform.X)</c>,
    /// <c>OperatingSystem.IsOSPlatform("...")</c>, and <c>OperatingSystem.Is*VersionAtLeast(nonNegConsts...)</c>.
    /// </summary>
    private bool? IlTargetPlatformCallConstant(IMethodSymbol method, IlEntry[] args)
    {
        if (!method.IsStatic) return null;
        if (_il?.CurrentBlock is { } block && IlTargetPlatformCondition(block, _ilIndex, method) is { } byPattern)
            return byPattern;
        var owner = method.ContainingType.ToDisplayString();
        if (owner is "System.OperatingSystem" or "CsharpcCoreLib.OperatingSystemImpl")
        {
            if (method.Name == "IsOSPlatform" && args is [{ Constant: string plat }])
                return TargetOSPlatformName(plat, _m.Types.Target);
            bool alwaysFalse = method.Name switch
            {
                "IsWindowsVersionAtLeast" => !_m.Types.Target.IsWindows,
                "IsMacOSVersionAtLeast" => !_m.Types.Target.IsDarwin,
                "IsIOSVersionAtLeast" or "IsMacCatalystVersionAtLeast" or "IsTvOSVersionAtLeast"
                    or "IsWatchOSVersionAtLeast" or "IsAndroidVersionAtLeast" or "IsFreeBSDVersionAtLeast" => true,
                _ => false,
            };
            if (alwaysFalse && args.Length > 0 && args.All(a => a.Constant is int v && v >= 0))
                return false;
        }
        return null;
    }

    /// <summary>Folds a binary comparison branch when the top two stack entries carry compile-time int32 constants.</summary>
    private static int? IlFoldedCompareStack(ILOpCode op, Stack<IlEntry> stack, IlInstruction instruction)
    {
        if (stack.Count < 2) return null;
        using var e = stack.GetEnumerator();
        if (!e.MoveNext() || e.Current is not { Kind: IlKind.Int32, Constant: int r }) return null;
        if (!e.MoveNext() || e.Current is not { Kind: IlKind.Int32, Constant: int l }) return null;
        bool? taken = op switch
        {
            ILOpCode.Beq or ILOpCode.Beq_s => l == r,
            ILOpCode.Bne_un or ILOpCode.Bne_un_s => l != r,
            ILOpCode.Bge or ILOpCode.Bge_s => l >= r,
            ILOpCode.Bge_un or ILOpCode.Bge_un_s => (uint)l >= (uint)r,
            ILOpCode.Bgt or ILOpCode.Bgt_s => l > r,
            ILOpCode.Bgt_un or ILOpCode.Bgt_un_s => (uint)l > (uint)r,
            ILOpCode.Ble or ILOpCode.Ble_s => l <= r,
            ILOpCode.Ble_un or ILOpCode.Ble_un_s => (uint)l <= (uint)r,
            ILOpCode.Blt or ILOpCode.Blt_s => l < r,
            ILOpCode.Blt_un or ILOpCode.Blt_un_s => (uint)l < (uint)r,
            _ => null,
        };
        return taken is { } branchTaken ? (branchTaken ? instruction.Target : instruction.Next) : null;
    }

    /// <summary>
    /// Marks every block reachable from any backward branch (<c>target &lt;= block.Start</c>) with
    /// <see cref="IlBlock.NoConstantCarry"/>. Any block not marked is guaranteed to have all reachable
    /// predecessors emitted before it in ascending offset order, so carried stack constants merge soundly.
    /// </summary>
    private static void MarkIlBackEdgeReachable(IlState il)
    {
        var work = new Stack<IlBlock>();
        void Mark(int offset)
        {
            if (il.BlockAt.TryGetValue(offset, out var b) && !b.NoConstantCarry)
            {
                b.NoConstantCarry = true;
                work.Push(b);
            }
        }
        foreach (var block in il.Blocks)
        {
            var last = il.Body.Instructions[block.Last];
            if (last.Targets is { } targets)
                foreach (var t in targets)
                    if (t <= block.Start) Mark(t);
        }
        while (work.Count > 0)
        {
            var block = work.Pop();
            var last = il.Body.Instructions[block.Last];
            if (last.Targets is { } targets)
                foreach (var t in targets) Mark(t);
            if (!IlDecoder.EndsBlock(last.OpCode)) Mark(block.End);
        }
    }

    /// <summary>Locals with exactly one <c>stloc</c>, no <c>ldloca</c>, and bool/int32/int32-enum type.</summary>
    private bool[] IlTrackableConstantLocals(IlState il)
    {
        var locals = il.Body.Locals;
        if (locals.IsEmpty) return [];
        var writes = new int[locals.Length];
        var bad = new bool[locals.Length];
        foreach (var ins in il.Body.Instructions)
        {
            switch (ins.OpCode)
            {
                case ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3:
                    writes[ins.OpCode - ILOpCode.Stloc_0]++;
                    break;
                case ILOpCode.Stloc_s or ILOpCode.Stloc:
                    writes[(int)ins.Int]++;
                    break;
                case ILOpCode.Ldloca_s or ILOpCode.Ldloca:
                    bad[(int)ins.Int] = true;
                    break;
            }
        }
        var trackable = new bool[locals.Length];
        for (var i = 0; i < locals.Length; i++)
        {
            if (bad[i] || writes[i] != 1 || locals[i].IsByRef) continue;
            var t = S(locals[i].Type);
            if (t.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32
                || t is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType.SpecialType: SpecialType.System_Int32 })
                trackable[i] = true;
        }
        return trackable;
    }
}
