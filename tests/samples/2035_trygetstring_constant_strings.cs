// MemoryMarshal.TryGetString on short static literals, long ASCII/UTF-16 DEFLATE-pooled literals,
// empty strings, null strings, heap strings, default memory, and char[] memory (#1126).
using System;
using System.Runtime.InteropServices;

static class Program
{
    static void Show(string label, ReadOnlyMemory<char> mem, string? expectedRef)
    {
        bool ok = MemoryMarshal.TryGetString(mem, out string? text, out int start, out int length);
        bool sameRef = expectedRef is not null ? ReferenceEquals(text, expectedRef) : text is null;
        Console.WriteLine($"{label}: ok={ok} refMatch={sameRef} start={start} len={length} text={(text is null ? "<null>" : $"\"{text}\"")}");
    }

    static void Main()
    {
        const string shortLit = "hello world";
        const string longAscii = "The quick brown fox jumps over the lazy dog and verifies pooled ASCII literal recovery.";
        const string longUtf16 = "Olá mundo — café, ação, coração, naïve, 日本語テスト, verificando pool UTF-16 longo.";

        Show("short full", shortLit.AsMemory(), shortLit);
        Show("short mid", shortLit.AsMemory(6, 5), shortLit);
        Show("short empty start", shortLit.AsMemory(0, 0), shortLit);
        Show("short empty mid", shortLit.AsMemory(5, 0), shortLit);
        Show("short empty end", shortLit.AsMemory(shortLit.Length, 0), shortLit);

        Show("ascii full", longAscii.AsMemory(), longAscii);
        Show("ascii mid", longAscii.AsMemory(4, 15), longAscii);
        Show("ascii empty end", longAscii.AsMemory(longAscii.Length, 0), longAscii);

        Show("utf16 full", longUtf16.AsMemory(), longUtf16);
        Show("utf16 mid", longUtf16.AsMemory(12, 12), longUtf16);
        Show("utf16 empty end", longUtf16.AsMemory(longUtf16.Length, 0), longUtf16);

        Show("empty lit", "".AsMemory(), "");
        Show("empty slice0", "".AsMemory(0), "");
        Show("empty slice", "".AsMemory(0, 0), "");
        Show("string.Empty", string.Empty.AsMemory(), string.Empty);

        string? nullStr = null;
        Show("null AsMemory", nullStr.AsMemory(), null);
        Show("null AsMemory(0)", nullStr.AsMemory(0), null);
        Show("null AsMemory(0,0)", nullStr.AsMemory(0, 0), null);

        string heap1 = new string('x', 10);
        string heap2 = string.Concat("ab", "cd");
        Show("heap1 full", heap1.AsMemory(), heap1);
        Show("heap1 mid", heap1.AsMemory(3, 4), heap1);
        Show("heap1 empty end", heap1.AsMemory(heap1.Length, 0), heap1);
        Show("heap2 full", heap2.AsMemory(), heap2);

        Show("default", default, null);
        Show("char[]", new[] { 'a', 'b', 'c' }.AsMemory(), null);
    }
}
