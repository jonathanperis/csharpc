using System;
using System.Buffers;
using System.Text;

long checksum = 0;
int[] lengths = [0, 1, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 257, 1024];

foreach (int len in lengths)
{
    var srcChars = new char[len + 2];
    var srcBytes = new byte[len + 2];
    for (int i = 0; i < len + 2; i++)
    {
        byte ch = (byte)('A' + (i % 26));
        srcChars[i] = (char)ch;
        srcBytes[i] = ch;
    }

    for (int align = 0; align <= 1; align++)
    {
        var cSlice = srcChars.AsSpan(align, len);
        var bSlice = srcBytes.AsSpan(align, len);

        var outBytes = new byte[len + 8];
        outBytes.AsSpan().Fill(0xEE);
        var statusN = Ascii.FromUtf16(cSlice, outBytes.AsSpan(align, len), out int nw);
        if (statusN != OperationStatus.Done || nw != len) throw new Exception($"narrow fail len={len} align={align}");
        for (int i = 0; i < align; i++) if (outBytes[i] != 0xEE) throw new Exception("narrow guard lo");
        for (int i = align + len; i < outBytes.Length; i++) if (outBytes[i] != 0xEE) throw new Exception("narrow guard hi");
        for (int i = 0; i < len; i++) if (outBytes[align + i] != (byte)cSlice[i]) throw new Exception("narrow val");

        var outChars = new char[len + 8];
        outChars.AsSpan().Fill('\u9999');
        var statusW = Ascii.ToUtf16(bSlice, outChars.AsSpan(align, len), out int ww);
        if (statusW != OperationStatus.Done || ww != len) throw new Exception($"widen fail len={len} align={align}");
        for (int i = 0; i < align; i++) if (outChars[i] != '\u9999') throw new Exception("widen guard lo");
        for (int i = align + len; i < outChars.Length; i++) if (outChars[i] != '\u9999') throw new Exception("widen guard hi");
        for (int i = 0; i < len; i++) if (outChars[align + i] != (char)bSlice[i]) throw new Exception("widen val");

        int u8b = Encoding.UTF8.GetBytes(cSlice, outBytes.AsSpan(align, len));
        int u8c = Encoding.UTF8.GetChars(bSlice, outChars.AsSpan(align, len));
        checksum = checksum * 31 + u8b + u8c + nw + ww;
    }
}

// Non-ASCII sentinels at every offset 0..66, middle, and end (verify partial writes never overrun).
char[] nonAsciiChars = ['\u0080', '\u00FF', '\u0100', '世'];
byte[] nonAsciiBytes = [0x80, 0xC3, 0xE4, 0xFF];
int testLen = 140;
var baseChars = new char[testLen];
var baseBytes = new byte[testLen];
for (int i = 0; i < testLen; i++)
{
    baseChars[i] = (char)('a' + (i % 26));
    baseBytes[i] = (byte)('a' + (i % 26));
}

int[] positions = new int[70];
for (int p = 0; p <= 66; p++) positions[p] = p;
positions[67] = 95;
positions[68] = 128;
positions[69] = testLen - 1;

foreach (int pos in positions)
{
    for (int s = 0; s < nonAsciiChars.Length; s++)
    {
        char origC = baseChars[pos];
        baseChars[pos] = nonAsciiChars[s];
        var dstB = new byte[testLen + 4];
        dstB.AsSpan().Fill(0xCC);
        var stN = Ascii.FromUtf16(baseChars, dstB.AsSpan(0, testLen), out int wN);
        if (stN != OperationStatus.InvalidData || wN != pos)
            throw new Exception($"narrow stop pos={pos} s={s} st={stN} w={wN}");
        for (int i = pos; i < dstB.Length; i++)
            if (dstB[i] != 0xCC) throw new Exception($"narrow overwrite pos={pos} i={i}");
        int u8n = Encoding.UTF8.GetBytes(baseChars, new byte[testLen * 4]);
        checksum = checksum * 31 + wN + u8n;
        baseChars[pos] = origC;

        byte origB = baseBytes[pos];
        baseBytes[pos] = nonAsciiBytes[s];
        var dstC = new char[testLen + 4];
        dstC.AsSpan().Fill('\u7777');
        var stW = Ascii.ToUtf16(baseBytes, dstC.AsSpan(0, testLen), out int wW);
        if (stW != OperationStatus.InvalidData || wW != pos)
            throw new Exception($"widen stop pos={pos} s={s} st={stW} w={wW}");
        for (int i = pos; i < dstC.Length; i++)
            if (dstC[i] != '\u7777') throw new Exception($"widen overwrite pos={pos} i={i}");
        int u8w = Encoding.ASCII.GetChars(baseBytes, new char[testLen]);
        checksum = checksum * 31 + wW + u8w;
        baseBytes[pos] = origB;
    }
}

// Surrogate pair in UTF-8 GetBytes across vector boundaries.
string emoji = new string('z', 63) + "😀" + new string('q', 65);
var emojiBytes = Encoding.UTF8.GetBytes(emoji);
var emojiRoundTrip = Encoding.UTF8.GetString(emojiBytes);
if (emojiRoundTrip != emoji) throw new Exception("emoji roundtrip");

Console.WriteLine($"ok {emojiBytes.Length},{checksum}");
