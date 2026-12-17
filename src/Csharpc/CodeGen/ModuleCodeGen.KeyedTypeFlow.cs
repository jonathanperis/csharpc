using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// System.Type values kept in a field holding a keyed collection of types (`Dictionary&lt;string, Type&gt;`): a type registry such as
/// `s_types["List"] = typeof(List&lt;&gt;)` read back as `s_types["List"]`. The MakeGenericType / MakeGenericMethod closure
/// (ModuleCodeGen.MakeGeneric.cs) sees through it: a read with a constant key gets the stores under that key (and those whose key
/// isn't constant), a read with any other key every store into the field. A registry the closure can't see through (an element stored
/// through another reference) only leaves an instantiation uncompiled, which MakeGenericType reports as NotSupportedException.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>The value read from <see cref="Field"/>'s collection under <see cref="Key"/> (null: a key that isn't a constant).</summary>
    internal sealed class KeyedTypeExpr(IFieldSymbol field, string? key) : TypeValueExpr
    {
        public IFieldSymbol Field { get; } = field;
        public string? Key { get; } = key;
        public override bool Equals(TypeValueExpr? other) =>
            other is KeyedTypeExpr o && Key == o.Key && SymbolEqualityComparer.Default.Equals(Field, o.Field);
        public override int GetHashCode() => HashCode.Combine(10, Key, SymbolEqualityComparer.Default.GetHashCode(Field));
    }

    private readonly Dictionary<IFieldSymbol, Dictionary<string, List<TypeValueExpr>>> _keyedTypeSources = new(SymbolEqualityComparer.Default);

    /// <summary>A field whose type is a keyed collection with System.Type values (Dictionary, IDictionary, ConcurrentDictionary, ...).</summary>
    internal static bool IsTypeKeyedCollection(ITypeSymbol? type) =>
        type is INamedTypeSymbol { IsGenericType: true, TypeArguments: [_, var value] } named
        && named.Name is "Dictionary" or "IDictionary" or "ConcurrentDictionary" or "SortedDictionary" or "SortedList" or "IReadOnlyDictionary"
        && value is { Name: "Type", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

    /// <summary>A store of type values into the collection in <paramref name="field"/> under <paramref name="key"/> (null: not a constant).</summary>
    internal void NoteKeyedTypeSources(IFieldSymbol field, string? key, IEnumerable<TypeValueExpr> exprs)
    {
        field = field.OriginalDefinition;
        if (!_keyedTypeSources.TryGetValue(field, out var byKey)) _keyedTypeSources[field] = byKey = new(StringComparer.Ordinal);
        var slot = key ?? "";
        // ("" stands for every non-constant key; a constant "" key is rare enough to share it.)
        if (!byKey.TryGetValue(slot, out var list)) byKey[slot] = list = [];
        if (AddExprs(list, exprs)) _makeGenericFlowDirty = true;
    }

    /// <summary>The stores a read of <paramref name="expr"/> can see; false when nothing was ever stored (an unknown value).</summary>
    private bool KeyedTypeSourcesOf(KeyedTypeExpr expr, List<TypeValueExpr> into)
    {
        if (!_keyedTypeSources.TryGetValue(expr.Field.OriginalDefinition, out var byKey)) return false;
        if (expr.Key is null)
        {
            foreach (var list in byKey.Values) into.AddRange(list);
        }
        else
        {
            if (byKey.TryGetValue(expr.Key, out var exact)) into.AddRange(exact);
            if (expr.Key.Length != 0 && byKey.TryGetValue("", out var any)) into.AddRange(any);
        }
        return into.Count > 0;
    }
}
