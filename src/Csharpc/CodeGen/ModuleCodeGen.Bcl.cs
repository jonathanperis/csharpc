using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

public sealed partial class ModuleCodeGen
{
    private readonly Dictionary<string, LLVMValueRef> _arrayMethodTables = [];
    private readonly Dictionary<string, LLVMValueRef> _comparers = [];
    private readonly List<(LLVMValueRef ArrayMt, INamedTypeSymbol ElementType)> _arrayInitCandidates = [];
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _arrayInitWrappers = new(SymbolEqualityComparer.Default);
    private LLVMValueRef _arrayInitTable;
    private LLVMValueRef[]? _defaultObjectSlots;

    private LLVMValueRef[] DefaultObjectSlots() => _defaultObjectSlots ??=
    [
        Runtime("csrt_object_to_string_default", Llvm.Ptr, Llvm.Ptr).Fn,
        Runtime("csrt_object_equals_default", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn,
        Runtime("csrt_object_get_hash_code_default", Llvm.I32, Llvm.Ptr).Fn,
    ];

    private LoweredFunction NewComparer(string key, out bool existed)
    {
        var type = Llvm.FunctionType(Llvm.I32, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
        if (_comparers.TryGetValue(key, out var fn)) { existed = true; return new LoweredFunction(fn, type); }
        existed = false;
        fn = Module.AddFunction("csharpc.compare." + key, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        _comparers[key] = fn;
        return new LoweredFunction(fn, type);
    }

    /// <summary>int cmp(ctx = Comparison&lt;T&gt; delegate, T* a, T* b) for csrt_array_introsort.</summary>
    public LLVMValueRef DelegateComparer(ITypeSymbol element, INamedTypeSymbol comparison)
    {
        var lowered = NewComparer("delegate." + ClrName(element), out var existed);
        if (existed) return lowered.Fn;
        var g = new FunctionCodeGen(this, null, lowered);
        g.EmitSynthetic(() =>
        {
            var a = g.LoadValue(g.ParamOf(1), element);
            var b = g.LoadValue(g.ParamOf(2), element);
            g.Builder.Ret(g.InvokeDelegate(g.ParamOf(0), comparison, a, b));
        });
        return lowered.Fn;
    }

    /// <summary>
    /// Comparer&lt;T&gt;.Default for a user type implementing IComparable&lt;T&gt;: nulls sort first, then
    /// a.CompareTo(b) (devirtualized when possible). Null if the type isn't IComparable&lt;T&gt;.
    /// </summary>
    public LLVMValueRef? ComparableComparer(ITypeSymbol element)
    {
        var comparable = element.AllInterfaces.FirstOrDefault(i =>
            i.OriginalDefinition.Name == "IComparable" && i.TypeArguments.Length == 1 && i.ContainingType is null && IsInNamespace(i, "System") && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], element));
        if (comparable is null || !IsUserType(element)) return null;
        var member = comparable.GetMembers("CompareTo").OfType<IMethodSymbol>().First();
        if (element.FindImplementationForInterfaceMember(member) is not IMethodSymbol impl) return null;

        var lowered = NewComparer("comparable." + ClrName(element), out var existed);
        if (existed) return lowered.Fn;
        var g = new FunctionCodeGen(this, null, lowered);
        g.EmitSynthetic(() =>
        {
            var b = g.Builder;
            if (element.IsValueType)
            {
                // struct: CompareTo(this = &a, other = b)
                var other = g.LoadValue(g.ParamOf(2), element);
                var f = GetFunction(impl);
                b.Ret(b.Call(f.Type, f.Fn, [g.ParamOf(1), other]));
                return;
            }
            var x = b.Load(Llvm.Ptr, g.ParamOf(1));
            var y = b.Load(Llvm.Ptr, g.ParamOf(2));
            var xNull = b.ICmp(LLVMIntPredicate.EQ, x, LlvmContext.Null(Llvm.Ptr));
            var yNull = b.ICmp(LLVMIntPredicate.EQ, y, LlvmContext.Null(Llvm.Ptr));
            var call = g.NewBlock("cmp.call");
            var nulls = g.NewBlock("cmp.nulls");
            b.CondBr(b.BinOp(LLVMOpcode.Or, xNull, yNull), nulls, call);
            b.PositionAtEnd(nulls);
            // both null: 0; x null: -1; y null: 1
            b.Ret(b.Select(xNull, b.Select(yNull, Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, -1)), Llvm.ConstInt(Llvm.I32, 1)));
            b.PositionAtEnd(call);
            var dispatch = (impl.IsVirtual || impl.IsOverride || impl.IsAbstract) && !impl.IsSealed && !element.IsSealed;
            if (dispatch) b.Ret(g.VirtualCall(impl, x, [x, y]));
            else
            {
                var f = GetFunction(impl);
                b.Ret(b.Call(f.Type, f.Fn, [x, y]));
            }
        });
        return lowered.Fn;
    }
    private readonly Dictionary<INamedTypeSymbol, LLVMValueRef> _enumMethodTables = new(SymbolEqualityComparer.Default);

    /// <summary>Boxed enums whose interface map gets ISpanFormattable once the program names the interface (EnumMethodTable).</summary>
    private readonly List<Action> _enumsAwaitingSpanFormattable = [];

    private bool HasInterfaceMethodTable(string metadataName) =>
        Compilation.GetTypeByMetadataName(metadataName) is { } itf && _interfaceTables.ContainsKey(itf);

    /// <summary>
    /// Method table for boxed enums: { csrt_Object_MT, "Ns.Color", 8 + size, 0, IFormattable + IComparable + IConvertible map, [ToString, Equals, GetHashCode] }.
    /// ToString formats the payload by name (EnumFormatter); equality is bytewise, the hash is the underlying integer's.
    /// </summary>
    public LLVMValueRef EnumMethodTable(INamedTypeSymbol enumType)
    {
        // An enum nested in a generic type is a type per instantiation, as any nested type (typeof(G<int>.E) != typeof(G<string>.E), and a
        // boxed one is not the other); a definition of its own otherwise.
        enumType = (INamedTypeSymbol)TypeSubstitution.EraseTupleNames(enumType, Compilation);
        if (_enumMethodTables.TryGetValue(enumType, out var existing)) return MarkRuntimeHandle(existing);
        var underlying = enumType.EnumUnderlyingType!;
        var valueType = Types.Value(underlying);
        var mtType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32, Llvm.Ptr, Llvm.I32, Llvm.I32,
            LlvmContext.Array(Llvm.Ptr, ClassLayout.ObjectSlotCount));
        var global = Module.AddGlobal(Mangler.TypeSymbol(enumType, "BoxMT"), mtType, constant: true, linkage: LLVMLinkage.Internal);
        _enumMethodTables[enumType] = global;
        _pendingKnownEnumMts.Enqueue((global, enumType));
        MarkRuntimeHandle(global);

        // ToString thunk: (box) => EnumFormatter(*(T*)(box + 8))
        var thunkType = Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr);
        var thunk = Module.AddFunction(Mangler.TypeSymbol(enumType, "BoxToString"), thunkType);
        Native.LLVMSetLinkage(thunk, LLVMLinkage.Internal);
        using (var b = new IrBuilder(Llvm))
        {
            b.PositionAtEnd(b.AppendBlock(thunk, "entry"));
            var payload = b.Load(valueType, b.InBoundsGep(Llvm.I8, thunk.Param(0), [Llvm.ConstInt(Llvm.I64, 8)]));
            var formatter = EnumFormatter(enumType);
            b.Ret(b.Call(formatter.Type, formatter.Fn, [payload]));
        }
        // IFormattable.ToString(format, provider), so composite formatting ("{0:D}") and FormatObject
        // honour enum format strings on boxed enums.
        var formatThunk = Module.AddFunction(Mangler.TypeSymbol(enumType, "BoxToStringFormat"), Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr));
        Native.LLVMSetLinkage(formatThunk, LLVMLinkage.Internal);
        using (var b = new IrBuilder(Llvm))
        {
            b.PositionAtEnd(b.AppendBlock(formatThunk, "entry"));
            var payload = b.Load(valueType, b.InBoundsGep(Llvm.I8, formatThunk.Param(0), [Llvm.ConstInt(Llvm.I64, 8)]));
            var formatter = EnumFormatWith(enumType);
            b.Ret(b.Call(formatter.Type, formatter.Fn, [payload, formatThunk.Param(1)]));
        }
        var hashThunk = Module.AddFunction(Mangler.TypeSymbol(enumType, "BoxGetHashCode"), Llvm.FunctionType(Llvm.I32, Llvm.Ptr));
        Native.LLVMSetLinkage(hashThunk, LLVMLinkage.Internal);
        using (var b = new IrBuilder(Llvm))
        {
            b.PositionAtEnd(b.AppendBlock(hashThunk, "entry"));
            var payload = b.Load(valueType, b.InBoundsGep(Llvm.I8, hashThunk.Param(0), [Llvm.ConstInt(Llvm.I64, 8)]));
            b.Ret(EnumHash(b, payload, enumType));
        }
        // IComparable.CompareTo(object), as System.Enum's: null sorts first, another type throws.
        var compareType = Llvm.FunctionType(Llvm.I32, Llvm.Ptr, Llvm.Ptr);
        var compareThunk = Module.AddFunction(Mangler.TypeSymbol(enumType, "BoxCompareTo"), compareType);
        Native.LLVMSetLinkage(compareThunk, LLVMLinkage.Internal);
        new FunctionCodeGen(this, null, new LoweredFunction(compareThunk, compareType)).EmitEnumCompareObjectThunk(enumType, global);

        var formattable = Compilation.GetTypeByMetadataName("System.IFormattable")!;
        var comparable = Compilation.GetTypeByMetadataName("System.IComparable")!;
        var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr);
        LLVMValueRef Entry(INamedTypeSymbol itf, LLVMValueRef slot, string suffix)
        {
            var slotsInit = LlvmContext.ConstArray(Llvm.Ptr, slot);
            var slotTable = Module.AddGlobal(Mangler.TypeSymbol(enumType, suffix), Native.LLVMTypeOf(slotsInit), slotsInit, constant: true, linkage: LLVMLinkage.Internal);
            Native.LLVMSetUnnamedAddress(slotTable, 2);
            _externalInterfaceReceivers.Add(InterfaceMethodTable(itf).Handle);
            return LlvmContext.ConstNamedStruct(entryType, InterfaceMethodTable(itf), slotTable);
        }
        // IConvertible, as System.Enum's (Convert.ToX of the underlying value; System.Data's connection string
        // builders convert enum values with it): corelib's BoxedConvertible, each slot filled only once the program
        // dispatches that member (a builtin slot table, ModuleCodeGen.CoreLib.cs).
        var convertible = Compilation.GetTypeByMetadataName("System.IConvertible")!;
        _externalInterfaceReceivers.Add(InterfaceMethodTable(convertible).Handle);
        var convertibleSlots = BuiltinSlotTable(convertible, Mangler.TypeSymbol(enumType, "BoxICNV"), LLVMLinkage.Internal, BoxedConvertibleMember);
        var baseEntries = new[] { Entry(formattable, formatThunk, "BoxITBL"), Entry(comparable, compareThunk, "BoxICMP"),
            LlvmContext.ConstNamedStruct(entryType, InterfaceMethodTable(convertible), convertibleSlots) };
        void SetMap(LLVMValueRef[] entries)
        {
            var mapInit = LlvmContext.ConstArray(entryType, entries);
            var map = Module.AddGlobal(Mangler.TypeSymbol(enumType, entries.Length == baseEntries.Length ? "BoxIMAP" : "BoxIMAPS"), Native.LLVMTypeOf(mapInit), mapInit,
                constant: true, linkage: LLVMLinkage.Internal);
            Native.LLVMSetUnnamedAddress(map, 2);
            var (enumMtName, enumMtNameFlag) = MtNameField(DescribedName(enumType));
            Native.LLVMSetInitializer(global, Llvm.ConstStruct(
                ExternalGlobal("csrt_Object_MT"),
                enumMtName,
                Llvm.ConstInt(Llvm.I32, 8 + (long)Types.Target.SizeOf(valueType)),
                Llvm.ConstUInt(Llvm.I32, 8u | 64u | 128u /* CSRT_MT_NO_REFERENCES | CSRT_MT_VALUE_TYPE | CSRT_MT_ENUM */ | enumMtNameFlag),
                map, Llvm.ConstInt(Llvm.I32, entries.Length), Llvm.ConstInt(Llvm.I32, ElementKind(underlying)),
                LlvmContext.ConstArray(Llvm.Ptr, thunk, Runtime("csrt_valuetype_equals", Llvm.I1, Llvm.Ptr, Llvm.Ptr).Fn,
                    hashThunk)));
        }
        // ISpanFormattable, as System.Enum's (the framework's interpolation handlers and string.Format format a boxed T through it):
        // corelib's BoxedEnumSpanFormattable writes the IFormattable text. Pay for play: only once the program names ISpanFormattable at all,
        // since the interface's existence makes every boxed primitive register its span formatter (the formatting code of all of them).
        void AddSpanFormattable()
        {
            var spanFormattable = Compilation.GetTypeByMetadataName("System.ISpanFormattable")!;
            _externalInterfaceReceivers.Add(InterfaceMethodTable(spanFormattable).Handle);
            var slots = BuiltinSlotTable(spanFormattable, Mangler.TypeSymbol(enumType, "BoxISPF"), LLVMLinkage.Internal, member =>
                Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".BoxedEnumSpanFormattable")?.GetMembers(member.Name).OfType<IMethodSymbol>()
                    .SingleOrDefault(m => m.Parameters.Length == member.Parameters.Length + 1));
            SetMap([.. baseEntries, LlvmContext.ConstNamedStruct(entryType, InterfaceMethodTable(spanFormattable), slots)]);
        }
        SetMap(baseEntries);
        if (HasInterfaceMethodTable("System.ISpanFormattable")) AddSpanFormattable();
        else _enumsAwaitingSpanFormattable.Add(AddSpanFormattable);
        return global;
    }

    /// <summary>corelib's BoxedConvertible method for an IConvertible member: (object self, args...).</summary>
    internal IMethodSymbol? BoxedConvertibleMember(IMethodSymbol member) =>
        Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".BoxedConvertible")?.GetMembers(member.Name).OfType<IMethodSymbol>()
            .SingleOrDefault(m => m.Parameters.Length == member.Parameters.Length + 1);

    /// <summary>corelib's TaskState method for an IAsyncResult member of a Task: (object self, args...).</summary>
    internal IMethodSymbol? TaskAsyncResultMember(IMethodSymbol member) =>
        Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".TaskState")?.GetMembers(member.Name).OfType<IMethodSymbol>()
            .SingleOrDefault(m => m.Parameters.Length == member.Parameters.Length + 1);

    /// <summary>The CLR's CorElementType of an enum's underlying type (csrt_unbox lets the two unbox as each other).</summary>
    private static int ElementKind(ITypeSymbol underlying) => underlying.SpecialType switch
    {
        SpecialType.System_Boolean => 2, SpecialType.System_Char => 3, SpecialType.System_SByte => 4, SpecialType.System_Byte => 5,
        SpecialType.System_Int16 => 6, SpecialType.System_UInt16 => 7, SpecialType.System_Int32 => 8, SpecialType.System_UInt32 => 9,
        SpecialType.System_Int64 => 10, SpecialType.System_UInt64 => 11, SpecialType.System_IntPtr => 0x18, SpecialType.System_UIntPtr => 0x19,
        _ => 0,
    };

    /// <summary>
    /// The key of a type in the method-table caches keyed by name: its fully qualified name, then the assembly of every named type in it.
    /// Two assemblies may each define a type of the same full name (the regex source generator carries its own
    /// System.Text.RegularExpressions.RegexNode; assemblies carry their own copies of polyfill types). They are different types, with
    /// method tables of their own (class layouts are keyed by symbol), and so are the arrays, pointers and generic instantiations over
    /// them: one table for both would make a store of one into an array of the other fail its covariance check, and casts and typeof
    /// confuse the two.
    /// </summary>
    internal static string IdentityKey(ITypeSymbol type)
    {
        var key = new System.Text.StringBuilder(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        AppendAssemblies(type, key);
        return key.ToString();

        static void AppendAssemblies(ITypeSymbol type, System.Text.StringBuilder key)
        {
            switch (type)
            {
                case IArrayTypeSymbol array: AppendAssemblies(array.ElementType, key); break;
                case IPointerTypeSymbol pointer: AppendAssemblies(pointer.PointedAtType, key); break;
                case IFunctionPointerTypeSymbol fp:
                    AppendAssemblies(fp.Signature.ReturnType, key);
                    if (fp.Signature.RefKind != RefKind.None) key.Append("&ret");
                    foreach (var parameter in fp.Signature.Parameters)
                    {
                        AppendAssemblies(parameter.Type, key);
                        if (parameter.RefKind != RefKind.None) key.Append("&arg");
                    }
                    break;
                case INamedTypeSymbol named:
                    if (named.ContainingType is { } outer) AppendAssemblies(outer, key);
                    key.Append('@').Append(named.ContainingAssembly?.Identity.Name);
                    foreach (var argument in named.TypeArguments) AppendAssemblies(argument, key);
                    break;
            }
        }
    }

    internal static string FunctionPointerClrName(IFunctionPointerTypeSymbol fp) =>
        ClrName(fp.Signature.ReturnType) + (fp.Signature.RefKind != RefKind.None ? "&" : "")
        + "(" + string.Join(", ", fp.Signature.Parameters.Select(p => ClrName(p.Type) + (p.RefKind != RefKind.None ? "&" : ""))) + ")";

    /// <summary>CLR full name as Type.FullName reports it: "System.Int32", "Program+Nested", "System.String[]".</summary>
    public static string ClrName(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol { Rank: 1 } a => ClrName(a.ElementType) + "[]",
        IArrayTypeSymbol a => ClrName(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]",
        IPointerTypeSymbol p => ClrName(p.PointedAtType) + "*",
        IFunctionPointerTypeSymbol fp => FunctionPointerClrName(fp),
        INamedTypeSymbol named => Mangler.MetadataName(TypeSubstitution.IsOpen(named) ? named.OriginalDefinition : named),
        _ => type.Name,
    };

    /// <summary>
    /// Per-element-type array method table: { csrt_Array_MT, "System.Int32[]", 0, 0, [Object virtuals] }.
    /// Arrays get it right after allocation so GetType() and ToString() report the element type.
    /// </summary>

    public LLVMValueRef ArrayMethodTable(ITypeSymbol elementType)
    {
        if (IsCanonDependent(elementType)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        var name = ClrName(elementType) + "[]";
        // Keyed by the exact element type: List<int>[] and List<Edge>[] share a display name, but
        // not their interfaces (and a corelib shadow is the same type as what it shadows).
        var key = "array:" + IdentityKey(CoreLib.Map(CoreLib.Unmap(TypeSubstitution.EraseTupleNames(elementType, Compilation))));
        if (_arrayMethodTables.TryGetValue(key, out var existing)) return MarkRuntimeHandle(existing);
        var tagged = new TaggedArray(name, elementType, default) { Element = LlvmContext.Null(Llvm.Ptr) };
        var init = ArrayMethodTableInit(tagged, LlvmContext.Null(Llvm.Ptr), 0);
        var global = Module.AddGlobal("csrt.arraymt." + name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        tagged = tagged with { Global = global };
        _taggedArrays.Add(tagged);
        NoteArrayInitCandidate(global, elementType);
        if (_arrayGetValueUsed) NoteStructBoxed(elementType);
        RegisterTypeMethodTable(global, Compilation.CreateArrayTypeSymbol(elementType));
        _arrayMethodTables[key] = global;
        // After registering: the element's table may lead back here (arrays of arrays, a class with T[] fields).
        tagged.Element = ArrayElementMethodTable(elementType);
        if (!tagged.Element.IsNull) Native.LLVMSetInitializer(global, ArrayMethodTableInit(tagged, LlvmContext.Null(Llvm.Ptr), 0));
        return global;
    }

    private readonly Dictionary<string, LLVMValueRef> _emptyArrays = new(StringComparer.Ordinal);

    /// <summary>The process-wide singleton zero-length T[] in constant storage ({ ptr @T_Array_MT, i64 0 }, align 8).</summary>
    public LLVMValueRef EmptyArrayGlobal(ITypeSymbol elementType)
    {
        var key = IdentityKey(CoreLib.Map(CoreLib.Unmap(TypeSubstitution.EraseTupleNames(elementType, Compilation))));
        if (_emptyArrays.TryGetValue(key, out var existing)) return existing;
        NoteConstructedSZArray(elementType);
        var mt = ArrayMethodTable(elementType);
        var init = Llvm.ConstStruct(mt, Llvm.ConstInt(Llvm.I64, 0));
        var global = Module.AddGlobal($"csharpc.empty_array.{Fnv1a64Hex(key)}", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(global, 8);
        // Do NOT set unnamed_addr: ReferenceEquals(Array.Empty<T>(), Array.Empty<U>()) must stay distinct across types.
        return _emptyArrays[key] = global;
    }

    /// <summary>
    /// Header layout = TypeMapper.MethodTableHeader, then the vtable and the element type's method table
    /// (csrt_ArrayMethodTable). The interface map is filled in once the program's array interfaces are known
    /// (ModuleCodeGen.CoreLib.cs, RefreshArrayInterfaceMaps).
    /// </summary>
    private LLVMValueRef ArrayMethodTableInit(TaggedArray array, LLVMValueRef interfaceMap, int interfaceCount)
    {
        var slots = DefaultObjectSlots();
        var elementType = array.ElementType;
        var flags = (uint)((TypeHasNoReferences(elementType) ? 8 /* CSRT_MT_NO_REFERENCES */ : 0) | ArrayElementFlags(elementType));
        var (arrMtName, arrMtNameFlag) = MtNameField(array.Name);
        return Llvm.ConstStruct(ExternalGlobal("csrt_Array_MT"), arrMtName, Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstUInt(Llvm.I32, flags | arrMtNameFlag),
            // reserved = the element size (Array.CreateInstanceFromArrayType allocates from the Type: csrt.c).
            interfaceMap, Llvm.ConstInt(Llvm.I32, interfaceCount), Llvm.ConstInt(Llvm.I32, (long)Types.Target.SizeOf(Types.Storage(elementType))),
            LlvmContext.ConstArray(Llvm.Ptr, slots), array.Element);
    }

    /// <summary>
    /// csrt_MethodTable flags of an array type for casts between array types (csrt.c, array_assignable):
    /// CSRT_MT_REFERENCE_ELEMENTS, or the reduced type of integer/enum elements (int[] is a uint[] in the CLR).
    /// </summary>
    private static int ArrayElementFlags(ITypeSymbol element)
    {
        if (element.IsReferenceType) return 512; // CSRT_MT_REFERENCE_ELEMENTS
        var reduced = ReducedElementType(element) switch { "int8" => 1, "int16" => 2, "int32" => 3, "int64" => 4, "native int" => 5, _ => 0 };
        return reduced << 12; // CSRT_MT_ELEMENT_CLASS_SHIFT
    }

    /// <summary>
    /// The method table instances of an array's element type carry, for the CLR's array covariance checks
    /// (csrt_array_store_check): only where one table identifies the type (the one `is`/castclass test
    /// against, FunctionCodeGen.MethodTableFor), else null — no check, so a store can never throw wrongly.
    /// </summary>
    private LLVMValueRef RegisterArrayDelegateElement(INamedTypeSymbol d)
    {
        NoteVariantDelegateTested(d);
        return DelegateMethodTable(d);
    }

    private LLVMValueRef ArrayElementMethodTable(ITypeSymbol element)
    {
        var none = LlvmContext.Null(Llvm.Ptr);
        if (!element.IsReferenceType || TypeSubstitution.IsOpen(element)) return none;
        var mapped = CoreLib.Map(CoreLib.Unmap(TypeSubstitution.EraseTupleNames(element, Compilation)));
        try
        {
            return mapped switch
            {
                { SpecialType: SpecialType.System_Object } => ExternalGlobal("csrt_Object_MT"),
                { SpecialType: SpecialType.System_String } => ExternalGlobal("csrt_String_MT"),
                { SpecialType: SpecialType.System_Array } => ExternalGlobal("csrt_Array_MT"),
                { SpecialType: SpecialType.System_Delegate } => ExternalGlobal("csrt_Delegate_MT"),
                { SpecialType: SpecialType.System_MulticastDelegate } => ExternalGlobal("csrt_MulticastDelegate_MT"),
                IArrayTypeSymbol { IsSZArray: true } array => ArrayMethodTable(array.ElementType),
                IArrayTypeSymbol array => MdArrayMethodTable(array),
                INamedTypeSymbol { TypeKind: TypeKind.Interface } itf => InterfaceMethodTable(itf),
                INamedTypeSymbol { TypeKind: TypeKind.Delegate } d when !FunctionCodeGen.MayBeVariant(d) || d.TypeArguments.Length <= 21 => RegisterArrayDelegateElement(d),
                // Runtime objects whose instances share one table whatever their static type (tasks, Type, CTS).
                INamedTypeSymbol { Name: "Task" or "TaskCompletionSource" or "Type" or "CancellationTokenSource" or "ValueType" or "Enum" } => none,
                INamedTypeSymbol { IsAnonymousType: true } anon => MarkRuntimeHandle(GetAnonymousLayout(anon).MethodTable),
                INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false } c when IsUserType(c) || IsLibraryException(c) => MarkRuntimeHandle(GetLayout(c).MethodTable),
                _ => none,
            };
        }
        catch (CompileError) { return none; }
    }

    /// <summary>
    /// Rectangular arrays: one table per element type and rank ("System.Int32[,]"), the one instances are
    /// allocated with, so GetType()/ToString() and typeof agree. Derives from csrt_Array_MT (`is Array`);
    /// CSRT_MT_MDARRAY makes interface calls take the untyped-array path, as when they shared that table.
    /// </summary>
    public LLVMValueRef MdArrayMethodTable(IArrayTypeSymbol array)
    {
        if (IsCanonDependent(array)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        var key = "mdarray:" + IdentityKey(CoreLib.Map(CoreLib.Unmap(TypeSubstitution.EraseTupleNames(array, Compilation))));
        if (_arrayMethodTables.TryGetValue(key, out var existing)) return MarkRuntimeHandle(existing);
        var slots = DefaultObjectSlots();
        var flags = 32 /* CSRT_MT_MDARRAY */ | (TypeHasNoReferences(array.ElementType) ? 8 /* CSRT_MT_NO_REFERENCES */ : 0)
            | ArrayElementFlags(array.ElementType);
        var name = ClrName(array);
        var (mdMtName, mdMtNameFlag) = MtNameField(name);
        var element = LlvmContext.Null(Llvm.Ptr);
        var storage = Types.Storage(array.ElementType);
        var mdHeader = Llvm.Struct(Llvm.Ptr, Llvm.I64, LlvmContext.Array(Llvm.I64, (ulong)array.Rank), LlvmContext.Array(storage, 0));
        var headerBytes = checked((uint)Types.Target.OffsetOf(mdHeader, 3));
        var reserved = ((uint)array.Rank & 0xFFFFu) | (headerBytes << 16);
        LLVMValueRef Init(LLVMValueRef map, int count) => Llvm.ConstStruct(ExternalGlobal("csrt_Array_MT"), mdMtName,
            Llvm.ConstInt(Llvm.I32, (long)Types.Target.SizeOf(storage)), Llvm.ConstUInt(Llvm.I32, (uint)flags | mdMtNameFlag),
            map, Llvm.ConstInt(Llvm.I32, count), Llvm.ConstUInt(Llvm.I32, reserved) /* reserved = rank | (header_bytes << 16) */,
            LlvmContext.ConstArray(Llvm.Ptr, slots), element);
        var init = Init(LlvmContext.Null(Llvm.Ptr), 0);
        var global = Module.AddGlobal("csrt.mdarraymt." + name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        RegisterTypeMethodTable(global, array);
        NoteArrayInitCandidate(global, array.ElementType);
        _arrayMethodTables[key] = global;
        // The element type, as for one-dimensional arrays: stores into covariant rectangular arrays are checked too.
        element = ArrayElementMethodTable(array.ElementType);
        if (!element.IsNull) Native.LLVMSetInitializer(global, Init(LlvmContext.Null(Llvm.Ptr), 0));
        _mdArrays.Add(new MdArrayTable(name, array, (map, count) => Native.LLVMSetInitializer(global, Init(map, count))));
        return global;
    }

    /// <summary>A name-only method table identifying a library type for Type objects (never instantiated).</summary>
    private LLVMValueRef TypeOnlyMethodTable(INamedTypeSymbol type)
    {
        // Task<T> has its own table, which the tasks of that type carry (ModuleCodeGen.TaskTypes.cs).
        if (IsTypedTask(type) && TaskTypeOf(type) is { } taskType) return TaskMethodTable(taskType, observed: true);
        // The CLR name with type arguments ("System.Collections.Generic.List`1[System.String]"), as
        // Type.ToString prints it; definitions list their parameters ("System.Collections.Generic.List`1[T]").
        // One table per constructed type: List<int> and List<string> are different types for typeof and
        // for the type arguments generic variance compares at run time.
        var name = DescribedName(type);
        var key = "type:" + IdentityKey(CoreLib.Map(TypeSubstitution.EraseTupleNames(type, Compilation)));
        return NameOnlyMethodTable(key, name, type.TypeKind == TypeKind.Interface ? 2 /* CSRT_MT_INTERFACE */ : 0, type);
    }

    /// <summary>The name a method table carries: the CLR name, a generic definition's with its parameters.</summary>
    private static string DescribedName(INamedTypeSymbol type) =>
        IsDef(type) && ChainArguments(type) is { Count: > 0 } parameters
            ? Mangler.MetadataName(type) + "[" + string.Join(",", parameters.Select(p => p.Name)) + "]" : Mangler.MetadataName(type);

    // Unmodified function-pointer Type objects (typeof(delegate*...), FieldType, ParameterType) share one canonical identity
    // across unmanaged calling conventions (Stdcall/Cdecl/SuppressGCTransition/unmanaged) and ref/in/out/ref readonly modifiers,
    // matching .NET reflection semantics (where modifiers exist only on GetModified*Type() wrappers).
    private IFunctionPointerTypeSymbol CanonicalFunctionPointer(IFunctionPointerTypeSymbol fp)
    {
        var unmapped = (IFunctionPointerTypeSymbol)CoreLib.Unmap(TypeSubstitution.EraseTupleNames(fp, Compilation));
        var sig = unmapped.Signature;
        var cc = sig.CallingConvention == System.Reflection.Metadata.SignatureCallingConvention.Default
            ? System.Reflection.Metadata.SignatureCallingConvention.Default
            : System.Reflection.Metadata.SignatureCallingConvention.Unmanaged;
        var retRef = sig.RefKind == RefKind.None ? RefKind.None : RefKind.Ref;
        var needsNormalize = cc != sig.CallingConvention || !sig.UnmanagedCallingConventionTypes.IsEmpty || retRef != sig.RefKind;
        var ps = sig.Parameters;
        if (!needsNormalize)
            foreach (var p in ps)
                if (p.RefKind is not RefKind.None and not RefKind.Ref) { needsNormalize = true; break; }
        if (!needsNormalize) return unmapped;
        var paramTypes = new ITypeSymbol[ps.Length];
        var paramRefs = new RefKind[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            paramTypes[i] = ps[i].Type;
            paramRefs[i] = ps[i].RefKind == RefKind.None ? RefKind.None : RefKind.Ref;
        }
        return Compilation.CreateFunctionPointerTypeSymbol(sig.ReturnType, retRef, [.. paramTypes], [.. paramRefs], cc, []);
    }

    private LLVMValueRef FunctionPointerMethodTable(IFunctionPointerTypeSymbol fp)
    {
        var canonical = CanonicalFunctionPointer(fp);
        var key = "fnptr:" + IdentityKey(canonical);
        var created = !_arrayMethodTables.ContainsKey(key);
        var flags = FunctionPointerMtFlag
            | (canonical.Signature.CallingConvention != System.Reflection.Metadata.SignatureCallingConvention.Default ? UnmanagedFunctionPointerMtFlag : 0);
        var mt = NameOnlyMethodTable(key, ClrName(canonical), flags, canonical);
        if (created) _functionPointerMts.Add((mt, canonical));
        return mt;
    }

    internal LLVMValueRef ArrayInitTable()
    {
        if (_arrayInitTable.IsNull)
            _arrayInitTable = Module.AddGlobal("csharpc.arrayinits", Llvm.Struct(Llvm.I32, Llvm.Ptr), constant: true, linkage: LLVMLinkage.Private);
        return _arrayInitTable;
    }

    private IMethodSymbol? ExplicitParameterlessStructCtor(INamedTypeSymbol st)
    {
        var mapped = CoreLib.TryMap(st) ?? st;
        if (TypeSubstitution.IsOpen(mapped) || mapped.TypeKind != TypeKind.Struct) return null;
        return mapped.GetMembers(".ctor").OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.MethodKind == MethodKind.Constructor && !m.IsStatic && m.Parameters.IsEmpty && !m.IsImplicitlyDeclared);
    }

    private void NoteArrayInitCandidate(LLVMValueRef arrayMt, ITypeSymbol elementType)
    {
        if (elementType is INamedTypeSymbol { TypeKind: TypeKind.Struct } st && ExplicitParameterlessStructCtor(st) is not null)
            _arrayInitCandidates.Add((arrayMt, st));
    }

    private bool EnsureArrayInitMethods()
    {
        if (_arrayInitTable.IsNull) return false;
        var added = false;
        foreach (var (_, st) in _arrayInitCandidates)
        {
            if (_arrayInitWrappers.ContainsKey(st)) continue;
            if (ExplicitParameterlessStructCtor(st) is not { } ctor) continue;
            var fnType = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
            var wrapper = Module.AddFunction("__csharpc_elem_init." + Mangler.Type(st), fnType);
            Native.LLVMSetLinkage(wrapper, LLVMLinkage.Internal);
            Llvm.AddFunctionAttribute(wrapper, "uwtable", 2);
            var target = GetFunction(ctor);
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(wrapper, "entry"));
            b.Call(target.Type, target.Fn, [wrapper.Param(0)]);
            b.RetVoid();
            _arrayInitWrappers[st] = wrapper;
            added = true;
        }
        return added;
    }

    private void FinishArrayInitTable()
    {
        if (_arrayInitTable.IsNull) return;
        var recordType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.I32, Llvm.I32);
        var records = new List<LLVMValueRef>();
        foreach (var (arrayMt, st) in _arrayInitCandidates)
        {
            if (!_arrayInitWrappers.TryGetValue(st, out var wrapper)) continue;
            var elemSize = (uint)Types.Target.SizeOf(Types.Storage(st));
            records.Add(Llvm.ConstStruct(arrayMt, wrapper, Llvm.ConstUInt(Llvm.I32, elemSize), Llvm.ConstUInt(Llvm.I32, 0u)));
        }
        var recordsGlobal = TablePart("csharpc.arrayinit_records", recordType, records);
        Native.LLVMSetInitializer(_arrayInitTable, Llvm.ConstStruct(Llvm.ConstInt(Llvm.I32, records.Count), recordsGlobal));
    }

    private LLVMValueRef NameOnlyMethodTable(string key, string name, int flags, ITypeSymbol type)
    {
        if (_arrayMethodTables.TryGetValue(key, out var existing)) return MarkRuntimeHandle(existing);
        var (typeMtName, typeMtNameFlag) = MtNameField(name, preferRelroFree: true);
        var init = Llvm.ConstStruct(LlvmContext.Null(Llvm.Ptr), typeMtName, Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstUInt(Llvm.I32, (uint)flags | typeMtNameFlag),
            LlvmContext.Null(Llvm.Ptr), Llvm.ConstInt(Llvm.I32, 0), Llvm.ConstInt(Llvm.I32, 0));
        var global = Module.AddGlobal("csrt.typemt." + name, Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Private);
        RegisterTypeMethodTable(global, type);
        return _arrayMethodTables[key] = global;
    }

    private LLVMValueRef ResolveArrayMethodTable(IArrayTypeSymbol array)
    {
        if (!HasArrayElementStorage(array.ElementType))
        {
            var key = (array.IsSZArray ? "metaarray:" : "metamdarray:")
                + IdentityKey(CoreLib.Map(TypeSubstitution.EraseTupleNames(array, Compilation)));
            return NameOnlyMethodTable(key, ClrName(array), 0, array);
        }
        return array.IsSZArray ? ArrayMethodTable(array.ElementType) : MdArrayMethodTable(array);
    }

    private bool HasArrayElementStorage(ITypeSymbol elementType)
    {
        if (elementType.IsReferenceType || elementType is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return true;
        try { _ = Types.Storage(elementType); return true; }
        catch (CompileError) when (elementType is not INamedTypeSymbol { TypeKind: TypeKind.Struct } s || !IsUserType(CoreLib.TryMap(s) ?? s))
        {
            return false;
        }
    }

    /// <summary>
    /// The method table a typeof lookup is made from, before the lookup is known to survive lowering (FunctionCodeGen.TypeObject):
    /// the type is not noted reflection-visible yet.
    /// </summary>
    internal LLVMValueRef TypeMethodTableForLookup(ITypeSymbol type, IOperation at) =>
        IsCanonDependent(type) ? CanonMethodTable : ResolveTypeMethodTable(type, at);

    /// <summary>The method table that identifies a type at runtime (for typeof / Type objects).</summary>
    public LLVMValueRef TypeMethodTable(ITypeSymbol type, IOperation at)
    {
        if (IsCanonDependent(type)) return CanonMethodTable; // shared generic code: the exact table comes from a dictionary
        var mt = ResolveTypeMethodTable(type, at);
        if (_metadataMethodTableDepth == 0)
        {
            NoteReflectionVisibleType(type);
            if (type is INamedTypeSymbol visibleNamed && !visibleNamed.IsUnboundGenericType && !TypeSubstitution.IsOpen(visibleNamed))
                NoteDynamicallyAccessedInstantiation(visibleNamed);
        }
        return mt;
    }

    private LLVMValueRef ResolveTypeMethodTable(ITypeSymbol type, IOperation at)
    {
        LLVMValueRef Builtin(string name)
        {
            var mt = ExternalGlobal(name);
            RegisterTypeMethodTable(mt, type);
            return mt;
        }
        // typeof(List<>): Roslyn's unbound type has error-typed arguments, which substitution and the
        // corelib redirect keep; the generic type definition is what reflection describes.
        if (type is INamedTypeSymbol unbound && (unbound.IsUnboundGenericType || ChainArguments(unbound).Any(a => a.TypeKind == TypeKind.Error)))
            type = unbound.OriginalDefinition;
        // `dynamic` is System.Object in metadata (a property or parameter typed dynamic reflects as Object).
        if (type.TypeKind == TypeKind.Dynamic) type = Compilation.GetSpecialType(SpecialType.System_Object);
        if (BclValueTypes.IsDecimal(type)) return Builtin("csrt_Boxed_Decimal_MT");
        if (BclValueTypes.IsTimeSpan(type)) return Builtin("csrt_Boxed_TimeSpan_MT");
        if (BclValueTypes.IsDateTime(type)) return Builtin("csrt_Boxed_DateTime_MT");
        if (Int128Support.Is128(type)) return Builtin(type.Name == "Int128" ? "csrt_Boxed_Int128_MT" : "csrt_Boxed_UInt128_MT");
        if (TypeMapper.IsSystemStruct(type, "Index")) return IndexRangeMethodTable(isRange: false);
        if (TypeMapper.IsSystemStruct(type, "Range")) return IndexRangeMethodTable(isRange: true);
        if (IsType(type, "System.Threading", "CancellationTokenSource", arity: 0))
            return Builtin("csrt_CancellationTokenSource_MT");
        // typeof(ValueTask) / typeof(CancellationToken): the table their boxes carry (boxed.GetType() == typeof(...), #96).
        if (type is INamedTypeSymbol pointerStruct && IsPointerLibraryStruct(pointerStruct)) return StructMethodTable(pointerStruct);
        // typeof(Task): the table plain tasks carry (the non-generic Task and Task<VoidTaskResult> are one runtime type).
        if (IsType(type, "System.Threading.Tasks", "Task", arity: 0))
            return Builtin("csrt_Task_MT");
        switch (type.SpecialType)
        {
            case SpecialType.System_String: return Builtin("csrt_String_MT");
            case SpecialType.System_Object: return Builtin("csrt_Object_MT");
            case SpecialType.System_ValueType: return Builtin("csrt_ValueType_MT");
            case SpecialType.System_Enum: return Builtin("csrt_Enum_MT");
            case SpecialType.System_Array: return Builtin("csrt_Array_MT");
            case SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt32 or SpecialType.System_UInt64
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Boolean or SpecialType.System_Char
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr:
                return Builtin($"csrt_Boxed_{type.MetadataName}_MT");
        }
        // Memory<T> and ReadOnlyMemory<T>: the table their boxes carry is the one typeof names (GetType() == typeof(...), IsInstanceOfType).
        if (type is INamedTypeSymbol memoryType && TypeMapper.IsMemory(memoryType) && !TypeSubstitution.IsOpen(memoryType) && !memoryType.IsUnboundGenericType)
            return MemoryMethodTable(memoryType);
        if (type is INamedTypeSymbol simdType && FunctionCodeGen.IsSimdStruct(simdType, Types.Target) && !TypeSubstitution.IsOpen(simdType) && !simdType.IsUnboundGenericType
            && FunctionCodeGen.IsSupportedVectorElement(simdType.TypeArguments[0]))
            return SimdMethodTable(simdType);
        // A type parameter of a generic type or generic method (the declared type of a member of an open definition): the Type object of that parameter.
        if (type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type, ContainingSymbol: INamedTypeSymbol parameterOwner } typeParameter)
        {
            var chain = ChainArguments(parameterOwner);
            for (var i = 0; i < chain.Count; i++)
                if (SymbolEqualityComparer.Default.Equals(chain[i], typeParameter)) return GenericParameterMethodTable(parameterOwner, i);
        }
        if (type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method, ContainingSymbol: IMethodSymbol methodOwner } methodParameter)
            return GenericParameterMethodTable(methodOwner.ConstructedFrom, methodParameter.Ordinal);
        return MarkRuntimeHandle(type switch
        {
            // T[] in a member of an open generic definition: an identity only, no instances (like the definition's own table).
            IArrayTypeSymbol array when TypeSubstitution.IsOpen(array.ElementType) =>
                NameOnlyMethodTable("openarray:" + IdentityKey(array), ClrName(array), 0, array),
            IArrayTypeSymbol array => ResolveArrayMethodTable(array),
            IPointerTypeSymbol pointer when !TypeSubstitution.IsOpen(pointer.PointedAtType) =>
                NameOnlyMethodTable("ptr:" + IdentityKey(pointer), ClrName(pointer), 0, pointer),
            IFunctionPointerTypeSymbol fp => FunctionPointerMethodTable(fp),
            INamedTypeSymbol { TypeKind: TypeKind.Enum } e => EnumMethodTable(e),
            // Interfaces: the identity table interface maps refer to, so IsAssignableFrom and `is` agree.
            INamedTypeSymbol { TypeKind: TypeKind.Interface } i when !i.IsUnboundGenericType && !TypeSubstitution.IsOpen(i) => InterfaceMethodTable(i),
            // Delegates: the table delegate instances carry (obj.GetType() == typeof(Func<int>)).
            INamedTypeSymbol { TypeKind: TypeKind.Delegate } d when !d.IsUnboundGenericType && !TypeSubstitution.IsOpen(d) => DelegateMethodTable(d),
            // An anonymous type's instances carry the table of its layout.
            INamedTypeSymbol { IsAnonymousType: true } anonymous when !TypeSubstitution.IsOpen(anonymous) => GetAnonymousLayout(anonymous).MethodTable,
            // Memory<T> and ReadOnlyMemory<T> are handled above; closed ValueTuples carry TupleMethodTable.
            INamedTypeSymbol { IsTupleType: true } tuple when !tuple.IsUnboundGenericType && !TypeSubstitution.IsOpen(tuple) => TupleMethodTable(tuple, null!),
            // Closed generic instantiations (and corelib shadows such as List<int>) use the same method
            // table their instances carry, so typeof(G<int>) == obj.GetType() holds.
            INamedTypeSymbol { TypeKind: TypeKind.Class } c when !c.IsStatic && IsUserType(CoreLib.TryMap(c) ?? c) && !c.IsUnboundGenericType && !TypeSubstitution.IsOpen(c) => GetLayout(c).MethodTable,
            INamedTypeSymbol { TypeKind: TypeKind.Struct } s when IsUserType(CoreLib.TryMap(s) ?? s) && !s.IsUnboundGenericType && !TypeSubstitution.IsOpen(s) => StructMethodTable(s),
            INamedTypeSymbol ex when IsLibraryException(ex) => GetLayout(ex).MethodTable,
            INamedTypeSymbol named => TypeOnlyMethodTable(named.IsUnboundGenericType || TypeSubstitution.IsOpen(named) ? named.OriginalDefinition : named),
            _ => throw CompileError.Unsupported($"typeof({type})", at),
        });
    }
}
