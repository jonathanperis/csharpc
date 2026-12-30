using System;
using System.Threading;
using System.Threading.Tasks;

const int depth = 10000;
var root = new CancellationTokenSource();
var current = root;
int fired = 0;
for (int i = 0; i < depth; i++)
{
    var next = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
    if (i == 0 || i == depth / 2 || i == depth - 1)
        next.Token.Register(() => Interlocked.Increment(ref fired));
    current = next;
}
root.Cancel();
Console.WriteLine($"deep_chain_fired={fired} last_canceled={current.IsCancellationRequested}");

// Verify CancelAsync ExecutionContext parity with .NET 11.
var al = new AsyncLocal<string>();
al.Value = "outer";
var asyncCts = new CancellationTokenSource();
string? regVal = null, unsafeVal = null;
asyncCts.Token.Register(() => regVal = al.Value ?? "null");
asyncCts.Token.UnsafeRegister(_ => unsafeVal = al.Value ?? "null", null);
al.Value = "caller";
await asyncCts.CancelAsync();
Console.WriteLine($"cancel_async reg={regVal} unsafe={unsafeVal}");
