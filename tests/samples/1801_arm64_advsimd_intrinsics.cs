#:property AllowUnsafeBlocks=true
// The arm64 instruction-set classes, called directly, with the edge cases where they differ from the portable vector operations: saturation,
// table lookups with indices past the table, shift counts past the lane width (both signs), NaN and signed zero in min/max, narrowing, across-vector
// operations, structure loads and stores, immediates at run time (in and out of range). On x64 their members throw PlatformNotSupportedException.
using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

static class Program
{
    static string S<T>(Vector128<T> v)
    {
        var parts = new string[Vector128<T>.Count];
        for (int i = 0; i < parts.Length; i++) parts[i] = v.GetElement(i)!.ToString()!;
        return "<" + string.Join(", ", parts) + ">";
    }

    static string S<T>(Vector64<T> v)
    {
        var parts = new string[Vector64<T>.Count];
        for (int i = 0; i < parts.Length; i++) parts[i] = v.GetElement(i)!.ToString()!;
        return "<" + string.Join(", ", parts) + ">";
    }

    static void P<T>(string name, Vector128<T> v) => Console.WriteLine(name + " = " + S(v));
    static void P<T>(string name, Vector64<T> v) => Console.WriteLine(name + " = " + S(v));
    static void P(string name, object value) => Console.WriteLine(name + " = " + value);

    static void Try(string name, Func<object> f)
    {
        try { P(name, f()); }
        catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte Hide(int value) => (byte)value;

    static unsafe void Main()
    {
        var bytes = Vector128.Create((byte)0, 1, 2, 3, 127, 128, 129, 200, 250, 255, 16, 32, 64, 8, 4, 2);
        Try("the other architecture", () => AdvSimd.IsSupported
            ? System.Runtime.Intrinsics.X86.Sse2.Add(Vector128.Create((byte)1), Vector128.Create((byte)2)).GetElement(0)
            : AdvSimd.Add(Vector128.Create((byte)1), Vector128.Create((byte)2)).GetElement(0));
        if (!AdvSimd.Arm64.IsSupported)
        {
            Console.WriteLine("no AdvSimd");
            return;
        }
        var sbytes = bytes.AsSByte();
        var shorts = Vector128.Create((short)-32768, -300, -1, 0, 1, 255, 256, 32767);
        var ints = Vector128.Create(int.MinValue, -70000, 70000, int.MaxValue);
        var longs = Vector128.Create(long.MinValue, 5L);
        var floats = Vector128.Create(1.5f, float.NaN, -0.0f, 3e9f);
        var doubles = Vector128.Create(-2.5, double.NaN);

        // saturation
        P("AddSaturate byte", AdvSimd.AddSaturate(bytes, bytes));
        P("AddSaturate sbyte", AdvSimd.AddSaturate(sbytes, sbytes));
        P("AddSaturate byte by sbyte", AdvSimd.Arm64.AddSaturate(bytes, sbytes));
        P("AddSaturate sbyte by byte", AdvSimd.Arm64.AddSaturate(sbytes, bytes));
        P("SubtractSaturate ushort", AdvSimd.SubtractSaturate(shorts.AsUInt16(), Vector128.Create((ushort)300)));
        P("AddSaturate long", AdvSimd.AddSaturate(longs, Vector128.Create(-1L, long.MaxValue)));
        P("AbsSaturate", AdvSimd.AbsSaturate(shorts));
        P("Abs", AdvSimd.Abs(shorts));
        P("NegateSaturate", AdvSimd.NegateSaturate(ints));
        P("MultiplyDoublingSaturateHigh", AdvSimd.MultiplyDoublingSaturateHigh(shorts, Vector128.Create((short)-32768)));
        P("MultiplyRoundedDoublingSaturateHigh", AdvSimd.MultiplyRoundedDoublingSaturateHigh(shorts, shorts));
        P("MultiplyDoublingWideningSaturateLower", AdvSimd.MultiplyDoublingWideningSaturateLower(shorts.GetLower(), shorts.GetLower()));
        P("MultiplyDoublingWideningUpperAndAddSaturate", AdvSimd.MultiplyDoublingWideningUpperAndAddSaturate(ints, shorts, shorts));
        P("AddSaturateScalar sbyte", AdvSimd.Arm64.AddSaturateScalar(Vector128.Create((sbyte)100).GetLower(), Vector128.Create((sbyte)100).GetLower()));

        // narrowing
        P("ExtractNarrowingLower", AdvSimd.ExtractNarrowingLower(shorts));
        P("ExtractNarrowingSaturateLower", AdvSimd.ExtractNarrowingSaturateLower(shorts));
        P("ExtractNarrowingSaturateLower ushort", AdvSimd.ExtractNarrowingSaturateLower(shorts.AsUInt16()));
        P("ExtractNarrowingSaturateUnsignedLower", AdvSimd.ExtractNarrowingSaturateUnsignedLower(shorts));
        P("ExtractNarrowingSaturateUpper", AdvSimd.ExtractNarrowingSaturateUpper(bytes.GetLower(), shorts.AsUInt16()));
        P("ExtractNarrowingSaturateScalar", AdvSimd.Arm64.ExtractNarrowingSaturateScalar(longs.GetLower()));
        P("ShiftRightLogicalNarrowingLower 8", AdvSimd.ShiftRightLogicalNarrowingLower(shorts, 8));
        P("ShiftRightLogicalRoundedNarrowingLower 8", AdvSimd.ShiftRightLogicalRoundedNarrowingLower(shorts.AsUInt16(), 8));
        P("ShiftRightArithmeticNarrowingSaturateUnsignedLower 1", AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedLower(shorts, 1));
        P("ShiftRightArithmeticRoundedNarrowingSaturateUpper 3", AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUpper(sbytes.GetLower(), shorts, 3));
        P("AddHighNarrowingLower", AdvSimd.AddHighNarrowingLower(ints, ints));
        P("SubtractRoundedHighNarrowingUpper", AdvSimd.SubtractRoundedHighNarrowingUpper(shorts.GetLower(), ints, Vector128.Create(70000)));

        // shifts
        var counts = Vector128.Create((sbyte)0, 1, 7, 8, 9, 127, -1, -7, -8, -9, -128, 3, -3, 100, -100, 2);
        P("ShiftLogical", AdvSimd.ShiftLogical(bytes, counts));
        P("ShiftArithmetic", AdvSimd.ShiftArithmetic(sbytes, counts));
        P("ShiftLogicalRounded", AdvSimd.ShiftLogicalRounded(bytes, counts));
        P("ShiftArithmeticSaturate", AdvSimd.ShiftArithmeticSaturate(sbytes, counts));
        P("ShiftArithmeticRoundedSaturate", AdvSimd.ShiftArithmeticRoundedSaturate(sbytes, counts));
        P("ShiftLogicalSaturate", AdvSimd.ShiftLogicalSaturate(bytes, counts));
        P("ShiftLogical long", AdvSimd.ShiftLogical(longs, Vector128.Create(-63L, 64L)));
        P("ShiftRightLogical 8 of byte", AdvSimd.ShiftRightLogical(bytes, 8));
        P("ShiftRightArithmetic 8 of sbyte", AdvSimd.ShiftRightArithmetic(sbytes, 8));
        P("ShiftRightLogicalRounded 16", AdvSimd.ShiftRightLogicalRounded(shorts.AsUInt16(), 16));
        P("ShiftRightLogicalAdd 32", AdvSimd.ShiftRightLogicalAdd(ints.AsUInt32(), ints.AsUInt32(), 32));
        P("ShiftRightArithmeticRoundedAdd", AdvSimd.ShiftRightArithmeticRoundedAdd(ints, ints, 5));
        P("ShiftLeftLogical 7", AdvSimd.ShiftLeftLogical(bytes, 7));
        P("ShiftLeftLogicalSaturate 4", AdvSimd.ShiftLeftLogicalSaturate(sbytes, 4));
        P("ShiftLeftLogicalSaturateUnsigned 1", AdvSimd.ShiftLeftLogicalSaturateUnsigned(sbytes, 1));
        P("ShiftLeftAndInsert 4", AdvSimd.ShiftLeftAndInsert(bytes, Vector128.Create((byte)0xA5), 4));
        P("ShiftRightAndInsert 8", AdvSimd.ShiftRightAndInsert(bytes, Vector128.Create((byte)0xA5), 8));
        P("ShiftLeftLogicalWideningLower 3", AdvSimd.ShiftLeftLogicalWideningLower(sbytes.GetLower(), 3));
        P("ShiftLeftLogicalWideningUpper 7", AdvSimd.ShiftLeftLogicalWideningUpper(bytes, 7));

        // table lookups: an index past the table gives zero (TBL) or keeps the default's lane (TBX)
        var table = Vector128.Create((byte)100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111, 112, 113, 114, 115);
        var table2 = AdvSimd.Add(table, Vector128.Create((byte)16));
        var indices = Vector128.Create((byte)0, 15, 16, 17, 31, 32, 47, 48, 63, 64, 127, 128, 255, 1, 2, 3);
        P("VectorTableLookup 1", AdvSimd.Arm64.VectorTableLookup(table, indices));
        P("VectorTableLookup 2", AdvSimd.Arm64.VectorTableLookup((table, table2), indices));
        P("VectorTableLookup 4", AdvSimd.Arm64.VectorTableLookup((table, table2, table, table2), indices));
        P("VectorTableLookup 64", AdvSimd.VectorTableLookup((table, table2, table), indices.GetLower()));
        P("VectorTableLookupExtension 1", AdvSimd.Arm64.VectorTableLookupExtension(bytes, table, indices));
        P("VectorTableLookupExtension 3", AdvSimd.Arm64.VectorTableLookupExtension(bytes, (table, table2, table), indices));
        P("Vector128.Shuffle", Vector128.Shuffle(table, indices));

        // NaN and signed zero
        P("Max", AdvSimd.Max(floats, Vector128.Create(0f)));
        P("Min", AdvSimd.Min(floats, Vector128.Create(0f)));
        P("MaxNumber", AdvSimd.MaxNumber(floats, Vector128.Create(0f)));
        P("MinNumber", AdvSimd.MinNumber(floats, Vector128.Create(float.NaN, 2f, 0f, 1f)));
        P("Min double", AdvSimd.Arm64.Min(doubles, Vector128.Create(1.0)));
        P("MaxAcross", AdvSimd.Arm64.MaxAcross(floats));
        P("MaxNumberAcross", AdvSimd.Arm64.MaxNumberAcross(floats));
        P("MaxPairwise", AdvSimd.Arm64.MaxPairwise(floats, floats));
        P("MaxNumberPairwiseScalar", AdvSimd.Arm64.MaxNumberPairwiseScalar(doubles));
        P("CompareEqual", AdvSimd.CompareEqual(floats, floats).AsInt32());
        P("CompareLessThan", AdvSimd.CompareLessThan(floats, Vector128.Create(2f)).AsInt32());
        P("AbsoluteCompareGreaterThanOrEqual", AdvSimd.Arm64.AbsoluteCompareGreaterThanOrEqual(doubles, Vector128.Create(2.5)).AsInt64());
        P("CompareTest", AdvSimd.CompareTest(bytes, Vector128.Create((byte)0x81)));
        P("MultiplyExtended 0 x infinity", AdvSimd.Arm64.MultiplyExtended(Vector128.Create(0f, -0f, 2f, 3f), Vector128.Create(float.PositiveInfinity, float.PositiveInfinity, 4f, float.NaN)));
        P("FusedMultiplySubtract", AdvSimd.FusedMultiplySubtract(Vector128.Create(1f), Vector128.Create(1f + 1f / 8192), Vector128.Create(1f - 1f / 8192)));
        P("FusedMultiplyAddNegatedScalar", AdvSimd.FusedMultiplyAddNegatedScalar(doubles.GetLower(), doubles.GetLower(), doubles.GetLower()));
        P("ConvertToInt32RoundToZero", AdvSimd.ConvertToInt32RoundToZero(floats));
        P("ConvertToUInt32RoundToEven", AdvSimd.ConvertToUInt32RoundToEven(Vector128.Create(0.5f, 1.5f, -1f, 1e20f)));
        P("ConvertToInt64RoundAwayFromZero", AdvSimd.Arm64.ConvertToInt64RoundAwayFromZero(doubles));
        P("RoundAwayFromZero", AdvSimd.RoundAwayFromZero(Vector128.Create(0.5f, -0.5f, 2.5f, 0.49999997f)));
        P("RoundToNearest", AdvSimd.RoundToNearest(Vector128.Create(0.5f, -0.5f, 2.5f, 1.5f)));
        P("ConvertToSingleLower", AdvSimd.Arm64.ConvertToSingleLower(Vector128.Create(1e300, 0.1)));
        P("ConvertToSingleRoundToOddLower", AdvSimd.Arm64.ConvertToSingleRoundToOddLower(Vector128.Create(1.00000000001, 0.1)));
        P("ConvertToDoubleUpper", AdvSimd.Arm64.ConvertToDoubleUpper(Vector128.Create(1f, 2f, 0.1f, float.NegativeInfinity)));

        // across and pairwise
        P("AddAcross byte", AdvSimd.Arm64.AddAcross(bytes));
        P("AddAcrossWidening", AdvSimd.Arm64.AddAcrossWidening(bytes));
        P("AddAcrossWidening short", AdvSimd.Arm64.AddAcrossWidening(shorts));
        P("MinAcross sbyte", AdvSimd.Arm64.MinAcross(sbytes));
        P("MaxAcross byte", AdvSimd.Arm64.MaxAcross(bytes));
        P("AddPairwise", AdvSimd.Arm64.AddPairwise(bytes, table));
        P("AddPairwiseWidening", AdvSimd.AddPairwiseWidening(sbytes));
        P("AddPairwiseWideningAndAdd", AdvSimd.AddPairwiseWideningAndAdd(ints, shorts));
        P("AddPairwiseScalar", AdvSimd.Arm64.AddPairwiseScalar(longs));
        P("MinPairwise short", AdvSimd.Arm64.MinPairwise(shorts, shorts));

        // multiplies, bits
        P("MultiplyWideningUpper", AdvSimd.MultiplyWideningUpper(bytes, bytes));
        P("MultiplyWideningLowerAndSubtract", AdvSimd.MultiplyWideningLowerAndSubtract(ints, shorts.GetLower(), shorts.GetLower()));
        P("MultiplyBySelectedScalar", AdvSimd.MultiplyBySelectedScalar(shorts, shorts, 5));
        P("PolynomialMultiplyWideningLower", AdvSimd.PolynomialMultiplyWideningLower(bytes.GetLower(), bytes.GetUpper()));
        P("AbsoluteDifference", AdvSimd.AbsoluteDifference(sbytes, Vector128.Create((sbyte)127)));
        P("AbsoluteDifferenceWideningUpperAndAdd", AdvSimd.AbsoluteDifferenceWideningUpperAndAdd(shorts.AsUInt16(), bytes, table));
        P("FusedAddRoundedHalving", AdvSimd.FusedAddRoundedHalving(bytes, Vector128.Create((byte)255)));
        P("FusedSubtractHalving", AdvSimd.FusedSubtractHalving(bytes, Vector128.Create((byte)255)));
        P("BitwiseSelect", AdvSimd.BitwiseSelect(Vector128.Create((byte)0x0F), bytes, table));
        P("BitwiseClear", AdvSimd.BitwiseClear(bytes, Vector128.Create((byte)0xF0)));
        P("OrNot", AdvSimd.OrNot(bytes, Vector128.Create((byte)0xF0)));
        P("PopCount", AdvSimd.PopCount(bytes));
        P("LeadingZeroCount", AdvSimd.LeadingZeroCount(bytes));
        P("LeadingSignCount", AdvSimd.LeadingSignCount(shorts));
        P("ReverseElementBits", AdvSimd.Arm64.ReverseElementBits(bytes));
        P("ReverseElement8", AdvSimd.ReverseElement8(ints.AsUInt64()));
        P("ReverseElement16", AdvSimd.ReverseElement16(shorts.AsInt32()));
        ArmBase.Yield(); // a hint, nothing to see
        P("ArmBase", ArmBase.LeadingZeroCount(0u) + " " + ArmBase.ReverseElementBits(1u) + " " + ArmBase.Arm64.LeadingSignCount(-1L) + " " + ArmBase.Arm64.LeadingZeroCount(1ul)
            + " " + ArmBase.Arm64.MultiplyHigh(long.MinValue, 3) + " " + ArmBase.Arm64.MultiplyHigh(ulong.MaxValue, ulong.MaxValue));

        // permutations and lanes
        P("ZipHigh", AdvSimd.Arm64.ZipHigh(bytes, table));
        P("UnzipOdd", AdvSimd.Arm64.UnzipOdd(shorts, shorts));
        P("TransposeEven", AdvSimd.Arm64.TransposeEven(bytes, table));
        P("TransposeOdd long", AdvSimd.Arm64.TransposeOdd(longs, longs));
        P("ExtractVector128 15", AdvSimd.ExtractVector128(bytes, table, 15));
        P("DuplicateSelectedScalarToVector128", AdvSimd.DuplicateSelectedScalarToVector128(shorts, 7));
        P("InsertSelectedScalar", AdvSimd.Arm64.InsertSelectedScalar(bytes, 3, table, 15));

        // loads and stores of structures
        var buffer = Enumerable.Range(0, 128).Select(i => (byte)(i * 5 + 1)).ToArray();
        fixed (byte* p = buffer)
        {
            var (a, b, c) = AdvSimd.Arm64.Load3xVector128AndUnzip(p + 1);
            P("Load3xVector128AndUnzip", a); P("  2", b); P("  3", c);
            AdvSimd.Arm64.StoreVectorAndZip(p + 3, (c, a, b, a));
            P("StoreVectorAndZip", string.Join(" ", buffer.Skip(3).Take(64)));
            var (x, y) = AdvSimd.Load2xVector64AndUnzip((ushort*)(p + 5));
            P("Load2xVector64AndUnzip", x); P("  2", y);
            var (r1, r2) = AdvSimd.LoadAndReplicateToVector64x2(p + 7);
            P("LoadAndReplicateToVector64x2", r1); P("  2", r2);
            P("LoadAndReplicateToVector64", AdvSimd.LoadAndReplicateToVector64(p + 1));
            var (q1, q2) = AdvSimd.Arm64.LoadPairVector64((int*)(p + 9));
            P("LoadPairVector64", q1); P("  2", q2);
            P("LoadAndInsertScalar", AdvSimd.LoadAndInsertScalar(ints, 2, (int*)(p + 11)));
            AdvSimd.StoreSelectedScalar((short*)(p + 1), shorts, 6);
            P("StoreSelectedScalar", buffer[1] + " " + buffer[2] + " " + buffer[3]);
        }

        // immediates known only at run time: the instruction's, and an exception outside its range
        foreach (var n in new[] { 0, 1, 7, 8, 9, 16, 255 })
        {
            var i = Hide(n);
            Try("Extract " + n, () => AdvSimd.Extract(Vector128.Create((byte)9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 11, 12, 13, 14, 15, 16), i));
            Try("Insert " + n, () => S(AdvSimd.Insert(Vector128.Create(1, 2, 3, 4), i, 77)));
            Try("ShiftLeftLogical " + n, () => S(AdvSimd.ShiftLeftLogical(Vector128.Create((byte)255), i)));
            Try("ShiftRightLogical " + n, () => S(AdvSimd.ShiftRightLogical(Vector128.Create((byte)255), i)));
            Try("ExtractVector128 " + n, () => S(AdvSimd.ExtractVector128(Vector128.Create((short)1, 2, 3, 4, 5, 6, 7, 8), Vector128.Create((short)9), i)));
        }
    }
}
