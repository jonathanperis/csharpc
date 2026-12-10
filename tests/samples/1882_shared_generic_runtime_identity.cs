using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

// 1. Array-as-interface through canonical T (isinst, as, cast, constrained call).
var words = "hello, world".Split(", ");
Console.WriteLine($"arr.is={new Holder<string[]>(words).CountIfCollection()}");
Console.WriteLine($"list.is={new Holder<List<string>>(["a", "b", "c"]).CountIfCollection()}");
Console.WriteLine($"str.is={new Holder<string>("abc").CountIfCollection()}");
Console.WriteLine($"arr.as={(new Holder<string[]>(words).AsList()?.Count ?? -1)}");
Console.WriteLine($"arr.constrained={Ops.ConstrainedCount(words)}");
Console.WriteLine($"list.constrained={Ops.ConstrainedCount(new List<string> { "x", "y", "z", "w" })}");

// 2. typeof(T) flag queries & equality in shared code (markers, arrays, constructed generics).
Console.WriteLine(TypeQueries<string>.Describe());
Console.WriteLine(TypeQueries<Alpha>.Describe());
Console.WriteLine(TypeQueries<IMarked>.Describe());
Console.WriteLine(TypeQueries<string[]>.Describe());

// 3. Cast / unbox.any / isinst on reference T (class, interface, array, covariance, null, invalid cast).
var alpha = new Alpha("A1");
var beta = new Beta("B1");
Console.WriteLine($"cast.alpha={SharedCast<Alpha>.Cast(alpha)?.Name}");
Console.WriteLine($"cast.null={SharedCast<Alpha>.Cast(null) is null}");
Console.WriteLine($"cast.iface={SharedCast<IMarked>.Cast(alpha)?.Mark}");
Console.WriteLine($"cast.arr={SharedCast<string[]>.Cast(words)!.Length}");
Console.WriteLine($"cast.cov={SharedCast<object[]>.Cast(words)!.Length}");
Console.WriteLine($"as.ok={SharedCast<Alpha>.As(alpha)?.Name}");
Console.WriteLine($"as.no={SharedCast<Alpha>.As(beta) is null}");
try
{
    _ = SharedCast<Alpha>.Cast(beta);
    Console.WriteLine("cast.fail=none");
}
catch (InvalidCastException e)
{
    Console.WriteLine($"cast.fail={e.Message.Contains("Beta") && e.Message.Contains("Alpha") && !e.Message.Contains("__Canon")}");
}

// 4. Runtime type identity & Delegate.Method on shared generic methods (no __Canon leakage).
var probeA = new IdentityProbe<Alpha>(alpha);
var probeB = new IdentityProbe<Beta>(beta);
Func<string> delA = probeA.Describe;
Func<string> delB = probeB.Describe;
Console.WriteLine($"id.a={delA()} m={delA.Method.DeclaringType?.Name}.{delA.Method.Name} canon={(delA.Method.DeclaringType?.ToString() ?? "").Contains("__Canon")}");
Console.WriteLine($"id.b={delB()} m={delB.Method.DeclaringType?.Name}.{delB.Method.Name} canon={(delB.Method.DeclaringType?.ToString() ?? "").Contains("__Canon")}");

// 5. Stack trace from shared generic method must never expose __Canon.
try
{
    new Thrower<Alpha>().Boom(alpha);
}
catch (InvalidOperationException e)
{
    var trace = e.StackTrace ?? "";
    Console.WriteLine($"trace.msg={e.Message} hasCanon={trace.Contains("__Canon")}");
}

// 6. Static abstract interface members on reference type parameter.
Console.WriteLine($"static.a={Ops.ReadTag<TagA>()}");
Console.WriteLine($"static.b={Ops.ReadTag<TagB>()}");

// 7. Boxing of canonical value type in pattern matching (both reference and value-type pattern targets).
Console.WriteLine($"boxpat.alpha={Ops.CheckBoxedPattern(alpha)}");
Console.WriteLine($"boxpat.beta={Ops.CheckBoxedPattern(beta)}");
Console.WriteLine($"boxpat.vt={Ops.IsIntPattern((1, alpha))},{Ops.IsIntPattern(42)}");

// 8. Dynamic operation inside a generic method over reference T.
Console.WriteLine($"dyn={Ops.DynAdd("hi-", "there")}");

// 9. Variant delegates as T.
Func<string> fStr = () => "deleg-ok";
var dBox = new DelegateBox<Func<object>>(fStr);
Console.WriteLine($"del.cov={dBox.InvokeResult()}");
string seen = "";
Action<object> aObj = o => seen = $"act:{o}";
var aBox = new ActionBox<Action<string>>(aObj);
aBox.Run("v1");
Console.WriteLine($"del.contra={seen}");

// 10. Multi-interface shared dispatch on one receiver class + string and T[] receivers.
var dual = new DualProbe();
Console.WriteLine($"dual.a={Ops.DispatchProbe<Alpha>(dual, alpha)}");
Console.WriteLine($"dual.b={Ops.DispatchProbe<Beta>(dual, beta)}");
Console.WriteLine($"str.enum={Ops.CountEnumerable<char>("hello")}");
Console.WriteLine($"arr.list={Ops.FirstOfList<Alpha>([alpha, new Alpha("A2")]).Name}");

// 11. Jagged array of canonical value types copied to untyped System.Array (Roslyn SegmentedArray<Entry>.CopyTo pattern).
var seg = new SegmentedBox<MarkedStruct<Alpha>>([[new MarkedStruct<Alpha>(alpha), new MarkedStruct<Alpha>(new Alpha("A2"))]]);
Array untypedDst = new MarkedStruct<Alpha>[2];
seg.CopyTo(untypedDst, 0);
Console.WriteLine($"seg.copy={((MarkedStruct<Alpha>)untypedDst.GetValue(0)!).Mark},{((MarkedStruct<Alpha>)untypedDst.GetValue(1)!).Mark}");

// 12. Multi-dimensional array over generic T (Npgsql ArrayBasedArrayConverter<T, TElement>.CreateCollection pattern).
var md = new MdFactory<Alpha>().Make2D(2, 2, alpha);
Console.WriteLine($"md={md.Rank}:{md.GetLength(0)}x{md.GetLength(1)}:{md[1, 1].Name}");

// 13. Generic async method inside a generic class with value-type outer T and reference-type method U (System.Text.Json JsonTypeInfo<T>.DeserializeAsync pattern).
var asyncRes = new OuterAsync<int>(42).RunAsync<int, Alpha>(7, alpha).GetAwaiter().GetResult();
Console.WriteLine($"async.nested={asyncRes}");

static class Ops
{
    public static int ConstrainedCount<T>(T value) where T : ICollection => value.Count;

    public static string ReadTag<T>() where T : ITag => string.Concat(T.Tag, ":", T.Code().ToString());

    public static string CheckBoxedPattern<T>(T item) where T : class
    {
        var pair = new MarkedStruct<T>(item);
        return pair is IMarked m ? m.Mark : "no";
    }

    public static bool IsIntPattern<T>(T value) => value is int n && n > 0;

    public static T DynAdd<T>(T a, T b) => (T)((dynamic)a! + (dynamic)b!);

    public static string DispatchProbe<T>(IProbe<T> probe, T value) => probe.Probe(value);

    public static int CountEnumerable<T>(IEnumerable<T> items)
    {
        int n = 0;
        foreach (var _ in items) n++;
        return n;
    }

    public static T FirstOfList<T>(IList<T> list) => list[0];
}

interface IMarked { string Mark { get; } }
interface ITag { static abstract string Tag { get; } static abstract int Code(); }
interface IProbe<T> { string Probe(T value); }

sealed class Alpha(string name) : IMarked
{
    public string Name { get; } = name;
    public string Mark => $"M:{Name}";
}

sealed class Beta(string name) : IMarked
{
    public string Name { get; } = name;
    public string Mark => $"M:{Name}";
}

sealed class TagA : ITag
{
    public static string Tag => "TA";
    public static int Code() => 11;
}

sealed class TagB : ITag
{
    public static string Tag => "TB";
    public static int Code() => 22;
}

readonly struct MarkedStruct<T>(T item) : IMarked where T : class
{
    public string Mark => item is IMarked m ? $"S({m.Mark})" : $"S({typeof(T).Name})";
}

readonly struct Holder<T>(T actual)
{
    public int CountIfCollection() => actual is ICollection c ? c.Count : -1;
    public IList? AsList() => actual as IList;
}

static class TypeQueries<T>
{
    public static string Describe()
    {
        var t = typeof(T);
        return $"{t.Name}:val={t.IsValueType},enum={t.IsEnum},cls={t.IsClass},itf={t.IsInterface},arr={t.IsArray},arrT={typeof(T[]).IsArray},listG={typeof(List<T>).IsGenericType},isStr={t == typeof(string)}";
    }
}

static class SharedCast<T> where T : class
{
    public static T? Cast(object? o) => (T?)o;
    public static T? As(object? o) => o as T;
}

sealed class IdentityProbe<T>(T value) where T : IMarked
{
    public string Describe() => string.Concat(GetType().GetGenericArguments()[0].Name, ":", value.GetType().Name, ":", value.Mark);
}

sealed class Thrower<T> where T : IMarked
{
    public void Boom(T value) => throw new InvalidOperationException(string.Concat("boom:", value.Mark));
}

sealed class DelegateBox<T>(T value) where T : Delegate
{
    public object? InvokeResult() => value is Func<object> f ? f() : null;
}

sealed class ActionBox<T>(T value) where T : Delegate
{
    public void Run(string s)
    {
        if (value is Action<string> a) a(s);
    }
}

sealed class DualProbe : IProbe<Alpha>, IProbe<Beta>
{
    string IProbe<Alpha>.Probe(Alpha value) => $"dualA:{value.Name}";
    string IProbe<Beta>.Probe(Beta value) => $"dualB:{value.Name}";
}

sealed class SegmentedBox<T>(T[][] segments)
{
    public void CopyTo(Array destination, int index)
    {
        foreach (var s in segments)
        {
            Array.Copy(s, 0, destination, index, s.Length);
            index += s.Length;
        }
    }
}

sealed class MdFactory<T>
{
    public T[,] Make2D(int rows, int cols, T fill)
    {
        var arr = new T[rows, cols];
        arr[rows - 1, cols - 1] = fill;
        return arr;
    }
}

sealed class OuterAsync<T>(T seed)
{
    public async ValueTask<string> RunAsync<TState, TItem>(TState state, TItem item)
        where TState : struct
        where TItem : IMarked
    {
        await Task.Yield();
        return $"{seed}:{state}:{item.Mark}";
    }
}
