using System;
using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text;

class Program
{
    static int Main()
    {
        int[] lengths = [0, 1, 2, 3, 4, 11, 12, 13, 15, 16, 17, 23, 24, 25, 31, 32, 33, 47, 48, 49, 64, 127, 128, 129, 513];
        long check = 0;

        foreach (int len in lengths)
        {
            byte[] src = new byte[len];
            for (int i = 0; i < len; i++) src[i] = (byte)((i * 37 + 13) & 0xFF);
            int encMax = Base64.GetMaxEncodedToUtf8Length(len);
            byte[] encU8 = new byte[encMax];
            char[] encCh = new char[encMax];
            byte[] decU8 = new byte[len];
            byte[] decCh = new byte[len];

            var es1 = Base64.EncodeToUtf8(src, encU8, out int ec1, out int ew1, true);
            var es2 = Base64.EncodeToChars(src, encCh, out int ec2, out int ew2, true);
            if (es1 != OperationStatus.Done || es2 != OperationStatus.Done) return 1;
            if (ec1 != len || ec2 != len || ew1 != ew2) return 2;

            string s = Base64.EncodeToString(src);
            if (s.Length != ew2 || !s.AsSpan().SequenceEqual(encCh.AsSpan(0, ew2))) return 3;
            for (int i = 0; i < ew1; i++) if (encU8[i] != (byte)encCh[i]) return 4;

            var ds1 = Base64.DecodeFromUtf8(encU8.AsSpan(0, ew1), decU8, out int dc1, out int dw1, true);
            var ds2 = Base64.DecodeFromChars(encCh.AsSpan(0, ew2), decCh, out int dc2, out int dw2, true);
            if (ds1 != OperationStatus.Done || ds2 != OperationStatus.Done) return 5;
            if (dc1 != ew1 || dc2 != ew2 || dw1 != len || dw2 != len) return 6;
            if (!decU8.AsSpan().SequenceEqual(src) || !decCh.AsSpan().SequenceEqual(src)) return 7;

            for (int i = 0; i < ew1; i++) check = check * 31 + encU8[i];
            for (int i = 0; i < len; i++) check = check * 31 + decU8[i];
        }

        // All 256 byte values round-trip (ensures '+' and '/' and every alphabet index)
        byte[] all = new byte[256];
        for (int i = 0; i < 256; i++) all[i] = (byte)i;
        byte[] allEnc = new byte[Base64.GetMaxEncodedToUtf8Length(256)];
        Base64.TryEncodeToUtf8(all, allEnc, out int allEw);
        byte[] allDec = new byte[256];
        bool allOk = Base64.TryDecodeFromUtf8(allEnc.AsSpan(0, allEw), allDec, out int allDw);
        Console.WriteLine($"all256={allOk}/{allEw}/{allDw}/{allDec.AsSpan().SequenceEqual(all)}");

        // Edge cases matching .NET 11 OperationStatus
        byte[] dst = new byte[16];
        string[] decCases = ["AA==", "AB==", "AAA=", "AAB=", "A===", "====", "AA==AAAA", "AA=A", "AAA", "AA", "AAAA!AAA", "AAAA!A", ""];
        long edgeCheck = 0;
        foreach (string dc in decCases)
        {
            byte[] utf8 = Encoding.ASCII.GetBytes(dc);
            for (int fin = 0; fin <= 1; fin++)
            {
                foreach (int cap in (int[])[0, 1, 2, 3, 8])
                {
                    Array.Clear(dst);
                    var st8 = Base64.DecodeFromUtf8(utf8, dst.AsSpan(0, cap), out int c8, out int w8, fin == 1);
                    var st16 = Base64.DecodeFromChars(dc.AsSpan(), dst.AsSpan(0, cap), out int c16, out int w16, fin == 1);
                    if (st8 != st16 || c8 != c16 || w8 != w16) return 20;
                    edgeCheck = edgeCheck * 131 + (int)st8 + c8 * 7 + w8 * 13 + (w8 > 0 ? dst[w8 - 1] : 0);
                }
            }
        }
        Console.WriteLine($"dec_edge={edgeCheck}");

        // Streaming encode edge cases
        long encEdge = 0;
        foreach (int sl in (int[])[0, 1, 2, 3, 4, 5, 13, 25])
        {
            byte[] sbuf = new byte[sl];
            for (int i = 0; i < sl; i++) sbuf[i] = (byte)(i + 1);
            byte[] d8 = new byte[40];
            char[] d16 = new char[40];
            for (int fin = 0; fin <= 1; fin++)
            {
                foreach (int cap in (int[])[0, 3, 4, 8, 32, 40])
                {
                    var st8 = Base64.EncodeToUtf8(sbuf, d8.AsSpan(0, cap), out int c8, out int w8, fin == 1);
                    var st16 = Base64.EncodeToChars(sbuf, d16.AsSpan(0, cap), out int c16, out int w16, fin == 1);
                    if (st8 != st16 || c8 != c16 || w8 != w16) return 21;
                    encEdge = encEdge * 131 + (int)st8 + c8 * 7 + w8 * 13 + (w8 > 0 ? d8[w8 - 1] : 0);
                }
            }
        }
        Console.WriteLine($"enc_edge={encEdge}");

        // Invalid bytes at chunk boundaries and non-ASCII high bytes in DecodeFromChars
        int[] badPos = [0, 3, 15, 16, 31, 32, 47, 48, 63, 64];
        long badCheck = 0;
        byte[] valid8 = new byte[128];
        Array.Fill(valid8, (byte)'A');
        char[] valid16 = new char[128];
        Array.Fill(valid16, 'A');
        byte[] outBuf = new byte[96];
        foreach (int p in badPos)
        {
            byte[] t8 = (byte[])valid8.Clone();
            t8[p] = (byte)'!';
            var st8 = Base64.DecodeFromUtf8(t8, outBuf, out int c8, out int w8, true);
            badCheck = badCheck * 97 + (int)st8 + c8 * 7 + w8 * 13;

            char[] t16 = (char[])valid16.Clone();
            t16[p] = '\u0141'; // low byte is 'A'
            var st16 = Base64.DecodeFromChars(t16, outBuf, out int c16, out int w16, true);
            badCheck = badCheck * 97 + (int)st16 + c16 * 7 + w16 * 13;
        }
        // Check all 256 byte values individually
        byte[] single = [(byte)'A', (byte)'A', (byte)'A', (byte)'A'];
        long byteMask = 0;
        for (int b = 0; b < 256; b++)
        {
            single[1] = (byte)b;
            var st = Base64.DecodeFromUtf8(single, outBuf, out int c, out int w, true);
            byteMask = byteMask * 31 + (int)st + c * 3 + w;
        }
        Console.WriteLine($"bad={badCheck} bytes256={byteMask}");

        // Whitespace and trailing-partial-quad semantics matching .NET 11 Base64Helper
        string[] wsCases = [
            "SGVs bG8g\r\nd29ybGQ=",
            "AQID BAUG\r\n",
            "AQIDBA==x",
            "A B C D",
            "AA= =",
            "AA==  ",
            "AA==  AA==",
            "AA==  !",
            "AAAA   ",
            "AAAA    ",
            "AAAA    AAAA",
            "    ",
            "   ",
            "  AAAA  ",
            "  AAAA  A",
            "AAAA\r\nAAA=",
            "AAAA\r\nAA==\r\n",
            "SGVs\fbG8=",
            "SGVs\vbG8=",
            "SGVs\tbG8=",
        ];
        byte[] wsOut = new byte[64];
        long wsU8Check = 0, wsU16Check = 0;
        foreach (string wc in wsCases)
        {
            byte[] u8 = Encoding.ASCII.GetBytes(wc);
            for (int fin = 0; fin <= 1; fin++)
            {
                foreach (int cap in (int[])[0, 1, 2, 3, 4, 16, 64])
                {
                    Array.Clear(wsOut);
                    var st8 = Base64.DecodeFromUtf8(u8, wsOut.AsSpan(0, cap), out int c8, out int w8, fin == 1);
                    wsU8Check = wsU8Check * 131 + (int)st8 + c8 * 7 + w8 * 13 + (w8 > 0 ? wsOut[w8 - 1] : 0);

                    Array.Clear(wsOut);
                    var st16 = Base64.DecodeFromChars(wc.AsSpan(), wsOut.AsSpan(0, cap), out int c16, out int w16, fin == 1);
                    wsU16Check = wsU16Check * 131 + (int)st16 + c16 * 7 + w16 * 13 + (w16 > 0 ? wsOut[w16 - 1] : 0);
                }
            }
        }
        // Multi-line PEM-style payload (>256 bytes, 64-char lines with \n and \r\n)
        byte[] pemSrc = new byte[275];
        for (int i = 0; i < pemSrc.Length; i++) pemSrc[i] = (byte)((i * 29 + 7) & 0xFF);
        string pemRaw = Base64.EncodeToString(pemSrc);
        var pemSb = new StringBuilder();
        for (int i = 0; i < pemRaw.Length; i += 64)
        {
            int chunk = Math.Min(64, pemRaw.Length - i);
            pemSb.Append(pemRaw, i, chunk);
            pemSb.Append((i / 64) % 2 == 0 ? "\n" : "\r\n");
        }
        string pemText = pemSb.ToString();
        byte[] pemU8 = Encoding.ASCII.GetBytes(pemText);
        byte[] pemDec8 = new byte[pemSrc.Length];
        byte[] pemDec16 = new byte[pemSrc.Length];
        var pst8 = Base64.DecodeFromUtf8(pemU8, pemDec8, out int pc8, out int pw8, true);
        var pst16 = Base64.DecodeFromChars(pemText.AsSpan(), pemDec16, out int pc16, out int pw16, true);
        Span<byte> convBuf = stackalloc byte[16];
        bool convOk = Convert.TryFromBase64Chars("SGVs bG8g\r\nd29ybGQ=".AsSpan(), convBuf, out int convWritten);
        string convText = convOk ? Encoding.ASCII.GetString(convBuf[..convWritten]) : "";
        Console.WriteLine($"ws={wsU8Check}/{wsU16Check} pem={pst8}/{pc8}/{pw8}/{pemDec8.AsSpan().SequenceEqual(pemSrc)}/{pst16}/{pc16}/{pw16}/{pemDec16.AsSpan().SequenceEqual(pemSrc)} conv={convOk}/{convWritten}/{convText}");

        // Odd-aligned Span<char> for both EncodeToChars and DecodeFromChars
        byte[] raw = new byte[600];
        Span<char> oddChars = MemoryMarshal.Cast<byte, char>(raw.AsSpan(1, 512));
        byte[] src96 = new byte[96];
        for (int i = 0; i < 96; i++) src96[i] = (byte)(i * 5 + 3);
        var oe = Base64.EncodeToChars(src96, oddChars, out int oec, out int oew, true);
        byte[] oddDec = new byte[96];
        var od = Base64.DecodeFromChars(oddChars.Slice(0, oew), oddDec, out int odc, out int odw, true);
        Console.WriteLine($"odd_align={oe}/{oec}/{oew}/{od}/{odc}/{odw}/{oddDec.AsSpan().SequenceEqual(src96)}");
        Console.WriteLine($"check={check}");
        return 0;
    }
}
