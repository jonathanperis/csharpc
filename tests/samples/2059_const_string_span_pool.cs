using System;
using System.Runtime.InteropServices;
using System.Text;

const string LongLit = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
string HugeLit = new string('x', 520);
const string ConstHugeLit =
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdefZ";

static void CheckBoth(string s, ReadOnlySpan<char> sp)
{
    bool ok = MemoryMarshal.TryGetString(s.AsMemory(), out var t, out int start, out int len);
    Console.WriteLine($"{sp.Length},{ReferenceEquals(s, LongLit)},{ok},{start},{len},{sp[10]},{(t is not null ? t[11] : '?')}");
}

CheckBoth(LongLit, LongLit);
ReadOnlySpan<char> s1 = LongLit;
ReadOnlySpan<char> s2 = LongLit.AsSpan();
ReadOnlySpan<char> s3 = LongLit.AsSpan(2, 5);
Console.WriteLine($"{s1.Length},{s1[0]},{s1[^1]},{s2.SequenceEqual(s1)},{s3.ToString()}");

ReadOnlySpan<char> h1 = ConstHugeLit;
ReadOnlySpan<char> h2 = ConstHugeLit.AsSpan();
Console.WriteLine($"{h1.Length},{h1[0]},{h1[^1]},{h2.SequenceEqual(h1)},{HugeLit.Length}");

var sb = new StringBuilder();
sb.Append("v=").Append(0).Append(',').Append(12345).Append(',').Append(987654321).Append(',').Append(123456789012345L);
Span<char> buf = stackalloc char[32];
123456789.TryFormat(buf, out int n1);
123456789012345L.TryFormat(buf.Slice(n1), out int n2);
Console.WriteLine($"{sb.ToString()}|{new string(buf.Slice(0, n1 + n2))}");
