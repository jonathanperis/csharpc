// Vector256<T> load/store/constants/arithmetic/comparisons/conversions/shuffle/widen/narrow
// plus System.Numerics.Vector.SquareRoot<T> and AwAUI.Render-style raster kernels (#1125).
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

static class Program
{
    static void Main()
    {
        Console.WriteLine($"v256 accel={Vector256.IsHardwareAccelerated}");
        Console.WriteLine($"counts f={Vector256<float>.Count} d={Vector256<double>.Count} i={Vector256<int>.Count} b={Vector256<byte>.Count}");
        Console.WriteLine($"supported f={Vector256<float>.IsSupported} d={Vector256<double>.IsSupported}");
        Console.WriteLine($"zero={Vector256<int>.Zero} one={Vector256<int>.One} idx={Vector256<float>.Indices}");
        Console.WriteLine($"allbits={Vector256<int>.AllBitsSet}");

        // Create overloads (constant, dynamic, lower/upper, span, array)
        var cConst = Vector256.Create(1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f);
        float dyn = 2f;
        var cSplat = Vector256.Create(dyn);
        var cPair = Vector256.Create(Vector128.Create(10, 20, 30, 40), Vector128.Create(50, 60, 70, 80));
        Console.WriteLine($"lo={cPair.GetLower()} hi={cPair.GetUpper()}");
        Console.WriteLine($"withLo={cPair.WithLower(Vector128.Create(1, 2, 3, 4))}");
        Console.WriteLine($"withHi={cPair.WithUpper(Vector128.Create(5, 6, 7, 8))}");
        Console.WriteLine($"to256={Vector128.Create(3, 4, 5, 6).ToVector256()} getLo={cPair.GetLower()}");

        float[] data = [1f, 4f, 9f, 16f, 25f, 36f, 49f, 64f, 81f, 100f];
        var vSpan = Vector256.Create((ReadOnlySpan<float>)data.AsSpan(0, 8));
        var vArr = Vector256.Create(data, 2);
        var vLoad1 = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(data));
        var vLoad2 = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(data), 2);
        Console.WriteLine($"span={vSpan} arr={vArr} load1==span={vLoad1 == vSpan} load2==arr={vLoad2 == vArr}");

        float[] dst = new float[10];
        Vector256.StoreUnsafe(vSpan + cSplat, ref MemoryMarshal.GetArrayDataReference(dst));
        Vector256.StoreUnsafe(cConst, ref MemoryMarshal.GetArrayDataReference(dst), 2);
        Console.WriteLine($"stored={string.Join(",", dst)}");

        float[] copyBuf = new float[8];
        Console.WriteLine($"tryCopyShort={cConst.TryCopyTo(copyBuf.AsSpan(0, 4))} tryCopyOk={cConst.TryCopyTo(copyBuf)}");
        cConst.CopyTo(copyBuf);
        Console.WriteLine($"copied={string.Join(",", copyBuf)}");

        // Arithmetic, float ops, FMA, Sum, Dot
        Console.WriteLine($"add={cConst + cSplat} sub={cConst - cSplat} mul={cConst * cSplat} muls={cConst * 2f} div={vSpan / cConst}");
        Console.WriteLine($"neg={Vector256.Negate(Vector256.Create(-2f))} abs={Vector256.Abs(Vector256.Create(-3f))}");
        Console.WriteLine($"sqrt={Vector256.Sqrt(vSpan)}");
        Console.WriteLine($"min={Vector256.Min(cConst, Vector256.Create(4f))} max={Vector256.Max(cConst, Vector256.Create(4f))}");
        Console.WriteLine($"clamp={Vector256.Clamp(cConst, Vector256.Create(2f), Vector256.Create(6f))}");
        Console.WriteLine($"fma={Vector256.FusedMultiplyAdd(cConst, cSplat, Vector256<float>.One)}");
        Console.WriteLine($"mae={Vector256.MultiplyAddEstimate(cConst, cSplat, Vector256<float>.One)}");
        Console.WriteLine($"lerp={Vector256.Lerp(Vector256<float>.Zero, Vector256.Create(10f), Vector256.Create(0.5f))}");
        Console.WriteLine($"sum={Vector256.Sum(cConst)} dot={Vector256.Dot(cConst, cSplat)}");

        // MinNumber/MaxNumber with signed zero and NaN
        var p0 = Vector256.Create(0f, -0f, float.NaN, 1f, 2f, 3f, 4f, 5f);
        var n0 = Vector256.Create(-0f, 0f, 1f, float.NaN, 5f, 4f, 3f, 2f);
        var mn = Vector256.MinNumber(p0, n0);
        var mx = Vector256.MaxNumber(p0, n0);
        Console.WriteLine($"minNum0Bits={BitConverter.SingleToInt32Bits(mn[0])} minNum1Bits={BitConverter.SingleToInt32Bits(mn[1])} minNum2={mn[2]} minNum3={mn[3]}");
        Console.WriteLine($"maxNum0Bits={BitConverter.SingleToInt32Bits(mx[0])} maxNum1Bits={BitConverter.SingleToInt32Bits(mx[1])} maxNum2={mx[2]} maxNum3={mx[3]}");

        // Bitwise, shifts, comparisons, 32-lane ExtractMostSignificantBits
        var b1 = Vector256.Create((byte)1);
        var bMask = Vector256.Create(
            (byte)0, 1, 0, 1, 0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0,
            1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1);
        var eqBytes = Vector256.Equals(bMask, b1);
        Console.WriteLine($"msb32={eqBytes.ExtractMostSignificantBits():X8} count={Vector256.AsByte(eqBytes).ExtractMostSignificantBits():X8}");
        Console.WriteLine($"addSat={Vector256.AddSaturate(Vector256.Create((byte)250), Vector256.Create((byte)20)).GetElement(0)}");
        Console.WriteLine($"subSat={Vector256.SubtractSaturate(Vector256.Create((byte)5), Vector256.Create((byte)20)).GetElement(0)}");
        Console.WriteLine($"cond={Vector256.ConditionalSelect(Vector256.LessThan(cConst, Vector256.Create(5f)), cConst, Vector256<float>.Zero)}");
        Console.WriteLine($"eqAll={Vector256.EqualsAll(cConst, cConst)} eqAny={Vector256.EqualsAny(cConst, Vector256.Create(3f))} ne={cConst != cSplat}");
        Console.WriteLine($"shifts={Vector256.ShiftLeft(cPair, 1).GetElement(0)},{Vector256.ShiftRightArithmetic(Vector256.Create(-8), 1).GetElement(0)},{Vector256.ShiftRightLogical(Vector256.Create(-8), 28).GetElement(0)}");
        Console.WriteLine($"bits={(cPair & Vector256.Create(15)).GetElement(0)},{(cPair | Vector256.Create(1)).GetElement(0)},{(cPair ^ cPair).GetElement(0)},{Vector256.AndNot(Vector256.Create(7), Vector256.Create(2)).GetElement(0)}");

        // Conversions, Widen (tuple and out), Narrow, Shuffle, As*
        var vi = Vector256.ConvertToInt32(cConst);
        var vu = Vector256.ConvertToUInt32(cConst);
        Console.WriteLine($"cvtI={vi} cvtF={Vector256.ConvertToSingle(vi)} cvtU={vu.GetElement(7)}");
        var (wLo, wHi) = Vector256.Widen(Vector256.Create(
            (short)1, 2, 3, 4, 5, 6, 7, 8, -1, -2, -3, -4, -5, -6, -7, -8));
        Console.WriteLine($"widenTuple={wLo} | {wHi}");
        var (dLo, dHi) = Vector256.Widen(cConst);
        Console.WriteLine($"widenFloat={dLo} | {dHi}");
        Console.WriteLine($"narrow={Vector256.Narrow(wLo, wHi)}");
        Console.WriteLine($"asByte0={cPair.AsByte().GetElement(0)} asInt32={cPair.AsByte().AsInt32().GetElement(0)}");
        var shuffled = Vector256.Shuffle(cConst, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
        Console.WriteLine($"shuffle={shuffled}");

        // System.Numerics.Vector.SquareRoot<T>
        var vf = new Vector<float>(16f);
        var vd = new Vector<double>(25.0);
        Console.WriteLine($"Vector.SquareRoot f={Vector.SquareRoot(vf)[0]} d={Vector.SquareRoot(vd)[0]}");

        // AwAUI.Render-style raster kernels: premultiplied SrcOverSolid + RadialDistance
        float[] px = [0.25f, 0.5f, 0.75f, 1f, 0f, 0.5f, 0.25f, 1f];
        float[] dx = [3f, 0f, 4f, 6f, 8f, 5f, 12f, 9f];
        float[] dy = [4f, 5f, 3f, 8f, 15f, 12f, 5f, 12f];
        float[] outAlpha = new float[8];
        float[] outDist = new float[8];
        float srcA = 0.5f;
        var vSrcA = Vector256.Create(srcA);
        var vInvSrcA = Vector256.Create(1f - srcA);
        var vDst = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(px));
        var vRes = vSrcA + vDst * vInvSrcA;
        Vector256.StoreUnsafe(vRes, ref MemoryMarshal.GetArrayDataReference(outAlpha));
        var vDx = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(dx));
        var vDy = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(dy));
        var vDist = Vector256.Sqrt(vDx * vDx + vDy * vDy);
        Vector256.StoreUnsafe(vDist, ref MemoryMarshal.GetArrayDataReference(outDist));
        Console.WriteLine($"srcOver={string.Join(",", outAlpha)}");
        Console.WriteLine($"dist={string.Join(",", outDist)}");
    }
}
