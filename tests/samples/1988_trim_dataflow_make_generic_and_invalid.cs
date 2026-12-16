using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

#nullable enable

// Verifies MakeGenericType / MakeGenericMethod dataflow across arity-3 constraints,
// canonical shared generic code with nested value types, local methods, and invalid argument exceptions.
class Program
{
    struct Atom;
    interface IFoo;
    class Foo : IFoo
    {
        public Foo() { }
        public void Say() { }
    }

    class Gen3<T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicMethods)] U, V>
        where U : IFoo, new()
    {
        public static string NameOf() => $"{typeof(T).Name}:{typeof(U).Name}:{typeof(V).Name}";
    }

    struct Box<T>
    {
        public static string Tag() => typeof(T).Name;
    }

    class MethodHost<T>
    {
        public static string Combine<U>() => $"{typeof(T).Name}+{typeof(U).Name}";
    }

    class SimpleGeneric
    {
        public static string Echo<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] T>() => typeof(T).Name;
    }

    static string RunConstrainedShared<T, U>() where U : new()
    {
        var t = typeof(Gen3<,,>).MakeGenericType(typeof(T), typeof(U), typeof(object));
        _ = Activator.CreateInstance(t);
        var mi = t.GetMethod("NameOf", BindingFlags.Public | BindingFlags.Static)!;
        return (string)mi.Invoke(null, null)!;
    }

    static string RunNestedAndLocal<T1, T2>()
    {
        string Local<L>()
        {
            var boxType = typeof(Box<>).MakeGenericType(typeof(L));
            var tag = (string)boxType.GetMethod("Tag", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
            var host = typeof(MethodHost<>).MakeGenericType(typeof(T1));
            var mi = host.GetMethod("Combine", BindingFlags.Public | BindingFlags.Static)!.MakeGenericMethod(typeof(L));
            return tag + "|" + (string)mi.Invoke(null, null)!;
        }
        return Local<T2>();
    }

    static bool ExpectArgEx(Action action)
    {
        try { action(); return false; }
        catch (ArgumentException) { return true; }
    }

    static int Main()
    {
        Console.WriteLine($"arity3={RunConstrainedShared<Atom, Foo>()}");
        Console.WriteLine($"u-methods={typeof(Foo).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length}");
        Console.WriteLine($"shared-local={RunNestedAndLocal<string, int>()}");
        Console.WriteLine($"echo={(string)typeof(SimpleGeneric).GetMethod("Echo")!.MakeGenericMethod(typeof(Foo)).Invoke(null, null)!}");

        Console.WriteLine($"inv-null={ExpectArgEx(() => typeof(Box<>).MakeGenericType(null!))}");
        Console.WriteLine($"inv-empty={ExpectArgEx(() => typeof(Box<>).MakeGenericType([]))}");
        Console.WriteLine($"inv-arity={ExpectArgEx(() => typeof(Box<>).MakeGenericType([typeof(int), typeof(string)]))}");
        Console.WriteLine($"inv-void={ExpectArgEx(() => typeof(Box<>).MakeGenericType([typeof(void)]))}");
        Console.WriteLine($"inv-byref={ExpectArgEx(() => typeof(Box<>).MakeGenericType([typeof(int).MakeByRefType()]))}");
        var echoDef = typeof(SimpleGeneric).GetMethod("Echo")!;
        Console.WriteLine($"inv-m-null={ExpectArgEx(() => echoDef.MakeGenericMethod(null!))}");
        Console.WriteLine($"inv-m-empty={ExpectArgEx(() => echoDef.MakeGenericMethod([]))}");
        Console.WriteLine($"inv-m-arity={ExpectArgEx(() => echoDef.MakeGenericMethod([typeof(int), typeof(string)]))}");
        Console.WriteLine($"inv-m-void={ExpectArgEx(() => echoDef.MakeGenericMethod([typeof(void)]))}");
        return 0;
    }
}
