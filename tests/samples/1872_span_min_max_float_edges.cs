// Floating-point span Min/Max across lengths 1..40 covering SIMD 4x unrolled loops, single-vector
// loops, scalar tails, NaN payload selection (all_nan_first vs Enumerable), all-NaN spans, +/-0.0,
// and infinities.
using System;
using System.Collections.Generic;
using System.Linq;

static class Program
{
    static string Hex(double d) => BitConverter.DoubleToInt64Bits(d).ToString("X16");
    static string Hex(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");

    static void Main()
    {
        double dNan0 = BitConverter.Int64BitsToDouble(0x7FF8000000000001L);
        double dNan1 = BitConverter.Int64BitsToDouble(0x7FF8000000000002L);
        double dNan2 = BitConverter.Int64BitsToDouble(0x7FF8000000000003L);
        float fNan0 = BitConverter.Int32BitsToSingle(0x7FC00001);
        float fNan1 = BitConverter.Int32BitsToSingle(0x7FC00002);
        float fNan2 = BitConverter.Int32BitsToSingle(0x7FC00003);

        // 1. Lengths 1..40: NaN at 0, 17, 37; mixed values; Enumerable vs MemoryExtensions (array).
        for (int len = 1; len <= 40; len++)
        {
            var da = new double[len];
            var fa = new float[len];
            for (int i = 0; i < len; i++)
            {
                da[i] = ((i * 13) % 29) - 14.0;
                fa[i] = ((i * 13) % 29) - 14.0f;
            }
            if (len >= 1) { da[0] = dNan0; fa[0] = fNan0; }
            if (len > 17) { da[17] = dNan1; fa[17] = fNan1; }
            if (len > 37) { da[37] = dNan2; fa[37] = fNan2; }

            var dl = new List<double>(da);
            var fl = new List<float>(fa);
            Console.WriteLine($"d[{len}]: aMin={Hex(da.Min())} aMax={Hex(da.Max())} lMin={Hex(dl.Min())} lMax={Hex(dl.Max())}");
            Console.WriteLine($"f[{len}]: aMin={Hex(fa.Min())} aMax={Hex(fa.Max())} lMin={Hex(fl.Min())} lMax={Hex(fl.Max())}");
        }

        // 2. Non-NaN start + NaN placed at every possible lane offset (pos = 1..39).
        for (int pos = 1; pos < 40; pos++)
        {
            var da = new double[40];
            var fa = new float[40];
            for (int i = 0; i < 40; i++) { da[i] = i + 1.5; fa[i] = i + 1.5f; }
            da[pos] = dNan1;
            fa[pos] = fNan1;
            var dl = new List<double>(da);
            var fl = new List<float>(fa);
            Console.WriteLine($"pos[{pos}]: d=({Hex(da.Min())},{Hex(da.Max())},{Hex(dl.Min())},{Hex(dl.Max())}) f=({Hex(fa.Min())},{Hex(fa.Max())},{Hex(fl.Min())},{Hex(fl.Max())})");
        }

        // 3. All-NaN spans (length 1, 9, 33) and signed zeros at varying offsets + infinities tail.
        foreach (int len in new[] { 1, 9, 33 })
        {
            var da = new double[len];
            var fa = new float[len];
            for (int i = 0; i < len; i++)
            {
                da[i] = i == 0 ? dNan0 : (i == len - 1 ? dNan2 : dNan1);
                fa[i] = i == 0 ? fNan0 : (i == len - 1 ? fNan2 : fNan1);
            }
            var dl = new List<double>(da);
            var fl = new List<float>(fa);
            Console.WriteLine($"allnan[{len}]: d=({Hex(da.Min())},{Hex(da.Max())},{Hex(dl.Min())},{Hex(dl.Max())}) f=({Hex(fa.Min())},{Hex(fa.Max())},{Hex(fl.Min())},{Hex(fl.Max())})");
        }

        foreach (int zeroPos in new[] { 0, 1, 15, 31, 35 })
        {
            var da = new double[36];
            var fa = new float[36];
            for (int i = 0; i < 36; i++)
            {
                da[i] = i == zeroPos ? -0.0 : (i > zeroPos ? 0.0 : 5.0);
                fa[i] = i == zeroPos ? -0.0f : (i > zeroPos ? 0.0f : 5.0f);
            }
            Console.WriteLine($"negzero[{zeroPos}]: dMin={Hex(da.Min())} dMax={Hex(da.Max())} fMin={Hex(fa.Min())} fMax={Hex(fa.Max())}");
        }

        var infD = new double[35];
        var infF = new float[35];
        for (int i = 0; i < 35; i++) { infD[i] = i - 10.0; infF[i] = i - 10.0f; }
        infD[33] = double.NegativeInfinity; infD[34] = double.PositiveInfinity;
        infF[33] = float.NegativeInfinity; infF[34] = float.PositiveInfinity;
        Console.WriteLine($"inf: d=({Hex(infD.Min())},{Hex(infD.Max())}) f=({Hex(infF.Min())},{Hex(infF.Max())})");
    }
}
