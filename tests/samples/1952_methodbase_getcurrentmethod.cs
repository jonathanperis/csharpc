using System;
using System.Reflection;

[AttributeUsage(AttributeTargets.Method)]
sealed class TagAttribute(string label) : Attribute
{
    public string Label => label;
}

class Holder<T>
{
    public static string CurrentStatic()
    {
        var m = MethodBase.GetCurrentMethod()!;
        return $"{m.DeclaringType}.{m.Name}";
    }

    public string CurrentInstance()
    {
        var m = MethodBase.GetCurrentMethod()!;
        return $"{m.DeclaringType}.{m.Name}";
    }
}

struct PointBox
{
    public int X;
    public PointBox(int x)
    {
        X = x;
        var m = MethodBase.GetCurrentMethod()!;
        Console.WriteLine($"ctor:{m.DeclaringType!.Name}.{m.Name}:isCtor={m.IsConstructor}:params={m.GetParameters().Length}");
    }
}

class Program
{
    [Tag("hello")]
    static string GenericMethod<T>()
    {
        var m = MethodBase.GetCurrentMethod()!;
        var attrs = m.GetCustomAttributes(typeof(TagAttribute), false);
        var tag = attrs.Length > 0 ? ((TagAttribute)attrs[0]).Label : "none";
        return $"{m.DeclaringType!.Name}.{m.Name}:gen={m.IsGenericMethod}:def={m.IsGenericMethodDefinition}[{tag}]";
    }

    static void Main()
    {
        var current = MethodBase.GetCurrentMethod()!;
        Console.WriteLine($"{current.DeclaringType!.Name}.{current.Name}");
        Console.WriteLine(Holder<int>.CurrentStatic());
        Console.WriteLine(Holder<string>.CurrentStatic());
        Console.WriteLine(new Holder<int>().CurrentInstance());
        var pb = new PointBox(7);
        Console.WriteLine(pb.X);
        Console.WriteLine(GenericMethod<int>());
        Console.WriteLine(GenericMethod<string>());
    }
}
