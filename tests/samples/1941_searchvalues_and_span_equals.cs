// Comprehensive differential test for ReadOnlySpan<char>.Equals / IndexOf / LastIndexOf (StringComparison),
// SearchValues<string>.IndexOfAny / ContainsAny / Contains, and mixed ASCII/non-ASCII SearchValues<char>.
using System;
using System.Buffers;

static class Program
{
    static void Main()
    {
        TestSpanEquals();
        TestSpanIndexAndLastIndex();
        TestStringSearchValues();
        TestMixedCharSearchValues();
    }

    static void ShowEx(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: NO EXCEPTION");
        }
        catch (Exception e)
        {
            string param = e is ArgumentException ae && ae.ParamName != null ? ae.ParamName : "<null>";
            Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message} [{param}]");
        }
    }

    static void TestSpanEquals()
    {
        var comparisons = new[]
        {
            StringComparison.Ordinal,
            StringComparison.OrdinalIgnoreCase,
            StringComparison.InvariantCulture,
            StringComparison.InvariantCultureIgnoreCase,
            StringComparison.CurrentCulture,
            StringComparison.CurrentCultureIgnoreCase,
        };

        (string a, string b, bool testCulture)[] pairs =
        [
            ("", "", true),
            ("", "a", true),
            ("a", "", true),
            ("abc", "abc", true),
            ("abc", "ABC", true),
            ("Content-Type", "content-type", true),
            ("Content-Type", "Content-Length", true),
            ("HTTP/1.1", "http/1.1", true),
            ("@", "`", true),
            ("[", "{", true),
            ("]", "}", true),
            ("\\", "|", true),
            ("_", "\u007F", true),
            ("^", "~", true),
            ("0", "P", true),
            ("a[b", "A{B", true),
            ("Владимир", "ВЛАДИМИР", false),
            ("ÉCOLE", "école", true),
            ("Ωμέγα", "ΩΜΈΓΑ", false),
            ("ς", "Σ", false),
            ("\u017F", "s", true),
            ("\u017F", "S", true),
            ("\u212A", "k", false),
            ("\u212A", "K", false),
            ("\u0130", "i", true),
            ("\u00DF", "ss", true),
            ("\U00010400", "\U00010428", false),
            ("\U00010400x", "\U00010428X", false),
            ("\U00010400\uDC00", "\U00010428\uDC28", false),
            ("\uD801", "\uD801", true),
            ("\uDC00", "\uDC28", true),
            ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true),
            ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA?", true),
        ];

        foreach (var (a, b, testCulture) in pairs)
        {
            ReadOnlySpan<char> sa = a.AsSpan();
            ReadOnlySpan<char> sb = b.AsSpan();
            // Test both constant and non-constant StringComparison dispatch paths.
            bool cOrd = sa.Equals(sb, StringComparison.Ordinal);
            bool cOic = sa.Equals(sb, StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"const '{Escape(a)}'=='{Escape(b)}': O={cOrd} OIC={cOic} self={sa.Equals(sa, StringComparison.OrdinalIgnoreCase)}");
            foreach (var cmp in comparisons)
            {
                if (!testCulture && cmp is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase)) continue;
                bool r = sa.Equals(sb, cmp);
                Console.Write($"{(r ? '1' : '0')}");
            }
            Console.WriteLine();
        }

        foreach (var bad in new[] { (StringComparison)(-1), (StringComparison)6, (StringComparison)99 })
        {
            ShowEx($"eq same {(int)bad}", () => _ = "ab".AsSpan().Equals("cd", bad));
            ShowEx($"eq diff {(int)bad}", () => _ = "a".AsSpan().Equals("cd", bad));
            ShowEx($"eq empty {(int)bad}", () => _ = "".AsSpan().Equals("", bad));
        }
    }

    static void TestSpanIndexAndLastIndex()
    {
        (string hay, string needle, bool testCulture)[] cases =
        [
            ("", "", true),
            ("", "a", true),
            ("abc", "", true),
            ("a", "ab", true),
            ("abcdef", "A", true),
            ("abcdef", "F", true),
            ("abcdef", ":", true),
            ("a:b:c", ":", true),
            ("ffffoobar", "foobar", true),
            ("a@c aBc", "abc", true),
            ("0123456789abcdef0123456789ABCDEF!", "abcdef!", true),
            ("ababa", "aba", true),
            ("aBaBa", "ABA", true),
            ("xx\u00E9yy\u00C9zz", "\u00C9", true),
            ("xx\u017FyySzz", "s", true),
            ("xx\U00010400yy\U00010428zz", "\U00010428", true),
            ("\uD801\uDC00", "\uDC28", true),
            ("\uD801\uDC00", "\uDC00", false),
            ("prefix \U00010400 mid \U00010428 end", "\U00010400", true),
        ];

        var comparisons = new[]
        {
            StringComparison.Ordinal,
            StringComparison.OrdinalIgnoreCase,
            StringComparison.InvariantCulture,
        };

        foreach (var (hay, needle, testCulture) in cases)
        {
            ReadOnlySpan<char> hs = hay.AsSpan();
            ReadOnlySpan<char> ns = needle.AsSpan();
            Console.Write($"idx/last '{Escape(hay)}'/'{Escape(needle)}':");
            foreach (var cmp in comparisons)
            {
                if (!testCulture && cmp == StringComparison.InvariantCulture) continue;
                Console.Write($" [{cmp}:i={hs.IndexOf(ns, cmp)},l={hs.LastIndexOf(ns, cmp)},s={hs.StartsWith(ns, cmp)},e={hs.EndsWith(ns, cmp)},c={hs.Contains(ns, cmp)}]");
            }
            Console.WriteLine();
        }

        // Sweep match position across vector widths 0..40 for IndexOf and LastIndexOf.
        long checksum = 0;
        for (int len = 0; len <= 40; len++)
        {
            var buf = new char[len];
            for (int k = 0; k < len; k++) buf[k] = (char)('a' + (k % 5));
            for (int at = -1; at <= len - 3; at++)
            {
                char s0 = 'a', s1 = 'b', s2 = 'c';
                if (at >= 0) { s0 = buf[at]; s1 = buf[at + 1]; s2 = buf[at + 2]; buf[at] = 'X'; buf[at + 1] = 'y'; buf[at + 2] = 'Z'; }
                ReadOnlySpan<char> sp = buf;
                int iOrd = sp.IndexOf("XyZ".AsSpan(), StringComparison.Ordinal);
                int iOic = sp.IndexOf("xYz".AsSpan(), StringComparison.OrdinalIgnoreCase);
                int lOrd = sp.LastIndexOf("XyZ".AsSpan(), StringComparison.Ordinal);
                int lOic = sp.LastIndexOf("xYz".AsSpan(), StringComparison.OrdinalIgnoreCase);
                checksum = checksum * 31 + iOrd + 3 * iOic + 5 * lOrd + 7 * lOic;
                if (at >= 0) { buf[at] = s0; buf[at + 1] = s1; buf[at + 2] = s2; }
            }
        }
        Console.WriteLine($"sweep checksum: {checksum}");

        foreach (var bad in new[] { (StringComparison)(-1), (StringComparison)99 })
        {
            ShowEx($"idx {(int)bad}", () => _ = "abc".AsSpan().IndexOf("a", bad));
            ShowEx($"last {(int)bad}", () => _ = "abc".AsSpan().LastIndexOf("a", bad));
            ShowEx($"starts {(int)bad}", () => _ = "abc".AsSpan().StartsWith("a", bad));
            ShowEx($"ends {(int)bad}", () => _ = "abc".AsSpan().EndsWith("a", bad));
        }
    }

    static void TestStringSearchValues()
    {
        var svEmpty = SearchValues.Create(ReadOnlySpan<string>.Empty, StringComparison.Ordinal);
        Console.WriteLine($"empty: onEmpty={"".AsSpan().IndexOfAny(svEmpty)} onAbc={"abc".AsSpan().IndexOfAny(svEmpty)} c={svEmpty.Contains("")} cn={"abc".AsSpan().ContainsAny(svEmpty)}");

        var svHasEmpty = SearchValues.Create(["foo", ""], StringComparison.Ordinal);
        Console.WriteLine($"hasEmpty: onEmpty={"".AsSpan().IndexOfAny(svHasEmpty)} onBar={"bar".AsSpan().IndexOfAny(svHasEmpty)} onBarFoo={"barfoo".AsSpan().IndexOfAny(svHasEmpty)} cEmpty={svHasEmpty.Contains("")} cNull={svHasEmpty.Contains(null!)}");

        var svOnlyEmpty = SearchValues.Create([""], StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"onlyEmpty: onEmpty={"".AsSpan().IndexOfAny(svOnlyEmpty)} onBar={"bar".AsSpan().IndexOfAny(svOnlyEmpty)}");

        var svSingleOrd = SearchValues.Create(["needle"], StringComparison.Ordinal);
        var svSingleCharOic = SearchValues.Create(["q"], StringComparison.OrdinalIgnoreCase);
        var svSingleOic = SearchValues.Create(["Needle", "needle"], StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"single: ord={"haystack need NEEDLE needle".AsSpan().IndexOfAny(svSingleOrd)} charOic={"abcQdef".AsSpan().IndexOfAny(svSingleCharOic)} oic={"haystack NEEDLE".AsSpan().IndexOfAny(svSingleOic)} c={svSingleOic.Contains("nEeDlE")}");

        var svOverlap = SearchValues.Create(["abc", "ab", "bc", "d", "aaa"], StringComparison.Ordinal);
        Console.WriteLine($"overlap: xabcd={"xabcd".AsSpan().IndexOfAny(svOverlap)} xd={"xd".AsSpan().IndexOfAny(svOverlap)} xbc={"xbc".AsSpan().IndexOfAny(svOverlap)} xaaa={"xxaa".AsSpan().IndexOfAny(svOverlap)}");

        var svTraps = SearchValues.Create(["@foo", "[bar", "script", "STYLE", "x"], StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"traps: backtick={"`foo {bar".AsSpan().IndexOfAny(svTraps)} fp={"ssssssssssscRiPt".AsSpan().IndexOfAny(svTraps)} tail={"0123456789abcdefX".AsSpan().IndexOfAny(svTraps)}");

        var svMixed = SearchValues.Create(["foo", "éclair", "\u4E2D\u6587", "\U00010400", "bar"], StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"mixed: ascii={"0123456789abcdefBAR".AsSpan().IndexOfAny(svMixed)} eacute={"0123456789abcdefÉCLAIR".AsSpan().IndexOfAny(svMixed)} cjk={"abc\u4E2D\u6587".AsSpan().IndexOfAny(svMixed)} deseret={"0123456789\U00010428".AsSpan().IndexOfAny(svMixed)} miss={"0123456789abcdef\u00E8".AsSpan().IndexOfAny(svMixed)}");

        var svNonAsciiOnly = SearchValues.Create(["éclair", "\U00010400", "\u017F"], StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"nonAsciiOnly: ascii={"0123456789abcdef".AsSpan().IndexOfAny(svNonAsciiOnly)} longS={"0123456789abcdefS\u017F".AsSpan().IndexOfAny(svNonAsciiOnly)} deseret={"0123456789abcdef\U00010428".AsSpan().IndexOfAny(svNonAsciiOnly)}");

        // Sweep match offsets across 0..70 (covering 16-char Teddy + 8-char SSE + scalar tail + >8 needles).
        string[] multiNeedles = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "theta", "iota", "kappa", "lambda", "éclair"];
        var svMultiOic = SearchValues.Create(multiNeedles, StringComparison.OrdinalIgnoreCase);
        string[] asciiNeedles = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "theta", "iota", "kappa", "lambda"];
        var svAsciiTeddy = SearchValues.Create(asciiNeedles, StringComparison.OrdinalIgnoreCase);
        var svAsciiOrd = SearchValues.Create(asciiNeedles, StringComparison.Ordinal);
        long svChecksum = 0;
        for (int len = 0; len <= 70; len++)
        {
            var buf = new char[len];
            for (int k = 0; k < len; k++) buf[k] = (k % 4 == 0) ? 'a' : (k % 4 == 1) ? 'B' : (k % 4 == 2) ? 'e' : 'z';
            svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)buf).IndexOfAny(svMultiOic);
            svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)buf).IndexOfAny(svAsciiTeddy);
            svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)buf).IndexOfAny(svAsciiOrd);
            for (int at = 0; at + 5 <= len; at += 3)
            {
                var copy = (char[])buf.Clone();
                copy[at] = 'G'; copy[at + 1] = 'a'; copy[at + 2] = 'M'; copy[at + 3] = 'm'; copy[at + 4] = 'A';
                svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)copy).IndexOfAny(svMultiOic);
                svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)copy).IndexOfAny(svAsciiTeddy);
                svChecksum = svChecksum * 31 + ((ReadOnlySpan<char>)copy).IndexOfAny(svAsciiOrd);
            }
        }
        // Non-ASCII inside a long ASCII buffer searched with ASCII Teddy needles.
        char[] interrupted = new char[80];
        Array.Fill(interrupted, 'x');
        interrupted[20] = '\u00E9';
        "KaPpA".AsSpan().CopyTo(interrupted.AsSpan(55));
        Console.WriteLine($"teddy interrupted: oic={((ReadOnlySpan<char>)interrupted).IndexOfAny(svAsciiTeddy)} ord={((ReadOnlySpan<char>)interrupted).IndexOfAny(svAsciiOrd)}");
        Console.WriteLine($"sv sweep checksum: {svChecksum}");

        ShowEx("sv null span", () => _ = "abc".AsSpan().IndexOfAny((SearchValues<string>)null!));
        ShowEx("sv null elem", () => _ = SearchValues.Create(["a", null!], StringComparison.Ordinal));
        ShowEx("sv bad cmp", () => _ = SearchValues.Create(["a"], (StringComparison)99));
    }

    static void TestMixedCharSearchValues()
    {
        var mixed = SearchValues.Create("<>&\u00E9\u4E2D");
        var nonAsciiOnly = SearchValues.Create("\u00E9\u4E2D");
        long checksum = 0;
        var rng = new Random(42);
        string alphabet = "abcde01234<>&\u00E9\u4E2D\u00BC\u013C\uFFFF";
        for (int len = 0; len <= 40; len++)
        {
            for (int trial = 0; trial < 8; trial++)
            {
                var chars = new char[len];
                for (int k = 0; k < len; k++) chars[k] = alphabet[rng.Next(alphabet.Length)];
                ReadOnlySpan<char> sp = chars;
                checksum = checksum * 31 + sp.IndexOfAny(mixed) + 3 * sp.IndexOfAnyExcept(mixed)
                    + 5 * sp.IndexOfAny(nonAsciiOnly) + 7 * sp.IndexOfAnyExcept(nonAsciiOnly);
            }
        }
        Console.WriteLine($"mixed char checksum: {checksum}");
    }

    static string Escape(string s)
    {
        var chars = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c >= 0x20 && c < 0x7F) chars.Append(c);
            else chars.Append($"\\u{(int)c:X4}");
        }
        return chars.ToString();
    }
}
