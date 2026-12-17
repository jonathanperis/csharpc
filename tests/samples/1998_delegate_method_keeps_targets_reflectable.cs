// Once the program reads Delegate.Method (GetMethodInfo), the target methods of its delegates keep reflection
// metadata, an instance method of a struct receiver included (NativeAOT, NAME.aot, is the oracle).
#nullable disable
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

class Program
{
    struct DelStruct
    {
        public void InstanceMethod() { }
        public void InstanceGenericMethod<T>() { }
    }

    struct DelStruct<T>
    {
        public void InstanceMethod() { }
        public void InstanceGenericMethod<U>() { }
    }

    class DelClass
    {
        public void InstanceMethod() { }
        public static void StaticMethod() { }
        public static void Unused() { }
    }

    [UnconditionalSuppressMessage("", "IL2070")]
    static bool HasReflectionMetadata(Type t, string name)
        => t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance) != null;

    [UnconditionalSuppressMessage("", "IL2070")]
    static int CountMethods(Type t)
        => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length;

    static void Report(string label, Action del, bool target)
    {
        var dmi = DiagnosticMethodInfo.Create(del);
        Type owner = target ? del.Target.GetType() : typeof(DelClass);
        Console.WriteLine($"{label}: stack trace name={dmi?.Name} reflection metadata={HasReflectionMetadata(owner, dmi?.Name ?? "")}");
    }

    static void Main()
    {
        DelStruct s;
        DelStruct<int> si;
        DelStruct<object> so;
        Report("struct method", s.InstanceMethod, true);
        Report("struct generic method <int>", s.InstanceGenericMethod<int>, true);
        Report("struct generic method <object>", s.InstanceGenericMethod<object>, true);
        Report("generic struct method", si.InstanceMethod, true);
        Report("generic struct generic method <int>", si.InstanceGenericMethod<int>, true);
        Report("generic struct generic method <object>", so.InstanceGenericMethod<object>, true);

        // Delegate.Method over a class keeps its target reflectable (and only its targets).
        Action instance = new DelClass().InstanceMethod;
        Action @static = DelClass.StaticMethod;
        Console.WriteLine($"class method: {instance.GetMethodInfo().Name}");
        Console.WriteLine($"static method: {@static.GetMethodInfo().Name}");
        DelClass.Unused();
        Console.WriteLine($"DelClass methods={CountMethods(typeof(DelClass))}");
        Console.WriteLine($"DelStruct methods={CountMethods(typeof(DelStruct))}");
        Console.WriteLine("done");
    }
}
