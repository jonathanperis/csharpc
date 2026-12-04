// System.Type answers from the packed metadata: a 16-parameter variant delegate, nested generic types, generic parameters' positions,
// array ranks, interfaces (with and without method tables of their own), names of instantiations, MakeGenericType, and threads that
// ask for the same types first at the same time.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

interface IIn<in T> { }
interface IBoth<in A, out B> : IIn<A> { }
class Impl : IBoth<object, string>, IComparable<Impl> { public int CompareTo(Impl? other) => 0; }
class Outer<T> { public class Inner<U> { } public struct Plain { } }
enum Kind : short { A }
delegate void D16<in A1, in A2, in A3, in A4, in A5, in A6, in A7, in A8, in A9, in A10, in A11, in A12, in A13, in A14, in A15, in A16>();

class Program
{
    static string Names(IEnumerable<Type> types) => string.Join(" | ", types.Select(t => t.ToString()));

    static void Main()
    {
        var wide = typeof(D16<object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object>);
        var narrow = typeof(D16<string, object, object, object, object, object, object, object, object, object, object, object, object, object, object, string>);
        Console.WriteLine(narrow.IsAssignableFrom(wide) + " " + wide.IsAssignableFrom(narrow) + " " + wide.GetGenericArguments().Length);
        Console.WriteLine(typeof(IIn<string>).IsAssignableFrom(typeof(Impl)) + " " + typeof(IBoth<string, object>).IsAssignableFrom(typeof(Impl))
            + " " + typeof(IBoth<object, Impl>).IsAssignableFrom(typeof(Impl)));
        Console.WriteLine(Names(typeof(Impl).GetInterfaces()));
        Console.WriteLine(Names(typeof(string[]).GetInterfaces()));
        Console.WriteLine(Names(typeof(Outer<>.Inner<>).GetGenericArguments()) + " " + typeof(Outer<>.Inner<>).GetGenericArguments()[1].GenericParameterPosition);

        foreach (var type in new[] { typeof(Outer<int>.Inner<string>), typeof(Kind), typeof(Outer<string>.Plain),
            typeof(Dictionary<string, List<int>>), typeof(int[,,]), typeof(List<int>[]), typeof(int?), typeof(Impl) })
        {
            Console.WriteLine(type + " base=" + type.BaseType + " declaring=" + type.DeclaringType + " ns=" + type.Namespace + " name=" + type.Name
                + " generic=" + type.IsGenericType + " args=" + Names(type.GetGenericArguments()) + " element=" + type.GetElementType()
                + " rank=" + (type.IsArray ? type.GetArrayRank() : 0) + " enum=" + (type.IsEnum ? type.GetEnumUnderlyingType().ToString() : "-"));
            Console.WriteLine("  " + System.Text.RegularExpressions.Regex.Replace(type.FullName!, @", (System|\d)[^\]]*", ""));
            if (type.IsGenericType) Console.WriteLine("  definition " + type.GetGenericTypeDefinition() + " " + (type.GetGenericTypeDefinition() == type.GetGenericTypeDefinition()));
        }
        Console.WriteLine(typeof(List<>).MakeGenericType(typeof(int)) + " " + (typeof(List<>).MakeGenericType(typeof(int)) == typeof(List<int>)));
        _ = new Dictionary<string, List<int>>().Count + new Outer<int>.Inner<string>().GetHashCode() * 0;

        // First lookups racing: every thread sees the same Type objects.
        var results = new Type?[8][];
        var go = new ManualResetEventSlim();
        Type?[] Ask() => [typeof(HashSet<long>).BaseType, typeof(SortedList<byte, char>).GetGenericTypeDefinition(), typeof(Queue<Impl>).GetGenericArguments()[0],
            typeof(Stack<short>).GetInterfaces()[0], typeof(LinkedList<float>).BaseType];
        if (OperatingSystem.IsWasi()) for (int i = 0; i < results.Length; i++) results[i] = Ask(); // no threads there
        else
        {
            var threads = Enumerable.Range(0, results.Length).Select(i => new Thread(() => { go.Wait(); results[i] = Ask(); })).ToList();
            threads.ForEach(t => t.Start());
            go.Set();
            threads.ForEach(t => t.Join());
        }
        Console.WriteLine(results.All(r => r.SequenceEqual(results[0])) + " " + Names(results[0]!));
    }
}
