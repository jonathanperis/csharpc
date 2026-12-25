using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

static int CheckReplaceException(Action action)
{
    try
    {
        action();
        return 0;
    }
    catch (ArgumentException ex)
    {
        Console.WriteLine($"EXC:{ex.ParamName ?? "-"}:{ex.Message}");
        return 1;
    }
}

// 1. Exhaustive CommonPrefixLength + Replace (in-place and out-of-place) across lengths 0..67 and offsets 0..15.
int cplSum = 0;
int repSum = 0;

for (int len = 0; len <= 67; len++)
{
    var aBytes = new byte[len + 16];
    var bBytes = new byte[len + 16];
    var dBytes = new byte[len + 16];
    for (int i = 0; i < aBytes.Length; i++) aBytes[i] = bBytes[i] = (byte)((i * 7 + 3) % 251);

    int off = len % 16;
    // Full match (different backing arrays).
    cplSum += aBytes.AsSpan(off, len).CommonPrefixLength(bBytes.AsSpan(off, len));
    // Same backing span.
    cplSum += aBytes.AsSpan(off, len).CommonPrefixLength(aBytes.AsSpan(off, len));
    // Mismatch at boundary positions.
    foreach (int pos in new[] { 0, 1, 7, 15, 16, 31, 32, 63, len - 1 })
    {
        if (pos >= 0 && pos < len)
        {
            bBytes[off + pos] ^= 1;
            int got = aBytes.AsSpan(off, len).CommonPrefixLength(bBytes.AsSpan(off, len));
            if (got != pos) Console.WriteLine($"MISMATCH byte len={len} pos={pos} got={got}");
            cplSum += got;
            bBytes[off + pos] ^= 1;
        }
    }

    // Replace bytes out-of-place and in-place (with old == new too).
    var src = aBytes.AsSpan(off, len);
    var dst = dBytes.AsSpan(off, len);
    byte oldB = len > 0 ? src[len / 2] : (byte)5;
    byte newB = (byte)(oldB ^ 0x5A);
    MemoryExtensions.Replace<byte>(src, dst, oldB, newB);
    for (int i = 0; i < len; i++)
    {
        byte expected = src[i] == oldB ? newB : src[i];
        if (dst[i] != expected) Console.WriteLine($"MISMATCH rep-oop byte len={len} i={i}");
        repSum += dst[i];
    }
    MemoryExtensions.Replace<byte>(src, dst, oldB, oldB);
    for (int i = 0; i < len; i++) repSum += dst[i];
    dst.Replace(oldB, newB);
    dst.Replace(newB, newB);
    for (int i = 0; i < len; i++) repSum += dst[i];
}

// 2. char / ushort / int / uint / long / ulong / sbyte / short / nint / nuint.
{
    int len = 67;
    var c1 = new char[len + 8];
    var c2 = new char[len + 8];
    var cd = new char[len + 8];
    for (int i = 0; i < c1.Length; i++) c1[i] = c2[i] = (char)('a' + (i % 26));
    c2[3 + 17] = 'Z';
    Console.WriteLine($"char cpl={c1.AsSpan(3, len).CommonPrefixLength(c2.AsSpan(3, len))}");
    Console.WriteLine($"char cpl null={c1.AsSpan(3, len).CommonPrefixLength(c2.AsSpan(3, len), null)}");
    Console.WriteLine($"char cpl ci={c1.AsSpan(3, len).CommonPrefixLength(c2.AsSpan(3, len), new FoldCharComparer())}");
    c1[3 + 17] = 'a';
    MemoryExtensions.Replace<char>(c1.AsSpan(3, len), cd.AsSpan(1, len), 'a', 'Q');
    cd.AsSpan(1, len).Replace('Q', 'a');
    Console.WriteLine($"char rep ok={c1.AsSpan(3, len).SequenceEqual(cd.AsSpan(1, len))}");

    var i1 = new int[len];
    var i2 = new int[len];
    var id = new int[len];
    for (int i = 0; i < len; i++) i1[i] = i2[i] = i * 3 - 50;
    i2[0] = 9999;
    Console.WriteLine($"int cpl0={i1.AsSpan().CommonPrefixLength(i2)}");
    i2[0] = i1[0];
    i2[15] = 9999;
    Console.WriteLine($"int cpl15={i1.AsSpan().CommonPrefixLength(i2)}");
    i2[15] = i1[15];
    i2[len - 1] = 9999;
    Console.WriteLine($"int cplLast={i1.AsSpan().CommonPrefixLength(i2)}");
    MemoryExtensions.Replace<int>(i1, id, i1[17], -999);
    int replacedCount = 0;
    for (int i = 0; i < len; i++) if (id[i] == -999) replacedCount++;
    id.AsSpan().Replace(-999, i1[17]);
    Console.WriteLine($"int rep count={replacedCount} ok={i1.AsSpan().SequenceEqual(id)}");

    var l1 = new long[len];
    var l2 = new long[len];
    var ld = new long[len];
    for (int i = 0; i < len; i++) l1[i] = l2[i] = (long)i * 0x100000003L;
    l2[33] = -1L;
    Console.WriteLine($"long cpl={l1.AsSpan().CommonPrefixLength(l2)}");
    MemoryExtensions.Replace<long>(l1, ld, l1[33], 42L);
    ld.AsSpan().Replace(42L, l1[33]);
    Console.WriteLine($"long rep ok={l1.AsSpan().SequenceEqual(ld)}");

    var sb1 = new sbyte[40]; var sb2 = new sbyte[40];
    for (int i = 0; i < 40; i++) sb1[i] = sb2[i] = (sbyte)(i - 20);
    sb2[25] = 127;
    sb1.AsSpan().Replace((sbyte)-1, (sbyte)99);
    Console.WriteLine($"sbyte cpl={sb1.AsSpan().CommonPrefixLength(sb2)} rep={sb1[19]}");

    var sh1 = new short[40]; var sh2 = new short[40];
    for (int i = 0; i < 40; i++) sh1[i] = sh2[i] = (short)(i * 2 - 10);
    sh2[20] = 3000;
    sh1.AsSpan().Replace((short)-10, (short)777);
    Console.WriteLine($"short cpl={sh1.AsSpan().CommonPrefixLength(sh2)} rep={sh1[0]}");

    var ui1 = new uint[40]; var ui2 = new uint[40];
    for (int i = 0; i < 40; i++) ui1[i] = ui2[i] = (uint)i + 100u;
    ui2[19] = 999u;
    ui1.AsSpan().Replace(105u, 888u);
    Console.WriteLine($"uint cpl={ui1.AsSpan().CommonPrefixLength(ui2)} rep={ui1[5]}");

    var ul1 = new ulong[40]; var ul2 = new ulong[40];
    for (int i = 0; i < 40; i++) ul1[i] = ul2[i] = (ulong)i * 7UL;
    ul2[18] = 999UL;
    ul1.AsSpan().Replace(21UL, 555UL);
    Console.WriteLine($"ulong cpl={ul1.AsSpan().CommonPrefixLength(ul2)} rep={ul1[3]}");

    var np1 = new nint[20]; var np2 = new nint[20];
    for (int i = 0; i < 20; i++) np1[i] = np2[i] = i + 1;
    np2[12] = -99;
    Console.WriteLine($"nint cpl={np1.AsSpan().CommonPrefixLength(np2)}");
    var nup1 = new nuint[20]; var nup2 = new nuint[20];
    for (int i = 0; i < 20; i++) nup1[i] = nup2[i] = (nuint)(i + 1);
    nup2[11] = 99;
    Console.WriteLine($"nuint cpl={nup1.AsSpan().CommonPrefixLength(nup2)}");
}

// 3. Enums (byte / short / int / long).
{
    EB[] eb1 = [EB.A, EB.B, EB.C]; EB[] eb2 = [EB.A, EB.B, EB.A];
    ES[] es1 = [ES.A, ES.B, ES.C]; ES[] es2 = [ES.A, ES.B, ES.A];
    EI[] ei1 = [EI.A, EI.B, EI.C]; EI[] ei2 = [EI.A, EI.B, EI.A];
    EL[] el1 = [EL.A, EL.B, EL.C]; EL[] el2 = [EL.A, EL.B, EL.A];
    Console.WriteLine($"enums cpl={eb1.AsSpan().CommonPrefixLength(eb2)},{es1.AsSpan().CommonPrefixLength(es2)},{ei1.AsSpan().CommonPrefixLength(ei2)},{el1.AsSpan().CommonPrefixLength(el2)}");
}

// 4. Non-canonical bool (matches .NET 11 bitwise behavior) and canonical bool[40] SIMD path.
{
    byte[] raw1 = [1, 1, 2, 0];
    byte[] raw2 = [1, 2, 1, 0];
    bool[] b1 = new bool[4];
    bool[] b2 = new bool[4];
    raw1.AsSpan().CopyTo(MemoryMarshal.AsBytes(b1.AsSpan()));
    raw2.AsSpan().CopyTo(MemoryMarshal.AsBytes(b2.AsSpan()));
    Console.WriteLine($"bool cpl={b1.AsSpan().CommonPrefixLength(b2)}");
    b1.AsSpan().Replace(true, false);
    var outBytes = MemoryMarshal.AsBytes(b1.AsSpan());
    Console.WriteLine($"bool rep={outBytes[0]},{outBytes[1]},{outBytes[2]},{outBytes[3]}");

    bool[] bc1 = new bool[40];
    bool[] bc2 = new bool[40];
    for (int i = 0; i < 40; i++) bc1[i] = bc2[i] = (i % 3) == 0;
    bc2[29] = !bc2[29];
    Console.WriteLine($"bool40 cpl={bc1.AsSpan().CommonPrefixLength(bc2)}");
    bc1.AsSpan().Replace(true, false);
    int trueCount = 0;
    for (int i = 0; i < 40; i++) if (bc1[i]) trueCount++;
    Console.WriteLine($"bool40 rep true={trueCount}");
}

// 5. Floating point (-0.0 == +0.0, NaN == NaN).
{
    double[] d1 = [1.0, -0.0, double.NaN, 2.0];
    double[] d2 = [1.0, +0.0, double.NaN, 3.0];
    Console.WriteLine($"double cpl={d1.AsSpan().CommonPrefixLength(d2)}");
    var dr = (double[])d1.Clone();
    dr.AsSpan().Replace(+0.0, 9.0);
    Console.WriteLine($"double rep0={dr[0]},{dr[1]},{dr[2]},{dr[3]}");
    dr = (double[])d1.Clone();
    dr.AsSpan().Replace(double.NaN, 7.0);
    Console.WriteLine($"double repNaN={dr[0]},{dr[1]},{dr[2]},{dr[3]}");

    float[] f1 = [1.0f, -0.0f, float.NaN, 2.0f];
    float[] f2 = [1.0f, +0.0f, float.NaN, 3.0f];
    Console.WriteLine($"float cpl={f1.AsSpan().CommonPrefixLength(f2)}");
    var fr = (float[])f1.Clone();
    fr.AsSpan().Replace(+0.0f, 9.0f);
    Console.WriteLine($"float rep0={fr[0]},{fr[1]},{fr[2]},{fr[3]}");
    fr = (float[])f1.Clone();
    fr.AsSpan().Replace(float.NaN, 7.0f);
    Console.WriteLine($"float repNaN={fr[0]},{fr[1]},{fr[2]},{fr[3]}");
}

// 6. Strings & custom IEquatable<T> struct.
{
    string[] s1 = ["aa", new string("ab".ToCharArray()), "cc"];
    string[] s2 = ["aa", "ab", "dd"];
    Console.WriteLine($"string cpl={s1.AsSpan().CommonPrefixLength(s2)}");
    s1.AsSpan().Replace("ab", "ZZ");
    Console.WriteLine($"string rep={s1[0]},{s1[1]},{s1[2]}");

    Pair[] p1 = [new(1, 10), new(2, 20), new(3, 30)];
    Pair[] p2 = [new(1, 99), new(2, 88), new(4, 30)];
    Console.WriteLine($"struct cpl={p1.AsSpan().CommonPrefixLength(p2)}");
    p1.AsSpan().Replace(new(2, 0), new(9, 9));
    Console.WriteLine($"struct rep={p1[0].A}:{p1[0].B},{p1[1].A}:{p1[1].B},{p1[2].A}:{p1[2].B}");
}

// 7. Overlapping & length-check semantics for Replace(source, destination, old, new).
{
    var buf = new byte[48];
    for (int i = 0; i < buf.Length; i++) buf[i] = (byte)(i % 5);
    MemoryExtensions.Replace<byte>(buf.AsSpan(0, 6), buf.AsSpan(0, 6), 1, 9);
    Console.WriteLine($"same eq={buf[1]}");
    MemoryExtensions.Replace<byte>(buf.AsSpan(0, 6), buf.AsSpan(0, 10), 2, 8);
    Console.WriteLine($"same longer={buf[2]}");
    MemoryExtensions.Replace<byte>(buf.AsSpan(0, 6), buf.AsSpan(6, 6), 3, 7);
    Console.WriteLine($"adjacent={buf[9]}");
    int excCount = 0;
    excCount += CheckReplaceException(() => MemoryExtensions.Replace<byte>(buf.AsSpan(2, 6), buf.AsSpan(0, 6), 1, 9));
    excCount += CheckReplaceException(() => MemoryExtensions.Replace<byte>(buf.AsSpan(0, 6), buf.AsSpan(2, 6), 1, 9));
    excCount += CheckReplaceException(() => MemoryExtensions.Replace<byte>(buf.AsSpan(0, 6), buf.AsSpan(2, 6), 1, 1));
    excCount += CheckReplaceException(() => MemoryExtensions.Replace<byte>(buf.AsSpan(8, 6), buf.AsSpan(0, 10), 1, 9));
    excCount += CheckReplaceException(() => MemoryExtensions.Replace<byte>(buf.AsSpan(0, 4), buf.AsSpan(1, 3), 1, 2));
    excCount += CheckReplaceException(() =>
    {
        var ss = new[] { "a", "b", "c", "d" };
        MemoryExtensions.Replace<string>(ss.AsSpan(0, 3), ss.AsSpan(1, 3), "a", "z");
    });
    Console.WriteLine($"excCount={excCount}");
}

Console.WriteLine($"sums cpl={cplSum} rep={repSum}");

// 8. SequenceCompareTo (byte, char) and string.CompareOrdinal across lengths 0..67, offsets 0..15, high/low byte diffs.
{
    int cmpSum = 0;
    for (int len = 0; len <= 67; len++)
    {
        var aB = new byte[len + 16];
        var bB = new byte[len + 16];
        var aC = new char[len + 16];
        var bC = new char[len + 16];
        for (int i = 0; i < aB.Length; i++)
        {
            aB[i] = bB[i] = (byte)((i * 11 + 5) % 251);
            aC[i] = bC[i] = (char)(0x0200 + ((i * 17 + 3) % 200));
        }
        int off = len % 16;
        // Equal prefixes with different lengths.
        if (len > 0)
        {
            cmpSum += aB.AsSpan(off, len).SequenceCompareTo(bB.AsSpan(off, len - 1));
            cmpSum += aB.AsSpan(off, len - 1).SequenceCompareTo(bB.AsSpan(off, len));
            cmpSum += aC.AsSpan(off, len).SequenceCompareTo(bC.AsSpan(off, len - 1));
            cmpSum += string.CompareOrdinal(new string(aC, off, len - 1), new string(bC, off, len));
        }
        // Same backing span.
        cmpSum += aB.AsSpan(off, len).SequenceCompareTo(aB.AsSpan(off, len));
        cmpSum += aC.AsSpan(off, len).SequenceCompareTo(aC.AsSpan(off, len));
        foreach (int pos in new[] { 0, 1, 7, 15, 16, 31, 32, 63, len - 1 })
        {
            if (pos >= 0 && pos < len)
            {
                // Byte < and >.
                byte origB = bB[off + pos];
                bB[off + pos] = (byte)(origB ^ 1);
                cmpSum += Math.Sign(aB.AsSpan(off, len).SequenceCompareTo(bB.AsSpan(off, len))) * (pos + 1);
                cmpSum += Math.Sign(bB.AsSpan(off, len).SequenceCompareTo(aB.AsSpan(off, len))) * (pos + 2);
                bB[off + pos] = origB;
                // Char low-byte and high-byte diffs.
                char origC = bC[off + pos];
                bC[off + pos] = (char)(origC ^ 0x0001);
                cmpSum += aC.AsSpan(off, len).SequenceCompareTo(bC.AsSpan(off, len));
                bC[off + pos] = (char)(origC ^ 0x0100);
                cmpSum += aC.AsSpan(off, len).SequenceCompareTo(bC.AsSpan(off, len));
                cmpSum += aC.AsSpan(off, len).CompareTo(bC.AsSpan(off, len), StringComparison.Ordinal);
                bC[off + pos] = origC;
            }
        }
    }
    Console.WriteLine($"seqcmp sum={cmpSum}");
}

// 9. IndexOfAnyInRange, IndexOfAnyExceptInRange, ContainsAnyInRange/ExceptInRange, and range SearchValues.
{
    int rangeSum = 0;
    for (int len = 0; len <= 67; len++)
    {
        int off = len % 16;
        var b = new byte[len + 16];
        for (int i = 0; i < b.Length; i++) b[i] = (byte)(i % 200);
        var sp = b.AsSpan(off, len);
        rangeSum += sp.IndexOfAnyInRange((byte)210, (byte)220);
        rangeSum += sp.IndexOfAnyExceptInRange((byte)0, (byte)255);
        rangeSum += sp.IndexOfAnyInRange((byte)0, (byte)255);
        rangeSum += sp.IndexOfAnyInRange((byte)200, (byte)10); // low > high
        rangeSum += sp.IndexOfAnyExceptInRange((byte)200, (byte)10); // low > high
        foreach (int pos in new[] { 0, 1, 7, 15, 16, 31, 32, 63, len - 1 })
        {
            if (pos >= 0 && pos < len)
            {
                byte orig = b[off + pos];
                b[off + pos] = 253;
                int got = sp.IndexOfAnyInRange((byte)252, (byte)254);
                if (got != pos) Console.WriteLine($"RANGE-ERR u8 len={len} pos={pos} got={got}");
                rangeSum += got;
                b[off + pos] = orig;
            }
        }
        if (len > 0)
        {
            var fill = new byte[len + 16];
            Array.Fill(fill, (byte)'a');
            var fsp = fill.AsSpan(off, len);
            int target = len / 2;
            fill[off + target] = (byte)'9';
            int ex = fsp.IndexOfAnyExceptInRange((byte)'a', (byte)'z');
            if (ex != target) Console.WriteLine($"EXRANGE-ERR u8 len={len} ex={ex} exp={target}");
            rangeSum += ex;
        }
    }

    var svB = SearchValues.Create([(byte)252, (byte)253, (byte)254]);
    var svData = new byte[128];
    for (int i = 0; i < svData.Length; i++) svData[i] = (byte)(i % 200);
    svData[97] = 253;
    Console.WriteLine($"sv byte={svData.AsSpan().IndexOfAny(svB)} {svData.AsSpan().ContainsAnyInRange((byte)252, (byte)254)} {svData.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)255)}");

    var svC = SearchValues.Create("0123456789");
    var cData = (new string('a', 45) + "7" + new string('z', 20)).ToCharArray();
    Console.WriteLine($"sv char={cData.AsSpan().IndexOfAny(svC)} {cData.AsSpan().IndexOfAnyInRange('0', '9')} {cData.AsSpan().IndexOfAnyExceptInRange('a', 'z')}");

    sbyte[] sb = [-20, -10, -6, 0, 4, 10, 20];
    var sbPad = new sbyte[40];
    Array.Fill(sbPad, (sbyte)-120);
    sbPad[23] = -2;
    Console.WriteLine($"sbyte rng={sb.AsSpan().IndexOfAnyInRange((sbyte)-5, (sbyte)3)} {sbPad.AsSpan().IndexOfAnyInRange((sbyte)-5, (sbyte)3)} {sbPad.AsSpan().IndexOfAnyInRange(sbyte.MinValue, sbyte.MaxValue)}");

    short[] sh = new short[40];
    Array.Fill(sh, (short)-50);
    sh[19] = 5;
    Console.WriteLine($"short rng={sh.AsSpan().IndexOfAnyInRange((short)-10, (short)10)} {sh.AsSpan().IndexOfAnyExceptInRange((short)-50, (short)-50)}");

    ushort[] us = new ushort[40];
    Array.Fill(us, (ushort)1000);
    us[31] = 50000;
    Console.WriteLine($"ushort rng={us.AsSpan().IndexOfAnyInRange((ushort)40000, (ushort)60000)} {us.AsSpan().IndexOfAnyInRange((ushort)1000, (ushort)1000)}");

    int[] ia = new int[40];
    Array.Fill(ia, -500);
    ia[27] = -10;
    Console.WriteLine($"int rng={ia.AsSpan().IndexOfAnyInRange(-100, 50)} {ia.AsSpan().IndexOfAnyInRange(int.MinValue, int.MaxValue)} {ia.AsSpan().IndexOfAnyExceptInRange(int.MinValue, int.MaxValue)}");

    uint[] ua = new uint[40];
    Array.Fill(ua, 10u);
    ua[22] = 0xFFFFFF00u;
    Console.WriteLine($"uint rng={ua.AsSpan().IndexOfAnyInRange(0xFFFF0000u, uint.MaxValue)} {ua.AsSpan().IndexOfAnyInRange(100u, 5u)} {ua.AsSpan().IndexOfAnyExceptInRange(100u, 5u)}");

    double[] da = [double.NaN, -5.0, -0.0, 2.0, 10.0];
    Console.WriteLine($"double rng={da.AsSpan().IndexOfAnyInRange(-1.0, 1.0)} {da.AsSpan().IndexOfAnyExceptInRange(double.NaN, 10.0)}");
    Console.WriteLine($"range sum={rangeSum}");
}

enum EB : byte { A, B, C }
enum ES : short { A, B, C }
enum EI : int { A, B, C }
enum EL : long { A, B, C }
readonly struct Pair(int a, int b) : IEquatable<Pair>
{
    public readonly int A = a, B = b;
    public bool Equals(Pair other) => A == other.A;
    public override bool Equals(object? obj) => obj is Pair o && Equals(o);
    public override int GetHashCode() => A;
}
sealed class FoldCharComparer : IEqualityComparer<char>
{
    public bool Equals(char x, char y) => char.ToLowerInvariant(x) == char.ToLowerInvariant(y);
    public int GetHashCode(char obj) => char.ToLowerInvariant(obj);
}
