using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// async methods and iterators as LLVM coroutines (switch-resumed lowering — clang's C++20
/// coroutine machinery). The method itself is the coroutine "ramp":
///
///   start:   async:    id = llvm.coro.id; mem = csrt_coro_alloc_task(llvm.coro.size, payload, &promise)
///            iterator: promise = csrt_iterator_new; id = llvm.coro.id; mem = csrt_coro_alloc(llvm.coro.size)
///            hdl = llvm.coro.begin(id, mem)                  (promise: the object the caller gets back)
///            [iterator: initial suspend — the body runs on the first MoveNext()]
///   await t: if (!completed(t)) { csrt_task_on_completed(t, hdl); suspend }  result = t.payload
///   yield v: it.current = v; it.state = 1; suspend (destroy path runs pending finally blocks)
///   return:  task.payload = v; csrt_task_complete(task) / it.state = 2; -> cleanup -> coro.end
///
/// CoroSplit turns this into ramp/resume/destroy functions and moves everything live across a
/// suspend point into the frame, which is a GC object (so references there stay alive).
/// Object layouts (task payload at +56, iterator payload at +48, iterator state at +8) are shared with src/runtime/async.c.
/// </summary>
public sealed partial class FunctionCodeGen
{
    // csrt_Task / csrt_Iterator (src/runtime/async.c): a task's payload follows its eight header
    // words (the last two are the id and the status flags), an iterator's its seven, 8-byte aligned;
    // the iterator state follows the method-table pointer.
    private long TaskPayloadOffset => T.PointerSize == 8 ? 56 : 40;
    private long IteratorPayloadOffset => T.PointerSize == 8 ? 48 : 32;
    private long IteratorStateOffset => (long)T.PointerSize;

    private sealed class CoroutineState
    {
        public required CoroutineKind Kind { get; init; }
        public required ITypeSymbol? ValueType { get; init; }
        public bool IsSyncAsync { get; init; }
        public LLVMValueRef ResultSlot { get; init; }
        public LLVMValueRef CallerFlow { get; init; }
        public ITypeSymbol? ValueTaskResult { get; init; }
        public bool IsValueTask { get; init; }
        public bool UsesPooling { get; init; }
        public LLVMValueRef Id { get; set; }
        public LLVMValueRef Handle { get; set; }
        public LLVMValueRef Promise { get; set; }
        public LLVMBasicBlockRef Cleanup { get; set; }
        public LLVMBasicBlockRef SuspendReturn { get; set; }
        public LLVMBasicBlockRef Complete { get; set; }
        /// <summary>Entered with the escaping exception in <see cref="ExceptionSlot"/>: fault the task / iterator.</summary>
        public LLVMBasicBlockRef Fault { get; set; }
        public LLVMBasicBlockRef Pad { get; set; }
        public LLVMValueRef ExceptionSlot { get; set; }
    }

    private CoroutineState? _coro;

    private LLVMValueRef TokenNone => LlvmContext.Null(L.Token);

    private LoweredFunction CoroIntrinsic(string name, LLVMTypeRef ret, params LLVMTypeRef[] parameters) =>
        _m.Intrinsic(name, ret, parameters);

    private void BeginCoroutine(CoroutineKind kind)
    {
        var method = _method!;
        var isIterator = kind is CoroutineKind.Iterator or CoroutineKind.AsyncIterator;
        var valueType = isIterator
            ? S(Coroutines.IteratorElementType(method, _m.Compilation))
            : Coroutines.AsyncResultType(S(method.ReturnType));
        var valueTaskResult = kind == CoroutineKind.Async ? ValueTaskResultType(S(method.ReturnType)) : null;
        var coro = _coro = new CoroutineState { Kind = kind, ValueType = valueType, ValueTaskResult = valueTaskResult };
        var payloadSize = valueType is null ? 0 : (long)T.Target.SizeOf(T.Storage(valueType));
        // .NET's AsyncMethodBuilder.Start restores the caller's ExecutionContext when the method first
        // returns to it: execution-context changes inside (e.g. setting CultureInfo.CurrentCulture) don't
        // leak out. csrt_tl_flow is csharpc's execution-context flow (src/runtime/threads.c); restoring
        // it whenever the coroutine returns is the same, since resumers restore their own flow afterwards.
        var callerFlow = kind == CoroutineKind.Async ? CallRuntime("csrt_flow_get", L.Ptr, []) : default;
        // async void reports to the current SynchronizationContext (AsyncVoidMethodBuilder): OperationStarted
        // now, OperationCompleted at the end, and an escaping exception is rethrown on that context.
        var isAsyncVoid = kind == CoroutineKind.Async && _fn.Type.ReturnType().IsVoid;
        var voidContext = isAsyncVoid ? CallCoreLib("SynchronizationContextImpl", "AsyncVoidStarted") : default;

        if (kind != CoroutineKind.Async)
        {
            coro.Promise = NewIterator(method, payloadSize, _m.IteratorMethodTable(valueType!, kind == CoroutineKind.AsyncIterator));
            coro.Promise.SetName("iterator");
        }

        var id = CoroIntrinsic("llvm.coro.id", L.Token, L.I32, L.Ptr, L.Ptr, L.Ptr);
        // -g: LLVM 18's coroutine frame debug info (buildFrameDebugInfo) dereferences the promise
        // alloca, so give the coroutine a dummy one, as clang always has a promise.
        var promise = _dbg is not null ? _allocas.Alloca(L.I8, "coro.promise") : LlvmContext.Null(L.Ptr);
        coro.Id = _b.Call(id.Type, id.Fn, [L.ConstInt(L.I32, 16), promise, LlvmContext.Null(L.Ptr), LlvmContext.Null(L.Ptr)], "coro.id");
        var sizeFn = CoroIntrinsic("llvm.coro.size.i64", L.I64);
        var size = _b.Call(sizeFn.Type, sizeFn.Fn, [], "coro.size");
        LLVMValueRef mem;
        if (kind == CoroutineKind.Async)
        {
            // The task and the frame are one object: an async method call allocates once, which
            // matters most for the calls that complete without suspending (no frame is ever resumed).
            var taskSlot = _allocas.Alloca(L.Ptr, "coro.task.slot");
            mem = CallRuntime("csrt_coro_alloc_task", L.Ptr, [L.I64, L.I32, L.Ptr], size, L.ConstInt(L.I32, payloadSize), taskSlot);
            coro.Promise = _b.Load(L.Ptr, taskSlot, "task");
            if (valueType is not null) StampTaskResult(coro.Promise, valueType); // the task is a Task<T> (ModuleCodeGen.TaskTypes.cs)
        }
        else mem = CallRuntime("csrt_coro_alloc", L.Ptr, [L.I64], size);
        var begin = CoroIntrinsic("llvm.coro.begin", L.Ptr, L.Token, L.Ptr);
        coro.Handle = _b.Call(begin.Type, begin.Fn, [coro.Id, mem], "coro.handle");

        var current = _b.InsertBlock;
        coro.SuspendReturn = NewBlock("coro.suspend.ret");
        coro.Cleanup = NewBlock("coro.cleanup");
        coro.Complete = NewBlock(isIterator ? "coro.finished" : "coro.complete");

        _b.PositionAtEnd(coro.SuspendReturn);
        if (kind == CoroutineKind.Async) CallRuntime("csrt_flow_set", L.Void, [L.Ptr], callerFlow);
        var end = CoroIntrinsic("llvm.coro.end", L.I1, L.Ptr, L.I1, L.Token);
        _b.Call(end.Type, end.Fn, [coro.Handle, L.False, TokenNone]);
        if (_fn.Type.ReturnType().IsVoid) _b.RetVoid(); // async void
        else if (coro.ValueTaskResult is { } vtr)
            _b.Ret(CallCoreLibGeneric("ValueTaskAwait`1", Coroutines.UsesPoolingBuilder(method) ? "OfPooledTask" : "OfAsyncTask", [vtr],
                _b.Cast(LLVMOpcode.PtrToInt, coro.Promise, T.NativeInt))); // a struct over the task
        else _b.Ret(coro.Promise);

        _b.PositionAtEnd(coro.Cleanup);
        var free = CoroIntrinsic("llvm.coro.free", L.Ptr, L.Token, L.Ptr);
        _b.Call(free.Type, free.Fn, [coro.Id, coro.Handle]); // frames are GC-managed: nothing to free
        _b.Br(coro.SuspendReturn);

        _b.PositionAtEnd(coro.Complete);
        if (kind == CoroutineKind.Async)
        {
            CallRuntime("csrt_task_complete", L.Void, [L.Ptr], coro.Promise);
            if (isAsyncVoid) CallCoreLib("SynchronizationContextImpl", "AsyncVoidCompleted", voidContext);
        }
        else
            _b.Store(L.ConstInt(L.I32, 2), _b.InBoundsGep(L.I8, coro.Promise, [L.ConstInt(L.I64, IteratorStateOffset)]));
        if (kind == CoroutineKind.AsyncIterator)
            CallRuntime("csrt_async_iterator_finished", L.Void, [L.Ptr], coro.Promise); // MoveNextAsync() -> false
        _b.Br(coro.Cleanup);

        // Exceptions escaping the body (C# semantics): captured into the task (even before the first
        // await), parked for the iterator's MoveNext() caller, or — async void — rethrown on its
        // SynchronizationContext, a process crash without one.
        coro.ExceptionSlot = _allocas.Alloca(L.Ptr, "coro.exn");
        coro.Fault = NewBlock("coro.fault");
        _b.PositionAtEnd(coro.Fault);
        var escaped = _b.Load(L.Ptr, coro.ExceptionSlot, "exn");
        if (isAsyncVoid)
        {
            CallCoreLib("SynchronizationContextImpl", "AsyncVoidFailed", voidContext, escaped); // no context: a crash
            _b.Br(coro.Cleanup);
        }
        else
        {
            var faultFn = kind switch
            {
                CoroutineKind.Async => "csrt_task_fault_async", // OperationCanceledException cancels
                CoroutineKind.Iterator => "csrt_iterator_fault",
                _ => "csrt_async_iterator_fault",
            };
            // An async method that faults: .NET's builder creates its task's box there, which loads the async instrumentation flags.
            if (kind == CoroutineKind.Async) TaskEventSources("Async");
            CallRuntime(faultFn, L.Void, [L.Ptr, L.Ptr], coro.Promise, escaped);
            _b.Br(coro.Cleanup);
        }

        _b.PositionAtEnd(current);
        if (isIterator)
        {
            CallRuntime("csrt_iterator_set_frame", L.Void, [L.Ptr, L.Ptr], coro.Promise, coro.Handle);
            Suspend(coro.Cleanup); // initial suspend: nothing runs until MoveNext()
        }
        // wasm32: the body of an async method catches everything (FunctionCodeGen.Filters.cs).
        if (kind != CoroutineKind.Iterator)
        {
            PushCoroutineBarrier();
            PopCoroutineBarrier(coro.Complete);
            PopCoroutineBarrier(coro.Fault);
        }
    }

    /// <summary>
    /// Lowers an await-free source async method returning Task/Task&lt;T&gt;/ValueTask/ValueTask&lt;T&gt; without
    /// LLVM coroutine intrinsics or csrt_coro_alloc_task: zero heap allocation on normal completion (except
    /// uncached Task&lt;T&gt;), allocating a faulted task only on an escaping exception.
    /// </summary>
    private void BeginSyncAsync()
    {
        var method = _method!;
        var returnType = S(method.ReturnType);
        var valueType = Coroutines.AsyncResultType(returnType);
        var valueTaskResult = ValueTaskResultType(returnType);
        var isValueTask = valueTaskResult is not null || (returnType is INamedTypeSymbol { Name: "ValueTask" } vt
            && vt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks");
        var usesPooling = valueTaskResult is not null && Coroutines.UsesPoolingBuilder(method);
        var payloadSize = valueType is null ? 0 : (long)T.Target.SizeOf(T.Storage(valueType));
        var callerFlow = CallRuntime("csrt_flow_get", L.Ptr, []);
        var resultSlot = valueType is not null ? _allocas.Alloca(T.Storage(valueType), "sync.result") : default;
        var exnSlot = _allocas.Alloca(L.Ptr, "coro.exn");
        var current = _b.InsertBlock;
        var complete = NewBlock("sync.complete");
        var fault = NewBlock("sync.fault");
        var coro = _coro = new CoroutineState
        {
            Kind = CoroutineKind.Async,
            ValueType = valueType,
            IsSyncAsync = true,
            ResultSlot = resultSlot,
            CallerFlow = callerFlow,
            ValueTaskResult = valueTaskResult,
            IsValueTask = isValueTask,
            UsesPooling = usesPooling,
            Complete = complete,
            Fault = fault,
            ExceptionSlot = exnSlot,
        };

        _b.PositionAtEnd(complete);
        CallRuntime("csrt_flow_set", L.Void, [L.Ptr], callerFlow);
        if (valueTaskResult is not null)
        {
            var result = LoadPayload(resultSlot, valueType!);
            _b.Ret(CallCoreLibGeneric("ValueTaskAwait`1", "OfResult", [valueTaskResult], result));
        }
        else if (isValueTask)
            _b.Ret(LlvmContext.Null(L.Ptr));
        else if (valueType is null)
            _b.Ret(CallRuntime("csrt_task_completed_task", L.Ptr, []));
        else
            _b.Ret(CachedOrCompletedTask(LoadPayload(resultSlot, valueType), valueType));

        _b.PositionAtEnd(fault);
        CallRuntime("csrt_flow_set", L.Void, [L.Ptr], callerFlow);
        var escaped = _b.Load(L.Ptr, exnSlot, "exn");
        TaskEventSources("Async");
        var task = CallRuntime("csrt_task_new", L.Ptr, [L.I32], L.ConstInt(L.I32, payloadSize));
        if (valueType is not null) StampTaskResult(task, valueType);
        CallRuntime("csrt_task_fault_async", L.Void, [L.Ptr, L.Ptr], task, escaped);
        if (valueTaskResult is not null)
            _b.Ret(CallCoreLibGeneric("ValueTaskAwait`1", usesPooling ? "OfPooledTask" : "OfTask", [valueTaskResult],
                _b.Cast(LLVMOpcode.PtrToInt, task, T.NativeInt)));
        else
            _b.Ret(task);

        _b.PositionAtEnd(current);
        PushCoroutineBarrier();
        PopCoroutineBarrier(coro.Complete);
        PopCoroutineBarrier(coro.Fault);
    }

    /// <summary>
    /// The coroutine body's catch-all clause. A sync iterator's MoveNext rethrows what escapes the body
    /// (csrt_propagate) and .NET's doesn't catch at all: to the first pass it is no handler, so filters
    /// further out run before the body's finally blocks (src/runtime/eh.c, csrt_eh_iterator_clause).
    /// </summary>
    private LLVMValueRef CoroutineCatchClause =>
        _coro is { Kind: CoroutineKind.Iterator } && !T.Target.IsWasm ? _m.ExternalGlobal("csrt_eh_iterator_clause") : LlvmContext.Null(L.Ptr);

    /// <summary>Catch-all landing pad for code of a coroutine body that no try region protects.</summary>
    private LLVMBasicBlockRef CoroutinePad()
    {
        var coro = _coro!;
        if (!coro.Pad.IsNull) return coro.Pad;
        EnsurePersonality();
        var (savedBlock, savedUnwind, savedHook) = (_b.InsertBlock, _b.UnwindDest, _b.UnwindHook);
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        LLVMValueRef lp;
        if (Traced)
        {
            var target = NewSitePadTarget([CoroutineCatchClause], cleanup: false, "coro.lpad.record");
            coro.Pad = target.Body;
            lp = target.Pad;
        }
        else
        {
            coro.Pad = NewBlock("coro.lpad");
            _b.PositionAtEnd(coro.Pad);
            lp = _b.LandingPad(LandingPadType, _m.Runtime("csrt_personality", L.I32).Fn, [CoroutineCatchClause], cleanup: false);
        }
        _b.Store(CallRuntime("csrt_begin_catch", L.Ptr, [L.Ptr], _b.ExtractValue(lp, 0)), coro.ExceptionSlot);
        _b.Br(coro.Fault);
        _b.PositionAtEnd(savedBlock);
        (_b.UnwindDest, _b.UnwindHook) = (savedUnwind, savedHook);
        return coro.Pad;
    }

    /// <summary>
    /// csrt_iterator_new(payload, clone, args). The arguments are saved so that calling
    /// GetEnumerator() on an enumerable that's already been enumerated can start over.
    /// </summary>
    private LLVMValueRef NewIterator(IMethodSymbol method, long payloadSize, LLVMValueRef methodTable)
    {
        List<(LLVMTypeRef Type, LLVMValueRef Value)> saved = [];
        if (_incomingEnv.Handle != 0) saved.Add((L.Ptr, _incomingEnv));
        else if (_this.Handle != 0) saved.Add((L.Ptr, _this));
        // A C# 14 extension member's receiver comes right after: the clone re-invokes the method with
        // the same signature (ModuleCodeGen.FunctionTypeOf).
        else if (ModuleCodeGen.HasExtensionReceiver(method) && method.ContainingType.ExtensionParameter is { } receiver)
            saved.Add(receiver.RefKind == RefKind.None
                ? (T.Value(S(receiver.Type)), LoadValue(Slots[receiver], S(receiver.Type)))
                : (L.Ptr, Slots[receiver]));
        foreach (var p in method.Parameters)
            saved.Add((T.Value(S(p.Type)), LoadValue(ParameterSpill(p), S(p.Type))));

        // A heap object: its method-table word comes first, the saved arguments after it. Storing them
        // from offset 0 overwrote the header, and the collector then read "method table flags" through
        // an argument value (a crash, or the saved receiver never scanned).
        var argsType = L.Struct([L.Ptr, .. saved.Select(s => s.Type)]);
        LLVMValueRef args = LlvmContext.Null(L.Ptr);
        if (saved.Count > 0)
        {
            args = CallRuntime("csrt_alloc", L.Ptr, [L.Ptr, L.I64], _m.ExternalGlobal("csrt_Object_MT"),
                L.ConstInt(L.I64, (long)T.Target.SizeOf(argsType)));
            for (var i = 0; i < saved.Count; i++)
                _b.Store(saved[i].Value, _b.StructGep(argsType, args, (uint)i + 1));
        }
        var clone = _m.IteratorCloneThunk(method, _fn, argsType, saved.Count);
        return CallRuntime("csrt_iterator_new", L.Ptr, [L.Ptr, L.I32, L.Ptr, L.Ptr], methodTable, L.ConstInt(L.I32, payloadSize), clone, args);
    }

    /// <summary>A parameter's spill slot (generic instantiations key slots by the definition's symbols).</summary>
    private LLVMValueRef ParameterSpill(IParameterSymbol p) =>
        Slots.TryGetValue(p, out var slot) ? slot : Slots.First(kv => kv.Key is IParameterSymbol other && other.Ordinal == p.Ordinal
            && SymbolEqualityComparer.Default.Equals(other.ContainingSymbol.OriginalDefinition, p.ContainingSymbol.OriginalDefinition)).Value;

    /// <summary>suspend; resume continues in a fresh block, destroy goes to <paramref name="onDestroy"/>.</summary>
    private void Suspend(LLVMBasicBlockRef onDestroy, LLVMValueRef? saveToken = null)
    {
        UnlinkEhRecordsForSuspend(); // (CoroSave did, if there is one)
        var suspend = CoroIntrinsic("llvm.coro.suspend", L.I8, L.Token, L.I1);
        var state = _b.Call(suspend.Type, suspend.Fn, [saveToken ?? TokenNone, L.False], "suspend");
        var resume = NewBlock("resume");
        _b.Switch(state, _coro!.SuspendReturn, [(L.ConstInt(L.I8, 0), resume), (L.ConstInt(L.I8, 1), onDestroy)]);
        _b.PositionAtEnd(resume);
        RelinkEhRecordsAfterResume();
    }

    /// <summary>
    /// llvm.coro.save: from here on the coroutine counts as suspended and may be resumed by another
    /// thread (a pool worker completing the awaited task) even before it reaches llvm.coro.suspend.
    /// Must precede handing the frame to anyone who might resume it.
    /// </summary>
    private LLVMValueRef CoroSave()
    {
        if (_coro!.ValueTaskResult is not null && !_coro.Promise.IsNull)
            CallRuntime("csrt_task_mark_suspended", L.Void, [L.Ptr], _coro.Promise);
        UnlinkEhRecordsForSuspend(); // exception filter records (FunctionCodeGen.Filters.cs) stay with the thread
        var save = CoroIntrinsic("llvm.coro.save", L.Token, L.Ptr);
        return _b.Call(save.Type, save.Fn, [_coro.Handle], "coro.save");
    }

    private LLVMValueRef PromisePayload => _b.InBoundsGep(L.I8, _coro!.Promise,
        [L.ConstInt(L.I64, _coro.Kind == CoroutineKind.Async ? TaskPayloadOffset : IteratorPayloadOffset)], "payload");

    /// <summary>`return v;` in an async method: store the result, run finally blocks, complete the task.</summary>
    private void CoroutineReturn(IOperation? value, ControlFlowBranch branch)
    {
        var coro = _coro!;
        if (value is not null)
        {
            var v = EmitValue(value);
            if (coro.Kind == CoroutineKind.Async && coro.ValueType is { } resultType)
                StorePayload(Coerce(v, TypeOf(value), resultType), coro.IsSyncAsync ? coro.ResultSlot : PromisePayload, resultType);
        }
        _b.Br(ThroughFinally(branch, coro.Complete)); // (and out of the trys with filter records)
    }

    /// <summary>`yield return v;`</summary>
    private void EmitYieldReturn(IReturnOperation yieldReturn)
    {
        var coro = _coro ?? throw CompileError.Unsupported("yield return outside an iterator", yieldReturn);
        var elementType = coro.ValueType!;
        var value = yieldReturn.ReturnedValue!;
        var valueType = TypeOf(value);
        var v = Coerce(EmitValue(value), valueType, elementType);
        if (valueType is { IsValueType: true } && elementType.IsReferenceType) v = Box(v, valueType, value);
        StorePayload(v, PromisePayload, elementType);
        _b.Store(L.ConstInt(L.I32, 1), _b.InBoundsGep(L.I8, coro.Promise, [L.ConstInt(L.I64, IteratorStateOffset)]));
        LLVMValueRef? save = null;
        if (coro.Kind == CoroutineKind.AsyncIterator)
        {
            save = CoroSave(); // the consumer may call MoveNextAsync() (resume) on another thread right away
            CallRuntime("csrt_async_iterator_yielded", L.Void, [L.Ptr], coro.Promise); // MoveNextAsync() -> true
        }
        // Dispose() while suspended here destroys the coroutine: run the enclosing finally blocks first.
        Suspend(ThroughFinally(EnclosingFinallyRegions(_currentBlock), coro.Cleanup), save);
    }

    /// <summary>Finally regions around a block, innermost first.</summary>
    private static ImmutableArray<ControlFlowRegion> EnclosingFinallyRegions(BasicBlock? block)
    {
        var result = ImmutableArray.CreateBuilder<ControlFlowRegion>();
        for (var r = block?.EnclosingRegion; r is not null; r = r.EnclosingRegion)
            if (r is { Kind: ControlFlowRegionKind.Try, EnclosingRegion: { Kind: ControlFlowRegionKind.TryAndFinally } tf })
                result.Add(tf.NestedRegions[^1]);
        return result.ToImmutable();
    }

    /// <summary>`await e` on Task / Task&lt;T&gt; / ValueTask(&lt;T&gt;) / configured awaitables / Task.Yield().</summary>
    private LLVMValueRef EmitAwait(IAwaitOperation await)
    {
        var coro = _coro is { Kind: CoroutineKind.Async or CoroutineKind.AsyncIterator } c ? c : throw CompileError.Unsupported("await outside an async method", await);
        var operand = await.Operation;
        var operandType = TypeOf(operand);
        if (IsDynamic(operand.Type)) throw CompileError.Unsupported("awaiting a dynamic value (a dynamically bound GetAwaiter)", await);
        if (ValueTaskResultType(operandType) is { } valueTaskResult) return AwaitValueTask(EmitValue(operand), operandType!, valueTaskResult);
        if (!Coroutines.IsTaskHandleType(operandType))
            return EmitCustomAwait(await, operand, operandType!);

        var task = EmitValue(operand);
        if (Coroutines.IsYieldAwaitable(operandType))
        {
            AwaitYield();
            return default;
        }
        AwaitCompletion(task, AwaitContextRuntime(operand, operandType));
        CallRuntime("csrt_task_throw_if_faulted", L.Void, [L.Ptr], task); // rethrows the original exception
        return TaskResult(task, TypeOf(await));
    }

    /// <summary>
    /// Lowers source `await` on a custom awaitable via Roslyn's GetAwaitExpressionInfo (instance, classic
    /// extension method, or C# 14/15 extension-block GetAwaiter), supporting both runtime awaiters returned
    /// by custom GetAwaiter methods and custom INotifyCompletion / ICriticalNotifyCompletion awaiters.
    /// </summary>
    private LLVMValueRef EmitCustomAwait(IAwaitOperation await, IOperation operand, ITypeSymbol operandType)
    {
        IMethodSymbol? getAwaiter = null;
        IMethodSymbol? isCompletedGetter = null;
        IMethodSymbol? getResult = null;
        if (await.Syntax is AwaitExpressionSyntax awaitSyntax)
        {
            var info = _m.ModelFor(awaitSyntax.SyntaxTree).GetAwaitExpressionInfo(awaitSyntax);
            getAwaiter = info.GetAwaiterMethod;
            isCompletedGetter = info.IsCompletedProperty?.GetMethod;
            getResult = info.GetResultMethod;
        }
        if (getAwaiter is null)
            getAwaiter = operandType.GetMembers("GetAwaiter").OfType<IMethodSymbol>()
                .FirstOrDefault(m => !m.IsStatic && m.Parameters.IsEmpty && m.DeclaredAccessibility == Accessibility.Public);
        if (getAwaiter is null)
            throw CompileError.Unsupported($"awaiting '{operandType}' (custom awaitables)", await);

        var reducedFrom = getAwaiter.ReducedFrom;
        getAwaiter = S(getAwaiter);
        var awaiterType = S(getAwaiter.ReturnType);
        isCompletedGetter ??= awaiterType.GetMembers("get_IsCompleted").OfType<IMethodSymbol>()
            .FirstOrDefault(m => !m.IsStatic && m.Parameters.IsEmpty && m.DeclaredAccessibility == Accessibility.Public);
        getResult ??= awaiterType.GetMembers("GetResult").OfType<IMethodSymbol>()
            .FirstOrDefault(m => !m.IsStatic && m.Parameters.IsEmpty && m.DeclaredAccessibility == Accessibility.Public);
        if (isCompletedGetter is null || getResult is null)
            throw CompileError.Unsupported($"awaiting '{operandType}' (custom awaitables)", await);
        isCompletedGetter = S(isCompletedGetter);
        getResult = S(getResult);

        LLVMValueRef awaiterVal;
        if (reducedFrom is not null || (getAwaiter.IsStatic && getAwaiter.Parameters.Length == 1))
        {
            var extMethod = reducedFrom is not null ? S(reducedFrom) : getAwaiter;
            var extParam = extMethod.Parameters[0];
            var extArg = extParam.RefKind != RefKind.None
                ? AddressOrSpill(operand)
                : Coerce(EmitValue(operand), operandType, S(extParam.Type));
            awaiterVal = EmitUserCall(extMethod, default, true, [], isVirtual: false, extraArgs: [extArg]);
        }
        else if (ModuleCodeGen.HasExtensionReceiver(getAwaiter) && getAwaiter.ContainingType.ExtensionParameter is { } extReceiver)
        {
            var recv = extReceiver.RefKind != RefKind.None
                ? AddressOrSpill(operand)
                : Coerce(EmitValue(operand), operandType, S(extReceiver.Type));
            awaiterVal = EmitUserCall(getAwaiter, recv, true, [], isVirtual: false);
        }
        else if (getAwaiter.ContainingType.TypeKind == TypeKind.Interface)
        {
            awaiterVal = EmitInterfaceCall(getAwaiter, operand, [], [], null);
        }
        else
        {
            var self = operandType.IsValueType ? AddressOrSpill(operand) : EmitValue(operand);
            awaiterVal = EmitUserCall(getAwaiter, self, operandType.IsValueType, [], isVirtual: !operandType.IsValueType, receiver: operand);
        }

        if (Coroutines.IsYieldAwaitable(awaiterType))
        {
            AwaitYield();
            return default;
        }
        if (ValueTaskResultType(awaiterType) is { } valueTaskResult)
            return AwaitValueTask(awaiterVal, awaiterType, valueTaskResult);
        if (Coroutines.IsTaskHandleType(awaiterType))
        {
            AwaitCompletion(awaiterVal, awaiterType.Name.StartsWith("Configured", StringComparison.Ordinal)
                ? "csrt_task_on_completed_no_context" : "csrt_task_on_completed");
            CallRuntime("csrt_task_throw_if_faulted", L.Void, [L.Ptr], awaiterVal);
            return TaskResult(awaiterVal, TypeOf(await));
        }

        LLVMValueRef awaiterSelf;
        if (awaiterType.IsValueType)
        {
            var slot = NewTemp(T.Storage(awaiterType), "awaiter");
            StoreValue(ToStorage(awaiterVal, awaiterType), slot);
            awaiterSelf = slot;
        }
        else
        {
            NullCheck(awaiterVal);
            awaiterSelf = awaiterVal;
        }

        var onCompleted = FindAwaiterOnCompleted(awaiterType);
        if (onCompleted is null)
            throw CompileError.Unsupported($"awaiter '{awaiterType}' does not implement INotifyCompletion", await);

        LLVMValueRef InvokeAwaiter(IMethodSymbol method, LLVMValueRef self, LLVMValueRef[]? extra = null)
        {
            if (method.ContainingType.TypeKind == TypeKind.Interface)
            {
                LLVMValueRef[] ifaceArgs = extra is null ? [self] : [self, .. extra];
                return InterfaceDispatch(method, self, ifaceArgs);
            }
            return EmitUserCall(method, self, selfIsNonNull: true, [], isVirtual: !awaiterType.IsValueType, extraArgs: extra);
        }

        var isCompleted = InvokeAwaiter(isCompletedGetter, awaiterSelf);
        var wait = NewBlock("await.wait");
        var ready = NewBlock("await.ready");
        _b.CondBr(isCompleted, ready, wait);

        _b.PositionAtEnd(wait);
        TaskEventSources("Async");
        var coro = _coro!;
        var actionType = _m.Compilation.GetTypeByMetadataName("System.Action")!;
        var resume = _m.Runtime("csrt_coro_resume", L.Void, L.Ptr);
        var action = NewDelegate(_m.DelegateMethodTable(actionType), coro.Handle, resume.Fn);
        // Roslyn snapshots struct awaiters before calling (Unsafe)OnCompleted, so mutations inside OnCompleted
        // do not affect the value GetResult() observes after resuming.
        var notifySelf = awaiterSelf;
        if (awaiterType.IsValueType)
        {
            notifySelf = NewTemp(T.Storage(awaiterType), "awaiter.notify");
            StoreValue(ToStorage(LoadValue(awaiterSelf, awaiterType), awaiterType), notifySelf);
        }
        var save = CoroSave();
        InvokeAwaiter(onCompleted, notifySelf, [action]);
        Suspend(coro.Cleanup, save);
        _b.Br(ready);

        _b.PositionAtEnd(ready);
        var result = InvokeAwaiter(getResult, awaiterSelf);
        if (getResult.ReturnsVoid) return default;
        if (getResult.RefKind != RefKind.None) return LoadPayload(result, S(getResult.ReturnType));
        return result;
    }

    private IMethodSymbol? FindAwaiterOnCompleted(ITypeSymbol awaiterType)
    {
        var compilation = _m.Compilation;
        foreach (var (typeName, methodName) in new[]
        {
            ("System.Runtime.CompilerServices.ICriticalNotifyCompletion", "UnsafeOnCompleted"),
            ("System.Runtime.CompilerServices.INotifyCompletion", "OnCompleted"),
        })
        {
            var notify = compilation.GetTypeByMetadataName(typeName);
            var ifaceMethod = notify?.GetMembers(methodName).OfType<IMethodSymbol>().FirstOrDefault();
            if (ifaceMethod is null) continue;
            if (awaiterType.TypeKind == TypeKind.Interface)
            {
                if (SymbolEqualityComparer.Default.Equals(awaiterType, notify)
                    || awaiterType.AllInterfaces.Contains(notify!, SymbolEqualityComparer.Default))
                    return ifaceMethod;
                continue;
            }
            if (awaiterType.FindImplementationForInterfaceMember(ifaceMethod) is IMethodSymbol impl)
                return S(impl);
        }
        return null;
    }

    /// <summary>
    /// How an await continues (SynchronizationContext.cs): posted to the captured context, unless the
    /// awaitable is configured not to. A configured awaitable is just the task (TypeMapper), so the
    /// setting is read off the ConfigureAwait call it comes from.
    /// </summary>
    private static string AwaitContextRuntime(IOperation? operand, ITypeSymbol? operandType)
    {
        if (operandType is not INamedTypeSymbol { Name: "ConfiguredTaskAwaitable" or "ConfiguredValueTaskAwaitable" })
            return "csrt_task_on_completed";
        if (operand is null) return "csrt_task_on_completed_no_context"; // IL: library code awaits with ConfigureAwait(false)
        while (operand is IConversionOperation or IParenthesizedOperation)
            operand = operand is IConversionOperation c ? c.Operand : ((IParenthesizedOperation)operand).Operand;
        if (operand is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Arguments: [{ Value.ConstantValue: { HasValue: true, Value: var setting } }] })
        {
            var continueOnCapturedContext = setting switch
            {
                bool b => b,
                int options => (options & 1) != 0, // ConfigureAwaitOptions.ContinueOnCapturedContext
                _ => (bool?)null,
            };
            if (continueOnCapturedContext is { } value) return value ? "csrt_task_on_completed" : "csrt_task_on_completed_no_context";
        }
        return "csrt_task_on_completed_unknown_context";
    }

    /// <summary>T of a ValueTask&lt;T&gt; or ConfiguredValueTaskAwaitable&lt;T&gt; (either name: the library's or its corelib shadow's), else null.</summary>
    internal ITypeSymbol? ValueTaskResultType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named) return null;
        var real = (INamedTypeSymbol)_m.CoreLib.Unmap(named);
        return Coroutines.IsValueTaskOfT(real) && real.Name is "ValueTask" or "ConfiguredValueTaskAwaitable" ? real.TypeArguments[0] : null;
    }

    /// <summary>
    /// `await` of a ValueTask&lt;T&gt; (corelib/Tasks/ValueTaskOfT.cs): a completed one continues at once; otherwise
    /// the coroutine resumes from its task, or from its IValueTaskSource's OnCompleted; then GetResult (which for a
    /// source is the source's GetResult, as in .NET).
    /// </summary>
    internal LLVMValueRef AwaitValueTask(LLVMValueRef awaitable, ITypeSymbol awaitableType, ITypeSymbol resultType)
    {
        var coro = _coro!;
        var value = ((INamedTypeSymbol)_m.CoreLib.Unmap(awaitableType)).Name == "ConfiguredValueTaskAwaitable"
            ? CallCoreLibGeneric("ValueTaskAwait`1", "Unconfigured", [resultType], awaitable)
            : awaitable;
        var wait = NewBlock("await.wait");
        var ready = NewBlock("await.ready");
        _b.CondBr(CallCoreLibGeneric("ValueTaskAwait`1", "IsCompleted", [resultType], value), ready, wait);
        _b.PositionAtEnd(wait);
        TaskEventSources("Async"); // (.NET's builder loads the async instrumentation flags at a suspension)
        var save = CoroSave();
        CallCoreLibGeneric("ValueTaskAwait`1", "OnCompleted", [resultType], value, _b.Cast(LLVMOpcode.PtrToInt, coro.Handle, T.NativeInt));
        Suspend(coro.Cleanup, save);
        _b.Br(ready);
        _b.PositionAtEnd(ready);
        return CallCoreLibGeneric("ValueTaskAwait`1", "GetResult", [resultType], value);
    }

    /// <summary>Task.Yield(): resume on the pool.</summary>
    private void AwaitYield()
    {
        var coro = _coro!;
        TaskEventSources("Async");
        var yieldSave = CoroSave();
        CallRuntime("csrt_async_yield", L.Void, [L.Ptr], coro.Handle);
        Suspend(coro.Cleanup, yieldSave);
    }

    /// <summary>Suspends until <paramref name="task"/> has completed (a completed task continues synchronously).</summary>
    private void AwaitCompletion(LLVMValueRef task, string onCompleted = "csrt_task_on_completed")
    {
        var coro = _coro!;
        var wait = NewBlock("await.wait");
        var ready = NewBlock("await.ready");
        _b.CondBr(CallRuntime("csrt_task_is_completed", L.I1, [L.Ptr], task), ready, wait);
        _b.PositionAtEnd(wait);
        TaskEventSources("Async");
        var awaitSave = CoroSave();
        CallRuntime(onCompleted, L.Void, [L.Ptr, L.Ptr], task, coro.Handle);
        Suspend(coro.Cleanup, awaitSave);
        _b.Br(ready);
        _b.PositionAtEnd(ready);
    }

    /// <summary>Reads a completed task's result (nothing for void / non-generic tasks).</summary>
    internal LLVMValueRef TaskResult(LLVMValueRef task, ITypeSymbol? resultType)
    {
        if (resultType is null || resultType.SpecialType == SpecialType.System_Void) return default;
        // A null task (default(ValueTask<T>)) yields default(T) without calling csrt_task_result_ptr.
        var isNull = _b.ICmp(LLVMIntPredicate.EQ, task, LlvmContext.Null(L.Ptr));
        var fromTask = NewBlock("result.task");
        var join = NewBlock("result.done");
        var entry = _b.InsertBlock;
        _b.CondBr(isNull, join, fromTask);
        _b.PositionAtEnd(fromTask);
        var payload = _b.InBoundsGep(L.I8, task, [L.ConstInt(L.I64, TaskPayloadOffset)]);
        var loaded = LoadPayload(payload, resultType);
        var loadedEnd = _b.InsertBlock;
        _b.Br(join);
        _b.PositionAtEnd(join);
        var phi = _b.Phi(Native.LLVMTypeOf(loaded), "result");
        IrBuilder.AddIncoming(phi, Native.LLVMConstNull(Native.LLVMTypeOf(loaded)), entry);
        IrBuilder.AddIncoming(phi, loaded, loadedEnd);
        return phi;
    }

    /// <summary>Task.FromResult: the shared task .NET keeps for this result (TaskCache.Cached), or a new completed one.</summary>
    internal LLVMValueRef CachedOrCompletedTask(LLVMValueRef value, ITypeSymbol resultType)
    {
        var cached = CallCoreLibGeneric("TaskCache", "Cached", resultType, value);
        var isNull = _b.ICmp(LLVMIntPredicate.EQ, cached, LlvmContext.Null(L.Ptr));
        var fresh = NewBlock("fromresult.new");
        var join = NewBlock("fromresult.done");
        var entry = _b.InsertBlock;
        _b.CondBr(isNull, fresh, join);
        _b.PositionAtEnd(fresh);
        var created = CompletedTask(value, resultType);
        var freshEnd = _b.InsertBlock;
        _b.Br(join);
        _b.PositionAtEnd(join);
        var phi = _b.Phi(L.Ptr, "fromresult");
        IrBuilder.AddIncoming(phi, cached, entry);
        IrBuilder.AddIncoming(phi, created, freshEnd);
        return phi;
    }

    /// <summary>A new, already-completed task holding <paramref name="value"/> (Task.FromResult).</summary>
    internal LLVMValueRef CompletedTask(LLVMValueRef value, ITypeSymbol? resultType)
    {
        if (resultType is null) return CallRuntime("csrt_task_completed_task", L.Ptr, []);
        var task = CallRuntime("csrt_task_new", L.Ptr, [L.I32], L.ConstInt(L.I32, (long)T.Target.SizeOf(T.Storage(resultType))));
        StampTaskResult(task, resultType);
        StorePayload(value, _b.InBoundsGep(L.I8, task, [L.ConstInt(L.I64, TaskPayloadOffset)]), resultType);
        CallRuntime("csrt_task_complete_unpublished", L.Void, [L.Ptr], task);
        return task;
    }

    /// <summary>
    /// TaskCompletionSource&lt;T&gt;.SetResult / TrySetResult (the TCS *is* its task). Set*: throws if the
    /// task already completed; TrySet*: returns false instead and leaves the result untouched.
    /// </summary>
    internal LLVMValueRef SetTaskResult(LLVMValueRef task, LLVMValueRef? value, ITypeSymbol? type, bool tryMode)
    {
        NullCheck(task);
        if (value is null || type is null)
            return tryMode ? CallRuntime("csrt_task_try_complete", L.I1, [L.Ptr], task)
                : CallRuntime("csrt_task_complete", L.Void, [L.Ptr], task);
        var storageType = T.Storage(type);
        var tmp = NewTemp(storageType, "tcs.val");
        _b.Store(ToStorage(value.Value, type), tmp);
        var bytes = L.ConstInt(L.I32, (long)T.Target.SizeOf(storageType));
        var hasRefs = L.ConstInt(L.I1, Optimizations.IsReferenceOrContainsReferences(type) ? 1 : 0);
        return tryMode
            ? CallRuntime("csrt_task_try_complete_with_result", L.I1, [L.Ptr, L.Ptr, L.I32, L.I1], task, tmp, bytes, hasRefs)
            : CallRuntime("csrt_task_complete_with_result", L.Void, [L.Ptr, L.Ptr, L.I32, L.I1], task, tmp, bytes, hasRefs);
    }

    /// <summary>
    /// Body of the Task.Run(Func&lt;T&gt;) thunk for one T: pack = { delegate, task } (stack-allocated
    /// RunThunkCall in runtime/async.c); invoke the delegate and store the result into the task payload.
    /// </summary>
    internal void EmitTaskRunThunk(ITypeSymbol resultType)
    {
        var pack = _fn.Fn.Param(0);
        var del = _b.Load(L.Ptr, pack, "del");
        var task = _b.Load(L.Ptr, _b.InBoundsGep(L.I8, pack, [L.ConstInt(L.I64, (long)T.PointerSize)]), "task");
        var value = InvokeDelegate0(del, T.Value(resultType));
        StorePayload(value, _b.InBoundsGep(L.I8, task, [L.ConstInt(L.I64, TaskPayloadOffset)]), resultType);
        _b.RetVoid();
        Finish();
    }

    /// <summary>Calls a delegate object with no arguments: fn(target), running every entry of a multicast list.</summary>
    internal LLVMValueRef InvokeDelegate0(LLVMValueRef d, LLVMTypeRef returnType)
    {
        NullCheck(d);
        return InvokeDelegate(d, returnType, (target, fn) => _b.Call(L.FunctionType(returnType, L.Ptr), fn, [target]));
    }

    /// <summary>A Task[] / Task&lt;T&gt;[] from an array argument or a params-span collection expression.</summary>
    internal LLVMValueRef TaskArrayArgument(IArgumentOperation argument)
    {
        var value = argument.Value;
        while (value is IConversionOperation { Conversion.IsImplicit: true } c && TypeOf(c.Operand) is IArrayTypeSymbol) value = c.Operand;
        if (value is ICollectionExpressionOperation collection)
        {
            if (collection.Elements.Any(e => e is ISpreadOperation)) throw CompileError.Unsupported("spread elements", collection);
            var objectType = _m.Compilation.GetSpecialType(SpecialType.System_Object);
            var array = NewArray(objectType, L.ConstInt(L.I64, collection.Elements.Length));
            StoreElements(array, objectType, collection.Elements);
            return array;
        }
        if (TypeOf(value) is IArrayTypeSymbol) return EmitValue(value);
        // A params span built by csc (IL: an inline array viewed as ReadOnlySpan<Task>): copied into an
        // object[] of the task references.
        if (TypeOf(value) is INamedTypeSymbol { Name: "ReadOnlySpan" or "Span", TypeArguments: [{ IsReferenceType: true }] } spanType
            && spanType.ContainingNamespace?.ToDisplayString() == "System")
        {
            var span = EmitValue(value);
            var length = _b.Cast(LLVMOpcode.ZExt, SpanLength(span), L.I64);
            var objectType = _m.Compilation.GetSpecialType(SpecialType.System_Object);
            var array = NewArray(objectType, length);
            var first = _b.InBoundsGep(T.ArrayHeader(L.Ptr), array, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), L.ConstInt(L.I64, 0)]);
            var memcpy = _m.Intrinsic("llvm.memcpy.p0.p0.i64", L.Void, L.Ptr, L.Ptr, L.I64, L.I1);
            _b.Call(memcpy.Type, memcpy.Fn, [first, SpanPointer(span), _b.BinOp(LLVMOpcode.Mul, length, L.ConstInt(L.I64, (long)T.PointerSize)), L.False]);
            return array;
        }
        throw CompileError.Unsupported($"task collection of type '{TypeOf(value)}' (use an array)", argument);
    }
}

internal static class LlvmTypeRefExtensions
{
    public static LLVMTypeRef ReturnType(this LLVMTypeRef functionType) => Native.LLVMGetReturnType(functionType);
}
