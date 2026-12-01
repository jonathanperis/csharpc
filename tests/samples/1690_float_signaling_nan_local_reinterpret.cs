#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// #551: a float read back from a local the program filled with integer bits. RyuJIT turns the reinterpretation of a local whose
// address goes nowhere else into a bit cast of the value stored there, so a signaling-NaN constant stored as an int reaches it as a
// float constant, which RyuJIT holds as a double: NativeAOT prints it quieted (7FA... -> 7FE...). A local whose address goes into a
// span or a call, pointer arithmetic into a struct RyuJIT promotes into its fields, a float read out of a wider store, a float
// reinterpreted straight back to an int, and a NoInlining method's parameter keep their bits. NativeAOT always optimizes; the
// Debug JIT keeps every one, so this sample is recorded from the PublishAot build.
unsafe static class Program
{
    static string B(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    [MethodImpl(MethodImplOptions.NoInlining)] static string N(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
    [MethodImpl(MethodImplOptions.NoInlining)] static float FromLocal(int i) => *(float*)&i;
    [MethodImpl(MethodImplOptions.NoInlining)] static float FromBits(int bits) => BitConverter.Int32BitsToSingle(bits);
    [StructLayout(LayoutKind.Explicit)] struct Union { [FieldOffset(0)] public int I; [FieldOffset(0)] public float F; }
    struct Wrapper { public int I; }
    struct Pair { public int A; public int B; }
    [StructLayout(LayoutKind.Explicit)] struct Union2 { [FieldOffset(0)] public int A; [FieldOffset(4)] public int B; [FieldOffset(4)] public float F; }

    static void Main()
    {
        int i1 = 0x7FA00001;
        Console.WriteLine($"pointer {B(*(float*)&i1)} {N(*(float*)&i1)}");
        int i2 = 0x7FA00002;
        Console.WriteLine($"Unsafe.As {B(Unsafe.As<int, float>(ref i2))} {N(Unsafe.As<int, float>(ref i2))}");
        int i3 = 0x7FA00003;
        Console.WriteLine($"ReadUnaligned {B(Unsafe.ReadUnaligned<float>(ref Unsafe.As<int, byte>(ref i3)))}");
        Union u = default;
        u.I = unchecked((int)0xFFA00004);
        Console.WriteLine($"union {B(u.F)}");
        var w = new Wrapper { I = 0x7FA00005 };
        Console.WriteLine($"struct {B(Unsafe.As<Wrapper, float>(ref w))} {B(Unsafe.BitCast<Wrapper, float>(new Wrapper { I = 0x7FA00006 }))}");
        var pair = new Pair { A = 0x7FA00007, B = 0x7FA00008 };
        Console.WriteLine($"pair {B(Unsafe.As<Pair, float>(ref pair))} {B(Unsafe.Add(ref Unsafe.As<Pair, float>(ref pair), 1))}");
        Union2 u2 = default;
        u2.B = 0x7FA00015;
        Console.WriteLine($"union at offset 4 {B(u2.F)}");
        var fields = new Pair { A = 0x7FA00016, B = 0x7FA00017 };
        Console.WriteLine($"field address {B(Unsafe.As<int, float>(ref fields.B))} {B(*(float*)&fields.B)}");
        var u3 = new Union2();
        u3.B = 0x7FA00018;
        Console.WriteLine($"union by arithmetic {B(Unsafe.Add(ref Unsafe.As<Union2, float>(ref u3), 1))}");
        int scalar = 0x7FA0001F;
        int scalar2 = 0x7FA00020;
        Console.WriteLine($"scalar by arithmetic of 0 {B(Unsafe.Add(ref Unsafe.As<int, float>(ref scalar), 0))} {B(*((float*)&scalar2 + 0))}");
        var one = new Wrapper { I = 0x7FA00021 };
        var u4 = new Union2();
        u4.A = 0x7FA00022;
        Console.WriteLine($"one field, union by arithmetic of 0 {B(Unsafe.Add(ref Unsafe.As<Wrapper, float>(ref one), 0))} {B(Unsafe.Add(ref Unsafe.As<Union2, float>(ref u4), 0))}");
        int* two = stackalloc int[] { 0x7FA00019, 0x7FA0001A };
        Console.WriteLine($"stackalloc by index {B(((float*)two)[0])} {B(((float*)two)[1])}");
        int* p = stackalloc int[] { 0x7FA00009 };
        Console.WriteLine($"stackalloc {B(*(float*)p)}");
        float f;
        *(int*)&f = 0x7F800001;
        Console.WriteLine($"float written as int {B(f)}");
        int i4 = 0x7FA0000A;
        int copy = i4;
        float g = *(float*)&copy;
        Console.WriteLine($"copy {B(g)} {B(g * 1f)} {B(-g)}");

        // Kept: quiet NaNs, a wider store, an address that goes into a span, a float read only as an int, a NoInlining parameter.
        int quiet = 0x7FC0000B;
        Console.WriteLine($"quiet {B(*(float*)&quiet)}");
        var moved = new Pair { A = 0x7FA0001B, B = 0x7FA0001C };
        Console.WriteLine($"struct by arithmetic {B(*((float*)&moved + 1))} {B(((float*)&moved)[1])} {B(Unsafe.AddByteOffset(ref Unsafe.As<Pair, float>(ref moved), 4))}");
        var zero = new Pair { A = 0x7FA0001D, B = 0x7FA0001E };
        Console.WriteLine($"struct by arithmetic of 0 {B(Unsafe.Add(ref Unsafe.As<Pair, float>(ref zero), 0))}");
        var held = new Pair { A = 0x7FA00023, B = 0x7FA00024 };
        float* next = (float*)&held + 1;
        Console.WriteLine($"struct by arithmetic, held {B(*next)}");
        long wide = 0x7FA0000C;
        Console.WriteLine($"low half of a long {B(*(float*)&wide)}");
        int i5 = 0x7FA0000D;
        Console.WriteLine($"span {B(MemoryMarshal.CreateSpan(ref Unsafe.As<int, float>(ref i5), 1)[0])}");
        Span<int> s = stackalloc int[1];
        s[0] = 0x7FA0000E;
        Console.WriteLine($"span of stackalloc {B(MemoryMarshal.Cast<int, float>(s)[0])}");
        int i6 = 0x7FA0000F;
        Console.WriteLine($"read back as int {BitConverter.SingleToInt32Bits(*(float*)&i6):X8} {Unsafe.As<float, int>(ref Unsafe.As<int, float>(ref i6)):X8}");
        Console.WriteLine($"NoInlining {B(FromLocal(0x7FA00010))} {B(FromBits(0x7FA00011))}");

        // Run time: kept.
        int runTime = int.Parse("2141192210"); // 7FA00012
        Console.WriteLine($"run time {B(*(float*)&runTime)} {B(Unsafe.As<int, float>(ref runTime))}");
        int branch = 0x7FA00013;
        if (runTime == 0) branch = 0x7FA00014;
        Console.WriteLine($"merged {B(*(float*)&branch)}");
    }
}
