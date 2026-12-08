// System.Type answers from the packed metadata: a 16-parameter variant delegate, nested generic types, generic parameters' positions,
// array ranks, interfaces (with and without method tables of their own), names of instantiations, MakeGenericType, and threads that
// ask for the same types first at the same time.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

interface IIn<in T> { }
interface IBoth<in A, out B> : IIn<A> { }
class Impl : IBoth<object, string>, IComparable<Impl> { public int CompareTo(Impl? other) => 0; }
class Outer<T> { public class Inner<U> { } public struct Plain { } }
enum Kind : short { A }
class SynthInternal { }
public class SynthPublic { }
delegate void D16<in A1, in A2, in A3, in A4, in A5, in A6, in A7, in A8, in A9, in A10, in A11, in A12, in A13, in A14, in A15, in A16>();

class Program
{
    static string Names(IEnumerable<Type> types) => string.Join(" | ", types.Select(t => t.ToString()));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Flags(Type t) => string.Join("", new[]
    {
        t.IsClass, t.IsValueType, t.IsEnum, t.IsArray, t.IsSZArray, t.IsVariableBoundArray,
        t.IsPrimitive, t.IsAbstract, t.IsSealed, t.IsInterface, t.IsPublic, t.IsNotPublic,
        t.IsNested, t.IsVisible, t.IsGenericType, t.IsGenericTypeDefinition, t.IsConstructedGenericType,
        t.IsGenericParameter, t.ContainsGenericParameters, t.IsPointer, t.IsByRef, t.HasElementType, t.IsSerializable,
    }.Select(b => b ? "1" : "0"));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CallIsGenericType(Type? t) => t!.IsGenericType;

    static void Main()
    {
        // Exercise csrt_type_flag before unpacking (t->info == null), via cached t->flags, and after unpacking (t->info != null).
        var described = new[]
        {
            typeof(List<int>), typeof(int), typeof(int[]), typeof(int[,,]), typeof(int*),
            typeof(Kind), typeof(Outer<>.Inner<>), typeof(Outer<int>.Inner<string>), typeof(int?), typeof(Impl)
        };
        var synthesized = new[]
        {
            typeof(SynthInternal).MakeArrayType(),
            typeof(SynthPublic).MakeArrayType(),
            typeof(int).MakeArrayType(),
            typeof(int).MakeByRefType(),
            typeof(SynthInternal).MakeByRefType(),
            typeof(List<int>).MakeByRefType(),
            typeof(string[]).GetInterfaces().First(i => i.Name == "IList`1"),
            typeof(Outer<>.Inner<>).GetGenericArguments()[0],
        };
        foreach (var t in described.Concat(synthesized))
        {
            var first = Flags(t);
            var second = Flags(t);
            _ = t.BaseType;
            var after = Flags(t);
            Console.WriteLine(t + " flags=" + first + " eq=" + (first == second && second == after));
        }
        try { _ = CallIsGenericType(null); Console.WriteLine("no-throw"); }
        catch (NullReferenceException) { Console.WriteLine("null-flag-nre"); }

        var wide = typeof(D16<object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object>);
        var narrow = typeof(D16<string, object, object, object, object, object, object, object, object, object, object, object, object, object, object, string>);
        Console.WriteLine(narrow.IsAssignableFrom(wide) + " " + wide.IsAssignableFrom(narrow) + " " + wide.GetGenericArguments().Length);
        Console.WriteLine(typeof(IIn<string>).IsAssignableFrom(typeof(Impl)) + " " + typeof(IBoth<string, object>).IsAssignableFrom(typeof(Impl))
            + " " + typeof(IBoth<object, Impl>).IsAssignableFrom(typeof(Impl)));
        Console.WriteLine(Names(typeof(Impl).GetInterfaces()));
        Console.WriteLine(Names(typeof(string[]).GetInterfaces()));
        Console.WriteLine(Names(typeof(Outer<>.Inner<>).GetGenericArguments()) + " " + typeof(Outer<>.Inner<>).GetGenericArguments()[1].GenericParameterPosition);

        foreach (var type in new[] { typeof(Outer<int>.Inner<string>), typeof(Kind), typeof(Outer<string>.Plain),
            typeof(Dictionary<string, List<int>>), typeof(int[,,]), typeof(int?), typeof(Impl) })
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
