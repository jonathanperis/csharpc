#:property AllowUnsafeBlocks=true
// The x86 instruction-set classes NativeAOT's default x64 target supports (Sse..Sse42, Popcnt, X86Base), called directly, with the
// edge cases where they differ from the portable Vector128 operations: saturation, pshufb control bytes with the high bit set, shift
// counts past the lane width, NaN in minps/maxps, out-of-range truncating conversions, index wrap-around in Extract/Insert (#434).
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

static class Program
{
    static string S<T>(Vector128<T> v)
    {
        var parts = new string[Vector128<T>.Count];
        for (int i = 0; i < parts.Length; i++) parts[i] = v.GetElement(i)!.ToString()!;
        return "<" + string.Join(", ", parts) + ">";
    }

    static void P<T>(string name, Vector128<T> v) => Console.WriteLine(name + " = " + S(v));
    static void P(string name, object value) => Console.WriteLine(name + " = " + value);

    static unsafe void Main()
    {
        if (!Sse42.IsSupported || !Popcnt.IsSupported)
        {
            Console.WriteLine("no SSE4.2");
            return;
        }
        var bytes = Vector128.Create((byte)0, 1, 2, 3, 127, 128, 129, 200, 250, 255, 16, 32, 64, 8, 4, 2);
        var sbytes = bytes.AsSByte();
        var shorts = Vector128.Create((short)-32768, -300, -1, 0, 1, 255, 256, 32767);
        var ints = Vector128.Create(int.MinValue, -70000, 70000, int.MaxValue);
        var longs = Vector128.Create(long.MinValue, 5L);
        var floats = Vector128.Create(1.5f, float.NaN, -0.0f, 3e9f);
        var doubles = Vector128.Create(-2.5, double.NaN);

        // Sse2: arithmetic, saturation, logic
        P("Add", Sse2.Add(bytes, bytes));
        P("AddSaturate byte", Sse2.AddSaturate(bytes, bytes));
        P("AddSaturate sbyte", Sse2.AddSaturate(sbytes, sbytes));
        P("SubtractSaturate ushort", Sse2.SubtractSaturate(shorts.AsUInt16(), Vector128.Create((ushort)300)));
        P("AndNot", Sse2.AndNot(bytes, Vector128.Create((byte)0xF0)));
        P("Average", Sse2.Average(bytes, Vector128.Create((byte)255)));
        P("MultiplyHigh short", Sse2.MultiplyHigh(shorts, Vector128.Create((short)-1000)));
        P("MultiplyHigh ushort", Sse2.MultiplyHigh(shorts.AsUInt16(), Vector128.Create((ushort)60000)));
        P("MultiplyLow", Sse2.MultiplyLow(shorts, shorts));
        P("Multiply uint", Sse2.Multiply(ints.AsUInt32(), ints.AsUInt32()));
        P("MultiplyAddAdjacent short", Sse2.MultiplyAddAdjacent(shorts, shorts));
        P("SumAbsoluteDifferences", Sse2.SumAbsoluteDifferences(bytes, Vector128<byte>.Zero));
        P("Min byte", Sse2.Min(bytes, Vector128.Create((byte)128)));
        P("Max short", Sse2.Max(shorts, Vector128<short>.Zero));
        P("Min double NaN", Sse2.Min(doubles, Vector128.Create(1.0)));
        P("Max double NaN first", Sse2.Max(Vector128.Create(1.0), doubles));
        P("Min float", Sse.Min(floats, Vector128.Create(0.0f)));
        P("Max float", Sse.Max(Vector128.Create(0.0f), floats));

        // comparisons and masks
        P("CompareEqual", Sse2.CompareEqual(bytes, Vector128.Create((byte)128)));
        P("CompareGreaterThan sbyte", Sse2.CompareGreaterThan(sbytes, Vector128<sbyte>.Zero));
        P("CompareLessThan int", Sse2.CompareLessThan(ints, Vector128<int>.Zero));
        P("CompareGreaterThan long", Sse42.CompareGreaterThan(longs, Vector128<long>.Zero));
        P("CompareEqual long", Sse41.CompareEqual(longs, Vector128.Create(5L)));
        P("CompareNotEqual float NaN", Sse.CompareNotEqual(floats, floats).AsInt32());
        P("CompareOrdered double", Sse2.CompareOrdered(doubles, doubles).AsInt64());
        P("MoveMask bytes", Sse2.MoveMask(bytes));
        P("MoveMask float", Sse.MoveMask(floats));
        P("MoveMask double", Sse2.MoveMask(doubles));
        P("TestZ", Sse41.TestZ(bytes, Vector128.Create((byte)0)));
        P("TestC", Sse41.TestC(Vector128<byte>.AllBitsSet, bytes));
        P("TestNotZAndNotC", Sse41.TestNotZAndNotC(bytes, Vector128.Create((byte)1)));

        // shifts: counts past the width clear (or fill with the sign)
        P("ShiftLeftLogical 3", Sse2.ShiftLeftLogical(shorts, 3));
        P("ShiftLeftLogical 16", Sse2.ShiftLeftLogical(shorts, 16));
        P("ShiftRightArithmetic 40", Sse2.ShiftRightArithmetic(ints, 40));
        P("ShiftRightLogical 4", Sse2.ShiftRightLogical(ints, 4));
        P("ShiftRightLogical vector", Sse2.ShiftRightLogical(longs, Vector128.Create(1L, 99L)));
        P("ShiftLeftLogical vector 64", Sse2.ShiftLeftLogical(longs, Vector128.Create(64L, 0L)));
        P("ShiftLeftLogical128BitLane", Sse2.ShiftLeftLogical128BitLane(bytes, 3));
        P("ShiftRightLogical128BitLane", Sse2.ShiftRightLogical128BitLane(bytes, 5));
        P("ShiftRightLogical128BitLane 20", Sse2.ShiftRightLogical128BitLane(bytes, 20));

        // shuffles, unpacks, packs, blends
        var control = Vector128.Create((byte)15, 0x80, 3, 0x8F, 14, 1, 0x7F, 0x10, 2, 2, 2, 2, 0xFF, 9, 8, 7);
        P("Ssse3.Shuffle", Ssse3.Shuffle(bytes, control));
        P("Sse2.Shuffle int", Sse2.Shuffle(ints, 0x1B));
        P("ShuffleLow", Sse2.ShuffleLow(shorts, 0b00_01_10_11));
        P("ShuffleHigh", Sse2.ShuffleHigh(shorts, 0b11_11_00_01));
        P("Sse.Shuffle float", Sse.Shuffle(floats, Vector128.Create(9f, 8f, 7f, 6f), 0b01_10_11_00));
        P("Sse2.Shuffle double", Sse2.Shuffle(doubles, Vector128.Create(4.0, 8.0), 0b01));
        P("UnpackLow", Sse2.UnpackLow(bytes, Vector128.Create((byte)99)));
        P("UnpackHigh short", Sse2.UnpackHigh(shorts, Vector128.Create((short)7)));
        P("UnpackLow long", Sse2.UnpackLow(longs, Vector128.Create(3L)));
        P("PackUnsignedSaturate", Sse2.PackUnsignedSaturate(shorts, Vector128.Create((short)-5, 5, 254, 255, 256, 1000, -1000, 128)));
        P("PackSignedSaturate short", Sse2.PackSignedSaturate(shorts, shorts));
        P("PackSignedSaturate int", Sse2.PackSignedSaturate(ints, Vector128.Create(1, -1, 40000, -40000)));
        P("PackUnsignedSaturate int", Sse41.PackUnsignedSaturate(ints, Vector128.Create(1, -1, 70000, 65535)));
        P("AlignRight 5", Ssse3.AlignRight(bytes, Vector128.Create((byte)200), 5));
        P("AlignRight 20", Ssse3.AlignRight(bytes, Vector128.Create((byte)200), 20));
        P("AlignRight 32", Ssse3.AlignRight(bytes, Vector128.Create((byte)200), 32));
        P("BlendVariable bytes", Sse41.BlendVariable(bytes, Vector128.Create((byte)77), bytes));
        P("BlendVariable short (bytewise)", Sse41.BlendVariable(shorts, Vector128.Create((short)0x1234), Vector128.Create((short)0x00FF)));
        P("BlendVariable float", Sse41.BlendVariable(floats, Vector128.Create(5f), Vector128.Create(-1f, 1f, -0.0f, 0f)));
        P("Blend short", Sse41.Blend(shorts, Vector128.Create((short)9), 0b1010_0101));
        P("Blend double", Sse41.Blend(doubles, Vector128.Create(4.0), 0b10));

        // Ssse3
        P("Abs sbyte", Ssse3.Abs(sbytes));
        P("Abs int", Ssse3.Abs(ints));
        P("Sign", Ssse3.Sign(Vector128.Create((short)5), shorts));
        P("MultiplyAddAdjacent bytes", Ssse3.MultiplyAddAdjacent(bytes, Vector128.Create((sbyte)127, -128, 127, -128, 1, 2, 3, 4, 127, 127, -1, -1, 0, 0, 100, 100)));
        P("MultiplyHighRoundScale", Ssse3.MultiplyHighRoundScale(shorts, Vector128.Create((short)16384)));
        P("HorizontalAdd short", Ssse3.HorizontalAdd(shorts, shorts));
        P("HorizontalAddSaturate", Ssse3.HorizontalAddSaturate(shorts, shorts));
        P("HorizontalSubtract int", Ssse3.HorizontalSubtract(ints, ints));
        P("HorizontalAdd float", Sse3.HorizontalAdd(floats, floats));

        // Sse41 lanes and widening
        P("Min sbyte", Sse41.Min(sbytes, Vector128<sbyte>.Zero));
        P("Max uint", Sse41.Max(ints.AsUInt32(), Vector128.Create(5u)));
        P("MultiplyLow int", Sse41.MultiplyLow(ints, Vector128.Create(3)));
        P("Multiply int", Sse41.Multiply(ints, Vector128.Create(-2)));
        P("ConvertToVector128Int16 byte", Sse41.ConvertToVector128Int16(bytes));
        P("ConvertToVector128Int16 sbyte", Sse41.ConvertToVector128Int16(sbytes));
        P("ConvertToVector128Int32 short", Sse41.ConvertToVector128Int32(shorts));
        P("ConvertToVector128Int64 int", Sse41.ConvertToVector128Int64(ints));
        byte* raw = stackalloc byte[16];
        for (int i = 0; i < 16; i++) raw[i] = (byte)(250 + i);
        P("ConvertToVector128Int32 from memory", Sse41.ConvertToVector128Int32(raw));
        P("Extract byte 18", Sse41.Extract(bytes, 18));
        P("Extract ushort 9", Sse2.Extract(shorts.AsUInt16(), 9));
        P("Extract int 3", Sse41.Extract(ints, 3));
        P("Extract long 1", Sse41.X64.Extract(longs, 1));
        P("Insert byte 17", Sse41.Insert(bytes, (byte)42, 17));
        P("Insert short 2", Sse2.Insert(shorts, (short)-9, 2));
        P("MinHorizontal", Sse41.MinHorizontal(Vector128.Create((ushort)9, 7, 300, 7, 65535, 8, 100, 7)));
        P("Floor", Sse41.Floor(Vector128.Create(-1.5f, 2.5f, -0.25f, 7f)));
        P("RoundToNearestInteger", Sse41.RoundToNearestInteger(Vector128.Create(-1.5, 2.5)));
        P("RoundToZero", Sse41.RoundToZero(Vector128.Create(-1.75, 2.75)));

        // conversions
        P("ConvertToInt32WithTruncation NaN", Sse.ConvertToInt32WithTruncation(Vector128.Create(float.NaN)));
        P("ConvertToInt32WithTruncation big", Sse.ConvertToInt32WithTruncation(Vector128.Create(3e9f)));
        P("ConvertToInt32 half", Sse2.ConvertToInt32(Vector128.Create(2.5, 0)));
        P("ConvertToInt64WithTruncation", Sse2.X64.ConvertToInt64WithTruncation(Vector128.Create(-9.99, 0)));
        P("ConvertToVector128Int32WithTruncation", Sse2.ConvertToVector128Int32WithTruncation(floats));
        P("ConvertToVector128Int32", Sse2.ConvertToVector128Int32(Vector128.Create(0.5f, 1.5f, -2.5f, 1e10f)));
        P("ConvertToVector128Double", Sse2.ConvertToVector128Double(ints));
        P("ConvertToVector128Single", Sse2.ConvertToVector128Single(ints));
        P("ConvertToInt32 vector", Sse2.ConvertToInt32(ints));
        P("ConvertToUInt64", Sse2.X64.ConvertToUInt64(longs.AsUInt64()));
        P("ConvertScalarToVector128Int32", Sse2.ConvertScalarToVector128Int32(-7));
        P("MoveScalar", Sse2.MoveScalar(longs));

        // loads and stores
        int* ints4 = stackalloc int[4] { 10, 20, 30, 40 };
        P("LoadVector128", Sse2.LoadVector128(ints4));
        P("LoadScalarVector128", Sse2.LoadScalarVector128(ints4 + 2));
        Sse2.StoreScalar(ints4, Vector128.Create(99, 98, 97, 96));
        Sse2.Store(ints4 + 0, Sse2.Add(Sse2.LoadVector128(ints4), Vector128.Create(1)));
        P("Stored", Sse2.LoadVector128(ints4));

        // scalar classes
        P("Crc32 byte", Sse42.Crc32(0u, (byte)0x61));
        P("Crc32 uint", Sse42.Crc32(0xFFFFFFFFu, 0x12345678u));
        P("Crc32 ulong", Sse42.X64.Crc32(1ul, 0x0123456789ABCDEFul));
        P("PopCount", Popcnt.PopCount(0xF0F0_0001u));
        P("PopCount64", Popcnt.X64.PopCount(ulong.MaxValue));
    }
}
