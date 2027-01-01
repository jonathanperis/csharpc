// Generic variance through deeply nested type arguments: IEnumerable<...<string>...> six and more levels
// deep is an IEnumerable<...<object>...> of the same shape, as the CLR decides at any depth; nested
// covariant arrays too.
using System;
using System.Collections.Generic;

static class Program
{
    static IEnumerable<T> One<T>(T value) { yield return value; }

    static void Main()
    {
        object d1 = One("s");
        object d2 = One(One("s"));
        object d4 = One(One(One(One("s"))));
        object d6 = One(One(One(One(One(One("s"))))));
        object d8 = One(One(One(One(One(One(One(One("s"))))))));
        Console.WriteLine(d1 is IEnumerable<object>);
        Console.WriteLine(d2 is IEnumerable<IEnumerable<object>>);
        Console.WriteLine(d4 is IEnumerable<IEnumerable<IEnumerable<IEnumerable<object>>>>);
        Console.WriteLine(d6 is IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<object>>>>>>);
        Console.WriteLine(d8 is IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<object>>>>>>>>);
        Console.WriteLine(d6 is IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<IEnumerable<int>>>>>>);

        Func<Func<Func<Func<Func<Func<string>>>>>> f6 = () => () => () => () => () => () => "x";
        object of6 = f6;
        Console.WriteLine(of6 is Func<Func<Func<Func<Func<Func<object>>>>>>);

        object jagged = new string[1][][][][][][][][][];
        Console.WriteLine(jagged is object[][][][][][][][][][]);
        Console.WriteLine(jagged is IEnumerable<object[][][][][][][][][]>);
    }
}
