#:property AllowUnsafeBlocks=true
// Attribute bits of reflected members: Type.Attributes (layout, char set, BeforeFieldInit, Serializable) of program and framework
// types, MethodImplAttributes, calling conventions, parameter attributes of default values, static abstract interface members,
// constructors, dynamic in signatures, case-insensitive overload lookup, the return parameter's name, the ambiguous-match message.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class Plain { }
class WithCctor { public static int X; static WithCctor() { X = 1; } }
class FieldInit { public static int X = 1; }
static class StaticClass { }
abstract class AbstractClass { }
sealed class SealedClass { }
[Serializable] class SerializableClass { }
struct Struct { public int X; }
[StructLayout(LayoutKind.Explicit)] struct ExplicitStruct { [FieldOffset(0)] public int X; }
[StructLayout(LayoutKind.Auto)] struct AutoStruct { public int X; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] class SequentialClass { }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] struct AutoCharStruct { }
interface IPlain { }
enum Enum1 { A }
delegate void Delegate1();
record Record(int A);
record struct RecordStruct(int A);
readonly struct ReadOnly { }
class Generic<T> { public class Nested { private class Private { } protected internal struct Deep { } } }
interface IStatics { static abstract int Get(); static virtual int Virtual() => 1; int Instance(); }
class C
{
    public C() { }
    private C(int a) { }
    [MethodImpl(MethodImplOptions.NoInlining)] public void NoInlining() { }
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.Synchronized)] public void Synchronized() { }
    [DllImport("libc", EntryPoint = "getpid")] public static extern int GetPid();
    public void Defaults(DateTime d = default, decimal m = 1.5m, int i = 3, string? s = null, Struct v = default, Enum1? e = null) { }
    public dynamic Dynamic(dynamic a, List<dynamic> b, Dictionary<string, dynamic[]> c) => a;
    public List<dynamic>? DynamicProperty { get; set; }
    public dynamic? DynamicField;
    public List<dynamic>? DynamicListField;
    public int Overload(int a) => 1;
    public int Overload(string a) => 2;
    [return: System.ComponentModel.Description("r")] public int Returns() => 1;
    public volatile int VolatileField;
    public int Init { get; init; }
    private int _value;
    public ref readonly int RefReadOnly() => ref _value;
    public ref readonly int RefReadOnlyProperty => ref _value;
    public virtual void VirtualIn(in int a) { }
    public void PlainIn(in int a) { }
    public virtual void Virtual() { }
    public static void Static() { }
}

class Program
{
    static string Modifiers(Type[] types) => "[" + string.Join(",", types.Select(t => t.Name)) + "]";

    static unsafe void Main()
    {
        foreach (var t in new[] { typeof(Plain), typeof(WithCctor), typeof(FieldInit), typeof(StaticClass), typeof(AbstractClass), typeof(SealedClass), typeof(SerializableClass),
            typeof(Struct), typeof(ExplicitStruct), typeof(AutoStruct), typeof(SequentialClass), typeof(AutoCharStruct), typeof(IPlain), typeof(Enum1), typeof(Delegate1), typeof(Record),
            typeof(RecordStruct), typeof(ReadOnly), typeof(Generic<>), typeof(Generic<int>), typeof(Generic<int>.Nested), typeof(Generic<>.Nested),
            typeof(int), typeof(string), typeof(object), typeof(decimal), typeof(DateTime), typeof(List<int>), typeof(Dictionary<,>), typeof(Nullable<int>), typeof(DayOfWeek), typeof(Action),
            typeof(IDisposable), typeof(Exception), typeof(Guid), typeof(TimeSpan), typeof(KeyValuePair<int, int>), typeof(ValueTuple<int, int>), typeof(Math), typeof(Uri), typeof(BindingFlags) })
            Console.WriteLine(t.Name + " " + (int)t.Attributes + " " + t.IsSerializable + " " + (int)(t.Attributes & TypeAttributes.StringFormatMask));

        foreach (var m in typeof(C).GetMethods().Where(m => m.DeclaringType == typeof(C)).OrderBy(m => m.ToString(), StringComparer.Ordinal))
            Console.WriteLine(m + " | " + m.Attributes + " | " + (int)m.GetMethodImplementationFlags() + " | " + m.CallingConvention + " | " + m.IsConstructor + " | " + (m.ReturnParameter.Name ?? "null")
                + " | " + string.Join(", ", m.GetParameters().Select(p => p + " " + p.Attributes + " " + p.HasDefaultValue)));
        foreach (var c in typeof(C).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).OrderBy(c => c.ToString(), StringComparer.Ordinal))
            Console.WriteLine(c + " " + c.IsConstructor + " " + c.CallingConvention + " " + (int)c.GetMethodImplementationFlags() + " " + c.IsStatic);
        foreach (var m in typeof(IStatics).GetMethods().OrderBy(m => m.Name, StringComparer.Ordinal)) Console.WriteLine(m + " " + m.Attributes);
        foreach (var f in typeof(C).GetFields().OrderBy(f => f.Name, StringComparer.Ordinal)) Console.WriteLine(f + " " + (f.FieldType == typeof(object)) + " " + (f.FieldType == typeof(List<object>)));
        Console.WriteLine(typeof(C).GetProperty("DynamicProperty") + " " + (typeof(C).GetProperty("DynamicProperty")!.PropertyType == typeof(List<object>)));
        Console.WriteLine(typeof(C).GetMethod("OVERLOAD", BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance, [typeof(string)]));
        Console.WriteLine(typeof(C).GetMethod("OVERLOAD", BindingFlags.Public | BindingFlags.Instance, [typeof(string)]) == null);
        Console.WriteLine(Modifiers(typeof(C).GetField("VolatileField")!.GetRequiredCustomModifiers()) + " " + Modifiers(typeof(C).GetField("DynamicField")!.GetRequiredCustomModifiers())
            + " " + Modifiers(typeof(C).GetProperty("Init")!.SetMethod!.ReturnParameter.GetRequiredCustomModifiers()) + " " + Modifiers(typeof(C).GetMethod("RefReadOnly")!.ReturnParameter.GetRequiredCustomModifiers())
            + " " + Modifiers(typeof(C).GetProperty("RefReadOnlyProperty")!.GetRequiredCustomModifiers())
            + " " + Modifiers(typeof(C).GetMethod("VirtualIn")!.GetParameters()[0].GetRequiredCustomModifiers()) + " " + Modifiers(typeof(C).GetMethod("PlainIn")!.GetParameters()[0].GetRequiredCustomModifiers()));
        Console.WriteLine(string.Join(",", typeof(C).GetMethod("GetPid")!.GetCustomAttributesData().Select(d => d.AttributeType.Name)));
        Console.WriteLine(typeof(int*).IsAssignableFrom(typeof(uint*)) + " " + typeof(int*).IsAssignableTo(typeof(uint*)) + " " + typeof(int*).IsAssignableFrom(typeof(long*)) + " "
            + typeof(object).IsAssignableFrom(typeof(int*)) + " " + typeof(List<int>[]).GetGenericArguments().Length + " " + (int)typeof(int[]).Attributes);
        try { typeof(C).GetMethod("Overload"); }
        catch (AmbiguousMatchException e) { Console.WriteLine(e.Message); }
    }
}
