#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

// Regression tests for:
// 1. Vector128 / Vector64 integer Sum and Dot (llvm.vector.reduce.add) across all widths with wrapping overflow.
// 2. Vector128 / Vector64 floating-point MinNumber and MaxNumber (NaN payloads and signed zeros, constant and dynamic).
// 3. Shared ReverseThunks dispatch (multi-slot distinct pointers, small & large structs by value, [MarshalAs(I1)] bool).
// 4. Cold throw paths (NullCheck, array bounds, Math.Clamp bounds) with !prof unlikely branch weights.

static class Program
{
    static string FBits(float f) => BitConverter.SingleToUInt32Bits(f).ToString("X8");
    static string DBits(double d) => BitConverter.DoubleToUInt64Bits(d).ToString("X16");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<float> DynMin128F(Vector128<float> a, Vector128<float> b) => Vector128.MinNumber(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<float> DynMax128F(Vector128<float> a, Vector128<float> b) => Vector128.MaxNumber(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<double> DynMin128D(Vector128<double> a, Vector128<double> b) => Vector128.MinNumber(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<double> DynMax128D(Vector128<double> a, Vector128<double> b) => Vector128.MaxNumber(a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte Sum128U8(Vector128<byte> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static sbyte Sum128I8(Vector128<sbyte> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ushort Sum128U16(Vector128<ushort> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static short Sum128I16(Vector128<short> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static uint Sum128U32(Vector128<uint> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Sum128I32(Vector128<int> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Sum128U64(Vector128<ulong> v) => Vector128.Sum(v);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Sum128I64(Vector128<long> v) => Vector128.Sum(v);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte Dot128U8(Vector128<byte> a, Vector128<byte> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static sbyte Dot128I8(Vector128<sbyte> a, Vector128<sbyte> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ushort Dot128U16(Vector128<ushort> a, Vector128<ushort> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static short Dot128I16(Vector128<short> a, Vector128<short> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static uint Dot128U32(Vector128<uint> a, Vector128<uint> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Dot128I32(Vector128<int> a, Vector128<int> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Dot128U64(Vector128<ulong> a, Vector128<ulong> b) => Vector128.Dot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Dot128I64(Vector128<long> a, Vector128<long> b) => Vector128.Dot(a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ReadAt(int[]? a, int i) => a![i];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ClampChecked(int v, int lo, int hi) => Math.Clamp(v, lo, hi);

    static void Main()
    {
        // 1. Vector128 integer Sum & Dot across all widths (including wrapping overflow)
        var u8a = Vector128.Create((byte)200, 100, 50, 25, 255, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        var u8b = Vector128.Create((byte)3, 5, 7, 11, 2, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47, 53);
        Console.WriteLine($"v128-u8: sum={Sum128U8(u8a)} dot={Dot128U8(u8a, u8b)}");

        var i8a = Vector128.Create((sbyte)120, 120, -100, -100, 127, -128, 1, -1, 50, -50, 33, -17, 9, -4, 2, 7);
        var i8b = Vector128.Create((sbyte)2, -3, 4, -5, 1, 1, 7, -8, 3, 3, -2, 6, 11, -12, 5, -9);
        Console.WriteLine($"v128-i8: sum={Sum128I8(i8a)} dot={Dot128I8(i8a, i8b)}");

        var u16a = Vector128.Create((ushort)60000, 10000, 50000, 65535, 1234, 5678, 9999, 42);
        var u16b = Vector128.Create((ushort)3, 5, 7, 2, 11, 13, 17, 19);
        Console.WriteLine($"v128-u16: sum={Sum128U16(u16a)} dot={Dot128U16(u16a, u16b)}");

        var i16a = Vector128.Create((short)30000, 20000, -32768, 32767, -12345, 6789, -1, 100);
        var i16b = Vector128.Create((short)2, -3, 1, 2, -4, 5, 7, -11);
        Console.WriteLine($"v128-i16: sum={Sum128I16(i16a)} dot={Dot128I16(i16a, i16b)}");

        var u32a = Vector128.Create(0xF0000000u, 0x20000001u, 0xFFFFFFFFu, 12345678u);
        var u32b = Vector128.Create(3u, 5u, 7u, 11u);
        Console.WriteLine($"v128-u32: sum={Sum128U32(u32a)} dot={Dot128U32(u32a, u32b)}");

        var i32a = Vector128.Create(int.MaxValue, 1000, int.MinValue, -42);
        var i32b = Vector128.Create(3, -5, 1, 7);
        Console.WriteLine($"v128-i32: sum={Sum128I32(i32a)} dot={Dot128I32(i32a, i32b)}");

        var u64a = Vector128.Create(0xFFFF_FFFF_FFFF_FFF0UL, 0x0000_0000_0000_0025UL);
        var u64b = Vector128.Create(3UL, 7UL);
        Console.WriteLine($"v128-u64: sum={Sum128U64(u64a)} dot={Dot128U64(u64a, u64b)}");

        var i64a = Vector128.Create(long.MaxValue, 12345L);
        var i64b = Vector128.Create(2L, -3L);
        Console.WriteLine($"v128-i64: sum={Sum128I64(i64a)} dot={Dot128I64(i64a, i64b)}");

        var nintOk = Vector128.Sum(Vector128.Create((nint)7)) == (nint)(7 * Vector128<nint>.Count)
            && Vector128.Dot(Vector128.Create((nint)3), Vector128.Create((nint)5)) == (nint)(15 * Vector128<nint>.Count)
            && Vector128.Sum(Vector128.Create((nuint)9)) == (nuint)(9 * Vector128<nuint>.Count);
        Console.WriteLine($"native-int-ok: {nintOk}");

        // 2. Floating-point MinNumber / MaxNumber (constant-folded and dynamic)
        float nan1 = BitConverter.UInt32BitsToSingle(0x7FC00001);
        float nan2 = BitConverter.UInt32BitsToSingle(0x7FC00002);
        var fa = Vector128.Create(+0.0f, -0.0f, nan1, nan1);
        var fb = Vector128.Create(-0.0f, +0.0f, 3.5f, nan2);
        var cMinF = Vector128.MinNumber(Vector128.Create(+0.0f, -0.0f, float.NaN, 2.0f), Vector128.Create(-0.0f, +0.0f, 5.0f, float.NaN));
        var cMaxF = Vector128.MaxNumber(Vector128.Create(+0.0f, -0.0f, float.NaN, 2.0f), Vector128.Create(-0.0f, +0.0f, 5.0f, float.NaN));
        var dMinF = DynMin128F(fa, fb);
        var dMaxF = DynMax128F(fa, fb);
        Console.WriteLine($"minnum128f-const: {FBits(cMinF[0])} {FBits(cMinF[1])} {FBits(cMinF[2])} {FBits(cMinF[3])}");
        Console.WriteLine($"maxnum128f-const: {FBits(cMaxF[0])} {FBits(cMaxF[1])} {FBits(cMaxF[2])} {FBits(cMaxF[3])}");
        Console.WriteLine($"minnum128f-dyn:   {FBits(dMinF[0])} {FBits(dMinF[1])} {FBits(dMinF[2])} {FBits(dMinF[3])}");
        Console.WriteLine($"maxnum128f-dyn:   {FBits(dMaxF[0])} {FBits(dMaxF[1])} {FBits(dMaxF[2])} {FBits(dMaxF[3])}");

        double dnan1 = BitConverter.UInt64BitsToDouble(0x7FF8000000000001UL);
        double dnan2 = BitConverter.UInt64BitsToDouble(0x7FF8000000000002UL);
        var dMinD = DynMin128D(Vector128.Create(+0.0, dnan1), Vector128.Create(-0.0, dnan2));
        var dMaxD = DynMax128D(Vector128.Create(-0.0, 4.25), Vector128.Create(+0.0, dnan1));
        Console.WriteLine($"minnum128d-dyn:   {DBits(dMinD[0])} {DBits(dMinD[1])}");
        Console.WriteLine($"maxnum128d-dyn:   {DBits(dMaxD[0])} {DBits(dMaxD[1])}");

        // 3. Shared ReverseThunks dispatch (multi-slot + struct-by-value + [MarshalAs(I1)] bool)
        unsafe
        {
            // Multi-slot distinct function pointers and dispatch across 10 live delegates
            var dels = new SlotOp[10];
            var ptrs = new IntPtr[10];
            for (int i = 0; i < dels.Length; i++)
            {
                int slot = i;
                dels[i] = (a, b) => a * 100 + b * 10 + slot;
                ptrs[i] = Marshal.GetFunctionPointerForDelegate(dels[i]);
            }
            bool allDistinct = true;
            for (int i = 0; i < ptrs.Length; i++)
                for (int j = i + 1; j < ptrs.Length; j++)
                    if (ptrs[i] == ptrs[j]) allDistinct = false;
            int multiSum = 0;
            for (int i = 0; i < ptrs.Length; i++)
                multiSum += ((delegate* unmanaged<int, int, int>)ptrs[i])(i + 1, 2);
            GC.KeepAlive(dels);
            Console.WriteLine($"multi-slot: distinct={allDistinct} sum={multiSum}");

            // Register-passed struct + [MarshalAs(UnmanagedType.I1)] bool param & return
            StructBoolOp sb1 = (pair, invert) => invert ? (pair.A < pair.B) : (pair.A > pair.B);
            StructBoolOp sb2 = (pair, invert) => invert ? (pair.A == pair.B) : (pair.A != pair.B);
            var sbPtr1 = (delegate* unmanaged<SmallPair, byte, byte>)Marshal.GetFunctionPointerForDelegate(sb1);
            var sbPtr2 = (delegate* unmanaged<SmallPair, byte, byte>)Marshal.GetFunctionPointerForDelegate(sb2);
            var p1 = new SmallPair { A = 10, B = 20 };
            Console.WriteLine($"struct-i1: {sbPtr1(p1, 0)} {sbPtr1(p1, 1)} {sbPtr2(p1, 0)} {sbPtr2(p1, 1)}");
            GC.KeepAlive(sb1);
            GC.KeepAlive(sb2);

            // Large byval + sret struct (32 bytes) with [MarshalAs(UnmanagedType.I1)] bool
            BigStructOp big1 = (q, negate) => negate
                ? new BigQuad { A = -q.A, B = -q.B, C = -q.C, D = -q.D }
                : new BigQuad { A = q.A + 1, B = q.B + 2, C = q.C + 3, D = q.D + 4 };
            BigStructOp big2 = (q, negate) => new BigQuad { A = q.D, B = q.C, C = q.B, D = q.A + (negate ? 100 : 0) };
            var bigPtr1 = (delegate* unmanaged<BigQuad, byte, BigQuad>)Marshal.GetFunctionPointerForDelegate(big1);
            var bigPtr2 = (delegate* unmanaged<BigQuad, byte, BigQuad>)Marshal.GetFunctionPointerForDelegate(big2);
            var q0 = new BigQuad { A = 10, B = 20, C = 30, D = 40 };
            var r1 = bigPtr1(q0, 0);
            var r2 = bigPtr1(q0, 1);
            var r3 = bigPtr2(q0, 1);
            Console.WriteLine($"big-struct: ({r1.A},{r1.B},{r1.C},{r1.D}) ({r2.A},{r2.B},{r2.C},{r2.D}) ({r3.A},{r3.B},{r3.C},{r3.D})");
            GC.KeepAlive(big1);
            GC.KeepAlive(big2);
        }

        // 4. Cold throw paths (!prof unlikely branch weights)
        Console.WriteLine($"clamp-ok: {ClampChecked(15, 0, 10)}");
        try { _ = ClampChecked(5, 10, 0); }
        catch (ArgumentException) { Console.WriteLine("clamp-throw: ArgumentException"); }
        try { _ = ReadAt(null, 0); }
        catch (NullReferenceException) { Console.WriteLine("null-throw: NullReferenceException"); }
        try { _ = ReadAt([1, 2, 3], 5); }
        catch (IndexOutOfRangeException) { Console.WriteLine("bounds-throw: IndexOutOfRangeException"); }
    }
}

struct SmallPair
{
    public int A;
    public int B;
}

struct BigQuad
{
    public long A;
    public long B;
    public long C;
    public long D;
}

delegate int SlotOp(int a, int b);

[return: MarshalAs(UnmanagedType.I1)]
delegate bool StructBoolOp(SmallPair pair, [MarshalAs(UnmanagedType.I1)] bool invert);

delegate BigQuad BigStructOp(BigQuad quad, [MarshalAs(UnmanagedType.I1)] bool negate);
