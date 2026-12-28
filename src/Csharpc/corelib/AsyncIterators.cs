// Async iterators compiled from IL and IValueTaskSource-backed ValueTasks (docs/10-async.md).
//
// The C# compiler turns `async IAsyncEnumerable<T>` methods into a class that is its own enumerator
// and its own IValueTaskSource<bool>: MoveNextAsync() resets a ManualResetValueTaskSourceCore<bool>,
// drives the state machine through AsyncIteratorMethodBuilder.MoveNext, and returns either a completed
// ValueTask<bool> or `new ValueTask<bool>(this, version)`. csrt's ValueTask is a task pointer, so a
// ValueTask over an IValueTaskSource is bridged to a task: completed at once when the source already
// is, else when the source invokes the continuation registered through OnCompleted. The bridge calls
// GetResult exactly once, after completion, as an awaiter of the ValueTask would.
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.CompilerServices.AsyncIteratorMethodBuilder")]
    public struct AsyncIteratorMethodBuilderImpl
    {
        private object _box;

        public static AsyncIteratorMethodBuilderImpl Create() { return default(AsyncIteratorMethodBuilderImpl); }

        public void MoveNext<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine =>
            AsyncBuilderCore.Start(ref stateMachine);

        public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine =>
            AsyncBuilderCore.AwaitOnCompleted(ref _box, ref awaiter, ref stateMachine);

        public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine =>
            AsyncBuilderCore.AwaitUnsafeOnCompleted(ref _box, ref awaiter, ref stateMachine);

        public void Complete() { _box = null; }
    }

    internal static class ValueTaskSourceSentinel
    {
        private static Action<object> s_completed;

        /// <summary>Stored as the continuation once the operation completed (published once, compared by reference).</summary>
        public static Action<object> Completed
        {
            get
            {
                var s = s_completed;
                if (s != null) return s;
                Action<object> created = Nothing;
                return Interlocked.CompareExchange(ref s_completed, created, null) ?? created;
            }
        }

        private static void Nothing(object state) => throw new InvalidOperationException("Operation is not valid due to the current state of the object.");

        public static void Invalid() => throw new InvalidOperationException("Operation is not valid due to the current state of the object.");
    }

    // Port of .NET's ManualResetValueTaskSourceCore<TResult> (release/11.0): OnCompleted captures the
    // execution context (FlowExecutionContext) and the SynchronizationContext or non-default TaskScheduler
    /// <summary>
    /// Non-generic state machine behind ManualResetValueTaskSourceCoreImpl&lt;TResult&gt;: holds every
    /// TResult-independent field and method once instead of duplicating continuation/context dispatch
    /// and its static callback lambda for every instantiated TResult.
    /// </summary>
    internal struct ManualResetValueTaskSourceCoreState
    {
        private static readonly SendOrPostCallback s_postToContext = static s =>
        {
            var c = (ValueTaskSourceContinuation)s;
            c.Continuation(c.State);
        };

        private Action<object> _continuation;
        private object _continuationState;
        private object _capturedContext; // a SynchronizationContext or a TaskScheduler
        private ExecutionFlow _executionFlow; // the captured context's flow (null: the default context)
        private ExceptionDispatchInfo _error;
        private short _version;
        private int _completed;
        private bool _hasExecutionContext; // ExecutionContext.Capture() returned non-null (flow not suppressed)
        private bool _runContinuationsAsynchronously;

        internal bool RunContinuationsAsynchronously
        {
            get => _runContinuationsAsynchronously;
            set => _runContinuationsAsynchronously = value;
        }

        internal short Version => _version;

        internal void Reset()
        {
            _version++;
            _continuation = null;
            _continuationState = null;
            _error = null;
            _executionFlow = null;
            _hasExecutionContext = false;
            _capturedContext = null;
            Volatile.Write(ref _completed, 0);
        }

        internal void SetException(Exception error)
        {
            _error = ExceptionDispatchInfo.Capture(error);
            SignalCompletion();
        }

        internal ValueTaskSourceStatus GetStatus(short token)
        {
            ValidateToken(token);
            return Volatile.Read(ref _continuation) == null || Volatile.Read(ref _completed) == 0 ? ValueTaskSourceStatus.Pending
                : _error == null ? ValueTaskSourceStatus.Succeeded
                : _error.SourceException is OperationCanceledException ? ValueTaskSourceStatus.Canceled
                : ValueTaskSourceStatus.Faulted;
        }

        internal void EnsureCompleted(short token)
        {
            if (token != _version || Volatile.Read(ref _completed) == 0) ValueTaskSourceSentinel.Invalid();
        }

        internal void ValidateForGetResult(short token)
        {
            if (token != _version || Volatile.Read(ref _completed) == 0 || _error != null) ThrowForFailedGetResult(token);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ThrowForFailedGetResult(short token)
        {
            if (token != _version || Volatile.Read(ref _completed) == 0) ValueTaskSourceSentinel.Invalid();
            _error.Throw();
        }

        internal void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (continuation == null) throw new ArgumentNullException("continuation");
            ValidateToken(token);
            bool hasEc = false;
            ExecutionFlow flow = null;
            if ((flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0 && !ExecutionContextImpl.IsFlowSuppressed())
            {
                hasEc = true;
                flow = ExecutionFlow.Current;
            }
            object capturedCtx = null;
            if ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
            {
                SynchronizationContext sc = SynchronizationContextImpl.CurrentCustom;
                if (sc != null) capturedCtx = sc;
                else if (TaskSupport.t_currentScheduler is { } ts && ts != TaskSchedulerImpl.Default) capturedCtx = ts; // TaskScheduler.Current, unless Default
            }
            object stored = Volatile.Read(ref _continuation);
            if (stored == null)
            {
                _hasExecutionContext = hasEc;
                _executionFlow = flow;
                _capturedContext = capturedCtx;
                _continuationState = state;
                stored = Interlocked.CompareExchange(ref _continuation, continuation, null);
                if (stored == null) return;
            }
            // Already completed.
            if (!ReferenceEquals(stored, ValueTaskSourceSentinel.Completed)) ValueTaskSourceSentinel.Invalid();
            switch (capturedCtx)
            {
                case null:
                    if (hasEc) ThreadPool.QueueUserWorkItem(continuation, state, preferLocal: true);
                    else ThreadPool.UnsafeQueueUserWorkItem(continuation, state, preferLocal: true);
                    break;
                case SynchronizationContext sc:
                    sc.Post(s_postToContext, new ValueTaskSourceContinuation(continuation, state));
                    break;
                case TaskScheduler ts:
                    Task.Factory.StartNew(continuation, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, ts);
                    break;
            }
        }

        private void ValidateToken(short token)
        {
            if (token != _version) ValueTaskSourceSentinel.Invalid();
        }

        internal void SignalCompletion()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) ValueTaskSourceSentinel.Invalid();
            var continuation = Volatile.Read(ref _continuation) ?? Interlocked.CompareExchange(ref _continuation, ValueTaskSourceSentinel.Completed, null);
            if (continuation == null) return;
            if (!_hasExecutionContext)
            {
                if (_capturedContext == null)
                {
                    if (_runContinuationsAsynchronously) ThreadPool.UnsafeQueueUserWorkItem(continuation, _continuationState, preferLocal: true);
                    else continuation(_continuationState);
                }
                else InvokeSchedulerContinuation();
                return;
            }
            // .NET's InvokeContinuationWithContext: the continuation runs in the captured context, and the
            // completing thread gets its own context and SynchronizationContext back afterwards.
            ExecutionFlow saved = ExecutionFlow.Current;
            SynchronizationContext savedContext = SynchronizationContext.Current;
            ExecutionFlow.Current = _executionFlow;
            try
            {
                if (_capturedContext == null)
                {
                    if (_runContinuationsAsynchronously) ThreadPool.QueueUserWorkItem(continuation, _continuationState, preferLocal: true);
                    else continuation(_continuationState);
                }
                else InvokeSchedulerContinuation();
            }
            finally
            {
                ExecutionFlow.Current = saved;
                if (SynchronizationContext.Current != savedContext) SynchronizationContext.SetSynchronizationContext(savedContext);
            }
        }

        private void InvokeSchedulerContinuation()
        {
            switch (_capturedContext)
            {
                case SynchronizationContext sc:
                    sc.Post(s_postToContext, new ValueTaskSourceContinuation(_continuation, _continuationState));
                    break;
                case TaskScheduler ts:
                    Task.Factory.StartNew(_continuation, _continuationState, CancellationToken.None, TaskCreationOptions.DenyChildAttach, ts);
                    break;
            }
        }
    }

    // ManualResetValueTaskSourceCore<TResult>: the state machine backing an IValueTaskSource<TResult>
    // (channels, pipes, sockets, async iterators). Flows ExecutionContext (FlowExecutionContext) and
    // honors the registering thread's SynchronizationContext or non-default TaskScheduler
    // (UseSchedulingContext); the continuation runs inline on the completing thread unless one was captured
    // or RunContinuationsAsynchronously is set, and is queued when it is registered after completion.
    // The pooling async builders' boxes are this struct too (AsyncBuilders.cs).
    [Shadows("System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore`1")]
    public struct ManualResetValueTaskSourceCoreImpl<TResult>
    {
        private ManualResetValueTaskSourceCoreState _state;
        private TResult _result;

        public bool RunContinuationsAsynchronously
        {
            get => _state.RunContinuationsAsynchronously;
            set => _state.RunContinuationsAsynchronously = value;
        }

        public void Reset()
        {
            _state.Reset();
            _result = default(TResult);
        }

        public void SetResult(TResult result)
        {
            _result = result;
            _state.SignalCompletion();
        }

        public void SetException(Exception error) => _state.SetException(error);

        public short Version => _state.Version;

        public ValueTaskSourceStatus GetStatus(short token) => _state.GetStatus(token);

        internal void EnsureCompleted(short token) => _state.EnsureCompleted(token);

        public TResult GetResult(short token)
        {
            _state.ValidateForGetResult(token);
            return _result;
        }

        public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _state.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>.NET's TupleSlim&lt;Action&lt;object&gt;, object&gt;: a continuation posted to a SynchronizationContext.</summary>
    internal sealed class ValueTaskSourceContinuation
    {
        internal readonly Action<object> Continuation;
        internal readonly object State;
        internal ValueTaskSourceContinuation(Action<object> continuation, object state) { Continuation = continuation; State = state; }
    }

    /// <summary>A task over a pending IValueTaskSource&lt;T&gt;: ValueTask&lt;T&gt;.AsTask() (corelib/Tasks/ValueTaskOfT.cs).</summary>
    internal static unsafe class ValueTaskSourceBridge<TResult>
    {
        // A static continuation (no delegate per call) whose state is the task itself: the task carries the
        // source and the token after its result, so it is one object. The collector scans a task's whole
        // payload, which keeps the source alive until it completes.
        private static readonly Action<object> s_complete = static state => Complete(state);

        // csrt_Task's payload offset (async.c; FunctionCodeGen.Async.cs TaskPayloadOffset), then the result's
        // storage rounded to pointers: where the source and the token go.
        private static int ExtraOffset => (IntPtr.Size == 8 ? 56 : 40) + ((CoreIntrinsics.SizeOf<TResult>() + IntPtr.Size - 1) & -IntPtr.Size);

        /// <summary>
        /// ValueTask&lt;TResult&gt;.AsTask() of a pending source (as .NET's ValueTaskSourceAsTask): a task the source
        /// completes, calling GetResult exactly once.
        /// </summary>
        internal static Task<TResult> TaskFor(IValueTaskSource<TResult> source, short token)
        {
            // A pending task (a TaskCompletionSource<TResult>, which is its task) with room for the source and token,
            // stamped with Task<TResult>'s method table so `task is Task<TResult>` (TaskToAsyncResult.Unwrap<T>) succeeds.
            IntPtr task = CoreIntrinsics.NewTypedTask<TResult>(ExtraOffset - (IntPtr.Size == 8 ? 56 : 40) + 2 * IntPtr.Size);
            byte* extra = (byte*)task + ExtraOffset;
            // Managed store so the nursery and concurrent GC write-barrier passes instrument it.
            Unsafe.AsRef<object>(extra) = source;
            *(short*)(extra + IntPtr.Size) = token;
            object promise = CoreIntrinsics.PointerToObject(task);
            source.OnCompleted(s_complete, promise, token, ValueTaskSourceOnCompletedFlags.None);
            return CoreIntrinsics.ReinterpretAs<Task<TResult>>(promise);
        }

        private static void Complete(object state)
        {
            byte* extra = (byte*)CoreIntrinsics.ObjectToPointer(state) + ExtraOffset;
            var source = (IValueTaskSource<TResult>)CoreIntrinsics.PointerToObject(*(IntPtr*)extra);
            short token = *(short*)(extra + IntPtr.Size);
            *(IntPtr*)extra = IntPtr.Zero; // the completed task no longer keeps the source alive
            var promise = CoreIntrinsics.ReinterpretAs<TaskCompletionSource<TResult>>(state);
            TResult result;
            try { result = source.GetResult(token); }
            catch (Exception e) { CoreIntrinsics.TryFaultAsyncTask(promise.Task, e); return; }
            promise.SetResult(result);
        }
    }

    /// <summary>new ValueTask(IValueTaskSource, short) as a csrt task.</summary>
    internal static unsafe class ValueTaskSourceBridge
    {
        /// <summary>A pending csrt task with a payload of this many bytes (also used by ValueTaskSourceBridge&lt;T&gt;).</summary>
        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "csrt_task_new")]
        internal static extern IntPtr NewTask(int payloadSize);

        // csrt_Task's payload offset (async.c; FunctionCodeGen.Async.cs TaskPayloadOffset): stores (source, token).
        private static int ExtraOffset => IntPtr.Size == 8 ? 56 : 40;

        private static readonly Action<object> s_complete = static state => Complete(state);

        public static Task Create(IValueTaskSource source, short token)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (source.GetStatus(token) != ValueTaskSourceStatus.Pending)
            {
                try { source.GetResult(token); }
                catch (Exception e)
                {
                    var faulted = new TaskCompletionSource();
                    CoreIntrinsics.TryFaultAsyncTask(faulted.Task, e);
                    return faulted.Task;
                }
                return Task.CompletedTask;
            }
            IntPtr task = NewTask(2 * IntPtr.Size);
            byte* extra = (byte*)task + ExtraOffset;
            // Managed store so the nursery and concurrent GC write-barrier passes instrument it.
            Unsafe.AsRef<object>(extra) = source;
            *(short*)(extra + IntPtr.Size) = token;
            object promise = CoreIntrinsics.PointerToObject(task);
            source.OnCompleted(s_complete, promise, token, ValueTaskSourceOnCompletedFlags.None);
            return CoreIntrinsics.ReinterpretAs<Task>(promise);
        }

        private static void Complete(object state)
        {
            byte* extra = (byte*)CoreIntrinsics.ObjectToPointer(state) + ExtraOffset;
            var source = (IValueTaskSource)CoreIntrinsics.PointerToObject(*(IntPtr*)extra);
            short token = *(short*)(extra + IntPtr.Size);
            *(IntPtr*)extra = IntPtr.Zero; // the completed task no longer keeps the source alive
            var promise = CoreIntrinsics.ReinterpretAs<TaskCompletionSource>(state);
            try { source.GetResult(token); }
            catch (Exception e) { CoreIntrinsics.TryFaultAsyncTask(promise.Task, e); return; }
            promise.SetResult();
        }
    }

    // `await foreach (var x in source.WithCancellation(token))` / `.ConfigureAwait(false)`.
    [Shadows("System.Runtime.CompilerServices.ConfiguredCancelableAsyncEnumerable`1")]
    public struct ConfiguredCancelableAsyncEnumerableImpl<T>
    {
        private readonly IAsyncEnumerable<T> _enumerable;
        private readonly CancellationToken _cancellationToken;
        private readonly bool _continueOnCapturedContext;

        internal ConfiguredCancelableAsyncEnumerableImpl(IAsyncEnumerable<T> enumerable, bool continueOnCapturedContext, CancellationToken cancellationToken)
        {
            _enumerable = enumerable;
            _continueOnCapturedContext = continueOnCapturedContext;
            _cancellationToken = cancellationToken;
        }

        public ConfiguredCancelableAsyncEnumerableImpl<T> ConfigureAwait(bool continueOnCapturedContext) =>
            new ConfiguredCancelableAsyncEnumerableImpl<T>(_enumerable, continueOnCapturedContext, _cancellationToken);

        public ConfiguredCancelableAsyncEnumerableImpl<T> WithCancellation(CancellationToken cancellationToken) =>
            new ConfiguredCancelableAsyncEnumerableImpl<T>(_enumerable, _continueOnCapturedContext, cancellationToken);

        public Enumerator GetAsyncEnumerator()
        {
            // csharpc's own async iterators (LLVM coroutines) can't pass a token to their
            // [EnumeratorCancellation] parameter after the call: say so rather than ignore it.
            if (_cancellationToken.CanBeCanceled && CoreIntrinsics.IsCoroutineIterator(_enumerable))
                throw new NotSupportedException("csharpc: WithCancellation on an async iterator compiled from C# source is not supported yet (the token would not reach its [EnumeratorCancellation] parameter).");
            return new Enumerator(_enumerable.GetAsyncEnumerator(_cancellationToken), _continueOnCapturedContext);
        }

        [Shadows("System.Runtime.CompilerServices.ConfiguredCancelableAsyncEnumerable`1+Enumerator")]
        public struct Enumerator
        {
            private readonly IAsyncEnumerator<T> _enumerator;
            private readonly bool _continueOnCapturedContext;

            internal Enumerator(IAsyncEnumerator<T> enumerator, bool continueOnCapturedContext)
            {
                _enumerator = enumerator;
                _continueOnCapturedContext = continueOnCapturedContext;
            }

            public ConfiguredValueTaskAwaitable<bool> MoveNextAsync() => _enumerator.MoveNextAsync().ConfigureAwait(_continueOnCapturedContext);

            public T Current => _enumerator.Current;

            public ConfiguredValueTaskAwaitable DisposeAsync() => _enumerator.DisposeAsync().ConfigureAwait(_continueOnCapturedContext);
        }
    }

    [ShadowMembers("System.Threading.Tasks.TaskAsyncEnumerableExtensions")]
    internal static class TaskAsyncEnumerableExtensionsImpl
    {
        public static ConfiguredCancelableAsyncEnumerableImpl<T> WithCancellation<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
        {
            if (source == null) throw new ArgumentNullException("source");
            return new ConfiguredCancelableAsyncEnumerableImpl<T>(source, true, cancellationToken);
        }

        public static ConfiguredCancelableAsyncEnumerableImpl<T> ConfigureAwait<T>(IAsyncEnumerable<T> source, bool continueOnCapturedContext)
        {
            if (source == null) throw new ArgumentNullException("source");
            return new ConfiguredCancelableAsyncEnumerableImpl<T>(source, continueOnCapturedContext, default(CancellationToken));
        }

        // `await using (resource.ConfigureAwait(false))`; .NET doesn't check for null here, DisposeAsync throws.
        public static ConfiguredAsyncDisposableImpl ConfigureAwait(IAsyncDisposable source, bool continueOnCapturedContext) =>
            new ConfiguredAsyncDisposableImpl(source, continueOnCapturedContext);
    }

    [Shadows("System.Runtime.CompilerServices.ConfiguredAsyncDisposable")]
    public struct ConfiguredAsyncDisposableImpl
    {
        private readonly IAsyncDisposable _source;
        private readonly bool _continueOnCapturedContext;

        internal ConfiguredAsyncDisposableImpl(IAsyncDisposable source, bool continueOnCapturedContext)
        {
            _source = source;
            _continueOnCapturedContext = continueOnCapturedContext;
        }

        public ConfiguredValueTaskAwaitable DisposeAsync() => _source.DisposeAsync().ConfigureAwait(_continueOnCapturedContext);
    }
}
