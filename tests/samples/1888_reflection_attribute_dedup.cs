using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = true, AllowMultiple = false)]
sealed class TagAttribute(string label) : Attribute
{
    public string Label { get; } = label;
}

[Tag("gen-box")]
class GenBox<T> { }

class PlainGen<T> { }

class DerivedFromTaggedGen<T> : GenBox<T> { }

class EmptyOwn : PlainGen<int> { }

class EmptySub : EmptyOwn { }

struct PlainStruct { public int X; }

[Tag("struct-tag")]
struct TaggedStruct<T> { public T Value; }

class Program
{
    static string Show(Type t, bool inherit)
    {
        var attrs = t.GetCustomAttributes(inherit).OfType<TagAttribute>().Select(a => a.Label).ToArray();
        var typed = t.GetCustomAttributes(typeof(TagAttribute), inherit).OfType<TagAttribute>().Select(a => a.Label).ToArray();
        var def = t.IsDefined(typeof(TagAttribute), inherit);
        var data = t.GetCustomAttributesData().Count(d => d.AttributeType == typeof(TagAttribute));
        return $"[{string.Join(",", attrs)}]|[{string.Join(",", typed)}]|{def}|{data}";
    }

    static void Main()
    {
        Console.WriteLine("gen.int.false=" + Show(typeof(GenBox<int>), false));
        Console.WriteLine("gen.str.false=" + Show(typeof(GenBox<string>), false));
        Console.WriteLine("gen.open.false=" + Show(typeof(GenBox<>), false));
        Console.WriteLine("plain.int.false=" + Show(typeof(PlainGen<int>), false));
        Console.WriteLine("plain.str.true=" + Show(typeof(PlainGen<string>), true));
        Console.WriteLine("derived.str.false=" + Show(typeof(DerivedFromTaggedGen<string>), false));
        Console.WriteLine("derived.str.true=" + Show(typeof(DerivedFromTaggedGen<string>), true));
        Console.WriteLine("emptyOwn.false=" + Show(typeof(EmptyOwn), false));
        Console.WriteLine("emptyOwn.true=" + Show(typeof(EmptyOwn), true));
        Console.WriteLine("emptySub.true=" + Show(typeof(EmptySub), true));
        Console.WriteLine("plainStruct.false=" + Show(typeof(PlainStruct), false));
        Console.WriteLine("taggedStruct.str.false=" + Show(typeof(TaggedStruct<string>), false));
    }
}
