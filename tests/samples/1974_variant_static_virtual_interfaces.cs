using System;
using System.Runtime.CompilerServices;

class VBase
{
    public virtual string Kind => "Base";
}

class VMid : VBase
{
    public override string Kind => "Mid";
}

class VDerived : VMid
{
    public override string Kind => "Derived";
}

interface IStaticVarIn<in T>
{
    static abstract string Which(T x);
}

interface IStaticVarOut<out T>
{
    static abstract T Make();
}

sealed class SimpleIn : IStaticVarIn<VBase>
{
    public static string Which(VBase b) => $"SimpleIn({b.Kind})";
}

sealed class TwiceIn : IStaticVarIn<VBase>, IStaticVarIn<VMid>
{
    public static string Which(VBase b) => $"TwiceIn.Base({b.Kind})";
    public static string Which(VMid m) => $"TwiceIn.Mid({m.Kind})";
}

class InheritBase : IStaticVarIn<VMid>
{
    public static string Which(VMid m) => $"InheritBase({m.Kind})";
}

class InheritDerived : InheritBase, IStaticVarIn<VBase>
{
    public static string Which(VBase b) => $"InheritDerived({b.Kind})";
}

class GenericHiddenBase : IStaticVarIn<VMid>
{
    public static string Which(VMid m) => $"GenericHiddenBase({m.Kind})";
}

class GenericHiddenDerived<T> : GenericHiddenBase, IStaticVarIn<T>
{
    public static string Which(T t) => $"GenericHiddenDerived<{typeof(T).Name}>({(t as VBase)?.Kind ?? "?"})";
}

interface IDefaultSub : IStaticVarIn<VBase>
{
    static string IStaticVarIn<VBase>.Which(VBase b) => $"IDefaultSub({b.Kind})";
}

interface IExplicitStaticSub : IStaticVarOut<VDerived>
{
    static VDerived IStaticVarOut<VDerived>.Make() => new VDerived();
}

class DefaultSubImpl : IDefaultSub { }

class OutImpl : IStaticVarOut<VDerived>
{
    public static VDerived Make() => new VDerived();
}

static class Calls
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string InvokeIn<T, U>(U arg) where T : IStaticVarIn<U> => T.Which(arg);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string InvokeDelegate<T, U>(U arg) where T : IStaticVarIn<U>
    {
        Func<U, string> fn = T.Which;
        return fn(arg);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string InvokeOut<T, U>() where T : IStaticVarOut<U> where U : VBase => T.Make().Kind;
}

class Program
{
    static void Main()
    {
        Console.WriteLine(Calls.InvokeIn<SimpleIn, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeIn<TwiceIn, VMid>(new VMid()));
        Console.WriteLine(Calls.InvokeIn<TwiceIn, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeIn<InheritDerived, VBase>(new VBase()));
        Console.WriteLine(Calls.InvokeIn<InheritDerived, VMid>(new VMid()));
        Console.WriteLine(Calls.InvokeIn<InheritDerived, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeIn<GenericHiddenDerived<VBase>, VMid>(new VMid()));
        Console.WriteLine(Calls.InvokeIn<GenericHiddenDerived<VDerived>, VMid>(new VMid()));
        Console.WriteLine(Calls.InvokeIn<DefaultSubImpl, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeIn<IDefaultSub, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeDelegate<SimpleIn, VDerived>(new VDerived()));
        Console.WriteLine(Calls.InvokeDelegate<InheritDerived, VMid>(new VMid()));
        Console.WriteLine(Calls.InvokeOut<OutImpl, VBase>());
        Console.WriteLine(Calls.InvokeOut<IExplicitStaticSub, VBase>());
    }
}
