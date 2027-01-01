// Arrays the runtime synthesizes (Array.CreateInstance / MakeArrayType of an element type the program never
// allocates an array of) keep the CLR's element checks: covariant stores, Array.Copy and SetValue reject
// incompatible elements, and the arrays implement .NET's non-generic array interfaces and report the
// element type's assembly. (Element types below are only ever named through reflection-style calls.)
using System;
using System.Collections;
using System.Collections.Generic;

class OnlyReflected { public override string ToString() => "OnlyReflected"; }
class OnlyReflectedChild : OnlyReflected { public override string ToString() => "OnlyReflectedChild"; }
class OnlyReflCopy { }
class OnlyReflectedMd { }
class Unrelated { }

static class Program
{
    static void Try(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: OK");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}");
        }
    }

    static void Main()
    {
        Array arr = Array.CreateInstance(typeof(OnlyReflected), 3);
        Console.WriteLine(arr.GetType());
        object[] objs = (object[])arr;
        Try("store string", () => objs[0] = "NOT AN ONLYREFLECTED");
        Try("store unrelated", () => objs[0] = new Unrelated());
        Try("store child", () => objs[1] = new OnlyReflectedChild());
        Try("store base", () => objs[0] = new OnlyReflected());
        Try("store null", () => objs[2] = null);
        Console.WriteLine($"{arr.GetValue(0)} {arr.GetValue(1)} {arr.GetValue(2) == null}");
        Try("SetValue string", () => arr.SetValue("x", 0));
        Try("SetValue child", () => arr.SetValue(new OnlyReflectedChild(), 2));
        Console.WriteLine(arr.GetValue(2));

        Array copyTarget = Array.CreateInstance(typeof(OnlyReflCopy), 2);
        Try("copy object[] with string", () => Array.Copy(new object[] { new OnlyReflCopy(), "BAD_COPY" }, copyTarget, 2));
        Console.WriteLine($"{copyTarget.GetValue(0) is OnlyReflCopy} {copyTarget.GetValue(1) == null}");
        Try("copy string[]", () => Array.Copy(new string[] { "STR" }, arr, 1));
        Try("copy object[] of children", () => Array.Copy(new object[] { new OnlyReflectedChild() }, arr, 1));
        Console.WriteLine(arr.GetValue(0));
        Try("copy out to object[]", () =>
        {
            object[] back = new object[3];
            Array.Copy(arr, back, 3);
            Console.WriteLine($"{back[0]} {back[1]} {back[2]}");
        });

        Array md = Array.CreateInstance(typeof(OnlyReflectedMd), new[] { 2, 2 });
        object[,] omd = (object[,])md;
        Try("md store string", () => omd[0, 0] = "WRONG_MD");
        Try("md store element", () => omd[1, 1] = new OnlyReflectedMd());
        Console.WriteLine($"{md.GetValue(0, 0) == null} {md.GetValue(1, 1) is OnlyReflectedMd}");

        Console.WriteLine($"{arr is IList} {arr is ICollection} {arr is IEnumerable} {arr is ICloneable} {arr is IStructuralEquatable}");
        Try("cast IList", () => Console.WriteLine(((IList)arr).Count));
        Try("IList set string", () => ((IList)arr)[0] = "bad");
        Try("ICollection count", () => Console.WriteLine(((ICollection)arr).Count));
        int n = 0;
        foreach (object o in (IEnumerable)arr) n++;
        Console.WriteLine(n);
        Console.WriteLine(arr.GetType().Assembly == typeof(OnlyReflected).Assembly);

        Type t = typeof(OnlyReflected).MakeArrayType();
        Console.WriteLine(t == arr.GetType());
        Console.WriteLine(t.GetInterfaces().Length);
        Console.WriteLine(md.GetType().GetInterfaces().Length);
        Console.WriteLine(typeof(Unrelated).MakeArrayType().GetInterfaces().Length);
        Console.WriteLine(typeof(IList).IsAssignableFrom(t));
        Console.WriteLine(typeof(ICloneable).IsAssignableFrom(t));
        Console.WriteLine(typeof(IList<OnlyReflected>).IsAssignableFrom(t));
        Console.WriteLine(typeof(IEnumerable<object>).IsAssignableFrom(t));
    }
}
