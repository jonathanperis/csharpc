using System;
using System.Diagnostics.CodeAnalysis;

struct Counter<T>
{
    public int Value;
    public T Tag;

    public int Add(int delta)
    {
        Value += delta;
        return Value;
    }

    public void Bump() => Value++;

    public object Return1() => 1;
    public object Return2() => 2;
}

class RefCls
{
    public int Get() => 99;
    public static void StaticByVal(int x) { }
}

delegate int RefAddDelegate<T>(ref T inst, int delta);
delegate void RefVoidDelegate<T>(ref T inst);
delegate object RefObjDelegate<T>(ref T inst);
delegate void StaticRefDelegate(ref int x);

class Program
{
    static void Check(string label, Action act)
    {
        try
        {
            act();
            Console.WriteLine($"{label}: OK");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: ERR {ex.GetType().Name}");
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Testing CreateDelegate")]
    static void Main()
    {
        var cInt = new Counter<int> { Value = 10, Tag = 5 };
        var addInt = typeof(Counter<int>).GetMethod(nameof(Counter<int>.Add))!.CreateDelegate<RefAddDelegate<Counter<int>>>();
        var bumpInt = typeof(Counter<int>).GetMethod(nameof(Counter<int>.Bump))!.CreateDelegate<RefVoidDelegate<Counter<int>>>();
        Console.WriteLine("addInt=" + addInt(ref cInt, 3) + " field=" + cInt.Value);
        bumpInt(ref cInt);
        Console.WriteLine("afterBump=" + cInt.Value);

        var r1Int = typeof(Counter<int>).GetMethod(nameof(Counter<int>.Return1))!.CreateDelegate<RefObjDelegate<Counter<int>>>();
        var r2Int = typeof(Counter<int>).GetMethod(nameof(Counter<int>.Return2))!.CreateDelegate<RefObjDelegate<Counter<int>>>();
        var r1IntB = typeof(Counter<int>).GetMethod(nameof(Counter<int>.Return1))!.CreateDelegate<RefObjDelegate<Counter<int>>>();
        Console.WriteLine($"intEqDiff={r1Int.Equals(r2Int)} intEqSame={r1Int.Equals(r1IntB)} r1={r1Int(ref cInt)} r2={r2Int(ref cInt)}");

        var cObj = new Counter<object> { Value = 20, Tag = "hi" };
        var addObj = typeof(Counter<object>).GetMethod(nameof(Counter<object>.Add))!.CreateDelegate<RefAddDelegate<Counter<object>>>();
        var r1Obj = typeof(Counter<object>).GetMethod(nameof(Counter<object>.Return1))!.CreateDelegate<RefObjDelegate<Counter<object>>>();
        var r2Obj = typeof(Counter<object>).GetMethod(nameof(Counter<object>.Return2))!.CreateDelegate<RefObjDelegate<Counter<object>>>();
        Console.WriteLine("addObj=" + addObj(ref cObj, 4) + " field=" + cObj.Value + " tag=" + cObj.Tag);
        Console.WriteLine($"objEqDiff={r1Obj.Equals(r2Obj)} r1={r1Obj(ref cObj)} r2={r2Obj(ref cObj)}");

        Check("val-struct-mismatch", () => typeof(Counter<int>).GetMethod(nameof(Counter<int>.Return1))!.CreateDelegate<Func<Counter<int>, object>>());
        Check("ref-class-mismatch", () => typeof(RefCls).GetMethod(nameof(RefCls.Get))!.CreateDelegate<RefAddDelegate<RefCls>>());
        Check("static-byval-to-ref-mismatch", () => typeof(RefCls).GetMethod(nameof(RefCls.StaticByVal))!.CreateDelegate<StaticRefDelegate>());
        var clsDel = typeof(RefCls).GetMethod(nameof(RefCls.Get))!.CreateDelegate<Func<RefCls, int>>();
        Console.WriteLine("clsOpen=" + clsDel(new RefCls()));
    }
}
