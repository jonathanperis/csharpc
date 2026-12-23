using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// What a call returns when its callee's IL always returns the same small integer, as ILCompiler's SubstitutedILProvider
/// (TryGetMethodConstantValue) evaluates it: constants, branches on known values, and calls of non-virtual methods that are
/// constant in turn (static fields read are unknown). `if (GetIntConstantWrapper() == 1)`, `if (Log.Instance.IsEnabled ||
/// OperatingSystem.IsInterix)` behind an event source's helper. Only the branch on the result is folded: the call itself is
/// still made (a null receiver still throws, a static constructor still runs), so the callee's side effects stay.
/// The callee must be lowered from its own IL — the program's or a package's, never the shared framework's, whose members
/// csharpc may replace (corelib shadows, intrinsics) with code that answers differently.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IMethodSymbol, int?> _methodConstants = new(SymbolEqualityComparer.Default);

    internal int? MethodConstantValue(IMethodSymbol method, int level = 0)
    {
        var hitDepthLimit = false;
        return MethodConstantValue(method, level, ref hitDepthLimit);
    }

    private int? MethodConstantValue(IMethodSymbol method, int level, ref bool hitDepthLimit)
    {
        method = method.OriginalDefinition;
        if (_methodConstants.TryGetValue(method, out var cached)) return cached;
        var localHitDepth = false;
        var value = ComputeMethodConstantValue(method, level, ref localHitDepth);
        if (value is not null || !localHitDepth) _methodConstants[method] = value;
        else hitDepthLimit = true;
        return value;
    }

    private static bool ReturnsSmallInteger(ITypeSymbol type) =>
        (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } ? underlying : type).SpecialType
            is SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32;

    private int? ComputeMethodConstantValue(IMethodSymbol method, int level, ref bool hitDepthLimit)
    {
        const System.Reflection.MethodImplAttributes NoInline = System.Reflection.MethodImplAttributes.NoInlining | System.Reflection.MethodImplAttributes.NoOptimization;
        if (!ReturnsSmallInteger(method.ReturnType) || method.IsAbstract || method.MetadataToken == 0
            || (method.MethodImplementationFlags & NoInline) != 0 || IsFrameworkAssemblySymbol(method) || CoreLib.IsCoreLib(method)
            || HasAttribute(method, "System.Runtime.CompilerServices", "IntrinsicAttribute")
            || Il.OwnerOf(method) is not { } owner)
            return null;
        try
        {
            if (owner.Body(method) is not { } body || !body.ExceptionRegions.IsEmpty) return null;
            var instructions = IlDecoder.Decode(body.GetILReader());
            var indexOf = new Dictionary<int, int>(instructions.Length);
            for (var k = 0; k < instructions.Length; k++) indexOf[instructions[k].Offset] = k;
            var ctx = IlGenericContext.For(method);
            var stack = new Stack<int?>();
            for (int i = 0, steps = 0; i < instructions.Length && steps++ < 1000;)
            {
                var ins = instructions[i];
                switch (ins.OpCode)
                {
                    case ILOpCode.Ldsfld:
                        stack.Push(null);
                        i++;
                        break;
                    case ILOpCode.Brtrue or ILOpCode.Brtrue_s or ILOpCode.Brfalse or ILOpCode.Brfalse_s:
                    {
                        if (!stack.TryPop(out var tested) || tested is not { } known) return null;
                        var taken = ins.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s ? known != 0 : known == 0;
                        if (!taken) { i++; break; }
                        if (!indexOf.TryGetValue(ins.Target, out i)) return null;
                        break;
                    }
                    case ILOpCode.Br or ILOpCode.Br_s:
                        if (!indexOf.TryGetValue(ins.Target, out i)) return null;
                        break;
                    // A callvirt may throw NullReferenceException: the value is what the method returns when it doesn't
                    // (the call itself is kept, only the code its result can't reach is dropped).
                    case ILOpCode.Call or ILOpCode.Callvirt:
                    {
                        if (owner.ResolveMember(ins.Token, ctx) is not IMethodSymbol callee) return null;
                        var isVirtual = callee.IsVirtual || callee.IsOverride || callee.IsAbstract;
                        if (ins.OpCode == ILOpCode.Callvirt && isVirtual) return null;
                        if (callee.IsStatic && isVirtual) return null; // (a static virtual reached without `constrained.`: not C#)
                        for (var a = 0; a < callee.Parameters.Length + (callee.IsStatic ? 0 : 1); a++)
                            if (!stack.TryPop(out _)) return null;
                        int? result = callee.ReturnType.SpecialType == SpecialType.System_Boolean
                            && callee.IsStatic && callee.Parameters.IsEmpty && !FunctionCodeGen.IsCheckedFeatureGuard(callee)
                            && (FunctionCodeGen.KnownFeatureSwitch(callee) ?? FunctionCodeGen.TargetFeatureSwitch(callee, Types)
                                ?? SubstitutedSwitch(callee) ?? FeatureSwitchDefinitionValue(callee)) is { } flag
                            ? (flag ? 1 : 0)
                            : level < 4 ? MethodConstantValue(callee, level + 1, ref hitDepthLimit) : SetDepthHit(ref hitDepthLimit);
                        if (result is null) return null;
                        stack.Push(result);
                        i++;
                        break;
                    }
                    case ILOpCode.Ret:
                        return stack.Count == 1 && stack.Pop() is { } returned ? returned : null;
                    default:
                        if (FunctionCodeGen.IlConstInt(ins) is not { } constant) return null;
                        stack.Push(constant);
                        i++;
                        break;
                }
            }
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
        return null;
    }

    private static int? SetDepthHit(ref bool hitDepthLimit) { hitDepthLimit = true; return null; }
}
