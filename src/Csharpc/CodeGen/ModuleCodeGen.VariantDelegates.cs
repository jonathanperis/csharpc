using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Type tests against a delegate type that generic variance makes compatible with other instantiations
/// (`o is Func&lt;IServiceProvider, object&gt;` holds for a Func&lt;IServiceProvider, string&gt;). Every delegate of
/// a type shares that type's method table, so the test is "is the method table one of the delegate types
/// the program creates that convert to the target". Those types are only all known at the end of
/// lowering, so the test function is filled in rounds like the generic interface dispatchers
/// (ModuleCodeGen.GenericInterfaces.cs): `ptr test(ptr obj)` returns obj or null, like csrt_isinst_class.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private sealed class VariantDelegateTest
    {
        public required INamedTypeSymbol Target { get; init; }
        public required LLVMValueRef Entry { get; init; }
        public required LLVMValueRef Tail { get; set; }
        public int Rounds { get; set; }
        public bool Closed { get; set; }
        /// <summary>How many of its target's family (append-only) this test has classified: a conversion's answer never changes.</summary>
        public int Examined { get; set; }
        public HashSet<INamedTypeSymbol> Covered { get; } = new(SymbolEqualityComparer.Default);
    }

    private readonly Dictionary<INamedTypeSymbol, VariantDelegateTest> _variantDelegateTests = new(SymbolEqualityComparer.Default);
    /// <summary>Delegate types with a method table (DelegateMethodTable), in creation order.</summary>
    private readonly List<INamedTypeSymbol> _delegateTypes = [];
    /// <summary>
    /// The same, by generic definition. Another delegate type converts to a delegate type only by variance, between two
    /// constructions of one definition (or by identity, the same definition too), so a test only looks at its target's family.
    /// </summary>
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _delegateTypesByDefinition = new(SymbolEqualityComparer.Default);

    private List<INamedTypeSymbol> DelegateFamily(INamedTypeSymbol target) =>
        _delegateTypesByDefinition.TryGetValue(target.OriginalDefinition, out var family) ? family : [];

    private LLVMTypeRef VariantTestType => Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr);

    /// <summary>The isinst-like test for a delegate type that variance may make compatible with others.</summary>
    internal LoweredFunction VariantDelegateTestFor(INamedTypeSymbol target)
    {
        if (_variantDelegateTests.TryGetValue(target, out var existing)) return new LoweredFunction(existing.Entry, VariantTestType);
        var fn = NewDispatcherFunction("csrt.isinst." + Mangler.MetadataName(target), VariantTestType);
        _variantDelegateTests[target] = new VariantDelegateTest { Target = target, Entry = fn, Tail = fn };
        DelegateMethodTable(target); // the target's own instances match too
        return new LoweredFunction(fn, VariantTestType);
    }

    private IEnumerable<INamedTypeSymbol> DelegatesConvertibleTo(INamedTypeSymbol target) =>
        DelegateFamily(target).Where(d => IsConvertibleDelegate(d, target));

    private bool IsConvertibleDelegate(INamedTypeSymbol d, INamedTypeSymbol target) =>
        SymbolEqualityComparer.Default.Equals(d, target)
        || !CannotConvertByVariance(d, target) && Compilation.ClassifyCommonConversion(d, target) is { IsImplicit: true, IsReference: true };

    /// <summary>
    /// True when <paramref name="d"/> certainly has no variance conversion to <paramref name="target"/> (a construction of the same
    /// definition), decided without Roslyn's conversion classification, which a large program asked millions of times here:
    /// at some position a value type (or a tuple) differs from the target's, or two classes are not in the base-class relation
    /// the parameter's variance needs (out: the target's class is a base of the candidate's; in: the reverse). Interfaces,
    /// delegates, arrays and type parameters convert by variance themselves: those positions are left to Roslyn.
    /// </summary>
    private bool CannotConvertByVariance(INamedTypeSymbol d, INamedTypeSymbol target)
    {
        var parameters = target.OriginalDefinition.TypeParameters;
        var from = d.TypeArguments;
        var to = target.TypeArguments;
        if (from.Length != to.Length || to.Length != parameters.Length) return false;
        for (var i = 0; i < to.Length; i++)
        {
            ITypeSymbol a = TypeSubstitution.EraseTupleNames(from[i], Compilation), b = TypeSubstitution.EraseTupleNames(to[i], Compilation);
            if (SymbolEqualityComparer.Default.Equals(a, b)) continue;
            // Identities the symbol comparer does not see (nint and IntPtr; dynamic and object, also inside type arguments): Roslyn decides.
            if (a.SpecialType != SpecialType.None && a.SpecialType == b.SpecialType || MentionsDynamic(a) || MentionsDynamic(b)) return false;
            if (a.IsValueType && a.TypeKind != TypeKind.TypeParameter || b.IsValueType && b.TypeKind != TypeKind.TypeParameter) return true;
            if (a is INamedTypeSymbol { TypeKind: TypeKind.Class } ca && b is INamedTypeSymbol { TypeKind: TypeKind.Class } cb)
            {
                switch (parameters[i].Variance)
                {
                    case VarianceKind.Out when !DerivesFrom(ca, cb):
                    case VarianceKind.In when !DerivesFrom(cb, ca):
                    case VarianceKind.None:
                        return true;
                }
            }
        }
        return false;

        static bool MentionsDynamic(ITypeSymbol type) => type switch
        {
            { TypeKind: TypeKind.Dynamic } => true,
            IArrayTypeSymbol array => MentionsDynamic(array.ElementType),
            IPointerTypeSymbol pointer => MentionsDynamic(pointer.PointedAtType),
            INamedTypeSymbol named => named.TypeArguments.Any(MentionsDynamic) || named.ContainingType is { } outer && MentionsDynamic(outer),
            _ => false,
        };

        bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
        {
            if (baseType.SpecialType == SpecialType.System_Object) return true;
            for (var t = type.BaseType; t is not null; t = t.BaseType)
                if (SymbolEqualityComparer.Default.Equals(TypeSubstitution.EraseTupleNames(t, Compilation), baseType)) return true;
            return false;
        }
    }

    private bool EmitVariantDelegateTests(bool final)
    {
        var changed = false;
        foreach (var t in _variantDelegateTests.Values.ToList())
        {
            if (t.Closed) continue;
            // Only the delegate types of the target's family added since this test's last round: classifying every delegate type
            // again each round made the rounds x tests x delegate types Roslyn conversions that stalled a large program for hours.
            var family = DelegateFamily(t.Target);
            var cases = new List<INamedTypeSymbol>();
            for (; t.Examined < family.Count; t.Examined++)
            {
                var d = family[t.Examined];
                if (!t.Covered.Contains(d) && IsConvertibleDelegate(d, t.Target)) cases.Add(d);
            }
            if (cases.Count == 0 && !final) continue;
            changed |= cases.Count > 0;
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(t.Tail, "entry"));
            var obj = t.Tail.Param(0);
            if (t.Rounds == 0)
            {
                var notNull = b.AppendBlock(t.Tail, "notnull");
                var isNull = b.AppendBlock(t.Tail, "null");
                b.CondBr(b.ICmp(LLVMIntPredicate.EQ, obj, LlvmContext.Null(Llvm.Ptr)), isNull, notNull);
                b.PositionAtEnd(isNull);
                b.Ret(LlvmContext.Null(Llvm.Ptr));
                b.PositionAtEnd(notNull);
            }
            var mt = b.Load(Llvm.Ptr, obj, "mt");
            foreach (var d in cases)
            {
                t.Covered.Add(d);
                var hit = b.AppendBlock(t.Tail, "hit");
                var next = b.AppendBlock(t.Tail, "next");
                b.CondBr(b.ICmp(LLVMIntPredicate.EQ, mt, DelegateMethodTable(d)), hit, next);
                b.PositionAtEnd(hit);
                b.Ret(obj);
                b.PositionAtEnd(next);
            }
            if (final)
            {
                t.Closed = true;
                b.Ret(LlvmContext.Null(Llvm.Ptr));
                continue;
            }
            var tail = NewDispatcherFunction("csrt.isinst." + Mangler.MetadataName(t.Target) + "." + ++t.Rounds, VariantTestType);
            b.Ret(b.Call(VariantTestType, tail, [obj]));
            t.Tail = tail;
        }
        return changed;
    }
}
