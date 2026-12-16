// Runtime Marshal.OffsetOf(Type, string): runtime Type/fieldName resolution for kept types and NativeAOT errors.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
struct KeptStruct
{
    public byte Tag;
    public int First;
    public long Second;
}

[StructLayout(LayoutKind.Sequential)]
class KeptClass
{
    public byte Flag;
    public int Count;
}

[StructLayout(LayoutKind.Sequential)]
class UnkeptClass
{
    public int Value;
}

class GenericBox<T>
{
    public int Value;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type PickType(int which) => which switch
    {
        1 => typeof(KeptStruct),
        2 => typeof(KeptClass),
        3 => typeof(UnkeptClass),
        4 => typeof(GenericBox<>),
        _ => null,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string PickField(int which) => which switch
    {
        1 => "First",
        2 => "Second",
        3 => "Count",
        4 => "Missing",
        _ => null,
    };

    static void Check(string label, Func<IntPtr> action)
    {
        try
        {
            Console.WriteLine($"{label}: {action()}");
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name} param={ex.ParamName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        // Keep KeptStruct via OffsetOf and KeptClass via SizeOf (neither compiles UnkeptClass).
        _ = Marshal.OffsetOf<KeptStruct>("First");
        _ = Marshal.SizeOf(typeof(KeptClass));

        Check("const-type runtime-field 1", () => Marshal.OffsetOf(typeof(KeptStruct), PickField(2)));
        Check("generic-type runtime-field", () => Marshal.OffsetOf<KeptStruct>(PickField(1)));
        Check("const-type missing runtime-field", () => Marshal.OffsetOf(typeof(KeptStruct), PickField(4)));
        Check("const-type null runtime-field", () => Marshal.OffsetOf(typeof(KeptStruct), PickField(0)));

        Check("runtime-type kept struct", () => Marshal.OffsetOf(PickType(1), PickField(2)));
        Check("runtime-type kept class", () => Marshal.OffsetOf(PickType(2), PickField(3)));
        Check("runtime-type kept missing", () => Marshal.OffsetOf(PickType(2), PickField(4)));
        Check("runtime-type kept null-field", () => Marshal.OffsetOf(PickType(2), PickField(0)));
        Check("runtime-type null-type", () => Marshal.OffsetOf(PickType(0), PickField(1)));
        Check("runtime-type open-generic", () => Marshal.OffsetOf(PickType(4), "Value"));
        Check("runtime-type unkept", () => Marshal.OffsetOf(PickType(3), "Value"));
    }
}
