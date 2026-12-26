using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

[UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Testing Type.GetMethod CallingConventions overload")]
static class Program
{
    public class Target
    {
        public int InstanceMethod(string s) => s.Length;
        public static int StaticMethod(int x) => x + 1;
    }

    static string NameOf(MethodInfo? m) => m is null ? "null" : $"{m.Name}:{m.IsStatic}";

    static void Main()
    {
        var t = typeof(Target);
        const BindingFlags inst = BindingFlags.Public | BindingFlags.Instance;
        const BindingFlags stat = BindingFlags.Public | BindingFlags.Static;
        const BindingFlags both = inst | stat;

        Console.WriteLine(NameOf(t.GetMethod("InstanceMethod", both, null, CallingConventions.Any, [typeof(string)], null)));
        Console.WriteLine(NameOf(t.GetMethod("InstanceMethod", both, null, CallingConventions.Standard, [typeof(string)], null)));
        Console.WriteLine(NameOf(t.GetMethod("InstanceMethod", both, null, CallingConventions.HasThis, [typeof(string)], null)));
        Console.WriteLine(NameOf(t.GetMethod("InstanceMethod", both, null, CallingConventions.VarArgs, [typeof(string)], null)));
        Console.WriteLine(NameOf(t.GetMethod("InstanceMethod", both, null, CallingConventions.ExplicitThis, [typeof(string)], null)));

        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", both, null, CallingConventions.Any, [typeof(int)], null)));
        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", both, null, CallingConventions.Standard, [typeof(int)], null)));
        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", both, null, CallingConventions.HasThis, [typeof(int)], null)));
        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", both, null, CallingConventions.VarArgs, [typeof(int)], null)));
        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", both, null, CallingConventions.Standard | CallingConventions.HasThis, [typeof(int)], null)));
        Console.WriteLine(NameOf(t.GetMethod("StaticMethod", stat, null, CallingConventions.Any, [typeof(string)], null)));
    }
}
