#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

// 1. Array interface dispatch via both static generic methods and generic class instance methods
Tests.CheckInterfaces(new[] { "a", "b" }, "b", "z", "c");
Tests.CheckInterfaces<object>(new string[] { "s1", "s2" }, "s2", "none", new object());
Animal rex = new Dog("Rex");
Tests.CheckInterfaces(new Animal[] { rex, new Animal("Cat") }, rex, new Animal("Other"), new Animal("Updated"));

var strBox = new ArrayBox<string>(new[] { "m1", "m2" });
var objBox = new ArrayBox<object>(new string[] { "o1", "o2" });
Console.WriteLine("box=" + strBox.Run("m2") + "|" + objBox.Run("o2"));

// 2. Array.Copy / ConstrainedCopy / CopyTo / SetValue / Clone
Tests.CheckArrayOps(new[] { "x", "y" }, new object[] { "o0", "o1" }, "sv", "z");
Tests.CheckArrayOps(new object[] { "a", "b" }, new string[] { "d0", "d1" }, "sv", "c");
Tests.CheckArrayOps(new object[] { "ok", 99 }, new string[] { "keep0", "keep1" }, "sv", "w");
Tests.CheckArrayOps(new Dog[] { new Dog("D1"), new Dog("D2") }, new Animal[] { new Animal("A0"), new Animal("A1") }, new Dog("DS"), new Dog("DZ"));
Tests.CheckArrayOps(new Animal[] { new Dog("AD1"), new Dog("AD2") }, new Dog[] { new Dog("Keep0"), new Dog("Keep1") }, new Dog("DS"), new Dog("AZ"));
Tests.CheckArrayOps(new Animal[] { new Animal("A1"), new Animal("A2") }, new DerivedOther[] { new DerivedOther("X0"), new DerivedOther("X1") }, new Animal("AS"), new Animal("AZ"));
Tests.CheckArrayOps(new ItemA[] { new ItemA { Name = "I1" }, new ItemA { Name = "I2" } }, new ItemB[] { new ItemB { Label = "B0" }, new ItemB { Label = "B1" } }, new ItemA { Name = "IS" }, new ItemA { Name = "IZ" });

Tests.CheckBoxingCopies(new object[] { 10, 20 }, new object[] { 10, 20 }, new[] { 1, 2 });
Tests.CheckBoxingCopies(new object[] { 10, "bad" }, new object[] { 10, "bad" }, new[] { 3, 4 });
Tests.CheckBoxingCopies(new IComparable[] { 7, 8 }, new IComparable[] { 7, 8 }, new[] { 5, 6 });
Tests.CheckBoxingCopies(new string[] { "p", "q" }, new string[] { "p", "q" }, new[] { 7, 8 });

int[] pSrc = new[] { 11, 22 };
long[] pLong = new long[2];
uint[] pUint = new uint[2];
try { Array.ConstrainedCopy(pSrc, 0, pLong, 0, 2); Console.WriteLine($"ccopyIntLong=ok:{pLong[0]},{pLong[1]}"); }
catch (Exception ex) { Console.WriteLine($"ccopyIntLong={ex.GetType().Name}"); }
try { Array.ConstrainedCopy(pSrc, 0, pUint, 0, 2); Console.WriteLine($"ccopyIntUint=ok:{pUint[0]},{pUint[1]}"); }
catch (Exception ex) { Console.WriteLine($"ccopyIntUint={ex.GetType().Name}"); }

Tests.CovariantArrayTests();

// 3. typeof(T), typeof(List<T>), typeof(T[]) + reflection queries
Tests.CheckTypeof(new ItemA { Name = "alpha", TagField = 1 }, false);
Tests.CheckTypeof(new ItemB { Label = "beta" }, true);
Tests.CheckExactFallback(new ItemA { Name = "g1" });
Tests.CheckExactFallback(new ItemB { Label = "g2" });

// 4. Canonical struct container array copies
Tests.CheckKvpContainer("kstr", 5);
Tests.CheckKvpContainer(new ItemA { Name = "kitem" }, 5);

static class Tests
{
    public static string Str(object? value) => value?.ToString() ?? "null";

    public static string TypeTag(Type t)
    {
        string s = t.ToString() ?? "";
        if (s.Contains("__Canon", StringComparison.Ordinal)) return "LEAKED_CANON";
        return t.Name;
    }

    public static string JoinArray(Array items)
    {
        var list = new List<string>(items.Length);
        foreach (object? item in items) list.Add(Str(item));
        return string.Join(",", list);
    }

    private static string SortedMemberNames(MemberInfo[] members, bool skipSpecialMethods)
    {
        var names = new List<string>(members.Length);
        foreach (var m in members)
        {
            if (skipSpecialMethods && m is MethodInfo mi && mi.IsSpecialName) continue;
            names.Add(m.Name);
        }
        names.Sort(StringComparer.Ordinal);
        return string.Join(",", names);
    }

    private static string SortedTags(object[] attrs)
    {
        var tags = new List<string>(attrs.Length);
        foreach (object a in attrs)
            if (a is SampleTagAttribute tag) tags.Add(tag.Tag);
        tags.Sort(StringComparer.Ordinal);
        return string.Join(",", tags);
    }

    public static void CheckInterfaces<T>(T[] arr, T probePresent, T probeMissing, T replacement)
    {
        IList<T> listT = arr;
        ICollection<T> collT = arr;
        IEnumerable<T> enumT = arr;
        IReadOnlyList<T> roListT = arr;
        IReadOnlyCollection<T> roCollT = arr;
        IList list = arr;
        ICollection coll = arr;
        IEnumerable nonGenEnum = arr;

        Console.WriteLine("ifaces:" + typeof(T).Name + ":len=" + arr.Length + ":cT=" + collT.Count + ":roC=" + roCollT.Count + ":c=" + coll.Count);
        Console.WriteLine("ro=" + collT.IsReadOnly + ":lro=" + list.IsReadOnly + ":fix=" + list.IsFixedSize + ":sync=" + coll.IsSynchronized + ":root=" + object.ReferenceEquals(coll.SyncRoot, arr));
        Console.WriteLine("get=" + Str(listT[0]) + ":" + Str(roListT[0]) + ":" + Str(list[0]));
        Console.WriteLine("has=" + collT.Contains(probePresent) + ":" + collT.Contains(probeMissing) + ":idx=" + listT.IndexOf(probePresent) + ":" + listT.IndexOf(probeMissing) + ":" + list.Contains(probePresent) + ":" + list.IndexOf(probePresent));

        T[] copied = new T[arr.Length + 1];
        collT.CopyTo(copied, 1);
        object[] untypedDst = new object[arr.Length + 1];
        coll.CopyTo(untypedDst, 1);
        Console.WriteLine("copyTo=" + Str(copied[1]) + ":" + Str(untypedDst[1]));

        try { listT[0] = replacement; Console.WriteLine("setT=ok:" + Str(listT[0])); }
        catch (Exception ex) { Console.WriteLine("setT=" + ex.GetType().Name); }

        try { list[0] = probePresent; Console.WriteLine("setObj=ok:" + Str(list[0])); }
        catch (Exception ex) { Console.WriteLine("setObj=" + ex.GetType().Name); }

        try { collT.Add(probePresent); } catch (NotSupportedException) { Console.WriteLine("add=NotSupported"); }
        try { listT.Insert(0, probePresent); } catch (NotSupportedException) { Console.WriteLine("ins=NotSupported"); }
        try { collT.Remove(probePresent); } catch (NotSupportedException) { Console.WriteLine("rem=NotSupported"); }
        try { listT.RemoveAt(0); } catch (NotSupportedException) { Console.WriteLine("remAt=NotSupported"); }
        try { collT.Clear(); } catch (NotSupportedException) { Console.WriteLine("clr=NotSupported"); }
        try { list.Add(probePresent); } catch (NotSupportedException) { Console.WriteLine("ladd=NotSupported"); }

        var viaArr = new List<string>();
        foreach (T x in arr) viaArr.Add(Str(x));
        var viaIList = new List<string>();
        foreach (T x in listT) viaIList.Add(Str(x));
        var viaEnum = new List<string>();
        foreach (T x in enumT) viaEnum.Add(Str(x));
        var viaNonGen = new List<string>();
        foreach (object? x in nonGenEnum) viaNonGen.Add(Str(x));

        IEnumerator<T> escaping = enumT.GetEnumerator();
        var viaEsc = new List<string>();
        try
        {
            while (escaping.MoveNext()) viaEsc.Add(Str(escaping.Current));
        }
        finally
        {
            escaping.Dispose();
        }
        IEnumerator escapingRaw = nonGenEnum.GetEnumerator();
        var viaRawEsc = new List<string>();
        while (escapingRaw.MoveNext()) viaRawEsc.Add(Str(escapingRaw.Current));

        Console.WriteLine("fe=" + string.Join(",", viaArr) + "|" + string.Join(",", viaIList) + "|" + string.Join(",", viaEnum) + "|" + string.Join(",", viaNonGen) + "|" + string.Join(",", viaEsc) + "|" + string.Join(",", viaRawEsc));
    }

    public static T CovariantCloneCheck<T>(T[] arr) => ((T[])arr.Clone())[0];

    public static void CheckSetValueMismatch<T>(T[] arr, object value)
    {
        try
        {
            arr.SetValue(value, 0);
            Console.WriteLine("setVal(" + typeof(T).Name + ")=ok:" + Str(arr[0]));
        }
        catch (Exception ex)
        {
            Console.WriteLine("setVal(" + typeof(T).Name + ")=" + ex.GetType().Name);
        }
    }

    public static void CovariantArrayTests()
    {
        object[] covCloneArr = new string[] { "c1", "c2" };
        object[] clonedCov = (object[])covCloneArr.Clone();
        Console.WriteLine($"covCloneType={clonedCov.GetType() == typeof(string[])}:v={CovariantCloneCheck(covCloneArr)}");
        try { clonedCov[0] = new object(); Console.WriteLine("covCloneMut=ok"); }
        catch (ArrayTypeMismatchException) { Console.WriteLine("covCloneMut=ArrayTypeMismatchException"); }
        CheckSetValueMismatch<object>(covCloneArr, "c_set");
        CheckSetValueMismatch<object>(covCloneArr, 42);
    }

    public static void CheckArrayOps<T, TDst>(T[] src, TDst[] dst, T sampleVal, object setVal)
    {
        Console.WriteLine("ops:" + typeof(T).Name + "->" + typeof(TDst).Name);

        T[] clone = (T[])src.Clone();
        Console.WriteLine("cloneSameType=" + (clone.GetType() == src.GetType()) + ":cloneRefEq=" + object.ReferenceEquals(clone, src) + ":len=" + clone.Length);
        if (clone.Length > 0 && dst.Length > 0 && src is object[] && dst is object[])
        {
            try { Array.Copy(clone, 0, dst, 0, 1); Console.WriteLine("copyToDst=ok"); }
            catch (Exception ex) { Console.WriteLine("copyToDst=" + ex.GetType().Name); }
        }

        T[] same = new T[src.Length];
        Array.Copy(src, same, src.Length);
        same.SetValue(setVal, 0);
        Console.WriteLine("sameCopy=" + Str(same[0]) + ":orig=" + Str(src[0]));

        Array.Copy(same, 0, same, 1, Math.Max(0, same.Length - 1));
        Console.WriteLine("overlap=" + JoinArray(same));

        try
        {
            Array.Copy(src, 0, dst, 0, Math.Min(src.Length, dst.Length));
            Console.WriteLine("mixedCopy=ok:" + JoinArray(dst));
        }
        catch (Exception ex)
        {
            Console.WriteLine("mixedCopy=" + ex.GetType().Name + ":" + JoinArray(dst));
        }

        try
        {
            Array.Copy(src, 0, dst, 0, 0);
            Console.WriteLine("zeroCopy=ok");
        }
        catch (Exception ex)
        {
            Console.WriteLine("zeroCopy=" + ex.GetType().Name);
        }

        TDst[] constrainedDst = new TDst[Math.Max(src.Length, dst.Length)];
        for (int i = 0; i < constrainedDst.Length; i++) constrainedDst[i] = dst[i % dst.Length];
        try
        {
            Array.ConstrainedCopy(src, 0, constrainedDst, 0, src.Length);
            Console.WriteLine("ccopy=ok:" + JoinArray(constrainedDst));
        }
        catch (Exception ex)
        {
            Console.WriteLine("ccopy=" + ex.GetType().Name + ":" + JoinArray(constrainedDst));
        }

        Array untypedSame = new T[src.Length];
        src.CopyTo(untypedSame, 0);
        Console.WriteLine("copyToArr=" + Str(untypedSame.GetValue(0)));

        Array untypedDst = new TDst[src.Length];
        try
        {
            Array.ConstrainedCopy(src, 0, untypedDst, 0, src.Length);
            Console.WriteLine("ccopyUntyped=ok:" + Str(untypedDst.GetValue(0)));
        }
        catch (Exception ex)
        {
            Console.WriteLine("ccopyUntyped=" + ex.GetType().Name);
        }

        try
        {
            T[] covTarget = new T[1];
            object?[] covSrc = new object?[] { sampleVal };
            Array.ConstrainedCopy(covSrc, 0, covTarget, 0, 1);
            Console.WriteLine("ccopyFromObj=ok");
        }
        catch (Exception ex)
        {
            Console.WriteLine("ccopyFromObj=" + ex.GetType().Name);
        }
    }

    public static void CheckBoxingCopies<T>(T[] boxTarget, T[] unboxSource, int[] ints)
    {
        try
        {
            Array.Copy(ints, 0, boxTarget, 0, Math.Min(ints.Length, boxTarget.Length));
            Console.WriteLine("boxCopy(" + typeof(T).Name + ")=ok:" + Str(boxTarget[0]));
        }
        catch (Exception ex)
        {
            Console.WriteLine("boxCopy(" + typeof(T).Name + ")=" + ex.GetType().Name);
        }

        int[] back = new int[ints.Length];
        try
        {
            Array.Copy(unboxSource, 0, back, 0, Math.Min(unboxSource.Length, back.Length));
            Console.WriteLine("unboxCopy(" + typeof(T).Name + ")=ok:" + JoinArray(back));
        }
        catch (Exception ex)
        {
            Console.WriteLine("unboxCopy(" + typeof(T).Name + ")=" + ex.GetType().Name + ":" + JoinArray(back));
        }

        try
        {
            Array.ConstrainedCopy(ints, 0, boxTarget, 0, Math.Min(ints.Length, boxTarget.Length));
            Console.WriteLine("ccopyBox(" + typeof(T).Name + ")=ok");
        }
        catch (Exception ex)
        {
            Console.WriteLine("ccopyBox(" + typeof(T).Name + ")=" + ex.GetType().Name);
        }
    }

    private static void DescribeDam<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)] TType>(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)] Type runtimeType)
    {
        string props = SortedMemberNames(runtimeType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), skipSpecialMethods: false);
        string fields = SortedMemberNames(typeof(TType).GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), skipSpecialMethods: false);
        Console.WriteLine("dam:" + typeof(TType).Name + ":props=[" + props + "]:fields=[" + fields + "]");
    }

    public static void CheckTypeof<T>(T value, bool pickList)
    {
        Type t = typeof(T);
        Type arrT = typeof(T[]);
        Type listT = typeof(List<T>);
        Type chosen = pickList ? listT : t;
        bool listEq = listT == typeof(List<ItemA>) || listT == typeof(List<ItemB>);
        Console.WriteLine("typeof:" + TypeTag(t) + ":vt=" + t.IsValueType + ":sealed=" + t.IsSealed + ":itf=" + t.IsInterface + ":eqSelf=" + (t == typeof(T)) + ":eqGet=" + (value?.GetType() == t) + ":elem=" + (arrT.GetElementType() == t) + ":listEq=" + listEq + ":chosen=" + TypeTag(chosen));
        Console.WriteLine("tags=" + SortedTags(typeof(T).GetCustomAttributes(typeof(SampleTagAttribute), false)));
        DescribeDam<T>(t);
    }

    public static void CheckExactFallback<T>(T value)
    {
        string props = SortedMemberNames(typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), skipSpecialMethods: false);
        string methods = SortedMemberNames(typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), skipSpecialMethods: true);
        Console.WriteLine("exactFallback:" + TypeTag(typeof(T)) + ":v=" + Str(value) + ":props=[" + props + "]:methods=[" + methods + "]");
    }

    public static void CheckKvpContainer<T>(T key, int count)
    {
        var list = new List<KeyValuePair<T, int>>();
        for (int i = 0; i < count; i++) list.Add(new KeyValuePair<T, int>(key, i));
        var typed = new KeyValuePair<T, int>[count];
        list.CopyTo(typed, 0);
        Array untyped = new KeyValuePair<T, int>[count];
        ((ICollection)list).CopyTo(untyped, 0);
        Console.WriteLine("kvp:" + typeof(T).Name + ":n=" + list.Count + ":t0=" + Str(typed[0].Key) + ":" + typed[0].Value + ":u1=" + Str(untyped.GetValue(count - 1)));
    }
}

sealed class ArrayBox<T>
{
    private readonly T[] _items;

    public ArrayBox(T[] items)
    {
        _items = items;
    }

    public string Run(T needle)
    {
        IList<T> l = _items;
        IReadOnlyList<T> rl = _items;
        var clone = (T[])_items.Clone();
        var dst = new T[_items.Length];
        _items.CopyTo(dst, 0);
        return typeof(T).Name + ":" + l.Count + ":" + l.Contains(needle) + ":" + Tests.Str(rl[0]) + ":" + (clone.GetType() == _items.GetType()) + ":" + Tests.Str(dst[1]) + ":" + typeof(List<T>).Name;
    }
}

[AttributeUsage(AttributeTargets.Class)]
sealed class SampleTagAttribute(string tag) : Attribute
{
    public string Tag { get; } = tag;
}

class Animal(string name)
{
    public string Name { get; } = name;
    public override string ToString() => Name;
}

sealed class Dog(string name) : Animal(name);
sealed class DerivedOther(string name) : Animal(name);

[SampleTag("item-a")]
sealed class ItemA
{
    public int TagField;
    public string Name { get; set; } = "";
    public string Ping() => Name;
    public override string ToString() => "A:" + Name;
}

[SampleTag("item-b")]
sealed class ItemB
{
    public string Label { get; set; } = "";
    public string Describe() => Label;
    public override string ToString() => "B:" + Label;
}
