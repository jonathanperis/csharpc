using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace IlExplicitLayout;

public struct Node
{
    public uint Count;
    public ushort Parent;
    public byte Value;
    public byte Bits;
}

[InlineArray(512)]
public struct NodeArray
{
    private Node _e0;
}

public struct TableWork
{
    public NodeArray Nodes;
    public uint Tail;
}

[StructLayout(LayoutKind.Explicit)]
public unsafe struct UnionWithFixedBuffer
{
    [FieldOffset(0)] public TableWork Work;
    [FieldOffset(0)] public fixed uint Hist[1024];
}

public unsafe struct OuterTable
{
    public fixed uint Count[256];
    public uint Flag;
    public UnionWithFixedBuffer Workspaces;
}

[StructLayout(LayoutKind.Explicit)]
public unsafe struct UnionFixedLargestWithAlignedField
{
    [FieldOffset(0)] public fixed uint Data[16];
    [FieldOffset(0)] public ulong Head;
}

[StructLayout(LayoutKind.Explicit)]
public unsafe struct DisjointExplicitFixed
{
    [FieldOffset(0)] public uint Tag;
    [FieldOffset(4)] public fixed uint Words[4];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct PackedFixed
{
    public byte Tag;
    public fixed uint Words[4];
}

public struct Vec3D
{
    public double X, Y, Z;
}

[StructLayout(LayoutKind.Explicit)]
public struct UnalignedExplicitUnion
{
    [FieldOffset(0)] public int Tag;
    [FieldOffset(4)] public double D;
    [FieldOffset(4)] public Vec3D V;
}

public static unsafe class Probes
{
    public static int SizeOfOuter() => Unsafe.SizeOf<OuterTable>();
    public static int SizeOfUnion() => Unsafe.SizeOf<UnionWithFixedBuffer>();
    public static int SizeOfUnionAligned() => Unsafe.SizeOf<UnionFixedLargestWithAlignedField>();
    public static int SizeOfDisjoint() => Unsafe.SizeOf<DisjointExplicitFixed>();
    public static int SizeOfPacked() => Unsafe.SizeOf<PackedFixed>();
    public static int SizeOfUnaligned() => Unsafe.SizeOf<UnalignedExplicitUnion>();

    public static string CheckUnaligned()
    {
        UnalignedExplicitUnion u = default;
        u.Tag = 7;
        u.D = 2.5;
        var d = u.D;
        u.V = new Vec3D { X = 1.25, Y = -3.5, Z = 9.0 };
        return $"{u.Tag} {d} {u.V.X} {u.V.Y} {u.V.Z} {u.D}";
    }

    public static string CheckUnionOverlay()
    {
        OuterTable t = default;
        t.Flag = 7;
        t.Workspaces.Hist[0] = 0x11223344u;
        t.Workspaces.Hist[1] = 0x00020001u;
        t.Workspaces.Hist[1023] = 99u;
        uint c0 = t.Workspaces.Work.Nodes[0].Count;
        ushort p0 = t.Workspaces.Work.Nodes[0].Parent;
        t.Workspaces.Work.Tail = 55u;
        return $"{t.Flag} {c0:x} {p0} {t.Workspaces.Hist[1023]} {t.Workspaces.Work.Tail}";
    }

    public static string CheckAlignedAndPacked()
    {
        UnionFixedLargestWithAlignedField u = default;
        u.Data[0] = 0x04030201u;
        u.Data[1] = 0x08070605u;
        u.Data[15] = 42u;

        DisjointExplicitFixed d = default;
        d.Tag = 3;
        d.Words[0] = 10;
        d.Words[3] = 40;

        PackedFixed p = default;
        p.Tag = 9;
        p.Words[0] = 100;
        p.Words[3] = 400;

        return $"{u.Head:x} {u.Data[15]} | {d.Tag} {d.Words[0]} {d.Words[3]} | {p.Tag} {p.Words[0]} {p.Words[3]}";
    }
}
