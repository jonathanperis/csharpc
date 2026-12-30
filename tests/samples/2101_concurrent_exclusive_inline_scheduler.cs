using System;
using System.Collections.Generic;
using System.Threading.Tasks;

var scheduler = new InlineScheduler();
var pair = new ConcurrentExclusiveSchedulerPair(scheduler);
var log = new List<string>();
var t1 = Task.Factory.StartNew(() =>
{
    log.Add("excl1");
    var nested = Task.Factory.StartNew(() => log.Add("conc-nested"), default, TaskCreationOptions.None, pair.ConcurrentScheduler);
    _ = nested;
}, default, TaskCreationOptions.None, pair.ExclusiveScheduler);
var t2 = Task.Factory.StartNew(() => log.Add("excl2"), default, TaskCreationOptions.None, pair.ExclusiveScheduler);
pair.Complete();
await pair.Completion;
await Task.WhenAll(t1, t2);
Console.WriteLine($"queued={scheduler.Queued} log={string.Join(",", log)}");

sealed class InlineScheduler : TaskScheduler
{
    public int Queued;
    protected override IEnumerable<Task> GetScheduledTasks() => [];
    protected override void QueueTask(Task task)
    {
        Queued++;
        TryExecuteTask(task);
    }
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);
}
