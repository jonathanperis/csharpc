using System;
using System.Buffers;
using System.Runtime.InteropServices;

class Program
{
    static int Main()
    {
        int[] lengths = [0, 1, 2, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 129, 513];
        long check = 0;

        foreach (int len in lengths)
        {
            byte[] src = new byte[len];
            for (int i = 0; i < len; i++) src[i] = (byte)((i * 37 + 13) & 0xFF);
            char[] upper = new char[len * 2];
            char[] lower = new char[len * 2];
            if (!Convert.TryToHexString(src, upper, out int uw) || uw != len * 2) return 1;
            if (!Convert.TryToHexStringLower(src, lower, out int lw) || lw != len * 2) return 2;

            string sUpper = Convert.ToHexString(src);
            string sLower = Convert.ToHexStringLower(src);
            if (!upper.AsSpan().SequenceEqual(sUpper.AsSpan())) return 3;
            if (!lower.AsSpan().SequenceEqual(sLower.AsSpan())) return 4;

            // Mix upper and lower case
            char[] mixed = new char[len * 2];
            for (int i = 0; i < mixed.Length; i++) mixed[i] = (i & 1) == 0 ? upper[i] : lower[i];

            byte[] decU = new byte[len];
            byte[] decL = new byte[len];
            byte[] decM = new byte[len];
            if (Convert.FromHexString(upper, decU, out int cu, out int wu) != OperationStatus.Done || cu != len * 2 || wu != len) return 5;
            if (Convert.FromHexString(lower, decL, out int cl, out int wl) != OperationStatus.Done || cl != len * 2 || wl != len) return 6;
            if (Convert.FromHexString(mixed, decM, out int cm, out int wm) != OperationStatus.Done || cm != len * 2 || wm != len) return 7;
            if (!decU.AsSpan().SequenceEqual(src) || !decL.AsSpan().SequenceEqual(src) || !decM.AsSpan().SequenceEqual(src)) return 8;

            byte[] fromStr = Convert.FromHexString(sLower);
            if (!fromStr.AsSpan().SequenceEqual(src)) return 9;

            for (int i = 0; i < upper.Length; i++) check = check * 31 + upper[i];
            for (int i = 0; i < lower.Length; i++) check = check * 31 + lower[i];
            for (int i = 0; i < decM.Length; i++) check = check * 31 + decM[i];
        }

        // All 256 byte values round-trip
        byte[] all = new byte[256];
        for (int i = 0; i < 256; i++) all[i] = (byte)i;
        string allHex = Convert.ToHexString(all);
        byte[] allBack = Convert.FromHexString(allHex);
        Console.WriteLine($"all256_eq={all.AsSpan().SequenceEqual(allBack)} len={allHex.Length}");

        // Invalid character at exact positions (even & odd, chunk boundaries, non-ASCII high bytes)
        int[] badPositions = [0, 1, 2, 15, 16, 31, 32, 36, 37, 63, 64, 79, 80, 95, 96];
        char[] badChars = ['G', 'g', '/', ':', '@', '`', '\u0130', '\u0141', '\uFF30', '\u0161'];
        char[] buf = new char[128];
        byte[] dst = new byte[64];
        long badCheck = 0;
        foreach (int pos in badPositions)
        {
            foreach (char bc in badChars)
            {
                Array.Fill(buf, 'A');
                Array.Clear(dst);
                buf[pos] = bc;
                var st = Convert.FromHexString(buf, dst, out int consumed, out int written);
                badCheck = badCheck * 131 + (int)st + consumed * 7 + written * 13 + (written > 0 ? dst[written - 1] : 0);
            }
        }
        Console.WriteLine($"bad_check={badCheck}");

        // Odd length and DestinationTooSmall
        Array.Clear(dst);
        var stOdd = Convert.FromHexString("01234".AsSpan(), dst, out int ccOdd, out int bwOdd);
        var stShort = Convert.FromHexString("0123456789".AsSpan(), dst.AsSpan(0, 3), out int ccShort, out int bwShort);
        Console.WriteLine($"odd={stOdd}/{ccOdd}/{bwOdd}/{dst[0]:X2}{dst[1]:X2} short={stShort}/{ccShort}/{bwShort}");

        // Odd-aligned Span<char> via MemoryMarshal.Cast<byte, char>
        byte[] raw = new byte[600];
        Span<char> oddChars = MemoryMarshal.Cast<byte, char>(raw.AsSpan(1, 512));
        byte[] src128 = new byte[128];
        for (int i = 0; i < 128; i++) src128[i] = (byte)(i * 3 + 7);
        bool okEnc = Convert.TryToHexString(src128, oddChars, out int ow);
        byte[] oddDec = new byte[128];
        var okDec = Convert.FromHexString(oddChars, oddDec, out int oc, out int odw);
        Console.WriteLine($"odd_align={okEnc}/{ow}/{okDec}/{oc}/{odw}/{oddDec.AsSpan().SequenceEqual(src128)}");

        // Both-invalid pair precedence (matches .NET 11 HexConverter: reports i + 1)
        string[] pairCases = ["GG", "G0", "0G", "\0\0", "01GG", "01G0", "010G", new string('\0', 128)];
        long pairCheck = 0;
        foreach (string pc in pairCases)
        {
            Array.Clear(dst);
            var st = Convert.FromHexString(pc.AsSpan(), dst, out int pcc, out int pbw);
            pairCheck = pairCheck * 131 + (int)st + pcc * 7 + pbw * 13;
        }
        Console.WriteLine($"pair_check={pairCheck}");

        // Destination too short on TryToHexString
        Console.WriteLine($"enc_short={Convert.TryToHexString(src128, oddChars.Slice(0, 10), out int sw)}/{sw}");
        Console.WriteLine($"check={check}");
        return 0;
    }
}
