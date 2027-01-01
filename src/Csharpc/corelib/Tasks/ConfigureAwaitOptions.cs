// Task.ConfigureAwait(ConfigureAwaitOptions) (.NET 8): ASP.NET Core's hosting awaits shutdown work with
// SuppressThrowing. A configured awaitable is the task itself in csharpc (TypeMapper), so the options
// are applied by awaiting a task that carries them.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Threading.Tasks.Task")]
    internal static class TaskConfigureAwaitMembers
    {
        private const ConfigureAwaitOptions Known =
            ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding;

        [ShadowInstance]
        public static ConfiguredTaskAwaitable ConfigureAwait(Task task, ConfigureAwaitOptions options)
        {
            if ((options & ~Known) != 0) throw new ArgumentOutOfRangeException("options");
            Task awaited = task;
            // SuppressThrowing: the await completes once the task does, whatever its outcome.
            if ((options & ConfigureAwaitOptions.SuppressThrowing) != 0)
                awaited = task.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // ForceYielding: the continuation is queued even if the task has completed.
            if ((options & ConfigureAwaitOptions.ForceYielding) != 0) awaited = Yielding(awaited);
            return awaited.ConfigureAwait((options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0);
        }

        // Task<TResult>.ConfigureAwait(ConfigureAwaitOptions): IL compiled against a Task<T> receiver (System.Net.Http)
        // names the member through the closed generic type, which the Intrinsics table binds here. Keeping the
        // generic Task<TResult> preserves payload_size when ForceYielding wraps the task (non-generic Task has
        // payload_size 0, which would corrupt awaited results to default(TResult)).
        public static ConfiguredTaskAwaitable<TResult> ConfigureAwaitOfT<TResult>(Task<TResult> task, ConfigureAwaitOptions options)
        {
            if (task is null) throw new NullReferenceException();
            if ((options & ~Known) != 0)
                throw new ArgumentOutOfRangeException("options");
            if ((options & ConfigureAwaitOptions.SuppressThrowing) != 0)
                throw new ArgumentOutOfRangeException("options", "Task<TResult>.ConfigureAwait does not support ConfigureAwaitOptions.SuppressThrowing. To suppress throwing, instead cast the Task<TResult> to its base class Task and await that with SuppressThrowing.");
            Task<TResult> awaited = task;
            bool continueOnCapturedContext = (options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0;
            if ((options & ConfigureAwaitOptions.ForceYielding) != 0)
                awaited = continueOnCapturedContext ? YieldingOnContext(awaited) : YieldingOnPool(awaited);
            return awaited.ConfigureAwait(continueOnCapturedContext);
        }

        private static async Task Yielding(Task task)
        {
            await Task.Yield();
            await task.ConfigureAwait(false);
        }

        private static async Task<TResult> YieldingOnContext<TResult>(Task<TResult> task)
        {
            await Task.Yield();
            return await task.ConfigureAwait(false);
        }

        private static Task<TResult> YieldingOnPool<TResult>(Task<TResult> task)
        {
            var tcs = new TaskCompletionSource<TResult>();
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (source, antecedent) = state;
                if (antecedent.IsCompleted) CompleteFrom(source, antecedent);
                else antecedent.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => CompleteFrom(source, antecedent));
            }, (tcs, task), preferLocal: false);
            return tcs.Task;
        }

        private static void CompleteFrom<TResult>(TaskCompletionSource<TResult> source, Task<TResult> antecedent)
        {
            if (antecedent.IsFaulted) source.TrySetException(antecedent.Exception.InnerExceptions);
            else if (antecedent.IsCanceled) source.TrySetCanceled(TaskCompletionFrom.TokenOf(antecedent));
            else source.TrySetResult(antecedent.Result);
        }
    }
}
