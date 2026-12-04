// Type.IsAssignableFrom / IsAssignableTo / IsInstanceOfType / IsSubclassOf over generic variance: interfaces and delegates of the
// program at top level, nested in a class and in a generic class, with 1, 3, 16 and 17 type parameters, framework ones, nested
// variance, value-type arguments (no variance), and constructed types that appear only in typeof. Also
// GenericParameterAttributes and positions.
using System;
using System.Collections.Generic;
using System.Linq;

interface IVar<out A, in B, C> { }
class VarC : IVar<string, object, int> { }
class Outer
{
    public interface INested<out T, in U> { }
    public class NC : INested<string, object> { }
    public delegate R NestedD<in T, out R>(T t);
}
class GOuter<T>
{
    public interface IInner<out U> { }
    public class Impl : IInner<string> { }
    public delegate void D<in U>(U u);
}
interface I16<in A1, in A2, in A3, in A4, in A5, in A6, in A7, in A8, in A9, in A10, in A11, in A12, in A13, in A14, in A15, in A16> { }
class C16 : I16<object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object> { }
delegate R D17<in A1, in A2, in A3, in A4, in A5, in A6, in A7, in A8, in A9, in A10, in A11, in A12, in A13, in A14, in A15, in A16, out R>();
interface I18<A1, A2, A3, A4, A5, A6, A7, A8, A9, A10, A11, A12, A13, A14, A15, A16, A17, out A18> { }
class C18 : I18<int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, string> { }
class Con<A, B, C, D, E, F> where A : class, IDisposable, new() where B : unmanaged where C : VarC, IComparable<C> where D : A where E : notnull where F : struct, Enum { }
ref struct Stack<T> where T : allows ref struct { }

class Program
{
    static void Rel(string name, Type to, Type from, object? instance = null) =>
        Console.WriteLine($"{name}: {to.IsAssignableFrom(from)} {from.IsAssignableTo(to)} {from.IsAssignableFrom(to)} {from.IsSubclassOf(to)} {to.IsInstanceOfType(instance)}");

    static void Parameters(Type definition)
    {
        Console.WriteLine(definition.Name + ": " + string.Join(" ", definition.GetGenericArguments().Select(a =>
            a.Name + "=" + (int)a.GenericParameterAttributes + "@" + a.GenericParameterPosition + (a.DeclaringType == definition ? "" : "!"))));
    }

    static void Main()
    {
        Rel("top", typeof(IVar<object, string, int>), typeof(VarC), new VarC());
        Rel("top invariant", typeof(IVar<object, string, object>), typeof(VarC), new VarC());
        Rel("top interface", typeof(IVar<object, string, int>), typeof(IVar<string, object, int>));
        Rel("nested", typeof(Outer.INested<object, string>), typeof(Outer.NC), new Outer.NC());
        Rel("nested wrong", typeof(Outer.INested<Uri, string>), typeof(Outer.NC), new Outer.NC());
        Rel("nested delegate", typeof(Outer.NestedD<string, object>), typeof(Outer.NestedD<object, string>), (Outer.NestedD<object, string>)(_ => ""));
        Rel("in generic", typeof(GOuter<int>.IInner<object>), typeof(GOuter<int>.Impl), new GOuter<int>.Impl());
        Rel("in other generic", typeof(GOuter<long>.IInner<object>), typeof(GOuter<int>.Impl), new GOuter<int>.Impl());
        Rel("in generic invariant outer", typeof(GOuter<object>.IInner<object>), typeof(GOuter<string>.IInner<object>));
        Rel("in generic delegate", typeof(GOuter<int>.D<string>), typeof(GOuter<int>.D<object>));
        Rel("16", typeof(I16<string, string, string, string, string, string, string, string, string, string, string, string, string, string, string, string>), typeof(C16), new C16());
        Rel("17", typeof(D17<object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object>),
            typeof(D17<object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, object, string>));
        Rel("18", typeof(I18<int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, object>), typeof(C18), new C18());
        Rel("18 invariant", typeof(I18<int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, int, long, object>), typeof(C18), new C18());
        Rel("framework", typeof(IEnumerable<object>), typeof(List<string>), new List<string>());
        Rel("value argument", typeof(IEnumerable<object>), typeof(List<int>), new List<int>());
        Rel("nested variance", typeof(IEnumerable<IEnumerable<object>>), typeof(List<List<string>>), new List<List<string>>());
        Rel("Func", typeof(Func<string, object>), typeof(Func<object, string>), (Func<object, string>)(_ => ""));
        Rel("Func value", typeof(Func<object>), typeof(Func<int>), (Func<int>)(() => 1));
        Rel("definition", typeof(IVar<,,>), typeof(VarC));

        Parameters(typeof(IVar<,,>));
        Parameters(typeof(Outer.INested<,>));
        Parameters(typeof(GOuter<>.IInner<>));
        Parameters(typeof(GOuter<>));
        Parameters(typeof(D17<,,,,,,,,,,,,,,,,>));
        Parameters(typeof(Con<,,,,,>));
        Parameters(typeof(Stack<>));
        Parameters(typeof(IEnumerable<>));
        Parameters(typeof(Func<,>));
        Parameters(typeof(Dictionary<,>));
        Parameters(typeof(Nullable<>));
        Parameters(typeof(IComparable<>));
        Parameters(typeof(Lazy<>));
        Parameters(typeof(WeakReference<>));
    }
}
