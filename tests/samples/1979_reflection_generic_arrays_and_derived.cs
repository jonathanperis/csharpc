// Generic instantiation via MakeGenericMethod, array/multi-dim/jagged ranks, open definitions, and derived hierarchy checks.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

class GenBox<T>
{
    public static string Tag => typeof(T).Name;
}

class GenBase { }
class GenDerived : GenBase { }
struct SmallVal { public int A; }

class Program
{
    static void Main()
    {
        var boxObj = typeof(Program).GetMethod(nameof(MakeBox))!.MakeGenericMethod(typeof(GenDerived)).Invoke(null, []);
        var mdObj = MakeMd<GenDerived>();
        var szObj = MakeArray<SmallVal>();
        var jagObj = MakeJagged<GenDerived>();

        Type boxType = boxObj!.GetType();
        Type mdType = mdObj.GetType();
        Type szType = szObj.GetType();
        Type jagType = jagObj.GetType();

        Console.WriteLine($"box={boxType.IsConstructedGenericType},{boxType.GetGenericTypeDefinition() == typeof(GenBox<>)}");
        Console.WriteLine($"md={mdType.IsArray},{mdType.GetArrayRank()},{mdType.GetElementType() == typeof(GenBox<GenDerived>)}");
        Console.WriteLine($"sz={szType.IsSZArray},{szType.GetElementType() == typeof(SmallVal)}");
        Console.WriteLine($"jag={jagType.IsSZArray},{jagType.GetElementType()!.GetElementType()!.GetElementType() == typeof(GenDerived)}");
        Console.WriteLine($"base={typeof(GenBase).IsAssignableFrom(typeof(GenDerived))}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object MakeBox<T>() => new GenBox<T>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object MakeMd<T>() => new GenBox<T>[1, 1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object MakeArray<T>() => new T[0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object MakeJagged<T>() => new T[0][][];
}
