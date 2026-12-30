using System.Runtime.CompilerServices;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Shared unmanaged struct/class layout computation (used by Marshal.* APIs, P/Invoke, and AsAny)
/// plus the lazily emitted runtime marshal metadata table (<see cref="RuntimeMarshalHead"/>) for types whose
/// runtime <see cref="Type"/> or non-sealed instance reaches Marshal APIs or [MarshalAs(UnmanagedType.AsAny)].
/// </summary>
public sealed partial class ModuleCodeGen
{
    internal enum NativeKind { Raw, Bool, Char, String, Delegate, ByValTStr, ByValArray, Struct, Opaque }

    internal sealed record NativeField(
        IFieldSymbol Field,
        int Offset,
        int Size,
        NativeKind Kind,
        NativeLayout? Nested,
        int BoolSize = 4,
        int StringEncoding = 0,
        int ArraySizeConst = 0,
        NativeLayout? ElementLayout = null,
        int StringSlotBase = 0);

    internal sealed class NativeLayout(ITypeSymbol type, NativeKind kind)
    {
        public ITypeSymbol Type { get; } = type;
        public NativeKind Kind { get; } = kind;
        public int Size { get; set; }
        public int Align { get; set; } = 1;
        public int BoolSize { get; set; } = 4;
        public int StringEncoding { get; set; }
        public int ArraySizeConst { get; set; }
        public NativeLayout? ElementLayout { get; set; }
        public List<NativeField> Fields { get; } = [];
        public bool IsClass { get; set; }
        /// <summary>A fixed-size buffer anywhere in the layout: sizes and offsets are known, element conversion is not modelled.</summary>
        public bool HasFixedBuffer { get; set; }
        public int StringSlotCount { get; set; }
    }

    /// <summary>What the marshaller would refuse (an ArgumentException at run time) versus what csharpc can't do yet.</summary>
    internal sealed class NativeLayoutException(bool notMarshalable, string message, string? paramName = null) : Exception(message)
    {
        public bool NotMarshalable { get; } = notMarshalable;
        public string? ParamName { get; } = paramName;
    }

    internal sealed record StructMarshalFns(
        NativeLayout Layout,
        LLVMValueRef ToNative,
        LLVMValueRef FromNative,
        LLVMValueRef Destroy,
        LLVMValueRef Alloc);

    private readonly Dictionary<INamedTypeSymbol, StructMarshalFns> _structMarshalFns = new(SymbolEqualityComparer.Default);
    private readonly List<(LLVMValueRef Mt, int Size, int Flags, int StringSlots, LLVMValueRef ToNative, LLVMValueRef FromNative, LLVMValueRef Destroy, LLVMValueRef Alloc)> _runtimeMarshalNodes = [];
    private readonly HashSet<nint> _runtimeMarshalSeenMts = [];
    private readonly List<ITypeSymbol> _runtimeMarshalRequested = [];
    private readonly List<ITypeSymbol> _rtMarshalRetry = [];
    private readonly HashSet<ITypeSymbol> _rtMarshalRetrySet = new(SymbolEqualityComparer.Default);
    private int _rtMarshalReqScanned, _rtMarshalTypeMtScanned, _rtMarshalStructCount, _rtMarshalLayoutCount;
    private readonly List<INamedTypeSymbol> _rtMarshalAddedStructs = [];
    private readonly List<INamedTypeSymbol> _rtMarshalAddedLayouts = [];
    private LLVMValueRef _runtimeMarshalHead;
    private bool _usesRuntimeMarshalRegistry;
    private bool _addedBuiltinRuntimeMarshalTypes;

    private void RecordStruct(INamedTypeSymbol type, StructLayout layout)
    {
        _structs[type] = layout;
        _rtMarshalAddedStructs.Add(type);
    }

    private void RecordLayout(INamedTypeSymbol type, ClassLayout layout)
    {
        _layouts[type] = layout;
        _rtMarshalAddedLayouts.Add(type);
    }

    internal static bool IsOpenMarshalGeneric(INamedTypeSymbol type)
    {
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            if (cur.IsUnboundGenericType || cur.TypeArguments.Any(a => a.TypeKind is TypeKind.TypeParameter or TypeKind.Error))
                return true;
        return false;
    }

    internal static bool IsHandleRef(ITypeSymbol type) =>
        type is INamedTypeSymbol
        {
            Name: "HandleRef",
            ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        } or INamedTypeSymbol { Name: "HandleRefImpl", ContainingNamespace: { Name: "CsharpcCoreLib", ContainingNamespace.IsGlobalNamespace: true } };

    internal void NoteRuntimeMarshalType(ITypeSymbol type)
    {
        type = CoreLib.Map(type);
        if (type is INamedTypeSymbol named && (IsOpenMarshalGeneric(named) || IsCanonDependent(named))) return;
        if (!IsCanonDependent(type)) _runtimeMarshalRequested.Add(type);
    }

    internal LLVMValueRef RuntimeMarshalHead()
    {
        _usesRuntimeMarshalRegistry = true;
        if (_runtimeMarshalHead.IsNull)
            _runtimeMarshalHead = Module.AddGlobal("csharpc.marshal_runtime.head", Llvm.Ptr, LlvmContext.Null(Llvm.Ptr), linkage: LLVMLinkage.Internal);
        return _runtimeMarshalHead;
    }

    /// <summary>The unmanaged layout of a type given to Marshal.SizeOf, P/Invoke structs, and AsAny.</summary>
    internal NativeLayout NativeLayoutOfType(ITypeSymbol type, bool sizeOf)
    {
        type = CoreLib.Map(type);
        var name = ClrName(type);
        var notMarshalable = new NativeLayoutException(true, $"Type '{name}' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.");
        if ((sizeOf && type.TypeKind == TypeKind.Enum) || type is IArrayTypeSymbol or IPointerTypeSymbol or IFunctionPointerTypeSymbol or ITypeParameterSymbol
            || type.SpecialType is SpecialType.System_String or SpecialType.System_Object or SpecialType.System_Void
            || type.TypeKind is TypeKind.Interface or TypeKind.Delegate || IsHandleRef(type))
            throw notMarshalable;
        var scalar = NativeScalarLayout(type, null, null, charSet: 2 /* Ansi: the default */, notMarshalable);
        if (scalar is not null) return scalar;
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } structure)
            throw notMarshalable;
        if (IsOpenMarshalGeneric(structure)) throw notMarshalable;
        if (!IsUserType(structure)) throw new NativeLayoutException(false, $"Marshal layout of library type '{name}'");
        var layout = BuildNativeLayout(structure, notMarshalable);
        if (!sizeOf && layout.HasFixedBuffer) throw new NativeLayoutException(false, $"marshalling the contents of a fixed-size buffer in '{name}'");
        return layout;
    }

    private NativeLayout? NativeScalarLayout(ITypeSymbol type, IFieldSymbol? field, MarshalSpec? spec, int charSet, NativeLayoutException notMarshalable)
    {
        type = CoreLib.Map(type);
        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol { EnumUnderlyingType: { } underlying }) type = underlying;
        NativeLayout Scalar(NativeKind kind, int size, int align = 0) => new(type, kind) { Size = size, Align = align == 0 ? size : align };
        int? unmanaged = spec?.UnmanagedType;
        var ptrBytes = (int)Types.PointerSize;
        switch (type.SpecialType)
        {
            case SpecialType.System_Byte or SpecialType.System_SByte: return Scalar(NativeKind.Raw, 1);
            case SpecialType.System_Int16 or SpecialType.System_UInt16: return Scalar(NativeKind.Raw, 2);
            case SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single: return Scalar(NativeKind.Raw, 4);
            case SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double: return Scalar(NativeKind.Raw, 8);
            case SpecialType.System_IntPtr or SpecialType.System_UIntPtr: return Scalar(NativeKind.Raw, ptrBytes);
            case SpecialType.System_Boolean:
            {
                // UnmanagedType: Bool 2 and I4/U4 (7, 8) are BOOL; I1/U1 (3, 4) one byte. VariantBool (0x25) is 2 bytes on Windows, refused elsewhere.
                var size = unmanaged switch
                {
                    null or 2 or 7 or 8 => 4,
                    3 or 4 => 1,
                    0x25 => Types.Target.IsWindows ? 2 : throw notMarshalable,
                    _ => throw new NativeLayoutException(false, $"[MarshalAs] on bool field '{field?.Name}'"),
                };
                return new NativeLayout(type, NativeKind.Bool) { Size = size, Align = size, BoolSize = size };
            }
            case SpecialType.System_Char:
            {
                // CharSet: None 1 and Ansi 2 marshal one byte, Unicode 3 two; Auto 4 is Unicode on Windows, Ansi elsewhere.
                var autoUnicode = charSet == 4 && Types.Target.IsWindows;
                var unicode = unmanaged switch
                {
                    5 or 6 => true,
                    3 or 4 => false,
                    null => charSet == 3 || autoUnicode,
                    _ => throw new NativeLayoutException(false, $"[MarshalAs] on char field '{field?.Name}'"),
                };
                return unicode ? Scalar(NativeKind.Raw, 2) : Scalar(NativeKind.Char, 1);
            }
        }
        if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return Scalar(NativeKind.Raw, ptrBytes);
        if (type is INamedTypeSymbol { Name: "Decimal" or "Guid", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } opaque)
        {
            const int size = 16;
            if ((int)Types.Target.SizeOf(Types.Storage(type)) != size) throw new NativeLayoutException(false, $"Marshal layout of '{opaque.Name}'");
            return Scalar(NativeKind.Opaque, size, opaque.Name == "Guid" ? 4 : 8);
        }
        return null;
    }

    internal NativeLayout BuildNativeLayout(INamedTypeSymbol type, NativeLayoutException notMarshalable, HashSet<INamedTypeSymbol>? visiting = null)
    {
        type = CoreLib.Map(type) as INamedTypeSymbol ?? type;
        visiting ??= new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        if (!visiting.Add(type)) throw notMarshalable;
        try
        {
            var (kind, pack, size, charSet) = ReadStructLayoutFacts(type);
            if (kind == 3) throw notMarshalable;
            if (pack < 0 || size < 0)
                throw new NativeLayoutException(false, $"invalid negative [StructLayout] Pack/Size on '{type.Name}'");

            // Collect [StructLayout] base classes top-down (Sequential inheritance appends derived fields).
            List<(INamedTypeSymbol Declaring, int Pack, int CharSet)> owners = [];
            if (type.TypeKind == TypeKind.Class)
            {
                for (var b = type.BaseType; b is { SpecialType: not SpecialType.System_Object }; b = b.BaseType)
                {
                    if (!IsUserType(b)) throw notMarshalable;
                    var baseFacts = ReadStructLayoutFacts(b);
                    if (baseFacts.Kind == 3) throw notMarshalable;
                    if (baseFacts.Pack < 0 || baseFacts.Size < 0)
                        throw new NativeLayoutException(false, $"invalid negative [StructLayout] Pack/Size on '{b.Name}'");
                    if (kind == 2 && InstanceFields(b).Any())
                        throw new NativeLayoutException(false, $"Explicit layout of '{type.Name}' derives from base '{b.Name}' with fields");
                    owners.Add((b, baseFacts.Pack, baseFacts.CharSet));
                }
                owners.Reverse();
            }
            owners.Add((type, pack, charSet));

            var layout = new NativeLayout(type, NativeKind.Struct) { IsClass = type.TypeKind == TypeKind.Class };
            long end = 0;
            var align = 1;
            var ptrBytes = (int)Types.PointerSize;

            foreach (var (ownerType, ownerPack, ownerCharSet) in owners)
            {
                foreach (var field in InstanceFields(ownerType))
                {
                    var fieldType = CoreLib.Map(field.Type);
                    var fieldMarshal = ReadFieldMarshalInfo(field);
                    NativeLayout? leaf;
                    if (field.IsFixedSizeBuffer)
                    {
                        var element = fieldType is IPointerTypeSymbol { PointedAtType: var pointed } ? CoreLib.Map(pointed)
                            : throw new NativeLayoutException(false, $"Marshal layout of fixed-size buffer '{field.Name}'");
                        var elementLeaf = NativeScalarLayout(element, null, null, ownerCharSet, notMarshalable)
                            ?? throw new NativeLayoutException(false, $"Marshal layout of fixed-size buffer '{field.Name}' of '{element}'");
                        if (field.FixedSize < 0)
                            throw new NativeLayoutException(false, $"invalid negative fixed-size buffer length on '{field.Name}'");
                        var managedBytes = checked(field.FixedSize * checked((int)Types.Target.SizeOf(Types.Storage(element))));
                        leaf = new NativeLayout(fieldType, NativeKind.Opaque) { Size = Math.Max(elementLeaf.Size, managedBytes), Align = elementLeaf.Align };
                        layout.HasFixedBuffer = true;
                    }
                    else
                    {
                        leaf = NativeScalarLayout(fieldType, field, fieldMarshal.MarshalAs, ownerCharSet, notMarshalable);
                    }

                    if (leaf is null)
                    {
                        if (fieldType.SpecialType == SpecialType.System_String)
                        {
                            if (fieldMarshal.MarshalAs is { UnmanagedType: 0x17 /* ByValTStr */ } tstrSpec)
                            {
                                var sc = tstrSpec.SizeConst ?? 0;
                                if (sc <= 0) throw notMarshalable;
                                var encoding = ownerCharSet == 3 || (ownerCharSet == 4 && Types.Target.IsWindows) ? StringUtf16 : StringAnsi;
                                var unit = encoding == StringUtf16 ? 2 : 1;
                                leaf = new NativeLayout(fieldType, NativeKind.ByValTStr)
                                {
                                    Size = checked(sc * unit),
                                    Align = unit,
                                    StringEncoding = encoding,
                                    ArraySizeConst = sc,
                                };
                            }
                            else if (fieldMarshal.MarshalAs is null or { UnmanagedType: 0x14 or 0x15 or 0x30 or 0x16 })
                            {
                                var encoding = StringEncodingFor(fieldMarshal.MarshalAs, ownerCharSet);
                                leaf = new NativeLayout(fieldType, NativeKind.String)
                                {
                                    Size = ptrBytes,
                                    Align = ptrBytes,
                                    StringEncoding = encoding,
                                    StringSlotCount = 1,
                                };
                            }
                            else
                            {
                                throw new NativeLayoutException(false, $"[MarshalAs] on string field '{field.Name}'");
                            }
                        }
                        else if (fieldType is IArrayTypeSymbol { Rank: 1, ElementType: var arrElem })
                        {
                            if (fieldMarshal.MarshalAs is not { UnmanagedType: 0x1e /* ByValArray */ } arrSpec)
                                throw new NativeLayoutException(false, $"Marshal layout of array field '{field.Name}' of type '{fieldType}'");
                            var sc = arrSpec.SizeConst ?? 1;
                            if (sc < 0) throw notMarshalable;
                            var elemSpec = arrSpec.ArraySubType is { } sub ? new MarshalSpec(sub) : null;
                            var mappedElem = CoreLib.Map(arrElem);
                            var elemLayout = NativeScalarLayout(mappedElem, field, elemSpec, ownerCharSet, notMarshalable);
                            if (elemLayout is null)
                            {
                                if (mappedElem.SpecialType == SpecialType.System_String)
                                {
                                    var encoding = StringEncodingFor(elemSpec, ownerCharSet);
                                    elemLayout = new NativeLayout(mappedElem, NativeKind.String)
                                    {
                                        Size = ptrBytes,
                                        Align = ptrBytes,
                                        StringEncoding = encoding,
                                        StringSlotCount = 1,
                                    };
                                }
                                else if (mappedElem is INamedTypeSymbol { TypeKind: TypeKind.Struct } ns && IsUserType(ns))
                                {
                                    elemLayout = BuildNativeLayout(ns, notMarshalable, visiting);
                                }
                                else
                                {
                                    throw new NativeLayoutException(false, $"[ByValArray] element type '{arrElem}' on '{field.Name}'");
                                }
                            }
                            leaf = new NativeLayout(fieldType, NativeKind.ByValArray)
                            {
                                Size = checked(sc * elemLayout.Size),
                                Align = elemLayout.Align,
                                ArraySizeConst = sc,
                                ElementLayout = elemLayout,
                                HasFixedBuffer = elemLayout.HasFixedBuffer,
                                StringSlotCount = checked(sc * elemLayout.StringSlotCount),
                            };
                            layout.HasFixedBuffer |= leaf.HasFixedBuffer;
                        }
                        else if (fieldType.TypeKind == TypeKind.Delegate
                            || fieldType.SpecialType is SpecialType.System_Delegate or SpecialType.System_MulticastDelegate)
                        {
                            leaf = new NativeLayout(fieldType, NativeKind.Delegate) { Size = ptrBytes, Align = ptrBytes };
                        }
                        else if (fieldType is INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } nestedType && IsUserType(nestedType))
                        {
                            leaf = BuildNativeLayout(nestedType, notMarshalable, visiting);
                            layout.HasFixedBuffer |= leaf.HasFixedBuffer;
                        }
                        else
                        {
                            throw new NativeLayoutException(false, $"Marshal layout of field '{field.Name}' of type '{fieldType}'");
                        }
                    }

                    var slotBase = layout.StringSlotCount;
                    layout.StringSlotCount = checked(layout.StringSlotCount + leaf.StringSlotCount);

                    if (ownerPack < 0)
                        throw new NativeLayoutException(false, $"invalid negative [StructLayout] Pack ({ownerPack}) on '{ownerType.Name}'");
                    var fieldAlign = ownerPack == 0 ? leaf.Align : Math.Min(leaf.Align, ownerPack);
                    long offset;
                    if (kind == 2)
                    {
                        if (fieldMarshal.Offset is not { } declared)
                            throw new NativeLayoutException(false, $"explicit layout of '{type.Name}' without [FieldOffset] on '{field.Name}'");
                        if (declared < 0)
                            throw new NativeLayoutException(false, $"invalid negative [FieldOffset] ({declared}) on '{field.Name}' in '{type.Name}'");
                        offset = declared;
                    }
                    else
                    {
                        offset = checked((end + fieldAlign - 1) / fieldAlign * fieldAlign);
                    }
                    layout.Fields.Add(new NativeField(
                        field, checked((int)offset), leaf.Size, leaf.Kind,
                        leaf.Kind == NativeKind.Struct ? leaf : null,
                        leaf.BoolSize, leaf.StringEncoding, leaf.ArraySizeConst, leaf.ElementLayout, slotBase));
                    end = Math.Max(end, checked(offset + leaf.Size));
                    align = Math.Max(align, fieldAlign);
                }
            }
            layout.Align = align;
            layout.Size = checked((int)Math.Max(layout.Fields.Count == 0 ? 1 : checked((end + align - 1) / align * align), size));
            return layout;
        }
        catch (OverflowException)
        {
            throw new NativeLayoutException(false, $"Marshal layout of '{type.Name}' overflows 32-bit size/offset");
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    internal static bool NativeLayoutIsBlittable(NativeLayout layout) =>
        !layout.IsClass
        && (layout.Kind is NativeKind.Raw or NativeKind.Opaque
            || (layout.Kind == NativeKind.Struct && layout.Fields.All(f => f.Kind is NativeKind.Raw or NativeKind.Opaque || (f.Nested is { } nested && NativeLayoutIsBlittable(nested)))));

    internal static bool NativeLayoutIsContiguous(NativeLayout layout)
    {
        var end = 0;
        foreach (var field in layout.Fields.OrderBy(f => f.Offset))
        {
            if (field.Offset != end) return false;
            end += field.Size;
        }
        return end == layout.Size;
    }

    internal static bool NativeLayoutHasManagedResources(NativeLayout layout)
    {
        if (layout.StringSlotCount > 0) return true;
        foreach (var f in layout.Fields)
        {
            if (f.Kind is NativeKind.ByValTStr or NativeKind.ByValArray or NativeKind.Delegate) return true;
            if (f.Nested is { } nested && NativeLayoutHasManagedResources(nested)) return true;
        }
        return false;
    }

    /// <summary>
    /// Builds an exact C-ABI LLVM struct/array/scalar type from <paramref name="layout"/> for P/Invoke struct
    /// classification when fields don't overlap and alignment matches C padding; null for packed/overlapping unions.
    /// </summary>
    internal LLVMTypeRef? TryBuildNativeLlvmType(NativeLayout layout)
    {
        LLVMTypeRef? BuildFieldType(NativeKind kind, int size, int stringEncoding, int arraySize, NativeLayout? nested, NativeLayout? elem, ITypeSymbol fieldType) =>
            kind switch
            {
                NativeKind.Raw or NativeKind.Opaque when layout.Type is INamedTypeSymbol && nested is null && elem is null
                    => Types.Storage(fieldType.TypeKind == TypeKind.Enum && fieldType is INamedTypeSymbol { EnumUnderlyingType: { } u } ? u : fieldType),
                NativeKind.Bool => Llvm.IntTypeOf(size * 8),
                NativeKind.Char => Llvm.I8,
                NativeKind.String or NativeKind.Delegate => Llvm.Ptr,
                NativeKind.ByValTStr => LlvmContext.Array(stringEncoding == StringUtf16 ? Llvm.I16 : Llvm.I8, (uint)arraySize),
                NativeKind.ByValArray => elem is not null && BuildFieldType(elem.Kind, elem.Size, elem.StringEncoding, elem.ArraySizeConst, elem.Kind == NativeKind.Struct ? elem : null, elem.ElementLayout, elem.Type) is { } et
                    ? LlvmContext.Array(et, (uint)arraySize) : null,
                NativeKind.Struct when nested is not null => TryBuildNativeLlvmType(nested),
                _ => null,
            };

        if (layout.Kind != NativeKind.Struct)
            return BuildFieldType(layout.Kind, layout.Size, layout.StringEncoding, layout.ArraySizeConst, null, layout.ElementLayout, layout.Type);

        if (layout.Fields.Count == 0)
            return Llvm.Struct(LlvmContext.Array(Llvm.I8, (uint)Math.Max(1, layout.Size)));

        List<LLVMTypeRef> elems = [];
        List<(int ElementIndex, int ByteOffset)> checks = [];
        var cursor = 0;
        foreach (var f in layout.Fields.OrderBy(x => x.Offset))
        {
            if (f.Offset < cursor) return null; // overlapping explicit union
            if (f.Offset > cursor) elems.Add(LlvmContext.Array(Llvm.I8, (uint)(f.Offset - cursor)));
            var ft = BuildFieldType(f.Kind, f.Size, f.StringEncoding, f.ArraySizeConst, f.Nested, f.ElementLayout, CoreLib.Map(f.Field.Type));
            if (ft is null || Types.Target.SizeOf(ft.Value) != (ulong)f.Size) return null;
            checks.Add((elems.Count, f.Offset));
            elems.Add(ft.Value);
            cursor = f.Offset + f.Size;
        }
        if (layout.Size > cursor) elems.Add(LlvmContext.Array(Llvm.I8, (uint)(layout.Size - cursor)));
        var built = Llvm.Struct([.. elems]);
        if (Types.Target.SizeOf(built) != (ulong)layout.Size) return null;
        foreach (var (idx, off) in checks)
            if (Types.Target.OffsetOf(built, (uint)idx) != (ulong)off)
                return null;
        return built;
    }

    internal StructMarshalFns GetStructMarshalFns(NativeLayout layout)
    {
        if (layout.Type is INamedTypeSymbol named && _structMarshalFns.TryGetValue(named, out var existing)) return existing;
        var baseName = "csharpc.marshal." + (layout.Type is INamedTypeSymbol nt ? Mangler.MetadataName(nt) : ClrName(layout.Type));
        var (toNative, fromNative, destroy) = BuildMarshalHelperFunctions(layout, baseName);
        var fns = new StructMarshalFns(layout, toNative, fromNative, destroy, LlvmContext.Null(Llvm.Ptr));
        if (layout.Type is INamedTypeSymbol key) _structMarshalFns[key] = fns;
        return fns;
    }

    private (LLVMValueRef ToNative, LLVMValueRef FromNative, LLVMValueRef Destroy) BuildMarshalHelperFunctions(
        NativeLayout layout, string baseName)
    {
        var toNativeType = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I8);
        var fromNativeType = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.I8);
        var destroyType = Llvm.FunctionType(Llvm.Void, Llvm.Ptr, Llvm.Ptr);

        var toNative = SyntheticFunction(baseName + ".to", toNativeType, (g, _) =>
        {
            g.EmitStructToNativeHelper(layout);
        });
        var fromNative = SyntheticFunction(baseName + ".from", fromNativeType, (g, _) =>
        {
            g.EmitStructFromNativeHelper(layout);
        });
        var destroy = NativeLayoutHasManagedResources(layout) || (layout.Kind == NativeKind.Struct && !NativeLayoutIsBlittable(layout))
            ? SyntheticFunction(baseName + ".destroy", destroyType, (g, _) =>
            {
                g.EmitStructDestroyHelper(layout);
            })
            : LlvmContext.Null(Llvm.Ptr);

        return (toNative, fromNative, destroy);
    }

    internal bool EmitRuntimeMarshalRegistryRound()
    {
        if (!_usesRuntimeMarshalRegistry) return false;
        var beforeCount = _runtimeMarshalNodes.Count;

        void TryAddType(ITypeSymbol type)
        {
            type = CoreLib.Map(type);
            if (type is INamedTypeSymbol n && (IsOpenMarshalGeneric(n) || IsCanonDependent(n))) return;
            LLVMValueRef mt;
            try { mt = FunctionCodeGen.MethodTableFor(this, type, null!); }
            catch
            {
                if (_rtMarshalRetrySet.Add(type)) _rtMarshalRetry.Add(type);
                return;
            }
            if (mt.IsNull || !_runtimeMarshalSeenMts.Add(mt.Handle)) return;

            const int FlagValueType = 1, FlagBlittable = 2, FlagFixedBuffer = 4, FlagGeneric = 8;
            int flags = type.IsValueType ? FlagValueType : 0;
            if (type is INamedTypeSymbol { IsGenericType: true }) flags |= FlagGeneric;

            try
            {
                var layout = NativeLayoutOfType(type, sizeOf: true);
                if (layout.HasFixedBuffer) flags |= FlagFixedBuffer;
                if (NativeLayoutIsBlittable(layout)) flags |= FlagBlittable;
                if (layout.HasFixedBuffer || (flags & FlagGeneric) != 0)
                {
                    _runtimeMarshalNodes.Add((mt, layout.Size, flags, layout.StringSlotCount,
                        LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr)));
                    return;
                }
                var safeName = type is INamedTypeSymbol ns ? Mangler.MetadataName(ns) : ClrName(type);
                var baseName = "csharpc.rtmarshal." + _runtimeMarshalNodes.Count + "." + safeName;
                var fns = GetStructMarshalFns(layout);
                var allocType = Llvm.FunctionType(Llvm.Ptr);
                var alloc = SyntheticFunction(baseName + ".alloc", allocType, (g, _) =>
                {
                    g.EmitStructAllocHelper(layout.Type);
                });
                _runtimeMarshalNodes.Add((mt, layout.Size, flags, layout.StringSlotCount, fns.ToNative, fns.FromNative, fns.Destroy, alloc));
            }
            catch (NativeLayoutException e) when (e.NotMarshalable)
            {
                _runtimeMarshalNodes.Add((mt, -1, flags, 0,
                    LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr), LlvmContext.Null(Llvm.Ptr)));
            }
            catch (NativeLayoutException)
            {
                // Types whose Marshal layout isn't supported yet remain absent (NotSupportedException on runtime lookup).
                _runtimeMarshalSeenMts.Remove(mt.Handle);
                if (_rtMarshalRetrySet.Add(type)) _rtMarshalRetry.Add(type);
            }
            catch (CompileError)
            {
                _runtimeMarshalSeenMts.Remove(mt.Handle);
                if (_rtMarshalRetrySet.Add(type)) _rtMarshalRetry.Add(type);
            }
        }

        if (!_addedBuiltinRuntimeMarshalTypes)
        {
            _addedBuiltinRuntimeMarshalTypes = true;
            SpecialType[] builtins =
            [
                SpecialType.System_Byte, SpecialType.System_SByte, SpecialType.System_Int16, SpecialType.System_UInt16,
                SpecialType.System_Int32, SpecialType.System_UInt32, SpecialType.System_Int64, SpecialType.System_UInt64,
                SpecialType.System_Single, SpecialType.System_Double, SpecialType.System_Boolean, SpecialType.System_Char,
                SpecialType.System_IntPtr, SpecialType.System_UIntPtr, SpecialType.System_Decimal,
            ];
            foreach (var st in builtins) TryAddType(Compilation.GetSpecialType(st));
            if (Compilation.GetTypeByMetadataName("System.Guid") is { } guid) TryAddType(guid);
        }

        if (_rtMarshalRetry.Count > 0)
        {
            var retryBatch = _rtMarshalRetry.ToArray();
            _rtMarshalRetry.Clear();
            _rtMarshalRetrySet.Clear();
            foreach (var t in retryBatch) TryAddType(t);
        }
        while (_rtMarshalReqScanned < _runtimeMarshalRequested.Count)
            TryAddType(_runtimeMarshalRequested[_rtMarshalReqScanned++]);
        // Drain append-only insertion queues so BuildOrForget removals never force O(N*R) full dictionary rescans.
        while (_rtMarshalStructCount < _rtMarshalAddedStructs.Count)
        {
            var t = _rtMarshalAddedStructs[_rtMarshalStructCount++];
            if (_structs.ContainsKey(t)) TryAddType(t);
        }
        while (_rtMarshalLayoutCount < _rtMarshalAddedLayouts.Count)
        {
            var t = _rtMarshalAddedLayouts[_rtMarshalLayoutCount++];
            if (_layouts.ContainsKey(t)) TryAddType(t);
        }
        while (_rtMarshalTypeMtScanned < _typeMts.Count)
            if (_typeMts[_rtMarshalTypeMtScanned++].Type is ITypeSymbol ts)
                TryAddType(ts);

        return _runtimeMarshalNodes.Count != beforeCount;
    }

    private void FinishRuntimeMarshalRegistry()
    {
        if (!_usesRuntimeMarshalRegistry || _runtimeMarshalHead.IsNull) return;
        var ni = Types.NativeInt;
        var entryType = Llvm.Struct(Llvm.Ptr, ni, ni, ni, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        var entries = new LLVMValueRef[_runtimeMarshalNodes.Count + 1];
        for (var i = 0; i < _runtimeMarshalNodes.Count; i++)
        {
            var n = _runtimeMarshalNodes[i];
            entries[i] = Llvm.ConstStruct(
                n.Mt,
                Llvm.ConstInt(ni, n.Size),
                Llvm.ConstInt(ni, n.Flags),
                Llvm.ConstInt(ni, n.StringSlots),
                n.ToNative,
                n.FromNative,
                n.Destroy,
                n.Alloc);
        }
        entries[^1] = Llvm.ConstStruct(
            LlvmContext.Null(Llvm.Ptr),
            Llvm.ConstInt(ni, 0),
            Llvm.ConstInt(ni, 0),
            Llvm.ConstInt(ni, 0),
            LlvmContext.Null(Llvm.Ptr),
            LlvmContext.Null(Llvm.Ptr),
            LlvmContext.Null(Llvm.Ptr),
            LlvmContext.Null(Llvm.Ptr));
        var tableInit = LlvmContext.ConstArray(entryType, entries);
        var tableGlobal = Module.AddGlobal("csharpc.marshal_runtime.table", Native.LLVMTypeOf(tableInit), tableInit, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetInitializer(_runtimeMarshalHead, tableGlobal);
    }
}
