#nullable enable
using System;
using System.Reflection;

[AttributeUsage(AttributeTargets.Class)]
class BaseAttr : Attribute
{
    public int BaseField;
    public string? BaseProp { get; set; }
}

[AttributeUsage(AttributeTargets.Class)]
class DerivedAttr : BaseAttr { }

[DerivedAttr(BaseField = 42, BaseProp = "hi")]
class Decorated { }

class NullableIface : IEquatable<string?>
{
    public string? Name;
    public bool Equals(string? other) => Name == other;
    public override bool Equals(object? obj) => obj is string s ? Equals(s) : ReferenceEquals(this, obj);
    public override int GetHashCode() => Name?.GetHashCode() ?? 0;
}

class OuterNonGeneric
{
    public class Inner
    {
        public string? Value;
    }
}

public static class Program
{
    public static void Main()
    {
        // H4: inherited named fields/properties on custom attributes
        foreach (var cad in typeof(Decorated).GetCustomAttributesData())
        {
            if (cad.AttributeType != typeof(DerivedAttr)) continue;
            foreach (var arg in cad.NamedArguments)
                Console.WriteLine($"attr {arg.MemberName} isField={arg.IsField} val={arg.TypedValue.Value}");
        }

        // H8 / H12: nullable context on interface implementation & nested non-generic type
        var ctx = new NullabilityInfoContext();
        var nameField = typeof(NullableIface).GetField("Name")!;
        Console.WriteLine($"iface_name={ctx.Create(nameField).ReadState}");

        var innerVal = typeof(OuterNonGeneric.Inner).GetField("Value")!;
        Console.WriteLine($"inner_val={ctx.Create(innerVal).ReadState}");

        // H7: unconstructed concrete class typeof() check
        Console.WriteLine($"unconstructed_name={typeof(UnconstructedOnly).Name}");
    }
}

class UnconstructedOnly { }
