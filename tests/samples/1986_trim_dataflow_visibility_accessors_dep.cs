using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

#nullable enable

// Verifies BindingFlags visibility scoping on Type lookups, keeping both accessors
// of a kept property, and signature-filtered [DynamicDependency] on closed,
// open generic, and local methods.
class Program
{
    class VisTarget
    {
        public VisTarget() { }
        private VisTarget(int x) { }
        public void PubMethod() { }
        private void PrivMethod() { }
    }

    class PropHost
    {
        public int TestProperty { get; private set; }
    }

    class OverloadHost
    {
        public static string Pick(int x) => $"int:{x}";
        public static string Pick(string s) => $"str:{s}";
        public static void Unused() { }
    }

    class OpenHost<T>
    {
        public static void KeepInt(int x) { }
        public static void DropString(string s) { }
    }

    [DynamicDependency("Pick(System.Int32)", typeof(OverloadHost))]
    [DynamicDependency("KeepInt(System.Int32)", typeof(OpenHost<>))]
    static void WithDeps()
    {
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(VisTarget))]
        static void LocalDep() { }
        LocalDep();
    }

    static int Main()
    {
        WithDeps();

        // GetConstructor(Type[]) defaults to Public only; local dependency also keeps PublicConstructors.
        var pubCtor = typeof(VisTarget).GetConstructor(Type.EmptyTypes);
        Console.WriteLine($"pub-ctor={pubCtor != null}");

        var pubMethods = typeof(VisTarget).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Console.WriteLine($"vis-pub-methods={pubMethods.Length}");

        // Lookup by property name keeps both public getter and private setter accessors as methods.
        var prop = typeof(PropHost).GetProperty("TestProperty");
        var accessorPub = typeof(PropHost).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var accessorAll = typeof(PropHost).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Console.WriteLine($"prop={prop != null} pub-acc={accessorPub.Length} all-acc={accessorAll.Length}");

        var picked = typeof(OverloadHost).GetMethod("Pick", BindingFlags.Public | BindingFlags.Static, [typeof(int)]);
        Console.WriteLine($"dep-pick={picked?.Invoke(null, [9])}");

        var openKept = typeof(OpenHost<>).GetMethod("KeepInt", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Console.WriteLine($"dep-open={openKept != null}");
        return 0;
    }
}
