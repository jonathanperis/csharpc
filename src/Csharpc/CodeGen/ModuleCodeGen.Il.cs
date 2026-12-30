using System.Reflection;
using System.Reflection.Metadata;
using Csharpc.Frontend;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Csharpc.CodeGen;

/// <summary>
/// The IL front-end's module-level hooks (docs/adr/0010-il-frontend.md). Types of assemblies compiled
/// from IL are "user" types — csharpc owns their layout, method tables and code, exactly like source
/// types — but their methods are lowered on demand, from IL, as the program reaches them.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>Assemblies compiled from IL (empty when the program has none).</summary>
    public IlAssemblySet Il { get; init; } = IlAssemblySet.Empty;

    /// <summary>
    /// A `static virtual` interface member (C# 11): its body is only the default; `constrained. T call` reaches T's
    /// implementation (explicit or implicit), so the default's constant result is no compile-time value of the call.
    /// </summary>
    internal static bool IsOverridableStatic(IMethodSymbol method) =>
        method.IsStatic && (method.IsVirtual || method.IsAbstract) && method.ContainingType.TypeKind == TypeKind.Interface;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<IMethodSymbol, bool?> _forwardingSwitches = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A static, parameterless bool method of an IL assembly whose body is `call S; ret` with S a feature
    /// switch (FunctionCodeGen.FeatureSwitchValue): its constant value, else null.
    /// </summary>
    internal bool? ForwardingFeatureSwitch(IMethodSymbol method, int depth)
    {
        if (depth > 4 || !method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod || IsOverridableStatic(method)
            || method.ReturnType.SpecialType != SpecialType.System_Boolean || Il.OwnerOf(method) is not { } owner) return null;
        if (_forwardingSwitches.TryGetValue(method.OriginalDefinition, out var cached)) return cached;
        bool? value = null;
        try
        {
            if (owner.Body(method) is { } body)
            {
                var il = body.GetILBytes();
                var ctx = IlGenericContext.For(method);
                bool noPreciseCctor = !HasExplicitStaticConstructor(method.ContainingType) || IlBeforeFieldInit(method.ContainingType);
                if (il is [0x16, 0x2A] or [0x17, 0x2A] && noPreciseCctor)
                    value = il[0] == 0x17;
                else if (il is [0x28, var t0, var t1, var t2, var t3, 0x2A]
                    && owner.ResolveMember(t0 | t1 << 8 | t2 << 16 | t3 << 24, ctx) is IMethodSymbol target
                    && !target.ContainingType.IsGenericType
                    && !FunctionCodeGen.IsCheckedFeatureGuard(target))
                    value = FunctionCodeGen.KnownFeatureSwitch(target)
                        ?? (noPreciseCctor ? FunctionCodeGen.TargetFeatureSwitch(target, Types) : null)
                        ?? FunctionCodeGen.CoreIntrinsicConstant(this, target)
                        ?? SubstitutedSwitch(target) ?? FeatureSwitchDefinitionValue(target) ?? ForwardingFeatureSwitch(target, depth + 1);
                else if (noPreciseCctor && il is [0x28, var n0, var n1, var n2, var n3, 0x16, 0xFE, 0x01, 0x2A]
                    && owner.ResolveMember(n0 | n1 << 8 | n2 << 16 | n3 << 24, ctx) is IMethodSymbol negTarget
                    && !negTarget.ContainingType.IsGenericType
                    && !FunctionCodeGen.IsCheckedFeatureGuard(negTarget))
                    value = (FunctionCodeGen.KnownFeatureSwitch(negTarget) ?? FunctionCodeGen.TargetFeatureSwitch(negTarget, Types)
                        ?? FunctionCodeGen.CoreIntrinsicConstant(this, negTarget)
                        ?? SubstitutedSwitch(negTarget) ?? FeatureSwitchDefinitionValue(negTarget) ?? ForwardingFeatureSwitch(negTarget, depth + 1)) is { } neg ? !neg : null;
                else if (noPreciseCctor && il is [0x28, var a0, var a1, var a2, var a3, 0x28, var b0, var b1, var b2, var b3, 0x2A]
                    && owner.ResolveMember(a0 | a1 << 8 | a2 << 16 | a3 << 24, ctx) is IMethodSymbol getter
                    && owner.ResolveMember(b0 | b1 << 8 | b2 << 16 | b3 << 24, ctx) is IMethodSymbol { IsStatic: true, Name: "IsOSPlatform", Parameters.Length: 1 } isOs
                    && (IsType(isOs.ContainingType, "System.Runtime.InteropServices", "RuntimeInformation")
                        || IsType(isOs.ContainingType, "CsharpcCoreLib", "RuntimeInformationMembers")))
                    value = FunctionCodeGen.TargetOSPlatformValue(getter, Types.Target);
            }
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
        _forwardingSwitches[method.OriginalDefinition] = value;
        return value;
    }

    private readonly Dictionary<INamedTypeSymbol, Dictionary<IFieldSymbol, INamedTypeSymbol?>> _exactStaticFieldTypes = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, INamedTypeSymbol?> _exactStaticGetters = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// The exact concrete class a private static readonly (or CoreLib private static) reference field always holds
    /// (nulls aside), when every store to it in its declaring type (and nested types) is `newobj ExactClass`
    /// (directly or via `newobj ExactClass; dup; stsfld`) or `ldnull`, and its address is never taken via `ldsflda`.
    /// Requiring `private` ensures no type outside the declaring type and its nested types can emit `stsfld` or
    /// `ldsflda` against the field. Covers both `static readonly` property backing fields (e.g. Random.Shared ->
    /// ThreadSafeRandom) and CoreLib lazy `[ThreadStatic]` caches (e.g. ThreadSafeRandom.t_random -> XoshiroImpl).
    /// </summary>
    internal INamedTypeSymbol? ExactStaticReadOnlyFieldClass(IFieldSymbol field)
    {
        if (!field.IsStatic || field.IsConst || field.IsVolatile
            || field.DeclaredAccessibility != Accessibility.Private
            || field.Type.TypeKind != TypeKind.Class || field.Type.IsSealed
            || field.ContainingType is not { IsGenericType: false } ownerType
            || Il.OwnerOf(ownerType) is not { } owner)
            return null;
        if (!field.IsReadOnly && !owner.IsCoreLib)
            return null;
        if (!_exactStaticFieldTypes.TryGetValue(ownerType, out var map))
        {
            map = new Dictionary<IFieldSymbol, INamedTypeSymbol?>(SymbolEqualityComparer.Default);
            _exactStaticFieldTypes[ownerType] = map;
            var disqualified = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
            var cctor = ownerType.StaticConstructors.FirstOrDefault();
            try
            {
                void ScanType(INamedTypeSymbol type)
                {
                    foreach (var member in type.GetMembers())
                    {
                        if (member is INamedTypeSymbol nested) { ScanType(nested); continue; }
                        if (member is not IMethodSymbol m || owner.Body(m) is not { } mbody) continue;
                        var isCctor = SymbolEqualityComparer.Default.Equals(m, cctor);
                        var instructions = IlDecoder.Decode(mbody.GetILReader());
                        var ctx = IlGenericContext.For(m);
                        HashSet<int>? targets = null;
                        for (var i = 0; i < instructions.Length; i++)
                        {
                            var inst = instructions[i];
                            if (inst.OpCode is not (ILOpCode.Stsfld or ILOpCode.Ldsflda)) continue;
                            if (owner.ResolveMember(inst.Token, ctx) is not IFieldSymbol f
                                || !SymbolEqualityComparer.Default.Equals(f.ContainingType, ownerType)
                                || f.DeclaredAccessibility != Accessibility.Private
                                || (!f.IsReadOnly && !owner.IsCoreLib)) continue;
                            if (inst.OpCode == ILOpCode.Ldsflda || (f.IsReadOnly && !isCctor)) { disqualified.Add(f); continue; }
                            if (targets is null)
                            {
                                targets = [];
                                foreach (var x in instructions) if (x.Targets is { } bt) targets.UnionWith(bt);
                                foreach (var r in mbody.ExceptionRegions) { targets.Add(r.TryOffset); targets.Add(r.HandlerOffset); if (r.FilterOffset >= 0) targets.Add(r.FilterOffset); }
                            }
                            if (targets.Contains(inst.Offset)) { disqualified.Add(f); continue; }
                            var prodIdx = i - 1;
                            if (prodIdx >= 0 && instructions[prodIdx].OpCode == ILOpCode.Dup && !targets.Contains(instructions[prodIdx].Offset))
                                prodIdx--;
                            if (prodIdx >= 0 && instructions[prodIdx].OpCode == ILOpCode.Ldnull)
                                continue;
                            INamedTypeSymbol? created = null;
                            if (prodIdx >= 0 && instructions[prodIdx] is { OpCode: ILOpCode.Newobj, Token: var token }
                                && !owner.TryArrayAccessor(token, ctx, out _, out _, out _)
                                && owner.ResolveMember(token, ctx) is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } c }
                                && CoreLib.Map(c) is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } mapped)
                                created = mapped;
                            if (created is null) { disqualified.Add(f); continue; }
                            if (map.TryGetValue(f, out var prev) && !SymbolEqualityComparer.Default.Equals(prev, created))
                                disqualified.Add(f);
                            else
                                map[f] = created;
                        }
                    }
                }
                ScanType(ownerType);
                foreach (var f in disqualified) map.Remove(f);
            }
            catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { map.Clear(); }
        }
        return map.TryGetValue(field, out var exact) ? exact : null;
    }

    /// <summary>
    /// The exact concrete class returned by a parameterless static IL getter/factory whose body returns a proven
    /// exact static field (`[ldsfld F, ret]`), a freshly constructed class (`[..., newobj C, (dup, stsfld F,) ret]`),
    /// or a lazy singleton coalesce (`[ldsfld F, dup, brtrue(_s) end, pop, call Factory, ret]`).
    /// </summary>
    internal INamedTypeSymbol? ExactStaticGetterClass(IMethodSymbol method, int depth = 0)
    {
        if (depth > 2 || !method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod || IsOverridableStatic(method)
            || method.ReturnType.TypeKind != TypeKind.Class || method.ReturnType.IsSealed
            || method.ContainingType is not { IsGenericType: false }
            || Il.OwnerOf(method) is not { } owner)
            return null;
        if (_exactStaticGetters.TryGetValue(method.OriginalDefinition, out var cached)) return cached;
        INamedTypeSymbol? result = null;
        try
        {
            if (owner.Body(method) is { } body && body.ExceptionRegions.IsEmpty)
            {
                var il = body.GetILBytes();
                var ctx = IlGenericContext.For(method);
                if (il is [0x7E, var t0, var t1, var t2, var t3, 0x2A]
                    && owner.ResolveMember(t0 | t1 << 8 | t2 << 16 | t3 << 24, ctx) is IFieldSymbol f)
                {
                    result = ExactStaticReadOnlyFieldClass(CoreLib.Map(f));
                }
                else if (il is { Length: <= 32 })
                {
                    var instructions = IlDecoder.Decode(body.GetILReader());
                    if (instructions.Length == 6
                        && instructions[0].OpCode == ILOpCode.Ldsfld
                        && instructions[1].OpCode == ILOpCode.Dup
                        && instructions[2].OpCode is ILOpCode.Brtrue_s or ILOpCode.Brtrue
                        && instructions[2].Targets is [var targetOff] && targetOff == instructions[5].Offset
                        && instructions[3].OpCode == ILOpCode.Pop
                        && instructions[4].OpCode == ILOpCode.Call
                        && instructions[5].OpCode == ILOpCode.Ret
                        && owner.ResolveMember(instructions[0].Token, ctx) is IFieldSymbol lf
                        && owner.ResolveMember(instructions[4].Token, ctx) is IMethodSymbol factory
                        && ExactStaticReadOnlyFieldClass(CoreLib.Map(lf)) is { } fieldExact
                        && ExactStaticGetterClass(CoreLib.Map(factory), depth + 1) is { } factoryExact
                        && SymbolEqualityComparer.Default.Equals(fieldExact, factoryExact))
                    {
                        result = fieldExact;
                    }
                    else
                    {
                        var retCount = 0;
                        var lastRet = -1;
                        for (var i = 0; i < instructions.Length; i++)
                            if (instructions[i].OpCode == ILOpCode.Ret) { retCount++; lastRet = i; }
                        if (retCount == 1 && lastRet >= 1)
                        {
                            var targets = new HashSet<int>();
                            foreach (var x in instructions) if (x.Targets is { } bt) targets.UnionWith(bt);
                            var p = lastRet - 1;
                            if (p >= 2 && instructions[p].OpCode == ILOpCode.Stsfld && !targets.Contains(instructions[p].Offset)
                                && instructions[p - 1].OpCode == ILOpCode.Dup && !targets.Contains(instructions[p - 1].Offset))
                                p -= 2;
                            if (p >= 0 && !targets.Contains(instructions[lastRet].Offset)
                                && instructions[p] is { OpCode: ILOpCode.Newobj, Token: var ctorToken }
                                && !owner.TryArrayAccessor(ctorToken, ctx, out _, out _, out _)
                                && owner.ResolveMember(ctorToken, ctx) is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } created }
                                && CoreLib.Map(created) is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false } mappedCreated)
                                result = mappedCreated;
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
        _exactStaticGetters[method.OriginalDefinition] = result;
        return result;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<IMethodSymbol, int?> _intFeatureSwitches = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A static, parameterless int/enum getter of an IL assembly whose value depends only on folded feature
    /// switches (e.g. `XmlSerializer.Mode`: `RuntimeFeature.IsDynamicCodeSupported ? s_mode : SerializationMode.ReflectionOnly`),
    /// evaluated to that constant so guarded RefEmit branches are skipped at compile time.
    /// </summary>
    internal int? ConstantIntFeatureSwitch(IMethodSymbol method)
    {
        if (!method.IsStatic || !method.Parameters.IsEmpty || method.IsGenericMethod || IsOverridableStatic(method)
            || !(method.ReturnType.SpecialType == SpecialType.System_Int32
                || method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType.SpecialType: SpecialType.System_Int32 })
            || Il.OwnerOf(method) is not { } owner) return null;
        if (_intFeatureSwitches.TryGetValue(method.OriginalDefinition, out var cached)) return cached;
        int? value = null;
        try
        {
            if (owner.Body(method) is { } body && body.ExceptionRegions.IsEmpty)
            {
                var instructions = IlDecoder.Decode(body.GetILReader());
                if (instructions.Length is > 0 and <= 16)
                {
                    var ctx = IlGenericContext.For(method);
                    for (int i = 0, steps = 0; i < instructions.Length && steps++ < 16;)
                    {
                        var instr = instructions[i];
                        if (instr.OpCode == System.Reflection.Metadata.ILOpCode.Call && i + 1 < instructions.Length
                            && instructions[i + 1].OpCode is System.Reflection.Metadata.ILOpCode.Brtrue or System.Reflection.Metadata.ILOpCode.Brtrue_s
                                or System.Reflection.Metadata.ILOpCode.Brfalse or System.Reflection.Metadata.ILOpCode.Brfalse_s)
                        {
                            if (owner.ResolveMember(instr.Token, ctx) is not IMethodSymbol target || FunctionCodeGen.IsCheckedFeatureGuard(target)) break;
                            var sw = FunctionCodeGen.KnownFeatureSwitch(target) ?? FunctionCodeGen.TargetFeatureSwitch(target, Types)
                                ?? FunctionCodeGen.CoreIntrinsicConstant(this, target)
                                ?? SubstitutedSwitch(target) ?? FeatureSwitchDefinitionValue(target) ?? ForwardingFeatureSwitch(target, 0);
                            if (sw is not { } flag) break;
                            var branch = instructions[i + 1];
                            var jumpsWhenTrue = branch.OpCode is System.Reflection.Metadata.ILOpCode.Brtrue or System.Reflection.Metadata.ILOpCode.Brtrue_s;
                            if (flag == jumpsWhenTrue)
                            {
                                var targetOffset = branch.Target;
                                var targetIndex = -1;
                                for (var k = 0; k < instructions.Length; k++)
                                    if (instructions[k].Offset == targetOffset) { targetIndex = k; break; }
                                if (targetIndex < 0) break;
                                i = targetIndex;
                            }
                            else i += 2;
                            continue;
                        }
                        if (instr.OpCode is System.Reflection.Metadata.ILOpCode.Br or System.Reflection.Metadata.ILOpCode.Br_s)
                        {
                            var targetOffset = instr.Target;
                            var targetIndex = -1;
                            for (var k = 0; k < instructions.Length; k++)
                                if (instructions[k].Offset == targetOffset) { targetIndex = k; break; }
                            if (targetIndex < 0) break;
                            i = targetIndex;
                            continue;
                        }
                        if (FunctionCodeGen.IlConstInt(instr) is { } constant && i + 1 < instructions.Length
                            && instructions[i + 1].OpCode == System.Reflection.Metadata.ILOpCode.Ret)
                        {
                            value = constant;
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { }
        _intFeatureSwitches[method.OriginalDefinition] = value;
        return value;
    }

    /// <summary>--dump-il: where to print the decoded IL of lowered methods.</summary>
    public TextWriter? IlDump { get; init; }

    /// <summary>
    /// --il-survey (tools/il-survey): also lower every method of the IL assemblies that needs no type
    /// arguments, so one compile reports everything a package would need, not only what a program reaches.
    /// The failures stay CSLLVM0007 warnings unless the program itself reaches them.
    /// </summary>
    public bool IlSurvey { get; init; }

    /// <summary>--il-survey=A,B: the IL assemblies to survey (empty: all).</summary>
    public IReadOnlyList<string> IlSurveyAssemblies { get; init; } = [];

    /// <summary>--il-survey-shard i/n: a large assembly (Roslyn) is surveyed in several compiles of bounded memory.</summary>
    public (int Index, int Count) IlSurveyShard { get; init; } = (0, 1);

    private void QueueIlSurveyMethods()
    {
        // CSHARPC_CORELIB_SURVEY=1: the precompiled corelib's methods too (what the IL front-end must cover, ADR 0015).
        IEnumerable<INamedTypeSymbol> types = IlTypes;
        if (Environment.GetEnvironmentVariable("CSHARPC_CORELIB_SURVEY") == "1")
        {
            var all = new List<INamedTypeSymbol>();
            void Collect(INamespaceOrTypeSymbol container)
            {
                foreach (var member in container.GetMembers())
                    if (member is INamespaceSymbol ns) Collect(ns);
                    else if (member is INamedTypeSymbol type) { all.Add(type); Collect(type); }
            }
            foreach (var assembly in Il.Assemblies.Where(a => a.IsCoreLib)) Collect(assembly.Symbol.GlobalNamespace);
            types = types.Concat(all);
        }
        foreach (var type in types)
        {
            if (TypeSubstitution.IsGenericContext(type) || type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) continue;
            if (IlSurveyAssemblies.Count > 0 && !IlSurveyAssemblies.Contains(type.ContainingAssembly.Name, StringComparer.OrdinalIgnoreCase)) continue;
            if (IlSurveyShard.Count > 1 && StableHash(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) % (uint)IlSurveyShard.Count != IlSurveyShard.Index) continue;
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                // MetadataToken 0: members Roslyn synthesizes with no metadata row (a struct's default constructor).
                if (!method.IsGenericMethod && !method.IsAbstract && !IsExternal(method) && method.MethodKind is not MethodKind.StaticConstructor
                    && method.MetadataToken != 0)
                    Guard(method, () => GetFunction(method));
        }
    }

    /// <summary>FNV-1a: the same shard for a type on every run and platform (string.GetHashCode is randomized).</summary>
    private static uint StableHash(string s)
    {
        var h = 2166136261u;
        foreach (var c in s) h = (h ^ c) * 16777619u;
        return h;
    }

    public bool IsIlType(ITypeSymbol? type) => type is INamedTypeSymbol named && Il.Contains(type.ContainingAssembly) && !IsShadowedIlType(named);

    public bool IsIlMethod(IMethodSymbol method) =>
        Il.Contains(method.ContainingAssembly) && !(method.ContainingType is { } owner && IsShadowedIlType(owner));

    /// <summary>
    /// A type of an IL assembly that also holds types csharpc implements itself (FrameworkIl.MixedWithShadows:
    /// System.Net.Primitives) and that has a corelib shadow: its members are the shadow's, never lowered from IL
    /// (a member the shadow lacks is "has no implementation" as for a reference-assembly type).
    /// </summary>
    internal bool IsShadowedIlType(INamedTypeSymbol type) =>
        Frontend.FrameworkIl.IsMixedWithShadows(type.ContainingAssembly?.Name) && CoreLib.TryMap(type) is not null;

    private List<INamedTypeSymbol>? _ilTypes;

    /// <summary>Constant globals holding RVA field data (array initializers, span literals), per field.</summary>
    internal Dictionary<IFieldSymbol, (LLVMValueRef Global, int Size)> IlRvaGlobals { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>Every type defined in an IL assembly (part of the closed world's class hierarchy).</summary>
    internal IReadOnlyList<INamedTypeSymbol> IlTypes
    {
        get
        {
            if (_ilTypes is not null) return _ilTypes;
            var types = new List<INamedTypeSymbol>();
            void Collect(INamespaceOrTypeSymbol container)
            {
                foreach (var member in container.GetMembers())
                    if (member is INamespaceSymbol ns) Collect(ns);
                    else if (member is INamedTypeSymbol type) { types.Add(type); Collect(type); }
            }
            // The precompiled corelib's types stay out, as the source corelib's do (ADR 0015).
            foreach (var assembly in Il.Assemblies.Where(a => !a.IsCoreLib)) Collect(assembly.Symbol.GlobalNamespace);
            types.RemoveAll(IsShadowedIlType);
            return _ilTypes = types;
        }
    }

    /// <summary>Source and IL types: the universe for class-hierarchy analysis (devirtualization, generic virtuals).</summary>
    private IEnumerable<INamedTypeSymbol> HierarchyTypes => Il.HasLibraries ? _userTypes.Concat(IlTypes) : _userTypes;

    private readonly Dictionary<IlAssembly, (SyntaxNode Plain, SyntaxNode Base)> _ilSyntax = [];

    /// <summary>
    /// Synthetic operations need a syntax node (diagnostics read its location; `base.M()` is recognized by
    /// its syntax). One tiny tree per assembly, named after the file, so errors point at the DLL.
    /// </summary>
    internal (SyntaxNode Plain, SyntaxNode Base) IlSyntax(IlAssembly assembly)
    {
        if (_ilSyntax.TryGetValue(assembly, out var nodes)) return nodes;
        // The precompiled corelib lives in the cache directory: name it like the source corelib's trees instead.
        var path = assembly.IsCoreLib ? CoreLib.TreePrefix + assembly.Name + ".dll" : assembly.Path;
        var plain = CSharpSyntaxTree.Create(SyntaxFactory.IdentifierName("IL"), path: path).GetRoot();
        var @base = CSharpSyntaxTree.Create(SyntaxFactory.BaseExpression(), path: path).GetRoot();
        return _ilSyntax[assembly] = (plain, @base);
    }

    /// <summary>
    /// Framework methods csharpc deliberately doesn't compile: a boundary that keeps a whole subsystem out
    /// of programs that only reach it in a corner — System.Xml's resolver downloads http(s) resources with
    /// HttpClient (System.Net.Http and the socket, TLS and QUIC stacks under it). Such a method becomes a
    /// stub that ends the program with the message, and a program that can reach it gets a warning.
    /// </summary>
    private static string? IlBoundary(IMethodSymbol method) =>
        method.ContainingType.Name is not ("XmlDownloadManager" or "SymUnmanagedFactory") ? null
        : method.Name == "GetNonFileStreamAsync" && IsType(method.ContainingType, "System.Xml", "XmlDownloadManager") ?
            "not supported by csharpc yet: System.Xml reading a resource that isn't a file (an http(s) URI needs System.Net.Http)"
        // Roslyn's Windows-PDB writer and reader: Microsoft.DiaSymReader.Native's COM objects, loaded with
        // LoadLibrary and activated by CLSID. Portable PDBs and embedded PDBs don't go through it.
        : IsType(method.ContainingType, "Microsoft.DiaSymReader", "SymUnmanagedFactory") ?
            "not supported by csharpc yet: Windows PDBs (Microsoft.DiaSymReader's COM writer and reader; portable and embedded PDBs work)"
        : null;

    private readonly List<(IMethodSymbol Method, string Message)> _ilBoundaries = [];

    private bool TryEmitBase64SimdStub(IMethodSymbol method)
    {
        if (method is not { IsStatic: true, IsGenericMethod: false, Parameters.Length: 5 })
            return false;
        if (method.ContainingType is not { Name: "Base64", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "Buffers", ContainingNamespace: { Name: "System", ContainingNamespace: { Name: "Upstream", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } } } } } })
            return false;
        if (method.ReturnType is not INamedTypeSymbol { Name: "OperationStatus" })
            return false;
        static bool IsSpan(ITypeSymbol t, string name, SpecialType elem) =>
            t is INamedTypeSymbol { Name: var n, Arity: 1, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } s
            && n == name && s.TypeArguments[0].SpecialType == elem;
        var p0 = method.Parameters[0].Type;
        var p1 = method.Parameters[1].Type;
        var p2 = method.Parameters[2];
        var p3 = method.Parameters[3];
        var p4 = method.Parameters[4];
        if (p2.RefKind != RefKind.Out || p2.Type.SpecialType != SpecialType.System_Int32
            || p3.RefKind != RefKind.Out || p3.Type.SpecialType != SpecialType.System_Int32
            || p4.RefKind != RefKind.None || p4.Type.SpecialType != SpecialType.System_Boolean)
            return false;
        string? runtimeName = method.Name switch
        {
            "EncodeToUtf8" when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Byte) => "csrt_base64_encode_u8",
            "EncodeToChars" when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Char) => "csrt_base64_encode_u16",
            "DecodeFromUtf8" when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Byte) => "csrt_base64_decode_u8",
            "DecodeFromChars" when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Char) && IsSpan(p1, "Span", SpecialType.System_Byte) => "csrt_base64_decode_u16",
            _ => null,
        };
        if (runtimeName is null) return false;
        var rt = Runtime(runtimeName, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.I32);
        Llvm.AddFunctionAttribute(rt.Fn, "nounwind");
        _noThrow.Add(rt.Fn.Handle);
        var fn = _functions[method].Fn;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var srcPtr = b.ExtractValue(fn.Param(0), 0);
        var srcLen = b.ExtractValue(fn.Param(0), 1);
        var dstPtr = b.ExtractValue(fn.Param(1), 0);
        var dstLen = b.ExtractValue(fn.Param(1), 1);
        var isFinal = b.Cast(LLVMOpcode.ZExt, fn.Param(4), Llvm.I32);
        b.Ret(b.Call(rt.Type, rt.Fn, [srcPtr, srcLen, dstPtr, dstLen, fn.Param(2), fn.Param(3), isFinal]));
        Llvm.AddFunctionAttribute(fn, "nounwind");
        _noThrow.Add(fn.Handle);
        return true;
    }

    private bool TryEmitAsciiSimdStub(IMethodSymbol method)
    {
        if (method is not { IsStatic: true, IsGenericMethod: false, Parameters.Length: 3, ReturnType.SpecialType: SpecialType.System_UIntPtr })
            return false;
        if (method.ContainingType is not { Name: "Ascii", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace: { Name: "Upstream", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } } } } })
            return false;
        if (method.Parameters[2].Type.SpecialType != SpecialType.System_UIntPtr) return false;
        string? runtimeName = (method.Name, method.Parameters[0].Type, method.Parameters[1].Type) switch
        {
            ("NarrowUtf16ToAscii", IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Char }, IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Byte }) => "csrt_narrow_utf16_to_ascii",
            ("WidenAsciiToUtf16", IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Byte }, IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Char }) => "csrt_widen_ascii_to_utf16",
            _ => null,
        };
        if (runtimeName is null) return false;
        var nintType = Types.PointerSize == 8 ? Llvm.I64 : Llvm.I32;
        var rt = Runtime(runtimeName, nintType, Llvm.Ptr, Llvm.Ptr, nintType);
        Llvm.AddFunctionAttribute(rt.Fn, "nounwind");
        _noThrow.Add(rt.Fn.Handle);
        var fn = _functions[method].Fn;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        b.Ret(b.Call(rt.Type, rt.Fn, [fn.Param(0), fn.Param(1), fn.Param(2)]));
        Llvm.AddFunctionAttribute(fn, "nounwind");
        _noThrow.Add(fn.Handle);
        return true;
    }

    private bool TryEmitHexSimdStub(IMethodSymbol method)
    {
        if (method is not { IsStatic: true, IsGenericMethod: false, Parameters.Length: 3 })
            return false;
        if (method.ContainingType is not { Name: "HexConverter", ContainingNamespace: { Name: "System", ContainingNamespace: { Name: "Upstream", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } } } })
            return false;
        static bool IsSpan(ITypeSymbol t, string name, SpecialType elem) =>
            t is INamedTypeSymbol { Name: var n, Arity: 1, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } s
            && n == name && s.TypeArguments[0].SpecialType == elem;
        var p0 = method.Parameters[0].Type;
        var p1 = method.Parameters[1].Type;
        var p2 = method.Parameters[2];
        var (runtimeName, isDecode) = (method.Name, method.ReturnType.SpecialType, p2.RefKind, p2.Type) switch
        {
            ("EncodeToUtf8", SpecialType.System_Void, RefKind.None, INamedTypeSymbol { Name: "Casing" })
                when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Byte)
                => ("csrt_hex_encode_u8", false),
            ("EncodeToUtf16", SpecialType.System_Void, RefKind.None, INamedTypeSymbol { Name: "Casing" })
                when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Char)
                => ("csrt_hex_encode_u16", false),
            ("TryDecodeFromUtf8", SpecialType.System_Boolean, RefKind.Out, { SpecialType: SpecialType.System_Int32 })
                when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Byte) && IsSpan(p1, "Span", SpecialType.System_Byte)
                => ("csrt_hex_decode_u8", true),
            ("TryDecodeFromUtf16", SpecialType.System_Boolean, RefKind.Out, { SpecialType: SpecialType.System_Int32 })
                when IsSpan(p0, "ReadOnlySpan", SpecialType.System_Char) && IsSpan(p1, "Span", SpecialType.System_Byte)
                => ("csrt_hex_decode_u16", true),
            _ => (null, false),
        };
        if (runtimeName is null) return false;
        var fn = _functions[method].Fn;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var srcPtr = b.ExtractValue(fn.Param(0), 0);
        var srcLen = b.ExtractValue(fn.Param(0), 1);
        var dstPtr = b.ExtractValue(fn.Param(1), 0);
        if (isDecode)
        {
            var rt = Runtime(runtimeName, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.Ptr);
            Llvm.AddFunctionAttribute(rt.Fn, "nounwind");
            _noThrow.Add(rt.Fn.Handle);
            var ok = b.Call(rt.Type, rt.Fn, [srcPtr, srcLen, dstPtr, fn.Param(2)]);
            b.Ret(b.ICmp(LLVMIntPredicate.NE, ok, Llvm.ConstInt(Llvm.I32, 0)));
        }
        else
        {
            var rt = Runtime(runtimeName, Llvm.Void, Llvm.Ptr, Llvm.I32, Llvm.Ptr, Llvm.I32);
            Llvm.AddFunctionAttribute(rt.Fn, "nounwind");
            _noThrow.Add(rt.Fn.Handle);
            b.Call(rt.Type, rt.Fn, [srcPtr, srcLen, dstPtr, fn.Param(2)]);
            b.RetVoid();
        }
        Llvm.AddFunctionAttribute(fn, "nounwind");
        _noThrow.Add(fn.Handle);
        return true;
    }

    private void EmitIlMethod(IlAssembly assembly, IMethodSymbol method)
    {
        if (method.IsAbstract || IsExternal(method)) return;
        if (!assembly.IsCoreLib && IlBoundary(method) is { } boundary)
        {
            _ilBoundaries.Add((method, boundary));
            ReplaceWithStub(method, boundary);
            return;
        }
        if (TryEmitAsciiSimdStub(method)) return;
        if (TryEmitHexSimdStub(method)) return;
        if (TryEmitBase64SimdStub(method)) return;
        var location = IlSyntax(assembly).Plain.GetLocation();
        try
        {
            if (method.OriginalDefinition.MetadataToken == 0)
                throw new CompileError("CSLLVM0001", $"not supported by csharpc yet: '{method}' has no metadata definition (synthesized by Roslyn) [in {assembly.Name}.dll]", location);
            var block = assembly.Body(method);
            // Runtime-implemented delegate Invoke (ECMA-335 II.14.6: RVA 0, MethodImplAttributes.Runtime),
            // e.g. System.Xml.Serialization.XmlSerializationCollectionFixupCallback.Invoke when bound via ldftn/newobj.
            if (block is null && method.ContainingType.TypeKind == TypeKind.Delegate && method.Name == "Invoke"
                && (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.Runtime) != 0)
            {
                new FunctionCodeGen(this, method, _functions[method]).EmitDelegateInvokeThunk();
                return;
            }
            // C#'s `extern` without [DllImport] or any other implementation: .NET loads the program and throws
            // BadImageFormatException when the method is called, as the source path does (EmitBodylessExternStub).
            if (block is null && !assembly.IsCoreLib && !method.IsAbstract
                && (method.MethodImplementationFlags & (System.Reflection.MethodImplAttributes.InternalCall | System.Reflection.MethodImplAttributes.Runtime)) == 0
                && !method.GetAttributes().Any(a => a.AttributeClass?.Name is "UnsafeAccessorAttribute" or "WasmImportLinkageAttribute"))
            {
                new FunctionCodeGen(this, null, GetFunction(method)).EmitBodylessExternStub();
                return;
            }
            block = block
                ?? throw new CompileError("CSLLVM0001", $"not supported by csharpc yet: '{method}' has no IL body (runtime-implemented method in {assembly.Name}.dll)", location);
            IlMethodBody body;
            var decodeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try { body = IlMethodBody.For(assembly, method, block); }
            catch (Exception e) when (e is IlException or BadImageFormatException)
            {
                throw new CompileError("CSLLVM0001", $"not supported by csharpc yet: {e.Message} [in '{method}' ({assembly.Name}.dll)]", location);
            }
            finally { Stats.IlDecodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - decodeStart; }
            if (!assembly.IsCoreLib && SrGetterText(assembly, method, body) is { } text)
            {
                EmitStringConstant(method, text);
                return;
            }
            NoteSrLookup(assembly, method);
            if (IlDump is { } dump)
            {
                dump.WriteLine($"=== IL {method.ToDisplayString()}  [{Mangler.Method(method)}]");
                dump.Write(body.Dump());
            }
            PrepareRelowerIfPending(method);
            var fcg = new FunctionCodeGen(this, method, _functions[method], ilBody: body);
            try { fcg.EmitIl(body); }
            catch { fcg.DisposeBuilders(); throw; }
        }
        // The corelib has no unreachable-stub policy: like the source corelib, what it reaches must compile.
        catch (CompileError) when (assembly.IsCoreLib) { throw; }
        catch (CompileError e) { IlMethodFailed(method, e); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (s_trace) Console.Error.WriteLine(e);
            if (assembly.IsCoreLib) throw;
            IlMethodFailed(method, new CompileError("CSLLVM9999",
                $"internal compiler error while lowering '{method}' from IL: {e.GetType().Name}: {e.Message} (set CSHARPC_TRACE=1 for details)", location));
        }
    }

    // ======================================================================================
    // Methods that could not be compiled, and whether the program can reach them
    // ======================================================================================
    //
    // A package's method tables and interface maps reference every virtual method of the types the
    // program uses, so a library pulls in code the program never runs (async helpers, serialization
    // hooks...). A method csharpc cannot compile is therefore not reported as an error right away:
    // its function becomes a stub that ends the program with the diagnostic if it is ever called.
    // At the end, a class-hierarchy analysis from the program's own code decides: reachable stubs are
    // errors, as in the source path; unreachable ones are warnings (CSLLVM0007). The stub never runs
    // silently: calling it prints the diagnostic and aborts.

    private IMethodSymbol? _currentCaller;
    private IMethodSymbol? _cachedCallerKey;
    private HashSet<(IMethodSymbol To, bool Virtual)>? _cachedCallerRefs;
    private readonly Dictionary<IMethodSymbol, HashSet<(IMethodSymbol To, bool Virtual)>> _callerRefsByCaller = new(SymbolEqualityComparer.Default);
    private static readonly CallerRefComparer s_callerRefComparer = new();
    private bool _slotReference;
    private readonly List<(IMethodSymbol? From, IMethodSymbol To, bool Virtual)> _references = [];
    private readonly List<(IMethodSymbol Method, CompileError Error)> _ilFailures = [];

    private sealed class CallerRefComparer : IEqualityComparer<(IMethodSymbol To, bool Virtual)>
    {
        public bool Equals((IMethodSymbol To, bool Virtual) x, (IMethodSymbol To, bool Virtual) y) =>
            x.Virtual == y.Virtual && (ReferenceEquals(x.To, y.To) || SymbolEqualityComparer.Default.Equals(x.To, y.To));
        public int GetHashCode((IMethodSymbol To, bool Virtual) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.To), obj.Virtual);
    }

    /// <summary>The function lowered now references <paramref name="method"/> (a call, a delegate, a thunk...).</summary>
    internal void NoteReference(IMethodSymbol method, bool virtualCall)
    {
        var caller = _currentCaller;
        if (caller is not null)
        {
            HashSet<(IMethodSymbol To, bool Virtual)>? refs;
            if (ReferenceEquals(caller, _cachedCallerKey))
            {
                refs = _cachedCallerRefs;
            }
            else
            {
                if (!_callerRefsByCaller.TryGetValue(caller, out refs))
                    _callerRefsByCaller[caller] = refs = new(s_callerRefComparer);
                _cachedCallerKey = caller;
                _cachedCallerRefs = refs;
            }
            if (!refs!.Add((method, virtualCall))) return;
        }
        _references.Add((caller, method, virtualCall));
    }

    /// <summary>A virtual or interface call site: every override / implementation of the member may run.</summary>
    internal void NoteVirtualCall(IMethodSymbol target) => NoteReference(target, virtualCall: true);

    /// <summary>A check that runs <paramref name="type"/>'s static constructor.</summary>
    internal void NoteClassInit(INamedTypeSymbol type)
    {
        if (type.StaticConstructors.FirstOrDefault() is { } cctor) NoteReference(cctor, virtualCall: false);
    }

    /// <summary>
    /// A function for a method table or interface map slot. Such a reference doesn't make the method
    /// reachable by itself, and an IL method whose signature csharpc cannot represent (no call site can
    /// reach it either: lowering the call would fail first) fills its slot with a stub.
    /// </summary>
    internal LLVMValueRef SlotFunction(IMethodSymbol method)
    {
        var outer = _slotReference;
        _slotReference = true;
        try { return GetFunction(method).Fn; }
        catch (CompileError e) when (IlcMode && e.IsTypeLoad)
        {
            return UnsupportedStub($"{Mangler.Method(method)}$typeload", FunctionTypeOf(method),
                StubFailureMessage(method, e.Message), "System.TypeLoadException");
        }
        catch (CompileError e) when (IsIlMethod(method) && !Il.IsCoreLib(method))
        {
            LLVMTypeRef stubType;
            try { stubType = FunctionTypeOf(method); }
            catch (CompileError) { stubType = Llvm.FunctionType(Llvm.Void); }
            return UnsupportedStub($"{Mangler.Method(method)}$unsupported", stubType,
                StubFailureMessage(method, e.Message));
        }
        finally { _slotReference = outer; }
    }

    private void IlMethodFailed(IMethodSymbol method, CompileError error)
    {
        if (!error.Message.Contains(" [in '", StringComparison.Ordinal))
            error = new CompileError(error.Id, $"{error.Message} [in '{method.OriginalDefinition}' ({Il.OwnerOf(method)?.Name}.dll)]",
                error.Location is { IsInSource: true } ? error.Location : Il.OwnerOf(method) is { } owner ? IlSyntax(owner).Plain.GetLocation() : null)
            {
                IsTypeLoad = error.IsTypeLoad,
            };
        ReplaceWithStub(method, error);
    }

    /// <summary>A method of the program's sources that can't be compiled: a stub, an error if reachable (ReportIlFailures).</summary>
    private void SourceMethodFailed(IMethodSymbol method, CompileError error)
    {
        if (error.Location is not { IsInSource: true } && method.Locations.FirstOrDefault() is { IsInSource: true } at)
            error = new CompileError(error.Id, error.Message, at) { IsTypeLoad = error.IsTypeLoad };
        ReplaceWithStub(method, error);
    }

    /// <summary>The program's own source methods (not the corelib, not IL): whether they run is decided by reachability.</summary>
    private bool IsProgramSourceMethod(IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, Compilation.Assembly) && !CoreLib.IsCoreLib(method);

    private void ReplaceWithStub(IMethodSymbol method, CompileError error)
    {
        if (IlcMode && error.IsTypeLoad)
        {
            var old = _functions[method];
            ReplaceFunction(method, new LoweredFunction(ThrowingStub(old, ScrubCanonicalMarkers(error.Message), "System.TypeLoadException"), old.Type));
            return;
        }
        _ilFailures.Add((method, error));
        if (AllowUnsupported)
        {
            // --allow-unsupported: NotSupportedException with the diagnostic's own text (ModuleCodeGen.AllowUnsupported.cs).
            var old = _functions[method];
            ReplaceFunction(method, new LoweredFunction(ThrowingStub(old, ScrubCanonicalMarkers(error.Message)), old.Type));
            return;
        }
        ReplaceWithStub(method, StubFailureMessage(method, error.Message));
    }

    internal string StubFailureMessage(IMethodSymbol method, string reason)
    {
        var display = IsCanonDependentMethod(method) || IsCanonDependent(method.ContainingType)
            ? method.OriginalDefinition
            : method;
        return ScrubCanonicalMarkers($"'{display}' could not be compiled: {reason}");
    }

    internal static string ScrubCanonicalMarkers(string text)
    {
        if (!IsMarkerName(text)) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            if (text.AsSpan(i).StartsWith("CsharpcCoreLib.__Canon", StringComparison.Ordinal)
                && i + 22 < text.Length && char.IsAsciiDigit(text[i + 22]))
            {
                i += 22;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                sb.Append('T');
            }
            else if (text.AsSpan(i).StartsWith("__Canon", StringComparison.Ordinal)
                && i + 7 < text.Length && char.IsAsciiDigit(text[i + 7]))
            {
                i += 7;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                sb.Append('T');
            }
            else sb.Append(text[i++]);
        }
        return sb.ToString();
    }

    private void ReplaceWithStub(IMethodSymbol method, string message)
    {
        var old = _functions[method];
        var name = Native.TakeName(old.Fn);
        var stub = UnsupportedStub(name + "$unsupported", old.Type, message);
        Native.LLVMReplaceAllUsesWith(old.Fn, stub);
        OnFunctionReplaced(old.Fn, stub);
        Native.LLVMDeleteFunction(old.Fn);
        Native.LLVMSetValueName2(stub, name, (nuint)System.Text.Encoding.UTF8.GetByteCount(name));
        ReplaceFunction(method, new LoweredFunction(stub, old.Type));
    }

    private LLVMValueRef UnsupportedStub(string name, LLVMTypeRef type, string message, string? exceptionTypeName = null)
    {
        var fn = Module.AddFunction(name, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        if (exceptionTypeName is not null)
        {
            EmitThrowingBody(fn, type, message, exceptionTypeName);
            return fn;
        }
        return UnsupportedBody(fn, message);
    }

    /// <summary>Gives <paramref name="fn"/> a body that ends the program with <paramref name="message"/>.</summary>
    internal LLVMValueRef UnsupportedBody(LLVMValueRef fn, string message)
    {
        MarkColdForSize(fn);
        var fail = Runtime("csrt_unsupported_method", Llvm.Void, Llvm.Ptr);
        Llvm.AddFunctionAttribute(fail.Fn, "noreturn");
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        b.Call(fail.Type, fail.Fn, [CString(message)]);
        b.Unreachable();
        return fn;
    }

    private string StubOutcome => AllowUnsupported ? "throws NotSupportedException with this message" : "ends the program";

    /// <summary>Errors for failed IL methods the program can reach; warnings (and the stub) for the rest.</summary>
    private void ReportIlFailures()
    {
        if (_ilFailures.Count == 0 && _ilBoundaries.Count == 0) return;
        var edgesTimer = Stats.Time("IL failure reachability/edges");
        var edges = new Dictionary<ISymbol, List<(IMethodSymbol? From, IMethodSymbol To, bool IsVirtual)>>(SymbolEqualityComparer.Default);
        // The references each instantiation of a generic method or type made: following the definition's merged list would
        // make every instantiation's targets reachable as soon as one instance is (an async corelib method reached through
        // Task.Run made every async method of the program reachable via AsyncTaskMethodBuilder.Start<TStateMachine>, and with them
        // the failures of library code the program never runs).
        var exactEdges = new Dictionary<ISymbol, List<(IMethodSymbol? From, IMethodSymbol To, bool IsVirtual)>>(SymbolEqualityComparer.Default);
        // References made while lowering the open definition itself (not one of its instances).
        var definitionEdges = new Dictionary<ISymbol, List<(IMethodSymbol? From, IMethodSymbol To, bool IsVirtual)>>(SymbolEqualityComparer.Default);
        static void AddEdge(Dictionary<ISymbol, List<(IMethodSymbol? From, IMethodSymbol To, bool IsVirtual)>> map, ISymbol key, (IMethodSymbol? From, IMethodSymbol To, bool IsVirtual) edge)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(edge);
        }
        foreach (var r in _references)
        {
            if (r.From is not { } from) continue;
            var def = from.OriginalDefinition;
            AddEdge(edges, def, r);
            AddEdge(SymbolEqualityComparer.Default.Equals(from, def) ? definitionEdges : exactEdges, from, r);
        }
        edgesTimer.Dispose();
        var reached = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var reachedInstances = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var followedVirtually = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        // CSHARPC_WHY=1: how the program reaches each failing method (the first reference chain found).
        var why = Environment.GetEnvironmentVariable("CSHARPC_WHY") == "1"
            ? new Dictionary<ISymbol, IMethodSymbol?>(SymbolEqualityComparer.Default) : null;
        var work = new Queue<IMethodSymbol>();
        void Reach(IMethodSymbol m, IMethodSymbol? from)
        {
            if (!reachedInstances.Add(m)) return;
            work.Enqueue(m);
            reached.Add(m.OriginalDefinition);
            if (why != null) why[m] = from;
        }
        void Follow(IMethodSymbol? from, IMethodSymbol to, bool isVirtual)
        {
            Reach(to, from);
            // The implementations of a virtual are the same from every call site: expand each target once.
            if (isVirtual && followedVirtually.Add(to.OriginalDefinition))
                foreach (var implementation in PossibleTargets(to)) Reach(implementation, from);
        }
        // Roots: the entry point and what .NET itself calls in the program (overrides and implementations of
        // library members: ToString, Finalize, IComparable...; static constructors, module initializers and
        // native exports), and references made outside the program's methods: by the corelib, by the code
        // csharpc generates (method tables, type metadata, main), and by lambdas and local functions
        // (their bodies are reached through closures the graph doesn't follow).
        if (ProgramEntryPoint is { } entry) Reach(entry, null);
        foreach (var export in _nativeExports) Reach(export.Method, null); // a host calls these
        using (Stats.Time("IL failure reachability/roots"))
        {
            foreach (var root in RuntimeCalledMethods()) Reach(root, null);
            var isRootFrom = new Dictionary<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
            var mentionsProgramTypeCache = new Dictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
            foreach (var (from, to, isVirtual) in _references)
            {
                if (from is null) { Follow(null, to, isVirtual); continue; }
                if (!isRootFrom.TryGetValue(from, out var isRoot))
                    isRootFrom[from] = isRoot = IsNestedFunction(from)
                        ? !IsCoreLibInstanceOverProgramType(from, mentionsProgramTypeCache)
                        : IsIlMethod(from)
                            ? Il.IsCoreLib(from) && !IsCoreLibInstanceOverProgramType(from, mentionsProgramTypeCache)
                            : !IsProgramSourceMethod(from);
                if (isRoot) Follow(from, to, isVirtual);
            }
        }
        using (Stats.Time("IL failure reachability/propagate"))
            while (work.TryDequeue(out var method))
            {
                if (SymbolEqualityComparer.Default.Equals(method, method.OriginalDefinition))
                {
                    if (edges.TryGetValue(method, out var all)) foreach (var (_, to, isVirtual) in all) Follow(method, to, isVirtual);
                    continue;
                }
                bool known = false;
                if (exactEdges.TryGetValue(method, out var own)) { known = true; foreach (var (_, to, isVirtual) in own) Follow(method, to, isVirtual); }
                if (definitionEdges.TryGetValue(method.OriginalDefinition, out var open)) { known = true; foreach (var (_, to, isVirtual) in open) Follow(method, to, isVirtual); }
                // An instantiation that was never lowered by itself (so its references are unknown): the definition's merged
                // references, as before, never fewer. Lowered no-op leaves are recorded in _functions and must not inherit other instantiations' edges.
                if (!known && !_functions.ContainsKey(method) && edges.TryGetValue(method.OriginalDefinition, out var merged)) foreach (var (_, to, isVirtual) in merged) Follow(method, to, isVirtual);
            }

        foreach (var (method, message) in _ilBoundaries)
            if (reached.Contains(method.OriginalDefinition))
                Warnings.Add(new CompileError("CSLLVM0008", $"{message} — '{method}' is compiled as a stub that ends the program with this message if it is called",
                    Il.OwnerOf(method) is { } owner ? IlSyntax(owner).Plain.GetLocation() : null));

        // A construct that also fails elsewhere (a type's layout, a field) is reported there already.
        var reported = Errors.Select(e => (e.Message, e.Location?.ToString())).ToHashSet();
        foreach (var (method, error) in _ilFailures)
        {
            if (why != null && reached.Contains(method.OriginalDefinition))
            {
                Console.Error.WriteLine($"why {method}:");
                ISymbol? step = method;
                for (int depth = 0; step != null && depth < 60 && why.TryGetValue(step, out var parent); depth++, step = parent)
                    Console.Error.WriteLine($"    <- {(parent == null ? "(program)" : parent.ToString())}");
            }
            if (reached.Contains(method.OriginalDefinition) && !IsSpeculativeInstance(method))
            {
                // --allow-unsupported: a warning with the same code and text, and the method throws it when called; never for Main.
                if (!AllowUnsupported) Errors.Add(error);
                else if (IsProgramEntryPoint(method)) { Errors.Add(error); Errors.Add(EntryPointStubError(method, error.Message, error.Location)); }
                else ConvertedErrors.Add(error);
            }
            else if (!reported.Contains((error.Message, error.Location?.ToString()))) Warnings.Add(new CompileError("CSLLVM0007",
                IsSpeculativeInstance(method)
                    ? $"{error.Message} — the type is an instantiation made for reflection (MakeGenericType), so the method was compiled as a stub that {StubOutcome} if it is ever called"
                    : $"{error.Message} — the program does not reach this method (class-hierarchy analysis), so it was compiled as a stub that {StubOutcome} if it is ever called",
                error.Location));
        }
    }

    /// <summary>
    /// A corelib method instantiated over a type of the program or of a library (PooledStateMachine&lt;T, Npgsql's state machine&gt;.MoveNext):
    /// it exists because some method of the program asked for it, so what it references is reachable when that method is,
    /// not a root. (As a root, the instance a failed method asked for before it failed would keep that method reachable.)
    /// </summary>
    private bool IsCoreLibInstanceOverProgramType(IMethodSymbol method, Dictionary<ITypeSymbol, bool> mentionsCache)
    {
        if (!Il.IsCoreLib(method)) return false;
        // A lambda or local function is an instance of the method it is in (and of that method's type).
        for (ISymbol? symbol = method; symbol is IMethodSymbol m; symbol = m.ContainingSymbol)
        {
            var mArgs = m.TypeArguments;
            for (int i = 0; i < mArgs.Length; i++)
                if (MentionsProgramType(mArgs[i], mentionsCache)) return true;
            for (INamedTypeSymbol? type = m.ContainingType; type is not null; type = type.ContainingType)
            {
                var tArgs = type.TypeArguments;
                for (int i = 0; i < tArgs.Length; i++)
                    if (MentionsProgramType(tArgs[i], mentionsCache)) return true;
            }
        }
        return false;
    }

    private bool MentionsProgramType(ITypeSymbol type, Dictionary<ITypeSymbol, bool> cache)
    {
        if (cache.TryGetValue(type, out var cached)) return cached;
        bool result;
        if (type is IArrayTypeSymbol array)
            result = MentionsProgramType(array.ElementType, cache);
        else if (type is IPointerTypeSymbol pointer)
            result = MentionsProgramType(pointer.PointedAtType, cache);
        else if (type is INamedTypeSymbol named)
        {
            result = Il.Contains(named.ContainingAssembly) && !Il.IsCoreLib(named);
            if (!result)
            {
                var args = named.TypeArguments;
                for (int i = 0; i < args.Length; i++)
                    if (MentionsProgramType(args[i], cache)) { result = true; break; }
            }
            if (!result && named.ContainingType is { } outer)
                result = MentionsProgramType(outer, cache);
        }
        else
            result = false;
        return cache[type] = result;
    }

    /// <summary>
    /// Source methods the runtime or the library may call without a call site in the program: overrides of
    /// library virtuals, implementations of library interfaces, static constructors, module initializers
    /// and [UnmanagedCallersOnly] exports.
    /// </summary>
    private IEnumerable<IMethodSymbol> RuntimeCalledMethods()
    {
        foreach (var type in _userTypes)
        {
            if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly) || CoreLib.IsCoreLib(type)) continue;
            foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.MethodKind == MethodKind.StaticConstructor
                    || (m.IsOverride && !IsUserMethod(ClassLayout.RootOf(m)) && !IsUndispatchedLibraryVirtual(ClassLayout.RootOf(m)))
                    || m.ExplicitInterfaceImplementations.Any(i => !IsUserType(i.ContainingType))
                    || m.GetAttributes().Any(a => a.AttributeClass?.Name is "ModuleInitializerAttribute" or "UnmanagedCallersOnlyAttribute"))
                    yield return m;
            }
            foreach (var itf in type.AllInterfaces)
            {
                if (IsUserType(itf)) continue;
                foreach (var member in itf.GetMembers().OfType<IMethodSymbol>())
                    if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                        && SymbolEqualityComparer.Default.Equals(implementation.ContainingAssembly, Compilation.Assembly))
                        yield return implementation;
            }
        }
    }

    /// <summary>Overrides (class virtuals) or implementations (interface members) a virtual call to <paramref name="target"/> can run.</summary>
    private IEnumerable<IMethodSymbol> PossibleTargets(IMethodSymbol target)
    {
        var definition = target.OriginalDefinition;
        if (definition.ContainingType.TypeKind == TypeKind.Interface)
        {
            var itf = definition.ContainingType;
            foreach (var (type, implemented) in InterfaceImplementers(itf))
            {
                var member = implemented.GetMembers(definition.Name).OfType<IMethodSymbol>()
                    .FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, definition));
                if (member is not null && type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation)
                {
                    yield return implementation;
                    // The implementing method may be a virtual of a base class that `type` (or a class
                    // derived from it) overrides: the interface call dispatches to the override.
                    if (implementation.IsVirtual || implementation.IsAbstract || implementation.IsOverride)
                        foreach (var overrider in ClassOverrides(implementation)) yield return overrider;
                }
            }
            yield break;
        }
        foreach (var overrider in ClassOverrides(definition)) yield return overrider;
    }

    private Dictionary<INamedTypeSymbol, List<(INamedTypeSymbol Type, INamedTypeSymbol Implemented)>>? _interfaceImplementers;

    /// <summary>
    /// The hierarchy's types implementing an instantiation of <paramref name="definition"/>, with that
    /// instantiation, in HierarchyTypes order: indexed once (the hierarchy is fixed by then) instead of a scan of
    /// every type's interfaces per interface member (~70 s of a Roslyn-sized program's reachability).
    /// </summary>
    private List<(INamedTypeSymbol Type, INamedTypeSymbol Implemented)> InterfaceImplementers(INamedTypeSymbol definition)
    {
        if (_interfaceImplementers is null)
        {
            _interfaceImplementers = new(SymbolEqualityComparer.Default);
            foreach (var type in HierarchyTypes)
                foreach (var implemented in type.AllInterfaces)
                {
                    if (!_interfaceImplementers.TryGetValue(implemented.OriginalDefinition, out var list))
                        _interfaceImplementers[implemented.OriginalDefinition] = list = [];
                    list.Add((type, implemented));
                }
        }
        return _interfaceImplementers.TryGetValue(definition.OriginalDefinition, out var found) ? found : [];
    }

    /// <summary>
    /// Every method of the hierarchy that fills <paramref name="definition"/>'s vtable slot. Roots are compared
    /// through the corelib's shadows: the corelib's StreamReader calls StreamImpl.Read, which DeflateStream (IL)
    /// overrides as System.IO.Stream.Read. Indexed once (like <see cref="InterfaceImplementers"/>) once the
    /// hierarchy is fixed instead of scanning every type per virtual root.
    /// </summary>
    private List<IMethodSymbol> ClassOverrides(IMethodSymbol definition)
    {
        if (_classOverrides is null)
        {
            _classOverrides = new(SymbolEqualityComparer.Default);
            foreach (var type in HierarchyTypes)
                foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
                {
                    if (!m.IsVirtual && !m.IsOverride) continue;
                    var mRoot = CoreLib.Map(ClassLayout.RootOf(m));
                    if (!_classOverrides.TryGetValue(mRoot, out var list))
                        _classOverrides[mRoot] = list = [];
                    list.Add(m);
                }
        }
        var root = CoreLib.Map(ClassLayout.RootOf(definition.OriginalDefinition));
        return _classOverrides.TryGetValue(root, out var found) ? found : [];
    }

    private Dictionary<IMethodSymbol, List<IMethodSymbol>>? _classOverrides;

    /// <summary>beforefieldinit: the type's initializer runs on first static field access, not on first use (ECMA-335 II.10.5.3.3).</summary>
    private bool IlBeforeFieldInit(INamedTypeSymbol type) =>
        Il.OwnerOf(type) is { } owner && (owner.AttributesOf(type) & TypeAttributes.BeforeFieldInit) != 0;
}
