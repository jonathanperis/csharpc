#:property AllowUnsafeBlocks=true
// Regression test for opt-in WebAssembly SIMD128 (PackedSimd, Vector128, span.c)
// and ARM64 Sha3/Sm4 intrinsics. Every hardware branch has a matching scalar
// fallback so stdout is byte-identical across x86-64, ARM64, scalar wasm32, and
// +simd128 wasm32.
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.Wasm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Unicode;

static unsafe class Program
{
    static void Main()
    {
        TestPackedSimd();
        TestArm64Crypto();
        TestPortableSimdAndSpan();
        TestUnsupportedThrows();
    }

    static void TestPackedSimd()
    {
        sbyte[] sbA = [1, -2, 3, -128, 127, 0, 5, -6, 7, -8, 9, -10, 11, -12, 13, -14];
        sbyte[] sbB = [2, -3, 127, -1, 10, 20, -30, 40, -50, 60, -70, 80, -90, 100, -110, 120];
        byte[] bA = [0, 1, 15, 16, 127, 128, 254, 255, 3, 7, 11, 23, 45, 67, 89, 200];
        byte[] bB = [1, 2, 3, 200, 150, 10, 2, 1, 250, 10, 5, 1, 200, 100, 50, 100];
        byte[] idx = [15, 0, 16, 3, 255, 7, 1, 2, 30, 14, 13, 12, 11, 10, 9, 8];
        short[] sA = [-32768, -100, 0, 100, 32767, 1234, -5678, 42];
        short[] sB = [-32768, 200, 1, -100, 32767, -2345, 6789, -43];
        ushort[] usA = [0, 1, 100, 32768, 65534, 65535, 12, 34];
        ushort[] usB = [1, 2, 200, 32768, 10, 5, 22, 44];
        int[] iA = [-5, 0, 5, 100000, -100000, 7, -8, 9];
        int[] iB = [3, 4, -5, 200000, -200000, 1, 2, 3];
        uint[] uA = [0, 1, 10, 0x80000000u];
        uint[] uB = [1, 2, 20, 3];
        float[] fA = [-1.5f, 0.0f, float.NaN, 3.7f, -0.0f, 1e20f, -1e20f, 2.5f];
        float[] fB = [1.5f, -0.0f, 1.0f, 3.5f, 0.0f, 2.0f, -2.0f, 2.5f];
        double[] dA = [-2.5, 3.7, 1e20, double.NaN];
        double[] dB = [2.5, -1.0, -1e20, 1.0];

        int h1, h2, h3, h4, h5, h6, h7, h8, h9;
        if (PackedSimd.IsSupported)
        {
            fixed (sbyte* psbA = sbA, psbB = sbB)
            fixed (byte* pbA = bA, pbB = bB, pidx = idx)
            fixed (short* psA = sA, psB = sB)
            fixed (ushort* pusA = usA, pusB = usB)
            fixed (int* piA = iA, piB = iB)
            fixed (uint* puA = uA, puB = uB)
            fixed (float* pfA = fA, pfB = fB)
            fixed (double* pdA = dA, pdB = dB)
            {
                var vsbA = PackedSimd.LoadVector128(psbA);
                var vsbB = PackedSimd.LoadVector128(psbB);
                var vbA = PackedSimd.LoadVector128(pbA);
                var vbB = PackedSimd.LoadVector128(pbB);
                var vidx = PackedSimd.LoadVector128(pidx);
                var vsA = PackedSimd.LoadVector128(psA);
                var vsB = PackedSimd.LoadVector128(psB);
                var vusA = PackedSimd.LoadVector128(pusA);
                var vusB = PackedSimd.LoadVector128(pusB);
                var viA = PackedSimd.LoadVector128(piA);
                var viB = PackedSimd.LoadVector128(piB);
                var vuA = PackedSimd.LoadVector128(puA);
                var vuB = PackedSimd.LoadVector128(puB);
                var vfA = PackedSimd.LoadVector128(pfA);
                var vfB = PackedSimd.LoadVector128(pfB);
                var vdA = PackedSimd.LoadVector128(pdA);
                var vdB = PackedSimd.LoadVector128(pdB);

                // Loads, stores, splat, extract, replace.
                byte[] outBytes = new byte[16];
                fixed (byte* pOut = outBytes)
                {
                    var tmp = PackedSimd.Splat((byte)0x5A);
                    tmp = PackedSimd.LoadScalarAndInsert(pbA + 3, tmp, 2);
                    tmp = PackedSimd.ReplaceScalar(tmp, 1, 0xA5u);
                    PackedSimd.Store(pOut, tmp);
                    PackedSimd.StoreSelectedScalar(pOut + 15, vbA, 15);
                }
                var scalarVec = PackedSimd.LoadScalarVector128(piA + 2);
                var splatLoad = PackedSimd.LoadScalarAndSplatVector128(pusA + 3);
                var widenLoad = PackedSimd.LoadWideningVector128(psbA);
                var replInt = PackedSimd.ReplaceScalar(vuA, 0, 77u);
                var tmpLoaded = PackedSimd.LoadVector128((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref outBytes[0]));
                h1 = (int)PackedSimd.ExtractScalar(tmpLoaded, 1)
                    + (int)PackedSimd.ExtractScalar(tmpLoaded, 2) * 3
                    + outBytes[15] * 5
                    + PackedSimd.ExtractScalar(scalarVec, 0) * 7
                    + PackedSimd.ExtractScalar(scalarVec, 1) * 11
                    + (int)PackedSimd.ExtractScalar(splatLoad, 7)
                    + PackedSimd.ExtractScalar(widenLoad, 1) * 13
                    + PackedSimd.ExtractScalar(replInt, 0) * 17
                    + PackedSimd.ExtractScalar(replInt, 3);

                // Bitwise & predicates.
                var bAnd = PackedSimd.And(vbA, vbB);
                var bOr = PackedSimd.Or(vbA, vbB);
                var bXor = PackedSimd.Xor(vbA, vbB);
                var bNot = PackedSimd.Not(vbA);
                var bAndNot = PackedSimd.AndNot(vbA, vbB);
                var bSel = PackedSimd.BitwiseSelect(vbA, vbB, vidx);
                h2 = PackedSimd.Bitmask(bAnd)
                    ^ (PackedSimd.Bitmask(bOr) << 1)
                    ^ (PackedSimd.Bitmask(bXor) << 2)
                    ^ (PackedSimd.Bitmask(bNot) << 3)
                    ^ (PackedSimd.Bitmask(bAndNot) << 4)
                    ^ (PackedSimd.Bitmask(bSel) << 5)
                    ^ (PackedSimd.AnyTrue(Vector128<byte>.Zero) ? 1 : 0)
                    ^ (PackedSimd.AnyTrue(vbA) ? 2 : 0)
                    ^ (PackedSimd.AllTrue(PackedSimd.Splat((byte)1)) ? 4 : 0)
                    ^ (PackedSimd.AllTrue(vbA) ? 8 : 0)
                    ^ (PackedSimd.AllTrue(viB) ? 16 : 0);

                // Arithmetic, saturation, abs, min/max/pmin/pmax, math.
                var addS = PackedSimd.Add(viA, viB);
                var subS = PackedSimd.Subtract(viA, viB);
                var mulS = PackedSimd.Multiply(viA, viB);
                var negS = PackedSimd.Negate(vsA);
                var absS = PackedSimd.Abs(vsbA);
                var addSatS = PackedSimd.AddSaturate(vsbA, vsbB);
                var subSatU = PackedSimd.SubtractSaturate(vbA, vbB);
                var minS = PackedSimd.Min(vsbA, vsbB);
                var maxU = PackedSimd.Max(vbA, vbB);
                var avgU = PackedSimd.AverageRounded(vbA, vbB);
                var fAdd = PackedSimd.Add(vfA, vfB);
                var fSub = PackedSimd.Subtract(vfA, vfB);
                var fMul = PackedSimd.Multiply(vfA, vfB);
                var fDiv = PackedSimd.Divide(vfA, vfB);
                var fAbs = PackedSimd.Abs(vfA);
                var fNeg = PackedSimd.Negate(vfA);
                var fSqrt = PackedSimd.Sqrt(Vector128.CreateScalar(4.0f));
                var fCeil = PackedSimd.Ceiling(vfA);
                var fFloor = PackedSimd.Floor(vfA);
                var fTrunc = PackedSimd.Truncate(vfA);
                var fRound = PackedSimd.RoundToNearest(vfA);
                var fMin = PackedSimd.Min(vfA, vfB);
                var fMax = PackedSimd.Max(vfA, vfB);
                var fPMin = PackedSimd.PseudoMin(vfA, vfB);
                var fPMinRev = PackedSimd.PseudoMin(vfB, vfA);
                var fPMax = PackedSimd.PseudoMax(vfA, vfB);
                var fPMaxRev = PackedSimd.PseudoMax(vfB, vfA);
                h3 = PackedSimd.ExtractScalar(addS, 2) + PackedSimd.ExtractScalar(subS, 3) + PackedSimd.ExtractScalar(mulS, 0)
                    + PackedSimd.ExtractScalar(negS, 1) + PackedSimd.ExtractScalar(absS, 3)
                    + PackedSimd.ExtractScalar(addSatS, 2) + (int)PackedSimd.ExtractScalar(subSatU, 0)
                    + PackedSimd.ExtractScalar(minS, 1) + (int)PackedSimd.ExtractScalar(maxU, 3)
                    + (int)PackedSimd.ExtractScalar(avgU, 7);
                h4 = BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fAdd, 0))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fSub, 3))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fMul, 0))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fDiv, 0))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fAbs, 0))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fNeg, 3))
                    ^ BitConverter.SingleToInt32Bits(PackedSimd.ExtractScalar(fSqrt, 0))
                    ^ (int)PackedSimd.ExtractScalar(fCeil, 3)
                    ^ (int)PackedSimd.ExtractScalar(fFloor, 0)
                    ^ (int)PackedSimd.ExtractScalar(fTrunc, 3)
                    ^ (int)PackedSimd.ExtractScalar(fRound, 0)
                    ^ (float.IsNaN(PackedSimd.ExtractScalar(fMin, 2)) ? 1 : 0)
                    ^ (float.IsNaN(PackedSimd.ExtractScalar(fMax, 2)) ? 2 : 0)
                    ^ (float.IsNaN(PackedSimd.ExtractScalar(fPMin, 2)) ? 4 : 0)
                    ^ (PackedSimd.ExtractScalar(fPMinRev, 2) == 1.0f ? 8 : 0)
                    ^ (float.IsNaN(PackedSimd.ExtractScalar(fPMax, 2)) ? 16 : 0)
                    ^ (PackedSimd.ExtractScalar(fPMaxRev, 2) == 1.0f ? 32 : 0);

                // Comparisons (including float NaN CompareNotEqual).
                h5 = PackedSimd.Bitmask(PackedSimd.CompareEqual(vfA, vfB).AsInt32())
                    + (PackedSimd.Bitmask(PackedSimd.CompareNotEqual(vfA, vfB).AsInt32()) << 4)
                    + (PackedSimd.Bitmask(PackedSimd.CompareGreaterThan(vsbA, vsbB)) << 8)
                    + (PackedSimd.Bitmask(PackedSimd.CompareGreaterThanOrEqual(vbA, vbB)) << 12)
                    + (PackedSimd.Bitmask(PackedSimd.CompareLessThan(vsA, vsB)) << 16)
                    + (PackedSimd.Bitmask(PackedSimd.CompareLessThanOrEqual(vusA, vusB)) << 20);

                // Shifts (including ShiftRightArithmetic on unsigned & ShiftRightLogical on signed).
                var shl = PackedSimd.ShiftLeft(viA, 3);
                var sraU = PackedSimd.ShiftRightArithmetic(vbA, 1);
                var srlS = PackedSimd.ShiftRightLogical(vsbA, 1);
                h6 = PackedSimd.ExtractScalar(shl, 2)
                    + (int)PackedSimd.ExtractScalar(sraU, 7) * 3
                    + PackedSimd.ExtractScalar(srlS, 3) * 5;

                // Swizzle, PopCount, Dot, Q15, AddPairwiseWidening.
                var swz = PackedSimd.Swizzle(vbA, vidx);
                var pop = PackedSimd.PopCount(vbA);
                var dot = PackedSimd.Dot(vsA, vsB);
                var q15 = PackedSimd.MultiplyRoundedSaturateQ15(vsA, vsB);
                var pwS = PackedSimd.AddPairwiseWidening(vsbA);
                var pwU = PackedSimd.AddPairwiseWidening(vusA);
                h7 = (int)PackedSimd.ExtractScalar(swz, 0) + (int)PackedSimd.ExtractScalar(swz, 2) * 19
                    + (int)PackedSimd.ExtractScalar(pop, 7) * 23
                    + PackedSimd.ExtractScalar(dot, 0) + PackedSimd.ExtractScalar(dot, 2)
                    + PackedSimd.ExtractScalar(q15, 0) + PackedSimd.ExtractScalar(q15, 4)
                    + PackedSimd.ExtractScalar(pwS, 1) + (int)PackedSimd.ExtractScalar(pwU, 2);

                // Widening, narrowing, float/int conversions.
                var sExtL = PackedSimd.SignExtendWideningLower(vbA);
                var sExtU = PackedSimd.SignExtendWideningUpper(vsbA);
                var zExtL = PackedSimd.ZeroExtendWideningLower(vsbA);
                var zExtU = PackedSimd.ZeroExtendWideningUpper(vbA);
                var mulWL = PackedSimd.MultiplyWideningLower(vsbA, vsbB);
                var mulWU = PackedSimd.MultiplyWideningUpper(vbA, vbB);
                var narS = PackedSimd.ConvertNarrowingSaturateSigned(vsA, vsB);
                var narU = PackedSimd.ConvertNarrowingSaturateUnsigned(viA, viB);
                var satI = PackedSimd.ConvertToInt32Saturate(vfA);
                var satU = PackedSimd.ConvertToUInt32Saturate(vfA);
                var vdA2 = PackedSimd.LoadVector128(pdA + 2);
                var satID = PackedSimd.ConvertToInt32Saturate(vdA);
                var satID2 = PackedSimd.ConvertToInt32Saturate(vdA2);
                var satUD = PackedSimd.ConvertToUInt32Saturate(vdA);
                var toF = PackedSimd.ConvertToSingle(viA);
                var toFD = PackedSimd.ConvertToSingle(vdA);
                var toDL = PackedSimd.ConvertToDoubleLower(viA);
                var toDLU = PackedSimd.ConvertToDoubleLower(vuB);
                var toDLF = PackedSimd.ConvertToDoubleLower(vfA);
                h8 = (int)PackedSimd.ExtractScalar(sExtL, 7)
                    + PackedSimd.ExtractScalar(sExtU, 0) * 3
                    + PackedSimd.ExtractScalar(zExtL, 3) * 5
                    + (int)PackedSimd.ExtractScalar(zExtU, 7) * 7
                    + PackedSimd.ExtractScalar(mulWL, 1) * 11
                    + (int)PackedSimd.ExtractScalar(mulWU, 7);
                h9 = PackedSimd.ExtractScalar(narS, 0)
                    + (int)PackedSimd.ExtractScalar(narU, 0) * 3
                    + PackedSimd.ExtractScalar(satI, 2)
                    + (int)PackedSimd.ExtractScalar(satU, 0)
                    + PackedSimd.ExtractScalar(satID, 0)
                    + PackedSimd.ExtractScalar(satID, 1)
                    + PackedSimd.ExtractScalar(satID, 2)
                    + PackedSimd.ExtractScalar(satID2, 0)
                    + PackedSimd.ExtractScalar(satID2, 1)
                    + PackedSimd.ExtractScalar(satID2, 3)
                    + (int)PackedSimd.ExtractScalar(satUD, 0)
                    + (int)PackedSimd.ExtractScalar(toF, 2)
                    + (int)PackedSimd.ExtractScalar(toFD, 1)
                    + (int)PackedSimd.ExtractScalar(toFD, 3)
                    + (int)PackedSimd.ExtractScalar(toDL, 0)
                    + (int)PackedSimd.ExtractScalar(toDLU, 1)
                    + (int)PackedSimd.ExtractScalar(toDLF, 0);
            }
        }
        else
        {
            byte[] outBytes = new byte[16];
            Array.Fill(outBytes, (byte)0x5A);
            outBytes[2] = bA[3];
            outBytes[1] = 0xA5;
            outBytes[15] = bA[15];
            h1 = outBytes[1] + outBytes[2] * 3 + outBytes[15] * 5 + iA[2] * 7 + 0 * 11 + usA[3] + sbA[1] * 13 + 77 * 17 + (int)uA[3];

            int Bm(Func<int, bool> pred, int count)
            {
                int m = 0;
                for (int i = 0; i < count; i++) if (pred(i)) m |= 1 << i;
                return m;
            }
            int bmAnd = Bm(i => ((bA[i] & bB[i]) & 0x80) != 0, 16);
            int bmOr = Bm(i => ((bA[i] | bB[i]) & 0x80) != 0, 16);
            int bmXor = Bm(i => ((bA[i] ^ bB[i]) & 0x80) != 0, 16);
            int bmNot = Bm(i => ((byte)~bA[i] & 0x80) != 0, 16);
            int bmAndNot = Bm(i => ((bA[i] & ~bB[i]) & 0x80) != 0, 16);
            int bmSel = Bm(i => (((bA[i] & idx[i]) | (bB[i] & ~idx[i])) & 0x80) != 0, 16);
            h2 = bmAnd ^ (bmOr << 1) ^ (bmXor << 2) ^ (bmNot << 3) ^ (bmAndNot << 4) ^ (bmSel << 5) ^ 2 ^ 4 ^ 16;

            h3 = (iA[2] + iB[2]) + (iA[3] - iB[3]) + (iA[0] * iB[0])
                + unchecked((short)-sA[1]) + unchecked((sbyte)Math.Abs((int)sbA[3]))
                + Math.Clamp(sbA[2] + sbB[2], -128, 127) + Math.Max(0, bA[0] - bB[0])
                + Math.Min(sbA[1], sbB[1]) + Math.Max(bA[3], bB[3])
                + ((bA[7] + bB[7] + 1) >> 1);
            h4 = BitConverter.SingleToInt32Bits(fA[0] + fB[0])
                ^ BitConverter.SingleToInt32Bits(fA[3] - fB[3])
                ^ BitConverter.SingleToInt32Bits(fA[0] * fB[0])
                ^ BitConverter.SingleToInt32Bits(fA[0] / fB[0])
                ^ BitConverter.SingleToInt32Bits(MathF.Abs(fA[0]))
                ^ BitConverter.SingleToInt32Bits(-fA[3])
                ^ BitConverter.SingleToInt32Bits(MathF.Sqrt(4.0f))
                ^ (int)MathF.Ceiling(fA[3])
                ^ (int)MathF.Floor(fA[0])
                ^ (int)MathF.Truncate(fA[3])
                ^ (int)MathF.Round(fA[0], MidpointRounding.ToEven)
                ^ (float.IsNaN(fA[2]) ? 1 : 0)
                ^ (float.IsNaN(fA[2]) ? 2 : 0)
                ^ (float.IsNaN(fB[2] < fA[2] ? fB[2] : fA[2]) ? 4 : 0)
                ^ ((fA[2] < fB[2] ? fA[2] : fB[2]) == 1.0f ? 8 : 0)
                ^ (float.IsNaN(fA[2] < fB[2] ? fB[2] : fA[2]) ? 16 : 0)
                ^ ((fB[2] < fA[2] ? fA[2] : fB[2]) == 1.0f ? 32 : 0);

            h5 = Bm(i => fA[i] == fB[i], 4)
                + (Bm(i => !(fA[i] == fB[i]), 4) << 4)
                + (Bm(i => sbA[i] > sbB[i], 16) << 8)
                + (Bm(i => bA[i] >= bB[i], 16) << 12)
                + (Bm(i => sA[i] < sB[i], 8) << 16)
                + (Bm(i => usA[i] <= usB[i], 8) << 20);

            h6 = (iA[2] << 3)
                + (byte)((sbyte)bA[7] >> 1) * 3
                + (sbyte)((byte)sbA[3] >> 1) * 5;

            byte Swz(int i) => idx[i] < 16 ? bA[idx[i]] : (byte)0;
            h7 = Swz(0) + Swz(2) * 19
                + BitOperations.PopCount(bA[7]) * 23
                + unchecked(sA[0] * sB[0] + sA[1] * sB[1])
                + unchecked(sA[4] * sB[4] + sA[5] * sB[5])
                + Math.Clamp((sA[0] * sB[0] + 16384) >> 15, short.MinValue, short.MaxValue)
                + Math.Clamp((sA[4] * sB[4] + 16384) >> 15, short.MinValue, short.MaxValue)
                + (sbA[2] + sbA[3]) + (usA[4] + usA[5]);

            h8 = (ushort)(short)(sbyte)bA[7]
                + sbA[8] * 3
                + (ushort)(byte)sbA[3] * 5
                + bA[15] * 7
                + (sbA[1] * sbB[1]) * 11
                + (bA[15] * bB[15]);
            h9 = Math.Clamp(sA[0], sbyte.MinValue, sbyte.MaxValue)
                + Math.Clamp(iA[0], ushort.MinValue, ushort.MaxValue) * 3
                + 0 + 0
                + (int)dA[0] + (int)dA[1] + 0
                + int.MaxValue + 0 + 0
                + 0
                + iA[2] + (int)(float)dA[1] + 0 + iA[0] + (int)uB[1] + (int)fA[0];
        }

        Console.WriteLine($"wasm_simd={h1},{h2},{h3},{h4},{h5},{h6},{h7},{h8},{h9}");
    }

    static void TestArm64Crypto()
    {
        ulong[] a = [0x0123456789ABCDEFul, 0xFEDCBA9876543210ul];
        ulong[] b = [0x0F0F0F0F0F0F0F0Ful, 0xF0F0F0F0F0F0F0F0ul];
        ulong[] c = [0x5555555555555555ul, 0xAAAAAAAAAAAAAAAAul];

        ulong s0, s1, s2, s3;
        if (Sha3.IsSupported)
        {
            var va = Vector128.Create(a[0], a[1]);
            var vb = Vector128.Create(b[0], b[1]);
            var vc = Vector128.Create(c[0], c[1]);
            s0 = Sha3.Xor(va, vb, vc).GetElement(0);
            s1 = Sha3.BitwiseClearXor(va, vb, vc).GetElement(1);
            s2 = Sha3.BitwiseRotateLeftBy1AndXor(va, vb).GetElement(0);
            s3 = Sha3.XorRotateRight(va, vb, 17).GetElement(1);
        }
        else
        {
            s0 = a[0] ^ b[0] ^ c[0];
            s1 = a[1] ^ (b[1] & ~c[1]);
            s2 = a[0] ^ BitOperations.RotateLeft(b[0], 1);
            s3 = BitOperations.RotateRight(a[1] ^ b[1], 17);
        }
        Console.WriteLine($"arm_sha3={s0:X16},{s1:X16},{s2:X16},{s3:X16}");

        // Exercise Sm4.Encode and Sm4.KeyUpdate on arm64 without altering cross-arch output.
        bool sm4Ok = true;
        if (Sm4.IsSupported)
        {
            var pt = Vector128.Create(0x01234567u, 0x89ABCDEFu, 0xFEDCBA98u, 0x76543210u);
            var rk = Vector128.Create(0xA3B1BAC6u, 0x56AA3350u, 0x677D9197u, 0xB27022DCu);
            var enc = Sm4.Encode(pt, rk);
            var ku = Sm4.KeyUpdate(pt, rk);
            sm4Ok = (enc ^ ku) != Vector128<uint>.Zero;
        }
        Console.WriteLine($"arm_sm4={sm4Ok}");
    }

    static void TestPortableSimdAndSpan()
    {
        var v1 = Vector128.Create(1, 2, 3, 4);
        var v2 = Vector128.Create(5, 6, 7, 8);
        var vSum = v1 + v2;
        var vn = new Vector<int>(3) + new Vector<int>(4);
        byte[] data = Encoding.UTF8.GetBytes("hello world 0123456789 abcdefghijklmnopqrstuvwxyz:!");
        byte[] b64 = new byte[Base64.GetMaxEncodedToUtf8Length(data.Length)];
        Base64.EncodeToUtf8(data, b64, out _, out int written);
        byte[] decoded = new byte[data.Length];
        Base64.DecodeFromUtf8(b64.AsSpan(0, written), decoded, out _, out int read);
        Console.WriteLine($"portable={Vector128.Sum(vSum)},{vn[0]},{data.AsSpan().IndexOf((byte)':')},{data.AsSpan().IndexOfAny((byte)'!', (byte)':')},{data.AsSpan().LastIndexOf((byte)'o')},{data.AsSpan().SequenceEqual(decoded.AsSpan(0, read))},{Utf8.IsValid(data)},{Ascii.IsValid(data)}");
    }

    static void TestUnsupportedThrows()
    {
        bool threw = false;
#pragma warning disable SYSLIB5003
        if (!Sve.IsSupported)
        {
            try
            {
                _ = Sve.Abs(Vector<int>.Zero);
            }
            catch (PlatformNotSupportedException)
            {
                threw = true;
            }
        }
#pragma warning restore SYSLIB5003
        else
        {
            threw = true;
        }
        Console.WriteLine($"unsupported_throws={threw}");
    }
}
