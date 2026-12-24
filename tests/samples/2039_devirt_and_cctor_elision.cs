using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

// 1. Exhaustive single-implementer closed-world interface (unguarded direct call).
ISingle single = new SingleImpl();
Console.WriteLine($"single: {CallSingle(single, 10)}");

// 2. Exhaustive polymorphic interface with 1 real implementer + 2 always-throwing fallbacks.
IThrowMix real = new RealMix();
IThrowMix failA = new ThrowMixA();
IThrowMix failB = new ThrowMixB();
Console.WriteLine($"mix-ok: {CallMix(real, 7)}");
Console.WriteLine($"mix-a: {CatchMix(failA)}");
Console.WriteLine($"mix-b: {CatchMix(failB)}");

// 3. Exhaustive interface implemented by both a class and a boxed struct.
IHybrid hc = new HybridClass(3);
IHybrid hs = new HybridStruct(4);
Console.WriteLine($"hybrid: {CallHybrid(hc)} {CallHybrid(hs)}");

// 4. Builtin / array / string / boxed enum / IDisposable receivers.
IEnumerable<int> arrSeq = new[] { 10, 20, 30 };
IEnumerable<int> listSeq = new List<int> { 1, 2 };
Console.WriteLine($"seq: {SumSeq(arrSeq)} {SumSeq(listSeq)}");
IComparable cmpEnum = Color.Green;
IComparable cmpInt = 5;
Console.WriteLine($"cmp: {CallCmp(cmpEnum, Color.Red) > 0} {CallCmp(cmpInt, 5) == 0}");
using (IDisposable disp = new DummyDisp())
{
    Console.WriteLine("disp-ok");
}

// 5. Variant interface dispatch.
IProducer<string> sp = new StringProducer();
IProducer<object> op = sp;
Console.WriteLine($"var: {CallProd(sp)} {CallProd(op)}");

// 6. Static frozen Array.Empty<T>() identity, generic/shared-generic, delegate, reflection, interfaces, lock.
var e1 = Array.Empty<int>();
var e2 = GenericEmpty<int>();
Func<int[]> ef = Array.Empty<int>;
var e3 = ef();
var mi = typeof(Array).GetMethod(nameof(Array.Empty))!.MakeGenericMethod(typeof(int));
var e4 = (int[])mi.Invoke(null, null)!;
var s1 = Array.Empty<string>();
var s2 = GenericEmpty<string>();
var o1 = Array.Empty<object>();
Console.WriteLine($"empty-int: {ReferenceEquals(e1, e2)} {ReferenceEquals(e1, e3)} {ReferenceEquals(e1, e4)} {e1.Length} {e1.GetType() == typeof(int[])} {e1 is IEnumerable<int>}");
Console.WriteLine($"empty-str: {ReferenceEquals(s1, s2)} {!ReferenceEquals((object)s1, o1)} {s1.Length} {s1.GetType() == typeof(string[])}");
var clone = e1.Clone();
Console.WriteLine($"empty-clone: {clone is int[] ca && ca.Length == 0} {e1.GetHashCode() == e2.GetHashCode()}");
lock (e1)
{
    Console.WriteLine("empty-lock: ok");
}

// 7. ClassInitElision: single init ordering, cyclic re-entrancy, and failing .cctor across try/catch.
Console.WriteLine($"seq-cctor: {ReadOrdered()}");
Console.WriteLine($"cycle: {Cyclic.First} {Cyclic.Second}");
for (int i = 0; i < 2; i++)
{
    try
    {
        Console.WriteLine(Broken.X);
    }
    catch (TypeInitializationException tie)
    {
        Console.WriteLine($"broken-{i}: {tie.InnerException?.Message}");
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int CallSingle(ISingle s, int x) => s.Compute(x);

[MethodImpl(MethodImplOptions.NoInlining)]
static int CallMix(IThrowMix m, int x) => m.Run(x);

static string CatchMix(IThrowMix m)
{
    try
    {
        _ = CallMix(m, 1);
        return "unexpected";
    }
    catch (Exception ex)
    {
        return $"{ex.GetType().Name}:{ex.Message}";
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int CallHybrid(IHybrid h) => h.Value();

[MethodImpl(MethodImplOptions.NoInlining)]
static int SumSeq(IEnumerable<int> seq)
{
    int total = 0;
    foreach (var v in seq) total += v;
    return total;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int CallCmp(IComparable a, object b) => a.CompareTo(b);

[MethodImpl(MethodImplOptions.NoInlining)]
static object CallProd(IProducer<object> p) => p.Get();

[MethodImpl(MethodImplOptions.NoInlining)]
static T[] GenericEmpty<T>() => Array.Empty<T>();

[MethodImpl(MethodImplOptions.NoInlining)]
static int ReadOrdered()
{
    int a = Ordered.A;
    int b = Ordered.B;
    int c = OrderedHelper();
    return a + b + c;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int OrderedHelper() => Ordered.A + Ordered.B;

interface ISingle { int Compute(int x); }
sealed class SingleImpl : ISingle { public int Compute(int x) => x * 3 + 1; }

interface IThrowMix { int Run(int x); }
sealed class RealMix : IThrowMix { public int Run(int x) => x + 100; }
sealed class ThrowMixA : IThrowMix { public int Run(int x) => throw new InvalidOperationException("mixA"); }
sealed class ThrowMixB : IThrowMix { public int Run(int x) => throw new NotSupportedException("mixB"); }

interface IHybrid { int Value(); }
sealed class HybridClass(int v) : IHybrid { public int Value() => v * 10; }
readonly struct HybridStruct(int v) : IHybrid { public int Value() => v * 10 + 1; }

enum Color { Red = 1, Green = 2 }

sealed class DummyDisp : IDisposable { public void Dispose() => Console.WriteLine("disposed"); }

interface IProducer<out T> { T Get(); }
sealed class StringProducer : IProducer<string> { public string Get() => "produced"; }

static class Ordered
{
    public static int A;
    public static int B;
    static Ordered()
    {
        Console.WriteLine("ordered-init");
        A = 5;
        B = 7;
    }
}

static class Cyclic
{
    public static int First;
    public static int Second;
    static Cyclic()
    {
        First = ReadCyclic();
        Second = ReadCyclic() + 1;
        First = 42;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ReadCyclic() => First + First;
}

static class Broken
{
    public static int X = 1;
    static Broken()
    {
        Console.WriteLine("broken-init");
        throw new InvalidOperationException("boom");
    }
}
