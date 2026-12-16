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

    class CyclicTarget
    {
        public void Ping() { }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
    interface IAnnotatedForStruct { }

    struct EarlyBoxedStruct : IAnnotatedForStruct
    {
        public int Mark() => 7;
    }

    class OverloadHost
    {
        public static int Pick(int x) => x;
        public static int Pick(int x, string y) => x + y.Length;
    }

    static object BoxEarly() => new EarlyBoxedStruct();

    static int QueryAnnotatedStruct(IAnnotatedForStruct value) =>
        value.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length;

    static bool TestCyclicTypeofLocals(bool flip)
    {
        Type a = null!;
        Type b = null!;
        if (flip) { a = b; b = a; }
        a = typeof(CyclicTarget);
        b = a;
        _ = a.GetMethod("Ping");
        return b.GetMethod("Ping") is not null;
    }

    static Type[] UnknownTypeArray() => [typeof(int), typeof(string)];

    static int TestArrayJoinAndLocalOverwrite(bool takeKnown)
    {
        Type[] arr = takeKnown ? [typeof(int)] : UnknownTypeArray();
        var m1 = typeof(OverloadHost).GetMethod("Pick", BindingFlags.Public | BindingFlags.Static, null, arr, null)!;
        Type[] local = [typeof(int)];
        if (!takeKnown) local = UnknownTypeArray();
        var m2 = typeof(OverloadHost).GetMethod("Pick", BindingFlags.Public | BindingFlags.Static, null, local, null)!;
        return (int)m1.Invoke(null, [3, "ab"])! + (int)m2.Invoke(null, [4, "xyz"])!;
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
        var earlyBoxed = BoxEarly();
        Console.WriteLine($"early-boxed-struct={QueryAnnotatedStruct((IAnnotatedForStruct)earlyBoxed)}");
        Console.WriteLine($"cyclic-typeof={TestCyclicTypeofLocals(false)}");
        Console.WriteLine($"array-join-overwrite={TestArrayJoinAndLocalOverwrite(false)}");
        return 0;
    }
}
