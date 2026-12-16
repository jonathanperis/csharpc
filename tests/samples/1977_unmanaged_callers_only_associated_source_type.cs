#:property AllowUnsafeBlocks=true
// [UnmanagedCallersOnly(EntryPoint, AssociatedSourceType = ...)] on an executable without
// IlcExportUnmanagedEntrypoints must not expose symbols dynamically through NativeLibrary.GetMainProgramHandle,
// while direct delegate* calls and generic source-type helpers execute identically.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe class Program
{
    static void Main()
    {
        GC.KeepAlive(new UsedClass());
        GC.KeepAlive(CreateDynamic<Atom>());
        GC.KeepAlive(CreateDynamicMd<Atom>());
        GC.KeepAlive(CreateArray<ElemClass>());
        GC.KeepAlive(CreateTripleArray<ElemClass2>());
        GC.KeepAlive(typeof(ElemClass));
        GC.KeepAlive(typeof(ElemClass2));
        GC.KeepAlive(typeof(StructElem));

        IntPtr main = NativeLibrary.GetMainProgramHandle();
        foreach (var name in new[] { "uco_1977_uncond", "uco_1977_used", "uco_1977_dyn", "uco_1977_md", "uco_1977_arr", "uco_1977_jagged", "uco_1977_struct_arr", "uco_1977_unused" })
            Console.WriteLine($"{name}: exported={NativeLibrary.TryGetExport(main, name, out _)}");

        delegate* unmanaged<int> f1 = &Uncond;
        delegate* unmanaged<int> f2 = &Used;
        delegate* unmanaged<int> f3 = &Dyn;
        Console.WriteLine($"direct: {f1()} {f2()} {f3()}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object CreateDynamic<T>() where T : class => new GenericSource<T>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object CreateDynamicMd<T>() where T : class => new GenericSource<T>[1, 1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object CreateArray<T>() where T : class => new T[0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object CreateTripleArray<T>() where T : class => new T[0][][];

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_uncond")]
    static int Uncond() => 11;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_used", AssociatedSourceType = typeof(UsedClass))]
    static int Used() => 22;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_dyn", AssociatedSourceType = typeof(GenericSource<Atom>))]
    static int Dyn() => 33;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_md", AssociatedSourceType = typeof(GenericSource<Atom>[,]))]
    static int DynMd() => 44;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_arr", AssociatedSourceType = typeof(ElemClass[]))]
    static int ElemArr() => 55;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_jagged", AssociatedSourceType = typeof(ElemClass2[][][]))]
    static int ElemJagged() => 66;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_struct_arr", AssociatedSourceType = typeof(StructElem[]))]
    static int StructArr() => 77;

    [UnmanagedCallersOnly(EntryPoint = "uco_1977_unused", AssociatedSourceType = typeof(UnusedClass))]
    static int Unused() => 88;

    sealed class UsedClass;
    sealed class UnusedClass;
    sealed class ElemClass;
    sealed class ElemClass2;
    struct StructElem;
    public sealed class GenericSource<T>;
    public sealed class Atom;
}
