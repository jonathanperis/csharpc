// Function-pointer Type reflection: typeof(delegate*<...>) with ref/in/out,
// unmanaged calling conventions, generic substitutions, 1D/MD arrays, Type metadata
// properties/methods, and reflecting methods with function-pointer array parameters.
#nullable disable
#:property AllowUnsafeBlocks=true
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

unsafe class Program
{
    static void Describe(string label, Type t)
    {
        Console.WriteLine($"{label}: fn={t.IsFunctionPointer} unm={t.IsUnmanagedFunctionPointer} ret={t.GetFunctionPointerReturnType()}");
        var ps = t.GetFunctionPointerParameterTypes();
        Console.Write($"  params({ps.Length}):");
        foreach (var p in ps) Console.Write($" {p}");
        Console.WriteLine();
        var ccs = t.GetFunctionPointerCallingConventions();
        Array.Sort(ccs, (a, b) => string.CompareOrdinal(a.FullName, b.FullName));
        Console.Write($"  cc({ccs.Length}):");
        foreach (var cc in ccs) Console.Write($" {cc.Name}");
        Console.WriteLine();
    }

    static void DescribeGeneric<T>(string label)
    {
        Describe(label, typeof(delegate*<T, T[], T[,], ref T>));
    }

    static string TakeStdcall(delegate* unmanaged[Stdcall]<void>[] arr) => $"stdcall:{arr.Length}";
    static string TakeCdecl(delegate* unmanaged[Cdecl]<void>[] arr) => $"cdecl:{arr.Length}";

    static void ExpectInvalidOp(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: no exception");
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine($"{label}: InvalidOperationException");
        }
    }

    static void Main()
    {
        Describe("managed", typeof(delegate*<int, string>));
        Describe("void", typeof(delegate*<void>));
        Describe("byref", typeof(delegate*<ref int, out long, in short, ref readonly byte>));
        Describe("unmanaged-default", typeof(delegate* unmanaged<int, void>));
        Describe("unmanaged-stdcall", typeof(delegate* unmanaged[Stdcall]<int, void>));
        Describe("unmanaged-cdecl-nogc", typeof(delegate* unmanaged[Cdecl, SuppressGCTransition]<int>));
        DescribeGeneric<string>("generic-string");
        DescribeGeneric<int>("generic-int");

        // Function pointer equality
        Console.WriteLine($"same={typeof(delegate*<int, void>) == typeof(delegate*<int, void>)}");
        Console.WriteLine($"diff-ret={typeof(delegate*<int, void>) == typeof(delegate*<int, int>)}");
        Console.WriteLine($"diff-cc={typeof(delegate* unmanaged[Stdcall]<void>) == typeof(delegate* unmanaged[Cdecl]<void>)}");

        // Non-function-pointer Type behavior
        Type intType = typeof(int);
        Console.WriteLine($"int: fn={intType.IsFunctionPointer} unm={intType.IsUnmanagedFunctionPointer}");
        ExpectInvalidOp("int.Ret", () => _ = intType.GetFunctionPointerReturnType());
        ExpectInvalidOp("int.Params", () => _ = intType.GetFunctionPointerParameterTypes());
        ExpectInvalidOp("int.CC", () => _ = intType.GetFunctionPointerCallingConventions());

        // Invoking reflected methods whose parameters are arrays of unmanaged function pointers
        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic;
        var mStd = typeof(Program).GetMethod(nameof(TakeStdcall), S);
        var mCde = typeof(Program).GetMethod(nameof(TakeCdecl), S);
        Console.WriteLine(mStd.Invoke(null, [new delegate* unmanaged[Stdcall]<void>[2]]));
        Console.WriteLine(mCde.Invoke(null, [new delegate* unmanaged[Cdecl]<void>[3]]));
    }
}
