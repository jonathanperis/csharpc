// The runtime side of System.Diagnostics.Tracing (#423). EventSource, EventListener, the counters and TraceLogging are the framework's IL
// (src/Csharpc/upstream-types/System.Diagnostics.Tracing.txt, docs/il-first/System.Diagnostics.Tracing.md); the runtime services that IL
// calls through QCalls are csharpc's, here, bound by name like the libSystem.Native contract ([RuntimeExport] with a "QCall!" trigger,
// ModuleCodeGen.PInvoke).
//
// EventPipe serves only the in-process dispatcher of the runtime's own provider (Microsoft-Windows-DotNETRuntime): with event sources on,
// EventListener.EnableEvents of that provider opens a session of the C runtime's (runtime/events.c, #455), whose GC, contention and thread-pool
// events the framework's EventPipeEventDispatcher delivers; with them off (or unset) no session exists (Enable answers with session 0, which
// the framework's dispatcher takes as "not enabled"). A provider's events are never defined (DefineEvent answers a placeholder handle, and
// WriteEventData writes nothing): the program's own sources reach in-process listeners without EventPipe, and nothing outside the
// process reads a session. What does not depend on a session is kept: CreateProvider answers with a handle that is never
// dereferenced (0 would make the framework throw OutOfMemoryException from every EventSource constructor, which NativeAOT's disabled
// EventPipe never reaches because it turns event sources off altogether), and the thread's activity id, which EventPipe keeps per thread
// (EventSource.CurrentThreadActivityId, SetCurrentThreadActivityId, WriteEventWithRelatedActivityId), is kept per thread here with
// eventpipeinternal.cpp's semantics (dotnet/runtime release/11.0, src/coreclr/nativeaot/Runtime).
// In-process listeners of the program's own event sources are unaffected: the framework dispatches those itself, without EventPipe.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    internal static unsafe class UpstreamEventPipe
    {
        private const string Trigger = "QCall!";

        [ThreadStatic] private static Guid t_activityId;

        // With event sources on (EventSourceSupport=true), sessions for the runtime's own provider are the C runtime's (runtime/events.c,
        // ADR 0024's addendum): the collector, the monitors and the thread pool write the GC, Contention and Threading keywords' events
        // into them, and the framework's EventPipeEventDispatcher reads them and hands them to NativeRuntimeEventSource.ProcessEvent, as in
        // NativeAOT (#455). Otherwise (and on WASI, whose single thread can't run the dispatcher) no session exists, as before.
        private static bool RuntimeSessions =>
#if CSHARPC_TARGET_WASI
            false;
#else
            CoreIntrinsics.EventSourcesOn();
#endif

        private const string RuntimeProviderName = "Microsoft-Windows-DotNETRuntime";
        private const nint RuntimeProvider = 2;  // CSRT_EV_RUNTIME_PROVIDER (runtime/events.h): the ProviderID of every event a session hands out

        /// <summary>EventPipeProviderConfigurationNative (CoreLib's EventPipe.cs), sequential.</summary>
        private struct ProviderConfiguration
        {
            public char* ProviderName;
            public ulong Keywords;
            public uint LoggingLevel;
            public char* FilterData;
        }

        [RuntimeExport("EventPipeInternal_Enable", Trigger + "EventPipeInternal_Enable")]
        public static ulong Enable(char* outputFile, int format, uint circularBufferSizeInMB, void* providers, uint numProviders)
        {
            // A file or IPC session (an output path, a diagnostics client) does not exist in csharpc: only the in-process dispatcher's.
            if (!RuntimeSessions || outputFile != null) return 0;
            ulong keywords = 0;
            uint level = 0;
            var configurations = (ProviderConfiguration*)providers;
            for (uint i = 0; i < numProviders; i++)
                if (configurations[i].ProviderName != null && new string(configurations[i].ProviderName) == RuntimeProviderName)
                {
                    keywords |= configurations[i].Keywords;
                    level = configurations[i].LoggingLevel;
                }
            return csrt_ev_session_enable(keywords, level, circularBufferSizeInMB);
        }

        [RuntimeExport("EventPipeInternal_Disable", Trigger + "EventPipeInternal_Disable")]
        public static void Disable(ulong sessionID) { if (RuntimeSessions) csrt_ev_session_disable(sessionID); }

        // Never dereferenced: DefineEvent, GetProvider and DeleteProvider below only receive it back.
        [RuntimeExport("EventPipeInternal_CreateProvider", Trigger + "EventPipeInternal_CreateProvider")]
        public static nint CreateProvider(char* providerName, void* callbackFunc, void* callbackContext) => 1;

        [RuntimeExport("EventPipeInternal_DefineEvent", Trigger + "EventPipeInternal_DefineEvent")]
        // A handle that is never dereferenced either (WriteEventData below only receives it back), and never 0: TraceLogging's
        // NameInfo.GetOrCreateEventHandle caches the handle per event and asks again while it is 0, so a 0 made every Write<T> generate the
        // event's EventPipe metadata anew under a lock (#454), where NativeAOT defines each event once. With a handle the framework
        // calls WriteEventData for the program's events too (it skipped them at 0): an empty function here, as it finds no session there.
        public static nint DefineEvent(nint provHandle, uint eventID, long keywords, uint eventVersion, uint level, void* pMetadata, uint metadataLength) => 1;

        /// <summary>The runtime's provider, whose events the dispatcher forwards (it compares each event's ProviderID with this).</summary>
        [RuntimeExport("EventPipeInternal_GetProvider", Trigger + "EventPipeInternal_GetProvider")]
        public static nint GetProvider(char* providerName) =>
            RuntimeSessions && providerName != null && new string(providerName) == RuntimeProviderName ? RuntimeProvider : 0;

        [RuntimeExport("EventPipeInternal_DeleteProvider", Trigger + "EventPipeInternal_DeleteProvider")]
        public static void DeleteProvider(nint provHandle) { }

        /// <summary>
        /// The thread's activity id (Interop.Advapi32.ActivityControl): 1 get, 2 set, 3 create a new id without setting it, 4 swap,
        /// 5 return the current id and set a new one. A new id is a random version-4 Guid, as ep_thread_create_activity_id makes it.
        /// </summary>
        [RuntimeExport("EventPipeInternal_EventActivityIdControl", Trigger + "EventPipeInternal_EventActivityIdControl")]
        public static int EventActivityIdControl(uint controlCode, Guid* activityId)
        {
            if (activityId == null) return 1;
            switch (controlCode)
            {
                case 1: *activityId = t_activityId; return 0;
                case 2: t_activityId = *activityId; return 0;
                case 3: *activityId = Guid.NewGuid(); return 0;
                case 4: { Guid current = t_activityId; t_activityId = *activityId; *activityId = current; return 0; }
                case 5: *activityId = t_activityId; t_activityId = Guid.NewGuid(); return 0;
                default: return 1;
            }
        }

        // The program's own event sources reach in-process listeners without EventPipe; nothing outside the process reads a session.
        [RuntimeExport("EventPipeInternal_WriteEventData", Trigger + "EventPipeInternal_WriteEventData")]
        public static void WriteEventData(nint eventHandle, void* pEventData, uint dataCount, Guid* activityId, Guid* relatedActivityId) { }

        [RuntimeExport("EventPipeInternal_GetSessionInfo", Trigger + "EventPipeInternal_GetSessionInfo")]
        public static int GetSessionInfo(ulong sessionID, void* pSessionInfo) => RuntimeSessions && csrt_ev_session_info(sessionID, pSessionInfo) != 0 ? 1 : 0;

        [RuntimeExport("EventPipeInternal_GetNextEvent", Trigger + "EventPipeInternal_GetNextEvent")]
        public static int GetNextEvent(ulong sessionID, void* pInstance) => RuntimeSessions && csrt_ev_next(sessionID, pInstance) != 0 ? 1 : 0;

        [RuntimeExport("EventPipeInternal_SignalSession", Trigger + "EventPipeInternal_SignalSession")]
        public static int SignalSession(ulong sessionID)
        {
            if (!RuntimeSessions) return 0;
            csrt_ev_signal(sessionID);
            return 1;
        }

        [RuntimeExport("EventPipeInternal_WaitForSessionSignal", Trigger + "EventPipeInternal_WaitForSessionSignal")]
        public static int WaitForSessionSignal(ulong sessionID, int timeoutMs) => RuntimeSessions && csrt_ev_wait(sessionID, timeoutMs) != 0 ? 1 : 0;

        // runtime/events.c (compiled only with event sources on; every call above is behind RuntimeSessions, a compile-time constant).
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern ulong csrt_ev_session_enable(ulong keywords, uint level, uint bufferMB);
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern void csrt_ev_session_disable(ulong id);
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern int csrt_ev_session_info(ulong id, void* info);
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern int csrt_ev_next(ulong id, void* instance);
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern int csrt_ev_wait(ulong id, int timeoutMs);
        [System.Runtime.InteropServices.DllImport("__Internal")] private static extern void csrt_ev_signal(ulong id);
    }

    /// <summary>
    /// The runtime events NativeRuntimeEventSource (Microsoft-Windows-DotNETRuntime) writes from managed code: thread-pool, contention and wait
    /// events, which CoreLib hands to the runtime through these QCalls for EventPipe to deliver. csharpc's runtime has no EventPipe session yet
    /// (UpstreamEventPipe), so they are written nowhere, as NativeAOT's disabledruntimeeventinternal.cpp does without EventPipe (#455; delivering
    /// them to listeners is the issue's second phase). The source's own guards fold to false (tools/il-first/slicer, DisabledEventSources); these
    /// bind what the overloads with a level and keywords still reach.
    /// </summary>
    internal static class UpstreamNativeRuntimeEvents
    {
        private const string Trigger = "QCall!";

        [RuntimeExport("NativeRuntimeEventSource_LogContentionLockCreated", Trigger + "NativeRuntimeEventSource_LogContentionLockCreated")]
        public static void LogContentionLockCreated(nint lockID, nint associatedObjectID, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogContentionStart", Trigger + "NativeRuntimeEventSource_LogContentionStart")]
        public static void LogContentionStart(byte contentionFlags, ushort clrInstanceID, nint lockID, nint associatedObjectID, ulong lockOwnerThreadID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogContentionStop", Trigger + "NativeRuntimeEventSource_LogContentionStop")]
        public static void LogContentionStop(byte contentionFlags, ushort clrInstanceID, double durationNs) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadStart", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadStart")]
        public static void LogThreadPoolWorkerThreadStart(uint activeWorkerThreadCount, uint retiredWorkerThreadCount, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadStop", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadStop")]
        public static void LogThreadPoolWorkerThreadStop(uint activeWorkerThreadCount, uint retiredWorkerThreadCount, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadWait", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadWait")]
        public static void LogThreadPoolWorkerThreadWait(uint activeWorkerThreadCount, uint retiredWorkerThreadCount, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolMinMaxThreads", Trigger + "NativeRuntimeEventSource_LogThreadPoolMinMaxThreads")]
        public static void LogThreadPoolMinMaxThreads(ushort minWorkerThreads, ushort maxWorkerThreads, ushort minIOCompletionThreads, ushort maxIOCompletionThreads, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentSample", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentSample")]
        public static void LogThreadPoolWorkerThreadAdjustmentSample(double throughput, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentAdjustment", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentAdjustment")]
        public static void LogThreadPoolWorkerThreadAdjustmentAdjustment(double averageThroughput, uint newWorkerThreadCount, uint reason, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentStats", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkerThreadAdjustmentStats")]
        public static void LogThreadPoolWorkerThreadAdjustmentStats(double duration, double throughput, double threadPoolWorkerThreadWait, double throughputWave, double throughputErrorEstimate, double averageThroughputErrorEstimate, double throughputRatio, double confidence, double newControlSetting, ushort newThreadWaveMagnitude, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolIOEnqueue", Trigger + "NativeRuntimeEventSource_LogThreadPoolIOEnqueue")]
        public static void LogThreadPoolIOEnqueue(nint nativeOverlapped, nint overlapped, int multiDequeues, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolIODequeue", Trigger + "NativeRuntimeEventSource_LogThreadPoolIODequeue")]
        public static void LogThreadPoolIODequeue(nint nativeOverlapped, nint overlapped, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolWorkingThreadCount", Trigger + "NativeRuntimeEventSource_LogThreadPoolWorkingThreadCount")]
        public static void LogThreadPoolWorkingThreadCount(uint count, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogThreadPoolIOPack", Trigger + "NativeRuntimeEventSource_LogThreadPoolIOPack")]
        public static void LogThreadPoolIOPack(nint nativeOverlapped, nint overlapped, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogWaitHandleWaitStart", Trigger + "NativeRuntimeEventSource_LogWaitHandleWaitStart")]
        public static void LogWaitHandleWaitStart(byte waitSource, nint associatedObjectID, ushort clrInstanceID) { }

        [RuntimeExport("NativeRuntimeEventSource_LogWaitHandleWaitStop", Trigger + "NativeRuntimeEventSource_LogWaitHandleWaitStop")]
        public static void LogWaitHandleWaitStop(ushort clrInstanceID) { }

        // NativeRuntimeEventSource's [NonEvent] overloads over CoreLib's managed Lock and RegisteredWaitHandle (their internal LockIdForEvents and
        // Repeating): csharpc's Lock, monitors and registered waits are its runtime's, which write the contention events themselves
        // (runtime/threads.c), so nothing calls these; the slice carries the whole source for its manifest (#455), and they bind here.
        public static void ContentionLockCreatedForLock(object source, System.Threading.Lock lockObj) { }
        public static void ContentionStartForLock(object source, System.Threading.Lock lockObj) { }
        public static void ThreadPoolIOEnqueueForWait(object source, System.Threading.RegisteredWaitHandle registeredWaitHandle) { }
        public static void ThreadPoolIODequeueForWait(object source, System.Threading.RegisteredWaitHandle registeredWaitHandle) { }
    }

    /// <summary>
    /// TplEventSource and AsyncProfilerEventSource (#455): .NET's Task creates them on first use, from the paths that read TplEventSource.Log
    /// (a task's id, scheduling or running a task, waiting on one that is not complete, a continuation, Task.Delay, WhenAll/WhenAny, FromException)
    /// and from AsyncInstrumentation's first flag load (an async method's first real suspension, a TaskAwaiter's OnCompleted, an async method that
    /// faults), which touches TplEventSource.Log and then AsyncProfilerEventSource.Log. csharpc's tasks are its runtime's (csrt), so the code
    /// generator and the corelib's task members call these at the same points, only when the program turns event sources on
    /// (CoreIntrinsics.EventSourcesOn, folded at compile time; the default build calls nothing). The sources are the framework's own classes,
    /// from the upstream slice; their events are not raised by csharpc's scheduler (docs/il-first/System.Diagnostics.Tracing.md).
    /// </summary>
    internal static class UpstreamTaskEventSources
    {
        private const string TplType = "CsharpcCoreLib.Upstream.System.Threading.Tasks.TplEventSource, CsharpcUpstream";
        private const string AsyncProfilerType = "CsharpcCoreLib.Upstream.System.Runtime.CompilerServices.AsyncProfilerEventSource, CsharpcUpstream";

        private static volatile bool s_tpl, s_async;

        // Reading the field runs the class's static constructor, which creates the source (`static readonly ... Log = new ...()`).
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.StaticField, Name = "Log")]
        private static extern ref object TplLog([System.Runtime.CompilerServices.UnsafeAccessorType(TplType)] object type);

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.StaticField, Name = "Log")]
        private static extern ref object AsyncProfilerLog([System.Runtime.CompilerServices.UnsafeAccessorType(AsyncProfilerType)] object type);

        /// <summary>A path of Task's that reads TplEventSource.Log.</summary>
        public static void Tpl() { if (!s_tpl) CreateTpl(); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CreateTpl() { _ = TplLog(null); s_tpl = true; }

        /// <summary>AsyncInstrumentation's first flag load (SynchronizeFlags): TplEventSource, then AsyncProfilerEventSource.</summary>
        public static void Async() { if (!s_async) CreateAsync(); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CreateAsync() { Tpl(); _ = AsyncProfilerLog(null); s_async = true; }

        /// <summary>Wait, Result, GetResult: Task.InternalWaitCore reads the log only when the task is not complete yet.</summary>
        public static void TplIfPending(System.Threading.Tasks.Task task) { if (task is not null && !task.IsCompleted) Tpl(); }

        /// <summary>Task.Delay: a DelayPromise (and its log) only for a delay that is not zero and a token not canceled already.</summary>
        public static void TplIfDelay(int millisecondsDelay, System.Threading.CancellationToken token)
        {
            if (millisecondsDelay != 0 && !token.IsCancellationRequested) Tpl();
        }

        /// <summary>Task.WhenAll over a list: one task is returned as it is (no promise, no log); none is the completed task.</summary>
        public static void TplIfWhenAll(System.Threading.Tasks.Task[] tasks) { if (tasks is not null && tasks.Length > 1) Tpl(); }

        /// <summary>
        /// AsyncProfilerEventSource.OnEventCommand: AsyncProfiler's configuration turns on the async instrumentation points of .NET's async
        /// methods, which csharpc's (LLVM coroutines and its own builders) do not have, so enabling the source records nothing.
        /// </summary>
        public static void AsyncProfilerOnEventCommand(object source, System.Diagnostics.Tracing.EventCommandEventArgs command) { }
    }

    /// <summary>The members of the tracing IL csharpc serves as NativeAOT's build of CoreLib has them (tools/il-first/slicer, csharpc profile).</summary>
    internal static class UpstreamTracing
    {
        /// <summary>
        /// EventSource.GetHelperCallFirstArg: CoreCLR's CoreLib reads an event method's IL to check the id it passes to WriteEvent; NativeAOT's
        /// has no IL to read and answers -1 ("could not be determined"), so the check is not made, and neither is it here.
        /// </summary>
        public static int GetHelperCallFirstArg(System.Reflection.MethodInfo method) => -1;

        /// <summary>
        /// TraceLogging's Statics.IsGenericMatch (`type.IsGenericType &amp;&amp; type.GetGenericTypeDefinition() == openType`), without asking a
        /// non-public type for its definition: csharpc has no Type for the definition of a CoreLib-internal interface (IBinaryFloatParseAndFormatInfo&lt;Half&gt;,
        /// which Half's GetInterfaces lists), and a non-public type's definition is never one of the public types TraceLogging passes.
        /// </summary>
        public static bool IsGenericMatch(Type type, object openType) =>
            type.IsGenericType && (type.IsPublic || type.IsNestedPublic || openType is Type { IsPublic: false, IsNestedPublic: false }) && type.GetGenericTypeDefinition() == (Type)openType;

        private const string EventSourceType = "CsharpcCoreLib.Upstream.System.Diagnostics.Tracing.EventSource, CsharpcUpstream";

        /// <summary>
        /// The framework's EventSource.InitializeDefaultEventSources, run by the program's start-up before its module initializers when it turns
        /// event sources on (EventSourceSupport=true; ModuleCodeGen.DefaultEventSources.cs), as NativeAOT runs it as CoreLib's module initializer:
        /// it creates Microsoft-Windows-DotNETRuntime, FrameworkEventSource, ArrayPoolEventSource and System.Runtime, and preregisters
        /// System.Diagnostics.Metrics (#455).
        /// </summary>
        public static void StartDefaultEventSources() => FrameworkInitializeDefaultEventSources(null);

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = "InitializeDefaultEventSources")]
        private static extern void FrameworkInitializeDefaultEventSources([System.Runtime.CompilerServices.UnsafeAccessorType(EventSourceType)] object type);

        private const string RuntimeEventSourceType = "CsharpcCoreLib.Upstream.System.Diagnostics.Tracing.RuntimeEventSource, CsharpcUpstream";

        /// <summary>AppContext.LogSwitchValues (the slicer forwards the framework's call here, with the event source as an object).</summary>
        public static void LogSwitchValues(object ev) => AppContextImpl.LogSwitchValues(ev);

        /// <summary>RuntimeEventSource.LogAppContextSwitch, the System.Runtime source's AppContextSwitch event (id 1).</summary>
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "LogAppContextSwitch")]
        internal static extern void LogAppContextSwitch([System.Runtime.CompilerServices.UnsafeAccessorType(RuntimeEventSourceType)] object ev, string switchName, int value);

        /// <summary>XplatEventLogger.InitializePersistentListener: no LTTng listener (CoreCLR's FEATURE_EVENTSOURCE_XPLAT), as in NativeAOT.</summary>
        public static System.Diagnostics.Tracing.EventListener InitializePersistentListener() => null;

        /// <summary>The [UnmanagedCallersOnly] overload, CoreCLR's entry from native start-up, which csharpc never takes.</summary>
#pragma warning disable CS8500 // (the [UnmanagedCallersOnly] overload's out parameter for an exception, never written here)
        public static unsafe void InitializeDefaultEventSources(Exception* pException) { }
#pragma warning restore CS8500
    }
}
