using System;
using System.Linq;
using System.Reflection;

interface IAlpha { }
interface IBeta : IAlpha { }

class BaseWidget : IAlpha { }
class DerivedWidget : BaseWidget, IBeta { }

struct CounterStruct
{
    public int Count;
    public string Name;

    public CounterStruct()
    {
        Count = 42;
        Name = "init";
    }
}

struct PlainStruct
{
    public int Value;
}

class Program
{
    static T Create<T>() where T : new() => Activator.CreateInstance<T>();

    static void Main()
    {
        var a = Activator.CreateInstance<CounterStruct>();
        var b = Create<CounterStruct>();
        var p = Create<PlainStruct>();
        Console.WriteLine($"{a.Count}:{a.Name}|{b.Count}:{b.Name}|{p.Value}");

        TypeInfo derivedInfo = typeof(DerivedWidget).GetTypeInfo();
        TypeInfo baseInfo = typeof(BaseWidget).GetTypeInfo();
        TypeInfo ifaceInfo = typeof(IBeta).GetTypeInfo();
        Console.WriteLine(string.Join(",", derivedInfo.ImplementedInterfaces.Select(t => t.Name).OrderBy(x => x, StringComparer.Ordinal)));
        Console.WriteLine(baseInfo.IsAssignableFrom(derivedInfo));
        Console.WriteLine(ifaceInfo.IsAssignableFrom(derivedInfo));
        Console.WriteLine(derivedInfo.IsAssignableFrom(baseInfo));
        Console.WriteLine(baseInfo.IsAssignableFrom((TypeInfo?)null));
    }
}
