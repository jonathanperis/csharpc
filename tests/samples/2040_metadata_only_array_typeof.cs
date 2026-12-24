using System;
using System.Runtime.InteropServices.Marshalling;

var attrs = typeof(Sample<>).GetCustomAttributesData();
foreach (var a in attrs)
{
    if (a.AttributeType == typeof(CustomMarshallerAttribute))
    {
        Console.WriteLine(a.ConstructorArguments[0].Value == typeof(CustomMarshallerAttribute.GenericPlaceholder[]));
        Console.WriteLine(a.ConstructorArguments[0].Value);
    }
}

var t1 = typeof(CustomMarshallerAttribute.GenericPlaceholder[]);
Console.WriteLine($"{t1.FullName}|{t1.Name}|{t1.IsArray}|{t1.IsSZArray}|{t1.GetArrayRank()}");
Console.WriteLine(t1.GetElementType() == typeof(CustomMarshallerAttribute.GenericPlaceholder));
Console.WriteLine(typeof(CustomMarshallerAttribute.GenericPlaceholder).MakeArrayType() == t1);
Console.WriteLine(t1.IsInstanceOfType(new int[0]));
Console.WriteLine(t1.IsAssignableTo(typeof(Array)));

var t2 = typeof(CustomMarshallerAttribute.GenericPlaceholder[,]);
Console.WriteLine($"{t2.FullName}|{t2.IsArray}|{t2.IsSZArray}|{t2.GetArrayRank()}");
Console.WriteLine(t2.GetElementType() == typeof(CustomMarshallerAttribute.GenericPlaceholder));

try
{
    Array.CreateInstanceFromArrayType(t2, 1);
    Console.WriteLine("UNEXPECTED");
}
catch (ArgumentException ex)
{
    Console.WriteLine($"{ex.GetType().Name}|{ex.ParamName}");
}

[CustomMarshaller(typeof(CustomMarshallerAttribute.GenericPlaceholder[]), MarshalMode.Default, typeof(DummyMarshaller<>))]
static class Sample<T> { }

static class DummyMarshaller<T> { }
