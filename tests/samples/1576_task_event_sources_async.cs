// TplEventSource and AsyncProfilerEventSource created together, in that order, by an async method's first suspension (#455): .NET's builder
// loads the async instrumentation flags, which touches TplEventSource.Log and then AsyncProfilerEventSource.Log. Before it, the paths that read
// neither (sync-completing async methods, completed awaits, Task.FromResult, TaskCompletionSource) create nothing.
#:property EventSourceSupport=true
using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading.Tasks;

int known = EventSource.GetSources().Count();
void Step(string what)
{
    var all = EventSource.GetSources().Select(s => s.Name).ToList();
    Console.WriteLine($"{what}: {(all.Count > known ? string.Join(", ", all.Skip(known)) : "-")}");
    known = all.Count;
}

Step("start");
Console.WriteLine(await Twice(21));
Step("sync-completing async method, awaited");
var gate = new TaskCompletionSource<int>();
var waiting = Wait(gate.Task);
Step("first suspension");
gate.SetResult(5);
Console.WriteLine(await waiting);
await Task.Yield();
Step("later awaits");
try { await Fail(); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
Step("faulted async method");

static async Task<int> Twice(int x) { await Task.CompletedTask; return x * 2; }
static async Task<int> Wait(Task<int> t) => await t + 1;
static async Task Fail() { await Task.CompletedTask; throw new InvalidOperationException("failed"); }
