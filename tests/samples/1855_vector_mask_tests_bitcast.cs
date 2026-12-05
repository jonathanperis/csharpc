// Vector128 comparisons reduced to a bool (==, !=, *Any, *All, *WhereAllBitsSet), a struct reinterpreted as a vector
// (Unsafe.BitCast<Guid, Vector128<byte>>: an integer slot, not a vector one), and byte/char IndexOf over every start
// offset and length (the runtime's 16-byte blocks and, on arm64, their narrowed lane masks).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

static class Program
{
    struct Mixed { public int A; public short B; public short C; public byte D, E, F, G, H, I, J, K; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<byte> AsVector(Mixed m) => Unsafe.BitCast<Mixed, Vector128<byte>>(m);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Vector128<byte> GuidAsVector(Guid g) => Unsafe.BitCast<Guid, Vector128<byte>>(g);

    static string Hex(Vector128<byte> v)
    {
        var chars = new char[32];
        for (int i = 0; i < 16; i++) { chars[2 * i] = "0123456789abcdef"[v.GetElement(i) >> 4]; chars[2 * i + 1] = "0123456789abcdef"[v.GetElement(i) & 15]; }
        return new string(chars);
    }

    static string Flags<T>(Vector128<T> a, Vector128<T> b)
    {
        bool[] f =
        [
            a == b, a != b, Vector128.EqualsAll(a, b), Vector128.EqualsAny(a, b),
            Vector128.GreaterThanAll(a, b), Vector128.GreaterThanAny(a, b), Vector128.LessThanAll(a, b), Vector128.LessThanAny(a, b),
            Vector128.GreaterThanOrEqualAll(a, b), Vector128.GreaterThanOrEqualAny(a, b), Vector128.LessThanOrEqualAll(a, b),
            Vector128.LessThanOrEqualAny(a, b), a.Equals(b),
            Vector128.AnyWhereAllBitsSet(Vector128.Equals(a, b)), Vector128.AllWhereAllBitsSet(Vector128.Equals(a, b)),
            Vector128.NoneWhereAllBitsSet(Vector128.Equals(a, b)),
        ];
        var chars = new char[f.Length];
        for (int i = 0; i < f.Length; i++) chars[i] = f[i] ? '1' : '0';
        return new string(chars);
    }

    static void Lanes<T>(string name, T lo, T hi) where T : struct
    {
        var count = Vector128<T>.Count;
        var a = Vector128.Create(lo);
        long sum = 0;
        string first = Flags(a, a);
        for (int lane = 0; lane < count; lane++)
        {
            var b = a.WithElement(lane, hi);
            string s = Flags(a, b) + Flags(b, a);
            if (lane == 0 || lane == count - 1) Console.WriteLine($"{name} lane {lane}: {s}");
            foreach (var ch in s) sum = sum * 3 + (ch - '0');
        }
        Console.WriteLine($"{name} equal: {first} all={Flags(a, Vector128.Create(hi))} sum={sum}");
    }

    static void Main()
    {
        Lanes<byte>("byte", 1, 200);
        Lanes<sbyte>("sbyte", -5, 7);
        Lanes<short>("short", -300, 300);
        Lanes<ushort>("ushort", 3, 60000);
        Lanes<int>("int", -1, 1);
        Lanes<uint>("uint", 1, 4000000000);
        Lanes<long>("long", long.MinValue, 2);
        Lanes<ulong>("ulong", 2, ulong.MaxValue);
        Lanes<float>("float", -0.5f, 1.5f);
        Lanes<double>("double", 1.0, double.MaxValue);
        Console.WriteLine($"nan: {Flags(Vector128.Create(float.NaN), Vector128.Create(float.NaN))} {Flags(Vector128.Create(0.0), Vector128.Create(-0.0))}");

        var m = new Mixed { A = 0x04030201, B = 0x0605, C = 0x0807, D = 9, E = 10, F = 11, G = 12, H = 13, I = 14, J = 15, K = 16 };
        Console.WriteLine($"mixed: {Hex(AsVector(m))}");
        var g = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
        Console.WriteLine($"guid: {Hex(GuidAsVector(g))} {GuidAsVector(g) == Vector128.Create(g.ToByteArray())}");
        for (int i = 0; i < 4; i++)
        {
            var gi = new Guid(i * 0x01010101, (short)(i * 3), (short)~i, (byte)i, 1, 2, 3, 4, 5, 6, (byte)(255 - i));
            Console.WriteLine($"{gi:D} {gi:N} {gi:B} {gi:P} {gi:X} {Guid.ParseExact(gi.ToString("X"), "X") == gi}");
        }

        // Every start offset (alignment) and length, the value at each position, before and after the span.
        var bytes = new byte[96];
        var chars = new char[96];
        long hash = 0;
        for (int start = 0; start < 18; start++)
            for (int length = 0; length <= 40; length++)
                for (int at = -1; at <= length; at++)
                {
                    Array.Fill(bytes, (byte)'.');
                    Array.Fill(chars, '.');
                    if (at >= 0) { bytes[start + at] = (byte)'x'; chars[start + at] = 'x'; }
                    bytes[start + length] = (byte)'y'; chars[start + length] = 'y'; // just past the span: never found
                    if (start > 0) { bytes[start - 1] = (byte)'y'; chars[start - 1] = 'y'; }
                    var bs = bytes.AsSpan(start, length);
                    var cs = chars.AsSpan(start, length);
                    int[] r =
                    [
                        bs.IndexOf((byte)'x'), bs.IndexOfAny((byte)'x', (byte)'y'), bs.IndexOfAny((byte)'x', (byte)'y', (byte)'z'),
                        bs.IndexOfAnyExcept((byte)'.'), cs.IndexOf('x'), cs.IndexOfAny('x', 'y'), cs.IndexOfAny('x', 'y', 'z'),
                        cs.IndexOfAnyExcept('.'), cs.IndexOf('y'),
                    ];
                    int expected = at >= 0 && at < length ? at : -1;
                    for (int k = 0; k < r.Length; k++)
                    {
                        if (r[k] != (k == r.Length - 1 ? -1 : expected)) Console.WriteLine($"mismatch start {start} length {length} at {at}: {string.Join(",", r)}");
                        hash = hash * 31 + r[k];
                    }
                }
        Console.WriteLine($"index hash {hash}");
    }
}
