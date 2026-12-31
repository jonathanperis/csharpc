// C# 15 GA parity: union declarations, generic unions, [UnionAttribute] reflection (source & IL),
// closed class / closed record exhaustive switches with guards, and extension blocks with instance
// properties, static properties, generic methods, and operators (+, +=, *).
#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

public union Payload(int, string);
public record EmptyCase;
public record BoxCase<T>(T Value);
public union MaybeBox<T>(EmptyCase, BoxCase<T>);

public closed class Shape
{
    public sealed class Circle(int radius) : Shape
    {
        public int Radius { get; } = radius;
    }

    public sealed class Rect(int width, int height) : Shape
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
    }
}

#if NET11_0_OR_GREATER
public closed record Expr
#else
public abstract record Expr
#endif
{
    public sealed record Lit(int Value) : Expr;
    public sealed record Neg(Expr Inner) : Expr;
    public sealed record Add(Expr Left, Expr Right) : Expr;
}

public record Rec(int X);
public readonly struct RoS { public int X { get; init; } }

public struct Counter
{
    public int Value { get; set; }
    public Counter(int value) => Value = value;
}

public static class CounterExtensions
{
    extension(Counter c)
    {
        public int Doubled => c.Value * 2;
        public static int Step => 5;
        public T Project<T>(Func<int, T> f) => f(c.Value);
        public static Counter operator +(Counter a, int b) => new(a.Value + b);
        public static Counter operator *(Counter a, int factor) => new(a.Value * factor);
    }

    extension(ref Counter c)
    {
        public void operator +=(int delta) => c.Value += delta;
    }
}

static class Program
{
    static string DescribeUnion(Payload p) => p switch
    {
        int i => $"int:{i}",
        string s => $"str:{s}",
        null => "null",
    };

    static string DescribeMaybe<T>(MaybeBox<T> m) => m switch
    {
        EmptyCase => "empty",
        BoxCase<T> b => $"box:{b.Value}",
        null => "null",
    };

    static int Area(Shape s) => s switch
    {
        Shape.Circle c when c.Radius > 10 => c.Radius * c.Radius * 3,
        Shape.Circle c => c.Radius * c.Radius,
        Shape.Rect r => r.Width * r.Height,
    };

    static int Eval(Expr e) => e switch
    {
        Expr.Lit l => l.Value,
        Expr.Neg n => -Eval(n.Inner),
        Expr.Add a => Eval(a.Left) + Eval(a.Right),
    };

    static void Main()
    {
        Console.WriteLine(DescribeUnion(42));
        Console.WriteLine(DescribeUnion("hi"));
        Console.WriteLine(DescribeUnion(default));
        Console.WriteLine(DescribeMaybe<int>(new EmptyCase()));
        Console.WriteLine(DescribeMaybe<int>(new BoxCase<int>(7)));

        Console.WriteLine($"Payload.IsDefined={typeof(Payload).IsDefined(typeof(UnionAttribute), false)}");
        Console.WriteLine($"Payload.Attrs={typeof(Payload).GetCustomAttributes(typeof(UnionAttribute), false).Length}");
        Console.WriteLine($"MaybeBox.IsDefined={typeof(MaybeBox<int>).IsDefined(typeof(UnionAttribute), false)}");
        Console.WriteLine($"MaybeBox.Attrs={typeof(MaybeBox<int>).GetCustomAttributes(typeof(UnionAttribute), false).Length}");
        Console.WriteLine($"Shape.IsDefined={typeof(Shape).IsDefined(typeof(UnionAttribute), false)}");
        Console.WriteLine($"Rec.IsDefined={typeof(Rec).IsDefined(typeof(UnionAttribute), false)}");
        Console.WriteLine($"RoS.IsDefined={typeof(RoS).IsDefined(typeof(UnionAttribute), false)}");

        Console.WriteLine($"area={Area(new Shape.Circle(4))},{Area(new Shape.Circle(12))},{Area(new Shape.Rect(3, 5))}");
        Expr expr = new Expr.Add(new Expr.Lit(10), new Expr.Neg(new Expr.Lit(3)));
        Console.WriteLine($"eval={Eval(expr)}");

        var c = new Counter(3);
        Console.WriteLine($"doubled={c.Doubled} step={Counter.Step} proj={c.Project(v => v + 100)}");
        c = (c + 2) * 4;
        Console.WriteLine($"ops={c.Value}");
        c += 7;
        Console.WriteLine($"compound={c.Value}");
    }
}
