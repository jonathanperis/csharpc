using System;

class Program
{
    static int Main()
    {
        int[] lengths = [0, 1, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 129, 513];
        long check = 0;

        foreach (int len in lengths)
        {
            byte[] b = new byte[len];
            char[] c = new char[len];
            int[] n = new int[len];
            for (int i = 0; i < len; i++)
            {
                b[i] = (byte)((i * 7 + 3) & 15);
                c[i] = (char)('a' + (i % 13));
                n[i] = (i * 5) % 11;
            }
            ReadOnlySpan<byte> sb = b;
            ReadOnlySpan<char> sc = c;
            ReadOnlySpan<int> sn = n;
            check = check * 31 + sb.Count((byte)3);
            check = check * 31 + sb.Count((byte)99);
            check = check * 31 + sc.Count('a');
            check = check * 31 + sc.Count('Z');
            check = check * 31 + sn.Count(0);
            check = check * 31 + sn.Count(-1);

            // Check offset slices (unaligned starts) for IndexOf and Count
            if (len >= 5)
            {
                for (int off = 0; off <= 3; off++)
                {
                    var sbs = sb.Slice(off);
                    var scs = sc.Slice(off);
                    check = check * 31 + sbs.IndexOf((byte)15) + 2;
                    check = check * 31 + sbs.IndexOf((byte)200) + 2;
                    check = check * 31 + sbs.Count((byte)15);
                    check = check * 31 + scs.Count('c');
                    check = check * 31 + sbs.IndexOfAny((ReadOnlySpan<byte>)[]);
                    check = check * 31 + sbs.IndexOfAny((ReadOnlySpan<byte>)[15]);
                    check = check * 31 + sbs.IndexOfAny((ReadOnlySpan<byte>)[14, 15]);
                    check = check * 31 + sbs.IndexOfAny((ReadOnlySpan<byte>)[13, 14, 15]);
                    check = check * 31 + sbs.IndexOfAny((ReadOnlySpan<byte>)[11, 13, 14, 15]);
                    check = check * 31 + scs.IndexOfAny((ReadOnlySpan<char>)['x', 'y', 'z']);
                }
            }
        }

        // Unaligned char* slice and signed byte/short/uint checks
        byte[] raw = new byte[140];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)((i & 1) != 0 ? 0xAA : 0x55);
        byte[] sub = new byte[129];
        Array.Copy(raw, 1, sub, 0, 129);
        ReadOnlySpan<char> chars = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(sub.AsSpan(1, 128));
        Console.WriteLine($"unaligned_char_count={chars.Count((char)0xAA55)}");
        ReadOnlySpan<int> unalignedInts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(sub.AsSpan(1, 128));
        Console.WriteLine($"unaligned_int_count={unalignedInts.Count(unchecked((int)0xAA55AA55u))} unaligned_int_null={unalignedInts.Count(unchecked((int)0xAA55AA55u), null)}");

        sbyte[] sbArr = [-5, 0, -5, 1, 2, -5, 3, 4, 5, 6, 7, 8, 9, -5, 10, 11, -5];
        short[] shArr = [-300, 1, -300, 2, 3, -300, 4, 5, 6, 7, -300, 8, 9, 10, 11, 12, -300];
        uint[] uArr = [0xFFFFFFFFu, 1u, 0xFFFFFFFFu, 2u, 3u, 4u, 5u, 6u, 0xFFFFFFFFu, 7u];
        Console.WriteLine($"sb={sbArr.AsSpan().Count((sbyte)-5)} sb_null={sbArr.AsSpan().Count((sbyte)-5, null)} ch_null={chars.Count((char)0xAA55, null)} sh={shArr.AsSpan().Count((short)-300)} u={uArr.AsSpan().Count(0xFFFFFFFFu)}");

        // Multi-byte IndexOf(ReadOnlySpan<byte>) hitting Wasm index_of_u8_wasm path
        byte[] hay = new byte[200];
        hay[170] = (byte)'A'; hay[171] = (byte)'B'; hay[172] = (byte)'C';
        Console.WriteLine($"span_idx={hay.AsSpan().IndexOf("ABC"u8)} span_miss={hay.AsSpan().IndexOf("ABD"u8)}");
        Console.WriteLine($"check={check}");
        return 0;
    }
}
