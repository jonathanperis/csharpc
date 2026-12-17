using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Generic methods of a type the program constructs with MakeGenericType keep method metadata on NativeAOT even when nothing
/// reflects on them: the runtime-built type needs its generic methods' native layout (dictionaries), and that layout names the
/// method. So `typeof(G&lt;&gt;).GetMethod("M")` finds a generic method M&lt;U&gt; that G&lt;T&gt;'s code calls. With trimmed metadata
/// (the default) the record is limited — name and signature, but no parameter names, default values or custom attributes, and
/// MakeGenericMethod(...).Invoke is a NotSupportedException; with IlcTrimMetadata=false it is the full record.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private readonly HashSet<IMethodSymbol> _limitedMetadataMethods = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _nativeLayoutMethodsDescribed = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IMethodSymbol> _compiledGenericMethodDefs = new(SymbolEqualityComparer.Default);
    private int _nativeLayoutFunctionsScanned, _nativeLayoutDefinitionsScanned;

    /// <summary>The method's record is the limited one native layout keeps (trimmed metadata only).</summary>
    internal bool IsLimitedMetadata(IMethodSymbol method) =>
        _limitedMetadataMethods.Count > 0 && TrimmedReflection && !ReflectionDataAll && _limitedMetadataMethods.Contains(method.OriginalDefinition);

    private bool DescribeNativeLayoutGenericMethods()
    {
        if (_makeGenericOrder.Count == 0) return false;
        var newFunctions = _functions.Count > _nativeLayoutFunctionsScanned;
        if (!newFunctions && _nativeLayoutDefinitionsScanned == _makeGenericOrder.Count) return false;
        if (newFunctions)
        {
            foreach (var fn in _functions.Keys)
                if (fn.IsGenericMethod && fn.MethodKind == MethodKind.Ordinary)
                    _compiledGenericMethodDefs.Add(fn.OriginalDefinition);
            _nativeLayoutFunctionsScanned = _functions.Count;
        }
        _nativeLayoutDefinitionsScanned = _makeGenericOrder.Count;
        var any = false;
        foreach (var def in _makeGenericOrder)
        {
            if (!IsProgramType(def)) continue;
            foreach (var member in def.GetMembers())
            {
                if (member is not IMethodSymbol { IsGenericMethod: true, MethodKind: MethodKind.Ordinary } method
                    || !_compiledGenericMethodDefs.Contains(method.OriginalDefinition)
                    || !_nativeLayoutMethodsDescribed.Add(method.OriginalDefinition))
                    continue;
                if (TrimmedReflection && !ReflectionDataAll) _limitedMetadataMethods.Add(method.OriginalDefinition);
                any |= MarkDynamicallyAccessed(def, DamMethods, method.Name, describeOpen: true);
                // Every constructed form of the type shares the metadata row (GetMemberWithSameMetadataDefinitionAs from the definition).
                if (!_closedGenericSiblingNames.TryGetValue(def, out var names)) _closedGenericSiblingNames[def] = names = [];
                if (!names.Contains((DamMethods, method.Name)))
                {
                    names.Add((DamMethods, method.Name));
                    _closedServicesScanned = 0;
                    any = true;
                }
            }
        }
        return any;
    }
}
