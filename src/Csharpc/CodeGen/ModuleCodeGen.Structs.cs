using System.Reflection;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>Layout of a user-defined struct: a named LLVM struct of storage types, no header.</summary>
public sealed class StructLayout
{
    public required INamedTypeSymbol Type { get; init; }
    public required LLVMTypeRef LlvmType { get; init; }
    public Dictionary<IFieldSymbol, uint> FieldIndex { get; } = new(SymbolEqualityComparer.Default);
    /// <summary>
    /// Layouts LLVM's struct types can't express (overlapping explicit fields, Pack below a field's
    /// alignment): the body is opaque bytes and each field lives at this byte offset (ModuleCodeGen.ByteOffsetLayout).
    /// </summary>
    public Dictionary<IFieldSymbol, uint>? ByteOffset { get; set; }
    /// <summary>Method table used only when the struct is boxed (created lazily).</summary>
    public LLVMValueRef MethodTable { get; set; }
    /// <summary>Generated ValueType.Equals / GetHashCode on the unboxed value (ModuleCodeGen.StructEquality.cs).</summary>
    public LoweredFunction? DefaultEquals { get; set; }
    public LoweredFunction? DefaultHash { get; set; }
    /// <summary>Generated boxed-receiver Equals / GetHashCode thunks for the struct's method table.</summary>
    public LLVMValueRef BoxedEquals { get; set; }
    public LLVMValueRef BoxedHash { get; set; }
    /// <summary>Cached Object vtable slots [ToString, Equals, GetHashCode] once boxed.</summary>
    public LLVMValueRef[]? ObjectSlots { get; set; }
}

public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<INamedTypeSymbol, StructLayout> _structs = new(SymbolEqualityComparer.Default);

    private LLVMTypeRef? ResolveStructType(INamedTypeSymbol type)
    {
        type = CoreLib.TryMap(type) ?? type; // e.g. KeyValuePair<K,V>, List<T>.Enumerator -> corelib structs
        return IsUserType(type) && type.TypeKind == TypeKind.Struct ? GetStructLayout(type).LlvmType : null;
    }

    /// <summary>Read-only struct layout lookup for debug info so `-g` never creates layouts or side effects.</summary>
    internal StructLayout? TryExistingStructLayout(INamedTypeSymbol type)
    {
        type = CanonicalLayoutType(type);
        if (!TypeSubstitution.IsGenericContext(type)) type = type.OriginalDefinition;
        return _structs.TryGetValue(type, out var existing) ? existing : null;
    }

    public StructLayout GetStructLayout(INamedTypeSymbol type)
    {
        type = CanonicalLayoutType(type);
        // Generic structs are laid out per instantiation (the constructed type's fields are substituted).
        if (!TypeSubstitution.IsGenericContext(type)) type = type.OriginalDefinition;
        if (_structs.TryGetValue(type, out var existing)) return existing;
        if (TypeSubstitution.IsOpen(type)) throw CompileError.Unsupported($"open generic struct '{type}'", type);
        if (SharedGenerics && SharedGenericsInfo.Active
            && SharedGenericsInfo.CanonicalizeArguments(type) is { } canonical
            && !SymbolEqualityComparer.Default.Equals(canonical, type))
            return BuildOrForget(_structs, type, t => BuildSharedStructLayout(t, canonical));
        return BuildOrForget(_structs, type, BuildStructLayout);
    }

    private StructLayout BuildSharedStructLayout(INamedTypeSymbol exact, INamedTypeSymbol canonical)
    {
        var canonicalLayout = GetStructLayout(canonical);
        var layout = new StructLayout { Type = exact, LlvmType = canonicalLayout.LlvmType };
        RecordStruct(exact, layout);
        if (canonicalLayout.ByteOffset is { } canonicalOffsets)
        {
            var offsets = new Dictionary<IFieldSymbol, uint>(SymbolEqualityComparer.Default);
            foreach (var field in InstanceFields(exact))
            {
                var offset = canonicalOffsets[field.OriginalDefinition];
                offsets[field] = offset;
                offsets[field.OriginalDefinition] = offset;
            }
            layout.ByteOffset = offsets;
            return layout;
        }
        foreach (var field in InstanceFields(exact))
        {
            var index = canonicalLayout.FieldIndex[field.OriginalDefinition];
            layout.FieldIndex[field] = index;
            layout.FieldIndex[field.OriginalDefinition] = index;
        }
        return layout;
    }

    private static uint CheckedUInt(ulong value, CompileError rejection) =>
        value <= uint.MaxValue ? (uint)value : throw rejection;

    private static ulong CheckedAdd(ulong a, ulong b, CompileError rejection) =>
        b <= ulong.MaxValue - a ? a + b : throw rejection;

    private static ulong CheckedAlignUp(ulong value, ulong align, CompileError rejection)
    {
        if (align == 0) throw rejection;
        var bumped = CheckedAdd(value, align - 1, rejection);
        return bumped / align * align;
    }

    private bool TryBuildCustomClassLayout(ClassLayout layout, ClassLayout? baseLayout, List<IFieldSymbol> fields,
        List<IEventSymbol> events, CustomLayout custom)
    {
        if (custom.Pack < 0 || custom.Size < 0 || (custom.Explicit && custom.Offsets.Values.Any(o => o < 0)))
            throw custom.Rejection;
        var hasReferences = fields.Any(f => Optimizations.IsReferenceOrContainsReferences(f.Type)) || events.Count > 0;
        var ptrSize = Types.PointerSize;
        if (custom.Explicit)
        {
            if (layout.Type.OriginalDefinition.IsGenericType || baseLayout is { Fields.Count: > 0 } || events.Count > 0 || fields.Any(f => !custom.Offsets.ContainsKey(f)))
                throw custom.Rejection;
            var ordered = fields.OrderBy(f => custom.Offsets[f]).ToList();
            var canUseDirect = true;
            ulong end = 0;
            foreach (var f in ordered)
            {
                var offset = (ulong)custom.Offsets[f];
                var storage = FieldStorage(f);
                if (offset < end || (ptrSize + offset) % Types.Target.AlignOf(storage) != 0)
                {
                    canUseDirect = false;
                    break;
                }
                end = CheckedAdd(offset, Types.Target.SizeOf(storage), custom.Rejection);
            }
            if (canUseDirect)
            {
                var elements = layout.Elements;
                ulong cur = 0;
                foreach (var f in ordered)
                {
                    var offset = (ulong)custom.Offsets[f];
                    if (offset > cur) elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt(offset - cur, custom.Rejection)));
                    layout.FieldIndex[f] = (uint)elements.Count;
                    layout.FieldIndex.TryAdd(f.OriginalDefinition, (uint)elements.Count);
                    layout.Fields.Add(f);
                    layout.SlotOrder.Add(f);
                    var storage = FieldStorage(f);
                    elements.Add(storage);
                    cur = CheckedAdd(offset, Types.Target.SizeOf(storage), custom.Rejection);
                }
                if ((ulong)custom.Size > cur) elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt((ulong)custom.Size - cur, custom.Rejection)));
                LlvmContext.SetBody(layout.InstanceType, [.. elements]);
                if (ordered.All(f => Types.Target.OffsetOf(layout.InstanceType, layout.FieldIndex[f]) == ptrSize + (ulong)custom.Offsets[f]))
                    return true;
                elements.Clear();
                elements.Add(Llvm.Ptr);
                layout.FieldIndex.Clear();
                layout.Fields.Clear();
                layout.SlotOrder.Clear();
            }
            if (hasReferences)
            {
                // Reference fields on Explicit classes must remain pointer-aligned and non-overlapping (CLR TypeLoadException rule)
                // so the GC's pointer-aligned scan and write barriers always see valid aligned reference slots.
                var orderedAll = fields.OrderBy(f => custom.Offsets[f]).ToList();
                for (var i = 0; i < orderedAll.Count; i++)
                {
                    var fi = orderedAll[i];
                    if (!Optimizations.IsReferenceOrContainsReferences(fi.Type)) continue;
                    var off = (ulong)custom.Offsets[fi];
                    var sz = Types.Target.SizeOf(FieldStorage(fi));
                    if ((ptrSize + off) % ptrSize != 0) throw custom.Rejection;
                    for (var j = 0; j < orderedAll.Count; j++)
                    {
                        if (i == j) continue;
                        var fj = orderedAll[j];
                        var offJ = (ulong)custom.Offsets[fj];
                        var szJ = Types.Target.SizeOf(FieldStorage(fj));
                        if (off < CheckedAdd(offJ, szJ, custom.Rejection) && offJ < CheckedAdd(off, sz, custom.Rejection)) throw custom.Rejection;
                    }
                }
            }
            var offsets = new Dictionary<IFieldSymbol, uint>(SymbolEqualityComparer.Default);
            ulong maxEnd = 0, maxAlign = 1;
            foreach (var f in fields)
            {
                var offset = (ulong)custom.Offsets[f];
                var storage = FieldStorage(f);
                offsets[f] = offsets[f.OriginalDefinition] = CheckedUInt(offset, custom.Rejection);
                maxEnd = Math.Max(maxEnd, CheckedAdd(offset, Types.Target.SizeOf(storage), custom.Rejection));
                maxAlign = Math.Max(maxAlign, custom.Pack == 0 ? Types.Target.AlignOf(storage) : Math.Min(Types.Target.AlignOf(storage), (ulong)custom.Pack));
                layout.Fields.Add(f);
                layout.SlotOrder.Add(f);
            }
            var payloadSize = Math.Max(CheckedAlignUp(maxEnd, maxAlign, custom.Rejection), (ulong)custom.Size);
            if (payloadSize > 0) layout.Elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt(payloadSize, custom.Rejection)));
            layout.ByteOffset = offsets;
            LlvmContext.SetBody(layout.InstanceType, [.. layout.Elements]);
            return true;
        }

        // Classes holding references keep sequential/automatic GC-safe managed fields; their unmanaged marshalling
        // layout (NativeLayout) still honors Pack and Size.
        if (hasReferences || baseLayout is not null || events.Count > 0) return false;
        var target = Types.Target;
        if (custom.Pack > 0 && fields.Any(f => target.AlignOf(FieldStorage(f)) > (ulong)custom.Pack))
        {
            var offsets = new Dictionary<IFieldSymbol, uint>(SymbolEqualityComparer.Default);
            ulong end = 0, align = 1;
            foreach (var f in fields)
            {
                var storage = FieldStorage(f);
                var fAlign = Math.Min(target.AlignOf(storage), (ulong)custom.Pack);
                end = CheckedAlignUp(end, fAlign, custom.Rejection);
                offsets[f] = offsets[f.OriginalDefinition] = CheckedUInt(end, custom.Rejection);
                end = CheckedAdd(end, target.SizeOf(storage), custom.Rejection);
                align = Math.Max(align, fAlign);
                layout.Fields.Add(f);
                layout.SlotOrder.Add(f);
            }
            var payloadSize = Math.Max(CheckedAlignUp(end, align, custom.Rejection), (ulong)custom.Size);
            if (payloadSize > 0) layout.Elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt(payloadSize, custom.Rejection)));
            layout.ByteOffset = offsets;
            LlvmContext.SetBody(layout.InstanceType, [.. layout.Elements]);
            return true;
        }
        if (custom.Size > 0)
        {
            foreach (var f in fields)
            {
                layout.FieldIndex[f] = (uint)layout.Elements.Count;
                layout.FieldIndex.TryAdd(f.OriginalDefinition, (uint)layout.Elements.Count);
                layout.Fields.Add(f);
                layout.SlotOrder.Add(f);
                layout.Elements.Add(FieldStorage(f));
            }
            var temp = Llvm.Struct([.. layout.Elements]);
            var payloadUsed = Types.Target.SizeOf(temp) - ptrSize;
            if ((ulong)custom.Size > payloadUsed)
                layout.Elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt((ulong)custom.Size - payloadUsed, custom.Rejection)));
            LlvmContext.SetBody(layout.InstanceType, [.. layout.Elements]);
            return true;
        }
        return false;
    }

    private StructLayout BuildStructLayout(INamedTypeSymbol type)
    {
        // A struct may declare an explicit layout, Pack or Size that places every field exactly where the
        // sequential layout does (Roslyn's ExtendedSpecialType: Explicit, Size = 1, one byte at offset 0):
        // checked against the built layout below. Anything else is still refused.
        var custom = CustomLayoutOf(type);
        if (custom is not null && (custom.Pack < 0 || custom.Size < 0 || (custom.Explicit && custom.Offsets.Values.Any(o => o < 0))))
            throw custom.Rejection;

        // Both repeat their element in memory; laid out as a single field they would silently shrink.
        // [InlineArray(N)] structs from IL (the compiler's <>y__InlineArrayN<T> behind collection expressions
        // and params spans) are N consecutive elements: IL reaches them only through the compiler's
        // InlineArray* helpers (FunctionCodeGen.IlCalls.cs) and the field itself (element 0). C# source would
        // also index them directly, which csharpc doesn't lower yet.
        var inlineArray = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InlineArrayAttribute");
        if (inlineArray is not null)
        {
            var fields = type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst).ToList();
            if (Il.OwnerOf(type) is null || custom is not null || fields.Count != 1
                || inlineArray.ConstructorArguments is not [{ Value: int length }] || length <= 0)
                throw CompileError.Unsupported($"[InlineArray] struct '{type.Name}'", type);
            var arrayLayout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
            RecordStruct(type, arrayLayout);
            arrayLayout.FieldIndex[fields[0]] = 0;
            arrayLayout.FieldIndex[fields[0].OriginalDefinition] = 0;
            LlvmContext.SetBody(arrayLayout.LlvmType, [LlvmContext.Array(FieldStorage(fields[0]), (uint)length)]);
            return arrayLayout;
        }
        // Fixed-size buffers (`fixed ulong Acc[8]`) are laid out as the element array (below). In IL, the field
        // is a compiler-generated `<Acc>e__FixedBuffer` struct (.size = 8 * 8, one element field), addressed
        // through ldflda + FixedElementField + pointer arithmetic; in C# source, the field reference is the
        // pointer to its first element (FunctionCodeGen.EmitValue) and indexing it is pointer arithmetic.
        if (custom is { Explicit: false, Pack: 0, Size: > 0 } && Il.OwnerOf(type) is not null
            && type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.UnsafeValueTypeAttribute")
            && InstanceFields(type).ToList() is [var element])
        {
            var storage = FieldStorage(element);
            var size = (int)Types.Target.SizeOf(storage);
            if (size == 0 || custom.Size % size != 0) throw custom.Rejection;
            var bufferLayout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
            RecordStruct(type, bufferLayout);
            bufferLayout.FieldIndex[element] = 0;
            bufferLayout.FieldIndex[element.OriginalDefinition] = 0;
            LlvmContext.SetBody(bufferLayout.LlvmType, [LlvmContext.Array(storage, (uint)(custom.Size / size))]);
            return bufferLayout;
        }

        // Padding structs ([StructLayout(Explicit|Sequential, Size = N)] with no fields, e.g. Internal.PaddingFor32):
        // N bytes with 1-byte alignment, matching .NET 11. LayoutKind.Auto ignores Size (1 byte).
        if (custom is { Size: > 0 } && !InstanceFields(type).Any())
        {
            var paddingLayout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
            RecordStruct(type, paddingLayout);
            LlvmContext.SetBody(paddingLayout.LlvmType, IsAutoLayout(type) ? [Llvm.I8] : [LlvmContext.Array(Llvm.I8, (uint)custom.Size)]);
            return paddingLayout;
        }

        // A union of primitives (Roslyn's RealParser.FloatUnion: an int and a float both at offset 0):
        // every field is the first element, which has the largest field's type; fields are read and
        // written through their address with their own type, and struct fields share one TBAA tag
        // (MemoryFacts), so LLVM treats the overlapping accesses as aliasing.
        if (custom is { Explicit: true, Pack: 0 } && InstanceFields(type).ToList() is { Count: >= 2 } unionFields
            && unionFields.All(f => custom.Offsets.TryGetValue(f, out var o) && o == 0 && UnionMemberHoldsNoReferences(f.Type)))
        {
            var storages = unionFields.Select(StructFieldStorage).ToList();
            var maxAlign = storages.Max(Types.Target.AlignOf);
            var largest = storages.OrderByDescending(Types.Target.SizeOf).ThenByDescending(Types.Target.AlignOf).First();
            var largestSize = Types.Target.SizeOf(largest);
            var largestAlign = Types.Target.AlignOf(largest);
            var naturalSize = (largestSize + maxAlign - 1) / maxAlign * maxAlign;
            var totalSize = Math.Max(naturalSize, (ulong)custom.Size);
            if (largestAlign == maxAlign && totalSize % maxAlign == 0)
            {
                var unionLayout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
                RecordStruct(type, unionLayout);
                foreach (var f in unionFields)
                {
                    unionLayout.FieldIndex[f] = 0;
                    unionLayout.FieldIndex[f.OriginalDefinition] = 0;
                }
                LlvmContext.SetBody(unionLayout.LlvmType, totalSize == largestSize
                    ? [largest]
                    : [largest, LlvmContext.Array(Llvm.I8, checked((uint)(totalSize - largestSize)))]);
                if (Types.Target.SizeOf(unionLayout.LlvmType) != totalSize || Types.Target.AlignOf(unionLayout.LlvmType) != maxAlign)
                    throw custom.Rejection;
                return unionLayout;
            }
        }

        // LayoutKind.Auto, and any struct holding a reference (#603): the runtime's automatic layout, which ignores Pack and Size (measured
        // with NativeAOT on x64 and arm64: a Size below or above the natural size leaves the layout and sizeof as without it).
        if (custom is null or { Explicit: false } && (IsAutoLayout(type) || Optimizations.IsReferenceOrContainsReferences(type))
            && AutomaticLayout(type) is { } automatic)
            return automatic;
        if (custom is not null && ByteOffsetLayout(type, custom) is { } bytesLayout) return bytesLayout;
        // A Vector<T> field: 16 bytes aligned to 8 in .NET, which no LLVM vector type is (#586); placed by byte offset like the layouts above.
        if (custom is null && InstanceFields(type).Any(f => IsNumericsVector(f.Type))
            && ByteOffsetLayout(type, new CustomLayout(false, 0, 0, [], CompileError.Unsupported($"a struct holding Vector<T> and references, '{type}'", type))) is { } vectorLayout)
            return vectorLayout;

        // Explicit offsets that don't overlap (`[FieldOffset(0)] int A; [FieldOffset(8)] long B;`): the
        // fields in offset order with byte padding between them (and up to Size), checked against LLVM's
        // layout of the result; a field LLVM would align differently (an int at offset 2) is refused.
        if (custom is { Explicit: true, Pack: 0 } && InstanceFields(type).ToList() is { Count: > 0 } explicitFields
            && explicitFields.All(custom.Offsets.ContainsKey))
        {
            var explicitLayout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
            RecordStruct(type, explicitLayout); // field types may mention other structs
            List<LLVMTypeRef> parts = [];
            List<(IFieldSymbol Field, int Offset)> placed = [];
            ulong end = 0, align = 1;
            foreach (var f in explicitFields.OrderBy(f => custom.Offsets[f]))
            {
                var offset = (ulong)custom.Offsets[f];
                if (offset < end) throw custom.Rejection; // overlapping fields that aren't a union of primitives
                if (offset > end) parts.Add(LlvmContext.Array(Llvm.I8, checked((uint)(offset - end))));
                var storage = StructFieldStorage(f);
                explicitLayout.FieldIndex[f] = (uint)parts.Count;
                explicitLayout.FieldIndex[f.OriginalDefinition] = (uint)parts.Count;
                placed.Add((f, (int)offset));
                parts.Add(storage);
                end = CheckedAdd(offset, Types.Target.SizeOf(storage), custom.Rejection);
                align = Math.Max(align, Types.Target.AlignOf(storage));
            }
            // The CLR rounds an explicit layout up to its largest field's alignment; a larger Size adds bytes.
            var size = Math.Max(CheckedAlignUp(end, align, custom.Rejection), (ulong)custom.Size);
            if (size > end) parts.Add(LlvmContext.Array(Llvm.I8, CheckedUInt(size - end, custom.Rejection)));
            LlvmContext.SetBody(explicitLayout.LlvmType, [.. parts]);
            if (Types.Target.SizeOf(explicitLayout.LlvmType) != size
                || placed.Any(p => Types.Target.OffsetOf(explicitLayout.LlvmType, explicitLayout.FieldIndex[p.Field]) != (ulong)p.Offset))
                throw custom.Rejection;
            return explicitLayout;
        }

        var layout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
        RecordStruct(type, layout); // register first: field types may mention other structs

        List<LLVMTypeRef> elements = [];
        foreach (var f in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst))
        {
            layout.FieldIndex[f] = (uint)elements.Count;
            layout.FieldIndex[f.OriginalDefinition] = (uint)elements.Count; // same index in every instantiation
            elements.Add(StructFieldStorage(f));
        }
        if (elements.Count == 0) elements.Add(Llvm.I8); // an empty struct still occupies a byte, as in the CLR
        if (custom is { Explicit: false, Size: > 0 } && !IsAutoLayout(type))
        {
            var natural = Llvm.Struct([.. elements]);
            var naturalSize = Types.Target.SizeOf(natural);
            var maxAlign = 1UL;
            foreach (var elem in elements) maxAlign = Math.Max(maxAlign, Types.Target.AlignOf(elem));
            var last = (uint)(elements.Count - 1);
            var rawEnd = Types.Target.OffsetOf(natural, last) + Types.Target.SizeOf(elements[(int)last]);
            if ((custom.Pack == 0 || (ulong)custom.Pack >= maxAlign)
                && (ulong)custom.Size > naturalSize
                && (ulong)custom.Size % maxAlign == 0)
            {
                elements.Add(LlvmContext.Array(Llvm.I8, CheckedUInt((ulong)custom.Size - rawEnd, custom.Rejection)));
            }
        }
        LlvmContext.SetBody(layout.LlvmType, [.. elements]);
        if (custom is not null && !MatchesSequentialLayout(layout, custom)) throw custom.Rejection;
        return layout;
    }

    /// <summary>
    /// A union member csharpc can overlay: a primitive, or a struct (as csharpc stores it: the corelib's or the slice's type) with no reference
    /// at any depth (TraceLogging's PropertyValue.Scalar overlays Guid, DateTimeOffset and decimal on the primitives).
    /// </summary>
    private bool UnionMemberHoldsNoReferences(ITypeSymbol type) =>
        Optimizations.HoldsNoReferences(type)
        || type is INamedTypeSymbol { TypeKind: TypeKind.Struct } && !Optimizations.IsReferenceOrContainsReferences(CoreLib.Map(type));

    /// <summary>A struct's declared layout: [StructLayout]/[FieldOffset] in source, the ClassLayout and FieldLayout tables in IL.</summary>
    private sealed record CustomLayout(bool Explicit, int Pack, int Size, Dictionary<IFieldSymbol, int> Offsets, CompileError Rejection);

    private CustomLayout? CustomLayoutOf(INamedTypeSymbol type)
    {
        if (Il.OwnerOf(type) is { } owner)
        {
            var definition = owner.TypeDefinitionOf(type);
            var layout = definition.GetLayout();
            var isExplicit = (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
            var hasFields = InstanceFields(type).Any();
            if (!isExplicit && layout.PackingSize == 0 && (layout.Size == 0 || (layout.Size == 1 && !hasFields))) return null;
            var offsets = new Dictionary<IFieldSymbol, int>(SymbolEqualityComparer.Default);
            if (isExplicit)
                foreach (var f in InstanceFields(type)) offsets[f] = owner.FieldDefinitionOf(f).GetOffset();
            return new CustomLayout(isExplicit, layout.PackingSize, layout.Size, offsets,
                new CompileError("CSLLVM0001", $"not supported by csharpc yet: explicit layout, .pack or .size on '{type}' ({owner.Name}.dll)", type.Locations.FirstOrDefault())
                {
                    IsTypeLoad = IlcMode && type.OriginalDefinition.IsGenericType,
                });
        }
        var attribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute");
        var sourceExplicit = attribute?.ConstructorArguments.FirstOrDefault().Value is 2 /* LayoutKind.Explicit */;
        int Named(string name) => attribute?.NamedArguments.FirstOrDefault(n => n.Key == name).Value.Value is int v ? v : 0;
        var fieldOffsets = new Dictionary<IFieldSymbol, int>(SymbolEqualityComparer.Default);
        foreach (var f in InstanceFields(type))
            if (f.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.FieldOffsetAttribute")
                    ?.ConstructorArguments.FirstOrDefault().Value is int offset)
                fieldOffsets[f] = offset;
        var (pack, size) = (Named("Pack"), Named("Size"));
        if (!sourceExplicit && pack == 0 && size == 0 && fieldOffsets.Count == 0) return null;
        var message = fieldOffsets.Count > 0 && !sourceExplicit
            ? $"[FieldOffset] on '{type.Name}.{fieldOffsets.Keys.First().Name}'"
            : $"[StructLayout] with explicit layout, Pack or Size on '{type.Name}'";
        return new CustomLayout(sourceExplicit, pack, size, fieldOffsets,
            new CompileError("CSLLVM0001", $"not supported by csharpc yet: {message}", type.Locations.FirstOrDefault())
            {
                IsTypeLoad = IlcMode && type.OriginalDefinition.IsGenericType,
            });
    }

    private LLVMTypeRef StructFieldStorage(IFieldSymbol field) =>
        field is { IsFixedSizeBuffer: true, Type: IPointerTypeSymbol bufferPointer }
            ? (field.FixedSize >= 0
                ? LlvmContext.Array(Types.Storage(bufferPointer.PointedAtType), (uint)field.FixedSize)
                : throw CompileError.Unsupported($"invalid fixed-size buffer length ({field.FixedSize}) on '{field.Name}'", field))
            : FieldStorage(field);

    /// <summary>
    /// Layouts of reference-free structs that LLVM struct types can't express — explicit fields that overlap
    /// partially (Roslyn's DiaSymReader VariantStructure: a decimal at 0 over a long at 8), explicit fields
    /// placed at misaligned offsets (Avalonia's ExpressionVariant: a double or vector at offset 4), Pack below
    /// a field's alignment (ImageDebugDirectory, Pack = 1), explicit offsets with a Pack (CodePages'
    /// CodePageIndex) — placed exactly as the CLR places them: the body
    /// is the struct's size in bytes behind an integer that carries its alignment, and every field is read
    /// and written at its byte offset (FunctionCodeGen.FieldAddressOn). Null when the ordinary paths fit
    /// (sequential, unions at offset 0, aligned non-overlapping explicit offsets) or the layout needs
    /// references or an explicit Size smaller than the aligned payload, which stay refused.
    /// </summary>
    private StructLayout? ByteOffsetLayout(INamedTypeSymbol type, CustomLayout custom)
    {
        var fields = InstanceFields(type).ToList();
        if (fields.Count == 0 || fields.Any(f => !f.IsFixedSizeBuffer && Optimizations.IsReferenceOrContainsReferences(f.Type))) return null;
        var target = Types.Target;
        var storage = fields.ToDictionary<IFieldSymbol, IFieldSymbol, LLVMTypeRef>(f => f, StructFieldStorage, SymbolEqualityComparer.Default);
        ulong Align(IFieldSymbol f) => IsNumericsVector(f.Type) ? 8 : target.AlignOf(storage[f]);
        var offsets = new Dictionary<IFieldSymbol, uint>(SymbolEqualityComparer.Default);
        ulong end = 0, align = 1;
        if (custom.Explicit)
        {
            if (!fields.All(custom.Offsets.ContainsKey)) return null;
            var ordered = fields.OrderBy(f => custom.Offsets[f]).ToList();
            bool overlaps = false;
            bool misaligned = false;
            for (int i = 0; i < ordered.Count; i++)
            {
                var off = (ulong)custom.Offsets[ordered[i]];
                if (off % Align(ordered[i]) != 0) misaligned = true;
                if (i > 0 && off < CheckedAdd((ulong)custom.Offsets[ordered[i - 1]], target.SizeOf(storage[ordered[i - 1]]), custom.Rejection)) overlaps = true;
            }
            // Without Pack, aligned disjoint fields take the explicit path; offset-0 unions take the path above unless
            // a smaller field aligns more strictly than the largest field, in which case byte offsets carry max alignment.
            if (custom.Pack == 0 && !overlaps && !misaligned) return null;
            foreach (var f in fields)
            {
                var offset = (ulong)custom.Offsets[f];
                offsets[f] = CheckedUInt(offset, custom.Rejection);
                end = Math.Max(end, CheckedAdd(offset, target.SizeOf(storage[f]), custom.Rejection));
                align = Math.Max(align, custom.Pack == 0 ? Align(f) : Math.Min(Align(f), (ulong)custom.Pack));
            }
            if (custom.Size > 0 && (ulong)custom.Size >= end && (ulong)custom.Size < CheckedAlignUp(end, align, custom.Rejection))
                return null; // .NET honors explicit Size between raw end and aligned end; keep diagnostic rather than rounding up.
        }
        else
        {
            // Sequential with Pack: each field at the next multiple of min(its alignment, Pack) (ECMA-335 II.10.7); without one, its alignment.
            var vectors = custom.Pack == 0 && fields.Any(f => IsNumericsVector(f.Type));
            if (!vectors && (custom.Pack == 0 || fields.All(f => target.AlignOf(storage[f]) <= (ulong)custom.Pack))) return null;
            foreach (var f in fields)
            {
                var fieldAlign = custom.Pack == 0 ? Align(f) : Math.Min(Align(f), (ulong)custom.Pack);
                end = CheckedAlignUp(end, fieldAlign, custom.Rejection);
                offsets[f] = CheckedUInt(end, custom.Rejection);
                end = CheckedAdd(end, target.SizeOf(storage[f]), custom.Rejection);
                align = Math.Max(align, fieldAlign);
            }
        }
        var size = Math.Max(CheckedAlignUp(end, align, custom.Rejection), (ulong)custom.Size);
        if (custom.Size > 0 && (ulong)custom.Size > end && (ulong)custom.Size < CheckedAlignUp(end, align, custom.Rejection)) return null;
        if (size % align != 0 || align is 0 or > 16) return null;
        var carrier = Llvm.IntTypeOf((int)(align * 8));
        var layout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)), ByteOffset = offsets };
        foreach (var (f, offset) in offsets.ToList()) offsets[f.OriginalDefinition] = offset;
        RecordStruct(type, layout);
        LlvmContext.SetBody(layout.LlvmType, size == align ? [carrier] : [carrier, LlvmContext.Array(Llvm.I8, CheckedUInt(size - align, custom.Rejection))]);
        if (target.SizeOf(layout.LlvmType) != size || target.AlignOf(layout.LlvmType) != align) throw custom.Rejection;
        return layout;
    }

    /// <summary>[StructLayout(LayoutKind.Auto)] in source, or an IL struct declared without sequential or explicit layout.</summary>
    private bool IsAutoLayout(INamedTypeSymbol type)
    {
        if (Il.OwnerOf(type) is { } owner)
            return (owner.TypeDefinitionOf(type).Attributes & TypeAttributes.LayoutMask) == TypeAttributes.AutoLayout;
        return type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute"
            && a.ConstructorArguments.FirstOrDefault().Value is 3 /* LayoutKind.Auto */);
    }

    /// <summary>
    /// The runtime's automatic layout of a struct (CoreCLR's and NativeAOT's alike, measured with NativeAOT on x64 and arm64 over 700 random
    /// structs, #603): references first in declaration order, then the primitives (enums, pointers, bool and char included) by size, largest
    /// first and in declaration order within a size, then the other value types in declaration order. Pack is ignored. Alignments are
    /// TypeMapper.AutomaticLayoutSlot's: in a struct holding a reference, a nested struct is aligned to at most 8 and Int128 aligns the struct
    /// to 8 only. The LLVM struct holds the fields in that order with explicit padding, so its layout is the runtime's; where LLVM would
    /// still place a field elsewhere, an explicit diagnostic rather than a different layout.
    /// </summary>
    private StructLayout? AutomaticLayout(INamedTypeSymbol type)
    {
        var fields = InstanceFields(type).ToList();
        // A ref struct's byref fields aren't references in the sense of the rule; their layout stays the declared one.
        if (fields.Count == 0 || type.IsRefLikeType) return null;
        var target = Types.Target;
        var holdsReferences = Optimizations.IsReferenceOrContainsReferences(type);
        var pointer = holdsReferences ? TypeMapper.NestedAlignLimit : ulong.MaxValue;
        int Class(IFieldSymbol f) => f.IsFixedSizeBuffer ? 2 : TypeMapper.AutomaticLayoutClass(f.Type);
        ulong PrimitiveSize(IFieldSymbol f) => target.SizeOf(FieldStorage(f));
        var ordered = fields.Where(f => Class(f) == 0)
            .Concat(fields.Where(f => Class(f) == 1).OrderByDescending(PrimitiveSize)) // OrderBy is stable: declaration order within a size
            .Concat(fields.Where(f => Class(f) == 2)).ToList();
        var layout = new StructLayout { Type = type, LlvmType = Llvm.NamedStruct("struct." + Mangler.MetadataName(type)) };
        RecordStruct(type, layout); // register first: field types may mention other structs
        // The runtime's offsets; the LLVM struct gets byte padding wherever its own placement would fall short of them.
        ulong end = 0, align = 1;
        List<LLVMTypeRef> elements = [];
        var offsets = new List<(int Element, ulong Offset)>();
        foreach (var f in ordered)
        {
            LLVMTypeRef slot;
            ulong place, fieldAlign;
            if (f.IsFixedSizeBuffer)
            {
                slot = StructFieldStorage(f);
                place = fieldAlign = Math.Min(target.AlignOf(slot), pointer);
            }
            else
                (slot, place, fieldAlign) = AutomaticLayoutSlot(f, Class(f), holdsReferences);
            var start = (end + place - 1) / place * place;
            if (start > end) elements.Add(LlvmContext.Array(Llvm.I8, (uint)(start - end)));
            layout.FieldIndex[f] = (uint)elements.Count;
            layout.FieldIndex[f.OriginalDefinition] = (uint)elements.Count;
            offsets.Add((elements.Count, start));
            elements.Add(slot);
            end = start + target.SizeOf(slot);
            align = Math.Max(align, fieldAlign);
        }
        var size = Types.AutomaticSize(end, align);
        if (size > end) elements.Add(LlvmContext.Array(Llvm.I8, (uint)(size - end)));
        LlvmContext.SetBody(layout.LlvmType, [.. elements]);
        if (target.SizeOf(layout.LlvmType) != size
            || offsets.Any(o => target.OffsetOf(layout.LlvmType, (uint)o.Element) != o.Offset))
            throw CompileError.Unsupported($"the automatic layout of struct '{type}' (a nested struct that LLVM aligns more strictly than the runtime does)", type);
        return layout;
    }

    // TypeMapper.AutomaticLayoutSlot, with an unsupported field type reported at the field, as FieldStorage does.
    private (LLVMTypeRef Slot, ulong Place, ulong Align) AutomaticLayoutSlot(IFieldSymbol field, int fieldClass, bool holdsReferences)
    {
        _ = FieldStorage(field);
        return Types.AutomaticLayoutSlot(field.Type, fieldClass, holdsReferences);
    }

    private static bool IsNumericsVector(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "Vector", Arity: 1, ContainingType: null } v && FunctionCodeGen.InNumericsNamespace(v);

    private static IEnumerable<IFieldSymbol> InstanceFields(INamedTypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst);

    /// <summary>
    /// True when the declared layout is the sequential one csharpc built: every explicit offset is the
    /// field's offset, Pack doesn't lower any field's alignment, and Size is absent or the struct's size.
    /// </summary>
    private bool MatchesSequentialLayout(StructLayout layout, CustomLayout custom)
    {
        var target = Types.Target;
        if (custom.Explicit && custom.Offsets.Count != layout.FieldIndex.Keys.Count(f => SymbolEqualityComparer.Default.Equals(f, f.OriginalDefinition)))
            return false;
        uint maxAlign = 1;
        for (uint i = 0; i < Native.LLVMCountStructElementTypes(layout.LlvmType); i++)
            maxAlign = Math.Max(maxAlign, target.AlignOf(Native.LLVMStructGetTypeAtIndex(layout.LlvmType, i)));
        if (custom.Pack != 0 && custom.Pack < maxAlign) return false;
        if (custom.Size != 0)
        {
            var actualSize = target.SizeOf(layout.LlvmType);
            if (custom.Explicit)
            {
                if ((ulong)custom.Size != actualSize) return false;
            }
            else if ((ulong)custom.Size != actualSize)
            {
                var count = Native.LLVMCountStructElementTypes(layout.LlvmType);
                var lastIdx = count - 1;
                var rawEnd = target.OffsetOf(layout.LlvmType, lastIdx) + target.SizeOf(Native.LLVMStructGetTypeAtIndex(layout.LlvmType, lastIdx));
                if ((ulong)custom.Size > rawEnd) return false;
            }
        }
        foreach (var (field, offset) in custom.Offsets)
            if (offset < 0 || !layout.FieldIndex.TryGetValue(field.OriginalDefinition, out var index) || target.OffsetOf(layout.LlvmType, index) != (ulong)offset)
                return false;
        return true;
    }

    /// <summary>The CLR name of a ValueTuple: more than seven elements nest the rest in the eighth type argument.</summary>
    private string TupleClrName(IReadOnlyList<ITypeSymbol> elements) =>
        elements.Count <= 7
            ? "System.ValueTuple`" + elements.Count + "[" + string.Join(",", elements.Select(ClrName)) + "]"
            : "System.ValueTuple`8[" + string.Join(",", elements.Take(7).Select(ClrName)) + "," + TupleClrName([.. elements.Skip(7)]) + "]";

    /// <summary>
    /// csc reaches Item8 and up as `ldflda Rest; ldfld ItemN`. The elements are stored flat, Rest's at Rest's offset plus their own
    /// (TypeMapper.TupleLayout), so the address of Rest is that of the rest element its layout puts first, at offset 0.
    /// </summary>
    private (LLVMTypeRef Type, uint Index) RestOf(INamedTypeSymbol tuple, ITypeSymbol restType, IFieldSymbol field)
    {
        var outer = Types.TupleLayout(tuple);
        var rest = restType is INamedTypeSymbol { IsTupleType: true } r ? Types.TupleLayout(r) : Types.TupleLayout([((INamedTypeSymbol)restType).TypeArguments[0]]);
        for (var e = 0; e < rest.Slots.Length; e++)
            if (rest.Offsets[(int)rest.Slots[e]] == 0) return (outer.Type, outer.Slots[7 + e]);
        throw CompileError.Unsupported($"the Rest of tuple '{tuple}'", field);
    }

    /// <summary>LLVM struct type + element index of an instance field of a struct or tuple.</summary>
    public (LLVMTypeRef Type, uint Index) ValueTypeField(IFieldSymbol field)
    {
        var owner = field.ContainingType;
        // csc names the tuple through its metadata type: System.ValueTuple<T1..T7, TRest> (Rest), and ValueTuple<T1> for a
        // one-element Rest. The flat tuple of all the elements is what csharpc stores.
        if (!owner.IsTupleType && TypeMapper.IsSystemStruct(owner, "ValueTuple`1") && field.Name == "Item1")
            return (Types.Value(owner), 0);
        if (!owner.IsTupleType && TypeMapper.IsSystemStruct(owner, "ValueTuple`8") && field.Name == "Rest")
        {
            var flat = new List<ITypeSymbol>(owner.TypeArguments.Take(7));
            flat.AddRange(owner.TypeArguments[7] is INamedTypeSymbol { IsTupleType: true } restTuple ? restTuple.TupleElements.Select(e => e.Type) : [owner.TypeArguments[7]]);
            var tuple = Compilation.CreateTupleTypeSymbol([.. flat]);
            return RestOf(tuple, owner.TypeArguments[7], field);
        }
        if (owner.IsTupleType && (field.CorrespondingTupleField ?? field).Name == "Rest" && owner.TupleElements.Length > 7)
            return RestOf(owner, field.Type, field);
        if (owner.IsTupleType)
        {
            // Named elements (`t.x`) alias the underlying ItemN field.
            var name = (field.CorrespondingTupleField ?? field).Name;
            if (!name.StartsWith("Item", StringComparison.Ordinal) || !uint.TryParse(name.AsSpan(4), out var n) || n == 0 || n > owner.TupleElements.Length)
                throw CompileError.Unsupported($"tuple field '{field.Name}'" + (name == "Rest" ? " (csharpc flattens tuples of more than seven elements)" : ""), field);
            return (Types.Value(owner), Types.TupleLayout(owner).Slots[n - 1]);
        }
        var layout = GetStructLayout(owner);
        return layout.FieldIndex.TryGetValue(field.OriginalDefinition, out var index)
            ? (layout.LlvmType, index)
            : throw CompileError.Unsupported($"field '{field.Name}' of struct '{owner.Name}' (its layout could not be built)", field);
    }

    /// <summary>
    /// Method table for boxed instances of a struct: { object MT, name, 8 + size, 0, [ToString, Equals, GetHashCode] }.
    /// Overrides take `this` as a pointer to the struct, so the vtable points at unboxing thunks.
    /// </summary>
    public LLVMValueRef StructMethodTable(INamedTypeSymbol type)
    {
        if (IsCanonDependent(type)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        var layout = GetStructLayout(type);
        if (!layout.MethodTable.IsNull) return MarkRuntimeHandle(layout.MethodTable);

        // ValueTask and CancellationToken are one pointer (their task, their source), not the reference assembly's fields: the size
        // their boxes are allocated with (FunctionCodeGen.Box), which MemberwiseClone copies.
        var size = 8 + Types.Target.SizeOf(IsPointerLibraryStruct(layout.Type) ? Types.Storage(layout.Type) : layout.LlvmType);
        // Same header as class method tables (TypeMapper.MethodTableHeader): base, name, size, flags,
        // interface map, interface count, reserved — then the vtable.
        var mtType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32,
            LlvmContext.Array(Llvm.Ptr, ClassLayout.ObjectSlotCount));
        var global = Module.AddGlobal(Mangler.TypeSymbol(layout.Type, "MT"), mtType, constant: true, linkage: LLVMLinkage.Internal);
        layout.MethodTable = global;
        _pendingKnownStructMts.Enqueue((global, layout.Type));
        MarkRuntimeHandle(global);

        var table = new PendingStructTable
        {
            Layout = layout,
            Global = global,
            Size = size,
        };
        HashSet<INamedTypeSymbol> seenIfaces = new(SymbolEqualityComparer.Default);
        foreach (var itf in layout.Type.AllInterfaces)
        {
            var canonical = (INamedTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(itf, Compilation));
            if (!seenIfaces.Add(canonical)) continue;
            // Register each interface's MT before EmitTypeMetadata so Type.GetInterfaces() finds its TypeInfo.
            MapInterfaceMethodTable(itf);
            table.Interfaces.Add((itf, InterfaceSlots(itf)));
        }
        AddPendingStructTable(table);
        return global;
    }

    private LLVMValueRef[] EmitStructObjectSlots(StructLayout layout)
    {
        if (layout.ObjectSlots is { } cached) return cached;
        // ToString, Equals, GetHashCode: the struct's overrides (through unboxing thunks), else the defaults. A ref struct is never
        // boxed (typeof and reflection only name it), and the field-wise defaults can't compare its span fields: the object's.
        var refLike = layout.Type.IsRefLikeType;
        return layout.ObjectSlots =
        [
            StructOverride(layout.Type, "ToString") is { } toString ? UnboxingThunk(toString) : Runtime("csrt_object_to_string_default", Llvm.Ptr, Llvm.Ptr).Fn,
            StructOverride(layout.Type, "Equals") is { } equals ? UnboxingThunk(equals)
                : refLike ? Runtime("csrt_object_equals_default", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn : BoxedDefaultEquals(layout),
            StructOverride(layout.Type, "GetHashCode") is { } hash ? UnboxingThunk(hash)
                : refLike ? Runtime("csrt_object_get_hash_code_default", Llvm.I32, Llvm.Ptr).Fn : BoxedDefaultHash(layout),
        ];
    }

    private readonly Dictionary<(INamedTypeSymbol Type, IMethodSymbol Member), LLVMValueRef> _structInterfaceSlotCache = new(new StructInterfaceSlotComparer());

    private sealed class StructInterfaceSlotComparer : IEqualityComparer<(INamedTypeSymbol Type, IMethodSymbol Member)>
    {
        public bool Equals((INamedTypeSymbol Type, IMethodSymbol Member) x, (INamedTypeSymbol Type, IMethodSymbol Member) y) =>
            (ReferenceEquals(x.Type, y.Type) || SymbolEqualityComparer.Default.Equals(x.Type, y.Type))
            && (ReferenceEquals(x.Member, y.Member) || SymbolEqualityComparer.Default.Equals(x.Member, y.Member));
        public int GetHashCode((INamedTypeSymbol Type, IMethodSymbol Member) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Type), SymbolEqualityComparer.Default.GetHashCode(obj.Member));
    }

    private LLVMValueRef StructInterfaceSlotFunction(INamedTypeSymbol type, IMethodSymbol member)
    {
        var key = (type, member);
        if (_structInterfaceSlotCache.TryGetValue(key, out var cached)) return cached;
        var impl = type.FindImplementationForInterfaceMember(member) as IMethodSymbol;
        LLVMValueRef fn;
        if (impl is null)
        {
            // Unoverridden default interface method: takes the boxed object directly (no unboxing thunk).
            fn = !member.IsAbstract && IsUserMethod(member) ? SlotFunction(member) : LlvmContext.Null(Llvm.Ptr);
        }
        else if (impl.IsAbstract)
        {
            fn = LlvmContext.Null(Llvm.Ptr);
        }
        else if (impl.ContainingType.TypeKind == TypeKind.Interface)
        {
            // Interface DIM (including re-implementations on a derived interface): takes the boxed object directly.
            fn = IsUserMethod(impl) ? SlotFunction(impl) : LlvmContext.Null(Llvm.Ptr);
        }
        else if (impl.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType)
        {
            // Interface slot satisfied by an inherited System.Object / System.ValueType virtual method
            // (e.g. `interface I { string ToString(); }`): reuse the struct's boxed virtual object slot.
            var objectSlots = EmitStructObjectSlots(GetStructLayout(type));
            fn = (impl.Name, impl.Parameters.Length) switch
            {
                ("ToString", 0) => objectSlots[ClassLayout.ToStringSlot],
                ("Equals", 1) => objectSlots[ClassLayout.EqualsSlot],
                ("GetHashCode", 0) => objectSlots[ClassLayout.GetHashCodeSlot],
                _ => LlvmContext.Null(Llvm.Ptr),
            };
        }
        else if (IsUserMethod(impl) || (IsPointerLibraryStruct(type) && !SymbolEqualityComparer.Default.Equals(CoreLib.Map(impl), impl)))
        {
            fn = UnboxingThunk(impl, slot: true);
        }
        else
        {
            fn = LlvmContext.Null(Llvm.Ptr);
        }
        return _structInterfaceSlotCache[key] = fn;
    }

    /// <summary>
    /// ValueTask and CancellationToken: library structs csharpc represents as one pointer (the task, the source; null for default), whose
    /// members are mapped one by one rather than shadowed. Their boxes get a struct table like a user struct's (#96).
    /// </summary>
    internal static bool IsPointerLibraryStruct(INamedTypeSymbol type) =>
        type is { TypeKind: TypeKind.Struct, Arity: 0, ContainingType: null }
        && (type.Name, type.ContainingNamespace?.ToDisplayString()) is ("ValueTask", "System.Threading.Tasks") or ("CancellationToken", "System.Threading");

    private readonly Dictionary<nint, LLVMValueRef> _unboxingThunks = [];

    /// <summary>thunk(box, args...) => method(box + 8, args...); one per method (vtable and interface slots, delegates share it).</summary>
    /// <param name="method">The struct's method the thunk calls on the boxed value.</param>
    /// <param name="slot">
    /// The thunk fills a slot of the boxed struct's method table or interface map: that doesn't make the method reachable by itself
    /// (a virtual call site does, ModuleCodeGen.SlotFunction). Used for the interface maps: the table of a struct built while lowering a corelib method
    /// (Assembly.GetTypes' list of every type of an IL assembly) would root every method of every struct of the library, and with them
    /// the failures of library code the program never runs.
    /// </param>
    internal LLVMValueRef UnboxingThunk(IMethodSymbol method, bool slot = false)
    {
        if (IsCanonDependentMethod(method))
            throw new CompileError("CSLLVM0004", $"internal error: unboxing thunk requested for canonical method '{method}'", null);
        var outerSlot = _slotReference;
        if (slot) _slotReference = true;
        LoweredFunction target;
        try { target = GetFunction(method); }
        finally { _slotReference = outerSlot; }
        if (_unboxingThunks.TryGetValue(target.Fn.Handle, out var existing)) return existing;
        var mapped = CoreLib.Map(method);
        var byValueShadow = mapped is not null && CoreLib.IsInstanceShadow(mapped) && mapped.Parameters[0].RefKind == RefKind.None;
        var thunkType = byValueShadow
            ? Llvm.FunctionType(method.ReturnsVoid ? Llvm.Void : Types.Value(method.ReturnType),
                [Llvm.Ptr, .. method.Parameters.Select(p => p.RefKind == RefKind.None ? Types.Value(p.Type) : Llvm.Ptr)])
            : target.Type;
        var fn = Module.AddFunction(Mangler.Method(method) + "$unbox", thunkType);
        _unboxingThunks[target.Fn.Handle] = fn;
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var args = new LLVMValueRef[method.Parameters.Length + 1];
        args[0] = b.InBoundsGep(Llvm.I8, fn.Param(0), [Llvm.ConstInt(Llvm.I64, 8)], "payload");
        // A corelib [ShadowInstance] static standing for the method takes the receiver by value (a library struct's override with no shadow
        // of its own, ValueTask/CancellationToken's Equals and GetHashCode, #96): the value in the box, not its address.
        if (byValueShadow)
            args[0] = b.Load(Types.Storage(mapped!.Parameters[0].Type), args[0]);
        for (var i = 1; i < args.Length; i++) args[i] = fn.Param((uint)i);
        var result = b.Call(target.Type, target.Fn, args);
        if (method.ReturnsVoid) b.RetVoid(); else b.Ret(result);
        return fn;
    }
}

public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _memoryMethodTables = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Method table for boxed Memory&lt;T&gt; / ReadOnlyMemory&lt;T&gt; ({ data pointer, length } after the header):
    /// generic code boxes them (non-generic IEqualityComparer / IEnumerator.Current paths of Roslyn's
    /// segmented collections keyed by ReadOnlyMemory&lt;char&gt;). Equals accepts the other memory type of the
    /// same T, as .NET's Equals(object) does. Like boxed tuples, no interface map.
    /// </summary>
    private LLVMValueRef EmitBoxValueMethodTable(
        string globalName, string thunkPrefix, INamedTypeSymbol symbol, LLVMValueRef nameField, uint flags,
        Action<LLVMValueRef> register, Action<LLVMValueRef, LoweredFunction, LoweredFunction, LoweredFunction> emitThunks)
    {
        var mtType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32, LlvmContext.Array(Llvm.Ptr, ClassLayout.ObjectSlotCount));
        var global = Module.AddGlobal(globalName, mtType, constant: true, linkage: LLVMLinkage.Internal);
        register(global);
        RegisterTypeMethodTable(global, symbol);
        LoweredFunction Make(string suffix, LLVMTypeRef ret, params LLVMTypeRef[] ps)
        {
            var type = Llvm.FunctionType(ret, ps);
            var fn = Module.AddFunction($"{thunkPrefix}_{suffix}", type);
            Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
            return new LoweredFunction(fn, type);
        }
        var toString = Make("ToString", Llvm.Ptr, Llvm.Ptr);
        var equals = Make("Equals", Llvm.I1, Llvm.Ptr, Llvm.Ptr);
        var hash = Make("GetHashCode", Llvm.I32, Llvm.Ptr);
        var size = 8 + Types.Target.SizeOf(Types.Value(symbol));
        Native.LLVMSetInitializer(global, Llvm.ConstStruct(ExternalGlobal("csrt_Object_MT"), nameField,
            Llvm.ConstInt(Llvm.I32, (long)size), Llvm.ConstUInt(Llvm.I32, flags), LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0),
            LlvmContext.ConstArray(Llvm.Ptr, toString.Fn, equals.Fn, hash.Fn)));
        emitThunks(global, toString, equals, hash);
        return global;
    }

    public LLVMValueRef MemoryMethodTable(INamedTypeSymbol memory)
    {
        if (IsCanonDependent(memory)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        if (_memoryMethodTables.TryGetValue(memory, out var existing)) return MarkRuntimeHandle(existing);
        var index = _memoryMethodTables.Count;
        var (memMtName, memMtNameFlag) = MtNameField(ClrName(memory));
        var counterpart = Compilation.GetTypeByMetadataName(memory.MetadataName == "Memory`1" ? "System.ReadOnlyMemory`1" : "System.Memory`1")!
            .Construct(memory.TypeArguments[0]);
        // Register in _memoryMethodTables before recursing into counterpart so mutually referenced Memory/ReadOnlyMemory terminate.
        return EmitBoxValueMethodTable(
            $"__memory{index}_MT", $"__memory{index}", memory, memMtName, 64u /* CSRT_MT_VALUE_TYPE */ | memMtNameFlag,
            global => _memoryMethodTables[memory] = global,
            (global, toString, equals, hash) =>
            {
                var counterpartMt = MemoryMethodTable(counterpart);
                new FunctionCodeGen(this, null, toString).EmitMemoryBoxToString(memory);
                new FunctionCodeGen(this, null, equals).EmitMemoryBoxEquals(memory, global, counterpartMt);
                new FunctionCodeGen(this, null, hash).EmitMemoryBoxHash(memory);
            });
    }

    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _tupleMethodTables = new(SymbolEqualityComparer.Default);

    /// <summary>Method table for boxed tuples: { header, [ToString, Equals, GetHashCode] } with element-wise thunks.</summary>
    public LLVMValueRef TupleMethodTable(INamedTypeSymbol tuple, FunctionCodeGen _)
    {
        if (IsCanonDependent(tuple)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        tuple = (INamedTypeSymbol)TypeSubstitution.EraseTupleNames(tuple, Compilation);
        if (_tupleMethodTables.TryGetValue(tuple, out var existing)) return MarkRuntimeHandle(existing);
        var index = _tupleMethodTables.Count;
        var tupleValueType = Types.Value(tuple);
        var name = TupleClrName(tuple.TupleElements.Select(e => e.Type).ToList());
        var (tupleMtName, tupleMtNameFlag) = MtNameField(name);
        var tupleNoRefsFlag = TypeHasNoReferences(tuple) && !LlvmTypeContainsPointer(tupleValueType) ? 8u /* CSRT_MT_NO_REFERENCES */ : 0u;
        return EmitBoxValueMethodTable(
            $"__tuple{index}_MT", $"__tuple{index}", tuple, tupleMtName, 64u /* CSRT_MT_VALUE_TYPE */ | tupleNoRefsFlag | tupleMtNameFlag,
            global => _tupleMethodTables[tuple] = global,
            (global, toString, equals, hash) =>
            {
                new FunctionCodeGen(this, null, toString).EmitTupleBoxToString(tuple);
                new FunctionCodeGen(this, null, equals).EmitTupleBoxEquals(tuple, global);
                new FunctionCodeGen(this, null, hash).EmitTupleBoxHash(tuple);
            });
    }

    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _simdMethodTables = new(SymbolEqualityComparer.Default);

    /// <summary>Method table for boxed SIMD vectors (Vector128/256/512, Vector, arm64 Vector64).</summary>
    public LLVMValueRef SimdMethodTable(INamedTypeSymbol vector)
    {
        if (IsCanonDependent(vector)) return CanonMethodTable;
        if (_simdMethodTables.TryGetValue(vector, out var existing)) return MarkRuntimeHandle(existing);
        var index = _simdMethodTables.Count;
        var (simdMtName, simdMtNameFlag) = MtNameField(ClrName(vector));
        return EmitBoxValueMethodTable(
            $"__simd{index}_MT", $"__simd{index}", vector, simdMtName, 8u | 64u /* CSRT_MT_NO_REFERENCES | CSRT_MT_VALUE_TYPE */ | simdMtNameFlag,
            global => _simdMethodTables[vector] = global,
            (global, toString, equals, hash) =>
            {
                new FunctionCodeGen(this, null, toString).EmitSimdBoxToString(vector);
                new FunctionCodeGen(this, null, equals).EmitSimdBoxEquals(vector, global);
                new FunctionCodeGen(this, null, hash).EmitSimdBoxHash(vector);
            });
    }

    private readonly Dictionary<bool, LLVMValueRef> _indexRangeMethodTables = [];

    /// <summary>
    /// Method table for boxed System.Index (<c>isRange: false</c>) and System.Range: ToString, Equals and GetHashCode over the payload at
    /// offset 8, so Dictionary&lt;Range, V&gt;, HashSet&lt;Index&gt; and <c>object o = ^1</c> behave like any other boxed value type.
    /// </summary>
    public LLVMValueRef IndexRangeMethodTable(bool isRange)
    {
        if (_indexRangeMethodTables.TryGetValue(isRange, out var existing)) return MarkRuntimeHandle(existing);
        var name = isRange ? "Range" : "Index";
        var symbol = Compilation.GetTypeByMetadataName("System." + name)!;
        return EmitBoxValueMethodTable(
            $"__{name}_MT", $"__{name}", symbol, CString("System." + name), 8u | 64u /* CSRT_MT_NO_REFERENCES | CSRT_MT_VALUE_TYPE */,
            global => _indexRangeMethodTables[isRange] = global,
            (global, toString, equals, hash) =>
            {
                new FunctionCodeGen(this, null, toString).EmitIndexRangeBoxToString(symbol);
                new FunctionCodeGen(this, null, equals).EmitIndexRangeBoxEquals(symbol, global);
                new FunctionCodeGen(this, null, hash).EmitIndexRangeBoxHash(symbol);
            });
    }
}
