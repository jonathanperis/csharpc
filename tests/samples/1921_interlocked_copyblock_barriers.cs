using System.Runtime.CompilerServices;
using System.Threading;

// Regression tests for:
// 1. Interlocked.Exchange / CompareExchange evaluating the value argument exactly once (no 4x re-evaluation
//    under --gc-nursery / --gc-concurrent) and running write barriers on the actually stored object.
// 2. Unsafe.CopyBlock / CopyBlockUnaligned preserving GC write barriers when copying structs containing
//    managed references (both <= 32 bytes and > 32 bytes) into old-generation objects.

var evalCount = 0;

Node MakeNode(int id)
{
    evalCount++;
    return new Node(id, "node-" + id);
}

var holder = new Holder();

var prev0 = Interlocked.Exchange(ref holder.Slot, MakeNode(1));
Console.WriteLine($"exchange1: prevNull={prev0 is null} id={holder.Slot!.Id} evals={evalCount}");

var prev1 = Interlocked.Exchange<Node?>(ref holder.Slot, MakeNode(2));
Console.WriteLine($"exchange2: prevId={prev1!.Id} id={holder.Slot!.Id} evals={evalCount}");

var expected = holder.Slot;
var prev2 = Interlocked.CompareExchange(ref holder.Slot, MakeNode(3), expected);
Console.WriteLine($"cas-hit: matched={ReferenceEquals(prev2, expected)} id={holder.Slot!.Id} evals={evalCount}");

var prev3 = Interlocked.CompareExchange<Node?>(ref holder.Slot, MakeNode(4), expected);
Console.WriteLine($"cas-miss: matched={ReferenceEquals(prev3, expected)} id={holder.Slot!.Id} evals={evalCount}");

// Old-gen holders updated via Interlocked.Exchange / CompareExchange with young-gen objects.
const int Count = 256;
var holders = new Holder[Count];
for (int i = 0; i < Count; i++) holders[i] = new Holder();
GC.Collect();
GC.Collect();

PopulateInterlocked(holders, ref evalCount);
ChurnAndCollect();
var interlockedOk = true;
for (int i = 0; i < Count; i++)
{
    var n = holders[i].Slot;
    if (n is null || n.Id != i + 100 || n.Label != "il-" + (i + 100))
    {
        interlockedOk = false;
        break;
    }
}
Console.WriteLine($"interlocked-gc: ok={interlockedOk} totalEvals={evalCount}");

// Old-gen destination arrays populated via Unsafe.CopyBlock / CopyBlockUnaligned with ref-containing structs.
var smallDest = new RefPair[Count];
var largeDest = new RefQuad[Count];
GC.Collect();
GC.Collect();

CopySmallStructs(smallDest, (uint)Unsafe.SizeOf<RefPair>());
CopyLargeStructs(largeDest, (uint)Unsafe.SizeOf<RefQuad>());
ChurnAndCollect();

var smallOk = true;
for (int i = 0; i < Count; i++)
{
    var p = smallDest[i];
    if (p.Tag != i || p.A != "sa-" + i || p.B is null || p.B.Id != i * 2 || p.B.Label != "sb-" + i)
    {
        smallOk = false;
        break;
    }
}

var largeOk = true;
for (int i = 0; i < Count; i++)
{
    var q = largeDest[i];
    if (q.Tag != i + 1000 || q.A != "la-" + i || q.B != "lb-" + i || q.C != "lc-" + i || q.D != "ld-" + i)
    {
        largeOk = false;
        break;
    }
}
Console.WriteLine($"copyblock-gc: small={smallOk} large={largeOk}");

[MethodImpl(MethodImplOptions.NoInlining)]
static void PopulateInterlocked(Holder[] holders, ref int evalCount)
{
    for (int i = 0; i < holders.Length; i++)
    {
        var first = Make(i + 100, "il-", ref evalCount);
        if ((i & 1) == 0)
        {
            Interlocked.Exchange(ref holders[i].Slot, Make(i + 100, "il-", ref evalCount));
        }
        else
        {
            Interlocked.CompareExchange(ref holders[i].Slot, first, null);
        }
    }

    static Node Make(int id, string prefix, ref int counter)
    {
        counter++;
        return new Node(id, prefix + id);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void CopySmallStructs(RefPair[] dest, uint dynamicSize)
{
    for (int i = 0; i < dest.Length; i++)
    {
        var src = new RefPair
        {
            A = "sa-" + i,
            B = new Node(i * 2, "sb-" + i),
            Tag = i,
        };
        if ((i & 1) == 0)
            Unsafe.CopyBlock(ref Unsafe.As<RefPair, byte>(ref dest[i]), ref Unsafe.As<RefPair, byte>(ref src), dynamicSize);
        else
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<RefPair, byte>(ref dest[i]), ref Unsafe.As<RefPair, byte>(ref src), (uint)Unsafe.SizeOf<RefPair>());
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void CopyLargeStructs(RefQuad[] dest, uint dynamicSize)
{
    for (int i = 0; i < dest.Length; i++)
    {
        var src = new RefQuad
        {
            A = "la-" + i,
            B = "lb-" + i,
            C = "lc-" + i,
            D = "ld-" + i,
            Tag = i + 1000,
        };
        if ((i & 1) == 0)
            Unsafe.CopyBlock(ref Unsafe.As<RefQuad, byte>(ref dest[i]), ref Unsafe.As<RefQuad, byte>(ref src), dynamicSize);
        else
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<RefQuad, byte>(ref dest[i]), ref Unsafe.As<RefQuad, byte>(ref src), (uint)Unsafe.SizeOf<RefQuad>());
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void ChurnAndCollect()
{
    for (int round = 0; round < 3; round++)
    {
        for (int i = 0; i < 4000; i++)
            _ = new Node(i, "junk-" + i);
        GC.Collect();
    }
}

sealed class Node(int id, string label)
{
    public readonly int Id = id;
    public readonly string Label = label;
}

sealed class Holder
{
    public Node? Slot;
}

struct RefPair
{
    public string A;
    public Node B;
    public int Tag;
}

struct RefQuad
{
    public string A;
    public string B;
    public string C;
    public string D;
    public long Tag;
}
