// The runtime's own events delivered to an in-process EventListener (#455): enabling Microsoft-Windows-DotNETRuntime with the GC, Contention and
// Threading keywords opens an EventPipe session whose events CoreLib's EventPipeEventDispatcher hands to NativeRuntimeEventSource.ProcessEvent.
// Printed: the events of one induced collection in order (GCSuspendEEBegin to GCRestartEEEnd, the core set every collector writes), the shape
// (id, version, opcode, level, payload names and types) of each event seen, never values or counts that depend on timing or the machine.
#:property EventSourceSupport=true
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using var listener = new RuntimeListener();
// GC: one induced collection.
GC.Collect();
// Contention: a thread blocks on a lock another thread holds (Monitor, then System.Threading.Lock).
var gate = new object();
var plain = new Lock();
Contend(() => Monitor.Enter(gate), () => Monitor.Exit(gate), () => { lock (gate) { } });
Contend(() => plain.Enter(), () => plain.Exit(), () => { lock (plain) { } });
// Threading: the pool's workers start, run work and wait for more.
Task.WaitAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => Thread.Sleep(20))).ToArray());

string[] wanted = ["GCRestartEEEnd_V1", "ContentionStop", "ThreadPoolWorkerThreadWait"];
var watch = Stopwatch.StartNew();
while (!wanted.All(listener.Seen) && watch.ElapsedMilliseconds < 30000) Thread.Sleep(20);
listener.Dispose();

var events = listener.Events();
int induced = events.FindIndex(e => e.Name == "GCStart_V2" && e.Get("Reason") is 1u);
int begin = induced < 0 ? -1 : events.FindLastIndex(induced, e => e.Name == "GCSuspendEEBegin_V1");
int end = induced < 0 ? -1 : events.FindIndex(induced, e => e.Name == "GCRestartEEEnd_V1");
string[] core = ["GCSuspendEEBegin_V1", "GCSuspendEEEnd_V1", "GCTriggered", "GCStart_V2", "GCEnd_V1", "GCHeapStats_V2", "GCRestartEEBegin_V1", "GCRestartEEEnd_V1"];
Console.WriteLine("induced collection: " + (begin >= 0 && end > induced
    ? string.Join(" > ", events.Skip(begin).Take(end - begin + 1).Where(e => core.Contains(e.Name)).Select(e => e.Name)) : "not seen"));
if (induced >= 0)
    Console.WriteLine($"GCStart_V2 Depth={events[induced].Get("Depth")} Reason={events[induced].Get("Reason")} Type={events[induced].Get("Type")}");
string[] shown = [.. core, "ContentionLockCreated", "ContentionStart", "ContentionStop", "ThreadPoolWorkerThreadWait"];
foreach (var name in shown)
    Console.WriteLine(events.FirstOrDefault(e => e.Name == name)?.Shape ?? name + ": not seen");

sealed record RuntimeEvent(string Name, string Shape, IReadOnlyList<string> Names, IReadOnlyList<object?> Payload)
{
    public object? Get(string field) => Payload[Names.ToList().IndexOf(field)];
}

sealed class RuntimeListener : EventListener
{
    private readonly List<RuntimeEvent> _events = new();
    private readonly HashSet<string> _seen = new();
    public bool Seen(string name) { lock (_events) return _seen.Contains(name); }
    public List<RuntimeEvent> Events() { lock (_events) return _events.ToList(); }
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)(0x1 | 0x4000 | 0x10000)); // GC | Contention | Threading
    }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventSource.Name != "Microsoft-Windows-DotNETRuntime" || e.EventName is null) return;
        var names = e.PayloadNames ?? new System.Collections.ObjectModel.ReadOnlyCollection<string>([]);
        var shape = $"{e.EventName}: id={e.EventId} v{e.Version} {e.Opcode} {e.Level} [{string.Join(", ", names.Zip(e.Payload!, (n, v) => n + ":" + v?.GetType().Name))}]";
        lock (_events) { _events.Add(new RuntimeEvent(e.EventName, shape, names, e.Payload!)); _seen.Add(e.EventName); }
    }
}

partial class Program
{
    /// <summary>Another thread holds the lock while this one blocks on it (well past any spinning), then releases it.</summary>
    static void Contend(Action take, Action release, Action blockOn)
    {
        using var held = new ManualResetEventSlim();
        var owner = new Thread(() => { take(); held.Set(); Thread.Sleep(300); release(); });
        owner.Start();
        held.Wait();
        blockOn();
        owner.Join();
    }
}
