// ADR 0026 Step 3c: shared generic static fields and generic class initializers.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

sealed class Alpha(string id) { public override string ToString() => $"Alpha({id})"; }
sealed class Beta(string id) { public override string ToString() => $"Beta({id})"; }
sealed class Gamma { }
sealed class Delta { }
sealed class Epsilon { }
sealed class Zeta { }

static class Log
{
    public static readonly List<string> Events = new();
    public static void Add(string msg) => Events.Add(msg);
}

class BeforeInit<T>
{
    public static int Value = InitValue();
    private static int InitValue()
    {
        Log.Add($"bfi:{typeof(T).Name}");
        return typeof(T) == typeof(string) ? 101 : 202;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string NoTrigger(string tag) => string.Concat("bfi-notrigger:", tag);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string TouchInstance(string tag) => string.Concat("bfi-inst:", tag);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int GetValue() => Value;
}

class BeforeInitInstance<T>
{
    public static string Marker = InitMarker();
    private static string InitMarker()
    {
        Log.Add($"bfi-inst-init:{typeof(T).Name}");
        return $"M<{typeof(T).Name}>";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string Read() => Marker;
}

class Precise<T>
{
    public static string Tag;
    public static int Hits;

    static Precise()
    {
        Log.Add($"precise-cctor:{typeof(T).Name}");
        Tag = $"P<{typeof(T).Name}>";
        Hits = 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public Precise()
    {
        Log.Add(string.Concat("precise-ctor:", Tag));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Ping()
    {
        Hits++;
        return string.Concat(Tag, ":", Hits.ToString());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string InstanceRead() => string.Concat(Tag, ":", Hits.ToString());
}

class DerivedPrecise : Precise<Delta>
{
    static DerivedPrecise()
    {
        Log.Add("derived-nongeneric-cctor");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public DerivedPrecise() : base()
    {
        Log.Add("derived-nongeneric-ctor");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string StaticPing() => "derived-nongeneric-ping";
}

class DerivedPrecise<U> : Precise<U>
{
    public static string DerivedTag;

    static DerivedPrecise()
    {
        Log.Add($"derived-cctor:{typeof(U).Name}");
        DerivedTag = $"DP<{typeof(U).Name}>";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public DerivedPrecise() : base()
    {
        Log.Add(string.Concat("derived-ctor:", DerivedTag));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string StaticPing() => DerivedTag;
}

class Store<T>
{
    public static T? Item;
    public static T[]? Items;
    public static int Count;
    public static KeyValuePair<int, T> Pair;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SetAll(T first, T second, int count)
    {
        Item = first;
        Items = new T[] { first, second };
        Count = count;
        Pair = new KeyValuePair<int, T>(count, second);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Describe() =>
        string.Concat(
            string.Concat(Item?.ToString() ?? "null", "|len=", (Items?.Length ?? -1).ToString(), "|cnt="),
            string.Concat(Count.ToString(), "|kvp=", Pair.Key.ToString(), ":"),
            Pair.Value?.ToString() ?? "null");
}

class RefStore<T> where T : class?
{
    public static T? RefField;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Swap(T next, T expected, T replacement)
    {
        var prev1 = Interlocked.Exchange(ref RefField, next);
        var prev2 = Interlocked.CompareExchange(ref RefField, replacement, expected);
        return string.Concat(prev1?.ToString() ?? "null", "->", prev2?.ToString() ?? "null", string.Concat("->", RefField?.ToString() ?? "null"));
    }
}

struct StructWithCctor<T>
{
    public static string Tag;
    public static int Count;
    private readonly int _id;

    static StructWithCctor()
    {
        Log.Add($"struct-cctor:{typeof(T).Name}");
        Tag = $"S<{typeof(T).Name}>";
        Count = 10;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public StructWithCctor(int id)
    {
        _id = id;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly string InstancePing()
    {
        Count++;
        return string.Concat(Tag, ":", _id.ToString(), string.Concat(":", Count.ToString()));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string StaticPing()
    {
        Count += 2;
        return string.Concat(Tag, ":", Count.ToString());
    }
}

class BrokenInit<T>
{
    public static int Value;

    static BrokenInit()
    {
        Log.Add($"broken-cctor:{typeof(T).Name}");
        if (typeof(T) == typeof(string))
            throw new InvalidOperationException("boom-str");
        Value = 77;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Read() => string.Concat("broken-ok:", Value.ToString());
}

class ReentrantA<T>
{
    public static int X;
    static ReentrantA()
    {
        Log.Add($"re-a:{typeof(T).Name}:y={ReentrantB<T>.Y}");
        X = ReentrantB<T>.Y + 1;
    }
}

class ReentrantB<T>
{
    public static int Y;
    static ReentrantB()
    {
        Log.Add($"re-b:{typeof(T).Name}:x={ReentrantA<T>.X}");
        Y = ReentrantA<T>.X + 10;
    }
}

class TlsHolder<T> where T : class?
{
    [ThreadStatic] public static T? Slot;
    [ThreadStatic] public static int Seq;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Record(T value, int seq)
    {
        var before = $"{Slot?.ToString() ?? "null"}/{Seq}";
        Slot = value;
        Seq = seq;
        return $"{before}->{Slot?.ToString() ?? "null"}/{Seq}";
    }
}

class ManualInit<T>
{
    public static bool Ready;
    static ManualInit()
    {
        Log.Add($"manual-cctor:{typeof(T).Name}");
        Ready = true;
    }
}

struct BeforeInitStruct<T>
{
    public static int Val = Init();
    private static int Init()
    {
        Log.Add($"bfi-struct:{typeof(T).Name}");
        return 55;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly string NoTrigger(string tag) => string.Concat("bfi-st-nt:", tag);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ReadVal() => Val;
}

class PropHolder<T>
{
    public static int Prop { get; set; } = InitProp();
    private static int InitProp()
    {
        Log.Add($"prop-init:{typeof(T).Name}");
        return 33;
    }
}

static class GenericCaller
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string AccessStore<T>(T first, T second, int delta)
    {
        Store<T>.SetAll(first, second, 10);
        Store<T>.Count += delta;
        ref int r = ref Store<T>.Count;
        r += 3;
        return Store<T>.Describe();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string RunManual<T>()
    {
        RuntimeHelpers.RunClassConstructor(typeof(ManualInit<T>).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(ManualInit<T>).TypeHandle);
        return $"manual:{typeof(T).Name}:{ManualInit<T>.Ready}";
    }
}

static class Program
{
    static void Main()
    {
        // 1. beforefieldinit generic class: methods/ctors don't trigger; static field access does once per instantiation.
        var bfiStr = new BeforeInit<string>();
        var bfiObj = new BeforeInit<object>();
        Console.WriteLine($"{BeforeInit<string>.NoTrigger("String")}|{bfiStr.TouchInstance("String")}|{BeforeInit<object>.NoTrigger("Object")}|{bfiObj.TouchInstance("Object")}|events={Log.Events.Count}");
        Console.WriteLine($"bfi-vals:{BeforeInit<string>.GetValue()},{BeforeInit<string>.GetValue()},{BeforeInit<object>.GetValue()}");

        var bfiInst = new BeforeInitInstance<Alpha>();
        Console.WriteLine($"bfi-inst-before={Log.Events.Count}");
        Console.WriteLine($"bfi-inst-read={bfiInst.Read()}|{bfiInst.Read()}");

        // 2. Precise cctor: static method, ctor, field, int vs ref, derived non-generic & derived generic.
        Console.WriteLine($"p-alpha:{Precise<Alpha>.Ping()}|{new Precise<Alpha>().InstanceRead()}");
        Console.WriteLine($"p-beta:{new Precise<Beta>().InstanceRead()}");
        Console.WriteLine($"p-gamma:{Precise<Gamma>.Tag}");
        Console.WriteLine($"p-int:{Precise<int>.Ping()}|p-str:{Precise<string>.Ping()}|p-obj:{Precise<object>.Ping()}");

        Console.WriteLine($"d-ng:{DerivedPrecise.StaticPing()}");
        Console.WriteLine($"d-ng-new:{new DerivedPrecise().InstanceRead()}");
        Console.WriteLine($"d-eps:{new DerivedPrecise<Epsilon>().InstanceRead()}");
        Console.WriteLine($"d-zeta:{DerivedPrecise<Zeta>.StaticPing()}");
        Console.WriteLine($"d-zeta-new:{new DerivedPrecise<Zeta>().InstanceRead()}");

        // 3. Static fields of types T, T[], int, KeyValuePair<int, T>, ref/compound, Interlocked.
        Console.WriteLine($"store-str:{GenericCaller.AccessStore<string>("s1", "s2", 5)}");
        Console.WriteLine($"store-obj:{GenericCaller.AccessStore<object>("o1", 99, 7)}");
        Console.WriteLine($"store-alpha:{GenericCaller.AccessStore(new Alpha("a1"), new Alpha("a2"), 2)}");
        Console.WriteLine($"store-beta:{GenericCaller.AccessStore(new Beta("b1"), new Beta("b2"), 4)}");
        Console.WriteLine($"store-int:{GenericCaller.AccessStore(11, 22, 6)}");
        Console.WriteLine($"store-kvstr:{GenericCaller.AccessStore(new KeyValuePair<int, string>(1, "k1"), new KeyValuePair<int, string>(2, "k2"), 1)}");
        Console.WriteLine($"store-kvobj:{GenericCaller.AccessStore(new KeyValuePair<int, object>(3, "k3"), new KeyValuePair<int, object>(4, 44), 2)}");
        Console.WriteLine($"store-str-again:{Store<string>.Describe()}");

        Console.WriteLine($"ref-alpha1:{RefStore<Alpha>.Swap(new Alpha("r1"), new Alpha("missing"), new Alpha("never"))}");
        Console.WriteLine($"ref-alpha2:{RefStore<Alpha>.Swap(new Alpha("r2"), RefStore<Alpha>.RefField!, new Alpha("r3"))}");
        Console.WriteLine($"ref-beta:{RefStore<Beta>.Swap(new Beta("b1"), new Beta("missing"), new Beta("never"))}");
        Console.WriteLine($"ref-str:{RefStore<string>.Swap("x", "y", "z")}|{RefStore<string>.Swap("w", "w", "q")}");

        // 4. Generic struct with explicit cctor and static fields.
        StructWithCctor<Alpha> sa = default;
        Console.WriteLine($"st-alpha:{sa.InstancePing()}|{sa.InstancePing()}");
        Console.WriteLine($"st-beta:{StructWithCctor<Beta>.StaticPing()}|{default(StructWithCctor<Beta>).InstancePing()}");
        Console.WriteLine($"st-str:{new StructWithCctor<string>(7).InstancePing()}|obj:{StructWithCctor<object>.StaticPing()}|int:{StructWithCctor<int>.StaticPing()}");

        // 5. Exceptions inside generic cctor: cached TypeInitializationException isolated per instantiation.
        TypeInitializationException? firstTie = null;
        try { Console.WriteLine(BrokenInit<string>.Read()); }
        catch (TypeInitializationException e) { firstTie = e; Console.WriteLine($"tie1:{e.InnerException?.Message}"); }
        try { Console.WriteLine(BrokenInit<string>.Value); }
        catch (TypeInitializationException e) { Console.WriteLine($"tie2:{e.InnerException?.Message}|same={ReferenceEquals(firstTie, e)}"); }
        Console.WriteLine(BrokenInit<object>.Read());

        // 6. Re-entrant cctor cycles on Alpha and Beta.
        Console.WriteLine($"re-alpha:{ReentrantA<Alpha>.X},{ReentrantB<Alpha>.Y}");
        Console.WriteLine($"re-beta:{ReentrantB<Beta>.Y},{ReentrantA<Beta>.X}");

        // 7. [ThreadStatic] per generic instantiation across threads (deterministic order).
        var mainAlpha = TlsHolder<Alpha>.Record(new Alpha("mainA"), 1);
        var mainBeta = TlsHolder<Beta>.Record(new Beta("mainB"), 2);
        var threadOut = new string[2];
        var threads = new Thread[2];
        for (int i = 0; i < 2; i++)
        {
            int idx = i;
            threads[i] = new Thread(() =>
            {
                var rA = TlsHolder<Alpha>.Record(new Alpha($"t{idx}A"), 10 + idx);
                var rB = TlsHolder<Beta>.Record(new Beta($"t{idx}B"), 20 + idx);
                threadOut[idx] = $"t{idx}:{rA}|{rB}|chk={TlsHolder<Alpha>.Slot}/{TlsHolder<Beta>.Seq}";
            });
            threads[i].Start();
        }
        foreach (var t in threads) t.Join();
        Console.WriteLine($"tls-main:{mainAlpha}|{mainBeta}|after={TlsHolder<Alpha>.Slot}/{TlsHolder<Beta>.Seq}");
        Console.WriteLine(threadOut[0]);
        Console.WriteLine(threadOut[1]);

        // 8. RunClassConstructor(typeof(ManualInit<T>).TypeHandle).
        Console.WriteLine(GenericCaller.RunManual<Alpha>());
        Console.WriteLine(GenericCaller.RunManual<Beta>());

        // 9. beforefieldinit generic struct + static auto-property with initializer.
        BeforeInitStruct<Alpha> bfiSt = default;
        Console.WriteLine($"{bfiSt.NoTrigger("Alpha")}|events={Log.Events.Count}");
        Console.WriteLine($"bfi-st-val:{BeforeInitStruct<Alpha>.ReadVal()}|{BeforeInitStruct<Beta>.ReadVal()}");
        PropHolder<Alpha>.Prop += 7;
        Console.WriteLine($"prop:{PropHolder<Alpha>.Prop}|{PropHolder<Beta>.Prop}");

        Console.WriteLine("LOG:" + string.Join(";", Log.Events));
    }
}
