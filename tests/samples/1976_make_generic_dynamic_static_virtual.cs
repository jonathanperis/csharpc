using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

interface IIntf2
{
    int GetValue();
}

class Intf2Impl<T> : IIntf2
{
    public virtual int GetValue() => typeof(T).Name.Length;
}

interface IFooVar<in T>
{
    static abstract (int, Type) Direct();
    static abstract (int, Type) Indirect();
    static virtual (int, Type) Def() => (42, typeof(T[]));
}

class AbjectFail<T> : IFooVar<T>
{
    public static (int, Type) Direct() => (2019, typeof(T[,]));
    public static (int, Type) Indirect() => (2022, typeof(T[,,]));
}

class Caller<T, U> where T : IFooVar<U>
{
    public static (int, Type) CallDirect() => T.Direct();
    public static (int, Type) CallIndirect()
    {
        Func<(int, Type)> d = T.Indirect;
        return d();
    }
    public static (int, Type) CallDef() => T.Def();
}

interface ICookie
{
    static abstract string Give();
}

interface IGenericCookie<T> : ICookie
{
    static string ICookie.Give() => $"IGenericCookie<{typeof(T).Name}>";
}

class CookieBox<T> : IGenericCookie<T> { }

class GenReader<T> where T : ICookie
{
    public static string Read() => T.Give();
}

class AtomBase { }
class AtomChild : AtomBase { }
class Unit { }
class AtomAlpha { }
class AtomBeta { }

static class MethodGenHost
{
    public static string DirectWrapper<T, U>() where T : ICookie where U : class
        => $"{T.Give()}:{typeof(U).Name}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetObject() => typeof(object);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetAlpha() => typeof(AtomAlpha);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetBeta() => typeof(AtomBeta);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetAtomChild() => typeof(AtomChild);

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Intentional MakeGenericType/Method test")]
    public static void Run()
    {
        var inst = (IIntf2)Activator.CreateInstance(typeof(Intf2Impl<>).MakeGenericType(GetObject()))!;
        Console.WriteLine($"activator={inst.GetValue()}");

        Type callerType = typeof(Caller<,>).MakeGenericType(typeof(AbjectFail<AtomBase>), GetAtomChild());
        var r1 = ((int, Type))callerType.GetMethod(nameof(Caller<AbjectFail<AtomBase>, AtomChild>.CallDirect))!.Invoke(null, Array.Empty<object>())!;
        var r2 = ((int, Type))callerType.GetMethod(nameof(Caller<AbjectFail<AtomBase>, AtomChild>.CallIndirect))!.Invoke(null, Array.Empty<object>())!;
        var r3 = ((int, Type))callerType.GetMethod(nameof(Caller<AbjectFail<AtomBase>, AtomChild>.CallDef))!.Invoke(null, Array.Empty<object>())!;
        Console.WriteLine($"var={r1.Item1}:{r1.Item2.GetArrayRank()}:{r1.Item2.GetElementType()!.Name},{r2.Item1}:{r2.Item2.GetArrayRank()}:{r2.Item2.GetElementType()!.Name},{r3.Item1}:{r3.Item2.GetArrayRank()}:{r3.Item2.GetElementType()!.Name}");

        var s1 = (string)typeof(GenReader<>).MakeGenericType(typeof(CookieBox<>).MakeGenericType(GetAlpha())).GetMethod(nameof(GenReader<CookieBox<AtomAlpha>>.Read))!.Invoke(null, Array.Empty<object>())!;
        var s2 = (string)typeof(GenReader<>).MakeGenericType(typeof(IGenericCookie<>).MakeGenericType(GetBeta())).GetMethod(nameof(GenReader<IGenericCookie<AtomBeta>>.Read))!.Invoke(null, Array.Empty<object>())!;
        Console.WriteLine($"nested={s1}|{s2}");

        MethodInfo mi = typeof(MethodGenHost).GetMethod(nameof(DirectWrapper))!.MakeGenericMethod(typeof(IGenericCookie<>).MakeGenericType(GetBeta()), typeof(Unit));
        Console.WriteLine($"method={mi.Invoke(null, Array.Empty<object>())}");
    }
}

class Program
{
    static void Main() => MethodGenHost.Run();
}
