using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

// Shared generics coverage for CoreIntrinsics, Task<T>/TaskCompletionSource<T>,
// non-generic virtual/abstract dispatch on generic classes, and canonical struct boxing.

// 1. List<T> IndexOf / Contains / Remove / IEnumerable<T>.GetEnumerator (shared AreEqual + canonical struct boxing).
var items = new List<Item> { new("a", 1), new("b", 2), new("c", 3) };
Console.WriteLine($"list.idx={items.IndexOf(new Item("b", 2))},{items.IndexOf(new Item("z", 9))}");
Console.WriteLine($"list.rem={items.Remove(new Item("b", 2))},{items.Count}");
var eqItems = new List<EqItem> { new("k1", 10), new("k2", 20) };
Console.WriteLine($"eq.idx={eqItems.IndexOf(new EqItem("k2", 999))},{eqItems.Contains(new EqItem("k1", 0))}");
var strs = new List<string> { "alpha", "beta", "gamma" };
Console.WriteLine($"str.idx={strs.IndexOf(new string("beta".ToCharArray()))},{strs.Remove(new string("alpha".ToCharArray()))},{strs.Count}");

IEnumerable<Item> enumItems = items;
var seen = new List<string>();
foreach (var it in enumItems) seen.Add(it.Name);
Console.WriteLine($"enum.items={string.Join(",", seen)}");
Console.WriteLine($"enum.type={!enumItems.GetEnumerator().GetType().ToString().Contains("__Canon")}");

// 2. Shared Task.FromResult<T>, TaskCompletionSource<T>, and ValueTask<T>.
Console.WriteLine($"task.a={RunTaskFlow(new Item("t1", 7))}");
Console.WriteLine($"task.b={RunTaskFlow(new EqItem("t2", 8))}");
Console.WriteLine($"task.str={RunTaskFlow("hello")}");
Console.WriteLine($"task.null={RunNullTaskFlow<Item>()},{RunNullTaskFlow<string>()}");

// 3. Shared non-generic virtual/abstract dispatch on a generic base class.
Console.WriteLine($"virt.a={DispatchBase(new DerivedBase<Item>(new Item("v1", 1)))}");
Console.WriteLine($"virt.b={DispatchBase(new DerivedBase<EqItem>(new EqItem("v2", 2)))}");

// 4. Boxing, unboxing, and type tests of canonical generic structs and Nullable thereof.
Console.WriteLine($"box.kvp={BoxUnboxKvp("k", new Item("val", 42))}");
Console.WriteLine($"box.kvp2={BoxUnboxKvp(new EqItem("ek", 1), "ev")}");
Console.WriteLine($"box.tuple={BoxUnboxTuple(new Item("ta", 5), new EqItem("tb", 6))}");
Console.WriteLine($"box.null={BoxUnboxNullableKvp(new Item("nk", 3), true)},{BoxUnboxNullableKvp(new Item("nk", 3), false)}");
Console.WriteLine($"pat.null={NullablePatternKvp(new Item("pk", 9))}");
Console.WriteLine($"box.iface={BoxedStructInterface(new Item("bi", 11))}");

// 5. Array.Copy and IList on arrays of reference types and canonical structs.
Console.WriteLine($"arr.copy={CopyArrayTest(new Item("x1", 1), new Item("x2", 2))}");
Console.WriteLine($"arr.kvp={CopyKvpArrayTest(new KeyValuePair<string, Item>("p1", new Item("v1", 1)), new KeyValuePair<string, Item>("p2", new Item("v2", 2)))}");

static string RunTaskFlow<T>(T value) where T : class
{
    Task<T> fromRes = Task.FromResult(value);
    var tcs = new TaskCompletionSource<T>();
    tcs.SetResult(value);
    ValueTask<T> vtDirect = new(value);
    ValueTask<T> vtTask = new(tcs.Task);
    var okType = !fromRes.GetType().ToString().Contains("__Canon")
        && !tcs.Task.GetType().ToString().Contains("__Canon")
        && fromRes.GetType() == tcs.Task.GetType();
    return $"{fromRes.Result}|{tcs.Task.GetAwaiter().GetResult()}|{vtDirect.Result}|{vtTask.Result}|{okType}";
}

static bool RunNullTaskFlow<T>() where T : class
{
    var a = Task.FromResult<T?>(null);
    var b = Task.FromResult<T?>(null);
    return ReferenceEquals(a, b) && a.Result is null && !a.GetType().ToString().Contains("__Canon");
}

static string DispatchBase<T>(AbstractBase<T> b) where T : class => b.Describe();

static string BoxUnboxKvp<K, V>(K k, V v) where K : class where V : class
{
    object boxed = new KeyValuePair<K, V>(k, v);
    bool isSame = boxed is KeyValuePair<K, V>;
    bool isWrong = boxed is KeyValuePair<int, int>;
    var unboxed = (KeyValuePair<K, V>)boxed;
    bool noCanon = !boxed.GetType().ToString().Contains("__Canon");
    return $"{isSame},{isWrong},{unboxed.Key}={unboxed.Value},{noCanon}";
}

static string BoxUnboxTuple<A, B>(A a, B b) where A : class where B : class
{
    object boxed = (a, b);
    bool isSame = boxed is ValueTuple<A, B>;
    var (ua, ub) = (ValueTuple<A, B>)boxed;
    return $"{isSame},{ua}+{ub},{!boxed.GetType().ToString().Contains("__Canon")}";
}

static string BoxUnboxNullableKvp<T>(T v, bool hasValue) where T : class
{
    KeyValuePair<string, T>? n = hasValue ? new KeyValuePair<string, T>("n", v) : null;
    object? boxed = n;
    if (boxed is null) return "null";
    var back = (KeyValuePair<string, T>?)boxed;
    return $"{back.HasValue}:{back!.Value.Key}={back.Value.Value}";
}

static (bool Matched, TOut? Value) PatternAs<TIn, TOut>(TIn input) =>
    input is TOut bound ? (true, bound) : (false, default);

static string NullablePatternKvp<T>(T v) where T : class
{
    var kvp = new KeyValuePair<string, T>("p", v);
    KeyValuePair<string, T>? opt = kvp;
    KeyValuePair<string, T>? empty = null;
    var (a, boundOpt) = PatternAs<KeyValuePair<string, T>, KeyValuePair<string, T>?>(kvp);
    bool aOk = a && boundOpt.HasValue && boundOpt.Value.Key == "p" && ReferenceEquals(boundOpt.Value.Value, v);
    bool b = opt is KeyValuePair<string, T> boundVal && boundVal.Key == "p" && ReferenceEquals(boundVal.Value, v);
    bool c = empty is KeyValuePair<string, T>;
    object boxed = kvp;
    bool d = boxed is KeyValuePair<string, T>?;
    return $"{aOk},{b},{c},{d}";
}

static string BoxedStructInterface<T>(T v) where T : class
{
    var s = new BoxedEnumStruct<T>(v);
    return ((IEnumerator)s).Current?.ToString() ?? "null";
}

static string CopyArrayTest<T>(T a, T b) where T : class
{
    T[] src = [a, b];
    Array dst = new T[2];
    Array.Copy(src, dst, 2);
    IList list = dst;
    return $"{list.Count}:{list[0]},{list[1]}";
}

static string CopyKvpArrayTest<K, V>(KeyValuePair<K, V> a, KeyValuePair<K, V> b) where K : class where V : class
{
    var src = new[] { a, b };
    Array dst = new KeyValuePair<K, V>[2];
    Array.Copy(src, dst, 2);
    var typed = (KeyValuePair<K, V>[])dst;
    return $"{typed[0].Key}:{typed[0].Value},{typed[1].Key}:{typed[1].Value}";
}

sealed class Item(string name, int id)
{
    public string Name { get; } = name;
    public int Id { get; } = id;
    public override bool Equals(object? obj) => obj is Item other && Name == other.Name && Id == other.Id;
    public override int GetHashCode() => HashCode.Combine(Name, Id);
    public override string ToString() => $"{Name}#{Id}";
}

// Implements IEquatable<EqItem> with different semantics from Equals(object) to verify IEquatable<T> dispatch.
sealed class EqItem(string key, int tag) : IEquatable<EqItem>
{
    public string Key { get; } = key;
    public int Tag { get; } = tag;
    public bool Equals(EqItem? other) => other is not null && Key == other.Key;
    public override bool Equals(object? obj) => false;
    public override int GetHashCode() => Key.GetHashCode();
    public override string ToString() => $"{Key}@{Tag}";
}

abstract class AbstractBase<T> where T : class
{
    public abstract string Describe();
}

sealed class DerivedBase<T>(T value) : AbstractBase<T> where T : class
{
    public override string Describe() => $"derived:{value}";
}

struct BoxedEnumStruct<T>(T value) : IEnumerator where T : class
{
    public object? Current => value;
    public bool MoveNext() => false;
    public void Reset() { }
}
