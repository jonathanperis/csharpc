using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

class Animal { public virtual string Kind => "animal"; }
class Dog : Animal { public override string Kind => "dog"; }

struct Pair<T> : IEquatable<Pair<T>>
{
    public T First;
    public int Second;
    public Pair(T first, int second) { First = first; Second = second; }
    public bool Equals(Pair<T> other) => EqualityComparer<T>.Default.Equals(First, other.First) && Second == other.Second;
    public override bool Equals(object? obj) => obj is Pair<T> p && Equals(p);
    public override int GetHashCode() => HashCode.Combine(First, Second);
}

class SharedBox<T>
{
    private readonly T[] _items = new T[2];
    public int Count { get; private set; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Add(T item) => _items[Count++] = item;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool IsMatch(object o) => o is T;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public T Cast(object o) => (T)o;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool TryStoreCovariant(object value)
    {
        object[] arr = (object[])(object)_items;
        try { arr[0] = value; return true; }
        catch (ArrayTypeMismatchException) { return false; }
    }
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<T> EchoAsync<T>(T value)
    {
        await Task.Yield();
        return value;
    }

    static void Main()
    {
        Func<string> strFn = () => "hello";
        Func<Dog> dogFn = () => new Dog();
        Func<int> intFn = () => 42;
        Action<object> objAct = _ => { };
        Action<Animal> animalAct = _ => { };

        var boxObjFn = new SharedBox<Func<object>>();
        boxObjFn.Add(strFn);
        Console.WriteLine($"Func<object>: is(strFn)={boxObjFn.IsMatch(strFn)} is(dogFn)={boxObjFn.IsMatch(dogFn)} is(intFn)={boxObjFn.IsMatch(intFn)} is(obj)={boxObjFn.IsMatch("x")}");
        Console.WriteLine($"Func<object> cast={boxObjFn.Cast(strFn)()}");
        Console.WriteLine($"Func<object> store strFn={boxObjFn.TryStoreCovariant(strFn)} intFn={boxObjFn.TryStoreCovariant(intFn)}");

        var boxDogAct = new SharedBox<Action<Dog>>();
        boxDogAct.Add(objAct);
        Console.WriteLine($"Action<Dog>: is(objAct)={boxDogAct.IsMatch(objAct)} is(animalAct)={boxDogAct.IsMatch(animalAct)} is(strFn)={boxDogAct.IsMatch(strFn)}");

        var boxDel = new SharedBox<Delegate>();
        boxDel.Add(strFn);
        Console.WriteLine($"Delegate: is(strFn)={boxDel.IsMatch(strFn)} is(intFn)={boxDel.IsMatch(intFn)} is(42)={boxDel.IsMatch(42)}");

        var boxMulti = new SharedBox<MulticastDelegate>();
        Console.WriteLine($"MulticastDelegate: is(strFn)={boxMulti.IsMatch(strFn)} is(intFn)={boxMulti.IsMatch(intFn)} is(str)={boxMulti.IsMatch("s")}");

        // Covariant arrays of delegates
        object strFnArr = new Func<string>[] { strFn };
        Console.WriteLine($"arr: Func<object>[]={strFnArr is Func<object>[]} Delegate[]={strFnArr is Delegate[]} Func<int>[]={strFnArr is Func<int>[]}");

        // Shared List<Func<...>> and List<KeyValuePair<string, object>> / List<(string, int)> / List<Pair<string>>
        var fnList = new List<Func<object>> { strFn, dogFn };
        Console.WriteLine($"fnList: count={fnList.Count} first={fnList[0]()} second={((Animal)fnList[1]()).Kind}");

        var kvList = new List<KeyValuePair<string, object>> { new("a", "one"), new("b", "two") };
        Console.WriteLine($"kvList: hasA={kvList.Contains(new("a", "one"))} hasC={kvList.Contains(new("c", "three"))}");

        var tupList = new List<(string, int)> { ("x", 1), ("y", 2) };
        Console.WriteLine($"tupList: hasX={tupList.Contains(("x", 1))} hasZ={tupList.Contains(("x", 9))}");

        var pairList = new List<Pair<string>> { new("p", 7), new("q", 8) };
        Console.WriteLine($"pairList: hasP={pairList.Contains(new("p", 7))} hasBad={pairList.Contains(new("p", 9))}");

        // Shared generic async
        Console.WriteLine($"async: {EchoAsync("ok").GetAwaiter().GetResult()} {EchoAsync(strFn).GetAwaiter().GetResult()()}");
    }
}
