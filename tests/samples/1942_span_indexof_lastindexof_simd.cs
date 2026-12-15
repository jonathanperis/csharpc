// Vectorized Span/ReadOnlySpan LastIndexOf(T) and IndexOf(ReadOnlySpan<T>) across edge lengths,
// unaligned offsets, block boundaries, guard bytes outside the slice, duplicates, and >8B structs.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

static class Program
{
    enum EByte : byte { A = 1, B = 2, C = 3, Z = 250 }
    enum EShort : short { A = 100, B = 200, C = 300, Z = 30000 }
    enum EInt : int { A = 1000, B = 2000, C = 3000, Z = 900000 }
    enum ELong : long { A = 10000000000L, B = 20000000000L, C = 30000000000L, Z = 90000000000L }

    readonly struct BigStruct : IEquatable<BigStruct>
    {
        public readonly long A, B, C;
        public BigStruct(long a, long b, long c) { A = a; B = b; C = c; }
        public bool Equals(BigStruct other) => A == other.A && B == other.B && C == other.C;
        public override bool Equals(object? obj) => obj is BigStruct other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(A, B, C);
    }

    static int s_checks, s_failures;

    static void AssertEq(int actual, int expected, string label)
    {
        s_checks++;
        if (actual != expected)
        {
            s_failures++;
            if (s_failures <= 20)
                Console.WriteLine($"FAIL {label}: got {actual}, expected {expected}");
        }
    }

    static int RefIndexOfSpan<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> needle)
    {
        if (needle.Length == 0) return 0;
        var cmp = EqualityComparer<T>.Default;
        for (int i = 0; i <= span.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (!cmp.Equals(span[i + j], needle[j])) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    static void TestElementLastIndexOf<T>(string name, Func<int, T> make, T target, T sentinel)
    {
        int[] lengths = [0, 1, 2, 3, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 128, 129];
        var buf = new T[16 + 129 + 16];

        foreach (int len in lengths)
        {
            for (int off = 1; off <= 15; off++)
            {
                for (int i = 0; i < buf.Length; i++) buf[i] = make(i % 13 + 1);
                // Put target right outside the slice on both ends to catch OOB lane leaks.
                buf[off - 1] = target;
                buf[off + len] = target;

                Span<T> span = buf.AsSpan(off, len);
                ReadOnlySpan<T> ro = span;
                AssertEq(span.LastIndexOf(target), -1, $"{name}.LastIndexOf absent len={len} off={off}");
                AssertEq(ro.LastIndexOf(target), -1, $"{name}.LastIndexOf(RO) absent len={len} off={off}");

                if (len > 0)
                {
                    int[] positions = len == 1 ? [0]
                        : len <= 17 ? [0, len / 2, len - 1]
                        : [0, 1, 15, 16, len / 2, len - 2, len - 1];

                    foreach (int pos in positions)
                    {
                        if (pos >= len) continue;
                        T saved = span[pos];
                        span[pos] = target;
                        AssertEq(span.LastIndexOf(target), pos, $"{name}.LastIndexOf single@{pos} len={len} off={off}");
                        AssertEq(ro.LastIndexOf(target), pos, $"{name}.LastIndexOf(RO) single@{pos} len={len} off={off}");

                        // Duplicate: earlier match at 0 and later match at pos -> rightmost (pos) must win.
                        if (pos > 0)
                        {
                            T saved0 = span[0];
                            span[0] = target;
                            AssertEq(span.LastIndexOf(target), pos, $"{name}.LastIndexOf dup(0,{pos}) len={len} off={off}");
                            span[0] = saved0;
                        }
                        span[pos] = saved;
                    }
                }
                buf[off - 1] = sentinel;
                buf[off + len] = sentinel;
            }
        }

        // Large 4096-element test (crosses many 64B blocks).
        var big = new T[4096 + 32];
        for (int off = 0; off <= 15; off += 3)
        {
            for (int i = 0; i < big.Length; i++) big[i] = make(i % 19 + 1);
            if (off > 0) big[off - 1] = target;
            big[off + 4096] = target;

            var s = big.AsSpan(off, 4096);
            AssertEq(s.LastIndexOf(target), -1, $"{name}.LastIndexOf 4096 absent off={off}");

            int[] bigPos = [0, 1, 15, 16, 31, 32, 63, 64, 127, 128, 2047, 2048, 4080, 4095];
            foreach (int pos in bigPos)
            {
                T saved = s[pos];
                s[pos] = target;
                AssertEq(s.LastIndexOf(target), pos, $"{name}.LastIndexOf 4096 @{pos} off={off}");
                if (pos > 10)
                {
                    T savedEarlier = s[5];
                    s[5] = target;
                    AssertEq(s.LastIndexOf(target), pos, $"{name}.LastIndexOf 4096 dup(5,{pos}) off={off}");
                    s[5] = savedEarlier;
                }
                s[pos] = saved;
            }
        }
    }

    static void TestSpanIndexOf<T>(string name, Func<int, T> make, Func<int, T> makeNeedle)
    {
        int[] hayLengths = [0, 1, 2, 7, 8, 15, 16, 17, 31, 32, 33, 64, 129];
        int[] needleLengths = [0, 1, 2, 3, 7, 8, 15, 16, 17, 31, 33];
        var buf = new T[16 + 129 + 16];

        foreach (int len in hayLengths)
        {
            foreach (int off in new[] { 0, 1, 2, 3, 7, 8, 15 })
            {
                foreach (int nlen in needleLengths)
                {
                    var needle = new T[nlen];
                    for (int k = 0; k < nlen; k++) needle[k] = makeNeedle(k);

                    for (int i = 0; i < buf.Length; i++) buf[i] = make(i % 13 + 1);
                    // Put needle right outside on the end if len >= 0 and nlen > 0.
                    if (nlen > 0 && off >= nlen)
                        for (int k = 0; k < nlen; k++) buf[off - nlen + k] = needle[k];
                    if (nlen > 0 && off + len + nlen <= buf.Length)
                        for (int k = 0; k < nlen; k++) buf[off + len + k] = needle[k];

                    Span<T> span = buf.AsSpan(off, len);
                    ReadOnlySpan<T> ro = span;
                    ReadOnlySpan<T> nro = needle;

                    int expectedAbsent = nlen == 0 ? 0 : -1;
                    AssertEq(span.IndexOf(nro), expectedAbsent, $"{name}.IndexOfSpan absent len={len} nlen={nlen} off={off}");
                    AssertEq(ro.IndexOf(nro), expectedAbsent, $"{name}.IndexOfSpan(RO) absent len={len} nlen={nlen} off={off}");

                    if (nlen > 0 && nlen <= len)
                    {
                        int maxStart = len - nlen;
                        int[] starts = maxStart == 0 ? [0]
                            : maxStart < 16 ? [0, maxStart / 2, maxStart]
                            : [0, 1, 14, 15, 16, maxStart / 2, maxStart - 1, maxStart];

                        foreach (int at in starts)
                        {
                            if (at > maxStart) continue;
                            var saved = new T[nlen];
                            for (int k = 0; k < nlen; k++) { saved[k] = span[at + k]; span[at + k] = needle[k]; }

                            // Also test partial match earlier (first element matches, last differs) when possible.
                            AssertEq(span.IndexOf(nro), RefIndexOfSpan(ro, nro), $"{name}.IndexOfSpan at={at} len={len} nlen={nlen} off={off}");
                            AssertEq(ro.IndexOf(nro), RefIndexOfSpan(ro, nro), $"{name}.IndexOfSpan(RO) at={at} len={len} nlen={nlen} off={off}");

                            // Duplicate later match: leftmost (at) must win.
                            if (at + nlen < maxStart)
                            {
                                var saved2 = new T[nlen];
                                for (int k = 0; k < nlen; k++) { saved2[k] = span[maxStart + k]; span[maxStart + k] = needle[k]; }
                                AssertEq(span.IndexOf(nro), RefIndexOfSpan(ro, nro), $"{name}.IndexOfSpan dup({at},{maxStart}) len={len} nlen={nlen} off={off}");
                                for (int k = 0; k < nlen; k++) span[maxStart + k] = saved2[k];
                            }

                            for (int k = 0; k < nlen; k++) span[at + k] = saved[k];
                        }
                    }
                }
            }
        }

        // Large 4096-element needle tests (near start, crossing 16B boundary, middle, last possible, absent).
        var big = new T[4096 + 16];
        foreach (int nlen in new[] { 1, 2, 3, 7, 15, 16, 17, 33 })
        {
            var needle = new T[nlen];
            for (int k = 0; k < nlen; k++) needle[k] = makeNeedle(k);
            ReadOnlySpan<T> nro = needle;

            foreach (int off in new[] { 0, 1, 7, 15 })
            {
                for (int i = 0; i < big.Length; i++) big[i] = make(i % 19 + 1);
                var s = big.AsSpan(off, 4096);
                AssertEq(s.IndexOf(nro), -1, $"{name}.IndexOfSpan 4096 absent nlen={nlen} off={off}");

                int lastPos = 4096 - nlen;
                foreach (int at in new[] { 0, 14, 15, 16, 31, 2000, 3900, lastPos })
                {
                    var saved = new T[nlen];
                    for (int k = 0; k < nlen; k++) { saved[k] = s[at + k]; s[at + k] = needle[k]; }
                    AssertEq(s.IndexOf(nro), at, $"{name}.IndexOfSpan 4096 at={at} nlen={nlen} off={off}");
                    for (int k = 0; k < nlen; k++) s[at + k] = saved[k];
                }
            }
        }
    }

    static void TestAdversarialPatterns()
    {
        // All-same bytes except inner/last byte mismatch, forcing false positives on first/last char filter.
        var hay = new byte[128];
        Array.Fill(hay, (byte)'a');
        AssertEq(hay.AsSpan().IndexOf("abaa"u8), -1, "adv.byte.abaa absent");
        AssertEq(hay.AsSpan().IndexOf("aaab"u8), -1, "adv.byte.aaab absent");
        AssertEq(hay.AsSpan().IndexOf("baaa"u8), -1, "adv.byte.baaa absent");
        AssertEq(hay.AsSpan().IndexOf("aaaa"u8), 0, "adv.byte.aaaa at 0");
        AssertEq(hay.AsSpan().LastIndexOf((byte)'a'), 127, "adv.byte.last a");

        hay[15] = (byte)'b';
        AssertEq(hay.AsSpan().IndexOf("abaa"u8), 14, "adv.byte.abaa crossing 16B");
        hay[15] = (byte)'a';
        hay[125] = (byte)'b';
        AssertEq(hay.AsSpan().IndexOf("abaa"u8), 124, "adv.byte.abaa in tail");
        AssertEq(hay.AsSpan().IndexOf("aaab"u8), 122, "adv.byte.aaab in tail");

        // Same adversarial check for char spans (16-bit).
        var chars = new char[128];
        Array.Fill(chars, 'x');
        AssertEq(chars.AsSpan().IndexOf("xyxx".AsSpan()), -1, "adv.char.xyxx absent");
        AssertEq(chars.AsSpan().IndexOf("xxxy".AsSpan()), -1, "adv.char.xxxy absent");
        chars[8] = 'y';
        AssertEq(chars.AsSpan().IndexOf("xyxx".AsSpan()), 7, "adv.char.xyxx crossing 16B");
        chars[8] = 'x';
        chars[126] = 'y';
        AssertEq(chars.AsSpan().IndexOf("xyxx".AsSpan()), -1, "adv.char.xyxx clipped at end");
        AssertEq(chars.AsSpan().IndexOf("xxyx".AsSpan()), 124, "adv.char.xxyx at last pos");
        AssertEq(chars.AsSpan().LastIndexOf('y'), 126, "adv.char.last y");
        chars[126] = 'x';
        chars[125] = 'y';
        AssertEq(chars.AsSpan().IndexOf("xyxx".AsSpan()), 124, "adv.char.xyxx in tail");
        AssertEq(chars.AsSpan().LastIndexOf('y'), 125, "adv.char.last y 125");
    }

    static void TestUnalignedPointers()
    {
        // Truly unaligned pointers via MemoryMarshal.Cast<byte, T> starting at odd byte offsets.
        var raw = new byte[512];
        var rawNeedle = new byte[64];

        for (int byteOff = 1; byteOff <= 7; byteOff += 2)
        {
            // Unaligned chars (odd address: (uintptr_t)p & 1 == 1)
            for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i % 11 + 1);
            Span<char> uc = MemoryMarshal.Cast<byte, char>(raw.AsSpan(byteOff, 200));
            for (int i = 0; i < uc.Length; i++) uc[i] = (char)('a' + i % 17);
            uc[3] = '\u4321';
            uc[97] = '\u4321';
            AssertEq(uc.LastIndexOf('\u4321'), 97, $"unaligned.char.LastIndexOf off={byteOff}");
            AssertEq(uc.Slice(0, 50).LastIndexOf('\u4321'), 3, $"unaligned.char.LastIndexOf slice off={byteOff}");
            AssertEq(uc.Slice(4, 90).LastIndexOf('\u4321'), -1, $"unaligned.char.LastIndexOf absent off={byteOff}");

            // Unaligned needle + unaligned haystack
            Span<char> un = MemoryMarshal.Cast<byte, char>(rawNeedle.AsSpan(1, 10));
            for (int k = 0; k < un.Length; k++) un[k] = (char)('\u1000' + k);
            for (int k = 0; k < un.Length; k++) uc[80 + k] = un[k];
            AssertEq(uc.IndexOf(un), 80, $"unaligned.char.IndexOfSpan off={byteOff}");

            // Unaligned ints
            Span<int> ui = MemoryMarshal.Cast<byte, int>(raw.AsSpan(byteOff, 240));
            for (int i = 0; i < ui.Length; i++) ui[i] = i * 3 + 1;
            ui[2] = 0x55667788;
            ui[55] = 0x55667788;
            AssertEq(ui.LastIndexOf(0x55667788), 55, $"unaligned.int.LastIndexOf off={byteOff}");
            Span<int> uin = MemoryMarshal.Cast<byte, int>(rawNeedle.AsSpan(byteOff, 16));
            uin[0] = 701; uin[1] = 702; uin[2] = 703; uin[3] = 704;
            ui[40] = 701; ui[41] = 702; ui[42] = 703; ui[43] = 704;
            AssertEq(ui.IndexOf(uin), 40, $"unaligned.int.IndexOfSpan off={byteOff}");

            // Unaligned longs
            Span<long> ul = MemoryMarshal.Cast<byte, long>(raw.AsSpan(byteOff, 256));
            for (int i = 0; i < ul.Length; i++) ul[i] = i * 1000000L + 7;
            ul[1] = 0x1122334455667788L;
            ul[29] = 0x1122334455667788L;
            AssertEq(ul.LastIndexOf(0x1122334455667788L), 29, $"unaligned.long.LastIndexOf off={byteOff}");
            Span<long> uln = MemoryMarshal.Cast<byte, long>(rawNeedle.AsSpan(byteOff, 24));
            uln[0] = 9001L; uln[1] = 9002L; uln[2] = 9003L;
            ul[20] = 9001L; ul[21] = 9002L; ul[22] = 9003L;
            AssertEq(ul.IndexOf(uln), 20, $"unaligned.long.IndexOfSpan off={byteOff}");
        }
    }

    static void Main()
    {
        TestElementLastIndexOf("byte", i => (byte)i, (byte)250, (byte)251);
        TestElementLastIndexOf("sbyte", i => (sbyte)i, (sbyte)-50, (sbyte)-51);
        TestElementLastIndexOf("char", i => (char)('a' + i), '\u2029', '\u2028');
        TestElementLastIndexOf("short", i => (short)(i * 10), (short)-12345, (short)-12346);
        TestElementLastIndexOf("ushort", i => (ushort)(i * 10), (ushort)54321, (ushort)54322);
        TestElementLastIndexOf("int", i => i * 1000, 9876543, 9876544);
        TestElementLastIndexOf("uint", i => (uint)i * 1000u, 0xCAFEBABEu, 0xCAFEBABFu);
        TestElementLastIndexOf("long", i => i * 1000000000L, 0x123456789ABCDEF0L, 0x123456789ABCDEF1L);
        TestElementLastIndexOf("ulong", i => (ulong)i * 1000000000UL, 0xFEDCBA9876543210UL, 0xFEDCBA9876543211UL);
        TestElementLastIndexOf("EByte", i => (EByte)(i % 3 + 1), EByte.Z, EByte.A);
        TestElementLastIndexOf("EShort", i => (EShort)(i % 3 + 100), EShort.Z, EShort.A);
        TestElementLastIndexOf("EInt", i => (EInt)(i % 3 + 1000), EInt.Z, EInt.A);
        TestElementLastIndexOf("ELong", i => (ELong)((i % 3 + 1) * 10000000000L), ELong.Z, ELong.A);
        TestElementLastIndexOf("nint", i => (nint)(i * 100), (nint)7777777, (nint)7777778);
        TestElementLastIndexOf("BigStruct", i => new BigStruct(i, i + 1, i + 2), new BigStruct(999, 888, 777), new BigStruct(1, 2, 3));

        // bool (only 2 values: false/true)
        var bools = new bool[67];
        AssertEq(bools.AsSpan(3, 40).LastIndexOf(true), -1, "bool.LastIndexOf absent");
        bools[5] = true; bools[39] = true; bools[43] = true;
        AssertEq(bools.AsSpan(3, 40).LastIndexOf(true), 36, "bool.LastIndexOf dup");
        AssertEq(bools.AsSpan(3, 40).IndexOf(new[] { true, false, false }.AsSpan()), 2, "bool.IndexOfSpan");

        TestSpanIndexOf("byte", i => (byte)i, k => (byte)(200 + k));
        TestSpanIndexOf("char", i => (char)('a' + i), k => (char)('\u3000' + k));
        TestSpanIndexOf("int", i => i * 100, k => 900000 + k);
        TestSpanIndexOf("long", i => i * 1000000000L, k => 900000000000L + k);
        TestSpanIndexOf("BigStruct", i => new BigStruct(i, i + 1, i + 2), k => new BigStruct(5000 + k, 6000 + k, 7000 + k));

        TestAdversarialPatterns();
        TestUnalignedPointers();

        // Empty / null-pointer spans (default Span<T> / ReadOnlySpan<T>)
        Span<byte> emptyB = default;
        ReadOnlySpan<byte> emptyRoB = default;
        AssertEq(emptyB.LastIndexOf((byte)1), -1, "default.byte.LastIndexOf");
        AssertEq(emptyRoB.LastIndexOf((byte)1), -1, "default.robyte.LastIndexOf");
        AssertEq(emptyB.IndexOf(emptyRoB), 0, "default.byte.IndexOf(empty)");
        AssertEq(emptyRoB.IndexOf("ab"u8), -1, "default.byte.IndexOf(nonempty)");
        AssertEq("abc"u8.IndexOf(emptyRoB), 0, "nonempty.byte.IndexOf(default)");
        AssertEq(default(ReadOnlySpan<char>).LastIndexOf('a'), -1, "default.char.LastIndexOf");
        AssertEq(default(ReadOnlySpan<int>).IndexOf(default(ReadOnlySpan<int>)), 0, "default.int.IndexOf(empty)");
        AssertEq(default(ReadOnlySpan<long>).LastIndexOf(42L), -1, "default.long.LastIndexOf");

        // Writable Span<T> needle overload
        Span<byte> wHay = new byte[] { 10, 20, 30, 40, 50 };
        Span<byte> wNeedle = new byte[] { 30, 40 };
        AssertEq(wHay.IndexOf((ReadOnlySpan<byte>)wNeedle), 2, "writable.Span.IndexOf");

        Console.WriteLine($"checks={s_checks} failures={s_failures}");
    }
}
