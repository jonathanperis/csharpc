#:property AllowUnsafeBlocks=true
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// System.Runtime.InteropServices.TypeMapping (external + proxy maps, conditional trim targets incl. 1D/2D/pointer arrays
// and shared generics), RuntimeHelpers.GetUninitializedObject on unconstructed vs struct types, generic nested types in
// GetNestedType, and typeof equality not leaking reflection visibility.
[assembly: TypeMap<Program.Group>("uncond", typeof(Program.UncondTarget))]
[assembly: TypeMap<Program.Group>("cond-kept", typeof(Program.CondKeptTarget), typeof(Program.TrimKept))]
[assembly: TypeMap<Program.Group>("cond-dropped", typeof(Program.CondDroppedTarget), typeof(Program.TrimDropped))]
[assembly: TypeMap<Program.Group>("arr-1d-kept", typeof(Program.Arr1dKeptTarget), typeof(Program.ArrElem1[]))]
[assembly: TypeMap<Program.Group>("arr-1d-dropped", typeof(Program.Arr1dDroppedTarget), typeof(Program.ArrElem2[]))]
[assembly: TypeMap<Program.Group>("arr-2d-kept", typeof(Program.Arr2dKeptTarget), typeof(Program.ArrElem3[,]))]
[assembly: TypeMap<Program.Group>("arr-ptr-kept", typeof(Program.ArrPtrKeptTarget), typeof(Program.ArrElem4*[]))]
[assembly: TypeMapAssociation<Program.Group>(typeof(Program.ProxySrcKept), typeof(Program.ProxyKept))]
[assembly: TypeMapAssociation<Program.Group>(typeof(Program.ProxySrcDropped), typeof(Program.ProxyDropped))]

class Program
{
    internal class Group;
    internal class UncondTarget;
    internal class CondKeptTarget;
    internal class CondDroppedTarget;
    internal class TrimKept;
    internal class TrimDropped;
    public struct ArrElem1;
    public struct ArrElem2;
    public struct ArrElem3;
    public struct ArrElem4;
    internal class Arr1dKeptTarget;
    internal class Arr1dDroppedTarget;
    internal class Arr2dKeptTarget;
    internal class ArrPtrKeptTarget;
    internal class ProxySrcKept;
    internal class ProxyKept;
    internal class ProxySrcDropped;
    internal class ProxyDropped;

    class EqNever;
    class GenNotPresent<T>;
    class GenPresent<T>;
    struct BoxedViaTypeof { public override string ToString() => "BoxedViaTypeof"; }
    struct BoxedViaGenericTypeof<T> { public override string ToString() => "BoxedViaGenericTypeof"; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Unknown() => null!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type UnknownType() => null!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Consume(object o) { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type TypeOfT<T>() => typeof(T);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsGenNotPresent(object o) => o is GenNotPresent<object>;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool EqGenNotPresent(object o) => o.GetType() == typeof(GenNotPresent<object>);

    [MethodImpl(MethodImplOptions.NoInlining)]
    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2070", Justification = "Testing trimmed nested visibility")]
    static bool HasNested(Type owner, string name) => owner.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public) != null;

    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2067", Justification = "Testing GetUninitializedObject parity")]
    static bool UninitThrowsNotSupported(Type t)
    {
        try
        {
            RuntimeHelpers.GetUninitializedObject(t);
            return false;
        }
        catch (NotSupportedException)
        {
            return true;
        }
    }

    static unsafe void TouchTargets()
    {
        if (Unknown() is TrimKept) Console.WriteLine("unexpected");
        Consume(new ArrElem1[1]);
        if (Unknown() is ArrElem2) Console.WriteLine("unexpected"); // element reachable, ArrElem2[] unreachable
        Consume(new ArrElem3[1, 1]);
        Consume(new ArrElem4*[1]);
        Consume(new ProxySrcKept());
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Testing TypeMapping")]
    static int Main()
    {
        TouchTargets();

        var ext = TypeMapping.GetOrCreateExternalTypeMapping<Group>();
        foreach (var k in new[] { "uncond", "cond-kept", "cond-dropped", "arr-1d-kept", "arr-1d-dropped", "arr-2d-kept", "arr-ptr-kept", "missing" })
        {
            if (ext.TryGetValue(k, out var t))
                Console.WriteLine($"ext[{k}]={t.Name} uninitNotSup={UninitThrowsNotSupported(t)}");
            else
                Console.WriteLine($"ext[{k}]=missing");
        }

        try { _ = ext["missing"]; Console.WriteLine("indexer=no-throw"); }
        catch (KeyNotFoundException) { Console.WriteLine("indexer=KeyNotFoundException"); }

        try { _ = ext.Count; Console.WriteLine("count=no-throw"); }
        catch (NotSupportedException) { Console.WriteLine("count=NotSupportedException"); }

        var proxy = TypeMapping.GetOrCreateProxyTypeMapping<Group>();
        Console.WriteLine($"proxy[kept]={proxy[typeof(ProxySrcKept)].Name} uninitNotSup={UninitThrowsNotSupported(proxy[typeof(ProxySrcKept)])}");
        Console.WriteLine($"proxy[dropped]={proxy.TryGetValue(typeof(ProxySrcDropped), out _)}");
        Console.WriteLine($"nested-proxy-kept={HasNested(typeof(Program), nameof(ProxyKept))} nested-proxy-dropped={HasNested(typeof(Program), nameof(ProxyDropped))}");

        // typeof(struct) and generic typeof(S<T>) are implicitly constructible via GetUninitializedObject.
        Console.WriteLine($"struct-uninit={RuntimeHelpers.GetUninitializedObject(typeof(BoxedViaTypeof))}");
        Console.WriteLine($"gen-struct-uninit={RuntimeHelpers.GetUninitializedObject(TypeOfT<BoxedViaGenericTypeof<object>>())}");

        // t == typeof(EqNever) and o is / o.GetType() == typeof(GenNotPresent<object>) do not expose nested types.
        Console.WriteLine($"eq-never={UnknownType() == typeof(EqNever)} nested-eq-never={HasNested(typeof(Program), nameof(EqNever))}");
        Console.WriteLine($"gen-checks={IsGenNotPresent(new object())},{EqGenNotPresent(new object())}");
        Consume(new GenPresent<object>());
        Console.WriteLine($"nested-gen-notpresent={HasNested(typeof(Program), "GenNotPresent`1")} nested-gen-present={HasNested(typeof(Program), "GenPresent`1")}");
        return 0;
    }
}
