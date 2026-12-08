using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

sealed class Alpha(string name)
{
    public string Name { get; } = name;
    public override string ToString() => $"Alpha({Name})";
}

sealed class Beta(string name)
{
    public string Name { get; } = name;
    public override string ToString() => $"Beta({Name})";
}

sealed class Gamma(string name)
{
    public string Name { get; } = name;
    public override string ToString() => $"Gamma({Name})";
}

interface ITagged
{
    string Describe();
}

struct TagBox<T>(ulong id, T item) : ITagged
{
    public ulong Id = id;
    public T Item = item;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly string Describe() => string.Concat(Id.ToString(), ":", Item?.ToString() ?? "null");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly string TypeInfo() => string.Concat(typeof(T).Name, "|", typeof(KeyValuePair<ulong, T>).GenericTypeArguments[1].Name);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string StaticJoin(T value, int n) => string.Concat(typeof(T).Name, "=", value?.ToString() ?? "null", "#", n.ToString());
}

struct PlainPair<T>(int n, T item)
{
    public int N = n;
    public T Item = item;
}

class Outer<T>
{
    public enum Kind { Zero = 0, One = 1 }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static (string First, int Second, T Third) MakeNamedTuple(string s, int i, T t) => (s, i, t);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static (int, Alpha, int, int, int, int, int, Beta, T) MakeBigTuple(Alpha a, Beta b, T t) => (1, a, 2, 3, 4, 5, 6, b, t);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string NullableOps(T item, bool hasValue)
    {
        KeyValuePair<T, int>? nk = hasValue ? new KeyValuePair<T, int>(item, 7) : null;
        if (!nk.HasValue)
        {
            var def = nk.GetValueOrDefault();
            return string.Concat("null:", ReferenceEquals(def.Key, null).ToString(), ":", def.Value.ToString());
        }
        var v = nk.Value;
        return string.Concat("val:", v.Key?.ToString() ?? "null", ":", v.Value.ToString());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string RunSpanOps(T[] arr, T replacement, T extra)
    {
        Span<T> span = arr;
        var sliced = span.Slice(1);
        var before = sliced[0]?.ToString() ?? "null";
        sliced[0] = replacement;
        ReadOnlySpan<T> ro = span;
        var items = new List<string>();
        var roEnum = ro.GetEnumerator();
        while (roEnum.MoveNext())
            items.Add(roEnum.Current?.ToString() ?? "null");
        var copied = new T[arr.Length];
        ro.CopyTo(copied);
        Span<T> target = copied;
        target.Fill(extra);
        var arr2 = target.ToArray();
        target.Clear();
        Memory<T> mem1 = arr;
        Memory<T> mem2 = arr;
        ReadOnlyMemory<T> rom = mem1;
        return string.Join(",", items) + $"|before={before}|len={arr2.Length}|eq={mem1.Equals(mem2)}|rom={rom.Length}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TestCovariantSpan(T[] arr)
    {
        try
        {
            Span<T> s = new Span<T>(arr);
            Console.WriteLine($"covariant-span:ok:{s.Length}");
        }
        catch (ArrayTypeMismatchException)
        {
            Console.WriteLine("covariant-span:mismatch");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string EnumerateList(List<T> list)
    {
        var e = list.GetEnumerator();
        var acc = "";
        while (e.MoveNext())
        {
            var cur = e.Current?.ToString() ?? "null";
            acc = acc.Length == 0 ? cur : acc + ";" + cur;
        }
        e.Dispose();
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Func<T, int, string> BindStaticStructDelegate() => TagBox<T>.StaticJoin;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static KeyValuePair<ulong, T>[] MakeArray(T first, T second)
    {
        var arr = new KeyValuePair<ulong, T>[2];
        arr[0] = new KeyValuePair<ulong, T>(10UL, first);
        arr[1] = new KeyValuePair<ulong, T>(20UL, second);
        return arr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string CallScenarioE(T item) => BoxHelper.BoxGetType(new KeyValuePair<ulong, T>(99UL, item));
}

static class BoxHelper
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string BoxGetType<U>(U value)
    {
        object boxed = value!;
        var args = boxed.GetType().GenericTypeArguments;
        return args.Length == 2 ? args[1].Name : boxed.GetType().Name;
    }
}

struct Struct9<T1, T2, T3, T4, T5, T6, T7, T8, T9>(T1 a, T5 e, T9 i)
{
    public T1 A = a;
    public T5 E = e;
    public T9 I = i;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly string Summary() => $"{A}-{E}-{I}";
}

static class Program
{
    static void Main()
    {
        // 1. KeyValuePair<ulong, T>
var kvA = new KeyValuePair<ulong, Alpha>(11UL, new Alpha("a1"));
var kvB = new KeyValuePair<ulong, Beta>(22UL, new Beta("b1"));
var nestedKv = new KeyValuePair<KeyValuePair<ulong, Alpha>, Beta>(kvA, new Beta("b2"));
Console.WriteLine($"kvp:{kvA.Key}:{kvA.Value}|{kvB.Key}:{kvB.Value}|{kvA}|{kvB}|{nestedKv.Key.Value}:{nestedKv.Value}");

// 2. ValueTuple, named tuples, and 8+-tuple
var ntA = Outer<Alpha>.MakeNamedTuple("kA", 3, new Alpha("tA"));
var ntB = Outer<Beta>.MakeNamedTuple("kB", 4, new Beta("tB"));
Console.WriteLine($"tuple:{ntA.First},{ntA.Second},{ntA.Third}|{ntB.First},{ntB.Second},{ntB.Third}");
var big = Outer<Gamma>.MakeBigTuple(new Alpha("h1"), new Beta("h2"), new Gamma("h3"));
Console.WriteLine($"bigtuple:{big.Item1},{big.Item2},{big.Item8},{big.Item9}");

// 3. List<T>.Enumerator
var listA = new List<Alpha> { new("l1"), new("l2") };
var listB = new List<Beta> { new("l3"), new("l4") };
Console.WriteLine($"enum:{Outer<Alpha>.EnumerateList(listA)}|{Outer<Beta>.EnumerateList(listB)}");

// 4. Span/ReadOnlySpan/Memory/ReadOnlyMemory + ToString exact type
var arrA = new[] { new Alpha("s1"), new Alpha("s2") };
var arrB = new[] { new Beta("s3"), new Beta("s4") };
Console.WriteLine($"span:{Outer<Alpha>.RunSpanOps(arrA, new Alpha("repA"), new Alpha("exA"))}");
Console.WriteLine($"span:{Outer<Beta>.RunSpanOps(arrB, new Beta("repB"), new Beta("exB"))}");
Console.WriteLine($"spantostr:{new Span<Alpha>(arrA).ToString()}|{new Span<Beta>(arrB).ToString()}");
Outer<object>.TestCovariantSpan(new string[] { "hi" });
Outer<string>.TestCovariantSpan(["hi"]);

// 5. Nullable<KeyValuePair<T, int>>
Console.WriteLine($"nullable:{Outer<Alpha>.NullableOps(new Alpha("nA"), true)}|{Outer<Alpha>.NullableOps(new Alpha("nA"), false)}");
Console.WriteLine($"nullable:{Outer<Beta>.NullableOps(new Beta("nB"), true)}|{Outer<Beta>.NullableOps(new Beta("nB"), false)}");

// 6. IList<KeyValuePair<ulong, T>>.Select
IList<KeyValuePair<ulong, Alpha>> ilistA = new List<KeyValuePair<ulong, Alpha>> { kvA, new(12UL, new Alpha("a2")) };
IList<KeyValuePair<ulong, Beta>> ilistB = [kvB, new(23UL, new Beta("b3"))];
Console.WriteLine($"select:{string.Join(";", ilistA.Select(x => $"{x.Key}:{x.Value.Name}"))}|{string.Join(";", ilistB.Select(x => $"{x.Key}:{x.Value.Name}"))}");

// 7. Boxed generic struct interface dispatch + ValueType.Equals/GetHashCode/ToString
var tbA = new TagBox<Alpha>(101UL, new Alpha("boxA"));
var tbB = new TagBox<Beta>(202UL, new Beta("boxB"));
ITagged itA = tbA;
ITagged itB = tbB;
Console.WriteLine($"iface:{itA.Describe()}|{itB.Describe()}");
object ppA1 = new PlainPair<Alpha>(5, arrA[0]);
object ppA2 = new PlainPair<Alpha>(5, arrA[0]);
object ppB = new PlainPair<Beta>(5, arrB[0]);
Console.WriteLine($"vt:{ppA1}|{ppB}|eqSame={ppA1.Equals(ppA2)}|eqDiff={ppA1.Equals(ppB)}|hashEq={ppA1.GetHashCode() == ppA2.GetHashCode()}");

// 8. Generic struct arrays + GC write barriers
var gArrA = Outer<Alpha>.MakeArray(new Alpha("gcA1"), new Alpha("gcA2"));
var gArrB = Outer<Beta>.MakeArray(new Beta("gcB1"), new Beta("gcB2"));
gArrA[1] = new KeyValuePair<ulong, Alpha>(21UL, new Alpha("gcA3"));
for (int i = 0; i < 100; i++) _ = new Alpha($"tmp{i}");
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
Console.WriteLine($"gc:{gArrA[0].Value},{gArrA[1].Value}|{gArrB[0].Value},{gArrB[1].Value}");

// 9. Delegates to static & instance methods of generic structs
Func<string> instA1 = tbA.Describe;
Func<string> instA2 = tbA.Describe;
Func<string> instB = tbB.Describe;
var statA1 = Outer<Alpha>.BindStaticStructDelegate();
var statA2 = Outer<Alpha>.BindStaticStructDelegate();
var statB = Outer<Beta>.BindStaticStructDelegate();
Console.WriteLine($"del:{instA1()}|{instB()}|eqI={instA1 == instA2}|diffI={instA1.Equals(instB)}|mI={instA1.Method.Name}");
Console.WriteLine($"sdel:{statA1(arrA[0], 7)}|{statB(arrB[0], 8)}|eqS={statA1 == statA2}|diffS={statA1.Equals(statB)}|mS={statA1.Method.Name}");

// 10. typeof(T) and typeof(KeyValuePair<ulong, T>)
Console.WriteLine($"typeof:{tbA.TypeInfo()}|{tbB.TypeInfo()}");

// 11. Exact fallbacks: nested enum, delegate arg, MD array, >8 leaves, Scenario E
var eList = new List<Outer<Alpha>.Kind> { Outer<Alpha>.Kind.Zero, Outer<Alpha>.Kind.One };
var delKv = new KeyValuePair<Func<int, string>, Alpha>(static x => x.ToString(), new Alpha("d"));
var mdKv = new KeyValuePair<int[,], Alpha>(new int[2, 2], new Alpha("m"));
var s9 = new Struct9<Alpha, Alpha, Beta, Alpha, Beta, Alpha, Beta, Alpha, Beta>(new Alpha("1"), new Beta("5"), new Beta("9"));
var t9 = (new Alpha("x"), new Beta("y"), new Alpha("z"), new Beta("w"), new Alpha("u"), new Beta("v"), new Alpha("p"), new Beta("q"), new Alpha("r"));
Console.WriteLine($"exact:{eList[0]}:{eList[1]}|{delKv.Key(42)}:{delKv.Value}|{mdKv.Key.Length}:{mdKv.Value}|{s9.Summary()}|{t9.Item1},{t9.Item9}");
Console.WriteLine($"scenE:{Outer<Alpha>.CallScenarioE(new Alpha("eA"))}|{Outer<Beta>.CallScenarioE(new Beta("eB"))}");
    }
}
