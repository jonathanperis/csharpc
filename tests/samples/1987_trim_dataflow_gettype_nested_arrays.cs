using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

#nullable enable

// Verifies object.GetType() allocated-hierarchy dataflow, GetNestedType visibility
// for nested types reached via typeof / literal GetNestedType vs untouched siblings,
// and array metadata (omitting inherited static properties such as Array.MaxLength).
class Program
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicMethods)]
    interface IAnnotated
    {
    }

    class BaseAnnotated : IAnnotated
    {
        private int BaseSecret() => 11;
    }

    class AllocatedDerived : BaseAnnotated
    {
        private int DerivedSecret() => 22;
    }

    class NestedOwner
    {
        public class KeptViaTypeof { }
        public class KeptByLiteralName { }
        public class NeverTouched { }
    }

    static Type ReadType(IAnnotated obj) => obj.GetType();

    [MethodImpl(MethodImplOptions.NoInlining)]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Testing trimmed GetNestedType lookup parity")]
    static Type? SecretNested(Type owner, string name) =>
        owner.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);

    static int Main()
    {
        IAnnotated instance = new AllocatedDerived();
        _ = ReadType(instance);

        const BindingFlags PrivateInst = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        Console.WriteLine($"base-methods={typeof(BaseAnnotated).GetMethods(PrivateInst).Length}");
        Console.WriteLine($"derived-methods={typeof(AllocatedDerived).GetMethods(PrivateInst).Length}");

        GC.KeepAlive(typeof(NestedOwner.KeptViaTypeof));
        Console.WriteLine($"nested-kept={SecretNested(typeof(NestedOwner), "KeptViaTypeof") != null}");
        Console.WriteLine($"nested-byname={typeof(NestedOwner).GetNestedType("KeptByLiteralName", BindingFlags.Public | BindingFlags.NonPublic) != null}");
        Console.WriteLine($"nested-untouched={SecretNested(typeof(NestedOwner), "NeverTouched") != null}");

        Console.WriteLine($"arr-props={typeof(int[]).GetProperties().Length}");
        Console.WriteLine($"arr-props-declared={typeof(int[]).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Length}");
        Console.WriteLine($"arr-ctors={typeof(int[]).GetConstructors().Length}");
        Console.WriteLine($"arr-methods-declared={typeof(int[]).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Length}");
        Console.WriteLine($"mdarr-ctors={typeof(int[,]).GetConstructors().Length}");
        return 0;
    }
}
