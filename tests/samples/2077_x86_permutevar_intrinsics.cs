// AVX2/AVX-512 PermuteVar* and PermuteVar*x2 intrinsics (including 128-bit VL single-source
// PermuteVar8x16 and PermuteVar16x8) across runtime and constant index vectors with high bits set.
// Software fallback mirrors hardware lane bitmasking so output is byte-identical across all targets.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

class Program
{
    static long Hash1(int count, Func<int, long> lane, Func<int, int> idx)
    {
        long h = 17;
        for (int i = 0; i < count; i++)
            h = unchecked(h * 31 + lane(idx(i) & (count - 1)));
        return h;
    }

    static long Hash2(int count, Func<int, long> lo, Func<int, long> hi, Func<int, int> idx)
    {
        long h = 23;
        int mask = count * 2 - 1;
        for (int i = 0; i < count; i++)
        {
            int k = idx(i) & mask;
            h = unchecked(h * 31 + (k < count ? lo(k) : hi(k - count)));
        }
        return h;
    }

    static long SumV128<T>(Vector128<T> v) where T : unmanaged
    {
        long h = 17;
        for (int i = 0; i < Vector128<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    static long SumV256<T>(Vector256<T> v) where T : unmanaged
    {
        long h = 17;
        for (int i = 0; i < Vector256<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    static long SumV512<T>(Vector512<T> v) where T : unmanaged
    {
        long h = 17;
        for (int i = 0; i < Vector512<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    static long Sum2V128<T>(Vector128<T> v) where T : unmanaged
    {
        long h = 23;
        for (int i = 0; i < Vector128<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    static long Sum2V256<T>(Vector256<T> v) where T : unmanaged
    {
        long h = 23;
        for (int i = 0; i < Vector256<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    static long Sum2V512<T>(Vector512<T> v) where T : unmanaged
    {
        long h = 23;
        for (int i = 0; i < Vector512<T>.Count; i++)
            h = unchecked(h * 31 + Convert.ToInt64(v.GetElement(i)));
        return h;
    }

    // Runtime-opaque helpers prevent LLVM from constant-folding the index vector.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<int> RtPerm8x32I(Vector256<int> s, Vector256<int> idx) => Avx2.PermuteVar8x32(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<uint> RtPerm8x32U(Vector256<uint> s, Vector256<uint> idx) => Avx2.PermuteVar8x32(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<float> RtPerm8x32F(Vector256<float> s, Vector256<int> idx) => Avx2.PermuteVar8x32(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<int> RtPerm16x32I(Vector512<int> s, Vector512<int> idx) => Avx512F.PermuteVar16x32(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<uint> RtPerm16x32U(Vector512<uint> s, Vector512<uint> idx) => Avx512F.PermuteVar16x32(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<float> RtPerm16x32F(Vector512<float> s, Vector512<int> idx) => Avx512F.PermuteVar16x32(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<long> RtPerm8x64L(Vector512<long> s, Vector512<long> idx) => Avx512F.PermuteVar8x64(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<ulong> RtPerm8x64UL(Vector512<ulong> s, Vector512<ulong> idx) => Avx512F.PermuteVar8x64(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<double> RtPerm8x64D(Vector512<double> s, Vector512<long> idx) => Avx512F.PermuteVar8x64(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<long> RtPerm4x64L(Vector256<long> s, Vector256<long> idx) => Avx512F.VL.PermuteVar4x64(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<ulong> RtPerm4x64UL(Vector256<ulong> s, Vector256<ulong> idx) => Avx512F.VL.PermuteVar4x64(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<double> RtPerm4x64D(Vector256<double> s, Vector256<long> idx) => Avx512F.VL.PermuteVar4x64(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<short> RtPerm32x16S(Vector512<short> s, Vector512<short> idx) => Avx512BW.PermuteVar32x16(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<ushort> RtPerm32x16US(Vector512<ushort> s, Vector512<ushort> idx) => Avx512BW.PermuteVar32x16(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<short> RtPerm16x16S(Vector256<short> s, Vector256<short> idx) => Avx512BW.VL.PermuteVar16x16(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<ushort> RtPerm16x16US(Vector256<ushort> s, Vector256<ushort> idx) => Avx512BW.VL.PermuteVar16x16(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<short> RtPerm8x16S(Vector128<short> s, Vector128<short> idx) => Avx512BW.VL.PermuteVar8x16(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<ushort> RtPerm8x16US(Vector128<ushort> s, Vector128<ushort> idx) => Avx512BW.VL.PermuteVar8x16(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<byte> RtPerm64x8B(Vector512<byte> s, Vector512<byte> idx) => Avx512Vbmi.PermuteVar64x8(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<sbyte> RtPerm64x8SB(Vector512<sbyte> s, Vector512<sbyte> idx) => Avx512Vbmi.PermuteVar64x8(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<byte> RtPerm32x8B(Vector256<byte> s, Vector256<byte> idx) => Avx512Vbmi.VL.PermuteVar32x8(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<sbyte> RtPerm32x8SB(Vector256<sbyte> s, Vector256<sbyte> idx) => Avx512Vbmi.VL.PermuteVar32x8(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<byte> RtPerm16x8B(Vector128<byte> s, Vector128<byte> idx) => Avx512Vbmi.VL.PermuteVar16x8(s, idx);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<sbyte> RtPerm16x8SB(Vector128<sbyte> s, Vector128<sbyte> idx) => Avx512Vbmi.VL.PermuteVar16x8(s, idx);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<byte> RtPerm2_16x8(Vector128<byte> lo, Vector128<byte> idx, Vector128<byte> hi) => Avx512Vbmi.VL.PermuteVar16x8x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<byte> RtPerm2_32x8(Vector256<byte> lo, Vector256<byte> idx, Vector256<byte> hi) => Avx512Vbmi.VL.PermuteVar32x8x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<byte> RtPerm2_64x8(Vector512<byte> lo, Vector512<byte> idx, Vector512<byte> hi) => Avx512Vbmi.PermuteVar64x8x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<short> RtPerm2_8x16(Vector128<short> lo, Vector128<short> idx, Vector128<short> hi) => Avx512BW.VL.PermuteVar8x16x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<short> RtPerm2_16x16(Vector256<short> lo, Vector256<short> idx, Vector256<short> hi) => Avx512BW.VL.PermuteVar16x16x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<short> RtPerm2_32x16(Vector512<short> lo, Vector512<short> idx, Vector512<short> hi) => Avx512BW.PermuteVar32x16x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<int> RtPerm2_4x32I(Vector128<int> lo, Vector128<int> idx, Vector128<int> hi) => Avx512F.VL.PermuteVar4x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<float> RtPerm2_4x32F(Vector128<float> lo, Vector128<int> idx, Vector128<float> hi) => Avx512F.VL.PermuteVar4x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<int> RtPerm2_8x32I(Vector256<int> lo, Vector256<int> idx, Vector256<int> hi) => Avx512F.VL.PermuteVar8x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<float> RtPerm2_8x32F(Vector256<float> lo, Vector256<int> idx, Vector256<float> hi) => Avx512F.VL.PermuteVar8x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<int> RtPerm2_16x32I(Vector512<int> lo, Vector512<int> idx, Vector512<int> hi) => Avx512F.PermuteVar16x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<float> RtPerm2_16x32F(Vector512<float> lo, Vector512<int> idx, Vector512<float> hi) => Avx512F.PermuteVar16x32x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<long> RtPerm2_2x64L(Vector128<long> lo, Vector128<long> idx, Vector128<long> hi) => Avx512F.VL.PermuteVar2x64x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<double> RtPerm2_2x64D(Vector128<double> lo, Vector128<long> idx, Vector128<double> hi) => Avx512F.VL.PermuteVar2x64x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<long> RtPerm2_4x64L(Vector256<long> lo, Vector256<long> idx, Vector256<long> hi) => Avx512F.VL.PermuteVar4x64x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector256<double> RtPerm2_4x64D(Vector256<double> lo, Vector256<long> idx, Vector256<double> hi) => Avx512F.VL.PermuteVar4x64x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<long> RtPerm2_8x64L(Vector512<long> lo, Vector512<long> idx, Vector512<long> hi) => Avx512F.PermuteVar8x64x2(lo, idx, hi);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector512<double> RtPerm2_8x64D(Vector512<double> lo, Vector512<long> idx, Vector512<double> hi) => Avx512F.PermuteVar8x64x2(lo, idx, hi);

    static int Idx1(int i) => (i * 5 + 3) | 0x40;
    static int Idx2(int i) => (i * 3 + 1) | 0x40;
    static int ConstShift(int i) => i + 1;

    static void Main()
    {
        // 1. Avx2.PermuteVar8x32
        {
            long hI = Hash1(8, k => 10 + k, Idx1);
            long hU = Hash1(8, k => 20 + k, Idx1);
            long hF = Hash1(8, k => 1 + k, Idx1);
            long hC = Hash1(8, k => 10 + k, ConstShift);
            if (Avx2.IsSupported)
            {
                var idx = Vector256.Create(Idx1(0), Idx1(1), Idx1(2), Idx1(3), Idx1(4), Idx1(5), Idx1(6), Idx1(7));
                var cidx = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
                hI = SumV256(RtPerm8x32I(Vector256.Create(10, 11, 12, 13, 14, 15, 16, 17), idx));
                hU = SumV256(RtPerm8x32U(Vector256.Create(20u, 21u, 22u, 23u, 24u, 25u, 26u, 27u), idx.AsUInt32()));
                hF = SumV256(RtPerm8x32F(Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f), idx));
                hC = SumV256(Avx2.PermuteVar8x32(Vector256.Create(10, 11, 12, 13, 14, 15, 16, 17), cidx));
            }
            Console.WriteLine($"avx2={hI},{hU},{hF},{hC}");
        }

        // 2. Avx512F + Avx512F.VL single-source and two-source
        {
            long h16I = Hash1(16, k => 10 + k, Idx1);
            long h16U = Hash1(16, k => 30 + k, Idx1);
            long h16F = Hash1(16, k => 1 + k, Idx1);
            long h8L = Hash1(8, k => 100 + k, Idx1);
            long h8UL = Hash1(8, k => 200 + k, Idx1);
            long h8D = Hash1(8, k => 1 + k, Idx1);
            if (Avx512F.IsSupported)
            {
                var i16 = Vector512.Create(Idx1(0), Idx1(1), Idx1(2), Idx1(3), Idx1(4), Idx1(5), Idx1(6), Idx1(7),
                    Idx1(8), Idx1(9), Idx1(10), Idx1(11), Idx1(12), Idx1(13), Idx1(14), Idx1(15));
                h16I = SumV512(RtPerm16x32I(Vector512.CreateSequence(10, 1), i16));
                h16U = SumV512(RtPerm16x32U(Vector512.CreateSequence(30u, 1u), i16.AsUInt32()));
                h16F = SumV512(RtPerm16x32F(Vector512.CreateSequence(1f, 1f), i16));
                var i8 = Vector512.Create((long)Idx1(0), Idx1(1), Idx1(2), Idx1(3), Idx1(4), Idx1(5), Idx1(6), Idx1(7));
                h8L = SumV512(RtPerm8x64L(Vector512.CreateSequence(100L, 1L), i8));
                h8UL = SumV512(RtPerm8x64UL(Vector512.CreateSequence(200UL, 1UL), i8.AsUInt64()));
                h8D = SumV512(RtPerm8x64D(Vector512.CreateSequence(1.0, 1.0), i8));
            }
            long h2_16I = Hash2(16, k => 10 + k, k => 50 + k, Idx2);
            long h2_16F = Hash2(16, k => 1 + k, k => 20 + k, Idx2);
            long h2_8L = Hash2(8, k => 100 + k, k => 300 + k, Idx2);
            long h2_8D = Hash2(8, k => 1 + k, k => 10 + k, Idx2);
            if (Avx512F.IsSupported)
            {
                var i16 = Vector512.Create(Idx2(0), Idx2(1), Idx2(2), Idx2(3), Idx2(4), Idx2(5), Idx2(6), Idx2(7),
                    Idx2(8), Idx2(9), Idx2(10), Idx2(11), Idx2(12), Idx2(13), Idx2(14), Idx2(15));
                h2_16I = Sum2V512(RtPerm2_16x32I(Vector512.CreateSequence(10, 1), i16, Vector512.CreateSequence(50, 1)));
                h2_16F = Sum2V512(RtPerm2_16x32F(Vector512.CreateSequence(1f, 1f), i16, Vector512.CreateSequence(20f, 1f)));
                var i8 = Vector512.Create((long)Idx2(0), Idx2(1), Idx2(2), Idx2(3), Idx2(4), Idx2(5), Idx2(6), Idx2(7));
                h2_8L = Sum2V512(RtPerm2_8x64L(Vector512.CreateSequence(100L, 1L), i8, Vector512.CreateSequence(300L, 1L)));
                h2_8D = Sum2V512(RtPerm2_8x64D(Vector512.CreateSequence(1.0, 1.0), i8, Vector512.CreateSequence(10.0, 1.0)));
            }
            long h4L = Hash1(4, k => 10 + k, Idx1);
            long h4UL = Hash1(4, k => 20 + k, Idx1);
            long h4D = Hash1(4, k => 1 + k, Idx1);
            long h2_4I = Hash2(4, k => 10 + k, k => 30 + k, Idx2);
            long h2_4F = Hash2(4, k => 1 + k, k => 10 + k, Idx2);
            long h2_8I = Hash2(8, k => 10 + k, k => 40 + k, Idx2);
            long h2_8F = Hash2(8, k => 1 + k, k => 20 + k, Idx2);
            long h2_2L = Hash2(2, k => 10 + k, k => 30 + k, Idx2);
            long h2_2D = Hash2(2, k => 1 + k, k => 10 + k, Idx2);
            long h2_4L = Hash2(4, k => 10 + k, k => 30 + k, Idx2);
            long h2_4D = Hash2(4, k => 1 + k, k => 10 + k, Idx2);
            if (Avx512F.VL.IsSupported)
            {
                var i4L = Vector256.Create((long)Idx1(0), Idx1(1), Idx1(2), Idx1(3));
                h4L = SumV256(RtPerm4x64L(Vector256.CreateSequence(10L, 1L), i4L));
                h4UL = SumV256(RtPerm4x64UL(Vector256.CreateSequence(20UL, 1UL), i4L.AsUInt64()));
                h4D = SumV256(RtPerm4x64D(Vector256.CreateSequence(1.0, 1.0), i4L));
                var i4 = Vector128.Create(Idx2(0), Idx2(1), Idx2(2), Idx2(3));
                h2_4I = Sum2V128(RtPerm2_4x32I(Vector128.CreateSequence(10, 1), i4, Vector128.CreateSequence(30, 1)));
                h2_4F = Sum2V128(RtPerm2_4x32F(Vector128.CreateSequence(1f, 1f), i4, Vector128.CreateSequence(10f, 1f)));
                var i8 = Vector256.Create(Idx2(0), Idx2(1), Idx2(2), Idx2(3), Idx2(4), Idx2(5), Idx2(6), Idx2(7));
                h2_8I = Sum2V256(RtPerm2_8x32I(Vector256.CreateSequence(10, 1), i8, Vector256.CreateSequence(40, 1)));
                h2_8F = Sum2V256(RtPerm2_8x32F(Vector256.CreateSequence(1f, 1f), i8, Vector256.CreateSequence(20f, 1f)));
                var i2L = Vector128.Create((long)Idx2(0), Idx2(1));
                h2_2L = Sum2V128(RtPerm2_2x64L(Vector128.CreateSequence(10L, 1L), i2L, Vector128.CreateSequence(30L, 1L)));
                h2_2D = Sum2V128(RtPerm2_2x64D(Vector128.CreateSequence(1.0, 1.0), i2L, Vector128.CreateSequence(10.0, 1.0)));
                var i4L2 = Vector256.Create((long)Idx2(0), Idx2(1), Idx2(2), Idx2(3));
                h2_4L = Sum2V256(RtPerm2_4x64L(Vector256.CreateSequence(10L, 1L), i4L2, Vector256.CreateSequence(30L, 1L)));
                h2_4D = Sum2V256(RtPerm2_4x64D(Vector256.CreateSequence(1.0, 1.0), i4L2, Vector256.CreateSequence(10.0, 1.0)));
            }
            Console.WriteLine($"f={h16I},{h16U},{h16F},{h8L},{h8UL},{h8D}");
            Console.WriteLine($"f2={h2_16I},{h2_16F},{h2_8L},{h2_8D},{h4L},{h4UL},{h4D},{h2_4I},{h2_4F},{h2_8I},{h2_8F},{h2_2L},{h2_2D},{h2_4L},{h2_4D}");
        }

        // 3. Avx512BW + Avx512BW.VL (including 128-bit single-source PermuteVar8x16 and constant-mask PermuteVar32x16x2)
        {
            long h32S = Hash1(32, k => 10 + k, Idx1);
            long h32US = Hash1(32, k => 50 + k, Idx1);
            long h2_32S = Hash2(32, k => 10 + k, k => 100 + k, Idx2);
            long h2_32C = Hash2(32, k => 10 + k, k => 100 + k, ConstShift);
            long h16S = Hash1(16, k => 10 + k, Idx1);
            long h16US = Hash1(16, k => 40 + k, Idx1);
            long h2_16S = Hash2(16, k => 10 + k, k => 60 + k, Idx2);
            long h8S = Hash1(8, k => 10 + k, Idx1);
            long h8US = Hash1(8, k => 30 + k, Idx1);
            long h2_8S = Hash2(8, k => 10 + k, k => 30 + k, Idx2);
            if (Avx512BW.IsSupported)
            {
                var i32 = Vector512.CreateSequence((short)3, (short)5) | Vector512.Create((short)0x40);
                h32S = SumV512(RtPerm32x16S(Vector512.CreateSequence((short)10, (short)1), i32));
                h32US = SumV512(RtPerm32x16US(Vector512.CreateSequence((ushort)50, (ushort)1), i32.AsUInt16()));
                var i32b = Vector512.CreateSequence((short)1, (short)3) | Vector512.Create((short)0x40);
                h2_32S = Sum2V512(RtPerm2_32x16(Vector512.CreateSequence((short)10, (short)1), i32b, Vector512.CreateSequence((short)100, (short)1)));
                h2_32C = Sum2V512(Avx512BW.PermuteVar32x16x2(Vector512.CreateSequence((short)10, (short)1), Vector512.CreateSequence((short)1, (short)1), Vector512.CreateSequence((short)100, (short)1)));
            }
            if (Avx512BW.VL.IsSupported)
            {
                var i16 = Vector256.CreateSequence((short)3, (short)5) | Vector256.Create((short)0x40);
                h16S = SumV256(RtPerm16x16S(Vector256.CreateSequence((short)10, (short)1), i16));
                h16US = SumV256(RtPerm16x16US(Vector256.CreateSequence((ushort)40, (ushort)1), i16.AsUInt16()));
                var i16b = Vector256.CreateSequence((short)1, (short)3) | Vector256.Create((short)0x40);
                h2_16S = Sum2V256(RtPerm2_16x16(Vector256.CreateSequence((short)10, (short)1), i16b, Vector256.CreateSequence((short)60, (short)1)));
                var i8 = Vector128.CreateSequence((short)3, (short)5) | Vector128.Create((short)0x40);
                h8S = SumV128(RtPerm8x16S(Vector128.CreateSequence((short)10, (short)1), i8));
                h8US = SumV128(RtPerm8x16US(Vector128.CreateSequence((ushort)30, (ushort)1), i8.AsUInt16()));
                var i8b = Vector128.CreateSequence((short)1, (short)3) | Vector128.Create((short)0x40);
                h2_8S = Sum2V128(RtPerm2_8x16(Vector128.CreateSequence((short)10, (short)1), i8b, Vector128.CreateSequence((short)30, (short)1)));
            }
            Console.WriteLine($"bw={h32S},{h32US},{h2_32S},{h2_32C},{h16S},{h16US},{h2_16S},{h8S},{h8US},{h2_8S}");
        }

        // 4. Avx512Vbmi + Avx512Vbmi.VL (including 128-bit single-source PermuteVar16x8)
        {
            long h64B = Hash1(64, k => k, Idx1);
            long h64SB = Hash1(64, k => k - 32, Idx1);
            long h2_64B = Hash2(64, k => k, k => 64 + k, Idx2);
            long h32B = Hash1(32, k => k, Idx1);
            long h32SB = Hash1(32, k => k - 16, Idx1);
            long h2_32B = Hash2(32, k => k, k => 32 + k, Idx2);
            long h16B = Hash1(16, k => k, Idx1);
            long h16SB = Hash1(16, k => k - 8, Idx1);
            long h2_16B = Hash2(16, k => k, k => 16 + k, Idx2);
            if (Avx512Vbmi.IsSupported)
            {
                var i64 = Vector512.CreateSequence((byte)3, (byte)5) | Vector512.Create((byte)0x40);
                h64B = SumV512(RtPerm64x8B(Vector512.CreateSequence((byte)0, (byte)1), i64));
                h64SB = SumV512(RtPerm64x8SB(Vector512.CreateSequence((sbyte)-32, (sbyte)1), i64.AsSByte()));
                var i64b = Vector512.CreateSequence((byte)1, (byte)3) | Vector512.Create((byte)0x40);
                h2_64B = Sum2V512(RtPerm2_64x8(Vector512.CreateSequence((byte)0, (byte)1), i64b, Vector512.CreateSequence((byte)64, (byte)1)));
            }
            if (Avx512Vbmi.VL.IsSupported)
            {
                var i32 = Vector256.CreateSequence((byte)3, (byte)5) | Vector256.Create((byte)0x40);
                h32B = SumV256(RtPerm32x8B(Vector256.CreateSequence((byte)0, (byte)1), i32));
                h32SB = SumV256(RtPerm32x8SB(Vector256.CreateSequence((sbyte)-16, (sbyte)1), i32.AsSByte()));
                var i32b = Vector256.CreateSequence((byte)1, (byte)3) | Vector256.Create((byte)0x40);
                h2_32B = Sum2V256(RtPerm2_32x8(Vector256.CreateSequence((byte)0, (byte)1), i32b, Vector256.CreateSequence((byte)32, (byte)1)));
                var i16 = Vector128.CreateSequence((byte)3, (byte)5) | Vector128.Create((byte)0x40);
                h16B = SumV128(RtPerm16x8B(Vector128.CreateSequence((byte)0, (byte)1), i16));
                h16SB = SumV128(RtPerm16x8SB(Vector128.CreateSequence((sbyte)-8, (sbyte)1), i16.AsSByte()));
                var i16b = Vector128.CreateSequence((byte)1, (byte)3) | Vector128.Create((byte)0x40);
                h2_16B = Sum2V128(RtPerm2_16x8(Vector128.CreateSequence((byte)0, (byte)1), i16b, Vector128.CreateSequence((byte)16, (byte)1)));
            }
            Console.WriteLine($"vbmi={h64B},{h64SB},{h2_64B},{h32B},{h32SB},{h2_32B},{h16B},{h16SB},{h2_16B}");
        }
    }
}
