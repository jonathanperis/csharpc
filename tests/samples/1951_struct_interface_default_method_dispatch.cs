using System;

interface ILabelled
{
    string GetLabel();
    string Describe(string suffix) => $"[{GetLabel()}:{suffix}]";
    string DescribeGeneric<T>(T value) => $"[{GetLabel()}<{typeof(T).Name}>:{value}]";
}

interface IVariantHandler<in T>
{
    string Handle(T item) => $"variant:{typeof(T).Name}:{item}";
}

class BaseItem
{
    public override string ToString() => "Base";
}

sealed class DerivedItem : BaseItem
{
    public override string ToString() => "Derived";
}

struct RecordStruct : ILabelled
{
    public string Label;
    public string GetLabel() => Label;
}

struct VariantStruct : IVariantHandler<object>
{
    public string Prefix;
    public string Handle(object item) => $"{Prefix}:{item}";
}

readonly struct Wrapper<T>
{
    public override string ToString() => typeof(T).Name;
}

class Program
{
    static string CallConstrained<T>(ref T target, string suffix) where T : ILabelled =>
        target.Describe(suffix);

    static string CallConstrainedGeneric<T, U>(T target, U value) where T : ILabelled =>
        target.DescribeGeneric(new Wrapper<U>());

    static string CallVariantConstrained<T>(T handler, DerivedItem item) where T : IVariantHandler<DerivedItem> =>
        handler.Handle(item);

    static void Main()
    {
        var s = new RecordStruct { Label = "alpha" };
        ILabelled iface = s;
        Console.WriteLine(iface.Describe("boxed"));
        Console.WriteLine(CallConstrained(ref s, "constrained"));
        Console.WriteLine(CallConstrainedGeneric<RecordStruct, int>(s, 1));
        Console.WriteLine(CallConstrainedGeneric<RecordStruct, string>(s, "x"));

        var v = new VariantStruct { Prefix = "ok" };
        IVariantHandler<BaseItem> baseHandler = v;
        Console.WriteLine(baseHandler.Handle(new DerivedItem()));
        Console.WriteLine(CallVariantConstrained(v, new DerivedItem()));
    }
}
