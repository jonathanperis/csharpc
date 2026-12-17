using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

[AttributeUsage(AttributeTargets.Property, Inherited = true)]
sealed class A1Attribute : Attribute { }
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
sealed class A2Attribute : Attribute { }
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
sealed class A3Attribute : Attribute { }

class PropBase
{
    [A1]
    public virtual int X => 1;
}
class PropMid : PropBase
{
    [A2]
    public override int X => 2;
}
class PropDerived : PropMid
{
    [A3]
    public override int X => 3;
}

enum ColorA : int { Red = 1, Blue = 2 }
enum ColorB : int { One = 1, Two = 2 }

class FieldHolder
{
    public ColorA Color;
}

class BinderTarget
{
    public int Value;
    public BinderTarget() { Value = 10; }
    public BinderTarget(int v) { Value = v; }
}

class DamBase
{
    public int BaseProp { get; set; }
}
class DamDerived : DamBase
{
    public int DerivedProp { get; set; }
}

class StringDamTarget
{
    public int Tag => 77;
}

class ExprPropHost
{
    public bool Raw;
    public bool Flag
    {
        get => Raw;
        set => Raw = value;
    }
}

class Program
{
    static ColorB EchoColor(ColorA c) => (ColorB)(int)c;

    static string GetEnumFieldName<T>(T val) where T : struct
    {
        var f = val.GetType().GetField(val.ToString()!);
        return f?.Name ?? "null";
    }

    static object? CreateFromDamName([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] string typeName)
    {
        var t = Type.GetType(typeName);
        return t == null ? null : Activator.CreateInstance(t);
    }

    static int CountBaseDeclaredProps<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>()
    {
        int total = 0;
        for (var cur = typeof(T); cur != null && cur != typeof(object); cur = cur.BaseType)
            total += cur.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length;
        return total;
    }

    static void Main()
    {
        // 1. Inherited property attributes across override chain
        var propAttrs = Attribute.GetCustomAttributes(typeof(PropDerived).GetProperty("X")!, inherit: true);
        Console.WriteLine("propAttrs=" + propAttrs.Length);

        // 2. FieldInfo.SetValue int -> enum
        var fh = new FieldHolder();
        typeof(FieldHolder).GetField("Color")!.SetValue(fh, 2);
        Console.WriteLine("fieldEnum=" + fh.Color);

        // 3. MethodInfo.CreateDelegate compatible enums
        var del = (Func<ColorB, ColorA>)typeof(Program).GetMethod(nameof(EchoColor), BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate(typeof(Func<ColorB, ColorA>));
        Console.WriteLine("compatEnum=" + del(ColorB.Two));

        // 4. DefaultBinder.BindToMethod
        MethodBase[] ctors = typeof(BinderTarget).GetConstructors();
        object[] args0 = Array.Empty<object>();
        var m0 = Type.DefaultBinder.BindToMethod(BindingFlags.CreateInstance | BindingFlags.Public | BindingFlags.Instance, ctors, ref args0, null, null, null, out var st0);
        if (st0 != null) Type.DefaultBinder.ReorderArgumentArray(ref args0, st0);
        var b0 = (BinderTarget)((ConstructorInfo)m0).Invoke(args0);
        object[] args1 = new object[] { 42 };
        var m1 = Type.DefaultBinder.BindToMethod(BindingFlags.CreateInstance | BindingFlags.Public | BindingFlags.Instance, ctors, ref args1, null, null, null, out var st1);
        if (st1 != null) Type.DefaultBinder.ReorderArgumentArray(ref args1, st1);
        var b1 = (BinderTarget)((ConstructorInfo)m1).Invoke(args1);
        Console.WriteLine("binder=" + b0.Value + "," + b1.Value);

        // 5. Enum GetType().GetField() dataflow
        Console.WriteLine("enumField=" + GetEnumFieldName(ColorA.Blue));

        // 6. DAM constant string parameter (no typeof(StringDamTarget) anywhere)
        var created = CreateFromDamName("StringDamTarget");
        Console.WriteLine("damStr=" + (created?.GetType().Name ?? "null"));

        // 7. DAM base-type public property propagation
        Console.WriteLine("damBaseProps=" + CountBaseDeclaredProps<DamDerived>());

        // 8. Expression.Property from getter MethodInfo preserves setter
        var h1 = new ExprPropHost();
        var param = Expression.Parameter(typeof(ExprPropHost));
        var pe = Expression.Property(param, typeof(ExprPropHost).GetMethod("get_Flag")!);
        ((PropertyInfo)pe.Member).SetValue(h1, true);
        var h2 = new ExprPropHost();
        Expression<Func<ExprPropHost, bool>> lam = x => x.Flag;
        ((PropertyInfo)((MemberExpression)lam.Body).Member).SetValue(h2, true);
        Console.WriteLine("exprProp=" + h1.Raw + "," + h2.Raw);
    }
}
