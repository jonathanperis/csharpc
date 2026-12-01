// MemoryExtensions.EnumerateLines from CoreLib's IL (#102: System.Diagnostics.Process parses /proc/<pid>/status with it): every
// newline .NET recognizes (CR, LF, CRLF, FF, NEL, LS, PS), a trailing newline, empty lines, an empty span, and the enumerator's Current.
using System;

static void Show(string label, ReadOnlySpan<char> text)
{
    var parts = new System.Collections.Generic.List<string>();
    foreach (var line in text.EnumerateLines()) parts.Add("[" + line.ToString() + "]");
    Console.WriteLine($"{label}: {parts.Count} {string.Join("", parts)}");
}

Show("lf", "a\nb\nc");
Show("crlf", "a\r\nb\r\n");
Show("cr", "a\rb");
Show("mixed", "one\r\n\ntwo\rthree\fdone" + (char)0x85 + "nel" + (char)0x2028 + "ls" + (char)0x2029 + "ps");
Show("empty lines", "\n\n");
Show("empty", "");
Show("no newline", "single line");
Show("tab is not one", "a\tb\vc");
var enumerator = "x\ny".AsSpan().EnumerateLines();
Console.WriteLine($"before MoveNext: [{enumerator.Current.ToString()}]");
while (enumerator.MoveNext()) Console.WriteLine($"current: [{enumerator.Current.ToString()}]");
var copy = enumerator.GetEnumerator();
Console.WriteLine($"exhausted: {copy.MoveNext()}");
Span<char> mutable = "p\nq".ToCharArray();
foreach (var line in ((ReadOnlySpan<char>)mutable).EnumerateLines()) Console.Write(line.Length);
Console.WriteLine();
