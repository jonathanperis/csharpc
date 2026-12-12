using System;

static class Program
{
    static void Main()
    {
        // Empty, equal, same-ref, prefix/length differences (byte)
        byte[] b0 = [];
        byte[] b1 = [1, 2, 3];
        byte[] b2 = [1, 2, 3, 4];
        byte[] b3 = [1, 2, 3];
        Console.WriteLine(b0.AsSpan().SequenceCompareTo(b0));
        Console.WriteLine(b0.AsSpan().SequenceCompareTo(b1));
        Console.WriteLine(b1.AsSpan().SequenceCompareTo(b0));
        Console.WriteLine(b1.AsSpan().SequenceCompareTo(b1));
        Console.WriteLine(b1.AsSpan().SequenceCompareTo(b3));
        Console.WriteLine(b1.AsSpan().SequenceCompareTo(b2));
        Console.WriteLine(b2.AsSpan().SequenceCompareTo(b1));

        // High-bit bytes (>= 0x80) at every offset across 8-byte word boundaries (0..20)
        for (int len = 1; len <= 20; len++)
        {
            var a = new byte[len];
            var b = new byte[len];
            for (int i = 0; i < len; i++) a[i] = b[i] = (byte)(i * 13 + 7);
            if (a.AsSpan().SequenceCompareTo(b) != 0) throw new Exception("equal failed");
            int pos = len - 1;
            a[pos] = 0x10;
            b[pos] = 0xF0;
            int d1 = a.AsSpan().SequenceCompareTo(b);
            int d2 = b.AsSpan().SequenceCompareTo(a);
            if (d1 != 0x10 - 0xF0 || d2 != 0xF0 - 0x10)
                throw new Exception($"byte diff mismatch at len={len}: {d1}, {d2}");
        }
        // Diff at every byte index 0..15 in a 17-byte span
        for (int pos = 0; pos < 17; pos++)
        {
            var a = new byte[17];
            var b = new byte[17];
            a[pos] = 200;
            b[pos] = 5;
            Console.WriteLine($"{pos}:{a.AsSpan().SequenceCompareTo(b)}:{b.AsSpan().SequenceCompareTo(a)}");
        }

        // Char spans: empty, equal, multi-word (>= 4 chars), high UTF-16 code units, CompareTo(Ordinal)
        string s1 = "abcdefghijklmnop";
        string s2 = "abcdefghijklmnop";
        Console.WriteLine(s1.AsSpan().SequenceCompareTo(s2.AsSpan()));
        Console.WriteLine(s1.AsSpan().CompareTo(s2.AsSpan(), StringComparison.Ordinal));
        Console.WriteLine("abc".AsSpan().SequenceCompareTo("abcdef".AsSpan()));
        Console.WriteLine("abcdef".AsSpan().SequenceCompareTo("abc".AsSpan()));
        for (int pos = 0; pos < 11; pos++)
        {
            var a = new char[11];
            var b = new char[11];
            for (int i = 0; i < 11; i++) a[i] = b[i] = (char)('A' + i);
            a[pos] = '\uFF00';
            b[pos] = '\u0020';
            Console.WriteLine($"c{pos}:{a.AsSpan().SequenceCompareTo(b)}:{a.AsSpan().CompareTo(b, StringComparison.Ordinal)}");
        }

        // Ordinal StartsWith / EndsWith
        Console.WriteLine("Hello, World!".AsSpan().StartsWith("Hello".AsSpan(), StringComparison.Ordinal));
        Console.WriteLine("Hello, World!".AsSpan().StartsWith("World".AsSpan(), StringComparison.Ordinal));
        Console.WriteLine("Hello, World!".AsSpan().EndsWith("World!".AsSpan(), StringComparison.Ordinal));
        Console.WriteLine("Hello, World!".AsSpan().EndsWith("Hello".AsSpan(), StringComparison.Ordinal));

        // Non-byte/char generic IComparable<T>
        int[] i1 = [1, 2, 3];
        int[] i2 = [1, 2, 4];
        Console.WriteLine(i1.AsSpan().SequenceCompareTo(i2));
        Console.WriteLine(i2.AsSpan().SequenceCompareTo(i1));
        Console.WriteLine(i1.AsSpan().SequenceCompareTo(i1));
    }
}
