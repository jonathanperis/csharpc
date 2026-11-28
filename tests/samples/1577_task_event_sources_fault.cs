// An async method that faults before ever suspending loads the async instrumentation flags in .NET (its builder creates the task's box), so
// TplEventSource and AsyncProfilerEventSource appear then (#455); one that completes synchronously creates nothing.
#:property EventSourceSupport=true
using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading.Tasks;

static string Created() => string.Join(", ", EventSource.GetSources().Skip(4).Select(s => s.Name).DefaultIfEmpty("-"));
Ok().Wait();
Console.WriteLine("after a completed async method: " + Created());
try { Fail().Wait(); } catch (AggregateException e) { Console.WriteLine(e.InnerException!.Message); }
Console.WriteLine("after a faulted async method: " + Created());

#pragma warning disable CS1998 // (async methods with no await: they complete, or fault, synchronously)
static async Task Ok() { }
static async Task Fail() => throw new InvalidOperationException("failed synchronously");
#pragma warning restore CS1998
