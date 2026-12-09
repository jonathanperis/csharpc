// Regression test for Issue #655:
//   1. Array.Copy(Array, long, Array, long, long) / Array.Copy(Array, Array, long) and untyped System.Array source/destination.
//   2. Type.GetDefaultMembers() with indexers, inherited/overridden [DefaultMember], overloads, and no default member.
//   3. AssemblyLoadContext.EnterContextualReflection() / EnterContextualReflection(Assembly?) / ContextualReflectionScope.
//   4. Runtime-implemented IL and source delegate Invoke methods bound as delegates.
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using System.Xml.Serialization;

static class Program
{
    enum Color { Red = 1, Green = 2, Blue = 3 }
    enum Size { Small = 1, Large = 2 }

    struct Point
    {
        public int X;
        public int Y;
        public Point(int x, int y) { X = x; Y = y; }
        public override string ToString() => $"({X},{Y})";
    }

    class Customer { public override string ToString() => "Customer"; }
    sealed class Vip : Customer { public override string ToString() => "Vip"; }

    class SingleIndexer
    {
        public int this[int i] => i * 2;
    }

    class OverloadedIndexers
    {
        public int this[int i] => i;
        public string this[string s] => s;
    }

    class NamedIndexer
    {
        [IndexerName("Values")]
        public int this[int i] => i;
    }

    [DefaultMember("Compute")]
    class BaseDefault
    {
        public int Compute(int x) => x;
        public string Compute(string s) => s;
        public int Other => 1;
    }

    class DerivedInherited : BaseDefault { }

    [DefaultMember("Replaced")]
    class DerivedOverridden : BaseDefault
    {
        public int Replaced => 2;
    }

    [DefaultMember(null!)]
    class DerivedCleared : BaseDefault { }

    class NoDefault
    {
        public int Value => 42;
    }

    delegate string CombineDel(string a, int b);

    class PluginContext : AssemblyLoadContext
    {
        public PluginContext(string name) : base(name, isCollectible: true) { }
    }

    static Array AsArray(Array a) => a;

    static string Show(Array a)
    {
        var parts = new string[a.Length];
        for (int i = 0; i < a.Length; i++) parts[i] = a.GetValue(i)?.ToString() ?? "null";
        return "[" + string.Join(",", parts) + "]";
    }

    static void Try(string label, Action action)
    {
        try { action(); Console.WriteLine($"{label}: ok"); }
        catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}({(e as ArgumentException)?.ParamName ?? "-"}): {e.Message}"); }
    }

    static void TryShow(string label, Array dst, Action action)
    {
        try { action(); Console.WriteLine($"{label}: {Show(dst)}"); }
        catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message} {Show(dst)}"); }
    }

    static void ShowDefaultMembers(string label, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type t)
    {
        var members = t.GetDefaultMembers();
        var formatted = members
            .Select(m => $"{m.MemberType}:{m.Name}({(m is MethodBase mb ? mb.GetParameters().Length : m is PropertyInfo p ? p.GetIndexParameters().Length : 0)})")
            .OrderBy(s => s, StringComparer.Ordinal);
        Console.WriteLine($"{label}: [{string.Join(", ", formatted)}]");
    }

    static void TestArrayCopy()
    {
        Console.WriteLine("=== Array.Copy ===");
        char[] cSrc = { 'a', 'b', 'c', 'd', 'e' };
        char[] cDst = new char[5];
        Array.Copy(cSrc, 1L, cDst, 2L, 3L);
        Console.WriteLine("typed 5-arg long: " + new string(cDst, 2, 3));

        Array uInts = new[] { 10, 20, 30, 40 };
        int[] tInts = new int[4];
        Array.Copy(uInts, 1L, tInts, 1L, 2L);
        Console.WriteLine("untyped->typed 5-arg long: " + Show(tInts));

        Array uDstInts = new int[4];
        Array.Copy(uInts, uDstInts, 3L);
        Console.WriteLine("untyped->untyped 3-arg long: " + Show(uDstInts));

        Array uOverlap = new[] { 1, 2, 3, 4 };
        Array.Copy(uOverlap, 0, uOverlap, 1, 3);
        Console.WriteLine("untyped overlap: " + Show(uOverlap));

        Array uPointsSrc = new[] { new Point(1, 2), new Point(3, 4) };
        Array uPointsDst = new Point[2];
        Array.Copy(uPointsSrc, uPointsDst, 2);
        Console.WriteLine("untyped struct->struct: " + Show(uPointsDst));

        Array uStrSrc = new[] { "x", "y" };
        Array uObjDst = new object[2];
        Array.Copy(uStrSrc, uObjDst, 2);
        Console.WriteLine("untyped string->object: " + Show(uObjDst));

        Array uMixed = new object?[] { "p", null, "q" };
        Array uStrDst = new string[3];
        Array.Copy(uMixed, uStrDst, 3);
        Console.WriteLine("untyped object->string ok: " + Show(uStrDst));

        Array uMixedBad = new object?[] { "p", 7, "q" };
        Array uStrPartial = new string[3];
        TryShow("untyped object->string bad", uStrPartial, () => Array.Copy(uMixedBad, uStrPartial, 3));

        Array uCust = new Customer[] { new Vip() };
        Try("untyped Customer->string len 0", () => Array.Copy(uCust, (Array)new string[1], 0));

        Array uIntSrc = new[] { 1, 2, 3 };
        Array uUintDst = new uint[3];
        Array.Copy(uIntSrc, uUintDst, 3);
        Console.WriteLine("untyped int->uint: " + Show(uUintDst));

        Array uCharSrc = new[] { 'A', 'B' };
        Array uUshortDst = new ushort[2];
        Array.Copy(uCharSrc, uUshortDst, 2);
        Console.WriteLine("untyped char->ushort: " + Show(uUshortDst));

        Array uLongDst = new long[3];
        Array.Copy(uIntSrc, 1L, uLongDst, 0L, 2L);
        Console.WriteLine("untyped int->long widen: " + Show(uLongDst));

        Array uByteSrc = new byte[] { 65, 66 };
        Array uCharDst = new char[2];
        Array.Copy(uByteSrc, uCharDst, 2);
        Console.WriteLine("untyped byte->char widen: " + new string((char[])uCharDst));

        Array uDoubleDst = new double[2];
        Array.Copy(uIntSrc, uDoubleDst, 2);
        Console.WriteLine("untyped int->double widen: " + Show(uDoubleDst));

        Try("untyped int->short narrow", () => Array.Copy(uIntSrc, (Array)new short[3], 3));

        Array uBoxObj = new object[2];
        Array.Copy(uIntSrc, 1, uBoxObj, 0, 2);
        Console.WriteLine("untyped int->object box: " + Show(uBoxObj));

        Array uBoxCmp = new IComparable[2];
        Array.Copy(uIntSrc, uBoxCmp, 2);
        Console.WriteLine("untyped int->IComparable box: " + Show(uBoxCmp));

        Array uBoxPoint = new object[2];
        Array.Copy(uPointsSrc, uBoxPoint, 2);
        Console.WriteLine("untyped Point->object box: " + Show(uBoxPoint));

        Try("untyped int->string mismatch", () => Array.Copy(uIntSrc, (Array)new string[3], 3));

        Array uUnboxInt = new int[2];
        Array.Copy((Array)new object[] { 9, 10 }, uUnboxInt, 2);
        Console.WriteLine("untyped object->int unbox: " + Show(uUnboxInt));

        Array uUnboxIntFail = new int[3];
        TryShow("untyped object->int unbox fail", uUnboxIntFail, () => Array.Copy((Array)new object?[] { 4, "bad", 6 }, uUnboxIntFail, 3));

        Array uUnboxIntNull = new int[2];
        TryShow("untyped object->int unbox null", uUnboxIntNull, () => Array.Copy((Array)new object?[] { 4, null }, uUnboxIntNull, 2));

        Array uUnboxNullable = new int?[3];
        Array.Copy((Array)new object?[] { 4, null, 6 }, uUnboxNullable, 3);
        Console.WriteLine("untyped object->int? unbox: " + Show(uUnboxNullable));

        Array uUnboxPoint = new Point[2];
        Array.Copy((Array)new object[] { new Point(5, 6), new Point(7, 8) }, uUnboxPoint, 2);
        Console.WriteLine("untyped object->Point unbox: " + Show(uUnboxPoint));

        // Typed/untyped copies involving Type[], Task[], Delegate[], Enum[], ValueType[], and synthesized arrays
        int[] tIntsBox = { 1, 2 };
        Point[] tPointsBox = { new Point(1, 2) };
        Color[] tColors = { Color.Red, Color.Blue };
        Color?[] tNullableColors = { Color.Green };
        Type[] tTypes = { typeof(int), typeof(string) };
        Task[] tTasks = { Task.CompletedTask };
        Action[] tActions = { () => { } };
        Delegate[] tDelegates = tActions;
        Enum[] tEnums = { Color.Red, Color.Green };
        Enum[] tMixedEnums = { Color.Red, Size.Small };
        ValueType[] tValues = { 11, new Point(3, 4) };

        Try("typed int->untyped Type[] len 2", () => Array.Copy(tIntsBox, AsArray(new Type[2]), 2));
        Try("typed int->untyped Type[] len 0", () => Array.Copy(tIntsBox, AsArray(new Type[2]), 0));
        Try("typed int->untyped Task[] len 1", () => Array.Copy(tIntsBox, AsArray(new Task[1]), 1));
        Try("typed int->untyped Task[] len 0", () => Array.Copy(tIntsBox, AsArray(new Task[1]), 0));
        Try("typed int->untyped Delegate[] len 1", () => Array.Copy(tIntsBox, AsArray(new Delegate[1]), 1));
        Try("typed int->untyped Delegate[] len 0", () => Array.Copy(tIntsBox, AsArray(new Delegate[1]), 0));
        Try("typed int->untyped Enum[] len 1", () => Array.Copy(tIntsBox, AsArray(new Enum[1]), 1));
        Try("typed int->untyped Enum[] len 0", () => Array.Copy(tIntsBox, AsArray(new Enum[1]), 0));
        Try("typed Point->untyped Enum[]", () => Array.Copy(tPointsBox, AsArray(new Enum[1]), 1));
        Try("typed Color?->untyped Enum[]", () => Array.Copy(tNullableColors, AsArray(new Enum[1]), 1));

        Array uEnumDst = new Enum[2];
        Array.Copy(tColors, uEnumDst, 2);
        Console.WriteLine("typed Color->untyped Enum[]: " + Show(uEnumDst));
        Array uValDst = new ValueType[2];
        Array.Copy(tColors, uValDst, 2);
        Console.WriteLine("typed Color->untyped ValueType[]: " + Show(uValDst));

        Try("typed Type->untyped int[] len 2", () => Array.Copy(tTypes, AsArray(new int[2]), 2));
        Try("typed Type->untyped int[] len 0", () => Array.Copy(tTypes, AsArray(new int[2]), 0));
        Try("untyped Type->untyped int[] len 2", () => Array.Copy(AsArray(tTypes), AsArray(new int[2]), 2));
        Try("untyped Type->untyped int[] len 0", () => Array.Copy(AsArray(tTypes), AsArray(new int[2]), 0));
        Try("untyped Type->typed int[] len 2", () => Array.Copy(AsArray(tTypes), new int[2], 2));
        Try("untyped Type->typed int[] len 0", () => Array.Copy(AsArray(tTypes), new int[2], 0));

        Color[] uColorUnbox = new Color[2];
        Array.Copy(tEnums, AsArray(uColorUnbox), 2);
        Console.WriteLine("typed Enum->untyped Color[]: " + Show(uColorUnbox));
        Color[] partialMixedColors = new Color[2];
        TryShow("typed mixed Enum->untyped Color[]", partialMixedColors, () => Array.Copy(tMixedEnums, AsArray(partialMixedColors), 2));
        Try("typed Enum->untyped int[] len 2", () => Array.Copy(tEnums, AsArray(new int[2]), 2));
        Try("typed Enum->untyped int[] len 0", () => Array.Copy(tEnums, AsArray(new int[2]), 0));
        Try("typed Enum->untyped Point[] len 0", () => Array.Copy(tEnums, AsArray(new Point[1]), 0));

        Enum[] tEnumDst = new Enum[2];
        Array.Copy(AsArray(tColors), tEnumDst, 2);
        Console.WriteLine("untyped Color->typed Enum[]: " + Show(tEnumDst));
        Try("untyped int->typed Enum[]", () => Array.Copy(AsArray(tIntsBox), new Enum[2], 2));
        Try("untyped Point->typed Enum[]", () => Array.Copy(AsArray(tPointsBox), new Enum[1], 1));
        Color[] tColorDst = new Color[1];
        Array.Copy(AsArray(tEnums), tColorDst, 1);
        Console.WriteLine("untyped Enum->typed Color[]: " + Show(tColorDst));

        int[] uValUnboxInts = new int[1];
        Array.Copy(tValues, AsArray(uValUnboxInts), 1);
        Console.WriteLine("typed ValueType->untyped int[]: " + Show(uValUnboxInts));
        Point[] uValUnboxPoints = new Point[1];
        Array.Copy(tValues, 1, AsArray(uValUnboxPoints), 0, 1);
        Console.WriteLine("typed ValueType->untyped Point[]: " + Show(uValUnboxPoints));

        Array synthTypes = Array.CreateInstance(typeof(Type), 2);
        Try("typed int->synth Type[] len 2", () => Array.Copy(tIntsBox, synthTypes, 2));
        Try("typed int->synth Type[] len 0", () => Array.Copy(tIntsBox, synthTypes, 0));
        Try("synth Type->typed int[] len 2", () => Array.Copy(synthTypes, new int[2], 2));
        Try("synth Type->typed int[] len 0", () => Array.Copy(synthTypes, new int[2], 0));
        Array synthEnums = Array.CreateInstance(typeof(Enum), 2);
        Array.Copy(tColors, synthEnums, 2);
        Console.WriteLine("typed Color->synth Enum[]: " + Show(synthEnums));
        Try("typed int->synth Enum[]", () => Array.Copy(tIntsBox, synthEnums, 2));

        int[,] m2dSrc = new int[2, 2] { { 1, 2 }, { 3, 4 } };
        int[,] m2dDst = new int[2, 2];
        Array u2dSrc = m2dSrc;
        Array u2dDst = m2dDst;
        Array.Copy(u2dSrc, u2dDst, 4);
        Console.WriteLine($"untyped 2d->2d: {m2dDst[0, 1]},{m2dDst[1, 0]}");

        Try("rank mismatch", () => Array.Copy(u2dSrc, uIntSrc, 2));
        Try("long sourceIndex > int.MaxValue", () => Array.Copy(uIntSrc, 3_000_000_000L, uDstInts, 0L, 1L));
        Try("long destinationIndex > int.MaxValue", () => Array.Copy(uIntSrc, 0L, uDstInts, 3_000_000_000L, 1L));
        Try("long length > int.MaxValue", () => Array.Copy(uIntSrc, 0L, uDstInts, 0L, 3_000_000_000L));
        Try("long negative sourceIndex", () => Array.Copy(uIntSrc, -1L, uDstInts, 0L, 1L));
        Try("long negative length", () => Array.Copy(uIntSrc, 0L, uDstInts, 0L, -1L));
        Try("null source", () => Array.Copy(null!, 0L, uDstInts, 0L, 1L));
        Try("null dest", () => Array.Copy(uIntSrc, 0L, null!, 0L, 1L));
    }

    static void TestDefaultMembers()
    {
        Console.WriteLine("=== GetDefaultMembers ===");
        ShowDefaultMembers("SingleIndexer", typeof(SingleIndexer));
        ShowDefaultMembers("OverloadedIndexers", typeof(OverloadedIndexers));
        ShowDefaultMembers("NamedIndexer", typeof(NamedIndexer));
        ShowDefaultMembers("BaseDefault", typeof(BaseDefault));
        ShowDefaultMembers("DerivedInherited", typeof(DerivedInherited));
        ShowDefaultMembers("DerivedOverridden", typeof(DerivedOverridden));
        ShowDefaultMembers("DerivedCleared", typeof(DerivedCleared));
        ShowDefaultMembers("NoDefault", typeof(NoDefault));
        ShowDefaultMembers("String", typeof(string));
        ShowDefaultMembers("List<int>", typeof(List<int>));
        ShowDefaultMembers("int", typeof(int));
        ShowDefaultMembers("int[]", typeof(int[]));

        var direct = typeof(SingleIndexer).GetDefaultMembers();
        Console.WriteLine($"Direct typeof: {direct.Length} {direct[0].Name}");
    }

    static async Task TestContextualReflection()
    {
        Console.WriteLine("=== EnterContextualReflection ===");
        Console.WriteLine("initial null: " + (AssemblyLoadContext.CurrentContextualReflectionContext == null));
        var c1 = new PluginContext("c1");
        var c2 = new PluginContext("c2");

        AssemblyLoadContext.ContextualReflectionScope defaultScope = default;
        defaultScope.Dispose();
        Console.WriteLine("after default dispose null: " + (AssemblyLoadContext.CurrentContextualReflectionContext == null));

        using (c1.EnterContextualReflection())
        {
            Console.WriteLine("in c1: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
            using (c2.EnterContextualReflection())
            {
                Console.WriteLine("in c2: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
                await Task.Yield();
                Console.WriteLine("after await in c2: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
                using (AssemblyLoadContext.EnterContextualReflection(typeof(Program).Assembly))
                {
                    Console.WriteLine("in asm: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
                    using (AssemblyLoadContext.EnterContextualReflection(null))
                    {
                        Console.WriteLine("in null: " + (AssemblyLoadContext.CurrentContextualReflectionContext == null));
                    }
                    Console.WriteLine("restored asm: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
                }
                Console.WriteLine("restored c2: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
            }
            Console.WriteLine("restored c1: " + AssemblyLoadContext.CurrentContextualReflectionContext?.Name);
        }
        Console.WriteLine("restored null: " + (AssemblyLoadContext.CurrentContextualReflectionContext == null));
    }

    static void TestDelegateInvoke()
    {
        Console.WriteLine("=== Delegate Invoke ===");
        XmlSerializationCollectionFixupCallback cb1 = (col, items) => Console.WriteLine($"fixup1:{col}:{items}");
        XmlSerializationCollectionFixupCallback cb2 = (col, items) => Console.WriteLine($"fixup2:{col}:{items}");
        Action<object?, object?> a1 = cb1.Invoke;
        a1("list", "elem");
        var combined = (XmlSerializationCollectionFixupCallback)Delegate.Combine(cb1, cb2);
        Action<object?, object?> aMulti = combined.Invoke;
        aMulti("col", "it");

        CombineDel sd1 = (s, n) => s + ":" + n;
        CombineDel sd2 = (s, n) => s + "#" + (n * 2);
        Func<string, int, string> f1 = sd1.Invoke;
        Console.WriteLine("source single: " + f1("a", 3));
        var sdMulti = (CombineDel)Delegate.Combine(sd1, sd2);
        Func<string, int, string> fMulti = sdMulti.Invoke;
        Console.WriteLine("source multi: " + fMulti("b", 4));
    }

    static async Task Main()
    {
        TestArrayCopy();
        TestDefaultMembers();
        await TestContextualReflection();
        TestDelegateInvoke();
    }
}
