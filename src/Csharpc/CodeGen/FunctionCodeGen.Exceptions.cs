using System.Collections.Immutable;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// Exception handling (docs/adr/0005-exceptions.md). Zero-cost, table-driven, Itanium ABI:
///
///  * Calls inside a try region are emitted as `invoke`s whose unwind edge goes to that region's
///    landing pad (IrBuilder.UnwindDest). Code outside try regions uses plain calls.
///  * Each try region R gets one `landingpad { ptr, i32 }` carrying a catch clause per handler of R
///    *and of every enclosing try in this function* (type-info = the catch type's method table,
///    null = catch-all), plus `cleanup`. csrt_personality matches clauses in the search phase.
///  * The landing pad unwraps the exception (csrt_begin_catch) into R's slot and jumps to R's
///    dispatch: test handlers in order (type test; for a `when` clause, whether the first pass
///    chose it — filters are functions of their own, FunctionCodeGen.Filters.cs), enter the first
///    match; otherwise run R's finally (if any) and move on to the enclosing try's dispatch, or
///    propagate out of the function.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private readonly Dictionary<ControlFlowRegion, LLVMBasicBlockRef> _landingPads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ControlFlowRegion, LLVMBasicBlockRef> _dispatch = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ControlFlowRegion, LLVMValueRef> _exceptionSlots = new(ReferenceEqualityComparer.Instance);
    private BasicBlock? _currentBlock;
    private bool _hasPersonality;

    private LLVMTypeRef LandingPadType => L.Struct(L.Ptr, L.I32);

    /// <summary>Marks a conditional branch to a cold throw/failure block with LLVM !prof branch_weights (1 / 2000).</summary>
    internal void MarkBranchUnlikely(LLVMValueRef branch, bool trueIsCold = true) =>
        Native.LLVMSetMetadata(branch, _m.ProfMetadataKind, _m.BranchWeightsUnlikely(trueIsCold));

    // ======================================================================================
    // Region queries
    // ======================================================================================

    private bool IsProtectedTry(ControlFlowRegion region) =>
        region.Kind == ControlFlowRegionKind.Try
        && region.EnclosingRegion?.Kind switch
        {
            ControlFlowRegionKind.TryAndCatch => true,
            ControlFlowRegionKind.TryAndFinally => !IsNoOpFinally(region.EnclosingRegion),
            _ => false,
        };

    /// <summary>
    /// Innermost try region of the graph being lowered that protects code in <paramref name="region"/>.
    /// Never looks past the graph's root: a lambda's graph must not see the enclosing method's trys.
    /// </summary>
    private ControlFlowRegion? ProtectingTry(ControlFlowRegion? region)
    {
        var root = _cfg?.Graph.Root;
        for (var r = region; r is not null && !ReferenceEquals(r, root); r = r.EnclosingRegion)
            if (IsProtectedTry(r)) return r;
        return null;
    }

    private readonly Dictionary<ControlFlowRegion, bool> _noOpFinally = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A try/finally whose finally provably does nothing: the one Roslyn wraps around foreach over
    /// an array, a string or a span, whose enumerator's Dispose is a no-op here (array enumerators
    /// are never IDisposable). Its try needs no landing pad, so calls in the loop body stay plain
    /// calls and LLVM doesn't have to carry finally state around the loop; exceptions go straight
    /// to the enclosing handler, which is what running the empty finally would amount to.
    /// </summary>
    private bool IsNoOpFinally(ControlFlowRegion tryAndFinally)
    {
        if (_noOpFinally.TryGetValue(tryAndFinally, out var known)) return known;
        var finallyRegion = tryAndFinally.NestedRegions.First(r => r.Kind == ControlFlowRegionKind.Finally);
        var graph = _cfg!.Graph;
        HashSet<CaptureId> nullCaptures = [];

        // Side-effect-free values: capture references, reference/identity conversions, null tests.
        bool Pure(IOperation op) => op switch
        {
            IFlowCaptureReferenceOperation or ILocalReferenceOperation => true,
            IConversionOperation c when c.Conversion.IsIdentity || c.Conversion.IsReference => Pure(c.Operand),
            IIsNullOperation n => Pure(n.Operand),
            _ => false,
        };
        // Mirrors EmitInvocation / EmitInterfaceCall: these Dispose calls emit nothing (not even the
        // receiver): span enumerators, and CharEnumerator (an intrinsic) also through IDisposable.
        bool NoOpDispose(IInvocationOperation inv)
        {
            if (inv is not { TargetMethod.Name: "Dispose", Arguments.IsEmpty: true, Instance: { } instance }) return false;
            if (TypeMapper.IsSpanEnumerator(TypeOf(instance)) || IsArrayEnumeratorDispose(inv)) return true;
            var method = S(inv.TargetMethod);
            if (method.ContainingType.TypeKind == TypeKind.Interface)
                method = TypeOf(ConcreteReceiver(instance)) is { TypeKind: TypeKind.Class } type
                    ? type.FindImplementationForInterfaceMember(method) as IMethodSymbol : null;
            return method is not null && !_m.IsUserMethod(method) && method.ContainingType.ToDisplayString() == "System.CharEnumerator";
        }
        bool NoOp(IOperation op)
        {
            switch (op)
            {
                // `enumerator as IDisposable` of an array enumerator is null (EmitConversion).
                case IFlowCaptureOperation { Value: IConversionOperation c } capture when TryArrayEnumerator(c.Operand, out _):
                    nullCaptures.Add(capture.Id);
                    return true;
                case IFlowCaptureOperation capture: return Pure(capture.Value);
                case IExpressionStatementOperation e: return NoOp(e.Operation);
                case IInvocationOperation inv: return NoOpDispose(inv);
                default: return false;
            }
        }
        static bool KnownNull(IOperation op, HashSet<CaptureId> nulls) =>
            op is IIsNullOperation { Operand: IFlowCaptureReferenceOperation r } && nulls.Contains(r.Id);

        // Walk what can actually run, from the finally's entry to its exit.
        var result = true;
        var seen = new HashSet<int>();
        var work = new Stack<BasicBlock>([graph.Blocks[finallyRegion.FirstBlockOrdinal]]);
        while (result && work.TryPop(out var block))
        {
            if (!seen.Add(block.Ordinal)) continue;
            if (block.Ordinal < finallyRegion.FirstBlockOrdinal || block.Ordinal > finallyRegion.LastBlockOrdinal) { result = false; break; }
            if (!block.Operations.All(NoOp)) { result = false; break; }
            var successors = new List<ControlFlowBranch?>();
            if (block.BranchValue is { } value && block.ConditionKind != ControlFlowConditionKind.None)
            {
                if (KnownNull(value, nullCaptures)) // the IsNull test is always true
                    successors.Add(block.ConditionKind == ControlFlowConditionKind.WhenTrue ? block.ConditionalSuccessor : block.FallThroughSuccessor);
                else if (Pure(value)) successors.AddRange([block.ConditionalSuccessor, block.FallThroughSuccessor]);
                else { result = false; break; }
            }
            else if (block.BranchValue is not null) { result = false; break; }
            else successors.Add(block.FallThroughSuccessor);
            foreach (var branch in successors)
            {
                if (branch is null) continue;
                if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling) continue; // end of the finally
                if (branch.Semantics != ControlFlowBranchSemantics.Regular || branch.Destination is null) { result = false; break; }
                work.Push(branch.Destination);
            }
        }
        return _noOpFinally[tryAndFinally] = result;
    }

    /// <summary>The try enclosing the whole try/catch or try/finally statement that <paramref name="tryRegion"/> belongs to.</summary>
    private ControlFlowRegion? OuterTry(ControlFlowRegion tryRegion) => ProtectingTry(tryRegion.EnclosingRegion!.EnclosingRegion);

    /// <summary>Catch handlers (Catch or FilterAndHandler regions) of a TryAndCatch, in source order.</summary>
    private static IEnumerable<ControlFlowRegion> Handlers(ControlFlowRegion tryAndCatch) =>
        tryAndCatch.NestedRegions.Where(r => r.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler);

    /// <summary>The handler a block belongs to (a Catch region, or the FilterAndHandler for filter + handler).</summary>
    private static ControlFlowRegion? HandlerOf(BasicBlock? block)
    {
        for (var r = block?.EnclosingRegion; r is not null; r = r.EnclosingRegion)
        {
            if (r.Kind == ControlFlowRegionKind.Filter) return r.EnclosingRegion;
            if (r.Kind == ControlFlowRegionKind.Catch)
                return r.EnclosingRegion?.Kind == ControlFlowRegionKind.FilterAndHandler ? r.EnclosingRegion : r;
        }
        return null;
    }

    private bool IsCatchAll(ITypeSymbol? type) => IsCatchAllType(type is null ? null : S(type));

    private static bool IsCatchAllType(ITypeSymbol? type) =>
        type is null or { SpecialType: SpecialType.System_Object }
        || (type is INamedTypeSymbol { MetadataName: "Exception" } t && t.ContainingNamespace?.ToDisplayString() == "System");

    private LLVMValueRef ExceptionSlot(ControlFlowRegion region)
    {
        if (!_exceptionSlots.TryGetValue(region, out var slot))
            _exceptionSlots[region] = slot = _allocas.Alloca(L.Ptr, "exn");
        return slot;
    }

    // ======================================================================================
    // Per-block setup (called by LowerCfg)
    // ======================================================================================

    private void BeginBlock(BasicBlock block)
    {
        _currentBlock = block;
        if (_filterRegion is not null)
        {
            (_b.UnwindDest, _b.UnwindHook, _b.MayThrow) = (FilterCatchAllPad(), null, _m.MayThrowDelegate);
            EnableTraceHook();
            return;
        }
        var tryRegion = ProtectingTry(block.EnclosingRegion);
        _b.UnwindDest = tryRegion is not null ? LandingPad(tryRegion) : _coro is not null ? CoroutinePad() : default;
        _b.MayThrow = _m.MayThrowDelegate;
        EnableTraceHook();
    }

    private void EndCfg()
    {
        _b.UnwindDest = default;
        _b.UnwindHook = null;
        _currentBlock = null;
    }

    // ======================================================================================
    // Landing pads and dispatch
    // ======================================================================================

    private LLVMBasicBlockRef LandingPad(ControlFlowRegion tryRegion)
    {
        if (_landingPads.TryGetValue(tryRegion, out var pad)) return pad;
        EnsurePersonality();

        // Clauses for this try and every enclosing try (innermost first) so the search phase sees all handlers.
        List<LLVMValueRef> clauses = [];
        for (var t = tryRegion; t is not null; t = OuterTry(t))
            if (t.EnclosingRegion!.Kind == ControlFlowRegionKind.TryAndCatch)
                foreach (var handler in Handlers(t.EnclosingRegion))
                    clauses.Add(handler.Kind == ControlFlowRegionKind.FilterAndHandler || IsSharedCatch(handler) ? EhTryOf(t).ClauseOf(handler) // the personality runs it
                        : IsCatchAll(handler.ExceptionType) ? LlvmContext.Null(L.Ptr) : CatchTypeInfo(handler.ExceptionType!));
        // A coroutine body catches everything at its outermost level (the exception goes into the task).
        if (_coro is not null) clauses.Add(CoroutineCatchClause);

        var (savedBlock, savedUnwind, savedHook) = (_b.InsertBlock, _b.UnwindDest, _b.UnwindHook);
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        LLVMValueRef lp;
        if (Traced)
        {
            // Calls reach this through per-site pads (FunctionCodeGen.StackTraces.cs), which record the frame.
            var target = NewSitePadTarget(clauses, cleanup: true, "lpad.record");
            pad = _landingPads[tryRegion] = target.Body;
            lp = target.Pad;
        }
        else
        {
            pad = _landingPads[tryRegion] = NewBlock("lpad");
            _b.PositionAtEnd(pad);
            lp = _b.LandingPad(LandingPadType, _m.Runtime("csrt_personality", L.I32).Fn, clauses, cleanup: true);
        }
        var exception = CallRuntime("csrt_begin_catch", L.Ptr, [L.Ptr], _b.ExtractValue(lp, 0));
        _b.Store(exception, ExceptionSlot(tryRegion));
        _b.Br(Dispatch(tryRegion));
        _b.PositionAtEnd(savedBlock);
        (_b.UnwindDest, _b.UnwindHook) = (savedUnwind, savedHook);
        return pad;
    }

    private void EnsurePersonality()
    {
        if (_hasPersonality) return;
        Native.LLVMSetPersonalityFn(_fn.Fn, _m.Runtime("csrt_personality", L.I32).Fn);
        _hasPersonality = true;
    }

    private LLVMValueRef CatchTypeInfo(ITypeSymbol type) => S(type) switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Class } named when _m.IsUserType(named) || _m.IsLibraryException(named) =>
            _m.MarkRuntimeHandle(_m.GetLayout(named).MethodTable),
        _ => throw CompileError.Unsupported($"catching '{type}'", type),
    };

    /// <summary>Finds a handler for the exception in R's slot; otherwise finally, then outward.</summary>
    private LLVMBasicBlockRef Dispatch(ControlFlowRegion tryRegion)
    {
        if (_dispatch.TryGetValue(tryRegion, out var dispatch)) return dispatch;
        var (savedBlock, savedUnwind, savedHook) = (_b.InsertBlock, _b.UnwindDest, _b.UnwindHook);
        // Dispatch code only calls non-throwing runtime helpers, and csrt_rethrow, which leaves the
        // frame (already recorded by the landing pad).
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        dispatch = _dispatch[tryRegion] = NewBlock("dispatch");
        _b.PositionAtEnd(dispatch);
        var statement = tryRegion.EnclosingRegion!;
        var slot = ExceptionSlot(tryRegion);

        if (statement.Kind == ControlFlowRegionKind.TryAndCatch)
        {
            // The exception leaves the try: its record goes (FunctionCodeGen.Filters.cs).
            var eh = NeedsEhFrame(tryRegion) ? EhTryOf(tryRegion) : null;
            if (eh is not null) EhPop(eh);
            foreach (var handler in Handlers(statement))
            {
                var next = NewBlock("catch.next");
                var filtered = handler.Kind == ControlFlowRegionKind.FilterAndHandler;
                // A `when` clause's filter ran in the first pass; the handler starts after it.
                var body = filtered ? handler.NestedRegions.First(r => r.Kind == ControlFlowRegionKind.Catch) : handler;
                var entry = _cfg!.Graph.Blocks[body.FirstBlockOrdinal];
                if (!_cfg.Blocks.TryGetValue(entry, out var entryBlock)) { _b.Br(next); _b.PositionAtEnd(next); continue; }

                var exception = _b.Load(L.Ptr, slot);
                var enter = NewBlock("catch");
                if (filtered || IsSharedCatch(handler))
                {
                    var chosen = CallRuntime("csrt_eh_selected", L.I32, [L.Ptr, L.Ptr, L.Ptr], exception, eh!.Record, eh.ClauseOf(handler));
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, chosen, L.ConstInt(L.I32, 0)), enter, next);
                }
                else if (IsCatchAll(handler.ExceptionType)) _b.Br(enter);
                else
                {
                    var matched = CallRuntime("csrt_isinst_class", L.Ptr, [L.Ptr, L.Ptr], exception, CatchTypeInfo(handler.ExceptionType!));
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, matched, LlvmContext.Null(L.Ptr)), enter, next);
                }
                _b.PositionAtEnd(enter);
                _b.Store(exception, ExceptionSlot(handler));
                EnterHandlerScope(body); // captured variables of the catch block (a filter allocated its own)
                _b.Br(entryBlock);
                _b.PositionAtEnd(next);
            }
            EmitPropagate(tryRegion);
        }
        else
        {
            // try/finally: run the finally, then keep propagating.
            var finallyRegion = statement.NestedRegions.First(r => r.Kind == ControlFlowRegionKind.Finally);
            var propagate = NewBlock("propagate");
            EnterFinally(finallyRegion, propagate);
            _b.PositionAtEnd(propagate);
            EmitPropagate(tryRegion);
        }

        _b.PositionAtEnd(savedBlock);
        (_b.UnwindDest, _b.UnwindHook) = (savedUnwind, savedHook);
        return dispatch;
    }

    private void EmitPropagate(ControlFlowRegion tryRegion)
    {
        var exception = _b.Load(L.Ptr, ExceptionSlot(tryRegion));
        if (OuterTry(tryRegion) is { } outer)
        {
            _b.Store(exception, ExceptionSlot(outer));
            _b.Br(Dispatch(outer));
        }
        else if (_coro is not null)
        {
            _b.Store(exception, _coro.ExceptionSlot); // escapes the coroutine body: fault the task
            _b.Br(_coro.Fault);
        }
        else
        {
            CallRuntime("csrt_propagate", L.Void, [L.Ptr], exception); // plain call: unwinds into our caller
            _b.Unreachable();
        }
    }

    /// <summary>Jumps into a finally block, registering <paramref name="continuation"/> as where it resumes.</summary>
    private void EnterFinally(ControlFlowRegion finallyRegion, LLVMBasicBlockRef continuation)
    {
        if (!_cfg!.Finally.TryGetValue(finallyRegion, out var info))
            _cfg.Finally[finallyRegion] = info = (_allocas.Alloca(L.I32, "finally.sel"), []);
        var index = info.Continuations.Count;
        info.Continuations.Add(continuation);
        _b.Store(L.ConstInt(L.I32, index), info.Selector);
        NoteFinallyEntry(finallyRegion, normal: false);
        _b.Br(_cfg.Blocks[_cfg.Graph.Blocks[finallyRegion.FirstBlockOrdinal]]);
    }

    // ======================================================================================
    // throw / rethrow / catch (e)
    // ======================================================================================

    private void EmitThrow(IOperation? exception)
    {
        if (exception is null) throw CompileError.Unsupported("throw without an exception");
        var value = EmitValue(exception);
        CallRuntime("csrt_throw_object", L.Void, [L.Ptr], value);
        _b.Unreachable();
    }

    /// <summary>Throws a new library exception (e.g. InvalidOperationException) with a fixed message.</summary>
    internal void ThrowNewLibraryException(INamedTypeSymbol type, string message) => ThrowNewLibraryException(type, _m.LoadStringLiteral(_b, message, cold: true));

    /// <summary>The same with a message (and optional ArgumentException parameter name) computed at run time.</summary>
    internal void ThrowNewLibraryException(INamedTypeSymbol type, LLVMValueRef message, LLVMValueRef paramName = default)
    {
        var layout = _m.GetLayout(type);
        var exception = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        var none = LlvmContext.Null(L.Ptr);
        CallRuntime("csrt_exception_init", L.Void, [L.Ptr, L.Ptr, L.Ptr, L.Ptr], exception, message, none, paramName.IsNull ? none : paramName);
        CallRuntime("csrt_throw_object", L.Void, [L.Ptr], exception);
        _b.Unreachable();
    }

    private void EmitRethrow(IOperation? at)
    {
        var handler = HandlerOf(_currentBlock) ?? throw CompileError.Unsupported("rethrow outside a catch block", at);
        var exception = _b.Load(L.Ptr, ExceptionSlot(handler));
        _traceSuppressed = true; // the frame is in the trace already (where the exception was caught)
        try { CallRuntime("csrt_rethrow", L.Void, [L.Ptr], exception); }
        finally { _traceSuppressed = false; }
        _b.Unreachable();
    }

    private LLVMValueRef EmitCaughtException(ICaughtExceptionOperation op)
    {
        var handler = HandlerOf(_currentBlock) ?? throw CompileError.Unsupported("caught exception outside a handler", op);
        return _b.Load(L.Ptr, ExceptionSlot(handler));
    }

    // ======================================================================================
    // Library exception classes: construction and members
    // ======================================================================================

    /// <summary>Messages and resource keys the BCL constructors use when no message is passed (what .NET prints).</summary>
    private static readonly Dictionary<string, (string Message, string Key)> s_defaultMessages = new()
    {
        ["System.SystemException"] = ("System error.", "Arg_SystemException"),
        ["System.ArgumentException"] = ("Value does not fall within the expected range.", "Arg_ArgumentException"),
        ["System.ArgumentNullException"] = ("Value cannot be null.", "ArgumentNull_Generic"),
        ["System.ArgumentOutOfRangeException"] = ("Specified argument was out of the range of valid values.", "Arg_ArgumentOutOfRangeException"),
        ["System.InvalidOperationException"] = ("Operation is not valid due to the current state of the object.", "Arg_InvalidOperationException"),
        ["System.ObjectDisposedException"] = ("Cannot access a disposed object.", "ObjectDisposed_Generic"),
        ["System.Threading.ThreadStateException"] = ("Thread was in an invalid state for the operation being executed.", "Arg_ThreadStateException"),
        ["System.Threading.SynchronizationLockException"] = ("Object synchronization method was called from an unsynchronized block of code.", "Arg_SynchronizationLockException"),
        ["System.Threading.ThreadInterruptedException"] = ("Thread was interrupted from a waiting state.", "Threading_ThreadInterrupted"),
        ["System.NotSupportedException"] = ("Specified method is not supported.", "Arg_NotSupportedException"),
        ["System.PlatformNotSupportedException"] = ("Operation is not supported on this platform.", "Arg_PlatformNotSupported"),
        ["System.NotImplementedException"] = ("The method or operation is not implemented.", "Arg_NotImplementedException"),
        ["System.NullReferenceException"] = ("Object reference not set to an instance of an object.", "Arg_NullReferenceException"),
        ["System.IndexOutOfRangeException"] = ("Index was outside the bounds of the array.", "Arg_IndexOutOfRangeException"),
        ["System.ArithmeticException"] = ("Overflow or underflow in the arithmetic operation.", "Arg_ArithmeticException"),
        ["System.DivideByZeroException"] = ("Attempted to divide by zero.", "Arg_DivideByZero"),
        ["System.OverflowException"] = ("Arithmetic operation resulted in an overflow.", "Arg_OverflowException"),
        ["System.InvalidCastException"] = ("Specified cast is not valid.", "Arg_InvalidCastException"),
        ["System.FormatException"] = ("One of the identified items was in an invalid format.", "Arg_FormatException"),
        ["System.UriFormatException"] = ("One of the identified items was in an invalid format.", "Arg_FormatException"),
        ["System.Collections.Generic.KeyNotFoundException"] = ("The given key was not present in the dictionary.", "Arg_KeyNotFound"),
        ["System.OperationCanceledException"] = ("The operation was canceled.", "OperationCanceled"),
        ["System.Threading.Tasks.TaskCanceledException"] = ("A task was canceled.", "TaskCanceledException_ctor_DefaultMessage"),
        ["System.AggregateException"] = ("One or more errors occurred.", "AggregateException_ctor_DefaultMessage"),
        ["System.DuplicateWaitObjectException"] = ("Duplicate objects in argument.", "Arg_DuplicateWaitObjectException"),
        ["System.ApplicationException"] = ("Error in the application.", "Arg_ApplicationException"),
        ["System.Threading.AbandonedMutexException"] = ("The wait completed due to an abandoned mutex.", "Threading_AbandonedMutexException"),
        ["System.Threading.WaitHandleCannotBeOpenedException"] = ("No handle of the given name exists.", "Threading_WaitHandleCannotBeOpenedException"),
        ["System.Threading.SemaphoreFullException"] = ("Adding the specified count to the semaphore would cause it to exceed its maximum count.", "Threading_SemaphoreFullException"),
        ["System.TimeoutException"] = ("The operation has timed out.", "Arg_TimeoutException"),
        ["System.IO.IOException"] = ("I/O error occurred.", "Arg_IOException"),
        ["System.UnauthorizedAccessException"] = ("Attempted to perform an unauthorized operation.", "Arg_UnauthorizedAccessException"),
        ["System.BadImageFormatException"] = ("Format of the executable (.exe) or library (.dll) is invalid.", "Arg_BadImageFormatException"),
        ["System.Runtime.CompilerServices.SwitchExpressionException"] = ("Non-exhaustive switch expression failed to match its input.", "Arg_SwitchExpressionException"),
    };

    /// <summary>The exceptions of <see cref="s_defaultMessages"/> whose (string message) constructor keeps a null message (Message is "Exception of type 'X' was thrown.") or makes a text of its own.</summary>
    private static readonly HashSet<string> s_nullMessageKept = ["System.SystemException", "System.ApplicationException", "System.IO.IOException", "System.BadImageFormatException"];

    private LLVMValueRef EmitLibraryExceptionCreation(IObjectCreationOperation creation)
    {
        var layout = _m.GetLayout((INamedTypeSymbol)S(creation.Type!));
        var exception = Allocate(layout.MethodTable, L.ConstInt(L.I64, (long)layout.InstanceSize));
        EmitExceptionConstructor(creation.Constructor!, exception, creation.Arguments);
        return exception;
    }

    /// <summary>Runs a BCL exception constructor: binds message / innerException / paramName by name.</summary>
    private void EmitExceptionConstructor(IMethodSymbol constructor, LLVMValueRef exception, ImmutableArray<IArgumentOperation> arguments)
    {
        LLVMValueRef? message = null, inner = null, paramName = null, actualValue = null, objectName = null, inners = null, hresult = null, token = null, task = null;
        LLVMValueRef? mutexIndex = null, mutexHandle = null; // AbandonedMutexException(..., int location, WaitHandle handle)
        var aggregate = Mangler.MetadataName(constructor.ContainingType) == "System.AggregateException";
        foreach (var argument in arguments)
        {
            if (argument.Parameter?.Name == "actualValue")
            {
                // ArgumentOutOfRangeException(paramName, actualValue, message): keep the formatted value
                // (null when the argument is null at compile time or run time), shown by Message as "\nActual value was X.".
                var raw = argument.Value;
                while (raw is IConversionOperation { Type.SpecialType: SpecialType.System_Object } c) raw = c.Operand;
                if (raw.ConstantValue is { HasValue: true, Value: null })
                    actualValue = null;
                else if (TypeOf(raw) is { } rawType && rawType.SpecialType == SpecialType.System_String)
                    actualValue = EmitValue(raw);
                else if (TypeOf(raw) is { } refType && refType.IsReferenceType)
                {
                    var val = EmitValue(raw);
                    var slot = NewTemp(L.Ptr, "actual");
                    _b.Store(LlvmContext.Null(L.Ptr), slot);
                    var fmtBlock = NewBlock("actual.fmt");
                    var doneBlock = NewBlock("actual.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, val, LlvmContext.Null(L.Ptr)), fmtBlock, doneBlock);
                    _b.PositionAtEnd(fmtBlock);
                    _b.Store(FormatValue(val, refType, raw), slot);
                    _b.Br(doneBlock);
                    _b.PositionAtEnd(doneBlock);
                    actualValue = _b.Load(L.Ptr, slot);
                }
                else if (TypeOf(raw) is { } nullType && TypeMapper.IsNullable(nullType))
                {
                    var (has, payload, underlying) = NullableParts(EmitValue(raw), nullType);
                    var slot = NewTemp(L.Ptr, "actual");
                    _b.Store(LlvmContext.Null(L.Ptr), slot);
                    var fmtBlock = NewBlock("actual.fmt");
                    var doneBlock = NewBlock("actual.done");
                    _b.CondBr(has, fmtBlock, doneBlock);
                    _b.PositionAtEnd(fmtBlock);
                    _b.Store(FormatValue(payload, underlying, raw), slot);
                    _b.Br(doneBlock);
                    _b.PositionAtEnd(doneBlock);
                    actualValue = _b.Load(L.Ptr, slot);
                }
                else
                    actualValue = ToStringValue(argument.Value);
                continue;
            }
            var value = EmitValue(argument.Value);
            var uriFormat = Mangler.MetadataName(constructor.ContainingType) == "System.UriFormatException";
            // The inner exception is the parameter typed System.Exception, whatever its name: "innerException" in most of the
            // framework, "inner" in MissingMemberException, MissingMethodException, RegexMatchTimeoutException and others, "e" in
            // UriFormatException and the SqlTypes exceptions. Matching only one name dropped the others' inner exception silently.
            if (argument.Parameter?.Type is INamedTypeSymbol { Name: "Exception", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            {
                inner = value;
                continue;
            }
            switch (argument.Parameter?.Name)
            {
                case "message": message = value; break;
                case "textString" when uriFormat: message = value; break; // UriFormatException(string textString, Exception e)
                case "fullTypeName" when Mangler.MetadataName(constructor.ContainingType) == "System.TypeInitializationException":
                    message = CallCoreLib("ExceptionData", "TypeInitializerMessage", value); // its message names the type
                    break;
                case "paramName" or "parameterName": paramName = value; break; // parameterName: DuplicateWaitObjectException
                case "fileName": paramName = value; break; // FileNotFoundException.FileName (csrt keeps it in param_name)
                case "directoryPath": paramName = value; break; // DirectoryNotFoundException.DirectoryPath (.NET 11), likewise
                case "objectName": objectName = value; break;
                case "hresult" when argument.Parameter!.Type.SpecialType == SpecialType.System_Int32: hresult = value; break; // IOException(message, hresult)
                case "token" when argument.Parameter!.Type.Name == "CancellationToken": token = value; break; // OperationCanceledException(..., token)
                case "task" when argument.Parameter!.Type.Name == "Task": task = value; break; // TaskCanceledException(Task)
                case "location": mutexIndex = value; break;
                case "handle": mutexHandle = value; break;
                case "innerExceptions" when aggregate: // Exception[] or IEnumerable<Exception>
                    inners = CallCoreLib("AggregateExceptionSupport", argument.Parameter!.Type is IArrayTypeSymbol ? "FromArray" : "FromEnumerable", value);
                    break;
                // other parameters (unmatchedValue, ...) are evaluated for side effects only
            }
        }
        if (aggregate && (inners is not null || inner is not null))
        {
            // AggregateException(message, innerException) has one inner exception; its Message appends
            // " (inner message)" per inner exception, after the default text when no message is passed.
            inners ??= CallCoreLib("AggregateExceptionSupport", "FromSingle", inner!.Value);
            var aggDefaults = s_defaultMessages["System.AggregateException"];
            var baseMessage = message ?? _m.LoadStringLiteral(_b, _m.UsesSystemResourceKeys ? aggDefaults.Key : aggDefaults.Message, cold: true);
            message = CallCoreLib("AggregateExceptionSupport", "Message", baseMessage, inners.Value);
            inner = CallCoreLib("AggregateExceptionSupport", "First", inners.Value);
        }
        else if (aggregate && message is { } given)
            message = CallCoreLib("AggregateExceptionSupport", "OrDefault", given); // AggregateException((string)null)
        if (objectName is { } name)  // ObjectDisposedException: "\nObject name: 'X'." is part of Message
            message = CallRuntime("csrt_object_disposed_message", L.Ptr, [L.Ptr, L.Ptr], message ?? LlvmContext.Null(L.Ptr), name);
        if (s_defaultMessages.TryGetValue(Mangler.MetadataName(constructor.ContainingType), out var textEntry))
        {
            var text = _m.UsesSystemResourceKeys ? textEntry.Key : textEntry.Message;
            // A message argument that is null at run time gets the default text too (ArgumentException(null, "digit") is "Value does not fall
            // within the expected range. (Parameter 'digit')": the constructors pass `message ?? SR.Arg_...` to their base), except where .NET's
            // constructor passes it on as it is, and Message then says "Exception of type 'X' was thrown." (measured on .NET 11).
            if (message is null) message = _m.LoadStringLiteral(_b, text, cold: true);
            else if (!aggregate && objectName is null && !s_nullMessageKept.Contains(Mangler.MetadataName(constructor.ContainingType)))
                message = _b.Select(_b.ICmp(LLVMIntPredicate.EQ, message.Value, LlvmContext.Null(L.Ptr)), _m.LoadStringLiteral(_b, text, cold: true), message.Value);
        }
        var none = LlvmContext.Null(L.Ptr);
        CallRuntime("csrt_exception_init", L.Void, [L.Ptr, L.Ptr, L.Ptr, L.Ptr], exception, message ?? none, inner ?? none, paramName ?? none);
        // AggregateException keeps every inner exception (InnerExceptions, ToString's "(Inner Exception #i)").
        if (aggregate && inners is { } list) CallRuntime("csrt_exception_set_inners", L.Void, [L.Ptr, L.Ptr], exception, list);
        if (actualValue is { } actual) CallRuntime("csrt_exception_set_actual_value", L.Void, [L.Ptr, L.Ptr], exception, actual);
        if (hresult is { } h) CallRuntime("csrt_exception_set_hresult", L.Void, [L.Ptr, L.I32], exception, h);
        if (token is { } t) CallRuntime("csrt_exception_set_token", L.Void, [L.Ptr, L.Ptr], exception, t);
        if (task is { } canceledTask) CallRuntime("csrt_exception_set_task", L.Void, [L.Ptr, L.Ptr], exception, canceledTask);
        if (mutexIndex is { } index) CallRuntime("csrt_exception_set_mutex", L.Void, [L.Ptr, L.I32, L.Ptr], exception, index, mutexHandle ?? none);
    }

    /// <summary>
    /// The overrides of Exception.GetObjectData in the program's source and in the libraries and program compiled from IL
    /// (not the framework's), most derived class first.
    /// </summary>
    private List<IMethodSymbol> GetObjectDataOverrides()
    {
        if (_m._getObjectDataOverrides is { } cached) return cached;
        var found = new List<IMethodSymbol>();
        foreach (var symbol in _m.Compilation.GetSymbolsWithName(n => n == "GetObjectData", SymbolFilter.Member))
            if (symbol is IMethodSymbol { IsOverride: true, IsStatic: false, Parameters.Length: 2, ContainingType.TypeKind: TypeKind.Class } method && OverridesExceptionMember(method)
                && method.Locations.Any(l => l.IsInSource))
                found.Add(method);
        foreach (var assembly in _m.Il.Assemblies)
            if (!assembly.IsCoreLib && !assembly.IsFramework) CollectOverrides(assembly.Symbol.GlobalNamespace, found);
        static int Depth(IMethodSymbol m) { var d = 0; for (var t = m.ContainingType.BaseType; t is not null; t = t.BaseType) d++; return d; }
        List<IMethodSymbol> sorted = [.. found.OrderByDescending(Depth)];
        return System.Threading.Interlocked.CompareExchange(ref _m._getObjectDataOverrides, sorted, null) ?? sorted;

        static void CollectOverrides(INamespaceOrTypeSymbol container, List<IMethodSymbol> found)
        {
            foreach (var member in container.GetMembers())
            {
                if (member is INamespaceOrTypeSymbol inner) CollectOverrides(inner, found);
                if (member is INamedTypeSymbol { TypeKind: TypeKind.Class } type)
                    foreach (var method in type.GetMembers("GetObjectData").OfType<IMethodSymbol>())
                        if (method is { IsOverride: true, IsStatic: false, Parameters.Length: 2 } && OverridesExceptionMember(method)) found.Add(method);
            }
        }
    }

    /// <summary>Is <paramref name="method"/> System.Exception's member or an override of it?</summary>
    private static bool OverridesExceptionMember(IMethodSymbol method)
    {
        for (var m = method; m is not null; m = m.OverriddenMethod)
            if (Mangler.MetadataName(m.ContainingType) == "System.Exception") return true;
        return false;
    }

    private bool TryEmitLibraryExceptionCall(IInvocationOperation inv, out LLVMValueRef result)
    {
        result = default;
        var target = inv.TargetMethod;
        if (!_m.IsLibraryException(target.ContainingType)) return false;
        if (target.MethodKind == MethodKind.Constructor)
        {
            // `: base(message)` from a user exception class.
            EmitExceptionConstructor(target, EmitValue(inv.Instance!), inv.Arguments);
            return true;
        }
        // Exception.GetObjectData(info, context): corelib/ExceptionData.cs. `base.GetObjectData` is the base implementation. A call
        // through the exception's type must find the override of a user exception, but library exceptions' method tables have no
        // slot for it: the overrides in the program's source and in its IL assemblies are tested for in turn (most derived
        // first) before the base implementation.
        if (!target.IsStatic && target.Name == "GetObjectData" && target.Parameters.Length == 2 && OverridesExceptionMember(target))
        {
            var self = EmitValue(inv.Instance!);
            NullCheck(self);
            var info = EmitValue(inv.Arguments[0].Value);
            var context = EmitValue(inv.Arguments[1].Value);
            if (inv.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax)
            {
                CallCoreLib("ExceptionData", "GetObjectData", self, info);
                return true;
            }
            var done = NewBlock("objectdata.done");
            foreach (var candidate in GetObjectDataOverrides())
            {
                var hit = NewBlock("objectdata.hit");
                var next = NewBlock("objectdata.next");
                _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, IsInst(self, candidate.ContainingType, inv), LlvmContext.Null(L.Ptr)), hit, next);
                _b.PositionAtEnd(hit);
                DirectCall(candidate, [self, info, context]);
                _b.Br(done);
                _b.PositionAtEnd(next);
            }
            CallCoreLib("ExceptionData", "GetObjectDataBase", self, info);
            _b.Br(done);
            _b.PositionAtEnd(done);
            return true;
        }
        if (!target.IsStatic && (target.IsVirtual || target.IsOverride) && target.Parameters.IsEmpty && target.Name == "ToString")
        {
            var self = EmitValue(inv.Instance!);
            NullCheck(self);
            _m.WarnExceptionToString(inv.Instance?.Type, inv);
            result = inv.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax
                ? CallRuntime("csrt_exception_to_string", L.Ptr, [L.Ptr], self) // base.ToString(): non-virtual
                : VirtualCall(target, self, [self]);
            return true;
        }
        // AggregateException.Flatten(): corelib/AggregateExceptionSupport.cs.
        if (!target.IsStatic && target.Name == "Flatten" && target.Parameters.IsEmpty
            && Mangler.MetadataName(target.ContainingType) == "System.AggregateException")
        {
            var self = EmitValue(inv.Instance!);
            NullCheck(self);
            result = CallCoreLib("AggregateExceptionSupport", "Flatten", self);
            return true;
        }
        // AggregateException.Handle(predicate): corelib/AggregateExceptionSupport.cs over its inner exceptions.
        if (!target.IsStatic && target.Name == "Handle" && target.Parameters.Length == 1
            && Mangler.MetadataName(target.ContainingType) == "System.AggregateException")
        {
            var self = EmitValue(inv.Instance!);
            NullCheck(self);
            CallCoreLib("AggregateExceptionSupport", "Handle", self, EmitValue(inv.Arguments[0].Value));
            return true;
        }
        // Exception.GetBaseException() / AggregateException override (corelib AggregateExceptionSupport).
        if (!target.IsStatic && target.Name == "GetBaseException" && target.Parameters.IsEmpty)
        {
            var self = EmitValue(inv.Instance!);
            NullCheck(self);
            // AggregateException overrides: unwrap only single-inner chains. A call typed as
            // Exception.GetBaseException still needs the override (KeepingAsyncMethodsAlive).
            result = CallCoreLib("AggregateExceptionSupport",
                Mangler.MetadataName(target.ContainingType) == "System.AggregateException"
                    ? "GetBaseException"
                    : "GetBaseExceptionDispatch",
                self);
            return true;
        }
        return false;
    }

    private static bool IsFileException(INamedTypeSymbol type) =>
        type.ToDisplayString() is "System.IO.FileNotFoundException" or "System.IO.FileLoadException";

    private bool TryEmitLibraryExceptionProperty(IPropertyReferenceOperation p, out LLVMValueRef result)
    {
        result = default;
        var property = p.Property;
        if (!_m.IsLibraryException(property.ContainingType) || property.IsStatic) return false;
        uint? field = property.Name switch
        {
            "InnerException" => ModuleCodeGen.ExceptionInnerField,
            "ParamName" => ModuleCodeGen.ExceptionParamNameField,
            "FileName" when IsFileException(property.ContainingType) => ModuleCodeGen.ExceptionParamNameField,
            "DirectoryPath" when property.ContainingType.ToDisplayString() == "System.IO.DirectoryNotFoundException" => ModuleCodeGen.ExceptionParamNameField,
            _ => null,
        };
        var innerExceptions = property.Name == "InnerExceptions" && Mangler.MetadataName(property.ContainingType) == "System.AggregateException";
        var cancellationToken = property.Name == "CancellationToken" && Mangler.MetadataName(property.ContainingType) == "System.OperationCanceledException";
        var canceledTask = property.Name == "Task" && Mangler.MetadataName(property.ContainingType) == "System.Threading.Tasks.TaskCanceledException";
        var abandoned = property.Name is "MutexIndex" or "Mutex" && Mangler.MetadataName(property.ContainingType) == "System.Threading.AbandonedMutexException";
        if (field is null && property.Name is not ("Message" or "StackTrace") && !innerExceptions && !cancellationToken && !canceledTask && !abandoned) return false;
        var self = EmitValue(p.Instance!);
        NullCheck(self);
        if (abandoned)
        {
            result = property.Name == "Mutex" ? CallRuntime("csrt_exception_get_data", L.Ptr, [L.Ptr], self)
                : CallRuntime("csrt_exception_get_mutex_index", L.I32, [L.Ptr], self);
            return true;
        }
        if (canceledTask)
        {
            result = CallRuntime("csrt_exception_get_data", L.Ptr, [L.Ptr], self); // TaskCanceledException.Task
            return true;
        }
        if (cancellationToken)
        {
            result = CallRuntime("csrt_exception_get_token", L.Ptr, [L.Ptr], self);
            return true;
        }
        if (innerExceptions)
        {
            result = CallCoreLib("AggregateExceptionSupport", "InnerExceptions", self);
            return true;
        }
        var isBaseCall = p.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax
            || p is IlPropertyReferenceOperation { IsNonVirtual: true };
        if (property.Name == "StackTrace")
        {
            // Exceptions only carry frames when the program records them (ModuleCodeGen.StackTraces),
            // which reading StackTrace anywhere turns on.
            _m.WarnStackTraceFrames(p);
            result = isBaseCall
                ? CallRuntime("csrt_exception_default_stack_trace", L.Ptr, [L.Ptr], self) // base.StackTrace: non-virtual
                : VirtualCall(property.GetMethod!, self, [self]);
            return true;
        }
        if (field is { } index)
        {
            var layout = _m.GetLayout(property.ContainingType);
            result = _b.Load(L.Ptr, _b.StructGep(layout.InstanceType, self, index), property.Name);
        }
        else if (isBaseCall)
            result = CallRuntime("csrt_exception_get_message", L.Ptr, [L.Ptr], self); // base.Message: non-virtual
        else result = VirtualCall(property.GetMethod!, self, [self]); // Message is virtual
        return true;
    }

    /// <summary>The body of a bodyless user `extern` method: throws BadImageFormatException like .NET does when it is called.</summary>
    internal void EmitBodylessExternStub()
    {
        CallCoreLib("BodylessExtern", "Throw");
        _b.Unreachable();
        Finish();
    }
}
