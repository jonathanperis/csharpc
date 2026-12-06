// Virtual calls through one instantiation of a generic base class reach the overrides of every class deriving from that
// instantiation, however the call is made: through the base, through a derived class's static type, through an intermediate
// generic class, from generic code, as a delegate to the virtual method, and through Linq's iterators, whose slots are only
// dispatched for some element types (#613).
using System;
using System.Collections.Generic;
using System.Linq;

abstract class Base<T>
{
    public abstract string Name();
    public virtual int Size() => 0;
    public virtual string Describe(T value) => "Base<" + typeof(T).Name + ">(" + value + ")";
}

class Leaf<T, U> : Base<U>
{
    public override string Name() => "Leaf<" + typeof(T).Name + "," + typeof(U).Name + ">";
    public override int Size() => typeof(T).Name.Length + typeof(U).Name.Length;
}

class Mid<T> : Base<T>
{
    public override string Name() => "Mid<" + typeof(T).Name + ">";
    public override string Describe(T value) => "Mid:" + base.Describe(value);
}

sealed class Tail<T> : Mid<T>
{
    public override int Size() => 100 + typeof(T).Name.Length;
}

class Plain : Base<long>
{
    public override string Name() => "Plain";
    public override string Describe(long value) => "Plain(" + (value * 2) + ")";
}

static class Program
{
    static string Through<T>(Base<T> b, T value) => b.Name() + " " + b.Size() + " " + b.Describe(value);

    static void Main()
    {
        // Only Base<int>.Name is called on Base<int>; Size only through Base<string>; Describe through Base<long> and generic code.
        Base<int> a = new Leaf<string, int>();
        Console.WriteLine(a.Name());
        Base<string> b = new Leaf<int, string>();
        Console.WriteLine(b.Size());
        Leaf<double, int> c = new Leaf<double, int>();
        Console.WriteLine(c.Name() + " " + c.Size());
        Base<long> d = new Plain();
        Console.WriteLine(d.Describe(21));
        Console.WriteLine(Through<char>(new Tail<char>(), 'x'));
        Console.WriteLine(Through<byte>(new Mid<byte>(), 7));
        Mid<short> e = new Tail<short>();
        Console.WriteLine(e.Size() + " " + e.Describe(3));

        // `dynamic` is object at run time: a call through Base<dynamic> runs an override deriving from Base<object>, and back.
        Base<dynamic> dyn = new Leaf<int, object>();
        Console.WriteLine(dyn.Name() + " " + dyn.Describe(5));
        Base<object> obj = new Tail<dynamic>();
        Console.WriteLine(obj.Size() + " " + obj.Name());
        // Tuple element names are not part of the type.
        Base<(int Id, string Tag)> named = new Mid<(int, string)>();
        Console.WriteLine(named.Describe((1, "t")));

        // Delegates to virtual methods (ldvirtftn) on two instantiations.
        Func<string> name = new Leaf<bool, decimal>().Name;
        Func<int> size = ((Base<float>)new Tail<float>()).Size;
        Console.WriteLine(name() + " " + size());

        // Linq's iterators: each result type reaches its iterators through a different member.
        var sources = new List<IEnumerable<object>>
        {
            new[] { 1, 2, 3 }.Select(x => (object)x),
            new List<string> { "a", "b" }.Select(x => (object)x),
            Enumerable.Range(0, 4).Select(x => (object)(x * 10)),
        };
        foreach (var s in sources)
        {
            Console.Write(s.Select(x => x.ToString()).Count());
            Console.Write(" " + s.Select(x => x.GetHashCode() != 0).ToArray().Length);
            Console.Write(" " + s.Select(x => new Uri("http://h/" + x)).First().AbsolutePath);
            Console.Write(" " + s.Select(x => new Version(1, x.ToString()!.Length)).Last());
            Console.Write(" " + s.Select(x => (x, 1)).ElementAt(1));
            Console.Write(" " + s.Select(x => new[] { x }).Skip(1).Count());
            Console.WriteLine(" " + s.Select(x => new KeyValuePair<object, int>(x, 0)).ToList().Count);
        }
    }
}
