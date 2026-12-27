using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte ShiftCount(byte c) => c;

    static string Hex128(Vector128<byte> v)
    {
        Span<byte> buf = stackalloc byte[16];
        v.CopyTo(buf);
        return Convert.ToHexString(buf);
    }

    static string Hex64(Vector64<byte> v)
    {
        Span<byte> buf = stackalloc byte[8];
        v.CopyTo(buf);
        return Convert.ToHexString(buf);
    }

    static string ShiftLaneRef(ReadOnlySpan<byte> src, byte count, bool left)
    {
        Span<byte> dst = stackalloc byte[16];
        if (count < 16)
        {
            for (int i = 0; i < 16; i++)
            {
                int from = left ? i - count : i + count;
                if ((uint)from < 16u) dst[i] = src[from];
            }
        }
        return Convert.ToHexString(dst);
    }

    static void Main()
    {
        byte[] input = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
                        0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18];
        byte[] counts = [0, 1, 7, 15, 16, 17, 255];
        foreach (byte raw in counts)
        {
            byte c = ShiftCount(raw);
            if (Sse2.IsSupported)
            {
                var v = Vector128.Create(input);
                Console.WriteLine($"L{c}={Hex128(Sse2.ShiftLeftLogical128BitLane(v, c))}");
                Console.WriteLine($"R{c}={Hex128(Sse2.ShiftRightLogical128BitLane(v, c))}");
            }
            else
            {
                Console.WriteLine($"L{c}={ShiftLaneRef(input, c, left: true)}");
                Console.WriteLine($"R{c}={ShiftLaneRef(input, c, left: false)}");
            }
        }

        // Vector64 create, reinterpret, widen to Vector128, copy, and store operations.
        ReadOnlySpan<byte> span = input.AsSpan(2, 8);
        var fromSpan = Vector64.Create(span);
        var fromArr = Vector64.Create(input);
        var fromArrOff = Vector64.Create(input, 4);
        var scalar = Vector64.CreateScalar((ushort)0x1234);
        var splat = Vector64.Create((ushort)0x0506);
        var lanes = Vector64.Create((ushort)1, (ushort)2, (ushort)3, (ushort)4);

        Console.WriteLine($"span={Hex64(fromSpan)}");
        Console.WriteLine($"arr={Hex64(fromArr)}");
        Console.WriteLine($"arrOff={Hex64(fromArrOff)}");
        Console.WriteLine($"scalar={Hex64(scalar.AsByte())}");
        Console.WriteLine($"splat={Hex64(splat.AsByte())}");
        Console.WriteLine($"lanes={Hex64(lanes.AsByte())}");
        Console.WriteLine($"asU16={fromSpan.AsUInt16().GetElement(1):X4}");
        Console.WriteLine($"toV128={Hex128(fromSpan.ToVector128())}");
        Console.WriteLine($"toV128U={Hex128(Vector64.ToVector128Unsafe(fromSpan).WithUpper(Vector64.Create((byte)0)))}");

        byte[] dstArr = new byte[12];
        fromSpan.CopyTo(dstArr);
        fromArrOff.CopyTo(dstArr, 4);
        Console.WriteLine($"copyArr={Convert.ToHexString(dstArr)}");

        Span<byte> shortSpan = stackalloc byte[4];
        Console.WriteLine($"tryShort={fromSpan.TryCopyTo(shortSpan)}");
        Span<byte> okSpan = stackalloc byte[8];
        Console.WriteLine($"tryOk={fromSpan.TryCopyTo(okSpan)}:{Convert.ToHexString(okSpan)}");

        byte[] storeBuf = new byte[16];
        fromSpan.StoreUnsafe(ref storeBuf[0]);
        fromArrOff.StoreUnsafe(ref storeBuf[0], 8);
        Console.WriteLine($"store={Convert.ToHexString(storeBuf)}");

        try { _ = Vector64.Create(shortSpan); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("createShort=OOR"); }

        try { fromSpan.CopyTo(shortSpan); }
        catch (ArgumentException) { Console.WriteLine("copyShort=ARG"); }

        try { fromSpan.CopyTo(dstArr, 8); }
        catch (ArgumentException) { Console.WriteLine("copyArrShort=ARG"); }

        try { fromSpan.CopyTo(dstArr, -1); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("copyArrNeg=OOR"); }
    }
}
