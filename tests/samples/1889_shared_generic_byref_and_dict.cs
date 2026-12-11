using System;
using System.Collections.Generic;
using System.Reflection;

sealed class Box(string label) : IEquatable<Box>, IComparable<Box>
{
    public string Label { get; } = label;
    public bool Equals(Box? other) => other is not null && Label == other.Label;
    public override bool Equals(object? obj) => obj is Box b && Equals(b);
    public override int GetHashCode() => Label.GetHashCode();
    public int CompareTo(Box? other) => other is null ? 1 : string.CompareOrdinal(Label, other.Label);
    public override string ToString() => Label;
}

sealed class OtherBox(int id) : IEquatable<OtherBox>, IComparable<OtherBox>
{
    public int Id { get; } = id;
    public bool Equals(OtherBox? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is OtherBox b && Equals(b);
    public override int GetHashCode() => Id;
    public int CompareTo(OtherBox? other) => other is null ? 1 : Id.CompareTo(other.Id);
    public override string ToString() => $"#{Id}";
}

sealed class CaseInsensitiveBoxComparer : IEqualityComparer<Box>
{
    public bool Equals(Box? x, Box? y) => string.Equals(x?.Label, y?.Label, StringComparison.OrdinalIgnoreCase);
    public int GetHashCode(Box obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Label);
}

static class ByRefAndComparerOps<T>
{
    public static void Swap(ref T a, ref T b)
    {
        T tmp = a;
        a = b;
        b = tmp;
    }

    public static bool TryPick(T[] items, int index, out T value)
    {
        if ((uint)index < (uint)items.Length)
        {
            value = items[index];
            return true;
        }
        value = default!;
        return false;
    }

    public static bool SameAsIn(in T left, T right) => EqualityComparer<T>.Default.Equals(left, right);

    public static int CompareDefault(T left, T right) => Comparer<T>.Default.Compare(left, right);

    public static bool CastFuncTest(object obj) => obj is Func<T>;
}

static class MemberInfoOps<T> where T : MemberInfo
{
    public static bool TryDescribe(T member, out string name)
    {
        if (member.IsCollectible)
        {
            name = "collectible";
            return false;
        }
        name = member.Name;
        return true;
    }
}

class Holder<T>(T value)
{
    public T Value = value;
    public bool TryExchange(ref T other, out T previous)
    {
        previous = Value;
        Value = other;
        other = previous;
        return EqualityComparer<T>.Default.Equals(Value, previous);
    }
}

class Program
{
    static void Main()
    {
        // 1. By-ref (ref/out/in) over reference types and canonical structs.
        var a = new Box("alpha");
        var b = new Box("beta");
        ByRefAndComparerOps<Box>.Swap(ref a, ref b);
        Console.WriteLine($"swap-box:{a},{b}");

        var s1 = "one";
        var s2 = "two";
        ByRefAndComparerOps<string>.Swap(ref s1, ref s2);
        Console.WriteLine($"swap-str:{s1},{s2}");

        var kv1 = new KeyValuePair<string, Box>("k1", a);
        var kv2 = new KeyValuePair<string, Box>("k2", b);
        ByRefAndComparerOps<KeyValuePair<string, Box>>.Swap(ref kv1, ref kv2);
        Console.WriteLine($"swap-kv:{kv1.Key}={kv1.Value},{kv2.Key}={kv2.Value}");

        Console.WriteLine($"pick-ok:{ByRefAndComparerOps<Box>.TryPick([a, b], 1, out var picked)}:{picked}");
        Console.WriteLine($"pick-oob:{ByRefAndComparerOps<Box>.TryPick([a, b], 5, out var missing)}:{missing is null}");

        // 2. SharedHandle.DefaultComparer via EqualityComparer<T>.Default and Comparer<T>.Default.
        Console.WriteLine($"eq-box:{ByRefAndComparerOps<Box>.SameAsIn(new Box("x"), new Box("x"))},{ByRefAndComparerOps<Box>.SameAsIn(new Box("x"), new Box("y"))}");
        Console.WriteLine($"eq-other:{ByRefAndComparerOps<OtherBox>.SameAsIn(new OtherBox(7), new OtherBox(7))},{ByRefAndComparerOps<OtherBox>.SameAsIn(new OtherBox(7), new OtherBox(8))}");
        Console.WriteLine($"cmp-box:{Math.Sign(ByRefAndComparerOps<Box>.CompareDefault(new Box("a"), new Box("b")))},{Math.Sign(ByRefAndComparerOps<Box>.CompareDefault(new Box("b"), new Box("b")))}");
        Console.WriteLine($"cmp-other:{Math.Sign(ByRefAndComparerOps<OtherBox>.CompareDefault(new OtherBox(9), new OtherBox(3)))}");

        // 3. Dictionary<string, int>, Dictionary<string, Box>, Dictionary<Box, OtherBox> (shared bodies + string WrappedDefault fast path).
        var strInt = new Dictionary<string, int> { ["foo"] = 1, ["bar"] = 2 };
        strInt["foo"] = strInt["foo"] + 10;
        Console.WriteLine($"dict-si:{strInt.TryGetValue("foo", out var v1)}:{v1},{strInt.TryGetValue("baz", out _)},count={strInt.Count}");

        var strCi = new Dictionary<string, Box>(StringComparer.OrdinalIgnoreCase) { ["Key"] = new Box("v1") };
        Console.WriteLine($"dict-ci:{strCi.TryGetValue("key", out var ciVal)}:{ciVal}");

        var strBox = new Dictionary<string, Box> { ["a"] = new Box("A"), ["b"] = new Box("B") };
        Console.WriteLine($"dict-sb:{strBox.TryGetValue("b", out var sbVal)}:{sbVal},{strBox.Remove("a")},{strBox.Count}");

        var boxOther = new Dictionary<Box, OtherBox> { [new Box("k1")] = new OtherBox(42) };
        Console.WriteLine($"dict-bo:{boxOther.TryGetValue(new Box("k1"), out var boVal)}:{boVal}");

        var customBox = new Dictionary<Box, string>(new CaseInsensitiveBoxComparer()) { [new Box("Hello")] = "world" };
        Console.WriteLine($"dict-custom:{customBox.TryGetValue(new Box("hello"), out var cVal)}:{cVal}");

        // 4. HashSet<string> and HashSet<Box>.
        var hsStr = new HashSet<string> { "x", "y" };
        Console.WriteLine($"hs-str:{hsStr.Add("x")},{hsStr.Contains("y")},{hsStr.Count}");
        var hsBox = new HashSet<Box> { new Box("m"), new Box("n") };
        Console.WriteLine($"hs-box:{hsBox.Add(new Box("m"))},{hsBox.Contains(new Box("n"))},{hsBox.Count}");

        // 5. Non-variant delegate arguments in shared generics + variant delegate type test (Func<T>).
        int calls = 0;
        Action act1 = () => calls += 1;
        Action act2 = () => calls += 10;
        var actHolder = new Holder<Action>(act1);
        bool sameAct = actHolder.TryExchange(ref act2, out var prevAct);
        actHolder.Value();
        prevAct();
        Console.WriteLine($"del-act:same={sameAct},calls={calls}");

        Func<int, bool> f1 = x => x > 0;
        Func<int, bool> f2 = x => x < 0;
        var fnDict = new Dictionary<string, Func<int, bool>> { ["pos"] = f1, ["neg"] = f2 };
        Console.WriteLine($"del-fn:{fnDict["pos"](5)},{fnDict["neg"](5)}");

        Func<Box> boxFactory = () => new Box("made");
        Func<object> objFactory = boxFactory;
        Console.WriteLine($"variant-test:{ByRefAndComparerOps<Box>.CastFuncTest(boxFactory)},{ByRefAndComparerOps<object>.CastFuncTest(boxFactory)},{ByRefAndComparerOps<Box>.CastFuncTest(objFactory)}");

        // 6. MemberInfo/Type constraint in shared generic method with out parameter (CollectibleKeyConcurrentHashtable pattern).
        Console.WriteLine($"mi-type:{MemberInfoOps<Type>.TryDescribe(typeof(Box), out var tName)}:{tName}");
        Console.WriteLine($"mi-prop:{MemberInfoOps<PropertyInfo>.TryDescribe(typeof(Box).GetProperty("Label")!, out var pName)}:{pName}");
    }
}
