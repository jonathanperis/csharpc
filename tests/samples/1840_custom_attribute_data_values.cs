// CustomAttributeData over every kind of argument: all primitives at their limits, enums of every size, strings (null, empty,
// non-ASCII), types (open and closed generic, array, nested), arrays (null, empty, nested in object), named fields and properties,
// several applications sharing one shape, and fresh objects per query.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

enum E8 : byte { A = 255 }
enum E64 : long { Min = long.MinValue }
enum EU64 : ulong { Max = ulong.MaxValue }
delegate void Handler(int x);

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
sealed class AllAttribute : Attribute
{
    public AllAttribute() { }
    public AllAttribute(bool b, char c, sbyte sb, byte by, short s, ushort us, int i, uint ui, long l, ulong ul) { }
    public AllAttribute(float f, double d) { }
    public AllAttribute(string? s, Type? t) { }
    public AllAttribute(object? o) { }
    public AllAttribute(E8 a, E64 b, EU64 c) { }
    public AllAttribute(int first, params string?[]? rest) { }
    public AllAttribute(Type[] types, object?[]? objects) { }
    public int Field;
    public object? ObjectField;
    public string? Text { get; set; }
    public Type? Type { get; set; }
    public E8 Enum { get; set; }
    public int[]? Numbers { get; set; }
}

class Target
{
    [All(true, '￿', sbyte.MinValue, byte.MaxValue, short.MinValue, ushort.MaxValue, int.MinValue, uint.MaxValue, long.MinValue, ulong.MaxValue)]
    [All(false, '\0', 0, 0, 0, 0, 0, 0, 0, 0)]
    public void Primitives() { }

    [All(float.NegativeInfinity, double.Epsilon)]
    [All(-0.0f, double.NaN)]
    public void Floats() { }

    [All((string?)null, (Type?)null)]
    [All("", typeof(Target))]
    [All("héllo\0世", typeof(List<>))]
    [All("x", typeof(Dictionary<string, int[]>))]
    [All("x", typeof(Handler))]
    public void Strings() { }

    [All((object?)null)]
    [All((object)42)]
    [All((object)"text")]
    [All((object)E64.Min)]
    [All((object)typeof(int*))]
    [All((object)new[] { typeof(int), null })]
    [All((object)new[] { 1, 2, 3 })]
    [All((object)new object?[] { new object?[] { null, 1L, new object[0] }, new[] { 1, 2 }, new string?[] { null, "s" }, E8.A, new[] { typeof(E8) }, new[] { E64.Min } })]
    [All((object)new object?[] { 1, "two", null, typeof(void), 'c', 5.5 })]
    public void Objects() { }

    [All(E8.A, E64.Min, EU64.Max)]
    [All((E8)7, 0, 0)]
    public void Enums() { }

    [All(1)]
    [All(2, null)]
    [All(3, "a")]
    [All(4, "a", null, "")]
    [All(new[] { typeof(int), typeof(AllAttribute) }, new object?[] { })]
    public void Arrays() { }

    [All(Field = 1, Text = "one", Type = typeof(string), Enum = E8.A, Numbers = new[] { 4, 5 }, ObjectField = new byte[] { 1 })]
    [All(Field = 2, Text = null, Type = null, Enum = 0, Numbers = null, ObjectField = 2L)]
    [All(Text = "order", Field = 3)]
    [All(ObjectField = new[] { typeof(int), null })]
    [All(ObjectField = null)]
    [All(ObjectField = new object?[] { null, "s", E8.A, new object?[] { null, 2 } })]
    public int Named { get; set; }
}

class Program
{
    static string Show(object? value) => value switch
    {
        null => "null",
        string s => "\"" + string.Concat(s.Select(c => c is >= ' ' and < (char)127 ? c.ToString() : "\\u" + ((int)c).ToString("x4"))) + "\"",
        char c => "'" + (int)c + "'",
        float f => BitConverter.SingleToInt32Bits(f).ToString("x8"),
        double d => BitConverter.DoubleToInt64Bits(d).ToString("x16"),
        IList<CustomAttributeTypedArgument> list => "[" + string.Join(", ", list.Select(a => Show(a))) + "]",
        CustomAttributeTypedArgument a => a.ArgumentType + ":" + Show(a.Value),
        _ => value.GetType() + " " + value,
    };

    static void Dump(string title, IList<CustomAttributeData> attributes)
    {
        Console.WriteLine(title);
        foreach (var data in attributes)
        {
            if (data.AttributeType != typeof(AllAttribute)) continue;
            Console.WriteLine("  (" + string.Join(", ", data.ConstructorArguments.Select(a => Show(a))) + ")"
                + string.Concat(data.NamedArguments.Select(n => " " + (n.IsField ? "field " : "property ") + n.MemberName + "=" + Show(n.TypedValue))));
        }
    }

    static void Main()
    {
        Dump("Primitives", typeof(Target).GetMethod("Primitives")!.GetCustomAttributesData());
        Dump("Floats", typeof(Target).GetMethod("Floats")!.GetCustomAttributesData());
        Dump("Strings", typeof(Target).GetMethod("Strings")!.GetCustomAttributesData());
        Dump("Objects", typeof(Target).GetMethod("Objects")!.GetCustomAttributesData());
        Dump("Enums", typeof(Target).GetMethod("Enums")!.GetCustomAttributesData());
        Dump("Arrays", typeof(Target).GetMethod("Arrays")!.GetCustomAttributesData());
        Dump("Named", typeof(Target).GetProperty("Named")!.GetCustomAttributesData());

        var method = typeof(Target).GetMethod("Objects")!;
        CustomAttributeData One() => method.GetCustomAttributesData().Single(d => d.ConstructorArguments[0].Value is int);
        CustomAttributeData first = One(), second = One();
        Console.WriteLine(ReferenceEquals(first, second));
        Console.WriteLine(ReferenceEquals(first.ConstructorArguments[0].Value, second.ConstructorArguments[0].Value));
        Console.WriteLine(first.ConstructorArguments[0].Value!.Equals(second.ConstructorArguments[0].Value));
        // The boxes are ordinary objects: they survive collections and can be locked.
        var values = Enumerable.Range(0, 1000).Select(_ => One().ConstructorArguments[0].Value!).ToArray();
        GC.Collect();
        lock (values[500]) Console.WriteLine(values.Sum(v => (int)v));
    }
}
