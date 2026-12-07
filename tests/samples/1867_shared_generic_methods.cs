#:property AllowUnsafeBlocks=true
// Generic methods, static methods of generic classes and generic virtual methods used with several reference types: with
// --shared-generics each is compiled once per canonical form and takes the exact instantiation's dictionary as a hidden argument.
// Covers exact type identity (arrays, casts, type tests, typeof, GetType), markers reordered/duplicated, array interfaces
// from shared generic methods, delegates to generic methods (Delegate.Method, equality), non-user delegate targets (stay
// exact), unsafe function pointers over T (stay exact in source and IL), partially shared methods, generic virtual dispatchers,
// static constructors on generic classes, coroutines, and Linq Select chains.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

class Animal { public string Name = ""; public override string ToString() => "Animal(" + Name + ")"; }
class Dog : Animal { }
class Plant { public override string ToString() => "Plant"; }

class Box<T>
{
    public T Value;
    public Box(T value) { Value = value; }
    public static Box<T> Of(T value) => new Box<T>(value);
    public Box<U> Map<U>(Func<T, U> f) => new Box<U>(f(Value));
    public U[] Repeat<U>(U item, int n) { var a = new U[n]; for (int i = 0; i < n; i++) a[i] = item; return a; }
    public Box<T> SelfMap() => Map<T>(Algorithms.Identity);
    public string Tag<U>(U u) => typeof(T).Name + ":" + u;
    public override string ToString() => "Box<" + typeof(T).Name + ">(" + Value + ")";
}

class TrackedBox<T>
{
    public static int Inits;
    public T Value;
    static TrackedBox() { Inits++; }
    public TrackedBox(T value) { Value = value; }
    public static TrackedBox<T> Of(T value) => new TrackedBox<T>(value);
    public override string ToString() => "Tracked<" + typeof(T).Name + ">#" + Inits + "(" + Value + ")";
}

class PrefixedDescriber<T>
{
    private readonly string _prefix;
    public PrefixedDescriber(string prefix) { _prefix = prefix; }
    public string Describe(T value) => _prefix + value;
}

abstract class Converter
{
    public abstract List<U> Many<U>(U item, int n) where U : class;
    public virtual U? As<U>(object o) where U : class => o as U;
}

sealed class ListConverter : Converter
{
    public override List<U> Many<U>(U item, int n) { var l = new List<U>(); for (int i = 0; i < n; i++) l.Add(item); return l; }
}

class CountingConverter : Converter
{
    public int Calls;
    public override List<U> Many<U>(U item, int n) { Calls++; return new List<U> { item }; }
    public override U? As<U>(object o) where U : class { Calls++; return base.As<U>(o); }
}

static class Algorithms
{
    public static T Last<T>(IList<T> list) => list[list.Count - 1];
    public static U[] MapArray<T, U>(T[] source, Func<T, U> f)
    {
        var result = new U[source.Length];
        for (int i = 0; i < source.Length; i++) result[i] = f(source[i]);
        return result;
    }
    public static int CountOf<T, U>(IEnumerable<T> items) { int n = 0; foreach (var x in items) if (x is U) n++; return n; }
    public static T Identity<T>(T x) => x;
    public static Func<T, T> IdentityOf<T>() => Identity;
    public static T[] Pair<T>(T a, T b) => MapArray(new[] { a, b }, Identity);
    public static object Wrap<T>(T x) => Box<T>.Of(x);
    public static string Second<A, B>(A a, B b) => typeof(A).Name + ":" + b;
    public static string Swap<T, U>(T a, U b) => Second<U, T>(b, a);
    public static int ArrayCount<T>(T[] arr, Func<IEnumerable<T>, int> f) => f(arr);
    public static Func<T, string> Describer<T>(string prefix) => new PrefixedDescriber<T>(prefix).Describe;
    public static Func<T, T, bool> RefEq<T>() where T : class => object.ReferenceEquals;
    public static Func<T, bool> ListContains<T>(List<T> list) => list.Contains;

    public static IEnumerable<T> Single<T>(T x) { yield return x; }
    public static async Task<T> WrapAsync<T>(T x)
    {
        await Task.Yield();
        return x;
    }
}

unsafe static class Program
{
    static T ApplyFnPtr<T>(T x)
    {
        delegate*<T, T> fp = &Algorithms.Identity<T>;
        return fp(x);
    }

    static void Main()
    {
        var dog = new Dog { Name = "rex" };
        var cat = new Animal { Name = "tom" };
        var plant = new Plant();

        Console.WriteLine(Algorithms.Last(new List<Animal> { cat, dog }));
        Console.WriteLine(Algorithms.Last(new[] { "a", "b", "c" }));
        Console.WriteLine(Algorithms.Last<object>(new object[] { plant, "x" }));

        var names = Algorithms.MapArray(new[] { cat, dog }, a => a.Name);
        var animals = Algorithms.MapArray(new[] { "x", "y" }, s => new Animal { Name = s });
        var objects = Algorithms.MapArray<string, object>(new[] { "p" }, s => s);
        Console.WriteLine(names.GetType().Name + " " + string.Join(",", names));
        Console.WriteLine(animals.GetType().Name + " " + string.Join(",", animals.Select(a => a.ToString())));
        Console.WriteLine(objects.GetType().Name + " " + objects[0]);
        // A string[] behind an object[]: storing anything else must still fail.
        object[] cov = Algorithms.MapArray<string, string>(new[] { "q" }, s => s);
        try { cov[0] = plant; Console.WriteLine("stored"); }
        catch (Exception e) { Console.WriteLine(e.GetType().Name); }

        var mixed = new object[] { dog, cat, plant, "s", dog };
        Console.WriteLine(Algorithms.CountOf<object, Animal>(mixed) + " " + Algorithms.CountOf<object, Dog>(mixed) + " "
            + Algorithms.CountOf<object, Plant>(mixed) + " " + Algorithms.CountOf<object, string>(mixed));

        Console.WriteLine(string.Join(",", Algorithms.Pair("l", "r")) + " " + Algorithms.Pair(cat, dog).GetType().Name);
        Console.WriteLine(Algorithms.Wrap("w").GetType() + " " + Algorithms.Wrap(dog).GetType() + " " + Algorithms.Wrap(plant));
        Console.WriteLine(Algorithms.Swap(dog, plant) + " " + Algorithms.Swap("hi", cat));

        // Array interface conversion from a shared generic method.
        Console.WriteLine(Algorithms.ArrayCount(new[] { dog, cat }, seq => seq.Count()) + " "
            + Algorithms.ArrayCount(new[] { plant, plant, plant }, seq => { int n = 0; foreach (var _ in seq) n++; return n; }));

        // Delegates to generic methods: distinct MethodInfo per instantiation, equal when bound to the same one.
        Func<string, string> ids = Algorithms.Identity;
        Func<Animal, Animal> ida = Algorithms.Identity;
        var made = Algorithms.IdentityOf<string>();
        Console.WriteLine(ids.Method.Name + " " + ids.Method.ReturnType.Name + "/" + ids.Method.GetParameters()[0].ParameterType.Name
            + " " + ida.Method.ReturnType.Name + " " + ids.Method.Equals(ida.Method) + " " + made("m")
            + " " + made.Equals(Algorithms.IdentityOf<string>()) + " " + ida(dog));
        Console.WriteLine(Algorithms.Describer<Animal>("animal ")(dog) + " / " + Algorithms.Describer<Plant>("plant ")(plant));

        // Non-user/library delegate targets stay exact and behave identically.
        var eqDog = Algorithms.RefEq<Animal>();
        var eqStr = Algorithms.RefEq<string>();
        Console.WriteLine(eqDog(dog, dog) + " " + eqDog(dog, cat) + " " + eqStr("a", "a"));
        var hasAnimal = Algorithms.ListContains(new List<Animal> { cat, dog });
        var hasPlant = Algorithms.ListContains(new List<Plant> { plant });
        Console.WriteLine(hasAnimal(dog) + " " + hasPlant(new Plant()));

        // Generic methods of generic classes (including partial sharing and uncanonicalizable method arguments).
        var box = new Box<Animal>(dog);
        Console.WriteLine(box.Map(a => a.Name) + " " + box.Map(a => a.Name.Length) + " " + box.Map<Animal>(a => new Dog { Name = a.Name + "!" }).Value);
        Console.WriteLine(box.SelfMap() + " " + new Box<int>(7).Map(n => "n" + n));
        Console.WriteLine(box.Tag(new KeyValuePair<string, int>("k", 9)));
        Console.WriteLine(box.Repeat("s", 2).GetType().Name + " " + box.Repeat(plant, 3).Length + " " + new Box<string>("z").Repeat(cat, 1)[0]);
        Console.WriteLine(Box<string>.Of("o") + " " + Box<Plant>.Of(plant));

        // Static constructors on generic classes stay per instantiation.
        Console.WriteLine(TrackedBox<string>.Of("s") + " " + TrackedBox<Plant>.Of(plant) + " " + TrackedBox<string>.Of("s2"));

        // Generic virtual methods through their dispatcher.
        var converters = new Converter[] { new ListConverter(), new CountingConverter() };
        foreach (var c in converters)
        {
            var dogs = c.Many(dog, 2);
            var strings = c.Many("s", 3);
            Console.WriteLine(c.GetType().Name + " " + dogs.GetType().Name + "<" + dogs.GetType().GetGenericArguments()[0].Name + "> "
                + dogs.Count + " " + strings.Count + " " + (c.As<Animal>(dog) is not null) + " " + (c.As<Plant>(dog) is null) + " " + c.As<string>("t"));
        }
        Console.WriteLine(((CountingConverter)converters[1]).Calls);

        // Unsafe function pointers to generic methods.
        delegate*<string, string> fpStr = &Algorithms.Identity<string>;
        delegate*<Animal, Animal> fpAni = &Algorithms.Identity<Animal>;
        Console.WriteLine(fpStr("fp") + " " + fpAni(dog) + " " + ApplyFnPtr("genfp") + " " + ApplyFnPtr(plant));

        // Generic coroutines (iterator and async) stay exact.
        Console.WriteLine(string.Join(",", Algorithms.Single(cat)) + " " + Algorithms.WrapAsync(dog).GetAwaiter().GetResult());

        // Linq's select iterators: a generic virtual Select over each source and result pair, and combined selectors.
        var sources = new List<IEnumerable<object>> { new[] { dog }.Select(x => (object)x), new[] { plant, plant }.Select(x => (object)x) };
        foreach (var s in sources)
            Console.WriteLine(s.Select(x => x.ToString()).Select(t => t!.Length).Sum() + " " + s.Select(x => new Box<object>(x)).Select(b => b.Value).Count()
                + " " + s.Select(x => new Animal { Name = x.GetType().Name }).Last());
    }
}
