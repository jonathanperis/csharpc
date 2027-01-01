using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>Type facts used for performance decisions (see benchmarks/RESULTS.md).</summary>
internal static class Optimizations
{
    /// <summary>
    /// -Os / -Oz: mark every function defined in the module (user code and the LTO-linked runtime)
    /// optsize (+ minsize for -Oz), the attributes clang uses, so inlining, unrolling and the backend
    /// all favor code size.
    /// </summary>
    public static void MarkOptimizeForSize(LlvmModule module, LlvmContext llvm, bool minimize)
    {
        for (var fn = Native.LLVMGetFirstFunction(module.Ref); fn.Handle != 0; fn = Native.LLVMGetNextFunction(fn))
        {
            if (Native.LLVMIsDeclaration(fn) != 0) continue;
            llvm.AddFunctionAttribute(fn, "optsize");
            if (minimize) llvm.AddFunctionAttribute(fn, "minsize");
        }
    }

    /// <summary>
    /// Programs with coroutines (async methods, iterators): prevents inlining into coroutines any function that puts the address of one
    /// of its own stack slots into an aggregate value, the way `new ReadOnlySpan&lt;char&gt;(ref separator)` does in string.Split(char)'s IL.
    /// Inlined into a coroutine before CoroSplit, such a slot carries the inliner's lifetime markers, so LLVM's coroutine frame builder
    /// keeps it on the stack when its lifetime does not cross a suspension; but the span holding its address is a plain SSA value, which
    /// it does not count as an escape, and LICM hoists that span out of the loop, across the await: spilled to the frame and reloaded
    /// after the resume, it points into the stack of the call that started the coroutine (`s.Split(' ')` after an `await` in a loop
    /// returned the whole string). Not inlined into the coroutine, the slot lives in the callee's own frame; synchronous callers still
    /// inline normally unless a direct stack-address-aggregate callee has non-direct-call uses. Returns how many call sites/functions were marked.
    /// </summary>
    public static int KeepStackAddressAggregatesOutOfInliner(LlvmModule module, LlvmContext llvm)
    {
        static bool FlowsIntoAggregate(LLVMValueRef value, int depth)
        {
            for (var use = Native.LLVMGetFirstUse(value); use != 0; use = Native.LLVMGetNextUse(use))
            {
                var user = Native.LLVMGetUser(use);
                if (Native.LLVMIsAInstruction(user).Handle == 0) continue;
                var opcode = Native.LLVMGetInstructionOpcode(user);
                if (opcode == LLVMOpcode.InsertValue) return true;
                if (opcode == LLVMOpcode.GetElementPtr && depth < 4 && FlowsIntoAggregate(user, depth + 1)) return true;
            }
            return false;
        }
        var coroId = Native.LLVMGetNamedFunction(module.Ref, "llvm.coro.id");
        if (coroId.Handle == 0) return 0;
        var coroFns = new HashSet<nint>();
        for (var use = Native.LLVMGetFirstUse(coroId); use != 0; use = Native.LLVMGetNextUse(use))
        {
            var user = Native.LLVMGetUser(use);
            if (Native.LLVMIsAInstruction(user).Handle == 0) continue;
            var op = Native.LLVMGetInstructionOpcode(user);
            if (op is LLVMOpcode.Call or LLVMOpcode.Invoke && Native.LLVMGetCalledValue(user).Handle == coroId.Handle)
                coroFns.Add(Native.LLVMGetBasicBlockParent(Native.LLVMGetInstructionParent(user)).Handle);
        }
        if (coroFns.Count == 0) return 0;

        var noinline = Native.LLVMGetEnumAttributeKindForName("noinline", 8);
        var alwaysinline = Native.LLVMGetEnumAttributeKindForName("alwaysinline", 12);
        var noinlineAttr = Native.LLVMCreateEnumAttribute(llvm.Ref, noinline, 0);
        var stackAggFns = new HashSet<nint>();
        var reachesStackAgg = new HashSet<nint>();
        var worklist = new Queue<LLVMValueRef>();
        for (var fn = Native.LLVMGetFirstFunction(module.Ref); fn.Handle != 0; fn = Native.LLVMGetNextFunction(fn))
        {
            if (Native.LLVMIsDeclaration(fn) != 0 || Native.LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, alwaysinline).Handle != 0
                || Native.LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, noinline).Handle != 0) continue;
            var entry = Native.LLVMGetFirstBasicBlock(fn);
            var found = false;
            for (var inst = Native.LLVMGetFirstInstruction(entry); inst.Handle != 0 && !found; inst = Native.LLVMGetNextInstruction(inst))
                found = Native.LLVMIsAAllocaInst(inst).Handle != 0 && FlowsIntoAggregate(inst, 0);
            if (!found) continue;
            stackAggFns.Add(fn.Handle);
            reachesStackAgg.Add(fn.Handle);
            worklist.Enqueue(fn);
        }

        // Scope noinline to call sites inside coroutines (propagating backward through non-coroutine callers),
        // keeping synchronous callers eligible for inlining. Fall back to function-level noinline only when a
        // stack-address-aggregate callee has non-direct-call uses that could bypass call-site tagging.
        var marked = 0;
        var markedCallSites = new HashSet<nint>();
        while (worklist.Count > 0)
        {
            var fn = worklist.Dequeue();
            var isDirectStackAgg = stackAggFns.Contains(fn.Handle);
            var needsFnNoinline = false;
            for (var use = Native.LLVMGetFirstUse(fn); use != 0; use = Native.LLVMGetNextUse(use))
            {
                var user = Native.LLVMGetUser(use);
                if (Native.LLVMIsAInstruction(user).Handle == 0)
                {
                    if (isDirectStackAgg) needsFnNoinline = true;
                    continue;
                }
                var op = Native.LLVMGetInstructionOpcode(user);
                if (op is not (LLVMOpcode.Call or LLVMOpcode.Invoke) || Native.LLVMGetCalledValue(user).Handle != fn.Handle)
                {
                    if (isDirectStackAgg) needsFnNoinline = true;
                    continue;
                }
                var caller = Native.LLVMGetBasicBlockParent(Native.LLVMGetInstructionParent(user));
                if (coroFns.Contains(caller.Handle))
                {
                    if (markedCallSites.Add(user.Handle))
                    {
                        Native.LLVMAddCallSiteAttribute(user, uint.MaxValue, noinlineAttr);
                        marked++;
                    }
                    continue;
                }
                if (Native.LLVMGetEnumAttributeAtIndex(caller, uint.MaxValue, noinline).Handle == 0 && reachesStackAgg.Add(caller.Handle))
                    worklist.Enqueue(caller);
            }
            if (needsFnNoinline && Native.LLVMGetEnumAttributeAtIndex(fn, uint.MaxValue, noinline).Handle == 0)
            {
                llvm.AddFunctionAttribute(fn, "noinline");
                marked++;
            }
        }
        return marked;
    }

    /// <summary>
    /// ABI and aliasing facts for calls into csrt (C):
    ///  * small integers in the csrt API are all unsigned (bool, uint8_t, uint16_t), and the SysV
    ///    ABI makes the *caller* extend them — clang-compiled callees rely on it — so mark them zeroext;
    ///  * allocation helpers return fresh, non-null memory (noalias + nonnull), which lets LLVM keep
    ///    values in registers across them and drop null checks on new objects when the runtime
    ///    isn't LTO-linked (with runtime LTO, the definitions are visible anyway);
    ///  * verified pure / read-only helpers carry nounwind / willreturn / memory(...) attributes so
    ///    GVN and LICM can hoist or CSE them without runtime LTO (csrt_type_from_mt is only nounwind:
    ///    it allocates, mutates s_types, spin-waits, and aborts past 4096 types).
    /// </summary>
    public static void AnnotateRuntimeDeclaration(LlvmContext llvm, LLVMValueRef fn, LLVMTypeRef ret, LLVMTypeRef[] parameters)
    {
        static bool IsSmallInt(LLVMTypeRef t) => t.IsInteger && t.IntWidth < 32;
        if (IsSmallInt(ret)) llvm.AddAttributeAt(fn, 0, "zeroext");
        for (var i = 0; i < parameters.Length; i++)
            if (IsSmallInt(parameters[i])) llvm.AddAttributeAt(fn, (uint)i + 1, "zeroext");
        var name = Native.TakeName(fn);
        if (s_allocators.Contains(name))
        {
            llvm.AddAttributeAt(fn, 0, "noalias");
            llvm.AddAttributeAt(fn, 0, "nonnull");
        }
        else if (s_pureHelpers.Contains(name))
        {
            llvm.AddFunctionAttribute(fn, "nounwind");
            llvm.AddFunctionAttribute(fn, "willreturn");
            llvm.AddFunctionAttribute(fn, "memory", 0); // memory(none)
        }
        else if (s_readOnlyHelpers.Contains(name))
        {
            llvm.AddFunctionAttribute(fn, "nounwind");
            llvm.AddFunctionAttribute(fn, "willreturn");
            llvm.AddFunctionAttribute(fn, "memory", 0b01_01_01); // memory(read)
        }
        else if (name == "csrt_type_from_mt")
        {
            llvm.AddFunctionAttribute(fn, "nounwind");
        }
    }

    private static readonly HashSet<string> s_allocators =
        ["csrt_alloc", "csrt_new_array", "csrt_new_array_primitive", "csrt_alloc_noclear",
         "csrt_new_array_primitive_noclear", "csrt_span_to_array", "csrt_span_to_array_primitive"];

    private static readonly HashSet<string> s_pureHelpers = ["csrt_pointer_hash"];

    private static readonly HashSet<string> s_readOnlyHelpers = ["csrt_string_equals", "csrt_type_is_mt"];

    /// <summary>
    /// Value types whose storage contains no managed object references (primitives, enums, and unmanaged structs such as
    /// Guid, Half, Int128, and Vector128&lt;T&gt;), so containers and union layouts of them can skip GC reference tracking.
    /// Open type parameters return false so generic/shared-generic code never assumes a type parameter is reference-free.
    /// </summary>
    public static bool HoldsNoReferences(ITypeSymbol type) =>
        type is not ITypeParameterSymbol && !TypeSubstitution.IsOpen(type) && !IsReferenceOrContainsReferences(type);

    private static bool IsPrimitiveNoReferences(ITypeSymbol type) => type switch
    {
        { SpecialType: SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr } => true,
        { TypeKind: TypeKind.Enum } => true,
        _ when BclValueTypes.IsDecimal(type) || BclValueTypes.IsTicks(type) => true, // plain bits (BclValueTypes)
        _ => false,
    };

    /// <summary>
    /// RuntimeHelpers.IsReferenceOrContainsReferences&lt;T&gt;(): reference types, and structs with a
    /// reference-typed field at any depth. Reference assemblies keep a placeholder field of type object in
    /// library structs that hold references, so library structs answer as in .NET too.
    /// </summary>
    public static bool IsReferenceOrContainsReferences(ITypeSymbol type) => IsReferenceOrContainsReferences(type, 0);

    private static bool IsReferenceOrContainsReferences(ITypeSymbol type, int depth)
    {
        if (IsPrimitiveNoReferences(type) || type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return false;
        if (type is ITypeParameterSymbol || !type.IsValueType || depth > 32) return true;
        if (TypeMapper.IsSpan(type) || TypeMapper.IsMemory(type)) return true; // { reference or pointer, length }; Memory<T> holds its owner object
        return type.GetMembers().OfType<IFieldSymbol>()
            .Any(f => !f.IsStatic && !f.IsConst && (f.RefKind != RefKind.None || (!f.IsFixedSizeBuffer && IsReferenceOrContainsReferences(f.Type, depth + 1))));
    }
}
