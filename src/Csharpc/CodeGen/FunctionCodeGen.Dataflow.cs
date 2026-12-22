using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

public sealed partial class FunctionCodeGen
{
    private Dictionary<int, List<ITypeSymbol>>? _ilStoreKnownTypes;
    private Dictionary<int, IlTypeArray?>? _ilLocalTypeArrays;
    private Dictionary<int, IReadOnlyList<IMethodSymbol>?>? _ilLocalMethods;
    private Dictionary<CaptureId, List<IOperation>>? _flowCapturesById;

    private IReadOnlyList<ITypeSymbol> KnownDataflowTypeofValues(IOperation? value, HashSet<IOperation>? seen = null)
    {
        seen ??= [];
        while (value is IConversionOperation { Operand: { } inner }) value = inner;
        if (value is null || !seen.Add(value)) return [];
        switch (value)
        {
            case ITypeOfOperation t:
                return [t.TypeOperand];
            case ILocalReferenceOperation { Local: { IsConst: false, RefKind: RefKind.None } local }:
                return TypeofAssignedTo(local);
            case IFlowCaptureReferenceOperation capRef when _cfg is not null:
            {
                var captures = FlowCapturesById();
                if (!captures.TryGetValue(capRef.Id, out var capturedValues)) return [];
                var list = new List<ITypeSymbol>();
                foreach (var cv in capturedValues)
                    foreach (var t in KnownDataflowTypeofValues(cv, seen))
                        if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
                return list;
            }
            case IConditionalOperation cond:
            {
                var list = new List<ITypeSymbol>();
                foreach (var t in KnownDataflowTypeofValues(cond.WhenTrue, seen))
                    if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
                foreach (var t in KnownDataflowTypeofValues(cond.WhenFalse, seen))
                    if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
                return list;
            }
            case ICoalesceOperation coal:
            {
                var list = new List<ITypeSymbol>();
                foreach (var t in KnownDataflowTypeofValues(coal.Value, seen))
                    if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
                foreach (var t in KnownDataflowTypeofValues(coal.WhenNull, seen))
                    if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
                return list;
            }
            case IInvocationOperation { TargetMethod: { Name: "GetType", Parameters.IsEmpty: true, ContainingType.SpecialType: SpecialType.System_Object }, Instance: { } getTypeInst }:
            {
                while (getTypeInst is IConversionOperation { Operand: { } convInner }) getTypeInst = convInner;
                if (TypeOf(getTypeInst) is { } staticType)
                {
                    var resolved = S(staticType);
                    // Boxing a Nullable<T> yields its underlying T (or null), never Nullable<T>.
                    if (resolved is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                        resolved = nullable.TypeArguments[0];
                    if (resolved is { IsSealed: true } sealedType
                        && sealedType.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
                        && !TypeSubstitution.IsOpen(sealedType) && !_m.IsCanonDependent(sealedType))
                        return [sealedType];
                }
                return [];
            }
            case IInvocationOperation { TargetMethod.Name: "GetTypeInfo", Arguments: [{ Value: { } viaInfo }] }:
                return KnownDataflowTypeofValues(viaInfo, seen);
            case IInvocationOperation { TargetMethod: { Name: "AsType", ContainingType.Name: "TypeInfo" }, Instance: { } infoInst }:
                return KnownDataflowTypeofValues(infoInst, seen);
            case IInvocationOperation { TargetMethod: { Name: "MakeGenericType", ContainingType.Name: "Type" }, Instance: { } genInst, Arguments: [var typeArgs] }:
            {
                var openCandidates = KnownDataflowTypeofValues(genInst, seen);
                if (openCandidates.Count == 0) return [];
                var elementValues = SourceTypeArrayValues(typeArgs.Value);
                ITypeSymbol?[]? resolvedArgs = null;
                if (elementValues is not null)
                {
                    resolvedArgs = new ITypeSymbol?[elementValues.Count];
                    for (var i = 0; i < elementValues.Count; i++)
                    {
                        var known = KnownDataflowTypeofValues(elementValues[i], seen);
                        resolvedArgs[i] = known.Count == 1 ? known[0] : null;
                    }
                }
                var results = new List<ITypeSymbol>();
                foreach (var cand in openCandidates)
                {
                    if (_m.ResolveConstructedResult(S(cand), resolvedArgs) is { } res && !results.Contains(res, SymbolEqualityComparer.Default))
                        results.Add(res);
                }
                return results;
            }
            default:
                return [];
        }
    }

    private Dictionary<CaptureId, List<IOperation>> FlowCapturesById()
    {
        if (_flowCapturesById is not null) return _flowCapturesById;
        var map = _flowCapturesById = [];
        if (_cfg is null) return map;
        foreach (var block in _cfg.Blocks.Keys)
        {
            foreach (var op in block.Operations)
                foreach (var desc in op.DescendantsAndSelf())
                    if (desc is IFlowCaptureOperation cap)
                        (map.TryGetValue(cap.Id, out var list) ? list : map[cap.Id] = []).Add(cap.Value);
            if (block.BranchValue is { } bv)
                foreach (var desc in bv.DescendantsAndSelf())
                    if (desc is IFlowCaptureOperation cap)
                        (map.TryGetValue(cap.Id, out var list) ? list : map[cap.Id] = []).Add(cap.Value);
        }
        return map;
    }

    private IReadOnlyList<IOperation>? SourceTypeArrayValues(IOperation? op)
    {
        while (op is IConversionOperation { Operand: { } inner }) op = inner;
        switch (op)
        {
            case IArrayCreationOperation { Initializer.ElementValues: var elements }:
                return elements;
            case ICollectionExpressionOperation { Elements: var elements }:
                return elements;
            case ILocalReferenceOperation { Local: { IsConst: false, RefKind: RefKind.None } local }
                when local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } initSyntax }
                && _m.Compilation.ContainsSyntaxTree(initSyntax.SyntaxTree)
                && _cfg is not null:
                return FindLocalArrayInitializer(local);
            default:
                return null;
        }
    }

    private IReadOnlyList<IOperation>? FindLocalArrayInitializer(ILocalSymbol local)
    {
        if (_cfg is null) return null;
        static IEnumerable<IOperation> AllOps(IOperation? root) => root is null ? [] : root.DescendantsAndSelf();
        static bool SameTypeElement(IOperation a, IOperation b)
        {
            while (a is IConversionOperation { Operand: { } ia }) a = ia;
            while (b is IConversionOperation { Operand: { } ib }) b = ib;
            return a is ITypeOfOperation ta && b is ITypeOfOperation tb
                && SymbolEqualityComparer.Default.Equals(ta.TypeOperand, tb.TypeOperand);
        }
        IReadOnlyList<IOperation>? found = null;
        foreach (var block in _cfg.Blocks.Keys)
        {
            foreach (var op in block.Operations.SelectMany(AllOps).Concat(AllOps(block.BranchValue)))
            {
                if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation lr, Value: var val }
                    && SymbolEqualityComparer.Default.Equals(lr.Local, local))
                {
                    while (val is IConversionOperation { Operand: { } inner }) val = inner;
                    IReadOnlyList<IOperation>? elems = val switch
                    {
                        IArrayCreationOperation { Initializer.ElementValues: var e } => e,
                        ICollectionExpressionOperation { Elements: var c } => c,
                        _ => null,
                    };
                    if (elems is null) return null; // unknown store taints the local
                    if (found is null) found = elems;
                    else if (found.Count != elems.Count || !found.Zip(elems).All(p => SameTypeElement(p.First, p.Second)))
                        return null; // conflicting arrays taint the local
                }
            }
        }
        return found;
    }

    private IReadOnlyList<IMethodSymbol> SourceKnownMethods(IOperation? op, int depth = 0)
    {
        if (depth > 8) return [];
        while (op is IConversionOperation { Operand: { } inner }) op = inner;
        switch (op)
        {
            case IInvocationOperation { TargetMethod: { Name: "GetMethod" or "GetDeclaredMethod", ContainingType.Name: "Type" or "TypeInfo" }, Instance: { } inst } inv
                when inv.Arguments is [{ Value.ConstantValue: { HasValue: true, Value: string methodName } }, ..]:
            {
                var receiverTypes = KnownTypeofValues(inst);
                if (receiverTypes.Count == 0) return [];
                var methodParams = inv.TargetMethod.OriginalDefinition.Parameters;
                int? genericArity = methodParams.Length >= 2 && methodParams[1].Type.SpecialType == SpecialType.System_Int32
                    && inv.Arguments.Length >= 2 && inv.Arguments[1].Value.ConstantValue is { HasValue: true, Value: int ga } ? ga : null;
                int? paramCount = null;
                for (var i = 1; i < inv.Arguments.Length; i++)
                {
                    if (inv.Arguments[i].Parameter?.Type is IArrayTypeSymbol && SourceTypeArrayValues(inv.Arguments[i].Value) is { } elems)
                        paramCount = elems.Count;
                }
                var results = new List<IMethodSymbol>();
                foreach (var rt in receiverTypes)
                    foreach (var cand in ModuleCodeGen.ResolveCandidateMethods(S(rt), methodName, genericArity, paramCount))
                        if (!results.Contains(cand, SymbolEqualityComparer.Default)) results.Add(cand);
                return results;
            }
            case ILocalReferenceOperation { Local: { IsConst: false, RefKind: RefKind.None } local } when _cfg is not null:
            {
                var results = new List<IMethodSymbol>();
                foreach (var block in _cfg.Blocks.Keys)
                    foreach (var stmt in block.Operations)
                        if (stmt is ISimpleAssignmentOperation { Target: ILocalReferenceOperation lr, Value: var val }
                            && SymbolEqualityComparer.Default.Equals(lr.Local, local))
                            foreach (var m in SourceKnownMethods(val, depth + 1))
                                if (!results.Contains(m, SymbolEqualityComparer.Default)) results.Add(m);
                return results;
            }
            default:
                return [];
        }
    }

    private void NoteSourceReflectedCall(IInvocationOperation inv, IMethodSymbol target)
    {
        var reflectedName = inv.Arguments is [{ Value.ConstantValue: { HasValue: true, Value: string name } }, ..] ? name : null;
        var hasBindingFlags = ModuleCodeGen.HasBindingFlagsParameter(target);
        var constantFlags = ModuleCodeGen.TryExtractBindingFlags(target, i =>
            i < inv.Arguments.Length && inv.Arguments[i].Value.ConstantValue is { HasValue: true, Value: var v } ? v : null);

        var viaGetTypeInfo = inv.Instance is IInvocationOperation { TargetMethod.Name: "GetTypeInfo", Arguments: [{ Value: var viaArg }] } ? viaArg : null;
        var receiverOp = viaGetTypeInfo ?? inv.Instance;

        if (receiverOp is not null && target.ContainingType is { Name: "Type" or "TypeInfo" })
        {
            var receivers = KnownTypeofValues(receiverOp);
            foreach (var known in receivers)
                NoteReflectedType(target, S(known), reflectedName, hasBindingFlags, constantFlags);

            if (target.Name == "MakeGenericType" && inv.Arguments is [var typeArgsArg]
                && target.ContainingType is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            {
                var elements = SourceTypeArrayValues(typeArgsArg.Value);
                if (elements is not null)
                {
                    var argLists = ExpandKnownTypeCombinations(elements);
                    if (argLists is not null)
                    {
                        foreach (var known in receivers)
                            foreach (var combo in argLists)
                                _m.NoteMakeGenericTypeSite(S(known), combo);
                    }
                    else
                    {
                        foreach (var known in receivers)
                            if (S(known) is INamedTypeSymbol { IsGenericType: true } open && (open.IsUnboundGenericType || open.IsDefinition))
                                _m.MarkDynamicallyAccessed(open, ModuleCodeGen.DamConstructors);
                    }
                }
                else
                {
                    foreach (var known in receivers)
                        if (S(known) is INamedTypeSymbol { IsGenericType: true } open && (open.IsUnboundGenericType || open.IsDefinition))
                            _m.MarkDynamicallyAccessed(open, ModuleCodeGen.DamConstructors);
                }
            }
        }

        if (target is { Name: "MakeGenericMethod", ContainingType.Name: "MethodInfo" or "MethodBase" }
            && inv.Instance is not null && inv.Arguments is [var methodArgsArg]
            && SourceTypeArrayValues(methodArgsArg.Value) is { } methodArgElements
            && ExpandKnownTypeCombinations(methodArgElements) is { } methodArgCombos)
        {
            foreach (var candidateMethod in SourceKnownMethods(inv.Instance))
                foreach (var combo in methodArgCombos)
                    _m.NoteMakeGenericMethodSite(S(candidateMethod), combo);
        }
    }

    private List<ITypeSymbol[]>? ExpandKnownTypeCombinations(IReadOnlyList<IOperation> elements)
    {
        if (elements.Count == 0 || elements.Count > 16) return null;
        var perSlot = new IReadOnlyList<ITypeSymbol>[elements.Count];
        long total = 1;
        for (var i = 0; i < elements.Count; i++)
        {
            var values = KnownTypeofValues(elements[i]);
            if (values.Count == 0) return null;
            perSlot[i] = values;
            total *= values.Count;
            if (total > 32) return null;
        }
        var result = new List<ITypeSymbol[]>((int)total);
        void Build(int idx, ITypeSymbol[] cur)
        {
            if (idx == elements.Count) { result.Add((ITypeSymbol[])cur.Clone()); return; }
            foreach (var t in perSlot[idx]) { cur[idx] = S(t); Build(idx + 1, cur); }
        }
        Build(0, new ITypeSymbol[elements.Count]);
        return result;
    }

    private IReadOnlyList<ITypeSymbol> IlKnownDataflowTypeofValues(IlEntry entry)
    {
        if (entry is { Kind: IlKind.Ref, CandidateTypes: { Count: > 0 } candidates }) return candidates;
        if (entry is { Kind: IlKind.Ref, Symbol: ITypeSymbol type }) return [type];
        if (entry is { Kind: IlKind.Ref, FromLocal: { } local })
        {
            var fromScan = IlTypeofStoredIn(local);
            if (_ilStoreKnownTypes is null || !_ilStoreKnownTypes.TryGetValue(local, out var stored) || stored.Count == 0)
                return fromScan;
            if (fromScan.Count == 0) return stored;
            var merged = new List<ITypeSymbol>(fromScan);
            foreach (var t in stored)
                if (!merged.Contains(t, SymbolEqualityComparer.Default)) merged.Add(t);
            return merged;
        }
        return [];
    }

    private void TrackIlLocalStore(int index, IlEntry value)
    {
        if (value.TypeArray is { } typeArray)
        {
            var map = _ilLocalTypeArrays ??= [];
            if (map.TryGetValue(index, out var existing))
            {
                // A prior unknown or conflicting-length store stored null (tainted): keep it unknown.
                if (existing is not null && !ReferenceEquals(existing, typeArray))
                    map[index] = IlTypeArray.Merge(existing, typeArray);
            }
            else
            {
                map[index] = typeArray.Clone();
            }
        }
        else if (IlLocal(index).Type is IArrayTypeSymbol
            || value.Type is IArrayTypeSymbol
            || (_ilLocalTypeArrays is not null && _ilLocalTypeArrays.ContainsKey(index)))
        {
            // Storing an unknown/untracked array into this local taints it so neither earlier nor
            // later known array stores treat the local as holding one definite Type[].
            (_ilLocalTypeArrays ??= [])[index] = null;
        }

        static bool IsMethodInfoType(ITypeSymbol? type)
        {
            for (var t = type as INamedTypeSymbol; t is not null; t = t.BaseType)
                if (t is { Name: "MethodInfo" or "MethodBase", ContainingNamespace: { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } })
                    return true;
            return false;
        }
        IReadOnlyList<IMethodSymbol>? incomingMethods = value.MethodCandidates is { Count: > 0 } candidates ? candidates
            : value.Symbol is IMethodSymbol methodSymbol ? [methodSymbol]
            : null;
        if (incomingMethods is not null)
        {
            var map = _ilLocalMethods ??= [];
            if (map.TryGetValue(index, out var existing))
            {
                if (existing is not null)
                {
                    List<IMethodSymbol> merged = [.. existing];
                    foreach (var m in incomingMethods)
                        if (!merged.Contains(m, SymbolEqualityComparer.Default)) merged.Add(m);
                    map[index] = merged;
                }
            }
            else
            {
                map[index] = [.. incomingMethods];
            }
        }
        else if (IsMethodInfoType(IlLocal(index).Type)
            || IsMethodInfoType(value.Type)
            || (_ilLocalMethods is not null && _ilLocalMethods.ContainsKey(index)))
        {
            (_ilLocalMethods ??= [])[index] = null;
        }

        var known = IlKnownTypeofValues(value);
        if (known.Count > 0)
        {
            var map = _ilStoreKnownTypes ??= [];
            if (!map.TryGetValue(index, out var list)) map[index] = list = [];
            foreach (var t in known)
                if (!list.Contains(t, SymbolEqualityComparer.Default)) list.Add(t);
        }
    }

    private IlEntry ApplyIlLocalLoad(int index, ITypeSymbol localType, IlEntry loaded)
    {
        if (loaded.Kind == IlKind.Ref && _m.IsDamTypeLocation(localType))
            loaded = loaded with { FromLocal = index };
        if (_ilLocalTypeArrays is not null && _ilLocalTypeArrays.TryGetValue(index, out var typeArr) && typeArr is not null)
            loaded = loaded with { TypeArray = typeArr };
        if (_ilLocalMethods is not null && _ilLocalMethods.TryGetValue(index, out var methods) && methods is { Count: > 0 } && loaded.MethodCandidates is null)
            loaded = loaded with { MethodCandidates = methods };
        return loaded;
    }

    private void NoteIlReflectedCall(IMethodSymbol method, IlEntry? receiver, IlEntry[] args,
        out ISymbol? resultSymbol, out int? forwardFromLocal, out IReadOnlyList<IMethodSymbol>? methodCandidates)
    {
        resultSymbol = null;
        forwardFromLocal = null;
        methodCandidates = null;

        if (method is { Name: "GetType", Parameters.IsEmpty: true, ContainingType.SpecialType: SpecialType.System_Object }
            && receiver is { } gtRec)
        {
            var rawType = gtRec.Unboxed?.Type ?? gtRec.Type;
            if (rawType is not null)
            {
                var resolved = S(rawType);
                if (resolved is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                    resolved = nullable.TypeArguments[0];
                if (resolved is { IsSealed: true } sealedType
                    && sealedType.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
                    && !TypeSubstitution.IsOpen(sealedType) && !_m.IsCanonDependent(sealedType))
                {
                    resultSymbol = sealedType;
                    return;
                }
            }
        }
        if (method is { Name: "GetTypeInfo", ContainingType.Name: "IntrospectionExtensions" } && args.Length == 1)
        {
            var known = IlKnownTypeofValues(args[0]);
            if (known.Count == 1) resultSymbol = known[0];
            forwardFromLocal = args[0].FromLocal;
            return;
        }
        if (method is { Name: "AsType", ContainingType.Name: "TypeInfo" } && receiver is { } infoRec)
        {
            var known = IlKnownTypeofValues(infoRec);
            if (known.Count == 1) resultSymbol = known[0];
            forwardFromLocal = infoRec.FromLocal;
            return;
        }

        var reflectedName = args is [{ Constant: string name }, ..] ? name : null;
        var hasBindingFlags = ModuleCodeGen.HasBindingFlagsParameter(method);
        var constantFlags = ModuleCodeGen.TryExtractBindingFlags(method, i => i < args.Length ? args[i].Constant : null);

        var reflectedKnown = false;
        IReadOnlyList<ITypeSymbol> receiverTypes = [];
        if (receiver is { } rec && method.ContainingType is { Name: "Type" or "TypeInfo" })
        {
            receiverTypes = IlKnownTypeofValues(rec);
            foreach (var known in receiverTypes)
            {
                reflectedKnown = true;
                NoteReflectedType(method, S(known), reflectedName, hasBindingFlags, constantFlags);
            }
        }

        if (method.Name == "MakeGenericType" && method.ContainingType is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
        {
            IlTypeArray? rawArgArray = args is [{ TypeArray: { } ta }] ? ta : null;
            var combos = ModuleCodeGen.ExpandTypeArrayCombinations(rawArgArray, S);

            if (!reflectedKnown)
            {
                foreach (var candidate in IlTypeofOperandsOfMethod().Where(t => t is INamedTypeSymbol { IsGenericType: true } open && (open.IsUnboundGenericType || open.IsDefinition)))
                {
                    NoteReflectedType(method, S(candidate), null, hasBindingFlags, constantFlags);
                    if (combos is not null)
                        foreach (var combo in combos) _m.NoteMakeGenericTypeSite(S(candidate), combo);
                    else if (S(candidate) is INamedTypeSymbol open) _m.MarkDynamicallyAccessed(open, ModuleCodeGen.DamConstructors);
                }
            }
            else
            {
                foreach (var known in receiverTypes)
                {
                    if (combos is not null)
                        foreach (var combo in combos) _m.NoteMakeGenericTypeSite(S(known), combo);
                    else if (S(known) is INamedTypeSymbol open && (open.IsUnboundGenericType || open.IsDefinition))
                        _m.MarkDynamicallyAccessed(open, ModuleCodeGen.DamConstructors);
                }
                if (receiverTypes.Count == 1)
                    resultSymbol = _m.ResolveConstructedResult(S(receiverTypes[0]), rawArgArray);
            }
            return;
        }

        if (method.Name is "GetMethod" or "GetDeclaredMethod" && method.ContainingType is { Name: "Type" or "TypeInfo" }
            && reflectedName is not null && receiverTypes.Count > 0)
        {
            var methodParams = method.OriginalDefinition.Parameters;
            int? genericArity = methodParams.Length >= 2 && methodParams[1].Type.SpecialType == SpecialType.System_Int32
                && args.Length >= 2 && args[1].Constant is int ga ? ga : null;
            int? paramCount = null;
            for (var i = 1; i < args.Length; i++)
                if (args[i].TypeArray is { } ta) paramCount = ta.Length;
            var all = new List<IMethodSymbol>();
            foreach (var rt in receiverTypes)
                foreach (var cand in ModuleCodeGen.ResolveCandidateMethods(S(rt), reflectedName, genericArity, paramCount))
                    if (!all.Contains(cand, SymbolEqualityComparer.Default)) all.Add(cand);
            if (all.Count > 0) methodCandidates = all;
            return;
        }

        if (method is { Name: "MakeGenericMethod", ContainingType.Name: "MethodInfo" or "MethodBase" }
            && receiver is { MethodCandidates: { Count: > 0 } mCands }
            && args is [{ TypeArray: { } mArgs }]
            && ModuleCodeGen.ExpandTypeArrayCombinations(mArgs, S) is { } mCombos)
        {
            foreach (var combo in mCombos)
                foreach (var cand in mCands)
                    if (cand.IsGenericMethod && cand.TypeParameters.Length == combo.Length)
                        _m.NoteMakeGenericMethodSite(S(cand), combo);
        }
    }
}
