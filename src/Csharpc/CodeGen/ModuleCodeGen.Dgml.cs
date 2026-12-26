using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

public sealed partial class ModuleCodeGen
{
    /// <summary>When true (--dgmllog / --scandgmllog), record retained type metadata for DGML output.</summary>
    public bool CollectDgmlTypes { get; init; }

    /// <summary>Sorted unique (Assembly, TypeName) entries emitted as "Type metadata: [Assembly]TypeName" DGML nodes.</summary>
    public IReadOnlyList<(string Assembly, string TypeName)> DgmlTypeMetadata { get; private set; } = [];

    private void CollectDgmlTypeMetadata()
    {
        if (!CollectDgmlTypes) return;

        var visitedTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var visitedDefs = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var entries = new SortedSet<(string Assembly, string TypeName)>(
            Comparer<(string Assembly, string TypeName)>.Create((a, b) =>
            {
                var c = StringComparer.Ordinal.Compare(a.Assembly, b.Assembly);
                return c != 0 ? c : StringComparer.Ordinal.Compare(a.TypeName, b.TypeName);
            }));

        void Visit(ITypeSymbol? symbol)
        {
            if (symbol is null || !visitedTypes.Add(symbol)) return;
            switch (symbol)
            {
                case IArrayTypeSymbol arr:
                    Visit(arr.ElementType);
                    return;
                case IPointerTypeSymbol ptr:
                    Visit(ptr.PointedAtType);
                    return;
                case INamedTypeSymbol named:
                {
                    foreach (var arg in named.TypeArguments) Visit(arg);
                    Visit(named.ContainingType);
                    Visit(named.BaseType);
                    foreach (var itf in named.Interfaces) Visit(itf);

                    var def = RealType(named.OriginalDefinition) as INamedTypeSymbol ?? named.OriginalDefinition;
                    if (!visitedDefs.Add(def)) return;
                    Visit(def.ContainingType);
                    Visit(def.BaseType);
                    foreach (var itf in def.Interfaces) Visit(itf);

                    if (CoreLib.IsCoreLib(def) || def.MetadataName.StartsWith('<') || def.TypeKind == TypeKind.Error)
                        return;

                    var asmFull = AssemblyOf(def);
                    var asmName = asmFull is { Length: > 0 }
                        ? asmFull.Split(',')[0].Trim()
                        : def.ContainingAssembly is { } ca
                            ? Frontend.TwinReference.OriginalName(ca.Identity.Name)
                            : null;
                    if (string.IsNullOrEmpty(asmName)) return;

                    var typeName = Mangler.MetadataName(def);
                    if (!string.IsNullOrEmpty(typeName))
                        entries.Add((asmName, typeName));
                    return;
                }
            }
        }

        foreach (var (_, obj) in _typeMts)
            if (obj is ITypeSymbol ts) Visit(ts);
        foreach (var key in _layouts.Keys)
            Visit(key);
        foreach (var method in _functions.Keys)
            Visit(method.ContainingType);

        DgmlTypeMetadata = [.. entries];
    }
}
