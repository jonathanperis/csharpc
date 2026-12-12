using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Regression for #793: CSRT_MT_NO_REFERENCES on pointer-free classes, boxed value types,
// and value-type arrays must never skip scanning reference-bearing subclasses, structs,
// tuples, explicit-layout unions, or generic instantiations.

enum Color : byte { Red = 1, Green = 2, Blue = 3 }

struct PointStruct
{
    public int X;
    public long Y;
}

struct RefStruct
{
    public int Id;
    public string Name;
}

[StructLayout(LayoutKind.Explicit)]
struct ExplicitNoRef
{
    [FieldOffset(0)] public int Lo;
    [FieldOffset(4)] public int Hi;
    [FieldOffset(0)] public long Whole;
}

[StructLayout(LayoutKind.Explicit)]
struct ExplicitWithRef
{
    [FieldOffset(0)] public int Tag;
    [FieldOffset(8)] public string Text;
}

class BaseNoRef
{
    public int Id;
    public long Tag;
    public BaseNoRef(int id, long tag) { Id = id; Tag = tag; }
}

sealed class DerivedWithRef : BaseNoRef
{
    public string Label;
    public DerivedWithRef(int id, long tag, string label) : base(id, tag) { Label = label; }
}

sealed class Holder<T>
{
    public T Value;
    public Holder(T value) { Value = value; }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string FreshString(string prefix, int n) => string.Concat(prefix, "-", n.ToString());

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateChurn()
    {
        for (int i = 0; i < 4000; i++)
        {
            var tmp = new byte[512];
            tmp[0] = (byte)i;
        }
    }

    static void Main()
    {
        var baseNoRef = new BaseNoRef(7, 42);
        var derived = new DerivedWithRef(8, 99, FreshString("derived", 123));
        var intHolder = new Holder<int>(55);
        var strHolder = new Holder<string>(FreshString("generic", 456));

        object[] boxed =
        [
            42,
            1234567890123L,
            3.5,
            12.75m,
            new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc),
            TimeSpan.FromSeconds(90),
            (Int128)999,
            (UInt128)1001,
            Color.Green,
            ^3,
            1..4,
            new PointStruct { X = 10, Y = 20 },
            new RefStruct { Id = 11, Name = FreshString("boxed-struct", 7) },
            new ExplicitNoRef { Whole = 0x00000002_00000001L },
            new ExplicitWithRef { Tag = 5, Text = FreshString("boxed-explicit", 9) },
            (1, 2L),
            (3, FreshString("boxed-tuple", 11)),
            (4, (ExplicitWithRef?)new ExplicitWithRef { Tag = 6, Text = FreshString("boxed-nullable-exp", 12) }),
            typeof(PointStruct).TypeHandle,
        ];

        var ptArr = new PointStruct[64];
        for (int i = 0; i < ptArr.Length; i++) ptArr[i] = new PointStruct { X = i, Y = i * 10L };
        var ptArrClone = (PointStruct[])ptArr.Clone();
        var ptFromSpan = ptArr.AsSpan(10, 4).ToArray();

        var pt2d = new PointStruct[2, 2];
        pt2d[1, 1] = new PointStruct { X = 4, Y = 8 };

        var refArr = new RefStruct[8];
        for (int i = 0; i < refArr.Length; i++) refArr[i] = new RefStruct { Id = i, Name = FreshString("arr", i) };
        var refFromSpan = refArr.AsSpan(2, 3).ToArray();

        var ref2d = new RefStruct[2, 2];
        ref2d[1, 0] = new RefStruct { Id = 21, Name = FreshString("arr2d", 21) };

        var expArr = new ExplicitWithRef[4];
        for (int i = 0; i < expArr.Length; i++) expArr[i] = new ExplicitWithRef { Tag = i, Text = FreshString("exp", i) };

        var nullPtArr = new PointStruct?[4];
        nullPtArr[1] = new PointStruct { X = 12, Y = 34 };

        var nullExpArr = new ExplicitWithRef?[4];
        nullExpArr[2] = new ExplicitWithRef { Tag = 9, Text = FreshString("null-exp", 9) };

        var largePtArr = new PointStruct[1024];
        largePtArr[500] = new PointStruct { X = 500, Y = 5000 };

        var largeRefArr = new RefStruct[512];
        largeRefArr[250] = new RefStruct { Id = 250, Name = FreshString("large-ref", 250) };

        for (int round = 0; round < 3; round++)
        {
            AllocateChurn();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Console.WriteLine($"base={baseNoRef.Id},{baseNoRef.Tag}");
        Console.WriteLine($"derived={derived.Id},{derived.Tag},{derived.Label}");
        Console.WriteLine($"holders={intHolder.Value},{strHolder.Value}");
        Console.WriteLine($"boxed0={(int)boxed[0]},{(long)boxed[1]},{(double)boxed[2]},{(decimal)boxed[3]},{((DateTime)boxed[4]).Year},{((TimeSpan)boxed[5]).TotalSeconds}");
        Console.WriteLine($"boxed1={(Int128)boxed[6]},{(UInt128)boxed[7]},{(Color)boxed[8]},{(Index)boxed[9]},{(Range)boxed[10]}");
        var bp = (PointStruct)boxed[11];
        var br = (RefStruct)boxed[12];
        var ben = (ExplicitNoRef)boxed[13];
        var ber = (ExplicitWithRef)boxed[14];
        var bt1 = ((int, long))boxed[15];
        var bt2 = ((int, string))boxed[16];
        var bt3 = ((int, ExplicitWithRef?))boxed[17];
        var bth = (RuntimeTypeHandle)boxed[18];
        Console.WriteLine($"boxed2={bp.X}:{bp.Y},{br.Id}:{br.Name},{ben.Lo}:{ben.Hi},{ber.Tag}:{ber.Text},{bt1.Item1}:{bt1.Item2},{bt2.Item1}:{bt2.Item2},{bt3.Item1}:{bt3.Item2!.Value.Text},{Type.GetTypeFromHandle(bth)?.Name}");
        Console.WriteLine($"ptArr={ptArr[33].X}:{ptArr[33].Y},{ptArrClone[33].X}:{ptArrClone[33].Y},{ptFromSpan[2].X}:{ptFromSpan[2].Y},{pt2d[1, 1].X}:{pt2d[1, 1].Y},{nullPtArr[1]!.Value.X}:{nullPtArr[1]!.Value.Y}");
        Console.WriteLine($"refArr={refArr[0].Name},{refArr[7].Name},{refFromSpan[1].Name},{ref2d[1, 0].Name},{expArr[3].Text},{nullExpArr[2]!.Value.Text}");
        Console.WriteLine($"large={largePtArr[500].X}:{largePtArr[500].Y},{largeRefArr[250].Id}:{largeRefArr[250].Name}");
    }
}
