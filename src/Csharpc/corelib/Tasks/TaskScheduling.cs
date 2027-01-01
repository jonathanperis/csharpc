// TaskScheduler, TaskFactory / TaskFactory<TResult> (Task.Factory.StartNew) and Task.ContinueWith over
// the C runtime's tasks (runtime/async.c). A started task is a TaskCompletionSource's task completed by
// a work item: on the thread pool for TaskScheduler.Default, or handed to a custom scheduler's
// QueueTask, whose TryExecuteTask runs it (TaskScheduler.Current is that scheduler meanwhile). The
// results follow dotnet/runtime: argument validation and messages, canceled vs faulted (a token
// canceled before the work runs, or an OperationCanceledException once it is canceled), continuation
// options (NotOn*/OnlyOn*, early cancellation unless LazyCancellation). A child task attached to its
// parent (AttachedToParent where a parent would accept it) throws NotSupportedException instead of
// silently not being waited for.
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [Shadows("System.Threading.Tasks.TaskScheduler")]
    public abstract class TaskSchedulerImpl
    {
        private static TaskSchedulerImpl s_default;
        private static int s_taskSchedulerIdCounter;
        private volatile int m_taskSchedulerId;

        private sealed class PendingWork { internal object Work; }

        // Tasks queued to this (custom) scheduler, with their work item (Action or TaskWork) until it runs.
        // ConditionalWeakTable keeps O(1) lookup and lets completed tasks be collected without leaking.
        private readonly ConditionalWeakTable<Task, PendingWork> _pending = new ConditionalWeakTable<Task, PendingWork>();

        protected TaskSchedulerImpl() { }

        public static TaskSchedulerImpl Default
        {
            get
            {
                if (s_default == null) Interlocked.CompareExchange(ref s_default, new ThreadPoolTaskSchedulerImpl(), null);
                return s_default;
            }
        }

        public static TaskSchedulerImpl Current => TaskSupport.t_currentScheduler ?? Default;

        public virtual int MaximumConcurrencyLevel => int.MaxValue;

        public int Id
        {
            get
            {
                int id = m_taskSchedulerId;
                if (id == 0)
                {
                    int newId;
                    do newId = Interlocked.Increment(ref s_taskSchedulerIdCounter);
                    while (newId == 0);
                    Interlocked.CompareExchange(ref m_taskSchedulerId, newId, 0);
                    id = m_taskSchedulerId;
                }
                return id;
            }
        }

        protected internal abstract void QueueTask(Task task);
        protected abstract bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued);
        protected abstract IEnumerable<Task> GetScheduledTasks();
        protected internal virtual bool TryDequeue(Task task) => false;

        protected bool TryExecuteTask(Task task)
        {
            object work = null;
            bool known = false;
            lock (_pending)
            {
                if (_pending.TryGetValue(task, out PendingWork entry))
                {
                    known = true;
                    work = entry.Work;
                    if (work != null) entry.Work = null;
                }
            }
            if (!known) throw new InvalidOperationException("ExecuteTask may not be called for a task which was previously queued to a different TaskScheduler.");
            if (work == null) return false; // ran already (the entry stays: the task was queued here)
            if (work is Action action) action();
            else ((TaskWork)work).Execute();
            return true;
        }

        internal void Schedule(Task task, Action work) => ScheduleCore(task, work);

        internal void Schedule(Task task, TaskWork work) => ScheduleCore(task, work);

        private void ScheduleCore(Task task, object work)
        {
            if (CoreIntrinsics.EventSourcesOn()) UpstreamTaskEventSources.Tpl(); // (#455: Task.ScheduleAndStart reads TplEventSource.Log)
            TaskSupport.MarkQueued(task); // Task.Status: WaitingToRun from here, Running once the work starts
            if (this is ThreadPoolTaskSchedulerImpl)
            {
                if (work is TaskWork tw) ThreadPoolImpl.QueueStateFlow(TaskWork.s_execute, tw);
                else ThreadPoolImpl.QueueActionFlow((Action)work);
                return;
            }
            lock (_pending)
            {
                _pending.Remove(task);
                _pending.Add(task, new PendingWork { Work = work });
            }
            // .NET (Task.ScheduleAndStart): a scheduler that refuses the task makes Start/StartNew throw a
            // TaskSchedulerException wrapping its exception.
            try { QueueTask(task); }
            catch (Exception e)
            {
                lock (_pending) _pending.Remove(task);
                throw new TaskSchedulerException(e);
            }
        }

        // Task.InternalRunSynchronously(scheduler, waitForCompletion: false), which TaskFactory.FromAsync and
        // synchronous ContinueWith use: the default scheduler runs inline on the calling thread; a custom one
        // is asked through TryExecuteTaskInline first and gets the task queued when it declines.
        internal void RunInline(Task task, Action work) => RunInlineCore(task, work);

        internal void RunInline(Task task, TaskWork work) => RunInlineCore(task, work);

        private void RunInlineCore(Task task, object work)
        {
            if (CoreIntrinsics.EventSourcesOn()) UpstreamTaskEventSources.Tpl();
            TaskSupport.MarkQueued(task);
            if (this is ThreadPoolTaskSchedulerImpl)
            {
                if (work is TaskWork tw) tw.Execute();
                else ((Action)work)();
                return;
            }
            lock (_pending)
            {
                _pending.Remove(task);
                _pending.Add(task, new PendingWork { Work = work });
            }
            try
            {
                if (!TryExecuteTaskInline(task, false)) QueueTask(task);
            }
            catch (Exception e)
            {
                lock (_pending) _pending.Remove(task);
                throw new TaskSchedulerException(e);
            }
        }

        public static TaskSchedulerImpl FromCurrentSynchronizationContext() =>
            throw new InvalidOperationException("The current SynchronizationContext may not be used as a TaskScheduler.");

        // Raised when an unobserved faulted task is finalized: csharpc never finalizes tasks.
        public static event EventHandler<UnobservedTaskExceptionEventArgs> UnobservedTaskException
        {
            add { }
            remove { }
        }
    }

    // TaskScheduler.UnobservedTaskException's arguments (UnobservedTaskExceptionEventArgs.cs): the event never
    // fires in csharpc (tasks aren't finalized), but handlers that read them compile.
    [Shadows("System.Threading.Tasks.UnobservedTaskExceptionEventArgs")]
    public class UnobservedTaskExceptionEventArgsImpl : EventArgs
    {
        private readonly AggregateException _exception;
        internal bool _observed;

        public UnobservedTaskExceptionEventArgsImpl(AggregateException exception) => _exception = exception;

        public void SetObserved() => _observed = true;

        public bool Observed => _observed;

        public AggregateException Exception => _exception;
    }

    [Shadows("System.Threading.Tasks.ThreadPoolTaskScheduler")] // .NET's name, as GetType() reports it
    internal sealed class ThreadPoolTaskSchedulerImpl : TaskSchedulerImpl
    {
        protected internal override void QueueTask(Task task) { }
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => null;
    }

    internal static class TaskSupport
    {
        [ThreadStatic] internal static TaskSchedulerImpl t_currentScheduler;

        private const TaskCreationOptions ValidCreationOptions = TaskCreationOptions.AttachedToParent | TaskCreationOptions.DenyChildAttach
            | TaskCreationOptions.HideScheduler | TaskCreationOptions.LongRunning | TaskCreationOptions.PreferFairness
            | TaskCreationOptions.RunContinuationsAsynchronously;

        // A delegate task started here is a TaskCompletionSource's task: the runtime is told it is queued and
        // then running, so Task.Status reports WaitingToRun / Running like .NET's (async.c, TF_* flags).
        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "csrt_task_mark_queued")]
        private static extern void MarkQueued(IntPtr task);
        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "csrt_task_mark_running")]
        private static extern void MarkRunning(IntPtr task);
        internal static void MarkQueued(Task task) => MarkQueued(CoreIntrinsics.ObjectToPointer(task));
        internal static void MarkRunning(Task task) => MarkRunning(CoreIntrinsics.ObjectToPointer(task));
        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "csrt_task_mark_waiting_children")]
        private static extern void MarkWaitingForChildren(IntPtr task);
        internal static void MarkWaitingForChildren(Task task) => MarkWaitingForChildren(CoreIntrinsics.ObjectToPointer(task));

        internal static void CheckCreationOptions(TaskCreationOptions creationOptions)
        {
            if ((creationOptions & ~ValidCreationOptions) != 0) throw new ArgumentOutOfRangeException("creationOptions");
        }

        // ---- attached child tasks ------------------------------------------------------------------
        // A delegate task without DenyChildAttach is a parent while its body runs: tasks created then with
        // AttachedToParent join it, and it completes only when its body and all of them have, faulted with
        // their exceptions as in .NET (a child's AggregateException, after the body's own exception).

        internal sealed class ParentScope
        {
            private readonly object _lock = new object();
            private int _pending = 1;                    // the body, then one per attached child
            private List<Exception> _exceptions;
            private bool _canceled;
            private readonly Action<List<Exception>, bool> _finish;
            internal Task Task; // the parent: reported WaitingForChildrenToComplete once its body is done with children pending

            internal ParentScope(Action<List<Exception>, bool> finish) { _finish = finish; }

            internal void AddChild(Task child)
            {
                lock (_lock) _pending++;
                child.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
                {
                    if (child.IsFaulted) lock (_lock) (_exceptions ??= new List<Exception>()).Add(child.Exception);
                    Release();
                });
            }

            internal void BodyDone(Exception exception, bool canceled)
            {
                bool waiting;
                lock (_lock)
                {
                    if (exception != null) (_exceptions ??= new List<Exception>()).Insert(0, exception);
                    _canceled = canceled;
                    waiting = _pending > 1;
                }
                if (waiting && Task != null) MarkWaitingForChildren(Task);
                Release();
            }

            private void Release()
            {
                bool last;
                lock (_lock) last = --_pending == 0;
                if (last) _finish(_exceptions, _canceled);
            }
        }

        [ThreadStatic] internal static ParentScope t_parent;

        /// <summary>A task just created with `options`: attached to the running parent task, if it asks to be and there is one.</summary>
        internal static void AttachToParent(Task child, TaskCreationOptions options)
        {
            if ((options & TaskCreationOptions.AttachedToParent) != 0 && t_parent is { } parent) parent.AddChild(child);
        }

        /// <summary>Runs `body` as the task's work: scheduler context, cancellation, children and outcome as in .NET.</summary>
        internal static Action Work(Action body, TaskCompletionSource tcs, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler) =>
            Work(() => { body(); return 0; }, (exceptions, canceled, _) =>
            {
                if (exceptions != null) tcs.TrySetException(exceptions);
                else if (canceled) tcs.TrySetCanceled(token);
                else tcs.TrySetResult();
            }, tcs.Task, token, options, scheduler);

        internal static Action Work<TResult>(Func<TResult> body, TaskCompletionSource<TResult> tcs, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler) =>
            Work(body, (exceptions, canceled, result) =>
            {
                if (exceptions != null) tcs.TrySetException(exceptions);
                else if (canceled) tcs.TrySetCanceled(token);
                else tcs.TrySetResult(result);
            }, tcs.Task, token, options, scheduler);

        private static Action Work<TResult>(Func<TResult> body, Action<List<Exception>, bool, TResult> finish, Task task,
            CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler)
        {
            return () =>
            {
                TaskSchedulerImpl savedScheduler = t_currentScheduler;
                ParentScope savedParent = t_parent;
                IntPtr savedFlow = ExecutionFlow.RawCurrent;
                SynchronizationContext savedContext = SynchronizationContext.Current;
                t_currentScheduler = (options & TaskCreationOptions.HideScheduler) != 0 || scheduler is ThreadPoolTaskSchedulerImpl ? null : scheduler;
                TResult result = default;
                ParentScope scope = (options & TaskCreationOptions.DenyChildAttach) == 0
                    ? new ParentScope((exceptions, canceled) => finish(exceptions, canceled, result)) { Task = task }
                    : null;
                t_parent = scope;
                IntPtr savedTask = ColdTasks.SwapCurrent(CoreIntrinsics.ObjectToPointer(task)); // Task.CurrentId
                Exception error = null;
                bool canceled = false;
                try
                {
                    if (token.IsCancellationRequested) canceled = true;
                    else
                    {
                        MarkRunning(task);
                        result = body();
                    }
                }
                catch (OperationCanceledException oce) when (token.IsCancellationRequested && oce.CancellationToken == token) { canceled = true; }
                catch (Exception e) { error = e; }
                finally
                {
                    t_currentScheduler = savedScheduler;
                    t_parent = savedParent;
                    ColdTasks.SwapCurrent(savedTask);
                    if (ExecutionFlow.RawCurrent != savedFlow) ExecutionFlow.RawCurrent = savedFlow;
                    if (SynchronizationContext.Current != savedContext) SynchronizationContext.SetSynchronizationContext(savedContext);
                }
                if (scope != null) scope.BodyDone(error, canceled);
                else finish(error == null ? null : new List<Exception>(1) { error }, canceled, result);
            };
        }

        [ThreadStatic] private static int t_inlineDepth;
        private const int MaxInlineDepth = 16;

        internal static Task StartNew(Action action, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler)
        {
            if (scheduler == null) throw new ArgumentNullException("scheduler");
            if (action == null) throw new ArgumentNullException("action");
            CheckCreationOptions(options);
            var tcs = new TaskCompletionSource();
            AttachToParent(tcs.Task, options);
            TaskState.SetOptions(tcs.Task, options);
            scheduler.Schedule(tcs.Task, new ActionWork(tcs.Task, null, action, token, options, 0, scheduler));
            return tcs.Task;
        }

        internal static Task StartNew(Action<object> action, object state, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler)
        {
            if (scheduler == null) throw new ArgumentNullException("scheduler");
            if (action == null) throw new ArgumentNullException("action");
            CheckCreationOptions(options);
            var tcs = new TaskCompletionSource(state);
            AttachToParent(tcs.Task, options);
            TaskState.SetOptions(tcs.Task, options);
            scheduler.Schedule(tcs.Task, new StateActionWork(tcs.Task, null, action, state, token, options, 0, scheduler));
            return tcs.Task;
        }

        internal static Task<TResult> StartNew<TResult>(Func<TResult> function, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler)
        {
            if (scheduler == null) throw new ArgumentNullException("scheduler");
            if (function == null) throw new ArgumentNullException("function");
            CheckCreationOptions(options);
            var tcs = new TaskCompletionSource<TResult>();
            AttachToParent(tcs.Task, options);
            TaskState.SetOptions(tcs.Task, options);
            scheduler.Schedule(tcs.Task, new FuncWork<TResult>(tcs.Task, null, function, token, options, 0, scheduler));
            return tcs.Task;
        }

        internal static Task<TResult> StartNew<TResult>(Func<object, TResult> function, object state, CancellationToken token, TaskCreationOptions options, TaskSchedulerImpl scheduler)
        {
            if (scheduler == null) throw new ArgumentNullException("scheduler");
            if (function == null) throw new ArgumentNullException("function");
            CheckCreationOptions(options);
            var tcs = new TaskCompletionSource<TResult>(state);
            AttachToParent(tcs.Task, options);
            TaskState.SetOptions(tcs.Task, options);
            scheduler.Schedule(tcs.Task, new StateFuncWork<TResult>(tcs.Task, null, function, state, token, options, 0, scheduler));
            return tcs.Task;
        }

        // ---- ContinueWith -------------------------------------------------------------------------

        private const TaskContinuationOptions NotOnAnything = TaskContinuationOptions.NotOnCanceled | TaskContinuationOptions.NotOnFaulted
            | TaskContinuationOptions.NotOnRanToCompletion;
        private const TaskContinuationOptions CreationOptionsMask = TaskContinuationOptions.PreferFairness | TaskContinuationOptions.LongRunning
            | TaskContinuationOptions.DenyChildAttach | TaskContinuationOptions.HideScheduler | TaskContinuationOptions.AttachedToParent
            | TaskContinuationOptions.RunContinuationsAsynchronously;

        internal static TaskCreationOptions CreationOptionsFromContinuationOptions(TaskContinuationOptions continuationOptions)
        {
            const TaskContinuationOptions IllegalMask = TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.LongRunning;
            if ((continuationOptions & IllegalMask) == IllegalMask)
                throw new ArgumentOutOfRangeException("continuationOptions", "The specified TaskContinuationOptions combined LongRunning and ExecuteSynchronously.  Synchronous continuations should not be long running.");
            if ((continuationOptions & ~(CreationOptionsMask | NotOnAnything | TaskContinuationOptions.LazyCancellation | TaskContinuationOptions.ExecuteSynchronously)) != 0)
                throw new ArgumentOutOfRangeException("continuationOptions");
            if ((continuationOptions & NotOnAnything) == NotOnAnything)
                throw new ArgumentOutOfRangeException("continuationOptions", "The specified TaskContinuationOptions excluded all continuation kinds.");
            return (TaskCreationOptions)(continuationOptions & CreationOptionsMask);
        }

        internal static bool Excluded(Task antecedent, TaskContinuationOptions options) =>
            antecedent.IsCanceled ? (options & TaskContinuationOptions.NotOnCanceled) != 0
            : antecedent.IsFaulted ? (options & TaskContinuationOptions.NotOnFaulted) != 0
            : (options & TaskContinuationOptions.NotOnRanToCompletion) != 0;

        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "csrt_task_mark_continuation")]
        private static extern void MarkContinuation(IntPtr task);

        private static TaskCreationOptions ValidateContinueWith(object callback, string callbackName, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            if (callback == null) throw new ArgumentNullException(callbackName);
            if (scheduler == null) throw new ArgumentNullException("scheduler");
            return CreationOptionsFromContinuationOptions(options);
        }

        private static Task LaunchContinuation(Task antecedent, Task continuation, TaskWork work, TaskCreationOptions creation, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            if (CoreIntrinsics.EventSourcesOn()) UpstreamTaskEventSources.Tpl(); // (#455: Task.ContinueWithCore reads TplEventSource.Log)
            AttachToParent(continuation, creation);
            TaskState.SetOptions(continuation, creation);
            MarkContinuation(CoreIntrinsics.ObjectToPointer(continuation));
            Hook(antecedent, continuation, work, token, options, scheduler);
            return continuation;
        }

        internal static Task ContinueWith(Task antecedent, Action body, object callback, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler, string callbackName)
        {
            TaskCreationOptions creation = ValidateContinueWith(callback, callbackName, options, scheduler);
            var tcs = new TaskCompletionSource();
            return LaunchContinuation(antecedent, tcs.Task, new ActionWork(tcs.Task, antecedent, body, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task<TResult> ContinueWith<TResult>(Task antecedent, Func<TResult> body, object callback, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(callback, "continuationFunction", options, scheduler);
            var tcs = new TaskCompletionSource<TResult>();
            return (Task<TResult>)LaunchContinuation(antecedent, tcs.Task, new FuncWork<TResult>(tcs.Task, antecedent, body, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task ContinueWith(Task antecedent, Action<Task> continuationAction, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationAction, "continuationAction", options, scheduler);
            var tcs = new TaskCompletionSource();
            return LaunchContinuation(antecedent, tcs.Task, new ContinueActionWork(tcs.Task, antecedent, continuationAction, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task ContinueWith(Task antecedent, Action<Task, object> continuationAction, object state, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationAction, "continuationAction", options, scheduler);
            var tcs = new TaskCompletionSource(state);
            return LaunchContinuation(antecedent, tcs.Task, new ContinueStateActionWork(tcs.Task, antecedent, continuationAction, state, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task<TResult> ContinueWith<TResult>(Task antecedent, Func<Task, TResult> continuationFunction, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationFunction, "continuationFunction", options, scheduler);
            var tcs = new TaskCompletionSource<TResult>();
            return (Task<TResult>)LaunchContinuation(antecedent, tcs.Task, new ContinueFuncWork<TResult>(tcs.Task, antecedent, continuationFunction, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task<TResult> ContinueWith<TResult>(Task antecedent, Func<Task, object, TResult> continuationFunction, object state, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationFunction, "continuationFunction", options, scheduler);
            var tcs = new TaskCompletionSource<TResult>(state);
            return (Task<TResult>)LaunchContinuation(antecedent, tcs.Task, new ContinueStateFuncWork<TResult>(tcs.Task, antecedent, continuationFunction, state, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task ContinueWithResult<TAntecedent>(Task<TAntecedent> antecedent, Action<Task<TAntecedent>> continuationAction, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationAction, "continuationAction", options, scheduler);
            var tcs = new TaskCompletionSource();
            return LaunchContinuation(antecedent, tcs.Task, new ContinueResultActionWork<TAntecedent>(tcs.Task, antecedent, continuationAction, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task ContinueWithResult<TAntecedent>(Task<TAntecedent> antecedent, Action<Task<TAntecedent>, object> continuationAction, object state, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationAction, "continuationAction", options, scheduler);
            var tcs = new TaskCompletionSource(state);
            return LaunchContinuation(antecedent, tcs.Task, new ContinueResultStateActionWork<TAntecedent>(tcs.Task, antecedent, continuationAction, state, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task<TNewResult> ContinueWithResult<TAntecedent, TNewResult>(Task<TAntecedent> antecedent, Func<Task<TAntecedent>, TNewResult> continuationFunction, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationFunction, "continuationFunction", options, scheduler);
            var tcs = new TaskCompletionSource<TNewResult>();
            return (Task<TNewResult>)LaunchContinuation(antecedent, tcs.Task, new ContinueResultFuncWork<TAntecedent, TNewResult>(tcs.Task, antecedent, continuationFunction, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static Task<TNewResult> ContinueWithResult<TAntecedent, TNewResult>(Task<TAntecedent> antecedent, Func<Task<TAntecedent>, object, TNewResult> continuationFunction, object state, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            TaskCreationOptions creation = ValidateContinueWith(continuationFunction, "continuationFunction", options, scheduler);
            var tcs = new TaskCompletionSource<TNewResult>(state);
            return (Task<TNewResult>)LaunchContinuation(antecedent, tcs.Task, new ContinueResultStateFuncWork<TAntecedent, TNewResult>(tcs.Task, antecedent, continuationFunction, state, token, creation, options, scheduler), creation, token, options, scheduler);
        }

        internal static void DispatchContinuation(Task antecedent, Task continuation, TaskWork work, TaskContinuationOptions options, TaskSchedulerImpl scheduler, bool checkAsyncParent)
        {
            if ((options & TaskContinuationOptions.ExecuteSynchronously) != 0
                && (!checkAsyncParent || (antecedent.CreationOptions & TaskCreationOptions.RunContinuationsAsynchronously) == 0)
                && t_inlineDepth < MaxInlineDepth)
            {
                t_inlineDepth++;
                try { scheduler.RunInline(continuation, work); }
                finally { t_inlineDepth--; }
                return;
            }
            scheduler.Schedule(continuation, work);
        }

        private static void Hook(Task antecedent, Task continuation, TaskWork work, CancellationToken token, TaskContinuationOptions options, TaskSchedulerImpl scheduler)
        {
            bool lazy = (options & TaskContinuationOptions.LazyCancellation) != 0;
            if (!lazy && token.IsCancellationRequested) { work.Cancel(); return; }
            if (antecedent.IsCompleted)
            {
                if (Excluded(antecedent, options) || (lazy && token.IsCancellationRequested)) { work.Cancel(); return; }
                DispatchContinuation(antecedent, continuation, work, options, scheduler, checkAsyncParent: false);
                return;
            }
            work.CaptureFlow();
            if (!lazy && token.CanBeCanceled)
            {
                work._registration = token.UnsafeRegister(TaskWork.s_cancel, work);
                if (continuation.IsCompleted) return;
            }
            antecedent.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(work.OnAntecedentCompleted);
        }
    }

    internal abstract class TaskWork
    {
        internal static readonly Action<object> s_execute = static state => ((TaskWork)state).Execute();
        internal static readonly Action<object> s_cancel = static state => ((TaskWork)state).Cancel();

        protected readonly Task _task;
        protected readonly Task _antecedent;
        protected readonly CancellationToken _token;
        private readonly TaskCreationOptions _creationOptions;
        private readonly TaskContinuationOptions _continuationOptions;
        private readonly TaskSchedulerImpl _scheduler;
        internal CancellationTokenRegistration _registration;
        private bool _hasFlow;
        private object _flow;

        protected TaskWork(Task task, Task antecedent, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
        {
            _task = task;
            _antecedent = antecedent;
            _token = token;
            _creationOptions = creationOptions;
            _continuationOptions = continuationOptions;
            _scheduler = scheduler;
        }

        internal void CaptureFlow()
        {
            _hasFlow = true;
            _flow = ExecutionFlow.CaptureObject();
        }

        internal void OnAntecedentCompleted()
        {
            _registration.Dispose();
            if (_task.IsCompleted) return; // canceled early
            if (TaskSupport.Excluded(_antecedent, _continuationOptions) || ((_continuationOptions & TaskContinuationOptions.LazyCancellation) != 0 && _token.IsCancellationRequested))
            {
                Cancel();
                return;
            }
            TaskSupport.DispatchContinuation(_antecedent, _task, this, _continuationOptions, _scheduler, checkAsyncParent: true);
        }

        internal abstract void Cancel();
        protected abstract void RunBody();
        protected abstract void Complete(Exception exception, List<Exception> exceptions, bool canceled);

        private sealed class ParentFinish
        {
            private readonly TaskWork _work;
            internal ParentFinish(TaskWork work) { _work = work; }
            internal void Complete(List<Exception> exceptions, bool canceled) => _work.Complete(null, exceptions, canceled);
        }

        internal void Execute()
        {
            TaskSchedulerImpl savedScheduler = TaskSupport.t_currentScheduler;
            TaskSupport.ParentScope savedParent = TaskSupport.t_parent;
            TaskSupport.t_currentScheduler = (_creationOptions & TaskCreationOptions.HideScheduler) != 0 || _scheduler is ThreadPoolTaskSchedulerImpl ? null : _scheduler;
            IntPtr savedFlow = ExecutionFlow.RawCurrent;
            SynchronizationContext savedContext = SynchronizationContext.Current;
            if (_hasFlow)
            {
                IntPtr desired = _flow == null ? IntPtr.Zero : CoreIntrinsics.ObjectToPointer(_flow);
                if (desired != savedFlow) ExecutionFlow.RawCurrent = desired;
            }
            TaskSupport.ParentScope scope = (_creationOptions & TaskCreationOptions.DenyChildAttach) == 0
                ? new TaskSupport.ParentScope(new ParentFinish(this).Complete) { Task = _task }
                : null;
            TaskSupport.t_parent = scope;
            IntPtr savedTask = ColdTasks.SwapCurrent(CoreIntrinsics.ObjectToPointer(_task)); // Task.CurrentId
            Exception error = null;
            bool canceled = false;
            try
            {
                if (_token.IsCancellationRequested) canceled = true;
                else
                {
                    TaskSupport.MarkRunning(_task);
                    RunBody();
                }
            }
            catch (OperationCanceledException oce) when (_token.IsCancellationRequested && oce.CancellationToken == _token) { canceled = true; }
            catch (Exception e) { error = e; }
            finally
            {
                TaskSupport.t_currentScheduler = savedScheduler;
                TaskSupport.t_parent = savedParent;
                ColdTasks.SwapCurrent(savedTask);
                if (ExecutionFlow.RawCurrent != savedFlow) ExecutionFlow.RawCurrent = savedFlow;
                if (SynchronizationContext.Current != savedContext) SynchronizationContext.SetSynchronizationContext(savedContext);
            }
            if (scope != null) scope.BodyDone(error, canceled);
            else Complete(error, null, canceled);
        }
    }

    internal abstract class VoidTaskWork : TaskWork
    {
        protected VoidTaskWork(Task task, Task antecedent, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { }

        internal sealed override void Cancel() => CoreIntrinsics.ReinterpretAs<TaskCompletionSource>(_task).TrySetCanceled(_token);

        protected sealed override void Complete(Exception exception, List<Exception> exceptions, bool canceled)
        {
            var tcs = CoreIntrinsics.ReinterpretAs<TaskCompletionSource>(_task);
            if (exceptions != null) tcs.TrySetException(exceptions);
            else if (exception != null) tcs.TrySetException(exception);
            else if (canceled) tcs.TrySetCanceled(_token);
            else tcs.TrySetResult();
        }
    }

    internal abstract class ResultTaskWork<TResult> : TaskWork
    {
        protected TResult _result;

        protected ResultTaskWork(Task task, Task antecedent, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { }

        internal sealed override void Cancel() => CoreIntrinsics.ReinterpretAs<TaskCompletionSource<TResult>>(_task).TrySetCanceled(_token);

        protected sealed override void Complete(Exception exception, List<Exception> exceptions, bool canceled)
        {
            var tcs = CoreIntrinsics.ReinterpretAs<TaskCompletionSource<TResult>>(_task);
            if (exceptions != null) tcs.TrySetException(exceptions);
            else if (exception != null) tcs.TrySetException(exception);
            else if (canceled) tcs.TrySetCanceled(_token);
            else tcs.TrySetResult(_result);
        }
    }

    internal sealed class ActionWork : VoidTaskWork
    {
        private readonly Action _action;
        internal ActionWork(Task task, Task antecedent, Action action, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _action = action;
        protected override void RunBody() => _action();
    }

    internal sealed class StateActionWork : VoidTaskWork
    {
        private readonly Action<object> _action;
        private readonly object _state;
        internal StateActionWork(Task task, Task antecedent, Action<object> action, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _action = action; _state = state; }
        protected override void RunBody() => _action(_state);
    }

    internal sealed class ContinueActionWork : VoidTaskWork
    {
        private readonly Action<Task> _action;
        internal ContinueActionWork(Task task, Task antecedent, Action<Task> action, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _action = action;
        protected override void RunBody() => _action(_antecedent);
    }

    internal sealed class ContinueStateActionWork : VoidTaskWork
    {
        private readonly Action<Task, object> _action;
        private readonly object _state;
        internal ContinueStateActionWork(Task task, Task antecedent, Action<Task, object> action, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _action = action; _state = state; }
        protected override void RunBody() => _action(_antecedent, _state);
    }

    internal sealed class ContinueResultActionWork<TAntecedent> : VoidTaskWork
    {
        private readonly Action<Task<TAntecedent>> _action;
        internal ContinueResultActionWork(Task task, Task<TAntecedent> antecedent, Action<Task<TAntecedent>> action, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _action = action;
        protected override void RunBody() => _action((Task<TAntecedent>)_antecedent);
    }

    internal sealed class ContinueResultStateActionWork<TAntecedent> : VoidTaskWork
    {
        private readonly Action<Task<TAntecedent>, object> _action;
        private readonly object _state;
        internal ContinueResultStateActionWork(Task task, Task<TAntecedent> antecedent, Action<Task<TAntecedent>, object> action, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _action = action; _state = state; }
        protected override void RunBody() => _action((Task<TAntecedent>)_antecedent, _state);
    }

    internal sealed class FuncWork<TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<TResult> _func;
        internal FuncWork(Task task, Task antecedent, Func<TResult> func, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _func = func;
        protected override void RunBody() => _result = _func();
    }

    internal sealed class StateFuncWork<TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<object, TResult> _func;
        private readonly object _state;
        internal StateFuncWork(Task task, Task antecedent, Func<object, TResult> func, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _func = func; _state = state; }
        protected override void RunBody() => _result = _func(_state);
    }

    internal sealed class ContinueFuncWork<TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<Task, TResult> _func;
        internal ContinueFuncWork(Task task, Task antecedent, Func<Task, TResult> func, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _func = func;
        protected override void RunBody() => _result = _func(_antecedent);
    }

    internal sealed class ContinueStateFuncWork<TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<Task, object, TResult> _func;
        private readonly object _state;
        internal ContinueStateFuncWork(Task task, Task antecedent, Func<Task, object, TResult> func, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _func = func; _state = state; }
        protected override void RunBody() => _result = _func(_antecedent, _state);
    }

    internal sealed class ContinueResultFuncWork<TAntecedent, TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<Task<TAntecedent>, TResult> _func;
        internal ContinueResultFuncWork(Task task, Task<TAntecedent> antecedent, Func<Task<TAntecedent>, TResult> func, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) => _func = func;
        protected override void RunBody() => _result = _func((Task<TAntecedent>)_antecedent);
    }

    internal sealed class ContinueResultStateFuncWork<TAntecedent, TResult> : ResultTaskWork<TResult>
    {
        private readonly Func<Task<TAntecedent>, object, TResult> _func;
        private readonly object _state;
        internal ContinueResultStateFuncWork(Task task, Task<TAntecedent> antecedent, Func<Task<TAntecedent>, object, TResult> func, object state, CancellationToken token, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskSchedulerImpl scheduler)
            : base(task, antecedent, token, creationOptions, continuationOptions, scheduler) { _func = func; _state = state; }
        protected override void RunBody() => _result = _func((Task<TAntecedent>)_antecedent, _state);
    }

    [Shadows("System.Threading.Tasks.TaskFactory")]
    public partial class TaskFactoryImpl
    {
        private readonly CancellationToken m_defaultCancellationToken;
        private readonly TaskSchedulerImpl m_defaultScheduler;
        private readonly TaskCreationOptions m_defaultCreationOptions;
        private readonly TaskContinuationOptions m_defaultContinuationOptions;

        public TaskFactoryImpl() { }
        public TaskFactoryImpl(CancellationToken cancellationToken) { m_defaultCancellationToken = cancellationToken; }
        public TaskFactoryImpl(TaskScheduler scheduler) { m_defaultScheduler = (TaskSchedulerImpl)(object)scheduler; }

        public TaskFactoryImpl(TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions)
        {
            TaskFactoryChecks.CheckMultiTaskContinuationOptions(continuationOptions);
            TaskSupport.CheckCreationOptions(creationOptions);
            m_defaultCreationOptions = creationOptions;
            m_defaultContinuationOptions = continuationOptions;
        }

        public TaskFactoryImpl(CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
            : this(creationOptions, continuationOptions)
        {
            m_defaultCancellationToken = cancellationToken;
            m_defaultScheduler = (TaskSchedulerImpl)(object)scheduler;
        }

        public CancellationToken CancellationToken => m_defaultCancellationToken;
        public TaskSchedulerImpl Scheduler => m_defaultScheduler;
        public TaskCreationOptions CreationOptions => m_defaultCreationOptions;
        public TaskContinuationOptions ContinuationOptions => m_defaultContinuationOptions;

        private TaskSchedulerImpl DefaultScheduler => m_defaultScheduler ?? TaskSchedulerImpl.Current;

        public Task StartNew(Action action) => TaskSupport.StartNew(action, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task StartNew(Action action, CancellationToken cancellationToken) => TaskSupport.StartNew(action, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task StartNew(Action action, TaskCreationOptions creationOptions) => TaskSupport.StartNew(action, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task StartNew(Action action, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(action, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);

        public Task StartNew(Action<object> action, object state) => TaskSupport.StartNew(action, state, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task StartNew(Action<object> action, object state, CancellationToken cancellationToken) => TaskSupport.StartNew(action, state, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task StartNew(Action<object> action, object state, TaskCreationOptions creationOptions) => TaskSupport.StartNew(action, state, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task StartNew(Action<object> action, object state, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(action, state, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);

        public Task<TResult> StartNew<TResult>(Func<TResult> function) => TaskSupport.StartNew(function, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<TResult> function, CancellationToken cancellationToken) => TaskSupport.StartNew(function, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<TResult> function, TaskCreationOptions creationOptions) => TaskSupport.StartNew(function, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<TResult> function, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(function, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);

        public Task<TResult> StartNew<TResult>(Func<object, TResult> function, object state) => TaskSupport.StartNew(function, state, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<object, TResult> function, object state, CancellationToken cancellationToken) => TaskSupport.StartNew(function, state, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<object, TResult> function, object state, TaskCreationOptions creationOptions) => TaskSupport.StartNew(function, state, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task<TResult> StartNew<TResult>(Func<object, TResult> function, object state, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(function, state, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);
    }

    [Shadows("System.Threading.Tasks.TaskFactory`1")]
    public partial class TaskFactoryImpl<TResult>
    {
        private readonly CancellationToken m_defaultCancellationToken;
        private readonly TaskSchedulerImpl m_defaultScheduler;
        private readonly TaskCreationOptions m_defaultCreationOptions;
        private readonly TaskContinuationOptions m_defaultContinuationOptions;

        public TaskFactoryImpl() { }
        public TaskFactoryImpl(CancellationToken cancellationToken) { m_defaultCancellationToken = cancellationToken; }
        public TaskFactoryImpl(TaskScheduler scheduler) { m_defaultScheduler = (TaskSchedulerImpl)(object)scheduler; }

        public TaskFactoryImpl(TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions)
        {
            TaskFactoryChecks.CheckMultiTaskContinuationOptions(continuationOptions);
            TaskSupport.CheckCreationOptions(creationOptions);
            m_defaultCreationOptions = creationOptions;
            m_defaultContinuationOptions = continuationOptions;
        }

        public TaskFactoryImpl(CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskContinuationOptions continuationOptions, TaskScheduler scheduler)
            : this(creationOptions, continuationOptions)
        {
            m_defaultCancellationToken = cancellationToken;
            m_defaultScheduler = (TaskSchedulerImpl)(object)scheduler;
        }

        /// <summary>Task&lt;TResult&gt;.Factory (Intrinsics.cs): a new default factory, as .NET's is.</summary>
        internal static TaskFactoryImpl<TResult> CreateDefault() => new TaskFactoryImpl<TResult>();

        public CancellationToken CancellationToken => m_defaultCancellationToken;
        public TaskSchedulerImpl Scheduler => m_defaultScheduler;
        public TaskCreationOptions CreationOptions => m_defaultCreationOptions;
        public TaskContinuationOptions ContinuationOptions => m_defaultContinuationOptions;

        private TaskSchedulerImpl DefaultScheduler => m_defaultScheduler ?? TaskSchedulerImpl.Current;

        public Task<TResult> StartNew(Func<TResult> function) => TaskSupport.StartNew(function, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<TResult> function, CancellationToken cancellationToken) => TaskSupport.StartNew(function, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<TResult> function, TaskCreationOptions creationOptions) => TaskSupport.StartNew(function, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<TResult> function, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(function, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);

        public Task<TResult> StartNew(Func<object, TResult> function, object state) => TaskSupport.StartNew(function, state, m_defaultCancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<object, TResult> function, object state, CancellationToken cancellationToken) => TaskSupport.StartNew(function, state, cancellationToken, m_defaultCreationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<object, TResult> function, object state, TaskCreationOptions creationOptions) => TaskSupport.StartNew(function, state, m_defaultCancellationToken, creationOptions, DefaultScheduler);
        public Task<TResult> StartNew(Func<object, TResult> function, object state, CancellationToken cancellationToken, TaskCreationOptions creationOptions, TaskScheduler scheduler) =>
            TaskSupport.StartNew(function, state, cancellationToken, creationOptions, (TaskSchedulerImpl)(object)scheduler);
    }

    internal static class TaskFactoryChecks
    {
        internal static void CheckMultiTaskContinuationOptions(TaskContinuationOptions continuationOptions)
        {
            const TaskContinuationOptions NotOnAny = TaskContinuationOptions.NotOnCanceled | TaskContinuationOptions.NotOnFaulted | TaskContinuationOptions.NotOnRanToCompletion;
            const TaskContinuationOptions IllegalMask = TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.LongRunning;
            if ((continuationOptions & IllegalMask) == IllegalMask)
                throw new ArgumentOutOfRangeException("continuationOptions", "The specified TaskContinuationOptions combined LongRunning and ExecuteSynchronously.  Synchronous continuations should not be long running.");
            if ((continuationOptions & ~(TaskContinuationOptions.LongRunning | TaskContinuationOptions.PreferFairness | TaskContinuationOptions.AttachedToParent
                    | TaskContinuationOptions.DenyChildAttach | TaskContinuationOptions.HideScheduler | TaskContinuationOptions.LazyCancellation
                    | NotOnAny | TaskContinuationOptions.ExecuteSynchronously)) != 0)
                throw new ArgumentOutOfRangeException("continuationOptions");
            if ((continuationOptions & NotOnAny) != 0)
                throw new ArgumentOutOfRangeException("continuationOptions", "It is invalid to exclude specific continuation kinds for continuations off of multiple tasks.");
        }
    }

    /// <summary>
    /// TaskExtensions.Unwrap (TaskExtensions.cs, Task.CreateUnwrapPromise): an outer task that already ran to
    /// completion gives its inner task itself; otherwise a proxy that is faulted or canceled like the outer
    /// task, canceled for a null inner task, and else completes like the inner one. (csharpc's tasks keep one
    /// exception, the first, where .NET's proxy would carry every inner exception of an aggregate.)
    /// </summary>
    [ShadowMembers("System.Threading.Tasks.TaskExtensions")]
    internal static class TaskExtensionsImpl
    {
        public static Task Unwrap(Task<Task> task)
        {
            if (task == null) throw new ArgumentNullException("task");
            if (task.IsCompleted)
            {
                if (task.IsCompletedSuccessfully) return task.Result ?? Canceled<object>();
                if (task.IsCanceled) return CanceledWithToken<object>(task);
                var faulted = new TaskCompletionSource<object>();
                faulted.SetException(task.Exception.InnerExceptions);
                return faulted.Task;
            }
            var proxy = new TaskCompletionSource<object>();
            task.ContinueWith(outer =>
            {
                if (Forward(outer, proxy)) return;
                Task inner = outer.Result;
                if (inner == null) { proxy.TrySetCanceled(); return; }
                if (inner.IsCompleted) { if (!Forward(inner, proxy)) proxy.TrySetResult(null); return; }
                inner.ContinueWith(i => { if (!Forward(i, proxy)) proxy.TrySetResult(null); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return proxy.Task;
        }

        public static Task<TResult> Unwrap<TResult>(Task<Task<TResult>> task)
        {
            if (task == null) throw new ArgumentNullException("task");
            if (task.IsCompleted)
            {
                if (task.IsCompletedSuccessfully) return task.Result ?? Canceled<TResult>();
                if (task.IsCanceled) return CanceledWithToken<TResult>(task);
                var faulted = new TaskCompletionSource<TResult>();
                faulted.SetException(task.Exception.InnerExceptions);
                return faulted.Task;
            }
            var proxy = new TaskCompletionSource<TResult>();
            task.ContinueWith(outer =>
            {
                if (Forward(outer, proxy)) return;
                Task<TResult> inner = outer.Result;
                if (inner == null) { proxy.TrySetCanceled(); return; }
                if (inner.IsCompleted) { if (!Forward(inner, proxy)) proxy.TrySetResult(inner.Result); return; }
                inner.ContinueWith(i => { if (!Forward(i, proxy)) proxy.TrySetResult(i.Result); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return proxy.Task;
        }

        // A faulted or canceled task passes its outcome to the proxy; false when it ran to completion.
        private static bool Forward<T>(Task task, TaskCompletionSource<T> proxy)
        {
            if (task.IsFaulted) { proxy.TrySetException(task.Exception.InnerExceptions); return true; }
            if (task.IsCanceled) { proxy.TrySetCanceled(TaskCompletionFrom.TokenOf(task)); return true; }
            return false;
        }

        private static Task<T> CanceledWithToken<T>(Task task)
        {
            CancellationToken token = TaskCompletionFrom.TokenOf(task);
            return token.CanBeCanceled ? Task.FromCanceled<T>(token) : Canceled<T>();
        }

        private static class CanceledCache<T>
        {
            internal static readonly Task<T> Task = Create();
            private static Task<T> Create()
            {
                var tcs = new TaskCompletionSource<T>();
                tcs.SetCanceled();
                return tcs.Task;
            }
        }

        private static Task<T> Canceled<T>() => CanceledCache<T>.Task;
    }

    /// <summary>ValueTask factories beyond the intrinsics (a ValueTask is its task: Intrinsics.cs).</summary>
    [ShadowMembers("System.Threading.Tasks.ValueTask")]
    internal static class ValueTaskMembers
    {
        // Equals / GetHashCode (#96; a ValueTask is its task object, null for default): equal when they hold the same object, as .NET's
        // (which also compares the IValueTaskSource token csharpc's ValueTask never has); default hashes to 0. Not AsTask, which makes
        // default Task.CompletedTask. Equals(ValueTask) also fills a boxed ValueTask's IEquatable<ValueTask> slot.
        [ShadowInstance]
        public static bool Equals(ValueTask task, ValueTask other) => ReferenceEquals(CoreIntrinsics.ValueTaskObject(task), CoreIntrinsics.ValueTaskObject(other));

        [ShadowInstance]
        public static bool Equals(ValueTask task, object other) => other is ValueTask v && Equals(task, v);

        [ShadowInstance]
        public static int GetHashCode(ValueTask task) => CoreIntrinsics.ValueTaskObject(task)?.GetHashCode() ?? 0;

        public static bool op_Equality(ValueTask left, ValueTask right) => Equals(left, right);
        public static bool op_Inequality(ValueTask left, ValueTask right) => !Equals(left, right);

        public static ValueTask FromCanceled(CancellationToken cancellationToken) => new ValueTask(Task.FromCanceled(cancellationToken));
        public static ValueTask<TResult> FromCanceled<TResult>(CancellationToken cancellationToken) => new ValueTask<TResult>(Task.FromCanceled<TResult>(cancellationToken));
        // ValueTask<TResult> is a struct (ValueTaskOfT.cs): the result inline, as .NET's ValueTask.FromResult.
        public static ValueTask<TResult> FromResult<TResult>(TResult result) => new ValueTask<TResult>(result);
        public static ValueTask<TResult> FromException<TResult>(Exception exception) => new ValueTask<TResult>(Task.FromException<TResult>(exception));
    }

    /// <summary>Task.Factory and Task.ContinueWith (Task&lt;TResult&gt;'s are Intrinsics.cs forwarders to TaskResultContinuations).</summary>
    [ShadowMembers("System.Threading.Tasks.Task")]
    internal static class TaskMembers
    {
        private static TaskFactoryImpl s_factory;
        public static TaskFactoryImpl Factory => s_factory ??= new TaskFactoryImpl();

        public static Task Delay(TimeSpan delay) => Delay(delay, CancellationToken.None);

        // .NET: the delay in whole milliseconds is -1 (infinite) or 0 to 4294967294 (Timer.MaxSupportedTimeout); csharpc's
        // timers take an int, so the longest delays (past 24.8 days) are cut there.
        public static Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            long milliseconds = (long)delay.TotalMilliseconds;
            if (milliseconds < -1 || milliseconds > 4294967294L)
                throw new ArgumentOutOfRangeException("delay", "The value needs to translate in milliseconds to -1 (signifying an infinite timeout), 0, or a positive integer less than or equal to the maximum allowed timer duration.");
            if (milliseconds > int.MaxValue)
                throw new NotSupportedException("Task.Delay beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
            return Task.Delay((int)milliseconds, cancellationToken);
        }

        public static Task Delay(TimeSpan delay, TimeProvider timeProvider) => Delay(delay, timeProvider, CancellationToken.None);

        public static Task Delay(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (timeProvider == null) throw new ArgumentNullException("timeProvider");
            long milliseconds = (long)delay.TotalMilliseconds;
            if (milliseconds < -1 || milliseconds > 4294967294L)
                throw new ArgumentOutOfRangeException("delay", "The value needs to translate in milliseconds to -1 (signifying an infinite timeout), 0, or a positive integer less than or equal to the maximum allowed timer duration.");
            if (ReferenceEquals(timeProvider, TimeProvider.System)) return Delay(delay, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return FromCanceled(cancellationToken);
            if (milliseconds == 0) return Task.CompletedTask;
            if (milliseconds == -1) return Task.Delay(-1, cancellationToken);
            var state = new TimeProviderDelayState(cancellationToken);
            state.Start(timeProvider, delay);
            return state.Task;
        }

        // Task.Run with a token: .NET's Task.InternalStartNew(DenyChildAttach, TaskScheduler.Default); a
        // token that is already canceled still queues the task (WaitingToRun), which cancels when it would run.
        public static Task Run(Action action, CancellationToken cancellationToken)
        {
            if (action == null) throw new ArgumentNullException("action");
            return TaskSupport.StartNew(action, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskSchedulerImpl.Default);
        }

        public static Task<TResult> Run<TResult>(Func<TResult> function, CancellationToken cancellationToken)
        {
            if (function == null) throw new ArgumentNullException("function");
            return TaskSupport.StartNew(function, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskSchedulerImpl.Default);
        }

        public static Task Run(Func<Task> function, CancellationToken cancellationToken)
        {
            if (function == null) throw new ArgumentNullException("function");
            return Unwrap(TaskSupport.StartNew(function, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskSchedulerImpl.Default));
        }

        public static Task<TResult> Run<TResult>(Func<Task<TResult>> function, CancellationToken cancellationToken)
        {
            if (function == null) throw new ArgumentNullException("function");
            return Unwrap(TaskSupport.StartNew(function, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskSchedulerImpl.Default));
        }

        /// <summary>
        /// The proxy of Task.Run(Func&lt;Task&gt;): canceled or faulted like the outer task, then like the inner
        /// one (a null inner task is a cancellation, as in .NET's UnwrapPromise).
        /// </summary>
        private static async Task Unwrap(Task<Task> outer)
        {
            Task inner = await outer.ConfigureAwait(false);
            if (inner == null) throw new TaskCanceledException();
            await inner.ConfigureAwait(false);
        }

        private static async Task<TResult> Unwrap<TResult>(Task<Task<TResult>> outer)
        {
            Task<TResult> inner = await outer.ConfigureAwait(false);
            if (inner == null) throw new TaskCanceledException();
            return await inner.ConfigureAwait(false);
        }

        public static Task FromCanceled(CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested) throw new ArgumentOutOfRangeException("cancellationToken");
            TaskCompletionSource tcs = new TaskCompletionSource();
            tcs.SetCanceled(cancellationToken);
            return tcs.Task;
        }

        public static Task<TResult> FromCanceled<TResult>(CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested) throw new ArgumentOutOfRangeException("cancellationToken");
            TaskCompletionSource<TResult> tcs = new TaskCompletionSource<TResult>();
            tcs.SetCanceled(cancellationToken);
            return tcs.Task;
        }

        // Task.WaitAll / WaitAny (Task.cs): validate, wait (for all tasks, or the first), then WaitAll throws one
        // AggregateException of every faulted task's exceptions and a TaskCanceledException per canceled task,
        // in task order.
        public static void WaitAll(params Task[] tasks) => WaitAllCore(tasks, -1, default);
        public static void WaitAll(ReadOnlySpan<Task> tasks)
        {
            bool allSucceeded = true;
            for (int i = 0; i < tasks.Length; i++)
            {
                Task t = tasks[i];
                if (t == null) throw new ArgumentException("The tasks array included at least one null element.", "tasks");
                if (!t.IsCompletedSuccessfully) allSucceeded = false;
            }
            if (allSucceeded) return;
            WaitAllCore(tasks.ToArray(), -1, default);
        }
        public static void WaitAll(IEnumerable<Task> tasks, CancellationToken cancellationToken = default)
        {
            if (tasks == null) throw new ArgumentNullException("tasks");
            WaitAllCore(tasks is Task[] arr ? arr : new List<Task>(tasks).ToArray(), -1, cancellationToken);
        }
        public static bool WaitAll(Task[] tasks, int millisecondsTimeout) => WaitAllCore(tasks, millisecondsTimeout, default);
        public static bool WaitAll(Task[] tasks, TimeSpan timeout) => WaitAllCore(tasks, WaitTimeouts.TaskTimeoutMilliseconds(timeout), default);
        public static void WaitAll(Task[] tasks, CancellationToken cancellationToken) => WaitAllCore(tasks, -1, cancellationToken);
        public static bool WaitAll(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken) => WaitAllCore(tasks, millisecondsTimeout, cancellationToken);

        private static void CheckTasks(Task[] tasks)
        {
            if (tasks == null) throw new ArgumentNullException("tasks");
            foreach (Task task in tasks)
                if (task == null) throw new ArgumentException("The tasks array included at least one null element.", "tasks");
        }

        private static bool WaitAllCore(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            CheckTasks(tasks);
            if (millisecondsTimeout < -1) throw new ArgumentOutOfRangeException("millisecondsTimeout");
            cancellationToken.ThrowIfCancellationRequested();
            if (tasks.Length == 0) return true;
            bool allCompleted = true;
            for (int i = 0; i < tasks.Length; i++)
                if (!tasks[i].IsCompleted) { allCompleted = false; break; }
            if (!allCompleted)
            {
                if (millisecondsTimeout == 0) return false;
                // A gate that completes (never faults) once every task has: the wait itself doesn't throw.
                Task gate = Task.WhenAll(tasks).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (!Wait(gate, millisecondsTimeout, cancellationToken)) return false;
            }
            List<Exception> exceptions = null;
            foreach (Task task in tasks)
            {
                if (task.IsFaulted) (exceptions ??= new List<Exception>()).AddRange(task.Exception.InnerExceptions);
                else if (task.IsCanceled) (exceptions ??= new List<Exception>()).Add(new TaskCanceledException(task));
            }
            if (exceptions != null) throw new AggregateException(exceptions);
            return true;
        }

        public static int WaitAny(params Task[] tasks) => WaitAnyCore(tasks, -1, default);
        public static int WaitAny(Task[] tasks, int millisecondsTimeout) => WaitAnyCore(tasks, millisecondsTimeout, default);
        public static int WaitAny(Task[] tasks, TimeSpan timeout) => WaitAnyCore(tasks, WaitTimeouts.TaskTimeoutMilliseconds(timeout), default);
        public static int WaitAny(Task[] tasks, CancellationToken cancellationToken) => WaitAnyCore(tasks, -1, cancellationToken);
        public static int WaitAny(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken) => WaitAnyCore(tasks, millisecondsTimeout, cancellationToken);

        private static int WaitAnyCore(Task[] tasks, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            CheckTasks(tasks);
            if (millisecondsTimeout < -1) throw new ArgumentOutOfRangeException("millisecondsTimeout");
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < tasks.Length; i++) if (tasks[i].IsCompleted) return i; // the first already done, in order
            if (millisecondsTimeout == 0) return -1;
            // No tasks: nothing can complete, so the wait runs into the timeout (or the token).
            if (tasks.Length == 0) { Wait(new TaskCompletionSource().Task, millisecondsTimeout, cancellationToken); return -1; }
            Task<Task> any = Task.WhenAny(tasks);
            if (!Wait(any, millisecondsTimeout, cancellationToken)) return -1;
            return Array.IndexOf(tasks, any.Result);
        }

        // WaitAsync (Task.cs): the task itself when it is done or nothing could interrupt the wait, otherwise a
        // task completed by whichever comes first of the task, the timeout (TimeoutException) and the token.
        [ShadowInstance] public static Task WaitAsync(Task task, CancellationToken cancellationToken) => WaitAsync(task, new TimeSpan(-TimeSpan.TicksPerMillisecond), cancellationToken);
        [ShadowInstance] public static Task WaitAsync(Task task, TimeSpan timeout) => WaitAsync(task, timeout, CancellationToken.None);

        [ShadowInstance]
        public static Task WaitAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
        {
            uint ms = ValidateTimeout(timeout);
            if (task.IsCompleted || (!cancellationToken.CanBeCanceled && ms == uint.MaxValue)) return task;
            TaskCompletionSource tcs = new TaskCompletionSource();
            if (cancellationToken.IsCancellationRequested) { tcs.SetCanceled(cancellationToken); return tcs.Task; }
            if (ms == 0) { tcs.SetException(new TimeoutException()); return tcs.Task; }
            Action complete = () =>
            {
                if (task.IsCompleted)
                {
                    if (task.IsFaulted) tcs.TrySetException(task.Exception.InnerExceptions);
                    else if (task.IsCanceled) tcs.TrySetCanceled(TaskCompletionFrom.TokenOf(task));
                    else tcs.TrySetResult();
                }
                else if (cancellationToken.IsCancellationRequested) tcs.TrySetCanceled(cancellationToken);
                else tcs.TrySetException(new TimeoutException());
            };
            OnFirst(task, ms, cancellationToken, complete);
            return tcs.Task;
        }

        [ShadowInstance] public static Task WaitAsync(Task task, TimeSpan timeout, TimeProvider timeProvider) => WaitAsync(task, timeout, timeProvider, default);

        [ShadowInstance]
        public static Task WaitAsync(Task task, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (timeProvider == null) throw new ArgumentNullException("timeProvider");
            uint ms = ValidateTimeout(timeout);
            if (ReferenceEquals(timeProvider, TimeProvider.System)) return WaitAsync(task, timeout, cancellationToken);
            if (task.IsCompleted || (!cancellationToken.CanBeCanceled && ms == uint.MaxValue)) return task;
            TaskCompletionSource tcs = new TaskCompletionSource();
            if (cancellationToken.IsCancellationRequested) { tcs.SetCanceled(cancellationToken); return tcs.Task; }
            if (ms == 0) { tcs.SetException(new TimeoutException()); return tcs.Task; }
            if (ms == uint.MaxValue) return WaitAsync(task, timeout, cancellationToken);
            var state = new TimeProviderWaitState(cancellationToken, reason =>
            {
                if (reason == 0)
                {
                    if (task.IsFaulted) tcs.TrySetException(task.Exception.InnerExceptions);
                    else if (task.IsCanceled) tcs.TrySetCanceled(TaskCompletionFrom.TokenOf(task));
                    else tcs.TrySetResult();
                }
                else if (reason == 1) tcs.TrySetCanceled(cancellationToken);
                else tcs.TrySetException(new TimeoutException());
            });
            state.Start(task, timeProvider, timeout);
            return tcs.Task;
        }

        /// <summary>Runs `complete` once, when `task` finishes or the wait times out or is canceled.</summary>
        internal static void OnFirst(Task task, uint ms, CancellationToken cancellationToken, Action complete)
        {
            if (ms == uint.MaxValue)
            {
                new WaitAsyncTokenState(cancellationToken, complete).Start(task);
                return;
            }
            if (ms > int.MaxValue)
                throw new NotSupportedException("WaitAsync timeout beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
            CancellationTokenSource linked = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new CancellationTokenSource();
            Task delay = Task.Delay(ms == uint.MaxValue ? -1 : (int)ms, linked.Token);
            ((Task)Task.WhenAny(task, delay)).ContinueWith(_ =>
            {
                try { linked.Cancel(); }
                finally { linked.Dispose(); }
                complete();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        internal static uint ValidateTimeout(TimeSpan timeout)
        {
            long totalMilliseconds = (long)timeout.TotalMilliseconds;
            if (totalMilliseconds < -1 || totalMilliseconds > 0xFFFFFFFE)
                throw new ArgumentOutOfRangeException("timeout", "The value needs to translate in milliseconds to -1 (signifying an infinite timeout), 0, or a positive integer less than or equal to the maximum allowed timer duration.");
            return (uint)totalMilliseconds;
        }

        // Wait with a timeout or a token (Task.cs): a bounded wait is a wait for whichever of the task and a
        // delay finishes first; once the task is done it reports like Wait() (AggregateException).
        [ShadowInstance] public static bool Wait(Task task, int millisecondsTimeout) => Wait(task, millisecondsTimeout, default);
        [ShadowInstance] public static void Wait(Task task, CancellationToken cancellationToken) => Wait(task, -1, cancellationToken);
        [ShadowInstance] public static bool Wait(Task task, TimeSpan timeout) => Wait(task, timeout, default);

        [ShadowInstance]
        public static bool Wait(Task task, TimeSpan timeout, CancellationToken cancellationToken)
        {
            int millisecondsTimeout = WaitTimeouts.TaskTimeoutMilliseconds(timeout);
            cancellationToken.ThrowIfCancellationRequested();
            return Wait(task, millisecondsTimeout, cancellationToken);
        }

        [ShadowInstance]
        public static bool Wait(Task task, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            if (millisecondsTimeout < -1) throw new ArgumentOutOfRangeException("millisecondsTimeout");
            if (CoreIntrinsics.EventSourcesOn()) UpstreamTaskEventSources.TplIfPending(task); // (#455: InternalWaitCore, for a task not complete yet)
            if (task.IsCompletedSuccessfully) return true;
            if (!task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (millisecondsTimeout == 0) return false;
                if (millisecondsTimeout != -1 || cancellationToken.CanBeCanceled)
                {
                    using (CancellationTokenSource linked = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new CancellationTokenSource())
                    {
                        Task.WhenAny(task, Task.Delay(millisecondsTimeout, linked.Token)).Wait();
                        linked.Cancel();
                    }
                    if (!task.IsCompleted)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return false;
                    }
                }
            }
            if (task.IsCanceled) cancellationToken.ThrowIfCancellationRequested();
            task.Wait();
            return true;
        }

        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task> continuationAction) =>
            ContinueWith(task, continuationAction, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task> continuationAction, CancellationToken cancellationToken) =>
            ContinueWith(task, continuationAction, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task> continuationAction, TaskScheduler scheduler) =>
            ContinueWith(task, continuationAction, CancellationToken.None, TaskContinuationOptions.None, scheduler);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task> continuationAction, TaskContinuationOptions continuationOptions) =>
            ContinueWith(task, continuationAction, CancellationToken.None, continuationOptions, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task> continuationAction, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWith(task, continuationAction, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task, object> continuationAction, object state) =>
            ContinueWith(task, continuationAction, state, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task, object> continuationAction, object state, CancellationToken cancellationToken) =>
            ContinueWith(task, continuationAction, state, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task, object> continuationAction, object state, TaskScheduler scheduler) =>
            ContinueWith(task, continuationAction, state, CancellationToken.None, TaskContinuationOptions.None, scheduler);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task, object> continuationAction, object state, TaskContinuationOptions continuationOptions) =>
            ContinueWith(task, continuationAction, state, CancellationToken.None, continuationOptions, TaskScheduler.Current);
        [ShadowInstance] public static Task ContinueWith(Task task, Action<Task, object> continuationAction, object state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWith(task, continuationAction, state, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction) =>
            ContinueWith(task, continuationFunction, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction, CancellationToken cancellationToken) =>
            ContinueWith(task, continuationFunction, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction, TaskScheduler scheduler) =>
            ContinueWith(task, continuationFunction, CancellationToken.None, TaskContinuationOptions.None, scheduler);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction, TaskContinuationOptions continuationOptions) =>
            ContinueWith(task, continuationFunction, CancellationToken.None, continuationOptions, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, TResult> continuationFunction, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWith(task, continuationFunction, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object, TResult> continuationFunction, object state) =>
            ContinueWith(task, continuationFunction, state, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object, TResult> continuationFunction, object state, CancellationToken cancellationToken) =>
            ContinueWith(task, continuationFunction, state, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object, TResult> continuationFunction, object state, TaskScheduler scheduler) =>
            ContinueWith(task, continuationFunction, state, CancellationToken.None, TaskContinuationOptions.None, scheduler);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object, TResult> continuationFunction, object state, TaskContinuationOptions continuationOptions) =>
            ContinueWith(task, continuationFunction, state, CancellationToken.None, continuationOptions, TaskScheduler.Current);
        [ShadowInstance] public static Task<TResult> ContinueWith<TResult>(Task task, Func<Task, object, TResult> continuationFunction, object state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWith(task, continuationFunction, state, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);
    }

    /// <summary>Task&lt;TResult&gt;.ContinueWith: Intrinsics.cs forwards each overload here with all five arguments.</summary>
    internal static class TaskResultContinuations
    {
        /// <summary>Task&lt;TResult&gt;.WaitAsync (Intrinsics.cs forwards every overload; an infinite timeout is -1 ms).</summary>
        public static Task<TResult> WaitAsync<TResult>(Task<TResult> task, TimeSpan timeout, CancellationToken cancellationToken)
        {
            uint ms = TaskMembers.ValidateTimeout(timeout);
            if (task.IsCompleted || (!cancellationToken.CanBeCanceled && ms == uint.MaxValue)) return task;
            TaskCompletionSource<TResult> tcs = new TaskCompletionSource<TResult>();
            if (cancellationToken.IsCancellationRequested) { tcs.SetCanceled(cancellationToken); return tcs.Task; }
            if (ms == 0) { tcs.SetException(new TimeoutException()); return tcs.Task; }
            Action complete = () =>
            {
                if (task.IsCompleted)
                {
                    if (task.IsFaulted) tcs.TrySetException(task.Exception.InnerExceptions);
                    else if (task.IsCanceled) tcs.TrySetCanceled(TaskCompletionFrom.TokenOf(task));
                    else tcs.TrySetResult(task.Result);
                }
                else if (cancellationToken.IsCancellationRequested) tcs.TrySetCanceled(cancellationToken);
                else tcs.TrySetException(new TimeoutException());
            };
            TaskMembers.OnFirst(task, ms, cancellationToken, complete);
            return tcs.Task;
        }

        public static Task<TResult> WaitAsyncWithTimeProvider<TResult>(Task<TResult> task, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (timeProvider == null) throw new ArgumentNullException("timeProvider");
            uint ms = TaskMembers.ValidateTimeout(timeout);
            if (ReferenceEquals(timeProvider, TimeProvider.System)) return WaitAsync(task, timeout, cancellationToken);
            if (task.IsCompleted || (!cancellationToken.CanBeCanceled && ms == uint.MaxValue)) return task;
            TaskCompletionSource<TResult> tcs = new TaskCompletionSource<TResult>();
            if (cancellationToken.IsCancellationRequested) { tcs.SetCanceled(cancellationToken); return tcs.Task; }
            if (ms == 0) { tcs.SetException(new TimeoutException()); return tcs.Task; }
            if (ms == uint.MaxValue) return WaitAsync(task, timeout, cancellationToken);
            var state = new TimeProviderWaitState(cancellationToken, reason =>
            {
                if (reason == 0)
                {
                    if (task.IsFaulted) tcs.TrySetException(task.Exception.InnerExceptions);
                    else if (task.IsCanceled) tcs.TrySetCanceled(TaskCompletionFrom.TokenOf(task));
                    else tcs.TrySetResult(task.Result);
                }
                else if (reason == 1) tcs.TrySetCanceled(cancellationToken);
                else tcs.TrySetException(new TimeoutException());
            });
            state.Start(task, timeProvider, timeout);
            return tcs.Task;
        }

        public static Task ContinueWithAction<TResult>(Task<TResult> task, Action<Task<TResult>> continuationAction, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWithResult(task, continuationAction, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        public static Task ContinueWithStateAction<TResult>(Task<TResult> task, Action<Task<TResult>, object> continuationAction, object state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWithResult(task, continuationAction, state, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        public static Task<TNewResult> ContinueWithFunction<TResult, TNewResult>(Task<TResult> task, Func<Task<TResult>, TNewResult> continuationFunction, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWithResult(task, continuationFunction, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);

        public static Task<TNewResult> ContinueWithStateFunction<TResult, TNewResult>(Task<TResult> task, Func<Task<TResult>, object, TNewResult> continuationFunction, object state, CancellationToken cancellationToken, TaskContinuationOptions continuationOptions, TaskScheduler scheduler) =>
            TaskSupport.ContinueWithResult(task, continuationFunction, state, cancellationToken, continuationOptions, (TaskSchedulerImpl)(object)scheduler);
    }

    internal sealed class TimeProviderDelayState
    {
        private static readonly TimerCallback s_onTimer = static state => ((TimeProviderDelayState)state).Complete(canceled: false);
        private static readonly Action<object> s_onCancel = static state => ((TimeProviderDelayState)state).Complete(canceled: true);

        private readonly TaskCompletionSource _tcs = new TaskCompletionSource();
        private readonly CancellationToken _token;
        private CancellationTokenRegistration _registration;
        private ITimer _timer;
        private int _completed;

        internal TimeProviderDelayState(CancellationToken token) => _token = token;
        internal Task Task => _tcs.Task;

        internal void Start(TimeProvider timeProvider, TimeSpan delay)
        {
            if (_token.CanBeCanceled)
            {
                _registration = _token.UnsafeRegister(s_onCancel, this);
                if (Volatile.Read(ref _completed) != 0)
                {
                    _registration.Unregister();
                    return;
                }
            }
            ITimer timer;
            try
            {
                timer = timeProvider.CreateTimer(s_onTimer, this, delay, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _registration.Unregister();
                throw;
            }
            if (Interlocked.CompareExchange(ref _timer, timer, null) != null)
                timer?.Dispose();
            else if (Volatile.Read(ref _completed) != 0)
                Interlocked.Exchange(ref _timer, null)?.Dispose();
        }

        private void Complete(bool canceled)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            Interlocked.Exchange(ref _timer, null)?.Dispose();
            _registration.Unregister();
            if (canceled) _tcs.TrySetCanceled(_token);
            else _tcs.TrySetResult();
        }
    }

    internal sealed class TimeProviderWaitState
    {
        private static readonly TimerCallback s_onTimer = static state => ((TimeProviderWaitState)state).Complete(2);
        private static readonly Action<object> s_onCancel = static state => ((TimeProviderWaitState)state).Complete(1);

        private readonly TaskCompletionSource _signal = new TaskCompletionSource();
        private readonly CancellationToken _token;
        private readonly Action<int> _complete;
        private CancellationTokenRegistration _registration;
        private ITimer _timer;
        private int _completed;

        internal TimeProviderWaitState(CancellationToken token, Action<int> complete)
        {
            _token = token;
            _complete = complete;
        }

        internal void Start(Task task, TimeProvider timeProvider, TimeSpan timeout)
        {
            if (_token.CanBeCanceled)
            {
                _registration = _token.UnsafeRegister(s_onCancel, this);
                if (Volatile.Read(ref _completed) != 0)
                {
                    _registration.Unregister();
                    return;
                }
            }
            ITimer timer;
            try
            {
                timer = timeProvider.CreateTimer(s_onTimer, this, timeout, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _registration.Unregister();
                throw;
            }
            if (Interlocked.CompareExchange(ref _timer, timer, null) != null)
                timer?.Dispose();
            else if (Volatile.Read(ref _completed) != 0)
                Interlocked.Exchange(ref _timer, null)?.Dispose();
            if (Volatile.Read(ref _completed) == 0)
            {
                // WhenAny detaches K_WHEN_ANY from `task` as soon as `_signal` wins on timer/cancellation.
                ((Task)Task.WhenAny(task, _signal.Task)).ContinueWith(static (winner, state) =>
                {
                    var self = (TimeProviderWaitState)state;
                    if (Volatile.Read(ref self._completed) == 0 && !ReferenceEquals(((Task<Task>)winner).Result, self._signal.Task))
                        self.Complete(0);
                }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private void Complete(int reason)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            _signal.TrySetResult();
            Interlocked.Exchange(ref _timer, null)?.Dispose();
            _registration.Unregister();
            _complete(reason);
        }
    }

    internal sealed class WaitAsyncTokenState
    {
        private static readonly Action<object> s_onCancel = static state => ((WaitAsyncTokenState)state).Complete();

        private readonly TaskCompletionSource _signal = new TaskCompletionSource();
        private readonly CancellationToken _token;
        private readonly Action _complete;
        private CancellationTokenRegistration _registration;
        private int _completed;

        internal WaitAsyncTokenState(CancellationToken token, Action complete)
        {
            _token = token;
            _complete = complete;
        }

        internal void Start(Task task)
        {
            if (_token.CanBeCanceled)
            {
                _registration = _token.UnsafeRegister(s_onCancel, this);
                if (Volatile.Read(ref _completed) != 0)
                {
                    _registration.Unregister();
                    return;
                }
            }
            if (Volatile.Read(ref _completed) == 0)
            {
                // WhenAny detaches K_WHEN_ANY from `task` as soon as `_signal` wins on cancellation.
                ((Task)Task.WhenAny(task, _signal.Task)).ContinueWith(static (_, state) =>
                    ((WaitAsyncTokenState)state).Complete(), this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            _signal.TrySetResult();
            _registration.Unregister();
            _complete();
        }
    }
}
