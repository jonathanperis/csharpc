using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// The CLR's array covariance checks. A string[] is an object[], so a store through an object[] must check
/// the value against the array's real element type (stelem.ref: ArrayTypeMismatchException), and a writable
/// reference to an element (ldelema without `readonly.`, new Span&lt;T&gt;(T[])) needs the element type to be
/// exactly the static one. As in CoreCLR/NativeAOT, only arrays whose static element type has subtypes can
/// be covariant, and the common case is one inline test: the array's method table is its static type's.
/// Anything else (a covariant array, or one the runtime allocated untagged) goes to csrt.c's slow paths.
/// </summary>
public sealed partial class FunctionCodeGen
{
    /// <summary>
    /// Can a T[] (T the static element type) hold an array whose element type is another type, so that
    /// stores and writable element references need checking? Value types, sealed classes (string) and
    /// arrays of those have no other array types they could be.
    /// </summary>
    internal static bool NeedsCovarianceCheck(ITypeSymbol element) => element switch
    {
        { IsReferenceType: false } => false,
        IArrayTypeSymbol array => NeedsCovarianceCheck(array.ElementType),
        // Delegates are sealed, but variance makes Func<string>[] a Func<object>[].
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } d => MayBeVariant(d),
        INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true } => false,
        _ => true,
    };

    private static bool IsNullConstant(LLVMValueRef value) => Native.LLVMIsNull(value) != 0;

    /// <summary>The method table an array of static type <paramref name="arrayType"/> carries when its runtime type is that.</summary>
    private LLVMValueRef StaticArrayMethodTable(IArrayTypeSymbol arrayType) =>
        arrayType.IsSZArray ? SharedHandleOf(SharedHandle.Array, arrayType.ElementType) ?? _m.ArrayMethodTable(arrayType.ElementType) : _m.MdArrayMethodTable(arrayType);

    /// <summary>
    /// `if (array->mt != static T[]'s) slow(...)`: the slow call sits in its own block after the test.
    /// </summary>
    private void IfNotStaticArrayType(LLVMValueRef array, IArrayTypeSymbol arrayType, string helper, LLVMTypeRef[] parameters, params LLVMValueRef[] args)
    {
        var expected = StaticArrayMethodTable(arrayType);
        var mt = _b.Load(L.Ptr, array, "array.mt");
        _m.Facts.MethodTableLoad(mt);
        var slow = NewBlock("array.covariant");
        var done = NewBlock("array.checked");
        var br = _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, mt, expected), done, slow);
        MarkBranchUnlikely(br, trueIsCold: false);
        _b.PositionAtEnd(slow);
        CallRuntime(helper, L.Void, parameters, args);
        _b.Br(done);
        _b.PositionAtEnd(done);
    }

    /// <summary>stelem.ref's check before storing <paramref name="value"/> into a (non-null) array of static type <paramref name="arrayType"/>.</summary>
    internal void ArrayStoreCheck(LLVMValueRef array, IArrayTypeSymbol arrayType, LLVMValueRef value)
    {
        if (!NeedsCovarianceCheck(arrayType.ElementType) || IsNullConstant(value)) return;
        if (arrayType.IsSZArray && _m.IsCanonDependent(arrayType.ElementType)) { SharedArrayStoreCheck(array, value); return; }
        IfNotStaticArrayType(array, arrayType, "csrt_array_store_check", [L.Ptr, L.Ptr], array, value);
    }

    /// <summary>ldelema's (and new Span&lt;T&gt;(T[])'s) check: the (non-null) array's element type is exactly the static one.</summary>
    internal void ArrayExactTypeCheck(LLVMValueRef array, IArrayTypeSymbol arrayType)
    {
        if (!NeedsCovarianceCheck(arrayType.ElementType)) return;
        IfNotStaticArrayType(array, arrayType, "csrt_array_exact_check", [L.Ptr, L.Ptr], array, StaticArrayMethodTable(arrayType));
    }

    /// <summary>A store that needs stelem.ref's check: the array, its static type, and whether a non-array branch may have yielded null.</summary>
    private sealed record CovariantStore(LLVMValueRef Array, IArrayTypeSymbol Type, bool MayBeNull = false);

    private void NullableArrayStoreCheck(LLVMValueRef array, IArrayTypeSymbol arrayType, LLVMValueRef value, bool mayBeNull)
    {
        if (!NeedsCovarianceCheck(arrayType.ElementType) || IsNullConstant(value)) return;
        if (!mayBeNull) { ArrayStoreCheck(array, arrayType, value); return; }
        var nonNull = NewBlock("array.store.nonnull");
        var done = NewBlock("array.store.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, array, LlvmContext.Null(L.Ptr)), done, nonNull);
        _b.PositionAtEnd(nonNull);
        ArrayStoreCheck(array, arrayType, value);
        _b.Br(done);
        _b.PositionAtEnd(done);
    }

    private void NullableArrayExactTypeCheck(LLVMValueRef array, IArrayTypeSymbol arrayType)
    {
        if (!NeedsCovarianceCheck(arrayType.ElementType)) return;
        var nonNull = NewBlock("array.exact.nonnull");
        var done = NewBlock("array.exact.done");
        _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, array, LlvmContext.Null(L.Ptr)), done, nonNull);
        _b.PositionAtEnd(nonNull);
        ArrayExactTypeCheck(array, arrayType);
        _b.Br(done);
        _b.PositionAtEnd(done);
    }

    /// <summary>True when <paramref name="op"/> is the operand of a `ref` expression, even through parentheses (`ref (a[0])`).</summary>
    private static bool IsRefExpressionOperand(IOperation op)
    {
        var parent = op.Syntax.Parent;
        while (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax)
            parent = parent.Parent;
        return parent is Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax;
    }

    /// <summary>
    /// Pre-allocates the array slot for every lvalue capture that has at least one covariant array element
    /// branch so multi-branch captures (including mixed array/non-array ternaries) share one stack slot.
    /// </summary>
    private void PreallocateCapturedArrays(ControlFlowGraph graph, CfgState state)
    {
        static IEnumerable<IFlowCaptureOperation> CapturesIn(IOperation? root)
        {
            if (root is null) yield break;
            foreach (var desc in root.DescendantsAndSelf())
                if (desc is IFlowCaptureOperation cap) yield return cap;
        }
        foreach (var block in graph.Blocks)
        {
            foreach (var op in block.Operations.SelectMany(CapturesIn).Concat(CapturesIn(block.BranchValue)))
            {
                if (!state.LvalueCaptures.Contains(op.Id)) continue;
                if (op.Value is IArrayElementReferenceOperation element && TypeOf(element.ArrayReference) is IArrayTypeSymbol arrayType
                    && NeedsCovarianceCheck(arrayType.ElementType))
                {
                    if (!state.CapturedArrays.ContainsKey(op.Id))
                    {
                        var slot = _allocas.Alloca(L.Ptr, "capture.array");
                        _b.Store(LlvmContext.Null(L.Ptr), slot);
                        state.CapturedArrays[op.Id] = (slot, arrayType);
                    }
                    if (IsRefExpressionOperand(op.Value))
                        state.RefCapturedArrays.Add(op.Id);
                }
            }
        }
    }

    /// <summary>
    /// The address an assignment stores to. An array element whose array may be covariant also yields the
    /// array, to check the value once it is computed (C# evaluates the target's array and index first).
    /// </summary>
    private LLVMValueRef StoreAddress(IOperation target, out CovariantStore? covariant)
    {
        covariant = null;
        if (target is IArrayElementReferenceOperation element && TypeOf(element.ArrayReference) is IArrayTypeSymbol arrayType
            && NeedsCovarianceCheck(arrayType.ElementType))
        {
            var address = ElementAddress(element, out var array);
            covariant = new CovariantStore(array, arrayType);
            return address;
        }
        if (target is IFlowCaptureReferenceOperation capture && _cfg!.LvalueCaptures.Contains(capture.Id))
        {
            var address = CaptureAddress(capture);
            if (_cfg.CapturedArrays.TryGetValue(capture.Id, out var captured))
            {
                var array = _b.Load(L.Ptr, captured.Slot);
                // `(c ? ref a[0] : ref b[0]) = val`: evaluating `ref a[0]` requires ldelema's exact-type check.
                if (_cfg.RefCapturedArrays.Contains(capture.Id)) NullableArrayExactTypeCheck(array, captured.Type);
                else covariant = new CovariantStore(array, captured.Type, MayBeNull: true);
            }
            return address;
        }
        return AddressOf(target);
    }

    /// <summary>ldelema: a writable reference to an element (ref locals, ref/out arguments, ref returns).</summary>
    private LLVMValueRef WritableElementAddress(IArrayElementReferenceOperation element)
    {
        var address = ElementAddress(element, out var array);
        if (TypeOf(element.ArrayReference) is IArrayTypeSymbol arrayType) ArrayExactTypeCheck(array, arrayType);
        return address;
    }

    /// <summary>Writable ref consumption of an lvalue capture: enforces exact-type check on captured covariant array elements.</summary>
    private LLVMValueRef WritableCaptureAddress(IFlowCaptureReferenceOperation capture)
    {
        var address = CaptureAddress(capture);
        if (_cfg!.CapturedArrays.TryGetValue(capture.Id, out var captured))
            NullableArrayExactTypeCheck(_b.Load(L.Ptr, captured.Slot), captured.Type);
        return address;
    }

    /// <summary>`readonly. ldelema` (ref readonly locals and returns, `in` arguments): no exact-type check.</summary>
    private LLVMValueRef ReadOnlyAddressOf(IOperation target) => target switch
    {
        IArrayElementReferenceOperation element => ElementAddress(element),
        IFlowCaptureReferenceOperation c when _cfg!.LvalueCaptures.Contains(c.Id) => CaptureAddress(c),
        _ => AddressOf(target),
    };

    /// <summary>
    /// The address an lvalue capture holds (`a[i] = c ? x : y`, `a[i] ??= v`, `c ? ref a[i] : ref b[j]`).
    /// A covariance-checked element remembers its array in a shared slot; non-array branches clear that slot.
    /// </summary>
    private LLVMValueRef CaptureLvalueAddress(IFlowCaptureOperation lvalue)
    {
        if (lvalue.Value is IArrayElementReferenceOperation element && TypeOf(element.ArrayReference) is IArrayTypeSymbol arrayType
            && NeedsCovarianceCheck(arrayType.ElementType))
        {
            var address = ElementAddress(element, out var array);
            if (!_cfg!.CapturedArrays.TryGetValue(lvalue.Id, out var captured))
                captured = _cfg.CapturedArrays[lvalue.Id] = (_allocas.Alloca(L.Ptr, "capture.array"), arrayType);
            if (IsRefExpressionOperand(lvalue.Value))
                _cfg.RefCapturedArrays.Add(lvalue.Id);
            _b.Store(array, captured.Slot);
            return address;
        }
        if (_cfg!.CapturedArrays.TryGetValue(lvalue.Id, out var arraySlot))
            _b.Store(LlvmContext.Null(L.Ptr), arraySlot.Slot);
        return AddressOrSpill(lvalue.Value);
    }
}
