using System;
using System.Reflection;

// Regression for #718: non-unnamed_addr globals (such as csrt.typeparam.* generic
// parameter descriptors and method tables) carry pointer identity and must be listed
// in .llvm_addrsig so lld --icf=safe does not fold byte-identical read-only globals
// across distinct generic definitions (e.g. A<T> vs B<T> where T : new()).
interface IBox<T> { }
class Unconstrained<T> : IBox<T> { }
class Constrained<T> : IBox<T> where T : new() { }

class Program
{
    static void Main()
    {
        var t1 = typeof(IBox<>).GetGenericArguments()[0];
        var t2 = typeof(Unconstrained<>).GetGenericArguments()[0];
        var t3 = typeof(Constrained<>).GetGenericArguments()[0];
        Console.WriteLine(t1 == t2);
        Console.WriteLine(t1 == t3);
        Console.WriteLine(t2 == t3);
        Console.WriteLine(t1.GenericParameterAttributes);
        Console.WriteLine(t2.GenericParameterAttributes);
        Console.WriteLine(t3.GenericParameterAttributes);
    }
}
