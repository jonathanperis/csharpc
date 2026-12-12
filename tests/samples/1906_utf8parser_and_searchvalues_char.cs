using System;
using System.Buffers;
using System.Buffers.Text;
using System.Text;

class Program
{
    static void Main()
    {
        TestUtf8Parser();
        TestSearchValuesChar();
        TestSearchValuesByte();
    }

    static void TestUtf8Parser()
    {
        string[] signedCases =
        [
            "", "+", "-", "0", "-0", "+0", "0000000000000000000127",
            "127", "128", "-128", "-129", "127x",
            "32767", "32768", "-32768", "-32769",
            "2147483647", "2147483648", "-2147483648", "-2147483649",
            "9223372036854775807", "9223372036854775808",
            "-9223372036854775808", "-9223372036854775809",
            "18446744073709551615", "18446744073709551616",
            "255", "256", "65535", "65536", "4294967295", "4294967296",
        ];
        foreach (string s in signedCases)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            bool okSb = Utf8Parser.TryParse(b, out sbyte vsb, out int csb);
            bool okB = Utf8Parser.TryParse(b, out byte vb, out int cb);
            bool okSh = Utf8Parser.TryParse(b, out short vsh, out int csh);
            bool okUsh = Utf8Parser.TryParse(b, out ushort vush, out int cush);
            bool okI = Utf8Parser.TryParse(b, out int vi, out int ci);
            bool okUi = Utf8Parser.TryParse(b, out uint vui, out int cui);
            bool okL = Utf8Parser.TryParse(b, out long vl, out int cl);
            bool okUl = Utf8Parser.TryParse(b, out ulong vul, out int cul);
            Console.WriteLine($"{s}: sb={okSb}/{vsb}/{csb} b={okB}/{vb}/{cb} sh={okSh}/{vsh}/{csh} ush={okUsh}/{vush}/{cush} i={okI}/{vi}/{ci} ui={okUi}/{vui}/{cui} l={okL}/{vl}/{cl} ul={okUl}/{vul}/{cul}");
        }

        string[] hexCases =
        [
            "", "g", "0", "000000000000000000ff", "ff", "100", "7f", "80",
            "ffff", "10000", "deadBEEFz", "ffffffff", "100000000",
            "ffffffffffffffff", "10000000000000000",
        ];
        foreach (string s in hexCases)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            bool okSb = Utf8Parser.TryParse(b, out sbyte vsb, out int csb, 'X');
            bool okB = Utf8Parser.TryParse(b, out byte vb, out int cb, 'x');
            bool okSh = Utf8Parser.TryParse(b, out short vsh, out int csh, 'x');
            bool okUsh = Utf8Parser.TryParse(b, out ushort vush, out int cush, 'X');
            bool okI = Utf8Parser.TryParse(b, out int vi, out int ci, 'x');
            bool okUi = Utf8Parser.TryParse(b, out uint vui, out int cui, 'X');
            bool okL = Utf8Parser.TryParse(b, out long vl, out int cl, 'x');
            bool okUl = Utf8Parser.TryParse(b, out ulong vul, out int cul, 'X');
            Console.WriteLine($"hex {s}: sb={okSb}/{vsb}/{csb} b={okB}/{vb}/{cb} sh={okSh}/{vsh}/{csh} ush={okUsh}/{vush}/{cush} i={okI}/{vi}/{ci} ui={okUi}/{vui}/{cui} l={okL}/{vl}/{cl} ul={okUl}/{vul}/{cul}");
        }
    }

    static void TestSearchValuesChar()
    {
        var html = SearchValues.Create("<>&\"'");
        var empty = SearchValues.Create(ReadOnlySpan<char>.Empty);
        var asciiAll = SearchValues.Create("abcdefghijklmnopqrstuvwxyz");
        var nonAsciiSet = SearchValues.Create("<\u00E9\u4E2D");

        string[] inputs =
        [
            "",
            "a",
            "<",
            "abcdefg",
            "abcdefg<",
            "abcdefgh",
            "abcdefgh>",
            "0123456789abcdef&xyz",
            // Non-ASCII chars whose low 7 bits match '<' (0x3C), '>' (0x3E), '&' (0x26), '"' (0x22), '\'' (0x27):
            "\u00BC\u013C\u023E\u0326\u803C\uFF3C\u8022\uFFFF",
            "\u00BC\u013C\u023E\u0326\u803C\uFF3C\u8022\uFFFF<tail",
            "aaaaaaaa\u0161aaaaaaa",
            "<<<<>>>>&&&\"\"\"'''",
            "<<<<>>>>&&&\"\"\"'''\u013C",
            "hello \u00E9 world \u4E2D!",
        ];

        foreach (string s in inputs)
        {
            ReadOnlySpan<char> sp = s.AsSpan();
            Console.WriteLine($"html[{sp.Length}]: any={sp.IndexOfAny(html)} exc={sp.IndexOfAnyExcept(html)} last={sp.LastIndexOfAny(html)} lastExc={sp.LastIndexOfAnyExcept(html)} cAny={sp.ContainsAny(html)} cExc={sp.ContainsAnyExcept(html)}");
            Console.WriteLine($"empty[{sp.Length}]: any={sp.IndexOfAny(empty)} exc={sp.IndexOfAnyExcept(empty)}");
            Console.WriteLine($"az[{sp.Length}]: any={sp.IndexOfAny(asciiAll)} exc={sp.IndexOfAnyExcept(asciiAll)}");
            Console.WriteLine($"nonAscii[{sp.Length}]: any={sp.IndexOfAny(nonAsciiSet)} exc={sp.IndexOfAnyExcept(nonAsciiSet)}");
        }

        Console.WriteLine($"contains: '<'={html.Contains('<')} 'a'={html.Contains('a')} u013C={html.Contains('\u013C')} uFFFF={html.Contains('\uFFFF')} empty={empty.Contains('a')}");
    }

    static void TestSearchValuesByte()
    {
        var crlf = SearchValues.Create("\r\n"u8);
        byte[][] bufs =
        [
            [],
            [0x41],
            [0x0D],
            Encoding.ASCII.GetBytes("0123456789abcdef\r\n"),
            [0x8D, 0x8A, 0xFF, 0x80, 0x8D, 0x8A, 0xFF, 0x80, 0x8D, 0x8A, 0xFF, 0x80, 0x8D, 0x8A, 0xFF, 0x80, 0x0A],
        ];
        foreach (byte[] b in bufs)
        {
            ReadOnlySpan<byte> sp = b;
            Console.WriteLine($"bytes[{b.Length}]: any={sp.IndexOfAny(crlf)} exc={sp.IndexOfAnyExcept(crlf)} last={sp.LastIndexOfAny(crlf)} c0D={crlf.Contains(0x0D)} c8D={crlf.Contains(0x8D)}");
        }
    }
}
