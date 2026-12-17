using System;
using System.Runtime.CompilerServices;

class OnlyCheckedByIsInst { }
class ConstructedClass { }

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type? Lookup(string name) => Type.GetType(name, throwOnError: false);

    static void Main(string[] args)
    {
        object o = new ConstructedClass();
        if (o is OnlyCheckedByIsInst) Console.WriteLine("unexpected");
        Console.WriteLine("constructed=" + (Lookup(nameof(ConstructedClass)) != null));
        Console.WriteLine("isinstOnly=" + (Lookup(nameof(OnlyCheckedByIsInst)) != null));
    }
}
