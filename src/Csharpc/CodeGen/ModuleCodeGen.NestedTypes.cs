using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Nested types for reflection (Type.GetNestedType(s), ADR 0018): a type whose nested types reach a
/// [DynamicallyAccessedMembers(PublicNestedTypes | NonPublicNestedTypes)] location keeps them, and each of them whole (its
/// members of every kind), as ILLink keeps the nested types it marks for NativeAOT. EventSource's manifest reads the
/// constants of an event source's nested Keywords, Tasks and Opcodes classes this way (EventSource carries the annotation
/// on the class and calls GetType() on itself, so every event source keeps them, ModuleCodeGen.NoteAnnotatedHierarchy). <c>csharpc.nestedtypes(Type, which)</c>
/// answers with a null-terminated array of the method tables of the kept public (which 0) or non-public (1) nested types, or
/// null for a type whose nested types were not kept (the corelib's query is then an explicit NotSupportedException, corelib/Reflection/NestedTypes.cs). Its
/// body is generated last, once every marked type is known; a program that never asks has no such function.
/// </summary>
public sealed partial class ModuleCodeGen
{
    internal const int DamPublicNestedTypes = 0x80, DamNonPublicNestedTypes = 0x100, DamNestedTypes = DamPublicNestedTypes | DamNonPublicNestedTypes;

    // What a kept nested type keeps of itself (DynamicallyAccessedMemberTypes.All without the interfaces csharpc always has).
    private const int DamWholeType = DamConstructors | DamMethods | DamProperties | DamFields | DamEvents | DamNestedTypes;

    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _nestedTypes = new(SymbolEqualityComparer.Default);
    private LoweredFunction? _nestedTypesFunction;

    /// <summary>The nested types of <paramref name="owner"/> that <paramref name="kinds"/> names are kept (and described whole).</summary>
    private void MarkNestedTypes(INamedTypeSymbol owner, int kinds, string? name = null)
    {
        // A generic type's nested types are generic over its parameters: there is no method table to hand out for them.
        if (owner.IsGenericType || owner.TypeKind == TypeKind.Error) return;
        if (!_nestedTypes.TryGetValue(owner, out var kept))
        {
            // (the method tables exist before the tables are finished: FinishNestedTypes only looks them up)
            try { MetadataMethodTable(owner); }
            catch (CompileError) { return; }
            _nestedTypes[owner] = kept = [];
        }
        HashSet<INamedTypeSymbol>? keptSet = kept.Count > 0 ? new(kept, SymbolEqualityComparer.Default) : null;
        foreach (var nested in owner.GetTypeMembers())
        {
            var wanted = nested.DeclaredAccessibility == Accessibility.Public ? DamPublicNestedTypes : DamNonPublicNestedTypes;
            if ((kinds & wanted) == 0 || (name is not null && nested.Name != name) || nested.IsGenericType || (keptSet is not null && keptSet.Contains(nested))) continue;
            try { MetadataMethodTable(nested); }
            catch (CompileError) { continue; }
            kept.Add(nested);
            (keptSet ??= new(SymbolEqualityComparer.Default)).Add(nested);
            MarkDynamicallyAccessed(nested, DamWholeType);
        }
    }

    // Types (classes and boxed structs) below an annotated class or interface, and the annotated static types GetType() is called on.
    private readonly List<(INamedTypeSymbol Type, int Kinds)> _annotatedClasses = [];
    private readonly HashSet<INamedTypeSymbol> _annotatedHierarchyTypes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _annotatedGetTypes = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// [DynamicallyAccessedMembers] on a class or interface applies to the types derived from it (or implementing it) once the program calls
    /// GetType() on a value of the annotated type (NoteAnnotatedGetType), as ILLink and NativeAOT treat an annotated type hierarchy: that Type's
    /// members are then known, whatever the instance is. Without such a call nothing is kept: DataTable is annotated for its Clone(), and keeping
    /// the serialization constructor of every program that has a DataTable would compile System.Xml's serializers into it (#583).
    /// </summary>
    private void NoteAnnotatedHierarchy(INamedTypeSymbol type)
    {
        if (IsCanonDependent(type) || TypeSubstitution.IsOpen(type) || AnnotatedHierarchyKinds(type) is not (not 0 and var kinds)) return;
        if (_annotatedHierarchyTypes.Add(type)) _annotatedClasses.Add((type, kinds));
        if (!_liveInstanceTypes.Contains(type)) return;
        foreach (var receiver in _annotatedGetTypes)
            if (IsBelow(type, receiver)) { KeepAnnotated(type, kinds); break; }
    }

    /// <summary>GetType() on a value of static type <paramref name="receiver"/>: what its annotation names is kept of every live type below it.</summary>
    internal void NoteAnnotatedGetType(ITypeSymbol? receiver)
    {
        // (a canonical form's value is of an exact class, laid out and noted itself)
        if (receiver is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Struct } named || AnnotatedHierarchyKinds(named) == 0) return;
        var key = CoreLib.Unmap(named.OriginalDefinition).OriginalDefinition;
        if (!_annotatedGetTypes.Add(key)) return;
        foreach (var (type, kinds) in _annotatedClasses.ToArray())
            if (_liveInstanceTypes.Contains(type) && IsBelow(type, key)) KeepAnnotated(type, kinds);
    }

    /// <summary>What the [DynamicallyAccessedMembers] annotations on the type, its base classes and its interfaces name.</summary>
    private int AnnotatedHierarchyKinds(INamedTypeSymbol type)
    {
        var kinds = 0;
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
        {
            kinds |= DamKindsOf(t.OriginalDefinition.GetAttributes());
            if (CoreLib.TryMap(t) is INamedTypeSymbol mapped && !SymbolEqualityComparer.Default.Equals(mapped, t)) kinds |= DamKindsOf(mapped.OriginalDefinition.GetAttributes());
        }
        foreach (var itf in type.AllInterfaces) kinds |= DamKindsOf(itf.OriginalDefinition.GetAttributes());
        return kinds;
    }

    /// <summary>Whether <paramref name="type"/> is, derives from or implements the (library) definition <paramref name="receiver"/>.</summary>
    private bool IsBelow(INamedTypeSymbol type, ITypeSymbol receiver)
    {
        bool Is(INamedTypeSymbol t) => SymbolEqualityComparer.Default.Equals(CoreLib.Unmap(t.OriginalDefinition).OriginalDefinition, receiver);
        for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            if (Is(t)) return true;
        return type.AllInterfaces.Any(Is);
    }

    private void KeepAnnotated(INamedTypeSymbol type, int kinds)
    {
        MarkDynamicallyAccessed(type, kinds);
        // An enum parameter of a kept method: its constants are reflectable too (NativeAOT keeps an enum's fields whenever the enum is visible
        // to reflection; EventSource's manifest maps each enum parameter's values by Type.GetFields).
        // For EventSource subclasses, also mark self-describing payload parameter graphs (e.g. IEnumerable<KeyValuePair<string, string>>
        // on DiagnosticSourceEventSource.Activity2Start so TraceLogging reads KeyValuePair.Key/Value properties).
        var isEventSource = IsEventSourceSubclass(type);
        if ((kinds & DamMethods) != 0)
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                var isEventMethod = isEventSource
                    && method is { MethodKind: MethodKind.Ordinary, IsStatic: false, ReturnsVoid: true }
                    && !method.GetAttributes().Any(a => a.AttributeClass is { Name: "NonEventAttribute", ContainingNamespace: { Name: "Tracing", ContainingNamespace: { Name: "Diagnostics", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } });
                foreach (var parameter in method.Parameters)
                {
                    if (parameter.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType) MarkDynamicallyAccessed(enumType, DamPublicFields);
                    else if (isEventMethod) MarkEventPayloadGraph(parameter.Type);
                }
            }
    }

    private static bool IsEventSourceSubclass(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type.BaseType; t is not null; t = t.BaseType)
            if (t.Name == "EventSource" && Frontend.UpstreamSlice.RealNamespace(t.ContainingNamespace?.ToDisplayString() ?? "") == "System.Diagnostics.Tracing")
                return true;
        return false;
    }

    internal LoweredFunction NestedTypesFunction()
    {
        if (_nestedTypesFunction is { } existing) return existing;
        var type = Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr, Llvm.I32);
        var fn = Module.AddFunction("csharpc.nestedtypes", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        _nestedTypesFunction = new LoweredFunction(fn, type);
        return _nestedTypesFunction.Value;
    }

    private void FinishNestedTypes()
    {
        if (_nestedTypesFunction is not { } lowered) return;
        var fn = lowered.Fn;
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        // A Type object is { Type_MT, described method table } (runtime/type.c): the second pointer.
        var target = b.Load(Llvm.Ptr, b.InBoundsGep(Llvm.Ptr, fn.Param(0), [Llvm.ConstInt(Llvm.I64, 1)]));
        LLVMValueRef emptyList = default;
        foreach (var (owner, kept) in CollectNestedTypeEntries())
        {
            LLVMValueRef ownerTable;
            try { ownerTable = MetadataMethodTable(owner); }
            catch (CompileError) { continue; }
            LLVMValueRef List(bool isPublic)
            {
                var mts = new List<LLVMValueRef>();
                foreach (var n in kept)
                {
                    if (n.DeclaredAccessibility == Accessibility.Public != isPublic || IsCompilerInternalType(n)) continue;
                    try { mts.Add(MetadataMethodTable(n)); }
                    catch (CompileError) { }
                }
                if (mts.Count == 0)
                {
                    if (emptyList.IsNull)
                    {
                        var emptyInit = LlvmContext.ConstArray(Llvm.Ptr, [LlvmContext.Null(Llvm.Ptr)]);
                        emptyList = Module.AddGlobal("csharpc.nestedtypes.empty", Native.LLVMTypeOf(emptyInit), emptyInit, constant: true, linkage: LLVMLinkage.Private);
                        Native.LLVMSetUnnamedAddress(emptyList, 2);
                    }
                    return emptyList;
                }
                mts.Add(LlvmContext.Null(Llvm.Ptr));
                var init = LlvmContext.ConstArray(Llvm.Ptr, [.. mts]);
                return Module.AddGlobal("csharpc.nestedtypes.list", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
            }
            var (publicList, nonPublicList) = (List(true), List(false));
            var hit = b.AppendBlock(fn, "nested.hit");
            var next = b.AppendBlock(fn, "nested.next");
            b.CondBr(b.ICmp(LLVMIntPredicate.EQ, target, ownerTable), hit, next);
            b.PositionAtEnd(hit);
            b.Ret(b.Select(b.ICmp(LLVMIntPredicate.EQ, fn.Param(1), Llvm.ConstInt(Llvm.I32, 0)), publicList, nonPublicList));
            b.PositionAtEnd(next);
        }
        b.Ret(LlvmContext.Null(Llvm.Ptr));
    }
}
