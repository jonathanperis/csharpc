#:property AllowUnsafeBlocks=true
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Regression tests for:
// 1. Multi-level derived finalizers running each level's Finalize() exactly once (both source and --via-il).
// 2. [UnmanagedCallersOnly] entry thunks (direct/no-ABI-shape, small-int, bool, struct-by-value) and
//    Marshal.GetFunctionPointerForDelegate reverse thunks (single + multicast).

const int N = 60;
AllocateLeaves(N);
for (int i = 0; i < 3; i++)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
}

int leaves = Count("L");
int derived = Count("D");
int bases = Count("B");
bool noDuplicates = Distinct("L") == leaves && Distinct("D") == derived && Distinct("B") == bases;
bool exactMatch = leaves >= N * 3 / 4 && leaves == derived && derived == bases;
bool ordered = CheckOrder(N);
Console.WriteLine($"finalizers: exact={exactMatch} noDup={noDuplicates} ordered={ordered}");

unsafe
{
    delegate* unmanaged<int, int, int> add = &NativeCallbacks.Add;
    delegate* unmanaged<byte, byte> bump = &NativeCallbacks.BumpByte;
    delegate* unmanaged<Pair, Pair> swap = &NativeCallbacks.Swap;

    Console.WriteLine($"uco-direct: {add(19, 23)}");
    Console.WriteLine($"uco-byte: {bump(250)}");
    var swapped = swap(new Pair { X = 11, Y = 29 });
    Console.WriteLine($"uco-struct: {swapped.X},{swapped.Y}");

    FlipBoolDelegate flipDel = v => !v;
    var flip = (delegate* unmanaged<int, int>)Marshal.GetFunctionPointerForDelegate(flipDel);
    Console.WriteLine($"reverse-bool: {flip(0)} {flip(1)} {flip(42)}");
    GC.KeepAlive(flipDel);

    int multicastSum = 0;
    Notify del = x => multicastSum += x;
    del += x => multicastSum += x * 10;
    var ptr = (delegate* unmanaged<int, void>)Marshal.GetFunctionPointerForDelegate(del);
    ptr(7);
    GC.KeepAlive(del);
    Console.WriteLine($"reverse-multicast: {multicastSum}");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void AllocateLeaves(int n)
{
    for (int i = 0; i < n; i++)
        _ = new FinLeaf(i);
}

static int Count(string prefix)
{
    lock (FinLog.Entries)
        return FinLog.Entries.Count(e => e.StartsWith(prefix, StringComparison.Ordinal));
}

static int Distinct(string prefix)
{
    lock (FinLog.Entries)
        return FinLog.Entries.Where(e => e.StartsWith(prefix, StringComparison.Ordinal)).Distinct().Count();
}

static bool CheckOrder(int n)
{
    lock (FinLog.Entries)
    {
        for (int i = 0; i < n; i++)
        {
            int l = FinLog.Entries.IndexOf("L" + i);
            int d = FinLog.Entries.IndexOf("D" + i);
            int b = FinLog.Entries.IndexOf("B" + i);
            if ((l >= 0) != (d >= 0) || (d >= 0) != (b >= 0)) return false;
            if (l >= 0 && !(l < d && d < b)) return false;
        }
        return true;
    }
}

delegate void Notify(int value);
delegate bool FlipBoolDelegate(bool value);

struct Pair
{
    public int X;
    public int Y;
}

static class NativeCallbacks
{
    [UnmanagedCallersOnly]
    public static int Add(int a, int b) => a + b;

    [UnmanagedCallersOnly]
    public static byte BumpByte(byte b) => (byte)(b + 10);

    [UnmanagedCallersOnly]
    public static Pair Swap(Pair p) => new Pair { X = p.Y, Y = p.X };
}

static class FinLog
{
    public static readonly List<string> Entries = [];
}

class FinBase(int id)
{
    protected readonly int Id = id;
    ~FinBase() { lock (FinLog.Entries) FinLog.Entries.Add("B" + Id); }
}

class FinMid(int id) : FinBase(id);

class FinDerived(int id) : FinMid(id)
{
    ~FinDerived() { lock (FinLog.Entries) FinLog.Entries.Add("D" + Id); }
}

class FinLeaf(int id) : FinDerived(id)
{
    ~FinLeaf() { lock (FinLog.Entries) FinLog.Entries.Add("L" + Id); }
}
