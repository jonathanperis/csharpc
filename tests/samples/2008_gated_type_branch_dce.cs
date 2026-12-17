using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Exercises demand-driven gated dead-branch folding and re-lowering edge cases:
// - NullReferenceException preserved on o.GetType() == typeof(Never) / typeof(Never) == o.GetType()
// - Re-lowering when typeof(LateVisible) / new LateConstructed() appears later in the same method
// - Re-lowering when a type only becomes reflection-visible via custom attribute metadata
// - Generic MakeGenericType definitions un-gating closed instantiations
// - Shared generic is/typeof checks, pointer typeof, and IDynamicInterfaceCastable
class Program
{
    class Never1;
    class Never2;
    class Canary1;
    class LateVisible;
    class LateConstructed;
    class AttrOnlyType;
    class Maybe1<T>;
    class Maybe2<T, U>;
    class Atom1;

    class TypeHolderAttribute(Type t) : Attribute
    {
        public Type Held { get; } = t;
    }

    [TypeHolder(typeof(AttrOnlyType))]
    class AttrHost;

    interface IDynItf { int Value(); }

    [DynamicInterfaceCastableImplementation]
    interface IDynItfImpl : IDynItf
    {
        int IDynItf.Value() => 77;
    }

    class DynCastable : IDynamicInterfaceCastable
    {
        RuntimeTypeHandle IDynamicInterfaceCastable.GetInterfaceImplementation(RuntimeTypeHandle interfaceType) =>
            typeof(IDynItfImpl).TypeHandle;
        bool IDynamicInterfaceCastable.IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => true;
    }

    static volatile object? s_sink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? NullObj() => null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetAttrType() => typeof(AttrHost).GetCustomAttribute<TypeHolderAttribute>()!.Held;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetAtom1() => typeof(Atom1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetVoidPtr() => typeof(void*);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object MakeDyn() => new DynCastable();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SharedIs<T>(object o) => o is Maybe2<T, string>;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool SharedEq<T>(Type t) => t == typeof(Maybe2<T, string>);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CheckLateVisible(Type? t)
    {
        bool hit = false;
        if (t == typeof(LateVisible))
            hit = true;
        // Observed after the guarded branch in the same method: triggers re-lowering.
        if (Environment.GetEnvironmentVariable("__NONEXISTENT_CSHARPC_VAR__") != null)
            s_sink = typeof(LateVisible);
        return hit;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CheckLateConstructed(object? o)
    {
        bool hit = false;
        if (o is LateConstructed)
            hit = true;
        if (Environment.GetEnvironmentVariable("__NONEXISTENT_CSHARPC_VAR__") != null)
            s_sink = new LateConstructed();
        return hit;
    }

    [UnconditionalSuppressMessage("AotAnalysis", "IL3050", Justification = "Testing MakeGenericType gate")]
    static int Main()
    {
        // Null receiver side-effect preserved even when Never1/Never2 branch is folded.
        int nreCount = 0;
        try { if (NullObj()!.GetType() == typeof(Never1)) s_sink = new Canary1(); }
        catch (NullReferenceException) { nreCount++; }
        try { if (typeof(Never2) == NullObj()!.GetType()) s_sink = new Canary1(); }
        catch (NullReferenceException) { nreCount++; }
        Console.WriteLine($"nre={nreCount}");

        // Late visibility / construction in the same method must still match when passed in.
        Console.WriteLine($"late-vis={CheckLateVisible(typeof(LateVisible))},{CheckLateVisible(typeof(string))}");
        Console.WriteLine($"late-ctor={CheckLateConstructed(new LateConstructed())},{CheckLateConstructed(new object())}");

        // Custom attribute metadata visibility.
        Console.WriteLine($"attr-eq={GetAttrType() == typeof(AttrOnlyType)}");

        // MakeGenericType opens the gate for closed instantiations of the same generic definition.
        object made = Activator.CreateInstance(typeof(Maybe1<>).MakeGenericType(GetAtom1()))!;
        Console.WriteLine($"made-eq={made.GetType() == typeof(Maybe1<object>)},{made.GetType().Name}");

        // Shared generic checks, pointer typeof, and IDynamicInterfaceCastable.
        var m2 = new Maybe2<object, string>();
        Console.WriteLine($"shared={SharedIs<object>(m2)},{SharedEq<object>(typeof(Maybe2<object, string>))}");
        Console.WriteLine($"ptr={GetVoidPtr() == typeof(void*)}");
        Console.WriteLine($"dyn={(MakeDyn() is IDynItf d ? d.Value() : -1)}");
        return 0;
    }
}
