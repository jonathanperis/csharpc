// MakeGenericType and MakeGenericMethod constraint validation (special constraints,
// self-referential, variance, recursive, and CLR uint[] -> IEnumerable<int> array interface).
using System;
using System.Collections.Generic;
using System.Reflection;

interface IItem { }
interface ISubItem : IItem { }
class Base : IItem { }
class Derived : Base { }
class PrivateCtor { private PrivateCtor() { } }
class PublicCtor { }
interface IContra<in T> { }
class ContraBase : IContra<Base> { }
class ContraDerived : IContra<Derived> { }
class Wrap<T> { }

class ClassConstrained<T> where T : class { }
class NewConstrained<T> where T : new() { }
class StructConstrained<T> where T : struct { }
class SelfRef<T, U> where T : U { }
class EnumRef<T, U> where T : IEnumerable<U> { }
class VariantRef<T, U> where T : IContra<U> { }
class RecursiveRef<T, S> where T : Wrap<S> { }

static class Methods
{
    public static string MClass<T>() where T : class => typeof(T).Name;
    public static string MNew<T>() where T : new() => typeof(T).Name;
    public static string MStruct<T>() where T : struct => typeof(T).Name;
    public static string MSelf<T, U>() where T : U => $"{typeof(T).Name}:{typeof(U).Name}";
    public static string MEnum<T, U>() where T : IEnumerable<U> => $"{typeof(T).Name}:{typeof(U).Name}";
    public static string MVar<T, U>() where T : IContra<U> => $"{typeof(T).Name}:{typeof(U).Name}";
}

class Program
{
    static void ExpectArgEx(string label, Action action)
    {
        try { action(); Console.WriteLine($"{label}: NO-THROW"); }
        catch (ArgumentException) { Console.WriteLine($"{label}: ArgumentException"); }
    }

    static void Main()
    {
        Console.WriteLine(typeof(ClassConstrained<>).MakeGenericType(typeof(PublicCtor)).Name);
        Console.WriteLine(typeof(NewConstrained<>).MakeGenericType(typeof(PublicCtor)).Name);
        Console.WriteLine(typeof(SelfRef<,>).MakeGenericType(typeof(Derived), typeof(Base)).Name);
        Console.WriteLine(typeof(VariantRef<,>).MakeGenericType(typeof(ContraBase), typeof(Derived)).Name);
        Console.WriteLine(typeof(RecursiveRef<,>).MakeGenericType(typeof(Wrap<Base>), typeof(Base)).Name);
        Console.WriteLine(typeof(EnumRef<,>).MakeGenericType(typeof(uint[]), typeof(int)).Name);

        ExpectArgEx("T.class(int)", () => typeof(ClassConstrained<>).MakeGenericType(typeof(int)));
        ExpectArgEx("T.new(PrivateCtor)", () => typeof(NewConstrained<>).MakeGenericType(typeof(PrivateCtor)));
        ExpectArgEx("T.struct(Base)", () => typeof(StructConstrained<>).MakeGenericType(typeof(Base)));
        ExpectArgEx("T.struct(int?)", () => typeof(StructConstrained<>).MakeGenericType(typeof(int?)));
        ExpectArgEx("T.self(Base,Derived)", () => typeof(SelfRef<,>).MakeGenericType(typeof(Base), typeof(Derived)));
        ExpectArgEx("T.var(ContraDerived,Base)", () => typeof(VariantRef<,>).MakeGenericType(typeof(ContraDerived), typeof(Base)));
        ExpectArgEx("T.rec(Wrap<Derived>,Base)", () => typeof(RecursiveRef<,>).MakeGenericType(typeof(Wrap<Derived>), typeof(Base)));
        ExpectArgEx("T.enum(uint[],short)", () => typeof(EnumRef<,>).MakeGenericType(typeof(uint[]), typeof(short)));

        Console.WriteLine(typeof(Methods).GetMethod("MClass")!.MakeGenericMethod(typeof(PublicCtor)).Invoke(null, null));
        Console.WriteLine(typeof(Methods).GetMethod("MNew")!.MakeGenericMethod(typeof(PublicCtor)).Invoke(null, null));
        Console.WriteLine(typeof(Methods).GetMethod("MSelf")!.MakeGenericMethod(typeof(Derived), typeof(Base)).Invoke(null, null));
        Console.WriteLine(typeof(Methods).GetMethod("MEnum")!.MakeGenericMethod(typeof(uint[]), typeof(int)).Invoke(null, null));
        Console.WriteLine(typeof(Methods).GetMethod("MVar")!.MakeGenericMethod(typeof(ContraBase), typeof(Derived)).Invoke(null, null));

        ExpectArgEx("M.class(int)", () => typeof(Methods).GetMethod("MClass")!.MakeGenericMethod(typeof(int)));
        ExpectArgEx("M.new(PrivateCtor)", () => typeof(Methods).GetMethod("MNew")!.MakeGenericMethod(typeof(PrivateCtor)));
        ExpectArgEx("M.struct(Base)", () => typeof(Methods).GetMethod("MStruct")!.MakeGenericMethod(typeof(Base)));
        ExpectArgEx("M.self(Base,Derived)", () => typeof(Methods).GetMethod("MSelf")!.MakeGenericMethod(typeof(Base), typeof(Derived)));
        ExpectArgEx("M.var(ContraDerived,Base)", () => typeof(Methods).GetMethod("MVar")!.MakeGenericMethod(typeof(ContraDerived), typeof(Base)));
        ExpectArgEx("M.enum(uint[],short)", () => typeof(Methods).GetMethod("MEnum")!.MakeGenericMethod(typeof(uint[]), typeof(short)));
    }
}
