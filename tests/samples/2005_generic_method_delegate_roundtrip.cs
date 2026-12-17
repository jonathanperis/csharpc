// Generic methods invoked via MakeGenericMethod + CreateDelegate with array and generic-type arguments.
using System;
using System.Reflection;

class Token { }

class Box<T>
{
    public string InstanceTag<U>() => $"{typeof(T).Name}::{typeof(U).Name}";
    public static string StaticTag<U>() => $"S:{typeof(T).Name}::{typeof(U).Name}";
}

class Program
{
    public static TResult Echo<T, TResult>(T value) => (TResult)(object)$"{typeof(T)}|{typeof(TResult)}";

    static void Main()
    {
        Type boxToken = typeof(Box<>).MakeGenericType(typeof(Token));
        object inst = Activator.CreateInstance(boxToken)!;

        MethodInfo im = boxToken.GetTypeInfo().GetDeclaredMethod("InstanceTag")!.MakeGenericMethod(typeof(string));
        MethodInfo sm = boxToken.GetTypeInfo().GetDeclaredMethod("StaticTag")!.MakeGenericMethod(typeof(string));

        var id = (Func<string>)im.CreateDelegate(typeof(Func<string>), inst);
        var sd = (Func<string>)sm.CreateDelegate(typeof(Func<string>));
        Console.WriteLine(id());
        Console.WriteLine(sd());
        Console.WriteLine(im.Invoke(inst, null));
        Console.WriteLine(sm.Invoke(null, null));

        var staticDel = new Func<Token[], string>(Echo<Token[], string>);
        Type arrType = typeof(Token).MakeArrayType();
        MethodInfo em = typeof(Program).GetTypeInfo().GetDeclaredMethod("Echo")!.MakeGenericMethod(arrType, typeof(string));
        Delegate dynDel = em.CreateDelegate(typeof(Func<Token[], string>));
        Console.WriteLine(staticDel.Equals(dynDel));
        Console.WriteLine(dynDel.DynamicInvoke(new object?[] { null }));
    }
}
