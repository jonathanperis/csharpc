using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// 1. Exact #1142 repro: explicit-layout struct with double at [FieldOffset(4)].
var v = new Variant { Kind = 1, Value = 2.5 };
Console.WriteLine($"{v.Kind} {v.Value} {Marshal.SizeOf<Variant>()} {Unsafe.SizeOf<Variant>()} {Marshal.OffsetOf<Wrap<Variant>>("V")}");

// 2. ExpressionVariant-shaped overlapping union at offset 4.
var ev = new ExprVariant { Type = 3, Double = 6.25 };
Console.WriteLine($"ev-d: {ev.Type} {ev.Double} {Marshal.SizeOf<ExprVariant>()} {Unsafe.SizeOf<ExprVariant>()} {Marshal.OffsetOf<Wrap<ExprVariant>>("V")}");
ev.Bool = true;
Console.WriteLine($"ev-b: {ev.Type} {ev.Bool}");
ev.Vec = new Vec3D { X = 1.5, Y = -2.25, Z = 4.0 };
Console.WriteLine($"ev-v3: {ev.Type} {ev.Vec.X} {ev.Vec.Y} {ev.Vec.Z} {ev.Double}");
ev.Vec.Z = 8.5;
Console.WriteLine($"ev-v3-mut: {ev.Vec.X} {ev.Vec.Y} {ev.Vec.Z}");
ev.Vec4 = new Vector4(1f, 2f, 3f, 4f);
Console.WriteLine($"ev-v4: {ev.Type} {ev.Vec4.X} {ev.Vec4.Y} {ev.Vec4.Z} {ev.Vec4.W}");
ev.Mat = new MatrixLike { M11 = 10.0, M12 = 20.0, M21 = 30.0, M22 = 40.0 };
Console.WriteLine($"ev-mat: {ev.Mat.M11} {ev.Mat.M12} {ev.Mat.M21} {ev.Mat.M22}");

// 3. Equality / boxing / arrays.
var v2 = new Variant { Kind = 1, Value = 2.5 };
var v3 = new Variant { Kind = 2, Value = 2.5 };
object bv1 = v;
object bv2 = v2;
object bv3 = v3;
Console.WriteLine($"eq: {v.Equals(v2)} {v.Equals(v3)} {bv1.Equals(bv2)} {bv1.Equals(bv3)} {v.GetHashCode() == v2.GetHashCode()}");
var arr = new[] { new Variant { Kind = 10, Value = 1.25 }, new Variant { Kind = 20, Value = -3.75 } };
Console.WriteLine($"arr: {arr[0].Kind}:{arr[0].Value} {arr[1].Kind}:{arr[1].Value}");

// 4. Marshal StructureToPtr / PtrToStructure round-trip.
IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<Variant>());
try
{
    Marshal.StructureToPtr(v, ptr, false);
    var round = Marshal.PtrToStructure<Variant>(ptr);
    Console.WriteLine($"marshal: {round.Kind} {round.Value}");
}
finally
{
    Marshal.FreeHGlobal(ptr);
}

IntPtr evPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ExprVariant>());
try
{
    var src = new ExprVariant { Type = 5, Mat = new MatrixLike { M11 = 1.0, M12 = 2.0, M21 = 3.0, M22 = 4.0 } };
    Marshal.StructureToPtr(src, evPtr, false);
    var round = Marshal.PtrToStructure<ExprVariant>(evPtr);
    Console.WriteLine($"marshal-ev: {round.Type} {round.Mat.M11} {round.Mat.M12} {round.Mat.M21} {round.Mat.M22}");
}
finally
{
    Marshal.FreeHGlobal(evPtr);
}

// 5. Explicit structs with Pack = 1 and Pack = 4.
var p1 = new VariantPack1 { Kind = 3, Value = 4.5 };
var p4 = new VariantPack4 { Kind = 4, Value = 5.5 };
Console.WriteLine($"p1: {p1.Kind} {p1.Value} {Marshal.SizeOf<VariantPack1>()} {Unsafe.SizeOf<VariantPack1>()} {Marshal.OffsetOf<Wrap<VariantPack1>>("V")}");
Console.WriteLine($"p4: {p4.Kind} {p4.Value} {Marshal.SizeOf<VariantPack4>()} {Unsafe.SizeOf<VariantPack4>()} {Marshal.OffsetOf<Wrap<VariantPack4>>("V")}");

[StructLayout(LayoutKind.Sequential)]
struct Wrap<T> where T : struct { public byte Pad; public T V; }

[StructLayout(LayoutKind.Explicit)]
struct Variant
{
    [FieldOffset(0)] public int Kind;
    [FieldOffset(4)] public double Value;
}

struct Vec3D { public double X, Y, Z; }
struct MatrixLike { public double M11, M12, M21, M22; }

[StructLayout(LayoutKind.Explicit)]
struct ExprVariant
{
    [FieldOffset(0)] public int Type;
    [FieldOffset(4)] public bool Bool;
    [FieldOffset(4)] public double Double;
    [FieldOffset(4)] public Vector4 Vec4;
    [FieldOffset(4)] public Vec3D Vec;
    [FieldOffset(4)] public MatrixLike Mat;
}

[StructLayout(LayoutKind.Explicit, Pack = 1)]
struct VariantPack1
{
    [FieldOffset(0)] public int Kind;
    [FieldOffset(4)] public double Value;
}

[StructLayout(LayoutKind.Explicit, Pack = 4)]
struct VariantPack4
{
    [FieldOffset(0)] public int Kind;
    [FieldOffset(4)] public double Value;
}
