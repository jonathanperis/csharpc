// MethodInfo.ToString() formatting of closed generic methods, closed instance CreateDelegate
// on boxed generic structs (UnboxingThunk), and Activator.CreateInstance<T>() MissingMethodException.
using System;
using System.Reflection;

struct Holder<T, U>
{
    public T First;
    public U Second;
    public int Code;

    public object Read(int which) => which switch
    {
        0 => First!,
        1 => Second!,
        _ => Code,
    };
}

class NoDefaultCtor
{
    public NoDefaultCtor(int x) { X = x; }
    public int X;
}

abstract class AbstractBase { }

class Program
{
    public static TResult Combine<T, TResult>(T input) => (TResult)(object)$"{typeof(T).Name}->{typeof(TResult).Name}:{input}";

    static string TryCreate<T>()
    {
        try { return Activator.CreateInstance<T>()!.GetType().Name; }
        catch (MissingMethodException) { return $"MissingMethodException:{typeof(T).Name}"; }
    }

    static void Main()
    {
        MethodInfo m = typeof(Program).GetMethod("Combine")!.MakeGenericMethod(typeof(string), typeof(object));
        Console.WriteLine(m.ToString());
        Delegate d = m.CreateDelegate(typeof(Func<string, object>));
        Console.WriteLine(d.GetMethodInfo().ToString());
        Console.WriteLine(d.DynamicInvoke("hello"));

        Type ht = typeof(Holder<,>).MakeGenericType(typeof(string), typeof(int));
        object boxed = Activator.CreateInstance(ht)!;
        ht.GetField("First")!.SetValue(boxed, "abc");
        ht.GetField("Second")!.SetValue(boxed, 77);
        ht.GetField("Code")!.SetValue(boxed, 9);
        var reader = (Func<int, object>)ht.GetMethod("Read")!.CreateDelegate(typeof(Func<int, object>), boxed);
        Console.WriteLine($"{reader(0)} {reader(1)} {reader(2)}");

        Console.WriteLine(TryCreate<NoDefaultCtor>());
        Console.WriteLine(TryCreate<AbstractBase>());
        Console.WriteLine(TryCreate<object>());
    }
}
