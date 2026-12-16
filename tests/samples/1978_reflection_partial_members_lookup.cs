// Reflection lookups across GetMembers(All), nested types, properties, events, fields, and assembly-qualified Type.GetType.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

class ReflectionSubject
{
    public static int MethodAlpha() => 1;
    public static int MethodBeta(int x) => x + 2;
    public int FieldValue = 10;
    public int PropertyValue { get; set; } = 20;
    public event EventHandler? Changed { add { } remove { } }

    public class KeptNested { public static int V => 5; }
    private class PrivateNested { }
}

class Program
{
    static void Inspect([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type target)
    {
        var names = target.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.MemberType != MemberTypes.NestedType)
            .Select(m => $"{m.MemberType}:{m.Name}")
            .OrderBy(s => s, StringComparer.Ordinal);
        Console.WriteLine(string.Join(",", names));
        Console.WriteLine($"nested-public={target.GetNestedType(nameof(ReflectionSubject.KeptNested), BindingFlags.Public | BindingFlags.NonPublic) != null}");
        Console.WriteLine($"nested-private={target.GetNestedType("PrivateNested", BindingFlags.NonPublic) != null}");
        Console.WriteLine($"nested-missing={target.GetNestedType("DoesNotExist", BindingFlags.Public | BindingFlags.NonPublic) == null}");
    }

    static void Main()
    {
        Inspect(typeof(ReflectionSubject));
        Console.WriteLine($"by-name-qualified={Type.GetType("System.Int32, System.Runtime") == typeof(int)}");
        Console.WriteLine($"by-name-missing={Type.GetType("MissingType_1978, MissingAsm") == null}");
        var subj = new ReflectionSubject();
        subj.PropertyValue = 33;
        Console.WriteLine($"vals={subj.FieldValue},{subj.PropertyValue},{ReflectionSubject.MethodAlpha()},{ReflectionSubject.MethodBeta(4)}");
    }
}
