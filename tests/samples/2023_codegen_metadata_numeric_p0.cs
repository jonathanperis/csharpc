#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

static class Program
{
    static string Try(Func<string> f)
    {
        try { return f(); }
        catch (Exception e) { return e.GetType().Name; }
    }

    static int CheckedFloatToInt(float v) => checked((int)v);
    static long CheckedFloatToLong(float v) => checked((long)v);

    static int? CheckedNeg(int? v) => checked(-v);
    static int? CheckedPostInc(int? v) => checked(v++);
    static int? CheckedPreDec(int? v) => checked(--v);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TupleMixedEq(int a, double b, int c) => (a, c) == (b, c);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TupleMixedNeq(int a, double b, int c) => (a, c) != (b, c);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TupleSignedUnsignedEq(int a, uint b, int c) => (a, c) == (b, c);

    static void Main()
    {
        // P0-4: checked float -> int / long at exact min/max boundaries
        Console.WriteLine($"f32->i32 min: {Try(() => CheckedFloatToInt(-2147483648.0f).ToString())}");
        Console.WriteLine($"f32->i32 max+1: {Try(() => CheckedFloatToInt(2147483648.0f).ToString())}");
        Console.WriteLine($"f32->i64 min: {Try(() => CheckedFloatToLong(-9223372036854775808.0f).ToString())}");
        Console.WriteLine($"f32->i64 max+1: {Try(() => CheckedFloatToLong(9223372036854775808.0f).ToString())}");
        Console.WriteLine($"f32->i32 nan: {Try(() => CheckedFloatToInt(float.NaN).ToString())}");

        // P0-8: mixed-type ValueTuple equality uses common comparison type
        Console.WriteLine($"tuple eq: {TupleMixedEq(1, 1.5, 2)} {TupleMixedNeq(1, 1.5, 2)} {TupleMixedEq(1, 1.0, 2)} {TupleSignedUnsignedEq(-1, uint.MaxValue, 2)}");

        // P0-9: checked lifted unary negation (null must not throw; int.MinValue must throw)
        int? nNull = null;
        int? nFive = 5;
        int? nMin = int.MinValue;
        Console.WriteLine($"neg: {CheckedNeg(nNull)?.ToString() ?? "null"} {CheckedNeg(nFive)} {Try(() => CheckedNeg(nMin).ToString()!)}");

        // P0-10: checked lifted ++ / --
        int? pNull = null;
        int? pMax = int.MaxValue;
        int? pMin = int.MinValue;
        Console.WriteLine($"inc/dec: {CheckedPostInc(pNull)?.ToString() ?? "null"} {CheckedPreDec(pNull)?.ToString() ?? "null"} {Try(() => CheckedPostInc(pMax).ToString()!)} {Try(() => CheckedPreDec(pMin).ToString()!)}");

        // P0-7: Comparer<T?>.Default must not call payload CompareTo when either side is null
        var nc = Comparer<GuardedCmp?>.Default;
        GuardedCmp? gNull = null;
        GuardedCmp? g1 = new GuardedCmp(1);
        GuardedCmp? g2 = new GuardedCmp(2);
        Console.WriteLine($"nullable cmp: {nc.Compare(gNull, gNull)} {nc.Compare(gNull, g1)} {nc.Compare(g1, gNull)} {nc.Compare(g1, g2)}");

        // P0-7: Comparer<ValueTuple<...>>.Default must short-circuit on non-zero element comparison
        CountingCmp.Calls = 0;
        var tc = Comparer<(CountingCmp, CountingCmp)>.Default;
        int r1 = tc.Compare((new CountingCmp(1), new CountingCmp(9)), (new CountingCmp(2), new CountingCmp(0)));
        int calls1 = CountingCmp.Calls;
        CountingCmp.Calls = 0;
        int r2 = tc.Compare((new CountingCmp(5), new CountingCmp(9)), (new CountingCmp(5), new CountingCmp(3)));
        int calls2 = CountingCmp.Calls;
        Console.WriteLine($"tuple cmp: {Math.Sign(r1)}/{calls1} {Math.Sign(r2)}/{calls2}");

        // P0-17: user type named VoidTaskResult in another namespace is still a typed Task<T>
        var fakeTask = new System.Threading.Tasks.TaskCompletionSource<FakeNs.VoidTaskResult>();
        fakeTask.SetResult(new FakeNs.VoidTaskResult { Code = 9 });
        Console.WriteLine($"fake void task: {fakeTask.Task.Result.Code}");
        Console.WriteLine($"fake task type: {fakeTask.Task.GetType() == typeof(System.Threading.Tasks.Task<FakeNs.VoidTaskResult>)}");
    }
}

readonly struct GuardedCmp : IComparable<GuardedCmp>
{
    public readonly int V;
    public GuardedCmp(int v) => V = v;
    public int CompareTo(GuardedCmp other)
    {
        if (V == 0 || other.V == 0) throw new InvalidOperationException("CompareTo called on default!");
        return V.CompareTo(other.V);
    }
}

readonly struct CountingCmp : IComparable<CountingCmp>
{
    public static int Calls;
    public readonly int V;
    public CountingCmp(int v) => V = v;
    public int CompareTo(CountingCmp other) { Calls++; return V.CompareTo(other.V); }
}

namespace FakeNs
{
    struct VoidTaskResult { public int Code; }
}
