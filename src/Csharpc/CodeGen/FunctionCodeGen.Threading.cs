using Csharpc.Llvm;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Csharpc.CodeGen;

/// <summary>
/// System.Threading surface (docs/13-threading.md): Thread, Monitor/`lock`, Lock, wait handles and
/// Parallel map onto src/runtime/threads.c; Interlocked and Volatile are LLVM atomics inline.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private static bool IsThreading(ITypeSymbol? type, string name) => IsLibraryClass(type, "System.Threading", name);

    /// <summary>
    /// Library types lowered here by name rather than through an intrinsic key or a corelib shadow:
    /// Frontend.FrameworkIl must not compile their assemblies from IL instead.
    /// </summary>
    internal static readonly string[] TypesLoweredByName =
    [
        "System.Threading.Tasks.Parallel", "System.Threading.Thread", "System.Threading.Monitor", "System.Threading.Lock",
        "System.Threading.Interlocked", "System.Threading.Volatile", "System.Threading.ManualResetEvent", "System.Threading.AutoResetEvent",
        "System.Threading.EventWaitHandle", "System.Threading.WaitHandle",
        "System.Threading.Mutex", "System.Threading.Semaphore",
    ];

    /// <summary>The wait handles the runtime implements as its one event object (src/runtime/threads.c).</summary>
    private static bool IsRuntimeWaitHandle(ITypeSymbol owner) =>
        owner is INamedTypeSymbol { ContainingNamespace: { } ns } && ns.ToDisplayString() == "System.Threading"
        && owner.Name is "ManualResetEvent" or "AutoResetEvent" or "EventWaitHandle" or "WaitHandle" or "Mutex" or "Semaphore";

    private LLVMValueRef TArg(IInvocationOperation inv, int ordinal)
    {
        var a = inv.Arguments.First(x => x.Parameter!.Ordinal == ordinal);
        return Coerce(EmitValue(a.Value), TypeOf(a.Value), S(a.Parameter!.Type));
    }

    private LLVMValueRef ArgAddress(IInvocationOperation inv, int ordinal) =>
        AddressOf(inv.Arguments.First(x => x.Parameter!.Ordinal == ordinal).Value);

    private LLVMValueRef Rt(string name, LLVMTypeRef ret, LLVMTypeRef[] parameters, params LLVMValueRef[] args) =>
        CallRuntime(name, ret, parameters, args);

    // ======================================================================================
    // Object creation
    // ======================================================================================

    private bool TryThreadingCreation(IObjectCreationOperation creation, out LLVMValueRef result)
    {
        result = default;
        if (creation.Type is not INamedTypeSymbol type || creation.Constructor is not { } ctor) return false;
        LLVMValueRef CtorArg(int i)
        {
            var a = creation.Arguments.First(x => x.Parameter!.Ordinal == i);
            return Coerce(EmitValue(a.Value), TypeOf(a.Value), S(a.Parameter!.Type));
        }
        LLVMValueRef I32(long v) => L.ConstInt(L.I32, v);
        LLVMValueRef Event(int kind, LLVMValueRef count, LLVMValueRef max) =>
            Rt("csrt_event_new", L.Ptr, [L.I32, L.I32, L.I32], I32(kind), count, max);
        LLVMValueRef BoolCount(int i) => _b.Cast(LLVMOpcode.ZExt, CtorArg(i), L.I32);

        switch (type.Name)
        {
            case "Thread" when IsThreading(type, "Thread"):
                var parameterized = ctor.Parameters[0].Type.Name == "ParameterizedThreadStart";
                result = Rt("csrt_thread_new", L.Ptr, [L.Ptr, L.I1], CtorArg(0), parameterized ? L.True : L.False);
                return true;
            case "Lock" when IsThreading(type, "Lock"):
                result = Rt("csrt_lock_new", L.Ptr, []);
                return true;
            case "ManualResetEvent" when IsThreading(type, "ManualResetEvent"):
                result = Event(0, BoolCount(0), I32(1));
                return true;
            case "AutoResetEvent" when IsThreading(type, "AutoResetEvent"):
                result = Event(1, BoolCount(0), I32(1));
                return true;
            case "Mutex" when IsThreading(type, "Mutex"):
                result = EmitMutexCreation(creation);
                return true;
            case "Semaphore" when IsThreading(type, "Semaphore"):
                result = EmitSemaphoreCreation(creation);
                return true;
            // EventWaitHandle(initialState, mode): the runtime's one event object, auto- or manual-reset
            // (EventResetMode.AutoReset = 0, ManualReset = 1). Named and cross-process events aren't implemented.
            case "EventWaitHandle" when IsThreading(type, "EventWaitHandle") && ctor.Parameters.Length == 2:
                result = Rt("csrt_event_new", L.Ptr, [L.I32, L.I32, L.I32], CallCoreLib("EventHandles", "Kind", CtorArg(1)), BoolCount(0), I32(1));
                return true;
        }
        return false;
    }

    // ======================================================================================
    // Members
    // ======================================================================================

    private bool TryThreadingMember(IOperation op, out LLVMValueRef result)
    {
        result = default;
        switch (op)
        {
            case IInvocationOperation inv:
                return TryThreadingInvocation(inv, out result);
            case IPropertyReferenceOperation p:
                return TryThreadingProperty(p, out result);
        }
        return false;
    }

    private bool TryThreadingProperty(IPropertyReferenceOperation p, out LLVMValueRef result)
    {
        result = default;
        var owner = p.Property.ContainingType;
        LLVMValueRef Self() => EmitValue(p.Instance!);
        var name = p.Property.Name;
        if (IsThreading(owner, "Thread"))
        {
            result = name switch
            {
                "CurrentThread" => Rt("csrt_thread_current", L.Ptr, []),
                "IsAlive" => Rt("csrt_thread_is_alive", L.I1, [L.Ptr], Self()),
                "ManagedThreadId" => Rt("csrt_thread_id", L.I32, [L.Ptr], Self()),
                "Name" => Rt("csrt_thread_get_name", L.Ptr, [L.Ptr], Self()),
                "IsBackground" => Rt("csrt_thread_get_background", L.I1, [L.Ptr], Self()),
                "Priority" => Rt("csrt_thread_get_priority", L.I32, [L.Ptr], Self()),
                "IsThreadPoolThread" => Rt("csrt_thread_is_threadpool", L.I1, [L.Ptr], Self()),
                "CurrentCulture" or "CurrentUICulture" => CallCoreLib("CultureStrings", "GetThreadCulture",
                    _b.ICmp(LLVMIntPredicate.EQ, Self(), Rt("csrt_thread_current", L.Ptr, [])), name == "CurrentUICulture" ? L.True : L.False),
                _ => default,
            };
            return result.Handle != 0;
        }
        if (IsLibraryClass(owner, "System", "Environment") && name == "CurrentManagedThreadId")
        {
            result = Rt("csrt_thread_id", L.I32, [L.Ptr], Rt("csrt_thread_current", L.Ptr, []));
            return true;
        }
        if (IsLibraryClass(owner, "System", "Environment") && name == "ProcessorCount")
        {
            result = Rt("csrt_processor_count", L.I32, []);
            return true;
        }
        if (IsThreading(owner, "Lock") && name == "IsHeldByCurrentThread")
        {
            result = Rt("csrt_lock_is_held", L.I1, [L.Ptr], Self());
            return true;
        }
        if (IsRuntimeWaitHandle(owner))
        {
            result = name switch
            {
                "IsSet" => Rt("csrt_event_is_set", L.I1, [L.Ptr], Self()),
                "CurrentCount" => Rt("csrt_event_count", L.I32, [L.Ptr], Self()),
                // The operating-system handle of a runtime event (corelib/Threading/WaitRegistrations.cs).
                "SafeWaitHandle" => CallCoreLib("WaitHandleBridge", "Get", Self()),
                _ => default,
            };
            return result.Handle != 0;
        }
        return false;
    }

    private bool TryThreadingPropertySet(IPropertyReferenceOperation p, Func<LLVMValueRef> value, ITypeSymbol? valueType, out LLVMValueRef result)
    {
        result = default;
        // WaitHandle.SafeWaitHandle's setter (#552, corelib/Threading/WaitRegistrations.cs).
        if (IsRuntimeWaitHandle(p.Property.ContainingType) && p.Property.Name == "SafeWaitHandle" && p.Instance is not null)
        {
            var handle = EmitValue(p.Instance);
            result = Coerce(value(), valueType, p.Property.Type);
            CallCoreLib("WaitHandleBridge", "Set", handle, result);
            return true;
        }
        if (!IsThreading(p.Property.ContainingType, "Thread")) return false;
        var self = EmitValue(p.Instance!);
        var v = Coerce(value(), valueType, p.Property.Type);
        switch (p.Property.Name)
        {
            case "Name": Rt("csrt_thread_set_name", L.Void, [L.Ptr, L.Ptr], self, v); break;
            case "IsBackground": Rt("csrt_thread_set_background", L.Void, [L.Ptr, L.I1], self, v); break;
            case "Priority": Rt("csrt_thread_set_priority", L.Void, [L.Ptr, L.I32], self, v); break;
            case "CurrentCulture" or "CurrentUICulture":
                CallCoreLib("CultureStrings", "SetThreadCulture", _b.ICmp(LLVMIntPredicate.EQ, self, Rt("csrt_thread_current", L.Ptr, [])), v,
                    p.Property.Name == "CurrentUICulture" ? L.True : L.False);
                break;
            default: return false;
        }
        result = v;
        return true;
    }

    private bool TryThreadingInvocation(IInvocationOperation inv, out LLVMValueRef result)
    {
        result = default;
        var m = inv.TargetMethod;
        var owner = m.ContainingType;
        var n = m.Parameters.Length;
        LLVMValueRef Self() => EmitValue(inv.Instance!);
        LLVMValueRef I32(long v) => L.ConstInt(L.I32, v);

        if (IsThreading(owner, "Thread"))
        {
            switch (m.Name)
            {
                case "Start" when n == 0: Rt("csrt_thread_start", L.Void, [L.Ptr], Self()); return true;
                case "Start" when n == 1: Rt("csrt_thread_start_with", L.Void, [L.Ptr, L.Ptr], Self(), TArg(inv, 0)); return true;
                case "UnsafeStart" when n == 0: Rt("csrt_thread_unsafe_start", L.Void, [L.Ptr], Self()); return true;
                case "UnsafeStart" when n == 1: Rt("csrt_thread_unsafe_start_with", L.Void, [L.Ptr, L.Ptr], Self(), TArg(inv, 0)); return true;
                case "Join" when n == 0: Rt("csrt_thread_join", L.Void, [L.Ptr], Self()); return true;
                case "Join" when n == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Int32:
                    result = Rt("csrt_thread_join_timeout", L.I1, [L.Ptr, L.I32], Self(), TArg(inv, 0)); return true;
                case "Join" when n == 1 && BclValueTypes.IsTimeSpan(m.Parameters[0].Type):
                {
                    var self = Self();
                    var timeout = TArg(inv, 0);
                    NullCheck(self);
                    var ms = CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", timeout);
                    result = Rt("csrt_thread_join_timeout", L.I1, [L.Ptr, L.I32], self, ms);
                    return true;
                }
                case "Interrupt" when n == 0: Rt("csrt_thread_interrupt", L.Void, [L.Ptr], Self()); return true;
                case "Sleep" when n == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Int32:
                    Rt("csrt_thread_sleep", L.Void, [L.I32], TArg(inv, 0)); return true;
                case "Sleep" when n == 1 && BclValueTypes.IsTimeSpan(m.Parameters[0].Type):
                    Rt("csrt_thread_sleep", L.Void, [L.I32], CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", TArg(inv, 0))); return true;
                case "GetApartmentState" when n == 0:
                    Self(); result = CallCoreLib("ThreadApartment", "Get"); return true;
                case "SetApartmentState" when n == 1:
                    Self(); CallCoreLib("ThreadApartment", "Set", TArg(inv, 0)); return true;
                case "TrySetApartmentState" when n == 1:
                    Self(); result = CallCoreLib("ThreadApartment", "TrySet", TArg(inv, 0)); return true;
                case "Yield": result = Rt("csrt_thread_yield", L.I1, []); return true;
                // No-ops in .NET Core (#97): hosts that cared about critical regions and thread affinity are gone.
                case "BeginCriticalRegion" or "EndCriticalRegion" or "BeginThreadAffinity" or "EndThreadAffinity" when n == 0: return true;
                case "SpinWait": Rt("csrt_thread_spin_wait", L.Void, [L.I32], TArg(inv, 0)); return true;
                case "MemoryBarrier": Native.LLVMBuildFence(_b.Ref, LLVMAtomicOrdering.SequentiallyConsistent, 0, ""); return true;
                case "VolatileRead" when n == 1:
                    result = VolatileLoad(ArgAddress(inv, 0), S(m.Parameters[0].Type));
                    Native.LLVMBuildFence(_b.Ref, LLVMAtomicOrdering.SequentiallyConsistent, 0, "");
                    return true;
                case "VolatileWrite" when n == 2:
                {
                    var address = ArgAddress(inv, 0);
                    var value = TArg(inv, 1);
                    Native.LLVMBuildFence(_b.Ref, LLVMAtomicOrdering.SequentiallyConsistent, 0, "");
                    VolatileStore(value, address, S(m.Parameters[0].Type));
                    return true;
                }
            }
            return false;
        }

        if (IsThreading(owner, "Monitor"))
        {
            var refIndex = -1;
            var timeoutIndex = -1;
            var isTimeSpan = false;
            var exitContextIndex = -1;
            for (var i = 1; i < n; i++)
            {
                var p = m.Parameters[i];
                if (p.RefKind == RefKind.Ref && refIndex < 0 && m.Name is "Enter" or "TryEnter" && p.Type.SpecialType == SpecialType.System_Boolean)
                    refIndex = i;
                else if (p.RefKind == RefKind.None && timeoutIndex < 0 && p.Type.SpecialType == SpecialType.System_Int32)
                    timeoutIndex = i;
                else if (p.RefKind == RefKind.None && timeoutIndex < 0 && BclValueTypes.IsTimeSpan(p.Type))
                {
                    timeoutIndex = i;
                    isTimeSpan = true;
                }
                else if (p.RefKind == RefKind.None && exitContextIndex < 0 && m.Name == "Wait" && p.Type.SpecialType == SpecialType.System_Boolean)
                    exitContextIndex = i;
                else
                    return false;
            }
            if (m.Name is not ("Enter" or "TryEnter" or "Exit" or "IsEntered" or "Wait" or "Pulse" or "PulseAll"))
                return false;

            // Evaluate arguments once in strict left-to-right ordinal order before any validation checks.
            LLVMValueRef obj = default, timeoutArg = default, lockTakenAddr = default;
            for (var i = 0; i < n; i++)
            {
                if (i == 0) obj = TArg(inv, 0);
                else if (i == refIndex) lockTakenAddr = ArgAddress(inv, i);
                else if (i == timeoutIndex) timeoutArg = TArg(inv, i);
                else if (i == exitContextIndex) _ = TArg(inv, i); // .NET 11 ignores exitContext; evaluate for side effects.
            }
            void CheckLockTaken()
            {
                var initial = _b.ICmp(LLVMIntPredicate.NE, _b.Load(L.I8, lockTakenAddr), L.ConstInt(L.I8, 0));
                CallCoreLib("WaitTimeouts", "CheckLockTaken", initial);
            }
            void StoreLockTaken(LLVMValueRef taken) => StoreValue(_b.Cast(LLVMOpcode.ZExt, taken, L.I8), lockTakenAddr);

            switch (m.Name)
            {
                case "Enter":
                    if (refIndex >= 0)
                    {
                        // Roslyn's CFG lowers `lock (obj)` to Monitor.Enter(obj, ref syntheticLocal) without emitting
                        // `syntheticLocal = false`; initialize it here (also safe across loop iterations and `lock (null)`).
                        var isLockStmt = inv is not IlOperation
                            && inv.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == refIndex)?.Value is ILocalReferenceOperation { Local.IsImplicitlyDeclared: true };
                        if (isLockStmt) StoreLockTaken(L.False);
                        else CheckLockTaken();
                    }
                    Rt("csrt_monitor_enter", L.Void, [L.Ptr], obj);
                    if (refIndex >= 0) StoreLockTaken(L.True);
                    return true;
                case "TryEnter":
                {
                    LLVMValueRef ms;
                    if (timeoutIndex >= 0 && isTimeSpan)
                    {
                        ms = CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", timeoutArg);
                        if (refIndex >= 0) CheckLockTaken();
                    }
                    else
                    {
                        if (refIndex >= 0) CheckLockTaken();
                        ms = timeoutIndex >= 0 ? CallCoreLib("WaitTimeouts", "Milliseconds", timeoutArg) : I32(0);
                    }
                    var taken = Rt("csrt_monitor_try_enter", L.I1, [L.Ptr, L.I32], obj, ms);
                    if (refIndex >= 0) StoreLockTaken(taken); else result = taken;
                    return true;
                }
                case "Exit": Rt("csrt_monitor_exit", L.Void, [L.Ptr], obj); return true;
                case "IsEntered": result = Rt("csrt_monitor_is_entered", L.I1, [L.Ptr], obj); return true;
                case "Wait":
                {
                    var ms = timeoutIndex < 0 ? I32(-1)
                        : isTimeSpan ? CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", timeoutArg)
                        : CallCoreLib("WaitTimeouts", "MonitorWaitMilliseconds", obj, timeoutArg);
                    result = Rt("csrt_monitor_wait", L.I1, [L.Ptr, L.I32], obj, ms);
                    return true;
                }
                case "Pulse": Rt("csrt_monitor_pulse", L.Void, [L.Ptr], obj); return true;
                case "PulseAll": Rt("csrt_monitor_pulse_all", L.Void, [L.Ptr], obj); return true;
            }
            return false;
        }

        if (IsThreading(owner, "Lock") || (owner is { Name: "Scope", ContainingType: var ct } && IsThreading(ct, "Lock")))
        {
            var self = Self();
            switch (m.Name)
            {
                case "Enter": Rt("csrt_lock_enter", L.Void, [L.Ptr], self); return true;
                case "Exit": Rt("csrt_lock_exit", L.Void, [L.Ptr], self); return true;
                case "TryEnter" when n == 0: result = Rt("csrt_lock_try_enter", L.I1, [L.Ptr, L.I32], self, I32(0)); return true;
                case "TryEnter" when n == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Int32:
                {
                    var arg0 = TArg(inv, 0);
                    NullCheck(self);
                    var ms = CallCoreLib("WaitTimeouts", "Milliseconds", arg0);
                    result = Rt("csrt_lock_try_enter", L.I1, [L.Ptr, L.I32], self, ms);
                    return true;
                }
                case "TryEnter" when n == 1 && BclValueTypes.IsTimeSpan(m.Parameters[0].Type):
                {
                    var arg0 = TArg(inv, 0);
                    NullCheck(self);
                    var ms = CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", arg0);
                    result = Rt("csrt_lock_try_enter", L.I1, [L.Ptr, L.I32], self, ms);
                    return true;
                }
                case "EnterScope": result = Rt("csrt_lock_enter_scope", L.Ptr, [L.Ptr], self); return true;
                case "Dispose":
                {
                    var exitBlock = NewBlock("lock.scope.exit");
                    var doneBlock = NewBlock("lock.scope.done");
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, self, LlvmContext.Null(L.Ptr)), exitBlock, doneBlock);
                    _b.PositionAtEnd(exitBlock);
                    Rt("csrt_lock_exit", L.Void, [L.Ptr], self);
                    _b.Br(doneBlock);
                    _b.PositionAtEnd(doneBlock);
                    return true; // Lock.Scope
                }
            }
            return false;
        }

        if (IsRuntimeWaitHandle(owner))
        {
            if (owner.Name is "Mutex" or "Semaphore" && m.IsStatic) return TryNamedHandleStatic(inv, out result);
            // Wait(TimeSpan): the timeout in milliseconds, checked like .NET (-1 to int.MaxValue).
            var timeSpanTimeout = m.Name is "Wait" or "WaitOne" && n == 1 && BclValueTypes.IsTimeSpan(m.Parameters[0].Type);
            if (!timeSpanTimeout && m.Parameters.Any(p => p.Type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Boolean))) return false;
            var self = Self();
            var arg0 = timeSpanTimeout ? CallCoreLib("WaitTimeouts", "TimeoutMilliseconds", TArg(inv, 0)) : n > 0 ? TArg(inv, 0) : default;
            if (m.Name is "Wait" or "WaitOne" && n > 0 && m.Parameters[0].Name == "millisecondsTimeout") arg0 = CallCoreLib("WaitTimeouts", "Milliseconds", arg0);
            switch (m.Name)
            {
                case "Set": result = Rt("csrt_event_set", L.I32, [L.Ptr, L.I32], self, I32(1)); result = m.ReturnsVoid ? default : L.True; return true;
                case "Reset": Rt("csrt_event_reset", L.Void, [L.Ptr], self); result = m.ReturnsVoid ? default : L.True; return true;
                case "Wait" or "WaitOne":
                    result = Rt("csrt_event_wait", L.I1, [L.Ptr, L.I32], self, n > 0 ? arg0 : I32(-1));
                    if (m.ReturnsVoid) result = default;
                    return true;
                // Semaphore.Release(releaseCount): the argument checks and the previous count (corelib/Threading/MutexHandles.cs).
                case "Release" when owner.Name == "Semaphore":
                    result = CallCoreLib("SemaphoreHandles", "Release", self, n > 0 ? arg0 : I32(1)); return true;
                case "Release": result = Rt("csrt_event_set", L.I32, [L.Ptr, L.I32], self, n > 0 ? arg0 : I32(1)); return true;
                case "ReleaseMutex": Rt("csrt_event_set", L.I32, [L.Ptr, L.I32], self, I32(1)); return true;
                // Mutexes and semaphores are really disposable (ObjectDisposedException afterwards, a named mutex's name
                // is dropped with its last handle); for the other handles it does nothing.
                // WaitHandle.Dispose()/Close(): Dispose(true) through the vtable for a class deriving from WaitHandle (#552).
                case "Dispose" or "Close" when n == 0: Rt("csrt_wait_handle_dispose", L.Void, [L.Ptr], self); return true;
                // Dispose(bool) of WaitHandle: `base.Dispose(disposing)` from an override is the base implementation; other calls dispatch.
                case "Dispose" when n == 1 && owner.Name == "WaitHandle":
                    Rt(inv.IsVirtual ? "csrt_wait_handle_dispose_bool_virtual" : "csrt_wait_handle_dispose_bool", L.Void, [L.Ptr, L.I1], self, arg0);
                    return true;
            }
            return false;
        }

        if (IsThreading(owner, "Interlocked")) return TryInterlocked(inv, out result);
        if (IsThreading(owner, "Volatile")) return TryVolatile(inv, out result);
        if (IsLibraryClass(owner, "System.Threading.Tasks", "Parallel")) return TryParallel(inv, out result);
        return false;
    }

    // ======================================================================================
    // Interlocked / Volatile: inline LLVM atomics (seq_cst like .NET's full fences)
    // ======================================================================================

    /// Atomic ops need integer operands: floats are bitcast, pointers converted.
    private (LLVMValueRef Value, Func<LLVMValueRef, LLVMValueRef> Back) AsAtomicInt(LLVMValueRef v)
    {
        var type = v.Type;
        if (type.IsFloatingPoint)
        {
            var it = type.Kind == LLVMTypeKind.Double ? L.I64 : L.I32;
            return (_b.Cast(LLVMOpcode.BitCast, v, it), r => _b.Cast(LLVMOpcode.BitCast, r, type));
        }
        if (type.IsPointer) return (_b.Cast(LLVMOpcode.PtrToInt, v, T.NativeInt), r => _b.Cast(LLVMOpcode.IntToPtr, r, L.Ptr));
        // bool (Interlocked.Exchange<bool> in System.Threading.Channels): its storage byte.
        if (type.IsInteger && type.IntWidth == 1) return (_b.Cast(LLVMOpcode.ZExt, v, L.I8), r => _b.ICmp(LLVMIntPredicate.NE, r, L.ConstInt(L.I8, 0)));
        return (v, r => r);
    }

    private bool TryInterlocked(IInvocationOperation inv, out LLVMValueRef result)
    {
        result = default;
        var m = inv.TargetMethod;
        const LLVMAtomicOrdering seq = LLVMAtomicOrdering.SequentiallyConsistent;
        LLVMValueRef Rmw(LLVMAtomicRMWBinOp op, LLVMValueRef address, LLVMValueRef value) =>
            Native.LLVMBuildAtomicRMW(_b.Ref, op, address, value, seq, 0);
        switch (m.Name)
        {
            case "MemoryBarrier" or "MemoryBarrierProcessWide":
                Native.LLVMBuildFence(_b.Ref, seq, 0, "");
                return true;
            case "Increment" or "Decrement":
            {
                var address = ArgAddress(inv, 0);
                var type = T.Value(S(m.Parameters[0].Type));
                var one = L.ConstInt(type, 1);
                var increment = m.Name == "Increment";
                var old = Rmw(increment ? LLVMAtomicRMWBinOp.Add : LLVMAtomicRMWBinOp.Sub, address, one);
                result = _b.BinOp(increment ? LLVMOpcode.Add : LLVMOpcode.Sub, old, one);
                return true;
            }
            case "Add":
            {
                var address = ArgAddress(inv, 0);
                var value = TArg(inv, 1);
                result = _b.BinOp(LLVMOpcode.Add, Rmw(LLVMAtomicRMWBinOp.Add, address, value), value);
                return true;
            }
            case "And" or "Or":
                result = Rmw(m.Name == "And" ? LLVMAtomicRMWBinOp.And : LLVMAtomicRMWBinOp.Or, ArgAddress(inv, 0), TArg(inv, 1));
                return true;
            case "Exchange":
            {
                var address = ArgAddress(inv, 0);
                var raw = TArg(inv, 1);
                var (value, back) = AsAtomicInt(raw);
                // Dirty before the atomic so a suspend cannot hide an old→young edge.
                if (_m.GcNursery && raw.Type.IsPointer && !_m.IsRootAddress(address))
                    _m.EmitNurseryCardsDirty(_b, address, L.ConstInt(L.I64, (long)T.PointerSize));
                if (_m.GcConcurrent && raw.Type.IsPointer && !_m.IsRootAddress(address)) _m.EmitConcurrentBarrier(_b, raw);
                result = back(Rmw(LLVMAtomicRMWBinOp.Xchg, address, value));
                return true;
            }
            case "CompareExchange":
            {
                var address = ArgAddress(inv, 0);
                var raw = TArg(inv, 1);
                var (value, back) = AsAtomicInt(raw);
                var (comparand, _) = AsAtomicInt(TArg(inv, 2));
                if (_m.GcNursery && raw.Type.IsPointer && !_m.IsRootAddress(address))
                    _m.EmitNurseryCardsDirty(_b, address, L.ConstInt(L.I64, (long)T.PointerSize));
                if (_m.GcConcurrent && raw.Type.IsPointer && !_m.IsRootAddress(address)) _m.EmitConcurrentBarrier(_b, raw);
                var pair = Native.LLVMBuildAtomicCmpXchg(_b.Ref, address, comparand, value, seq, seq, 0);
                result = back(_b.ExtractValue(pair, 0));
                return true;
            }
            case "Read":
            {
                var type = S(m.Parameters[0].Type);
                var load = _b.Load(T.Storage(type), ArgAddress(inv, 0));
                Native.LLVMSetOrdering(load, seq);
                result = load;
                return true;
            }
        }
        return false;
    }

    private static bool IsAtomicCapable(LLVMTypeRef storage) => storage.IsInteger || storage.IsFloatingPoint || storage.IsPointer;

    /// Acquire load (Volatile.Read, `volatile` fields).
    internal LLVMValueRef VolatileLoad(LLVMValueRef address, ITypeSymbol type)
    {
        var storage = T.Storage(type);
        if (!IsAtomicCapable(storage)) return LoadValue(address, type);
        var load = _b.Load(storage, address);
        Native.LLVMSetOrdering(load, LLVMAtomicOrdering.Acquire);
        return type.SpecialType == SpecialType.System_Boolean ? _b.Cast(LLVMOpcode.Trunc, load, L.I1) : load;
    }

    /// Release store (Volatile.Write, `volatile` fields).
    internal void VolatileStore(LLVMValueRef value, LLVMValueRef address, ITypeSymbol type)
    {
        var stored = ToStorage(value, type);
        // --gc-nursery: the barrier pass dirties the card before this ordered store (it keeps it a store).
        var store = _b.Store(stored, address);
        if (IsAtomicCapable(stored.Type)) Native.LLVMSetOrdering(store, LLVMAtomicOrdering.Release);
    }

    private bool TryVolatile(IInvocationOperation inv, out LLVMValueRef result)
    {
        result = default;
        // Volatile.ReadBarrier/WriteBarrier (.NET 10): acquire / release fences, no operand.
        if (inv.TargetMethod.Parameters.IsEmpty)
        {
            switch (inv.TargetMethod.Name)
            {
                case "ReadBarrier": Native.LLVMBuildFence(_b.Ref, LLVMAtomicOrdering.Acquire, 0, ""); return true;
                case "WriteBarrier": Native.LLVMBuildFence(_b.Ref, LLVMAtomicOrdering.Release, 0, ""); return true;
            }
            return false;
        }
        var type = S(inv.TargetMethod.Parameters[0].Type);
        switch (inv.TargetMethod.Name)
        {
            case "Read": result = VolatileLoad(ArgAddress(inv, 0), type); return true;
            case "Write":
            {
                var address = ArgAddress(inv, 0);
                VolatileStore(TArg(inv, 1), address, type);
                return true;
            }
        }
        return false;
    }

    // ======================================================================================
    // Parallel.For / ForEach / Invoke
    // ======================================================================================

    private static int s_parallelBodies;

    private LLVMTypeRef ParallelContextType => L.Struct(L.Ptr, L.Ptr);

    private bool TryParallel(IInvocationOperation inv, out LLVMValueRef result)
    {
        result = default;
        var m = inv.TargetMethod;
        if (m.Name == "Invoke" && m.Parameters.Length == 1 && m.Parameters[0].Type is IArrayTypeSymbol)
        {
            var actions = EmitValue(inv.Arguments[0].Value);
            CallCoreLib("ParallelForSupport", "Invoke", actions);
            return true;
        }
        if (m.Name == "For" && m.Parameters.Length == 3 && m.Parameters[2].Type is INamedTypeSymbol { Name: "Action", TypeArguments.Length: 1 } action)
        {
            var indexType = action.TypeArguments[0];
            var from = TArg(inv, 0);
            var to = TArg(inv, 1);
            var body = TArg(inv, 2);
            NullCheck(body);
            var wide = indexType.SpecialType == SpecialType.System_Int64;
            RunParallel(wide ? from : _b.Cast(LLVMOpcode.SExt, from, L.I64), wide ? to : _b.Cast(LLVMOpcode.SExt, to, L.I64),
                body, LlvmContext.Null(L.Ptr), ParallelBody(null, wide));
            // The loop ran to completion (or threw): IsCompleted, as .NET reports it.
            if (!m.ReturnsVoid) result = CallCoreLib("ParallelForSupport", "Completed");
            return true;
        }
        // With ParallelOptions (a token, a degree of parallelism): corelib/Tasks/ParallelLoops.cs.
        if (m.Name == "For" && m.Parameters.Length == 4 && m.Parameters[2].Type is INamedTypeSymbol { Name: "ParallelOptions" }
            && m.Parameters[3].Type is INamedTypeSymbol { Name: "Action", TypeArguments: [{ SpecialType: SpecialType.System_Int32 or SpecialType.System_Int64 } index] })
        {
            result = CallCoreLib("ParallelForSupport", index.SpecialType == SpecialType.System_Int64 ? "For64" : "For",
                TArg(inv, 0), TArg(inv, 1), TArg(inv, 2), TArg(inv, 3));
            return true;
        }
        if (m.Name == "ForEach" && m.Parameters.Length == 2 && m.Parameters[1].Type is INamedTypeSymbol { Name: "Action", TypeArguments.Length: 1 })
        {
            var source = inv.Arguments.First(a => a.Parameter!.Ordinal == 0).Value;
            while (source is IConversionOperation { Conversion.IsImplicit: true } c) source = c.Operand;
            if (TypeOf(source) is not IArrayTypeSymbol { Rank: 1 } arrayType)
            {
                // Other enumerables and partitioners: corelib/Tasks/ParallelForEach.cs.
                if (m.TypeArguments.Length != 1) return false;
                var overSource = m.Parameters[0].Type is INamedTypeSymbol { Name: "Partitioner" or "OrderablePartitioner" } ? "ForEachPartitioner" : "ForEach";
                CallCoreLibGenericMethod("ParallelForEachSupport", overSource, [S(m.TypeArguments[0])], TArg(inv, 0), TArg(inv, 1));
                if (!m.ReturnsVoid) result = CallCoreLib("ParallelForSupport", "Completed");
                return true;
            }
            var array = EmitValue(source);
            NullCheck(array);
            var body = TArg(inv, 1);
            NullCheck(body);
            var length = LoadArrayLength(array);
            RunParallel(L.ConstInt(L.I64, 0), length, body, array, ParallelBody(S(arrayType.ElementType), false));
            if (!m.ReturnsVoid) result = CallCoreLib("ParallelForSupport", "Completed");
            return true;
        }
        // ForEach(IEnumerable<T>, ParallelOptions, Action<T>): corelib/Tasks/ParallelForEach.cs.
        if (m.Name == "ForEach" && m.Parameters.Length == 3 && m.TypeArguments.Length == 1
            && m.Parameters[0].Type is INamedTypeSymbol { Name: "IEnumerable" } && m.Parameters[1].Type is INamedTypeSymbol { Name: "ParallelOptions" }
            && m.Parameters[2].Type is INamedTypeSymbol { Name: "Action", TypeArguments.Length: 1 })
        {
            result = CallCoreLibGenericMethod("ParallelForEachSupport", "ForEachOptions", [S(m.TypeArguments[0])], TArg(inv, 0), TArg(inv, 1), TArg(inv, 2));
            return true;
        }
        return false;
    }

    private void RunParallel(LLVMValueRef from, LLVMValueRef to, LLVMValueRef body, LLVMValueRef array, LoweredFunction thunk)
    {
        // The context lives in this frame (scanned by the GC) for the whole blocking call.
        var context = NewTemp(ParallelContextType, "parallel.ctx");
        _b.Store(body, _b.StructGep(ParallelContextType, context, 0));
        _b.Store(array, _b.StructGep(ParallelContextType, context, 1));
        // Through the corelib, which wraps what the body throws in an AggregateException (ParallelForSupport.RunLoopRange).
        CallCoreLib("ParallelForSupport", "RunLoopRange", from, to, thunk.Fn, context);
    }

    /// thunk(ctx, start, count): loops over [start, start + count) with delegate target/fn hoisted once per chunk.
    private LoweredFunction ParallelBody(ITypeSymbol? elementType, bool wideIndex)
    {
        var type = L.FunctionType(L.Void, L.Ptr, L.I64, L.I64);
        var fn = _m.Module.AddFunction($"__csharpc_parallel_body{Interlocked.Increment(ref s_parallelBodies)}", type);
        Native.LLVMSetLinkage(fn, LLVMLinkage.Internal);
        var lowered = new LoweredFunction(fn, type);
        new FunctionCodeGen(_m, null, lowered).EmitParallelBody(elementType, wideIndex);
        return lowered;
    }

    private void EmitParallelBody(ITypeSymbol? elementType, bool wideIndex)
    {
        var context = _fn.Fn.Param(0);
        var start = _fn.Fn.Param(1);
        var count = _fn.Fn.Param(2);
        var d = _b.Load(L.Ptr, _b.StructGep(ParallelContextType, context, 0), "body");
        var sourceArray = elementType is null ? default : _b.Load(L.Ptr, _b.StructGep(ParallelContextType, context, 1), "source");
        var valueType = elementType is null ? (wideIndex ? L.I64 : L.I32) : T.Value(elementType);
        var calleeType = L.FunctionType(L.Void, L.Ptr, valueType);

        LLVMValueRef ElementAt(LLVMValueRef index)
        {
            if (elementType is null) return wideIndex ? index : _b.Cast(LLVMOpcode.Trunc, index, L.I32);
            var address = _b.InBoundsGep(T.ArrayHeader(T.Storage(elementType)), sourceArray, [L.ConstInt(L.I32, 0), L.ConstInt(L.I32, 2), index]);
            return LoadValue(address, elementType);
        }

        void EmitChunkLoop(Action<LLVMValueRef> emitIter)
        {
            var header = NewBlock("parallel.loop");
            var body = NewBlock("parallel.body");
            var done = NewBlock("parallel.done");
            var entry = _b.InsertBlock;
            _b.Br(header);

            _b.PositionAtEnd(header);
            var off = _b.Phi(L.I64, "off");
            IrBuilder.AddIncoming(off, L.ConstInt(L.I64, 0), entry);
            _b.CondBr(_b.ICmp(LLVMIntPredicate.ULT, off, count), body, done);

            _b.PositionAtEnd(body);
            var index = _b.BinOp(LLVMOpcode.Add, start, off);
            emitIter(index);
            var next = _b.BinOp(LLVMOpcode.Add, off, L.ConstInt(L.I64, 1));
            IrBuilder.AddIncoming(off, next, _b.InsertBlock);
            _b.Br(header);

            _b.PositionAtEnd(done);
        }

        var list = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 3), "invocation.list");
        var single = NewBlock("delegate.single");
        var multi = NewBlock("delegate.multi");
        var exit = NewBlock("delegate.done");
        var br = _b.CondBr(_b.ICmp(LLVMIntPredicate.EQ, list, LlvmContext.Null(L.Ptr)), single, multi);
        MarkBranchUnlikely(br, trueIsCold: false);

        _b.PositionAtEnd(single);
        var target = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 1), "target");
        var fn = _b.Load(L.Ptr, _b.StructGep(DelegateType, d, 2), "fn");
        EmitChunkLoop(index => _b.Call(calleeType, fn, [target, ElementAt(index)]));
        _b.Br(exit);

        _b.PositionAtEnd(multi);
        EmitChunkLoop(index => InvokeDelegate(d, L.Void, (t, f) => _b.Call(calleeType, f, [t, ElementAt(index)])));
        _b.Br(exit);

        _b.PositionAtEnd(exit);
        _b.RetVoid();
        Finish();
    }
}
