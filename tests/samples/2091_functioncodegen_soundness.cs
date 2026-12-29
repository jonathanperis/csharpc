#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

unsafe
{
    // CF-02: checked pointer -> integer conversions (portable across 32-bit and 64-bit targets)
    void* hiPtr = (void*)0x1_0000_0000L;
    bool hiIntOk;
    try { int v = checked((int)hiPtr); hiIntOk = IntPtr.Size == 4 && v == 0; }
    catch (OverflowException) { hiIntOk = IntPtr.Size == 8; }
    Console.WriteLine($"ptr-int={hiIntOk}");
    bool hiUintOk;
    try { uint v = checked((uint)hiPtr); hiUintOk = IntPtr.Size == 4 && v == 0; }
    catch (OverflowException) { hiUintOk = IntPtr.Size == 8; }
    Console.WriteLine($"ptr-uint={hiUintOk}");
    void* negPtr = (void*)(-1L);
    try { _ = checked((int)negPtr); Console.WriteLine("neg-int=ok"); }
    catch (OverflowException) { Console.WriteLine("neg-int=OverflowException"); }
    Console.WriteLine($"neg-ulong={checked((ulong)negPtr) == (IntPtr.Size == 8 ? ulong.MaxValue : uint.MaxValue)}");

    // CF-03: shared-generic static method-group delegate cache
    var dStr = GenericBox<string>.Make();
    var dObj = GenericBox<object>.Make();
    Console.WriteLine($"dcache-same-type={ReferenceEquals(dStr.GetType(), dObj.GetType())}");
    Console.WriteLine($"dcache-res={dStr()},{dObj()}");

    // CF-04 & CF-05: user MyNs.Lock.Scope not hijacked + default(System.Threading.Lock.Scope).Dispose() no-op
    var myScope = new MyNs.Lock.Scope(7);
    myScope.Dispose();
    Console.WriteLine($"myscope={myScope.Tag}");
    default(System.Threading.Lock.Scope).Dispose();
    Console.WriteLine("lock-default-dispose=ok");

    // CF-06: Task.Run multicast Func<int> runs all entries and returns last
    int calls = 0;
    Func<int> f1 = () => { calls += 1; return 10; };
    Func<int> f2 = () => { calls += 10; return 42; };
    int taskRes = Task.Run((Func<int>)Delegate.Combine(f1, f2)!).GetAwaiter().GetResult();
    Console.WriteLine($"taskrun={calls},{taskRes}");

    // CF-10: fixed-size buffer struct Equals and GetHashCode (.NET 11 compares element 0 only)
    Fixed3 a = default, b = default;
    a.Data[0] = 1; a.Data[2] = 9;
    b.Data[0] = 1; b.Data[2] = 5;
    Console.WriteLine($"fixed3-eq={a.Equals(b)}");
    b.Data[2] = 9;
    Console.WriteLine($"fixed3-eq2={a.Equals(b)} hash-eq={a.GetHashCode() == b.GetHashCode()}");
    b.Data[0] = 2;
    Console.WriteLine($"fixed3-diff0={a.Equals(b)}");

    Fixed4i c = default, d = default;
    c.Data[0] = 10; c.Data[3] = 20;
    d.Data[0] = 10; d.Data[3] = 99;
    Console.WriteLine($"fixed4i-eq={c.Equals(d)}");
    d.Data[3] = 20;
    Console.WriteLine($"fixed4i-eq2={c.Equals(d)} hash-eq={c.GetHashCode() == d.GetHashCode()}");
    d.Data[0] = 11;
    Console.WriteLine($"fixed4i-diff0={c.Equals(d)}");

    // CF-11: mixing provider and plain StringBuilder interpolation handlers in one method
    var sb = new StringBuilder();
    sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"p={12.5}");
    sb.Append($" plain={7}");
    Console.WriteLine($"sb={sb}");

    // CF-12: covariant array / local assignment and tuple deconstruction
    string[] sArr = ["a"];
    object[] oArr = sArr;
    bool pickObj = false;
    object local = "";
    (pickObj ? ref oArr[0] : ref local) = "ok";
    (oArr[0], local) = ("pair", "ok");
    Console.WriteLine($"covar={oArr[0]},{local}");

    // CF-13: Nullable<T> pattern test short-circuits and never evaluates getter on null
    SideEffect.Reads = 0;
    SideEffect? nse = null;
    bool m1 = nse is { Flag: true };
    bool m2 = nse is { Flag: true } or null;
    Console.WriteLine($"nullable-pat={m1},{m2},reads={SideEffect.Reads}");

    // CF-14: fixed on empty span slice yields null
    int[] buf = [1, 2, 3, 4];
    fixed (int* p = buf.AsSpan(2, 0))
    {
        Console.WriteLine($"empty-span-null={p == null}");
    }

    // CF-17: ByValArray short array throws ArgumentException
    var shortStruct = new ShortByVal { Arr = [1, 2] };
    nint mem = Marshal.AllocHGlobal(Marshal.SizeOf<ShortByVal>());
    try { Marshal.StructureToPtr(shortStruct, mem, false); Console.WriteLine("byval=ok"); }
    catch (ArgumentException) { Console.WriteLine("byval=ArgumentException"); }
    finally { Marshal.FreeHGlobal(mem); }

    // CF-18: default(int) boxed to object must not be skipped as null in exact-type devirt
    object x = default(int);
    if (pickObj) x = new Derived();
    Console.WriteLine($"exact-null={x.ToString()}");

    // CF-19: recursive pattern unwrapping Nullable<Point> to Point
    Point? np = new Point(3, 4);
    Console.WriteLine($"rec1={(np is Point { X: 3, Y: var py } ? py : -1)}");
    Point? npNull = null;
    Console.WriteLine($"rec2={npNull is Point { X: 0 }}");

    // CF-20: Type == Type on same lookup
    Console.WriteLine($"type-eq={typeof(int) == typeof(int)}");

    // CF-23: volatile compound assignment
    VolatileHolder vh = new();
    vh.Count++;
    vh.Count += 4;
    Console.WriteLine($"volatile={vh.Count}");
}

static class GenericBox<T>
{
    public static Func<string> Make() => Describe;
    private static string Describe() => typeof(T).Name;
}

namespace MyNs
{
    static class Lock
    {
        public struct Scope
        {
            public int Tag;
            public Scope(int tag) => Tag = tag;
            public void Dispose() => Tag += 100;
        }
    }
}

struct Fixed3
{
    public unsafe fixed byte Data[3];
}

struct Fixed4i
{
    public unsafe fixed int Data[4];
}

struct SideEffect
{
    public static int Reads;
    public bool Flag { get { Reads++; return true; } }
}

[StructLayout(LayoutKind.Sequential)]
struct ShortByVal
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
    public int[] Arr;
}

class Derived
{
    public override string ToString() => "Derived";
}

struct Point(int x, int y)
{
    public int X = x;
    public int Y = y;
}

class VolatileHolder
{
    public volatile int Count;
}
