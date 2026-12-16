using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

class Tag1;
class Tag2;
class Tag3;
class Tag4;

class TypeAttr<T> : Attribute;
class SecondTypeAttr<T> : Attribute;
class MethodAttr<T> : Attribute;
class HelperMethodAttr<T> : Attribute;

class Helper
{
    [HelperMethodAttr<Tag4>]
    public static void Ping() { }
}

[TypeAttr<Tag1>]
class Program
{
    [UnconditionalSuppressMessage("Trimming", "IL2057", Justification = "Testing attribute type trimming")]
    static Type? FindType(string name) => Type.GetType(name);

    [MethodAttr<Tag2>]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Testing attribute trimming")]
    static void Main()
    {
        new SecondTarget();
        Console.WriteLine("MethodName=" + MethodBase.GetCurrentMethod()!.Name);
        Console.WriteLine("TypeAttr=" + (FindType("TypeAttr`1[Tag1]") != null));
        Console.WriteLine("SecondTypeAttr=" + (FindType("SecondTypeAttr`1[Tag3]") != null));
        Console.WriteLine("MethodAttr=" + (FindType("MethodAttr`1[Tag2]") != null));
        Console.WriteLine("HelperMethodAttr=" + (FindType("HelperMethodAttr`1[Tag4]") != null));
    }
}

[SecondTypeAttr<Tag3>]
class SecondTarget
{
    public SecondTarget() => Helper.Ping();
}
