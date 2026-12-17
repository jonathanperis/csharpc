using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

// Per-delegate-type Delegate.Method / GetMethodInfo() reflection gating: only target methods bound to delegate
// types whose Method / GetMethodInfo() is actually queried keep reflection metadata, matching NativeAOT.
class Program
{
    delegate void ReflectedDel();
    delegate void UnreflectedDel();
    delegate void ReflectedGenericDel<T>();
    delegate void UnreflectedGenericDel<T>();
    delegate void GetMethodInfoDel();

    static class Targets
    {
        public static void M1() { }
        public static ReflectedDel Make1() => M1;

        public static void M2() { }
        public static UnreflectedDel Make2() => M2;

        public static void M3() { }
        public static ReflectedGenericDel<T> Make3<T>() => M3;

        public static void M4() { }
        public static UnreflectedGenericDel<T> Make4<T>() => M4;

        public static void M5() { }
        public static GetMethodInfoDel Make5() => M5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static MethodInfo ReadGenericMethod<T>() => Targets.Make3<T>().Method;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static UnreflectedGenericDel<T> MakeUnreflectedGeneric<T>() => Targets.Make4<T>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2070", Justification = "Testing trimmed nested lookup")]
    static Type? SecretNested(Type owner, string name) => owner.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public);

    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2075", Justification = "Testing per-delegate-type reflection gating")]
    static int Main()
    {
        Type t = SecretNested(typeof(Program), nameof(Targets))!;

        var d1 = Targets.Make1();
        var m1 = t.GetMethod(nameof(Targets.M1));
        Console.WriteLine($"m1-eq={d1.Method == m1}");

        var d2 = Targets.Make2();
        GC.KeepAlive(d2);
        Console.WriteLine($"m2-null={t.GetMethod(nameof(Targets.M2)) == null}");

        var m3Ref = ReadGenericMethod<string>();
        var m3 = t.GetMethod(nameof(Targets.M3));
        Console.WriteLine($"m3-eq={m3Ref == m3}");

        var d4 = MakeUnreflectedGeneric<string>();
        GC.KeepAlive(d4);
        Console.WriteLine($"m4-null={t.GetMethod(nameof(Targets.M4)) == null}");

        var d5 = Targets.Make5();
        var m5 = t.GetMethod(nameof(Targets.M5));
        Console.WriteLine($"m5-eq={d5.GetMethodInfo() == m5}");
        return 0;
    }
}
