#:property AllowUnsafeBlocks=true
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

delegate string StrFn(string s);

interface IIdentical
{
    int First(int x);
    int Second(int x);
}

class Holder : IIdentical
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int InstA(int x) => x * 3 + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int InstB(int x) => x * 3 + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int VirtA(int x) => x * 5 + 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int VirtB(int x) => x * 5 + 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int First(int x) => x * 7 + 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Second(int x) => x * 7 + 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string CreateA(string s) => s + "!";

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string CreateB(string s) => s + "!";
}

class AlphaBox
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int Compute(int x) => x + 42;
}

class BetaBox
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int Compute(int x) => x + 42;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int StaticA(int x) => x + 17;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int StaticB(int x) => x + 17;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ThrowA(int x)
    {
        if (x < 0) throw new InvalidOperationException("neg");
        return x + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ThrowB(int x)
    {
        if (x < 0) throw new InvalidOperationException("neg");
        return x + 1;
    }

    static unsafe void CheckFunctionPointers()
    {
        delegate*<int, int> p1 = &StaticA;
        delegate*<int, int> p2 = &StaticB;
        delegate*<int, int> p1Again = &StaticA;
        Console.WriteLine($"fnptr_diff={p1 != p2} fnptr_same={p1 == p1Again} call={p1(5)},{p2(5)}");
    }

    static IEnumerable<int> YieldSeq()
    {
        yield return 10;
        yield return 20;
    }

    static void Main()
    {
        // Static delegates with identical bodies stay distinct.
        Func<int, int> s1 = StaticA;
        Func<int, int> s2 = StaticB;
        Func<int, int> s1Again = StaticA;
        Console.WriteLine($"static_del_diff={s1 != s2} same={s1 == s1Again} names={s1.Method.Name},{s2.Method.Name} val={s1(4)},{s2(4)}");

        // Instance delegates with identical bodies stay distinct.
        var h = new Holder();
        Func<int, int> i1 = h.InstA;
        Func<int, int> i2 = h.InstB;
        Console.WriteLine($"inst_del_diff={i1 != i2} names={i1.Method.Name},{i2.Method.Name} val={i1(4)},{i2(4)}");

        // Virtual and interface delegates with identical bodies stay distinct.
        Func<int, int> v1 = h.VirtA;
        Func<int, int> v2 = h.VirtB;
        Console.WriteLine($"virt_del_diff={v1 != v2} names={v1.Method.Name},{v2.Method.Name} val={v1(4)},{v2(4)}");

        IIdentical itf = h;
        Func<int, int> f1 = itf.First;
        Func<int, int> f2 = itf.Second;
        Console.WriteLine($"itf_del_diff={f1 != f2} names={f1.Method.Name},{f2.Method.Name} val={f1(4)},{f2(4)}");

        // Function pointers to identical methods stay distinct.
        CheckFunctionPointers();

        // MethodInfo.CreateDelegate over identical methods (never directly bound) stays distinct.
        var m1 = (StrFn)typeof(Holder).GetMethod(nameof(Holder.CreateA))!.CreateDelegate(typeof(StrFn), h);
        var m2 = (StrFn)typeof(Holder).GetMethod(nameof(Holder.CreateB))!.CreateDelegate(typeof(StrFn), h);
        var m1Again = (StrFn)typeof(Holder).GetMethod(nameof(Holder.CreateA))!.CreateDelegate(typeof(StrFn), h);
        Console.WriteLine($"refl_del_diff={m1 != m2} same={m1 == m1Again} vals={m1("x")},{m2("x")}");

        // Identical throwing methods keep their own stack trace frames.
        string traceA = "", traceB = "";
        try { ThrowA(-1); } catch (InvalidOperationException ex) { traceA = ex.StackTrace ?? ""; }
        try { ThrowB(-1); } catch (InvalidOperationException ex) { traceB = ex.StackTrace ?? ""; }
        Console.WriteLine($"traceA_ok={traceA.Contains("ThrowA") && !traceA.Contains("ThrowB")}");
        Console.WriteLine($"traceB_ok={traceB.Contains("ThrowB") && !traceB.Contains("ThrowA")}");

        // Non-delegate types with identical bodies can merge code while keeping distinct Type identity.
        object a = new AlphaBox();
        object b = new BetaBox();
        Console.WriteLine($"type_diff={a.GetType() != b.GetType()} vals={((AlphaBox)a).Compute(1)},{((BetaBox)b).Compute(1)}");

        // Builtin array and iterator interface delegates keep distinct method identity.
        string[] sarr = ["a", "b"];
        Func<string, int> arrIdx1 = ((IList<string>)sarr).IndexOf;
        Func<string, int> arrIdx2 = ((IList)sarr).IndexOf;
        Console.WriteLine($"arr_itf_del_diff={arrIdx1 != arrIdx2} vals={arrIdx1("b")},{arrIdx2("b")}");

        IEnumerable<int> seq = YieldSeq();
        Func<IEnumerator> iter1 = seq.GetEnumerator;
        Func<IEnumerator> iter2 = ((IEnumerable)seq).GetEnumerator;
        var e1 = iter1();
        var e2 = iter2();
        Console.WriteLine($"iter_itf_del_diff={iter1 != iter2} vals={(e1.MoveNext() ? e1.Current : -1)},{(e2.MoveNext() ? e2.Current : -1)}");
    }
}
