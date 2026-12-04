// By-ref types in reflection: the types of ref, out, in and ref readonly parameters, ref returns and ref properties, of primitives,
// classes, structs, enums, arrays and generic types; MethodInfo/ParameterInfo text; what a by-ref Type answers; identity; selecting
// an overload by MakeByRefType(); a delegate's Invoke; assignability.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

enum Color : byte { Red }
struct Point { public int X; }
delegate ref int ByRefDelegate(ref int a, out string b, in Point c);
class Generic<T> { public ref T Item(ref T a, T[] b, out List<T> c) { c = null!; return ref a; } }
interface IRef { ref readonly long Value { get; } bool TryGet(string key, out object? value); }

class C
{
    private int _field;
    public void Ref(ref int a) { }
    public void Out(out string a) => a = "";
    public bool Mixed(int a, ref Color b, out int[] c, ref Point d, ref Dictionary<string, List<int>> e, ref int? f) { c = []; return true; }
    public ref int RefReturn() => ref _field;
    public ref string ArrayElement(string[] a) => ref a[0];
    public ref int Property => ref _field;
    public ref int this[int i] => ref _field;
    public string Over(int a) => "value";
    public string Over(ref int a) => "ref";
    public string Over(string a) => "string";
    public string Over(out string a) { a = ""; return "out"; }
    public void Nested(ref Generic<int> a, ref C b) { }
}

class Program
{
    static void Methods(MethodInfo[] methods)
    {
        foreach (var m in methods.Where(m => m.DeclaringType != typeof(object)).OrderBy(m => m.ToString(), StringComparer.Ordinal))
        {
            Console.WriteLine(m + " returns " + m.ReturnType + " " + m.ReturnType.IsByRef + " " + m.ReturnParameter.ParameterType);
            foreach (var p in m.GetParameters())
                Console.WriteLine("  " + p + " | " + p.ParameterType.FullName?.Split(',')[0] + " | " + p.ParameterType.IsByRef + " " + p.ParameterType.HasElementType + " " + p.ParameterType.GetElementType() + " " + p.IsOut);
        }
    }

    static void Describe(Type t) => Console.WriteLine(t + " | " + t.Name + " | " + t.Namespace + " | " + t.GetElementType() + " | " + t.BaseType + " | "
        + string.Join("", new[] { t.IsByRef, t.HasElementType, t.IsClass, t.IsValueType, t.IsArray, t.IsPointer, t.IsPrimitive, t.IsEnum, t.IsInterface, t.IsAbstract, t.IsSealed, t.IsGenericType,
            t.IsGenericTypeDefinition, t.ContainsGenericParameters, t.IsNested, t.IsTypeDefinition, t.IsByRefLike, t.IsConstructedGenericType, t.IsVisible }.Select(b => b ? "1" : "0")));

    static void Main()
    {
        Methods(typeof(C).GetMethods());
        Methods(typeof(ByRefDelegate).GetMethods().Where(m => m.Name == "Invoke").ToArray());
        Methods(typeof(Generic<int>).GetMethods());
        Methods(typeof(Generic<string>).GetMethods());
        Methods(typeof(IRef).GetMethods().Where(m => m.Name == "TryGet").ToArray());
        Methods(typeof(Interlocked).GetMethods().Where(m => m.Name == "Increment").ToArray());
        foreach (var p in typeof(C).GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal)) Console.WriteLine(p + " | " + p.PropertyType + " " + p.PropertyType.IsByRef);

        Describe(typeof(int).MakeByRefType());
        Describe(typeof(string).MakeByRefType());
        Describe(typeof(Color).MakeByRefType());
        Describe(typeof(int[]).MakeByRefType());
        Describe(typeof(List<int>).MakeByRefType());
        Describe(typeof(Dictionary<,>).MakeByRefType());
        Describe(typeof(IRef).MakeByRefType());
        var byRef = typeof(int).MakeByRefType();
        Console.WriteLine((byRef == typeof(int).MakeByRefType()) + " " + (byRef == typeof(C).GetMethod("Ref")!.GetParameters()[0].ParameterType) + " "
            + (byRef == typeof(uint).MakeByRefType()) + " " + (byRef == typeof(int)) + " " + byRef.Equals(typeof(C).GetMethod("RefReturn")!.ReturnType) + " " + (Type.GetType("System.Int32&") == byRef));
        Console.WriteLine(typeof(object).IsAssignableFrom(byRef) + " " + byRef.IsAssignableFrom(typeof(int)) + " " + typeof(int).IsAssignableFrom(byRef) + " " + byRef.IsAssignableFrom(byRef)
            + " " + byRef.IsInstanceOfType(1) + " " + typeof(object).MakeByRefType().IsAssignableFrom(typeof(string).MakeByRefType()) + " " + byRef.IsSubclassOf(typeof(object)));
        Console.WriteLine(typeof(List<int>).MakeByRefType().GetElementType()!.GetGenericArguments()[0] + " " + Type.GetTypeCode(byRef) + " " + byRef.GetInterfaces().Length
            + " " + byRef.Assembly.GetName().Name + " " + (byRef.DeclaringType == null));

        Type[][] signatures = [[typeof(int)], [typeof(int).MakeByRefType()], [typeof(string)], [typeof(string).MakeByRefType()]];
        foreach (var signature in signatures) Console.WriteLine(typeof(C).GetMethod("Over", signature));
        Console.WriteLine(typeof(C).GetMethod("Over", [typeof(int)])!.Invoke(new C(), [1]) + " " + (typeof(C).GetMethod("Over", [typeof(long).MakeByRefType()]) == null));
        var types = new Type[16];
        for (int i = 0; i < types.Length; i++) types[i] = typeof(ulong).MakeByRefType();
        Console.WriteLine(types.All(t => ReferenceEquals(t, types[0])));
    }
}
