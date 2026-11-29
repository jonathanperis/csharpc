// With event sources on (EventSourcesSupport=true), .NET's Task creates System.Threading.Tasks.TplEventSource the first time a path reads
// TplEventSource.Log (scheduling or running a task, a task's id, waiting on a pending task, a continuation, Task.Delay, WhenAll/WhenAny,
// FromException), and System.Runtime.CompilerServices.AsyncProfilerEventSource (after TplEventSource) the first time the async instrumentation
// flags are loaded: an async method's first real suspension, a TaskAwaiter's OnCompleted, an async method that faults (#455). Operations that
// read neither create nothing. A listener created first is told about each source as it appears.
#:property EventSourceSupport=true
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using var listener = new Listener();
int known = EventSource.GetSources().Count();
void Step(string what)
{
    var all = EventSource.GetSources().Select(s => s.Name).ToList();
    Console.WriteLine($"{what}: {(all.Count > known ? string.Join(", ", all.Skip(known)) : "-")}");
    known = all.Count;
}

Step("start");
var cold = new Task(() => { }); Step("new Task");
_ = cold.Status; Step("Status");
var tcs = new TaskCompletionSource<int>(); tcs.SetResult(1); Step("TaskCompletionSource.SetResult");
_ = Task.FromResult(2).Result; Step("FromResult(...).Result");
Task.CompletedTask.Wait(); Step("CompletedTask.Wait");
_ = Task.Delay(0); Step("Delay(0)");
_ = Task.WhenAll(Task.CompletedTask); Step("WhenAll of one");
{ using var c = new CancellationTokenSource(); c.Cancel(); _ = Task.FromCanceled(c.Token); } Step("FromCanceled");
Sync().Wait(); Step("async method completing synchronously");
AwaitCompleted().Wait(); Step("await of a completed task");
{ using var done = new ManualResetEventSlim(); ThreadPool.QueueUserWorkItem(_ => done.Set()); done.Wait(); } Step("QueueUserWorkItem");
{ using var done = new ManualResetEventSlim(); using var timer = new Timer(_ => done.Set(), null, 1, Timeout.Infinite); done.Wait(); } Step("Timer");
{ var t = new Thread(() => { }); t.Start(); t.Join(); } Step("Thread");
_ = new Task(() => { }).Id; Step("Task.Id");
Task.Run(() => { }).Wait(); Step("Task.Run");
var pending = new TaskCompletionSource();
pending.Task.GetAwaiter().OnCompleted(() => { }); Step("TaskAwaiter.OnCompleted");
pending.SetResult();
Console.WriteLine("listener: " + string.Join(", ", listener.Created.Skip(5)));
Console.WriteLine("enabled: " + EventSource.GetSources().Any(s => s.IsEnabled()));
var tpl = EventSource.GetSources().Single(s => s.Name == "System.Threading.Tasks.TplEventSource");
var profiler = EventSource.GetSources().Single(s => s.Name == "System.Runtime.CompilerServices.AsyncProfilerEventSource");
Console.WriteLine($"{tpl.Guid} {tpl.ConstructionException?.GetType().Name ?? "ok"}");
Console.WriteLine($"{profiler.Guid} {profiler.ConstructionException?.GetType().Name ?? "ok"}");

#pragma warning disable CS1998 // (an async method with no await: it completes synchronously)
static async Task Sync() { }
#pragma warning restore CS1998
static async Task AwaitCompleted() { await Task.CompletedTask; }

sealed class Listener : EventListener
{
    public readonly List<string> Created = new();
    protected override void OnEventSourceCreated(EventSource source) { lock (Created) Created.Add(source.Name); }
}
