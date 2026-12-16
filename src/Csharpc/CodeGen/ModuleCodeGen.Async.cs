using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// Method tables for iterator objects (docs/10-async.md#iterators). Each element type gets one,
/// with a real interface map — IEnumerable&lt;T&gt;, IEnumerable, IEnumerator&lt;T&gt;, IEnumerator,
/// IDisposable (async: IAsyncEnumerable&lt;T&gt;, IAsyncEnumerator&lt;T&gt;, IAsyncDisposable) — whose
/// slots are small thunks over the iterator runtime (src/runtime/async.c). So foreach, LINQ-style
/// helpers and any code holding an IEnumerable&lt;T&gt; reach iterators through ordinary interface
/// dispatch.
/// </summary>
public sealed partial class ModuleCodeGen
{
    private const int IteratorMethodTableFlag = 4; // CSRT_MT_ITERATOR (src/runtime/csrt.h)
    private readonly Dictionary<(ITypeSymbol Element, bool Async), LLVMValueRef> _iteratorTables =
        new(new IteratorKeyComparer());
    private int _iteratorTableCounter;

    public LLVMValueRef IteratorMethodTable(ITypeSymbol element, bool isAsync)
    {
        if (_iteratorTables.TryGetValue((element, isAsync), out var existing)) return MarkRuntimeHandle(existing);
        var id = _iteratorTableCounter++;

        List<INamedTypeSymbol> interfaces = isAsync
            ?
            [
                Constructed("System.Collections.Generic.IAsyncEnumerable`1", element),
                Constructed("System.Collections.Generic.IAsyncEnumerator`1", element),
                (INamedTypeSymbol)Compilation.GetTypeByMetadataName("System.IAsyncDisposable")!,
            ]
            :
            [
                Compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T).Construct(element),
                Compilation.GetSpecialType(SpecialType.System_Collections_IEnumerable),
                Compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerator_T).Construct(element),
                Compilation.GetSpecialType(SpecialType.System_Collections_IEnumerator),
                Compilation.GetSpecialType(SpecialType.System_IDisposable),
            ];

        var entryType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr);
        List<LLVMValueRef> entries = [];
        foreach (var itf in interfaces)
        {
            var slots = InterfaceSlots(itf).Select(member => IteratorSlot(member, element, id)).ToArray();
            RecordExtraInterfaceSlots(itf, slots);
            var slotsInit = LlvmContext.ConstArray(Llvm.Ptr, slots);
            var table = Module.AddGlobal($"csharpc.iterator{id}.itbl{entries.Count}", Native.LLVMTypeOf(slotsInit), slotsInit,
                constant: true, linkage: LLVMLinkage.Internal);
            Native.LLVMSetUnnamedAddress(table, 2);
            entries.Add(LlvmContext.ConstNamedStruct(entryType, InterfaceMethodTable(itf), table));
        }
        var mapInit = LlvmContext.ConstArray(entryType, [.. entries]);
        var map = Module.AddGlobal($"csharpc.iterator{id}.imap", Native.LLVMTypeOf(mapInit), mapInit, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetUnnamedAddress(map, 2);

        string[] defaults = ["csrt_object_to_string_default", "csrt_object_equals_default", "csrt_object_get_hash_code_default"];
        var vtable = defaults.Select(d => Runtime(d, Llvm.Ptr, Llvm.Ptr).Fn).ToArray();
        var name = $"<{(isAsync ? "async " : "")}iterator of {element.ToDisplayString()}>";
        var (iterMtName, iterMtNameFlag) = MtNameField(name);
        var init = Llvm.ConstStruct(
            ExternalGlobal("csrt_Object_MT"), iterMtName,
            Llvm.ConstInt(Llvm.I32, 48), Llvm.ConstUInt(Llvm.I32, (uint)IteratorMethodTableFlag | iterMtNameFlag),
            map, Llvm.ConstInt(Llvm.I32, entries.Count), Llvm.ConstInt(Llvm.I32, 0),
            LlvmContext.ConstArray(Llvm.Ptr, vtable));
        var mt = Module.AddGlobal($"csharpc.iterator{id}.MT", Native.LLVMTypeOf(init), init, constant: true, linkage: LLVMLinkage.Internal);
        Native.LLVMSetAlignment(mt, 8);
        return _iteratorTables[(element, isAsync)] = mt;
    }

    /// <summary>
    /// csrt_call_catching_void(fn, arg) / csrt_call_catching_ptr(fn, arg, &amp;result): call fn(arg) and
    /// return the managed exception it threw, or null. C can't catch, so the runtime's scheduler
    /// (Task.Run work items) uses these IR helpers; they replace weak fallbacks in src/runtime/async.c.
    /// </summary>
    public void EmitCallCatchingHelpers()
    {
        foreach (var returnsPtr in new[] { false, true })
        {
            var name = returnsPtr ? "csrt_call_catching_ptr" : "csrt_call_catching_void";
            var type = returnsPtr ? Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr, Llvm.Ptr) : Llvm.FunctionType(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
            // May already be declared (by a caller lowered earlier); define it once.
            var fn = Module.GetFunction(name);
            if (!fn.IsNull && Native.LLVMIsDeclaration(fn) == 0) continue;
            if (fn.IsNull) fn = Module.AddFunction(name, type);
            Llvm.AddFunctionAttribute(fn, "uwtable", 2);
            var personality = Runtime("csrt_personality", Llvm.I32).Fn;
            Native.LLVMSetPersonalityFn(fn, personality);
            using var b = new IrBuilder(Llvm);
            b.PositionAtEnd(b.AppendBlock(fn, "entry"));
            // wasm32: a barrier record tells the runtime's first pass that this catches everything
            // (src/runtime/eh.c, "Exception filters"); native targets see the landing pad.
            var barrier = default(LLVMValueRef);
            var frameType = Llvm.Struct(Llvm.Ptr, Llvm.Ptr, Llvm.Ptr);
            var push = Runtime("csrt_eh_push", Llvm.Void, Llvm.Ptr);
            var pop = Runtime("csrt_eh_pop", Llvm.Void, Llvm.Ptr);
            if (Types.Target.IsWasm)
            {
                barrier = b.Alloca(frameType, "eh.barrier");
                b.Store(ExternalGlobal("csrt_eh_barrier"), b.StructGep(frameType, barrier, 1));
                b.Call(push.Type, push.Fn, [barrier]);
            }
            var pad = b.AppendBlock(fn, "lpad");
            b.UnwindDest = pad;
            var calleeType = Llvm.FunctionType(returnsPtr ? Llvm.Ptr : Llvm.Void, Llvm.Ptr);
            var result = b.Call(calleeType, fn.Param(0), [fn.Param(1)]);
            b.UnwindDest = default;
            if (!barrier.IsNull) b.Call(pop.Type, pop.Fn, [barrier]);
            if (returnsPtr) b.Store(result, fn.Param(2));
            b.Ret(LlvmContext.Null(Llvm.Ptr));
            b.PositionAtEnd(pad);
            var lp = b.LandingPad(Llvm.Struct(Llvm.Ptr, Llvm.I32), personality, [LlvmContext.Null(Llvm.Ptr)], cleanup: false);
            if (!barrier.IsNull) b.Call(pop.Type, pop.Fn, [barrier]);
            var beginCatch = Runtime("csrt_begin_catch", Llvm.Ptr, Llvm.Ptr);
            b.Ret(b.Call(beginCatch.Type, beginCatch.Fn, [b.ExtractValue(lp, 0)]));
        }
    }

    private readonly Dictionary<ITypeSymbol, LoweredFunction> _taskRunThunks = new(SymbolEqualityComparer.Default);

    /// <summary>Task.Run(Func&lt;T&gt;) for a non-task T: a per-T thunk the pool calls (see csrt_task_run_thunk).</summary>
    public LoweredFunction TaskRunThunk(ITypeSymbol resultType)
    {
        if (_taskRunThunks.TryGetValue(resultType, out var existing)) return existing;
        var type = Llvm.FunctionType(Llvm.Void, Llvm.Ptr);
        var fn = Module.AddFunction("__csharpc_taskrun_" + _taskRunThunks.Count, type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        var lowered = _taskRunThunks[resultType] = new LoweredFunction(fn, type);
        new FunctionCodeGen(this, null, lowered).EmitTaskRunThunk(resultType);
        return lowered;
    }

    private INamedTypeSymbol Constructed(string metadataName, ITypeSymbol element) =>
        (Compilation.GetTypeByMetadataName(metadataName)
         ?? throw new CompileError("CSLLVM0005", $"reference assemblies lack '{metadataName}'", null)).Construct(element);

    /// <summary>One interface member of an iterator object, as a thunk with the member's signature.</summary>
    private LLVMValueRef IteratorSlot(IMethodSymbol member, ITypeSymbol element, int id)
    {
        var type = FunctionTypeOf(member);
        var fn = Module.AddFunction($"csharpc.iterator{id}.{member.ContainingType.Name}.{member.Name}", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        using var b = new IrBuilder(Llvm);
        b.PositionAtEnd(b.AppendBlock(fn, "entry"));
        var self = fn.Param(0);
        LLVMValueRef Call(string runtime, LLVMTypeRef ret)
        {
            var f = Runtime(runtime, ret, Llvm.Ptr);
            return b.Call(f.Type, f.Fn, [self]);
        }
        switch (member.Name)
        {
            case "GetEnumerator" or "GetAsyncEnumerator":
                b.Ret(Call("csrt_iterator_get_enumerator", Llvm.Ptr));
                break;
            case "MoveNext":
                b.Ret(Call("csrt_iterator_move_next", Llvm.I1));
                break;
            case "MoveNextAsync":
            {
                // ValueTask<bool> is a struct (corelib/Tasks/ValueTaskOfT.cs): one over the iterator's pending task.
                var task = Call("csrt_async_iterator_move_next", Llvm.Ptr);
                var owner = Compilation.GetTypeByMetadataName(CoreLib.Namespace + ".ValueTaskAwait`1")!.Construct(Compilation.GetSpecialType(SpecialType.System_Boolean));
                var ofTask = GetFunction(owner.GetMembers("OfTask").OfType<IMethodSymbol>().Single());
                b.Ret(b.Call(ofTask.Type, ofTask.Fn, [b.Cast(LLVMOpcode.PtrToInt, task, Types.NativeInt)]));
                break;
            }
            case "DisposeAsync":
                b.Ret(Call("csrt_async_iterator_dispose", Llvm.Ptr));
                break;
            case "Dispose":
                Call("csrt_iterator_dispose", Llvm.Void);
                b.RetVoid();
                break;
            case "Reset":
                Call("csrt_iterator_reset", Llvm.Void);
                b.Unreachable();
                break;
            case "get_Current":
            {
                var payload = Call("csrt_iterator_current_ptr", Llvm.Ptr);
                var value = b.Load(Types.Storage(element), payload);
                if (member.ReturnType.SpecialType == SpecialType.System_Object && element.IsValueType)
                    value = BoxInThunk(b, value, element);
                else if (element.SpecialType == SpecialType.System_Boolean)
                    value = b.Cast(LLVMOpcode.Trunc, value, Llvm.I1);
                b.Ret(value);
                break;
            }
            default:
                throw CompileError.Unsupported($"iterator member '{member}'", member);
        }
        return fn;
    }

    /// <summary>Boxes a storage-typed value (non-generic IEnumerator.Current over a value-type iterator).</summary>
    private LLVMValueRef BoxInThunk(IrBuilder b, LLVMValueRef value, ITypeSymbol type)
    {
        LLVMValueRef mt = type switch
        {
            INamedTypeSymbol { TypeKind: TypeKind.Struct } s when IsUserType(s) => StructMethodTable(s),
            INamedTypeSymbol { IsTupleType: true } tuple => TupleMethodTable(tuple, null!),
            INamedTypeSymbol { TypeKind: TypeKind.Enum } e => EnumMethodTable(e),
            { SpecialType: not SpecialType.None } => ExternalGlobal($"csrt_Boxed_{type.MetadataName}_MT"),
            _ => throw CompileError.Unsupported($"non-generic enumeration of an iterator of '{type}'", type),
        };
        NoteConstructed(mt);
        var alloc = Runtime("csrt_alloc", Llvm.Ptr, Llvm.Ptr, Llvm.I64);
        var box = b.Call(alloc.Type, alloc.Fn, [mt, Llvm.ConstInt(Llvm.I64, 8 + (long)Types.Target.SizeOf(Types.Storage(type)))]);
        b.Store(value, b.InBoundsGep(Llvm.I8, box, [Llvm.ConstInt(Llvm.I64, 8)]));
        return box;
    }

    private sealed class IteratorKeyComparer : IEqualityComparer<(ITypeSymbol Element, bool Async)>
    {
        public bool Equals((ITypeSymbol Element, bool Async) x, (ITypeSymbol Element, bool Async) y) =>
            x.Async == y.Async && SymbolEqualityComparer.Default.Equals(x.Element, y.Element);
        public int GetHashCode((ITypeSymbol Element, bool Async) key) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(key.Element), key.Async);
    }
}
