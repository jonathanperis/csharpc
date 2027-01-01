using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Maps C# types to LLVM types. Like clang, we distinguish the SSA "value" type (bool is i1)
/// from the in-memory "storage" type (bool is i8) — see docs/03-lowering.md#primitive-types.
/// </summary>
public sealed class TypeMapper(LlvmContext llvm, TargetMachine target)
{
    public LlvmContext Llvm { get; } = llvm;
    public TargetMachine Target { get; } = target;
    public LLVMTypeRef NativeInt { get; } = target.SizeOf(llvm.Ptr) == 8 ? llvm.I64 : llvm.I32;
    public ulong PointerSize { get; } = target.SizeOf(llvm.Ptr);

    /// <summary>The method-table header, shared with csrt.h: { base, name, instance_size, flags, interfaces, interface_count, reserved }.</summary>
    public LLVMTypeRef MethodTableHeader => field.IsNull
        ? field = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32)
        : field;

    /// <summary>string: { mt, i32 length, [0 x i16] chars }.</summary>
    public LLVMTypeRef StringHeader => field.IsNull
        ? field = Llvm.Struct(Llvm.Ptr, Llvm.I32, LlvmContext.Array(Llvm.I16, 0))
        : field;

    /// <summary>T[]: { mt, i64 length, [0 x T] data } — element data starts at offset 16.</summary>
    public LLVMTypeRef ArrayHeader(LLVMTypeRef element) => Llvm.Struct(Llvm.Ptr, Llvm.I64, LlvmContext.Array(element, 0));

    private readonly Dictionary<ITypeSymbol, LLVMTypeRef> _structValueCache = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<INamedTypeSymbol, TupleShape> _tupleBySymbol = new(ReferenceEqualityComparer.Instance);

    public LLVMTypeRef Value(ITypeSymbol type) => type switch
    {
        { SpecialType: SpecialType.System_Void } => Llvm.Void,
        { SpecialType: SpecialType.System_Boolean } => Llvm.I1,
        { SpecialType: SpecialType.System_SByte or SpecialType.System_Byte } => Llvm.I8,
        { SpecialType: SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char } => Llvm.I16,
        { SpecialType: SpecialType.System_Int32 or SpecialType.System_UInt32 } => Llvm.I32,
        { SpecialType: SpecialType.System_Int64 or SpecialType.System_UInt64 } => Llvm.I64,
        { SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } => NativeInt,
        { SpecialType: SpecialType.System_Single } => Llvm.F32,
        { SpecialType: SpecialType.System_Double } => Llvm.F64,
        INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } => Value(underlying),
        IPointerTypeSymbol or IFunctionPointerTypeSymbol => Llvm.Ptr,
        { IsReferenceType: true } => Llvm.Ptr,
        _ => ValueSlow(type),
    };

    private LLVMTypeRef ValueSlow(ITypeSymbol type)
    {
        if (_structValueCache.TryGetValue(type, out var cached)) return cached;
        var resolved = type switch
        {
            // Tasks, awaiters and configured awaitables are all a pointer to the csrt task (docs/10-async.md).
            INamedTypeSymbol t when Coroutines.IsTaskHandleType(t) => Llvm.Ptr,
            // System.Decimal: the CLR layout { int flags; uint hi32; ulong lo64 } (src/runtime/decimal.c).
            { SpecialType: SpecialType.System_Decimal } => Llvm.Struct(Llvm.I32, Llvm.I32, Llvm.I64),
            { SpecialType: SpecialType.System_TypedReference } => Llvm.Struct(Llvm.Ptr, Llvm.Ptr),
            // TimeSpan: a tick count; DateTime: its _dateData, ticks and Kind (BclValueTypes.cs, corelib DateTimeOps.cs).
            _ when BclValueTypes.IsTicks(type) => Llvm.I64,
            // Int128 / UInt128: LLVM's native i128 (CodeGen/Int128Support.cs).
            _ when Int128Support.Is128(type) => Llvm.IntTypeOf(128),
            // Value types (docs/03-lowering.md#structs): first-class LLVM aggregates of storage types.
            INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n =>
                Llvm.Struct(Llvm.I8, NullableValueSlot(n.TypeArguments[0])),   // { hasValue, value }
            // ValueTuple<...>: its elements flattened, whatever its length, at the runtime's automatic-layout offsets (TupleLayout).
            INamedTypeSymbol { IsTupleType: true } t => TupleLayout(t).Type,
            // ValueTuple<T1> (a Rest of exactly one element: the eighth of an 8-tuple): just its element.
            INamedTypeSymbol n when IsSystemStruct(n, "ValueTuple`1") => TupleLayout([n.TypeArguments[0]]).Type,
            INamedTypeSymbol n when IsSystemStruct(n, "Index") => Llvm.I32,                       // .NET's own encoding: ~n = from end
            INamedTypeSymbol n when IsSystemStruct(n, "Range") => Llvm.Struct(Llvm.I32, Llvm.I32), // { Index start, Index end }
            // StringBuilder.AppendInterpolatedStringHandler: represented by the StringBuilder it appends into.
            INamedTypeSymbol { Name: "AppendInterpolatedStringHandler", ContainingType.Name: "StringBuilder" } when !Frontend.UpstreamSlice.Serves("System.Text.StringBuilder") => Llvm.Ptr,
            // System.Threading.Lock.Scope: represented by the Lock itself (Scope.Dispose exits it).
            INamedTypeSymbol { Name: "Scope", ContainingType: { Name: "Lock", ContainingNamespace.Name: "Threading" } } => Llvm.Ptr,
            INamedTypeSymbol n when IsSpan(n) => Llvm.Struct(Llvm.Ptr, Llvm.I32),                  // { ref T, length }
            INamedTypeSymbol n when IsSpanEnumerator(n) => Llvm.Struct(Llvm.Ptr, Llvm.I32, Llvm.I32), // { ref T, length, index }
            // System.Runtime.CompilerServices.InlineArrayN<T> (compiled `params` spans): N consecutive Ts.
            INamedTypeSymbol n when LibraryInlineArrayLength(n) is { } length => LlvmContext.Array(Storage(n.TypeArguments[0]), (uint)length),
            INamedTypeSymbol { TypeKind: TypeKind.Struct } s when StructType?.Invoke(s) is { } user => user,
            // Vector64/128/256<T>: opaque bytes. csharpc has no SIMD operations yet (their IsHardwareAccelerated
            // and the ISA classes' IsSupported fold to false); locals and fields of these types still need a size.
            // Vector128<T> is <16 x i8> whatever T (FunctionCodeGen.Simd.cs); the others stay bytes.
            // The others are bytes with .NET's alignment, which a struct holding one lays out by (#586): Vector64 is <8 x i8> (8 bytes, aligned to 8);
            // Vector256/512 are vectors aligned to their size on x64, as NativeAOT lays them out there, and 16-byte vectors elsewhere (aligned to 16,
            // as on arm64).
            INamedTypeSymbol n when SimdVectorBytes(n) is { } bytes => n.Name == "Vector128" ? Native.LLVMVectorType(Llvm.I8, 16)
                : n.Name == "Vector" ? Native.LLVMVectorType(Llvm.I8, bytes)
                : bytes == 8 ? Native.LLVMVectorType(Llvm.I8, 8)
                : Target.IsX86_64 ? Native.LLVMVectorType(Llvm.I8, bytes) : LlvmContext.Array(Native.LLVMVectorType(Llvm.I8, 16), bytes / 16),
            { TypeKind: TypeKind.Struct } => throw CompileError.Unsupported($"struct '{type}'{CompileError.NotCompiledHint(type)}", type),
            { TypeKind: TypeKind.TypeParameter } => throw CompileError.Unsupported($"generic type parameter '{type}'", type),
            _ => throw CompileError.Unsupported($"type '{type}'", type),
        };
        return _structValueCache[type] = resolved;
    }

    /// <summary>
    /// A ValueTuple as the runtime lays it out: ValueTuple is [StructLayout(LayoutKind.Auto)], so its fields follow the automatic layout
    /// (ModuleCodeGen.AutomaticLayout, #603): references first, then the primitives by size, then the other value types, Rest (a nested tuple)
    /// among them. csharpc stores the elements flat: Rest's elements sit at Rest's offset plus their own. The LLVM struct holds explicit
    /// padding, so <see cref="TupleShape.Slots"/> maps an element (0-based, flat) to its LLVM element; a slot's type can differ from the
    /// element's storage (Int128 and Vector&lt;T&gt; as i64 pairs, a 16-aligned struct as its 8-aligned twin): read and write it through
    /// FunctionCodeGen.TupleGet / TupleSet.
    /// </summary>
    public TupleShape TupleLayout(INamedTypeSymbol tuple)
    {
        if (_tupleBySymbol.TryGetValue(tuple, out var known)) return known;
        var elems = tuple.TupleElements;
        var types = new ITypeSymbol[elems.Length];
        for (var i = 0; i < elems.Length; i++) types[i] = elems[i].Type;
        return _tupleBySymbol[tuple] = TupleLayout(types);
    }

    /// <summary>The automatic layout aligns a nested struct (and Int128) to at most 8, the pointer size on the 64-bit targets it was measured on.</summary>
    public const ulong NestedAlignLimit = 8;

    public sealed record TupleShape(LLVMTypeRef Type, uint[] Slots, LLVMTypeRef[] Elements, ulong[] Offsets, ulong Size, ulong Align);

    private readonly Dictionary<string, TupleShape> _tuples = [];
    private readonly Dictionary<ITypeSymbol, string> _tupleTypeKeys = new(SymbolEqualityComparer.Default);

    private string TupleTypeKey(ITypeSymbol type) =>
        _tupleTypeKeys.TryGetValue(type, out var key) ? key
        : _tupleTypeKeys[type] = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private string BuildTupleKey(IReadOnlyList<ITypeSymbol> types)
    {
        if (types.Count == 0) return "";
        if (types.Count == 1) return TupleTypeKey(types[0]);
        if (types.Count == 2) return string.Concat(TupleTypeKey(types[0]), "|", TupleTypeKey(types[1]));
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < types.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(TupleTypeKey(types[i]));
        }
        return sb.ToString();
    }

    public TupleShape TupleLayout(IReadOnlyList<ITypeSymbol> types)
    {
        var key = BuildTupleKey(types);
        if (_tuples.TryGetValue(key, out var known)) return known;
        // Holding a reference caps a nested struct's alignment at 8 (below); a tuple without one keeps natural alignments.
        var holdsReferences = types.Any(Optimizations.IsReferenceOrContainsReferences);
        var pointer = holdsReferences ? NestedAlignLimit : ulong.MaxValue;
        // The fields: Item1..Item7, then Rest, a nested tuple of the remaining elements.
        var rest = types.Count > 7 ? TupleLayout([.. types.Skip(7)]) : null;
        var count = Math.Min(types.Count, 7) + (rest is null ? 0 : 1);
        int Class(int i) => i == 7 ? 2 : AutomaticLayoutClass(types[i]);
        var order = Enumerable.Range(0, count).Where(i => Class(i) == 0)
            .Concat(Enumerable.Range(0, count).Where(i => Class(i) == 1).OrderByDescending(i => Target.SizeOf(Storage(types[i])))) // stable
            .Concat(Enumerable.Range(0, count).Where(i => Class(i) == 2)).ToList();
        List<LLVMTypeRef> elements = [];
        List<(uint Element, ulong Offset)> placed = [];
        var slots = new uint[types.Count];
        ulong end = 0, align = 1;
        void Pad(ulong to)
        {
            if (to > end) elements.Add(LlvmContext.Array(Llvm.I8, (uint)(to - end)));
            end = to;
        }
        foreach (var i in order)
        {
            if (i == 7)
            {
                var start = (end + Math.Min(rest!.Align, pointer) - 1) / Math.Min(rest.Align, pointer) * Math.Min(rest.Align, pointer);
                Pad(start);
                var first = (uint)elements.Count;
                for (var e = 0; e < rest.Elements.Length; e++)
                {
                    Pad(start + rest.Offsets[e]);
                    placed.Add(((uint)elements.Count, start + rest.Offsets[e]));
                    elements.Add(AlignedAtMost(rest.Elements[e], Math.Min(rest.Align, pointer)));
                    end = start + rest.Offsets[e] + Target.SizeOf(rest.Elements[e]);
                }
                for (var e = 0; e < rest.Slots.Length; e++) slots[7 + e] = first + rest.Slots[e];
                Pad(start + rest.Size);
                align = Math.Max(align, Math.Min(rest.Align, pointer));
                continue;
            }
            var (slot, place, alignment) = AutomaticLayoutSlot(types[i], Class(i), holdsReferences);
            var at = (end + place - 1) / place * place;
            Pad(at);
            slots[i] = (uint)elements.Count;
            placed.Add(((uint)elements.Count, at));
            elements.Add(slot);
            end = at + Target.SizeOf(slot);
            align = Math.Max(align, alignment);
        }
        if (count == 0)
        {
            // No fields: one byte, as the runtime sizes an empty struct (the running end moves with it, or the padding below doubles it).
            elements.Add(Llvm.I8);
            end = 1;
        }
        var size = AutomaticSize(end, align);
        Pad(size);
        var type = Llvm.Struct([.. elements]);
        if (Target.SizeOf(type) != size || placed.Any(p => Target.OffsetOf(type, p.Element) != p.Offset))
            throw CompileError.Unsupported($"the layout of tuple ({string.Join(", ", types)}) (a field LLVM aligns more strictly than the runtime does)");
        return _tuples[key] = new TupleShape(type, slots, [.. elements], [.. Enumerable.Range(0, elements.Count).Select(e => Target.OffsetOf(type, (uint)e))], size, align);
    }

    /// <summary>
    /// The size of an automatic layout whose fields end at <paramref name="end"/>: up to the pointer size, the next power of two (CoreCLR's
    /// MethodTableBuilder: the JIT copies whole machine words; `(byte, byte, byte)` is 4, a short and a 3-byte struct 8), beyond it a multiple
    /// of the alignment. Measured with NativeAOT on x64 and arm64 (#603).
    /// </summary>
    public ulong AutomaticSize(ulong end, ulong align)
    {
        if (end > PointerSize) return (end + align - 1) / align * align;
        ulong size = 1;
        while (size < end) size *= 2;
        return size;
    }

    /// <summary>The automatic layout's class of a field type: 0 a reference, 1 a primitive (enums and pointers too), 2 another value type.</summary>
    public static int AutomaticLayoutClass(ITypeSymbol type) =>
        !type.IsValueType && type is not IPointerTypeSymbol and not IFunctionPointerTypeSymbol ? 0
        : type is IPointerTypeSymbol or IFunctionPointerTypeSymbol || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double
            and not SpecialType.System_Decimal or SpecialType.System_IntPtr or SpecialType.System_UIntPtr || type.TypeKind == TypeKind.Enum ? 1
        : 2;

    /// <summary>
    /// How the automatic layout places a field of <paramref name="type"/>: the LLVM type it is stored as, the multiple its offset is
    /// rounded to, and what it adds to the struct's alignment. Vector&lt;T&gt; is aligned to 8, the hardware vectors to their own alignment.
    /// In a struct holding a reference, a nested struct is aligned to at most 8 (an 8-aligned twin stands for one LLVM aligns to 16), and
    /// Int128 sits at a multiple of 16 but aligns the struct to 8 only; without references both keep their alignment. Measured with
    /// NativeAOT on x64 and arm64 (#603).
    /// </summary>
    public (LLVMTypeRef Slot, ulong Place, ulong Align) AutomaticLayoutSlot(ITypeSymbol type, int fieldClass, bool holdsReferences)
    {
        var storage = Storage(type);
        if (type is INamedTypeSymbol n && SimdVectorBytes(n) is { } vecBytes)
            return n.Name == "Vector" ? (LlvmContext.Array(Llvm.I64, vecBytes / 8), 8, 8) : (storage, Target.AlignOf(storage), Target.AlignOf(storage));
        if (!holdsReferences)
        {
            var natural = (ulong)Target.AlignOf(storage);
            return (storage, natural, natural);
        }
        if (Int128Support.Is128(type)) return (LlvmContext.Array(Llvm.I64, 2), 16, NestedAlignLimit);
        if (fieldClass == 2 && Target.AlignOf(storage) > NestedAlignLimit)
            return (AlignedAtMost(storage, NestedAlignLimit), NestedAlignLimit, NestedAlignLimit);
        var a = (ulong)Target.AlignOf(storage);
        return (storage, a, a);
    }

    /// <summary>
    /// Nullable&lt;T&gt;'s value field: T's storage, except where the runtime aligns T less strictly than LLVM — Vector&lt;T&gt; (to 8),
    /// and a T holding references, which makes Nullable's own layout automatic and caps T's alignment at the pointer size.
    /// </summary>
    private LLVMTypeRef NullableValueSlot(ITypeSymbol type)
    {
        var storage = Storage(type);
        if (type is INamedTypeSymbol { Name: "Vector", Arity: 1 } n && SimdVectorBytes(n) is { } vecBytes) return LlvmContext.Array(Llvm.I64, vecBytes / 8);
        return Optimizations.IsReferenceOrContainsReferences(type) && Target.AlignOf(storage) > NestedAlignLimit ? AlignedAtMost(storage, NestedAlignLimit) : storage;
    }

    /// <summary>
    /// <paramref name="type"/> with the same size and the same offsets for every part, aligned to at most <paramref name="limit"/>: a
    /// nested struct the runtime places at a multiple of the pointer size although LLVM aligns it to 16 (it holds an Int128 or a
    /// Vector128). Over-aligned leaves become i64 arrays and the gaps explicit bytes; pointers stay pointers for the GC's walk, and the
    /// fields are still reached through the struct's own type, whose loads and stores assume no more than 8 (IrBuilder.Load).
    /// </summary>
    public LLVMTypeRef AlignedAtMost(LLVMTypeRef type, ulong limit)
    {
        if (Target.AlignOf(type) <= limit) return type;
        switch (type.Kind)
        {
            case LLVMTypeKind.Struct:
                List<LLVMTypeRef> parts = [];
                ulong end = 0;
                for (uint i = 0, n = Native.LLVMCountStructElementTypes(type); i < n; i++)
                {
                    var offset = Target.OffsetOf(type, i);
                    if (offset > end) parts.Add(LlvmContext.Array(Llvm.I8, (uint)(offset - end)));
                    var element = Native.LLVMStructGetTypeAtIndex(type, i);
                    parts.Add(AlignedAtMost(element, limit));
                    end = offset + Target.SizeOf(element);
                }
                var size = Target.SizeOf(type);
                if (size > end) parts.Add(LlvmContext.Array(Llvm.I8, (uint)(size - end)));
                return Llvm.Struct([.. parts]);
            case LLVMTypeKind.Array:
                return LlvmContext.Array(AlignedAtMost(Native.LLVMGetElementType(type), limit), Native.LLVMGetArrayLength2(type));
            default:
                return LlvmContext.Array(Llvm.I64, (uint)(Target.SizeOf(type) / 8));
        }
    }

    private static uint? SimdVectorBytes(INamedTypeSymbol type) =>
        type is { Name: "Vector", Arity: 1, ContainingType: null } && FunctionCodeGen.InNumericsNamespace(type) ? (uint)(FunctionCodeGen.VectorWidthBits / 8) :
        type is { Arity: 1, ContainingNamespace: { Name: "Intrinsics", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }
            ? type.Name switch { "Vector64" => 8u, "Vector128" => 16u, "Vector256" => 32u, "Vector512" => 64u, _ => null }
            : null;

    /// <summary>
    /// N for the BCL's InlineArray2&lt;T&gt;..InlineArray16&lt;T&gt; ([InlineArray(N)] over one T field), which the
    /// C# compiler uses for `params ReadOnlySpan&lt;T&gt;` arguments in IL; null for other types.
    /// </summary>
    public static int? LibraryInlineArrayLength(INamedTypeSymbol type) =>
        type is { TypeKind: TypeKind.Struct, TypeArguments.Length: 1, ContainingType: null } && type.Name.StartsWith("InlineArray", StringComparison.Ordinal)
        && type.ContainingNamespace is { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        && type.OriginalDefinition.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "InlineArrayAttribute") is { ConstructorArguments: [{ Value: int length }] }
            ? length : null;

    /// <summary>Resolves user-defined structs to their named LLVM type (set by ModuleCodeGen); null if not user-defined.</summary>
    public Func<INamedTypeSymbol, LLVMTypeRef?>? StructType { get; set; }

    public static bool IsSystemStruct(ITypeSymbol? type, string name) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Struct, ContainingType: null } n && n.MetadataName == name
        && n.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

    /// <summary>
    /// System.Span&lt;T&gt; / ReadOnlySpan&lt;T&gt; — and Memory&lt;T&gt; / ReadOnlyMemory&lt;T&gt;, which share the
    /// { ptr, length } representation: the GC is conservative and non-moving, so an interior data
    /// pointer keeps the owning array/string alive and `.Span` is the identity.
    /// </summary>
    public static bool IsSpan(ITypeSymbol? type) =>
        type is INamedTypeSymbol { MetadataName: "Span`1" or "ReadOnlySpan`1" or "Memory`1" or "ReadOnlyMemory`1", ContainingType: null } n
        && n.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

    /// <summary>System.Memory&lt;T&gt; / ReadOnlyMemory&lt;T&gt; (span-shaped, but ordinary structs that can be keys, boxed, compared).</summary>
    public static bool IsMemory(ITypeSymbol? type) =>
        IsSpan(type) && type!.MetadataName is "Memory`1" or "ReadOnlyMemory`1";

    /// <summary>Span&lt;T&gt;.Enumerator / ReadOnlySpan&lt;T&gt;.Enumerator.</summary>
    public static bool IsSpanEnumerator(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "Enumerator", ContainingType: { } owner } && IsSpan(owner);

    public static bool IsNullable(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    public static ITypeSymbol NullableUnderlying(ITypeSymbol type) => ((INamedTypeSymbol)type).TypeArguments[0];

    public LLVMTypeRef Storage(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Boolean ? Llvm.I8 : Value(type);

    public static bool IsSigned(ITypeSymbol type) => type switch
    {
        { SpecialType: SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_Int32
            or SpecialType.System_Int64 or SpecialType.System_IntPtr } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } => IsSigned(underlying),
        INamedTypeSymbol { Name: "Int128", ContainingNamespace.Name: "System" } => true,
        _ => false,
    };

    public static bool IsFloatingPoint(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
}

/// <summary>
/// Instance layout + method table for one class:
///   instance: { ptr mt, &lt;base fields...&gt;, &lt;own fields...&gt; }
///   method table: { ptr base, ptr name, i32 size, i32 flags, [N x ptr] vtable }
/// vtable slots 0..2 are System.Object's ToString / Equals / GetHashCode (docs/03-lowering.md#classes).
/// </summary>
public sealed class ClassLayout
{
    public const int ToStringSlot = 0, EqualsSlot = 1, GetHashCodeSlot = 2, ObjectSlotCount = 3;

    public required INamedTypeSymbol Type { get; init; }
    public required LLVMTypeRef InstanceType { get; init; }
    public required ClassLayout? Base { get; init; }
    public Dictionary<IFieldSymbol, uint> FieldIndex { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<IFieldSymbol, uint>? ByteOffset { get; set; }

    /// <summary>LLVM struct element types (header + inherited + own fields), so derived classes can extend it.</summary>
    public List<LLVMTypeRef> Elements { get; } = [];

    /// <summary>Slots implemented by a csrt function (library base classes such as System.Exception).</summary>
    public Dictionary<int, string> RuntimeSlots { get; } = [];

    /// <summary>A library class (e.g. System.Exception) whose layout/method table csrt defines.</summary>
    public bool IsLibrary { get; init; }
    public List<IFieldSymbol> Fields { get; } = [];
    /// <summary>Field-like events' synthesized delegate slots (Roslyn doesn't expose their backing fields).</summary>
    public Dictionary<IEventSymbol, uint> EventFieldIndex { get; } = new(SymbolEqualityComparer.Default);
    /// <summary>Fields and event slots in element order, so derived layouts stay prefix-compatible.</summary>
    public List<ISymbol> SlotOrder { get; } = [];

    /// <summary>Slot -> implementing method (null = System.Object default / abstract).</summary>
    public List<IMethodSymbol?> VTable { get; } = [];

    /// <summary>Root virtual method (the original "virtual" declaration) -> slot.</summary>
    public Dictionary<IMethodSymbol, int> SlotOf { get; } = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// --shared-generics (ADR 0026): the vtable slot that holds each generic class's dictionary, keyed by the class's generic definition,
    /// for this class and the generic classes it derives from. The slot sits in the generic class's own vtable section, right after the
    /// virtual methods it introduces, so it has the same index in every instantiation of the class and in every class derived from one:
    /// shared code reads `this->MT->vtable[k]`. Nothing else reads it (the runtime's fixed slots are the System.Object and Exception ones,
    /// which come first). Empty with the flag off.
    /// </summary>
    public Dictionary<INamedTypeSymbol, int> DictionarySlots { get; } = new(SymbolEqualityComparer.Default);

    public LLVMTypeRef MethodTableType { get; set; }
    public LLVMValueRef MethodTable { get; set; }
    public ulong InstanceSize { get; set; }

    /// <summary>The method a virtual slot is keyed by: walk overrides back to the introducing declaration.</summary>
    public static IMethodSymbol RootOf(IMethodSymbol method)
    {
        method = method.OriginalDefinition;
        while (method is { IsOverride: true, OverriddenMethod: { } overridden }) method = overridden.OriginalDefinition;
        return method;
    }
}
