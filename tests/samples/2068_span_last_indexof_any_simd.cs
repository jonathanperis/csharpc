using System;
using System.Runtime.InteropServices;

long h = 1469598103934665603L;
void Mix(int v) => h = (h ^ v) * 1099511628211L;

byte[] bBuf = new byte[4200];
char[] cBuf = new char[4200];
for (int i = 0; i < bBuf.Length; i++) bBuf[i] = (byte)'a';
for (int i = 0; i < cBuf.Length; i++) cBuf[i] = 'a';

// Sweep byte lengths 0..135 across offsets 0..63, including sentinel bytes outside the slice.
int[] lengths = [0, 1, 2, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 135, 4096];
int[] offsets = [0, 1, 7, 15, 16, 31, 32, 47, 63];

foreach (int off in offsets)
{
    foreach (int len in lengths)
    {
        if (off + len + 1 > bBuf.Length) continue;
        // Prefix and suffix sentinels ensure masked block loads never leak outside [off, off+len).
        Array.Fill(bBuf, (byte)'Z');
        var s = bBuf.AsSpan(off, len);
        s.Fill((byte)'a');
        Mix(s.LastIndexOfAny((byte)'x', (byte)'y'));
        Mix(s.LastIndexOfAny((byte)'x', (byte)'y', (byte)'z'));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAny(ReadOnlySpan<byte>.Empty));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAny([(byte)'x']));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAny([(byte)'x', (byte)'y']));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAny([(byte)'x', (byte)'y', (byte)'z']));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAny([(byte)'x', (byte)'y', (byte)'z', (byte)'w']));
        Mix(s.LastIndexOfAnyExcept((byte)'a'));
        Mix(s.LastIndexOfAnyExcept((byte)'a', (byte)'b'));
        Mix(s.LastIndexOfAnyExcept((byte)'a', (byte)'b', (byte)'c'));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAnyExcept(ReadOnlySpan<byte>.Empty));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAnyExcept([(byte)'a', (byte)'b', (byte)'c']));
        Mix(((ReadOnlySpan<byte>)s).LastIndexOfAnyExcept([(byte)'a', (byte)'b', (byte)'c', (byte)'d']));
        Mix(((ReadOnlySpan<byte>)s).IndexOfAnyExcept(ReadOnlySpan<byte>.Empty));
        Mix(((ReadOnlySpan<byte>)s).IndexOfAnyExcept([(byte)'a', (byte)'b', (byte)'c']));
        if (len > 0)
        {
            s[0] = (byte)'z';
            Mix(s.LastIndexOfAny((byte)'x', (byte)'y', (byte)'z'));
            Mix(s.LastIndexOfAnyExcept((byte)'a'));
            Mix(((ReadOnlySpan<byte>)s).IndexOfAnyExcept([(byte)'a', (byte)'b', (byte)'c']));
            if (len > 1)
            {
                s[len / 2] = (byte)'y';
                Mix(s.LastIndexOfAny((byte)'x', (byte)'y', (byte)'z'));
                Mix(s.LastIndexOfAnyExcept((byte)'a', (byte)'z'));
                s[len - 1] = (byte)'x';
                Mix(s.LastIndexOfAny((byte)'x', (byte)'y'));
                Mix(s.LastIndexOfAny((byte)'x', (byte)'y', (byte)'z'));
                Mix(s.LastIndexOfAnyExcept((byte)'a', (byte)'y', (byte)'z'));
                Mix(((ReadOnlySpan<byte>)s).LastIndexOfAnyExcept([(byte)'x', (byte)'a']));
            }
        }
    }
}

// Sweep char lengths and odd-aligned MemoryMarshal.Cast<byte, char> slices.
foreach (int off in offsets)
{
    foreach (int len in lengths)
    {
        if (off + len + 1 > cBuf.Length) continue;
        Array.Fill(cBuf, '\u015A');
        var s = cBuf.AsSpan(off, len);
        s.Fill('a');
        Mix(s.LastIndexOfAny('x', '\u0100'));
        Mix(s.LastIndexOfAny('x', 'y', '\u2603'));
        Mix(((ReadOnlySpan<char>)s).LastIndexOfAny(ReadOnlySpan<char>.Empty));
        Mix(((ReadOnlySpan<char>)s).LastIndexOfAny(['x', 'y', '\u2603']));
        Mix(s.LastIndexOfAnyExcept('a'));
        Mix(s.LastIndexOfAnyExcept('a', 'b'));
        Mix(s.LastIndexOfAnyExcept('a', 'b', 'c'));
        Mix(((ReadOnlySpan<char>)s).LastIndexOfAnyExcept(ReadOnlySpan<char>.Empty));
        Mix(((ReadOnlySpan<char>)s).LastIndexOfAnyExcept(['a', 'b', 'c']));
        Mix(((ReadOnlySpan<char>)s).IndexOfAnyExcept(ReadOnlySpan<char>.Empty));
        Mix(((ReadOnlySpan<char>)s).IndexOfAnyExcept(['a', 'b', 'c']));
        if (len > 0)
        {
            s[0] = '\u2603';
            Mix(s.LastIndexOfAny('x', 'y', '\u2603'));
            Mix(s.LastIndexOfAnyExcept('a'));
            if (len > 1)
            {
                s[len / 2] = 'y';
                s[len - 1] = 'x';
                Mix(s.LastIndexOfAny('x', 'y', '\u2603'));
                Mix(s.LastIndexOfAnyExcept('a', 'x', 'y'));
                Mix(((ReadOnlySpan<char>)s).LastIndexOfAny(['x', 'y', '\u2603']));
            }
        }
    }
}

byte[] oddBytes = new byte[400];
oddBytes.AsSpan().Fill((byte)'a');
oddBytes[1 + 2 * 10] = (byte)'x';
oddBytes[1 + 2 * 10 + 1] = 0;
oddBytes[1 + 2 * 150] = (byte)'z';
oddBytes[1 + 2 * 150 + 1] = 0;
var oddChars = MemoryMarshal.Cast<byte, char>(oddBytes.AsSpan(1, 360));
Mix(oddChars.LastIndexOfAny('x', 'y', 'z'));
Mix(oddChars.LastIndexOfAnyExcept('a'));
Mix(((ReadOnlySpan<char>)oddChars).LastIndexOfAny(['x', 'y', 'z']));
Mix(oddChars.Slice(0, 100).LastIndexOfAny('x', 'y', 'z'));
Mix(oddChars.Slice(0, 10).LastIndexOfAny('x', 'y', 'z'));

int[] ints = [1, 2, 3, 4, 2, 5, 1];
Mix(ints.AsSpan().LastIndexOfAny(2, 5));
Mix(ints.AsSpan().LastIndexOfAny(2, 4, 5));
Mix(ints.AsSpan().LastIndexOfAnyExcept(1));
Mix(ints.AsSpan().LastIndexOfAnyExcept(1, 5));
Mix(ints.AsSpan().LastIndexOfAnyExcept(1, 2, 5));

// LastIndexOf Ordinal and OrdinalIgnoreCase via vectorized LastIndexOf / LastIndexOfAny.
string[] haystacks =
[
    "",
    "n",
    "ne",
    "Ne_needle_nX_N",
    new string('b', 80) + "NEEDLE_123" + new string('a', 4000),
    new string('a', 2000) + "nX" + "NeEdLe_123" + new string('z', 2000) + "nx",
    "cafe\u00e9_\u00c9x",
];
string[] needles = ["", "n", "N", "ne", "NEEDLE_123", "needle_123", "missing", "\u00e9", "\u00c9x", "!"];
foreach (var hs in haystacks)
{
    var sp = hs.AsSpan();
    foreach (var nd in needles)
    {
        Mix(sp.LastIndexOf(nd.AsSpan(), StringComparison.Ordinal));
        Mix(sp.LastIndexOf(nd.AsSpan(), StringComparison.OrdinalIgnoreCase));
        Mix(hs.LastIndexOf(nd, StringComparison.Ordinal));
        Mix(hs.LastIndexOf(nd, StringComparison.OrdinalIgnoreCase));
    }
}

Console.WriteLine($"hash={h}");
