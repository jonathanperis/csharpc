// Generic classes over several reference types that invoke delegates over their type parameters (Linq's select iterators do):
// with --shared-generics the bodies are compiled once and the delegates are called through their target and function. Covers
// multicast delegates, covariance and contravariance, instance and static target delegates, null checks, exceptions thrown
// through the invocation, ref/out/in parameters and ref returns, generic class/interface parameters (List<T>, T[] -> IEnumerable<T>),
// partially-shared classes (reference + value type), generic struct parameters/returns that stay exact (KeyValuePair<T, int>,
// (T, int)), Delegate.Method / GetInvocationList, and Linq Select chains over unrelated classes.
using System;
using System.Collections.Generic;
using System.Linq;

class Animal { public string Name = ""; public override string ToString() => "Animal " + Name; }
class Plant { public int Height; public override string ToString() => "Plant " + Height; }
class Pebble { public int Mass; public override string ToString() => "Pebble " + Mass; }

struct Metric
{
    public int A;
    public long B;
    public override string ToString() => A + ":" + B;
}

delegate void RefAction<T>(ref T value);
delegate void OutAction<T>(out T value);
delegate string InFunc<T>(in T value);
delegate ref T RefFunc<T>(T[] items);

class Mapper<TIn, TOut>
{
    private readonly Func<TIn, TOut> _map;
    private readonly Action<TOut>? _observe;
    public Mapper(Func<TIn, TOut> map, Action<TOut>? observe = null) { _map = map; _observe = observe; }
    public TOut Map(TIn value)
    {
        var result = _map(value);
        _observe?.Invoke(result);
        return result;
    }
    public List<TOut> MapAll(IEnumerable<TIn> values)
    {
        var list = new List<TOut>();
        foreach (var v in values) list.Add(Map(v));
        return list;
    }
    public int CountWhere(IEnumerable<TIn> values, Func<TOut, bool> predicate, Func<TIn, int> weight)
    {
        int count = 0;
        foreach (var v in values) if (predicate(_map(v))) count += weight(v);
        return count;
    }
    public string MethodName() => _map.Method.Name;
    public int InvocationCount() => _map.GetInvocationList().Length;
}

class Holder<T>
{
    public Func<T>? Make;
    public T? RunOrDefault() => Make is null ? default : Make();
    public T RunStrict() => Make!();
}

class Sink<T>
{
    private readonly Action<T> _consume;
    public Sink(Action<T> consume) { _consume = consume; }
    public void Send(T value) => _consume(value);
}

class ByRefRunner<T>
{
    private readonly RefAction<T> _mutate;
    private readonly OutAction<T> _create;
    private readonly InFunc<T> _inspect;
    public ByRefRunner(RefAction<T> mutate, OutAction<T> create, InFunc<T> inspect)
    {
        _mutate = mutate;
        _create = create;
        _inspect = inspect;
    }
    public string Run(T initial, T[] array)
    {
        var local = initial;
        _mutate(ref local);
        _mutate(ref array[0]);
        _create(out var made);
        return _inspect(in local) + "|" + _inspect(in array[0]) + "|" + _inspect(in made);
    }
}

class RefReturnRunner<T>
{
    private readonly RefFunc<T> _pick;
    public RefReturnRunner(RefFunc<T> pick) { _pick = pick; }
    public T ReplaceAndRead(T[] array, T replacement)
    {
        var prev = _pick(array);
        _pick(array) = replacement;
        return prev;
    }
}

class PairProducer<T>
{
    private readonly Func<KeyValuePair<T, int>> _make;
    public PairProducer(Func<KeyValuePair<T, int>> make) { _make = make; }
    public string Run()
    {
        var kv = _make();
        return kv.Key + "=" + kv.Value;
    }
}

class TupleMapper<T>
{
    private readonly Func<T, (T Item, int Score)> _make;
    public TupleMapper(Func<T, (T, int)> make) { _make = make; }
    public string Run(T value)
    {
        var t = _make(value);
        return t.Item + "#" + t.Score;
    }
}

class ListReducer<T>
{
    private readonly Func<List<T>, T> _pick;
    public ListReducer(Func<List<T>, T> pick) { _pick = pick; }
    public T Run(List<T> items) => _pick(items);
}

class ArrayCounter<T>
{
    private readonly Func<IEnumerable<T>, int> _count;
    public ArrayCounter(Func<IEnumerable<T>, int> count) { _count = count; }
    public int Run(T[] items) => _count(items);
}

static class Program
{
    static string Describe<T>(T value) => "<" + value + ">";
    static string StaticAnimalName(Animal a) => "static:" + a.Name;
    static ref T PickSecond<T>(T[] items) => ref items[1];

    static void Main()
    {
        var animals = new[] { new Animal { Name = "cat" }, new Animal { Name = "dog" } };
        var plants = new[] { new Plant { Height = 3 }, new Plant { Height = 9 } };

        var log = new List<string>();
        var a2s = new Mapper<Animal, string>(a => a.Name.ToUpperInvariant(), s => log.Add("saw " + s));
        var p2a = new Mapper<Plant, Animal>(p => new Animal { Name = "plant" + p.Height });
        var o2o = new Mapper<object, object>(o => o.ToString()!);
        var s2s = new Mapper<string, string>(Describe);
        var a2sStatic = new Mapper<Animal, string>(StaticAnimalName);
        Console.WriteLine(string.Join(",", a2s.MapAll(animals)));
        Console.WriteLine(string.Join(",", p2a.MapAll(plants)));
        Console.WriteLine(string.Join(",", o2o.MapAll(new object[] { animals[0], plants[1], "text" })));
        Console.WriteLine(string.Join(",", s2s.MapAll(new[] { "a", "b" })));
        Console.WriteLine(string.Join(",", a2sStatic.MapAll(animals)) + " " + a2sStatic.MethodName() + "/" + a2sStatic.InvocationCount());
        Console.WriteLine(string.Join(";", log));
        Console.WriteLine(a2s.CountWhere(animals, s => s.StartsWith("C"), a => a.Name.Length));

        // Multicast: every handler runs, the last result is returned.
        Func<Animal, string> first = a => { log.Add("first " + a.Name); return "1"; };
        Func<Animal, string> second = a => { log.Add("second " + a.Name); return "2"; };
        log.Clear();
        var multi = new Mapper<Animal, string>(first + second);
        Console.WriteLine(multi.Map(animals[1]) + " " + multi.InvocationCount() + " " + string.Join(";", log));

        // Delegate to a shared method invoked through another shared class.
        Func<Animal, string> sharedTarget = a2sStatic.Map;
        var chained = new Mapper<Animal, string>(sharedTarget);
        Console.WriteLine(chained.Map(animals[0]) + " " + sharedTarget.Method.Name);

        // Covariance: a Func<string> stored as a Func<object>.
        Func<string> makeString = () => "made";
        var holder = new Holder<object> { Make = makeString };
        Console.WriteLine(holder.RunOrDefault());
        Console.WriteLine(new Holder<Plant> { Make = () => plants[0] }.RunOrDefault());
        Console.WriteLine(new Holder<Plant>().RunOrDefault() is null);
        try { new Holder<Animal>().RunStrict(); Console.WriteLine("missed nre"); }
        catch (NullReferenceException) { Console.WriteLine("nre"); }

        // Contravariance: an Action<object> stored as Action<string> and Action<Animal>.
        log.Clear();
        Action<object> recordObj = o => log.Add("obj:" + o);
        new Sink<string>(recordObj).Send("hi");
        new Sink<Animal>(recordObj).Send(animals[0]);
        Console.WriteLine(string.Join(";", log));

        // An exception thrown inside the delegate passes through the shared body.
        var failing = new Mapper<Plant, string>(p => p.Height > 5 ? throw new InvalidOperationException("too tall " + p.Height) : "ok");
        try { failing.MapAll(plants); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }

        // Partially shared generic classes (reference + value type: int, Metric).
        var sLen = new Mapper<string, int>(s => s.Length);
        var aLen = new Mapper<Animal, int>(a => a.Name.Length);
        var sMetric = new Mapper<string, Metric>(s => new Metric { A = s.Length, B = s.Length * 10L });
        var pMetric = new Mapper<Plant, Metric>(p => new Metric { A = p.Height, B = p.Height * 100L });
        Console.WriteLine(string.Join(",", sLen.MapAll(new[] { "one", "three" })) + " " + string.Join(",", aLen.MapAll(animals)));
        Console.WriteLine(string.Join(",", sMetric.MapAll(new[] { "ab" })) + " " + string.Join(",", pMetric.MapAll(plants)));

        // ref / out / in parameters on delegates over T (including array element ref).
        var aArr = new[] { new Animal { Name = "fox" }, new Animal { Name = "owl" } };
        var pArr = new[] { new Plant { Height = 2 }, new Plant { Height = 4 } };
        var aRef = new ByRefRunner<Animal>(
            (ref Animal x) => x = new Animal { Name = x.Name + "!" },
            (out Animal x) => x = new Animal { Name = "newA" },
            (in Animal x) => x.Name);
        var pRef = new ByRefRunner<Plant>(
            (ref Plant x) => x = new Plant { Height = x.Height * 2 },
            (out Plant x) => x = new Plant { Height = 99 },
            (in Plant x) => "h" + x.Height);
        Console.WriteLine(aRef.Run(animals[0], aArr) + " arr0=" + aArr[0].Name);
        Console.WriteLine(pRef.Run(plants[0], pArr) + " arr0=" + pArr[0].Height);
        // Covariant array passed to ref T parameter must throw ArrayTypeMismatchException.
        object[] covArr = new string[] { "a", "b" };
        var oRef = new ByRefRunner<object>(
            (ref object x) => x = "x",
            (out object x) => x = "y",
            (in object x) => x.ToString()!);
        try { oRef.Run("z", covArr); Console.WriteLine("missed atme"); }
        catch (ArrayTypeMismatchException) { Console.WriteLine("atme"); }

        // ref return delegate over T (stays exact).
        var refRetA = new RefReturnRunner<Animal>(PickSecond);
        var refRetP = new RefReturnRunner<Plant>(PickSecond);
        Console.WriteLine(refRetA.ReplaceAndRead(aArr, new Animal { Name = "hawk" }).Name + "->" + aArr[1].Name);
        Console.WriteLine(refRetP.ReplaceAndRead(pArr, new Plant { Height = 77 }).Height + "->" + pArr[1].Height);

        // Generic value types over T (KeyValuePair<T, int>, ValueTuple<T, int>) stay exact.
        var kvA = new PairProducer<Animal>(() => new KeyValuePair<Animal, int>(animals[0], 42));
        var kvP = new PairProducer<Plant>(() => new KeyValuePair<Plant, int>(plants[1], 7));
        Console.WriteLine(kvA.Run() + " " + kvP.Run());
        var tupA = new TupleMapper<Animal>(a => (a, a.Name.Length));
        var tupP = new TupleMapper<Plant>(p => (p, p.Height));
        Console.WriteLine(tupA.Run(animals[1]) + " " + tupP.Run(plants[0]));

        // Delegates over generic class/interface over T: List<T> and T[] -> IEnumerable<T>.
        var redA = new ListReducer<Animal>(list => list[^1]);
        var redP = new ListReducer<Plant>(list => list[0]);
        Console.WriteLine(redA.Run(new List<Animal>(animals)) + " " + redP.Run(new List<Plant>(plants)));
        var pebCounter = new ArrayCounter<Pebble>(seq => { int c = 0; foreach (var x in seq) c += x.Mass; return c; });
        var aniCounter = new ArrayCounter<Animal>(seq => { int c = 0; foreach (var x in seq) c += x.Name.Length; return c; });
        Console.WriteLine(pebCounter.Run(new[] { new Pebble { Mass = 4 }, new Pebble { Mass = 6 } }) + " " + aniCounter.Run(animals));

        // Linq's select iterators over unrelated classes (#613's shape).
        var hubs = new List<IEnumerable<object>> { animals.Select(x => (object)x), plants.Select(x => (object)x) };
        int total = 0;
        foreach (var hub in hubs)
        {
            total += hub.Select(x => new Animal { Name = x.ToString()! }).Count();
            total += hub.Select(x => new Plant { Height = x.ToString()!.Length }).Where(p => p.Height > 0).Sum(p => p.Height);
            Console.WriteLine(string.Join("|", hub.Select(x => x.ToString()).Select(s => s!.Length)));
            Console.WriteLine(hub.Select(x => new Plant()).ToArray().Length + " " + hub.Select(x => x.GetType().Name).Last()
                + " " + hub.Select(x => new Animal()).ElementAt(1).GetType().Name + " " + hub.Select(x => x).Skip(1).Count());
        }
        Console.WriteLine(total);
    }
}
