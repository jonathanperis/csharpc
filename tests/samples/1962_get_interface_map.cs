using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

public interface IBase
{
    void A();
    void B();
}

public interface IDerived : IBase
{
    void C();
    static virtual void S() { }
    static abstract void SA();
    static void NonVirtStatic() { }
    private void Priv() { }
    void Def() { }
    void Gen<T>(T x);
    int Prop { get; }
}

public class BaseCls : IBase
{
    public virtual void A() { }
    void IBase.B() { }
}

public class DerivedCls : BaseCls, IDerived
{
    public override void A() { }
    public void C() { }
    public static void SA() { }
    public void Gen<T>(T x) { }
    public int Prop => 42;
}

public struct MyStruct : IBase
{
    public void A() { }
    public void B() { }
}

public interface IUnannotated
{
    int Ping(int x);
}

public class Unannotated : IUnannotated
{
    public int Ping(int x) => x + 1;
}

public class GenericBox<T> : IEnumerable<T>
{
    public IEnumerator<T> GetEnumerator() => throw new NotImplementedException();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

class Program
{
    static void Dump(string label, Func<InterfaceMapping> get)
    {
        try
        {
            InterfaceMapping map = get();
            Console.WriteLine($"{label}: OK target={map.TargetType} iface={map.InterfaceType} count={map.InterfaceMethods.Length}/{map.TargetMethods.Length}");
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                var im = map.InterfaceMethods[i];
                var tm = map.TargetMethods[i];
                Console.WriteLine($"  [{i}] {im.DeclaringType?.Name}.{im.Name} -> {tm.DeclaringType?.Name}.{tm.Name}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: ERR {ex.GetType().Name}: {ex.Message}");
        }
    }

    static Type GetDynamicType(object o) => o.GetType();

    static void Main()
    {
        Dump("BaseCls->IBase", () => typeof(BaseCls).GetInterfaceMap(typeof(IBase)));
        Dump("DerivedCls->IBase", () => typeof(DerivedCls).GetInterfaceMap(typeof(IBase)));
        Dump("DerivedCls->IDerived", () => typeof(DerivedCls).GetInterfaceMap(typeof(IDerived)));
        Dump("MyStruct->IBase", () => typeof(MyStruct).GetInterfaceMap(typeof(IBase)));
        Dump("Unannotated->IUnannotated", () => GetDynamicType(new Unannotated()).GetInterfaceMap(typeof(IUnannotated)));
        Dump("GenericBox<int>->IEnumerable<int>", () => typeof(GenericBox<int>).GetInterfaceMap(typeof(IEnumerable<int>)));
        Dump("GenericBox<int>->IEnumerable", () => typeof(GenericBox<int>).GetInterfaceMap(typeof(IEnumerable)));
        Dump("int[]->IList", () => typeof(int[]).GetInterfaceMap(typeof(IList)));
        Dump("int[]->ICloneable", () => typeof(int[]).GetInterfaceMap(typeof(ICloneable)));
        Dump("int[]->IEnumerable<int>", () => typeof(int[]).GetInterfaceMap(typeof(IEnumerable<int>)));
        Dump("string[]->IEnumerable<object>", () => typeof(string[]).GetInterfaceMap(typeof(IEnumerable<object>)));
        Dump("int[]->IEqualityComparer<int>", () => typeof(int[]).GetInterfaceMap(typeof(IEqualityComparer<int>)));
        Dump("int[,]->IList", () => typeof(int[,]).GetInterfaceMap(typeof(IList)));
        Dump("int[,]->IEnumerable<int>", () => typeof(int[,]).GetInterfaceMap(typeof(IEnumerable<int>)));
        Dump("string->IEnumerable<char>", () => typeof(string).GetInterfaceMap(typeof(IEnumerable<char>)));
        Dump("int->IComparable<int>", () => typeof(int).GetInterfaceMap(typeof(IComparable<int>)));
        Dump("DayOfWeek->IComparable", () => typeof(DayOfWeek).GetInterfaceMap(typeof(IComparable)));
        Dump("List<int>->IList<int>", () => typeof(List<int>).GetInterfaceMap(typeof(IList<int>)));
        Dump("List<int>->IList", () => typeof(List<int>).GetInterfaceMap(typeof(IList)));
        Dump("List<int>->IList<>", () => typeof(List<int>).GetInterfaceMap(typeof(IList<>)));
        Dump("null-this", () => ((Type)null!).GetInterfaceMap(typeof(IDisposable)));
        Dump("null-iface", () => typeof(int).GetInterfaceMap(null!));
        Dump("genparam-null", () => typeof(List<>).GetGenericArguments()[0].GetInterfaceMap(null!));
        Dump("genparam-iface", () => typeof(List<>).GetGenericArguments()[0].GetInterfaceMap(typeof(IDisposable)));
        Dump("iface-this-noniface", () => typeof(IDisposable).GetInterfaceMap(typeof(int)));
        Dump("iface-this-self", () => typeof(IDisposable).GetInterfaceMap(typeof(IDisposable)));
        Dump("noniface-arg", () => typeof(int).GetInterfaceMap(typeof(string)));
        Dump("not-impl", () => typeof(int).GetInterfaceMap(typeof(IDisposable)));
        Dump("ptr-target", () => typeof(int*).GetInterfaceMap(typeof(IDisposable)));
        Dump("byref-target", () => typeof(int).MakeByRefType().GetInterfaceMap(typeof(IDisposable)));
    }
}
