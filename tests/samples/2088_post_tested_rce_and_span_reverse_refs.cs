// Post-tested counted loop bounds-check elimination (RangeCheckCloning.TryMatchCountedExit)
// and GC barriers for MemoryExtensions.Reverse on reference-containing spans (csrt_span_reverse_refs).
using System;
using System.Runtime.CompilerServices;

// 1. Post-tested loops (try/catch kept outside so the throw call is not an invoke):
// `do { sum += arr[i]; } while (i++ < n);` MUST throw IndexOutOfRangeException when i == arr.Length.
int[] a = [10, 20, 30];
Console.WriteLine($"post-test <: {Catch(() => PostLt(a))}");
Console.WriteLine($"post-test !=: {Catch(() => PostNe(a))}");
Console.WriteLine($"post-test len <: {Catch(() => PostLtLen(a, a.Length))}");
Console.WriteLine($"post-test len !=: {Catch(() => PostNeLen(a, a.Length))}");
Console.WriteLine($"canonical for: {SumFor(a)}");

// 2. Reverse Span<object> and Span<Holder> across 512-byte GC card boundaries so old->young refs move.
const int Count = 256;
var objArr = new object[Count];
var holderArr = new Holder[Count];
// Promote arrays toward old gen before filling tails with freshly allocated young objects.
GC.Collect();
GC.Collect();
FillTails(objArr, holderArr);
GC.Collect();
objArr.AsSpan().Reverse();
holderArr.AsSpan().Reverse();
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
bool objOk = true;
bool holderOk = true;
for (int i = 0; i < Count; i++)
{
    int expected = Count - 1 - i;
    if (objArr[i] is not Payload p || p.Id != expected) objOk = false;
    if (holderArr[i].Item is not Payload q || q.Id != expected + 1000) holderOk = false;
}
Console.WriteLine($"reverse refs ok: obj={objOk} holder={holderOk}");

static string Catch(Func<int> fn)
{
    try { return $"no-throw {fn()}"; }
    catch (IndexOutOfRangeException) { return "IndexOutOfRange"; }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int PostLt(int[] arr) { int i = 0, sum = 0; do { sum += arr[i]; } while (i++ < arr.Length); return sum; }

[MethodImpl(MethodImplOptions.NoInlining)]
static int PostNe(int[] arr) { int i = 0, sum = 0; do { sum += arr[i]; } while (i++ != arr.Length); return sum; }

[MethodImpl(MethodImplOptions.NoInlining)]
static int PostLtLen(int[] arr, int n) { int i = 0, sum = 0; do { sum += arr[i]; } while (i++ < n); return sum; }

[MethodImpl(MethodImplOptions.NoInlining)]
static int PostNeLen(int[] arr, int n) { int i = 0, sum = 0; do { sum += arr[i]; } while (i++ != n); return sum; }

[MethodImpl(MethodImplOptions.NoInlining)]
static int SumFor(int[] arr)
{
    int sum = 0;
    for (int i = 0; i < arr.Length; i++) sum += arr[i];
    return sum;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void FillTails(object[] objs, Holder[] holders)
{
    for (int i = 0; i < objs.Length; i++)
    {
        objs[i] = new Payload(i);
        holders[i] = new Holder(i, new Payload(i + 1000));
    }
}

sealed class Payload(int id)
{
    public int Id { get; } = id;
}

struct Holder(int tag, Payload item)
{
    public int Tag = tag;
    public Payload Item = item;
}
