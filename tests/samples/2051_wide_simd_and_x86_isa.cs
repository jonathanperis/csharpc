// Wide SIMD (Vector256/Vector512/Vector<T>) and x86-64 AVX/AVX2/FMA/BMI1/BMI2/LZCNT/AVX-512 operations,
// plus runtime-dispatched Span IndexOf/IndexOfAny/LastIndexOf/IndexOf(Span) and LINQ Min/Max across lengths
// spanning SSE2 (< 32/64 B), AVX2, and AVX-512 paths. Output is identical across .NET 11 and all x86-64 ISA levels.
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

static class Program
{
    static void Main()
    {
        // 1. Span searches across short, medium, unaligned, and long lengths (SSE2 / AVX2 / AVX-512 dispatch).
        int[] lengths = [0, 1, 7, 15, 16, 31, 32, 47, 63, 64, 65, 95, 127, 128, 257, 1024];
        long checkBytes = 0, checkChars = 0, checkInts = 0, checkLongs = 0, checkSpan = 0;
        foreach (int len in lengths)
        {
            var buf = new byte[len + 17];
            for (int i = 0; i < buf.Length; i++) buf[i] = (byte)('a' + (i % 23));
            foreach (int off in new[] { 0, 1, 7, 13 })
            {
                var sp = buf.AsSpan(off, len);
                if (len > 0) sp[len - 1] = (byte)':';
                if (len > 2) sp[len / 2] = (byte)'\n';
                checkBytes += sp.IndexOfAny((byte)'\r', (byte)'\n', (byte)':') * 31L + sp.LastIndexOf((byte)':');
                checkBytes += sp.IndexOfAnyExcept((byte)'a') * 7L;
                if (len >= 2)
                {
                    sp[len - 2] = (byte)'X';
                    sp[len - 1] = (byte)'Y';
                    checkSpan += sp.IndexOf("XY"u8);
                    sp[len - 2] = (byte)'b';
                    sp[len - 1] = (byte)':';
                }
            }

            var cbuf = new char[len + 9];
            for (int i = 0; i < cbuf.Length; i++) cbuf[i] = (char)('a' + (i % 23));
            foreach (int off in new[] { 0, 1, 5 })
            {
                var csp = cbuf.AsSpan(off, len);
                if (len > 0) csp[len - 1] = '!';
                if (len > 3) csp[len / 2] = '?';
                checkChars += csp.IndexOfAny('@', '?', '!') * 17L + csp.LastIndexOf('!');
                checkChars += csp.IndexOfAnyExcept('a') * 5L;
                if (len >= 3)
                {
                    csp[len - 3] = 'Q'; csp[len - 2] = 'W'; csp[len - 1] = 'E';
                    checkSpan += csp.IndexOf("QWE".AsSpan()) * 3L;
                }
            }

            var ibuf = new int[len];
            var lbuf = new long[len];
            for (int i = 0; i < len; i++) { ibuf[i] = i * 3 + 1; lbuf[i] = (long)i * 7 - 10; }
            int iv = len > 0 ? ibuf[len - 1] : -99;
            long lv = len > 0 ? lbuf[len - 1] : -99;
            checkInts += ibuf.AsSpan().IndexOf(iv) * 13L + ibuf.AsSpan().LastIndexOf(iv);
            checkInts += ibuf.AsSpan().IndexOf(-12345);
            checkLongs += lbuf.AsSpan().IndexOf(lv) * 11L + lbuf.AsSpan().LastIndexOf(lv);
            checkLongs += lbuf.AsSpan().IndexOf(-123456L);
        }
        Console.WriteLine($"span={checkBytes},{checkChars},{checkInts},{checkLongs},{checkSpan}");

        // 2. LINQ / MemoryExtensions Min/Max including NaN and -0.0/+0.0 edge cases.
        double[] dbls = new double[256];
        float[] flts = new float[256];
        int[] ints = new int[256];
        long[] longs = new long[256];
        for (int i = 0; i < 256; i++)
        {
            dbls[i] = (i - 120) * 0.25;
            flts[i] = (i - 120) * 0.5f;
            ints[i] = (i * 37) % 256 - 100;
            longs[i] = (long)((i * 53) % 256 - 120) * 1000L;
        }
        double[] zeros = new double[128];
        zeros[5] = 0.0;
        zeros[70] = -0.0;
        double[] withNan = (double[])dbls.Clone();
        withNan[190] = double.NaN;
        Console.WriteLine($"mm={ints.AsSpan().Min()},{ints.AsSpan().Max()},{longs.AsSpan().Min()},{longs.AsSpan().Max()},{dbls.AsSpan().Min()},{dbls.AsSpan().Max()},{flts.AsSpan().Min()},{flts.AsSpan().Max()}");
        Console.WriteLine($"mmz={BitConverter.DoubleToInt64Bits(zeros.AsSpan().Min()):X16},{BitConverter.DoubleToInt64Bits(zeros.AsSpan().Max()):X16},{double.IsNaN(withNan.AsSpan().Min())},{withNan.AsSpan().Max()}");

        // 3. CoreLib wide SIMD paths (SearchValues, Ascii, Utf8, Base64, JSON).
        byte[] asciiBuf = Encoding.UTF8.GetBytes(new string('A', 200) + "z");
        char[] charBuf = new char[asciiBuf.Length];
        byte[] b64Enc = new byte[Base64.GetMaxEncodedToUtf8Length(asciiBuf.Length)];
        Base64.EncodeToUtf8(asciiBuf, b64Enc, out _, out int bw);
        byte[] b64Dec = new byte[asciiBuf.Length];
        Base64.DecodeFromUtf8(b64Enc.AsSpan(0, bw), b64Dec, out _, out int dw);
        var svB = SearchValues.Create("\r\n:"u8);
        asciiBuf[150] = (byte)':';
        Console.WriteLine($"bcl={Ascii.IsValid(asciiBuf)},{Ascii.ToUtf16(asciiBuf, charBuf, out int cw)},{cw},{Utf8.IsValid(asciiBuf)},{bw},{dw},{b64Dec[200]},{asciiBuf.AsSpan().IndexOfAny(svB)}");
        using (var doc = JsonDocument.Parse("{\"k\":\"csharpc\",\"v\":[1,2,3,4,5,6,7,8]}"))
            Console.WriteLine($"json={doc.RootElement.GetProperty("k").GetString()},{doc.RootElement.GetProperty("v").GetArrayLength()}");

        // 4. Explicit x86 wide intrinsics checked against portable results (same output on all targets).
        uint x = 0x00F0_1230u;
        ulong lx = 0x0000_00F0_1234_5600ul;
        int lz = Lzcnt.IsSupported ? (int)Lzcnt.LeadingZeroCount(0u) + (int)Lzcnt.LeadingZeroCount(x) : 32 + BitOperations.LeadingZeroCount(x);
        int lz64 = Lzcnt.X64.IsSupported ? (int)Lzcnt.X64.LeadingZeroCount(0ul) + (int)Lzcnt.X64.LeadingZeroCount(lx) : 64 + BitOperations.LeadingZeroCount(lx);
        uint bmi1 = Bmi1.IsSupported
            ? Bmi1.AndNot(0x0Fu, 0xFFu) + Bmi1.ExtractLowestSetBit(x) + Bmi1.ResetLowestSetBit(x) + Bmi1.TrailingZeroCount(0u) + Bmi1.BitFieldExtract(x, 4, 8)
            : (~0x0Fu & 0xFFu) + (x & (0u - x)) + (x & (x - 1u)) + 32u + ((x >> 4) & 0xFFu);
        uint bmi2 = Bmi2.IsSupported
            ? Bmi2.ZeroHighBits(0xFFFFu, 8) + Bmi2.ParallelBitExtract(0xA5A5u, 0x0F0Fu) + Bmi2.ParallelBitDeposit(0x55u, 0x0F0Fu)
            : 0xFFu + 0x55u + 0x0505u;
        Console.WriteLine($"bits={lz},{lz64},{bmi1},{bmi2}");

        float fmaSum = 80f;
        if (Fma.IsSupported)
        {
            var va = Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f);
            var vb = Vector256.Create(2f);
            fmaSum = Vector256.Sum(Fma.MultiplyAdd(va, vb, Vector256<float>.One));
        }
        uint avxMask = 0xFFu;
        int avx2Sum = 136;
        bool avxTestZ = true;
        if (Avx.IsSupported)
        {
            var va = Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f);
            avxMask = (uint)Avx.MoveMask(Avx.Compare(va, Vector256<float>.Zero, FloatComparisonMode.OrderedGreaterThanNonSignaling));
            avxTestZ = Avx.TestZ(va, Vector256<float>.Zero);
        }
        if (Avx2.IsSupported)
        {
            var a2 = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
            var b2 = Vector256.Create(9, 10, 11, 12, 13, 14, 15, 16);
            avx2Sum = Vector256.Sum(Avx2.Add(a2, b2));
        }
        double avxShufSum = 1 + 10 + 4 + 40 + 1 + 20 + 4 + 30;
        double avxPermSum = 2 + 1 + 3 + 4;
        if (Avx.IsSupported)
        {
            var da = Vector256.Create(1.0, 2.0, 3.0, 4.0);
            var db = Vector256.Create(10.0, 20.0, 30.0, 40.0);
            avxShufSum = Vector256.Sum(Avx.Shuffle(da, db, 0b1100)) + Vector256.Sum(Avx.Shuffle(da, db, 0b0110));
            avxPermSum = Vector256.Sum(Avx.Permute(da, 0b1001));
        }
        int avx512Sum = 152;
        ulong avx512Mask = 0x0001ul;
        int avx512Tern = 0b1110;
        int avx512Lz = 32;
        int avx512Vbmi = 15;
        double avx512ShufSum = (1 + 10 + 4 + 30 + 6 + 60 + 7 + 80) + (2 + 1 + 3 + 4 + 5 + 6 + 8 + 7);
        long avx512PermSum = 40 + 30 + 20 + 10 + 80 + 70 + 60 + 50;
        int avx512BlendSum = 1 + 100 + 3 + 100 + 5 + 6 + 7 + 8 + 9 + 10 + 11 + 12 + 13 + 14 + 15 + 100;
        if (Avx512F.IsSupported)
        {
            var v5a = Vector512.Create(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
            var v5b = Vector512.Create(1);
            avx512Sum = Vector512.Sum(Avx512F.Add(v5a, v5b));
            avx512Mask = Vector512.Equals(v5a, v5b).ExtractMostSignificantBits();
            avx512Tern = Avx512F.TernaryLogic(Vector512.Create(0b1100), Vector512.Create(0b1010), Vector512.Create(0b0110), 0x6A).GetElement(0);
            var d5a = Vector512.Create(1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0);
            var d5b = Vector512.Create(10.0, 20.0, 30.0, 40.0, 50.0, 60.0, 70.0, 80.0);
            avx512ShufSum = Vector512.Sum(Avx512F.Shuffle(d5a, d5b, 0b10110100)) + Vector512.Sum(Avx512F.Permute2x64(d5a, 0b01101001));
            var l5 = Vector512.Create(10L, 20L, 30L, 40L, 50L, 60L, 70L, 80L);
            avx512PermSum = Vector512.Sum(Avx512F.Permute4x64(l5, 0b00_01_10_11));
            var bm5 = Vector512.Create(0, -1, 0x00800000, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1);
            avx512BlendSum = Vector512.Sum(Avx512F.BlendVariable(v5a, Vector512.Create(100), bm5));
        }
        if (Avx512CD.IsSupported)
            avx512Lz = (int)Avx512CD.LeadingZeroCount(Vector512.Create(0u)).GetElement(0);
        if (Avx512Vbmi.IsSupported)
        {
            var src = Vector512.CreateSequence((byte)0, (byte)1);
            var idx = Vector512.CreateSequence((byte)15, (byte)0);
            avx512Vbmi = Avx512Vbmi.PermuteVar64x8(src, idx).GetElement(0);
        }
        Console.WriteLine($"wide={fmaSum},{avxMask:X2},{avxTestZ},{avx2Sum},{avx512Sum},{avx512Mask:X4},{avx512Tern},{avx512Lz},{avx512Vbmi}");
        Console.WriteLine($"shuf={avxShufSum},{avxPermSum},{avx512ShufSum},{avx512PermSum},{avx512BlendSum}");
    }
}
