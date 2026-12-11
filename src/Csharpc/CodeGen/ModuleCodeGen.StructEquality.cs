using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// ValueType.Equals / ValueType.GetHashCode for structs that don't override them, generated per struct
/// type (closed world: every struct is known), see FunctionCodeGen.StructEquality.cs for the semantics.
/// Each struct gets `i1 Equals(T* a, T* b)` and `i32 Hash(T* a)` on the unboxed payload — called
/// directly by EqualityComparer&lt;T&gt;.Default (no boxing) — and boxed-receiver thunks for its method table.
/// </summary>
public sealed partial class ModuleCodeGen
{
    /// <summary>The user Equals(object) / GetHashCode() override declared by a struct, if any.</summary>
    public static IMethodSymbol? StructOverride(INamedTypeSymbol type, string name) =>
        type.GetMembers(name).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.IsOverride && ClassLayout.RootOf(m).ContainingType.SpecialType == SpecialType.System_Object);

    private readonly Dictionary<INamedTypeSymbol, bool> _canonicalStructEquality = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Canonical struct form whose default ValueType.Equals / ValueType.GetHashCode / BoxEquals / BoxHash can be shared across all
    /// reference-type instantiations: every marker-dependent field is either a reference type (compared/hashed through Object's virtual
    /// slots) or a nested user struct without Equals/GetHashCode overrides whose own fields satisfy the same rule.
    /// </summary>
    private INamedTypeSymbol? CanonicalEqualityStruct(INamedTypeSymbol type)
    {
        if (!SharedGenerics || !SharedGenericsInfo.Active) return null;
        var mapped = TypeSubstitution.EraseTupleNames(CoreLib.TryMap(type) ?? type, Compilation);
        if (SharedGenericsInfo.CanonicalizeArguments(mapped) is not { } canonical
            || !SharedGenericsInfo.MentionsMarker(canonical)) return null;
        return HasCanonicalStructEquality(canonical, visiting: null) ? canonical : null;
    }

    private bool HasCanonicalStructEquality(INamedTypeSymbol canonical, HashSet<INamedTypeSymbol>? visiting)
    {
        if (_canonicalStructEquality.TryGetValue(canonical, out var known)) return known;
        if (canonical.IsRefLikeType || canonical.IsTupleType || TypeMapper.IsNullable(canonical)
            || TypeMapper.IsSpan(canonical) || TypeMapper.IsMemory(canonical) || !IsUserType(canonical))
            return _canonicalStructEquality[canonical] = false;
        visiting ??= new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        if (!visiting.Add(canonical)) return true;
        var ok = true;
        foreach (var member in canonical.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field) continue;
            var ft = CoreLib.Map(field.Type);
            if (!IsCanonDependent(ft)) continue;
            if (ft.IsReferenceType) continue;
            if (ft is INamedTypeSymbol nested && nested.TypeKind == TypeKind.Struct
                && StructOverride(nested, "Equals") is null && StructOverride(nested, "GetHashCode") is null
                && HasCanonicalStructEquality(nested, visiting))
                continue;
            ok = false;
            break;
        }
        visiting.Remove(canonical);
        if (visiting.Count == 0) _canonicalStructEquality[canonical] = ok;
        return ok;
    }

    /// <summary>bool ValueType.Equals semantics on two unboxed values of <paramref name="type"/> (by address).</summary>
    public LoweredFunction StructDefaultEquals(INamedTypeSymbol type)
    {
        if (CanonicalEqualityStruct(type) is { } canonical) type = canonical;
        else CheckNotCanonical(type, "ValueType.Equals");
        var layout = GetStructLayout(type);
        if (layout.DefaultEquals is { } existing) return existing;
        var fnType = Llvm.FunctionType(Llvm.I1, Llvm.Ptr, Llvm.Ptr);
        var fn = Module.AddFunction(Mangler.TypeSymbol(layout.Type, "ValueTypeEquals"), fnType);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        var lowered = new LoweredFunction(fn, fnType);
        layout.DefaultEquals = lowered; // before the body: nested types may refer back through boxes
        new FunctionCodeGen(this, null, lowered).EmitStructDefaultEquals(layout);
        return lowered;
    }

    /// <summary>int ValueType.GetHashCode semantics on an unboxed value of <paramref name="type"/> (by address).</summary>
    public LoweredFunction StructDefaultHash(INamedTypeSymbol type)
    {
        if (CanonicalEqualityStruct(type) is { } canonical) type = canonical;
        else CheckNotCanonical(type, "ValueType.GetHashCode");
        var layout = GetStructLayout(type);
        if (layout.DefaultHash is { } existing) return existing;
        var fnType = Llvm.FunctionType(Llvm.I32, Llvm.Ptr);
        var fn = Module.AddFunction(Mangler.TypeSymbol(layout.Type, "ValueTypeHash"), fnType);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        var lowered = new LoweredFunction(fn, fnType);
        layout.DefaultHash = lowered;
        new FunctionCodeGen(this, null, lowered).EmitStructDefaultHash(layout);
        return lowered;
    }

    /// <summary>
    /// Method-table slots of a boxed struct without overrides: Equals(this box, object other) is false
    /// unless other is a box of the same type (GetType() != obj.GetType()), then compares the payloads.
    /// </summary>
    private LLVMValueRef BoxedDefaultEquals(StructLayout layout)
    {
        if (CanonicalEqualityStruct(layout.Type) is { } canonical) layout = GetStructLayout(canonical);
        if (!layout.BoxedEquals.IsNull) return layout.BoxedEquals;
        var target = StructDefaultEquals(layout.Type);
        var fn = Module.AddFunction(Mangler.TypeSymbol(layout.Type, "BoxEquals"), Llvm.FunctionType(Llvm.I1, Llvm.Ptr, Llvm.Ptr));
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        layout.BoxedEquals = fn;
        using var b = new IrBuilder(Llvm);
        var entry = b.AppendBlock(fn, "entry");
        var check = b.AppendBlock(fn, "check");
        var compare = b.AppendBlock(fn, "compare");
        var differ = b.AppendBlock(fn, "differ");
        b.PositionAtEnd(entry);
        var (self, other) = (fn.Param(0), fn.Param(1));
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, other, LlvmContext.Null(Llvm.Ptr)), differ, check);
        b.PositionAtEnd(check);
        b.CondBr(b.ICmp(LLVMIntPredicate.EQ, b.Load(Llvm.Ptr, self), b.Load(Llvm.Ptr, other)), compare, differ);
        b.PositionAtEnd(compare);
        var eight = Llvm.ConstInt(Llvm.I64, 8);
        b.Ret(b.Call(target.Type, target.Fn, [b.InBoundsGep(Llvm.I8, self, [eight]), b.InBoundsGep(Llvm.I8, other, [eight])]));
        b.PositionAtEnd(differ);
        b.Ret(Llvm.False);
        return fn;
    }

    private LLVMValueRef BoxedDefaultHash(StructLayout layout)
    {
        if (CanonicalEqualityStruct(layout.Type) is { } canonical) layout = GetStructLayout(canonical);
        if (!layout.BoxedHash.IsNull) return layout.BoxedHash;
        var target = StructDefaultHash(layout.Type);
        var fn = Module.AddFunction(Mangler.TypeSymbol(layout.Type, "BoxHash"), Llvm.FunctionType(Llvm.I32, Llvm.Ptr));
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        layout.BoxedHash = fn;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        b.Ret(b.Call(target.Type, target.Fn, [b.InBoundsGep(Llvm.I8, fn.Param(0), [Llvm.ConstInt(Llvm.I64, 8)])]));
        return fn;
    }
}
