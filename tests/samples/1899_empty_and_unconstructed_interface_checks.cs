using System;

interface IMarker { }
interface IVariantMarker<out T> { }
interface IWithMethod { int Get(); }
interface IBox<out T> { }

class ConstructedClass : IMarker, IVariantMarker<string>, IWithMethod
{
    public int Get() => 42;
}

class UnconstructedClass : IMarker, IVariantMarker<string>, IWithMethod
{
    public int Get() => 99;
}

struct ConstructedStruct : IMarker, IVariantMarker<string>, IWithMethod
{
    public int Get() => 7;
}

struct UnconstructedStruct : IMarker, IVariantMarker<string>, IWithMethod
{
    public int Get() => 8;
}

class Box<T> : IBox<T> { }

class Program
{
    static object Hide(object o) => o;

    static void Main()
    {
        object c = Hide(new ConstructedClass());
        Console.WriteLine($"c is IMarker: {c is IMarker}");
        Console.WriteLine($"c is IVariantMarker<object>: {c is IVariantMarker<object>}");
        Console.WriteLine($"c is IVariantMarker<int>: {c is IVariantMarker<int>}");

        object ca = Hide(new ConstructedClass[1]);
        Console.WriteLine($"ca is IMarker[]: {ca is IMarker[]}");
        Console.WriteLine($"ca is IVariantMarker<object>[]: {ca is IVariantMarker<object>[]}");

        object ua = Hide(new UnconstructedClass[0]);
        Console.WriteLine($"ua is IMarker[]: {ua is IMarker[]}");
        Console.WriteLine($"ua is IWithMethod[]: {ua is IWithMethod[]}");
        Console.WriteLine($"ua is IVariantMarker<object>[]: {ua is IVariantMarker<object>[]}");

        object ub = Hide(new Box<UnconstructedClass>());
        Console.WriteLine($"ub is IBox<IMarker>: {ub is IBox<IMarker>}");
        Console.WriteLine($"ub is IBox<IWithMethod>: {ub is IBox<IWithMethod>}");
        Console.WriteLine($"ub is IBox<IVariantMarker<object>>: {ub is IBox<IVariantMarker<object>>}");

        object cs = Hide(new ConstructedStruct());
        Console.WriteLine($"cs is IMarker: {cs is IMarker}");
        Console.WriteLine($"cs is IVariantMarker<object>: {cs is IVariantMarker<object>}");

        Console.WriteLine($"Assignable UnconstructedClass->IMarker: {typeof(IMarker).IsAssignableFrom(typeof(UnconstructedClass))}");
        Console.WriteLine($"Assignable UnconstructedClass->IWithMethod: {typeof(IWithMethod).IsAssignableFrom(typeof(UnconstructedClass))}");
        Console.WriteLine($"Assignable UnconstructedStruct->IMarker: {typeof(IMarker).IsAssignableFrom(typeof(UnconstructedStruct))}");
        Console.WriteLine($"Assignable UnconstructedStruct->IWithMethod: {typeof(IWithMethod).IsAssignableFrom(typeof(UnconstructedStruct))}");
    }
}
