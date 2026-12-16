using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

interface IVirt
{
    int Compute();
}

class Program : IVirt
{
    public Program()
    {
        var dmi = DiagnosticMethodInfo.Create(new StackFrame());
        Console.WriteLine($"ctor frame: {dmi?.Name}|{dmi?.DeclaringTypeName}|hasAsm={!string.IsNullOrEmpty(dmi?.DeclaringAssemblyName)}");
    }

    public virtual int Compute() => 7;

    static void Main()
    {
        _ = new Program();

        var st = Outer<int>.Inner.Capture();
        for (int i = 0; i < 4; i++)
        {
            var dmi = DiagnosticMethodInfo.Create(st.GetFrame(i)!);
            Console.WriteLine($"frame[{i}]: {dmi?.Name}|{dmi?.DeclaringTypeName}");
        }

        PrintDel("static", (Func<int>)StaticTarget);
        PrintDel("instance", (Func<int>)new Program().Compute);
        PrintDel("iface", (Func<int>)((IVirt)new Program()).Compute);

        DelStruct ds = default;
        PrintDel("struct", (Func<int>)ds.InstanceMethod);
        PrintDel("structGen", (Func<int>)ds.InstanceGeneric<string>);

        DelGenericStruct<int> dgi = default;
        PrintDel("gstructInt", (Func<int>)dgi.InstanceMethod);
        PrintDel("gstructIntGen", (Func<int>)dgi.InstanceGeneric<object>);

        DelGenericStruct<object> dgo = default;
        PrintDel("gstructObj", (Func<int>)dgo.InstanceMethod);
        PrintDel("gstructObjGen", (Func<int>)dgo.InstanceGeneric<int>);

        Func<int> multi = StaticTarget;
        multi += SecondaryTarget;
        PrintDel("multi", multi);

        try { _ = DiagnosticMethodInfo.Create((Delegate)null!); }
        catch (ArgumentNullException) { Console.WriteLine("null delegate threw ArgumentNullException"); }

        try { _ = DiagnosticMethodInfo.Create((StackFrame)null!); }
        catch (ArgumentNullException) { Console.WriteLine("null frame threw ArgumentNullException"); }

        Console.WriteLine("pastEnd frame dmi=" + (DiagnosticMethodInfo.Create(new StackFrame(9999)) == null));
    }

    static void PrintDel(string label, Delegate d)
    {
        var dmi = DiagnosticMethodInfo.Create(d);
        Console.WriteLine($"{label}: {dmi?.Name}|{dmi?.DeclaringTypeName}|hasAsm={!string.IsNullOrEmpty(dmi?.DeclaringAssemblyName)}");
    }

    static int StaticTarget() => 1;
    static int SecondaryTarget() => 2;

    class Outer<T>
    {
        public class Inner
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static StackTrace Capture() => CaptureGeneric<string>();

            [MethodImpl(MethodImplOptions.NoInlining)]
            static StackTrace CaptureGeneric<U>() => CaptureLeaf();

            [MethodImpl(MethodImplOptions.NoInlining)]
            static StackTrace CaptureLeaf() => new StackTrace();
        }
    }

    struct DelStruct
    {
        public int InstanceMethod() => 1;
        public int InstanceGeneric<U>() => 2;
    }

    struct DelGenericStruct<T>
    {
        public int InstanceMethod() => 3;
        public int InstanceGeneric<U>() => 4;
    }
}
