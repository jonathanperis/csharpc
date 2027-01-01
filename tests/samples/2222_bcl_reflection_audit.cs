// Regression coverage for Reflection audit fixes (BCL-31..36, BCL-58).
#nullable disable
using System;
using System.IO;
using System.Reflection;

enum Color { Red, Green, Blue }

[AttributeUsage(AttributeTargets.All, Inherited = true)]
class InheritedAttr : Attribute { }

class BaseP { [InheritedAttr] public virtual int P { get; protected set; } }
class DerivedP : BaseP { public override int P { get; protected set; } }
class DerivedSetterOnly : BaseP { public override int P { protected set { } } }

class BaseHide { public int H { get; set; } }
class DerivedHide : BaseHide { public new string H { get; set; } }
class BaseHideSame { public int H { get; set; } }
class DerivedHideSame : BaseHideSame { public new int H { get; set; } }
class HideIdxBase { public int this[int i] => i; }
class HideIdxDerived : HideIdxBase { public new string this[int i] => ""; }

class OptTarget
{
    public string F(int a = 1, string b = "d") => $"{a}:{b}";
    public int G(int x) => x;
    public int Prop { get; set; } = 99;
}

class FieldTarget { public Color? C = Color.Red; public Color D = Color.Red; }

abstract class AbsPub { public AbsPub() { } }
abstract class AbsNoPub { protected AbsNoPub() { } }
class CtorTarget { public CtorTarget() { } }
class Gen<T1, T2> { }

class Program
{
    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine($"{name}: {f() ?? "<null>"}"); }
        catch (Exception e)
        {
            string param = e is ArgumentException ae && ae.ParamName != null ? $" param={ae.ParamName}" : "";
            Console.WriteLine($"{name}: {e.GetType().Name}: {e.Message}{param}");
        }
    }

    static void Main()
    {
        // BCL-31: inherited attribute lookup on overridden property with protected set
        var dp = typeof(DerivedP).GetProperty("P");
        Console.WriteLine($"attrFull: {Attribute.GetCustomAttributes(dp, typeof(InheritedAttr), true).Length} {Attribute.IsDefined(dp, typeof(InheritedAttr), true)}");
        var ds = typeof(DerivedSetterOnly).GetProperty("P", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Console.WriteLine($"attrSetOnly: {Attribute.GetCustomAttributes(ds, typeof(InheritedAttr), true).Length} {Attribute.IsDefined(ds, typeof(InheritedAttr), true)}");

        // BCL-32: GetProperty hides only when PropertyType and indexer signature match
        Try("hideDiff", () => typeof(DerivedHide).GetProperty("H")?.PropertyType.Name);
        Try("hideSame", () => typeof(DerivedHideSame).GetProperty("H")?.PropertyType.Name);
        Try("hideIdxDiff", () => typeof(HideIdxDerived).GetProperty("Item")?.PropertyType.Name);
        Try("hideRetInt", () => typeof(DerivedHide).GetProperty("H", typeof(int))?.DeclaringType.Name);

        // BCL-33: DefaultBinder.BindToMethod requires OptionalParamBinding for Type.Missing and leaves slots intact
        var optM = typeof(OptTarget).GetMethod("F");
        object[] argsNoFlag = { Type.Missing, Type.Missing };
        Try("bindNoOpt", () =>
        {
            var m = Type.DefaultBinder.BindToMethod(BindingFlags.Public | BindingFlags.Instance, new MethodBase[] { optM }, ref argsNoFlag, null, null, null, out _);
            return $"{m.Name} {argsNoFlag[0]}:{argsNoFlag[1]}";
        });
        object[] argsOpt = { Type.Missing, Type.Missing };
        Try("bindOpt", () =>
        {
            var m = Type.DefaultBinder.BindToMethod(BindingFlags.Public | BindingFlags.Instance | BindingFlags.OptionalParamBinding, new MethodBase[] { optM }, ref argsOpt, null, null, null, out _);
            return $"{m.Name} {argsOpt[0]}:{argsOpt[1]}";
        });
        object[] argsOpt1 = { Type.Missing };
        Try("bindOpt1", () =>
        {
            var m = Type.DefaultBinder.BindToMethod(BindingFlags.Public | BindingFlags.Instance | BindingFlags.OptionalParamBinding, new MethodBase[] { optM }, ref argsOpt1, null, null, null, out _);
            return $"{m.Name} {argsOpt1[0]}:{argsOpt1[1]}";
        });

        // BCL-34: FieldInfo.SetValue rejects boxed int/short into Nullable<Enum>, allows Enum into Nullable<Enum> and int into Enum
        var ft = new FieldTarget();
        Try("intToColorNull", () => { typeof(FieldTarget).GetField("C").SetValue(ft, 1); return ft.C; });
        Try("shortToColorNull", () => { typeof(FieldTarget).GetField("C").SetValue(ft, (short)1); return ft.C; });
        Try("colorToColorNull", () => { typeof(FieldTarget).GetField("C").SetValue(ft, Color.Green); return ft.C; });
        Try("intToColor", () => { typeof(FieldTarget).GetField("D").SetValue(ft, 1); return ft.D; });

        // BCL-35: InvokeMember GetProperty|InvokeMethod, SetProperty|InvokeMethod, and widening short->int
        var ot = new OptTarget();
        Try("invGetPropInvoke", () => typeof(OptTarget).InvokeMember("Prop", BindingFlags.GetProperty | BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, ot, null));
        Try("invSetPropInvoke", () => typeof(OptTarget).InvokeMember("Prop", BindingFlags.SetProperty | BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, ot, new object[] { 12 }));
        Try("invWiden", () => typeof(OptTarget).InvokeMember("G", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, ot, new object[] { (short)9 }));

        // BCL-36: Assembly.GetType rejects top-level assembly qualification
        Try("asmGetTypeBad", () => typeof(Program).Assembly.GetType("OptTarget, NonExistentAssembly")?.Name);
        Try("asmGetTypeOwn", () => typeof(Program).Assembly.GetType("OptTarget, " + typeof(Program).Assembly.GetName().Name)?.Name);
        Try("asmGetTypeThrow", () => typeof(Program).Assembly.GetType("OptTarget, NonExistentAssembly", true)?.Name);
        // Keep closed Gen<OptTarget, CtorTarget> instantiated so Assembly.GetType tests nested commas in bracketed args.
        _ = typeof(Gen<OptTarget, CtorTarget>);
        Try("asmGetTypeGen", () => typeof(Program).Assembly.GetType($"Gen`2[[OptTarget, {typeof(Program).Assembly.GetName().Name}],[CtorTarget, {typeof(Program).Assembly.GetName().Name}]]")?.Name);

        // BCL-58: AssemblyName dir, GetMethod null elem, int[].Set widening, Activator abstract, MethodInvoker(ctor)
        // (GetMembers nested types requires csrt_Type_MT inheriting from MemberInfo; EventHandlerType == Delegate requires IL.)
        try
        {
            AssemblyName.GetAssemblyName(Environment.CurrentDirectory);
            Console.WriteLine("asmNameDir: no-throw");
        }
        catch (Exception e)
        {
            Console.WriteLine($"asmNameDir: {e.GetType().Name} hasAccess={e.Message.Contains("Access to the path")}");
        }
        Try("getMethodNullElem", () => typeof(OptTarget).GetMethod("G", new Type[] { null }));
        Try("arrSetShort", () => { var a = new int[2]; typeof(int[]).GetMethod("Set").Invoke(a, new object[] { (short)0, (short)5 }); return a[0]; });
        Try("actAbsPub", () => Activator.CreateInstance(typeof(AbsPub), BindingFlags.Public | BindingFlags.Instance, null, Array.Empty<object>(), null));
        Try("actAbsNoPub", () => Activator.CreateInstance(typeof(AbsNoPub), BindingFlags.Public | BindingFlags.Instance, null, Array.Empty<object>(), null));
        Try("actAbsPubNonPub", () => Activator.CreateInstance(typeof(AbsPub), BindingFlags.NonPublic | BindingFlags.Instance, null, Array.Empty<object>(), null));
        Try("methodInvCtorNull", () => MethodInvoker.Create(typeof(CtorTarget).GetConstructor(Type.EmptyTypes)).Invoke(null));
    }
}
