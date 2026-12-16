using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

interface IPlain
{
    string GetValue();
}

interface IVarIn<in T>
{
    string Describe();
}

class Animal { }
class Dog : Animal { }

[DynamicInterfaceCastableImplementation]
interface IPlainDirectImpl : IPlain
{
    string IPlain.GetValue() => "direct";
}

interface IPlainBaseImpl : IPlain
{
    string IPlain.GetValue() => "indirect-base";
}

[DynamicInterfaceCastableImplementation]
interface IPlainIndirectImpl : IPlainBaseImpl { }

[DynamicInterfaceCastableImplementation]
interface IPlainGenericImpl<T> : IPlain
{
    string IPlain.GetValue() => typeof(T).Name;
}

interface IPlainMissingAttr : IPlain
{
    string IPlain.GetValue() => "missing-attr";
}

[DynamicInterfaceCastableImplementation]
interface IVarInBaseImpl : IVarIn<Animal>
{
    string IVarIn<Animal>.Describe() => "var-animal";
}

sealed class DummyNonInterface { }

sealed class CustomCastException : Exception
{
    public CustomCastException(string message) : base(message) { }
}

class CastableHost<TInterface, TImpl> : IDynamicInterfaceCastable
{
    RuntimeTypeHandle IDynamicInterfaceCastable.GetInterfaceImplementation(RuntimeTypeHandle interfaceType)
        => interfaceType.Equals(typeof(TInterface).TypeHandle) ? typeof(TImpl).TypeHandle : default;

    bool IDynamicInterfaceCastable.IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented)
        => interfaceType.Equals(typeof(TInterface).TypeHandle);
}

class ToggleCastable : IDynamicInterfaceCastable
{
    private readonly bool _allow;
    public int IsImplCalls;
    public bool LastThrowFlag;

    public ToggleCastable(bool allow) => _allow = allow;

    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => typeof(IPlainDirectImpl).TypeHandle;

    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented)
    {
        IsImplCalls++;
        LastThrowFlag = throwIfNotImplemented;
        if (!_allow && throwIfNotImplemented)
            throw new CustomCastException("rejected");
        return _allow;
    }
}

class DefaultHandleCastable : IDynamicInterfaceCastable
{
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => default;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => true;
}

struct CastableStruct : IDynamicInterfaceCastable
{
    private readonly bool _allow;
    public CastableStruct(bool allow) => _allow = allow;
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => typeof(IPlainDirectImpl).TypeHandle;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => _allow;
}

[AttributeUsage(AttributeTargets.Interface)]
sealed class ImplTypeAttribute : Attribute
{
    public Type ImplType { get; }
    public ImplTypeAttribute(Type t) => ImplType = t;
}

[ImplType(typeof(IAttrGenericImpl<int>))]
interface IAttrTarget
{
    int Count();
}

[DynamicInterfaceCastableImplementation]
interface IAttrGenericImpl<T> : IAttrTarget
{
    int IAttrTarget.Count() => typeof(T).Name.Length;
}

class AttributeCastable : IDynamicInterfaceCastable
{
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType)
        => Type.GetTypeFromHandle(interfaceType)!.GetCustomAttribute<ImplTypeAttribute>()!.ImplType.TypeHandle;

    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented)
        => Type.GetTypeFromHandle(interfaceType)!.IsDefined(typeof(ImplTypeAttribute));
}

class Tag { }

static class Helpers
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool CheckIEnumerable(object o) => o is IEnumerable<object>;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool CheckStruct(CastableStruct s) => s is IPlain;
}

class Program
{
    static void Main()
    {
        Console.WriteLine(((IPlain)new CastableHost<IPlain, IPlainDirectImpl>()).GetValue());
        Console.WriteLine(((IPlain)new CastableHost<IPlain, IPlainIndirectImpl>()).GetValue());
        Console.WriteLine(((IPlain)new CastableHost<IPlain, IPlainGenericImpl<int>>()).GetValue());
        Console.WriteLine(((IPlain)new CastableHost<IPlain, IPlainGenericImpl<Tag>>()).GetValue());
        Console.WriteLine(((IVarIn<Dog>)new CastableHost<IVarIn<Dog>, IVarInBaseImpl>()).Describe());
        Console.WriteLine(((IAttrTarget)new AttributeCastable()).Count());

        try
        {
            ((IPlain)new CastableHost<IPlain, IPlainMissingAttr>()).GetValue();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"missing-attr:{ex.GetType().FullName}");
        }

        try
        {
            ((IPlain)new CastableHost<IPlain, DummyNonInterface>()).GetValue();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"non-iface:{ex.GetType().FullName}");
        }

        try
        {
            ((IPlain)new DefaultHandleCastable()).GetValue();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"default-handle:{ex.GetType().FullName}");
        }

        var tTrue = new ToggleCastable(true);
        var tFalse = new ToggleCastable(false);
        Console.WriteLine($"toggle-is:{Helpers.CheckIEnumerable(tTrue)},{Helpers.CheckIEnumerable(tFalse)},{Helpers.CheckIEnumerable(tTrue)},{Helpers.CheckIEnumerable(tFalse)}");
        Console.WriteLine($"isinstanceof:{typeof(IPlain).IsInstanceOfType(tTrue)},{typeof(IPlain).IsInstanceOfType(tFalse)}");

        try
        {
            _ = (IPlain)tFalse;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"cast-false:{ex.GetType().FullName}:{tFalse.LastThrowFlag}:{tFalse.IsImplCalls}");
        }

        Console.WriteLine($"struct-is:{Helpers.CheckStruct(new CastableStruct(true))},{Helpers.CheckStruct(new CastableStruct(false))}");
        try
        {
            _ = (IPlain)(object)new CastableStruct(true);
            Console.WriteLine("struct-cast:unexpected");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"struct-cast:{ex.GetType().FullName}");
        }
    }
}
