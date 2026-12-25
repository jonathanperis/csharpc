using System;
using System.Collections.Generic;

class Program
{
    static int Main()
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        int[] lengths = [0, 1, 2, 3, 7, 8, 9, 15, 16, 17, 31, 32, 33, 64, 65];
        int ok = 0;

        foreach (int len in lengths)
        {
            char[] lo = new char[len];
            char[] hi = new char[len];
            for (int i = 0; i < len; i++)
            {
                char c = (char)('a' + (i % 26));
                lo[i] = c;
                hi[i] = (i & 1) == 0 ? (char)(c - 32) : c;
            }
            string sLo = new string(lo);
            string sHi = new string(hi);
            if (!cmp.Equals(sLo, sHi) || cmp.GetHashCode(sLo) != cmp.GetHashCode(sHi))
                return 10 + len;
            if (!string.Equals(sLo, sHi, StringComparison.OrdinalIgnoreCase))
                return 100 + len;
            if (string.Compare(sLo, sHi, StringComparison.OrdinalIgnoreCase) != 0)
                return 200 + len;
            if (sLo.AsSpan().CompareTo(sHi.AsSpan(), StringComparison.OrdinalIgnoreCase) != 0)
                return 300 + len;

            var dict = new Dictionary<string, int>(cmp) { [sLo] = len + 7 };
            var alt = dict.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!dict.TryGetValue(sHi, out int v1) || v1 != len + 7)
                return 400 + len;
            if (!alt.TryGetValue(sHi.AsSpan(), out int v2) || v2 != len + 7)
                return 500 + len;

            // ToLowerInvariant / ToUpperInvariant on ASCII spans
            char[] dstLo = new char[len];
            char[] dstHi = new char[len];
            if (sHi.AsSpan().ToLowerInvariant(dstLo) != len) return 600 + len;
            if (sLo.AsSpan().ToUpperInvariant(dstHi) != len) return 700 + len;
            for (int i = 0; i < len; i++)
            {
                if (dstLo[i] != lo[i]) return 800 + len;
                if (dstHi[i] != (char)(lo[i] - 32)) return 900 + len;
            }

            if (len > 0)
            {
                char[] diff = (char[])hi.Clone();
                diff[len - 1] = diff[len - 1] == 'z' || diff[len - 1] == 'Z' ? '0' : (char)(diff[len - 1] + 1);
                string sDiff = new string(diff);
                if (cmp.Equals(sLo, sDiff) || string.Equals(sLo, sDiff, StringComparison.OrdinalIgnoreCase))
                    return 1000 + len;
                if (Math.Sign(string.Compare(sLo, sDiff, StringComparison.OrdinalIgnoreCase)) == 0)
                    return 1100 + len;
                ok++;
            }
            else ok++;
        }

        // ASCII boundary chars around 'A'/'Z'/'a'/'z'
        string boundsA = "`az{@AZ[\0\x7F`az{@AZ[\0\x7F";
        string boundsB = "`AZ{@az[\0\x7F`AZ{@az[\0\x7F";
        Console.WriteLine($"bounds_eq={cmp.Equals(boundsA, boundsB)} hash_eq={cmp.GetHashCode(boundsA) == cmp.GetHashCode(boundsB)}");
        Console.WriteLine($"bracket_brace={cmp.Equals("[[[[[[[[[[", "{{{{{{{{{{")} at_grave={cmp.Equals("@@@@@@@@@@", "``````````")}");

        // Non-ASCII at index 0, 1, middle, odd-end, even-end
        string[] uLo =
        [
            "\u00E9abcdef", "a\u00E9bcdef", "abcd\u00E9efghijklmn",
            "abcdefgh\u00E9", "abcdefghi\u00E9",
            "0123456789abcdef\u00E90123456789",
            "0123456789abcde\u00E90123456789"
        ];
        string[] uHi =
        [
            "\u00C9ABCDEF", "A\u00C9BCDEF", "ABCD\u00C9EFGHIJKLMN",
            "ABCDEFGH\u00C9", "ABCDEFGHI\u00C9",
            "0123456789ABCDEF\u00C90123456789",
            "0123456789ABCDE\u00C90123456789"
        ];
        int uOk = 0;
        for (int i = 0; i < uLo.Length; i++)
        {
            if (cmp.Equals(uLo[i], uHi[i])
                && cmp.GetHashCode(uLo[i]) == cmp.GetHashCode(uHi[i])
                && string.Equals(uLo[i], uHi[i], StringComparison.OrdinalIgnoreCase)
                && string.Compare(uLo[i], uHi[i], StringComparison.OrdinalIgnoreCase) == 0)
                uOk++;
        }
        Console.WriteLine($"unicode_ok={uOk}/{uLo.Length}");

        // U+017F (long s) must not fold to 's'/'S'
        Console.WriteLine($"long_s_eq_s={cmp.Equals("\u017F", "s")} long_s_eq_S={cmp.Equals("\u017F", "S")} long_s_pad={cmp.Equals("0123456789abcdef\u017F", "0123456789abcdefS")} long_s_cmp={Math.Sign(string.Compare("\u017F", "S", StringComparison.OrdinalIgnoreCase))}");

        // Deseret supplementary pair (U+10400 vs U+10428) including boundaries across 8 and 16 chars
        string[] dLo = ["\uD801\uDC28", "a\uD801\uDC28", "0123456\uD801\uDC28x", "0123456789abcde\uD801\uDC28xyz"];
        string[] dHi = ["\uD801\uDC00", "A\uD801\uDC00", "0123456\uD801\uDC00X", "0123456789ABCDE\uD801\uDC00XYZ"];
        int dOk = 0;
        for (int i = 0; i < dLo.Length; i++)
        {
            if (cmp.Equals(dLo[i], dHi[i])
                && cmp.GetHashCode(dLo[i]) == cmp.GetHashCode(dHi[i])
                && string.Equals(dLo[i], dHi[i], StringComparison.OrdinalIgnoreCase)
                && string.Compare(dLo[i], dHi[i], StringComparison.OrdinalIgnoreCase) == 0)
                dOk++;
        }
        Console.WriteLine($"deseret_ok={dOk}/{dLo.Length}");

        // Lone surrogates
        string loneA = "0123456789abcdef\uD801x";
        string loneB = "0123456789ABCDEF\uD801X";
        Console.WriteLine($"lone_eq={cmp.Equals(loneA, loneB)} lone_hash={cmp.GetHashCode(loneA) == cmp.GetHashCode(loneB)}");

        // Constant ASCII comparison path (EqualsAsciiIgnoreCase)
        string c1 = "Content-Encoding";
        string c2 = "content-encoding";
        string c3 = "Content-Encodin\u017F";
        string c4 = "X-Short";
        Console.WriteLine($"const_eq={string.Equals(c1, "content-encoding", StringComparison.OrdinalIgnoreCase)} const_eq2={string.Equals(c2, "CONTENT-ENCODING", StringComparison.OrdinalIgnoreCase)} const_nonascii={string.Equals(c3, "content-encoding", StringComparison.OrdinalIgnoreCase)} const_short={string.Equals(c4, "x-short", StringComparison.OrdinalIgnoreCase)}");

        // ToLowerInvariant / ToUpperInvariant mixed non-ASCII, short destination, overlap
        string mixed = "AbC\u00C9def0123456789XYZ\u00E9!";
        char[] mLo = new char[mixed.Length];
        char[] mHi = new char[mixed.Length];
        int nl = mixed.AsSpan().ToLowerInvariant(mLo);
        int nu = mixed.AsSpan().ToUpperInvariant(mHi);
        Console.WriteLine($"mixed_lo={nl}:{new string(mLo)}");
        Console.WriteLine($"mixed_hi={nu}:{new string(mHi)}");
        Console.WriteLine($"short_lo={mixed.AsSpan().ToLowerInvariant(mLo.AsSpan(0, 3))} short_hi={mixed.AsSpan().ToUpperInvariant(mHi.AsSpan(0, 3))}");

        char[] ov = "HelloWorld123456".ToCharArray();
        bool threwLo = false, threwHi = false;
        try { ((ReadOnlySpan<char>)ov.AsSpan(0, 10)).ToLowerInvariant(ov.AsSpan(4, 10)); }
        catch (InvalidOperationException) { threwLo = true; }
        try { ((ReadOnlySpan<char>)ov.AsSpan(0, 10)).ToUpperInvariant(ov.AsSpan(4, 10)); }
        catch (InvalidOperationException) { threwHi = true; }
        Console.WriteLine($"ov_lo={threwLo} ov_hi={threwHi} ok={ok}/{lengths.Length}");

        // Compare ordering on ASCII and non-ASCII differences
        Console.WriteLine($"cmp_lt={Math.Sign(string.Compare("0123456789abcdefA", "0123456789abcdefb", StringComparison.OrdinalIgnoreCase))} cmp_gt={Math.Sign(string.Compare("0123456789abcdefZ", "0123456789abcdefa", StringComparison.OrdinalIgnoreCase))} cmp_len={Math.Sign(string.Compare("0123456789abcdef", "0123456789abcdefA", StringComparison.OrdinalIgnoreCase))}");
        return 0;
    }
}
