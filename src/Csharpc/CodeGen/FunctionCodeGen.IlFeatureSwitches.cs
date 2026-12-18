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
    private bool? FeatureSwitchValue(IMethodSymbol method)
    {
        if (method.ReturnType.SpecialType != SpecialType.System_Boolean) return null;
        if (method is { Name: "EventSourcesOnFor", IsStatic: true, Parameters.IsEmpty: true, ContainingType.Name: "CoreIntrinsics" } && CoreLib.IsCoreLib(method))
            return CoreIntrinsicConstant(method);
        if (_m.FeatureSwitchCache.TryGetValue(method, out var cached)) return cached;
        return _m.FeatureSwitchCache[method] = KnownFeatureSwitch(method) ?? TargetFeatureSwitch(method, _m.Types)
            ?? CoreIntrinsicConstant(method) ?? DisabledEventSourceIsEnabled(method) ?? _m.SubstitutedSwitch(method)
            ?? _m.FeatureSwitchDefinitionValue(method) ?? _m.ForwardingFeatureSwitch(method, 0);
    }

    /// <summary>Target-constant platform/architecture bool queries (OperatingSystem.Is*, Environment.Is64BitProcess), matching NativeAOT's compile-time target folding.</summary>
    internal static bool? TargetFeatureSwitch(IMethodSymbol method, TypeMapper types)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod) return null;
        if (method.Name is not ("IsWindows" or "IsLinux" or "IsMacOS" or "IsWasi" or "IsBrowser" or "IsFreeBSD" or "IsAndroid" or "IsIOS" or "IsMacCatalyst" or "IsTvOS" or "IsWatchOS" or "get_Is64BitProcess"))
            return null;
        if (method.ContainingType.Name is not ("OperatingSystem" or "OperatingSystemImpl" or "Environment" or "EnvironmentImpl"))
            return null;
        var target = types.Target;
        var owner = method.ContainingType.ToDisplayString();
        if (owner is "System.OperatingSystem" or "CsharpcCoreLib.OperatingSystemImpl")
            return method.Name switch
            {
                "IsWindows" => target.IsWindows,
                "IsLinux" => !target.IsWindows && !target.IsDarwin && !target.IsWasm && !target.IsAndroid,
                "IsMacOS" => target.IsDarwin,
                "IsWasi" => target.IsWasm,
                "IsAndroid" => target.IsAndroid,
                "IsBrowser" or "IsFreeBSD" or "IsIOS" or "IsMacCatalyst" or "IsTvOS" or "IsWatchOS" => false,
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
        if (method.Name is not ("get_Size" or "get_ProcessArchitecture")) return null;
        if (method.ContainingType.Name is not ("IntPtr" or "UIntPtr" or "RuntimeInformation" or "RuntimeInformationMembers")) return null;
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
            || platformGetter.Name is not ("get_Windows" or "get_Linux" or "get_OSX" or "get_FreeBSD")
            || platformGetter.ContainingType.Name is not ("OSPlatform" or "OSPlatformImpl")
            || platformGetter.ContainingType.ToDisplayString() is not ("System.Runtime.InteropServices.OSPlatform" or "CsharpcCoreLib.OSPlatformImpl"))
            return null;
        return platformGetter.Name switch
        {
            "get_Windows" => target.IsWindows,
            "get_Linux" => !target.IsWindows && !target.IsDarwin && !target.IsWasm && !target.IsAndroid,
            "get_OSX" => target.IsDarwin,
            "get_FreeBSD" => false,
            _ => null,
        };
    }

    internal static bool? TargetOSPlatformName(string platform, TargetMachine target) => platform.ToUpperInvariant() switch
    {
        "WINDOWS" => target.IsWindows,
        "LINUX" => !target.IsWindows && !target.IsDarwin && !target.IsWasm && !target.IsAndroid,
        "OSX" or "MACOS" => target.IsDarwin,
        "WASI" => target.IsWasm,
        "ANDROID" => target.IsAndroid,
        "BROWSER" or "FREEBSD" or "IOS" or "MACCATALYST" or "TVOS" or "WATCHOS" => false,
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
    private bool? CoreIntrinsicConstant(IMethodSymbol method) => CoreIntrinsicConstant(_m, method);

    internal static bool? CoreIntrinsicConstant(ModuleCodeGen module, IMethodSymbol method) =>
        method is { IsStatic: true, Parameters.IsEmpty: true, ContainingType.Name: "CoreIntrinsics" } && CoreLib.IsCoreLib(method)
            ? method.Name switch
            {
                "EventSourcesOnFor" when method.TypeArguments is [var stateMachine] => module.DefaultEventSourcesOn && !IsCsharpcOwn(module.CoreLib.Map(stateMachine)),
                "HasNonStringResources" => module.HasNonStringResources(),
                "HasConverterResources" => module.HasConverterResources(),
                "EventSourcesOn" => module.DefaultEventSourcesOn,
                "UseSystemResourceKeys" => module.UsesSystemResourceKeys,
                _ => null,
            }
            : null;

    internal static bool? KnownFeatureSwitch(IMethodSymbol method)
    {
        if (method.Name is not ("get_IsDynamicCodeSupported" or "get_IsDynamicCodeCompiled" or "get_CanEmitObjectArrayDelegate" or "get_IsSupported" or "get_IsHardwareAccelerated"))
            return null;
        return (method.ContainingType.ToDisplayString(), method.Name) switch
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
    }

    /// <summary>A known feature switch whose getter must still be called for its checks (it may throw).</summary>
    internal static bool IsCheckedFeatureGuard(IMethodSymbol method) =>
        method.Name == "get_IsSupported" && method.ContainingType.Name is "QuicListener" or "QuicConnection"
        && method.ContainingType.ToDisplayString() is "System.Net.Quic.QuicListener" or "System.Net.Quic.QuicConnection";

    private static bool IsHardwareIntrinsicClass(INamedTypeSymbol type)
    {
        var outer = type;
        while (outer.ContainingType is { } containing) outer = containing;
        return outer.ContainingNamespace is
        {
            Name: "X86" or "Arm" or "Wasm",
            ContainingNamespace: { Name: "Intrinsics", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } },
        };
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
                    if (IlAssembly.ResolveMember(previous.Token, IlBody.Context) is IFieldSymbol field)
                    {
                        if (field is { IsStatic: true, Name: "IsLittleEndian", ContainingType: { Name: "BitConverter", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
                            return true;
                        if (_m.TryGetSubstitutedFieldInt32(field, out var substField))
                            return substField != 0;
                    }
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
                        ?? IlTargetPlatformCondition(block, index - 1, m) ?? IlGenericIntrinsicBool(m) ?? FeatureSwitchValue(m);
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

    /// <summary><c>Type.GetTypeCode(typeof(T))</c> (ldtoken, GetTypeFromHandle, GetTypeCode) for a concrete known T.</summary>
    private int? IlTypeCodeConstant(IlBlock block, int callIndex, IMethodSymbol method)
    {
        if (method is not { IsStatic: true, Name: "GetTypeCode", Parameters.Length: 1, ContainingType: { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            || callIndex - 2 < block.First) return null;
        var instructions = IlBody.Instructions;
        if (instructions[callIndex - 2].OpCode != ILOpCode.Ldtoken || instructions[callIndex - 1].OpCode != ILOpCode.Call) return null;
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(instructions[callIndex - 2].Token);
        if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return null;
        if (IlAssembly.ResolveMember(instructions[callIndex - 1].Token, IlBody.Context) is not IMethodSymbol { Name: "GetTypeFromHandle", ContainingType.Name: "Type" }) return null;
        var type = S(ResolveIlType(instructions[callIndex - 2].Token));
        if (type is ITypeParameterSymbol || _m.IsCanonDependent(type)) return null;
        return IlKnownTypeCode(type) is { } tc ? (int)tc : null;
    }

    /// <summary>
    /// Compile-time generic bool intrinsics (<c>RuntimeHelpers.IsReferenceOrContainsReferences&lt;T&gt;()</c>,
    /// <c>Vector&lt;T&gt;.IsSupported</c>, and <c>Vector64/128/256/512&lt;T&gt;.IsSupported</c>) when the type argument
    /// determines the result soundly (never folding open type parameters or canonical value types).
    /// </summary>
    private bool? IlGenericIntrinsicBool(IMethodSymbol method)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty) return null;
        if (method is { Name: "IsReferenceOrContainsReferences", TypeArguments: [var refArg] }
            && method.ContainingType is { Name: "RuntimeHelpers", ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } })
        {
            var concrete = S(refArg);
            if (concrete is ITypeParameterSymbol || TypeSubstitution.IsOpen(concrete)
                || (_m.IsCanonDependent(concrete) && concrete.IsValueType))
                return null;
            return Optimizations.IsReferenceOrContainsReferences(concrete);
        }
        if (method.Name == "get_IsSupported" && !method.IsGenericMethod
            && S(method.ContainingType) is INamedTypeSymbol { Arity: 1, ContainingType: null } vec
            && ((vec.Name == "Vector" && InNumericsNamespace(vec))
                || (vec.Name is "Vector64" or "Vector128" or "Vector256" or "Vector512" && InIntrinsicsNamespace(vec))))
        {
            var elem = S(vec.TypeArguments[0]);
            if (elem is ITypeParameterSymbol || TypeSubstitution.IsOpen(elem) || _m.IsCanonDependent(elem)) return null;
            return IsSupportedVectorElement(elem);
        }
        return null;
    }

    /// <summary>
    /// Target-constant platform checks with pure constant arguments: <c>RuntimeInformation.IsOSPlatform(OSPlatform.Windows)</c>,
    /// <c>OperatingSystem.IsOSPlatform("WINDOWS")</c>, and <c>OperatingSystem.Is*VersionAtLeast(c1, ...)</c> for non-target OSes.
    /// </summary>
    private bool? IlTargetPlatformCondition(IlBlock block, int callIndex, IMethodSymbol method)
    {
        if (!method.IsStatic) return null;
        if (method.ContainingType.Name is not ("RuntimeInformation" or "RuntimeInformationMembers" or "OperatingSystem" or "OperatingSystemImpl")) return null;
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
                "IsAndroidVersionAtLeast" => !_m.Types.Target.IsAndroid,
                "IsIOSVersionAtLeast" or "IsMacCatalystVersionAtLeast" or "IsTvOSVersionAtLeast"
                    or "IsWatchOSVersionAtLeast" or "IsFreeBSDVersionAtLeast" => true,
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
    /// an integer literal, a constant local, a compile-time comparison, a duplicated constant, a SIMD <c>Count</c>/<c>ElementCount</c>
    /// property getter, or a compile-time int/bool feature-switch / target-platform query.
    /// </summary>
    private int? IlConstantIntAt(IlBlock block, int endIndex, out int startIndex, int?[]? entryLocals = null, int?[]? blockLocals = null)
    {
        startIndex = endIndex;
        if (endIndex < block.First) return null;
        var instructions = IlBody.Instructions;
        var ins = instructions[endIndex];
        if (IlConstInt(ins) is { } c) return c;
        if (IlLocalIndex(ins, isStore: false) is { } loadLoc)
            return blockLocals?[loadLoc] ?? entryLocals?[loadLoc];
        if (ins.OpCode == ILOpCode.Dup && endIndex - 1 >= block.First)
            return IlConstantIntAt(block, endIndex - 1, out _, entryLocals, blockLocals);
        if (ins.OpCode == ILOpCode.Ldsfld)
        {
            try
            {
                if (IlAssembly.ResolveMember(ins.Token, IlBody.Context) is IFieldSymbol field)
                {
                    if (field is { IsStatic: true, Name: "IsLittleEndian", ContainingType: { Name: "BitConverter", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
                        return 1;
                    if (_m.TryGetSubstitutedFieldInt32(field, out var substField))
                        return substField;
                }
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
            return null;
        }
        if (ins.OpCode is ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un
            && endIndex - 1 >= block.First
            && IlConstantIntAt(block, endIndex - 1, out var cmpRightStart, entryLocals, blockLocals) is { } cmpR
            && cmpRightStart - 1 >= block.First
            && IlConstantIntAt(block, cmpRightStart - 1, out var cmpLeftStart, entryLocals, blockLocals) is { } cmpL)
        {
            startIndex = cmpLeftStart;
            return ins.OpCode switch
            {
                ILOpCode.Ceq => cmpL == cmpR,
                ILOpCode.Cgt => cmpL > cmpR,
                ILOpCode.Cgt_un => (uint)cmpL > (uint)cmpR,
                ILOpCode.Clt => cmpL < cmpR,
                _ => (uint)cmpL < (uint)cmpR,
            } ? 1 : 0;
        }
        if (ins.OpCode is ILOpCode.Call or ILOpCode.Callvirt)
        {
            try
            {
                if (IlAssembly.ResolveMember(ins.Token, IlBody.Context) is not IMethodSymbol method)
                    return null;
                if (!method.IsStatic) return KeptCallConstant(block, endIndex, method, out startIndex);
                if (IlTargetPlatformCondition(block, endIndex, method) is { } plat)
                {
                    startIndex = endIndex - method.Parameters.Length;
                    return plat ? 1 : 0;
                }
                if (IlTypeCodeConstant(block, endIndex, method) is { } typeCode)
                {
                    startIndex = endIndex - 2;
                    return typeCode;
                }
                if (!method.Parameters.IsEmpty) return KeptCallConstant(block, endIndex, method, out startIndex);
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
                    return TargetIntFeatureSwitch(method, _m.Types) ?? _m.SubstitutedIntStub(method)
                        ?? _m.ConstantIntFeatureSwitch(method)
                        ?? (IlGenericIntrinsicBool(method) is { } gb ? (int?)(gb ? 1 : 0) : null)
                        ?? (FeatureSwitchValue(method) is { } b ? (int?)(b ? 1 : 0) : null)
                        ?? KeptCallConstant(block, endIndex, method, out startIndex);
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return null; }
        }
        return null;
    }

    /// <summary>
    /// The value of the call at <paramref name="endIndex"/> when its callee always returns it (ModuleCodeGen.MethodConstantValue):
    /// the call is still lowered, only a branch on its result folds. Where its arguments start is not tracked, so a call with
    /// any is a known value only as a comparison's right operand or a branch's condition.
    /// </summary>
    private int? KeptCallConstant(IlBlock block, int endIndex, IMethodSymbol method, out int startIndex)
    {
        startIndex = method.IsStatic && method.Parameters.IsEmpty ? endIndex : block.First - 1;
        var instructions = IlBody.Instructions;
        if (endIndex - 1 >= block.First && instructions[endIndex - 1].OpCode == ILOpCode.Constrained) return null;
        if (instructions[endIndex].OpCode == ILOpCode.Callvirt && (method.IsVirtual || method.IsOverride || method.IsAbstract)) return null;
        return _m.MethodConstantValue(method);
    }

    private static int? IlLocalIndex(IlInstruction ins, bool isStore) => isStore
        ? ins.OpCode switch
        {
            ILOpCode.Stloc_0 => 0, ILOpCode.Stloc_1 => 1, ILOpCode.Stloc_2 => 2, ILOpCode.Stloc_3 => 3,
            ILOpCode.Stloc_s or ILOpCode.Stloc => (int)ins.Int,
            _ => null,
        }
        : ins.OpCode switch
        {
            ILOpCode.Ldloc_0 => 0, ILOpCode.Ldloc_1 => 1, ILOpCode.Ldloc_2 => 2, ILOpCode.Ldloc_3 => 3,
            ILOpCode.Ldloc_s or ILOpCode.Ldloc => (int)ins.Int,
            _ => null,
        };

    /// <summary>
    /// For brtrue/brfalse on a constant, or a binary comparison branch over compile-time int32 constants
    /// (such as <c>ISimdVector.ElementCount</c> in CoreLib's <c>VectorMath</c> or folded feature switches): the block the branch always goes to.
    /// </summary>
    private int? IlFoldedBranch(IlBlock block, int index, int?[]? entryLocals = null, int?[]? blockLocals = null)
    {
        var instruction = IlBody.Instructions[index];
        if (instruction.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s)
        {
            bool? value = IlConstantCondition(block, index);
            if (value is null && index > block.First && IlConstantIntAt(block, index - 1, out _, entryLocals, blockLocals) is { } cv)
                value = cv != 0;
            if (value is not { } v) return null;
            var jumpsWhenTrue = instruction.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
            return v == jumpsWhenTrue ? instruction.Target : instruction.Next;
        }
        bool? taken = instruction.OpCode switch
        {
            ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s or ILOpCode.Bge or ILOpCode.Bge_s
                or ILOpCode.Bge_un or ILOpCode.Bge_un_s or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
                or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s or ILOpCode.Blt or ILOpCode.Blt_s
                or ILOpCode.Blt_un or ILOpCode.Blt_un_s
                when index - 1 >= block.First && IlConstantIntAt(block, index - 1, out var rightStart, entryLocals, blockLocals) is { } r
                     && rightStart - 1 >= block.First && IlConstantIntAt(block, rightStart - 1, out _, entryLocals, blockLocals) is { } l =>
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
    /// following folded branches only one way. Records each folded block's single taken target in
    /// <see cref="IlState.FoldedBranches"/> so lowering and reachability agree identically while preserving
    /// linear IL-offset block emission order.
    /// </summary>
    private static bool IsConditionalBranchOp(ILOpCode op) => op is
        ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s
        or ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s
        or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s
        or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
        or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
        or ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s
        or ILOpCode.Switch;

    private static bool CanReturnConstInt(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_Boolean or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
        || type.TypeKind == TypeKind.Enum;

    /// <summary>Lightweight per-block stack tag for gated dead-branch folding (ModuleCodeGen.GatedBranches.cs).</summary>
    private readonly record struct IlBranchTag(byte Kind, ITypeSymbol? Type = null, bool Negated = false)
    {
        public const byte None = 0, Token = 1, TypeOf = 2, ObjectGetType = 3, IsInst = 4, TypeEqGetType = 5, TypeEqAny = 6, Null = 7;
    }

    private HashSet<int> IlReachableBlocks(IlState il)
    {
        MarkIlBackEdgeReachable(il);
        var instructions = IlBody.Instructions;
        // Fast path: without any conditional branch or switch, no branch can be folded — plain CFG reachability suffices.
        var hasConditional = false;
        foreach (var b in il.Blocks)
            if (IsConditionalBranchOp(instructions[b.Last].OpCode)) { hasConditional = true; break; }
        if (!hasConditional)
        {
            var simpleReach = new HashSet<int>();
            var queue = new Queue<int>();
            var simpleRegions = il.Body.Regions.IsEmpty ? null : new bool[il.Body.Regions.Length];
            void Visit(int off) { if (il.BlockAt.ContainsKey(off) && simpleReach.Add(off)) queue.Enqueue(off); }
            Visit(il.Blocks[0].Start);
            while (queue.TryDequeue(out var off))
            {
                var block = il.BlockAt[off];
                if (simpleRegions is not null)
                {
                    for (int r = 0; r < il.Body.Regions.Length; r++)
                    {
                        if (simpleRegions[r]) continue;
                        var region = il.Body.Regions[r];
                        if (block.Start >= region.TryOffset && block.Start < region.TryOffset + region.TryLength)
                        {
                            simpleRegions[r] = true;
                            Visit(region.HandlerOffset);
                            if (region.Kind == ExceptionRegionKind.Filter) Visit(region.FilterOffset);
                        }
                    }
                }
                var last = instructions[block.Last];
                if (last.Targets is { } targets)
                    foreach (var t in targets) Visit(t);
                if (!IlDecoder.EndsBlock(last.OpCode)) Visit(block.End);
            }
            return simpleReach;
        }
        bool[] addressTaken;
        var trackable = il.Body.Locals.IsEmpty ? (addressTaken = []) : IlTrackableConstantLocals(il, out addressTaken);
        var entryLocals = il.Body.Locals.IsEmpty ? [] : new int?[il.Body.Locals.Length];
        var reachable = new HashSet<int>();
        var pending = new SortedSet<int>();
        // Abstract stack of carried int32 constants per block (null = stack shape unknown or back-edge-reachable).
        var entryStacks = new Dictionary<int, int?[]?>();
        void Reach(int offset, int?[]? carried = null)
        {
            if (!il.BlockAt.TryGetValue(offset, out var target)) return;
            if (target.NoConstantCarry) carried = null;
            if (!entryStacks.TryGetValue(offset, out var prev))
                entryStacks[offset] = carried is null ? null : (int?[])carried.Clone();
            else if (prev is not null)
            {
                if (carried is null || carried.Length != prev.Length) entryStacks[offset] = null;
                else
                    for (var i = 0; i < prev.Length; i++)
                        if (prev[i] != carried[i]) prev[i] = null;
            }
            if (reachable.Add(offset)) pending.Add(offset);
        }
        Reach(il.Blocks[0].Start, []);
        var regionReached = il.Body.Regions.IsEmpty ? null : new bool[il.Body.Regions.Length];
        // A trackable local whose single write stores 0 is 0 everywhere (locals are zero-initialized).
        if (trackable.Length > 0)
            foreach (var b in il.Blocks)
                for (var i = b.First; i <= b.Last; i++)
                {
                    if (IlLocalIndex(instructions[i], isStore: true) is not { } loc || loc >= trackable.Length || !trackable[loc]) continue;
                    int? stored = i > b.First
                        ? IlConstantIntAt(b, i - 1, out _, entryLocals, null)
                          ?? (IlConstantCondition(b, i) is { } cb ? (cb ? 1 : 0) : null)
                        : null;
                    if (stored == 0) entryLocals[loc] = 0;
                }
        var canGateBranches = _m.CanGateBranchesIn(_method);
        var stack = new List<int?>();
        var tags = new List<IlBranchTag>();
        while (pending.Count > 0)
        {
            var start = pending.Min;
            pending.Remove(start);
            var block = il.BlockAt[start];
            // Exception handlers and filters are only reachable if at least one block in their try region is reached.
            if (regionReached is not null)
            {
                for (int r = 0; r < il.Body.Regions.Length; r++)
                {
                    if (regionReached[r]) continue;
                    var region = il.Body.Regions[r];
                    if (block.Start >= region.TryOffset && block.Start < region.TryOffset + region.TryLength)
                    {
                        regionReached[r] = true;
                        Reach(region.HandlerOffset, null);
                        if (region.Kind == ExceptionRegionKind.Filter) Reach(region.FilterOffset, null);
                    }
                }
            }
            int?[]? blockLocals = null;
            IlBranchTag[]? blockTags = null;
            stack.Clear();
            tags.Clear();
            var entryStack = entryStacks.GetValueOrDefault(start);
            var stackExact = entryStack is not null;
            if (entryStack is not null)
            {
                stack.AddRange(entryStack);
                for (var k = 0; k < entryStack.Length; k++) tags.Add(default);
            }

            void PushVal(int? v, IlBranchTag tag = default) { stack.Add(v); tags.Add(tag); }
            void InvalidateStack() { stack.Clear(); tags.Clear(); stackExact = false; }
            int? PopOne()
            {
                if (stack.Count == 0) { stackExact = false; return null; }
                var v = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                tags.RemoveAt(tags.Count - 1);
                return v;
            }
            (int? Val, IlBranchTag Tag) PopTagged()
            {
                if (stack.Count == 0) { stackExact = false; return (null, default); }
                var v = stack[^1];
                var t = tags[^1];
                stack.RemoveAt(stack.Count - 1);
                tags.RemoveAt(tags.Count - 1);
                return (v, t);
            }
            void PopN(int n)
            {
                if (n <= 0) return;
                if (stack.Count < n) { InvalidateStack(); return; }
                stack.RemoveRange(stack.Count - n, n);
                tags.RemoveRange(tags.Count - n, n);
            }

            // Simulate instructions up to block.Last - 1 (block.Last is handled below for branches).
            var hasConstrained = false;
            for (var i = block.First; i < block.Last; i++)
            {
                var ins = instructions[i];
                var op = ins.OpCode;
                if (op is ILOpCode.Nop or ILOpCode.Volatile or ILOpCode.Readonly or ILOpCode.Tail or ILOpCode.Unaligned) continue;
                if (op == ILOpCode.Constrained) { hasConstrained = true; continue; }
                var constrained = hasConstrained;
                hasConstrained = false;

                if (IlConstInt(ins) is { } ci) { PushVal(ci); continue; }
                if (IlLocalIndex(ins, isStore: false) is { } ldLoc)
                {
                    PushVal(blockLocals?[ldLoc] ?? entryLocals[ldLoc], blockTags is not null ? blockTags[ldLoc] : default);
                    continue;
                }
                if (IlLocalIndex(ins, isStore: true) is { } stLoc)
                {
                    var (cv, ct) = PopTagged();
                    if (canGateBranches && (uint)stLoc < (uint)addressTaken.Length && !addressTaken[stLoc]
                        && (ct.Kind != IlBranchTag.None || blockTags is not null))
                        (blockTags ??= new IlBranchTag[il.Body.Locals.Length])[stLoc] = ct;
                    if (cv is { } val && stLoc < trackable.Length && trackable[stLoc])
                    {
                        if (S(il.Body.Locals[stLoc].Type).SpecialType == SpecialType.System_Boolean && val is not (0 or 1))
                            continue;
                        (blockLocals ??= new int?[il.Body.Locals.Length])[stLoc] = val;
                        if (val == 0 || (block == il.Blocks[0] && block.Try is null)) entryLocals[stLoc] = val;
                    }
                    continue;
                }
                switch (op)
                {
                    case ILOpCode.Ldnull:
                        PushVal(null, canGateBranches ? new(IlBranchTag.Null) : default);
                        break;
                    case ILOpCode.Ldtoken:
                    {
                        IlBranchTag tokTag = default;
                        if (canGateBranches)
                        {
                            var h = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(ins.Token);
                            if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                                try { tokTag = new(IlBranchTag.Token, S(ResolveIlType(ins.Token))); }
                                catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
                        }
                        PushVal(null, tokTag);
                        break;
                    }
                    case ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3 or ILOpCode.Ldarg_s or ILOpCode.Ldarg
                        or ILOpCode.Ldarga_s or ILOpCode.Ldarga or ILOpCode.Ldloca_s or ILOpCode.Ldloca
                        or ILOpCode.Ldc_i8 or ILOpCode.Ldc_r4 or ILOpCode.Ldc_r8 or ILOpCode.Ldstr
                        or ILOpCode.Ldftn or ILOpCode.Ldsflda or ILOpCode.Sizeof:
                        PushVal(null);
                        break;
                    case ILOpCode.Ldsfld:
                        PushVal(IlConstantIntAt(block, i, out _, entryLocals, blockLocals));
                        break;
                    case ILOpCode.Dup:
                        if (stack.Count == 0) { stackExact = false; PushVal(null); }
                        else PushVal(stack[^1], tags[^1]);
                        break;
                    case ILOpCode.Pop or ILOpCode.Starg_s or ILOpCode.Starg or ILOpCode.Stsfld or ILOpCode.Initobj:
                        PopOne();
                        break;
                    case ILOpCode.Isinst:
                    {
                        PopOne();
                        IlBranchTag isTag = default;
                        if (canGateBranches)
                            try { isTag = new(IlBranchTag.IsInst, S(ResolveIlType(ins.Token))); }
                            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
                        PushVal(null, isTag);
                        break;
                    }
                    case ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Ldlen or ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any
                        or ILOpCode.Castclass or ILOpCode.Newarr or ILOpCode.Ldobj or ILOpCode.Ldvirtftn
                        or ILOpCode.Ldind_i1 or ILOpCode.Ldind_u1 or ILOpCode.Ldind_i2 or ILOpCode.Ldind_u2 or ILOpCode.Ldind_i4
                        or ILOpCode.Ldind_u4 or ILOpCode.Ldind_i8 or ILOpCode.Ldind_i or ILOpCode.Ldind_r4 or ILOpCode.Ldind_r8 or ILOpCode.Ldind_ref
                        or ILOpCode.Conv_i1 or ILOpCode.Conv_i2 or ILOpCode.Conv_i4 or ILOpCode.Conv_i8 or ILOpCode.Conv_u1
                        or ILOpCode.Conv_u2 or ILOpCode.Conv_u4 or ILOpCode.Conv_u8 or ILOpCode.Conv_i or ILOpCode.Conv_u
                        or ILOpCode.Conv_r4 or ILOpCode.Conv_r8 or ILOpCode.Conv_r_un or ILOpCode.Neg or ILOpCode.Not:
                        PopOne();
                        PushVal(null);
                        break;
                    case ILOpCode.Stfld or ILOpCode.Stobj
                        or ILOpCode.Stind_ref or ILOpCode.Stind_i1 or ILOpCode.Stind_i2 or ILOpCode.Stind_i4
                        or ILOpCode.Stind_i8 or ILOpCode.Stind_r4 or ILOpCode.Stind_r8 or ILOpCode.Stind_i:
                        PopN(2);
                        break;
                    case ILOpCode.Add or ILOpCode.Sub or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor:
                    {
                        var r = PopOne();
                        var l = PopOne();
                        int? foldedOp = l is { } lv && r is { } rv
                            ? op switch
                            {
                                ILOpCode.Add => unchecked(lv + rv),
                                ILOpCode.Sub => unchecked(lv - rv),
                                ILOpCode.And => lv & rv,
                                ILOpCode.Or => lv | rv,
                                _ => lv ^ rv,
                            }
                            : null;
                        PushVal(foldedOp);
                        break;
                    }
                    case ILOpCode.Ldelem or ILOpCode.Ldelema or ILOpCode.Ldelem_i1 or ILOpCode.Ldelem_u1 or ILOpCode.Ldelem_i2
                        or ILOpCode.Ldelem_u2 or ILOpCode.Ldelem_i4 or ILOpCode.Ldelem_u4 or ILOpCode.Ldelem_i8
                        or ILOpCode.Ldelem_i or ILOpCode.Ldelem_r4 or ILOpCode.Ldelem_r8 or ILOpCode.Ldelem_ref
                        or ILOpCode.Mul or ILOpCode.Div or ILOpCode.Div_un or ILOpCode.Rem or ILOpCode.Rem_un
                        or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un:
                        PopN(2);
                        PushVal(null);
                        break;
                    case ILOpCode.Stelem or ILOpCode.Stelem_i or ILOpCode.Stelem_i1 or ILOpCode.Stelem_i2 or ILOpCode.Stelem_i4
                        or ILOpCode.Stelem_i8 or ILOpCode.Stelem_r4 or ILOpCode.Stelem_r8 or ILOpCode.Stelem_ref:
                        PopN(3);
                        break;
                    case ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un:
                    {
                        var (r, rTag) = PopTagged();
                        var (l, lTag) = PopTagged();
                        int? cmp = l is { } lv && r is { } rv
                            ? (op switch
                            {
                                ILOpCode.Ceq => lv == rv,
                                ILOpCode.Cgt => lv > rv,
                                ILOpCode.Cgt_un => (uint)lv > (uint)rv,
                                ILOpCode.Clt => lv < rv,
                                _ => (uint)lv < (uint)rv,
                            } ? 1 : 0)
                            : null;
                        IlBranchTag cmpTag = default;
                        if (canGateBranches && cmp is null)
                        {
                            if (op == ILOpCode.Cgt_un && lTag.Kind == IlBranchTag.IsInst && rTag.Kind == IlBranchTag.Null)
                                cmpTag = lTag;
                            else if (op == ILOpCode.Ceq && lTag.Kind == IlBranchTag.IsInst && rTag.Kind == IlBranchTag.Null)
                                cmpTag = lTag with { Negated = !lTag.Negated };
                            else if (op == ILOpCode.Ceq && lTag.Kind is IlBranchTag.IsInst or IlBranchTag.TypeEqGetType or IlBranchTag.TypeEqAny && r == 0)
                                cmpTag = lTag with { Negated = !lTag.Negated };
                            else if (op == ILOpCode.Ceq && rTag.Kind is IlBranchTag.IsInst or IlBranchTag.TypeEqGetType or IlBranchTag.TypeEqAny && l == 0)
                                cmpTag = rTag with { Negated = !rTag.Negated };
                        }
                        PushVal(cmp, cmpTag);
                        break;
                    }
                    case ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj:
                        try
                        {
                            if (IlAssembly.ResolveMember(ins.Token, IlBody.Context) is not IMethodSymbol callee)
                            {
                                InvalidateStack();
                                break;
                            }
                            var popCount = callee.Parameters.Length + (op != ILOpCode.Newobj && !callee.IsStatic ? 1 : 0);
                            int? callConst = null;
                            if (op != ILOpCode.Newobj && callee.IsStatic && CanReturnConstInt(callee.ReturnType))
                                callConst = IlConstantIntAt(block, i, out _, entryLocals, blockLocals)
                                    ?? (!constrained && FeatureSwitchValue(callee) is { } fb ? (int?)(fb ? 1 : 0) : null);
                            IlBranchTag arg0Tag = default, arg1Tag = default;
                            if (canGateBranches && popCount <= tags.Count)
                            {
                                if (popCount == 1) arg0Tag = tags[^1];
                                else if (popCount == 2) { arg0Tag = tags[^2]; arg1Tag = tags[^1]; }
                            }
                            PopN(popCount);
                            IlBranchTag callTag = default;
                            if (canGateBranches && op != ILOpCode.Newobj && callConst is null)
                            {
                                var ownerName = callee.ContainingType.Name;
                                var isSystemNs = callee.ContainingType.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };
                                if (isSystemNs && ownerName == "Type" && callee.Name == "GetTypeFromHandle" && popCount == 1 && arg0Tag.Kind == IlBranchTag.Token)
                                    callTag = new(IlBranchTag.TypeOf, arg0Tag.Type);
                                else if (isSystemNs && ownerName == "Object" && callee.Name == "GetType" && popCount == 1)
                                    callTag = new(IlBranchTag.ObjectGetType);
                                else if (isSystemNs && ownerName == "Type" && callee.Name is "op_Equality" or "op_Inequality" or "Equals" && popCount == 2)
                                {
                                    var isEq = callee.Name != "op_Inequality";
                                    if (arg0Tag.Kind == IlBranchTag.TypeOf && arg1Tag.Kind == IlBranchTag.ObjectGetType)
                                        callTag = new(IlBranchTag.TypeEqGetType, arg0Tag.Type, Negated: !isEq);
                                    else if (arg1Tag.Kind == IlBranchTag.TypeOf && arg0Tag.Kind == IlBranchTag.ObjectGetType)
                                        callTag = new(IlBranchTag.TypeEqGetType, arg1Tag.Type, Negated: !isEq);
                                    else if (arg0Tag.Kind == IlBranchTag.TypeOf && arg1Tag.Kind != IlBranchTag.TypeOf)
                                        callTag = new(IlBranchTag.TypeEqAny, arg0Tag.Type, Negated: !isEq);
                                    else if (arg1Tag.Kind == IlBranchTag.TypeOf && arg0Tag.Kind != IlBranchTag.TypeOf)
                                        callTag = new(IlBranchTag.TypeEqAny, arg1Tag.Type, Negated: !isEq);
                                }
                            }
                            if (op == ILOpCode.Newobj || !callee.ReturnsVoid) PushVal(callConst, callTag);
                        }
                        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException)
                        {
                            InvalidateStack();
                        }
                        break;
                    default:
                        InvalidateStack();
                        break;
                }
            }

            var last = instructions[block.Last];
            int?[]? OutStack() => stackExact ? [.. stack] : null;
            if (last.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s)
            {
                var (top, topTag) = PopTagged();
                var condVal = top ?? (IlConstantCondition(block, block.Last) is { } cb ? (cb ? 1 : 0) : (int?)null);
                if (condVal is null && canGateBranches && topTag.Kind is IlBranchTag.IsInst or IlBranchTag.TypeEqGetType or IlBranchTag.TypeEqAny
                    && topTag.Type is { } gateType)
                {
                    var gateKind = topTag.Kind switch
                    {
                        IlBranchTag.IsInst => ModuleCodeGen.BranchGateKind.SubtreeConstructed,
                        IlBranchTag.TypeEqGetType => ModuleCodeGen.BranchGateKind.ExactConstructed,
                        _ => ModuleCodeGen.BranchGateKind.ReflectionVisible,
                    };
                    if (_m.TryFoldUnseenClassBranch(_method!, gateKind, gateType))
                        condVal = topTag.Negated ? 1 : 0;
                }
                if (condVal is { } cv)
                {
                    var jumpsWhenTrue = last.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
                    var only = (cv != 0) == jumpsWhenTrue ? last.Target : last.Next;
                    il.FoldedBranches[block.Start] = only;
                    Reach(only, OutStack());
                    continue;
                }
                var outStack = OutStack();
                Reach(last.Target, outStack);
                Reach(last.Next, outStack);
                continue;
            }
            if (last.OpCode is ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s or ILOpCode.Bge or ILOpCode.Bge_s
                or ILOpCode.Bge_un or ILOpCode.Bge_un_s or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
                or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s or ILOpCode.Blt or ILOpCode.Blt_s
                or ILOpCode.Blt_un or ILOpCode.Blt_un_s)
            {
                var r = PopOne();
                var l = PopOne();
                int? folded = null;
                if (l is { } lv && r is { } rv)
                {
                    var taken = last.OpCode switch
                    {
                        ILOpCode.Beq or ILOpCode.Beq_s => lv == rv,
                        ILOpCode.Bne_un or ILOpCode.Bne_un_s => lv != rv,
                        ILOpCode.Bge or ILOpCode.Bge_s => lv >= rv,
                        ILOpCode.Bge_un or ILOpCode.Bge_un_s => (uint)lv >= (uint)rv,
                        ILOpCode.Bgt or ILOpCode.Bgt_s => lv > rv,
                        ILOpCode.Bgt_un or ILOpCode.Bgt_un_s => (uint)lv > (uint)rv,
                        ILOpCode.Ble or ILOpCode.Ble_s => lv <= rv,
                        ILOpCode.Ble_un or ILOpCode.Ble_un_s => (uint)lv <= (uint)rv,
                        ILOpCode.Blt or ILOpCode.Blt_s => lv < rv,
                        _ => (uint)lv < (uint)rv,
                    };
                    folded = taken ? last.Target : last.Next;
                }
                else folded = IlFoldedBranch(block, block.Last, entryLocals, blockLocals);
                if (folded is { } only)
                {
                    il.FoldedBranches[block.Start] = only;
                    Reach(only, OutStack());
                    continue;
                }
                var outStack = OutStack();
                Reach(last.Target, outStack);
                Reach(last.Next, outStack);
                continue;
            }
            if (last.OpCode is ILOpCode.Br or ILOpCode.Br_s)
            {
                Reach(last.Target, OutStack());
                continue;
            }
            if (last.OpCode == ILOpCode.Switch)
            {
                var swIdx = PopOne() ?? (block.Last > block.First ? IlConstantIntAt(block, block.Last - 1, out _, entryLocals, blockLocals) : null);
                var outStack = OutStack();
                if (swIdx is { } idx
                    && (outStack is { Length: 0 }
                        || ((last.Targets is null || last.Targets.All(t => t > block.Start)) && block.End > block.Start)))
                {
                    var only = last.Targets is { } targets && (uint)idx < (uint)targets.Length ? targets[idx] : block.End;
                    il.FoldedBranches[block.Start] = only;
                    Reach(only, outStack);
                    continue;
                }
                if (last.Targets is { } swTargets) foreach (var t in swTargets) Reach(t, outStack);
                Reach(block.End, outStack);
                continue;
            }
            // Fallthrough block (or leave/throw/ret): simulate last instruction if it doesn't end control flow.
            if (!IlDecoder.EndsBlock(last.OpCode))
            {
                // Apply last instruction's stack effect if it is a simple fallthrough instruction.
                if (last.OpCode == ILOpCode.Pop) PopOne();
                else if (IlLocalIndex(last, isStore: true) is { } stLast)
                {
                    var cv = PopOne();
                    if (cv is { } val && stLast < trackable.Length && trackable[stLast])
                    {
                        if (S(il.Body.Locals[stLast].Type).SpecialType != SpecialType.System_Boolean || val is 0 or 1)
                            if (val == 0 || (block == il.Blocks[0] && block.Try is null)) entryLocals[stLast] = val;
                    }
                }
                else if (IlConstInt(last) is { } ciLast) PushVal(ciLast);
                else if (IlLocalIndex(last, isStore: false) is { } ldLast) PushVal(blockLocals?[ldLast] ?? entryLocals[ldLast]);
                else if (last.OpCode == ILOpCode.Ldsfld) PushVal(IlConstantIntAt(block, block.Last, out _, entryLocals, blockLocals));
                else if (last.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj)
                {
                    try
                    {
                        if (IlAssembly.ResolveMember(last.Token, IlBody.Context) is IMethodSymbol callee)
                        {
                            var popCount = callee.Parameters.Length + (last.OpCode != ILOpCode.Newobj && !callee.IsStatic ? 1 : 0);
                            int? callConst = last.OpCode != ILOpCode.Newobj && callee.IsStatic && CanReturnConstInt(callee.ReturnType)
                                ? IlConstantIntAt(block, block.Last, out _, entryLocals, blockLocals)
                                    ?? (!hasConstrained && FeatureSwitchValue(callee) is { } fb ? (int?)(fb ? 1 : 0) : null)
                                : null;
                            PopN(popCount);
                            if (last.OpCode == ILOpCode.Newobj || !callee.ReturnsVoid) PushVal(callConst);
                        }
                        else InvalidateStack();
                    }
                    catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { InvalidateStack(); }
                }
                else if (last.OpCode is not (ILOpCode.Nop or ILOpCode.Volatile or ILOpCode.Readonly or ILOpCode.Tail or ILOpCode.Unaligned))
                    InvalidateStack();
                Reach(block.End, OutStack());
            }
            else if (last.Targets is { } targets)
                foreach (var t in targets) Reach(t, null);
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
        if (method.ContainingType.Name is not ("RuntimeInformation" or "RuntimeInformationMembers" or "OperatingSystem" or "OperatingSystemImpl")) return null;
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
                "IsAndroidVersionAtLeast" => !_m.Types.Target.IsAndroid,
                "IsIOSVersionAtLeast" or "IsMacCatalystVersionAtLeast" or "IsTvOSVersionAtLeast"
                    or "IsWatchOSVersionAtLeast" or "IsFreeBSDVersionAtLeast" => true,
                _ => false,
            };
            if (alwaysFalse && args.Length > 0 && args.All(a => a.Constant is int v && v >= 0))
                return false;
        }
        return null;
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
    private bool[] IlTrackableConstantLocals(IlState il, out bool[] addressTaken)
    {
        var locals = il.Body.Locals;
        if (locals.IsEmpty)
        {
            addressTaken = [];
            return [];
        }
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
            if (locals[i].IsByRef) bad[i] = true;
            if (bad[i] || writes[i] != 1) continue;
            var t = S(locals[i].Type);
            if (t.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32
                || t is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType.SpecialType: SpecialType.System_Int32 })
                trackable[i] = true;
        }
        addressTaken = bad;
        return trackable;
    }
}
