// Overload signatures (value, string, ref), constructors, property accessors, and event accessors via reflection.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

class OverloadTarget
{
    public int X;
    public OverloadTarget() => X = 1;
    public OverloadTarget(int x) => X = x;

    public static int Over(int a) => a + 1;
    public static int Over(string s) => s.Length;
    public static void Over(ref int r) => r *= 2;
    public static string Gen<T>(T value) => typeof(T).Name + ":" + value;

    public int Prop { get; set; }
    public event EventHandler? Ev { add { } remove { } }
}

class Program
{
    static void Inspect([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type t)
    {
        var overs = t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(OverloadTarget.Over))
            .Select(m => string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name + (p.ParameterType.IsByRef ? "" : ""))))
            .OrderBy(s => s, StringComparer.Ordinal);
        Console.WriteLine("overloads=" + string.Join("|", overs));

        var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Select(c => c.GetParameters().Length)
            .OrderBy(n => n);
        Console.WriteLine("ctors=" + string.Join(",", ctors));

        var prop = t.GetProperty(nameof(OverloadTarget.Prop))!;
        Console.WriteLine($"prop={prop.PropertyType.Name},get={prop.GetGetMethod() != null},set={prop.GetSetMethod() != null}");

        var ev = t.GetEvent(nameof(OverloadTarget.Ev))!;
        Console.WriteLine($"ev={ev.EventHandlerType?.Name},add={ev.AddMethod != null},rem={ev.RemoveMethod != null}");

        var mInt = t.GetMethod(nameof(OverloadTarget.Over), [typeof(int)])!;
        Console.WriteLine($"invoke-int={mInt.Invoke(null, [9])}");
        var inst = (OverloadTarget)Activator.CreateInstance(t, 42)!;
        prop.SetValue(inst, 77);
        Console.WriteLine($"ctor-prop={inst.X},{prop.GetValue(inst)}");
    }

    static void Main()
    {
        Inspect(typeof(OverloadTarget));
        Console.WriteLine(OverloadTarget.Gen(5));
        int v = 6;
        OverloadTarget.Over(ref v);
        Console.WriteLine($"ref={v},{OverloadTarget.Over("abcd")}");
    }
}
