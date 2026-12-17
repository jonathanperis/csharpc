// Keyed System.Type registry flow (Dictionary<string, Type>), void-method parameter flow,
// and MakeGenericType inside canonical generic class instance methods (shared class dictionaries).
using System;
using System.Collections.Generic;
using System.Reflection;

class Alpha { public override string ToString() => "Alpha"; }
class Beta { public override string ToString() => "Beta"; }

static class Repo
{
    public static readonly Dictionary<string, Type> s_types = new();

    static Repo()
    {
        s_types["Box"] = typeof(Box<>);
        s_types["Pair"] = typeof(Pair<,>);
        s_types["Alpha"] = typeof(Alpha);
        s_types["Beta"] = typeof(Beta);
        s_types["Helper"] = typeof(Helper);
    }

    public static Type Alpha => s_types["Alpha"];
    public static Type Beta => s_types["Beta"];
    public static Type Helper => s_types["Helper"];
}

class Box<T>
{
    public T? Value;
    public string Describe() => $"Box<{typeof(T).Name}>:{Value}";
}

class Pair<T, U>
{
    public string Describe() => $"Pair<{typeof(T).Name},{typeof(U).Name}>";
}

class Helper
{
    public static string Tag<T>() => $"Tag<{typeof(T).Name}>";
}

class Accessor<T>
{
    public readonly Type BoxType;
    public Accessor() { BoxType = Repo.s_types["Box"].MakeGenericType(typeof(T)); }
    public object Create() => Activator.CreateInstance(BoxType)!;
}

class Program
{
    static void CheckPair(Type a, Type b)
    {
        Type p = Repo.s_types["Pair"].MakeGenericType(a, b);
        object inst = Activator.CreateInstance(p)!;
        Console.WriteLine(p.GetMethod("Describe")!.Invoke(inst, null));
    }

    static void Main()
    {
        Type bAlpha = Repo.s_types["Box"].MakeGenericType(Repo.Alpha);
        object box = Activator.CreateInstance(bAlpha)!;
        bAlpha.GetField("Value")!.SetValue(box, new Alpha());
        Console.WriteLine(bAlpha.GetMethod("Describe")!.Invoke(box, null));

        CheckPair(Repo.Alpha, Repo.Beta);
        CheckPair(Repo.Beta, Repo.Alpha);

        var accA = new Accessor<Alpha>();
        var accB = new Accessor<Beta>();
        Console.WriteLine(accA.Create().GetType());
        Console.WriteLine(accB.Create().GetType());

        MethodInfo m = typeof(Helper).GetMethod("Tag")!.MakeGenericMethod(Repo.Beta);
        Console.WriteLine(m.Invoke(null, null));
    }
}
