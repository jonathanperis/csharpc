using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

class Widget
{
    public int Value { get; set; }
    public Widget() { Value = 10; }
    public Widget(int value) { Value = value; }
    public int Add(int delta) => Value + delta;
}

class Program
{
    static void Probe<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>()
    {
        var t = typeof(T);
        var b1 = Type.DefaultBinder;
        var b2 = Type.DefaultBinder;
        Console.WriteLine($"nonnull={b1 != null} same={ReferenceEquals(b1, b2)}");

        var prop = t.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance, b1, typeof(int), Type.EmptyTypes, null);
        Console.WriteLine($"prop={prop?.Name}:{prop?.PropertyType.Name}");

        var method = t.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance, b1, new[] { typeof(int) }, null);
        Console.WriteLine($"method={method?.Name}:{method?.ReturnType.Name}");

        var ctor = t.GetConstructor(BindingFlags.Public | BindingFlags.Instance, b1, new[] { typeof(int) }, null);
        var inst = ctor!.Invoke(new object[] { 35 });
        Console.WriteLine($"ctorVal={prop!.GetValue(inst)}");

        var inst2 = Activator.CreateInstance(t, BindingFlags.Public | BindingFlags.Instance, b1, new object[] { 40 }, null);
        Console.WriteLine($"actVal={prop.GetValue(inst2)}");

        var sum = t.InvokeMember("Add", BindingFlags.Public | BindingFlags.Instance | BindingFlags.InvokeMethod, b1, inst2, new object[] { 2 });
        Console.WriteLine($"invokeSum={sum}");
    }

    static void Main()
    {
        Probe<Widget>();
    }
}
