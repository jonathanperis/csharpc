using System;
using System.Reflection;

class B { }
class M : B { }
class D : M { }

interface IVarDefault<in T>
{
    string Frob() => $"Default<{typeof(T).Name}>";
}

class ExactAndVariantDefault : IVarDefault<string>, IVarDefault<object>
{
    string IVarDefault<object>.Frob() => "ClassImpl.Object";
}

class BaseExact : IVarDefault<M>
{
    string IVarDefault<M>.Frob() => "BaseExact.M";
}

class DerivedVariant : BaseExact, IVarDefault<B>
{
    string IVarDefault<B>.Frob() => "DerivedVariant.B";
}

class BaseVariant : IVarDefault<object>
{
    string IVarDefault<object>.Frob() => "BaseVariant.Object";
}

class DerivedUnimplemented : BaseVariant, IVarDefault<string> { }

interface ISubDef : IVarDefault<B>
{
    string IVarDefault<B>.Frob() => "ISubDef.B";
}

class OnlyDefaults : IVarDefault<string>, ISubDef { }

interface IOverloadNonGeneric
{
    string Pick(object? p);
}

interface IOverloadGeneric<T>
{
    string Pick(T? p);
}

class DualImpl<T> : IOverloadNonGeneric, IOverloadGeneric<T>
{
    public string Pick(object? p) => "Pick(object)";
    public string Pick(T? p) => "Pick(T)";
}

class Program
{
    static IOverloadNonGeneric s_ng = new DualImpl<object>();
    static IOverloadGeneric<object> s_g = new DualImpl<object>();

    static void Main()
    {
        Console.WriteLine(((IVarDefault<object>)new ExactAndVariantDefault()).Frob());
        Console.WriteLine(((IVarDefault<string>)new ExactAndVariantDefault()).Frob());
        Console.WriteLine(((IVarDefault<ValueType>)new ExactAndVariantDefault()).Frob());
        Console.WriteLine(((IVarDefault<M>)new DerivedVariant()).Frob());
        Console.WriteLine(((IVarDefault<D>)new DerivedVariant()).Frob());
        Console.WriteLine(((IVarDefault<string>)new DerivedUnimplemented()).Frob());
        Console.WriteLine(((IVarDefault<string>)new OnlyDefaults()).Frob());
        Console.WriteLine(((IVarDefault<M>)new OnlyDefaults()).Frob());
        Console.WriteLine($"ng={s_ng.Pick(null)},g={s_g.Pick(null)}");
        Console.WriteLine($"devirt-ng={((IOverloadNonGeneric)new DualImpl<object>()).Pick(null)},devirt-g={((IOverloadGeneric<object>)new DualImpl<object>()).Pick(null)}");

        var mapNg = typeof(DualImpl<object>).GetInterfaceMap(typeof(IOverloadNonGeneric));
        var mapG = typeof(DualImpl<object>).GetInterfaceMap(typeof(IOverloadGeneric<object>));
        Console.WriteLine($"map-ng={mapNg.TargetMethods[0].Invoke(new DualImpl<object>(), new object?[] { null })}");
        Console.WriteLine($"map-g={mapG.TargetMethods[0].Invoke(new DualImpl<object>(), new object?[] { null })}");
    }
}
