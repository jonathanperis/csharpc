using System;
using System.Runtime.CompilerServices;

internal static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Byte256(int x)
    {
        var b = new byte[256];
        b[0] = (byte)x;
        b[127] = (byte)(x + 3);
        b[255] = (byte)(x ^ 0x5A);
        return b[0] + b[127] + b[255];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Byte512(int x)
    {
        var b = new byte[512];
        b[0] = (byte)x;
        b[511] = (byte)(x ^ 0x3C);
        return b[0] + b[511];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Byte1024Only(int x)
    {
        var b = new byte[1024];
        return b.Length + x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Byte1024SpanSum(int x)
    {
        var b = new byte[1024];
        b[0] = (byte)x;
        b[512] = (byte)(x + 1);
        b[1023] = (byte)(x + 3);
        int s = 0;
        for (int i = 0; i < b.Length; i += 64) s += b[i];
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Byte2048AndLoopRezero()
    {
        int stale = 0;
        for (int i = 0; i < 6; i++)
        {
            var b = new byte[2048];
            if (b[0] != 0 || b[1024] != 0 || b[2047] != 0) stale++;
            b[0] = (byte)(i + 1);
            b[1024] = (byte)(i + 2);
            b[2047] = (byte)(i + 3);
        }
        return stale;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Int256(int x)
    {
        var a = new int[256];
        a[0] = x;
        a[255] = x ^ 0x5A5A;
        return a[0] + a[255];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] Escaping1024(int x)
    {
        var b = new byte[1024];
        b[0] = (byte)x;
        b[1023] = (byte)(x + 7);
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HelperSum(ReadOnlySpan<byte> s) => s[0] + s[^1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NonLeaf512(int x)
    {
        var b = new byte[512];
        b[0] = (byte)x;
        b[511] = (byte)(x + 2);
        return HelperSum(b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NonLeaf1024(int x)
    {
        var b = new byte[1024];
        b[0] = (byte)x;
        b[1023] = (byte)(x + 4);
        return HelperSum(b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckOverLeafCap(int x)
    {
        var b = new byte[2049];
        b[0] = (byte)x;
        b[2048] = (byte)(x + 9);
        return b[0] + b[2048];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckNegative(int n)
    {
        try
        {
            var b = new byte[n];
            return b.Length;
        }
        catch (OverflowException)
        {
            return -1;
        }
    }

    public static void Main()
    {
        var esc = Escaping1024(11);
        Console.WriteLine($"{Byte256(7)},{Byte512(9)},{Byte1024Only(5)},{Byte1024SpanSum(3)},{Byte2048AndLoopRezero()},{Int256(13)},{esc[0] + esc[1023]},{NonLeaf512(4)},{NonLeaf1024(6)},{CheckOverLeafCap(8)},{CheckNegative(-1)}");
    }
}
