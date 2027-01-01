// Parallel.For with ParallelOptions, ParallelOptions and ParallelLoopResult. The overloads without
// options run on the runtime's parallel loop (FunctionCodeGen.Threading.cs); these take a token and a
// degree of parallelism, which Roslyn's RoslynParallel.For passes. As in .NET: a token canceled before the
// loop starts throws at once, body exceptions stop the loop from starting new iterations and surface in
// one AggregateException, and a cancellation seen while running ends in OperationCanceledException.
#nullable disable
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [Shadows("System.Threading.Tasks.ParallelOptions")]
    public class ParallelOptionsImpl
    {
        private TaskScheduler _scheduler;
        private int _maxDegreeOfParallelism = -1;
        private CancellationToken _cancellationToken = CancellationToken.None;

        public ParallelOptionsImpl() { _scheduler = TaskScheduler.Default; }

        public TaskScheduler TaskScheduler { get => _scheduler; set => _scheduler = value; }

        public int MaxDegreeOfParallelism
        {
            get => _maxDegreeOfParallelism;
            set
            {
                if (value == 0 || value < -1) throw new ArgumentOutOfRangeException("MaxDegreeOfParallelism");
                _maxDegreeOfParallelism = value;
            }
        }

        public CancellationToken CancellationToken { get => _cancellationToken; set => _cancellationToken = value; }
    }

    [Shadows("System.Threading.Tasks.ParallelLoopResult")]
    public struct ParallelLoopResultImpl
    {
        internal bool _completed;
        internal long? _lowestBreakIteration;

        public bool IsCompleted => _completed;
        public long? LowestBreakIteration => _lowestBreakIteration;
    }

    internal static class ParallelForSupport
    {
        /// <summary>
        /// The runtime's parallel loop (csrt_parallel_for: `body(context, i)` over [from, to) on the pool and the calling
        /// thread). What a body throws reaches here as thrown and leaves as .NET's AggregateException.
        /// </summary>
        public static void RunLoop(long from, long to, object body, object context)
        {
            try { CoreIntrinsics.csrt_parallel_for(from, to, body, context); }
            catch (Exception e) { throw new AggregateException(e); }
        }

        /// <summary>
        /// Chunk-batched runtime parallel loop (csrt_parallel_for_range: `body(context, start, count)` per chunk).
        /// </summary>
        public static void RunLoopRange(long from, long to, object body, object context)
        {
            try { CoreIntrinsics.csrt_parallel_for_range(from, to, body, context); }
            catch (Exception e) { throw new AggregateException(e); }
        }

        /// <summary>Parallel.Invoke(params Action[]): the argument checks, then the actions as a parallel loop.</summary>
        public static void Invoke(Action[] actions)
        {
            if (actions == null) throw new ArgumentNullException("actions");
            foreach (Action action in actions)
                if (action == null) throw new ArgumentException("One of the actions was null.");
            try { CoreIntrinsics.csrt_parallel_invoke(actions); }
            catch (Exception e) { throw new AggregateException(e); }
        }

        /// <summary>The result of a loop that ran every iteration (the runtime loop's overloads).</summary>
        public static ParallelLoopResultImpl Completed()
        {
            ParallelLoopResultImpl result = default;
            result._completed = true;
            return result;
        }

        public static ParallelLoopResultImpl For(int fromInclusive, int toExclusive, ParallelOptions parallelOptions, Action<int> body)
        {
            if (body == null) throw new ArgumentNullException("body");
            if (parallelOptions == null) throw new ArgumentNullException("parallelOptions");
            return Run(fromInclusive, toExclusive, parallelOptions, i => body((int)i));
        }

        public static ParallelLoopResultImpl For64(long fromInclusive, long toExclusive, ParallelOptions parallelOptions, Action<long> body)
        {
            if (body == null) throw new ArgumentNullException("body");
            if (parallelOptions == null) throw new ArgumentNullException("parallelOptions");
            return Run(fromInclusive, toExclusive, parallelOptions, body);
        }

        internal static int CapDegree(int degree, TaskScheduler scheduler)
        {
            if (scheduler != null && scheduler.MaximumConcurrencyLevel > 0 && scheduler.MaximumConcurrencyLevel < degree)
                degree = scheduler.MaximumConcurrencyLevel;
            if (degree == int.MaxValue)
                return Math.Max(64, Environment.ProcessorCount * 4);
            return Math.Max(1, degree);
        }

        internal static Task StartWorker(Action worker, TaskScheduler scheduler)
        {
            if (scheduler == null || ReferenceEquals(scheduler, TaskScheduler.Default))
                return Task.Run(worker);
            return Task.Factory.StartNew(worker, CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler);
        }

        internal static void DrainStartedWorkers(Task[] tasks, int count, ConcurrentQueue<Exception> exceptions)
        {
            for (int i = 0; i < count; i++)
            {
                try { tasks[i].Wait(); }
                catch (AggregateException ae)
                {
                    foreach (Exception inner in ae.InnerExceptions) exceptions.Enqueue(inner);
                }
                catch (Exception e) { exceptions.Enqueue(e); }
            }
        }

        internal static bool IsMatchingCancellation(Exception e, CancellationToken token) =>
            e is OperationCanceledException oce && token.CanBeCanceled && oce.CancellationToken == token && token.IsCancellationRequested;

        private static ParallelLoopResultImpl Run(long fromInclusive, long toExclusive, ParallelOptions options, Action<long> body)
        {
            CancellationToken token = options.CancellationToken;
            token.ThrowIfCancellationRequested();
            if (fromInclusive >= toExclusive) return Completed();

            long next = 0;
            int stop = 0;
            var exceptions = new ConcurrentQueue<Exception>();
            ulong count = (ulong)toExclusive - (ulong)fromInclusive;
            TaskScheduler scheduler = options.TaskScheduler;
            int degree = CapDegree(options.MaxDegreeOfParallelism == -1 ? Math.Max(1, Environment.ProcessorCount) : options.MaxDegreeOfParallelism, scheduler);
            if (count < (ulong)degree) degree = (int)count;

            Action worker = () =>
            {
                while (Volatile.Read(ref stop) == 0 && !token.IsCancellationRequested)
                {
                    long offset = Interlocked.Increment(ref next) - 1;
                    if (offset < 0 || (ulong)offset >= count) break;
                    long i = unchecked(fromInclusive + offset);
                    try { body(i); }
                    catch (Exception e)
                    {
                        if (!IsMatchingCancellation(e, token)) exceptions.Enqueue(e);
                        Volatile.Write(ref stop, 1);
                    }
                }
            };
            bool customScheduler = scheduler != null && !ReferenceEquals(scheduler, TaskScheduler.Default);
            if (!customScheduler)
            {
                // The calling thread takes part, as .NET's loop runs its first task inline.
                if (degree <= 1)
                {
                    worker();
                }
                else
                {
                    var helpers = new Task[degree - 1];
                    int started = 0;
                    try
                    {
                        for (; started < helpers.Length; started++) helpers[started] = StartWorker(worker, scheduler);
                    }
                    catch (Exception e)
                    {
                        exceptions.Enqueue(e);
                        Volatile.Write(ref stop, 1);
                        DrainStartedWorkers(helpers, started, exceptions);
                        throw new AggregateException(exceptions);
                    }
                    worker();
                    Task.WaitAll(helpers);
                }
            }
            else
            {
                var workers = new Task[degree];
                int started = 0;
                try
                {
                    for (; started < workers.Length; started++) workers[started] = StartWorker(worker, scheduler);
                }
                catch (Exception e)
                {
                    exceptions.Enqueue(e);
                    Volatile.Write(ref stop, 1);
                    DrainStartedWorkers(workers, started, exceptions);
                    throw new AggregateException(exceptions);
                }
                Task.WaitAll(workers);
            }

            if (!exceptions.IsEmpty) throw new AggregateException(exceptions);
            token.ThrowIfCancellationRequested();
            return Completed();
        }
    }
}
