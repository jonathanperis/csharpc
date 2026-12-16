using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

#nullable enable

// Verifies [DynamicallyAccessedMembers] dataflow across return values, property getters,
// Type/TypeInfo/IReflect fields and out parameters, custom attribute fixed/named args,
// and DynamicallyAccessedMemberTypes.All propagation to base classes.
class Program
{
    class RetPublic { public void Ping() { } private void Secret() { } }
    class RetCondA { public RetCondA() { } public RetCondA(int x) { } }
    class RetCondB { public RetCondB() { } }
    class PropTarget { public int X => 1; public int Y => 2; }
    class FieldTarget { public int A; public int B; }
    class OutTarget { public void M1() { } public void M2() { } }
    class AttrFixedTarget { public void FromFixed() { } }
    class AttrFieldTarget { public int FromAttrField; }
    class AttrPropTarget { public int FromAttrProp => 42; }

    class BaseAll
    {
        private static int HiddenBase() => 77;
    }

    class DerivedAll : BaseAll { }

    [AttributeUsage(AttributeTargets.All)]
    sealed class DataflowAttr : Attribute
    {
        public DataflowAttr([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type fixedType) { }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
        public Type? AlsoField;

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type? AlsoProp { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    static Type? s_typeField;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
    static TypeInfo? s_typeInfoField;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
    static IReflect? s_reflectField;

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
    static Type ReturnMethodType() => typeof(RetPublic);

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    static Type ReturnConditionalCtor(bool flag) => flag ? typeof(RetCondA) : typeof(RetCondB);

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    static Type PropKept => typeof(PropTarget);

    static void AssignFields()
    {
        s_typeField = typeof(PropTarget);
        s_typeInfoField = typeof(FieldTarget).GetTypeInfo();
        s_reflectField = typeof(OutTarget);
    }

    static void ProduceOut([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] out Type t)
    {
        t = typeof(OutTarget);
    }

    [DataflowAttr(typeof(AttrFixedTarget), AlsoField = typeof(AttrFieldTarget), AlsoProp = typeof(AttrPropTarget))]
    static void DecoratedMethod() { }

    static void KeepAll([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type t) { }

    static int Main()
    {
        var tRet = ReturnMethodType();
        var tCtor = ReturnConditionalCtor(false);
        var tProp = PropKept;
        AssignFields();
        ProduceOut(out var tOut);
        DecoratedMethod();
        KeepAll(typeof(DerivedAll));

        var mFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        Console.WriteLine($"ret-ping={tRet.GetMethod("Ping", mFlags) != null}");
        Console.WriteLine($"ret-cond={Activator.CreateInstance(tCtor) != null}");
        Console.WriteLine($"prop-count={tProp.GetProperties(mFlags).Length}");
        Console.WriteLine($"field-type={s_typeField!.GetProperties(mFlags).Length}");
        Console.WriteLine($"field-info={s_typeInfoField!.AsType().GetFields(mFlags).Length}");
        Console.WriteLine($"field-reflect={((Type)s_reflectField!).GetMethods(mFlags).Length}");
        Console.WriteLine($"out-methods={tOut.GetMethods(mFlags).Length}");
        Console.WriteLine($"attr-fixed={typeof(AttrFixedTarget).GetMethod("FromFixed", mFlags) != null}");
        Console.WriteLine($"attr-field={typeof(AttrFieldTarget).GetField("FromAttrField", mFlags) != null}");
        Console.WriteLine($"attr-prop={typeof(AttrPropTarget).GetProperty("FromAttrProp", mFlags) != null}");
        var hidden = typeof(BaseAll).GetMethod("HiddenBase", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Console.WriteLine($"all-base={hidden?.Invoke(null, null)}");
        return 0;
    }
}
