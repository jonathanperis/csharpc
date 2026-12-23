// Parallel.ForEach over an enumerable or a partitioner (arrays go to the runtime's parallel loop,
// FunctionCodeGen.Threading.cs): like .NET's PartitionerForEach, a worker per processor drains the
// source's dynamic partitions; the first exception stops the workers from taking new elements, and every
// exception thrown surfaces in one AggregateException.
#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    internal static class ParallelForEachSupport
    {
        public static void ForEach<T>(IEnumerable<T> source, Action<T> body)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (body == null) throw new ArgumentNullException("body");
            Run(Partitioner.Create(source).GetDynamicPartitions(), body);
        }

        public static void ForEachPartitioner<T>(Partitioner<T> source, Action<T> body)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (body == null) throw new ArgumentNullException("body");
            if (!source.SupportsDynamicPartitions) throw new InvalidOperationException("The Partitioner must support dynamic partitioning.");
            IEnumerable<T> partitions = source.GetDynamicPartitions();
            if (partitions == null) throw new InvalidOperationException("The Partitioner used here returned a null partitioner source.");
            Run(partitions, body);
        }

        /// <summary>
        /// ForEach(source, ParallelOptions, body): at most MaxDegreeOfParallelism workers; a token canceled before
        /// the loop throws at once, one canceled while it runs stops new iterations and ends in
        /// OperationCanceledException (corelib/Tasks/ParallelLoops.cs has the same rules for For).
        /// </summary>
        public static ParallelLoopResultImpl ForEachOptions<T>(IEnumerable<T> source, ParallelOptions parallelOptions, Action<T> body)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (body == null) throw new ArgumentNullException("body");
            if (parallelOptions == null) throw new ArgumentNullException("parallelOptions");
            CancellationToken token = parallelOptions.CancellationToken;
            token.ThrowIfCancellationRequested();
            TaskScheduler scheduler = parallelOptions.TaskScheduler;
            int degree = ParallelForSupport.CapDegree(parallelOptions.MaxDegreeOfParallelism == -1 ? Math.Max(1, Environment.ProcessorCount) : parallelOptions.MaxDegreeOfParallelism, scheduler);
            Run(Partitioner.Create(source).GetDynamicPartitions(), body, degree, token, scheduler);
            token.ThrowIfCancellationRequested();
            return ParallelForSupport.Completed();
        }

        private static void Run<T>(IEnumerable<T> partitions, Action<T> body) =>
            Run(partitions, body, Math.Max(1, Environment.ProcessorCount), CancellationToken.None, TaskScheduler.Default);

        private static void Run<T>(IEnumerable<T> partitions, Action<T> body, int degree, CancellationToken token, TaskScheduler scheduler)
        {
            var exceptions = new ConcurrentQueue<Exception>();
            int stop = 0;
            degree = ParallelForSupport.CapDegree(degree, scheduler);
            Action worker = () =>
            {
                IEnumerator<T> partition;
                try { partition = partitions.GetEnumerator(); }
                catch (Exception e) { if (!ParallelForSupport.IsMatchingCancellation(e, token)) exceptions.Enqueue(e); Volatile.Write(ref stop, 1); return; }
                using (partition)
                {
                    while (Volatile.Read(ref stop) == 0 && !token.IsCancellationRequested)
                    {
                        try
                        {
                            if (!partition.MoveNext()) break;
                            body(partition.Current);
                        }
                        catch (Exception e)
                        {
                            if (!ParallelForSupport.IsMatchingCancellation(e, token)) exceptions.Enqueue(e);
                            Volatile.Write(ref stop, 1);
                        }
                    }
                }
            };
            bool customScheduler = scheduler != null && !ReferenceEquals(scheduler, TaskScheduler.Default);
            if (!customScheduler)
            {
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
                        for (; started < helpers.Length; started++) helpers[started] = ParallelForSupport.StartWorker(worker, scheduler);
                    }
                    catch (Exception e)
                    {
                        exceptions.Enqueue(e);
                        Volatile.Write(ref stop, 1);
                        ParallelForSupport.DrainStartedWorkers(helpers, started, exceptions);
                        throw new AggregateException(exceptions);
                    }
                    worker();
                    foreach (Task helper in helpers) helper.Wait(); // the workers catch everything: none faults
                }
            }
            else
            {
                var workers = new Task[degree];
                int started = 0;
                try
                {
                    for (; started < workers.Length; started++) workers[started] = ParallelForSupport.StartWorker(worker, scheduler);
                }
                catch (Exception e)
                {
                    exceptions.Enqueue(e);
                    Volatile.Write(ref stop, 1);
                    ParallelForSupport.DrainStartedWorkers(workers, started, exceptions);
                    throw new AggregateException(exceptions);
                }
                foreach (Task w in workers) w.Wait(); // the workers catch everything: none faults
            }
            if (!exceptions.IsEmpty) throw new AggregateException(exceptions);
        }
    }
}
