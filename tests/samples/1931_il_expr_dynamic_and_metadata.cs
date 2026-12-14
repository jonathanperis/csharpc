// Regression tests for generic expression-tree default(T), dynamic readonly struct
// receivers and array equality checks, and checked generic unary negation (#872).
using System;
using System.Linq.Expressions;
using System.Numerics;

struct Pair
{
    public int A;
    public int B;
    public Pair(int a, int b) { A = a; B = b; }
    public override string ToString() => $"({A},{B})";
}

struct Counter
{
    public int Value;
    public Counter(int value) { Value = value; }
    public int Add(int delta) { Value += delta; return Value; }
}

struct OuterCounter
{
    public Counter Inner;
    public OuterCounter(Counter inner) { Inner = inner; }
}

class ReadonlyHolder
{
    public readonly Counter Direct;
    public readonly OuterCounter Nested;

    public ReadonlyHolder()
    {
        Direct = new Counter(1);
        Nested = new OuterCounter(new Counter(2));
        dynamic d = 4;
        Direct.Add(d);
        Nested.Inner.Add(d);
    }

    public void Touch()
    {
        dynamic d = 10;
        Direct.Add(d);
        Nested.Inner.Add(d);
    }
}

class Program
{
    static Expression<Func<T>> DefaultExpr<T>() => () => default(T)!;

    static void ShowDefault<T>(string label)
    {
        var expr = DefaultExpr<T>();
        var compiled = expr.Compile()();
        Console.WriteLine($"{label}: {expr.Body.NodeType} | {expr} | {(compiled is null ? "<null>" : compiled.ToString())}");
    }

    static void TouchIn(in Counter c)
    {
        dynamic d = 7;
        c.Add(d);
    }

    static T CheckedNeg<T>(T x) where T : INumber<T> => checked(-x);

    static void CheckEq(string label, Func<bool> op)
    {
        try { Console.WriteLine($"{label}: {op()}"); }
        catch (Exception ex) { Console.WriteLine($"{label}: {ex.GetType().Name}: {ex.Message}"); }
    }

    static void Main()
    {
        // Generic default(T) in expression trees (reference type, nullable, primitive, struct).
        ShowDefault<string>("string");
        ShowDefault<int>("int");
        ShowDefault<int?>("int?");
        ShowDefault<Pair>("Pair");
        ShowDefault<DateTime>("DateTime");

        // Dynamic calls on readonly struct fields, in parameters, ref readonly locals, and writable locals.
        var holder = new ReadonlyHolder();
        Console.WriteLine($"after ctor: {holder.Direct.Value} {holder.Nested.Inner.Value}");
        holder.Touch();
        Console.WriteLine($"after touch: {holder.Direct.Value} {holder.Nested.Inner.Value}");

        var c = new Counter(10);
        TouchIn(in c);
        Console.WriteLine($"after in: {c.Value}");
        ref readonly Counter ro = ref c;
        dynamic d = 5;
        ro.Add(d);
        Console.WriteLine($"after ref readonly: {c.Value}");
        c.Add(d);
        Console.WriteLine($"after writable: {c.Value}");

        // Dynamic equality with static array operands (SZ arrays and multi-dimensional arrays).
        CheckEq("str==int[]", () => { dynamic s = "x"; return s == new int[0]; });
        CheckEq("str==(int[])null", () => { dynamic s = "x"; int[]? a = null; return s == a; });
        CheckEq("int[]==str", () => { dynamic a = new int[0]; return a == "x"; });
        CheckEq("int[]==str[]", () => { dynamic a = new int[0]; return a == new string[0]; });
        CheckEq("obj==int[]", () => { dynamic o = new object(); return o == new int[0]; });
        CheckEq("obj[]==str[]", () => { dynamic o = new object[0]; return o == new string[0]; });
        CheckEq("str[]==obj[]", () => { dynamic s = new string[0]; return s == new object[0]; });
        CheckEq("str==int[,]", () => { dynamic s = "x"; return s == new int[1, 1]; });
        CheckEq("int[,]==int[]", () => { dynamic m = new int[1, 1]; return m == new int[1]; });
        CheckEq("obj==int[,]", () => { dynamic o = new object(); return o == new int[1, 1]; });

        // Checked generic unary negation on floating-point, decimal, and integer types.
        Console.WriteLine($"neg double: {CheckedNeg(2.5)}");
        Console.WriteLine($"neg float: {CheckedNeg(1.25f)}");
        Console.WriteLine($"neg decimal: {CheckedNeg(12.34m)}");
        Console.WriteLine($"neg int: {CheckedNeg(42)}");
        try { Console.WriteLine(CheckedNeg(int.MinValue)); }
        catch (OverflowException) { Console.WriteLine("neg int.MinValue: OverflowException"); }
    }
}
