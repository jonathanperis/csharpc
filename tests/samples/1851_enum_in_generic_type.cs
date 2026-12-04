// An enum nested in a generic type is one type per instantiation: identity, boxing, is/as/casts/unboxing, patterns, generic code
// over it, arrays and their covariance, collections, formatting and parsing, reflection.
using System;
using System.Collections.Generic;
using System.Linq;

class Outer<T>
{
    public enum Kind : short { A, B = 5 }
    public static object Box(Kind k) => k;
    public static bool Is(object o) => o is Kind;
    public static Kind Unbox(object o) => (Kind)o;
    public static Kind? As(object o) => o as Kind?;
    public static string Switch(object o) => o switch { Kind.A => "A", Kind.B => "B", Kind k => "other " + k, _ => "no" };
    public static Type TypeOf() => typeof(Kind);
    public static Kind[] Array() => [Kind.A, Kind.B];
    public class Deep<V> { [Flags] public enum F : byte { None, X = 1, Y = 2 } }
}
struct Holder<T> { public enum Mode { Off, On } public Mode Value; }

class Program
{
    static string Name<T>(T value) where T : struct, Enum => typeof(T) + " " + value + " " + Enum.IsDefined(value) + " " + Enum.GetValues<T>().Length;
    static bool Same<A, B>() => typeof(A) == typeof(B);
    static bool IsA<T>(object o) => o is T;
    static void Try(string name, Func<object?> f)
    {
        try { Console.WriteLine(name + ": " + (f() ?? "null")); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name); }
    }

    static void Main()
    {
        Console.WriteLine((typeof(Outer<int>.Kind) == typeof(Outer<string>.Kind)) + " " + Same<Outer<int>.Kind, Outer<long>.Kind>() + " "
            + Same<Outer<int>.Kind, Outer<int>.Kind>() + " " + (Outer<int>.TypeOf() == typeof(Outer<int>.Kind)) + " " + (Outer<string>.TypeOf() == Outer<object>.TypeOf())
            + " " + (typeof(Outer<(int a, int b)>.Kind) == typeof(Outer<(int x, int y)>.Kind)) + " " + (typeof(Outer<int>.Kind) == typeof(Outer<>.Kind)));
        object i = Outer<int>.Box(Outer<int>.Kind.B), s = Outer<string>.Box(Outer<string>.Kind.B);
        Console.WriteLine(i.GetType() + " " + s.GetType() + " " + (i.GetType() == s.GetType()) + " " + i.Equals(s) + " " + s.Equals(Outer<string>.Kind.B) + " " + (i.GetHashCode() == s.GetHashCode()));
        Console.WriteLine(Outer<int>.Is(i) + " " + Outer<int>.Is(s) + " " + Outer<string>.Is(i) + " " + Outer<string>.Is(s) + " " + Outer<object>.Is(s));
        Console.WriteLine((i is Outer<int>.Kind) + " " + (i is Outer<string>.Kind) + " " + (i is Outer<int>.Kind.B) + " " + (i is Outer<string>.Kind.B) + " " + IsA<Outer<int>.Kind>(i) + " " + IsA<Outer<byte>.Kind>(i) + " " + (i is Enum) + " " + (i is short));
        Console.WriteLine(Outer<int>.Switch(i) + " " + Outer<string>.Switch(i) + " " + Outer<string>.Switch(s) + " " + Outer<int>.Switch(Outer<int>.Box((Outer<int>.Kind)9)));
        Try("unbox", () => Outer<int>.Unbox(i));
        Try("unbox other", () => Outer<string>.Unbox(i));
        Try("unbox other value argument", () => Outer<long>.Unbox(i));
        Try("unbox underlying", () => (short)i);
        Try("unbox to enum of underlying", () => Outer<string>.Unbox((short)5));
        Try("as", () => Outer<int>.As(i));
        Try("as other", () => Outer<string>.As(i));
        Try("compare", () => ((IComparable)i).CompareTo(Outer<int>.Kind.A));
        Try("compare other", () => ((IComparable)i).CompareTo(s));
        Try("has flag other", () => ((Enum)i).HasFlag((Enum)s));
        Console.WriteLine(Name(Outer<int>.Kind.B) + " " + Name(Outer<string>.Kind.A) + " " + Name((Outer<long>.Kind)7) + " " + Name(Outer<int>.Deep<string>.F.Y | Outer<int>.Deep<string>.F.X) + " " + Name(Holder<int>.Mode.On));
        object a = Outer<int>.Array();
        Console.WriteLine(a.GetType() + " " + (a is Outer<int>.Kind[]) + " " + (a is Outer<string>.Kind[]) + " " + (a is short[]) + " " + (a is IList<Outer<int>.Kind>) + " " + (a is IEnumerable<Outer<string>.Kind>));
        Try("array cast", () => ((Outer<int>.Kind[])a).Length);
        Console.WriteLine(new Dictionary<Outer<int>.Kind, string> { [Outer<int>.Kind.B] = "b" }[(Outer<int>.Kind)5] + " " + new HashSet<object> { i, s, i }.Count + " "
            + new List<Outer<string>.Kind> { Outer<string>.Kind.B }.Contains(Outer<string>.Kind.B) + " " + EqualityComparer<Outer<int>.Kind>.Default.Equals(Outer<int>.Kind.A, Outer<int>.Kind.B)
            + " " + Comparer<Outer<int>.Kind>.Default.Compare(Outer<int>.Kind.A, Outer<int>.Kind.B));
        Console.WriteLine($"{Outer<int>.Kind.B} {Outer<int>.Kind.B:D} {Outer<int>.Kind.B:X} {i} {s:D} " + string.Format("{0:G}", i) + " " + string.Join("|", Outer<string>.Array()));
        Console.WriteLine(Enum.Parse<Outer<byte>.Kind>("B") + " " + Enum.Parse(typeof(Outer<string>.Kind), "b", true).GetType() + " " + Enum.TryParse<Outer<int>.Deep<string>.F>("X, Y", out var f) + f
            + " " + Enum.GetName(typeof(Outer<int>.Kind), (short)5) + " " + Enum.ToObject(typeof(Outer<string>.Kind), 5).GetType() + " " + string.Join(",", Enum.GetNames(typeof(Outer<int>.Kind))));
        var t = typeof(Outer<int>.Deep<string>.F);
        Console.WriteLine(t + " " + t.Name + " " + string.Join(",", t.GetGenericArguments().Select(x => x.Name)) + " " + t.IsGenericType + " " + t.IsConstructedGenericType + " " + t.GetGenericTypeDefinition()
            + " " + (t.GetGenericTypeDefinition() == typeof(Outer<>.Deep<>.F)) + " " + typeof(Outer<>.Kind).IsGenericTypeDefinition + " " + t.DeclaringType + " " + t.IsEnum + " " + t.BaseType + " " + t.GetEnumUnderlyingType() + " " + Type.GetTypeCode(t));
        Console.WriteLine(default(Holder<string>).Value + " " + new Holder<int> { Value = Holder<int>.Mode.On }.Value + " " + default(Holder<int>).Equals(new Holder<int>()));
    }
}
